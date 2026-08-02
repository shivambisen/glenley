#nullable enable
using System;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.AgentCommands))]

namespace CarsonCore
{
    /// <summary>Stage 14 commands: the AI chat shell.</summary>
    public class AgentCommands
    {
        /// <summary>Open the Glenley AI chat palette (WebView2). Plain chat with a live drawing
        /// summary as context — provider/model status printed for orientation. Tools/actions
        /// arrive in Stage 15.</summary>
        [CommandMethod("CCAGENT")]
        public void CcAgent()
        {
            Editor? ed = Application.DocumentManager.MdiActiveDocument?.Editor;
            bool ok = LlmAuth.CredentialsAvailable(out string err);
            ed?.WriteMessage($"\nGlenley AI — provider {LlmAuth.ProviderName}, model {LlmClient.Model}" +
                             (ok ? "" : $"\n  credentials: {err}"));
            AgentPalette.Show();
        }

        /// <summary>Field ask: the admin dashboard's sign-in used to mean copy-pasting a refresh
        /// token into the browser — this bridges the SAME Google session the palette already has
        /// (loopback OAuth, GoogleAuth.cs) into the browser instead: mint a one-time handoff code
        /// from the gateway (server/CarsonGateway/AdminSession.cs) and open the default browser
        /// straight to it, landing fully signed in via an HttpOnly cookie. Never prompts twice —
        /// if the palette is already signed in, this is silent; if not, it runs the normal
        /// interactive consent first.</summary>
        [CommandMethod("CCADMIN")]
        public void CcAdmin()
        {
            Editor? ed = Application.DocumentManager.MdiActiveDocument?.Editor;
            if (CarsonApp.Headless)
            {
                ed?.WriteMessage("\nerror: CCADMIN needs interactive AutoCAD (it opens a browser).");
                return;
            }
            if (!LlmAuth.UseGateway)
            {
                ed?.WriteMessage("\nerror: CCADMIN needs gateway mode — set CARSON_GATEWAY_URL " +
                                 "(the admin dashboard lives on the gateway, not the direct Anthropic path).");
                return;
            }

            ed?.WriteMessage("\nSigning in to the admin dashboard...");
            try
            {
                // Task.Run + GetAwaiter().GetResult(): awaiting directly here would capture
                // AutoCAD's synchronization context and deadlock (documented pitfall).
                string url = Task.Run(async () =>
                {
                    if (!GoogleAuth.SignedIn)
                        await GoogleAuth.SignInAsync();
                    string idToken = await GoogleAuth.GetIdTokenAsync();
                    return await MintEnterUrlAsync(LlmAuth.GatewayUrl!, idToken);
                }).GetAwaiter().GetResult();

                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
                ed?.WriteMessage("\nOK: opened the admin dashboard in your browser.");
            }
            catch (System.Exception ex)
            {
                ed?.WriteMessage("\nerror: " + ex.Message);
            }
        }

        /// <summary>Self-serve update from the command line — the loud fallback to the palette's
        /// UPDATE bar (works even when WebView2 is broken): check the gateway's update feed,
        /// download + sha256-verify the newest bundle and swap it into the installed
        /// GlenleyCore.bundle. AutoCAD keeps running the old code; the new version loads at the
        /// next start. Progress prints AFTER the blocking call completes (Editor.WriteMessage is
        /// not safe from the download's background thread).</summary>
        [CommandMethod("CCUPDATE")]
        public void CcUpdate()
        {
            Editor? ed = Application.DocumentManager.MdiActiveDocument?.Editor;
            if (CarsonApp.Headless)
            {
                ed?.WriteMessage("\nerror: CCUPDATE needs interactive AutoCAD.");
                return;
            }
            ed?.WriteMessage($"\nGlenley v{UpdateChecker.CurrentVersion} — checking the gateway for updates...");
            var steps = new System.Collections.Concurrent.ConcurrentQueue<string>();
            try
            {
                // Task.Run + GetAwaiter().GetResult(): same deadlock-avoidance pattern as CCADMIN.
                string msg = Task.Run(() => UpdateChecker.DownloadAndInstallAsync(steps.Enqueue))
                    .GetAwaiter().GetResult();
                while (steps.TryDequeue(out string? s))
                    ed?.WriteMessage("\n  " + s);
                ed?.WriteMessage("\n" + msg);
            }
            catch (System.Exception ex)
            {
                while (steps.TryDequeue(out string? s))
                    ed?.WriteMessage("\n  " + s);
                ed?.WriteMessage("\nerror: " + ex.Message);
            }
        }

        private static async Task<string> MintEnterUrlAsync(string gatewayUrl, string idToken)
        {
            using var http = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, gatewayUrl + "/admin/session/mint");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", idToken);
            using HttpResponseMessage response = await http.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"gateway {(int)response.StatusCode}: {body}");

            string? code = (JsonNode.Parse(body) as JsonObject)?["code"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(code))
                throw new InvalidOperationException("gateway returned no admin session code");
            return gatewayUrl + "/admin/enter?code=" + Uri.EscapeDataString(code);
        }
    }
}
