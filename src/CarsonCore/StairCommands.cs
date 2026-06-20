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
    /// Interactive parametric staircase. The solver fixes riser/tread from H; the user then drags
    /// the flight path with a live ghost preview. The first run is the "runway"; if the solved run
    /// doesn't fit, the user keeps placing points (freehand) and the steps continue across flights
    /// with landings at the turns. Plan, section and numbering all derive from the same record.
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

            // The type doesn't change N/R/T; solve unconstrained to get the step solution.
            StairSolution sol = StairSolver.Solve(h, 0, w, "straight");
            ed.WriteMessage($"\nN={sol.Risers}  R={sol.Riser:0.#}  T={sol.Going:0.#}  " +
                            $"2R+T={2 * sol.Riser + sol.Going:0.#}  pitch={sol.PitchDeg:0.#}°  ({sol.Message})");
            if (!sol.Ok)
                return;

            int treads = sol.Treads;
            double neededRun = treads * sol.Going;

            PromptPointResult p1 = ed.GetPoint("\nStair start point: ");
            if (p1.Status != PromptStatus.OK) return;

            // Align the first flight to a nearby wall and put the rail on the open side.
            FindNearbyWall(p1.Value, out Vector3d? alignDir, out int openSide);
            ed.WriteMessage(neededRun > 0
                ? $"\nDrag the run (needs ~{neededRun:0} mm). It auto-continues as extra flights if it won't fit."
                : "\nDrag the run.");

            var path = new List<Point3d> { p1.Value };
            while (true)
            {
                var jig = new StairJig(path)
                {
                    Going = sol.Going, Width = w, TotalTreads = treads, OpenSide = openSide, AlignDir = alignDir,
                };
                PromptResult r = ed.Drag(jig);
                if (r.Status != PromptStatus.OK)
                    break; // Enter / Esc finishes
                if (jig.Cursor.DistanceTo(path[path.Count - 1]) < 1e-6)
                    continue;
                path.Add(jig.Cursor);
                alignDir = null; // only the first segment locks to the wall
                if (WallBuilder.TotalLength(path) + 1e-6 >= neededRun)
                    break; // all treads fit
            }

            if (path.Count < 2)
            {
                ed.WriteMessage("\nCancelled — no stair drawn.");
                return;
            }

            TrimPath(path, neededRun); // end exactly at the last tread if we overshot
            double finalLen = WallBuilder.TotalLength(path);
            int placed = Math.Min(treads, (int)(finalLen / sol.Going + 1e-6));

            var rec = StairRecord.From(sol);
            rec.Width = w;
            rec.OpenSide = openSide;
            rec.Path = new List<Point3d>(path);

            Txn.Run((tr, db) =>
            {
                WallXData.EnsureRegApp(tr, db);
                StairStore.Save(tr, db, rec);
                List<StairSeg> segs = StairPath.Plan(path, sol.Going, w, treads, openSide);
                ObjectId btrId = BuildBlock(tr, db, segs, "UP", FirstStepText(path, sol.Going, w));
                InsertAtOrigin(tr, db, btrId, WallXData.StairMarker, rec.Id, Layer);
            });

            ed.WriteMessage($"\nStair placed: {sol.Risers} risers across {path.Count - 1} flight(s).");
            if (placed < treads)
                ed.WriteMessage($"\nOnly {placed}/{treads} treads fit the path you drew — re-run and drag a longer/zig-zag path for the rest.");
        }

        [CommandMethod("CCSTAIRSEC")]
        public void CcStairSec()
        {
            Editor ed = Doc.Editor;
            if (!PickStair(ed, "\nSelect a stair for its section: ", out Guid id))
                return;
            PromptPointResult sp = ed.GetPoint("\nSection insertion point: ");
            if (sp.Status != PromptStatus.OK) return;

            Txn.Run((tr, db) =>
            {
                StairRecord rec = StairStore.Load(tr, db, id);
                if (rec == null) { ed.WriteMessage("\nStair record not found."); return; }
                EraseTagged(tr, db, WallXData.StairSecMarker, id);

                int landingAfter = 0;
                if (rec.Path.Count >= 3)
                    landingAfter = Math.Max(1, (int)(rec.Path[0].DistanceTo(rec.Path[1]) / rec.Going));
                List<StairSeg> segs = StairPath.Section(Point3d.Origin, rec.Risers, rec.Riser, rec.Going,
                    landingAfter, rec.Width);
                ObjectId btrId = BuildBlock(tr, db, segs, null, default);
                InsertAt(tr, db, sp.Value, btrId, WallXData.StairSecMarker, id, Layer);
            });
            ed.WriteMessage("\nSection drawn (same N, R, T as the plan).");
        }

        [CommandMethod("CCSTAIRNUM")]
        public void CcStairNum()
        {
            Editor ed = Doc.Editor;
            if (!PickStair(ed, "\nSelect a stair to number: ", out Guid id))
                return;

            Txn.Run((tr, db) =>
            {
                StairRecord rec = StairStore.Load(tr, db, id);
                if (rec == null) { ed.WriteMessage("\nStair record not found."); return; }
                EraseTagged(tr, db, WallXData.StairNumMarker, id);
                LayerStandards.EnsureLayer(tr, db, "A-ANNO");

                double height = Math.Max(120, Math.Min(rec.Width * 0.18, 220));
                ObjectId btrId = CreateAnon(tr, db, btr =>
                {
                    foreach ((Point3d pos, int num) in StairPath.TreadCenters(rec.Path, rec.Going, rec.Risers - 1))
                        AddText(btr, tr, pos, height, num.ToString());
                });
                InsertAtOrigin(tr, db, btrId, WallXData.StairNumMarker, id, "A-ANNO");
            });
            ed.WriteMessage("\nSteps numbered along the flight.");
        }

        /// <summary>CCSWAP routes here for stairs. Stairs are freehand path-based now.</summary>
        public static void SwapStair(ObjectId oid)
        {
            Doc.Editor.WriteMessage("\nThis is a freehand path stair — re-run CCSTAIR to reshape it. " +
                                    "(CCSWAP type-switching applies to doors/windows.)");
        }

        // ---- helpers ----

        private static (Point3d pos, double h, string s) FirstStepText(List<Point3d> path, double going, double w)
        {
            WallBuilder.PointAtDist(path, going * 0.5, out Point3d c, out Vector3d d);
            var perp = new Vector3d(-d.Y, d.X, 0);
            return (c + perp * (w * 0.28), Math.Max(150, Math.Min(w * 0.2, 250)), "UP");
        }

        private static ObjectId BuildBlock(Transaction tr, Database db, List<StairSeg> segs,
                                           string upText, (Point3d pos, double h, string s) up)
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
                if (upText != null)
                    AddText(btr, tr, up.pos, up.h, up.s);
            });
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

        /// <summary>Trim the path so its total length is exactly <paramref name="target"/> (if longer).</summary>
        private static void TrimPath(List<Point3d> path, double target)
        {
            if (target <= 0) return;
            double acc = 0;
            for (int i = 0; i < path.Count - 1; i++)
            {
                double segLen = path[i].DistanceTo(path[i + 1]);
                if (acc + segLen >= target - 1e-6)
                {
                    Vector3d dir = (path[i + 1] - path[i]).GetNormal();
                    path[i + 1] = path[i] + dir * (target - acc);
                    if (i + 2 < path.Count)
                        path.RemoveRange(i + 2, path.Count - (i + 2));
                    return;
                }
                acc += segLen;
            }
        }

        /// <summary>Find the wall nearest <paramref name="p"/>; set the align direction + open (rail) side.</summary>
        private static void FindNearbyWall(Point3d p, out Vector3d? alignDir, out int openSide)
        {
            alignDir = null;
            openSide = 0;
            Vector3d dir = Vector3d.XAxis;
            int side = 0;
            double best = double.MaxValue;
            Txn.Run((tr, db) =>
            {
                foreach (WallMaster m in WallBuilder.EnumerateMasters(tr, db))
                {
                    WallBuilder.ClosestAlong(m.Centerline, p, out double da, out double pd);
                    double tol = Math.Max(m.Width, 1500.0);
                    if (pd < best && pd <= tol &&
                        WallBuilder.PointAtDist(m.Centerline, da, out Point3d wc, out Vector3d wd))
                    {
                        best = pd;
                        dir = wd;
                        var perp = new Vector3d(-wd.Y, wd.X, 0);
                        double s = (wc - p).DotProduct(perp);
                        side = s >= 0 ? -1 : 1; // rail on the side away from the wall
                    }
                }
            });
            if (best < double.MaxValue)
            {
                alignDir = dir;
                openSide = side;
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
