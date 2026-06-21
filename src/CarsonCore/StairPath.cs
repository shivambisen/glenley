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

        /// <summary>Structural waist (perpendicular slab thickness under the steps).</summary>
        private static double Waist(double riser) => Math.Max(riser * 1.3, 180.0);

        /// <summary>
        /// Split the total risers across the flights of a corner path, proportional to each flight's
        /// (centerline-segment) length. One flight per segment; a landing sits between consecutive
        /// flights. A straight stair (2-point path) → a single flight (no landing).
        /// </summary>
        public static List<int> FlightRisers(IList<Point3d> centerline, int totalRisers)
        {
            var flights = new List<int>();
            if (centerline == null || centerline.Count < 3)
            {
                flights.Add(Math.Max(1, totalRisers)); // single flight
                return flights;
            }
            int segCount = centerline.Count - 1;
            var len = new double[segCount];
            double sum = 0;
            for (int i = 0; i < segCount; i++) { len[i] = centerline[i].DistanceTo(centerline[i + 1]); sum += len[i]; }
            if (sum < 1e-6)
            {
                flights.Add(Math.Max(1, totalRisers));
                return flights;
            }
            int assigned = 0;
            for (int i = 0; i < segCount; i++)
            {
                int r = (int)Math.Round(totalRisers * len[i] / sum);
                r = Math.Max(1, r);
                flights.Add(r);
                assigned += r;
            }
            // reconcile rounding to the exact total (adjust the longest flight)
            int diff = totalRisers - assigned;
            if (diff != 0)
            {
                int longest = 0;
                for (int i = 1; i < flights.Count; i++) if (len[i] > len[longest]) longest = i;
                flights[longest] = Math.Max(1, flights[longest] + diff);
            }
            return flights;
        }

        /// <summary>The throat (slab-top pitch line) of a DEVELOPED multi-flight run: sloped under
        /// each flight, FLAT under each landing.</summary>
        private static List<Point3d> ThroatDeveloped(Point3d o, double riser, double going,
                                                     IList<int> flightRisers, double landingLen)
        {
            var pts = new List<Point3d> { o };
            double x = 0, y = 0;
            for (int f = 0; f < flightRisers.Count; f++)
            {
                int k = flightRisers[f];
                x += (k - 1) * going; y += k * riser;
                pts.Add(new Point3d(o.X + x, o.Y + y, 0)); // top of flight f
                if (f < flightRisers.Count - 1)
                {
                    x += landingLen;
                    pts.Add(new Point3d(o.X + x, o.Y + y, 0)); // landing flat
                }
            }
            return pts;
        }

        /// <summary>The developed run's total horizontal length.</summary>
        public static double DevelopedRun(double going, IList<int> flightRisers, double landingLen)
        {
            double x = 0;
            for (int f = 0; f < flightRisers.Count; f++)
            {
                x += (flightRisers[f] - 1) * going;
                if (f < flightRisers.Count - 1) x += landingLen;
            }
            return x;
        }

        /// <summary>
        /// Detailed DEVELOPED (unrolled) concrete-stair section: every flight laid out in a line with
        /// a FLAT LANDING between flights — stepped profile (double-line treads) on top, a parallel
        /// soffit (waist) below, floor slabs, handrail + balusters. +X run, +Y up from origin.
        /// </summary>
        public static List<StairSeg> Section(Point3d origin, double riser, double going,
                                             IList<int> flightRisers, double landingLen)
        {
            var segs = new List<StairSeg>();
            var nosings = new List<Point3d>();
            int totalRisers = 0;
            foreach (int k in flightRisers) totalRisers += k;

            double x = 0;
            double td = Math.Max(40.0, riser * 0.25);
            Point3d prev = origin;
            int idx = 0;
            for (int f = 0; f < flightRisers.Count; f++)
            {
                int k = flightRisers[f];
                for (int r = 1; r <= k; r++)
                {
                    idx++;
                    var riserTop = new Point3d(origin.X + x, origin.Y + idx * riser, 0);
                    segs.Add(new StairSeg(prev, riserTop)); // riser
                    prev = riserTop;
                    nosings.Add(riserTop);

                    bool finalTop = f == flightRisers.Count - 1 && r == k;
                    if (finalTop) continue;
                    double step = (r == k) ? landingLen : going; // landing after a flight's last riser
                    x += step;
                    var treadEnd = new Point3d(origin.X + x, origin.Y + idx * riser, 0);
                    segs.Add(new StairSeg(prev, treadEnd)); // tread top
                    segs.Add(new StairSeg(new Point3d(prev.X, prev.Y - td, 0),
                                          new Point3d(treadEnd.X, treadEnd.Y - td, 0))); // underside
                    segs.Add(new StairSeg(treadEnd, new Point3d(treadEnd.X, treadEnd.Y - td, 0))); // nosing
                    prev = treadEnd;
                }
            }

            double run = x, totalRise = totalRisers * riser;
            var topNos = new Point3d(origin.X + run, origin.Y + totalRise, 0);

            List<Point3d> throat = ThroatDeveloped(origin, riser, going, flightRisers, landingLen);
            Point3d[] soffit = WallBuilder.VertexOffsets(throat, -Waist(riser));
            for (int i = 0; i < soffit.Length - 1; i++)
                segs.Add(new StairSeg(soffit[i], soffit[i + 1]));
            segs.Add(new StairSeg(origin, soffit[0]));
            segs.Add(new StairSeg(topNos, soffit[soffit.Length - 1]));

            // Floor slabs at bottom + top.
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

            // Handrail + balusters.
            Point3d railPrev = Point3d.Origin;
            bool first = true;
            foreach (Point3d nos in nosings)
            {
                var top = new Point3d(nos.X, nos.Y + HandrailHeight, 0);
                segs.Add(new StairSeg(nos, top));
                if (!first) segs.Add(new StairSeg(railPrev, top));
                railPrev = top;
                first = false;
            }
            return segs;
        }

        /// <summary>Closed concrete-slab boundary of the developed section (top profile forward,
        /// soffit back) for the poché hatch.</summary>
        public static List<Point3d> SectionFill(Point3d origin, double riser, double going,
                                                IList<int> flightRisers, double landingLen)
        {
            var pts = new List<Point3d> { origin };
            double x = 0;
            int idx = 0;
            for (int f = 0; f < flightRisers.Count; f++)
            {
                int k = flightRisers[f];
                for (int r = 1; r <= k; r++)
                {
                    idx++;
                    pts.Add(new Point3d(origin.X + x, origin.Y + idx * riser, 0)); // riser top
                    bool finalTop = f == flightRisers.Count - 1 && r == k;
                    if (finalTop) continue;
                    x += (r == k) ? landingLen : going;
                    pts.Add(new Point3d(origin.X + x, origin.Y + idx * riser, 0)); // tread / landing end
                }
            }
            List<Point3d> throat = ThroatDeveloped(origin, riser, going, flightRisers, landingLen);
            Point3d[] soffit = WallBuilder.VertexOffsets(throat, -Waist(riser));
            for (int i = soffit.Length - 1; i >= 0; i--)
                pts.Add(soffit[i]);
            return pts;
        }

        /// <summary>
        /// CUT section along a user-drawn cut line: only the flights the cut line actually passes
        /// through are sectioned, each drawn as a stepped profile at its REAL height (stacked by the
        /// risers below it) and at its true position projected onto the cut. Flights the line misses
        /// are not drawn. A cut down a dog-leg's well shows both flights at their two heights.
        /// Section coords from <paramref name="origin"/>: X = distance along the cut, Y = height.
        /// </summary>
        public static List<StairSeg> CutSection(Point3d origin, Point3d cutA, Point3d cutB,
            IList<Point3d> centerline, IList<int> flightRisers, double riser, double going, double width)
        {
            var segs = new List<StairSeg>();
            if (centerline == null || centerline.Count < 2)
                return segs;
            Vec2 a = V(cutA), b = V(cutB), u = (b - a).Unit;
            if (u.Length < 1e-9)
                return segs;
            double Along(Vec2 p) => (p - a).Dot(u);

            int flights = Math.Min(flightRisers.Count, centerline.Count - 1);
            int before = 0; // risers in flights below this one
            for (int f = 0; f < flights; f++)
            {
                int k = flightRisers[f];
                Vec2 sA = V(centerline[f]), sB = V(centerline[f + 1]);
                Vec2 dir = (sB - sA).Unit, perp = dir.Perp;
                var rect = new List<Vec2>
                {
                    sA + perp * (width / 2), sB + perp * (width / 2),
                    sB - perp * (width / 2), sA - perp * (width / 2),
                };
                if (CutCrosses(a, b, rect))
                {
                    double z = before * riser;
                    double prevAlong = Along(sA);
                    Point3d prev = new Point3d(origin.X + prevAlong, origin.Y + z, 0);
                    Point3d basePt = prev;
                    for (int j = 1; j <= k; j++)
                    {
                        z += riser;
                        var riserTop = new Point3d(origin.X + prevAlong, origin.Y + z, 0);
                        segs.Add(new StairSeg(prev, riserTop));
                        double along = Along(sA + dir * (j * going));
                        var treadEnd = new Point3d(origin.X + along, origin.Y + z, 0);
                        segs.Add(new StairSeg(riserTop, treadEnd));
                        prev = treadEnd;
                        prevAlong = along;
                    }
                    segs.Add(new StairSeg(basePt, prev)); // soffit diagonal of this flight
                }
                before += k;
            }
            return segs;
        }

        private static bool CutCrosses(Vec2 a, Vec2 b, List<Vec2> rect)
        {
            if (Geo2.PointInPoly(rect, a) || Geo2.PointInPoly(rect, b))
                return true;
            for (int i = 0; i < rect.Count; i++)
                if (Geo2.SegIntersectPoint(a, b, rect[i], rect[(i + 1) % rect.Count], out _))
                    return true;
            return false;
        }

        private static Vec2 V(Point3d p) => new Vec2(p.X, p.Y);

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
