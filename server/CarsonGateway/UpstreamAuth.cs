using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CarsonGateway;

/// <summary>
/// How the gateway authenticates to Anthropic — the server-side port of the plugin's LlmAuth.
/// The customer's machine never holds these credentials; the plugin authenticates to the GATEWAY
/// (Google Sign-In) and the gateway alone talks to Anthropic.
///
/// Two upstream modes, selected by env CARSON_UPSTREAM:
///   "subscription" (default, DEV/TESTING ONLY) — the Claude Code OAuth login that lives on this
///        EC2 box (~/.claude/.credentials.json, mounted into the container). The access token is
///        refreshed here when (nearly) expired — exchanging the stored refresh token exactly the
///        way Claude Code does — and persisted back to the mounted file. Subscription tokens are
///        only accepted with the Bearer scheme, the oauth beta header, and a first system block
///        identifying as Claude Code (see FinalizeBody). Do NOT launch on this: a commercial
///        product must bill through the API key.
///   "api" — the billed ANTHROPIC_API_KEY (the launch configuration; flip the env, restart).
/// </summary>
internal static class UpstreamAuth
{
    private const string OAuthBeta = "oauth-2025-04-20";
    private const string PromptCachingBeta = "prompt-caching-2024-07-31";
    private const string ClaudeCodeIdentity = "You are Claude Code, Anthropic's official CLI for Claude.";
    private const string OAuthTokenUrl = "https://console.anthropic.com/v1/oauth/token";
    private const string OAuthClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
    private const long ExpirySkewMs = 5 * 60 * 1000;

    private static readonly object Gate = new();
    private static readonly HttpClient AuthHttp = new();
    private static string? cachedToken;
    private static string? cachedRefreshToken;
    private static long cachedExpiresAtMs;
    private static DateTime cachedAtUtc;
    // Re-read the mounted credentials file often enough to pick up refreshes written by the
    // Claude Code CLI itself on this box, without hitting disk per request.
    private static readonly TimeSpan TokenCacheTtl = TimeSpan.FromSeconds(60);

    internal static bool UseSubscription =>
        !string.Equals(Environment.GetEnvironmentVariable("CARSON_UPSTREAM"), "api",
            StringComparison.OrdinalIgnoreCase);

    internal static string Mode => UseSubscription ? "subscription" : "api";

    private static string CredentialsPath =>
        Environment.GetEnvironmentVariable("CLAUDE_CREDENTIALS_PATH") is { Length: > 0 } p
            ? p
            : "/claude/.credentials.json";

    /// <summary>Throws with a plain-language fix when the active upstream has no usable
    /// credentials — surfaced by /health so a misconfigured box is obvious before anyone tests.</summary>
    internal static string DescribeReadiness()
    {
        if (!UseSubscription)
        {
            return string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"))
                ? "NOT READY — CARSON_UPSTREAM=api but ANTHROPIC_API_KEY is not set"
                : "ready (billed API key)";
        }
        try
        {
            (string access, string? refresh, _) = ReadClaudeCodeCreds();
            if (string.IsNullOrWhiteSpace(access) && string.IsNullOrWhiteSpace(refresh))
                return "NOT READY — no access or refresh token in " + CredentialsPath;
            return "ready (Claude Code subscription at " + CredentialsPath + ")";
        }
        catch (Exception ex)
        {
            return "NOT READY — " + ex.Message;
        }
    }

    /// <summary>Auth headers + anthropic-version + beta flags for an outbound Anthropic request.</summary>
    internal static void Apply(HttpRequestMessage request)
    {
        request.Headers.Add("anthropic-version", "2023-06-01");
        if (UseSubscription)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GetSubscriptionToken());
            request.Headers.Add("anthropic-beta", OAuthBeta + "," + PromptCachingBeta);
        }
        else
        {
            string key = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")
                ?? throw new InvalidOperationException("ANTHROPIC_API_KEY is not set (CARSON_UPSTREAM=api)");
            request.Headers.Add("x-api-key", key);
            request.Headers.Add("anthropic-beta", PromptCachingBeta);
        }
    }

    /// <summary>Subscription mode: prepend the Claude Code identity as the first system block —
    /// the OAuth token is rejected without it. Caching breakpoints sit on LAST blocks, so
    /// prepending at index 0 never disturbs them. No-op for the API-key path.</summary>
    internal static void FinalizeBody(JsonObject body)
    {
        if (!UseSubscription)
            return;

        var blocks = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = ClaudeCodeIdentity }
        };

        JsonNode? existing = body["system"];
        if (existing is JsonArray arr)
        {
            foreach (JsonNode? node in arr)
                blocks.Add(node?.DeepClone());
        }
        else if (existing != null)
        {
            string text;
            try { text = existing.GetValue<string>(); }
            catch { text = existing.ToString(); }
            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        }

        body["system"] = blocks;
    }

    /// <summary>Force a fresh token on the next request (call after a 401/403, then retry).</summary>
    internal static void InvalidateToken()
    {
        lock (Gate) { cachedToken = null; }
    }

    /// <summary>Refresh the subscription token when (nearly) expired or when forced after a 401 —
    /// exchange the stored refresh token and persist the result back to the mounted credentials
    /// file (kept in sync with the Claude Code CLI on this box). Best-effort: on failure the
    /// existing token stays so the request surfaces a clear upstream 401.</summary>
    internal static async Task EnsureFreshTokenAsync(bool force)
    {
        if (!UseSubscription)
            return;

        string? refreshToken;
        lock (Gate)
        {
            if (cachedToken == null || DateTime.UtcNow - cachedAtUtc >= TokenCacheTtl)
            {
                try
                {
                    (string access, string? refresh, long expiresAt) = ReadClaudeCodeCreds();
                    cachedToken = access;
                    cachedRefreshToken = refresh;
                    cachedExpiresAtMs = expiresAt;
                    cachedAtUtc = DateTime.UtcNow;
                }
                catch
                {
                    return; // no readable credentials — GetSubscriptionToken will explain
                }
            }

            bool missing = string.IsNullOrWhiteSpace(cachedToken);
            bool expiring = cachedExpiresAtMs > 0 && NowMs() >= cachedExpiresAtMs - ExpirySkewMs;
            if ((!force && !expiring && !missing) || string.IsNullOrWhiteSpace(cachedRefreshToken))
                return;

            refreshToken = cachedRefreshToken;
        }

        try
        {
            (string access, string? refresh, long expiresAtMs) = await PostRefreshAsync(refreshToken!);
            lock (Gate)
            {
                cachedToken = access;
                cachedRefreshToken = string.IsNullOrWhiteSpace(refresh) ? cachedRefreshToken : refresh;
                cachedExpiresAtMs = expiresAtMs;
                cachedAtUtc = DateTime.UtcNow;
            }
            PersistTokenToCredentials(access, refresh, expiresAtMs);
        }
        catch
        {
            // Leave the current token; the upstream 401 (if any) carries re-auth guidance.
        }
    }

    private static string GetSubscriptionToken()
    {
        lock (Gate)
        {
            if (!string.IsNullOrWhiteSpace(cachedToken) && DateTime.UtcNow - cachedAtUtc < TokenCacheTtl)
                return cachedToken!;

            (string access, string? refresh, long expiresAt) = ReadClaudeCodeCreds();
            if (string.IsNullOrWhiteSpace(access))
            {
                throw new InvalidOperationException(
                    "no Claude subscription token in " + CredentialsPath +
                    " — sign in with the Claude Code CLI on this box (run `claude`)");
            }

            cachedToken = access;
            cachedRefreshToken = refresh;
            cachedExpiresAtMs = expiresAt;
            cachedAtUtc = DateTime.UtcNow;
            return access;
        }
    }

    private static async Task<(string AccessToken, string? RefreshToken, long ExpiresAtMs)> PostRefreshAsync(
        string refreshToken)
    {
        var body = new JsonObject
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = OAuthClientId
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, OAuthTokenUrl)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };

        using HttpResponseMessage response = await AuthHttp.SendAsync(request);
        string json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("OAuth token refresh failed: " + (int)response.StatusCode + " " + json);

        JsonNode? root = JsonNode.Parse(json);
        string? access = root?["access_token"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(access))
            throw new InvalidOperationException("OAuth token refresh returned no access_token");

        string? newRefresh = root?["refresh_token"]?.GetValue<string>();
        long expiresInSec = 0;
        try { expiresInSec = root?["expires_in"]?.GetValue<long>() ?? 0; }
        catch { /* tolerate a non-integer / missing expires_in */ }

        long expiresAtMs = expiresInSec > 0 ? NowMs() + expiresInSec * 1000 : 0;
        return (access!, newRefresh, expiresAtMs);
    }

    // Written via a temp file then swapped in, preserving every other field — a crash mid-write
    // can never truncate the login the Claude Code CLI also depends on.
    private static void PersistTokenToCredentials(string accessToken, string? refreshToken, long expiresAtMs)
    {
        try
        {
            string path = CredentialsPath;
            JsonNode? root = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : new JsonObject();
            if (root is not JsonObject obj)
                obj = new JsonObject();

            if (obj["claudeAiOauth"] is not JsonObject oauth)
            {
                oauth = new JsonObject();
                obj["claudeAiOauth"] = oauth;
            }

            oauth["accessToken"] = accessToken;
            if (!string.IsNullOrWhiteSpace(refreshToken))
                oauth["refreshToken"] = refreshToken;
            if (expiresAtMs > 0)
                oauth["expiresAt"] = expiresAtMs;

            string tmp = path + ".tmp";
            File.WriteAllText(tmp, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Copy(tmp, path, overwrite: true);
            try { File.Delete(tmp); } catch { /* harmless leftover */ }
        }
        catch
        {
            // Best effort — the fresh token is already cached in memory for this process.
        }
    }

    private static (string AccessToken, string? RefreshToken, long ExpiresAtMs) ReadClaudeCodeCreds()
    {
        string path = CredentialsPath;
        if (!File.Exists(path))
        {
            throw new InvalidOperationException(
                "Claude Code credentials not found at " + path +
                " — is ~/.claude mounted into the container and `claude` signed in on the host?");
        }

        JsonNode? root;
        try { root = JsonNode.Parse(File.ReadAllText(path)); }
        catch (Exception ex)
        {
            throw new InvalidOperationException("could not read Claude Code credentials: " + ex.Message);
        }

        JsonNode? oauth = root?["claudeAiOauth"];
        string access = oauth?["accessToken"]?.GetValue<string>() ?? string.Empty;
        string? refresh = oauth?["refreshToken"]?.GetValue<string>();

        long expiresAt = 0;
        JsonNode? exp = oauth?["expiresAt"];
        if (exp != null)
        {
            try { expiresAt = exp.GetValue<long>(); }
            catch
            {
                try { expiresAt = (long)exp.GetValue<double>(); }
                catch { expiresAt = 0; }
            }
        }

        return (access, refresh, expiresAt);
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
