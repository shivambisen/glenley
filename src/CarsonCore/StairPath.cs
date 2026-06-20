using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>One drawn line of a stair (Rail = handrail line on an open side).</summary>
    public struct StairSeg
    {
        public Point3d A;
        public Point3d B;
        public bool Rail;
        public StairSeg(Point3d a, Point3d b, bool rail = false) { A = a; B = b; Rail = rail; }
    }

    /// <summary>Railing placement. Auto is resolved to one of the others by the caller (wall-aware).</summary>
    public enum RailMode { None = 0, Left = 1, Right = 2, Both = 3, Auto = 4 }

    /// <summary>
    /// Corner-based stair geometry. The user clicks CORNERS (one edge of the footprint); the
    /// centerline is that corner path offset inward by half the width. Treads fill the flights;
    /// a landing is reserved at each interior corner (no treads bleed across it). Railings are
    /// drawn as DOUBLE lines on the chosen open side(s) and follow the landing perimeter.
    /// </summary>
    public static class StairPath
    {
        /// <summary>Centerline from the clicked corner path (offset inward by half width).</summary>
        public static List<Point3d> Centerline(IList<Point3d> corners, double width, int side)
        {
            var c = new List<Point3d>();
            if (corners == null || corners.Count < 2)
                return c;
            Point3d[] off = WallBuilder.VertexOffsets(corners, side * width / 2.0);
            c.AddRange(off);
            return c;
        }

        /// <summary>Tread centre points + travel directions along a centerline, skipping landings.</summary>
        public static List<(Point3d C, Vector3d Dir)> TreadPositions(IList<Point3d> centerline,
                                                                     double going, double width, int maxTreads)
        {
            var list = new List<(Point3d, Vector3d)>();
            if (centerline == null || centerline.Count < 2 || going <= 0)
                return list;

            double landingHalf = width / 2.0;
            double[] vertexDist = CumulativeVertexDist(centerline);
            double total = vertexDist[vertexDist.Length - 1];

            for (int i = 1; i <= 10000 && list.Count < maxTreads; i++)
            {
                double d = i * going;
                if (d > total + 1e-6)
                    break;
                if (InLanding(d, vertexDist, landingHalf))
                    continue;
                if (WallBuilder.PointAtDist(centerline, d, out Point3d c, out Vector3d dir))
                    list.Add((c, dir));
            }
            return list;
        }

        public static List<StairSeg> Plan(IList<Point3d> centerline, double going, double width,
                                          int totalTreads, RailMode rail, out int placed)
        {
            placed = 0;
            var segs = new List<StairSeg>();
            if (centerline == null || centerline.Count < 2 || going <= 0 || width <= 0)
                return segs;

            double half = width / 2.0;
            int n = centerline.Count;
            Point3d[] left = WallBuilder.VertexOffsets(centerline, half);
            Point3d[] right = WallBuilder.VertexOffsets(centerline, -half);

            // Stringers (both edges) + end caps.
            for (int i = 0; i < n - 1; i++)
            {
                segs.Add(new StairSeg(left[i], left[i + 1]));
                segs.Add(new StairSeg(right[i], right[i + 1]));
            }
            segs.Add(new StairSeg(left[0], right[0]));
            segs.Add(new StairSeg(left[n - 1], right[n - 1]));

            // Treads (skip landings) — each crosses the full width.
            List<(Point3d C, Vector3d Dir)> treads = TreadPositions(centerline, going, width, totalTreads);
            foreach ((Point3d c, Vector3d dir) in treads)
            {
                var perp = new Vector3d(-dir.Y, dir.X, 0);
                segs.Add(new StairSeg(c + perp * half, c - perp * half));
            }
            placed = treads.Count;

            // Per-flight direction arrows.
            AddArrows(segs, centerline, going, width);

            // Double-line railings on the chosen side(s).
            double r1 = half - Math.Min(50.0, half * 0.15);
            double r2 = half - Math.Min(110.0, half * 0.30);
            if (rail == RailMode.Left || rail == RailMode.Both)
            {
                AddRail(segs, WallBuilder.VertexOffsets(centerline, r1), n);
                AddRail(segs, WallBuilder.VertexOffsets(centerline, r2), n);
            }
            if (rail == RailMode.Right || rail == RailMode.Both)
            {
                AddRail(segs, WallBuilder.VertexOffsets(centerline, -r1), n);
                AddRail(segs, WallBuilder.VertexOffsets(centerline, -r2), n);
            }
            return segs;
        }

        public const double HandrailHeight = 900.0;

        /// <summary>
        /// Detailed riser/tread section (world frame at origin, +X run, +Y up): stepped profile,
        /// stringer soffit, floor slabs top + bottom, and a handrail with balusters at each nosing.
        /// </summary>
        public static List<StairSeg> Section(Point3d origin, int risers, double riser, double going,
                                             int landingAfter, double landingLen)
        {
            var segs = new List<StairSeg>();
            var nosings = new List<Point3d>();

            double x = 0;
            Point3d prev = origin;
            for (int i = 1; i <= risers; i++)
            {
                var riserTop = new Point3d(origin.X + x, origin.Y + i * riser, 0);
                segs.Add(new StairSeg(prev, riserTop)); // riser
                prev = riserTop;
                nosings.Add(riserTop);                  // tread nosing (front edge)
                if (i < risers)
                {
                    double step = (landingAfter > 0 && i == landingAfter) ? landingLen : going;
                    x += step;
                    var treadEnd = new Point3d(origin.X + x, origin.Y + i * riser, 0);
                    segs.Add(new StairSeg(prev, treadEnd)); // tread
                    prev = treadEnd;
                }
            }

            double run = x, totalRise = risers * riser;
            var topNos = new Point3d(origin.X + run, origin.Y + totalRise, 0);
            segs.Add(new StairSeg(origin, new Point3d(origin.X + run, origin.Y, 0)));  // ground reference
            segs.Add(new StairSeg(origin, topNos));                                    // stringer soffit

            // Floor slabs (a stub of floor at bottom and top, with slab thickness).
            double slabT = Math.Max(riser * 1.5, 150.0);
            double fl = Math.Max(going, 400.0);
            segs.Add(new StairSeg(new Point3d(origin.X - fl, origin.Y, 0), origin));
            segs.Add(new StairSeg(new Point3d(origin.X - fl, origin.Y - slabT, 0), new Point3d(origin.X, origin.Y - slabT, 0)));
            segs.Add(new StairSeg(new Point3d(origin.X - fl, origin.Y, 0), new Point3d(origin.X - fl, origin.Y - slabT, 0)));
            segs.Add(new StairSeg(topNos, new Point3d(origin.X + run + fl, origin.Y + totalRise, 0)));
            segs.Add(new StairSeg(new Point3d(origin.X + run, origin.Y + totalRise - slabT, 0),
                                  new Point3d(origin.X + run + fl, origin.Y + totalRise - slabT, 0)));
            segs.Add(new StairSeg(new Point3d(origin.X + run + fl, origin.Y + totalRise, 0),
                                  new Point3d(origin.X + run + fl, origin.Y + totalRise - slabT, 0)));

            // Handrail + balusters (rail offset HandrailHeight above each nosing).
            Point3d railPrev = Point3d.Origin;
            bool first = true;
            foreach (Point3d nos in nosings)
            {
                var top = new Point3d(nos.X, nos.Y + HandrailHeight, 0);
                segs.Add(new StairSeg(nos, top));                      // baluster
                if (!first) segs.Add(new StairSeg(railPrev, top));     // handrail
                railPrev = top;
                first = false;
            }
            return segs;
        }

        /// <summary>Closed boundary of the section's solid material (saw-tooth top + underside diagonal).</summary>
        public static List<Point3d> SectionFill(Point3d origin, int risers, double riser, double going,
                                                int landingAfter, double landingLen)
        {
            var pts = new List<Point3d> { origin };
            double x = 0;
            for (int i = 1; i <= risers; i++)
            {
                pts.Add(new Point3d(origin.X + x, origin.Y + i * riser, 0));
                if (i < risers)
                {
                    double step = (landingAfter > 0 && i == landingAfter) ? landingLen : going;
                    x += step;
                    pts.Add(new Point3d(origin.X + x, origin.Y + i * riser, 0));
                }
            }
            // Closing the loop from the top back to origin runs along the underside diagonal.
            return pts;
        }

        /// <summary>Numbered tread centres along the centerline (for CCSTAIRNUM).</summary>
        public static List<(Point3d Pos, int Num)> TreadCenters(IList<Point3d> centerline, double going,
                                                                double width, int totalTreads)
        {
            var list = new List<(Point3d, int)>();
            int num = 0;
            foreach ((Point3d c, Vector3d _) in TreadPositions(centerline, going, width, totalTreads))
                list.Add((c, ++num));
            return list;
        }

        // ---- internals ----

        private static double[] CumulativeVertexDist(IList<Point3d> c)
        {
            var d = new double[c.Count];
            d[0] = 0;
            for (int i = 1; i < c.Count; i++)
                d[i] = d[i - 1] + c[i - 1].DistanceTo(c[i]);
            return d;
        }

        private static bool InLanding(double dist, double[] vertexDist, double half)
        {
            for (int k = 1; k < vertexDist.Length - 1; k++) // interior vertices only
                if (Math.Abs(dist - vertexDist[k]) < half)
                    return true;
            return false;
        }

        private static void AddArrows(List<StairSeg> segs, IList<Point3d> centerline, double going, double width)
        {
            double landingHalf = width / 2.0;
            for (int i = 0; i < centerline.Count - 1; i++)
            {
                Point3d a = centerline[i], b = centerline[i + 1];
                Vector3d seg = b - a;
                double len = seg.Length;
                if (len < 1e-6) continue;
                Vector3d dir = seg.GetNormal();
                double pad = (i > 0 ? landingHalf : going * 0.5);
                double endPad = (i < centerline.Count - 2 ? landingHalf : going * 0.5);
                Point3d s = a + dir * pad, e = b - dir * endPad;
                if ((e - s).DotProduct(dir) <= going * 0.3) continue;
                segs.Add(new StairSeg(s, e));
                var perp = new Vector3d(-dir.Y, dir.X, 0);
                segs.Add(new StairSeg(e, e - dir * 150 + perp * 80));
                segs.Add(new StairSeg(e, e - dir * 150 - perp * 80));
            }
        }

        private static void AddRail(List<StairSeg> segs, Point3d[] rail, int n)
        {
            for (int i = 0; i < n - 1; i++)
                segs.Add(new StairSeg(rail[i], rail[i + 1], true));
        }
    }
}
