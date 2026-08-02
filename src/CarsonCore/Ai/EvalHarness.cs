#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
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
            IngestPureCases(r);
            TracePureCases(r);
            ImagePureCases(r);
            AdoptPureCases(r);
            BrainPureCases(r);
            CirculationPureCases(r);
            PlacementPureCases(r);
            LayoutPureCases(r);
            AdvisorPureCases(r);
            FieldFixPureCases(r);
            SheetCases(r);      // side databases + temp files only — needs no synthetic model
            SchedCases(r);      // side database only — schedule delete/move semantics
            bool synthetic = ModelCases(r);
            if (synthetic)
            {
                IngestBuildCases(r);     // all build at far offsets in the same throwaway drawing
                TraceBuildCase(r);
                AdoptBuildCase(r);
                IngestToolCases(r);
                CirculationBuildCase(r);
                AdvisorBuildCase(r);
                LayoutBuildCase(r);
                FurnitureFollowCase(r);
                DuplicateFurnitureCase(r);
                CopyObjectsCase(r);
                LayoutStairCase(r);
                FieldFixCases(r);   // LAST: detect_rooms fills every roomless loop in the drawing
            }
            else
            {
                r.Skip++;
                r.Lines.Add("SKIP  ingest/trace/adopt build cases — need the synthetic (blank-drawing) model");
            }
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

            Case(r, "registry: ask_user needs options; file/tab tools are headless-gated", () =>
            {
                string ask = ToolRegistry.Execute("ask_user",
                    new JsonObject { ["question"] = "Which room?" });
                string create = ToolRegistry.Execute("create_drawing", new JsonObject());
                string sw = ToolRegistry.Execute("switch_drawing",
                    new JsonObject { ["name"] = "zzz-not-a-tab" });
                return Expect(ask.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                              && ask.Contains("options")
                              && create.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                              && sw.StartsWith("error", StringComparison.OrdinalIgnoreCase),
                    $"ask='{Trunc(ask)}' create='{Trunc(create)}' switch='{Trunc(sw)}'");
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
                       && ToolRegistry.IsMutating("apply_lsp_edit")
                       && ToolRegistry.IsMutating("ingest_image_plan")   // attaches an underlay
                       && !ToolRegistry.IsMutating("ingest_review")      // session-only
                       && !ToolRegistry.IsMutating("ingest_stage")       // session-only
                       && ToolRegistry.IsMutating("ingest_build")        // materializes
                       && ToolRegistry.StagesOnly("ingest_image_plan")   // self-test exempt
                       && !ToolRegistry.StagesOnly("draw_wall")
                       && ToolRegistry.IsMutating("export_sheets")       // writes a file (checkpointed)
                       && ToolRegistry.StagesOnly("export_sheets")       // …but moves no drawing count
                       // Pure UI: classified mutating, the clarify gate blocked the very tool
                       // that asks the user, and every question tripped checkpoint + self-test.
                       && !ToolRegistry.IsMutating("ask_user")
                       // Stage 29: generate_layout only stages (session/overlay), critique_plan
                       // only reads — mutating classification would trip checkpoint + self-test.
                       && !ToolRegistry.IsMutating("generate_layout")
                       && !ToolRegistry.IsMutating("critique_plan");
                return Expect(ok, "a tool is classified on the wrong side of the mutation gate");
            });

            Case(r, "registry: the image tool runs OFF the main thread (vision must not freeze AutoCAD)", () =>
            {
                // Field failure: ingest_image_plan rode the executor's blanket MainThread.Invoke,
                // froze AutoCAD for the minutes-long vision call, hit the invoke's completion
                // timeout, and the abandoned job starved every following call.
                return Expect(ToolRegistry.OffMainThread("ingest_image_plan")
                              && !ToolRegistry.OffMainThread("draw_wall")
                              && !ToolRegistry.OffMainThread("read_drawing")
                              && ToolRegistry.IsMutating("ingest_image_plan"),
                    $"ingest_image_plan={ToolRegistry.OffMainThread("ingest_image_plan")} " +
                    $"draw_wall={ToolRegistry.OffMainThread("draw_wall")}");
            });

            Case(r, "executor gate: a query's 'not found' answer never blocks mutating tools", () =>
            {
                // Field failure: "doors are located in the image …" parsed as a door QUERY,
                // found none, and its clarifying question vetoed every add_door of the turn.
                var query = new ResolvedIntent
                { Action = "query", ClarifyingQuestion = "No door found in the searched floor(s)." };
                var del = new ResolvedIntent
                { Action = "delete", ClarifyingQuestion = "Which stair? [1] …; [2] …" };
                return Expect(!Executor.ClarifyGates(query) && Executor.ClarifyGates(del)
                              && !Executor.ClarifyGates(null),
                    $"query gates={Executor.ClarifyGates(query)} delete gates={Executor.ClarifyGates(del)}");
            });

            // -- stair path geometry: the folded (180° switchback) shape --

            var uPath = new List<Point3d>
            {
                new Point3d(0, 0, 0), new Point3d(0, 3000, 0),      // flight 1 up
                new Point3d(800, 3000, 0),                          // the landing shift
                new Point3d(800, 0, 0),                             // flight 2 folds back down
            };

            Case(r, "stair: folded path detected; corners become the walk centerline", () =>
            {
                var zPath = new List<Point3d>
                {
                    new Point3d(0, 0, 0), new Point3d(0, 2000, 0),
                    new Point3d(800, 2000, 0), new Point3d(800, 4000, 0),   // dog-leg, same direction
                };
                List<Point3d> uCl = StairPath.Centerline(uPath, 800, -1);
                List<Point3d> zCl = StairPath.Centerline(zPath, 800, -1);
                bool uVerbatim = uCl.Count == 4 && uCl[0].DistanceTo(uPath[0]) < 0.5
                                 && uCl[3].DistanceTo(uPath[3]) < 0.5;
                bool zOffset = zCl.Count == 4 && zCl[0].DistanceTo(zPath[0]) > 100;   // edge-offset applied
                return Expect(StairPath.IsFolded(uPath) && !StairPath.IsFolded(zPath)
                              && uVerbatim && zOffset,
                    $"folded(U)={StairPath.IsFolded(uPath)} folded(Z)={StairPath.IsFolded(zPath)} " +
                    $"uVerbatim={uVerbatim} zOffset={zOffset}");
            });

            Case(r, "stair: folded plan = 2 side-by-side flights, all treads placed, none crossing", () =>
            {
                List<Point3d> cl = StairPath.Centerline(uPath, 800, -1);
                List<StairSeg> segs = StairPath.Plan(cl, 267, 800, 16, RailMode.None, out int placed);
                List<int> flights = StairPath.FlightTreadCounts(cl, 267, 800, 16);
                // Treads split between the two anti-parallel legs; every drawn segment is finite.
                bool finite = segs.All(s => s.A.DistanceTo(s.B) > 0.4);
                return Expect(placed == 16 && flights.Count == 2 && flights.Sum() == 16 && finite,
                    $"placed={placed} flights=[{string.Join(",", flights)}] finite={finite}");
            });

            Case(r, "stair: a LONG stairwell still splits the folded treads EVENLY (8/8 first try)", () =>
            {
                // Field failure: legs of ~5 m fit all 16 treads in flight 1, so the greedy walk
                // starved flight 2 — the agent burned five draw/delete rounds hand-shrinking the
                // legs. Balanced placement packs half the treads on each leg against the turn.
                var longU = new List<Point3d>
                {
                    new Point3d(5000, 0, 0), new Point3d(0, 0, 0),          // flight 1: 5 m, west
                    new Point3d(0, 1500, 0),                                 // the landing shift
                    new Point3d(5000, 1500, 0),                              // flight 2 returns east
                };
                List<Point3d> cl = StairPath.Centerline(longU, 1000, -1);
                List<(Point3d C, Autodesk.AutoCAD.Geometry.Vector3d Dir)> treads =
                    StairPath.TreadPositions(cl, 267.1, 1000, 16);
                List<int> flights = StairPath.FlightTreadCounts(cl, 267.1, 1000, 16);
                return Expect(treads.Count == 16 && flights.Count == 2
                              && flights[0] == 8 && flights[1] == 8,
                    $"treads={treads.Count} flights=[{string.Join(",", flights)}]");
            });

            Case(r, "stair: overlapping return flight is refused with the fix", () =>
            {
                var tight = new List<Point3d>
                {
                    new Point3d(0, 0, 0), new Point3d(0, 3000, 0),
                    new Point3d(400, 3000, 0), new Point3d(400, 0, 0),   // 400 apart, width 800
                };
                var collapsed = new List<Point3d>
                {
                    new Point3d(0, 0, 0), new Point3d(0, 3000, 0), new Point3d(0, 0, 0),  // straight up + back
                };
                string tightErr = StairPath.ValidatePath(tight, 800);
                string collapsedErr = StairPath.ValidatePath(collapsed, 800);
                string okErr = StairPath.ValidatePath(uPath, 800);   // 800 apart at width 800 — exactly fits
                return Expect(tightErr != null && tightErr.Contains("at least")
                              && collapsedErr != null && okErr == null,
                    $"tight='{Trunc(tightErr ?? "")}' collapsed='{Trunc(collapsedErr ?? "")}' ok='{okErr}'");
            });
        }

        // ---- group 2: the Stage-21 ingest machinery, pure part (no drawing state) ----

        private static void IngestPureCases(Result r)
        {
            Case(r, "calibrate: two points + real distance -> factor", () =>
            {
                Calibration c = Calibration.FromDistance(5.0, 5000.0);   // 5 units are really 5 m
                if (Math.Abs(c.Factor - 1000.0) > 1e-9)
                    return $"expected factor 1000, got {c.Factor}";
                if (!Calibration.TryParseDistance("3.5m", out double m1) || Math.Abs(m1 - 3500) > 1e-9)
                    return "'3.5m' did not parse to 3500 mm";
                if (!Calibration.TryParseDistance("12ft", out double m2) || Math.Abs(m2 - 3657.6) > 0.01)
                    return "'12ft' did not parse to 3657.6 mm";
                return null;
            });

            Case(r, "calibrate: feet-and-inches parse deterministically (not via the LLM)", () =>
            {
                (string Txt, double Mm)[] want =
                {
                    ("27'-0\"", 8229.6), ("5'-4\"", 1625.6), ("12'-6\"", 3810.0),
                    ("8'", 2438.4), ("15'-9\"", 4800.6), ("6\"", 152.4), ("10'0\"", 3048.0),
                };
                foreach ((string txt, double mm) in want)
                {
                    if (!Calibration.TryParseDistance(txt, out double got) || Math.Abs(got - mm) > 0.1)
                        return $"'{txt}' parsed to {got:0.##} mm, expected {mm}";
                }
                // A bare number is metric mm, NOT feet; malformed inches (>=12) is rejected.
                if (!Calibration.TryParseDistance("3000", out double bare) || Math.Abs(bare - 3000) > 1e-9)
                    return "'3000' should be 3000 mm";
                if (Calibration.TryParseFeetInches("5'14\"", out _))
                    return "'5'14\"' (inches >= 12) should be rejected";
                return null;
            });

            Case(r, "classify: parallel face pair -> one wall with the measured width", () =>
            {
                var shapes = new List<SourceShape>
                {
                    IngLine("a", 0, 0, 5000, 0, "P-WALL"),
                    IngLine("b", 0, 230, 5000, 230, "P-WALL"),
                };
                CandidateModel m = IngestClassifier.Classify(shapes, new Calibration());
                Candidate w = m.Items.FirstOrDefault(c => c.Kind == CandidateKind.Wall);
                return Expect(m.Items.Count == 1 && w != null && Math.Abs(w.Width - 230) < 5
                              && w.Confidence >= 0.7 && w.SourceIds.Count == 2,
                    $"got {m.Items.Count} candidate(s), width {(w == null ? 0 : w.Width):0}");
            });

            Case(r, "classify: small square -> column, not a tiny wall", () =>
            {
                var sq = new SourceShape
                {
                    Id = "sq", Kind = "polyline", Layer = "P-COL", Closed = true,
                    Pts = { new Point3d(0, 0, 0), new Point3d(300, 0, 0),
                            new Point3d(300, 300, 0), new Point3d(0, 300, 0) },
                };
                CandidateModel m = IngestClassifier.Classify(
                    new List<SourceShape> { sq }, new Calibration());
                return Expect(m.Items.Count == 1 && m.Items[0].Kind == CandidateKind.Column
                              && m.Items[0].SizeA > 290 && m.Items[0].SizeA < 310,
                    $"got {m.Items.Count} candidate(s): " +
                    string.Join(",", m.Items.Select(c => c.Kind.ToString())));
            });

            Case(r, "classify: door swing arc + room label + sofa block", () =>
            {
                var shapes = new List<SourceShape>
                {
                    new SourceShape { Id = "arc", Kind = "arc", Layer = "P-DOOR",
                        Center = new Point3d(0, 0, 0), Radius = 900, SweepDeg = 90,
                        Pts = { new Point3d(900, 0, 0), new Point3d(0, 900, 0) } },
                    new SourceShape { Id = "txt", Kind = "text", Layer = "P-TXT", Text = "KITCHEN",
                        Pts = { new Point3d(2000, 2000, 0) }, Anchor = new Point3d(2000, 2000, 0) },
                    new SourceShape { Id = "blk", Kind = "block", Layer = "P-FURN", Text = "CC_SRC_SOFA",
                        Pts = { new Point3d(4000, 2000, 0) }, Anchor = new Point3d(4000, 2000, 0) },
                };
                CandidateModel m = IngestClassifier.Classify(shapes, new Calibration());
                Candidate door = m.Items.FirstOrDefault(c => c.Kind == CandidateKind.Opening);
                Candidate room = m.Items.FirstOrDefault(c => c.Kind == CandidateKind.Room);
                Candidate sofa = m.Items.FirstOrDefault(c => c.Kind == CandidateKind.Furniture);
                return Expect(m.Items.Count == 3
                              && door != null && door.Family == "door" && Math.Abs(door.Width - 900) < 1
                              && room != null && room.RoomType == "kitchen"
                              && sofa != null && sofa.Role == "sofa",
                    $"door={door != null} room={room?.RoomType} furn={sofa?.Role}");
            });

            Case(r, "classify: unknown squiggle is kept (unclassified, never dropped)", () =>
            {
                var zig = new SourceShape
                {
                    Id = "zig", Kind = "polyline", Layer = "P-MISC",
                    Pts = { new Point3d(0, 0, 0), new Point3d(200, 200, 0),
                            new Point3d(400, 0, 0), new Point3d(600, 300, 0) },
                };
                CandidateModel m = IngestClassifier.Classify(
                    new List<SourceShape> { zig }, new Calibration());
                return Expect(m.Items.Count == 0 && m.Unclassified.Count == 1
                              && m.Listing().Contains("unclassified — review"),
                    $"candidates={m.Items.Count} unclassified={m.Unclassified.Count}");
            });

            Case(r, "classify: calibration scales the heuristics (metres source)", () =>
            {
                // The same wall pair drawn in METRES: 0.23-unit gap = 230 mm at factor 1000.
                var shapes = new List<SourceShape>
                {
                    IngLine("a", 0, 0, 5, 0, "P-WALL"),
                    IngLine("b", 0, 0.23, 5, 0.23, "P-WALL"),
                };
                CandidateModel m = IngestClassifier.Classify(shapes,
                    Calibration.FromDistance(1.0, 1000.0));
                Candidate w = m.Items.FirstOrDefault(c => c.Kind == CandidateKind.Wall);
                return Expect(w != null && Math.Abs(w.Width - 0.23) < 0.005,
                    $"got {m.Items.Count} candidate(s) at factor 1000");
            });

            Case(r, "pipeline: rejected/pending candidates never reach the build plan", () =>
            {
                var m = new CandidateModel();
                Candidate wall = m.Add(CandidateKind.Wall);
                wall.Status = CandidateStatus.Accepted;
                m.Add(CandidateKind.Column).Status = CandidateStatus.Rejected;
                m.Add(CandidateKind.Furniture);   // stays pending
                List<Candidate> plan = IngestBuilder.Plan(m);
                return Expect(plan.Count == 1 && plan[0].Seq == wall.Seq,
                    $"plan has {plan.Count} item(s), expected only the accepted wall");
            });
        }

        private static SourceShape IngLine(string id, double x1, double y1, double x2, double y2,
                                           string layer)
            => new SourceShape
            {
                Id = id, Kind = "line", Layer = layer,
                Pts = { new Point3d(x1, y1, 0), new Point3d(x2, y2, 0) },
                Anchor = new Point3d((x1 + x2) / 2, (y1 + y2) / 2, 0),
            };

        // ---- group 3: the Stage-22 single-line reader, pure part ----

        /// <summary>An 8×6 m single-line shell + internal wall (all on one layer, no name hints),
        /// optionally with a door gap in the internal wall or extra label/dimension shapes.</summary>
        private static List<SourceShape> TraceRect(bool gap)
        {
            var s = new List<SourceShape>
            {
                IngLine("t1", 0, 0, 8000, 0, "P-SL"),
                IngLine("t2", 8000, 0, 8000, 6000, "P-SL"),
                IngLine("t3", 8000, 6000, 0, 6000, "P-SL"),
                IngLine("t4", 0, 6000, 0, 0, "P-SL"),
            };
            if (gap)
            {
                s.Add(IngLine("t5", 4000, 0, 4000, 2550, "P-SL"));
                s.Add(IngLine("t6", 4000, 3450, 4000, 6000, "P-SL"));
            }
            else
            {
                s.Add(IngLine("t5", 4000, 0, 4000, 6000, "P-SL"));
            }
            return s;
        }

        private static CandidateModel Trace(List<SourceShape> shapes, double extMm = 200,
                                            double intMm = 150)
            => IngestClassifier.Classify(shapes, new Calibration(),
                new IIngestRule[] { new SingleLineNetworkRule(extMm, intMm) });

        private static void TracePureCases(Result r)
        {
            Case(r, "trace: centerline rect + internal -> EXT/INT walls, two inset rooms", () =>
            {
                CandidateModel m = Trace(TraceRect(gap: false));
                List<Candidate> walls = m.Items.Where(c => c.Kind == CandidateKind.Wall).ToList();
                List<Candidate> rooms = m.Items.Where(c => c.Kind == CandidateKind.Room).ToList();
                int ext = walls.Count(w => w.Role == "EXT-WALLS" && Math.Abs(w.Width - 200) < 1);
                int inn = walls.Count(w => w.Role == "INT-WALLS" && Math.Abs(w.Width - 150) < 1);
                if (walls.Count != 5 || ext != 4 || inn != 1)
                    return $"expected 4 EXT + 1 INT walls, got {walls.Count} ({ext} ext, {inn} int)";
                // each room's inner boundary: (4000-100-75) x (6000-2x100) = 3825 x 5800 mm
                const double want = 3825.0 * 5800.0;
                if (rooms.Count != 2 || rooms.Any(c => Math.Abs(RoomGeometry.Area(c.Path) - want) > 0.4e6))
                    return $"expected 2 rooms of {want / 1e6:0.0} m2, got " +
                           string.Join(", ", rooms.Select(c => (RoomGeometry.Area(c.Path) / 1e6).ToString("0.0")));
                return null;
            });

            Case(r, "trace: gap in a centerline -> ONE continuous wall + a door there", () =>
            {
                CandidateModel m = Trace(TraceRect(gap: true));
                Candidate wall = m.Items.FirstOrDefault(c => c.Kind == CandidateKind.Wall
                    && c.Role == "INT-WALLS" && Math.Abs(WallBuilder.TotalLength(c.Path) - 6000) < 5);
                Candidate door = m.Items.FirstOrDefault(c => c.Kind == CandidateKind.Opening);
                return Expect(wall != null && door != null && door.Family == "door"
                              && Math.Abs(door.Width - 900) < 5
                              && Math.Abs(door.Center.X - 4000) < 5 && Math.Abs(door.Center.Y - 3000) < 5,
                    $"wall6000={wall != null} door={door != null} " +
                    $"w={(door == null ? 0 : door.Width):0} at " +
                    $"({(door == null ? 0 : door.Center.X):0},{(door == null ? 0 : door.Center.Y):0})");
            });

            Case(r, "trace: labels inside the loops name the rooms", () =>
            {
                List<SourceShape> shapes = TraceRect(gap: false);
                shapes.Add(new SourceShape { Id = "tx1", Kind = "text", Text = "KITCHEN",
                    Pts = { new Point3d(2000, 3000, 0) }, Anchor = new Point3d(2000, 3000, 0) });
                shapes.Add(new SourceShape { Id = "tx2", Kind = "text", Text = "BED ROOM",
                    Pts = { new Point3d(6000, 3000, 0) }, Anchor = new Point3d(6000, 3000, 0) });
                CandidateModel m = Trace(shapes);
                List<Candidate> rooms = m.Items.Where(c => c.Kind == CandidateKind.Room).ToList();
                return Expect(rooms.Count == 2
                              && rooms.Any(c => c.Name == "KITCHEN" && c.RoomType == "kitchen")
                              && rooms.Any(c => c.Name == "BED ROOM" && c.RoomType == "bedroom"),
                    string.Join(" | ", rooms.Select(c => $"{c.Name}:{c.RoomType}")));
            });

            Case(r, "trace: two labels in ONE loop -> MERGED LOOP flag (a wall is missing)", () =>
            {
                // Field failure: the stair hall merged into a giant 'Bed Room' loop that walled
                // off the circulation — several labels in one loop must flag, not name silently.
                List<SourceShape> shapes = TraceRect(gap: false);
                shapes.Add(new SourceShape { Id = "tx1", Kind = "text", Text = "KITCHEN",
                    Pts = { new Point3d(2000, 3000, 0) }, Anchor = new Point3d(2000, 3000, 0) });
                shapes.Add(new SourceShape { Id = "tx2", Kind = "text", Text = "BED ROOM",
                    Pts = { new Point3d(1500, 1500, 0) }, Anchor = new Point3d(1500, 1500, 0) });
                CandidateModel m = Trace(shapes);
                Candidate merged = m.Items.FirstOrDefault(c => c.Kind == CandidateKind.Room
                                                               && c.Name == "KITCHEN");
                string notes = string.Join(" ", m.Notes);
                return Expect(merged != null && merged.Confidence <= 0.5
                              && merged.Note.Contains("HOLDS 2 LABELS")
                              && notes.Contains("MERGED LOOP") && notes.Contains("BED ROOM"),
                    $"room={(merged == null ? "none" : merged.Note)} conf=" +
                    $"{(merged == null ? 0 : merged.Confidence):0.00} notes='{Trunc(notes)}'");
            });

            Case(r, "trace: dimensions verify segments; a thickness dim sets the wall width", () =>
            {
                List<SourceShape> shapes = TraceRect(gap: false);
                shapes.Add(new SourceShape { Id = "d1", Kind = "dimension", Measurement = 8000,
                    Pts = { new Point3d(0, 0, 0), new Point3d(8000, 0, 0) },
                    Anchor = new Point3d(4000, -800, 0) });
                shapes.Add(new SourceShape { Id = "d2", Kind = "dimension", Measurement = 6000,
                    Pts = { new Point3d(0, 0, 0), new Point3d(0, 6000, 0) },
                    Anchor = new Point3d(-800, 3000, 0) });
                shapes.Add(new SourceShape { Id = "d3", Kind = "dimension", Measurement = 230,
                    Pts = { new Point3d(3885, 3000, 0), new Point3d(4115, 3000, 0) },
                    Anchor = new Point3d(4000, 3000, 0) });
                CandidateModel m = Trace(shapes);
                Candidate inner = m.Items.FirstOrDefault(c => c.Kind == CandidateKind.Wall
                                                              && c.Role == "INT-WALLS");
                string notes = string.Join(" ", m.Notes);
                return Expect(inner != null && Math.Abs(inner.Width - 230) < 1
                              && notes.Contains("2/2") && notes.Contains("match"),
                    $"innerWidth={(inner == null ? 0 : inner.Width):0} notes='{Trunc(notes)}'");
            });
        }

        // ---- group 4: the Stage-23 image reader, deterministic part (canned vision replies) ----

        private static void ImagePureCases(Result r)
        {
            Case(r, "vision: canned reply parses; garbage fails closed", () =>
            {
                ImagePlan.PlanData d = ImagePlan.Parse(ImageSample.Json);
                if (d.Walls.Count != 6 || d.Openings.Count != 2 || d.Labels.Count != 2
                    || d.Dims.Count != 1 || d.Columns.Count != 1 || d.Furniture.Count != 1)
                    return $"parsed walls={d.Walls.Count} openings={d.Openings.Count} " +
                           $"labels={d.Labels.Count} dims={d.Dims.Count}";
                try { ImagePlan.Parse("the plan looks lovely, about 10m wide I think"); }
                catch (InvalidOperationException) { return null; }
                return "a prose reply was accepted as a plan (must fail closed)";
            });

            Case(r, "vision: a TRUNCATED reply (token cap mid-JSON) fails closed", () =>
            {
                string cut = ImageSample.Json.Substring(0, ImageSample.Json.Length / 2);
                try { ImagePlan.Parse(cut); }
                catch (System.Exception) { return null; }
                return "truncated JSON was accepted as a plan (must fail closed)";
            });

            Case(r, "vision: under/overshot corners snap onto the wall they meet (loops close)", () =>
            {
                // Field failure: a corner drawn a few px short never closed its loop (the room
                // vanished); one drawn a few px past poked a stub through the corner.
                var d = new ImagePlan.PlanData();
                d.Walls.Add(new ImagePlan.AiWall { X1 = 10, Y1 = 100, X2 = 207, Y2 = 100 });  // overshoots x=200 by 7
                d.Walls.Add(new ImagePlan.AiWall { X1 = 200, Y1 = 10, X2 = 200, Y2 = 95 });   // stops 5 short of y=100
                int moved = ImagePlan.ExtendToMeet(d, tolPx: 15.0);
                bool corner = Math.Abs(d.Walls[0].X2 - 200) < 1e-6 && Math.Abs(d.Walls[1].Y2 - 100) < 1e-6;
                return Expect(moved == 2 && corner,
                    $"moved={moved} h.X2={d.Walls[0].X2:0.#} v.Y2={d.Walls[1].Y2:0.#}");
            });

            Case(r, "vision: coverage report names the room labels that ended up outside every loop", () =>
            {
                ImagePlan.PlanData data = ImagePlan.Parse(ImageSample.Json);
                data.Labels.Add(new ImagePlan.AiLabel { X = 10, Y = 10, Text = "PUJA ROOM" });  // outside the plan
                var map = new ImagePlan.PxMap(Point3d.Origin, ImageSample.MmPerPx, ImageSample.ImageHpx);
                CandidateModel m = IngestClassifier.Classify(ImagePlan.ToShapes(data, map),
                    new Calibration { Factor = 1.0, Method = "image (canned)" },
                    new IIngestRule[] { new SingleLineNetworkRule(230, 115),
                                        new ImagePointsRule(data, map) });
                string missing = string.Join(" ", ImagePlan.CoverageNotes(data, map, m));
                CandidateModel ok = ClassifyCannedImage(ImageSample.Json);
                string full = string.Join(" ", ImagePlan.CoverageNotes(ImagePlan.Parse(ImageSample.Json),
                    new ImagePlan.PxMap(Point3d.Origin, ImageSample.MmPerPx, ImageSample.ImageHpx), ok));
                return Expect(missing.Contains("IMAGE COVERAGE") && missing.Contains("PUJA ROOM")
                              && missing.Contains("MISSING") && full.Contains("all 2 room label(s)"),
                    $"missing='{Trunc(missing)}' full='{Trunc(full)}'");
            });

            Case(r, "vision: a poisoned dims-median scale is CORRECTED by the outer-wall footprint", () =>
            {
                // Field failure: short-traced dimension endpoints inflated the median to
                // 38.1 mm/px and the 27'x40' plan staged at double size.
                var d = new ImagePlan.PlanData();
                d.Walls.Add(new ImagePlan.AiWall { X1 = 90, Y1 = 47, X2 = 470, Y2 = 47 });
                d.Walls.Add(new ImagePlan.AiWall { X1 = 470, Y1 = 47, X2 = 470, Y2 = 634 });
                d.Walls.Add(new ImagePlan.AiWall { X1 = 470, Y1 = 634, X2 = 90, Y2 = 634 });
                d.Walls.Add(new ImagePlan.AiWall { X1 = 90, Y1 = 634, X2 = 90, Y2 = 47 });
                d.Dims.Add(new ImagePlan.AiDim { X1 = 90, Y1 = 20, X2 = 470, Y2 = 20, Text = "27'" });
                d.Dims.Add(new ImagePlan.AiDim { X1 = 30, Y1 = 47, X2 = 30, Y2 = 634, Text = "40'" });
                bool corrected = ImagePlan.VerifyScale(d, 38.1, out double c1, out string n1);
                bool alsoFixed = ImagePlan.VerifyScale(d, 21.0, out double c2, out string n2);
                return Expect(corrected && Math.Abs(c1 - 21.2) < 0.7
                              && n1 != null && n1.Contains("SCALE CORRECTED")
                              && !alsoFixed && Math.Abs(c2 - 21.0) < 1e-9
                              && n2 != null && n2.Contains("verified"),
                    $"corrected={corrected} c1={c1:0.###} n1='{Trunc(n1 ?? "")}' " +
                    $"alsoFixed={alsoFixed} c2={c2:0.###}");
            });

            Case(r, "vision: wobbly near-axis walls are SQUARED; true diagonals kept + counted", () =>
            {
                // Field failure: a hand-wobbled 'vertical' stroke put its endpoints on two grid
                // lines and built as a diagonal wall through the bedroom.
                var d = new ImagePlan.PlanData();
                d.Walls.Add(new ImagePlan.AiWall { X1 = 100, Y1 = 0, X2 = 108, Y2 = 300 });  // ~1.5° wobble
                d.Walls.Add(new ImagePlan.AiWall { X1 = 0, Y1 = 0, X2 = 200, Y2 = 200 });    // real 45° diagonal
                int squared = ImagePlan.SquareWalls(d, out int diagonals);
                bool vertical = Math.Abs(d.Walls[0].X1 - 104) < 1e-6
                                && Math.Abs(d.Walls[0].X2 - 104) < 1e-6
                                && Math.Abs(d.Walls[0].Y2 - 300) < 1e-6;
                bool kept = Math.Abs(d.Walls[1].X2 - 200) < 1e-6 && Math.Abs(d.Walls[1].Y2 - 200) < 1e-6;
                return Expect(squared == 1 && diagonals == 1 && vertical && kept,
                    $"squared={squared} diagonals={diagonals} vertical={vertical} kept={kept}");
            });

            Case(r, "vision: canned plan -> walls/rooms/openings; wall matches printed dim", () =>
            {
                CandidateModel m = ClassifyCannedImage(ImageSample.Json);
                List<Candidate> walls = m.Items.Where(c => c.Kind == CandidateKind.Wall).ToList();
                List<Candidate> rooms = m.Items.Where(c => c.Kind == CandidateKind.Room).ToList();
                List<Candidate> opens = m.Items.Where(c => c.Kind == CandidateKind.Opening).ToList();
                string notes = string.Join(" ", m.Notes);

                // The bottom wall: 10 m run matching the printed 10000 mm dimension, its width
                // read off the image (20 px @ 10 mm/px = 200 mm, overriding the 230 default).
                Candidate bottom = walls.FirstOrDefault(c =>
                    Math.Abs(WallBuilder.TotalLength(c.Path) - 10000) < 20
                    && c.Note.Contains("thickness read off the image"));
                Candidate door = opens.FirstOrDefault(c => c.Family == "door");
                Candidate win = opens.FirstOrDefault(c => c.Family == "window");
                return Expect(walls.Count == 5
                              && bottom != null && Math.Abs(bottom.Width - 200) < 1
                              && rooms.Count == 2
                              && rooms.Any(c => c.Name == "KITCHEN" && c.RoomType == "kitchen")
                              && rooms.Any(c => c.Name == "BEDROOM" && c.RoomType == "bedroom")
                              && opens.Count == 2
                              && door != null && Math.Abs(door.Width - 900) < 5
                              && door.Note.Contains("confirmed by AI vision")
                              && win != null
                              && m.Items.Count(c => c.Kind == CandidateKind.Column) == 1
                              && m.Items.Any(c => c.Kind == CandidateKind.Furniture
                                                  && c.Role == "bed-double")
                              && notes.Contains("1/1") && notes.Contains("match"),
                    $"walls={walls.Count} bottomW={(bottom == null ? 0 : bottom.Width):0} " +
                    $"rooms=[{string.Join(",", rooms.Select(c => c.Name))}] opens={opens.Count} " +
                    $"notes='{Trunc(notes)}'");
            });

            Case(r, "vision: a printed dimension that contradicts the scale is flagged", () =>
            {
                CandidateModel m = ClassifyCannedImage(ImageSample.BadScaleJson);
                string notes = string.Join(" ", m.Notes);
                return Expect(notes.Contains("DIMENSION MISMATCH") && notes.Contains("8000"),
                    $"notes='{Trunc(notes)}'");
            });

            Case(r, "vision: scale is the MEDIAN of every printed dim (one bad label ignored)", () =>
            {
                var d = new ImagePlan.PlanData();
                d.Dims.Add(new ImagePlan.AiDim { X1 = 0, Y1 = 0, X2 = 100, Y2 = 0, Text = "1000" }); // 10.0
                d.Dims.Add(new ImagePlan.AiDim { X1 = 0, Y1 = 0, X2 = 200, Y2 = 0, Text = "2000" }); // 10.0
                d.Dims.Add(new ImagePlan.AiDim { X1 = 0, Y1 = 0, X2 = 100, Y2 = 0, Text = "5000" }); // 50.0 outlier
                if (!ImagePlan.EstimateScale(d, out double mmpx, out int agree, out int tot))
                    return "scale not estimated";
                return Expect(Math.Abs(mmpx - 10.0) < 1e-6 && tot == 3 && agree == 2,
                    $"mmpx={mmpx} agree={agree}/{tot}");
            });

            Case(r, "vision: skewed plan squared to a grid; printed dims set the spans (6000x4000)", () =>
            {
                ImagePlan.PlanData data = ImagePlan.Parse(ImageSample.SkewJson);
                var map = new ImagePlan.PxMap(Point3d.Origin, ImageSample.SkewMmPerPx, ImageSample.SkewHpx);
                List<string> notes = ImageCommands.InstallRectifier(map, data);
                CandidateModel m = IngestClassifier.Classify(ImagePlan.ToShapes(data, map),
                    new Calibration { Factor = 1.0, Method = "image (canned)" },
                    new IIngestRule[] { new SingleLineNetworkRule(230, 115), new ImagePointsRule(data, map) });
                m.Notes.InsertRange(0, notes);   // as the real command paths do

                List<Candidate> walls = m.Items.Where(c => c.Kind == CandidateKind.Wall).ToList();
                bool square = walls.Count > 0 && walls.All(w => w.Path.Count == 2
                    && (Math.Abs(w.Path[0].X - w.Path[1].X) < 1 || Math.Abs(w.Path[0].Y - w.Path[1].Y) < 1));
                var pts = walls.SelectMany(w => w.Path).ToList();
                double exX = pts.Max(p => p.X) - pts.Min(p => p.X);
                double exY = pts.Max(p => p.Y) - pts.Min(p => p.Y);
                Candidate room = m.Items.FirstOrDefault(c => c.Kind == CandidateKind.Room);
                string noteStr = string.Join(" ", m.Notes);
                return Expect(walls.Count == 4 && square
                              && Math.Abs(exX - 6000) < 5 && Math.Abs(exY - 4000) < 5
                              && room != null && room.Name == "STORE"
                              && noteStr.Contains("printed dimensions drive"),
                    $"walls={walls.Count} square={square} extX={exX:0} extY={exY:0} " +
                    $"room={(room == null ? "none" : room.Name)} notes='{Trunc(noteStr)}'");
            });

            Case(r, "vision: room boxes parse; written sizes parsed by the tool (feet-inches)", () =>
            {
                ImagePlan.PlanData d = ImagePlan.Parse(ImageSample.RoomsJson);
                if (d.Rooms.Count != 3 || d.Rooms[2].Name != "KITCHEN"
                    || d.Rooms[2].SizeText != "4000 x 3000")
                    return $"rooms={d.Rooms.Count}";
                if (!ImagePlan.TryParseSizePair("9'-4\" x 10'-6\"", out double a, out double b))
                    return "the feet-inches size pair did not parse";
                if (Math.Abs(a - 2844.8) > 0.5 || Math.Abs(b - 3200.4) > 0.5)
                    return $"a={a:0.#} b={b:0.#}";
                if (ImagePlan.TryParseSizePair("no size here", out _, out _))
                    return "garbage was accepted as a size pair (must fail closed)";
                return null;
            });

            Case(r, "vision: a wall the trace MISSED is drafted from the room box; door hole stays open", () =>
            {
                // The field failure: a busy sketch defeats the wall trace, rooms never close, and
                // the staged plan comes out unlike the photo — yet the sketch names every room.
                var d = new ImagePlan.PlanData();
                d.Walls.Add(new ImagePlan.AiWall { X1 = 100, Y1 = 100, X2 = 300, Y2 = 100 });
                d.Walls.Add(new ImagePlan.AiWall { X1 = 100, Y1 = 100, X2 = 100, Y2 = 400 });
                d.Walls.Add(new ImagePlan.AiWall { X1 = 300, Y1 = 100, X2 = 300, Y2 = 190 });
                d.Walls.Add(new ImagePlan.AiWall { X1 = 300, Y1 = 260, X2 = 300, Y2 = 400 });  // 70 px door hole above
                d.Rooms.Add(new ImagePlan.AiRoom { X1 = 100, Y1 = 100, X2 = 300, Y2 = 400, Name = "STORE" });
                int drafted = ImagePlan.SynthesizeWalls(d, 15.0, 50.0, 260.0, 50.0, out int tees);
                ImagePlan.AiWall sw = d.Walls.FirstOrDefault(w => w.Synth);
                bool bottom = sw != null && Math.Abs(sw.Y1 - 400) < 1e-6 && Math.Abs(sw.Y2 - 400) < 1e-6
                              && Math.Abs(Math.Min(sw.X1, sw.X2) - 100) < 1e-6
                              && Math.Abs(Math.Max(sw.X1, sw.X2) - 300) < 1e-6;
                return Expect(drafted == 1 && tees == 0 && d.Walls.Count == 5 && bottom,
                    $"drafted={drafted} tees={tees} walls={d.Walls.Count} bottom={bottom}");
            });

            Case(r, "vision: sloppy box edges snap/merge onto the real wall (no sliver rooms)", () =>
            {
                // Field failure: the vision box's edge sat a few hundred mm off the traced wall
                // (or off the neighbour room's shared edge), so a SECOND parallel wall was
                // drafted — overlapping walls and a 1.2 m² sliver "kitchen" fenced between them.
                var d = new ImagePlan.PlanData();
                d.Walls.Add(new ImagePlan.AiWall { X1 = 100, Y1 = 100, X2 = 500, Y2 = 100 });  // top
                d.Walls.Add(new ImagePlan.AiWall { X1 = 100, Y1 = 100, X2 = 100, Y2 = 400 });  // left
                d.Walls.Add(new ImagePlan.AiWall { X1 = 300, Y1 = 100, X2 = 300, Y2 = 400 });  // mid
                d.Walls.Add(new ImagePlan.AiWall { X1 = 500, Y1 = 100, X2 = 500, Y2 = 400 });  // right
                // Bottom wall missing; A's right edge reads 30 px off the mid wall, the two
                // bottom edges read 10 px apart (395 vs 405).
                d.Rooms.Add(new ImagePlan.AiRoom { X1 = 100, Y1 = 100, X2 = 330, Y2 = 395, Name = "A" });
                d.Rooms.Add(new ImagePlan.AiRoom { X1 = 330, Y1 = 100, X2 = 500, Y2 = 405, Name = "B" });
                int drafted = ImagePlan.SynthesizeWalls(d, 15.0, 50.0, 260.0, 50.0, out int tees);
                List<ImagePlan.AiWall> synth = d.Walls.Where(w => w.Synth).ToList();
                bool one = synth.Count == 1 && Math.Abs(synth[0].Y1 - 400) < 1e-6
                           && Math.Abs(Math.Min(synth[0].X1, synth[0].X2) - 100) < 1e-6
                           && Math.Abs(Math.Max(synth[0].X1, synth[0].X2) - 500) < 1e-6;
                bool snapped = Math.Abs(d.Rooms[0].X2 - 300) < 1e-6
                               && Math.Abs(d.Rooms[1].X1 - 300) < 1e-6;
                return Expect(drafted == 1 && tees == 0 && one && snapped,
                    $"drafted={drafted} tees={tees} synth={synth.Count} " +
                    $"A.X2={d.Rooms[0].X2:0.#} B.X1={d.Rooms[1].X1:0.#}");
            });

            Case(r, "vision: an unappliable written size is flagged BY NAME, not staged silently", () =>
            {
                // KITCHEN's box edge sits 550 mm off the real wall — beyond the snap, so the run
                // it implies is a SHADOW of the traced wall (suppressed, no sliver), and its
                // written 3500 mm cannot reach the grid: the dry run must say so by name.
                var data = new ImagePlan.PlanData();
                double[][] tw =
                {
                    new[] { 100.0, 100, 900, 100 }, new[] { 900.0, 100, 900, 700 },
                    new[] { 900.0, 700, 100, 700 }, new[] { 100.0, 700, 100, 100 },
                    new[] { 560.0, 100, 560, 700 },
                };
                foreach (double[] w in tw)
                    data.Walls.Add(new ImagePlan.AiWall { X1 = w[0], Y1 = w[1], X2 = w[2], Y2 = w[3] });
                data.Rooms.Add(new ImagePlan.AiRoom
                { X1 = 100, Y1 = 100, X2 = 505, Y2 = 700, Name = "KITCHEN", SizeText = "3500 x 6000" });
                data.Rooms.Add(new ImagePlan.AiRoom
                { X1 = 560, Y1 = 100, X2 = 900, Y2 = 700, Name = "HALL", SizeText = "3400 x 6000" });
                var map = new ImagePlan.PxMap(Point3d.Origin, 10.0, 800.0);
                List<string> notes = ImageCommands.InstallRectifier(map, data);
                CandidateModel m = IngestClassifier.Classify(ImagePlan.ToShapes(data, map),
                    new Calibration { Factor = 1.0, Method = "image (canned)" },
                    new IIngestRule[] { new SingleLineNetworkRule(230, 115),
                                        new ImagePointsRule(data, map) });
                int walls = m.Items.Count(c => c.Kind == CandidateKind.Wall);
                string noteStr = string.Join(" ", notes);
                return Expect(walls == 5   // the shadow run was suppressed — no duplicate wall
                              && noteStr.Contains("ROOM SIZE MISMATCH: 'KITCHEN'")
                              && !noteStr.Contains("'HALL'"),
                    $"walls={walls} notes='{Trunc(noteStr)}'");
            });

            Case(r, "vision: under-traced plan -> rooms recovered at their WRITTEN sizes, all named", () =>
            {
                // The trace misses the BED/KITCHEN wall and draws the interior wall 200 mm off;
                // the room boxes must draft the missing run, the written sizes must pull the wall
                // onto the true grid, and KITCHEN (named only by its box) must stay a named room.
                ImagePlan.PlanData data = ImagePlan.Parse(ImageSample.RoomsJson);
                var map = new ImagePlan.PxMap(Point3d.Origin, ImageSample.RoomsMmPerPx,
                                              ImageSample.RoomsHpx);
                List<string> notes = ImageCommands.InstallRectifier(map, data);
                CandidateModel m = IngestClassifier.Classify(ImagePlan.ToShapes(data, map),
                    new Calibration { Factor = 1.0, Method = "image (canned)" },
                    new IIngestRule[] { new SingleLineNetworkRule(230, 115),
                                        new ImagePointsRule(data, map) });
                m.Notes.InsertRange(0, notes);
                m.Notes.AddRange(ImagePlan.CoverageNotes(data, map, m));

                List<Candidate> walls = m.Items.Where(c => c.Kind == CandidateKind.Wall).ToList();
                List<Candidate> rooms = m.Items.Where(c => c.Kind == CandidateKind.Room).ToList();
                Candidate part = walls.FirstOrDefault(c => c.Path.Count >= 2
                    && c.Note.Contains("drafted from the room box")
                    && Math.Abs(c.Path[0].Y - 4000) < 5
                    && Math.Abs(WallBuilder.TotalLength(c.Path) - 4000) < 5);
                Candidate vert = walls.FirstOrDefault(c => c.Path.Count >= 2
                    && Math.Abs(c.Path[0].X - 5000) < 5
                    && Math.Abs(WallBuilder.TotalLength(c.Path) - 6000) < 5);
                Candidate door = m.Items.FirstOrDefault(c => c.Kind == CandidateKind.Opening
                                                             && c.Family == "door");
                string noteStr = string.Join(" ", m.Notes);
                return Expect(walls.Count == 6
                              && part != null && part.Confidence <= 0.65 + 1e-9
                              && vert != null   // the written 4000 pulled it off its drawn 5200
                              && rooms.Count == 3
                              && rooms.Any(c => c.Name == "LIVING")
                              && rooms.Any(c => c.Name == "BED ROOM")
                              && rooms.Any(c => c.Name == "KITCHEN")
                              && door != null && Math.Abs(door.Width - 900) < 5
                              && door.Note.Contains("AI vision")
                              && noteStr.Contains("DRAFTED")
                              && noteStr.Contains("room size(s) written on the plan")
                              && noteStr.Contains("all 3 room label(s)")
                              && !noteStr.Contains("MERGED LOOP"),
                    $"walls={walls.Count} part={(part == null ? "none" : "ok")} " +
                    $"vert={(vert == null ? "none" : "ok")} rooms=[{string.Join(",", rooms.Select(c => c.Name))}] " +
                    $"door={(door == null ? "none" : door.Width.ToString("0"))} notes='{Trunc(noteStr)}'");
            });

            Case(r, "door swing: leaf opens INTO the room; AI hint + corner hinge respected", () =>
            {
                Vector3d along = Vector3d.XAxis, across = new Vector3d(0, 1, 0);
                var center = new Point3d(3000, 3000, 0);
                const double w = 900;
                var roomAbove = new List<IList<Point3d>> { new List<Point3d> {
                    new Point3d(0, 3000, 0), new Point3d(6000, 3000, 0),
                    new Point3d(6000, 6000, 0), new Point3d(0, 6000, 0) } };
                var roomBelow = new List<IList<Point3d>> { new List<Point3d> {
                    new Point3d(0, 0, 0), new Point3d(6000, 0, 0),
                    new Point3d(6000, 3000, 0), new Point3d(0, 3000, 0) } };

                int hAbove = DoorSwing.Resolve(center, along, across, w, null, null, roomAbove, null);
                int hBelow = DoorSwing.Resolve(center, along, across, w, null, null, roomBelow, null);
                int hHint = DoorSwing.Resolve(center, along, across, w,
                    new Point3d(3000, 2000, 0), null, roomAbove, null);   // hint on the −Y side
                int hHinge = DoorSwing.Resolve(center, along, across, w, null, null, roomAbove,
                    new List<Point3d> { new Point3d(3450, 3000, 0) });    // corner by the +X jamb

                return Expect((hAbove & 2) == 0 && (hBelow & 2) != 0
                              && (hHint & 2) != 0 && (hHinge & 1) != 0,
                    $"above={hAbove} below={hBelow} hint={hHint} hinge={hHinge}");
            });

            Case(r, "single-line: a bare gap in an EXTERIOR wall reads as a window, not a door", () =>
            {
                var shapes = new List<SourceShape>
                {
                    IngLine("bl", 0, 0, 2500, 0, "P-SL"),
                    IngLine("br", 3500, 0, 6000, 0, "P-SL"),   // 1000 mm gap in the bottom (exterior) wall
                    IngLine("rt", 6000, 0, 6000, 4000, "P-SL"),
                    IngLine("tp", 6000, 4000, 0, 4000, "P-SL"),
                    IngLine("lf", 0, 4000, 0, 0, "P-SL"),
                };
                CandidateModel m = IngestClassifier.Classify(shapes, new Calibration(),
                    new IIngestRule[] { new SingleLineNetworkRule(230, 115) });
                Candidate op = m.Items.FirstOrDefault(c => c.Kind == CandidateKind.Opening);
                return Expect(op != null && op.Family == "window" && op.Note.Contains("exterior"),
                    $"opening={(op == null ? "none" : op.Family + " / " + op.Note)}");
            });
        }

        private static CandidateModel ClassifyCannedImage(string json)
        {
            ImagePlan.PlanData data = ImagePlan.Parse(json);
            var map = new ImagePlan.PxMap(Point3d.Origin, ImageSample.MmPerPx, ImageSample.ImageHpx);
            return IngestClassifier.Classify(ImagePlan.ToShapes(data, map),
                new Calibration { Factor = 1.0, Method = "image (canned)" },
                new IIngestRule[] { new SingleLineNetworkRule(230, 115),
                                    new ImagePointsRule(data, map) });
        }

        // ---- group 5: the Stage-24 DWG adopter, pure part (the vanilla double-line 2BHK) ----

        private static void AdoptPureCases(Result r)
        {
            Case(r, "adopt: double-line 2BHK -> merged walls at measured widths, EXT/INT by loops", () =>
            {
                CandidateModel m = AdoptCommands.Adopt(AdoptSample.Shapes(Point3d.Origin),
                                                       new Calibration());
                List<Candidate> walls = m.Items.Where(c => c.Kind == CandidateKind.Wall).ToList();
                int ext = walls.Count(w => w.Role == "EXT-WALLS" && Math.Abs(w.Width - 230) < 5);
                int inn = walls.Count(w => w.Role == "INT-WALLS" && Math.Abs(w.Width - 115) < 5);
                return Expect(walls.Count == 9 && ext == 4 && inn == 5,
                    $"walls={walls.Count} ext230={ext} int115={inn} " +
                    $"[{string.Join(" | ", walls.Select(w => $"{w.Role}:{w.Width:0}"))}]");
            });

            Case(r, "adopt: rooms named from labels, doors at the face gaps, column recovered", () =>
            {
                CandidateModel m = AdoptCommands.Adopt(AdoptSample.Shapes(Point3d.Origin),
                                                       new Calibration());
                List<Candidate> rooms = m.Items.Where(c => c.Kind == CandidateKind.Room).ToList();
                List<Candidate> doors = m.Items.Where(c => c.Kind == CandidateKind.Opening
                                                           && c.Family == "door").ToList();
                var wantNames = new[] { "LIVING", "KITCHEN", "BED ROOM", "MASTER BED", "TOILET" };
                bool named = wantNames.All(nm =>
                    rooms.Any(c => c.Name == nm && c.Path.Count >= 3));
                string notes = string.Join(" ", m.Notes);
                return Expect(rooms.Count == 5 && named && doors.Count == 4
                              && m.Items.Count(c => c.Kind == CandidateKind.Column) == 1
                              && notes.Contains("4/4") && notes.Contains("match")
                              && notes.Contains("layer map") && notes.Contains("A-WALL"),
                    $"rooms=[{string.Join(",", rooms.Select(c => c.Name))}] doors={doors.Count} " +
                    $"notes='{Trunc(notes)}'");
            });

            Case(r, "adopt: the unknown block is flagged for review, never dropped", () =>
            {
                CandidateModel m = AdoptCommands.Adopt(AdoptSample.Shapes(Point3d.Origin),
                                                       new Calibration());
                return Expect(m.Unclassified.Count == 1
                              && m.Unclassified[0].Text == "MYSTERY-01"
                              && m.Listing().Contains("unclassified — review"),
                    $"unclassified={m.Unclassified.Count} " +
                    $"[{string.Join(",", m.Unclassified.Select(s => s.Text))}]");
            });
        }

        // ---- group 6: resolver evals against a synthetic model (blank drawing only) ----

        private static bool ModelCases(Result r)
        {
            bool built;
            try { built = BuildSyntheticModel(); }
            catch (System.Exception ex)
            {
                r.Fail++;
                r.Lines.Add("FAIL  model: synthetic setup threw " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
            if (!built)
            {
                r.Skip++;
                r.Lines.Add("SKIP  model cases — this drawing already has CC walls; run CCEVAL on a " +
                            "blank drawing (or headless via eval\\run-eval.ps1) for the resolver evals");
                return false;
            }

            // FIELD REGRESSION — a user grip-editing the visible double-line wall FACE directly in
            // AutoCAD used to look like it worked, then get silently erased and redrawn from the
            // untouched AXIS centerline on the very next heal (FACE is fully derived) — every tool
            // kept reporting the pre-edit geometry with no error at all. EXT-WALLS/INT-WALLS are
            // now locked so that edit path is blocked outright; CENTERLINE (the true master) stays
            // editable. HealAll unlocks/relocks around its own regen (proven by ModelCases having
            // already run one heal above without throwing).
            Case(r, "layers: EXT/INT-WALLS locked after heal, CENTERLINE stays editable", () =>
            {
                bool extLocked = false, intLocked = false, centerlineLocked = true;
                Txn.Run((tr, db) =>
                {
                    var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                    extLocked = ((LayerTableRecord)tr.GetObject(lt["EXT-WALLS"], OpenMode.ForRead)).IsLocked;
                    intLocked = ((LayerTableRecord)tr.GetObject(lt["INT-WALLS"], OpenMode.ForRead)).IsLocked;
                    centerlineLocked = ((LayerTableRecord)tr.GetObject(lt["CENTERLINE"], OpenMode.ForRead)).IsLocked;
                });
                return Expect(extLocked && intLocked && !centerlineLocked,
                    $"EXT-WALLS locked={extLocked} INT-WALLS locked={intLocked} CENTERLINE locked={centerlineLocked}");
            });

            // FIELD REGRESSION — the room boundary (A-AREA, "the orange area line") sat close
            // enough to the wall centerline that it competed for grip-picks with the true editable
            // master, AND RoomBuilder.Refresh's re-trace after a wall heal used the view-dependent
            // Editor.TraceBoundary with no zoom-retry (unlike create_room/hatch_area), so a wall
            // move made off-screen silently kept redrawing the room's OLD boundary. A-AREA is now
            // locked (same reasoning as EXT/INT-WALLS above) and RoomBuilder.Draw unlocks/relocks
            // around its own regen — proven here by drawing a room and then erasing it via
            // delete_objects kind=room, which must still succeed despite the lock.
            Case(r, "layers: A-AREA locked after RoomBuilder.Draw; delete_objects still erases a room", () =>
            {
                var rec = new RoomRecord
                {
                    Id = Guid.NewGuid(),
                    Name = "Test",
                    Seed = new Point3d(300, 3500, 0),
                    Boundary = new List<Point3d>
                    {
                        new Point3d(100, 3000, 0), new Point3d(1500, 3000, 0),
                        new Point3d(1500, 4500, 0), new Point3d(100, 4500, 0),
                    },
                };
                Txn.Run((tr, db) =>
                {
                    RoomStore.Save(tr, db, rec);
                    RoomBuilder.Draw(tr, db, rec);
                });

                bool areaLocked = false;
                Txn.Run((tr, db) =>
                {
                    var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                    areaLocked = ((LayerTableRecord)tr.GetObject(lt[RoomBuilder.BoundaryLayer], OpenMode.ForRead)).IsLocked;
                });

                string del = ToolRegistry.Execute("delete_objects", new JsonObject
                {
                    ["points"] = new JsonArray { new JsonArray { 300.0, 3500.0 } },
                    ["kind"] = "room",
                });

                return Expect(areaLocked && !del.StartsWith("error", StringComparison.OrdinalIgnoreCase),
                    $"areaLocked={areaLocked} delete_result='{del}'");
            });

            // FIELD REGRESSION — a NON-PROJECT drawing (fresh template, no CCLEVEL yet) has no
            // floor list; the resolver must search the HOST drawing itself. Before the fix every
            // resolve here answered "No X found in the searched floor(s)" for entities that
            // plainly exist, and the executor's clarify gate then blocked every mutating tool.
            Case(r, "resolve: non-project drawing (no levels) still finds the stair", () =>
            {
                ResolvedIntent i = Resolve("delete the staircase");
                return Expect(i.TargetPoints.Count == 1 && i.ClarifyingQuestion.Length == 0,
                    $"points={i.TargetPoints.Count} q='{i.ClarifyingQuestion}'");
            });

            Case(r, "resolve: creating a type with zero existing instances is not blocked", () =>
            {
                ResolvedIntent i = Resolve("place a door and a window according to the plan");
                return Expect(i.Action == "create" && i.ClarifyingQuestion.Length == 0
                              && i.Confidence >= 0.5,
                    $"action={i.Action} conf={i.Confidence:0.00} q='{i.ClarifyingQuestion}'");
            });

            // The remaining resolver cases exercise the PROJECT path — define the level now.
            Txn.Run((tr, db) => BuildingModel.Save(tr, db, new List<Level>
            {
                new Level { Index = 0, Name = "Ground", FFL = 0, Height = 3000,
                            PlanOrigin = Point3d.Origin, SourceFile = "" },
            }));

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

            // FIELD REGRESSION — a wall move used to force every edit through the LISP-editorial
            // round-trip (read_lsp_script/read_lsp_region/apply_lsp_edit) even for a plain "shift
            // this wall" request, and in the field the model got stuck presenting a hand-written
            // diff without ever finishing the edit. edit_wall replaces a wall's centerline
            // outright: the opening hosted on it stays at the same distance-along and re-homes
            // onto the new geometry (PosDist is relative to the centerline, by design — see
            // OpeningRecord). Far offset (x=15000) — clear of the synthetic model and every
            // ingest build case.
            Case(r, "edit_wall: replacing a wall's centerline re-homes its hosted opening", () =>
            {
                Guid wallId = Guid.Empty;
                Guid doorId = Guid.NewGuid();
                Txn.Run((tr, db) =>
                {
                    wallId = WallBuilder.CreateAxis(tr, db,
                        new List<Point3d> { new Point3d(15000, 0, 0), new Point3d(15000, 4000, 0) },
                        150, "INT-WALLS", false);
                    OpeningStore.Save(tr, db, new OpeningRecord
                    {
                        Id = doorId, Family = "door", TypeKey = "single-swing",
                        HostId = wallId, PosDist = 2000, Width = 900, Hand = 0,
                    });
                });
                WallHealer.Heal();

                string result = ToolRegistry.Execute("edit_wall", new JsonObject
                {
                    ["at"] = new JsonArray { new JsonArray { 15000.0, 2000.0 } },
                    ["points"] = new JsonArray
                    {
                        new JsonArray { 15500.0, 0.0 }, new JsonArray { 15500.0, 4000.0 },
                    },
                });

                WallMaster? moved = null;
                Point3d doorCenter = Point3d.Origin;
                Txn.Run((tr, db) =>
                {
                    moved = WallBuilder.GetMaster(tr, db, wallId);
                    OpeningRecord? rec = OpeningStore.LoadAll(tr, db).Find(o => o.Id == doorId);
                    if (moved != null && rec != null)
                        WallBuilder.PointAtDist(moved.Centerline, rec.PosDist, out doorCenter, out _);
                });

                bool wallMoved = moved != null && Math.Abs(moved.Centerline[0].X - 15500.0) < 1.0;
                bool doorFollowed = Math.Abs(doorCenter.X - 15500.0) < 1.0;
                return Expect(!result.StartsWith("error", StringComparison.OrdinalIgnoreCase) && wallMoved && doorFollowed,
                    $"result='{result}' wallX={(moved != null ? moved.Centerline[0].X : -1):0} doorX={doorCenter.X:0}");
            });

            return true;
        }

        // ---- group 7: the Stage-21 acceptance loop, headless — feed a hand-built candidate
        // model through accept -> build -> verify, at a far offset from the synthetic model ----

        private static void IngestBuildCases(Result r)
        {
            var m = new CandidateModel { SourceDesc = "eval hand-built candidate model" };

            Candidate wall = m.Add(CandidateKind.Wall);
            wall.Path = new List<Point3d>
            {
                new Point3d(20000, 0, 0), new Point3d(26000, 0, 0), new Point3d(26000, 4000, 0),
                new Point3d(20000, 4000, 0), new Point3d(20000, 0, 0),
            };
            wall.Width = 200;
            wall.Role = "EXT-WALLS";
            wall.Confidence = 1.0;
            wall.Status = CandidateStatus.Accepted;

            Candidate col = m.Add(CandidateKind.Column);
            col.Center = new Point3d(20000, 0, 0);
            col.SizeA = col.SizeB = 300;
            col.Status = CandidateStatus.Accepted;

            Candidate door = m.Add(CandidateKind.Opening);
            door.Family = "door";
            // Deliberately 600 mm from the corner: the OLD build ran RectifyAtOpenings on the
            // already-straight inset loop, and this door's influence zone reached the corner vertex,
            // deleting it and bridging to the jamb (a diagonal spike). Guards that regression below.
            door.Center = new Point3d(20600, 0, 0);
            door.Width = 900;
            door.Status = CandidateStatus.Accepted;

            Candidate room = m.Add(CandidateKind.Room);
            room.Name = "Ingest room";
            room.RoomType = "store";
            room.Path = new List<Point3d>
            {
                new Point3d(20100, 100, 0), new Point3d(25900, 100, 0),
                new Point3d(25900, 3900, 0), new Point3d(20100, 3900, 0),
            };
            room.Status = CandidateStatus.Accepted;

            Candidate sofa = m.Add(CandidateKind.Furniture);   // REJECTED — must leave no trace
            sofa.Role = "sofa";
            sofa.Center = new Point3d(24000, 2000, 0);
            sofa.Status = CandidateStatus.Rejected;

            int compBefore = Txn.Run((tr, db) => ComponentStore.LoadAll(tr, db).Count);
            string report;
            try { report = IngestBuilder.Build(m, takeCheckpoint: false); }
            catch (System.Exception ex)
            {
                r.Fail++;
                r.Lines.Add("FAIL  ingest: build threw " + ex.GetType().Name + ": " + ex.Message);
                return;
            }

            Case(r, "ingest: accepted wall/column/door/room built + verified (heal + Stage 9)", () =>
            {
                bool wallOk = wall.BuiltId != Guid.Empty && Txn.Run((tr, db) =>
                    WallBuilder.GetMaster(tr, db, wall.BuiltId) != null);
                bool doorOk = door.BuiltId != Guid.Empty && Txn.Run((tr, db) =>
                    OpeningStore.LoadAll(tr, db).Any(o => o.Id == door.BuiltId));
                bool roomOk = room.BuiltId != Guid.Empty && Txn.Run((tr, db) =>
                    RoomStore.LoadAll(tr, db).Any(x => x.Id == room.BuiltId));
                return Expect(wallOk && col.BuiltId != Guid.Empty && doorOk && roomOk
                              && report.Contains("built and verified"),
                    $"wall={wallOk} col={col.BuiltId != Guid.Empty} door={doorOk} room={roomOk} " +
                    $"report: {Trunc(report)}");
            });

            Case(r, "ingest: rejected candidate leaves nothing behind", () =>
            {
                int compAfter = Txn.Run((tr, db) => ComponentStore.LoadAll(tr, db).Count);
                return Expect(sofa.BuiltId == Guid.Empty && compAfter == compBefore,
                    $"components before={compBefore} after={compAfter}");
            });

            Case(r, "ingest: room boundary stays faithful across a near-corner door (no rectify spike)", () =>
            {
                // The ingest boundary is already the room's true room-side loop, so the build must
                // use it verbatim: a clean 5.8 x 3.8 m rectangle = 22.04 m², four vertices. The OLD
                // path rectified it against the near-corner door, deleting the corner and bridging
                // to the jamb — a diagonal spike that both changed the vertex count and lost ~0.1 m².
                const double want = 5800.0 * 3800.0;   // inset rectangle, mm^2
                RoomRecord? built = room.BuiltId == Guid.Empty ? null : Txn.Run((tr, db) =>
                    RoomStore.LoadAll(tr, db).FirstOrDefault(x => x.Id == room.BuiltId));
                int verts = built?.Boundary.Count ?? 0;
                double area = built == null ? 0 : RoomGeometry.Area(built.Boundary);
                return Expect(built != null && verts == 4 && Math.Abs(area - want) < 5.0e4,
                    $"verts={verts} (want 4) area={area / 1e6:0.000} m2 (want {want / 1e6:0.00})");
            });
        }

        // ---- group 8: the Stage-22 acceptance — the single-line 2BHK, traced + built ----

        private static void TraceBuildCase(Result r)
        {
            var basePt = new Point3d(40000, 0, 0);
            CandidateModel m = IngestClassifier.Classify(SingleLineSample.Shapes(basePt),
                new Calibration(), new IIngestRule[] { new SingleLineNetworkRule(230, 115) });

            Case(r, "trace 2BHK: 9 walls, 4 door gaps, 5 labeled rooms, all dims verify", () =>
            {
                int walls = m.Items.Count(c => c.Kind == CandidateKind.Wall);
                int doors = m.Items.Count(c => c.Kind == CandidateKind.Opening
                                               && c.Family == "door");
                List<Candidate> rooms = m.Items.Where(c => c.Kind == CandidateKind.Room).ToList();
                string notes = string.Join(" ", m.Notes);
                var wantNames = new[] { "LIVING", "KITCHEN", "BED ROOM", "MASTER BED", "TOILET" };
                bool named = wantNames.All(nm => rooms.Any(c => c.Name == nm));
                return Expect(walls == 9 && doors == 4 && rooms.Count == 5 && named
                              && m.Unclassified.Count == 0
                              && notes.Contains("4/4") && notes.Contains("match"),
                    $"walls={walls} doors={doors} rooms={rooms.Count} " +
                    $"[{string.Join(",", rooms.Select(c => c.Name))}] " +
                    $"unclassified={m.Unclassified.Count} notes='{Trunc(notes)}'");
            });

            Case(r, "trace 2BHK: accept -> build -> walls healed, rooms named, doors hosted", () =>
            {
                foreach (Candidate c in m.Items)
                    c.Status = CandidateStatus.Accepted;
                string report = IngestBuilder.Build(m, takeCheckpoint: false);

                bool wallsOk = Txn.Run((tr, db) =>
                    m.Items.Where(c => c.Kind == CandidateKind.Wall)
                           .All(c => c.BuiltId != Guid.Empty
                                     && WallBuilder.GetMaster(tr, db, c.BuiltId) != null));
                bool doorsOk = Txn.Run((tr, db) =>
                {
                    List<OpeningRecord> all = OpeningStore.LoadAll(tr, db);
                    return m.Items.Where(c => c.Kind == CandidateKind.Opening)
                                  .All(c => all.Any(o => o.Id == c.BuiltId));
                });
                bool roomsOk = Txn.Run((tr, db) =>
                {
                    List<RoomRecord> all = RoomStore.LoadAll(tr, db);
                    return m.Items.Where(c => c.Kind == CandidateKind.Room)
                                  .All(c => all.Any(x => x.Id == c.BuiltId && x.Name == c.Name));
                });
                return Expect(wallsOk && doorsOk && roomsOk && report.Contains("built and verified"),
                    $"walls={wallsOk} doors={doorsOk} rooms={roomsOk} report: {Trunc(report)}");
            });
        }

        // ---- group 9: the Stage-24 acceptance — adopt the vanilla 2BHK, build, re-run ----

        private static void AdoptBuildCase(Result r)
        {
            var basePt = new Point3d(60000, 0, 0);

            Case(r, "adopt 2BHK: accept -> build -> CC walls/rooms/doors/column with clean junctions", () =>
            {
                CandidateModel m = AdoptCommands.Adopt(AdoptSample.Shapes(basePt), new Calibration());
                Txn.Run((tr, db) => AdoptDedupe.Run(tr, db, m));   // nothing built yet — no dups
                foreach (Candidate c in m.Items.Where(c => c.Status == CandidateStatus.Pending))
                    c.Status = CandidateStatus.Accepted;
                string report = IngestBuilder.Build(m, takeCheckpoint: false);

                bool wallsOk = Txn.Run((tr, db) =>
                    m.Items.Where(c => c.Kind == CandidateKind.Wall)
                           .All(c => c.BuiltId != Guid.Empty
                                     && WallBuilder.GetMaster(tr, db, c.BuiltId) != null));
                bool roomsOk = Txn.Run((tr, db) =>
                {
                    List<RoomRecord> all = RoomStore.LoadAll(tr, db);
                    return m.Items.Where(c => c.Kind == CandidateKind.Room)
                                  .All(c => all.Any(x => x.Id == c.BuiltId && x.Name == c.Name));
                });
                bool doorsOk = m.Items.Where(c => c.Kind == CandidateKind.Opening)
                                      .All(c => c.BuiltId != Guid.Empty);
                bool colOk = m.Items.Where(c => c.Kind == CandidateKind.Column)
                                    .All(c => c.BuiltId != Guid.Empty);
                return Expect(wallsOk && roomsOk && doorsOk && colOk
                              && report.Contains("built and verified")
                              && report.Contains("unclassified"),   // the mystery block stays flagged
                    $"walls={wallsOk} rooms={roomsOk} doors={doorsOk} col={colOk} " +
                    $"report: {Trunc(report)}");
            });

            Case(r, "adopt 2BHK: re-running is idempotent (everything matches, nothing to build)", () =>
            {
                CandidateModel again = AdoptCommands.Adopt(AdoptSample.Shapes(basePt), new Calibration());
                Txn.Run((tr, db) => AdoptDedupe.Run(tr, db, again));
                foreach (Candidate c in again.Items.Where(c => c.Status == CandidateStatus.Pending))
                    c.Status = CandidateStatus.Accepted;   // even bulk-accepting builds nothing new
                List<Candidate> plan = IngestBuilder.Plan(again);
                string notes = string.Join(" ", again.Notes);
                return Expect(plan.Count == 0 && notes.Contains("idempotent"),
                    $"plan={plan.Count} (should be 0) notes='{Trunc(notes)}'");
            });
        }

        // ---- group 10: the agent-side staged-ingest tools — stage, review, confirm-gated build
        // (at x≈80000, the next free slot) ----

        // ---- group: Stage 29 — generative layout engine + plan critique (pure) ----

        private static List<KbAdjacency> AdjKb() => RulesKb.ParseAdjacency(RulesKb.DefaultJson());

        private static void LayoutPureCases(Result r)
        {
            var habitable = new HashSet<string> { "living", "dining", "master-bed", "bedroom", "study", "kitchen" };

            Case(r, "layout: 2BHK brief -> full program (hub, wet rooms, en-suite as data)", () =>
            {
                List<ProgramRow> rows = ResidentialProgram.Synthesize(new ResidentialBrief { Bhk = 2 });
                bool names = new[] { "Living", "Dining", "Kitchen", "Utility", "Master Bedroom",
                                     "Bedroom 2", "Common Toilet", "Master Toilet", "Balcony" }
                    .All(n => rows.Any(x => x.Name == n));
                ProgramRow master = rows.First(x => x.Kind == "master-bed");
                ProgramRow bed = rows.First(x => x.Kind == "bedroom");
                ProgramRow ens = rows.First(x => x.Name == "Master Toilet");
                return Expect(names && rows.Count == 9 && master.TargetM2 > bed.TargetM2
                              && ens.AttachedTo == "Master Bedroom"
                              && rows.All(x => RoomTaxonomy.IsKnownRoomType(x.Type)),
                    $"program: {string.Join(", ", rows.Select(x => x.Name))}");
            });

            Case(r, "layout: program standards never undercut the KB ROOM-01 minima", () =>
            {
                KbRule room1 = CircKb().First(x => x.Id == "ROOM-01");
                double habM2 = room1.Values["habitable_min_m2"], habDim = room1.Values["habitable_min_dim_mm"];
                bool ok = new[] { "living", "bedroom", "master-bed" }.All(k =>
                              ResidentialProgram.Std(k).MinM2 >= habM2
                              && ResidentialProgram.Std(k).MinWmm >= habDim)
                          && ResidentialProgram.Std("kitchen").MinM2 >= room1.Values["kitchen_min_m2"]
                          && ResidentialProgram.Std("kitchen").MinWmm >= room1.Values["kitchen_min_width_mm"]
                          && ResidentialProgram.Std("toilet").MinM2 >= room1.Values["bath_min_m2"]
                          && ResidentialProgram.StandardKinds.All(k =>
                              ResidentialProgram.Std(k).TargetM2 >= ResidentialProgram.Std(k).MinM2);
                return Expect(ok, "a standards row sits under the KB legal minimum it must respect");
            });

            Case(r, "layout: garbage briefs fail closed with teaching errors", () =>
            {
                string? a = Throws(() => ResidentialProgram.Synthesize(new ResidentialBrief { Bhk = 0 }));
                string? b = Throws(() => ResidentialProgram.Synthesize(
                    new ResidentialBrief { Bhk = 2, Extras = { "swimming-pool" } }));
                string? c = Throws(() => ResidentialProgram.Synthesize(
                    new ResidentialBrief { Bhk = 2, Toilets = 4 }));
                return Expect(a != null && a.Contains("bhk") && b != null && b.Contains("extra")
                              && c != null && c.Contains("toilets"),
                    $"bhk0='{Trunc(a ?? "NO THROW")}' extra='{Trunc(b ?? "NO THROW")}' " +
                    $"toilets='{Trunc(c ?? "NO THROW")}'");
            });

            Case(r, "layout: a footprint-less brief derives one that actually solves", () =>
            {
                List<ProgramRow> rows = ResidentialProgram.Synthesize(new ResidentialBrief { Bhk = 2 });
                (double w, double d) = ResidentialProgram.DeriveFootprint(rows, LayoutSolver.ExtWallMm);
                double ratio = (w - 2 * LayoutSolver.ExtWallMm) * (d - 2 * LayoutSolver.ExtWallMm) / 1e6
                               / rows.Sum(x => x.TargetM2);
                LayoutPlan p = LayoutSolver.Solve(rows, w, d, 'S', 0, 0, CircKb(), AdjKb());
                return Expect(ratio >= 1.2 && ratio <= 1.6 && p.Rooms.Count >= 9,
                    $"clear/target ratio {ratio:0.00}, rooms {p.Rooms.Count}");
            });

            Case(r, "layout: sample 2BHK — every program room placed at/above its floor", () =>
            {
                LayoutPlan p = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0);
                foreach (ProgramRow row in ResidentialProgram.Synthesize(LayoutSample.Brief2Bhk()))
                {
                    LayoutRoom? room = p.Rooms.FirstOrDefault(x => x.Name == row.Name);
                    if (room == null)
                        return $"program room '{row.Name}' was not placed";
                    double area = RoomGeometry.Area(room.Boundary) / 1e6;
                    double dim = Circulation.MinDimension(room.Boundary);
                    if (area < row.MinM2 - 0.05)
                        return $"{row.Name}: {area:0.0} m2 under its {row.MinM2:0.0} m2 floor";
                    if (dim < row.MinWmm - 1)
                        return $"{row.Name}: {dim:0} mm under its {row.MinWmm:0} mm floor";
                }
                return Expect(p.Rooms.Any(x => x.Type == "corridor"), "no corridor room in the plan");
            });

            Case(r, "layout: 2BHK circulation — entrance, corridor >= 1000, zero violations", () =>
            {
                FloorModel m = LayoutSolver.ToFloorModel(LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0));
                CirculationReport rep = Circulation.Analyze(m, CircKb());
                double corridor = Circulation.MinDimension(m.Rooms.First(x => x.Type == "corridor").Boundary);
                return Expect(rep.Violations.Count == 0 && rep.Entrance.Length > 0 && corridor >= 999,
                    $"violations={rep.Violations.Count} corridor={corridor:0}: " +
                    Trunc(string.Join(" | ", rep.Violations)));
            });

            Case(r, "layout: anti-grid — sizes follow the program, never an equal grid", () =>
            {
                FloorModel fm = LayoutSolver.ToFloorModel(LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0));
                var hab = fm.Rooms
                    .Select(x => (Type: Circulation.EffectiveType(x.Type, x.Name), x.Name, Area: x.AreaM2))
                    .Where(x => habitable.Contains(x.Type)).ToList();
                double mean = hab.Average(x => x.Area);
                double cv = Math.Sqrt(hab.Sum(x => Math.Pow(x.Area - mean, 2)) / hab.Count) / mean;
                double master = hab.First(x => x.Type == "master-bed").Area;
                double bed = hab.First(x => x.Name == "Bedroom 2").Area;
                string biggest = hab.OrderByDescending(x => x.Area).First().Type;
                return Expect(cv >= 0.10 && master > bed && (biggest == "living" || biggest == "dining"),
                    $"cv={cv:0.00} master={master:0.0} bed2={bed:0.0} biggest={biggest}");
            });

            Case(r, "layout: toilets stack back-to-back in ONE wet column, a plumbing hop from the kitchen", () =>
            {
                LayoutPlan p = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0);
                (double x0, double y0, double x1, double y1) Box(string name)
                {
                    List<Point3d> b = p.Rooms.First(x => x.Name == name).Boundary;
                    return (b.Min(q => q.X), b.Min(q => q.Y), b.Max(q => q.X), b.Max(q => q.Y));
                }
                var t1 = Box("Common Toilet");
                var t2 = Box("Master Toilet");
                var k = Box("Kitchen");
                bool sameColumn = Math.Abs(t1.x0 - t2.x0) < 1 && Math.Abs(t1.x1 - t2.x1) < 1;
                // Back-to-back: the cells stack across one internal wall, sharing the wet wall.
                bool backToBack = Math.Abs(t2.y0 - t1.y1 - 115) < 1 || Math.Abs(t1.y0 - t2.y1 - 115) < 1;
                double colY0 = Math.Min(t1.y0, t2.y0), colY1 = Math.Max(t1.y1, t2.y1);
                double dx = Math.Max(0, Math.Max(k.x0 - t1.x1, t1.x0 - k.x1));
                double dy = Math.Max(0, Math.Max(k.y0 - colY1, colY0 - k.y1));
                double gap = Math.Sqrt(dx * dx + dy * dy);
                CritiqueReport rep = PlanCritique.Run(LayoutSolver.ToFloorModel(p), CircKb(), AdjKb());
                return Expect(sameColumn && backToBack && gap <= 2500
                              && rep.Findings.All(f => f.Aspect != "plumbing"),
                    $"sameColumn={sameColumn} backToBack={backToBack} kitchenGap={gap:0}");
            });

            Case(r, "layout: every habitable room lights from its own frontage (or its balcony)", () =>
            {
                LayoutPlan p = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0);
                List<Point3d> balc = p.Rooms.First(x => x.Type == "balcony").Boundary;
                foreach (string name in new[] { "Living", "Dining", "Kitchen", "Master Bedroom", "Bedroom 2" })
                {
                    List<Point3d> b = p.Rooms.First(x => x.Name == name).Boundary;
                    bool lit = p.Openings.Any(o => o.Family == "window"
                        && (RoomGeometry.Contains(b, o.Center)
                            || RoomGeometry.DistanceToEdges(b, o.Center) < 320));
                    bool balcDoor = p.Openings.Any(o => o.Family == "door"
                        && RoomGeometry.DistanceToEdges(b, o.Center) < 320
                        && RoomGeometry.DistanceToEdges(balc, o.Center) < 320);
                    if (!lit && !balcDoor)
                        return $"'{name}' has neither a window nor a balcony door on its boundary";
                }
                return null;
            });

            Case(r, "layout: opening centers sit ON one wall axis, clear of every other", () =>
            {
                LayoutPlan p = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0);
                double DistToPath(List<Point3d> path, Point3d q)
                {
                    double best = double.MaxValue;
                    for (int i = 0; i + 1 < path.Count; i++)
                    {
                        double dx = path[i + 1].X - path[i].X, dy = path[i + 1].Y - path[i].Y;
                        double len2 = dx * dx + dy * dy;
                        double t = len2 < 1e-9 ? 0
                            : ((q.X - path[i].X) * dx + (q.Y - path[i].Y) * dy) / len2;
                        t = Math.Max(0, Math.Min(1, t));
                        best = Math.Min(best, Math.Sqrt(
                            Math.Pow(q.X - (path[i].X + t * dx), 2) + Math.Pow(q.Y - (path[i].Y + t * dy), 2)));
                    }
                    return best;
                }
                foreach (LayoutOpening o in p.Openings)
                {
                    List<double> d = p.Walls.Select(w => DistToPath(w.Path, o.Center))
                        .OrderBy(x => x).ToList();
                    if (d[0] > 1.0)
                        return $"{o.Family} @({o.Center.X:0},{o.Center.Y:0}) is {d[0]:0} mm OFF its wall axis";
                    if (d[1] < 600)
                        return $"{o.Family} @({o.Center.X:0},{o.Center.Y:0}) is only {d[1]:0} mm from a " +
                               "second wall — FindHostWall could mis-host it";
                }
                return null;
            });

            Case(r, "layout: impossible footprint fails closed teaching the minimum", () =>
            {
                List<ProgramRow> rows = ResidentialProgram.Synthesize(new ResidentialBrief { Bhk = 2 });
                string? err = Throws(() => LayoutSolver.Solve(rows, 6000, 5000, 'S', 0, 0, CircKb(), AdjKb()));
                return Expect(err != null && err.Contains("needs at least") && err.Contains("width_mm"),
                    "small footprint did not teach: " + Trunc(err ?? "NO THROW"));
            });

            Case(r, "layout: determinism — one brief always solves to the identical plan", () =>
            {
                string Sig(LayoutPlan p) =>
                    string.Join("|", p.Walls.Select(w =>
                        string.Join(",", w.Path.Select(q => $"{q.X:0.0},{q.Y:0.0}")))) + "#" +
                    string.Join("|", p.Openings.Select(o => $"{o.Center.X:0.0},{o.Center.Y:0.0},{o.WidthMm:0}")) + "#" +
                    string.Join("|", p.Rooms.Select(x => $"{x.Name}:{RoomGeometry.Area(x.Boundary):0}")) + "#" +
                    string.Join("|", p.Furniture.Select(x =>
                        $"{x.Role}@{x.Center.X:0.0},{x.Center.Y:0.0},{x.Rotation:0.00}"));
                string one = Sig(LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0));
                string two = Sig(LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0));
                return Expect(one == two, "two solves of the same brief differ");
            });

            Case(r, "critique: the solver's own output passes its own critic", () =>
            {
                List<KbRule> kb = CircKb();
                List<KbAdjacency> adj = AdjKb();
                CritiqueReport two = PlanCritique.Run(
                    LayoutSolver.ToFloorModel(LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0)), kb, adj);
                CritiqueReport three = PlanCritique.Run(
                    LayoutSolver.ToFloorModel(LayoutSample.Solve(LayoutSample.Brief3Bhk(), 0, 0)), kb, adj);
                return Expect(two.Verdict == "PASS"
                              && three.Findings.All(f => f.Severity != CritiqueSeverity.Fail),
                    $"2BHK={two.Verdict} ({Trunc(two.Summary())}); 3BHK ({Trunc(three.Summary())})");
            });

            Case(r, "critique: a naive equal grid FAILs — grid, daylight, plumbing, zoning named", () =>
            {
                // The field failure as a model: four equal slices, no windows, toilet and kitchen
                // at opposite ends, the bedroom straight off the living, no corridor.
                var m = new FloorModel();
                Guid west = CirculationSample.Wall(m, 0, 0, 0, 6000, "EXT-WALLS");
                CirculationSample.Wall(m, 0, 0, 12000, 0, "EXT-WALLS");
                CirculationSample.Wall(m, 12000, 0, 12000, 6000, "EXT-WALLS");
                CirculationSample.Wall(m, 0, 6000, 12000, 6000, "EXT-WALLS");
                Guid d1 = CirculationSample.Wall(m, 3000, 0, 3000, 6000, "INT-WALLS");
                Guid d2 = CirculationSample.Wall(m, 6000, 0, 6000, 6000, "INT-WALLS");
                Guid d3 = CirculationSample.Wall(m, 9000, 0, 9000, 6000, "INT-WALLS");
                CirculationSample.Room(m, "Kitchen", "kitchen", 100, 100, 2900, 5900);
                CirculationSample.Room(m, "Living", "living", 3100, 100, 5900, 5900);
                CirculationSample.Room(m, "Bedroom", "bedroom", 6100, 100, 8900, 5900);
                CirculationSample.Room(m, "Toilet", "toilet", 9100, 100, 11900, 5900);
                CirculationSample.Door(m, west, 0, 3000, 1000);
                CirculationSample.Door(m, d1, 3000, 3000, 900);
                CirculationSample.Door(m, d2, 6000, 3000, 900);
                CirculationSample.Door(m, d3, 9000, 3000, 750);

                CritiqueReport rep = PlanCritique.Run(m, CircKb(), AdjKb());
                bool grid = rep.Findings.Any(f => f.Aspect == "grid" && f.Severity == CritiqueSeverity.Fail);
                bool day = rep.Findings.Count(f => f.Aspect == "daylight"
                                                   && f.Severity == CritiqueSeverity.Fail) >= 2;
                bool plumb = rep.Findings.Any(f => f.Aspect == "plumbing");
                bool zone = rep.Findings.Any(f => f.Aspect == "zoning");
                return Expect(rep.Verdict == "FAIL" && grid && day && plumb && zone,
                    $"grid={grid} daylight={day} plumbing={plumb} zoning={zone}: " + Trunc(rep.Summary()));
            });

            Case(r, "layout: circulation is a stub, not a band — rooms absorb the saving", () =>
            {
                LayoutPlan p = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0);
                double total = p.Rooms.Sum(x => RoomGeometry.Area(x.Boundary)) / 1e6;
                LayoutRoom cor = p.Rooms.First(x => x.Type == "corridor");
                double corArea = RoomGeometry.Area(cor.Boundary) / 1e6;
                double share = corArea / total;
                // Master and the leftmost bedroom run the FULL private depth: their boundary
                // reaches down to the corridor's own bottom line (the spine wall).
                double corY0 = cor.Boundary.Min(q => q.Y);
                bool masterFull = Math.Abs(p.Rooms.First(x => x.Name == "Master Bedroom")
                    .Boundary.Min(q => q.Y) - corY0) < 1;
                bool bedFull = Math.Abs(p.Rooms.First(x => x.Name == "Bedroom 2")
                    .Boundary.Min(q => q.Y) - corY0) < 1;
                return Expect(share <= 0.08 && Circulation.MinDimension(cor.Boundary) >= 1000
                              && masterFull && bedFull,
                    $"share={share:P1} corridor={corArea:0.0} m2 masterFull={masterFull} bedFull={bedFull}");
            });

            Case(r, "layout: balcony is standard for 2BHK+ and honestly removable", () =>
            {
                bool std = ResidentialProgram.Synthesize(new ResidentialBrief { Bhk = 2 })
                    .Any(x => x.Kind == "balcony");
                bool removed = !ResidentialProgram.Synthesize(
                        new ResidentialBrief { Bhk = 2, Extras = { "no-balcony" } })
                    .Any(x => x.Kind == "balcony");
                bool oneOptIn = ResidentialProgram.Synthesize(
                        new ResidentialBrief { Bhk = 1, Extras = { "balcony" } })
                    .Any(x => x.Kind == "balcony");
                bool oneDefault = !ResidentialProgram.Synthesize(new ResidentialBrief { Bhk = 1 })
                    .Any(x => x.Kind == "balcony");
                return Expect(std && removed && oneOptIn && oneDefault,
                    $"std={std} removed={removed} 1bhkOptIn={oneOptIn} 1bhkDefault={oneDefault}");
            });

            Case(r, "layout: the balcony fronts the plan; the entrance takes the side wall", () =>
            {
                LayoutPlan p = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0);
                LayoutOpening ent = p.Openings.First(o => o.Note.StartsWith("main entrance", StringComparison.Ordinal));
                List<Point3d> dining = p.Rooms.First(x => x.Name == "Dining").Boundary;
                bool sideDoor = Math.Abs(ent.Center.X - LayoutSolver.ExtWallMm / 2) < 1;
                bool diningWindow = p.Openings.Any(o => o.Family == "window"
                    && RoomGeometry.DistanceToEdges(dining, o.Center) < 320);
                return Expect(sideDoor && diningWindow,
                    $"entrance @({ent.Center.X:0},{ent.Center.Y:0}) sideDoor={sideDoor} diningWindow={diningWindow}");
            });

            Case(r, "layout: the plan comes FURNISHED — beds, sofa, dining set, kitchen run, foyer", () =>
            {
                CarsonTypes.RegisterAll();
                LayoutPlan p = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0);
                foreach (LayoutFurniture f in p.Furniture)
                {
                    if (PresetRouting.Resolve(f.Role) == null)
                        return $"furniture role '{f.Role}' does not resolve in the catalog";
                    List<Point3d> room = p.Rooms.First(x => x.Name == f.Room).Boundary;
                    if (!RoomGeometry.Contains(room, f.Center))
                        return $"{f.Role} sits outside its room '{f.Room}'";
                }
                int In(string room, string role) => p.Furniture.Count(f => f.Room == room && f.Role == role);
                bool ok = In("Bedroom 2", "bed-double") == 1 && In("Master Bedroom", "bed-king") == 1
                          && In("Bedroom 2", "wardrobe") == 1 && In("Master Bedroom", "wardrobe") == 1
                          && In("Living", "sofa") == 1 && In("Dining", "dining-table") == 1
                          && p.Furniture.Count(f => f.Room == "Kitchen" && f.Role == "kitchen-base") >= 3
                          && p.Furniture.Count(f => f.Role == "wc") == 2
                          && p.Furniture.Count(f => f.Role == "washbasin") == 2
                          && p.Furniture.Any(f => f.Role == "shoe-rack" || f.Role == "showcase");
                return Expect(ok, "missing pieces: " + string.Join(", ",
                    p.Furniture.GroupBy(f => f.Role).Select(g => $"{g.Key}x{g.Count()}")));
            });

            Case(r, "layout: every furnishing template role resolves in the catalog", () =>
            {
                CarsonTypes.RegisterAll();
                List<(string RoomType, string Role)> bad = FurnishingTemplates.Validate();
                return Expect(bad.Count == 0,
                    "unresolvable template roles: " + string.Join(", ", bad.Select(x => $"{x.RoomType}/{x.Role}")));
            });

            Case(r, "layout: doors hinge near corners — furniture walls stay unbroken", () =>
            {
                LayoutPlan p = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0);
                foreach (string name in new[] { "Master Bedroom", "Bedroom 2", "Common Toilet" })
                {
                    List<Point3d> b = p.Rooms.First(x => x.Name == name).Boundary;
                    LayoutOpening door = p.Openings.First(o => o.Family == "door" && o.ToRoom == name);
                    double corner = b.Min(q => q.DistanceTo(door.Center));
                    if (corner > 1000)
                        return $"'{name}' door is {corner:0} mm from its nearest room corner (mid-wall again)";
                    if (door.HingeHint == null)
                        return $"'{name}' door carries no hinge hint";
                }
                return null;
            });

            Case(r, "clearance: companion furniture is exempt, real walking gaps still fire", () =>
            {
                var m = new FloorModel();
                CirculationSample.Wall(m, 0, 0, 8000, 0, "EXT-WALLS");
                CirculationSample.Room(m, "Room", "living", 100, 100, 7900, 7900);
                void Comp(string fam, double x, double y, double w, double d)
                    => m.Components.Add(new ComponentInfo
                    { Id = Guid.NewGuid(), Family = fam, Position = new Point3d(x, y, 0), W = w, D = d });
                Comp("dining-table", 2000, 2000, 1600, 900);
                Comp("chair", 2000, 2500, 500, 500);          // tucked at the table — by design
                Comp("bed-double", 5000, 5000, 1500, 2000);
                Comp("bedside-table", 5800, 4200, 450, 400);  // touches the bed — by design
                Comp("sofa", 2000, 3400, 2100, 900);          // ~450 mm from the table — walking gap
                ClearanceReport rep = ClearanceCheck.Run(m, CircKb());
                bool sofaFires = rep.Violations.Any(v => v.Contains("sofa") && v.Contains("dining-table"));
                bool chairSilent = !rep.Violations.Any(v => v.Contains("chair"));
                bool bedsideSilent = !rep.Violations.Any(v => v.Contains("bedside"));
                return Expect(sofaFires && chairSilent && bedsideSilent,
                    $"sofa={sofaFires} chair={chairSilent} bedside={bedsideSilent}: " +
                    Trunc(string.Join(" | ", rep.Violations)));
            });

            Case(r, "critique: a corridor-heavy plan is flagged by its measured share", () =>
            {
                var m = new FloorModel();
                CirculationSample.Wall(m, 0, 0, 10000, 0, "EXT-WALLS");
                CirculationSample.Room(m, "Living", "living", 100, 100, 4900, 5900);
                CirculationSample.Room(m, "Bedroom", "bedroom", 5100, 100, 9900, 5900);
                CirculationSample.Room(m, "Corridor", "corridor", 100, 6100, 9900, 7100);   // ~14.5%
                CritiqueReport rep = PlanCritique.Run(m, CircKb(), AdjKb());
                bool warned = rep.Findings.Any(f => f.Aspect == "circulation-share"
                                                    && f.Severity == CritiqueSeverity.Warn
                                                    && f.Text.Contains("%"));
                return Expect(warned, "14.5% circulation did not warn: " + Trunc(rep.Summary()));
            });

            Case(r, "layout: the balcony sits OUTSIDE the envelope — railing edges, EXT living wall", () =>
            {
                LayoutPlan p = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0);
                LayoutWall ext = p.Walls[0];
                bool notched = ext.Path.Count >= 7 && ext.Role == "EXT-WALLS";
                bool railing = p.Walls.Any(w => w.WidthMm <= 100 && w.Path.Count >= 3);
                LayoutOpening fd = p.Openings.First(o => o.Note.Contains("french"));
                bool fdExt = p.Walls[fd.HostWall].Role == "EXT-WALLS"
                             && Math.Abs(p.Walls[fd.HostWall].WidthMm - 230) < 1;
                bool typed = p.Openings.Count(o => o.TypeKey == "opening") >= 2
                             && fd.TypeKey == "double-swing";
                return Expect(notched && railing && fdExt && typed,
                    $"notched={notched} railing={railing} frenchOnExt={fdExt} typeKeys={typed}");
            });

            Case(r, "tags: name-only title; L×W for rectangles, area for irregular; drafting style", () =>
            {
                CarsonTypes.RegisterAll();
                // DBText alignment evaluates against the WORKING database — same dance as the
                // stair side-db case, or the aligned tag text dies with eKeyNotFound.
                Database prevWdb = HostApplicationServices.WorkingDatabase;
                try
                {
                    using (var db = new Database(true, true))
                    using (Transaction tr = db.TransactionManager.StartTransaction())
                    {
                        HostApplicationServices.WorkingDatabase = db;
                        var rect = new RoomRecord
                    {
                        Id = Guid.NewGuid(), Name = "Master Bedroom", Type = "master-bed",
                        Seed = new Point3d(1800, 2100, 0), TagLoc = new Point3d(1800, 2100, 0), HasTag = true,
                    };
                    rect.Boundary.AddRange(new[]
                    {
                        new Point3d(0, 0, 0), new Point3d(3600, 0, 0),
                        new Point3d(3600, 4200, 0), new Point3d(0, 4200, 0),
                    });
                    RoomBuilder.Draw(tr, db, rect);

                    var ell = new RoomRecord
                    {
                        Id = Guid.NewGuid(), Name = "", Type = "living",
                        Seed = new Point3d(6000, 1000, 0), TagLoc = new Point3d(6000, 1000, 0), HasTag = true,
                    };
                    ell.Boundary.AddRange(new[]
                    {
                        new Point3d(5000, 0, 0), new Point3d(9000, 0, 0), new Point3d(9000, 4000, 0),
                        new Point3d(7000, 4000, 0), new Point3d(7000, 2000, 0), new Point3d(5000, 2000, 0),
                    });
                    RoomBuilder.Draw(tr, db, ell);

                    var texts = new List<DBText>();
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                    foreach (ObjectId oid in ms)
                        if (tr.GetObject(oid, OpenMode.ForRead) is DBText t)
                            texts.Add(t);

                    bool nameOnly = texts.Any(t => t.TextString == "Master Bedroom")
                                    && texts.All(t => !t.TextString.Contains("·"));
                    bool typeFallback = texts.Any(t => t.TextString == "Living room"
                                                       || t.TextString == "Living");
                    // ASCII-only glyphs: simplex.shx has no ×/² — they rendered as "?" in the field.
                    bool dims = texts.Any(t => t.TextString == "3.60 x 4.20 m");
                    bool areaFallback = texts.Any(t => t.TextString.EndsWith("sq.m"));
                    bool ascii = texts.All(t => t.TextString.All(ch => ch < 128));
                    bool styled = texts.All(t =>
                        ((TextStyleTableRecord)tr.GetObject(t.TextStyleId, OpenMode.ForRead))
                        .Name == "CARSON-ANNO");
                        tr.Commit();
                        return Expect(nameOnly && typeFallback && dims && areaFallback && ascii && styled,
                            $"nameOnly={nameOnly} typeFallback={typeFallback} dims={dims} " +
                            $"area={areaFallback} ascii={ascii} styled={styled}: " +
                            Trunc(string.Join(" | ", texts.Select(t => t.TextString))));
                    }
                }
                finally
                {
                    HostApplicationServices.WorkingDatabase = prevWdb;
                }
            });

            Case(r, "layers: skin-tone furnishing + hidden A-AREA; CCLAYERSYNC upgrades existing drawings", () =>
            {
                LayerDef Def(string n) => LayerStandards.Standard.First(x => x.Name == n);
                // Furnishing reads warm/soft (field fix: white merged into the walls); doors are
                // brown woodwork, dims yellow (red read as markups), glazing blue, annotation
                // white; A-AREA is derived data — off by default.
                bool table = Def("A-FURN").Aci == 31 && Def("A-FLOR-FIXT").Aci == 31
                             && Def("A-EQPM").Aci == 31 && Def("A-ANNO").Aci == 7
                             && Def("A-DOOR").Aci == 34 && Def("A-GLAZ").Aci == 5
                             && Def("A-DIMS").Aci == 2
                             && Def("A-AREA").Hidden && !Def("A-FURN").Hidden;
                using (var db = new Database(true, true))
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    ObjectId id = LayerStandards.EnsureLayer(tr, db, "A-FURN");
                    var ltr = (LayerTableRecord)tr.GetObject(id, OpenMode.ForWrite);
                    ltr.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(
                        Autodesk.AutoCAD.Colors.ColorMethod.ByAci, 3);   // the old loud green
                    var area = (LayerTableRecord)tr.GetObject(
                        LayerStandards.EnsureLayer(tr, db, "A-AREA"), OpenMode.ForWrite);
                    bool bornHidden = area.IsOff;
                    area.IsOff = false;                                  // an old drawing shows it
                    int n = LayerStandards.SyncColors(tr, db);
                    bool resynced = ltr.Color.ColorIndex == 31 && n >= 2;
                    bool rehidden = area.IsOff;                          // the sync turns it back off
                    tr.Commit();
                    return Expect(table && resynced && bornHidden && rehidden,
                        $"table={table} resynced={resynced} bornHidden={bornHidden} rehidden={rehidden} n={n}");
                }
            });

            Case(r, "furnish: back-to-wall convention — WC faces the room, chairs face the table", () =>
            {
                CarsonTypes.RegisterAll();
                // Square room, CCW; the longest-edge tie breaks to the BOTTOM edge (dir +X), so
                // the WC must sit on it: centre D/2 up, rotated π so its cistern (+Y back)
                // presses the wall and the bowl faces the room. The old edge-angle rotation put
                // every asymmetric fixture back-to-front (the field's "seats 180° rotated").
                var wcReq = new SolveRequest();
                wcReq.Boundary.AddRange(new[]
                    { new Vec2(0, 0), new Vec2(3000, 0), new Vec2(3000, 3000), new Vec2(0, 3000) });
                wcReq.Items.Add(new SolveItem
                {
                    Role = "wc", TypeKey = "wc", Layer = "A-FLOR-FIXT", Rule = PlacementRule.AgainstWall,
                    Hint = PlacementHint.AgainstWall, Priority = 1, Count = 1, W = 400, D = 680,
                });
                PlacedItem? wc = FurnishingSolver.Solve(wcReq, 0).Placed.FirstOrDefault();
                bool wcOk = wc != null && Math.Abs(wc.Center.Y - 340) < 5   // D/2 + the 1 mm wall stand-off
                            && Math.Abs(Math.Cos(wc.Rotation) + 1) < 1e-9;  // rot ≡ π: back points at y=0

                var dinReq = new SolveRequest();
                dinReq.Boundary.AddRange(new[]
                    { new Vec2(0, 0), new Vec2(4200, 0), new Vec2(4200, 4200), new Vec2(0, 4200) });
                dinReq.Items.Add(new SolveItem
                {
                    Role = "dining-table", TypeKey = "dining-table", Layer = "A-FURN",
                    Rule = PlacementRule.Centered, Hint = PlacementHint.Centered,
                    Priority = 1, Count = 1, W = 1600, D = 900,
                });
                dinReq.Items.Add(new SolveItem
                {
                    Role = "chair", TypeKey = "chair", Layer = "A-FURN", Rule = PlacementRule.Perimeter,
                    Hint = PlacementHint.Free, Priority = 2, Count = 4, W = 500, D = 500,
                });
                SolveResult din = FurnishingSolver.Solve(dinReq, 0);
                PlacedItem? tbl = din.Placed.FirstOrDefault(p => p.Role == "dining-table");
                List<PlacedItem> chairs = din.Placed.Where(p => p.Role == "chair").ToList();
                bool chairsFace = tbl != null && chairs.Count >= 2 && chairs.All(p =>
                {
                    double fx = Math.Sin(p.Rotation), fy = -Math.Cos(p.Rotation);   // local −Y (front)
                    return fx * (tbl.Center.X - p.Center.X) + fy * (tbl.Center.Y - p.Center.Y) > 0;
                });
                return Expect(wcOk && chairsFace,
                    $"wcOk={wcOk} (rot={wc?.Rotation:0.00} y={wc?.Center.Y:0}) chairs={chairs.Count} face={chairsFace}");
            });

            Case(r, "layout: dims prefer the 0.5 m grid — bounded, never at the hierarchy's cost", () =>
            {
                double W(LayoutRoom rm) => rm.Boundary.Max(q => q.X) - rm.Boundary.Min(q => q.X);
                double D(LayoutRoom rm) => rm.Boundary.Max(q => q.Y) - rm.Boundary.Min(q => q.Y);
                bool G(double v) => Math.Abs(v - Math.Round(v / 500.0) * 500.0) < 0.6;

                // The 3BHK has width slack: dining lands 0.5 m-round in BOTH dims, the master
                // width and kitchen depth round too — while the living slice never rounds (it
                // holds the biggest-room contract, asserted by the anti-grid case).
                LayoutPlan p3 = LayoutSample.Solve(LayoutSample.Brief3Bhk(), 0, 0);
                bool kept3 = !p3.Notes.Any(n => n.Contains("rounding preference was dropped"));
                LayoutRoom din3 = p3.Rooms.First(x => x.Type == "dining");
                LayoutRoom mas3 = p3.Rooms.First(x => x.Type == "master-bed");
                int onGrid3 = p3.Rooms.Sum(rm => (G(W(rm)) ? 1 : 0) + (G(D(rm)) ? 1 : 0));
                bool three = kept3 && G(W(din3)) && G(D(din3)) && G(W(mas3)) && onGrid3 >= 4;

                // The tight 2BHK rounds only what its envelope honestly allows (master width,
                // kitchen depth) — and must not fall back wholesale.
                LayoutPlan p2 = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0);
                bool kept2 = !p2.Notes.Any(n => n.Contains("rounding preference was dropped"));
                int onGrid2 = p2.Rooms.Sum(rm => (G(W(rm)) ? 1 : 0) + (G(D(rm)) ? 1 : 0));
                bool two = kept2 && onGrid2 >= 2;

                return Expect(three && two,
                    $"3bhk kept={kept3} dining={W(din3):0}x{D(din3):0} master={W(mas3):0}x{D(mas3):0} " +
                    $"onGrid={onGrid3}; 2bhk kept={kept2} onGrid={onGrid2} | 3bhk rooms: " +
                    Trunc(string.Join(" ", p3.Rooms.Select(rm => $"{rm.Name}:{W(rm):0}x{D(rm):0}"))));
            });

            Case(r, "layout: variants — same variant identical, other variants genuinely differ", () =>
            {
                string Rooms(LayoutPlan p) => string.Join("|", p.Rooms.Select(rm =>
                    $"{rm.Name}@{RoomGeometry.Centroid(rm.Boundary).X:0},{RoomGeometry.Centroid(rm.Boundary).Y:0}"));
                string Furn(LayoutPlan p) => string.Join("|", p.Furniture.Select(fu =>
                    $"{fu.Role}@{fu.Center.X:0},{fu.Center.Y:0},{fu.Rotation:0.00}"));

                LayoutPlan v0a = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0, 0);
                LayoutPlan v0b = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0, 0);
                LayoutPlan v1 = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0, 1);
                LayoutPlan v2 = LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0, 2);
                bool deterministic = Rooms(v0a) == Rooms(v0b) && Furn(v0a) == Furn(v0b);

                // Odd variant = mirrored: the living corner crosses the mid axis.
                double mid = LayoutSample.Brief2Bhk().WidthMm / 2.0;
                double liv0 = RoomGeometry.Centroid(v0a.Rooms.First(x => x.Type == "living").Boundary).X;
                double liv1 = RoomGeometry.Centroid(v1.Rooms.First(x => x.Type == "living").Boundary).X;
                bool mirrored = (liv0 < mid) != (liv1 < mid);

                // Variant 2 keeps the walls/rooms but re-arranges the furnishing.
                bool furnSet = Rooms(v2) == Rooms(v0a) && Furn(v2) != Furn(v0a);

                // Every variant must pass the same validation + self-critique (Solve throws on FAIL).
                for (int v = 3; v <= 5; v++)
                    LayoutSample.Solve(LayoutSample.Brief2Bhk(), 0, 0, v);
                return Expect(deterministic && mirrored && furnSet,
                    $"deterministic={deterministic} mirrored={mirrored} (liv0={liv0:0} liv1={liv1:0}) " +
                    $"furnSet={furnSet}");
            });

            Case(r, "presets: quarter-turn correction persists with the preset and swaps its footprint", () =>
            {
                var t = new PresetBlockType("wc", "EVAL_WC_BLK", "eval wc", new Footprint(400, 680),
                    10, 20, PlacementHint.AgainstWall, "A-FLOR-FIXT", rotDeg: 90);
                bool swap = Math.Abs(t.Footprint.Width - 680) < 1e-9 && Math.Abs(t.Footprint.Depth - 400) < 1e-9
                            && Math.Abs(t.RawFootprint.Width - 400) < 1e-9;
                bool roundTrip;
                using (var db = new Database(true, true))
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    PresetStore.Save(tr, db, t);
                    TypeCatalog.Unregister("wc", "EVAL_WC_BLK");
                    int n = PresetStore.ReloadInto(tr, db);
                    var back = TypeCatalog.Get("wc", "EVAL_WC_BLK") as PresetBlockType;
                    roundTrip = n >= 1 && back != null && back.RotDeg == 90
                                && Math.Abs(back.Footprint.Width - 680) < 1e-9;
                    tr.Commit();
                }
                TypeCatalog.Unregister("wc", "EVAL_WC_BLK");   // never leak a preset into later cases
                return Expect(swap && roundTrip, $"swap={swap} roundTrip={roundTrip}");
            });

            Case(r, "presets: a library kitchen-counter preset replaces the itemized run", () =>
            {
                CarsonTypes.RegisterAll();
                FurnishingTemplate k = FurnishingTemplates.For("kitchen");
                List<TemplateItem> without = FurnishingTemplates.EffectiveItems(k);
                bool baseline = without.All(i => i.Role != "kitchen-counter")
                                && without.Any(i => i.Role == "sink") && without.Any(i => i.Role == "hob");
                var preset = new PresetBlockType("kitchen-counter", "EVAL_KITCHEN_RUN", "eval kitchen",
                    new Footprint(2400, 600), 0, 0, PlacementHint.AgainstWall, "A-FURN");
                TypeCatalog.Register(preset);
                List<TemplateItem> with;
                try { with = FurnishingTemplates.EffectiveItems(k); }
                finally { TypeCatalog.Unregister("kitchen-counter", "EVAL_KITCHEN_RUN"); }
                bool swapped = with.Any(i => i.Role == "kitchen-counter")
                               && with.All(i => i.Role != "sink" && i.Role != "hob"
                                                && i.Role != "kitchen-base" && i.Role != "kitchen-overhead")
                               && with.Any(i => i.Role == "fridge");
                bool valid = !FurnishingTemplates.Validate()
                    .Any(b => b.Role == "kitchen-counter");   // preset-only roles are exempt by design
                return Expect(baseline && swapped && valid,
                    $"baseline={baseline} swapped={swapped} validateExempt={valid}");
            });

            Case(r, "presets: the library path is remembered machine-wide and vanishes honestly", () =>
            {
                string cfg = Path.Combine(Path.GetTempPath(), "carson-eval-preset-lib.txt");
                string lib = Path.Combine(Path.GetTempPath(), "carson-eval-lib.dwg");
                try
                {
                    File.WriteAllText(lib, "stub");
                    PresetLibrary.Remember(lib, cfg);
                    bool found = PresetLibrary.Remembered(cfg) == lib;
                    File.Delete(lib);
                    bool gone = PresetLibrary.Remembered(cfg) == null;   // a moved library never half-loads
                    return Expect(found && gone, $"found={found} gone={gone}");
                }
                finally
                {
                    try { File.Delete(cfg); } catch { }
                    try { if (File.Exists(lib)) File.Delete(lib); } catch { }
                }
            });

            Case(r, "presets: library block names route — cooktop/sink/fridge/wardrobe find roles", () =>
            {
                bool ok = PresetAutoRouter.Classify("GAS_STOVE_2B").Role == "hob"
                          && PresetAutoRouter.Classify("KITCHEN_SINK_DOUBLE").Role == "sink"
                          && PresetAutoRouter.Classify("MODULAR_KITCHEN_PLAN").Role == "kitchen-counter"
                          && PresetAutoRouter.Classify("REFRIGERATOR_700").Role == "fridge"
                          && PresetAutoRouter.Classify("WARDROBE_SLIDING").Role == "wardrobe"
                          && !PresetAutoRouter.Classify("STAIRCASE_DOG_LEG").Place;
                return Expect(ok, "a library name routed to the wrong role (see PresetAutoRouter.Classify)");
            });

            Case(r, "critique: stretched rooms + roomless plans get teaching findings", () =>
            {
                var strip = new FloorModel();
                Guid south = CirculationSample.Wall(strip, 0, 0, 1700, 0, "EXT-WALLS");
                Guid east = CirculationSample.Wall(strip, 1700, 0, 1700, 6200, "EXT-WALLS");
                CirculationSample.Wall(strip, 1700, 6200, 0, 6200, "EXT-WALLS");
                CirculationSample.Wall(strip, 0, 6200, 0, 0, "EXT-WALLS");
                CirculationSample.Room(strip, "Bedroom", "bedroom", 100, 100, 1600, 6100);
                CirculationSample.Door(strip, south, 850, 0, 900);
                strip.Openings.Add(new OpeningInfo
                {
                    Id = Guid.NewGuid(), Family = "window", Width = 1200,
                    WallId = east, Center = new Point3d(1700, 3100, 0),
                });
                CritiqueReport rep = PlanCritique.Run(strip, CircKb(), AdjKb());
                bool prop = rep.Findings.Any(f => f.Aspect == "proportion" && f.Text.Contains("aspect"));

                var bare = new FloorModel();
                CirculationSample.Wall(bare, 0, 0, 5000, 0, "EXT-WALLS");
                CritiqueReport rep2 = PlanCritique.Run(bare, CircKb(), AdjKb());
                bool teach = rep2.Verdict == "FAIL" && rep2.Findings.Any(f => f.Text.Contains("detect_rooms"));
                return Expect(prop && teach, $"proportion={prop} roomless-teaching={teach}");
            });
        }

        /// <summary>The generated-layout build acceptance at x≈222000 (the far-offset slot after
        /// nearest-wall delete): stage → replace-guard → confirm-gated build → every candidate
        /// materialized with zero BuildErrors. Whole-drawing critique is NOT asserted here — the
        /// other offsets' geometry pollutes a FloorModel read; critique correctness is proven by
        /// the pure cases above.</summary>
        private static void LayoutBuildCase(Result r)
        {
            Case(r, "layout: generate 2BHK @x=222000 -> replace guard -> build -> all real, no BuildErrors", () =>
            {
                IngestSession.Current = null;
                string staged = ToolRegistry.Execute("generate_layout", new JsonObject
                {
                    ["bhk"] = 2, ["width_mm"] = 9600, ["depth_mm"] = 9400,
                    ["base_x"] = 222000, ["base_y"] = 0,
                });
                CandidateModel? m = IngestSession.Current;
                if (staged.StartsWith("error") || m == null)
                    return "generate_layout failed: " + Trunc(staged);
                if (m.Items.Any(c => c.Status != CandidateStatus.Accepted))
                    return "generated candidates must stage as ACCEPTED (deterministic output)";

                string second = ToolRegistry.Execute("generate_layout", new JsonObject { ["bhk"] = 1 });
                if (!second.StartsWith("error") || !second.Contains("replace"))
                    return "an unbuilt session was silently replaced: " + Trunc(second);

                string blocked = ToolRegistry.Execute("ingest_build", new JsonObject());
                if (!blocked.StartsWith("error"))
                    return "ingest_build ran without confirmation";
                string report = ToolRegistry.Execute("ingest_build", new JsonObject { ["confirm"] = true });

                int bad = m.Items.Count(c => c.Status == CandidateStatus.Accepted
                                             && (c.BuiltId == Guid.Empty || c.BuildError.Length > 0));
                bool wallsOk = Txn.Run((tr, db) => m.Items.Where(c => c.Kind == CandidateKind.Wall)
                    .All(c => WallBuilder.GetMaster(tr, db, c.BuiltId) != null));
                bool openingsOk = Txn.Run((tr, db) =>
                {
                    var ids = new HashSet<Guid>(OpeningStore.LoadAll(tr, db).Select(o => o.Id));
                    return m.Items.Where(c => c.Kind == CandidateKind.Opening).All(c => ids.Contains(c.BuiltId));
                });
                bool roomsOk = Txn.Run((tr, db) =>
                {
                    var ids = new HashSet<Guid>(RoomStore.LoadAll(tr, db).Select(x => x.Id));
                    return m.Items.Where(c => c.Kind == CandidateKind.Room).All(c => ids.Contains(c.BuiltId));
                });
                int doors = m.Items.Count(c => c.Kind == CandidateKind.Opening && c.Family == "door");
                int windows = m.Items.Count(c => c.Kind == CandidateKind.Opening && c.Family == "window");
                // Stage 30: the furniture materializes too, each piece owned by its room.
                List<Candidate> furn = m.Items.Where(c => c.Kind == CandidateKind.Furniture).ToList();
                bool furnOk = furn.Count >= 15 && Txn.Run((tr, db) =>
                {
                    List<ComponentRecord> comps = ComponentStore.LoadAll(tr, db);
                    return furn.All(c => comps.Any(x => x.Id == c.BuiltId && x.RoomId != Guid.Empty));
                });
                // Stage 31: typed openings survive the build — cased gaps stay leafless.
                bool typedOk = Txn.Run((tr, db) =>
                {
                    List<OpeningRecord> recs = OpeningStore.LoadAll(tr, db);
                    List<Candidate> typed = m.Items.Where(c => c.Kind == CandidateKind.Opening
                                                               && c.TypeKey.Length > 0).ToList();
                    return typed.Count >= 3 && typed.All(c =>
                        recs.Any(o => o.Id == c.BuiltId && o.TypeKey == c.TypeKey));
                });
                IngestSession.Current = null;
                return Expect(bad == 0 && wallsOk && openingsOk && roomsOk && doors >= 8 && windows >= 5
                              && furnOk && typedOk
                              && report.Contains("built and verified") && report.Contains("QUALITY GATE"),
                    $"bad={bad} walls={wallsOk} openings={openingsOk} rooms={roomsOk} doors={doors} " +
                    $"windows={windows} furn={furn.Count}/{furnOk} typed={typedOk} report: {Trunc(report)}");
            });
        }

        /// <summary>Stage 31 — furniture FOLLOWS a moved wall (x≈240000): a wardrobe against a
        /// divider gets re-homed when edit_wall shrinks its room; an unaffected bed must NOT
        /// move (conflict-driven, no churn), and the tool result says what happened.</summary>
        private static void FurnitureFollowCase(Result r)
        {
            Case(r, "field: edit_wall re-homes the furniture the wall moved over (no churn)", () =>
            {
                CarsonTypes.RegisterAll();
                var roomId = Guid.NewGuid();
                var wardrobeId = Guid.NewGuid();
                var bedId = Guid.NewGuid();
                WallReactor.Suspend();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(240000, 0, 0), new Point3d(246000, 0, 0),
                            new Point3d(246000, 4000, 0), new Point3d(240000, 4000, 0),
                            new Point3d(240000, 0, 0),
                        }, 200, "EXT-WALLS", false);
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(243000, 0, 0), new Point3d(243000, 4000, 0),
                        }, 150, "INT-WALLS", false);
                        WallHealer.HealAll(tr, db);

                        var room = new RoomRecord
                        {
                            Id = roomId, Name = "Study A", Type = "study",
                            Seed = new Point3d(241000, 2000, 0),
                            TagLoc = new Point3d(241000, 2000, 0), HasTag = true,
                        };
                        room.Boundary.AddRange(new[]
                        {
                            new Point3d(240100, 100, 0), new Point3d(242925, 100, 0),
                            new Point3d(242925, 3900, 0), new Point3d(240100, 3900, 0),
                        });
                        RoomStore.Save(tr, db, room);
                        RoomBuilder.Draw(tr, db, room);

                        // The right cell gets a room too — a roomless loop here would change
                        // what the LAST-running detect_rooms field case counts.
                        var roomB = new RoomRecord
                        {
                            Id = Guid.NewGuid(), Name = "Study B", Type = "study",
                            Seed = new Point3d(244500, 2000, 0),
                            TagLoc = new Point3d(244500, 2000, 0), HasTag = true,
                        };
                        roomB.Boundary.AddRange(new[]
                        {
                            new Point3d(243075, 100, 0), new Point3d(245900, 100, 0),
                            new Point3d(245900, 3900, 0), new Point3d(243075, 3900, 0),
                        });
                        RoomStore.Save(tr, db, roomB);
                        RoomBuilder.Draw(tr, db, roomB);

                        // Wardrobe hugging the divider (will be overrun); bed well clear (must stay).
                        var wardrobe = new ComponentRecord
                        {
                            Id = wardrobeId, Family = "wardrobe", TypeKey = "procedural",
                            Position = new Point3d(242570, 2000, 0), Rotation = Math.PI / 2,
                            Layer = "A-FURN", RoomId = roomId,
                        };
                        ComponentStore.Save(tr, db, wardrobe);
                        ComponentBuilder.Draw(tr, db, wardrobe);
                        var bed = new ComponentRecord
                        {
                            Id = bedId, Family = "bed-double", TypeKey = "procedural",
                            Position = new Point3d(240900, 2000, 0), Rotation = 0,
                            Layer = "A-FURN", RoomId = roomId,
                        };
                        ComponentStore.Save(tr, db, bed);
                        ComponentBuilder.Draw(tr, db, bed);
                    });
                }
                finally
                {
                    WallReactor.Resume();
                }

                string res = ToolRegistry.Execute("edit_wall", new JsonObject
                {
                    ["at"] = new JsonArray { new JsonArray { 243000, 2000 } },
                    ["points"] = new JsonArray
                    {
                        new JsonArray { 242000, 0 }, new JsonArray { 242000, 4000 },
                    },
                });
                if (res.StartsWith("error"))
                    return "edit_wall failed: " + Trunc(res);

                ComponentRecord? w = null, bd = null;
                List<Point3d>? boundary = null;
                Txn.Run((tr, db) =>
                {
                    w = ComponentStore.Load(tr, db, wardrobeId);
                    bd = ComponentStore.Load(tr, db, bedId);
                    boundary = RoomStore.LoadAll(tr, db).First(x => x.Id == roomId).Boundary;
                });
                if (w == null || bd == null || boundary == null)
                    return "records vanished after the wall edit";
                bool shrunk = boundary.Max(p => p.X) < 242050;
                IComponentType wt = PresetRouting.Resolve("wardrobe");
                bool wardrobeIn = PlacementGeometry
                    .RectCorners(w.Position, wt.Footprint.Width, wt.Footprint.Depth, w.Rotation)
                    .All(p => RoomGeometry.Contains(boundary, p));
                bool bedStayed = bd.Position.DistanceTo(new Point3d(240900, 2000, 0)) < 1;
                bool reported = res.Contains("re-placed");
                return Expect(shrunk && wardrobeIn && bedStayed && reported,
                    $"shrunk={shrunk} wardrobeIn={wardrobeIn} bedStayed={bedStayed} " +
                    $"reported={reported}: {Trunc(res)}");
            });
        }

        /// <summary>Stage 33 — re-building over kept furniture must not DOUBLE it (x≈250000):
        /// an existing sofa overlapping a staged sofa is ADOPTED (the candidate resolves to the
        /// existing record); a staged table over an existing wardrobe is refused with the teach;
        /// a clear-spot chair still builds.</summary>
        private static void DuplicateFurnitureCase(Result r)
        {
            Case(r, "field: ingest_build never doubles furniture — overlap adopts, cross-family refuses", () =>
            {
                CarsonTypes.RegisterAll();
                var sofaId = Guid.NewGuid();
                Txn.Run((tr, db) =>
                {
                    var sofa = new ComponentRecord
                    {
                        Id = sofaId, Family = "sofa", TypeKey = "procedural",
                        Position = new Point3d(251000, 1000, 0), Rotation = 0, Layer = "A-FURN",
                    };
                    ComponentStore.Save(tr, db, sofa);
                    ComponentBuilder.Draw(tr, db, sofa);
                    var ward = new ComponentRecord
                    {
                        Id = Guid.NewGuid(), Family = "wardrobe", TypeKey = "procedural",
                        Position = new Point3d(253800, 1000, 0), Rotation = 0, Layer = "A-FURN",
                    };
                    ComponentStore.Save(tr, db, ward);
                    ComponentBuilder.Draw(tr, db, ward);
                });

                var m = new CandidateModel { Cal = new Calibration(), SourceDesc = "eval duplicate guard" };
                Candidate cSofa = m.Add(CandidateKind.Furniture);
                cSofa.Role = "sofa"; cSofa.Center = new Point3d(251050, 1020, 0);
                cSofa.Confidence = 1.0; cSofa.Status = CandidateStatus.Accepted;
                Candidate cTable = m.Add(CandidateKind.Furniture);
                cTable.Role = "dining-table"; cTable.Center = new Point3d(253800, 1000, 0);
                cTable.Confidence = 1.0; cTable.Status = CandidateStatus.Accepted;
                Candidate cChair = m.Add(CandidateKind.Furniture);
                cChair.Role = "chair"; cChair.Center = new Point3d(255000, 1000, 0);
                cChair.Confidence = 1.0; cChair.Status = CandidateStatus.Accepted;
                IngestSession.Current = m;
                string res = ToolRegistry.Execute("ingest_build", new JsonObject { ["confirm"] = true });
                IngestSession.Current = null;

                bool adopted = cSofa.BuiltId == sofaId && res.Contains("adopted");
                bool refused = cTable.BuiltId == Guid.Empty && cTable.BuildError.Contains("occupies");
                bool chairBuilt = cChair.BuiltId != Guid.Empty && cChair.BuiltId != sofaId;
                int sofas = Txn.Run((tr, db) => ComponentStore.LoadAll(tr, db)
                    .Count(c => c.Family == "sofa" && c.Position.X > 250000 && c.Position.X < 252500));
                return Expect(adopted && refused && chairBuilt && sofas == 1,
                    $"adopted={adopted} refused={refused} chair={chairBuilt} sofasInZone={sofas}: {Trunc(res)}");
            });
        }

        /// <summary>Stage 33 — copy_objects (x≈256000→266000): a built strip (walls + door +
        /// room + sofa) copies to a new spot through the record stores — new healed walls,
        /// hosted opening, tagged room, room-linked furniture — the source stays, and copying
        /// onto itself is refused with the fix.</summary>
        private static void CopyObjectsCase(Result r)
        {
            Case(r, "field: copy_objects reconstructs the windowed plan at the destination (source kept)", () =>
            {
                CarsonTypes.RegisterAll();
                var roomId = Guid.NewGuid();
                WallReactor.Suspend();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(256000, 0, 0), new Point3d(260000, 0, 0),
                            new Point3d(260000, 3000, 0), new Point3d(256000, 3000, 0),
                            new Point3d(256000, 0, 0),
                        }, 200, "EXT-WALLS", false);
                        WallHealer.HealAll(tr, db);
                        if (OpeningStore.FindHostWall(tr, db, new Point3d(258000, 0, 0),
                                out Guid host, out double pos, out _, out _))
                        {
                            OpeningStore.Save(tr, db, new OpeningRecord
                            {
                                Id = Guid.NewGuid(), Family = "door",
                                TypeKey = TypeCatalog.Default("door")?.Key ?? "",
                                HostId = host, PosDist = pos, Width = 900, Hand = 0,
                            });
                            WallHealer.HealAll(tr, db);
                        }
                        var room = new RoomRecord
                        {
                            Id = roomId, Name = "Copy Room", Type = "study",
                            Seed = new Point3d(258000, 1500, 0),
                            TagLoc = new Point3d(258000, 1500, 0), HasTag = true,
                        };
                        room.Boundary.AddRange(new[]
                        {
                            new Point3d(256100, 100, 0), new Point3d(259900, 100, 0),
                            new Point3d(259900, 2900, 0), new Point3d(256100, 2900, 0),
                        });
                        room.Doors = RoomBuilder.FindBoundaryDoors(tr, db, room.Boundary);
                        RoomStore.Save(tr, db, room);
                        RoomBuilder.Draw(tr, db, room);
                        var sofa = new ComponentRecord
                        {
                            Id = Guid.NewGuid(), Family = "sofa", TypeKey = "procedural",
                            Position = new Point3d(258000, 2400, 0), Rotation = Math.PI,
                            Layer = "A-FURN", RoomId = roomId,
                        };
                        ComponentStore.Save(tr, db, sofa);
                        ComponentBuilder.Draw(tr, db, sofa);
                    });
                }
                finally
                {
                    WallReactor.Resume();
                }

                string refuse = ToolRegistry.Execute("copy_objects", new JsonObject
                {
                    ["corners"] = new JsonArray { new JsonArray { 255800, -200 }, new JsonArray { 260200, 3200 } },
                });
                bool refused = refuse.StartsWith("error") && refuse.Contains("itself");

                string res = ToolRegistry.Execute("copy_objects", new JsonObject
                {
                    ["corners"] = new JsonArray { new JsonArray { 255800, -200 }, new JsonArray { 260200, 3200 } },
                    ["dest_x"] = 262000, ["dest_y"] = -200,
                });
                if (res.StartsWith("error"))
                    return "copy failed: " + Trunc(res);

                bool wallsCopied = Txn.Run((tr, db) => WallBuilder.EnumerateMasters(tr, db)
                    .Any(w => w.Centerline.Count >= 2 && w.Centerline.All(p => p.X > 261500 && p.X < 267000)));
                RoomRecord? copyRoom = Txn.Run((tr, db) => RoomStore.LoadAll(tr, db)
                    .FirstOrDefault(x => x.Name == "Copy Room" && x.Seed.X > 261000));
                bool furnCopied = Txn.Run((tr, db) => ComponentStore.LoadAll(tr, db)
                    .Any(c => c.Family == "sofa" && c.Position.X > 263000 && c.Position.X < 266000));
                bool openingCopied = Txn.Run((tr, db) =>
                {
                    foreach (OpeningRecord o in OpeningStore.LoadAll(tr, db))
                    {
                        WallMaster h = WallBuilder.GetMaster(tr, db, o.HostId);
                        if (h != null && WallBuilder.PointAtDist(h.Centerline, o.PosDist, out Point3d c, out _)
                            && c.X > 263000 && c.X < 266000 && Math.Abs(c.Y) < 500)
                            return true;
                    }
                    return false;
                });
                bool srcKept = Txn.Run((tr, db) => RoomStore.LoadAll(tr, db)
                    .Any(x => x.Name == "Copy Room" && x.Seed.X < 261000));
                bool furnRoomLink = copyRoom != null && Txn.Run((tr, db) => ComponentStore.LoadAll(tr, db)
                    .Any(c => c.RoomId == copyRoom.Id));
                return Expect(refused && wallsCopied && copyRoom != null && furnCopied && openingCopied
                              && srcKept && furnRoomLink && res.Contains("source untouched"),
                    $"refused={refused} walls={wallsCopied} room={copyRoom != null} furn={furnCopied} " +
                    $"opening={openingCopied} srcKept={srcKept} link={furnRoomLink}: {Trunc(res)}");
            });
        }

        /// <summary>Stage 34 — extras "stair" (x≈270000): the generated duplex floor stages the
        /// U stair, the build sites it INSIDE the generated shell (region-scoped auto placement
        /// — never on another building's longer exterior wall), and furniture never lands over
        /// the stair core.</summary>
        private static void LayoutStairCase(Result r)
        {
            Case(r, "layout: extras 'stair' builds the U stair inside the generated shell", () =>
            {
                var brief = new ResidentialBrief { Bhk = 2, WidthMm = 11000, DepthMm = 10500, Entrance = 'S' };
                brief.Extras.Add("stair");
                LayoutPlan plan = LayoutSample.Solve(brief, 270000, 0);
                CandidateModel m = LayoutSolver.ToCandidates(plan,
                    "generated layout — eval duplex floor", includeStair: true);
                Candidate stair = m.Items.First(c => c.Kind == CandidateKind.Stair);
                IngestSession.Current = m;
                string res = ToolRegistry.Execute("ingest_build", new JsonObject { ["confirm"] = true });
                IngestSession.Current = null;

                bool builtOk = stair.BuiltId != Guid.Empty;
                StairRecord? rec = builtOk
                    ? Txn.Run((tr, db) => StairStore.Load(tr, db, stair.BuiltId)) : null;
                bool inShell = rec != null && rec.Path.All(p =>
                    p.X > 269000 && p.X < 282000 && p.Y > -1000 && p.Y < 11500);
                bool reported = res.Split('\n').Any(l => l.TrimStart().StartsWith("stair")
                                                         && l.Contains("1/1"));
                return Expect(builtOk && inShell && reported,
                    $"built={builtOk} ({(builtOk ? "" : stair.BuildError)}) inShell={inShell} " +
                    $"reported={reported}: {Trunc(res)}");
            });
        }

        private static void IngestToolCases(Result r)
        {
            Case(r, "ingest tools: stage wall/opening/room -> review -> confirm-gated build", () =>
            {
                IngestSession.Current = new CandidateModel { SourceDesc = "eval tool session" };

                string sw = ToolRegistry.Execute("ingest_stage", new JsonObject
                {
                    ["kind"] = "wall",
                    ["points"] = new JsonArray { new JsonArray { 80000, 0 }, new JsonArray { 86000, 0 } },
                    ["width_mm"] = 230,
                    ["role"] = "EXT-WALLS",
                });
                string so = ToolRegistry.Execute("ingest_stage", new JsonObject
                {
                    ["kind"] = "opening", ["x"] = 83000, ["y"] = 0, ["width_mm"] = 900,
                });
                string sr = ToolRegistry.Execute("ingest_stage", new JsonObject
                {
                    ["kind"] = "room",
                    ["points"] = new JsonArray
                    {
                        new JsonArray { 80100, 100 }, new JsonArray { 85900, 100 },
                        new JsonArray { 85900, 3900 }, new JsonArray { 80100, 3900 },
                    },
                    ["name"] = "Tool room", ["room_type"] = "store",
                });
                if (sw.StartsWith("error") || so.StartsWith("error") || sr.StartsWith("error"))
                    return $"staging failed: {Trunc(sw)} | {Trunc(so)} | {Trunc(sr)}";

                CandidateModel m = IngestSession.Current;
                Candidate room = m.Items.First(c => c.Kind == CandidateKind.Room);
                string rej = ToolRegistry.Execute("ingest_review",
                    new JsonObject { ["action"] = "reject", ["label"] = room.Label });
                if (room.Status != CandidateStatus.Rejected)
                    return "review reject did not take: " + Trunc(rej);
                ToolRegistry.Execute("ingest_review",
                    new JsonObject { ["action"] = "accept", ["label"] = room.Label });

                string blocked = ToolRegistry.Execute("ingest_build", new JsonObject());
                if (!blocked.StartsWith("error") || !blocked.Contains("confirm"))
                    return "ingest_build ran WITHOUT confirmation: " + Trunc(blocked);

                string report = ToolRegistry.Execute("ingest_build", new JsonObject { ["confirm"] = true });
                Candidate wall = m.Items.First(c => c.Kind == CandidateKind.Wall);
                Candidate door = m.Items.First(c => c.Kind == CandidateKind.Opening);
                bool wallOk = wall.BuiltId != Guid.Empty && Txn.Run((tr, db) =>
                    WallBuilder.GetMaster(tr, db, wall.BuiltId) != null);
                bool doorOk = door.BuiltId != Guid.Empty && Txn.Run((tr, db) =>
                    OpeningStore.LoadAll(tr, db).Any(o => o.Id == door.BuiltId));
                bool roomOk = room.BuiltId != Guid.Empty && Txn.Run((tr, db) =>
                    RoomStore.LoadAll(tr, db).Any(x => x.Id == room.BuiltId && x.Name == "Tool room"));
                IngestSession.Current = null;
                return Expect(wallOk && doorOk && roomOk && report.Contains("built and verified"),
                    $"wall={wallOk} door={doorOk} room={roomOk} report: {Trunc(report)}");
            });
        }

        /// <summary>Build the known synthetic model in the ACTIVE drawing — only when it has no
        /// CC walls (a real project is never touched). An 8000x6000 wall rectangle + one internal
        /// wall (making 2 T-junctions) + one straight stair. NO level record: the non-project
        /// resolver cases run first; ModelCases saves the 'Ground' level after them.</summary>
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
                    // Deliberately NO level yet: the first resolver cases prove the NON-PROJECT
                    // (host fallback) path; ModelCases saves the 'Ground' level afterwards.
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

        // ---- Stage 25: architect brain — toggle, persona, rules KB (all pure) ----

        private static void BrainPureCases(Result r)
        {
            Case(r, "brain: shipped KB parses and covers every §2 category", () =>
            {
                List<KbRule> kb = RulesKb.Parse(RulesKb.DefaultJson());
                if (kb.Count < 12)
                    return $"expected a substantive KB, got only {kb.Count} rules";
                foreach (string cat in RulesKb.RequiredCategories)
                    if (!kb.Any(k => k.Category == cat))
                        return $"category '{cat}' has no rules in the shipped KB";
                return null;
            });

            Case(r, "brain: KB grounding — the stair-width rule carries its citable id + 900 mm value", () =>
            {
                List<KbRule> kb = RulesKb.Parse(RulesKb.DefaultJson());
                KbRule? stair = kb.FirstOrDefault(k => k.Category == "staircase"
                    && k.Values.TryGetValue("min_width_mm", out double v) && v == 900);
                if (stair == null)
                    return "no staircase rule with min_width_mm=900 in the shipped KB";
                string block = RulesKb.Render(kb, "");
                return Expect(block.Contains("[" + stair.Id + "]") && block.Contains("min_width_mm=900"),
                    "the rendered KB block lost the rule id or its 900 mm value");
            });

            Case(r, "brain: toggle ON wraps the persona + KB around the executor prompt; OFF leaves it untouched", () =>
            {
                const string basePrompt = "BASE-EXECUTOR-RULES";
                bool was = ArchitectBrain.Enabled;
                try
                {
                    ArchitectBrain.Enabled = false;
                    if (ArchitectBrain.ComposeSystemPrompt(basePrompt) != basePrompt)
                        return "brain OFF changed the executor prompt";
                    ArchitectBrain.Enabled = true;
                    string on = ArchitectBrain.ComposeSystemPrompt(basePrompt);
                    if (!on.Contains("ARCHITECT BRAIN"))
                        return "brain ON prompt has no architect persona";
                    if (!on.Contains(basePrompt))
                        return "the persona dropped the executor working rules (free-draw risk)";
                    if (!on.Contains("RULES KB"))
                        return "brain ON prompt has no rules KB block";
                    return null;
                }
                finally { ArchitectBrain.Enabled = was; }
            });

            Case(r, "brain: KB extends with a new rule from a file — no recompile", () =>
            {
                string tmp = Path.Combine(Path.GetTempPath(), "cceval-kb-extend.json");
                try
                {
                    File.WriteAllText(tmp,
                        "{ \"rules\": [ { \"id\": \"TEST-99\", \"category\": \"circulation\", " +
                        "\"text\": \"eval-only rule\", \"values\": { \"min_width_mm\": 1234 } } ] }");
                    List<KbRule> kb = RulesKb.LoadFrom(tmp, out string note);
                    if (note.Length > 0)
                        return "a valid override file produced a fallback note: " + note;
                    string block = RulesKb.Render(kb, note);
                    return Expect(block.Contains("[TEST-99]") && block.Contains("min_width_mm=1234"),
                        "the file-loaded rule is missing from the rendered KB block");
                }
                finally { try { File.Delete(tmp); } catch { } }
            });

            Case(r, "brain: garbage KB fails closed; a broken override falls back visibly", () =>
            {
                try { RulesKb.Parse("not json at all"); return "garbage JSON parsed instead of throwing"; }
                catch (InvalidOperationException) { }
                try
                {
                    RulesKb.Parse("{ \"rules\": [ { \"category\": \"staircase\", \"text\": \"no id\" } ] }");
                    return "an id-less (uncitable) rule parsed instead of throwing";
                }
                catch (InvalidOperationException) { }

                string tmp = Path.Combine(Path.GetTempPath(), "cceval-kb-broken.json");
                try
                {
                    File.WriteAllText(tmp, "{ broken");
                    List<KbRule> kb = RulesKb.LoadFrom(tmp, out string note);
                    if (kb.Count == 0)
                        return "a broken override left the brain with no rules at all";
                    return Expect(note.Length > 0, "the fallback to built-in rules was silent");
                }
                finally { try { File.Delete(tmp); } catch { } }
            });
        }

        // ---- Stage 26: circulation & connectivity (pure cases over the shared sample plans) ----

        private static List<KbRule> CircKb() => RulesKb.Parse(RulesKb.DefaultJson());

        private static void CirculationPureCases(Result r)
        {
            Case(r, "circ: healthy 2BHK — every room + the stair reachable, zero violations", () =>
            {
                CirculationReport rep = Circulation.Analyze(CirculationSample.TwoBhk(), CircKb());
                if (rep.Rooms.Count != 5)
                    return $"expected 5 rooms in the report, got {rep.Rooms.Count}";
                RoomFinding? bad = rep.Rooms.FirstOrDefault(f => !f.Reachable);
                if (bad != null)
                    return $"'{bad.Room}' reported unreachable in the healthy plan";
                if (!rep.StairPresent || !rep.StairReachable)
                    return $"stair present={rep.StairPresent} reachable={rep.StairReachable} — expected both";
                return Expect(rep.Violations.Count == 0,
                    "unexpected violations: " + string.Join(" | ", rep.Violations));
            });

            Case(r, "circ: narrowest path width measured per room (bedroom 900, en-suite toilet 750)", () =>
            {
                CirculationReport rep = Circulation.Analyze(CirculationSample.TwoBhk(), CircKb());
                RoomFinding? bed2 = rep.Rooms.FirstOrDefault(f => f.Room == "Bedroom 2");
                RoomFinding? wc = rep.Rooms.FirstOrDefault(f => f.Room == "Toilet");
                if (bed2 == null || wc == null)
                    return "Bedroom 2 / Toilet missing from the report";
                if (Math.Abs(bed2.NarrowestMm - 900) > 0.5)
                    return $"Bedroom 2 narrowest {bed2.NarrowestMm:0}, expected 900 (its door)";
                if (Math.Abs(wc.NarrowestMm - 750) > 0.5)
                    return $"Toilet narrowest {wc.NarrowestMm:0}, expected 750";
                return Expect(wc.EnSuite && wc.ThroughPrivate,
                    $"the toilet off bedroom 1 must read as en-suite (through-private but allowed); " +
                    $"got enSuite={wc.EnSuite} throughPrivate={wc.ThroughPrivate}");
            });

            Case(r, "circ: deliberately blocked room flagged unreachable [CIRC-01]", () =>
            {
                CirculationReport rep = Circulation.Analyze(CirculationSample.Blocked(), CircKb());
                RoomFinding? bed2 = rep.Rooms.FirstOrDefault(f => f.Room == "Bedroom 2");
                if (bed2 == null || bed2.Reachable)
                    return "Bedroom 2 (door removed) still reads reachable";
                if (rep.Rooms.Count(f => f.Reachable) != 4)
                    return "blocking one room broke the others' reachability";
                return Expect(rep.Violations.Any(v => v.Contains("CIRC-01") && v.Contains("Bedroom 2")),
                    "no [CIRC-01] violation names Bedroom 2: " + string.Join(" | ", rep.Violations));
            });

            Case(r, "circ: room-through-room routing detected (bedroom only via another bedroom)", () =>
            {
                CirculationReport rep = Circulation.Analyze(CirculationSample.ThroughRoom(), CircKb());
                RoomFinding? bed1 = rep.Rooms.FirstOrDefault(f => f.Room == "Bedroom 1");
                if (bed1 == null || !bed1.Reachable)
                    return "Bedroom 1 should still be reachable (through bedroom 2 + toilet)";
                if (!bed1.ThroughPrivate || bed1.EnSuite)
                    return $"expected through-private (and NOT en-suite) for Bedroom 1; got " +
                           $"throughPrivate={bed1.ThroughPrivate} enSuite={bed1.EnSuite}";
                return Expect(rep.Violations.Any(v => v.Contains("CIRC-01") && v.Contains("Bedroom 1")),
                    "no [CIRC-01] through-room violation names Bedroom 1: " + string.Join(" | ", rep.Violations));
            });

            Case(r, "circ: the entrance survives a stale/untraced room (field: flapping 'entrance: NONE')", () =>
            {
                // The field session's entrance flapped: the exterior door's INNER room record
                // went stale (wall edits), both door probes resolved to Outside, and the edge
                // was dropped — "entrance: NONE — no door found on an exterior wall" while the
                // door plainly existed. The inner side must fall to the untraced node instead.
                FloorModel m = CirculationSample.TwoBhk();
                m.Rooms.RemoveAll(x => x.Name == "Living");   // the entrance opens into this room
                CirculationReport rep = Circulation.Analyze(m, CircKb());
                if (rep.Entrance.Length == 0 || !rep.Entrance.Contains("1000"))
                    return "the 1000mm exterior door must still read as the entrance: '" + rep.Entrance + "'";

                // And with NO rooms traced at all, the entrance must still be reported.
                FloorModel bare = CirculationSample.TwoBhk();
                bare.Rooms.Clear();
                CirculationReport rep2 = Circulation.Analyze(bare, CircKb());
                return Expect(rep2.Entrance.Length > 0,
                    "with zero traced rooms the exterior door vanished from the graph again");
            });

            Case(r, "circ: 800mm corridor under the KB minimum [CIRC-02]; dead-end corridor [CIRC-03]", () =>
            {
                CirculationReport narrow = Circulation.Analyze(CirculationSample.NarrowCorridor(), CircKb());
                RoomFinding? roomB = narrow.Rooms.FirstOrDefault(f => f.Room == "Room B");
                if (roomB == null || !roomB.Reachable || Math.Abs(roomB.NarrowestMm - 800) > 0.5)
                    return $"Room B behind the 800 corridor: reachable={roomB?.Reachable} " +
                           $"narrowest={roomB?.NarrowestMm:0} (expected reachable, 800 — the corridor binds)";
                if (!narrow.Violations.Any(v => v.Contains("CIRC-02") && v.Contains("800")))
                    return "no [CIRC-02] corridor-width violation: " + string.Join(" | ", narrow.Violations);

                CirculationReport dead = Circulation.Analyze(CirculationSample.DeadEnd(), CircKb());
                if (!dead.Violations.Any(v => v.Contains("CIRC-03")))
                    return "no [CIRC-03] dead-end violation: " + string.Join(" | ", dead.Violations);
                return Expect(dead.Violations.Any(v => v.Contains("CIRC-01") && v.Contains("Room B")),
                    "the room behind the dead end must also read unreachable [CIRC-01]");
            });
        }

        // ---- Stage 27: placement scoring + adjacency + clearances (pure, shared samples) ----

        private static void PlacementPureCases(Result r)
        {
            Case(r, "place: central hall spot outranks the bedroom-window spot, with the why", () =>
            {
                var a = new Autodesk.AutoCAD.Geometry.Point3d(2000, 3000, 0);   // living, central
                var b = new Autodesk.AutoCAD.Geometry.Point3d(7700, 5300, 0);   // bedroom 2, at the window
                List<ScoredPlacement> scored = PlacementEngine.Score(
                    PlacementSample.WithWindows(), CircKb(), "stair", 1000, 2000,
                    new List<Autodesk.AutoCAD.Geometry.Point3d> { a, b });
                if (scored.Count != 2)
                    return $"expected 2 scored candidates, got {scored.Count}";
                ScoredPlacement top = scored[0], low = scored[1];
                if (Math.Abs(top.At.X - 2000) > 0.5)
                    return $"the bedroom-window spot outranked the central one ({top.Percent:0} vs {low.Percent:0})";
                if (top.Percent <= low.Percent)
                    return $"ranking did not separate the candidates ({top.Percent:0} vs {low.Percent:0})";
                bool saysWindow = low.Breakdown.Any(x => x.Note.Contains("BLOCKS") && x.Note.Contains("window")
                                                         && x.Note.Contains("STAIR-07"));
                bool saysPrivate = low.Breakdown.Any(x => x.Note.Contains("private") && x.Note.Contains("STAIR-05"));
                return Expect(saysWindow && saysPrivate,
                    "the loser's breakdown must explain BOTH defects (blocks the window [STAIR-07], private room " +
                    "[STAIR-05]); got: " + string.Join(" | ", low.Breakdown.Select(x => x.Note)));
            });

            Case(r, "place: candidate generation proposes ranked, feasible, public-room spots", () =>
            {
                List<ScoredPlacement> cands = PlacementEngine.Candidates(
                    PlacementSample.WithWindows(), CircKb(), "stair", 1000, 2000);
                if (cands.Count < 2)
                    return $"expected at least 2 candidates, got {cands.Count}";
                if (cands.Any(c => !c.Feasible))
                    return "an infeasible candidate was proposed";
                if (cands.Any(c => c.Room.Contains("Bedroom") || c.Room.Contains("Toilet")))
                    return "a candidate landed in a private room: " + string.Join(", ", cands.Select(c => c.Room));
                for (int i = 1; i < cands.Count; i++)
                    if (cands[i].Percent > cands[i - 1].Percent + 0.01)
                        return "candidates are not ranked by score";
                return null;
            });

            Case(r, "place: adjacency — toilet opening into the kitchen flagged; kitchen far from dining", () =>
            {
                List<KbAdjacency> matrix = RulesKb.ParseAdjacency(RulesKb.DefaultJson());
                if (!matrix.Any(x => x.Building == "residential"))
                    return "the shipped KB has no residential adjacency matrix";
                try
                {
                    RulesKb.ParseAdjacency("{ \"adjacency\": [ { \"building\": \"x\" } ] }");
                    return "a malformed adjacency entry parsed instead of throwing";
                }
                catch (InvalidOperationException) { }

                AdjacencyReport rep = AdjacencyCheck.Run(PlacementSample.BadKitchen(), "residential", matrix);
                bool toiletKitchen = rep.Violations.Any(f => f.Kind == "no-door"
                    && f.Rule == "ADJ-02" && Pair(f, "toilet", "kitchen"));
                bool kitchenDining = rep.Violations.Any(f => f.Kind == "near"
                    && f.Rule == "ADJ-01" && Pair(f, "kitchen", "dining"));
                bool toiletLivingOk = rep.Findings.Any(f => f.Applicable && f.Ok && Pair(f, "toilet", "living"));
                return Expect(toiletKitchen && kitchenDining && toiletLivingOk,
                    $"toilet->kitchen violated={toiletKitchen} kitchen-dining violated={kitchenDining} " +
                    $"toilet-living ok={toiletLivingOk}: " + rep.Summary());
            });

            Case(r, "place: healthy 2BHK adjacency — nothing violated, absent types skipped not judged", () =>
            {
                AdjacencyReport rep = AdjacencyCheck.Run(CirculationSample.TwoBhk(), "residential",
                    RulesKb.ParseAdjacency(RulesKb.DefaultJson()));
                if (rep.Violations.Any())
                    return "violations on the healthy plan: " + rep.Summary();
                return Expect(rep.Findings.Any(f => !f.Applicable),
                    "pairs whose room types are absent must be reported as not-applicable, not judged");
            });

            Case(r, "place: clearances — blocked swing, sliver walls, sofa gap, tight setback; healthy plan clean", () =>
            {
                ClearanceReport swing = ClearanceCheck.Run(PlacementSample.SwingBlocked(), CircKb());
                if (!swing.Violations.Any(v => v.Contains("CLR-02") && v.Contains("swing")))
                    return "no [CLR-02] swing violation for the 900 door in the 800-deep store: "
                           + string.Join(" | ", swing.Violations);

                ClearanceReport sliver = ClearanceCheck.Run(PlacementSample.SliverWalls(), CircKb());
                if (!sliver.Violations.Any(v => v.Contains("CLR-04") && v.Contains("300")))
                    return "no [CLR-04] sliver violation with the measured 300 mm gap: "
                           + string.Join(" | ", sliver.Violations);

                ClearanceReport sofa = ClearanceCheck.Run(PlacementSample.FurnitureClash(), CircKb());
                if (!sofa.Violations.Any(v => v.Contains("CLR-03") && v.Contains("400")))
                    return "no [CLR-03] furniture-gap violation with the measured 400 mm: "
                           + string.Join(" | ", sofa.Violations);

                ClearanceReport site = ClearanceCheck.Run(PlacementSample.WithSite(), CircKb());
                if (!site.Violations.Any(v => v.Contains("CLR-01") && v.Contains("900")))
                    return "no [CLR-01] setback violation with the measured 900 mm: "
                           + string.Join(" | ", site.Violations);

                ClearanceReport clean = ClearanceCheck.Run(PlacementSample.WithWindows(), CircKb());
                return Expect(clean.Violations.Count == 0,
                    "false positives on the healthy plan: " + string.Join(" | ", clean.Violations));
            });
        }

        private static bool Pair(AdjFinding f, string a, string b)
            => (f.A == a && f.B == b) || (f.A == b && f.B == a);

        // ---- Stage 28: advisory brief + confirm-gated propose-and-place ----

        private static void AdvisorPureCases(Result r)
        {
            Case(r, "advise: brief renders verdict + why (reachability/centrality/clearance) + alternatives", () =>
            {
                List<ScoredPlacement> scored = PlacementEngine.Score(
                    PlacementSample.WithWindows(), CircKb(), "stair", 1000, 2000,
                    new List<Autodesk.AutoCAD.Geometry.Point3d>
                    {
                        new Autodesk.AutoCAD.Geometry.Point3d(2000, 3000, 0),
                        new Autodesk.AutoCAD.Geometry.Point3d(6500, 750, 0),
                    });
                string brief = Advisor.Brief("stair", 1000, 2000, scored);
                foreach (string must in new[]
                {
                    "RECOMMENDATION", "ALTERNATIVES", "option 2",
                    "reachable",             // the reachability why (location aspect)
                    "circulation core",      // centrality, measured
                    "clear of the room's walls",   // clearance/fit, measured
                    "NOTHING IS BUILT", "place_proposal",
                })
                    if (!brief.Contains(must))
                        return $"the brief is missing '{must}':\n" + brief;
                return null;
            });

            Case(r, "advise: place_proposal is session- and confirm-gated (never places uninvited)", () =>
            {
                ProposalSession? was = ProposalSession.Current;
                try
                {
                    ProposalSession.Current = null;
                    string noSession = ToolRegistry.Execute("place_proposal", new JsonObject
                    { ["option"] = 1, ["confirm"] = true });
                    if (!noSession.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                        || !noSession.Contains("propose_placements"))
                        return "placing without a session must fail and teach the propose flow: " + noSession;

                    ProposalSession.Current = new ProposalSession
                    {
                        Element = "stair", W = 1000, D = 2000,
                        Options = PlacementEngine.Score(PlacementSample.WithWindows(), CircKb(), "stair",
                            1000, 2000, new List<Autodesk.AutoCAD.Geometry.Point3d>
                            { new Autodesk.AutoCAD.Geometry.Point3d(2000, 3000, 0) }),
                    };
                    string unconfirmed = ToolRegistry.Execute("place_proposal", new JsonObject
                    { ["option"] = 1, ["confirm"] = false });
                    if (!unconfirmed.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                        || !unconfirmed.Contains("confirm"))
                        return "an unconfirmed pick must be refused: " + unconfirmed;
                    if (ProposalSession.Current == null)
                        return "the refusal must keep the session (the user may still confirm)";

                    string badOption = ToolRegistry.Execute("place_proposal", new JsonObject
                    { ["option"] = 9, ["confirm"] = true });
                    return Expect(badOption.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                                  && badOption.Contains("1..1"),
                        "a nonexistent option must fail naming the valid range: " + badOption);
                }
                finally { ProposalSession.Current = was; }
            });
        }

        /// <summary>Stage 28, drawing-backed at x≈120000 (next free slot): propose two explicit
        /// spots in a real room -> ghost session with NOTHING built; an unconfirmed pick refused;
        /// the confirmed pick builds a REAL stair through the engine at the option's exact stored
        /// point; the session closes.</summary>
        private static void AdvisorBuildCase(Result r)
        {
            Case(r, "advise: propose -> nothing built; confirmed pick -> real stair at the stored point", () =>
            {
                WallReactor.Suspend();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        Guid ext = WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(120000, 0, 0), new Point3d(126000, 0, 0), new Point3d(126000, 4000, 0),
                            new Point3d(120000, 4000, 0), new Point3d(120000, 0, 0),
                        }, 200, "EXT-WALLS", false);
                        OpeningStore.Save(tr, db, new OpeningRecord
                        {
                            Id = Guid.NewGuid(), Family = "door", TypeKey = "single-swing",
                            HostId = ext, PosDist = 1500, Width = 1000, Hand = 0,   // entrance @(121500,0)
                        });
                        RoomStore.Save(tr, db, new RoomRecord
                        {
                            Id = Guid.NewGuid(), Name = "Lounge 28", Type = "living",
                            Seed = new Point3d(123000, 2000, 0),
                            Boundary = new List<Point3d>
                            {
                                new Point3d(120100, 100, 0), new Point3d(125900, 100, 0),
                                new Point3d(125900, 3900, 0), new Point3d(120100, 3900, 0),
                            },
                        });
                        WallHealer.HealAll(tr, db);
                    });
                }
                finally { WallReactor.Resume(); }

                int stairsBefore = CountStairs();
                string brief = ToolRegistry.Execute("propose_placements", new JsonObject
                {
                    ["element"] = "stair",
                    ["width"] = 1000,
                    ["depth"] = 2000,
                    // The tool raises the 2000 depth to the solver's real straight-run (~4540 at
                    // H3000), which fits this 5800x3800 room only horizontally — so both
                    // candidates hug the long south/north walls: rect inside the room AND a
                    // flight along a wall (the site guard refuses both a body on the shell and a
                    // free-standing stair in the middle of the room).
                    ["points"] = new JsonArray
                    {
                        new JsonArray { 123000.0, 700.0 }, new JsonArray { 123000.0, 3300.0 },
                    },
                });
                if (!brief.Contains("RECOMMENDATION"))
                    return "the proposal brief is missing its recommendation: " + Trunc(brief);
                if (ProposalSession.Current == null || ProposalSession.Current.Options.Count < 2)
                    return "the proposal session was not stored with both options";
                if (CountStairs() != stairsBefore)
                    return "proposing BUILT something — proposals must be ghosts only";

                string refuse = ToolRegistry.Execute("place_proposal", new JsonObject
                { ["option"] = 1, ["confirm"] = false });
                if (!refuse.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                    || CountStairs() != stairsBefore)
                    return "the unconfirmed pick must refuse and build nothing: " + Trunc(refuse);

                Point3d picked = ProposalSession.Current.Options[0].At;
                string placed = ToolRegistry.Execute("place_proposal", new JsonObject
                { ["option"] = 1, ["confirm"] = true });
                if (placed.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                    return "the confirmed pick failed: " + Trunc(placed);
                if (CountStairs() != stairsBefore + 1)
                    return $"expected exactly one new stair, got {CountStairs() - stairsBefore}";
                if (ProposalSession.Current != null)
                    return "the session must close after a successful placement";

                StairRecord? built = Txn.Run((tr, db) => StairStore.LoadAll(tr, db)
                    .FirstOrDefault(x => x.Path.Count > 0 && x.Path[0].X > 119000 && x.Path[0].X < 127000));
                if (built == null)
                    return "no stair record found in the x≈120000 region";
                // The BODY (walk centerline) must sit centred on the approved ghost rect — the
                // corner path is the rect's edge by design, so compare the centerline midpoint.
                List<Point3d> bcl = StairPath.Centerline(built.Path, built.Width, built.Side);
                Point3d mid = bcl[0] + (bcl[bcl.Count - 1] - bcl[0]) * 0.5;
                return Expect(mid.DistanceTo(picked) < 1.0,
                    $"the stair body is not centred on the picked option's stored point: body mid " +
                    $"({mid.X:0},{mid.Y:0}) vs picked ({picked.X:0},{picked.Y:0})");
            });
        }

        private static int CountStairs()
            => Txn.Run((tr, db) => StairStore.LoadAll(tr, db).Count);

        // ---- field fixes (thinking-termination transcript): stream assembly, pure ----

        private static void FieldFixPureCases(Result r)
        {
            Case(r, "update: version compare + bundle-root detection (self-serve updater)", () =>
            {
                // IsNewer drives the palette's UPDATE bar — a wrong comparison either nags
                // forever ("0.28.10" zip vs "0.28.10.0" assembly reading as different) or
                // never offers a real update; garbage from the feed must never read as newer.
                if (!UpdateChecker.IsNewer("0.29.0", "0.28.10.0"))
                    return "0.29.0 must be newer than assembly 0.28.10.0";
                if (UpdateChecker.IsNewer("0.28.10", "0.28.10.0"))
                    return "the zip's 0.28.10 IS the assembly's 0.28.10.0 — must not re-offer itself";
                if (UpdateChecker.IsNewer("0.28.9", "0.28.10.0"))
                    return "an older publish must never read as an update";
                if (UpdateChecker.IsNewer("banana", "0.28.10.0") || UpdateChecker.IsNewer("", "0.28.10.0"))
                    return "unparseable feed versions must never trigger an install";

                // Bundle-root detection separates the swappable install from a dev NETLOAD build.
                string? root = UpdateChecker.BundleRootFrom(
                    @"C:\Users\t\AppData\Roaming\Autodesk\ApplicationPlugins\GlenleyCore.bundle\Contents\Windows\CarsonCore.dll");
                if (root == null || !root.EndsWith("GlenleyCore.bundle", StringComparison.OrdinalIgnoreCase))
                    return "bundle DLL path did not resolve to its .bundle root: " + (root ?? "(null)");
                return Expect(UpdateChecker.BundleRootFrom(@"C:\dev\carson_2\load\CarsonCore.dll") == null,
                    "a dev load\\ path must NOT read as an updatable bundle install");
            });

            Case(r, "field: thinking blocks survive the stream into the history (signature intact)", () =>
            {
                JsonArray blocks = LlmClient.ParseSseForTest(new[]
                {
                    "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\"}}",
                    "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"plan the shell first\"}}",
                    "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"sig-abc123\"}}",
                    "{\"type\":\"content_block_stop\",\"index\":0}",
                    "{\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"tool_use\",\"id\":\"tu_1\",\"name\":\"draw_wall\"}}",
                    "{\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{}\"}}",
                    "{\"type\":\"content_block_stop\",\"index\":1}",
                    "{\"type\":\"content_block_start\",\"index\":2,\"content_block\":{\"type\":\"redacted_thinking\",\"data\":\"opaque\"}}",
                    "{\"type\":\"content_block_stop\",\"index\":2}",
                });
                if (blocks.Count != 3)
                    return $"expected 3 preserved blocks (thinking, tool_use, redacted), got {blocks.Count} — " +
                           "dropping thinking blocks is what terminated thinking-mode turns";
                var think = blocks[0] as JsonObject;
                if (think?["type"]?.GetValue<string>() != "thinking"
                    || think["thinking"]?.GetValue<string>() != "plan the shell first"
                    || think["signature"]?.GetValue<string>() != "sig-abc123")
                    return "the thinking block lost its text or signature: " + blocks[0]?.ToJsonString();
                if ((blocks[1] as JsonObject)?["type"]?.GetValue<string>() != "tool_use")
                    return "the tool_use block after thinking was lost";
                var red = blocks[2] as JsonObject;
                return Expect(red?["type"]?.GetValue<string>() == "redacted_thinking"
                              && red["data"]?.GetValue<string>() == "opaque",
                    "the redacted_thinking block must pass through verbatim: " + blocks[2]?.ToJsonString());
            });

            // FIELD REGRESSION — the self-test gate compared COUNTS only, so a successful wall
            // MOVE (edit_wall keeps every count identical) read as "drawing unchanged", the model
            // was told its real edit failed, and the session spiralled into delete/re-create
            // churn. The metrics now carry a geometric fingerprint.
            Case(r, "field: the self-test metrics detect a pure MOVE, not just a count change", () =>
            {
                FloorModel a = PlacementSample.WithWindows();
                FloorModel b = PlacementSample.WithWindows();
                if (Executor.GeoFingerprint(a) != Executor.GeoFingerprint(b))
                    return "identical plans must fingerprint identically";
                b.Walls[0].Centerline[0] = b.Walls[0].Centerline[0] + new Vector3d(50, 0, 0);
                return Expect(Executor.GeoFingerprint(a) != Executor.GeoFingerprint(b),
                    "a 50 mm wall move left the fingerprint unchanged — edit_wall would self-test " +
                    "as 'no change' again");
            });

            // FIELD REGRESSION — the AI proposed a 1000x3000 stair at H3000; the engine honestly
            // placed 11/16 treads and the "successful" stair reached nowhere. Stair proposals now
            // size the run from the solver.
            Case(r, "field: stair proposals size the run from the solver (no 11/16-tread stairs)", () =>
            {
                (double w1, double d1, string n1) = Advisor.StairFootprint("stair", 1000, 3000);
                if (w1 != 1000 || d1 < 4000 || n1.Length == 0)
                    return $"a 3000 run at H3000 must be raised to the solved length (~4540): got {d1:0}, " +
                           $"note '{Trunc(n1)}'";
                (double w2, double d2, string n2) = Advisor.StairFootprint("stair", 1000, 5000);
                if (d2 != 5000 || n2.Length != 0)
                    return "an already-long run must pass through untouched";
                (double w3, double d3, string n3) = Advisor.StairFootprint("column", 400, 400);
                return Expect(w3 == 400 && d3 == 400 && n3.Length == 0,
                    "non-stair elements must pass through untouched");
            });
        }

        // ---- field fixes (house-design transcript): rooms from walls + geometry-rich summary ----

        private static void FieldFixCases(Result r)
        {
            Case(r, "field: detect_rooms turns wall loops into rooms + corridor typing; idempotent", () =>
            {
                WallReactor.Suspend();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(140000, 0, 0), new Point3d(148000, 0, 0), new Point3d(148000, 5000, 0),
                            new Point3d(140000, 5000, 0), new Point3d(140000, 0, 0),
                        }, 200, "EXT-WALLS", false);
                        // A 1500-wide strip along the south: the corridor-shaped loop.
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(140000, 1500, 0), new Point3d(148000, 1500, 0),
                        }, 150, "INT-WALLS", false);
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(144000, 1500, 0), new Point3d(144000, 5000, 0),
                        }, 150, "INT-WALLS", false);
                        // A 1.2 m² WC-sized pocket (under the 1.5 m² room threshold) inside the
                        // NE room — field regression: such loops were skipped SILENTLY and the
                        // model was left guessing why its toilets never became rooms.
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(146000, 3000, 0), new Point3d(147200, 3000, 0),
                            new Point3d(147200, 4000, 0), new Point3d(146000, 4000, 0),
                            new Point3d(146000, 3000, 0),
                        }, 100, "INT-WALLS", false);
                        WallHealer.HealAll(tr, db);
                    });
                }
                finally { WallReactor.Resume(); }

                int Before() => Txn.Run((tr, db) => RoomStore.LoadAll(tr, db)
                    .Count(x => x.Boundary.Count >= 3 && RoomGeometry.Centroid(x.Boundary).X > 139000));

                int before = Before();
                string report = ToolRegistry.Execute("detect_rooms", new JsonObject());
                if (report.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                    return "detect_rooms failed: " + Trunc(report);
                int made = Before() - before;
                if (made != 3)
                    return $"expected 3 rooms in the x≈140000 layout (corridor + 2 rooms), got {made}";
                if (!report.Contains("NOT made into rooms") || !report.Contains("create_room"))
                    return "the under-threshold pocket must be REPORTED with the create_room fix, " +
                           "never skipped silently: " + Trunc(report);
                bool corridorTyped = Txn.Run((tr, db) => RoomStore.LoadAll(tr, db)
                    .Any(x => x.Type == "corridor" && x.Boundary.Count >= 3
                              && RoomGeometry.Centroid(x.Boundary).X > 139000
                              && RoomGeometry.Centroid(x.Boundary).Y < 1500));
                if (!corridorTyped)
                    return "the 1500-wide strip was not typed as a corridor";

                string again = ToolRegistry.Execute("detect_rooms", new JsonObject());
                if (Before() != before + 3)
                    return "re-running detect_rooms duplicated rooms (idempotence broken)";
                return Expect(again.Contains("already"),
                    "the idempotent re-run must SAY the loops are already covered: " + Trunc(again));
            });

            Case(r, "field: the drawing summary carries the host plan's geometry (no .lsp spelunking)", () =>
            {
                string s = DrawingSummary.Build();
                if (!s.Contains("PLAN CONTENTS"))
                    return "no PLAN CONTENTS block for a host-resident plan";
                return Expect(s.Contains("walls:") && s.Contains("->"),
                    "the summary lacks wall centerline coordinates: " + Trunc(s));
            });

            Case(r, "field: an impossible stair cannot be BUILT (wall-cross + wall-facing entry refused)", () =>
            {
                WallReactor.Suspend();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(160000, 0, 0), new Point3d(166000, 0, 0), new Point3d(166000, 4000, 0),
                            new Point3d(160000, 4000, 0), new Point3d(160000, 0, 0),
                        }, 200, "EXT-WALLS", false);
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(163000, 0, 0), new Point3d(163000, 4000, 0),
                        }, 150, "INT-WALLS", false);
                        RoomStore.Save(tr, db, new RoomRecord
                        {
                            Id = Guid.NewGuid(), Name = "Room A", Type = "living",
                            Seed = new Point3d(161500, 2000, 0),
                            Boundary = new List<Point3d>
                            {
                                new Point3d(160100, 100, 0), new Point3d(162925, 100, 0),
                                new Point3d(162925, 3900, 0), new Point3d(160100, 3900, 0),
                            },
                        });
                        RoomStore.Save(tr, db, new RoomRecord
                        {
                            Id = Guid.NewGuid(), Name = "Room B", Type = "bedroom",
                            Seed = new Point3d(164500, 2000, 0),
                            Boundary = new List<Point3d>
                            {
                                new Point3d(163075, 100, 0), new Point3d(165900, 100, 0),
                                new Point3d(165900, 3900, 0), new Point3d(163075, 3900, 0),
                            },
                        });
                        WallHealer.HealAll(tr, db);
                    });
                }
                finally { WallReactor.Resume(); }

                // (a) the body would run straight THROUGH the internal wall — refused on any side.
                string cross = Txn.Run((tr, db) => StairCommands.CreateStair(tr, db,
                    new List<Point3d> { new Point3d(161000, 2000, 0), new Point3d(165000, 2000, 0) },
                    3000, 1000, 0));
                if (!cross.StartsWith("error", StringComparison.OrdinalIgnoreCase) || !cross.Contains("CROSS"))
                    return "a stair through a wall was not refused: " + Trunc(cross);

                // (b) the first riser backs onto the west wall — nobody could step on. Refused.
                string facing = Txn.Run((tr, db) => StairCommands.CreateStair(tr, db,
                    new List<Point3d> { new Point3d(160400, 2000, 0), new Point3d(162800, 2000, 0) },
                    3000, 1000, 0));
                if (!facing.StartsWith("error", StringComparison.OrdinalIgnoreCase) || !facing.Contains("ENTRY"))
                    return "a stair whose entry faces the wall was not refused: " + Trunc(facing);

                // (c) a clean flight ALONG the internal wall still builds (the site guard also
                // requires the body to hug a wall now — a mid-room flight is FREE-STANDING).
                string ok = Txn.Run((tr, db) => StairCommands.CreateStair(tr, db,
                    new List<Point3d> { new Point3d(162800, 700, 0), new Point3d(162800, 3300, 0) },
                    3000, 1000, 0));
                return Expect(ok.StartsWith("stair created", StringComparison.OrdinalIgnoreCase),
                    "the legitimate in-room stair was blocked by the site guard: " + Trunc(ok));
            });

            Case(r, "field: create_room over an existing room REPLACES it in place (no stacked duplicate)", () =>
            {
                int Count() => Txn.Run((tr, db) => RoomStore.LoadAll(tr, db)
                    .Count(x => x.Boundary.Count >= 3 && RoomGeometry.Centroid(x.Boundary).X > 159000
                                                      && RoomGeometry.Centroid(x.Boundary).X < 163000));
                int before = Count();
                string result = ToolRegistry.Execute("create_room", new JsonObject
                {
                    ["name"] = "Studio",
                    ["room_type"] = "living",
                    ["corners"] = new JsonArray
                    {
                        new JsonArray { 160100.0, 100.0 }, new JsonArray { 162925.0, 100.0 },
                        new JsonArray { 162925.0, 3900.0 }, new JsonArray { 160100.0, 3900.0 },
                    },
                });
                if (result.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                    return "create_room failed: " + Trunc(result);
                if (!result.Contains("replaced the existing"))
                    return "the result must SAY it replaced the covered room: " + Trunc(result);
                if (Count() != before)
                    return $"a duplicate room record was stacked ({before} -> {Count()})";
                return Expect(Txn.Run((tr, db) => RoomStore.LoadAll(tr, db)
                        .Any(x => x.Name == "Studio")) &&
                    !Txn.Run((tr, db) => RoomStore.LoadAll(tr, db).Any(x => x.Name == "Room A")),
                    "the covered 'Room A' record was not renamed to 'Studio' in place");
            });

            // FIELD REGRESSION (boundary dialog) — create_room without corners and the hatch_area
            // fallback used Editor.TraceBoundary; every failed trace popped AutoCAD's modal
            // "Boundary Definition Error" dialog (twice per attempt with the zoom-retry), which
            // the field user hit over and over while the agent worked. Both now walk the stored
            // wall centerline graph — provable HERE precisely because no view exists headless:
            // the old path could never have passed this.
            Case(r, "field: create_room/hatch_area derive the loop from the WALL GRAPH (no screen trace)", () =>
            {
                WallReactor.Suspend();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(180000, 0, 0), new Point3d(188000, 0, 0), new Point3d(188000, 5000, 0),
                            new Point3d(180000, 5000, 0), new Point3d(180000, 0, 0),
                        }, 200, "EXT-WALLS", false);
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(183000, 0, 0), new Point3d(183000, 5000, 0),
                        }, 150, "INT-WALLS", false);
                        WallHealer.HealAll(tr, db);
                    });
                }
                finally { WallReactor.Resume(); }

                string room = ToolRegistry.Execute("create_room", new JsonObject
                { ["x"] = 181500.0, ["y"] = 2500.0, ["name"] = "Graph Room", ["room_type"] = "living" });
                if (room.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                    return "create_room without corners must resolve the loop from the wall graph: " + Trunc(room);
                bool saved = Txn.Run((tr, db) => RoomStore.LoadAll(tr, db).Any(x => x.Name == "Graph Room"
                    && x.Boundary.Count >= 4
                    && RoomGeometry.Contains(x.Boundary, new Point3d(181500, 2500, 0))));
                if (!saved)
                    return "the graph-derived room record is missing or does not contain its seed";

                string hatched = ToolRegistry.Execute("hatch_area", new JsonObject
                { ["x"] = 185500.0, ["y"] = 2500.0, ["pattern"] = "ANSI31" });
                if (hatched.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                    || !hatched.Contains("enclosed wall loop"))
                    return "hatch_area must fall back to the wall-graph loop on the roomless side: " + Trunc(hatched);

                string outside = ToolRegistry.Execute("create_room", new JsonObject
                { ["x"] = 179000.0, ["y"] = 2500.0 });
                return Expect(outside.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                              && outside.Contains("corners"),
                    "a point in no loop must fail closed and teach the corners fallback: " + Trunc(outside));
            });

            // FIELD RULES (stair form) — a house stair is a folded U unless the user explicitly
            // asks for another shape, it lives INSIDE the plan, and one long side must run along
            // a wall (exterior preferred). The U is synthesized by the ENGINE from two points;
            // free-standing placements are refused by the site guard from any caller.
            Case(r, "field: draw_stair defaults to a folded U along the wall; FREE-STANDING is refused", () =>
            {
                // (a) two points, no shape -> the standard U, folded to the side that fits
                // (the first fold probe points INTO the west wall; the engine must retry).
                string u = ToolRegistry.Execute("draw_stair", new JsonObject
                {
                    ["corners"] = new JsonArray
                    {
                        new JsonArray { 180600.0, 600.0 }, new JsonArray { 180600.0, 3000.0 },
                    },
                });
                if (!u.StartsWith("stair created", StringComparison.OrdinalIgnoreCase)
                    || !u.Contains("FOLDED switchback") || !u.Contains("auto-built as a U"))
                    return "two corners without a shape must build the default folded U: " + Trunc(u);

                // (b) mid-space in the big roomless loop: no wall anywhere near either fold ->
                // refused as free-standing, teaching the wall rule. Nothing may be drawn.
                int before = CountStairs();
                string free = ToolRegistry.Execute("draw_stair", new JsonObject
                {
                    ["corners"] = new JsonArray
                    {
                        new JsonArray { 185500.0, 800.0 }, new JsonArray { 185500.0, 3000.0 },
                    },
                });
                if (!free.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                    || !free.Contains("FREE-STANDING") || CountStairs() != before)
                    return "a stair with no wall along its body must be refused unbuilt: " + Trunc(free);

                // (c) shape:'straight' is honoured when explicitly requested (along the east wall).
                string straight = ToolRegistry.Execute("draw_stair", new JsonObject
                {
                    ["shape"] = "straight",
                    ["corners"] = new JsonArray
                    {
                        new JsonArray { 187500.0, 600.0 }, new JsonArray { 187500.0, 4600.0 },
                    },
                });
                return Expect(straight.StartsWith("stair created", StringComparison.OrdinalIgnoreCase)
                              && !straight.Contains("FOLDED"),
                    "an explicit straight flight along the wall must build as given: " + Trunc(straight));
            });

            // FIELD REGRESSIONS (room-store integrity, one case, three invariants):
            //  1. a pointed-at TINY loop is a room — the field 1.3 m² toilet was refused by the
            //     blanket 1.5 m² threshold and the AI burned rounds passing corners instead;
            //  2. corners that blanket SEVERAL rooms are refused — the old FirstOrDefault match
            //     renamed a different room per call (round-robin) until the plan was destroyed;
            //  3. a degenerate (boundary-less) record cannot be SAVED — such records are
            //     invisible to every reader, which read in the field as "my rooms disappeared".
            Case(r, "field: room-store integrity — tiny loop OK, multi-room corners refused, degenerate save throws", () =>
            {
                WallReactor.Suspend();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(189000, 0, 0), new Point3d(190200, 0, 0), new Point3d(190200, 1200, 0),
                            new Point3d(189000, 1200, 0), new Point3d(189000, 0, 0),
                        }, 150, "INT-WALLS", false);
                        WallHealer.HealAll(tr, db);
                    });
                }
                finally { WallReactor.Resume(); }

                string tiny = ToolRegistry.Execute("create_room", new JsonObject
                { ["x"] = 189600.0, ["y"] = 600.0, ["name"] = "WC", ["room_type"] = "toilet" });
                if (tiny.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                    return "a pointed-at ~1.1 m2 cubicle must be creatable (the field toilet was 1.3 m2): " + Trunc(tiny);

                int before = Txn.Run((tr, db) => RoomStore.LoadAll(tr, db).Count);
                string multi = ToolRegistry.Execute("create_room", new JsonObject
                {
                    ["name"] = "Blanket",
                    ["room_type"] = "living",
                    ["corners"] = new JsonArray
                    {
                        new JsonArray { 180050.0, 50.0 }, new JsonArray { 190300.0, 50.0 },
                        new JsonArray { 190300.0, 3000.0 }, new JsonArray { 180050.0, 3000.0 },
                    },
                });
                if (!multi.StartsWith("error", StringComparison.OrdinalIgnoreCase) || !multi.Contains("cover"))
                    return "corners spanning several rooms must be refused with the count: " + Trunc(multi);
                if (Txn.Run((tr, db) => RoomStore.LoadAll(tr, db).Count) != before
                    || !Txn.Run((tr, db) => RoomStore.LoadAll(tr, db).Any(x => x.Name == "Graph Room"))
                    || !Txn.Run((tr, db) => RoomStore.LoadAll(tr, db).Any(x => x.Name == "WC")))
                    return "the refused blanket create still changed the store";

                try
                {
                    Txn.Run((tr, db) => RoomStore.Save(tr, db,
                        new RoomRecord { Id = Guid.NewGuid(), Name = "Ghost" }));
                    return "saving a room with no boundary must throw — an invisible record IS the " +
                           "field's 'my rooms disappeared'";
                }
                catch (System.Exception ex)
                {
                    return Expect(ex.Message.Contains("degenerate"),
                        "the degenerate-save refusal must say why: " + ex.Message);
                }
            });

            // FIELD REGRESSION — delete_objects had NO path to a wall at all (AXIS/FACE weren't in
            // its kind map), so a user trying to delete a wall got nothing — it just sat there,
            // reading as permanently "locked". kind:"wall" now erases the centerline master (+ its
            // hosted opening records, which would otherwise orphan invisibly) and re-heals; it must
            // stay OPT-IN (kind:"any" must NOT reach for it — walls are structural).
            Case(r, "field: delete_objects kind=wall removes a wall + its hosted opening; 'any' does not", () =>
            {
                Guid intId = Guid.Empty;
                WallReactor.Suspend();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(190600, 0, 0), new Point3d(196600, 0, 0), new Point3d(196600, 5000, 0),
                            new Point3d(190600, 5000, 0), new Point3d(190600, 0, 0),
                        }, 200, "EXT-WALLS", false);
                        intId = WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(193600, 0, 0), new Point3d(193600, 5000, 0),
                        }, 150, "INT-WALLS", false);
                        OpeningStore.Save(tr, db, new OpeningRecord
                        {
                            Id = Guid.NewGuid(), Family = "door", TypeKey = "single-swing",
                            HostId = intId, PosDist = 2500, Width = 900, Hand = 0,
                        });
                        WallHealer.HealAll(tr, db);
                    });
                }
                finally { WallReactor.Resume(); }

                bool IntStillThere() => Txn.Run((tr, db) => WallBuilder.EnumerateMasters(tr, db).Any(w => w.Id == intId));
                int OpeningCount() => Txn.Run((tr, db) => OpeningStore.LoadAll(tr, db).Count(o => o.HostId == intId));

                if (!IntStillThere() || OpeningCount() != 1)
                    return "setup failed: interior wall or its hosted door is missing before the test";

                string anyAttempt = ToolRegistry.Execute("delete_objects", new JsonObject
                { ["points"] = new JsonArray { new JsonArray { 193600.0, 2500.0 } } });
                if (!IntStillThere())
                    return "kind:any must NOT delete a wall (structural — opt-in only): " + Trunc(anyAttempt);

                string wallDelete = ToolRegistry.Execute("delete_objects", new JsonObject
                {
                    ["points"] = new JsonArray { new JsonArray { 193600.0, 2500.0 } },
                    ["kind"] = "wall",
                });
                if (wallDelete.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                    return "kind:wall must delete the interior wall under the point: " + Trunc(wallDelete);
                if (!wallDelete.Contains("wall"))
                    return "the result must name what it deleted: " + Trunc(wallDelete);
                if (IntStillThere())
                    return "the wall is still present after kind:wall delete";
                return Expect(OpeningCount() == 0,
                    "the door hosted on the deleted wall must not linger as an orphan record");
            });

            // FIELD REGRESSION — kind=wall erased EVERY wall within tolerance of the point, not
            // the one meant: aimed at a short scrap, it also took the exterior shell 100 mm away
            // (well inside the 1000 mm default) plus all its hosted doors/windows, and the whole
            // shell had to be rebuilt by hand. The contract is nearest-only, with each victim
            // named in the result.
            Case(r, "field: delete_objects kind=wall takes only the NEAREST wall, and names it", () =>
            {
                Guid longId = Guid.Empty, shortId = Guid.Empty;
                WallReactor.Suspend();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        longId = WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(215000, 0, 0), new Point3d(221000, 0, 0),
                        }, 200, "EXT-WALLS", false);
                        shortId = WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(215000, 300, 0), new Point3d(216000, 300, 0),
                        }, 150, "INT-WALLS", false);
                        WallHealer.HealAll(tr, db);
                    });
                }
                finally { WallReactor.Resume(); }

                bool Alive(Guid id) => Txn.Run((tr, db) =>
                    WallBuilder.EnumerateMasters(tr, db).Any(w => w.Id == id));

                // (215500,300): on the short wall's centerline, 300 mm from the long one —
                // BOTH are inside the default tolerance; only the nearest may go.
                string del = ToolRegistry.Execute("delete_objects", new JsonObject
                {
                    ["points"] = new JsonArray { new JsonArray { 215500.0, 300.0 } },
                    ["kind"] = "wall",
                });
                if (del.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                    return "the nearest-wall delete failed: " + Trunc(del);
                if (Alive(shortId))
                    return "the aimed-at wall survived the delete";
                if (!Alive(longId))
                    return "the delete took the NEIGHBOURING wall too (nearest-only contract broken)";
                return Expect(del.Contains("INT-WALLS"),
                    "the result must NAME the deleted wall (role/length/span): " + Trunc(del));
            });

            Case(r, "field: delete_objects kind=schedule removes the CCSCHED stack for good (no points needed)", () =>
            {
                // Field failure: erased schedule tables resurrected on the next heal, and the AI
                // had NO kind that matched them — the user could not delete the schedule at all.
                string missing = ToolRegistry.Execute("delete_objects", new JsonObject { ["kind"] = "schedule" });
                if (!missing.StartsWith("error", StringComparison.OrdinalIgnoreCase) || !missing.Contains("CCSCHED"))
                    return "with no schedules placed the tool must fail closed teaching CCSCHED: " + Trunc(missing);
                string noPts = ToolRegistry.Execute("delete_objects", new JsonObject { ["kind"] = "stair" });
                if (!noPts.StartsWith("error", StringComparison.OrdinalIgnoreCase) || !noPts.Contains("point"))
                    return "every other kind still requires points: " + Trunc(noPts);

                Txn.Run((tr, db) => Schedules.Place(tr, db, new Point3d(210000, 0, 0)));
                string del = ToolRegistry.Execute("delete_objects", new JsonObject { ["kind"] = "tables" }); // alias
                int left = Txn.Run((tr, db) => SchedTables(tr, db).Count);
                Txn.Run((tr, db) => Schedules.Refresh(tr, db));   // a later heal must NOT re-create them
                int after = Txn.Run((tr, db) => SchedTables(tr, db).Count);
                return Expect(del.Contains("3 schedule table(s) deleted") && left == 0 && after == 0,
                    $"del='{Trunc(del)}' left={left} after={after}");
            });

            Case(r, "field: shifting a wall PAST a room's seed re-syncs its boundary (no stale area lines)", () =>
            {
                // Field failure: moving a partition left the room's old A-AREA boundary standing.
                // The seed-first refresh matched the stale seed into the NEIGHBOUR's grown loop
                // (wrong shape adopted) or into no loop at all (stale boundary redrawn verbatim).
                // Rooms must FOLLOW their walls: boundary succession first, seed re-anchored after.
                Guid idA = Guid.NewGuid(), idB = Guid.NewGuid();
                WallReactor.Suspend();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(200000, 0, 0), new Point3d(208000, 0, 0),
                            new Point3d(208000, 4000, 0), new Point3d(200000, 4000, 0),
                            new Point3d(200000, 0, 0),
                        }, 200, "EXT-WALLS", false);
                        WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(204000, 0, 0), new Point3d(204000, 4000, 0),
                        }, 150, "INT-WALLS", false);
                        WallHealer.HealAll(tr, db);
                        List<Point3d>? bA = RoomDetect.FaceAt(tr, db, new Point3d(202000, 2000, 0));
                        List<Point3d>? bB = RoomDetect.FaceAt(tr, db, new Point3d(206000, 2000, 0));
                        if (bA == null || bB == null)
                            throw new InvalidOperationException("setup: the two room loops were not found");
                        var ra = new RoomRecord
                        {
                            Id = idA, Name = "Room A", Seed = new Point3d(202000, 2000, 0),
                            Boundary = bA, TagLoc = new Point3d(202000, 2000, 0), HasTag = false,
                        };
                        var rb = new RoomRecord
                        {
                            Id = idB, Name = "Room B", Seed = new Point3d(206000, 2000, 0),
                            Boundary = bB, TagLoc = new Point3d(206000, 2000, 0), HasTag = false,
                        };
                        RoomStore.Save(tr, db, ra); RoomBuilder.Draw(tr, db, ra);
                        RoomStore.Save(tr, db, rb); RoomBuilder.Draw(tr, db, rb);
                    });
                }
                finally { WallReactor.Resume(); }

                // Shift the divider from x=204000 to x=201000 — PAST room A's seed at 202000.
                string result = ToolRegistry.Execute("edit_wall", new JsonObject
                {
                    ["at"] = new JsonArray { new JsonArray { 204000.0, 2000.0 } },
                    ["points"] = new JsonArray
                    {
                        new JsonArray { 201000.0, 0.0 }, new JsonArray { 201000.0, 4000.0 },
                    },
                });

                double aMaxX = 0, bMinX = 0, drawnAMaxX = 0;
                bool aSeedIn = false, distinct = false;
                Txn.Run((tr, db) =>
                {
                    List<RoomRecord> rooms = RoomStore.LoadAll(tr, db);
                    RoomRecord? ra = rooms.Find(x => x.Id == idA);
                    RoomRecord? rb = rooms.Find(x => x.Id == idB);
                    if (ra == null || rb == null)
                        return;
                    aMaxX = ra.Boundary.Max(p => p.X);
                    bMinX = rb.Boundary.Min(p => p.X);
                    aSeedIn = RoomGeometry.Contains(ra.Boundary, ra.Seed);
                    distinct = Math.Abs(RoomGeometry.Area(ra.Boundary) - RoomGeometry.Area(rb.Boundary)) > 1e6;
                    // The DRAWN A-AREA polyline must have followed too — a stale one is the field bug.
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var msr = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                    foreach (ObjectId oid in msr)
                        if (tr.GetObject(oid, OpenMode.ForRead) is Autodesk.AutoCAD.DatabaseServices.Polyline pl
                            && WallXData.TryReadId(pl, WallXData.RoomMarker, out Guid g) && g == idA)
                            for (int i = 0; i < pl.NumberOfVertices; i++)
                                drawnAMaxX = Math.Max(drawnAMaxX, pl.GetPoint3dAt(i).X);
                });
                return Expect(!result.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                              && Math.Abs(aMaxX - 200925) < 5       // A follows: 201000 − 150/2
                              && Math.Abs(bMinX - 201075) < 5       // B grew up to the shifted wall
                              && aSeedIn && distinct                // seed re-anchored; not B's twin
                              && drawnAMaxX > 0 && drawnAMaxX < 200930,   // old area lines GONE
                    $"result='{Trunc(result)}' aMaxX={aMaxX:0} bMinX={bMinX:0} seedIn={aSeedIn} " +
                    $"distinct={distinct} drawnAMaxX={drawnAMaxX:0}");
            });

            Case(r, "field: a stair with NO location given places itself — a U along an EXTERIOR wall", () =>
            {
                // Field rule: no placement instruction -> Glenley decides, never invents corners.
                // The default is deterministic: longest exterior run first, first flight along
                // that wall, body opening into the plan, full site validation before building.
                // A SIDE database (one clean shell) keeps the candidate scan deterministic — in
                // the shared eval drawing the longest exterior wall would be some other case's.
                string res = "";
                StairRecord? st = null;
                Database prevWdb = HostApplicationServices.WorkingDatabase;
                using (var sdb = new Database(true, true))
                {
                    // Regions/blocks the heal and the stair build create must evaluate against
                    // the side db — same WorkingDatabase dance as ProjectEdit.EditFloor.
                    HostApplicationServices.WorkingDatabase = sdb;
                    try
                    {
                        using (Transaction t = sdb.TransactionManager.StartTransaction())
                        {
                            WallBuilder.CreateAxis(t, sdb, new List<Point3d>
                            {
                                new Point3d(0, 0, 0), new Point3d(8000, 0, 0),
                                new Point3d(8000, 6000, 0), new Point3d(0, 6000, 0),
                                new Point3d(0, 0, 0),
                            }, 200, "EXT-WALLS", false);
                            WallHealer.HealAll(t, sdb);
                            res = StairCommands.CreateStairAuto(t, sdb, 0, 1000);
                            st = StairStore.LoadAll(t, sdb).FirstOrDefault();
                            t.Commit();
                        }
                    }
                    finally { HostApplicationServices.WorkingDatabase = prevWdb; }
                }
                if (res.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                    return "auto placement refused: " + Trunc(res);
                if (st == null)
                    return "no stair record was stored in the shell";
                int flights = st.Profile.Count(p => !p.Landing);
                int landings = st.Profile.Count(p => p.Landing);
                // The chosen start: first candidate of the longest run (the bottom 8000 wall),
                // one width off the corner, walk centerline at face + half width (100+500+60).
                bool atDefault = Math.Abs(st.Path[0].X - 1000) < 1 && Math.Abs(st.Path[0].Y - 660) < 1;
                return Expect(flights == 2 && landings >= 1 && atDefault
                              && res.Contains("DEFAULT spot"),
                    $"flights={flights} landings={landings} start=({st.Path[0].X:0},{st.Path[0].Y:0}) " +
                    $"res='{Trunc(res)}'");
            });

            // LAST of all cases: binding level 0 to a floor FILE changes how every later floor
            // read resolves — nothing may run after this.
            Case(r, "field: setup_project scaffolds floor files; a wall over the EMPTY floor routes into it", () =>
            {
                // The temp work dir survives between eval runs — a leftover eval-L*.dwg from the
                // previous run would be reused (setup_project is idempotent by design) and its
                // old wall would break this case's counts. Start from clean files.
                string projDir = Txn.Run((tr, db) => ProjectModel.ProjectDir(db));
                foreach (string f in new[] { "eval-L0.dwg", "eval-L1.dwg" })
                    try { File.Delete(Path.Combine(projDir, f)); } catch { }

                string rep = ToolRegistry.Execute("setup_project", new JsonObject
                {
                    ["project"] = "eval",
                    ["floors"] = 2,
                    ["names"] = "Ground,First",
                    ["base_x"] = 0.0,
                    ["base_y"] = 200000.0,
                    ["spacing"] = 40000.0,
                });
                if (rep.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                    return "setup_project failed: " + Trunc(rep);
                if (!rep.Contains("floor [0]") || !rep.Contains("floor [1]"))
                    return "the scaffold report is missing its floors: " + Trunc(rep);

                string wall = ToolRegistry.Execute("draw_wall", new JsonObject
                {
                    ["points"] = new JsonArray
                    {
                        new JsonArray { 2000.0, 202000.0 }, new JsonArray { 8000.0, 202000.0 },
                    },
                    ["role"] = "exterior",
                });
                if (!wall.Contains("eval-L0.dwg"))
                    return "the wall over the empty floor xref did NOT route into its file " +
                           "(the empty-claim fix): " + Trunc(wall);

                FloorModel m = Txn.Run((tr, db) =>
                {
                    FloorTarget? t = FloorReader.Resolve(tr, db, "Ground", out string err);
                    return t == null ? new FloorModel() : FloorReader.Read(tr, db, t);
                });
                if (m.Walls.Count != 1)
                    return $"expected the routed wall inside eval-L0.dwg, found {m.Walls.Count}";

                // FIELD REGRESSION — registering floor files used to make HOST-resident CC
                // geometry (this eval drawing is full of it) invisible to every floor-scoped
                // consumer at once: analyze_circulation / check_adjacency / resolve_target /
                // draw_section all answered "No X found in the searched floor(s)" while a whole
                // two-storey plan sat in the host. The host must appear as a searchable floor.
                bool hostListed = Txn.Run((tr, db) =>
                    FloorReader.All(tr, db).Any(t => t.File.Length == 0));
                return Expect(hostListed,
                    "host-resident walls must surface as a '(host drawing)' floor target " +
                    "alongside the file-bound floors");
            });
        }

        /// <summary>Stage 26, drawing-backed: build a REAL two-room plan (walls + hosted doors +
        /// stored rooms) at x≈100000 — past every existing far-offset slot (ingest 20000, trace
        /// 40000, adopt 60000, edit_wall 15000/80000) — read it back through the SAME Stage-16
        /// reader the tool uses, and analyze. Proves the probe logic works against Stage-9
        /// inner-face boundaries and Stage-4 opening records, not just the hand-built sample.</summary>
        private static void CirculationBuildCase(Result r)
        {
            Case(r, "circ: built plan (walls+doors+rooms) analyzes through the Stage-16 reader", () =>
            {
                WallReactor.Suspend();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        Guid ext = WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(100000, 0, 0), new Point3d(106000, 0, 0), new Point3d(106000, 4000, 0),
                            new Point3d(100000, 4000, 0), new Point3d(100000, 0, 0),
                        }, 200, "EXT-WALLS", false);
                        Guid mid = WallBuilder.CreateAxis(tr, db, new List<Point3d>
                        {
                            new Point3d(103000, 0, 0), new Point3d(103000, 4000, 0),
                        }, 150, "INT-WALLS", false);
                        OpeningStore.Save(tr, db, new OpeningRecord
                        {
                            Id = Guid.NewGuid(), Family = "door", TypeKey = "single-swing",
                            HostId = ext, PosDist = 1500, Width = 1000, Hand = 0,   // entrance @(101500,0)
                        });
                        OpeningStore.Save(tr, db, new OpeningRecord
                        {
                            Id = Guid.NewGuid(), Family = "door", TypeKey = "single-swing",
                            HostId = mid, PosDist = 2000, Width = 900, Hand = 0,    // internal @(103000,2000)
                        });
                        RoomStore.Save(tr, db, new RoomRecord
                        {
                            Id = Guid.NewGuid(), Name = "Lounge", Type = "living",
                            Seed = new Point3d(101500, 2000, 0),
                            Boundary = new List<Point3d>
                            {
                                new Point3d(100100, 100, 0), new Point3d(102925, 100, 0),
                                new Point3d(102925, 3900, 0), new Point3d(100100, 3900, 0),
                            },
                        });
                        RoomStore.Save(tr, db, new RoomRecord
                        {
                            Id = Guid.NewGuid(), Name = "Bed", Type = "bedroom",
                            Seed = new Point3d(104500, 2000, 0),
                            Boundary = new List<Point3d>
                            {
                                new Point3d(103075, 100, 0), new Point3d(105900, 100, 0),
                                new Point3d(105900, 3900, 0), new Point3d(103075, 3900, 0),
                            },
                        });
                        WallHealer.HealAll(tr, db);
                    });
                }
                finally { WallReactor.Resume(); }

                FloorModel m = Txn.Run((tr, db) => FloorReader.Read(tr, db, new FloorTarget()));
                // The throwaway eval drawing holds every other case's geometry too — keep only
                // this case's far-offset region.
                m.Walls.RemoveAll(w => w.Centerline.Count == 0 || w.Centerline[0].X < 99000);
                m.Rooms.RemoveAll(x => x.Centroid.X < 99000);
                m.Openings.RemoveAll(o => o.Center.X < 99000);
                m.Stairs.RemoveAll(s => s.Centroid.X < 99000);

                CirculationReport rep = Circulation.Analyze(m, CircKb());
                if (rep.Rooms.Count != 2)
                    return $"expected 2 rooms after the region filter, got {rep.Rooms.Count}";
                if (rep.Entrance.Length == 0 || !rep.Entrance.Contains("1000"))
                    return "the 1000mm exterior door was not recognized as the entrance: " + rep.Entrance;
                RoomFinding? bed = rep.Rooms.FirstOrDefault(f => f.Room == "Bed");
                if (bed == null || !bed.Reachable)
                    return "the bedroom behind the internal door reads unreachable";
                if (Math.Abs(bed.NarrowestMm - 900) > 0.5)
                    return $"bedroom narrowest {bed.NarrowestMm:0}, expected 900 (the internal door)";
                return Expect(rep.Violations.Count == 0,
                    "unexpected violations: " + string.Join(" | ", rep.Violations));
            });
        }

        // ---- plumbing ----

        private static ResolvedIntent Resolve(string request)
            => Txn.Run((tr, db) => TargetFinder.Resolve(tr, db, request));

        private static List<string> ToolNames()
            => ToolRegistry.Definitions().OfType<JsonObject>()
                .Select(d => d["name"]?.GetValue<string>() ?? "").Where(n => n.Length > 0).ToList();

        // ---- group: sheet-set export (export_sheets / CCSHEETS) — side databases + temp files
        // only, so the group runs on any drawing, headless or not, and never touches it ----

        private static void SheetCases(Result r)
        {
            string dir = Path.Combine(Path.GetTempPath(), "carson-eval-sheets");
            Directory.CreateDirectory(dir);
            string src = Path.Combine(dir, "plan.dwg");
            string outFile = Path.Combine(dir, "plan-sheets.dwg");
            string keep = Path.Combine(dir, "keep.dwg");
            foreach (string f in new[] { src, outFile, keep, Path.Combine(dir, "empty.dwg") })
                try { File.Delete(f); } catch { }

            SheetData? data = null;   // case 1 collects; the fail-closed case reuses it

            Case(r, "sheets: a saved plan exports to cover + plan + schedules; verified by re-opening", () =>
            {
                data = MakeSheetSourcePlan(src);
                string report = SheetSet.Build(data, new SheetOptions());
                if (!report.StartsWith("sheet set created", StringComparison.OrdinalIgnoreCase))
                    return "build refused: " + Trunc(report);

                int layouts = 0, viewports = 0, tables = 0, texts = 0, xrefs = 0;
                bool stamped = false, planLayout = false, locked = false;
                double scale = 0;
                using (var chk = new Database(false, true))
                {
                    chk.ReadDwgFile(outFile, FileOpenMode.OpenForReadAndAllShare, true, null);
                    chk.CloseInput(true);
                    using (Transaction t = chk.TransactionManager.StartTransaction())
                    {
                        var nod = (DBDictionary)t.GetObject(chk.NamedObjectsDictionaryId, OpenMode.ForRead);
                        stamped = nod.Contains(SheetSet.MarkerDict);
                        var dict = (DBDictionary)t.GetObject(chk.LayoutDictionaryId, OpenMode.ForRead);
                        foreach (DBDictionaryEntry e in dict)
                        {
                            var lay = (Layout)t.GetObject(e.Value, OpenMode.ForRead);
                            if (string.Equals(lay.LayoutName, "Model", StringComparison.OrdinalIgnoreCase))
                                continue;
                            layouts++;
                            if (lay.LayoutName.Contains("FLOOR PLAN"))
                                planLayout = true;
                            var pbtr = (BlockTableRecord)t.GetObject(lay.BlockTableRecordId, OpenMode.ForRead);
                            foreach (ObjectId oid in pbtr)
                            {
                                DBObject o = t.GetObject(oid, OpenMode.ForRead);
                                if (o is Viewport vp) { viewports++; locked = vp.Locked; scale = vp.CustomScale; }
                                else if (o is Table) tables++;
                                else if (o is DBText) texts++;
                            }
                        }
                        var bt = (BlockTable)t.GetObject(chk.BlockTableId, OpenMode.ForRead);
                        foreach (ObjectId bid in bt)
                            if (((BlockTableRecord)t.GetObject(bid, OpenMode.ForRead)).IsFromExternalReference)
                                xrefs++;
                    }
                }
                // 9×6 m plan + 1 m pad on an A1 viewport fits 1:20 — the standard-scale pick.
                return Expect(layouts == 3 && planLayout && viewports == 1 && locked
                              && Math.Abs(scale - 0.05) < 1e-6
                              && tables == 5 && texts >= 20 && xrefs == 1 && stamped
                              && report.Contains("1:20") && report.Contains("1 door(s)")
                              && report.Contains("1 window(s)") && report.Contains("1 room(s)"),
                    $"layouts={layouts} plan={planLayout} vp={viewports} locked={locked} scale={scale} " +
                    $"tables={tables} texts={texts} xrefs={xrefs} stamped={stamped} report='{Trunc(report)}'");
            });

            Case(r, "sheets: fail closed — foreign file refused, Glenley file REPLACED, bad paper taught", () =>
            {
                if (data == null)
                    return "no sheet data — the export case above failed first";
                string again = SheetSet.Build(data, new SheetOptions());
                if (!again.Contains("REPLACED"))
                    return "re-export did not report REPLACED: " + Trunc(again);

                using (var d = new Database(true, true))
                    d.SaveAs(keep, DwgVersion.Current);
                string refuse;
                try { refuse = SheetSet.Build(data, new SheetOptions { FileName = "keep.dwg" }); }
                catch (InvalidOperationException ex) { refuse = ex.Message; }
                if (!refuse.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                    || !refuse.Contains("never overwritten"))
                    return "a foreign dwg at the target path was not refused: " + Trunc(refuse);

                string paper;
                try { paper = SheetSet.Build(data, new SheetOptions { Paper = "A9" }); }
                catch (InvalidOperationException ex) { paper = ex.Message; }
                return Expect(paper.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                              && paper.Contains("A1"),
                    "an unknown paper size did not teach the valid names: " + Trunc(paper));
            });

            Case(r, "sheets: an unsaved or EMPTY drawing refuses with the fix", () =>
            {
                string unsaved;
                using (var blank = new Database(true, true))
                using (Transaction t = blank.TransactionManager.StartTransaction())
                {
                    try { SheetSet.Collect(t, blank); unsaved = "(collected)"; }
                    catch (InvalidOperationException ex) { unsaved = ex.Message; }
                }

                string empty;
                string emptyPath = Path.Combine(dir, "empty.dwg");
                using (var blank = new Database(true, true))
                    blank.SaveAs(emptyPath, DwgVersion.Current);
                using (var again = new Database(false, true))
                {
                    // Re-opened so Filename is set (see MakeSheetSourcePlan) — the refusal under
                    // test is "nothing to publish", not the unsaved gate.
                    again.ReadDwgFile(emptyPath, FileOpenMode.OpenForReadAndAllShare, true, null);
                    again.CloseInput(true);
                    using (Transaction t = again.TransactionManager.StartTransaction())
                    {
                        try { SheetSet.Collect(t, again); empty = "(collected)"; }
                        catch (InvalidOperationException ex) { empty = ex.Message; }
                    }
                }
                return Expect(unsaved.Contains("SAVED") && empty.Contains("nothing to publish"),
                    $"unsaved='{Trunc(unsaved)}' empty='{Trunc(empty)}'");
            });
        }

        // ---- group: schedule lifecycle (CCSCHED) — the field bug was that erased tables
        // resurrected from the persisted anchor on every heal; deletion must STICK ----

        private static void SchedCases(Result r)
        {
            Case(r, "sched: ERASED schedule tables stay deleted (anchor forgotten); delete/re-place round-trips", () =>
            {
                int placed, refreshed, afterErase, afterErase2, delCount, afterDelete, afterDelete2;
                Database prevWdb = HostApplicationServices.WorkingDatabase;
                using (var sdb = new Database(true, true))
                {
                    HostApplicationServices.WorkingDatabase = sdb;
                    try
                    {
                        using (Transaction t = sdb.TransactionManager.StartTransaction())
                        {
                            Schedules.Place(t, sdb, new Point3d(0, 0, 0));
                            placed = SchedTables(t, sdb).Count;
                            Schedules.Refresh(t, sdb);                    // normal auto-update keeps the stack
                            refreshed = SchedTables(t, sdb).Count;

                            // The user's ERASE: raw entity erase, no store call — this used to
                            // resurrect on the very next Refresh (any heal).
                            foreach (Entity ent in SchedTables(t, sdb)) { ent.UpgradeOpen(); ent.Erase(); }
                            Schedules.Refresh(t, sdb);
                            afterErase = SchedTables(t, sdb).Count;
                            Schedules.Refresh(t, sdb);                    // and stays a no-op
                            afterErase2 = SchedTables(t, sdb).Count;

                            // Re-placing works after a delete, and the tool path (Delete) clears too.
                            Schedules.Place(t, sdb, new Point3d(500, 500, 0));
                            delCount = Schedules.Delete(t, sdb);
                            afterDelete = SchedTables(t, sdb).Count;
                            Schedules.Refresh(t, sdb);
                            afterDelete2 = SchedTables(t, sdb).Count;
                            t.Commit();
                        }
                    }
                    finally { HostApplicationServices.WorkingDatabase = prevWdb; }
                }
                return Expect(placed == 3 && refreshed == 3 && afterErase == 0 && afterErase2 == 0
                              && delCount == 3 && afterDelete == 0 && afterDelete2 == 0,
                    $"placed={placed} refreshed={refreshed} erase->refresh={afterErase}/{afterErase2} " +
                    $"delete={delCount} after={afterDelete}/{afterDelete2}");
            });
        }

        /// <summary>Every live schedule table (SCHED marker) in the db's model space.</summary>
        private static List<Entity> SchedTables(Transaction tr, Database db)
        {
            var found = new List<Entity>();
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
                if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent && !ent.IsErased
                    && WallXData.TryReadId(ent, WallXData.SchedMarker, out _))
                    found.Add(ent);
            return found;
        }

        /// <summary>A clean 9×6 m two-room shell saved to <paramref name="src"/> — the sheet cases'
        /// single source plan (healed walls, one door, one window, one stored room), collected into
        /// the plain SheetData the build consumes.</summary>
        private static SheetData MakeSheetSourcePlan(string src)
        {
            try { File.Delete(src); } catch { }
            Database prevWdb = HostApplicationServices.WorkingDatabase;
            using (var sdb = new Database(true, true))
            {
                // Same WorkingDatabase dance as ProjectEdit.EditFloor: the heal's region math
                // must evaluate against the side db.
                HostApplicationServices.WorkingDatabase = sdb;
                try
                {
                    using (Transaction t = sdb.TransactionManager.StartTransaction())
                    {
                        WallBuilder.CreateAxis(t, sdb, new List<Point3d>
                        {
                            new Point3d(0, 0, 0), new Point3d(9000, 0, 0),
                            new Point3d(9000, 6000, 0), new Point3d(0, 6000, 0),
                            new Point3d(0, 0, 0),
                        }, 200, "EXT-WALLS", false);
                        WallBuilder.CreateAxis(t, sdb, new List<Point3d>
                        {
                            new Point3d(4500, 0, 0), new Point3d(4500, 6000, 0),
                        }, 150, "INT-WALLS", false);
                        WallHealer.HealAll(t, sdb);
                        if (OpeningStore.FindHostWall(t, sdb, new Point3d(4500, 3000, 0),
                                out Guid doorHost, out double doorPos, out _, out _))
                            OpeningStore.Save(t, sdb, new OpeningRecord
                            {
                                Id = Guid.NewGuid(), Family = "door",
                                TypeKey = TypeCatalog.Default("door")?.Key,
                                HostId = doorHost, PosDist = doorPos, Width = 900,
                            });
                        if (OpeningStore.FindHostWall(t, sdb, new Point3d(2000, 0, 0),
                                out Guid winHost, out double winPos, out _, out _))
                            OpeningStore.Save(t, sdb, new OpeningRecord
                            {
                                Id = Guid.NewGuid(), Family = "window",
                                TypeKey = TypeCatalog.Default("window")?.Key,
                                HostId = winHost, PosDist = winPos, Width = 1200,
                            });
                        WallHealer.HealAll(t, sdb);
                        RoomStore.Save(t, sdb, new RoomRecord
                        {
                            Id = Guid.NewGuid(), Name = "Living", Type = "living",
                            Seed = new Point3d(2000, 3000, 0),
                            Boundary = new List<Point3d>
                            {
                                new Point3d(100, 100, 0), new Point3d(4425, 100, 0),
                                new Point3d(4425, 5900, 0), new Point3d(100, 5900, 0),
                            },
                        });
                        t.Commit();
                    }
                    sdb.SaveAs(src, DwgVersion.Current);
                }
                finally { HostApplicationServices.WorkingDatabase = prevWdb; }
            }
            // Collect from a RE-OPENED database: a fresh side db keeps Filename empty even after
            // SaveAs, but every real drawing (active doc or ReadDwgFile) carries its disk path —
            // re-opening exercises the engine the way it meets real drawings.
            using (var again = new Database(false, true))
            {
                again.ReadDwgFile(src, FileOpenMode.OpenForReadAndAllShare, true, null);
                again.CloseInput(true);
                using (Transaction t = again.TransactionManager.StartTransaction())
                {
                    SheetData d = SheetSet.Collect(t, again);
                    t.Commit();
                    return d;
                }
            }
        }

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

        /// <summary>The fail-closed assertion helper: the engine's teaching message, or null when
        /// nothing threw (which the caller then reports as the failure).</summary>
        private static string? Throws(Action act)
        {
            try { act(); return null; }
            catch (InvalidOperationException ex) { return ex.Message; }
        }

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
