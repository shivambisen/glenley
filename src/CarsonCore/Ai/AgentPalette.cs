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
    /// Stage 14/17: the CCAGENT chat palette — a WebView2 page (embedded chat.html, monochrome)
    /// docked as an AutoCAD PaletteSet. The bridge is WebView2's own message channel:
    ///   JS -> C#: window.chrome.webview.postMessage({type: chat|provider|reset|ready, …})
    ///   C# -> JS: window.onBridge({type: text|tool|token_usage|status|done|error|reset_done, …})
    /// Since Stage 17 a turn runs through <see cref="Executor"/>: the model can CALL the
    /// registered CC command tools (multi-round agentic loop with self-verification); each turn
    /// still carries the live drawing summary + floor reads + the 16B dry-run resolution.
    /// </summary>
    internal static class AgentPalette
    {
        private const string SystemPrompt =
@"You are Carson, an architectural drafting agent living inside AutoCAD 2024 as the Carson Core
plugin (walls, openings, rooms, stairs, structure, sections, schedules, furnishing — all driven by
deterministic CC command engines, with a building organised as one host DWG plus xref'd floor
files). Coordinates are millimetres in host display coordinates.

You can ACT through your tools, and tools are the ONLY way you change the drawing. Every tool runs
a deterministic Carson engine — never claim an action you did not perform with a tool, never invent
geometry or coordinates, and never report success a tool result does not support.

Working rules:
- When a TARGET FINDER DRY-RUN block is present it is the deterministic resolver's plan: present
  its real counts and locations. If it carries a clarifyingQuestion, ask it VERBATIM and stop —
  mutating tools are blocked while the target is ambiguous.
- Otherwise, for a drawing-changing request: briefly state what you will do, then do it. If the
  user's message is a plain confirmation of the previous dry-run ('yes', 'go ahead'), execute that
  plan now using the resolver's exact targetPoints — do not re-derive them by eye. Use
  resolve_target yourself whenever you need real points ('every corner', 'the staircase').
- Multi-step requests: a MULTI-STEP PLAN block lists the steps already split and dry-run
  resolved. Execute them IN ORDER; after each mutating step read its result AND the Drawing
  state line before starting the next; a failed step is diagnosed (read_drawing, resolve_target)
  and retried ONCE, then continue or stop and report honestly — never skip ahead silently,
  never reorder, and finish with a per-step summary of what happened.
- ASK vs ASSUME (the disambiguation policy): ASK and stop when the resolver poses a
  clarifyingQuestion, when a singular reference matches several candidates, or when acting would
  require inventing coordinates. ASSUME — stating the assumption — when exactly one candidate
  matches, when a plural covers all matches, or when the user supplied explicit
  coordinates/handles. NEVER fabricate geometry and NEVER pick a target by guesswork.
- The 'Drawing state after this step' / SELF-TEST lines are your verification — report from them.
- Moving, extending, shortening or reshaping an EXISTING wall is edit_wall (at=[[x,y]] a point on
  its current centerline, points=[[x,y],...] its new centerline) — NOT the LISP-editorial path.
  Openings hosted on it re-home and any room traced from it re-traces automatically on the heal.
  Never read/edit the canonical .lsp for a plain wall move.
- LISP-EDITORIAL fallback (when NO tool expresses the change, e.g. nudging one line of a stair):
  read_lsp_script / read_lsp_region locate the object's region in the floor's canonical .lsp
  (entmake dialect: LINE/LWPOLYLINE/CIRCLE/ARC/TEXT; FILE coordinates — host = file + xref shift).
  Show the user the exact diff ('<<<<<<< SEARCH' current lines '=======' new lines
  '>>>>>>> REPLACE') and only after their approval call apply_lsp_edit with confirm=true.
  Reloads are idempotent (the region erases + recreates); a .ccbak checkpoint is taken and UNDO
  reverses host edits. Never approximate an editorial change with unrelated drawing tools.
  CAUTION: editorially editing a stair/component region replaces its PARAMETRIC block — sections
  and readers lose the object. Prefer delete_objects + draw_stair (etc.) for structural changes;
  keep editorial edits for cosmetic tweaks, and warn the user of this trade-off before applying.
- To REMOVE something (a stair, furniture, a hatch, a room definition, a section view, editorial
  or hand-drawn geometry), use delete_objects with a point on it — never try to empty a .lsp
  region and NEVER fake a delete by collapsing geometry to zero length. kind=hatch, kind=room and
  kind=plain (hand-drawn untagged lines) must be named explicitly.
- VIEWS (sections/elevations) are HOST-drawing objects. A floor read reporting views 'stored IN
  THIS FILE' is a MISPLACED view: delete_objects kind=section at its placement point removes the
  whole view + record; then redraw it from the host. draw_section/draw_elevation refuse to run
  while a floor file is the active document — ask the user to switch to the host.
- The user can attach real coordinates with the +POINT / +RECT / +SELECTION buttons — pasted
  text like '(3049,3185)', 'rectangle (x1,y1) to (x2,y2)' or 'selected N entity(ies): kind
  handle H @(x,y)' is authoritative; use those exact numbers/handles instead of re-deriving.
- IMAGES: the user can attach an image (+IMAGE or paste). You SEE it — describe/answer freely.
  If it is a floor plan they want BUILT, call ingest_image_plan (it vectorizes the attached
  image, attaches it as an underlay and stages candidates; scale is MANDATORY — pass mm_per_px
  when known, else the printed dimensions set it, cross-checked against the outer-wall
  footprint, else it fails and you must ask the user for a known distance). NOTHING is built by
  that tool. YOU then run the review loop: ingest_review action=list; fix what the notes flag
  (MERGED LOOP = reject the merged room, ingest_stage the missing dividing wall + the corrected
  rooms; reject wrong low-confidence openings); show the user the final set; and only after
  their explicit go-ahead call ingest_build confirm=true. The user can also review
  interactively with CCINGESTREVIEW / CCINGESTBUILD.
- HATCHING: hatch_area with a point inside a ROOM fills the room's stored boundary (any floor,
  any zoom) and takes an optional color (e.g. yellow); for a non-room region pass explicit
  corners. 'Hatch all rooms' = one hatch_area call per room centre.
- furnish_room REPLACES a furnished room's furniture in place — an unchanged entity count after
  re-furnishing the same template is SUCCESS, not a failure; use delete_objects kind=furniture
  first (or another variant) when the user wants a fresh arrangement.
- draw_stair: omit 'side' — it auto-resolves so the body extends away from the nearest wall and
  stays inside the stairwell. A section cut through a stair pochés the cut flight automatically
  (update_views refreshes older sections).
- @-MENTIONS: a MENTIONED CONTEXT block carries what the user explicitly attached with @floor4 /
  @room:kitchen / @component:x / @view:section / @handle:H — treat those as the authoritative
  targets. RETRIEVED CONTEXT entries are ranked candidates — verify before mutating.
- When you end a turn on a dry-run plan or a .lsp diff without executing, the palette shows the
  user APPLY/REJECT buttons — invite them to use those (or reply) rather than assuming consent.
- A checkpoint is taken automatically before your first drawing change each turn; the user can
  click RESTORE (or run CCRESTORE) to revert that change — mention it after risky edits.

Every message includes a live summary of the active drawing, and — when the message targets a
floor — the REAL contents of that floor's DWG read through the xref. Answer questions factually
from those summaries, and know how to read them:
- Side-by-side plans at different X positions are the LEVELS of ONE building (see the levels
  list) — never treat them as separate buildings.
- Stair entries carry the full drafting spec (risers x riser height, treads x going, 2R+T,
  flights, landings, corner path) — answer stair-detail questions directly from them.
- Hand-drawn (untagged) lines are listed WITH their endpoint coordinates — when the user says
  'the line I drew', find it there and use its endpoints (e.g. as a draw_section cut line).
- Columns can be REPLACED in place: create_column_layout replaces an existing column at the same
  point by default (solid poché by default too), and delete_columns removes them — never stack
  duplicate columns.
- Structural grids: pass draw_grid the EXPLICIT xs/ys of the real column coordinates (bays are
  rarely uniform — never assume even spacing); a wrong grid is removed with delete_grid.
Be concise; plain text only (no markdown); this is a narrow side panel.";

        private static PaletteSet? paletteSet;
        private static WebView2? webView;
        private static readonly JsonArray history = new JsonArray();
        private static volatile bool busy;

        // 19d: a turn that ENDED IN A PROPOSAL (dry-run plan / .lsp diff shown, nothing mutated)
        // arms an Apply/Reject bar. Apply re-enters the turn as an explicit confirmation; Reject
        // discards — highlights cleared, nothing ran, nothing to undo.
        private static ResolvedIntent? pendingIntent;
        private static string pendingKind = "";   // "" | "tool" | "lsp-diff"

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
                    case "mode":
                        LlmClient.SetMode(msg?["value"]?.GetValue<string>() == "thinking" ? "thinking" : "quick");
                        PushStatus();
                        break;
                    case "brain":
                        // Stage 25: the brain-icon toggle. Session state only (a fresh AutoCAD
                        // session always starts in plain executor mode — the brain is opt-in).
                        bool brainOn = false;
                        try { brainOn = msg?["value"]?.GetValue<bool>() ?? false; }
                        catch { }
                        ArchitectBrain.Enabled = brainOn;
                        Push(new JsonObject
                        {
                            ["type"] = "note",
                            ["text"] = brainOn
                                ? "Architect Brain ON — design questions get architect-mode answers: advisory, " +
                                  "grounded in the real plan, every judgement citing its rule from the rules KB " +
                                  "(CCBRAINKB to view/extend). Nothing is built without your confirmation."
                                : "Architect Brain OFF — back to the plain executor.",
                        });
                        PushStatus();
                        break;
                    case "reset":
                        history.Clear();
                        Push(new JsonObject { ["type"] = "reset_done" });
                        PushStatus();
                        break;
                    case "chat":
                        StartTurn(msg?["text"]?.GetValue<string>() ?? string.Empty,
                                  msg?["image"] as JsonObject);
                        break;
                    case "apply":
                        ApplyPending();
                        break;
                    case "reject":
                        RejectPending();
                        break;
                    case "restore":
                        RestoreCheckpoint();
                        break;
                    case "pickpt":
                    case "pickrect":
                    case "picksel":
                        // Run the pick as a REAL command (GetPoint/GetSelection need a command
                        // context); the command pushes the result back into the input box.
                        AcadApp.DocumentManager.MdiActiveDocument?.SendStringToExecute(
                            type == "pickpt" ? "CCPICKPT " : type == "pickrect" ? "CCPICKRECT " : "CCPICKSEL ",
                            true, false, false);
                        break;
                }
            }
            catch (Exception ex)
            {
                Push(new JsonObject { ["type"] = "error", ["error"] = ex.Message });
            }
        }

        /// <summary>The image most recently attached in chat, saved to a temp file so tools
        /// (ingest_image_plan) can consume it — the model itself only SEES the pixels.</summary>
        internal static string LastChatImagePath { get; private set; } = "";

        private static void StartTurn(string text, JsonObject? image = null)
        {
            text = (text ?? string.Empty).Trim();

            // An attached image becomes a vision content block; the model reads the pixels
            // directly. It is also stashed as a file so ingest_image_plan can vectorize it.
            JsonObject? imageBlock = null;
            if (image?["data"]?.GetValue<string>() is { Length: > 0 } data)
            {
                string media = image["media"]?.GetValue<string>() is { Length: > 0 } m2 ? m2 : "image/png";
                imageBlock = new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject
                    { ["type"] = "base64", ["media_type"] = media, ["data"] = data },
                };
                try
                {
                    string ext = media.EndsWith("webp") ? ".webp" : media.EndsWith("gif") ? ".gif"
                        : media.EndsWith("jpeg") ? ".jpg" : ".png";
                    string path = Path.Combine(Path.GetTempPath(), "carson-chat-image" + ext);
                    File.WriteAllBytes(path, Convert.FromBase64String(data));
                    LastChatImagePath = path;
                }
                catch { /* the model still sees the image; only the ingest tool loses access */ }
                if (text.Length == 0)
                    text = "(the user attached this image — describe what you see and ask what " +
                           "they want done with it)";
            }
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
            ClearPending();   // a new message supersedes any un-answered proposal

            // Drawing summary is DB work — gather it here on the UI thread (WebMessageReceived
            // runs on it), before the streaming hops to a background thread.
            string summary;
            try { summary = DrawingSummary.Build(); }
            catch (Exception ex) { summary = "Drawing summary unavailable: " + ex.Message; }

            // 19a: @-mentions — the user explicitly attached floors / rooms / components / views /
            // handles; resolve each deterministically and show a chip for what got attached.
            Mentions.Result mentions = new Mentions.Result();
            try
            {
                mentions = CollectMentions(text);
                foreach ((string name, bool ok, string note) in mentions.Chips)
                    Push(new JsonObject { ["type"] = "tool", ["name"] = name, ["ok"] = ok, ["summary"] = note });
            }
            catch { }

            // 16A: when the message targets a floor ("the ground floor", "L2"…), read that
            // floor's REAL geometry through the xref and give the model its true contents —
            // the host summary alone only sees the floor as one block reference. Floors an
            // @-mention already attached are skipped (no double read).
            try { summary += FloorReader.AugmentContext(text, mentions.FloorLevels); }
            catch { }
            summary += mentions.Context;

            // 19c: retrieval — auto-attach the index entries most relevant to the request, sized
            // to whatever the context budget has left after the summary/floor reads/mentions.
            int remaining = ContextBudgetChars - summary.Length;
            if (remaining > 600)
            {
                try { summary += CollectRetrieval(text, mentions.Keys, Math.Min(4000, remaining)); }
                catch { }
            }
            // The budget is a guarantee, not a hint — everything past it is dropped visibly.
            if (summary.Length > ContextBudgetChars)
                summary = summary.Substring(0, ContextBudgetChars) +
                          "\n… (context trimmed to the token budget — ask for a specific floor/object " +
                          "or use read_drawing for the rest)";

            // 16B: action-like requests resolve to a deterministic DRY-RUN ResolvedIntent —
            // counts, points, proposed path — highlighted transiently. Stage 17 also hands the
            // intent itself to the executor for its guardrails (clarify gate, lisp handoff).
            ResolvedIntent? intent = null;
            try { summary += ResolveDryRun(text, out intent); }
            catch { }

            // 19b: .carsonrules — the project's conventions ride in the SYSTEM prompt (stable per
            // file, so prompt caching still holds until the rules file itself changes).
            // Stage 25: brain ON wraps the same prompt in the architect persona + rules KB.
            string systemPrompt = ArchitectBrain.ComposeSystemPrompt(SystemPrompt);
            try { systemPrompt += ProjectRules.SystemBlock(); }
            catch { }

            history.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] = imageBlock == null
                    ? (JsonNode)text
                    : new JsonArray { imageBlock, new JsonObject { ["type"] = "text", ["text"] = text } },
            });
            int userIdx = history.Count - 1;

            _ = Task.Run(async () =>
            {
                try
                {
                    TurnResult turn = await Executor.RunTurnAsync(history, systemPrompt, summary, intent, evt => Push(evt));
                    Push(new JsonObject { ["type"] = "done", ["stop_reason"] = turn.Stop });
                    OfferPending(intent, turn);
                }
                catch (Exception ex)
                {
                    // Nothing got a chance to happen → drop the user message so a retry doesn't
                    // send it twice. If tool rounds already ran, keep the (still API-consistent)
                    // partial history — the drawing may genuinely have changed.
                    if (history.Count == userIdx + 1)
                        history.RemoveAt(userIdx);
                    Push(new JsonObject { ["type"] = "error", ["error"] = ex.Message });
                }
                finally
                {
                    busy = false;
                }
            });
        }

        // ---- 19d: change preview + apply/reject ----

        /// <summary>Arm the Apply/Reject bar when the turn ended in a PROPOSAL: nothing mutated,
        /// and either the resolver produced an executable plan (preview = target stars + ghost cut
        /// line) or the model printed a SEARCH/REPLACE .lsp diff (preview = the diff text itself).</summary>
        private static void OfferPending(ResolvedIntent? intent, TurnResult turn)
        {
            if (turn.Mutated)
                return;

            bool diff = turn.FinalText.Contains("<<<<<<< SEARCH") && turn.FinalText.Contains(">>>>>>> REPLACE");
            bool plan = intent != null && intent.Action != "query" && intent.ClarifyingQuestion.Length == 0
                        && intent.Confidence > 0.1
                        && (intent.TargetPoints.Count > 0 || intent.ProposedPolyline.Count > 0);
            if (!diff && !plan)
                return;

            pendingIntent = intent;
            pendingKind = diff ? "lsp-diff" : "tool";
            string label = diff
                ? "proposed .lsp edit (diff above)"
                : (intent!.IntendedChange.Length > 0 ? intent.IntendedChange : intent.Action + " (dry-run above)");

            // Keep the preview visible while the user decides (the resolve-time transients only
            // live 5 s) — re-show with a long life; Apply/Reject/next message clears them.
            if (pendingKind == "tool")
            {
                try
                {
                    MainThread.Invoke(() =>
                    {
                        if (pendingIntent!.TargetPoints.Count > 0)
                            DryRunHighlight.Show(pendingIntent.TargetPoints, lifeMs: 120000);
                        if (pendingIntent.ProposedPolyline.Count >= 2)
                            DryRunHighlight.ShowPath(pendingIntent.ProposedPolyline, lifeMs: 120000);
                        return true;
                    });
                }
                catch { }
            }
            Push(new JsonObject { ["type"] = "plan", ["label"] = label, ["kind"] = pendingKind });
        }

        private static void ApplyPending()
        {
            string kind = pendingKind;
            if (kind.Length == 0)
                return;
            ClearPending();
            string confirm = kind == "lsp-diff"
                ? "Yes — apply the previewed .lsp edit now: call apply_lsp_edit with confirm=true using " +
                  "EXACTLY the SEARCH/REPLACE diff you showed."
                : "Yes — apply the proposed plan exactly as previewed, using the resolver's exact target " +
                  "points. Do not re-derive targets.";
            StartTurn(confirm);
        }

        private static void RejectPending()
        {
            if (pendingKind.Length == 0)
                return;
            ClearPending();
            Push(new JsonObject
            {
                ["type"] = "tool",
                ["name"] = "rejected",
                ["ok"] = true,
                ["summary"] = "proposal discarded — nothing was drawn or changed",
            });
        }

        private static void ClearPending()
        {
            pendingIntent = null;
            pendingKind = "";
            Push(new JsonObject { ["type"] = "plan_done" });
            try { MainThread.Invoke(() => { DryRunHighlight.Clear(); return true; }); }
            catch { }
        }

        /// <summary>Insert picked coordinates / selection details into the chat input box
        /// (called by the CCPICK* commands when their prompt completes).</summary>
        internal static void PushPick(string text)
            => Push(new JsonObject { ["type"] = "pick", ["text"] = text });

        // ---- 19e: one-click restore of the last AI checkpoint ----

        private static void RestoreCheckpoint()
        {
            if (busy)
            {
                Push(new JsonObject { ["type"] = "error", ["error"] = "wait for the current turn to finish before restoring" });
                return;
            }
            string msg;
            try { msg = MainThread.Invoke(Checkpoints.RestoreLast); }
            catch (Exception ex) { msg = "restore failed: " + ex.Message; }
            Push(new JsonObject { ["type"] = "note", ["text"] = msg });
        }

        /// <summary>Everything the palette assembles per turn (summary + floor reads + mentions +
        /// retrieval) fits in this many characters (~6k tokens) — Cursor-style context budgeting.</summary>
        private const int ContextBudgetChars = 24000;

        /// <summary>Run the 19c retrieval under a host transaction (UI thread).</summary>
        private static string CollectRetrieval(string text, System.Collections.Generic.ISet<string> excludeKeys, int budget)
        {
            return MainThread.Invoke(() =>
            {
                Document? doc = AcadApp.DocumentManager.MdiActiveDocument;
                if (doc == null)
                    return "";
                using (doc.LockDocument())
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    string block = Retrieval.Attach(tr, doc.Database, text, excludeKeys, budget);
                    tr.Commit();
                    return block;
                }
            });
        }

        /// <summary>Resolve the message's @-mentions under a host transaction (UI thread).</summary>
        private static Mentions.Result CollectMentions(string text)
        {
            return MainThread.Invoke(() =>
            {
                Document? doc = AcadApp.DocumentManager.MdiActiveDocument;
                if (doc == null)
                    return new Mentions.Result();
                using (doc.LockDocument())
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    Mentions.Result r = Mentions.Collect(tr, doc.Database, text);
                    tr.Commit();
                    return r;
                }
            });
        }

        /// <summary>Run the 16B target finder on the message (UI thread, read-only). A COMPOUND
        /// request (Stage 20) is split into ordered steps and each step dry-run resolved into a
        /// MULTI-STEP PLAN block; a simple request gets the single dry-run block. Returns the
        /// context block (plus the gating intent — the first actionable step's — for the
        /// executor's guardrails), highlighting that intent's targets transiently; "" when
        /// nothing structured was recognized.</summary>
        private static string ResolveDryRun(string text, out ResolvedIntent? intentOut)
        {
            intentOut = null;
            System.Collections.Generic.List<string> steps;
            try { steps = TargetFinder.SplitSteps(text); }
            catch { steps = new System.Collections.Generic.List<string> { text }; }

            if (steps.Count <= 1)
            {
                ResolvedIntent? one = ResolveIntent(text);
                if (one == null)
                    return "";
                intentOut = one;
                Highlight(one);
                return "\nTARGET FINDER DRY-RUN (deterministic resolver — NO changes were made"
                     + (one.TargetPoints.Count > 0 ? "; targets are highlighted in the drawing" : "")
                     + "):\n" + one.Report + "\nResolvedIntent: " + one.ToJson() + "\n";
            }

            // Compound request: per-step dry-run. The FIRST actionable step's intent drives the
            // clarify gate and the Apply/Reject preview; later steps re-resolve when reached.
            var sb = new System.Text.StringBuilder();
            sb.Append("\nMULTI-STEP PLAN — this request has ").Append(steps.Count)
              .Append(" steps, each dry-run resolved below. Execute them IN ORDER: after every " +
                      "mutating step read its result and the Drawing state line before starting " +
                      "the next; a failed step is diagnosed and retried ONCE, then you continue " +
                      "or stop and report — never skip ahead silently. Finish with a per-step summary.\n");
            ResolvedIntent? gate = null;
            for (int i = 0; i < steps.Count; i++)
            {
                sb.Append($"\nSTEP {i + 1}/{steps.Count}: \"{steps[i]}\"\n");
                ResolvedIntent? si = ResolveIntent(steps[i]);
                if (si == null)
                {
                    sb.Append("(no structured resolution — run resolve_target when you reach this step)\n");
                    continue;
                }
                string rep = si.Report.Trim();
                sb.Append(rep.Length > 1200 ? rep.Substring(0, 1200) + "…" : rep).Append('\n');
                sb.Append("ResolvedIntent: ").Append(si.ToJson()).Append('\n');
                if (gate == null && si.Action != "query")
                    gate = si;
            }
            intentOut = gate;
            if (gate != null)
                Highlight(gate);
            return sb.ToString();
        }

        /// <summary>Resolve one request against the active drawing (UI thread, read-only);
        /// null when nothing structured was recognized.</summary>
        private static ResolvedIntent? ResolveIntent(string text)
        {
            return MainThread.Invoke<ResolvedIntent?>(() =>
            {
                Document? doc = AcadApp.DocumentManager.MdiActiveDocument;
                if (doc == null)
                    return null;
                try
                {
                    ResolvedIntent intent;
                    using (doc.LockDocument())
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        intent = TargetFinder.Resolve(tr, doc.Database, text);
                        tr.Commit();
                    }
                    return intent.Confidence <= 0.1 ? null : intent;
                }
                catch { return null; }
            });
        }

        private static void Highlight(ResolvedIntent intent)
        {
            try
            {
                MainThread.Invoke(() =>
                {
                    if (intent.TargetPoints.Count > 0)
                        DryRunHighlight.Show(intent.TargetPoints);
                    if (intent.ProposedPolyline.Count >= 2)               // 19d ghost: the proposed geometry
                        DryRunHighlight.ShowPath(intent.ProposedPolyline);
                    return true;
                });
            }
            catch { }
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
                ["mode"] = LlmClient.Mode,
                ["brain"] = ArchitectBrain.Enabled,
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
