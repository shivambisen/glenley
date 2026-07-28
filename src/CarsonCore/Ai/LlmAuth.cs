#nullable enable
using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace CarsonCore
{
    // Stage 14 (ported from old Carson): centralises how every outbound Anthropic call
    // authenticates, so the chat loop — and later the executor's tools — stay provider-agnostic;
    // only the request's auth header changes here.
    //
    // Two providers, selected by CARSON_LLM_PROVIDER (env) or HKCU\Software\CarsonCore\LlmProvider:
    //   "subscription" (default) — a Claude Pro/Max OAuth token. Flat-fee, no per-token billing;
    //                              use for testing. Token comes from ANTHROPIC_AUTH_TOKEN, else the
    //                              Claude Code login at %USERPROFILE%\.claude\.credentials.json
    //                              (claudeAiOauth.accessToken). The access token expires; we do
    //                              not depend on Claude Code being open to refresh it — when it
    //                              is (nearly) expired or a request 401s, EnsureFreshTokenAsync
    //                              exchanges claudeAiOauth.refreshToken at the OAuth token endpoint
    //                              and writes the new token back to the file (other fields kept).
    //                              Subscription OAuth requires the Bearer scheme, the oauth beta
    //                              header, AND that the first system block identify as Claude Code
    //                              (see FinalizeBody) — otherwise the API rejects the token.
    //   "api"          — the billed x-api-key (env ANTHROPIC_API_KEY or HKCU registry ApiKey).
    //                    Use for production. Set CARSON_LLM_PROVIDER=api to switch.
    internal static class LlmAuth
    {
        private const string LegacyGatewayHost = "www.glenley.in";
        private const string CurrentGatewayHost = "api.glenley.in";
        private const string OAuthBeta = "oauth-2025-04-20";
        // Required preamble for a Claude subscription / Claude Code OAuth token to be accepted on
        // /v1/messages. The real (Glenley) system prompt follows it, so behaviour is unchanged.
        private const string ClaudeCodeIdentity = "You are Claude Code, Anthropic's official CLI for Claude.";

        // Claude Code's public OAuth client + token endpoint, used to exchange the stored
        // refresh token for a fresh access token when the current one has expired.
        private const string OAuthTokenUrl = "https://console.anthropic.com/v1/oauth/token";
        private const string OAuthClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
        // Refresh this many ms BEFORE the stated expiry, so a request never races the clock.
        private const long ExpirySkewMs = 5 * 60 * 1000;

        private const string RegKey = @"Software\CarsonCore";
        private const string OldRegKey = @"Software\AutoCadAI";   // old Carson's settings still honoured

        private static readonly object Gate = new object();
        private static readonly HttpClient AuthHttp = new HttpClient();
        private static string? cachedToken;
        private static string? cachedRefreshToken;
        private static long cachedExpiresAtMs;
        private static DateTime cachedAtUtc;
        // Short cache only: re-read the credentials file often enough to pick up Claude Code's
        // own token refreshes, without hitting disk on every loop iteration.
        private static readonly TimeSpan TokenCacheTtl = TimeSpan.FromSeconds(60);

        internal static bool UseSubscription
        {
            get
            {
                string? p = Environment.GetEnvironmentVariable("CARSON_LLM_PROVIDER");
                if (string.IsNullOrWhiteSpace(p))
                    p = ReadReg("LlmProvider");

                // Default to subscription; only an explicit "api" opts into the billed key.
                return !string.Equals(p, "api", StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>GATEWAY mode (ship path): when CARSON_GATEWAY_URL (env) or
        /// HKCU\Software\CarsonCore\GatewayUrl is set, every turn goes to the Glenley Gateway
        /// (server/) authenticated by Google Sign-In — this machine holds NO Anthropic
        /// credentials. Unset = the direct dev connection below.</summary>
        internal static string? GatewayUrl
        {
            get
            {
                string? url = Environment.GetEnvironmentVariable("CARSON_GATEWAY_URL");
                if (string.IsNullOrWhiteSpace(url))
                    url = ReadReg("GatewayUrl");
                if (string.IsNullOrWhiteSpace(url))
                    return null;

                // DNS migration: existing installations may still have the old www host in
                // CARSON_GATEWAY_URL or the registry. Route those clients to the API subdomain
                // immediately; new installers persist the new URL directly.
                string normalized = url!.Trim().TrimEnd('/');
                if (Uri.TryCreate(normalized, UriKind.Absolute, out Uri? parsed)
                    && string.Equals(parsed.Host, LegacyGatewayHost, StringComparison.OrdinalIgnoreCase))
                {
                    var migrated = new UriBuilder(parsed) { Host = CurrentGatewayHost };
                    normalized = migrated.Uri.ToString().TrimEnd('/');
                }
                return normalized;
            }
        }

        internal static bool UseGateway => GatewayUrl != null;

        internal static string ProviderName =>
            UseGateway ? "gateway" : UseSubscription ? "subscription" : "api";

        /// <summary>Persist the provider choice ("subscription" | "api") — the palette toggle.</summary>
        internal static void SetProvider(string provider)
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(RegKey);
                key.SetValue("LlmProvider", provider);
            }
            catch { /* registry unavailable — env var still works */ }
        }

        // The billed API key (env ANTHROPIC_API_KEY -> HKCU registry). Null when none is configured.
        internal static string? GetApiKey()
        {
            string? key = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
            if (!string.IsNullOrWhiteSpace(key))
                return key;
            return ReadReg("ApiKey");
        }

        // True when the active provider has usable credentials; otherwise 'error' explains the fix.
        internal static bool CredentialsAvailable(out string error)
        {
            if (UseGateway)
            {
                // Gateway mode: the only credential this machine needs is a Google session.
                if (!GoogleAuth.Configured(out error))
                    return false;
                if (GoogleAuth.SignedIn)
                {
                    error = string.Empty;
                    return true;
                }
                error = "not signed in — click SIGN IN in the palette header to sign in with " +
                        "Google (gateway: " + GatewayUrl + ")";
                return false;
            }

            if (UseSubscription)
            {
                try
                {
                    _ = GetSubscriptionToken();
                    error = string.Empty;
                    return true;
                }
                catch (Exception ex)
                {
                    // No live access token — but a stored REFRESH token still means we can sign
                    // ourselves in: EnsureFreshTokenAsync exchanges it before the request goes
                    // out, so this is not a blocker.
                    if (HasRefreshToken())
                    {
                        error = string.Empty;
                        return true;
                    }
                    error = "no_subscription_auth: " + ex.Message;
                    return false;
                }
            }

            if (string.IsNullOrWhiteSpace(GetApiKey()))
            {
                error = "no_api_key — set ANTHROPIC_API_KEY or HKCU\\Software\\CarsonCore\\ApiKey";
                return false;
            }

            error = string.Empty;
            return true;
        }

        // Applies auth + version (+ any caller beta flags) to an outbound Anthropic request.
        // Subscription mode swaps x-api-key for a Bearer token and adds the oauth beta header.
        internal static void ApplyAuth(HttpRequestMessage request, string? extraBeta = null)
        {
            request.Headers.Add("anthropic-version", "2023-06-01");

            if (UseSubscription)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GetSubscriptionToken());
                request.Headers.Add("anthropic-beta", CombineBeta(OAuthBeta, extraBeta));
            }
            else
            {
                string key = GetApiKey() ?? throw new InvalidOperationException("no Anthropic API key configured");
                request.Headers.Add("x-api-key", key);
                if (!string.IsNullOrWhiteSpace(extraBeta))
                    request.Headers.Add("anthropic-beta", extraBeta);
            }
        }

        // In subscription mode, prepend the Claude Code identity as the first system block (the
        // OAuth token is rejected without it). No-op for the API key path. Handles a "system" that
        // is either a JsonArray of blocks or a plain string. Caching breakpoints sit on the LAST
        // system/tool/message block, so prepending at index 0 doesn't disturb them.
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

        // Forces a fresh token on the next request (call after a 401/403, then rebuild the request).
        internal static void InvalidateSubscriptionToken()
        {
            lock (Gate) { cachedToken = null; }
        }

        // Refreshes the subscription OAuth token when it has (nearly) expired, or when forced
        // after a 401/403 — exchanging the stored refresh token for a new access token and
        // persisting it back to the credentials file. Call this BEFORE building a request
        // (force:false, proactive) and again on an auth rejection (force:true) before retrying.
        // No-op for the API-key path or when an explicit env token is in use (no refresh token
        // to exchange). Best-effort: on any failure the existing token is left in place so the
        // request can still surface a clear 401 with re-auth guidance.
        internal static async Task EnsureFreshTokenAsync(bool force)
        {
            if (!UseSubscription)
                return;

            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN")))
                return; // caller injected a token directly; we can't refresh it

            string? refreshToken;
            lock (Gate)
            {
                // Make sure the cache reflects the credentials file (picks up a refresh Claude
                // Code itself may have written) before deciding whether to refresh.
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

                // Refresh when forced (a 401 just happened), when the token is (nearly) expired,
                // AND when there is no usable access token at all (signed out / stale file) —
                // that last case is the auto sign-in: the refresh token alone gets us going.
                bool missing = string.IsNullOrWhiteSpace(cachedToken);
                bool expiring = cachedExpiresAtMs > 0 && NowMs() >= cachedExpiresAtMs - ExpirySkewMs;
                if ((!force && !expiring && !missing) || string.IsNullOrWhiteSpace(cachedRefreshToken))
                    return;

                refreshToken = cachedRefreshToken;
            }

            try
            {
                (string AccessToken, string? RefreshToken, long ExpiresAtMs) fresh = await PostRefreshAsync(refreshToken!);
                lock (Gate)
                {
                    cachedToken = fresh.AccessToken;
                    cachedRefreshToken = string.IsNullOrWhiteSpace(fresh.RefreshToken) ? cachedRefreshToken : fresh.RefreshToken;
                    cachedExpiresAtMs = fresh.ExpiresAtMs;
                    cachedAtUtc = DateTime.UtcNow;
                }

                PersistTokenToCredentials(fresh);
            }
            catch
            {
                // Leave the current token untouched; the request will 401 and the caller
                // surfaces guidance to re-authenticate (run `claude`).
            }
        }

        private static string? ReadReg(string name)
        {
            try
            {
                string? v = Registry.CurrentUser.OpenSubKey(RegKey)?.GetValue(name) as string;
                if (!string.IsNullOrWhiteSpace(v)) return v;
                return Registry.CurrentUser.OpenSubKey(OldRegKey)?.GetValue(name) as string;
            }
            catch { return null; }
        }

        private static string CombineBeta(string a, string? b)
            => string.IsNullOrWhiteSpace(b) ? a : a + "," + b;

        // True when a stored refresh token exists — i.e. the access token being absent/expired is
        // recoverable without the user re-signing in (EnsureFreshTokenAsync exchanges it).
        private static bool HasRefreshToken()
        {
            lock (Gate)
            {
                if (!string.IsNullOrWhiteSpace(cachedRefreshToken))
                    return true;
            }
            try { return !string.IsNullOrWhiteSpace(ReadClaudeCodeCreds().RefreshToken); }
            catch { return false; }
        }

        private static string GetSubscriptionToken()
        {
            lock (Gate)
            {
                if (!string.IsNullOrWhiteSpace(cachedToken) && DateTime.UtcNow - cachedAtUtc < TokenCacheTtl)
                    return cachedToken!;

                // An explicit env token wins (lets CI / a custom setup inject one directly).
                string? envTok = Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN");
                if (!string.IsNullOrWhiteSpace(envTok))
                {
                    cachedToken = envTok!.Trim();
                    cachedRefreshToken = null;
                    cachedExpiresAtMs = 0;
                    cachedAtUtc = DateTime.UtcNow;
                    return cachedToken;
                }

                (string access, string? refresh, long expiresAt) = ReadClaudeCodeCreds();
                if (string.IsNullOrWhiteSpace(access))
                {
                    throw new InvalidOperationException(
                        "no Claude subscription token — sign in to Claude Code (run `claude`), " +
                        "or set ANTHROPIC_AUTH_TOKEN, or set CARSON_LLM_PROVIDER=api to use the billed key");
                }

                cachedToken = access;
                cachedRefreshToken = refresh;
                cachedExpiresAtMs = expiresAt;
                cachedAtUtc = DateTime.UtcNow;
                return access;
            }
        }

        // POSTs the stored refresh token to Claude Code's OAuth token endpoint and returns the
        // new access token, rotated refresh token, and absolute expiry (epoch ms). Throws on a
        // non-2xx so the caller can fall back to the existing token.
        private static async Task<(string AccessToken, string? RefreshToken, long ExpiresAtMs)> PostRefreshAsync(string refreshToken)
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

        // Writes the refreshed token back into the Claude Code credentials file, preserving every
        // other field (scopes, subscriptionType, …). Written via a temp file then swapped in, so a
        // crash mid-write can never truncate the login. Best-effort: a failure (file locked by a
        // running Claude Code, ACLs) is swallowed — the in-memory cache already holds the new token.
        private static void PersistTokenToCredentials((string AccessToken, string? RefreshToken, long ExpiresAtMs) fresh)
        {
            try
            {
                string path = CredentialsPath();
                JsonNode? root = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : new JsonObject();
                if (root is not JsonObject obj)
                    obj = new JsonObject();

                if (obj["claudeAiOauth"] is not JsonObject oauth)
                {
                    oauth = new JsonObject();
                    obj["claudeAiOauth"] = oauth;
                }

                oauth["accessToken"] = fresh.AccessToken;
                if (!string.IsNullOrWhiteSpace(fresh.RefreshToken))
                    oauth["refreshToken"] = fresh.RefreshToken;

                if (fresh.ExpiresAtMs > 0)
                    oauth["expiresAt"] = fresh.ExpiresAtMs;

                string tmp = path + ".tmp";
                File.WriteAllText(tmp, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                File.Copy(tmp, path, overwrite: true);
                try { File.Delete(tmp); } catch { /* harmless leftover */ }
            }
            catch
            {
                // Best effort — the session already has the fresh token cached in memory.
            }
        }

        // Reads accessToken + refreshToken + expiresAt (epoch ms) from the Claude Code credentials
        // file. We refresh the access token ourselves when it has expired (see EnsureFreshTokenAsync)
        // rather than relying on Claude Code being open to do it.
        private static (string AccessToken, string? RefreshToken, long ExpiresAtMs) ReadClaudeCodeCreds()
        {
            string path = CredentialsPath();
            if (!File.Exists(path))
            {
                throw new InvalidOperationException(
                    "Claude Code credentials not found at " + path + " — run `claude` and sign in");
            }

            JsonNode? root;
            try { root = JsonNode.Parse(File.ReadAllText(path)); }
            catch (Exception ex) { throw new InvalidOperationException("could not read Claude Code credentials: " + ex.Message); }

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

        private static string CredentialsPath()
            => Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".claude",
                ".credentials.json");

        private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }
}
