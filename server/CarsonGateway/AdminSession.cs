using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace CarsonGateway;

/// <summary>
/// Bridges the AutoCAD plugin's already-working Google sign-in into a browser session, so the
/// admin dashboard never asks anyone to copy/paste a token. The plugin (already holding a valid
/// id_token via its normal loopback OAuth flow) POSTs to /admin/session/mint, gets back a
/// SHORT-LIVED ONE-TIME code, and opens the admin's default browser straight to
/// /admin/enter?code=... — which trades that code for an HttpOnly session cookie and redirects
/// to /admin, fully signed in. The code only exists because the caller already proved admin
/// identity with a real Google token; nothing here is a new way IN, just a way to hand off a
/// session that was already earned.
///
/// The signing key is generated fresh every process start (never persisted) — a container
/// restart simply invalidates every open dashboard session, which just means running the AutoCAD
/// command again. That trade avoids a second secret to manage in .env for what is, in the end,
/// only a convenience layer over the SAME admin check every other endpoint already enforces.
/// </summary>
internal static class AdminSession
{
    private const string CookieName = "glenley_admin_session";
    private static readonly TimeSpan CodeTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SessionTtl = TimeSpan.FromHours(24);
    private static readonly byte[] SigningKey = RandomNumberGenerator.GetBytes(32);

    private sealed record PendingCode(string Email, string Ip, DateTime ExpiresUtc);
    private static readonly ConcurrentDictionary<string, PendingCode> Pending = new();

    /// <summary>Mint a one-time handoff code for an already-verified admin email, scoped to the
    /// IP that requested it (the loopback machine and the browser opening the link are normally
    /// the same box, so this costs nothing legitimate and narrows a leaked/sniffed code).</summary>
    internal static string MintCode(string email, string requestIp)
    {
        Sweep();
        string code = Base64Url(RandomNumberGenerator.GetBytes(24));
        Pending[code] = new PendingCode(email, requestIp, DateTime.UtcNow.Add(CodeTtl));
        return code;
    }

    /// <summary>Single-use: a valid code is consumed (removed) whether or not the IP matches, so
    /// a mismatched replay can never be retried with a different address.</summary>
    internal static bool TryConsumeCode(string code, string requestIp, out string email)
    {
        email = "";
        if (!Pending.TryRemove(code, out PendingCode? pc))
            return false;
        if (DateTime.UtcNow > pc.ExpiresUtc || pc.Ip != requestIp)
            return false;
        email = pc.Email;
        return true;
    }

    private static void Sweep()
    {
        DateTime now = DateTime.UtcNow;
        foreach ((string code, PendingCode pc) in Pending)
            if (now > pc.ExpiresUtc)
                Pending.TryRemove(code, out _);
    }

    // ---- session cookie: email + expiry, HMAC-signed so it can't be forged or extended ----

    internal static void IssueCookie(HttpContext ctx, string email)
    {
        long expiresAtTicks = DateTime.UtcNow.Add(SessionTtl).Ticks;
        string payload = email + "|" + expiresAtTicks;
        string sig = Base64Url(Sign(payload));
        ctx.Response.Cookies.Append(CookieName, payload + "|" + sig, new CookieOptions
        {
            HttpOnly = true,
            Secure = ctx.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Expires = DateTimeOffset.UtcNow.Add(SessionTtl),
            Path = "/",
        });
    }

    internal static void ClearCookie(HttpContext ctx)
        => ctx.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/" });

    /// <summary>Valid, unexpired, correctly-signed cookie for an email STILL on ADMIN_EMAILS
    /// (revoking an admin takes effect immediately, not just for new logins).</summary>
    internal static bool TryReadCookie(HttpContext ctx, out string email)
    {
        email = "";
        if (!ctx.Request.Cookies.TryGetValue(CookieName, out string? value) || string.IsNullOrEmpty(value))
            return false;
        string[] parts = value.Split('|');
        if (parts.Length != 3)
            return false;
        string candidateEmail = parts[0];
        if (!long.TryParse(parts[1], out long expiresAtTicks) || DateTime.UtcNow.Ticks > expiresAtTicks)
            return false;
        string expectedSig = Base64Url(Sign(candidateEmail + "|" + expiresAtTicks));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expectedSig), Encoding.UTF8.GetBytes(parts[2])))
            return false;
        if (!AdminAuth.IsAdmin(candidateEmail))
            return false;
        email = candidateEmail;
        return true;
    }

    private static byte[] Sign(string data)
    {
        using var hmac = new HMACSHA256(SigningKey);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
