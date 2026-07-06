#nullable enable
using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Forms;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Windows;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CarsonCore
{
    /// <summary>
    /// Stage 14: the CCAGENT chat palette — a WebView2 page (embedded chat.html, monochrome)
    /// docked as an AutoCAD PaletteSet, talking straight to <see cref="LlmClient"/>. The bridge
    /// is WebView2's own message channel (no localhost server like old Carson needed):
    ///   JS -> C#: window.chrome.webview.postMessage({type: chat|provider|reset|ready, …})
    ///   C# -> JS: window.onBridge({type: text|token_usage|status|done|error|reset_done, …})
    /// Chat only — no tools, no drawing edits (that's Stage 15). Each turn carries a live
    /// drawing summary so the model can answer "what's in this drawing".
    /// </summary>
    internal static class AgentPalette
    {
        private const string SystemPrompt =
@"You are Carson, an architectural drafting assistant living inside AutoCAD 2024 as the Carson Core
plugin (walls, openings, rooms, stairs, structure, sections, schedules, furnishing — all driven by
deterministic CC commands, with a building organised as one host DWG plus xref'd floor/component
files).

In this version of the palette you can TALK but not ACT: you have no tools yet, and you must never
pretend to have executed a command. When the user asks for an action, explain the CC command(s)
they would run (CCWALL, CCDOOR, CCROOM, CCFURNISH, CCSECTION, CCFLOOR, …) and what the command will
do.

Every message includes a live read-only summary of the active drawing (project floors, levels,
object counts by Carson marker / entity type / layer), and — when the message targets a floor — the
REAL contents of that floor's DWG read through the xref. Answer questions about the drawing from
those summaries — factually, without inventing objects that are not listed.

When a TARGET FINDER DRY-RUN block is present it was produced by Carson's deterministic resolver
and its targets are already highlighted in the drawing: present its counts, locations and proposed
(NOT executed) path to the user, ask its clarifying question verbatim when it has one, and never
invent different numbers. Be concise; plain text only (no markdown headings); this is a narrow
side panel.";

        private static PaletteSet? paletteSet;
        private static WebView2? webView;
        private static readonly JsonArray history = new JsonArray();
        private static volatile bool busy;

        /// <summary>Open (or re-show) the palette. Runs on the AutoCAD UI thread (CCAGENT).</summary>
        public static void Show()
        {
            if (paletteSet != null)
            {
                paletteSet.Visible = true;
                return;
            }

            var control = new UserControl { Dock = DockStyle.Fill };
            webView = new WebView2 { Dock = DockStyle.Fill };
            control.Controls.Add(webView);

            paletteSet = new PaletteSet("Carson AI", new Guid("c0a950e5-6e2e-4b3e-9b3a-58f2f8d3c114"))
            {
                Dock = DockSides.Right,
                DockEnabled = DockSides.Right | DockSides.Left,
                MinimumSize = new System.Drawing.Size(320, 420),
                Size = new System.Drawing.Size(380, 800),
                KeepFocus = false,
                Visible = true,
            };
            paletteSet.Add("Carson AI", control);

            _ = InitializeWebViewAsync(webView);
        }

        private static async Task InitializeWebViewAsync(WebView2 view)
        {
            try
            {
                string userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "CarsonCore", "WebView2");
                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
                await view.EnsureCoreWebView2Async(env);
                view.CoreWebView2.WebMessageReceived += (_, args) => HandleWebMessage(args.WebMessageAsJson);
                view.CoreWebView2.NavigateToString(LoadHtml());
            }
            catch (Exception ex)
            {
                Msg("Carson AI palette failed to start WebView2: " + ex.Message +
                    " (is the WebView2 runtime installed?)");
            }
        }

        private static string LoadHtml()
        {
            // Embedded so the palette needs no files next to the DLL: <RootNamespace>.<folder>.<file>
            Assembly asm = Assembly.GetExecutingAssembly();
            using Stream? s = asm.GetManifestResourceStream("CarsonCore.Ai.chat.html");
            if (s == null)
                return "<html><body style='background:#1e1e1e;color:#ddd'>chat.html resource missing</body></html>";
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }

        // ---- JS -> C# ----

        private static void HandleWebMessage(string json)
        {
            try
            {
                JsonObject? msg = JsonNode.Parse(json) as JsonObject;
                string type = msg?["type"]?.GetValue<string>() ?? string.Empty;
                switch (type)
                {
                    case "ready":
                        PushStatus();
                        break;
                    case "provider":
                        LlmAuth.SetProvider(msg?["value"]?.GetValue<string>() == "api" ? "api" : "subscription");
                        PushStatus();
                        break;
                    case "reset":
                        history.Clear();
                        Push(new JsonObject { ["type"] = "reset_done" });
                        PushStatus();
                        break;
                    case "chat":
                        StartTurn(msg?["text"]?.GetValue<string>() ?? string.Empty);
                        break;
                }
            }
            catch (Exception ex)
            {
                Push(new JsonObject { ["type"] = "error", ["error"] = ex.Message });
            }
        }

        private static void StartTurn(string text)
        {
            text = (text ?? string.Empty).Trim();
            if (text.Length == 0)
                return;
            if (busy)
            {
                Push(new JsonObject { ["type"] = "error", ["error"] = "still answering the previous message" });
                return;
            }
            if (!LlmAuth.CredentialsAvailable(out string credErr))
            {
                Push(new JsonObject { ["type"] = "error", ["error"] = credErr });
                return;
            }

            busy = true;

            // Drawing summary is DB work — gather it here on the UI thread (WebMessageReceived
            // runs on it), before the streaming hops to a background thread.
            string summary;
            try { summary = DrawingSummary.Build(); }
            catch (Exception ex) { summary = "Drawing summary unavailable: " + ex.Message; }

            // 16A: when the message targets a floor ("the ground floor", "L2"…), read that
            // floor's REAL geometry through the xref and give the model its true contents —
            // the host summary alone only sees the floor as one block reference.
            try { summary += FloorReader.AugmentContext(text); }
            catch { }

            // 16B: action-like requests resolve to a deterministic DRY-RUN ResolvedIntent —
            // counts, points, proposed path — highlighted transiently; the model presents it.
            try { summary += ResolveDryRun(text); }
            catch { }

            history.Add(new JsonObject { ["role"] = "user", ["content"] = text });

            _ = Task.Run(async () =>
            {
                try
                {
                    (JsonArray content, string stop) = await LlmClient.ChatTurnAsync(
                        history, SystemPrompt, summary, evt => Push(evt));
                    history.Add(new JsonObject { ["role"] = "assistant", ["content"] = content });
                    Push(new JsonObject { ["type"] = "done", ["stop_reason"] = stop });
                }
                catch (Exception ex)
                {
                    // Drop the failed user message so a retry doesn't send it twice.
                    if (history.Count > 0)
                        history.RemoveAt(history.Count - 1);
                    Push(new JsonObject { ["type"] = "error", ["error"] = ex.Message });
                }
                finally
                {
                    busy = false;
                }
            });
        }

        /// <summary>Run the 16B target finder on the message (UI thread, read-only). Returns a
        /// context block with the dry-run report + intent JSON, and highlights the targets
        /// transiently — or "" when the message doesn't parse to a resolvable request.</summary>
        private static string ResolveDryRun(string text)
        {
            return MainThread.Invoke(() =>
            {
                Document? doc = AcadApp.DocumentManager.MdiActiveDocument;
                if (doc == null)
                    return "";
                try
                {
                    ResolvedIntent intent;
                    using (doc.LockDocument())
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        intent = TargetFinder.Resolve(tr, doc.Database, text);
                        tr.Commit();
                    }
                    if (intent.Confidence <= 0.1)
                        return "";   // nothing structured recognized — plain chat
                    if (intent.TargetPoints.Count > 0)
                        DryRunHighlight.Show(intent.TargetPoints);
                    return "\nTARGET FINDER DRY-RUN (deterministic resolver — NO changes were made"
                         + (intent.TargetPoints.Count > 0 ? "; targets are highlighted in the drawing" : "")
                         + "):\n" + intent.Report + "\nResolvedIntent: " + intent.ToJson() + "\n";
                }
                catch { return ""; }
            });
        }

        // ---- C# -> JS ----

        private static void PushStatus()
        {
            bool ok = LlmAuth.CredentialsAvailable(out string err);
            Push(new JsonObject
            {
                ["type"] = "status",
                ["provider"] = LlmAuth.ProviderName,
                ["model"] = LlmClient.Model,
                ["credentials_ok"] = ok,
                ["credentials_error"] = ok ? string.Empty : err,
            });
        }

        /// <summary>Push an event into the page. Safe from any thread — marshals to the UI
        /// thread that owns the WebView2 control.</summary>
        private static void Push(JsonObject evt)
        {
            WebView2? view = webView;
            if (view == null)
                return;
            string js = "window.onBridge(" + evt.ToJsonString() + ")";
            try
            {
                if (view.InvokeRequired)
                    view.BeginInvoke((Action)(() => { _ = view.CoreWebView2?.ExecuteScriptAsync(js); }));
                else
                    _ = view.CoreWebView2?.ExecuteScriptAsync(js);
            }
            catch { /* palette closing mid-stream */ }
        }

        private static void Msg(string s)
        {
            try { AcadApp.DocumentManager.MdiActiveDocument?.Editor.WriteMessage("\n" + s); }
            catch { }
        }
    }
}
