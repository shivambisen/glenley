using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.StructuralCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Structural objects with Z data for the section system (Stage 12B): beams (path + width/depth),
    /// floor slabs (boundary + thickness), and plinth/parapet variants. Each is a plan entity carrying
    /// CARSON_WALL XData (marker + level + dimensions) so the section generator (12C) can derive its
    /// real elevation and the section reactor (12E) can watch it.
    /// </summary>
    public class StructuralCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        [CommandMethod("CCBEAM")]
        public void CcBeam()
        {
            Editor ed = Doc.Editor;
            if (!PromptLevel(ed, out int level)) return;
            if (!TryGetDouble(ed, "Beam width", 230.0, out double w)) return;
            if (!TryGetDouble(ed, "Beam depth", 450.0, out double d)) return;
            List<Point3d> path = PickPath(ed, "\nBeam path", minPts: 2);
            if (path == null) return;

            Txn.Run((tr, db) => DrawPath(tr, db, path, w, d, level, WallXData.BeamMarker, "S-BEAM"));
            ed.WriteMessage($"\nBeam on level {level}: {w:0}×{d:0}, {path.Count - 1} span(s).");
        }

        [CommandMethod("CCSLAB")]
        public void CcSlab()
        {
            Editor ed = Doc.Editor;
            if (!PromptLevel(ed, out int level)) return;
            double defThk = SlabDefault(level);
            if (!TryGetDouble(ed, "Slab thickness", defThk, out double thk)) return;
            List<Point3d> bnd = PickPath(ed, "\nSlab boundary", minPts: 3);
            if (bnd == null) return;

            Txn.Run((tr, db) => DrawBoundary(tr, db, bnd, thk, level, WallXData.SlabMarker, "S-SLAB"));
            ed.WriteMessage($"\nSlab on level {level}: thickness {thk:0}, {bnd.Count}-pt boundary.");
        }

        [CommandMethod("CCPLINTH")]
        public void CcPlinth()
        {
            Editor ed = Doc.Editor;
            if (!PromptLevel(ed, out int level)) return;
            if (!TryGetDouble(ed, "Plinth/foundation thickness", 300.0, out double thk)) return;
            List<Point3d> bnd = PickPath(ed, "\nPlinth boundary", minPts: 3);
            if (bnd == null) return;

            Txn.Run((tr, db) => DrawBoundary(tr, db, bnd, thk, level, WallXData.PlinthMarker, "S-FNDN"));
            ed.WriteMessage($"\nPlinth on level {level}: thickness {thk:0}.");
        }

        [CommandMethod("CCPARAPET")]
        public void CcParapet()
        {
            Editor ed = Doc.Editor;
            if (!PromptLevel(ed, out int level)) return;
            if (!TryGetDouble(ed, "Parapet wall thickness", 150.0, out double w)) return;
            if (!TryGetDouble(ed, "Parapet height", 1000.0, out double h)) return;
            List<Point3d> path = PickPath(ed, "\nParapet path", minPts: 2);
            if (path == null) return;

            Txn.Run((tr, db) => DrawPath(tr, db, path, w, h, level, WallXData.ParapetMarker, "S-PARAPET"));
            ed.WriteMessage($"\nParapet on level {level}: thickness {w:0}, height {h:0}.");
        }

        [CommandMethod("CCSTRUCTINFO")]
        public void CcStructInfo()
        {
            Editor ed = Doc.Editor;
            var peo = new PromptEntityOptions("\nSelect a beam / slab / plinth / parapet: ");
            peo.SetRejectMessage("\nMust be a Glenley structural object.");
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK)
                return;

            Txn.Run((tr, db) =>
            {
                if (!(tr.GetObject(per.ObjectId, OpenMode.ForRead) is Entity ent)
                    || !WallXData.ReadStruct(ent, out string marker, out Guid id, out int level, out double w, out double d))
                {
                    ed.WriteMessage("\nNot a Glenley structural object.");
                    return;
                }
                Level lvl = BuildingModel.Get(tr, db, level);
                string lvlDesc = lvl != null ? $"{lvl.Name} (FFL {lvl.FFL:0}, h {lvl.Height:0})" : "(undefined)";
                ed.WriteMessage($"\n{marker}  id {id.ToString("N").Substring(0, 8)}  level {level} {lvlDesc}");

                switch (marker)
                {
                    case WallXData.BeamMarker:
                        ed.WriteMessage($"\n  width {w:0}, depth {d:0}" +
                                        (lvl != null ? $"  ->  beam bottom @ {lvl.FFL + lvl.Height - d:0}" : ""));
                        break;
                    case WallXData.SlabMarker:
                        ed.WriteMessage($"\n  thickness {w:0}" +
                                        (lvl != null ? $"  ->  slab top @ {lvl.FFL:0}, soffit @ {lvl.FFL - w:0}" : ""));
                        break;
                    case WallXData.PlinthMarker:
                        ed.WriteMessage($"\n  thickness {w:0}" + (lvl != null ? $"  ->  top @ {lvl.FFL:0}" : ""));
                        break;
                    case WallXData.ParapetMarker:
                        ed.WriteMessage($"\n  thickness {w:0}, height {d:0}" +
                                        (lvl != null ? $"  ->  {lvl.FFL:0} up to {lvl.FFL + d:0}" : ""));
                        break;
                }
            });
        }

        // ---- drawing ----

        internal static void DrawPath(Transaction tr, Database db, List<Point3d> path, double w, double d,
                                     int level, string marker, string layer)
        {
            LayerStandards.EnsureLayer(tr, db, layer);
            WallXData.EnsureRegApp(tr, db);
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

            // A beam is ABOVE the plan's cut plane — drawn dashed + light so it reads as overhead.
            bool overhead = marker == WallXData.BeamMarker;
            string lt = overhead ? EnsureLinetype(tr, db, "DASHED") : null;
            var id = Guid.NewGuid();

            // Two edge lines (visual width), tagged as the master's edges so the project push
            // migrates them WITH the beam instead of stranding them in the host ...
            AddPoly(tr, ms, WallBuilder.VertexOffsets(path, w / 2).ToList(), layer, false,
                    WallXData.IdXData(WallXData.StructEdgeMarker, id), lt, overhead);
            AddPoly(tr, ms, WallBuilder.VertexOffsets(path, -w / 2).ToList(), layer, false,
                    WallXData.IdXData(WallXData.StructEdgeMarker, id), lt, overhead);
            // ... plus the centerline master carrying the XData.
            AddPoly(tr, ms, path, layer, false, WallXData.StructXData(marker, id, level, w, d), lt, overhead);
        }

        internal static void DrawBoundary(Transaction tr, Database db, List<Point3d> bnd, double thk,
                                         int level, string marker, string layer)
        {
            LayerStandards.EnsureLayer(tr, db, layer);
            WallXData.EnsureRegApp(tr, db);
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
            AddPoly(tr, ms, bnd, layer, true, WallXData.StructXData(marker, Guid.NewGuid(), level, thk, 0));
        }

        private static void AddPoly(Transaction tr, BlockTableRecord ms, IList<Point3d> pts, string layer,
                                    bool closed, ResultBuffer xdata, string linetype = null, bool faded = false)
        {
            var pl = new Polyline { Layer = layer, Closed = closed };
            for (int i = 0; i < pts.Count; i++)
                pl.AddVertexAt(i, new Point2d(pts[i].X, pts[i].Y), 0, 0, 0);
            ms.AppendEntity(pl);
            tr.AddNewlyCreatedDBObject(pl, true);
            if (linetype != null)
            {
                pl.Linetype = linetype;
                pl.LinetypeScale = Config.AnnotationScale;   // dash pattern readable at building scale
            }
            if (faded)
                pl.Transparency = new Autodesk.AutoCAD.Colors.Transparency(127);   // ~50%
            if (xdata != null)
                pl.XData = xdata;
        }

        /// <summary>The named linetype, loaded from acad.lin/acadiso.lin if the drawing lacks it;
        /// null (= keep ByLayer) when it can't be loaded.</summary>
        private static string EnsureLinetype(Transaction tr, Database db, string name)
        {
            var ltt = (LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead);
            if (ltt.Has(name)) return name;
            try { db.LoadLineTypeFile(name, "acad.lin"); }
            catch { try { db.LoadLineTypeFile(name, "acadiso.lin"); } catch { } }
            return ltt.Has(name) ? name : null;
        }

        // ---- prompts ----

        private static bool PromptLevel(Editor ed, out int level)
        {
            int def = 0;
            Txn.Run((tr, db) =>
            {
                List<Level> ls = BuildingModel.Load(tr, db);
                if (ls.Count > 0) def = ls[0].Index;
                if (ls.Count > 0)
                    ed.WriteMessage("\nLevels: " + string.Join(", ", ls.Select(l => $"{l.Index}:{l.Name}")));
                else
                    ed.WriteMessage("\n(No levels defined yet — CCLEVEL sets them; the index is still stored.)");
            });
            return TryGetInt(ed, "Level index", def, out level);
        }

        internal static double SlabDefault(int level)
        {
            double def = 150.0;
            Txn.Run((tr, db) => { Level l = BuildingModel.Get(tr, db, level); if (l != null) def = l.SlabThickness; });
            return def;
        }

        private static List<Point3d> PickPath(Editor ed, string label, int minPts)
        {
            var pts = new List<Point3d>();
            PromptPointResult p1 = ed.GetPoint(label + " — first point: ");
            if (p1.Status != PromptStatus.OK) return null;
            pts.Add(p1.Value);
            while (true)
            {
                var po = new PromptPointOptions($"\nNext point ({pts.Count} so far, Enter to finish): ")
                { UseBasePoint = true, BasePoint = pts[pts.Count - 1], AllowNone = true };
                PromptPointResult pr = ed.GetPoint(po);
                if (pr.Status != PromptStatus.OK)
                    break;
                pts.Add(pr.Value);
            }
            if (pts.Count < minPts)
            {
                ed.WriteMessage($"\nNeed at least {minPts} points.");
                return null;
            }
            return pts;
        }

        private static bool TryGetInt(Editor ed, string msg, int def, out int value)
        {
            var o = new PromptIntegerOptions($"\n{msg} <{def}>: ") { DefaultValue = def, UseDefaultValue = true };
            PromptIntegerResult r = ed.GetInteger(o);
            value = r.Value;
            return r.Status == PromptStatus.OK;
        }

        private static bool TryGetDouble(Editor ed, string msg, double def, out double value)
        {
            var o = new PromptDoubleOptions($"\n{msg} <{def:0.#}>: ")
            { DefaultValue = def, UseDefaultValue = true, AllowNegative = false, AllowZero = false };
            PromptDoubleResult r = ed.GetDouble(o);
            value = r.Value;
            return r.Status == PromptStatus.OK;
        }
    }
}
