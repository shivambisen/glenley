using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Wall geometry primitive. A wall is defined by an editable centerline polyline (the
    /// "master") plus a width and role; the visible double-line faces are derived from it by
    /// <see cref="WallHealer"/> and regenerated whenever the master changes.
    ///
    /// Offset math mirrors the reference: faces are the centerline offset by ±width/2 along the
    /// segment normal (-dy, dx)/len, with mitered interior joins so the double line is continuous.
    /// </summary>
    public static class WallBuilder
    {
        public const string HatchLayer = "A-HATCH";

        /// <summary>
        /// Offset a centerline path sideways by <paramref name="dist"/> with mitered interior
        /// joins, returning one offset point per input vertex. Sharp miters are clamped to
        /// <paramref name="miterLimit"/> from the original vertex to avoid spikes.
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
        /// Build the closed poché outline of one wall: left face forward, right face back.
        /// This loop, turned into a region and unioned with its neighbours, becomes the clean
        /// double line.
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
        /// Offset point at every centerline vertex for the signed distance, mitered at shared
        /// vertices. Handles closed centerlines (first≈last) by mitering the wrap vertex too,
        /// and clamps sharp miters to avoid spikes.
        /// </summary>
        public static Point3d[] VertexOffsets(IList<Point3d> c, double dist)
        {
            int n = c.Count;
            var res = new Point3d[n];
            if (n == 0)
                return res;
            if (n == 1)
            {
                res[0] = c[0];
                return res;
            }

            bool closed = n >= 4 && c[0].DistanceTo(c[n - 1]) < 1e-6;
            double limit = Math.Max(Math.Abs(dist) * 10.0, Math.Abs(dist) + 1.0);

            for (int i = 0; i < n; i++)
            {
                bool hasPrev = i > 0 || closed;
                bool hasNext = i < n - 1 || closed;
                Point3d prev = i > 0 ? c[i - 1] : (closed ? c[n - 2] : c[i]);
                Point3d next = i < n - 1 ? c[i + 1] : (closed ? c[1] : c[i]);

                if (hasPrev && hasNext)
                {
                    Point3d m = GeometryUtils.MiterPoint(prev, c[i], next, dist);
                    Vector3d off = m - c[i];
                    if (off.Length > limit)
                        m = c[i] + off.GetNormal() * limit;
                    res[i] = m;
                }
                else if (hasNext)
                {
                    res[i] = GeometryUtils.OffsetSegment(c[i], next, dist).Start;
                }
                else
                {
                    res[i] = GeometryUtils.OffsetSegment(prev, c[i], dist).End;
                }
            }
            return res;
        }

        /// <summary>
        /// Per-segment poché quads for a wall: each is a simple 4-point quad (left edge / right
        /// edge) with mitered ends. Unioning these is robust for open chains, closed loops,
        /// T/cross junctions and overlaps — unlike a single self-intersecting outline.
        /// </summary>
        public static List<Point3d[]> SegmentQuads(IList<Point3d> center, double width)
        {
            double h = width / 2.0;
            var quads = new List<Point3d[]>();
            int n = center.Count;
            if (n < 2)
                return quads;

            Point3d[] left = VertexOffsets(center, h);
            Point3d[] right = VertexOffsets(center, -h);
            for (int i = 0; i < n - 1; i++)
            {
                if (center[i].DistanceTo(center[i + 1]) < 1e-6)
                    continue; // skip zero-length segment
                quads.Add(new[] { left[i], left[i + 1], right[i + 1], right[i] });
            }
            return quads;
        }

        /// <summary>
        /// Create the editable master centerline for a wall and return its id. Faces are NOT
        /// drawn here — the caller runs <see cref="WallHealer.Heal"/> to (re)generate them.
        /// </summary>
        public static Guid CreateAxis(Transaction tr, Database db, IList<Point3d> center,
                                      double width, string role, bool fill)
        {
            WallXData.EnsureRegApp(tr, db);
            LayerStandards.EnsureLayer(tr, db, WallXData.AxisLayer);

            Guid id = Guid.NewGuid();
            Polyline pl = GeometryUtils.PolylineFromPoints(center, closed: false);
            pl.SetDatabaseDefaults();
            pl.Layer = WallXData.AxisLayer;
            pl.LinetypeScale = Math.Max(1.0, width * 2.0);
            Txn.AppendToModelSpace(tr, db, pl);
            pl.XData = WallXData.AxisXData(id, role, width, fill);
            return id;
        }
    }
}
