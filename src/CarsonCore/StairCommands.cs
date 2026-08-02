using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.StairCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Corner-based interactive staircase. The user clicks CORNERS (the footprint edge, not the
    /// centre); the solver fixes riser/tread from H; a drag-jig ghosts the flights with landings
    /// at the turns, step count, arrows and railings. Side flips the width side; Rail cycles the
    /// railing (Auto puts railings on the non-wall side). Plan, section and numbering all derive
    /// from the same record.
    /// </summary>
    public class StairCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;
        public const string Layer = "A-STAIR";

        [CommandMethod("CCSTAIR")]
        public void CcStair()
        {
            Editor ed = Doc.Editor;
            CarsonTypes.RegisterAll();

            if (!TryGetDouble(ed, "Floor-to-floor height H", Config.FloorToFloorHeight, out double h)) return;
            if (!TryGetDouble(ed, "Stair width W", 1000.0, out double w)) return;

            StairSolution sol = StairSolver.Solve(h, 0, w, "straight");
            ed.WriteMessage($"\nN={sol.Risers}  R={sol.Riser:0.#}  T={sol.Going:0.#}  " +
                            $"2R+T={2 * sol.Riser + sol.Going:0.#}  pitch={sol.PitchDeg:0.#}°  ({sol.Message})");
            if (!sol.Ok) return;
            int treads = sol.Treads;

            PromptPointResult p1 = ed.GetPoint("\nStair start CORNER: ");
            if (p1.Status != PromptStatus.OK) return;

            FindNearbyWall(p1.Value, out Vector3d? alignDir, out int wallSide);
            int side = wallSide == 0 ? 1 : -wallSide;     // body extends away from the wall
            var railMode = RailMode.Auto;
            ed.WriteMessage("\nClick corners (turning points). [Side] flips width, [Rail] cycles railing. " +
                            "It continues as more flights until all steps fit; Enter to finish.");

            var corners = new List<Point3d> { p1.Value };
            while (true)
            {
                var jig = new StairJig(corners)
                {
                    Going = sol.Going, Width = w, TotalTreads = treads, Side = side,
                    Rail = ResolveRail(railMode, wallSide, side),
                    AlignDir = corners.Count == 1 ? alignDir : null,
                };
                PromptResult r = ed.Drag(jig);
                if (r.Status == PromptStatus.Keyword)
                {
                    if (r.StringResult == "Side") side = -side;
                    else if (r.StringResult == "Rail") railMode = CycleRail(railMode);
                    continue;
                }
                if (r.Status != PromptStatus.OK)
                    break; // Enter / Esc finish
                if (jig.Cursor.DistanceTo(corners[corners.Count - 1]) < 1e-6)
                    continue;
                corners.Add(jig.Cursor);

                List<Point3d> cl = StairPath.Centerline(corners, w, side);
                StairPath.Plan(cl, sol.Going, w, treads, RailMode.None, out int placedNow);
                if (placedNow >= treads)
                    break;
            }

            if (corners.Count < 2)
            {
                ed.WriteMessage("\nCancelled — no stair drawn.");
                return;
            }

            RailMode finalRail = ResolveRail(railMode, wallSide, side);
            List<Point3d> centerline = StairPath.Centerline(corners, w, side);

            var rec = StairRecord.From(sol);
            rec.Width = w;
            rec.Side = side;
            rec.Rail = (int)railMode;
            rec.Path = new List<Point3d>(corners);
            // Capture the developed profile NOW, from the stair as actually drawn: the ordered
            // flights (each with its placed step count) and the turns/landings between them — incl.
            // any split landing (the risers that don't fit the flights become its intermediate
            // steps). The section reads this back, so it can never drift from the plan.
            rec.Profile = StairPath.Runs(centerline, rec.Risers, sol.Going, w);
            rec.ComputeElevations();

            int placed = 0;
            Txn.Run((tr, db) =>
            {
                WallXData.EnsureRegApp(tr, db);
                StairStore.Save(tr, db, rec);
                List<StairSeg> segs = StairPath.Plan(centerline, sol.Going, w, treads, finalRail, out placed);
                ObjectId btrId = BuildBlock(tr, db, segs, UpText(centerline, sol.Going, w));
                InsertStairPlan(tr, db, btrId, rec, Layer);
                Schedules.Refresh(tr, db);
            });

            ed.WriteMessage($"\nStair: {sol.Risers} risers, {placed}/{treads} treads, " +
                            $"{corners.Count - 1} flight(s), rail={railMode}.");
            ed.WriteMessage("\nDeveloped profile: " + DescribeProfile(rec.Profile));
            if (placed < treads)
                ed.WriteMessage($"\nOnly {placed}/{treads} treads fit — re-run and add more flights for the rest.");
        }

        /// <summary>Deterministic core of CCSTAIR given a known corner path (no jig) — solve
        /// riser/tread from H, build the record + developed profile, draw the plan block, refresh
        /// schedules. Runs against the GIVEN database (host or a routed floor file) so the
        /// Stage-17 executor tool can draw into the floor the corners sit on. Returns a result
        /// message ("error: …" when nothing was drawn).
        /// <paramref name="shape"/>: "" = draw the corner path exactly as given (the legacy
        /// contract every direct caller relies on); "U"/"dogleg"/"switchback" with a TWO-point
        /// path = synthesize the standard folded U from the start point and direction (see
        /// <see cref="UCorners"/>) — the field rule is that a house stair is a U unless the user
        /// explicitly asked for another shape, so the tool layer passes "U" by default;
        /// "straight" = the two points are an explicitly requested straight flight.</summary>
        internal static string CreateStair(Transaction tr, Database db, List<Point3d> corners,
            double h, double w, int side, string shape = "")
        {
            CarsonTypes.RegisterAll();
            if (corners == null || corners.Count < 2)
                return "error: need at least two corner points (the footprint edge, start to end)";
            if (h <= 0) h = Config.FloorToFloorHeight;
            if (w <= 0) w = 1000.0;

            string shapeKey = (shape ?? "").Trim().ToLowerInvariant();
            bool wantU = shapeKey == "u" || shapeKey == "dogleg" || shapeKey == "dog-leg"
                         || shapeKey == "switchback";
            bool uSynth = false;
            if (wantU && corners.Count == 2)
            {
                string uErr = SynthesizeU(tr, db, ref corners, h, w);
                if (uErr != null)
                    return "error: " + uErr;
                uSynth = true;
            }

            // A geometrically impossible path (a switchback whose return flight overlaps the one
            // it folds over) is refused up front with the fix, never drawn as garbage.
            string pathErr = StairPath.ValidatePath(corners, w);
            if (pathErr != null)
                return "error: " + pathErr;
            bool folded = StairPath.IsFolded(corners);

            // side 0 = AUTO: like interactive CCSTAIR, the body extends AWAY from the wall nearest
            // the start corner — the corner path is the wall-side edge, so a blind default of 1 put
            // half the stair inside (or beyond) the wall whenever the path ran the other way round.
            bool autoSide = side == 0;
            FindNearbyWall(tr, db, corners[0], out _, out int wallSide);
            if (side == 0)
                side = wallSide == 0 ? 1 : -wallSide;
            else
                side = side >= 0 ? 1 : -1;

            StairSolution sol = StairSolver.Solve(h, 0, w, "straight");
            if (!sol.Ok)
                return "error: stair does not solve for H " + h.ToString("0") + ": " + sol.Message;

            List<Point3d> centerline = StairPath.Centerline(corners, w, side);

            // FIELD FIX — a stair could be built with its body CROSSING walls, poking outside its
            // room, or its first riser facing straight into a wall (the palette AI did exactly
            // that: a switchback overlapping the exterior wall, entry against the corridor wall).
            // The site test below makes such a stair impossible to BUILD from any caller — tool,
            // command or proposal — not merely discouraged in a prompt. When the SIDE was auto-
            // resolved, a failing site first FLIPS the body to the other side of the path (the
            // nearest-wall heuristic mis-signs on distance ties / perpendicular walls — the same
            // latent bug that used to draw the body half inside the wall); an EXPLICIT side is
            // honoured and refused outright.
            string siteErr = ValidateSite(tr, db, centerline, w);
            if (siteErr != null && autoSide)
            {
                List<Point3d> flipped = StairPath.Centerline(corners, w, -side);
                if (ValidateSite(tr, db, flipped, w) == null)
                {
                    side = -side;
                    centerline = flipped;
                    siteErr = null;
                }
            }
            if (siteErr != null)
                return "error: " + siteErr;

            RailMode rail = ResolveRail(RailMode.Auto, wallSide, side);

            var rec = StairRecord.From(sol);
            rec.Width = w;
            rec.Side = side;
            rec.Rail = (int)RailMode.Auto;
            rec.Path = new List<Point3d>(corners);
            rec.Profile = StairPath.Runs(centerline, rec.Risers, sol.Going, w);
            rec.ComputeElevations();

            WallXData.EnsureRegApp(tr, db);
            StairStore.Save(tr, db, rec);
            List<StairSeg> segs = StairPath.Plan(centerline, sol.Going, w, sol.Treads, rail, out int placed);
            ObjectId btrId = BuildBlock(tr, db, segs, UpText(centerline, sol.Going, w));
            InsertStairPlan(tr, db, btrId, rec, Layer);
            Schedules.Refresh(tr, db);

            // Flights/landings from the DEVELOPED PROFILE, not the raw corner count — a folded
            // path's landing connector is not a flight, and the profile echo lets the caller
            // verify the built shape (e.g. "Flight 8r -> Landing -> Flight 8r" = a switchback).
            int flights = 0, landings = 0;
            foreach (StairPath.StairRun run in rec.Profile)
            {
                if (run.Landing) landings++;
                else flights++;
            }
            string msg = $"stair created: {sol.Risers} risers R={sol.Riser:0.#} T={sol.Going:0.#}, " +
                         $"{placed}/{sol.Treads} treads placed, {flights} flight(s)" +
                         (landings > 0 ? $" + {landings} landing(s)" : "") + $", width {w:0}" +
                         (folded
                             ? " — FOLDED switchback: the corners were read as the walk centerline " +
                               "(start -> landing turn -> landing turn -> end), flights side by side" +
                               (uSynth ? " (auto-built as a U from your two points — house stairs " +
                                         "default to a U unless another shape is explicitly requested)" : "")
                             : $", side {side}" + (wallSide != 0 ? " (body away from the nearest wall)" : ""));
            msg += " — profile: " + DescribeProfile(rec.Profile);
            if (placed < sol.Treads)
                msg += $" — WARNING only {placed}/{sol.Treads} treads fit; extend the corner path so all " +
                       "steps land, or pass just TWO points (entry + first-flight direction, default " +
                       "shape U) and the engine sizes the legs itself";
            return msg;
        }

        [CommandMethod("CCSTAIRSEC")]
        public void CcStairSec()
        {
            Editor ed = Doc.Editor;
            if (!PickStair(ed, "\nSelect a stair for its section: ", out Guid id)) return;

            // Which flight does the section CUT through? The cut flight is poché-hatched (solid); the
            // flight beyond the cut is dashed (no hatch). Full = every flight hatched.
            var pko = new PromptKeywordOptions("\nFlight cut by the section [Bottom/Upper/Full] <Bottom>: ");
            pko.Keywords.Add("Bottom");
            pko.Keywords.Add("Upper");
            pko.Keywords.Add("Full");
            pko.Keywords.Default = "Bottom";
            pko.AllowNone = true;
            PromptResult pkr = ed.GetKeywords(pko);
            if (pkr.Status != PromptStatus.OK && pkr.Status != PromptStatus.None) return;
            string cutSel = pkr.Status == PromptStatus.OK ? pkr.StringResult : "Bottom";
            int cutFlight = cutSel == "Upper" ? -1 : cutSel == "Full" ? 0 : 1;

            // Which way does the section face the UPPER flight? Toward (default) → the upper flight and the
            // mid connector are in front of the plane, drawn SOLID + bold (visible). Against → they are
            // behind it, drawn DASHED + bold (hidden). Rendering only; no geometry change.
            var pkd = new PromptKeywordOptions("\nSection faces the upper flight [Toward/Against] <Toward>: ");
            pkd.Keywords.Add("Toward");
            pkd.Keywords.Add("Against");
            pkd.Keywords.Default = "Toward";
            pkd.AllowNone = true;
            PromptResult pdr = ed.GetKeywords(pkd);
            if (pdr.Status != PromptStatus.OK && pdr.Status != PromptStatus.None) return;
            StairPath.SectionDir dir = (pdr.Status == PromptStatus.OK && pdr.StringResult == "Against")
                ? StairPath.SectionDir.Against : StairPath.SectionDir.Toward;

            PromptPointResult sp = ed.GetPoint("\nSection insertion point: ");
            if (sp.Status != PromptStatus.OK) return;

            Txn.Run((tr, db) =>
            {
                StairRecord rec = StairStore.Load(tr, db, id);
                if (rec == null) { ed.WriteMessage("\nStair record not found."); return; }
                EraseTagged(tr, db, WallXData.StairSecMarker, id);
                Annotation.ApplyDimVars(db);
                LayerStandards.EnsureLayer(tr, db, "A-DIMS");
                LayerStandards.EnsureLayer(tr, db, WallBuilder.HatchLayer);   // concrete poché layer

                // Re-derive the developed profile from the PATH every time, so the section always
                // reflects the current geometry (true landing lengths, merged turns, folded layout) and
                // can never drift from a stale stored profile. The connecting run between two landings is
                // AUTO-DETECTED here (its step count = design risers − the steps the flights draw), so
                // CCSTAIRSPLIT is not needed. A manual CCSTAIRSPLIT value is only used as a FALLBACK when
                // the path has no two-landing turn for auto-detection to act on.
                List<Point3d> cl = StairPath.Centerline(rec.Path, rec.Width, rec.Side);
                List<StairPath.StairRun> runs = StairPath.Runs(cl, rec.Risers, rec.Going, rec.Width);
                bool autoSplit = false;
                foreach (StairPath.StairRun run in runs)
                    if (run.Landing && run.Steps > 0) autoSplit = true;
                if (!autoSplit)
                {
                    int prevSplit = 0;
                    if (rec.Profile != null)
                        foreach (StairPath.StairRun run in rec.Profile)
                            if (run.Landing && run.Steps > prevSplit) prevSplit = run.Steps;
                    if (prevSplit > 0) StairPath.ApplySplit(runs, rec.Risers, prevSplit);
                }
                rec.Profile = runs;
                rec.ComputeElevations();
                StairStore.Save(tr, db, rec);

                // Diagnostic: plan tread counts, segment axis, and each FLIGHT's signed travel direction
                // (so a dog-leg should read +1 then -1). Paste with the profile line if still wrong.
                List<int> tcDiag = StairPath.FlightTreadCounts(cl, rec.Going, rec.Width, Math.Max(1, rec.Risers - 1));
                var fdirsDiag = new List<int>();
                foreach (StairPath.StairRun rdg in runs) if (!rdg.Landing) fdirsDiag.Add(rdg.Dir);
                ed.WriteMessage($"\n[diag] N={rec.Risers} segDirs={StairPath.SegmentAxisDebug(cl)} " +
                                $"treadCounts=[{string.Join(",", tcDiag)}] flightDirs=[{string.Join(",", fdirsDiag)}]");
                ed.WriteMessage("\nDeveloped profile: " + DescribeProfile(runs));

                // SWITCHBACK section: every CUT slab (the cut flight, its landing, its floor slab) is ONE
                // closed polyline that is BOTH the outline AND the associative AR-CONC hatch boundary, drawn
                // normal weight. Everything BEYOND the plane (the stacked mid connector, the upper flight, the
                // far landing/floor) is BOLD and un-hatched: SOLID when facing Toward the upper flight, DASHED
                // (HIDDEN linetype) when Against. Finish line + connector step nosings sit on top.
                StairPath.FoldedResult sec = StairPath.Folded(Point3d.Origin, rec.Riser, rec.Going, rec.Width, runs, cutFlight, dir);
                foreach (string t in sec.Trace) ed.WriteMessage("\n[render] " + t);

                string boldLayer = EnsureBoldLayer(tr, db);   // ~0.30 mm; beyond geometry (solid or HIDDEN-dashed)
                double th = Math.Max(2.5 * Config.AnnotationScale, 120.0);
                double fl = Math.Max(rec.Going, 400.0);
                double minX = sec.MinX, maxX = sec.MaxX, rise = sec.TotalRise;
                double ltScale = Math.Max(rec.Going * 0.12, 12.0);   // HIDDEN dash size, tuned to the stair
                double concScale = 0.5;                              // AR-CONC fine architectural concrete

                ObjectId btrId = CreateAnon(tr, db, btr =>
                {
                    var hatchIds = new ObjectIdCollection();
                    foreach (StairPath.StairBoundary b in sec.Boundaries)
                    {
                        if (b.Pts.Count < 3)
                        {
                            ed.WriteMessage($"\n[hatch] skip {b.Kind}: only {b.Pts.Count} vertices");
                            continue;
                        }
                        if (!b.Hatch)                                // BEYOND the plane: bold elevation, no hatch
                        {
                            Polyline bp = BuildClosedPolyline(btr, tr, b.Pts, boldLayer);
                            if (!b.Solid)                            // Against → HIDDEN (dashed); Toward → solid
                            {
                                try { bp.Linetype = "HIDDEN"; } catch { }
                                bp.LinetypeScale = ltScale;
                            }
                            continue;
                        }
                        Polyline pl = BuildClosedPolyline(btr, tr, b.Pts, "0");   // cut slab outline (= hatch boundary)

                        // Validate the closed boundary before hatching only what the plane CUTS. The slab is
                        // a single closed polyline, so consecutive segments share endpoints by construction;
                        // the one failure mode is a zero-length edge (coincident vertices), which we detect,
                        // report (which two vertices) and abort the fill on.
                        int nv = pl.NumberOfVertices;
                        double area = 0; try { area = pl.Area; } catch { }
                        Point2d v0 = pl.GetPoint2dAt(0), vN = pl.GetPoint2dAt(nv - 1);
                        const double tol = 1e-6;
                        int badEdge = -1;
                        for (int i = 0; i < nv; i++)
                            if (pl.GetPoint2dAt(i).GetDistanceTo(pl.GetPoint2dAt((i + 1) % nv)) < tol) { badEdge = i; break; }
                        ed.WriteMessage($"\n[hatch] {b.Kind}: vertices={nv} Closed={pl.Closed} Area={area:0} " +
                                        $"GapTol={tol} DuplicateVertices={(badEdge < 0 ? 0 : 1)} " +
                                        $"first=({v0.X:0},{v0.Y:0}) last=({vN.X:0},{vN.Y:0})");
                        if (!pl.Closed || Math.Abs(area) < 1.0 || badEdge >= 0)
                        {
                            ed.WriteMessage(badEdge >= 0
                                ? $"\n[hatch] ABORT {b.Kind}: edge {badEdge}->{(badEdge + 1) % nv} is zero-length (vertices coincide) — outline kept, no fill."
                                : $"\n[hatch] ABORT {b.Kind}: boundary not closed or zero area — outline kept, no fill.");
                            continue;
                        }
                        ObjectId hid = AddConcreteHatch(btr, tr, pl, concScale);
                        if (!hid.IsNull) hatchIds.Add(hid);
                    }
                    // Send every concrete fill behind the linework so outlines and detail stay visible.
                    if (hatchIds.Count > 0)
                        try { ((DrawOrderTable)tr.GetObject(btr.DrawOrderTableId, OpenMode.ForWrite)).MoveToBottom(hatchIds); }
                        catch { }

                    foreach (StairSeg s in sec.FinishSegs)       // finish (2nd) line of the double-line steps
                        AddLine(btr, tr, s.A, s.B, "0", 8);
                    foreach (StairSeg s in sec.DetailSegs)       // connector step nosings — bold, on the elevation layer
                        AddLine(btr, tr, s.A, s.B, boldLayer, 256);

                    AddText(btr, tr, new Point3d((minX + maxX) * 0.5, rise * 0.55, 0), th,
                        $"Tread = {rec.Going:0}  Riser = {rec.Riser:0}  ({sec.FlightCount} flight" +
                        (sec.FlightCount == 1 ? "" : "s") + ")");

                    // Total floor-to-floor height dim on the left.
                    AddSecDim(btr, tr, db,
                        new Point3d(minX, 0, 0), new Point3d(minX, rise, 0),
                        new Point3d(minX - fl - Math.Max(th * 3, 600), rise * 0.5, 0));
                });
                InsertAt(tr, db, sp.Value, btrId, WallXData.StairSecMarker, id, Layer);
            });
            ed.WriteMessage(cutFlight == 0
                ? "\nFolded stair section drawn (Full) — every flight hatched."
                : $"\nFolded stair section drawn — {(cutFlight < 0 ? "upper" : "bottom")} flight cut (hatched), the other flight dashed.");
        }

        /// <summary>One closed <see cref="Polyline"/> through <paramref name="pts"/> — the watertight slab
        /// outline that also serves as the associative hatch boundary (every adjacent edge shares the exact
        /// same vertex, so there are no microscopic gaps).</summary>
        /// <summary>The NO-LOCATION default placement (field rule): when the user asked for a
        /// stair without saying where, Glenley decides — the stair is ALWAYS the standard U
        /// (dog-leg) and its first flight ALWAYS runs along an EXTERIOR wall (the house rule:
        /// a stair touches the external wall; the model must never invent corners). Candidate
        /// starts are enumerated deterministically — longest exterior runs first, from either
        /// end, body opening toward the plan interior — and the first that passes the full
        /// path/site validation is BUILT; the reply says where, so the user can ask to move it.</summary>
        internal static string CreateStairAuto(Transaction tr, Database db, double h, double w)
            => CreateStairAuto(tr, db, h, w, null, null);

        /// <summary>Region-scoped default placement (Stage 34): with <paramref name="rmin"/>/
        /// <paramref name="rmax"/> only exterior runs INSIDE that window compete — a generated
        /// plan's stair must land on ITS shell, not on whichever other building in the drawing
        /// happens to own the longest exterior wall. Null bounds = the whole drawing (draw_stair).</summary>
        internal static string CreateStairAuto(Transaction tr, Database db, double h, double w,
            Point3d? rmin, Point3d? rmax)
        {
            CarsonTypes.RegisterAll();
            if (h <= 0) h = Config.FloorToFloorHeight;
            if (w <= 0) w = 1000.0;
            StairSolution sol = StairSolver.Solve(h, 0, w, "straight");
            if (!sol.Ok)
                return "error: stair does not solve for H " + h.ToString("0") + ": " + sol.Message;
            // The U's long leg (see SynthesizeU) plus entry clearance = the wall run it needs.
            double leg = w / 2 + ((sol.Treads + 1) / 2) * sol.Going;
            double need = leg + 2 * w;

            bool InRegion(Point3d p) => rmin == null || rmax == null
                || (p.X >= rmin.Value.X - 1 && p.X <= rmax.Value.X + 1
                    && p.Y >= rmin.Value.Y - 1 && p.Y <= rmax.Value.Y + 1);

            List<WallMaster> walls = WallBuilder.EnumerateMasters(tr, db)
                .Where(x => x.Centerline.Count >= 2 && x.Centerline.All(InRegion)).ToList();
            List<WallMaster> ext = walls
                .Where(x => string.Equals(x.Role, "EXT-WALLS", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (ext.Count == 0)
                return "error: no exterior walls to place the default stair against — draw the " +
                       "shell first, or pass corners:[[x,y],[x,y]] to place the stair explicitly";
            List<Point3d> allPts = walls.SelectMany(x => x.Centerline).ToList();
            var cen = new Point3d(allPts.Average(p => p.X), allPts.Average(p => p.Y), 0);

            var cands = new List<(Point3d Start, Vector3d Dir, double Len)>();
            foreach (WallMaster wm in ext)
                for (int i = 0; i + 1 < wm.Centerline.Count; i++)
                {
                    Point3d a = wm.Centerline[i], b = wm.Centerline[i + 1];
                    double len = a.DistanceTo(b);
                    if (len < need)
                        continue;
                    Vector3d u = (b - a) / len;
                    var nrm = new Vector3d(-u.Y, u.X, 0);
                    // A folded U reads its two points as the WALK CENTERLINE (the body extends
                    // w/2 both sides), so the start sits at wall face + half width + grace, on
                    // whichever side faces the plan interior — the body then hugs the wall.
                    double inset = wm.Width / 2 + w / 2 + 60.0;
                    Point3d mid = a + u * (len / 2);
                    Vector3d inward = (mid + nrm * inset).DistanceTo(cen)
                                      <= (mid - nrm * inset).DistanceTo(cen) ? nrm * inset : -(nrm * inset);
                    cands.Add((a + u * w + inward, u, len));       // from this end of the run…
                    cands.Add((b - u * w + inward, -u, len));      // …and from the other
                }
            if (cands.Count == 0)
                return $"error: no exterior wall run is long enough for the default U stair " +
                       $"(needs ~{need:0} mm of wall) — pass corners:[[x,y],[x,y]] to place it explicitly";

            string firstErr = null;
            foreach ((Point3d s, Vector3d d, double _) in cands
                .OrderByDescending(c => c.Len).ThenBy(c => c.Start.X).ThenBy(c => c.Start.Y))
            {
                var two = new List<Point3d> { s, s + d * 1000.0 };
                string res = CreateStair(tr, db, two, h, w, 0, "U");
                if (!res.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                    return res + $" — placed at the DEFAULT spot (no location was given): a U " +
                                 $"along the exterior wall, entry at ({s.X:0},{s.Y:0}); ask to " +
                                 "move it if another spot is wanted";
                if (firstErr == null)
                    firstErr = res;
            }
            return (firstErr ?? "error: no default stair spot fits") +
                   " — no exterior-wall spot passed the site test; pass corners:[[x,y],[x,y]] " +
                   "to place the stair explicitly";
        }

        /// <summary>The FIELD DEFAULT stair form: fold a two-point request into the standard U
        /// (dog-leg) switchback — two balanced flights side by side, the landing at the far turn.
        /// The given points supply only the ENTRY POINT and the first flight's DIRECTION; the leg
        /// lengths come from the solved treads, so the U always fits its own step count. Both
        /// fold sides are tried (the return flight must land in the room, not in a wall) and the
        /// first that passes the full site test wins. Null = corners replaced with the U walk
        /// path; else the refusal message (nothing fits on either side).</summary>
        private static string SynthesizeU(Transaction tr, Database db, ref List<Point3d> corners,
            double h, double w)
        {
            StairSolution sol = StairSolver.Solve(h, 0, w, "straight");
            if (!sol.Ok)
                return "stair does not solve for H " + h.ToString("0") + ": " + sol.Message;
            Vector3d run = corners[1] - corners[0];
            if (run.Length < 1.0)
                return "the two corner points coincide — pass the entry point and a second point " +
                       "along the first flight's direction";
            Vector3d u = run.GetNormal();
            var n = new Vector3d(-u.Y, u.X, 0);

            int n1 = (sol.Treads + 1) / 2, n2 = sol.Treads - n1;
            double l1 = w / 2 + n1 * sol.Going, l2 = w / 2 + n2 * sol.Going;

            string firstErr = null;
            foreach (Vector3d fold in new[] { n, -n })
            {
                var cand = new List<Point3d>
                {
                    corners[0],
                    corners[0] + u * l1,
                    corners[0] + u * l1 + fold * w,
                    corners[0] + u * (l1 - l2) + fold * w,
                };
                string e = StairPath.ValidatePath(cand, w)
                           ?? ValidateSite(tr, db, StairPath.Centerline(cand, w, 1), w);
                if (e == null)
                {
                    corners = cand;
                    return null;
                }
                if (firstErr == null)
                    firstErr = e;
            }
            return "no U (dog-leg) stair fits there (the fold was tried on both sides of the " +
                   "first flight — move the start point, keep the first flight along a wall, or " +
                   "pass shape:'straight' ONLY if the user explicitly asked for one): " + firstErr;
        }

        /// <summary>The stair SITE test (field fix): the developed footprint must (a) stay clear
        /// of every wall's face band — an EXACT rect-vs-band test per flight, so nothing slips
        /// between probes, (b) stay inside the room the stair starts in (when one is traced), (c) leave
        /// the first riser approachable (the point one step before the entry must not sit in a
        /// wall or outside the room), and (d) NOT float free in the middle of a space — a real
        /// flight hugs a wall, so at least ~a third of the walk must run with one body edge
        /// within ~450 mm of a wall face (the KB prefers an EXTERIOR wall; any wall satisfies
        /// the hard rule so interior stairwells stay legal). ~25 mm of grace lets a flight run
        /// flush along a wall face — the legitimate case — while a body that actually crosses a
        /// wall is refused with the fix spelled out. Null = the site is buildable.</summary>
        private static string ValidateSite(Transaction tr, Database db, List<Point3d> centerline, double w)
        {
            const double tol = 25.0, sampleStep = 250.0, approach = 300.0, hugBand = 450.0;
            List<WallMaster> walls = WallBuilder.EnumerateMasters(tr, db);

            var samples = new List<Point3d>();
            var stations = new List<Point3d>();
            for (int i = 0; i + 1 < centerline.Count; i++)
            {
                Point3d a = centerline[i], b = centerline[i + 1];
                double len = a.DistanceTo(b);
                if (len < 1e-6)
                    continue;
                Vector3d u = (b - a) / len;
                var n = new Vector3d(-u.Y, u.X, 0);
                int nSteps = Math.Max(1, (int)(len / sampleStep));
                for (int k = 0; k <= nSteps; k++)
                {
                    Point3d p = a + u * (len * k / nSteps);
                    stations.Add(p);
                    samples.Add(p);
                    samples.Add(p + n * (w / 2 - tol));
                    samples.Add(p - n * (w / 2 - tol));
                }
            }
            if (samples.Count == 0)
                return "the corner path has no length — pass real start/turn/end points";

            // (a) EXACT body-vs-wall test: each flight's body rectangle against each wall's face
            // band, both shrunk by the grace tolerance. Rect-vs-rect (not sampled points): a thin
            // wall can no longer slip between probe points, and a body edge crossing a band
            // mid-span registers as a proper intersection.
            for (int s = 0; s + 1 < centerline.Count; s++)
            {
                Point3d a = centerline[s], b = centerline[s + 1];
                double len = a.DistanceTo(b);
                if (len < 1e-6)
                    continue;
                Vector3d u = (b - a) / len;
                var n = new Vector3d(-u.Y, u.X, 0) * (w / 2 - tol);
                Point3d[] body = { a + n, b + n, b - n, a - n };
                foreach (WallMaster wm in walls)
                    for (int i = 0; i + 1 < wm.Centerline.Count; i++)
                    {
                        Point3d c = wm.Centerline[i], d = wm.Centerline[i + 1];
                        double wl = c.DistanceTo(d);
                        if (wl < 1e-6)
                            continue;
                        Vector3d wu = (d - c) / wl;
                        var wn = new Vector3d(-wu.Y, wu.X, 0) * (wm.Width / 2 - tol);
                        Point3d[] band = { c + wn, d + wn, d - wn, c - wn };
                        if (PlacementGeometry.RectGap(body, band) <= 0.5)
                        {
                            Point3d near = c + (d - c) * 0.5;
                            return $"the stair body would CROSS a {wm.Role} wall near ({near.X:0},{near.Y:0}) — " +
                                   "the footprint (walk path ± width/2) must stay clear of every wall face. Shift " +
                                   "the corners away from the wall, reduce the width, or run the flight along " +
                                   "(not through) the wall. Nothing was drawn.";
                        }
                    }
            }

            RoomRecord room = RoomStore.LoadAll(tr, db).FirstOrDefault(r => r.Boundary.Count >= 3
                && RoomGeometry.Contains(r.Boundary, centerline[0]));
            if (room != null)
                foreach (Point3d p in samples)
                    if (!RoomGeometry.Contains(room.Boundary, p)
                        && RoomGeometry.DistanceToEdges(room.Boundary, p) > tol)
                        return $"the stair would poke OUT of room '{room.Name}' near ({p.X:0},{p.Y:0}) — keep " +
                               "the whole footprint inside one space (room span " +
                               $"({room.Boundary.Min(q => q.X):0},{room.Boundary.Min(q => q.Y):0})-" +
                               $"({room.Boundary.Max(q => q.X):0},{room.Boundary.Max(q => q.Y):0})), or place " +
                               "it in a larger room / a dedicated stairwell. Nothing was drawn.";

            if (centerline[0].DistanceTo(centerline[1]) > 1e-6)
            {
                Vector3d dir = (centerline[1] - centerline[0]).GetNormal();
                Point3d ap = centerline[0] - dir * approach;
                foreach (WallMaster wm in walls)
                    for (int i = 0; i + 1 < wm.Centerline.Count; i++)
                        if (PlacementGeometry.SegDist(wm.Centerline[i], wm.Centerline[i + 1], ap) < wm.Width / 2 + tol)
                            return "the stair ENTRY faces a wall — nobody could step onto the first riser " +
                                   $"(the approach point ({ap.X:0},{ap.Y:0}) lands in a wall). Reverse the " +
                                   "corner order so the stair starts from the open side, or move the start. " +
                                   "Nothing was drawn.";
                if (room != null && !RoomGeometry.Contains(room.Boundary, ap)
                    && RoomGeometry.DistanceToEdges(room.Boundary, ap) > tol)
                    return "the stair ENTRY faces out of its room — the first riser must be stepped onto " +
                           "from INSIDE the room. Reverse the corner order (start from the open side) or " +
                           "move the start point. Nothing was drawn.";
            }

            // (d) FIELD RULE — a stair may not float in the middle of a space. Count the walk
            // stations whose nearest body edge sits within the hug band of some wall face; a
            // proper flight scores this along its whole wall side, a diagonal jutting into the
            // room scores near zero.
            if (walls.Count > 0)
            {
                int hug = 0;
                foreach (Point3d p in stations)
                {
                    double face = double.MaxValue;
                    foreach (WallMaster wm in walls)
                        for (int i = 0; i + 1 < wm.Centerline.Count; i++)
                            face = Math.Min(face, PlacementGeometry.SegDist(
                                wm.Centerline[i], wm.Centerline[i + 1], p) - wm.Width / 2);
                    if (face - w / 2 <= hugBand)
                        hug++;
                }
                if (hug * 10 < stations.Count * 3)
                    return "the stair would be FREE-STANDING — no side of the body runs along a wall. " +
                           "A stair needs one long side against a wall (an EXTERIOR wall is the " +
                           "preferred spot); move the corner path so a flight hugs a wall face " +
                           $"(body edge within {hugBand:0} mm). Nothing was drawn.";
            }
            return null;
        }

        private static Polyline BuildClosedPolyline(BlockTableRecord btr, Transaction tr, IList<Point3d> pts, string layer)
        {
            var pl = new Polyline { Layer = layer, Closed = true };
            for (int i = 0; i < pts.Count; i++)
                pl.AddVertexAt(i, new Point2d(pts[i].X, pts[i].Y), 0, 0, 0);
            btr.AppendEntity(pl);
            tr.AddNewlyCreatedDBObject(pl, true);
            return pl;
        }

        public const string BoldLayer = "A-STAIR-ELEV";

        /// <summary>Ensure a dedicated BOLD layer for everything beyond the section plane (the mid connector,
        /// the upper flight, far landings/floors): ~0.30 mm lineweight, CONTINUOUS by default (solid bold for
        /// the visible "Toward" view). The AutoCAD HIDDEN linetype is also loaded so individual entities can
        /// be switched to dashed for the "Against" (hidden) view. Lineweight display is turned on so the
        /// weight shows. Returns the layer name. Public so the building section (CCSECTION) reuses the
        /// same bold/HIDDEN convention for its beyond/hidden geometry.</summary>
        public static string EnsureBoldLayer(Transaction tr, Database db)
        {
            var ltt = (LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead);
            if (!ltt.Has("HIDDEN"))                            // make HIDDEN available for the dashed (Against) lines
            {
                foreach (string lin in new[] { "acadiso.lin", "acad.lin" })
                    try { db.LoadLineTypeFile("HIDDEN", lin); break; } catch { }
            }

            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            LayerTableRecord ltr;
            if (!lt.Has(BoldLayer))
            {
                lt.UpgradeOpen();
                ltr = new LayerTableRecord { Name = BoldLayer };
                lt.Add(ltr);
                tr.AddNewlyCreatedDBObject(ltr, true);
            }
            else
            {
                ltr = (LayerTableRecord)tr.GetObject(lt[BoldLayer], OpenMode.ForWrite);
            }
            ltr.LineWeight = LineWeight.LineWeight030;          // bold; CONTINUOUS linetype by default
            try { db.LineWeightDisplay = true; } catch { }      // so the 0.30 mm weight actually shows
            return BoldLayer;
        }

        /// <summary>AR-CONC concrete hatch clipped to the closed boundary polyline. Tries an ASSOCIATIVE
        /// hatch (follows the boundary if it moves); if the platform refuses associativity in this context,
        /// falls back to a non-associative polygon loop built from the SAME boundary vertices — still
        /// watertight and clipped, never extending outside. Returns the hatch id (Null only if both fail).</summary>
        private static ObjectId AddConcreteHatch(BlockTableRecord btr, Transaction tr, Polyline boundary, double scale)
        {
            ObjectId hid = TryHatch(btr, tr, scale, h =>
            {
                h.Associative = true;   // set before AppendLoop so the hatch is bound to the curve
                h.AppendLoop(HatchLoopTypes.Outermost, new ObjectIdCollection { boundary.ObjectId });
            });
            if (!hid.IsNull) return hid;

            var verts = new Point2dCollection();
            var bulges = new DoubleCollection();
            for (int i = 0; i < boundary.NumberOfVertices; i++) { verts.Add(boundary.GetPoint2dAt(i)); bulges.Add(0.0); }
            return TryHatch(btr, tr, scale, h => h.AppendLoop(HatchLoopTypes.Polyline, verts, bulges));
        }

        /// <summary>Create an AR-CONC hatch on the poché layer and add ONE loop via <paramref name="addLoop"/>.
        /// On any failure the half-built hatch is erased and Null returned (the outline still shows).</summary>
        private static ObjectId TryHatch(BlockTableRecord btr, Transaction tr, double scale, Action<Hatch> addLoop)
        {
            Hatch hatch = null;
            try
            {
                hatch = new Hatch { Layer = WallBuilder.HatchLayer };
                hatch.SetDatabaseDefaults();
                hatch.Layer = WallBuilder.HatchLayer;
                btr.AppendEntity(hatch);
                tr.AddNewlyCreatedDBObject(hatch, true);

                hatch.SetHatchPattern(HatchPatternType.PreDefined, "AR-CONC");
                hatch.PatternScale = scale <= 0 ? 1.0 : scale;
                hatch.SetHatchPattern(HatchPatternType.PreDefined, "AR-CONC");   // re-apply so the scale takes
                addLoop(hatch);
                hatch.EvaluateHatch(true);
                return hatch.ObjectId;
            }
            catch
            {
                try { hatch?.Erase(); } catch { }
                return ObjectId.Null;
            }
        }

        /// <summary>A single line in the block (colorIndex 256 = ByLayer).</summary>
        private static void AddLine(BlockTableRecord btr, Transaction tr, Point3d a, Point3d b, string layer, int colorIndex)
        {
            var ln = new Line(a, b) { Layer = layer };
            if (colorIndex != 256) ln.ColorIndex = colorIndex;
            btr.AppendEntity(ln);
            tr.AddNewlyCreatedDBObject(ln, true);
        }

        [CommandMethod("CCSTAIRNUM")]
        public void CcStairNum()
        {
            Editor ed = Doc.Editor;
            if (!PickStair(ed, "\nSelect a stair to number: ", out Guid id)) return;

            Txn.Run((tr, db) =>
            {
                StairRecord rec = StairStore.Load(tr, db, id);
                if (rec == null) { ed.WriteMessage("\nStair record not found."); return; }
                EraseTagged(tr, db, WallXData.StairNumMarker, id);
                LayerStandards.EnsureLayer(tr, db, "A-ANNO");

                List<Point3d> cl = StairPath.Centerline(rec.Path, rec.Width, rec.Side);
                double height = Math.Max(120, Math.Min(rec.Width * 0.18, 220));
                ObjectId btrId = CreateAnon(tr, db, btr =>
                {
                    foreach ((Point3d pos, int num) in StairPath.TreadCenters(cl, rec.Going, rec.Width, rec.Risers - 1))
                        AddText(btr, tr, pos, height, num.ToString());
                });
                InsertAtOrigin(tr, db, btrId, WallXData.StairNumMarker, id, "A-ANNO");
            });
            ed.WriteMessage("\nSteps numbered along the flight.");
        }

        /// <summary>
        /// OPTIONAL manual override for the split (staggered) landing. CCSTAIRSEC now AUTO-DETECTS the
        /// connecting run between two landings (its step count = design risers − the steps the flights
        /// draw), so this command is normally unnecessary. Use it only to FORCE a count when the path
        /// has no two-landing turn for auto-detection to act on; the section uses the auto value
        /// whenever it finds a real connector, otherwise it falls back to the count set here.
        /// </summary>
        [CommandMethod("CCSTAIRSPLIT")]
        public void CcStairSplit()
        {
            Editor ed = Doc.Editor;
            if (!PickStair(ed, "\nSelect a stair to set its split (staggered) landing: ", out Guid id)) return;

            var o = new PromptIntegerOptions("\nIntermediate steps at the mid-landing (0 = flat) <2>: ")
            {
                DefaultValue = 2, UseDefaultValue = true, AllowNegative = false,
            };
            PromptIntegerResult ir = ed.GetInteger(o);
            if (ir.Status != PromptStatus.OK) return;
            int steps = Math.Max(0, Math.Min(12, ir.Value));

            bool hadSection = false, hasTurn = false;
            Txn.Run((tr, db) =>
            {
                StairRecord rec = StairStore.Load(tr, db, id);
                if (rec == null) { ed.WriteMessage("\nStair record not found."); return; }

                List<Point3d> cl = StairPath.Centerline(rec.Path, rec.Width, rec.Side);
                rec.Profile = StairPath.Runs(cl, rec.Risers, rec.Going, rec.Width);
                StairPath.ApplySplit(rec.Profile, rec.Risers, steps);
                rec.ComputeElevations();
                StairStore.Save(tr, db, rec);

                foreach (StairPath.StairRun run in rec.Profile) if (run.Landing) hasTurn = true;
                hadSection = HasTagged(tr, db, WallXData.StairSecMarker, id);
                ed.WriteMessage("\nDeveloped profile: " + DescribeProfile(rec.Profile));
            });

            if (steps > 0 && !hasTurn)
                ed.WriteMessage("\nThis stair is a single straight flight — there's no mid-landing to split.");
            else if (steps <= 0)
                ed.WriteMessage("\nSplit cleared — the mid-landing is flat.");
            else
                ed.WriteMessage($"\nSplit landing set: {steps} intermediate step(s) — lower slab -> steps -> upper slab.");
            ed.WriteMessage("\nNote: CCSTAIRSEC auto-detects the connector from the plan — this manual value " +
                            "is only used if no two-landing turn is found.");
            ed.WriteMessage(hadSection
                ? "\nRe-run CCSTAIRSEC to redraw the section."
                : "\nRun CCSTAIRSEC to draw the section.");
        }

        /// <summary>CCSWAP routes here for stairs (now freehand path-based).</summary>
        public static void SwapStair(ObjectId oid)
        {
            Doc.Editor.WriteMessage("\nFreehand path stair — re-run CCSTAIR to reshape it, " +
                                    "or double-click it to edit its properties.");
        }

        /// <summary>Property editor for a stair (double-click / right-click). Re-solves and regenerates in place.</summary>
        public static void EditStair(ObjectId oid)
        {
            Editor ed = Doc.Editor;

            StairRecord rec = null;
            Txn.Run((tr, db) =>
            {
                if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent
                    && WallXData.TryReadId(ent, WallXData.StairMarker, out Guid id))
                    rec = StairStore.Load(tr, db, id);
            });
            if (rec == null) { ed.WriteMessage("\nNot a Glenley stair."); return; }

            bool ok;
            double nh, nw; int nrail, nside;
            try { ok = SwapUi.EditStair(rec.Height, rec.Width, rec.Rail, rec.Side, out nh, out nw, out nrail, out nside); }
            catch { ed.WriteMessage("\nProperty dialog unavailable."); return; }
            if (!ok) return;

            StairSolution sol = StairSolver.Solve(nh, 0, nw, "straight");
            if (!sol.Ok) { ed.WriteMessage("\nCannot apply: " + sol.Message); return; }

            rec.Height = nh; rec.Width = nw; rec.Risers = sol.Risers; rec.Riser = sol.Riser; rec.Going = sol.Going;
            rec.Flight1Risers = sol.Flight1Risers; rec.Flight2Risers = sol.Flight2Risers;
            rec.Rail = nrail; rec.Side = nside;

            FindNearbyWall(rec.Path.Count > 0 ? rec.Path[0] : Point3d.Origin, out _, out int wallSide);
            RailMode finalRail = ResolveRail((RailMode)nrail, wallSide, nside);
            List<Point3d> cl = StairPath.Centerline(rec.Path, nw, nside);
            // Re-capture the developed profile from the new params, so the section stays in sync —
            // but preserve any explicit split (set via CCSTAIRSPLIT) across the geometry edit.
            int prevSplit = 0;
            if (rec.Profile != null)
                foreach (StairPath.StairRun run in rec.Profile)
                    if (run.Landing && run.Steps > prevSplit) prevSplit = run.Steps;
            rec.Profile = StairPath.Runs(cl, rec.Risers, rec.Going, nw);
            StairPath.ApplySplit(rec.Profile, rec.Risers, prevSplit);
            rec.ComputeElevations();

            int placed = 0;
            bool hadNumbers = false, hadSection = false;
            Txn.Run((tr, db) =>
            {
                hadNumbers = HasTagged(tr, db, WallXData.StairNumMarker, rec.Id);
                hadSection = HasTagged(tr, db, WallXData.StairSecMarker, rec.Id);
                StairStore.Save(tr, db, rec);
                EraseTagged(tr, db, WallXData.StairMarker, rec.Id);
                EraseTagged(tr, db, WallXData.StairSecMarker, rec.Id);
                EraseTagged(tr, db, WallXData.StairNumMarker, rec.Id);

                List<StairSeg> segs = StairPath.Plan(cl, rec.Going, nw, rec.Risers - 1, finalRail, out placed);
                ObjectId btrId = BuildBlock(tr, db, segs, UpText(cl, rec.Going, nw));
                InsertStairPlan(tr, db, btrId, rec, Layer);

                if (hadNumbers)
                {
                    LayerStandards.EnsureLayer(tr, db, "A-ANNO");
                    double height = Math.Max(120, Math.Min(nw * 0.18, 220));
                    ObjectId numBtr = CreateAnon(tr, db, b =>
                    {
                        foreach ((Point3d p, int num) in StairPath.TreadCenters(cl, rec.Going, nw, rec.Risers - 1))
                            AddText(b, tr, p, height, num.ToString());
                    });
                    InsertAtOrigin(tr, db, numBtr, WallXData.StairNumMarker, rec.Id, "A-ANNO");
                }
                Schedules.Refresh(tr, db);
            });

            ed.WriteMessage($"\nStair updated: N={rec.Risers} R={rec.Riser:0.#} T={rec.Going:0.#}, {placed}/{rec.Risers - 1} treads.");
            if (hadSection)
                ed.WriteMessage("\nRe-run CCSTAIRSEC to refresh the section.");
        }

        private static bool HasTagged(Transaction tr, Database db, string marker, Guid id)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
                if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent && WallXData.TryReadId(ent, marker, out Guid g) && g == id)
                    return true;
            return false;
        }

        // ---- railing resolution ----

        private static RailMode ResolveRail(RailMode mode, int wallSide, int side)
        {
            if (mode != RailMode.Auto)
                return mode;
            if (wallSide == 0)
                return RailMode.Both;       // open on both sides
            return side > 0 ? RailMode.Left : RailMode.Right; // open side away from wall
        }

        private static RailMode CycleRail(RailMode m)
        {
            switch (m)
            {
                case RailMode.Auto: return RailMode.None;
                case RailMode.None: return RailMode.Left;
                case RailMode.Left: return RailMode.Right;
                case RailMode.Right: return RailMode.Both;
                default: return RailMode.Auto;
            }
        }

        // ---- drawing helpers ----

        /// <summary>Human-readable developed profile with step counts and TRUE plan lengths, e.g.
        /// "Flight 8r/1869mm -> Landing(L1=1100,L2=1100; split 2) -> Flight 6r/1335mm", echoed to the
        /// command line so the detected flights/landings, their lengths and any split are visible at a
        /// glance (and can be compared directly against the plan).</summary>
        private static string DescribeProfile(IEnumerable<StairPath.StairRun> runs)
        {
            if (runs == null)
                return "(none)";
            var parts = new List<string>();
            foreach (StairPath.StairRun r in runs)
            {
                if (!r.Landing)
                {
                    parts.Add($"Flight {r.Risers}r/{r.Length:0}mm");
                }
                else
                {
                    string len = r.Length2 > 0 ? $"L1={r.Length:0},L2={r.Length2:0}" : $"len={r.Length:0}";
                    parts.Add(r.Steps > 0
                        ? $"Landing({len}; split {r.Steps} step{(r.Steps == 1 ? "" : "s")})"
                        : $"Landing({len})");
                }
            }
            return parts.Count > 0 ? string.Join(" -> ", parts) : "(none)";
        }

        private static (Point3d pos, double h, string s) UpText(List<Point3d> centerline, double going, double w)
        {
            if (!WallBuilder.PointAtDist(centerline, going * 0.5, out Point3d c, out Vector3d d))
                return (Point3d.Origin, 0, null);
            var perp = new Vector3d(-d.Y, d.X, 0);
            return (c + perp * (w * 0.28), Math.Max(150, Math.Min(w * 0.2, 250)), "UP");
        }

        private static ObjectId BuildBlock(Transaction tr, Database db, List<StairSeg> segs,
                                           (Point3d pos, double h, string s) up)
        {
            return CreateAnon(tr, db, btr =>
            {
                foreach (StairSeg s in segs)
                {
                    var ln = new Line(s.A, s.B) { Layer = "0" };
                    if (s.Rail) ln.ColorIndex = 3; // railings stand out
                    btr.AppendEntity(ln);
                    tr.AddNewlyCreatedDBObject(ln, true);
                }
                if (up.s != null)
                    AddText(btr, tr, up.pos, up.h, up.s);
            });
        }

        /// <summary>Aligned dimension between two points (dim line through <paramref name="loc"/>) inside a block.</summary>
        private static void AddSecDim(BlockTableRecord btr, Transaction tr, Database db, Point3d a, Point3d b, Point3d loc)
        {
            try
            {
                var dim = new AlignedDimension(a, b, loc, string.Empty, db.Dimstyle);
                dim.SetDatabaseDefaults();
                dim.Dimscale = Config.AnnotationScale;
                dim.Dimdec = 0; // whole millimetres
                dim.Layer = "A-DIMS";
                btr.AppendEntity(dim);
                tr.AddNewlyCreatedDBObject(dim, true);
                try { dim.RecomputeDimensionBlock(true); } catch { }
            }
            catch { }
        }

        private static void AddText(BlockTableRecord btr, Transaction tr, Point3d pos, double height, string s)
        {
            var t = new DBText
            {
                TextString = s, Height = height, Layer = "0",
                HorizontalMode = TextHorizontalMode.TextCenter,
                VerticalMode = TextVerticalMode.TextVerticalMid,
                Position = pos, AlignmentPoint = pos,
            };
            btr.AppendEntity(t);
            tr.AddNewlyCreatedDBObject(t, true);
        }

        private static ObjectId CreateAnon(Transaction tr, Database db, Action<BlockTableRecord> draw)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForWrite);
            var btr = new BlockTableRecord { Name = "*U", Origin = Point3d.Origin };
            ObjectId id = bt.Add(btr);
            tr.AddNewlyCreatedDBObject(btr, true);
            draw(btr);
            return id;
        }

        private static void InsertAtOrigin(Transaction tr, Database db, ObjectId btrId, string marker, Guid id, string layer)
            => InsertAt(tr, db, Point3d.Origin, btrId, marker, id, layer);

        /// <summary>Insert the stair PLAN block at origin and stamp it with FULL self-describing XData
        /// (<see cref="WallXData.StairXData"/>) — path + solved params — so the block carries its whole
        /// definition through COPY / MOVE / PASTECLIP / cross-drawing paste and the section can rebuild the
        /// stair from the block alone, even if the NOD record never travelled with it.</summary>
        private static void InsertStairPlan(Transaction tr, Database db, ObjectId btrId, StairRecord rec, string layer)
        {
            LayerStandards.EnsureLayer(tr, db, layer);
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
            var br = new BlockReference(Point3d.Origin, btrId) { Layer = layer };
            ms.AppendEntity(br);
            tr.AddNewlyCreatedDBObject(br, true);
            br.XData = WallXData.StairXData(rec);
        }

        private static void InsertAt(Transaction tr, Database db, Point3d at, ObjectId btrId, string marker, Guid id, string layer)
        {
            LayerStandards.EnsureLayer(tr, db, layer);
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
            var br = new BlockReference(at, btrId) { Layer = layer };
            ms.AppendEntity(br);
            tr.AddNewlyCreatedDBObject(br, true);
            br.XData = WallXData.IdXData(marker, id);
        }

        private static void EraseTagged(Transaction tr, Database db, string marker, Guid id)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            var refs = new List<ObjectId>();
            var defs = new List<ObjectId>();
            foreach (ObjectId oid in ms)
            {
                if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent && WallXData.TryReadId(ent, marker, out Guid g) && g == id)
                {
                    refs.Add(oid);
                    if (ent is BlockReference br) defs.Add(br.BlockTableRecord);
                }
            }
            foreach (ObjectId oid in refs)
                ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();
            foreach (ObjectId d in defs)
                try { (tr.GetObject(d, OpenMode.ForWrite) as BlockTableRecord)?.Erase(); } catch { }
        }

        private static bool PickStair(Editor ed, string msg, out Guid id)
        {
            id = Guid.Empty;
            var peo = new PromptEntityOptions(msg);
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK)
                return false;
            ObjectId picked = per.ObjectId;
            Guid gid = Guid.Empty;
            Txn.Run((tr, db) =>
            {
                if (tr.GetObject(picked, OpenMode.ForRead) is Entity ent)
                    WallXData.TryReadId(ent, WallXData.StairMarker, out gid);
            });
            id = gid;
            if (id == Guid.Empty) ed.WriteMessage("\nNot a Glenley stair.");
            return id != Guid.Empty;
        }

        /// <summary>Nearest wall to <paramref name="p"/>: its direction (to align the first flight)
        /// and which perpendicular side it sits on (+1 left of the wall, −1 right; 0 = none).</summary>
        private static void FindNearbyWall(Point3d p, out Vector3d? alignDir, out int wallSide)
        {
            Vector3d? d = null;
            int s = 0;
            Txn.Run((tr, db) => FindNearbyWall(tr, db, p, out d, out s));
            alignDir = d;
            wallSide = s;
        }

        /// <summary>Same wall probe against a GIVEN database (a routed floor file), so the tool
        /// path resolves the stair side from the walls the stair actually sits between.</summary>
        internal static void FindNearbyWall(Transaction tr, Database db, Point3d p,
            out Vector3d? alignDir, out int wallSide)
        {
            alignDir = null;
            wallSide = 0;
            Vector3d dir = Vector3d.XAxis;
            int s = 0;
            double best = double.MaxValue;
            foreach (WallMaster m in WallBuilder.EnumerateMasters(tr, db))
            {
                WallBuilder.ClosestAlong(m.Centerline, p, out double da, out double pd);
                if (pd < best && pd <= Math.Max(m.Width, 1500.0) &&
                    WallBuilder.PointAtDist(m.Centerline, da, out Point3d wc, out Vector3d wd))
                {
                    best = pd;
                    dir = wd;
                    var perp = new Vector3d(-wd.Y, wd.X, 0);
                    s = (wc - p).DotProduct(perp) >= 0 ? 1 : -1;
                }
            }
            if (best < double.MaxValue)
            {
                alignDir = dir;
                wallSide = s;
            }
        }

        private static bool TryGetDouble(Editor ed, string msg, double def, out double value)
        {
            var o = new PromptDoubleOptions($"\n{msg} <{def:0.#}>: ")
            {
                DefaultValue = def, UseDefaultValue = true, AllowNegative = false, AllowZero = false,
            };
            PromptDoubleResult r = ed.GetDouble(o);
            value = r.Value;
            return r.Status == PromptStatus.OK;
        }
    }
}
