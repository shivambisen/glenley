using System;
using System.Collections.Generic;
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

            int placed = 0;
            Txn.Run((tr, db) =>
            {
                WallXData.EnsureRegApp(tr, db);
                StairStore.Save(tr, db, rec);
                List<StairSeg> segs = StairPath.Plan(centerline, sol.Going, w, treads, finalRail, out placed);
                ObjectId btrId = BuildBlock(tr, db, segs, UpText(centerline, sol.Going, w));
                InsertAtOrigin(tr, db, btrId, WallXData.StairMarker, rec.Id, Layer);
                Schedules.Refresh(tr, db);
            });

            ed.WriteMessage($"\nStair: {sol.Risers} risers, {placed}/{treads} treads, " +
                            $"{corners.Count - 1} flight(s), rail={railMode}.");
            if (placed < treads)
                ed.WriteMessage($"\nOnly {placed}/{treads} treads fit — re-run and add more flights for the rest.");
        }

        [CommandMethod("CCSTAIRSEC")]
        public void CcStairSec()
        {
            Editor ed = Doc.Editor;
            if (!PickStair(ed, "\nSelect a stair for its section: ", out Guid id)) return;

            // Full = developed (flights unrolled in a line with landings); Cut = as-built folded
            // dog-leg (flights stacked the way a cut through the stairwell really looks).
            var pko = new PromptKeywordOptions("\nSection type [Full/Cut] <Full>: ") { AllowNone = true };
            pko.Keywords.Add("Full");
            pko.Keywords.Add("Cut");
            pko.Keywords.Default = "Full";
            PromptResult mr = ed.GetKeywords(pko);
            if (mr.Status != PromptStatus.OK && mr.Status != PromptStatus.None) return;
            bool cut = mr.Status == PromptStatus.OK && mr.StringResult == "Cut";

            // For a cut, the user draws the section line ON THE PLAN; only flights it crosses are cut.
            Point3d cutA = Point3d.Origin, cutB = Point3d.Origin;
            if (cut)
            {
                PromptPointResult ca = ed.GetPoint("\nSection (cut) line — first point on the stair plan: ");
                if (ca.Status != PromptStatus.OK) return;
                PromptPointResult cb = ed.GetPoint(new PromptPointOptions("\nSection line — second point: ")
                { UseBasePoint = true, BasePoint = ca.Value });
                if (cb.Status != PromptStatus.OK) return;
                cutA = ca.Value; cutB = cb.Value;
            }

            PromptPointResult sp = ed.GetPoint("\nSection insertion point: ");
            if (sp.Status != PromptStatus.OK) return;

            Txn.Run((tr, db) =>
            {
                StairRecord rec = StairStore.Load(tr, db, id);
                if (rec == null) { ed.WriteMessage("\nStair record not found."); return; }
                EraseTagged(tr, db, WallXData.StairSecMarker, id);
                Annotation.ApplyDimVars(db);
                LayerStandards.EnsureLayer(tr, db, "A-DIMS");

                List<Point3d> cl = StairPath.Centerline(rec.Path, rec.Width, rec.Side);
                List<StairPath.StairRun> runs = StairPath.Runs(cl, rec.Risers, rec.Going, rec.Width);
                int flightCount = 0;
                foreach (StairPath.StairRun r in runs) if (!r.Landing) flightCount++;

                double rise = rec.Risers * rec.Riser;
                List<StairSeg> segs = cut
                    ? StairPath.CutSection(Point3d.Origin, cutA, cutB, cl, rec.Riser, rec.Going, rec.Width, rec.Risers)
                    : StairPath.Section(Point3d.Origin, rec.Riser, rec.Going, runs);

                // Cut: also section any COLUMNS the cut line passes through (poché, full stair height).
                var colRects = new List<List<Point3d>>();
                if (cut)
                {
                    Vector3d cu = (cutB - cutA).GetNormal();
                    var bt0 = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var msr = (BlockTableRecord)tr.GetObject(bt0[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                    var ca = new Vec2(cutA.X, cutA.Y);
                    var cb = new Vec2(cutB.X, cutB.Y);
                    foreach (ObjectId oid in msr)
                    {
                        if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ce)
                            || WallXData.Marker(ce) != WallXData.ColMarker
                            || !WallXData.ReadCol(ce, out _, out _, out double a, out _, out _))
                            continue;
                        Extents3d ext;
                        try { ext = ce.GeometricExtents; } catch { continue; }
                        var ctr = new Point3d((ext.MinPoint.X + ext.MaxPoint.X) / 2, (ext.MinPoint.Y + ext.MaxPoint.Y) / 2, 0);
                        if (Geo2.PointToSegment(ca, cb, new Vec2(ctr.X, ctr.Y)) > a / 2 + 1)
                            continue;
                        double along = (ctr - cutA).DotProduct(cu);
                        var rect = new List<Point3d>
                        {
                            new Point3d(along - a / 2, 0, 0), new Point3d(along + a / 2, 0, 0),
                            new Point3d(along + a / 2, rise, 0), new Point3d(along - a / 2, rise, 0),
                        };
                        for (int k = 0; k < 4; k++) segs.Add(new StairSeg(rect[k], rect[(k + 1) % 4]));
                        colRects.Add(rect);
                    }
                }

                if (cut && segs.Count == 0)
                {
                    ed.WriteMessage("\nThe section line doesn't cross the stair — draw it through a flight.");
                    return;
                }

                double run = StairPath.DevelopedRun(rec.Riser, rec.Going, runs);
                double th = Math.Max(2.5 * Config.AnnotationScale, 120.0);
                double slabT = Math.Max(rec.Riser * 1.5, 150.0);
                double fl = Math.Max(rec.Going, 400.0);

                // Bounding box of the drawn profile (for label + left datum of the height dim).
                double minX = 0, maxX = 0;
                foreach (StairSeg s in segs)
                {
                    minX = Math.Min(minX, Math.Min(s.A.X, s.B.X));
                    maxX = Math.Max(maxX, Math.Max(s.A.X, s.B.X));
                }

                ObjectId btrId = CreateAnon(tr, db, btr =>
                {
                    foreach (StairSeg s in segs)
                    {
                        var ln = new Line(s.A, s.B) { Layer = "0" };
                        btr.AppendEntity(ln);
                        tr.AddNewlyCreatedDBObject(ln, true);
                    }
                    AddText(btr, tr, new Point3d((minX + maxX) * 0.5, rise * 0.55, 0), th,
                        $"Tread = {rec.Going:0}  Riser = {rec.Riser:0}  ({flightCount} flight" +
                        (flightCount == 1 ? "" : "s") + ")");

                    // Total height dim on the left; total run below (developed only — cut span is partial).
                    AddSecDim(btr, tr, db,
                        new Point3d(minX, 0, 0), new Point3d(minX, rise, 0),
                        new Point3d(minX - fl - Math.Max(th * 3, 600), rise * 0.5, 0));
                    if (!cut)
                        AddSecDim(btr, tr, db,
                            new Point3d(0, 0, 0), new Point3d(run, 0, 0),
                            new Point3d(run * 0.5, -slabT - Math.Max(th * 3, 600), 0));
                });
                InsertAt(tr, db, sp.Value, btrId, WallXData.StairSecMarker, id, Layer);

                // Concrete poché in MODEL SPACE, tagged to this stair, sent behind.
                if (!cut)
                {
                    List<Point3d> fill = StairPath.SectionFill(Point3d.Origin, rec.Riser, rec.Going, runs);
                    AddSectionHatchWorld(tr, db, fill, sp.Value, Math.Max(rec.Going * 2.0, 300.0), id);
                }
                foreach (List<Point3d> rect in colRects) // column poché in the cut
                    AddSectionHatchWorld(tr, db, rect, sp.Value, Math.Max(rec.Going * 0.5, 50.0), id);
            });
            ed.WriteMessage(cut
                ? "\nCut stair section drawn — only the flights (and columns) the line crosses."
                : "\nFull (developed) stair section drawn — flights unrolled with landings.");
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
            if (rec == null) { ed.WriteMessage("\nNot a Carson stair."); return; }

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
                InsertAtOrigin(tr, db, btrId, WallXData.StairMarker, rec.Id, Layer);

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

        /// <summary>Concrete poché in model space from a local boundary translated to <paramref name="at"/>.
        /// Tagged to the stair so it's erased/redrawn with the section; sent behind the linework.</summary>
        private static void AddSectionHatchWorld(Transaction tr, Database db, List<Point3d> localBoundary,
                                                 Point3d at, double scale, Guid id)
        {
            if (localBoundary == null || localBoundary.Count < 3)
                return;
            try
            {
                LayerStandards.EnsureLayer(tr, db, WallBuilder.HatchLayer);
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                var hatch = new Hatch { Layer = WallBuilder.HatchLayer };
                hatch.SetDatabaseDefaults();
                hatch.Layer = WallBuilder.HatchLayer;
                ms.AppendEntity(hatch);
                tr.AddNewlyCreatedDBObject(hatch, true);

                hatch.SetHatchPattern(HatchPatternType.PreDefined, "ANSI31");
                hatch.PatternScale = scale <= 0 ? 1.0 : scale;
                hatch.SetHatchPattern(HatchPatternType.PreDefined, "ANSI31");

                var verts = new Point2dCollection();
                var bulges = new DoubleCollection();
                foreach (Point3d p in localBoundary)
                {
                    verts.Add(new Point2d(p.X + at.X, p.Y + at.Y));
                    bulges.Add(0.0);
                }
                hatch.AppendLoop(HatchLoopTypes.Polyline, verts, bulges);
                hatch.EvaluateHatch(true);
                hatch.XData = WallXData.IdXData(WallXData.StairSecMarker, id);

                var dot = (DrawOrderTable)tr.GetObject(ms.DrawOrderTableId, OpenMode.ForWrite);
                dot.MoveToBottom(new ObjectIdCollection { hatch.ObjectId });
            }
            catch
            {
                // section still draws without the fill (e.g. a self-intersecting boundary)
            }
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
            if (id == Guid.Empty) ed.WriteMessage("\nNot a Carson stair.");
            return id != Guid.Empty;
        }

        /// <summary>Nearest wall to <paramref name="p"/>: its direction (to align the first flight)
        /// and which perpendicular side it sits on (+1 left of the wall, −1 right; 0 = none).</summary>
        private static void FindNearbyWall(Point3d p, out Vector3d? alignDir, out int wallSide)
        {
            alignDir = null;
            wallSide = 0;
            Vector3d dir = Vector3d.XAxis;
            int s = 0;
            double best = double.MaxValue;
            Txn.Run((tr, db) =>
            {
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
            });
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
