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
            AdvisorPureCases(r);
            bool synthetic = ModelCases(r);
            if (synthetic)
            {
                IngestBuildCases(r);     // all build at far offsets in the same throwaway drawing
                TraceBuildCase(r);
                AdoptBuildCase(r);
                IngestToolCases(r);
                CirculationBuildCase(r);
                AdvisorBuildCase(r);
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
                       && !ToolRegistry.StagesOnly("draw_wall");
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
                    ["points"] = new JsonArray
                    {
                        new JsonArray { 121000.0, 2000.0 }, new JsonArray { 124500.0, 2000.0 },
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
                    .FirstOrDefault(x => x.Path.Count > 0 && x.Path[0].X > 119000));
                if (built == null)
                    return "no stair record found in the x≈120000 region";
                Point3d mid = built.Path[0] + (built.Path[built.Path.Count - 1] - built.Path[0]) * 0.5;
                return Expect(mid.DistanceTo(picked) < 1.0,
                    $"the stair was not placed at the picked option's stored point: built mid " +
                    $"({mid.X:0},{mid.Y:0}) vs picked ({picked.X:0},{picked.Y:0})");
            });
        }

        private static int CountStairs()
            => Txn.Run((tr, db) => StairStore.LoadAll(tr, db).Count);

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
