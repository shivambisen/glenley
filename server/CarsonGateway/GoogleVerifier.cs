using Google.Apis.Auth;

namespace CarsonGateway;

/// <summary>
/// Verifies the plugin's Google Sign-In id_token: signature against Google's published keys,
/// issuer, expiry, audience (must be OUR OAuth client — a token minted for some other app is
/// rejected), then the dev allowlist. Fails closed: no ALLOWED_EMAILS configured means nobody
/// gets in — never "everybody".
/// </summary>
internal static class GoogleVerifier
{
    internal static async Task<string> VerifyAsync(string? authorizationHeader)
    {
        string header = (authorizationHeader ?? string.Empty).Trim();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("missing Bearer token — sign in with Google from the Carson palette");
        string idToken = header.Substring("Bearer ".Length).Trim();

        string clientId = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID") ?? "";
        if (clientId.Length == 0)
            throw new UnauthorizedAccessException("gateway misconfigured: GOOGLE_CLIENT_ID is not set");

        GoogleJsonWebSignature.Payload payload;
        try
        {
            payload = await GoogleJsonWebSignature.ValidateAsync(idToken,
                new GoogleJsonWebSignature.ValidationSettings { Audience = new[] { clientId } });
        }
        catch (Exception ex)
        {
            throw new UnauthorizedAccessException("Google token rejected: " + ex.Message);
        }

        string email = payload.Email ?? "";
        if (email.Length == 0 || payload.EmailVerified != true)
            throw new UnauthorizedAccessException("Google token carries no verified email");

        string[] allowed = (Environment.GetEnvironmentVariable("ALLOWED_EMAILS") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (allowed.Length == 0)
            throw new UnauthorizedAccessException("gateway misconfigured: ALLOWED_EMAILS is empty (fails closed)");
        if (!allowed.Contains(email, StringComparer.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException(email + " is not on the dev allowlist (ALLOWED_EMAILS)");

        return email;
    }
}
