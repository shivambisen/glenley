#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace CarsonCore
{
    /// <summary>
    /// Google Sign-In for GATEWAY mode: the dev's identity toward the Glenley Gateway (the gateway
    /// alone holds the Anthropic credentials — see server/). Standard OAuth flow for installed
    /// apps: the system browser opens Google's consent page, the redirect lands on a loopback
    /// TcpListener (127.0.0.1, ephemeral port — Google permits loopback redirects for Desktop-app
    /// clients, no domain or cert needed), and the code is exchanged with PKCE for an id_token +
    /// refresh_token. Tokens persist in %LOCALAPPDATA%\CarsonCore\google-auth.json (same plain-
    /// file posture as Claude Code's own credentials) and the id_token is auto-refreshed before
    /// expiry, so signing in is a once-per-machine event.
    ///
    /// Config (the OAuth client is created once in Google Cloud Console, type "Desktop app" —
    /// its client secret is explicitly non-confidential for installed apps):
    ///   CARSON_GOOGLE_CLIENT_ID / CARSON_GOOGLE_CLIENT_SECRET (env), or
    ///   HKCU\Software\CarsonCore\GoogleClientId / GoogleClientSecret.
    /// </summary>
    internal static class GoogleAuth
    {
        private const string AuthUrl = "https://accounts.google.com/o/oauth2/v2/auth";
        private const string TokenUrl = "https://oauth2.googleapis.com/token";
        // Refresh this many ms before the id_token's stated expiry so a request never races it.
        private const long ExpirySkewMs = 2 * 60 * 1000;
        private const string RegKey = @"Software\CarsonCore";

        private static readonly object Gate = new object();
        private static readonly HttpClient Http = new HttpClient();
        private static string? cachedIdToken;
        private static string? cachedRefreshToken;
        private static string cachedEmail = "";
        private static long cachedExpMs;
        private static bool loaded;

        private static string StorePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CarsonCore", "google-auth.json");

        private static string? ClientId =>
            FirstNonEmpty(Environment.GetEnvironmentVariable("CARSON_GOOGLE_CLIENT_ID"), ReadReg("GoogleClientId"));

        private static string? ClientSecret =>
            FirstNonEmpty(Environment.GetEnvironmentVariable("CARSON_GOOGLE_CLIENT_SECRET"), ReadReg("GoogleClientSecret"));

        /// <summary>True when the Google OAuth client is configured on this machine; otherwise
        /// 'error' names exactly what to set.</summary>
        internal static bool Configured(out string error)
        {
            if (string.IsNullOrWhiteSpace(ClientId) || string.IsNullOrWhiteSpace(ClientSecret))
            {
                error = "Google sign-in is not configured — set CARSON_GOOGLE_CLIENT_ID and " +
                        "CARSON_GOOGLE_CLIENT_SECRET (or HKCU\\Software\\CarsonCore\\GoogleClientId" +
                        "/GoogleClientSecret) to the OAuth Desktop-app client from server/README.md";
                return false;
            }
            error = string.Empty;
            return true;
        }

        internal static bool SignedIn
        {
            get { lock (Gate) { Load(); return !string.IsNullOrWhiteSpace(cachedRefreshToken) || !string.IsNullOrWhiteSpace(cachedIdToken); } }
        }

        internal static string Email
        {
            get { lock (Gate) { Load(); return cachedEmail; } }
        }

        /// <summary>The current id_token for the gateway's Authorization header, refreshed
        /// automatically when (nearly) expired or when forced after a gateway 401. Throws with
        /// sign-in guidance when there is no session.</summary>
        internal static async Task<string> GetIdTokenAsync(bool forceRefresh = false)
        {
            string? refresh;
            lock (Gate)
            {
                Load();
                bool expiring = cachedExpMs > 0 && NowMs() >= cachedExpMs - ExpirySkewMs;
                if (!forceRefresh && !expiring && !string.IsNullOrWhiteSpace(cachedIdToken))
                    return cachedIdToken!;
                refresh = cachedRefreshToken;
            }

            if (string.IsNullOrWhiteSpace(refresh))
                throw new InvalidOperationException(
                    "not signed in to the Glenley gateway — click the account chip in the palette header to sign in with Google");

            var form = new System.Collections.Generic.Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refresh!,
                ["client_id"] = ClientId ?? "",
                ["client_secret"] = ClientSecret ?? "",
            };
            JsonObject tokens = await PostTokenAsync(form);

            string idToken = tokens["id_token"]?.GetValue<string>()
                ?? throw new InvalidOperationException("Google refresh returned no id_token — sign in again");
            lock (Gate)
            {
                cachedIdToken = idToken;
                (cachedEmail, cachedExpMs) = ReadClaims(idToken);
                Persist();
                return cachedIdToken!;
            }
        }

        /// <summary>Interactive sign-in: browser consent → loopback redirect → PKCE code exchange.
        /// Returns the signed-in email. Runs entirely on background threads — call from Task.Run.</summary>
        internal static async Task<string> SignInAsync()
        {
            if (!Configured(out string cfgErr))
                throw new InvalidOperationException(cfgErr);

            // PKCE: the verifier never leaves this process; the challenge rides the browser URL.
            string verifier = Base64Url(RandomBytes(64));
            string challenge;
            using (var sha = SHA256.Create())
                challenge = Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                string redirect = $"http://127.0.0.1:{port}/";
                string url = AuthUrl
                    + "?client_id=" + Uri.EscapeDataString(ClientId!)
                    + "&redirect_uri=" + Uri.EscapeDataString(redirect)
                    + "&response_type=code"
                    + "&scope=" + Uri.EscapeDataString("openid email")
                    // offline + consent → Google issues a refresh_token, so this is once per machine.
                    + "&access_type=offline&prompt=consent"
                    + "&code_challenge=" + challenge + "&code_challenge_method=S256";

                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });

                string code = await WaitForCodeAsync(listener, TimeSpan.FromMinutes(3));

                var form = new System.Collections.Generic.Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["client_id"] = ClientId!,
                    ["client_secret"] = ClientSecret!,
                    ["redirect_uri"] = redirect,
                    ["code_verifier"] = verifier,
                };
                JsonObject tokens = await PostTokenAsync(form);

                string idToken = tokens["id_token"]?.GetValue<string>()
                    ?? throw new InvalidOperationException("Google returned no id_token");
                string? refreshToken = tokens["refresh_token"]?.GetValue<string>();

                lock (Gate)
                {
                    cachedIdToken = idToken;
                    cachedRefreshToken = string.IsNullOrWhiteSpace(refreshToken) ? cachedRefreshToken : refreshToken;
                    (cachedEmail, cachedExpMs) = ReadClaims(idToken);
                    Persist();
                    return cachedEmail;
                }
            }
            finally
            {
                try { listener.Stop(); } catch { }
            }
        }

        internal static void SignOut()
        {
            lock (Gate)
            {
                cachedIdToken = null;
                cachedRefreshToken = null;
                cachedEmail = "";
                cachedExpMs = 0;
                loaded = true;
                try { File.Delete(StorePath); } catch { }
            }
        }

        // ---- loopback redirect ----

        /// <summary>Accept connections until one carries the OAuth redirect (browsers also probe
        /// for favicon.ico — those get a 404 and the wait continues), then answer with a small
        /// "return to AutoCAD" page. Fails after <paramref name="timeout"/> so an abandoned
        /// consent page can't hang the palette forever.</summary>
        private static async Task<string> WaitForCodeAsync(TcpListener listener, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                Task<TcpClient> accept = listener.AcceptTcpClientAsync();
                Task done = await Task.WhenAny(accept, Task.Delay(deadline - DateTime.UtcNow));
                if (done != accept)
                    break;

                using (TcpClient client = accept.Result)
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 5000;
                    string requestLine = ReadRequestLine(stream);
                    string path = ParsePath(requestLine);

                    if (path.Contains("error="))
                    {
                        Respond(stream, 200, "<h3>Sign-in was cancelled.</h3>You can close this tab and return to AutoCAD.");
                        throw new InvalidOperationException("Google sign-in was cancelled: " + QueryValue(path, "error"));
                    }
                    string code = QueryValue(path, "code");
                    if (code.Length == 0)
                    {
                        Respond(stream, 404, "");
                        continue;   // favicon or a stray probe — keep waiting for the real redirect
                    }
                    Respond(stream, 200, "<h3>Signed in.</h3>You can close this tab and return to AutoCAD.");
                    return code;
                }
            }
            throw new InvalidOperationException(
                "Google sign-in timed out — the browser consent page was not completed within 3 minutes; try again");
        }

        private static string ReadRequestLine(NetworkStream stream)
        {
            // Only the request line matters ("GET /?code=... HTTP/1.1"); read bytes until CRLF.
            var sb = new StringBuilder();
            int b;
            while ((b = stream.ReadByte()) != -1)
            {
                if (b == '\n') break;
                if (b != '\r') sb.Append((char)b);
                if (sb.Length > 8192) break;   // never buffer a runaway request
            }
            return sb.ToString();
        }

        private static string ParsePath(string requestLine)
        {
            // "GET /?code=xxx HTTP/1.1" → "/?code=xxx"
            int sp1 = requestLine.IndexOf(' ');
            int sp2 = sp1 >= 0 ? requestLine.IndexOf(' ', sp1 + 1) : -1;
            return sp1 >= 0 && sp2 > sp1 ? requestLine.Substring(sp1 + 1, sp2 - sp1 - 1) : requestLine;
        }

        private static string QueryValue(string path, string name)
        {
            int q = path.IndexOf('?');
            if (q < 0) return "";
            foreach (string pair in path.Substring(q + 1).Split('&'))
            {
                int eq = pair.IndexOf('=');
                if (eq > 0 && pair.Substring(0, eq) == name)
                    return Uri.UnescapeDataString(pair.Substring(eq + 1));
            }
            return "";
        }

        private static void Respond(NetworkStream stream, int status, string html)
        {
            string content = "<html><body style='font-family:sans-serif;background:#1d1c1a;color:#e8e5db;" +
                             "display:flex;align-items:center;justify-content:center;height:100vh'>" +
                             "<div style='text-align:center'>" + html + "</div></body></html>";
            byte[] body = Encoding.UTF8.GetBytes(content);
            string head = "HTTP/1.1 " + status + (status == 200 ? " OK" : " Not Found") + "\r\n" +
                          "Content-Type: text/html; charset=utf-8\r\n" +
                          "Content-Length: " + body.Length + "\r\nConnection: close\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            stream.Write(headBytes, 0, headBytes.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        // ---- token endpoint ----

        private static async Task<JsonObject> PostTokenAsync(System.Collections.Generic.Dictionary<string, string> form)
        {
            using var content = new FormUrlEncodedContent(form);
            using HttpResponseMessage response = await Http.PostAsync(TokenUrl, content);
            string json = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("Google token endpoint " + (int)response.StatusCode + ": " + json);
            return JsonNode.Parse(json) as JsonObject
                ?? throw new InvalidOperationException("Google token endpoint returned no JSON object");
        }

        // ---- id_token claims (email + expiry) — display/scheduling only; the GATEWAY does the
        // cryptographic verification against Google's keys, never the client. ----

        private static (string Email, long ExpMs) ReadClaims(string idToken)
        {
            try
            {
                string[] parts = idToken.Split('.');
                if (parts.Length < 2) return ("", 0);
                string payload = parts[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
                JsonNode? claims = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
                string email = claims?["email"]?.GetValue<string>() ?? "";
                long expSec = 0;
                try { expSec = claims?["exp"]?.GetValue<long>() ?? 0; } catch { }
                return (email, expSec > 0 ? expSec * 1000 : 0);
            }
            catch { return ("", 0); }
        }

        // ---- persistence ----

        private static void Load()
        {
            if (loaded)
                return;
            loaded = true;
            try
            {
                if (!File.Exists(StorePath))
                    return;
                JsonNode? root = JsonNode.Parse(File.ReadAllText(StorePath));
                cachedIdToken = root?["id_token"]?.GetValue<string>();
                cachedRefreshToken = root?["refresh_token"]?.GetValue<string>();
                cachedEmail = root?["email"]?.GetValue<string>() ?? "";
                try { cachedExpMs = root?["exp_ms"]?.GetValue<long>() ?? 0; } catch { cachedExpMs = 0; }
            }
            catch { /* unreadable store = signed out; SignInAsync rebuilds it */ }
        }

        private static void Persist()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
                var root = new JsonObject
                {
                    ["id_token"] = cachedIdToken,
                    ["refresh_token"] = cachedRefreshToken,
                    ["email"] = cachedEmail,
                    ["exp_ms"] = cachedExpMs,
                };
                File.WriteAllText(StorePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { /* in-memory session still works for this AutoCAD run */ }
        }

        private static byte[] RandomBytes(int n)
        {
            var bytes = new byte[n];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            return bytes;
        }

        private static string Base64Url(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static string? FirstNonEmpty(string? a, string? b)
            => !string.IsNullOrWhiteSpace(a) ? a : b;

        private static string? ReadReg(string name)
        {
            try { return Registry.CurrentUser.OpenSubKey(RegKey)?.GetValue(name) as string; }
            catch { return null; }
        }

        private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }
}
