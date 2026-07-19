using Google.Apis.Auth;

namespace CarsonGateway;

/// <summary>
/// Verifies the plugin's Google Sign-In id_token: signature against Google's published keys,
/// issuer, expiry, audience (must be OUR OAuth client — a token minted for some other app is
/// rejected). No allowlist: any Google account that completes sign-in is accepted — the real
/// gate is who can complete Google's sign-in flow at all (the OAuth consent screen's Test-users
/// list while the app is in Testing, or the app's Google Workspace when set to Internal); see
/// server/README.md.
/// </summary>
internal static class GoogleVerifier
{
    internal static async Task<string> VerifyAsync(string? authorizationHeader)
    {
        string header = (authorizationHeader ?? string.Empty).Trim();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("missing Bearer token — sign in with Google from the Glenley palette");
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

        return email;
    }
}
