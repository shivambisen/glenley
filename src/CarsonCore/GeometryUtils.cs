using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// 2D (XY-plane) geometry helpers used to build walls, openings and joins.
    /// All operations ignore Z.
    /// </summary>
    public static class GeometryUtils
    {
        /// <summary>Distance tolerance for parallel / coincidence tests.</summary>
        public const double Tolerance = 1e-9;

        /// <summary>Rotate a direction 90° counter-clockwise in the XY plane (left normal).</summary>
        public static Vector3d PerpLeft(Vector3d dir) => new Vector3d(-dir.Y, dir.X, 0.0);

        /// <summary>
        /// Offset segment a→b sideways by <paramref name="dist"/>. Positive distance offsets
        /// to the left of the travel direction; negative to the right. A degenerate
        /// (zero-length) segment is returned unchanged.
        /// </summary>
        public static (Point3d Start, Point3d End) OffsetSegment(Point3d a, Point3d b, double dist)
        {
            Vector3d dir = b - a;
            if (dir.Length < Tolerance)
                return (a, b);

            Vector3d n = PerpLeft(dir.GetNormal()) * dist;
            return (a + n, b + n);
        }

        /// <summary>
        /// Intersection of two infinite lines (a1→a2) and (b1→b2) in the XY plane.
        /// Returns null when the lines are parallel (or coincident).
        /// </summary>
        public static Point3d? LineLineIntersection(Point3d a1, Point3d a2, Point3d b1, Point3d b2)
        {
            double x1 = a1.X, y1 = a1.Y, x2 = a2.X, y2 = a2.Y;
            double x3 = b1.X, y3 = b1.Y, x4 = b2.X, y4 = b2.Y;

            double denom = (x1 - x2) * (y3 - y4) - (y1 - y2) * (x3 - x4);
            if (Math.Abs(denom) < Tolerance)
                return null;

            double pre = x1 * y2 - y1 * x2;
            double post = x3 * y4 - y3 * x4;
            double px = (pre * (x3 - x4) - (x1 - x2) * post) / denom;
            double py = (pre * (y3 - y4) - (y1 - y2) * post) / denom;
            return new Point3d(px, py, 0.0);
        }

        /// <summary>
        /// Intersection of two finite segments. Returns true and sets <paramref name="pt"/>
        /// only when the crossing point lies on both segments.
        /// </summary>
        public static bool SegmentIntersection(Point3d a1, Point3d a2, Point3d b1, Point3d b2, out Point3d pt)
        {
            pt = Point3d.Origin;
            Point3d? ip = LineLineIntersection(a1, a2, b1, b2);
            if (ip == null)
                return false;

            Point3d p = ip.Value;
            if (OnSegment(a1, a2, p) && OnSegment(b1, b2, p))
            {
                pt = p;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Miter (corner) point for two centerline runs a→b→c offset by the same distance.
        /// This is the intersection of the two offset edges and is the join point used when
        /// drawing a continuous wall face around a corner. Falls back to the simple offset of
        /// b when the runs are collinear.
        /// </summary>
        public static Point3d MiterPoint(Point3d a, Point3d b, Point3d c, double dist)
        {
            (Point3d Start, Point3d End) seg1 = OffsetSegment(a, b, dist);
            (Point3d Start, Point3d End) seg2 = OffsetSegment(b, c, dist);

            Point3d? ip = LineLineIntersection(seg1.Start, seg1.End, seg2.Start, seg2.End);
            return ip ?? seg1.End;
        }

        /// <summary>Build a lightweight Polyline from XY points. Caller owns the result.</summary>
        public static Polyline PolylineFromPoints(IEnumerable<Point2d> pts, bool closed = false)
        {
            var pl = new Polyline();
            int i = 0;
            foreach (Point2d p in pts)
                pl.AddVertexAt(i++, p, 0.0, 0.0, 0.0);
            pl.Closed = closed;
            return pl;
        }

        /// <summary>Build a lightweight Polyline from points, projecting onto the XY plane.</summary>
        public static Polyline PolylineFromPoints(IEnumerable<Point3d> pts, bool closed = false)
        {
            var pl = new Polyline();
            int i = 0;
            foreach (Point3d p in pts)
                pl.AddVertexAt(i++, new Point2d(p.X, p.Y), 0.0, 0.0, 0.0);
            pl.Closed = closed;
            return pl;
        }

        /// <summary>True if p lies on segment s→e within tolerance.</summary>
        private static bool OnSegment(Point3d s, Point3d e, Point3d p)
        {
            Vector3d d = e - s;
            double len2 = d.DotProduct(d);
            if (len2 < Tolerance)
                return p.DistanceTo(s) < Tolerance;

            double t = (p - s).DotProduct(d) / len2;
            if (t < -Tolerance || t > 1.0 + Tolerance)
                return false;

            Point3d proj = s + d * t;
            return proj.DistanceTo(p) < 1e-6;
        }
    }
}
