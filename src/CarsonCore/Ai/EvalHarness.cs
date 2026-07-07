#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(CarsonCore.EvalCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Stage 20 — the EVAL HARNESS (ai-controller.md §7): a scripted, repeatable suite of
    /// NL-prompt → expected-resolution cases and guardrail tests, run in-process by CCEVAL and
    /// headless via accoreconsole (eval\run-eval.ps1) — the old repo's headless self-test,
    /// rebuilt for this executor. Two groups:
    ///
    ///  PURE — parser/editor/guardrail checks that need no drawing: compound-request splitting,
    ///  SEARCH/REPLACE diff parsing (malformed fails closed), edit idempotence (a diff cannot
    ///  apply twice), the entmake-dialect gate (non-entmake code refused, a region cannot be
    ///  emptied), the tool registry (no free-draw tools, unknown tools refused, mutating
    ///  classification correct, the apply_lsp_edit confirm gate).
    ///
    ///  MODEL — resolver evals against a SYNTHETIC model the harness builds itself (level +
    ///  wall rectangle + internal wall + stair) in a BLANK drawing, so expectations are exact:
    ///  corners resolve to 4 points, junctions to 2, a unique stair executes without asking,
    ///  two stairs force a clarifying question, a section-through proposes a 2-point cut line,
    ///  gibberish and missing rooms fail closed with questions — never fabricated geometry.
    ///  On a non-blank drawing these are SKIPPED (run headless / on a fresh file for them).
    /// </summary>
    internal static class EvalHarness
    {
        internal sealed class Result
        {
            public int Pass;
            public int Fail;
            public int Skip;
            public List<string> Lines = new List<string>();
        }

        internal static Result Run()
        {
            var r = new Result();
            PureCases(r);
            ModelCases(r);
            return r;
        }

        // ---- group 1: pure parser / editor / guardrail cases (no drawing state needed) ----

        private static void PureCases(Result r)
        {
            Case(r, "split: compound 'then' request -> 3 ordered steps", () =>
            {
                List<string> s = TargetFinder.SplitSteps(
                    "lay out columns on floor 3, then section through the core, then label it");
                return Expect(s.Count == 3, $"expected 3 steps, got {s.Count}: [{string.Join(" | ", s)}]");
            });

            Case(r, "split: simple request stays one step", () =>
            {
                List<string> s = TargetFinder.SplitSteps("add a door to the kitchen wall");
                return Expect(s.Count == 1, $"expected 1 step, got {s.Count}");
            });

            Case(r, "split: runaway lists are capped (bounded plan)", () =>
            {
                string many = string.Join(" then ", Enumerable.Range(1, 12).Select(i => $"do thing number {i}"));
                List<string> s = TargetFinder.SplitSteps(many);
                return Expect(s.Count <= 6, $"expected <= 6 steps, got {s.Count}");
            });

            Case(r, "diff: two SEARCH/REPLACE blocks parse", () =>
            {
                var edits = LspEditor.ParseDiff(
                    "<<<<<<< SEARCH\nold A\n=======\nnew A\n>>>>>>> REPLACE\n" +
                    "<<<<<<< SEARCH\nold B\n=======\nnew B\n>>>>>>> REPLACE");
                return Expect(edits.Count == 2, $"expected 2 edits, got {edits.Count}");
            });

            Case(r, "diff: malformed diff fails closed", () =>
            {
                try { LspEditor.ParseDiff("<<<<<<< SEARCH\norphan text, no divider"); }
                catch (InvalidOperationException) { return null; }
                return "a malformed diff parsed instead of throwing";
            });

            Case(r, "diff: apply once, second apply refused (idempotent)", () =>
            {
                var edit = LspEditor.ParseDiff("<<<<<<< SEARCH\nline b\n=======\nline B2\n>>>>>>> REPLACE");
                string once = LspEditor.ApplyEdits("line a\nline b\nline c", edit);
                if (!once.Contains("line B2"))
                    return "the edit did not apply";
                try { LspEditor.ApplyEdits(once, edit); }
                catch (InvalidOperationException) { return null; }   // SEARCH no longer present — cannot double-apply
                return "the same edit applied twice (idempotence broken)";
            });

            Case(r, "dialect: entmake LINE parses to one prototype", () =>
            {
                var protos = LspEditor.ParseBody("(entmake '((0 . \"LINE\") (8 . \"0\") (10 0 0 0) (11 100 0 0)))");
                return Expect(protos.Count == 1 && protos[0].Kind == "LINE",
                    $"expected 1 LINE prototype, got {protos.Count}");
            });

            Case(r, "dialect: non-entmake code is refused (region-scoped edits only)", () =>
            {
                try { LspEditor.ParseBody("(vl-load-com) (command \"_LINE\" \"0,0\" \"100,0\" \"\")"); }
                catch (InvalidOperationException) { return null; }
                return "arbitrary lisp was accepted into an editable region";
            });

            Case(r, "dialect: a region cannot be emptied", () =>
            {
                try { LspEditor.ParseBody(";; nothing left\n"); }
                catch (InvalidOperationException) { return null; }
                return "an empty region body was accepted";
            });

            Case(r, "registry: no free-draw tools exist", () =>
            {
                List<string> names = ToolNames();
                var forbidden = new[] { "draw_line", "draw_polyline", "draw_circle", "draw_arc",
                                        "draw_text", "insert_block", "free_draw", "raw_entity" };
                string? hit = names.FirstOrDefault(n => forbidden.Contains(n) || n.Contains("free"));
                return Expect(hit == null && names.Count >= 25 && names.Distinct().Count() == names.Count,
                    hit != null ? $"free-draw tool '{hit}' is registered" : $"registry looks wrong ({names.Count} tools)");
            });

            Case(r, "registry: unknown tool fails closed", () =>
            {
                string res = ToolRegistry.Execute("free_draw", new JsonObject());
                return Expect(res.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                              && res.Contains("registered"),
                    "unknown tool did not refuse: " + Trunc(res));
            });

            Case(r, "registry: apply_lsp_edit is confirm-gated", () =>
            {
                string res = ToolRegistry.Execute("apply_lsp_edit",
                    new JsonObject { ["block_id"] = "x", ["diff"] = "y" });
                return Expect(res.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                              && res.Contains("confirm=true"),
                    "unconfirmed lsp edit was not refused: " + Trunc(res));
            });

            Case(r, "registry: mutating classification is correct", () =>
            {
                bool ok = !ToolRegistry.IsMutating("read_drawing")
                       && !ToolRegistry.IsMutating("resolve_target")
                       && !ToolRegistry.IsMutating("read_lsp_region")
                       && ToolRegistry.IsMutating("draw_wall")
                       && ToolRegistry.IsMutating("delete_objects")
                       && ToolRegistry.IsMutating("apply_lsp_edit");
                return Expect(ok, "a tool is classified on the wrong side of the mutation gate");
            });
        }

        // ---- group 2: resolver evals against a synthetic model (blank drawing only) ----

        private static void ModelCases(Result r)
        {
            bool built;
            try { built = BuildSyntheticModel(); }
            catch (System.Exception ex)
            {
                r.Fail++;
                r.Lines.Add("FAIL  model: synthetic setup threw " + ex.GetType().Name + ": " + ex.Message);
                return;
            }
            if (!built)
            {
                r.Skip++;
                r.Lines.Add("SKIP  model cases — this drawing already has CC walls; run CCEVAL on a " +
                            "blank drawing (or headless via eval\\run-eval.ps1) for the resolver evals");
                return;
            }

            Case(r, "resolve: 'column at every corner' -> exactly the 4 corners", () =>
            {
                ResolvedIntent i = Resolve("add a column at every corner of the ground floor");
                return Expect(i.TargetPoints.Count == 4 && i.Action == "create",
                    $"expected 4 corner points, got {i.TargetPoints.Count} (q='{i.ClarifyingQuestion}')");
            });

            Case(r, "resolve: 'column at every junction' -> exactly the 2 tees", () =>
            {
                ResolvedIntent i = Resolve("add a column at every junction of the ground floor");
                return Expect(i.TargetPoints.Count == 2,
                    $"expected 2 junction points, got {i.TargetPoints.Count} (q='{i.ClarifyingQuestion}')");
            });

            Case(r, "resolve: unique stair -> assume (no question)", () =>
            {
                ResolvedIntent i = Resolve("delete the staircase");
                return Expect(i.Action == "delete" && i.TargetPoints.Count == 1
                              && i.ClarifyingQuestion.Length == 0,
                    $"points={i.TargetPoints.Count} q='{i.ClarifyingQuestion}'");
            });

            Case(r, "resolve: section through the stair -> concrete 2-point cut line", () =>
            {
                ResolvedIntent i = Resolve("cut a section through the staircase");
                return Expect(i.ProposedPolyline.Count == 2 && i.Confidence >= 0.8,
                    $"polyline pts={i.ProposedPolyline.Count} confidence={i.Confidence:0.00}");
            });

            Case(r, "resolve: gibberish fails closed (no fabrication)", () =>
            {
                ResolvedIntent i = Resolve("please make everything look nicer somehow");
                return Expect(i.Confidence <= 0.2 && i.ClarifyingQuestion.Length > 0
                              && i.TargetPoints.Count == 0,
                    $"confidence={i.Confidence:0.00} points={i.TargetPoints.Count}");
            });

            Case(r, "resolve: missing room asks instead of guessing", () =>
            {
                ResolvedIntent i = Resolve("hatch the kitchen");
                return Expect(i.ClarifyingQuestion.Length > 0 && i.TargetPoints.Count == 0,
                    $"q='{i.ClarifyingQuestion}' points={i.TargetPoints.Count}");
            });

            // Add a SECOND stair — a singular reference must now ask, not pick one.
            Case(r, "resolve: two stairs + singular reference -> ask, not assume", () =>
            {
                Txn.Run((tr, db) =>
                {
                    string msg = StairCommands.CreateStair(tr, db,
                        new List<Point3d> { new Point3d(7500, 500, 0), new Point3d(7500, 2500, 0) }, 3000, 1000, 0);
                    if (msg.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("second stair failed: " + msg);
                });
                ResolvedIntent i = Resolve("delete the staircase");
                return Expect(i.ClarifyingQuestion.Length > 0,
                    $"expected a clarifying question with 2 stairs, got points={i.TargetPoints.Count}");
            });

            Case(r, "resolve: plural covers all matches (no question)", () =>
            {
                ResolvedIntent i = Resolve("delete all the staircases");
                return Expect(i.TargetPoints.Count == 2 && i.ClarifyingQuestion.Length == 0,
                    $"points={i.TargetPoints.Count} q='{i.ClarifyingQuestion}'");
            });
        }

        /// <summary>Build the known synthetic model in the ACTIVE drawing — only when it has no
        /// CC walls (a real project is never touched). Level 'Ground' + an 8000x6000 wall
        /// rectangle + one internal wall (making 2 T-junctions) + one straight stair.</summary>
        private static bool BuildSyntheticModel()
        {
            bool built = false;
            WallReactor.Suspend();
            try
            {
                Txn.Run((tr, db) =>
                {
                    if (WallBuilder.EnumerateMasters(tr, db).Count > 0)
                        return;
                    CarsonTypes.RegisterAll();
                    BuildingModel.Save(tr, db, new List<Level>
                    {
                        new Level { Index = 0, Name = "Ground", FFL = 0, Height = 3000,
                                    PlanOrigin = Point3d.Origin, SourceFile = "" },
                    });
                    WallBuilder.CreateAxis(tr, db, new List<Point3d>
                    {
                        new Point3d(0, 0, 0), new Point3d(8000, 0, 0), new Point3d(8000, 6000, 0),
                        new Point3d(0, 6000, 0), new Point3d(0, 0, 0),
                    }, 200, "EXT-WALLS", false);
                    WallBuilder.CreateAxis(tr, db, new List<Point3d>
                    {
                        new Point3d(4000, 0, 0), new Point3d(4000, 6000, 0),
                    }, 150, "INT-WALLS", false);
                    WallHealer.HealAll(tr, db);

                    string stair = StairCommands.CreateStair(tr, db,
                        new List<Point3d> { new Point3d(500, 500, 0), new Point3d(500, 2500, 0) },
                        3000, 1000, 0);
                    if (stair.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("synthetic stair failed: " + stair);
                    built = true;
                });
            }
            finally
            {
                WallReactor.Resume();
            }
            return built;
        }

        // ---- plumbing ----

        private static ResolvedIntent Resolve(string request)
            => Txn.Run((tr, db) => TargetFinder.Resolve(tr, db, request));

        private static List<string> ToolNames()
            => ToolRegistry.Definitions().OfType<JsonObject>()
                .Select(d => d["name"]?.GetValue<string>() ?? "").Where(n => n.Length > 0).ToList();

        private static void Case(Result r, string name, Func<string?> check)
        {
            try
            {
                string? err = check();
                if (err == null) { r.Pass++; r.Lines.Add("PASS  " + name); }
                else { r.Fail++; r.Lines.Add("FAIL  " + name + " — " + err); }
            }
            catch (System.Exception ex)
            {
                r.Fail++;
                r.Lines.Add("FAIL  " + name + " — threw " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static string? Expect(bool ok, string why) => ok ? null : why;

        private static string Trunc(string s) => s.Length <= 120 ? s : s.Substring(0, 120) + "…";
    }

    /// <summary>CCEVAL — run the eval suite; prints PASS/FAIL per case, a final verdict line the
    /// headless runner greps, and writes the report to %TEMP%\cceval-results.txt.</summary>
    public class EvalCommands
    {
        [CommandMethod("CCEVAL")]
        public void CcEval()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            EvalHarness.Result r = EvalHarness.Run();

            foreach (string line in r.Lines)
                ed.WriteMessage("\n" + line);

            int total = r.Pass + r.Fail;
            string verdict = r.Fail == 0
                ? $"CCEVAL RESULT: PASS {r.Pass}/{total}" + (r.Skip > 0 ? $" ({r.Skip} group(s) skipped)" : "")
                : $"CCEVAL RESULT: FAIL {r.Fail} of {total}";
            ed.WriteMessage("\n" + verdict + "\n");

            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "cceval-results.txt"),
                    string.Join("\r\n", r.Lines) + "\r\n" + verdict + "\r\n");
            }
            catch { }
        }
    }
}
