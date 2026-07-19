using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.DiagCommands))]

namespace CarsonCore
{
    /// <summary>
    /// READ-ONLY diagnostics for the copied-plan / opening-host bug. CCHOSTDIAG changes nothing — it
    /// never heals, writes or de-duplicates. It prints:
    ///   • which CarsonCore.dll is actually loaded (path + version + file build time), so a stale DLL
    ///     can be ruled out first;
    ///   • whether the editor even has a notion of separate "plans" (registered plan origins);
    ///   • every wall master's handle + GUID, and whether any GUIDs are duplicated (the copy tell);
    ///   • for a picked point, EVERY candidate wall FindHostWall considers, why each is kept/rejected,
    ///     the winner, and — the key line — whether the winner's GUID is shared (which makes the
    ///     opening resolve back to the ORIGINAL wall after de-dup).
    /// </summary>
    public class DiagCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        [CommandMethod("CCHEALLOG")]
        public void CcHealLog()
        {
            WallHealer.Verbose = !WallHealer.Verbose;
            Doc.Editor.WriteMessage($"\nHeal logging {(WallHealer.Verbose ? "ON" : "OFF")}."
                + " Repeat the failing action (move/paste a door) to capture the [heal] trace.");
        }

        [CommandMethod("CCHOSTDIAG")]
        public void CcHostDiag()
        {
            Editor ed = Doc.Editor;
            Banner(ed);

            var ppo = new PromptPointOptions(
                "\nPick a point on a wall (as if placing a door), or [Wall] to inspect one wall <just dump>: ")
            { AllowNone = true };
            ppo.Keywords.Add("Wall");
            PromptPointResult ppr = ed.GetPoint(ppo);

            if (ppr.Status == PromptStatus.Keyword && ppr.StringResult == "Wall")
            {
                var peo = new PromptEntityOptions("\nPick a wall centerline: ");
                PromptEntityResult per = ed.GetEntity(peo);
                if (per.Status != PromptStatus.OK)
                    return;
                Txn.Run((tr, db) => { DumpAll(ed, tr, db); DumpWall(ed, tr, db, per.ObjectId); });
                return;
            }

            if (ppr.Status == PromptStatus.OK)
            {
                Txn.Run((tr, db) => { DumpAll(ed, tr, db); ResolvePoint(ed, tr, db, ppr.Value); });
                return;
            }

            Txn.Run((tr, db) => DumpAll(ed, tr, db));   // Enter / cancel → global dump only
        }

        // =====================================================================================
        // CCSECTIONDIAG — read-only trace of what CCSECTION's generator actually sees, per LEVEL.
        // Reveals the copied-plan section failures: a struct stranded on its SOURCE level index, a
        // stair with a plan block but no record on the copy, and — with an optional cut line — which
        // walls/structs/stairs the (re-based) cut actually crosses on each floor.
        // =====================================================================================
        [CommandMethod("CCSECTIONDIAG")]
        public void CcSectionDiag()
        {
            Editor ed = Doc.Editor;
            Banner(ed);

            List<Level> levels = null;
            Txn.Run((tr, db) => levels = BuildingModel.Load(tr, db));
            if (levels == null || levels.Count == 0)
            {
                ed.WriteMessage("\nNo building levels (CCLEVEL). CCSECTION has nothing to stack.");
                return;
            }

            // Optional cut line so we can report cut-crossing per level (Enter to skip).
            var a = new PromptPointOptions("\nCut line first point (Enter to skip crossing test): ") { AllowNone = true };
            PromptPointResult pa = ed.GetPoint(a);
            bool haveCut = pa.Status == PromptStatus.OK;
            Point3d cutA = pa.Value, cutB = Point3d.Origin;
            if (haveCut)
            {
                PromptPointResult pb = ed.GetPoint(new PromptPointOptions("\nCut line second point: ")
                { UseBasePoint = true, BasePoint = cutA });
                if (pb.Status != PromptStatus.OK) { haveCut = false; } else cutB = pb.Value;
            }

            Txn.Run((tr, db) => DumpSection(ed, tr, db, levels, haveCut, cutA, cutB));
        }

        private static void DumpSection(Editor ed, Transaction tr, Database db, List<Level> levels,
                                        bool haveCut, Point3d cutA, Point3d cutB)
        {
            List<Point3d> origins = PlanOrigins(tr, db);
            ed.WriteMessage($"\n\n=== LEVELS ({levels.Count}) ===");
            foreach (Level L in levels)
                ed.WriteMessage($"\n  [{L.Index}] {L.Name,-10} FFL {L.FFL,7:0} h {L.Height,5:0} slab {L.SlabThickness,4:0}"
                              + $"  origin ({L.PlanOrigin.X:0},{L.PlanOrigin.Y:0})");
            ed.WriteMessage($"\nDistinct plan origins: {origins.Count}"
                          + (origins.Count < 2 ? "  <- only ONE plan; every level stacks the SAME geometry." : ""));

            // Reference level = plan nearest the cut midpoint (mirrors CCSECTION).
            int refPlan = -1;
            if (haveCut)
            {
                var mid = new Point3d((cutA.X + cutB.X) / 2, (cutA.Y + cutB.Y) / 2, 0);
                refPlan = Nearest(mid, origins);
                ed.WriteMessage($"\nCut midpoint nearest plan: [{refPlan}] -> reference level for propagation.");
            }

            // ---- WALLS ----
            List<W> walls = Walls(tr, db);
            ed.WriteMessage($"\n\n=== WALLS ({walls.Count}) — assigned to a level by NEAREST plan origin ===");
            foreach (Level L in levels)
            {
                int li = Nearest(L.PlanOrigin, origins);
                var mine = walls.Where(w => Nearest(Avg(w.Cl), origins) == li).ToList();
                int crossed = haveCut ? mine.Count(w => CutCrosses(w.Cl, cutA, cutB, origins[refPlan], L.PlanOrigin)) : -1;
                ed.WriteMessage($"\n  level {L.Index} ({L.Name}): {mine.Count} wall(s)"
                              + (haveCut ? $", cut crosses {crossed}" : ""));
                foreach (W w in mine)
                {
                    Point3d c = Avg(w.Cl);
                    bool x = haveCut && CutCrosses(w.Cl, cutA, cutB, origins[refPlan], L.PlanOrigin);
                    ed.WriteMessage($"\n     h{w.Handle,-6} {w.Role,-9} c=({c.X:0},{c.Y:0}) GUID {Short(w.Id)}"
                                  + (haveCut ? (x ? "  CUT-CROSSES" : "  (not crossed)") : ""));
                }
            }

            // ---- STRUCTS (beam/slab/plinth/parapet) ----
            List<S> structs = Structs(tr, db);
            ed.WriteMessage($"\n\n=== STRUCTS ({structs.Count}) — STORED level index vs SPATIAL (nearest-origin) level ===");
            foreach (S s in structs)
            {
                int spatialPlan = Nearest(s.Center, origins);
                Level spatialL = levels.FirstOrDefault(L => Nearest(L.PlanOrigin, origins) == spatialPlan);
                int spatialIdx = spatialL?.Index ?? -1;
                bool mismatch = spatialIdx != s.Level;
                ed.WriteMessage($"\n  {s.Marker,-8} c=({s.Center.X:0},{s.Center.Y:0}) storedLevel={s.Level} "
                              + $"spatialLevel={spatialIdx}"
                              + (mismatch ? "  <== MISMATCH (copy kept source level; NEW build fixes via spatial)" : "  ok"));
            }

            // ---- STAIRS ----
            List<StairRecord> recs = StairStore.LoadAll(tr, db);
            List<(Guid Id, Point3d Pos, bool RecFound, Point3d Center)> blocks = StairBlocks(tr, db, recs);
            ed.WriteMessage($"\n\n=== STAIRS: {recs.Count} record(s) in CARSON_STAIRS, {blocks.Count} plan block(s) in model ===");
            if (blocks.Count > recs.Count)
                ed.WriteMessage("\n  -> more blocks than records = a COPY has a stair block but no record of its own."
                              + "\n     OLD build (records only) can't place it; NEW build renders each block by its offset.");
            foreach ((Guid Id, Point3d Pos, bool RecFound, Point3d Center) b in blocks)
            {
                int plan = Nearest(b.Center, origins);
                Level L = levels.FirstOrDefault(x => Nearest(x.PlanOrigin, origins) == plan);
                ed.WriteMessage($"\n  block GUID {Short(b.Id)} insOffset=({b.Pos.X:0},{b.Pos.Y:0}) "
                              + $"instanceCenter=({b.Center.X:0},{b.Center.Y:0}) record={(b.RecFound ? "FOUND" : "MISSING")} "
                              + $"-> level {(L?.Index.ToString() ?? "-")}");
            }
        }

        /// <summary>True if the section cut (drawn in the reference plan at <paramref name="refOrigin"/>),
        /// re-based to <paramref name="lvlOrigin"/>, crosses any segment of the centerline.</summary>
        private static bool CutCrosses(List<Point3d> cl, Point3d cutA, Point3d cutB, Point3d refOrigin, Point3d lvlOrigin)
        {
            if (cl == null || cl.Count < 2) return false;
            var off = new Vec2(lvlOrigin.X - refOrigin.X, lvlOrigin.Y - refOrigin.Y);
            var a = new Vec2(cutA.X, cutA.Y) + off;
            var b = new Vec2(cutB.X, cutB.Y) + off;
            for (int i = 0; i < cl.Count - 1; i++)
                if (Geo2.SegIntersectPoint(a, b, new Vec2(cl[i].X, cl[i].Y), new Vec2(cl[i + 1].X, cl[i + 1].Y), out _))
                    return true;
            return false;
        }

        private struct S { public string Marker; public int Level; public Point3d Center; }

        private static List<S> Structs(Transaction tr, Database db)
        {
            var list = new List<S>();
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent)) continue;
                if (!WallXData.ReadStruct(ent, out string m, out _, out int level, out _, out _)) continue;
                List<Point3d> pts = WallXData.ReadCenterline(ent);
                if (pts.Count >= 2) list.Add(new S { Marker = m, Level = level, Center = new Point3d(Avg(pts).X, Avg(pts).Y, 0) });
            }
            return list;
        }

        private static List<(Guid, Point3d, bool, Point3d)> StairBlocks(Transaction tr, Database db, List<StairRecord> recs)
        {
            var list = new List<(Guid, Point3d, bool, Point3d)>();
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is BlockReference br)) continue;
                if (!WallXData.TryReadId(br, WallXData.StairMarker, out Guid id)) continue;
                StairRecord rec = recs.FirstOrDefault(r => r.Id == id);
                Point3d center = Point3d.Origin;
                if (rec != null && rec.Path != null && rec.Path.Count > 0)
                {
                    Point3d pc = Avg(rec.Path);
                    center = new Point3d(pc.X + br.Position.X, pc.Y + br.Position.Y, 0);
                }
                list.Add((id, br.Position, rec != null, center));
            }
            return list;
        }

        // ---- proof of which DLL is loaded ----

        private static void Banner(Editor ed)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string loc = SafeLocation(asm);
            string built = "?";
            try { if (File.Exists(loc)) built = File.GetLastWriteTime(loc).ToString("yyyy-MM-dd HH:mm:ss"); }
            catch { }
            ed.WriteMessage("\n=== CCHOSTDIAG (read-only) ===");
            ed.WriteMessage($"\nLoaded assembly : {loc}");
            ed.WriteMessage($"\n  version {asm.GetName().Version}   file built {built}");
            ed.WriteMessage("\n  (if 'file built' is older than your last build, AutoCAD is running a STALE dll —");
            ed.WriteMessage("\n   close AutoCAD, rebuild, confirm load\\CarsonCore.dll updated, restart, NETLOAD.)");
        }

        private static string SafeLocation(Assembly asm)
        {
            try { return string.IsNullOrEmpty(asm.Location) ? "(shadow-copied / no path)" : asm.Location; }
            catch { return "(unavailable)"; }
        }

        // ---- global state dump: plans + all walls + duplicate GUIDs ----

        private static void DumpAll(Editor ed, Transaction tr, Database db)
        {
            List<Point3d> origins = PlanOrigins(tr, db);
            ed.WriteMessage($"\n\nRegistered plan origins (CARSON_BUILDING): {origins.Count}");
            if (origins.Count <= 1)
                ed.WriteMessage("\n  -> the editor CANNOT distinguish plans; ALL geometry is one plan."
                              + "\n     (FindHostWall's plan filter is INERT with < 2 origins.)");
            else
                for (int i = 0; i < origins.Count; i++)
                    ed.WriteMessage($"\n   plan[{i}] origin = ({origins[i].X:0}, {origins[i].Y:0})");

            List<W> walls = Walls(tr, db);
            ed.WriteMessage($"\n\nWall masters in model space: {walls.Count}");

            var dupGroups = walls.GroupBy(w => w.Id).Where(g => g.Count() > 1).ToList();
            ed.WriteMessage($"\nDuplicate wall GUIDs present: {(dupGroups.Count > 0 ? "YES" : "NO")}");
            if (dupGroups.Count > 0)
            {
                ed.WriteMessage("\n  -> a COPY has NOT been de-duplicated (DeduplicateIdentities has not reconciled it):");
                foreach (IGrouping<Guid, W> g in dupGroups)
                    ed.WriteMessage($"\n     GUID {Short(g.Key)} x{g.Count()}   handles: {string.Join(", ", g.Select(w => w.Handle))}");
            }

            foreach (W w in walls)
            {
                int plan = origins.Count > 1 ? Nearest(Avg(w.Cl), origins) : -1;
                ed.WriteMessage($"\n  handle {w.Handle,-6} GUID {Short(w.Id)} {w.Role,-9} "
                              + $"cl0=({(w.Cl.Count > 0 ? w.Cl[0].X : 0):0},{(w.Cl.Count > 0 ? w.Cl[0].Y : 0):0}) "
                              + $"plan={(plan < 0 ? "-" : plan.ToString())}");
            }
        }

        // ---- point mode: replay FindHostWall candidate-by-candidate ----

        private static void ResolvePoint(Editor ed, Transaction tr, Database db, Point3d p)
        {
            ed.WriteMessage($"\n\n[point mode] pick P = ({p.X:0}, {p.Y:0})");
            List<Point3d> origins = PlanOrigins(tr, db);
            int pickPlan = origins.Count > 1 ? Nearest(p, origins) : -1;
            ed.WriteMessage($"\n  pick's plan index: {(pickPlan < 0 ? "N/A (no plan scoping active)" : pickPlan.ToString())}");
            ed.WriteMessage("\n  candidates (mirrors FindHostWall):");

            double best = double.MaxValue;
            W winner = default; bool haveWin = false; double winDa = 0;
            foreach (W w in Walls(tr, db))
            {
                int plan = origins.Count > 1 ? Nearest(Avg(w.Cl), origins) : -1;
                bool planOk = pickPlan < 0 || plan == pickPlan;
                WallBuilder.ClosestAlong(w.Cl, p, out double da, out double pd);
                double tol = Math.Max(w.Width * 0.5 + 150.0, 600.0);
                bool within = pd <= tol;
                bool takes = planOk && within && pd < best;
                if (takes) { best = pd; winner = w; haveWin = true; winDa = da; }
                ed.WriteMessage($"\n   handle {w.Handle,-6} GUID {Short(w.Id)} perp={pd,8:0} tol={tol:0} "
                              + $"plan={(plan < 0 ? "-" : plan.ToString())} planOK={YN(planOk)} withinTol={YN(within)}"
                              + (takes ? "  <= new nearest" : (planOk && within ? "  (farther)" : "  REJECT")));
            }

            // The real call the placement path uses — proves this diagnostic reflects production code.
            bool found = OpeningStore.FindHostWall(tr, db, p, out Guid h, out double da2, out double _, out string r2);
            ed.WriteMessage("\n  --");
            if (!found) { ed.WriteMessage("\n  FindHostWall: NO host (nothing within tolerance)."); return; }
            ed.WriteMessage($"\n  FindHostWall returns: GUID {Short(h)}  posDist {da2:0}  role {r2}");
            if (haveWin)
                ed.WriteMessage($"\n  winning entity     : handle {winner.Handle}  GUID {Short(winner.Id)}  (posDist {winDa:0})");

            int shared = Walls(tr, db).Count(w => w.Id == h);
            if (shared > 1)
            {
                ed.WriteMessage($"\n  RAW (no de-dup): winning GUID {Short(h)} is shared by {shared} walls, so a bind by this");
                ed.WriteMessage("\n      GUID resolves to the FIRST-enumerated wall (the ORIGINAL), not the one you clicked.");
                if (haveWin)
                {
                    ed.WriteMessage("\n  FIX: CCDOOR/CCWINDOW/CCMOVEX now call WallHealer.EnsureUniqueIdentities BEFORE binding,");
                    ed.WriteMessage($"\n       so handle {winner.Handle} gets its own id and the opening binds to THIS wall (correct).");
                }
            }
            else
            {
                ed.WriteMessage("\n  winner GUID is unique -> opening will bind to exactly this wall (no collision).");
            }
        }

        // ---- wall mode: inspect one picked entity ----

        private static void DumpWall(Editor ed, Transaction tr, Database db, ObjectId oid)
        {
            if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent))
                return;
            string marker = WallXData.Marker(ent);
            ed.WriteMessage($"\n\n[wall mode] handle {ent.Handle}  oid {oid}  marker {marker ?? "(none)"}");
            if (!WallXData.ReadAxis(ent, out Guid id, out string role, out double width, out _))
            {
                ed.WriteMessage("\n  not a Glenley wall master (AXIS).");
                return;
            }
            List<Point3d> cl = WallXData.ReadCenterline(ent);
            List<Point3d> origins = PlanOrigins(tr, db);
            int plan = origins.Count > 1 ? Nearest(Avg(cl), origins) : -1;
            int shared = Walls(tr, db).Count(w => w.Id == id);
            ed.WriteMessage($"\n  GUID {Short(id)}  role {role}  width {width:0}");
            ed.WriteMessage($"\n  nearest plan origin: {(plan < 0 ? "N/A (no plan scoping)" : plan.ToString())}");
            ed.WriteMessage($"\n  GUID shared with other walls: {(shared > 1 ? $"YES (x{shared}) — this is a copy sharing identity" : "NO")}");
        }

        // ---- helpers (all read-only) ----

        private struct W
        {
            public string Handle;
            public Guid Id;
            public string Role;
            public double Width;
            public List<Point3d> Cl;
        }

        private static List<W> Walls(Transaction tr, Database db)
        {
            var list = new List<W>();
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent))
                    continue;
                if (WallXData.Marker(ent) != WallXData.AxisMarker)
                    continue;
                if (!WallXData.ReadAxis(ent, out Guid id, out string role, out double width, out _))
                    continue;
                list.Add(new W { Handle = ent.Handle.ToString(), Id = id, Role = role, Width = width, Cl = WallXData.ReadCenterline(ent) });
            }
            return list;
        }

        private static List<Point3d> PlanOrigins(Transaction tr, Database db)
        {
            var origins = new List<Point3d>();
            foreach (Level l in BuildingModel.Load(tr, db))
            {
                bool dup = false;
                foreach (Point3d o in origins) if (o.DistanceTo(l.PlanOrigin) < 1.0) { dup = true; break; }
                if (!dup) origins.Add(l.PlanOrigin);
            }
            return origins;
        }

        private static int Nearest(Point3d p, List<Point3d> origins)
        {
            int best = 0; double bd = double.MaxValue;
            for (int i = 0; i < origins.Count; i++)
            {
                double d = origins[i].DistanceTo(p);
                if (d < bd) { bd = d; best = i; }
            }
            return best;
        }

        private static Point3d Avg(List<Point3d> cl)
        {
            if (cl == null || cl.Count == 0) return Point3d.Origin;
            double x = 0, y = 0;
            foreach (Point3d p in cl) { x += p.X; y += p.Y; }
            return new Point3d(x / cl.Count, y / cl.Count, 0);
        }

        private static string Short(Guid id) => id.ToString("N").Substring(0, 8);
        private static string YN(bool b) => b ? "Y" : "N";
    }
}
