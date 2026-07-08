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
            IngestPureCases(r);
            TracePureCases(r);
            ImagePureCases(r);
            AdoptPureCases(r);
            bool synthetic = ModelCases(r);
            if (synthetic)
            {
                IngestBuildCases(r);     // all build at far offsets in the same throwaway drawing
                TraceBuildCase(r);
                AdoptBuildCase(r);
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
                       && ToolRegistry.IsMutating("ingest_image_plan");   // attaches an underlay
                return Expect(ok, "a tool is classified on the wrong side of the mutation gate");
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
            door.Center = new Point3d(23000, 0, 0);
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
