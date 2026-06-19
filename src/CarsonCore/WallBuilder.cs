using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// The core wall primitive: turns a centerline + width into a clean continuous double
    /// line and persists the defining data as XData. Reused by every later stage.
    ///
    /// Offset math mirrors the reference: the wall faces are the centerline offset by
    /// ±width/2 along the segment normal (-dy, dx)/len. Interior vertices use a mitered
    /// join (intersection of the adjacent offset edges) so the double line stays continuous.
    /// Corners between SEPARATE walls are left raw — junction clean-up is Stage 3.
    /// </summary>
    public static class WallBuilder
    {
        public const string CenterlineLayer = "CENTERLINE";
        public const string HatchLayer = "A-HATCH";

        /// <summary>
        /// Offset a centerline path sideways by <paramref name="dist"/> with mitered interior
        /// joins, returning one offset point per input vertex. Spike-prone sharp miters are
        /// clamped to <paramref name="miterLimit"/> from the original vertex.
        /// </summary>
        public static Point3d[] OffsetPath(IList<Point3d> pts, double dist, double miterLimit)
        {
            int n = pts.Count;
            var res = new Point3d[n];
            if (n == 0)
                return res;
            if (n == 1)
            {
                res[0] = pts[0];
                return res;
            }

            res[0] = GeometryUtils.OffsetSegment(pts[0], pts[1], dist).Start;
            res[n - 1] = GeometryUtils.OffsetSegment(pts[n - 2], pts[n - 1], dist).End;

            for (int i = 1; i < n - 1; i++)
            {
                Point3d m = GeometryUtils.MiterPoint(pts[i - 1], pts[i], pts[i + 1], dist);
                Vector3d off = m - pts[i];
                if (off.Length > miterLimit)
                    m = pts[i] + off.GetNormal() * miterLimit;
                res[i] = m;
            }
            return res;
        }

        /// <summary>
        /// Build the closed outline of the wall: left face forward, right face back. This
        /// single closed loop is the visible double line (two long faces + end caps).
        /// </summary>
        public static List<Point3d> BuildOutline(IList<Point3d> center, double width)
        {
            double h = width / 2.0;
            double miterLimit = Math.Max(width * 5.0, h + 1.0);

            Point3d[] left = OffsetPath(center, h, miterLimit);
            Point3d[] right = OffsetPath(center, -h, miterLimit);

            var outline = new List<Point3d>(left.Length + right.Length);
            outline.AddRange(left);
            for (int i = right.Length - 1; i >= 0; i--)
                outline.Add(right[i]);
            return outline;
        }

        /// <summary>
        /// Draw a wall and persist its data. Returns the new wall id. Must run inside a
        /// transaction. The outline carries the full XData; centerline/hatch carry a back-ref.
        /// </summary>
        public static Guid DrawWall(Transaction tr, Database db, IList<Point3d> center,
                                    double width, string role, bool drawAxis, bool fill)
        {
            WallData.EnsureRegApp(tr, db);
            LayerStandards.EnsureLayer(tr, db, role);

            Guid id = Guid.NewGuid();
            var data = new WallData
            {
                Id = id,
                Width = width,
                Role = role,
                HasAxis = drawAxis,
                HasFill = fill,
                Centerline = new List<Point3d>(center),
            };

            // Authoritative, geometry-independent record (survives later healing).
            WallStore.Save(tr, db, data);

            // 1) Outline (the double line) — canonical entity with the full record.
            List<Point3d> outline = BuildOutline(center, width);
            Polyline pl = GeometryUtils.PolylineFromPoints(outline, closed: true);
            pl.SetDatabaseDefaults();
            pl.Layer = role;
            Txn.AppendToModelSpace(tr, db, pl);
            pl.XData = data.ToFullXData();

            // 2) Optional centerline on the CENTERLINE layer — back-reference only.
            if (drawAxis)
            {
                LayerStandards.EnsureLayer(tr, db, CenterlineLayer);
                Polyline axis = GeometryUtils.PolylineFromPoints(center, closed: false);
                axis.SetDatabaseDefaults();
                axis.Layer = CenterlineLayer;
                axis.LinetypeScale = Math.Max(1.0, width * 2.0);
                Txn.AppendToModelSpace(tr, db, axis);
                axis.XData = WallData.RefXData(id);
            }

            // 3) Optional simple solid fill (poché). Heavy/patterned hatch is deferred to
            //    Stage 7; this is a best-effort solid so failures never abort wall creation.
            if (fill)
            {
                try
                {
                    LayerStandards.EnsureLayer(tr, db, HatchLayer);
                    var hatch = new Hatch();
                    hatch.SetDatabaseDefaults();
                    hatch.Layer = HatchLayer;
                    Txn.AppendToModelSpace(tr, db, hatch);

                    hatch.SetHatchPattern(HatchPatternType.PreDefined, "SOLID");
                    var verts = new Point2dCollection();
                    var bulges = new DoubleCollection();
                    foreach (Point3d p in outline)
                    {
                        verts.Add(new Point2d(p.X, p.Y));
                        bulges.Add(0.0);
                    }
                    hatch.AppendLoop(HatchLoopTypes.Polyline, verts, bulges);
                    hatch.EvaluateHatch(true);
                    hatch.XData = WallData.RefXData(id);
                }
                catch
                {
                    // Best-effort: self-intersecting boundary etc. — leave the wall un-filled.
                }
            }

            return id;
        }
    }
}
