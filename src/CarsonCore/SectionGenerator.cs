using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Builds a combined full-height section from ONE cut line: for each level it maps the cut into
    /// that level's plan, collects the crossed objects (walls, columns, beams, openings, stair),
    /// projects them to real Z via the Building height model (§2), and stacks them by FFL into one
    /// drawing at the section's placement point. Section coords are (X = distance along the cut,
    /// Y = real elevation). All emitted geometry is tagged SECTION+id so a regen erases + redraws.
    /// Annotation (grids/datums/dims) is Stage 12D.
    /// </summary>
    public sealed class SectionGenerator
    {
        private readonly Transaction tr;
        private readonly Database db;
        private readonly BlockTableRecord ms;
        private readonly Guid id;
        private readonly Point3d place;

        private SectionGenerator(Transaction tr, Database db, Guid id, Point3d place)
        {
            this.tr = tr;
            this.db = db;
            this.id = id;
            this.place = place;
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
        }

        public static void Build(Transaction tr, Database db, SectionView view)
        {
            var g = new SectionGenerator(tr, db, view.Id, view.Placement);
            g.EraseOld();

            List<Level> levels = BuildingModel.Load(tr, db);
            if (levels.Count == 0)
                return;
            Level refLvl = levels.FirstOrDefault(l => l.Index == view.RefLevel) ?? levels[0];

            // Footprint-relative cut (drop the reference plan's origin), and the constant direction/length.
            Vec2 fA = V(view.CutA) - V(refLvl.PlanOrigin);
            Vec2 fB = V(view.CutB) - V(refLvl.PlanOrigin);
            Vec2 u = (fB - fA).Unit;
            double len = (fB - fA).Length;
            if (len < 1.0)
                return;

            foreach (Level L in levels)
            {
                Vec2 cutA = fA + V(L.PlanOrigin);
                Vec2 cutB = fB + V(L.PlanOrigin);
                g.SliceLevel(L, cutA, cutB, u, len);
            }
            g.DrawShell(levels, len);
        }

        // ---- per-level slice ----

        private void SliceLevel(Level L, Vec2 cutA, Vec2 cutB, Vec2 u, double len)
        {
            double ffl = L.FFL, top = L.FFL + L.Height, soffit = L.SlabSoffit;
            double Along(Vec2 p) => (p - cutA).Dot(u);

            // Walls — poché where the cut crosses the centerline (FFL -> slab soffit).
            foreach (WallMaster m in WallBuilder.EnumerateMasters(tr, db))
            {
                string layer = string.Equals(m.Role, "INT-WALLS", StringComparison.OrdinalIgnoreCase) ? "INT-WALLS" : "EXT-WALLS";
                for (int i = 0; i < m.Centerline.Count - 1; i++)
                    if (Geo2.SegIntersectPoint(cutA, cutB, V(m.Centerline[i]), V(m.Centerline[i + 1]), out Vec2 ip))
                        Poche(Along(ip), m.Width, ffl, soffit, layer);
            }

            // Columns — poché where the cut passes within the column footprint.
            foreach (Entity ent in Entities())
            {
                if (WallXData.Marker(ent) != WallXData.ColMarker || !WallXData.ReadCol(ent, out _, out _, out double a, out _, out _))
                    continue;
                Vec2 c = ExtentsCenter(ent);
                if (c.X == double.MinValue) continue;
                if (Geo2.PointToSegment(cutA, cutB, c) <= a / 2 + 1)
                    Poche(Along(c), a, ffl, soffit, "COLS");
            }

            // Beams — solid-black rect under the slab (top -> top-depth).
            foreach ((List<Point3d> path, double w, double d) in Structural(WallXData.BeamMarker))
                for (int i = 0; i < path.Count - 1; i++)
                    if (Geo2.SegIntersectPoint(cutA, cutB, V(path[i]), V(path[i + 1]), out Vec2 ip))
                        SolidRect(Along(ip), w, top - d, top, "S-BEAM");

            // Parapet (above this level's roof) / plinth (below this floor).
            foreach ((List<Point3d> path, double w, double d) in Structural(WallXData.ParapetMarker))
                for (int i = 0; i < path.Count - 1; i++)
                    if (Geo2.SegIntersectPoint(cutA, cutB, V(path[i]), V(path[i + 1]), out Vec2 ip))
                        Poche(Along(ip), w, top, top + d, "S-PARAPET");
            foreach ((List<Point3d> path, double w, double d) in Structural(WallXData.PlinthMarker))
                for (int i = 0; i < path.Count; i++)
                    if (Geo2.SegIntersectPoint(cutA, cutB, V(path[i]), V(path[(i + 1) % path.Count]), out Vec2 ip))
                        Poche(Along(ip), Math.Max(w, 300), ffl - w, ffl, "S-FNDN");

            // Openings on a cut wall — elevation rect at sill -> head.
            foreach (OpeningRecord o in OpeningStore.LoadAll(tr, db))
            {
                WallMaster host = WallBuilder.GetMaster(tr, db, o.HostId);
                if (host == null || !WallBuilder.PointAtDist(host.Centerline, o.PosDist, out Point3d c3, out _))
                    continue;
                Vec2 cv = V(c3);
                if (Geo2.PointToSegment(cutA, cutB, cv) > Math.Max(host.Width, 200))
                    continue;
                (double sill, double head) = Aperture(o.Family);
                OpeningRect(Along(cv), o.Width, ffl + sill, ffl + head,
                    string.Equals(o.Family, "window", StringComparison.OrdinalIgnoreCase) ? "A-GLAZ" : "A-DOOR");
            }

            // Stair spanning this storey (FFL -> FFL + height).
            foreach (StairRecord s in StairStore.LoadAll(tr, db))
            {
                if (s.Path == null || s.Path.Count < 2) continue;
                Vec2? hit = null;
                for (int i = 0; i < s.Path.Count - 1 && hit == null; i++)
                    if (Geo2.SegIntersectPoint(cutA, cutB, V(s.Path[i]), V(s.Path[i + 1]), out Vec2 ip))
                        hit = ip;
                if (hit != null)
                    DrawStair(s, Along(hit.Value), ffl);
            }

            // This level's floor slab band, full cut width.
            SlabBand(0, len, ffl, L.SlabThickness);
        }

        // ---- shell: roof slab + ground/earth ----

        private void DrawShell(List<Level> levels, double len)
        {
            Level top = levels[levels.Count - 1];
            double roof = top.FFL + top.Height;
            SlabBand(0, len, roof, top.SlabThickness); // roof slab

            Level ground = levels[0];
            double g = ground.FFL;
            double margin = Math.Max(len * 0.08, 500);
            Line(SP(-margin, g), SP(len + margin, g)); // ground line
            // earth hatch below ground
            double depth = 1500;
            Point3d[] earth = { SP(-margin, g), SP(len + margin, g), SP(len + margin, g - depth), SP(-margin, g - depth) };
            FillHatch(earth, "ANSI31", Math.Max(len * 0.02, 60), "S-FNDN", 0);
            Outline(earth, "S-FNDN");
        }

        // ---- element drawing (section coords; place applied via SP) ----

        private void Poche(double along, double w, double z0, double z1, string layer)
        {
            if (w <= 0 || Math.Abs(z1 - z0) < 1) return;
            Point3d[] r = { SP(along - w / 2, z0), SP(along + w / 2, z0), SP(along + w / 2, z1), SP(along - w / 2, z1) };
            Outline(r, layer);
            FillHatch(r, "ANSI31", Math.Max(w * 0.12, 15), "A-HATCH", 0);
        }

        private void SolidRect(double along, double w, double z0, double z1, string layer)
        {
            if (w <= 0 || Math.Abs(z1 - z0) < 1) return;
            Point3d[] r = { SP(along - w / 2, z0), SP(along + w / 2, z0), SP(along + w / 2, z1), SP(along - w / 2, z1) };
            Outline(r, layer);
            FillHatch(r, "SOLID", 1, layer, 250); // solid-black beam
        }

        private void SlabBand(double x0, double x1, double ffl, double thk)
        {
            if (thk <= 0) return;
            Point3d[] r = { SP(x0, ffl - thk), SP(x1, ffl - thk), SP(x1, ffl), SP(x0, ffl) };
            Outline(r, "S-SLAB");
        }

        private void OpeningRect(double along, double w, double z0, double z1, string layer)
        {
            Point3d[] r = { SP(along - w / 2, z0), SP(along + w / 2, z0), SP(along + w / 2, z1), SP(along - w / 2, z1) };
            Outline(r, layer);
        }

        private void DrawStair(StairRecord s, double along0, double ffl)
        {
            int n = Math.Max(1, s.Risers);
            double R = s.Riser, T = s.Going;
            int landingAfter = s.Flight2Risers > 0 ? s.Flight1Risers : 0;
            double x = along0;
            Point3d prev = SP(x, ffl);
            for (int i = 1; i <= n; i++)
            {
                Point3d riserTop = SP(x, ffl + i * R);
                Line(prev, riserTop);
                prev = riserTop;
                if (i < n)
                {
                    x += (landingAfter > 0 && i == landingAfter) ? Math.Max(s.Width, T) : T;
                    Point3d treadEnd = SP(x, ffl + i * R);
                    Line(prev, treadEnd);
                    prev = treadEnd;
                }
            }
            Line(SP(along0, ffl), SP(x, ffl + n * R)); // soffit / flight cross-line
        }

        // ---- primitives ----

        private Point3d SP(double along, double z) => new Point3d(place.X + along, place.Y + z, 0);

        private void Line(Point3d a, Point3d b, string layer = "A-SECT")
        {
            LayerStandards.EnsureLayer(tr, db, layer);
            var ln = new Line(a, b) { Layer = layer };
            ms.AppendEntity(ln);
            tr.AddNewlyCreatedDBObject(ln, true);
            Tag(ln);
        }

        private void Outline(Point3d[] r, string layer)
        {
            LayerStandards.EnsureLayer(tr, db, layer);
            var pl = new Polyline { Layer = layer, Closed = true };
            for (int i = 0; i < r.Length; i++)
                pl.AddVertexAt(i, new Point2d(r[i].X, r[i].Y), 0, 0, 0);
            ms.AppendEntity(pl);
            tr.AddNewlyCreatedDBObject(pl, true);
            Tag(pl);
        }

        private void FillHatch(Point3d[] r, string pattern, double scale, string layer, int colorIndex)
        {
            try
            {
                LayerStandards.EnsureLayer(tr, db, layer);
                var hatch = new Hatch { Layer = layer };
                hatch.SetDatabaseDefaults();
                hatch.Layer = layer;
                if (colorIndex > 0) hatch.ColorIndex = colorIndex;
                ms.AppendEntity(hatch);
                tr.AddNewlyCreatedDBObject(hatch, true);
                hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);
                hatch.PatternScale = scale <= 0 ? 1.0 : scale;
                hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);
                var verts = new Point2dCollection();
                var bulges = new DoubleCollection();
                foreach (Point3d p in r) { verts.Add(new Point2d(p.X, p.Y)); bulges.Add(0.0); }
                hatch.AppendLoop(HatchLoopTypes.Polyline, verts, bulges);
                hatch.EvaluateHatch(true);
                Tag(hatch);
                var dot = (DrawOrderTable)tr.GetObject(ms.DrawOrderTableId, OpenMode.ForWrite);
                dot.MoveToBottom(new ObjectIdCollection { hatch.ObjectId });
            }
            catch { /* fill is best-effort; outline still shows */ }
        }

        private void Tag(Entity e) => e.XData = WallXData.IdXData(WallXData.SectionMarker, id);

        // ---- model queries ----

        private IEnumerable<Entity> Entities()
        {
            foreach (ObjectId oid in ms)
                if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent)
                    yield return ent;
        }

        private IEnumerable<(List<Point3d> Path, double W, double D)> Structural(string marker)
        {
            foreach (Entity ent in Entities())
                if (WallXData.ReadStruct(ent, out string m, out _, out _, out double w, out double d) && m == marker)
                {
                    List<Point3d> pts = WallXData.ReadCenterline(ent);
                    if (pts.Count >= 2)
                        yield return (pts, w, d);
                }
        }

        private Vec2 ExtentsCenter(Entity ent)
        {
            try
            {
                Extents3d e = ent.GeometricExtents;
                return new Vec2((e.MinPoint.X + e.MaxPoint.X) / 2, (e.MinPoint.Y + e.MaxPoint.Y) / 2);
            }
            catch { return new Vec2(double.MinValue, double.MinValue); }
        }

        private void EraseOld()
        {
            var hits = new List<ObjectId>();
            foreach (ObjectId oid in ms)
                if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent
                    && WallXData.TryReadId(ent, WallXData.SectionMarker, out Guid g) && g == id)
                    hits.Add(oid);
            foreach (ObjectId oid in hits)
                ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();
        }

        private static (double sill, double head) Aperture(string family)
            => string.Equals(family, "window", StringComparison.OrdinalIgnoreCase) ? (900.0, 2100.0) : (0.0, 2100.0);

        private static Vec2 V(Point3d p) => new Vec2(p.X, p.Y);
    }
}
