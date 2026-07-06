#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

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
    internal static class Executor
    {
        private const int MaxRounds = 8;         // model↔tools iterations per user turn
        private const int MaxSelfTestRounds = 2; // extra rounds granted by the no-change gate

        /// <summary>Run one full palette turn (possibly many model/tool rounds). Appends every
        /// assistant + tool_result message to <paramref name="history"/> (kept API-consistent even
        /// on failure) and returns the final stop reason.</summary>
        internal static async Task<string> RunTurnAsync(JsonArray history, string systemPrompt,
            string contextBlock, ResolvedIntent? intent, Action<JsonObject> onEvent)
        {
            // GUARDRAIL — lisp-editorial handoff: never force-draw what the resolver says is an
            // editorial edit. No tools this turn; the model explains instead.
            bool lispHandoff = intent != null
                               && intent.ProposedPath == "lisp-editorial"
                               && intent.Action != "query"
                               && intent.Confidence > 0.1;
            if (lispHandoff)
            {
                contextBlock += "\nEXECUTOR: this request resolves to the LISP-editorial path, which is " +
                                "not built yet (Stage 18). Tools are disabled for this turn — tell the user " +
                                "plainly that this change type is not executable yet and what the dry-run found.";
                (JsonArray c, string stop) = await LlmClient.ChatTurnAsync(history, systemPrompt, contextBlock, onEvent);
                if (c.Count > 0)
                    history.Add(new JsonObject { ["role"] = "assistant", ["content"] = c });
                return stop;
            }

            // GUARDRAIL — ambiguity: while the intent still has a clarifying question, mutating
            // tools are refused (the model is told to ask the user and wait for the next turn).
            bool clarifyFirst = intent != null && intent.ClarifyingQuestion.Length > 0;

            int selfTests = 0;
            string finalStop = "end_turn";
            for (int round = 1; round <= MaxRounds; round++)
            {
                // Last round runs WITHOUT tools so the turn always ends in text for the user.
                JsonArray? tools = round < MaxRounds ? ToolRegistry.Definitions() : null;
                (JsonArray content, string stop) = await LlmClient.ChatTurnAsync(
                    history, systemPrompt, contextBlock, onEvent, tools);
                finalStop = stop;

                if (content.Count > 0)
                    history.Add(new JsonObject { ["role"] = "assistant", ["content"] = content });

                List<JsonObject> uses = content.OfType<JsonObject>()
                    .Where(b => b["type"]?.GetValue<string>() == "tool_use").ToList();
                if (stop != "tool_use" || uses.Count == 0)
                    break;

                bool anyMutating = uses.Any(u => ToolRegistry.IsMutating(Name(u)));
                string before = anyMutating ? Metrics() : "";

                var results = new JsonArray();
                bool anySucceeded = false;
                foreach (JsonObject use in uses)
                {
                    string name = Name(use);
                    JsonObject input = use["input"] as JsonObject ?? new JsonObject();

                    string result;
                    if (clarifyFirst && ToolRegistry.IsMutating(name))
                        result = "error: blocked — the target is still ambiguous: " + intent!.ClarifyingQuestion +
                                 " Ask the user to choose; execute in the next turn after they answer.";
                    else
                        result = SafeExecute(name, input);

                    bool isErr = result.TrimStart().StartsWith("error", StringComparison.OrdinalIgnoreCase);
                    if (!isErr)
                        anySucceeded = true;
                    onEvent(new JsonObject
                    {
                        ["type"] = "tool",
                        ["name"] = name,
                        ["ok"] = !isErr,
                        ["summary"] = Truncate(result, 180),
                    });
                    results.Add(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = use["id"]?.GetValue<string>() ?? "",
                        ["content"] = Truncate(result, 4000),
                        ["is_error"] = isErr,
                    });
                }

                // SELF-TEST gate: a mutating round after which the drawing counts are identical
                // means the request is NOT fulfilled — hand the problem back (bounded), and give
                // the model the real post-state so its final report is grounded either way.
                if (anyMutating && !clarifyFirst)
                {
                    string after = Metrics();
                    if (after == before && selfTests < MaxSelfTestRounds)
                    {
                        selfTests++;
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

                history.Add(new JsonObject { ["role"] = "user", ["content"] = results });
            }

            return finalStop;
        }

        private static string Name(JsonObject use) => use["name"]?.GetValue<string>() ?? "";

        /// <summary>Run one tool on the AutoCAD main thread, converting ANY exception into an
        /// "error: …" result instead of letting it kill the turn (old repo's SafeExecuteTool).
        /// The agent reads the error and recovers; the user never sees a dead chat.</summary>
        private static string SafeExecute(string name, JsonObject input)
        {
            try
            {
                return MainThread.Invoke(() =>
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
                });
            }
            catch (Exception ex)
            {
                return "error: main-thread execution failed: " + ex.Message;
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
                        sb.Append($" | {m.FileName}: w{m.Walls.Count} o{m.Openings.Count} r{m.Rooms.Count} " +
                                  $"st{m.Stairs.Count} c{m.Columns.Count} strc{m.Structs.Count} f{m.Components.Count}");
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

        private static string Truncate(string s, int max)
            => string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max) + "…";
    }
}
