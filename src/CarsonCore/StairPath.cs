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

        /// <summary>One run of a stair section: a FLIGHT (k risers) or a LANDING (flat platform).</summary>
        public sealed class StairRun
        {
            public bool Landing;
            public int Risers;   // flight only (0 for a landing)
            public double Length; // plan length (flight run / landing depth)
        }

        /// <summary>Treads actually placed in each centerline SEGMENT by the plan (same walk as
        /// <see cref="TreadPositions"/>, skipping the landing zones at interior corners) — the
        /// ground truth for how many steps each flight shows.</summary>
        private static int[] SegmentTreadCounts(IList<Point3d> cl, double going, double width)
        {
            int n = Math.Max(0, cl.Count - 1);
            var counts = new int[n];
            if (n < 1 || going <= 0) return counts;
            double[] vd = CumulativeVertexDist(cl);
            double total = vd[vd.Length - 1];
            double landingHalf = width / 2.0;
            for (int i = 1; i * going <= total + 1e-6; i++)
            {
                double d = i * going;
                if (InLanding(d, vd, landingHalf)) continue;
                int seg = 0;
                while (seg < n - 1 && d > vd[seg + 1]) seg++;
                counts[seg]++;
            }
            return counts;
        }

        /// <summary>Classify each centerline SEGMENT as a flight (long) or a landing (short ≈ stair
        /// width), and split the total risers across the FLIGHT segments only, proportional to the
        /// TREADS THE PLAN ACTUALLY PLACES in each flight (so the section's per-flight step count
        /// matches what's drawn). The landing segment never steals risers.</summary>
        private static void ClassifySegments(IList<Point3d> cl, int totalRisers, double going, double width,
                                             out bool[] isFlight, out int[] risers, out double[] len)
        {
            int n = Math.Max(0, cl.Count - 1);
            isFlight = new bool[n];
            risers = new int[n];
            len = new double[n];
            if (n == 0) return;
            for (int i = 0; i < n; i++) len[i] = cl[i].DistanceTo(cl[i + 1]);

            double landThresh = 1.5 * Math.Max(width, 1.0);
            int fc = 0;
            for (int i = 0; i < n; i++) { isFlight[i] = len[i] > landThresh; if (isFlight[i]) fc++; }
            if (fc == 0) // all short: treat the longest as the single flight
            {
                int lng = 0;
                for (int i = 1; i < n; i++) if (len[i] > len[lng]) lng = i;
                isFlight[lng] = true;
            }

            // Match the plan EXACTLY: a flight that draws T tread lines has T+1 risers (T tread
            // surfaces sit between T+1 risers). Then reconcile only any small discrepancy to the
            // solved total so the section still climbs the full height H.
            int[] treads = SegmentTreadCounts(cl, going, width);
            int assigned = 0, biggest = -1;
            for (int i = 0; i < n; i++)
                if (isFlight[i])
                {
                    risers[i] = Math.Max(1, treads[i] + 1);
                    assigned += risers[i];
                    if (biggest < 0 || treads[i] > treads[biggest]) biggest = i;
                }
            if (biggest >= 0 && assigned != totalRisers)
                risers[biggest] = Math.Max(1, risers[biggest] + (totalRisers - assigned));
        }

        /// <summary>
        /// The ordered runs of a stair: flights from the long path segments + a landing between
        /// consecutive flights (whether the path drew the landing as its own short segment OR turned
        /// at a bare vertex — a reserved landing of one stair-width is inserted there).
        /// </summary>
        public static List<StairRun> Runs(IList<Point3d> centerline, int totalRisers, double going, double width)
        {
            var runs = new List<StairRun>();
            if (centerline == null || centerline.Count < 2)
            {
                runs.Add(new StairRun { Risers = Math.Max(1, totalRisers), Length = 0 });
                return runs;
            }
            ClassifySegments(centerline, totalRisers, going, width, out bool[] isFlight, out int[] risers, out double[] len);
            var seg = new List<StairRun>();
            for (int i = 0; i < isFlight.Length; i++)
                seg.Add(isFlight[i]
                    ? new StairRun { Risers = risers[i], Length = len[i] }
                    : new StairRun { Landing = true, Length = len[i] });

            for (int i = 0; i < seg.Count; i++)
            {
                runs.Add(seg[i]);
                if (!seg[i].Landing && i + 1 < seg.Count && !seg[i + 1].Landing)
                    runs.Add(new StairRun { Landing = true, Length = Math.Max(width, 600) }); // reserved landing at a bare turn
            }
            return runs;
        }

        /// <summary>Walk the developed profile: the saw-tooth TOP points (with a per-segment
        /// horizontal flag for double-line treads), the THROAT pitch line, the total run and risers.</summary>
        private static void BuildProfile(Point3d o, double riser, double going, IList<StairRun> runs,
            out List<Point3d> top, out List<bool> horiz, out List<Point3d> throat, out double run, out int totalRisers)
        {
            top = new List<Point3d> { o };
            horiz = new List<bool>();
            throat = new List<Point3d> { o };
            double x = 0;
            int idx = 0;
            for (int ri = 0; ri < runs.Count; ri++)
            {
                StairRun rn = runs[ri];
                if (rn.Landing)
                {
                    x += rn.Length;
                    top.Add(new Point3d(o.X + x, o.Y + idx * riser, 0)); horiz.Add(true);
                }
                else
                {
                    for (int r = 1; r <= rn.Risers; r++)
                    {
                        idx++;
                        top.Add(new Point3d(o.X + x, o.Y + idx * riser, 0)); horiz.Add(false); // riser
                        bool finalOverall = ri == runs.Count - 1 && r == rn.Risers;
                        if (finalOverall) break;
                        bool addTread = r < rn.Risers || (ri + 1 < runs.Count && !runs[ri + 1].Landing);
                        if (addTread)
                        {
                            x += going;
                            top.Add(new Point3d(o.X + x, o.Y + idx * riser, 0)); horiz.Add(true); // tread
                        }
                    }
                }
                throat.Add(new Point3d(o.X + x, o.Y + idx * riser, 0)); // end of run
            }
            run = x;
            totalRisers = idx;
        }

        /// <summary>Total developed run length.</summary>
        public static double DevelopedRun(double riser, double going, IList<StairRun> runs)
        {
            BuildProfile(Point3d.Origin, riser, going, runs, out _, out _, out _, out double run, out _);
            return run;
        }

        /// <summary>
        /// Detailed DEVELOPED (unrolled) concrete-stair section: flights laid out in a line with a
        /// FLAT LANDING between flights — stepped profile (double-line treads) on top, a parallel
        /// soffit (waist) below, floor slabs, handrail + balusters. +X run, +Y up from origin.
        /// </summary>
        public static List<StairSeg> Section(Point3d origin, double riser, double going, IList<StairRun> runs)
        {
            BuildProfile(origin, riser, going, runs, out List<Point3d> top, out List<bool> horiz,
                out List<Point3d> throat, out double run, out int totalRisers);
            var segs = new List<StairSeg>();
            var nosings = new List<Point3d>();
            double td = Math.Max(40.0, riser * 0.25);

            for (int i = 0; i < top.Count - 1; i++)
            {
                segs.Add(new StairSeg(top[i], top[i + 1]));
                if (horiz[i]) // tread / landing -> double-line (underside + nosing)
                {
                    segs.Add(new StairSeg(new Point3d(top[i].X, top[i].Y - td, 0),
                                          new Point3d(top[i + 1].X, top[i + 1].Y - td, 0)));
                    segs.Add(new StairSeg(top[i + 1], new Point3d(top[i + 1].X, top[i + 1].Y - td, 0)));
                }
                else
                {
                    nosings.Add(top[i + 1]); // top of a riser = a nosing (baluster point)
                }
            }

            double totalRise = totalRisers * riser;
            Point3d topNos = top[top.Count - 1];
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
                var hr = new Point3d(nos.X, nos.Y + HandrailHeight, 0);
                segs.Add(new StairSeg(nos, hr));
                if (!first) segs.Add(new StairSeg(railPrev, hr));
                railPrev = hr;
                first = false;
            }
            return segs;
        }

        /// <summary>Closed concrete-slab boundary of the developed section (top profile forward,
        /// soffit back) for the poché hatch.</summary>
        public static List<Point3d> SectionFill(Point3d origin, double riser, double going, IList<StairRun> runs)
        {
            BuildProfile(origin, riser, going, runs, out List<Point3d> top, out _,
                out List<Point3d> throat, out _, out _);
            var pts = new List<Point3d>(top);
            Point3d[] soffit = WallBuilder.VertexOffsets(throat, -Waist(riser));
            for (int i = soffit.Length - 1; i >= 0; i--)
                pts.Add(soffit[i]);
            return pts;
        }

        /// <summary>
        /// CUT section along a user-drawn cut line: only the flights the line passes through are
        /// sectioned, each as a DETAILED stepped profile (double-line treads + parallel soffit) at
        /// its REAL height (stacked by the risers below) and true projected position. A cut down a
        /// dog-leg's well shows both flights at their two heights. X = along the cut, Y = height.
        /// </summary>
        public static List<StairSeg> CutSection(Point3d origin, Point3d cutA, Point3d cutB,
            IList<Point3d> centerline, double riser, double going, double width, int totalRisers)
        {
            var segs = new List<StairSeg>();
            if (centerline == null || centerline.Count < 2)
                return segs;
            Vec2 a = V(cutA), b = V(cutB), u = (b - a).Unit;
            if (u.Length < 1e-9)
                return segs;
            double Along(Vec2 p) => (p - a).Dot(u);
            double td = Math.Max(40.0, riser * 0.25);

            ClassifySegments(centerline, totalRisers, going, width, out bool[] isFlight, out int[] risers, out _);

            // Which flights does the line cut? (footprint crossed). If it crosses none — e.g. drawn
            // down the open well — fall back to the single flight nearest the line, so Cut always
            // yields the flight the user meant ("landing to landing").
            int n = isFlight.Length;
            var crossed = new bool[n];
            bool any = false;
            for (int i = 0; i < n; i++)
            {
                if (!isFlight[i]) continue;
                Vec2 sA0 = V(centerline[i]), sB0 = V(centerline[i + 1]);
                Vec2 pp = (sB0 - sA0).Unit.Perp;
                var rc = new List<Vec2> { sA0 + pp * (width / 2), sB0 + pp * (width / 2), sB0 - pp * (width / 2), sA0 - pp * (width / 2) };
                if (CutCrosses(a, b, rc)) { crossed[i] = true; any = true; }
            }
            if (!any)
            {
                int near = -1; double best = double.MaxValue;
                Vec2 mid = (a + b) * 0.5;
                for (int i = 0; i < n; i++)
                {
                    if (!isFlight[i]) continue;
                    double dst = Geo2.PointToSegment(V(centerline[i]), V(centerline[i + 1]), mid);
                    if (dst < best) { best = dst; near = i; }
                }
                if (near >= 0) crossed[near] = true;
            }

            int before = 0;
            for (int i = 0; i < isFlight.Length; i++)
            {
                if (!isFlight[i]) { before += risers[i]; continue; }
                int k = risers[i];
                Vec2 sA = V(centerline[i]);
                Vec2 dir = (V(centerline[i + 1]) - sA).Unit;
                if (crossed[i])
                {
                    double z = before * riser;
                    double prevAlong = Along(sA);
                    Point3d basePt = new Point3d(origin.X + prevAlong, origin.Y + z, 0);
                    Point3d prev = basePt;
                    for (int j = 1; j <= k; j++)
                    {
                        z += riser;
                        var riserTop = new Point3d(origin.X + prevAlong, origin.Y + z, 0);
                        segs.Add(new StairSeg(prev, riserTop));
                        double along = Along(sA + dir * (j * going));
                        var treadEnd = new Point3d(origin.X + along, origin.Y + z, 0);
                        segs.Add(new StairSeg(riserTop, treadEnd)); // tread top
                        segs.Add(new StairSeg(new Point3d(origin.X + prevAlong, origin.Y + z - td, 0),
                                              new Point3d(origin.X + along, origin.Y + z - td, 0))); // underside
                        segs.Add(new StairSeg(treadEnd, new Point3d(origin.X + along, origin.Y + z - td, 0))); // nosing
                        prev = treadEnd;
                        prevAlong = along;
                    }
                    // Parallel soffit (slab gap) under this flight.
                    Point3d[] soffit = WallBuilder.VertexOffsets(new List<Point3d> { basePt, prev }, -Waist(riser));
                    segs.Add(new StairSeg(soffit[0], soffit[1]));
                    segs.Add(new StairSeg(basePt, soffit[0]));
                    segs.Add(new StairSeg(prev, soffit[1]));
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
