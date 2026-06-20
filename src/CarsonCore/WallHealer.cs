using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Corner healing / junction cleanup. Rebuilds every wall's visible double-line faces from
    /// the master centerlines so junctions are always clean:
    ///
    ///   - same-role walls are boolean-unioned (L / T / cross corners merge cleanly);
    ///   - the exterior shell is subtracted from interior partitions (interiors butt the shell);
    ///   - every column is subtracted from both, so walls read cleanly around columns (de-clash).
    ///
    /// The unioned region per role is exploded back into face LINES (tagged FACE) on the role
    /// layer. Masters and columns are never touched, so this is safe to run repeatedly and from
    /// the reactor.
    /// </summary>
    public static class WallHealer
    {
        private sealed class Axis
        {
            public List<Point3d> Centerline;
            public double Width;
            public string Role;
        }

        /// <summary>Guarded, single-transaction entry. Used by CCWALLHEAL, CCWALL/CCCOL and the reactor.</summary>
        public static void Heal()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            if (doc == null)
                return;

            WallReactor.Suspend();
            try
            {
                Txn.Run((tr, db) => HealAll(tr, db));
            }
            catch (Exception ex)
            {
                doc.Editor.WriteMessage("\nWall heal failed: " + ex.Message);
            }
            finally
            {
                WallReactor.Resume();
            }
        }

        /// <summary>Regenerate all wall faces. Must run inside a transaction (and with the reactor suspended).</summary>
        public static void HealAll(Transaction tr, Database db)
        {
            WallXData.EnsureRegApp(tr, db);

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

            var extMasters = new List<Axis>();
            var intMasters = new List<Axis>();
            var columnIds = new List<ObjectId>();
            var faceIds = new List<ObjectId>();

            foreach (ObjectId oid in ms)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent))
                    continue;

                switch (WallXData.Marker(ent))
                {
                    case WallXData.AxisMarker:
                        if (WallXData.ReadAxis(ent, out _, out string role, out double width, out _))
                        {
                            List<Point3d> pts = WallXData.ReadCenterline(ent);
                            if (pts.Count >= 2)
                            {
                                var ax = new Axis { Centerline = pts, Width = width, Role = role };
                                if (string.Equals(role, "INT-WALLS", StringComparison.OrdinalIgnoreCase))
                                    intMasters.Add(ax);
                                else
                                    extMasters.Add(ax);
                            }
                        }
                        break;
                    case WallXData.ColMarker:
                        columnIds.Add(oid);
                        break;
                    case WallXData.FaceMarker:
                        faceIds.Add(oid);
                        break;
                }
            }

            // Erase the previous derived faces.
            foreach (ObjectId oid in faceIds)
                ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();

            // Union per role (from per-segment quads — robust for loops / overlaps).
            Region ext = UnionMasters(extMasters);
            Region inter = UnionMasters(intMasters);

            // If a union failed entirely but walls exist, we'll fall back to raw outlines so
            // walls are NEVER invisible (only their junctions go un-healed).
            bool extRaw = ext == null && extMasters.Count > 0;
            bool intRaw = inter == null && intMasters.Count > 0;

            // Interior partitions butt the exterior shell.
            if (ext != null && inter != null)
                Subtract(inter, ext);

            // Columns cut both so walls read around them.
            foreach (ObjectId cid in columnIds)
            {
                Region col = ColumnRegion(tr, cid);
                if (col == null)
                    continue;
                if (ext != null) Subtract(ext, col);
                if (inter != null) Subtract(inter, col);
                col.Dispose();
            }

            DrawFaces(tr, db, ms, ext, "EXT-WALLS");
            DrawFaces(tr, db, ms, inter, "INT-WALLS");
            ext?.Dispose();
            inter?.Dispose();

            if (extRaw) DrawRawOutlines(tr, db, ms, extMasters, "EXT-WALLS");
            if (intRaw) DrawRawOutlines(tr, db, ms, intMasters, "INT-WALLS");
        }

        private static Region UnionMasters(List<Axis> masters)
        {
            Region acc = null;
            foreach (Axis a in masters)
            {
                foreach (Point3d[] quad in WallBuilder.SegmentQuads(a.Centerline, a.Width))
                {
                    Region r = MakeQuadRegion(quad);
                    if (r == null)
                        continue;
                    if (acc == null)
                    {
                        acc = r;
                    }
                    else
                    {
                        try { acc.BooleanOperation(BooleanOperationType.BoolUnite, r); }
                        catch { }
                        r.Dispose();
                    }
                }
            }
            return acc;
        }

        /// <summary>Safety net: draw each wall's raw double-line outline (un-healed but visible).</summary>
        private static void DrawRawOutlines(Transaction tr, Database db, BlockTableRecord ms,
                                            List<Axis> masters, string layer)
        {
            LayerStandards.EnsureLayer(tr, db, layer);
            foreach (Axis a in masters)
            {
                try
                {
                    List<Point3d> outline = WallBuilder.BuildOutline(a.Centerline, a.Width);
                    Polyline pl = GeometryUtils.PolylineFromPoints(outline, closed: true);
                    pl.SetDatabaseDefaults();
                    pl.Layer = layer;
                    Txn.AppendToModelSpace(tr, db, pl);
                    pl.XData = WallXData.FaceXData();
                }
                catch { }
            }
        }

        private static Region MakeQuadRegion(Point3d[] quad)
        {
            Polyline pl = null;
            try
            {
                pl = GeometryUtils.PolylineFromPoints(quad, closed: true);
                return RegionFromCurve(pl);
            }
            catch
            {
                return null;
            }
            finally
            {
                pl?.Dispose();
            }
        }

        private static void Subtract(Region target, Region cutter)
        {
            try
            {
                using (var clone = (Region)cutter.Clone())
                    target.BooleanOperation(BooleanOperationType.BoolSubtract, clone);
            }
            catch
            {
                // leave target unchanged on failure
            }
        }

        private static Region ColumnRegion(Transaction tr, ObjectId colId)
        {
            Entity clone = null;
            try
            {
                if (!(tr.GetObject(colId, OpenMode.ForRead) is Curve curve))
                    return null;
                clone = (Entity)curve.Clone();
                return RegionFromCurve(clone);
            }
            catch
            {
                return null;
            }
            finally
            {
                clone?.Dispose();
            }
        }

        private static Region RegionFromCurve(Entity closedCurve)
        {
            var curves = new DBObjectCollection { closedCurve };
            DBObjectCollection regions = Region.CreateFromCurves(curves);
            if (regions.Count == 0)
                return null;
            var region = (Region)regions[0];
            for (int i = 1; i < regions.Count; i++)
                ((Region)regions[i]).Dispose();
            return region;
        }

        private static void DrawFaces(Transaction tr, Database db, BlockTableRecord ms, Region region, string layer)
        {
            if (region == null)
                return;
            try
            {
                if (region.Area < 1e-6)
                    return;
            }
            catch
            {
                return;
            }

            LayerStandards.EnsureLayer(tr, db, layer);

            var pieces = new DBObjectCollection();
            region.Explode(pieces);
            foreach (DBObject obj in pieces)
            {
                if (obj is Entity e)
                {
                    e.Layer = layer;
                    Txn.AppendToModelSpace(tr, db, e);
                    e.XData = WallXData.FaceXData();
                }
            }
        }
    }
}
