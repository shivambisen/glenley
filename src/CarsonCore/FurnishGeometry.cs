using System;
using System.Collections.Generic;

namespace CarsonCore
{
    /// <summary>A 2-D point/vector (mm). The furnishing solver works entirely in Vec2 so its
    /// geometry is pure and testable; the command converts to/from AutoCAD Point3d at the edges.</summary>
    public struct Vec2
    {
        public double X, Y;
        public Vec2(double x, double y) { X = x; Y = y; }

        public static Vec2 operator +(Vec2 a, Vec2 b) => new Vec2(a.X + b.X, a.Y + b.Y);
        public static Vec2 operator -(Vec2 a, Vec2 b) => new Vec2(a.X - b.X, a.Y - b.Y);
        public static Vec2 operator *(Vec2 a, double s) => new Vec2(a.X * s, a.Y * s);

        public double Dot(Vec2 b) => X * b.X + Y * b.Y;
        public double Length => Math.Sqrt(X * X + Y * Y);
        public Vec2 Perp => new Vec2(-Y, X);              // 90° CCW
        public Vec2 Unit { get { double l = Length; return l < 1e-9 ? new Vec2(0, 0) : new Vec2(X / l, Y / l); } }
        public double Angle => Math.Atan2(Y, X);

        public Vec2 Rotate(double a)
        {
            double c = Math.Cos(a), s = Math.Sin(a);
            return new Vec2(X * c - Y * s, X * s + Y * c);
        }
    }

    /// <summary>Pure 2-D polygon geometry for the furnishing solver: area/centroid, containment,
    /// segment intersection, and convex-overlap (SAT) for footprint vs. obstacle/footprint tests.</summary>
    public static class Geo2
    {
        public static double SignedArea(IList<Vec2> p)
        {
            double a = 0;
            for (int i = 0; i < p.Count; i++)
            {
                Vec2 c = p[i], n = p[(i + 1) % p.Count];
                a += c.X * n.Y - n.X * c.Y;
            }
            return a * 0.5;
        }

        /// <summary>Return the polygon as CCW (reverse a CW input).</summary>
        public static List<Vec2> ToCcw(IList<Vec2> p)
        {
            var list = new List<Vec2>(p);
            if (SignedArea(list) < 0)
                list.Reverse();
            return list;
        }

        public static Vec2 Centroid(IList<Vec2> p)
        {
            double a = 0, cx = 0, cy = 0;
            for (int i = 0; i < p.Count; i++)
            {
                Vec2 c = p[i], n = p[(i + 1) % p.Count];
                double cr = c.X * n.Y - n.X * c.Y;
                a += cr; cx += (c.X + n.X) * cr; cy += (c.Y + n.Y) * cr;
            }
            if (Math.Abs(a) < 1e-6)
            {
                double sx = 0, sy = 0;
                foreach (Vec2 q in p) { sx += q.X; sy += q.Y; }
                return new Vec2(sx / p.Count, sy / p.Count);
            }
            a *= 0.5;
            return new Vec2(cx / (6 * a), cy / (6 * a));
        }

        public static void Bounds(IList<Vec2> p, out Vec2 min, out Vec2 max)
        {
            double a = double.MaxValue, b = double.MaxValue, c = double.MinValue, d = double.MinValue;
            foreach (Vec2 q in p)
            {
                a = Math.Min(a, q.X); b = Math.Min(b, q.Y);
                c = Math.Max(c, q.X); d = Math.Max(d, q.Y);
            }
            min = new Vec2(a, b); max = new Vec2(c, d);
        }

        public static bool PointInPoly(IList<Vec2> p, Vec2 q)
        {
            bool inside = false;
            for (int i = 0, j = p.Count - 1; i < p.Count; j = i++)
            {
                bool cross = (p[i].Y > q.Y) != (p[j].Y > q.Y);
                if (cross && q.X < (p[j].X - p[i].X) * (q.Y - p[i].Y) / (p[j].Y - p[i].Y) + p[i].X)
                    inside = !inside;
            }
            return inside;
        }

        /// <summary>Point inside the polygon, or on its boundary within <paramref name="eps"/> (so a
        /// rect placed flush against a wall counts as contained).</summary>
        public static bool PointInOrOn(IList<Vec2> p, Vec2 q, double eps)
            => PointInPoly(p, q) || DistanceToEdges(p, q) <= eps;

        public static double DistanceToEdges(IList<Vec2> p, Vec2 q)
        {
            double best = double.MaxValue;
            for (int i = 0; i < p.Count; i++)
                best = Math.Min(best, PointToSegment(p[i], p[(i + 1) % p.Count], q));
            return best;
        }

        public static double PointToSegment(Vec2 a, Vec2 b, Vec2 q) => SegDist(a, b, q);

        /// <summary>Intersection of segments p0p1 and q0q1 (proper or endpoint); false if parallel/disjoint.</summary>
        public static bool SegIntersectPoint(Vec2 p0, Vec2 p1, Vec2 q0, Vec2 q1, out Vec2 ip)
        {
            ip = default(Vec2);
            Vec2 r = p1 - p0, s = q1 - q0;
            double rxs = r.X * s.Y - r.Y * s.X;
            if (Math.Abs(rxs) < 1e-9)
                return false;
            Vec2 qp = q0 - p0;
            double t = (qp.X * s.Y - qp.Y * s.X) / rxs;
            double u = (qp.X * r.Y - qp.Y * r.X) / rxs;
            if (t < -1e-9 || t > 1 + 1e-9 || u < -1e-9 || u > 1 + 1e-9)
                return false;
            ip = p0 + r * t;
            return true;
        }

        private static double SegDist(Vec2 a, Vec2 b, Vec2 q)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, len2 = dx * dx + dy * dy;
            double t = len2 < 1e-9 ? 0 : ((q.X - a.X) * dx + (q.Y - a.Y) * dy) / len2;
            t = Math.Max(0, Math.Min(1, t));
            double px = a.X + t * dx, py = a.Y + t * dy;
            return Math.Sqrt((q.X - px) * (q.X - px) + (q.Y - py) * (q.Y - py));
        }

        /// <summary>PROPER segment crossing (interiors intersect). Touching at an endpoint or lying
        /// collinear is NOT a crossing — so a rect placed flush against a wall edge isn't flagged.</summary>
        public static bool SegSegIntersect(Vec2 a, Vec2 b, Vec2 c, Vec2 d)
        {
            double d1 = Cross(c, d, a), d2 = Cross(c, d, b), d3 = Cross(a, b, c), d4 = Cross(a, b, d);
            return d1 * d2 < 0 && d3 * d4 < 0;
        }

        private static double Cross(Vec2 a, Vec2 b, Vec2 p)
            => (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);

        /// <summary>Oriented rectangle corners (CCW): centre, half extents, rotation.</summary>
        public static Vec2[] Rect(Vec2 center, double halfW, double halfD, double rot)
        {
            Vec2 ux = new Vec2(Math.Cos(rot), Math.Sin(rot));
            Vec2 uy = ux.Perp;
            return new[]
            {
                center - ux * halfW - uy * halfD,
                center + ux * halfW - uy * halfD,
                center + ux * halfW + uy * halfD,
                center - ux * halfW + uy * halfD,
            };
        }

        /// <summary>True if a rect is fully inside a (possibly concave) polygon: every corner inside
        /// and no rect edge crossing a polygon edge.</summary>
        public static bool RectInside(Vec2[] rect, IList<Vec2> poly)
        {
            foreach (Vec2 c in rect)
                if (!PointInOrOn(poly, c, 1.0)) // tolerate flush-against-wall corners
                    return false;
            for (int i = 0; i < rect.Length; i++)
            {
                Vec2 a = rect[i], b = rect[(i + 1) % rect.Length];
                for (int j = 0; j < poly.Count; j++)
                    if (SegSegIntersect(a, b, poly[j], poly[(j + 1) % poly.Count]))
                        return false;
            }
            return true;
        }

        /// <summary>Separating-axis overlap test for two convex polygons (true = they overlap).</summary>
        public static bool ConvexOverlap(IList<Vec2> a, IList<Vec2> b)
        {
            return !HasSeparatingAxis(a, b) && !HasSeparatingAxis(b, a);
        }

        private static bool HasSeparatingAxis(IList<Vec2> a, IList<Vec2> b)
        {
            for (int i = 0; i < a.Count; i++)
            {
                Vec2 edge = a[(i + 1) % a.Count] - a[i];
                Vec2 axis = edge.Perp;
                if (axis.Length < 1e-9) continue;
                Project(a, axis, out double aMin, out double aMax);
                Project(b, axis, out double bMin, out double bMax);
                if (aMax < bMin - 1e-6 || bMax < aMin - 1e-6)
                    return true; // a gap on this axis -> separated
            }
            return false;
        }

        private static void Project(IList<Vec2> poly, Vec2 axis, out double min, out double max)
        {
            min = double.MaxValue; max = double.MinValue;
            foreach (Vec2 p in poly)
            {
                double d = p.Dot(axis);
                min = Math.Min(min, d); max = Math.Max(max, d);
            }
        }
    }
}
