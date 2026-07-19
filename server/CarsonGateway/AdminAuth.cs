namespace CarsonGateway;

/// <summary>
/// The admin dashboard's access control: on top of GoogleVerifier's normal identity check (a
/// real, currently-valid Google account), the caller's email must ALSO be in ADMIN_EMAILS.
/// Deliberately separate from the general gateway gate (any Google account may chat) — the
/// dashboard exposes every user's email, IP and message previews, so it stays admin-only even
/// though the chat endpoint itself has no allowlist. Fails closed: no ADMIN_EMAILS configured
/// means nobody is an admin, never "everybody".
/// </summary>
internal static class AdminAuth
{
    internal static bool IsAdmin(string email)
    {
        if (string.IsNullOrWhiteSpace(email))
            return false;
        string[] admins = (Environment.GetEnvironmentVariable("ADMIN_EMAILS") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return admins.Contains(email, StringComparer.OrdinalIgnoreCase);
    }
}
