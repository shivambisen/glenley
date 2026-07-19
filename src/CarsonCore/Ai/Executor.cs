#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Stage 17 — the executor brain (ai-controller.md §5 TOOL-CALL path, §7 verify loop). One
    /// palette turn is now an AGENTIC LOOP: the model streams a reply; every tool_use block is
    /// executed against the <see cref="ToolRegistry"/> (deterministic CC engines only), the
    /// results go back as tool_result blocks, and the model continues — multi-step — until it
    /// stops calling tools or the round cap is hit.
    ///
    /// Safety rails (the old repo's lessons, kept):
    ///  - SafeExecute: a tool runs on the AutoCAD main thread; ANY exception becomes an
    ///    "error: …" tool_result the loop recovers from — one buggy tool never kills the turn.
    ///  - SELF-TEST gate: after a mutating round, the drawing is re-counted; "nothing changed"
    ///    is handed back as a problem to fix (bounded rounds), never reported as success.
    ///  - Clarify gate: while the resolver's intent still carries a clarifying question, mutating
    ///    tools are blocked — the model must ask the user, not guess.
    ///  - LISP handoff: an intent whose proposedPath is lisp-editorial is Stage 18's job; the
    ///    turn runs WITHOUT tools so nothing can be force-drawn.
    /// </summary>
    /// <summary>What a palette turn actually did — the 19d preview gate decides from this whether
    /// the turn ENDED IN A PROPOSAL (nothing mutated + a plan/diff on the table → Apply/Reject).</summary>
    internal sealed class TurnResult
    {
        public string Stop = "end_turn";
        public bool Mutated;            // a mutating tool ran successfully this turn
        public string FinalText = "";   // the last assistant text (diff detection)
    }

    internal static class Executor
    {
        // Field fix — the flat 8-round cap silently killed whole-house design turns mid-plan
        // ("thinking mode just stops without performing anything"): a from-scratch layout needs
        // shell + partitions + doors + rooms + verification, and the cap fell in the middle with
        // no signal to anyone. Thinking turns start with a deeper budget, every round that makes
        // REAL progress (a successful mutating tool) earns one more up to a hard cap, and when
        // the budget still runs out mid-work the user is TOLD so they can say "continue" —
        // never a silent half-built plan again.
        private const int MaxRounds = 8;          // quick-mode base: routine draw/edit turns
        private const int MaxRoundsThinking = 14; // thinking mode: multi-step design work
        private const int HardRoundCap = 20;      // productive turns can earn up to here
        private const int MaxSelfTestRounds = 2;  // extra rounds granted by the no-change gate

        /// <summary>Run one full palette turn (possibly many model/tool rounds). Appends every
        /// assistant + tool_result message to <paramref name="history"/> (kept API-consistent even
        /// on failure) and returns what happened (stop reason, whether the drawing changed, the
        /// final text).</summary>
        internal static async Task<TurnResult> RunTurnAsync(JsonArray history, string systemPrompt,
            string contextBlock, ResolvedIntent? intent, Action<JsonObject> onEvent)
        {
            var turn = new TurnResult();
            // Self-heal first: an interrupted earlier turn (dropped stream, crash) may have left
            // tool_use blocks without their tool_result replies — the API 400s on EVERY later
            // message until they are answered. Patch synthetic error results in so the chat
            // recovers instead of staying bricked.
            RepairDanglingToolUses(history);

            // ROUTER (§5): tool-call first; a request the resolver routed OUTSIDE the tool
            // vocabulary goes down the Stage-18 LISP-EDITORIAL path — locate the region, show the
            // diff, confirm, apply. Tools stay enabled (the editorial path IS tools); the context
            // note steers the model onto the right flow instead of letting it force-draw.
            if (intent != null && intent.ProposedPath == "lisp-editorial"
                && intent.Action != "query" && intent.Confidence > 0.1)
            {
                contextBlock += "\nEXECUTOR ROUTER: no CC command expresses this change — use the LISP-" +
                                "EDITORIAL path: (1) read_lsp_script / read_lsp_region to locate the target's " +
                                "region in the canonical .lsp; (2) show the user the exact SEARCH/REPLACE diff " +
                                "and ask approval; (3) only then apply_lsp_edit with confirm=true. Region-scoped " +
                                "edits only — never approximate the change with unrelated drawing tools.";
            }

            // GUARDRAIL — ambiguity: while the intent still has a clarifying question, mutating
            // tools are refused (the model is told to ask the user and wait for the next turn).
            bool clarifyFirst = ClarifyGates(intent);

            int selfTests = 0;
            bool checkpointed = false;   // one restore point per turn, before its first mutation
            int budget = string.Equals(LlmClient.Mode, "thinking", StringComparison.OrdinalIgnoreCase)
                ? MaxRoundsThinking : MaxRounds;
            bool prevRoundHadTools = false;
            for (int round = 1; round <= budget; round++)
            {
                // Last round runs WITHOUT tools so the turn always ends in text for the user —
                // and if the model was still mid-work, say so instead of stopping silently.
                JsonArray? tools = round < budget ? ToolRegistry.Definitions() : null;
                if (tools == null && prevRoundHadTools)
                    onEvent(new JsonObject
                    {
                        ["type"] = "note",
                        ["text"] = "tool-round budget for this turn is used up — the work may be " +
                                   "unfinished; reply 'continue' to let it carry on from here",
                    });
                (JsonArray content, string stop) = await LlmClient.ChatTurnAsync(
                    history, systemPrompt, contextBlock, onEvent, tools);
                turn.Stop = stop;

                if (content.Count > 0)
                    history.Add(new JsonObject { ["role"] = "assistant", ["content"] = content });

                string textThisRound = string.Join("\n", content.OfType<JsonObject>()
                    .Where(b => b["type"]?.GetValue<string>() == "text")
                    .Select(b => b["text"]?.GetValue<string>() ?? ""));
                if (textThisRound.Trim().Length > 0)
                    turn.FinalText = textThisRound;

                // Execute whenever tool_use blocks EXIST — not only when stop == "tool_use". A
                // max_tokens truncation or a dropped stream can return completed tool_use blocks
                // under a different stop reason, and the API requires every one of them to be
                // answered by a tool_result in the next message; skipping them bricks the history.
                List<JsonObject> uses = content.OfType<JsonObject>()
                    .Where(b => b["type"]?.GetValue<string>() == "tool_use").ToList();
                if (uses.Count == 0)
                    break;
                prevRoundHadTools = true;

                bool anyMutating = uses.Any(u => ToolRegistry.IsMutating(Name(u)));
                // Staging tools mutate (an underlay may attach) but their SUCCESS often changes
                // no drawing count (a re-run reuses the underlay) — exempt them from the
                // "unchanged = unfulfilled" self-test, which cried wolf on a good re-staging.
                bool selfTestable = uses.Any(u => ToolRegistry.IsMutating(Name(u))
                                                  && !ToolRegistry.StagesOnly(Name(u)));

                // 19e: checkpoint BEFORE the turn's first mutation — floor-file snapshots + host
                // state, so the palette's RESTORE (or CCRESTORE) undoes this AI change as a unit.
                if (anyMutating && !clarifyFirst && !checkpointed)
                {
                    checkpointed = true;
                    string firstTool = uses.Select(Name).First(ToolRegistry.IsMutating);
                    string cpMsg;
                    try { cpMsg = MainThread.Invoke(() => Checkpoints.Take(firstTool)); }
                    catch (Exception ex) { cpMsg = "checkpoint failed: " + ex.Message; }
                    onEvent(new JsonObject { ["type"] = "note", ["text"] = cpMsg });
                }

                string before = anyMutating ? Metrics() : "";

                var results = new JsonArray();
                bool anySucceeded = false;
                bool mutatedThisRound = false;
                foreach (JsonObject use in uses)
                {
                    string name = Name(use);
                    JsonObject input = use["input"] as JsonObject ?? new JsonObject();

                    string result;
                    if (clarifyFirst && ToolRegistry.IsMutating(name))
                        result = "error: blocked — the target is still ambiguous: " + intent!.ClarifyingQuestion +
                                 " Either ask the user to choose, or run resolve_target with the missing detail " +
                                 "filled in — an unambiguous resolve_target unblocks execution within this turn.";
                    else
                        result = SafeExecute(name, input);

                    bool isErr = result.TrimStart().StartsWith("error", StringComparison.OrdinalIgnoreCase);

                    // The model resolved the ambiguity itself (a resolve_target that came back
                    // WITHOUT a clarifying question) — release the gate for the rest of the turn.
                    if (clarifyFirst && !isErr
                        && string.Equals(name, "resolve_target", StringComparison.OrdinalIgnoreCase)
                        && result.IndexOf("clarifyingQuestion", StringComparison.OrdinalIgnoreCase) < 0)
                        clarifyFirst = false;
                    if (!isErr)
                        anySucceeded = true;
                    if (!isErr && ToolRegistry.IsMutating(name))
                    {
                        turn.Mutated = true;
                        mutatedThisRound = true;
                    }
                    onEvent(new JsonObject
                    {
                        ["type"] = "tool",
                        ["name"] = name,
                        ["ok"] = !isErr,
                        ["summary"] = Truncate(result, 180),
                    });
                    // Generous cap: an .lsp region or a floor read must come back WHOLE — a
                    // truncated source is worse than a longer prompt (the model edits blind).
                    results.Add(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = use["id"]?.GetValue<string>() ?? "",
                        ["content"] = Truncate(result, 16000),
                        ["is_error"] = isErr,
                    });
                }

                // SELF-TEST gate: a mutating round after which the drawing counts are identical
                // means the request is NOT fulfilled — hand the problem back (bounded), and give
                // the model the real post-state so its final report is grounded either way.
                if (anyMutating && !clarifyFirst)
                {
                    string after = Metrics();
                    if (after == before && selfTestable && selfTests < MaxSelfTestRounds)
                    {
                        selfTests++;
                        onEvent(new JsonObject
                        {
                            ["type"] = "note",
                            ["text"] = "SELF-TEST: drawing unchanged after the tool call(s) — handed back for diagnosis",
                        });
                        results.Add(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = "SELF-TEST — the drawing did NOT change after your tool call(s) " +
                                       "(object counts identical). The request is not fulfilled; do not report " +
                                       "success. Diagnose first (read_drawing / resolve_target — the target may " +
                                       "be on another floor or the point off the wall), then retry with different " +
                                       "arguments or a different tool.",
                        });
                    }
                    else if (anySucceeded)
                    {
                        results.Add(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = "Drawing state after this step: " + after,
                        });
                    }
                }

                // Real progress earns another round (a from-scratch plan is many mutating steps);
                // wandering (read-only loops, errors) does not — the base budget bounds it.
                if (mutatedThisRound && budget < HardRoundCap)
                    budget++;

                history.Add(new JsonObject { ["role"] = "user", ["content"] = results });
            }

            return turn;
        }

        /// <summary>Whether the pre-resolved intent's clarifying question blocks mutating tools
        /// this turn. Only an AMBIGUOUS ACTION gates — a QUERY that came back "not found" is an
        /// ANSWER, not an ambiguity: the user's message merely mentioned an object type, and
        /// vetoing every mutating tool over it locked whole turns out of add_door/add_window in
        /// the field ("doors are located in the image" parsed as a door query → 0 doors → every
        /// placement blocked).</summary>
        internal static bool ClarifyGates(ResolvedIntent? intent)
            => intent != null && intent.ClarifyingQuestion.Length > 0
               && !string.Equals(intent.Action, "query", StringComparison.OrdinalIgnoreCase);

        private static string Name(JsonObject use) => use["name"]?.GetValue<string>() ?? "";

        /// <summary>Walk the history and answer any tool_use block that has no tool_result in the
        /// following user message (inserting that message when it is missing entirely) — the
        /// wire-format invariant the API enforces. Synthetic results are error-flagged so the
        /// model knows those calls never ran.</summary>
        private static void RepairDanglingToolUses(JsonArray history)
        {
            for (int i = 0; i < history.Count; i++)
            {
                if (!(history[i] is JsonObject msg)
                    || msg["role"]?.GetValue<string>() != "assistant"
                    || !(msg["content"] is JsonArray content))
                    continue;

                List<string> ids = content.OfType<JsonObject>()
                    .Where(b => b["type"]?.GetValue<string>() == "tool_use")
                    .Select(b => b["id"]?.GetValue<string>() ?? "")
                    .Where(id => id.Length > 0)
                    .ToList();
                if (ids.Count == 0)
                    continue;

                JsonArray? nextContent = null;
                if (i + 1 < history.Count
                    && history[i + 1] is JsonObject next
                    && next["role"]?.GetValue<string>() == "user"
                    && next["content"] is JsonArray arr)
                    nextContent = arr;

                var answered = new HashSet<string>(
                    (nextContent?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
                    .Where(b => b["type"]?.GetValue<string>() == "tool_result")
                    .Select(b => b["tool_use_id"]?.GetValue<string>() ?? ""));

                List<string> missing = ids.Where(id => !answered.Contains(id)).ToList();
                if (missing.Count == 0)
                    continue;

                if (nextContent != null)
                {
                    // tool_result blocks must lead the message.
                    int at = 0;
                    foreach (string id in missing)
                        nextContent.Insert(at++, LostResult(id));
                }
                else
                {
                    var patch = new JsonArray();
                    foreach (string id in missing)
                        patch.Add(LostResult(id));
                    history.Insert(i + 1, new JsonObject { ["role"] = "user", ["content"] = patch });
                }
            }
        }

        private static JsonObject LostResult(string id) => new JsonObject
        {
            ["type"] = "tool_result",
            ["tool_use_id"] = id,
            ["content"] = "error: the turn was interrupted before this tool could run — its result " +
                          "was lost. Re-run the tool if the action is still needed.",
            ["is_error"] = true,
        };

        /// <summary>Run one tool on the AutoCAD main thread, converting ANY exception into an
        /// "error: …" result instead of letting it kill the turn (old repo's SafeExecuteTool).
        /// The agent reads the error and recovers; the user never sees a dead chat.
        /// Tools flagged OffMainThread (a minutes-long remote step inside) run right here on the
        /// executor's background thread — they hop to the main thread themselves for each
        /// db-touching phase, so AutoCAD never freezes for the remote wait and the invoke's
        /// completion timeout cannot fire mid-tool.</summary>
        private static string SafeExecute(string name, JsonObject input)
        {
            try
            {
                if (ToolRegistry.OffMainThread(name))
                    return ExecuteGuarded(name, input);
                return MainThread.Invoke(() => ExecuteGuarded(name, input));
            }
            catch (Exception ex)
            {
                return "error: main-thread execution failed: " + ex.Message;
            }
        }

        private static string ExecuteGuarded(string name, JsonObject input)
        {
            try
            {
                return ToolRegistry.Execute(name, input);
            }
            catch (Exception ex)
            {
                Exception inner = ex.InnerException ?? ex;
                return $"error: the '{name}' tool crashed with {inner.GetType().Name}: {inner.Message} — " +
                       "do not retry it unchanged; try different arguments or another tool, or tell the " +
                       "user plainly what failed.";
            }
        }

        /// <summary>Countable drawing state for the self-test gate: raw host model-space entities
        /// (annotations, hatches, views land here) + per-floor CC object counts read through the
        /// same reader the AI uses + stored section views. Cheap, deterministic, and any real
        /// mutation moves at least one number.</summary>
        internal static string Metrics()
        {
            try
            {
                return MainThread.Invoke(() => Txn.Run((tr, db) =>
                {
                    var sb = new StringBuilder();

                    int hostEnts = 0;
                    var bt = (Autodesk.AutoCAD.DatabaseServices.BlockTable)
                        tr.GetObject(db.BlockTableId, Autodesk.AutoCAD.DatabaseServices.OpenMode.ForRead);
                    var ms = (Autodesk.AutoCAD.DatabaseServices.BlockTableRecord)tr.GetObject(
                        bt[Autodesk.AutoCAD.DatabaseServices.BlockTableRecord.ModelSpace],
                        Autodesk.AutoCAD.DatabaseServices.OpenMode.ForRead);
                    foreach (Autodesk.AutoCAD.DatabaseServices.ObjectId _ in ms)
                        hostEnts++;
                    sb.Append("host_entities=").Append(hostEnts);

                    List<FloorTarget> floors = FloorReader.All(tr, db);
                    if (floors.Count == 0)
                        floors.Add(new FloorTarget());   // non-project drawing → read the host itself
                    foreach (FloorTarget t in floors)
                    {
                        FloorModel m = FloorReader.Read(tr, db, t);
                        // PlainEntities included: grids/annotations land as untagged geometry —
                        // without it a successful grid draw read as "nothing changed". The geometry
                        // fingerprint included: counts alone LIED for pure moves — edit_wall keeps
                        // every count identical, so a successful wall move self-tested as "drawing
                        // unchanged" and the model was told its real edit failed (the field session
                        // then spiralled into delete/re-create churn chasing a count that could
                        // never move).
                        sb.Append($" | {m.FileName}: w{m.Walls.Count} o{m.Openings.Count} r{m.Rooms.Count} " +
                                  $"st{m.Stairs.Count} c{m.Columns.Count} strc{m.Structs.Count} f{m.Components.Count} " +
                                  $"p{m.PlainEntities} g{GeoFingerprint(m):x}");
                    }

                    sb.Append(" | views=").Append(SectionStore.LoadAll(tr, db).Count);
                    return sb.ToString();
                }));
            }
            catch (Exception ex)
            {
                return "metrics unavailable: " + ex.Message;
            }
        }

        /// <summary>Order-independent geometric fingerprint of a floor: every wall vertex (and
        /// width), opening centre, room corner, stair path point, column centre and component
        /// position/rotation folded into one number on a 0.1 mm grid. Pure over FloorModel so the
        /// self-test gate detects MOVES, not just count changes.</summary>
        internal static long GeoFingerprint(FloorModel m)
        {
            long h = 0;
            void Add(double x, double y)
            {
                unchecked
                {
                    long v = 1469598103934665603L;                      // FNV offset basis
                    v = (v ^ (long)Math.Round(x * 10.0)) * 1099511628211L;
                    v = (v ^ (long)Math.Round(y * 10.0)) * 1099511628211L;
                    h += v;   // summed, so enumeration order can never flip the fingerprint
                }
            }
            foreach (WallInfo w in m.Walls)
            {
                Add(w.Width, 1);
                foreach (Point3d p in w.Centerline) Add(p.X, p.Y);
            }
            foreach (OpeningInfo o in m.Openings) { Add(o.Center.X, o.Center.Y); Add(o.Width, 2); }
            foreach (RoomInfo r in m.Rooms)
                foreach (Point3d p in r.Boundary) Add(p.X, p.Y);
            foreach (StairInfo s in m.Stairs)
                foreach (Point3d p in s.Path) Add(p.X, p.Y);
            foreach (ColumnInfo c in m.Columns) Add(c.Center.X, c.Center.Y);
            foreach (ComponentInfo f in m.Components) { Add(f.Position.X, f.Position.Y); Add(f.Rotation * 1000.0, 3); }
            return h;
        }

        private static string Truncate(string s, int max)
            => string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max) + "…";
    }
}
