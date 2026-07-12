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
        /// <summary>Centerline from the clicked corner path (offset inward by half width).
        /// A FOLDED path (a 180° switchback: up, across the landing, back down) is the exception:
        /// its corners are read as the WALK CENTERLINE directly, because an edge-offset of a fold
        /// is geometrically impossible — offsetting inward collapses the two anti-parallel flights
        /// onto (or across) each other, and the reversal makes the miter offsets explode into
        /// crossing stringers and stacked treads.</summary>
        public static List<Point3d> Centerline(IList<Point3d> corners, double width, int side)
        {
            List<Point3d> pts = Dedupe(corners);
            if (pts.Count < 2)
                return pts;
            if (IsFolded(pts))
                return pts;
            Point3d[] off = WallBuilder.VertexOffsets(pts, side * width / 2.0);
            return new List<Point3d>(off);
        }

        /// <summary>Coincident consecutive vertices produce zero-length segments whose offsets
        /// are undefined — drop them before any geometry runs.</summary>
        private static List<Point3d> Dedupe(IList<Point3d> corners)
        {
            var pts = new List<Point3d>();
            if (corners == null)
                return pts;
            foreach (Point3d p in corners)
                if (pts.Count == 0 || pts[pts.Count - 1].DistanceTo(p) > 1.0)
                    pts.Add(p);
            return pts;
        }

        /// <summary>True when any two segments of the path run ANTI-PARALLEL (a switchback /
        /// dog-leg return) — the shape whose corners must be treated as the walk centerline.</summary>
        public static bool IsFolded(IList<Point3d> corners)
        {
            List<Point3d> pts = Dedupe(corners);
            for (int i = 0; i + 1 < pts.Count; i++)
                for (int j = i + 1; j + 1 < pts.Count; j++)
                {
                    Vector3d di = (pts[i + 1] - pts[i]).GetNormal();
                    Vector3d dj = (pts[j + 1] - pts[j]).GetNormal();
                    if (di.DotProduct(dj) < -0.7)
                        return true;
                }
            return false;
        }

        /// <summary>Sanity-check a stair corner path BEFORE anything is drawn (pure; null = OK,
        /// else the refusal message — the caller returns it as the tool error). The one shape the
        /// renderer cannot express: a folded path whose return flight runs closer than one stair
        /// width to the flight it folds back over — the two bodies would physically overlap and
        /// the plan degenerates into treads drawn across each other.</summary>
        public static string ValidatePath(IList<Point3d> corners, double width)
        {
            List<Point3d> pts = Dedupe(corners);
            if (pts.Count < 2)
                return "need at least two distinct corner points";
            if (!IsFolded(pts))
                return null;

            for (int i = 0; i + 1 < pts.Count; i++)
                for (int j = i + 1; j + 1 < pts.Count; j++)
                {
                    Vector3d di = (pts[i + 1] - pts[i]).GetNormal();
                    Vector3d dj = (pts[j + 1] - pts[j]).GetNormal();
                    if (di.DotProduct(dj) >= -0.7)
                        continue;

                    // Side-by-side only when their projections onto the shared axis overlap;
                    // then the lateral separation must fit both half-widths.
                    double i0 = 0, i1 = (pts[i + 1] - pts[i]).DotProduct(di);
                    double j0 = (pts[j] - pts[i]).DotProduct(di), j1 = (pts[j + 1] - pts[i]).DotProduct(di);
                    double lo = Math.Max(Math.Min(i0, i1), Math.Min(j0, j1));
                    double hi = Math.Min(Math.Max(i0, i1), Math.Max(j0, j1));
                    if (hi - lo <= 1.0)
                        continue;

                    var perp = new Vector3d(-di.Y, di.X, 0);
                    double sep = Math.Abs((pts[j] - pts[i]).DotProduct(perp));
                    if (sep < width - 0.5)
                        return $"the folded flights overlap: the return flight runs {sep:0} mm from " +
                               $"the flight it folds over, but each flight is {width:0} mm wide — " +
                               $"keep the two runs at least {width:0} mm apart (centerline to " +
                               "centerline, i.e. make the landing shift that long), or reduce width";
                }
            return null;
        }

        /// <summary>THE tread walk — the single source of where the plan's treads sit along the
        /// centerline. <see cref="TreadPositions"/>, the flight counters and the projected section
        /// all read this one list, so plan and section can never disagree. Default: a tread every
        /// <paramref name="going"/> from the path start, skipped inside the landing zones (width/2
        /// around each interior vertex). A FOLDED (switchback) path with two flight legs is
        /// BALANCED instead: half the treads on each leg, packed AGAINST THE TURN — the physical
        /// stair walks up to the landing and folds back, so a stairwell longer than the stair
        /// keeps its slack at the entry end. (The greedy walk filled the first leg with every
        /// tread that physically fit and starved the return flight — the field transcript burned
        /// five draw/delete rounds hand-shrinking the legs to force an even split.)</summary>
        private static List<(double D, int Seg)> TreadWalk(IList<Point3d> cl, double going,
                                                           double width, int maxTreads)
        {
            var list = new List<(double, int)>();
            if (cl == null || cl.Count < 2 || going <= 0)
                return list;
            double half = width / 2.0;
            double[] vd = CumulativeVertexDist(cl);
            double total = vd[vd.Length - 1];

            if (IsFolded(cl))
            {
                bool[] along = SegmentsAlongAxis(cl);
                double flightGate = Math.Max(going * 1.5, 300.0);
                var legs = new List<int>();
                for (int s = 0; s + 1 < vd.Length; s++)
                    if (along[s] && vd[s + 1] - vd[s] > flightGate)
                        legs.Add(s);
                if (legs.Count == 2)
                {
                    int n1 = (maxTreads + 1) / 2;
                    AddLegAnchored(list, vd, legs[0], n1, going, half, anchorEnd: true);
                    AddLegAnchored(list, vd, legs[1], maxTreads - n1, going, half, anchorEnd: false);
                    return list;
                }
            }

            for (int i = 1; i <= 100000 && list.Count < maxTreads; i++)
            {
                double d = i * going;
                if (d > total + 1e-6)
                    break;
                if (InLanding(d, vd, half))
                    continue;
                list.Add((d, SegmentOf(d, vd)));
            }
            return list;
        }

        /// <summary>Place up to <paramref name="want"/> treads on one flight leg, packed against
        /// its landing end (<paramref name="anchorEnd"/>: the leg ENDS at the turn vs STARTS
        /// there). Treads that would fall off the leg's far end are dropped, so the caller's
        /// placed/wanted report stays honest when the leg is genuinely too short.</summary>
        private static void AddLegAnchored(List<(double D, int Seg)> list, double[] vd, int seg,
                                           int want, double going, double half, bool anchorEnd)
        {
            double s0 = vd[seg], s1 = vd[seg + 1];
            bool turnAtEnd = seg + 1 < vd.Length - 1;    // interior vertex (the landing) that side?
            bool turnAtStart = seg > 0;
            for (int k = 0; k < want; k++)
            {
                double d = anchorEnd
                    ? (s1 - (turnAtEnd ? half : 0)) - (want - 1 - k) * going
                    : (s0 + (turnAtStart ? half : 0)) + k * going;
                if (d < s0 + going * 0.4 - 1e-6 || d > s1 - going * 0.4 + 1e-6)
                    continue;
                list.Add((d, seg));
            }
        }

        /// <summary>Tread centre points + travel directions along a centerline, skipping landings.</summary>
        public static List<(Point3d C, Vector3d Dir)> TreadPositions(IList<Point3d> centerline,
                                                                     double going, double width, int maxTreads)
        {
            var list = new List<(Point3d, Vector3d)>();
            if (centerline == null || centerline.Count < 2 || going <= 0)
                return list;
            foreach ((double d, int _) in TreadWalk(centerline, going, width, maxTreads))
                if (WallBuilder.PointAtDist(centerline, d, out Point3d c, out Vector3d dir))
                    list.Add((c, dir));
            return list;
        }

        /// <summary>Treads placed PER FLIGHT, counted by the same walk as <see cref="TreadPositions"/>
        /// (a tread every <paramref name="going"/> along the centerline, skipped within width/2 of an
        /// interior vertex — the landing zones) but ALSO skipping any segment PERPENDICULAR to the main
        /// flight axis (the connecting run). So only the real flights are counted; each maximal run of
        /// placed treads is one flight, letting the section show exactly the step counts the plan draws
        /// and never miscount a long perpendicular connector as extra flights.</summary>
        public static List<int> FlightTreadCounts(IList<Point3d> centerline, double going, double width, int maxTreads)
        {
            var counts = new List<int>();
            if (centerline == null || centerline.Count < 2 || going <= 0)
                return counts;
            bool[] parallel = SegmentsAlongAxis(centerline);
            int prevSeg = -1;
            foreach ((double _, int seg) in TreadWalk(centerline, going, width, maxTreads))
            {
                if (!parallel[seg]) { prevSeg = -1; continue; }   // a connector tread is no flight member
                if (seg != prevSeg) { counts.Add(0); prevSeg = seg; }
                counts[counts.Count - 1]++;
            }
            return counts;
        }

        /// <summary>Treads the plan places on the PERPENDICULAR connecting run — the mid flight of a
        /// switchback that crosses the section. Counted by the SAME walk the plan uses (a tread every
        /// <paramref name="going"/>, skipped within width/2 of an interior vertex — the landing zones),
        /// but keeping ONLY the treads on segments PERPENDICULAR to the main flight axis. This is the
        /// connector's true step count, so the section's stacked mid steps equal exactly what the plan
        /// draws — instead of being reconstructed as a leftover (which could migrate a step from the mid
        /// flight onto a main flight).</summary>
        public static int ConnectorTreadCount(IList<Point3d> centerline, double going, double width, int maxTreads)
        {
            if (centerline == null || centerline.Count < 2 || going <= 0)
                return 0;
            bool[] parallel = SegmentsAlongAxis(centerline);
            int count = 0;
            foreach ((double _, int seg) in TreadWalk(centerline, going, width, maxTreads))
                if (!parallel[seg])
                    count++;   // a tread on the perpendicular connecting run
            return count;
        }

        /// <summary>Unit direction of the longest centerline segment — the main flight axis.</summary>
        private static Vector3d MainAxis(IList<Point3d> cl)
        {
            int n = cl.Count - 1;
            if (n <= 0) return Vector3d.XAxis;
            int lng = 0; double best = -1;
            for (int i = 0; i < n; i++) { double L = cl[i].DistanceTo(cl[i + 1]); if (L > best) { best = L; lng = i; } }
            Vector3d a = cl[lng + 1] - cl[lng];
            return a.Length > 1e-9 ? a.GetNormal() : Vector3d.XAxis;
        }

        /// <summary>Per-segment flag: true when the segment runs roughly ALONG the main flight axis
        /// (a flight or an in-line landing); false when it is PERPENDICULAR (the connecting run).</summary>
        private static bool[] SegmentsAlongAxis(IList<Point3d> cl)
        {
            int n = Math.Max(0, cl.Count - 1);
            var par = new bool[n];
            Vector3d axis = MainAxis(cl);
            for (int i = 0; i < n; i++)
            {
                Vector3d d = cl[i + 1] - cl[i];
                double p = d.Length > 1e-9 ? Math.Abs(d.GetNormal().DotProduct(axis)) : 1.0;
                par[i] = p > 0.70;
            }
            return par;
        }

        /// <summary>Diagnostic: each centerline segment as "length|" (along the flight axis) or
        /// "lengthT" (across / a connector). Lets a single command-line paste reveal how the path is
        /// being read.</summary>
        public static string SegmentAxisDebug(IList<Point3d> cl)
        {
            if (cl == null || cl.Count < 2) return "(none)";
            bool[] along = SegmentsAlongAxis(cl);
            var parts = new List<string>();
            for (int i = 0; i < cl.Count - 1; i++)
                parts.Add($"{cl[i].DistanceTo(cl[i + 1]):0}{(along[i] ? "|" : "T")}");
            return string.Join(",", parts);
        }

        /// <summary>Index of the centerline segment that distance <paramref name="d"/> falls in.</summary>
        private static int SegmentOf(double d, double[] vertexDist)
        {
            for (int k = 0; k < vertexDist.Length - 1; k++)
                if (d >= vertexDist[k] - 1e-6 && d < vertexDist[k + 1] + 1e-6) return k;
            return Math.Max(0, vertexDist.Length - 2);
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

            // Stringers (both edges) + end caps. A tight fold's INNER stringer can collapse a
            // segment to a point (both flights' inner edges meet at the turn) — skip those.
            for (int i = 0; i < n - 1; i++)
            {
                if (left[i].DistanceTo(left[i + 1]) > 0.5)
                    segs.Add(new StairSeg(left[i], left[i + 1]));
                if (right[i].DistanceTo(right[i + 1]) > 0.5)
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

        /// <summary>One run of a stair section: a FLIGHT (k risers) or a LANDING (platform).</summary>
        public sealed class StairRun
        {
            public bool Landing;
            public int Risers;   // flight only (0 for a landing)
            public double Length; // plan length: flight run, or (landing) the FIRST landing platform's depth
            public double Length2; // landing only: the SECOND landing platform's depth when the turn has two
                                   // distinct plan landings joined by a connector (0 = a single landing)
            public int Steps;    // landing only: intermediate risers in a SPLIT landing (0 = flat)
            public int Dir;      // flight travel direction along the main flight axis (+1/-1); Folded folds a
                                 // flight whose Dir reverses relative to the previous one (a dog-leg return)
            public double Z;     // elevation at the START of this run (set by StairRecord.ComputeElevations)

            /// <summary>How much this run climbs: a flight's risers, or a split landing's steps.</summary>
            public int Rise => Landing ? Steps : Risers;
        }

        /// <summary>Classify each centerline SEGMENT as a flight or a landing, BY DIRECTION relative to
        /// the main flight axis: a flight is long AND runs roughly along that axis; a run that is
        /// PERPENDICULAR to it (the short connecting run of a half-turn) is NOT a flight — it is the
        /// turn's level change, classified as a landing so it never appears as a third side-profile
        /// flight. Each flight gets the riser count implied by its OWN run length (risers ≈ run/going
        /// + 1); whatever the flights leave is handled by <see cref="Runs"/> as the turn's split steps.</summary>
        private static void ClassifySegments(IList<Point3d> cl, int totalRisers, double going, double width,
                                             out bool[] isFlight, out int[] risers, out double[] len)
        {
            int n = Math.Max(0, cl.Count - 1);
            isFlight = new bool[n];
            risers = new int[n];
            len = new double[n];
            if (n == 0) return;
            for (int i = 0; i < n; i++) len[i] = cl[i].DistanceTo(cl[i + 1]);

            // A flight is a run ALONG the main flight axis that is long enough to carry treads; a run
            // PERPENDICULAR to that axis is the connecting run (kept as a landing so it becomes the turn's
            // level change, not a flight). The length gate is GOING-based (≈1.5 treads), NOT width-based:
            // a short first/last flight — e.g. a 4-tread run narrower than 1.5× the stair width — must
            // still read as a flight, or the section draws a flat landing where the plan clearly steps
            // (the "missing initial steps"). Perpendicular connectors are already excluded by the
            // along-axis test, so a lower gate never turns a turn/connector into a flight.
            bool[] along = SegmentsAlongAxis(cl);
            double landThresh = Math.Max(going * 1.5, 300.0);
            int fc = 0;
            for (int i = 0; i < n; i++)
            {
                isFlight[i] = len[i] > landThresh && along[i];   // along the flight axis AND ≥ ~1.5 treads
                if (isFlight[i]) fc++;
            }
            if (fc == 0) // nothing long-and-parallel: treat the longest as the single flight
            {
                int lng = 0;
                for (int i = 1; i < n; i++) if (len[i] > len[lng]) lng = i;
                isFlight[lng] = true;
            }

            // Each flight's risers come from its OWN run length (run/going treads + 1 riser), NOT
            // from counting plan-placed treads (the plan skips treads in the landing zone, which
            // would undercount and fake a split). A clean half-turn has the flights summing to the
            // design total (nothing left over → flat landing); a SPLIT landing leaves its middle
            // steps over (the flights are shorter), and Runs() turns that remainder into the steps
            // between the two landing slabs — so they're kept, not dropped.
            double g = going > 1e-9 ? going : 1.0;
            for (int i = 0; i < n; i++)
                if (isFlight[i])
                    risers[i] = Math.Max(1, (int)Math.Round(len[i] / g) + 1);
        }

        /// <summary>
        /// The ordered runs of a stair: flights from the long path segments + a landing between
        /// consecutive flights (whether the path drew the landing as its own short segment OR turned
        /// at a bare vertex — a reserved landing of one stair-width is inserted there). A run of
        /// CONSECUTIVE landing segments (e.g. the path drew landing 1, a short connecting run, and
        /// landing 2 as separate corners) is collapsed into ONE turn that keeps BOTH outer landings'
        /// true plan lengths (Length, Length2); the connector in between contributes the elevation
        /// change (Steps) but no horizontal extent, since it is perpendicular to the section cut.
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
            var raw = new List<StairRun>();
            for (int i = 0; i < isFlight.Length; i++)
                raw.Add(isFlight[i]
                    ? new StairRun { Risers = risers[i], Length = len[i] }
                    : new StairRun { Landing = true, Length = len[i] });
            List<StairRun> seg = CollapseLandingGroups(raw);

            for (int i = 0; i < seg.Count; i++)
            {
                runs.Add(seg[i]);
                if (!seg[i].Landing && i + 1 < seg.Count && !seg[i + 1].Landing)
                    runs.Add(new StairRun { Landing = true, Length = Math.Max(width, 600) }); // reserved landing at a bare turn
            }

            // Give each flight its plan tread count PLUS the closing riser (risers = treads + 1). A flight
            // of R risers draws R-1 treads: you step over R-1 treads and the R-th (top) riser lands on the
            // landing/floor with no tread of its own. Counting treads AS risers therefore dropped one riser
            // per flight — most visibly the BOTTOM-MOST step at the ground — and the whole shortfall was
            // then dumped onto the longest flight (AddToLongestFlight below), shifting the stack and
            // misaligning every step. The tread count itself is measured with the SAME walk the plan uses
            // (TreadPositions — a tread every `going`, skipped in the landing zones), so risers = treads + 1
            // makes the section show exactly the plan's treads AND reach the correct landing height, and the
            // totals reconcile to ~0 for every configuration (straight, dog-leg, split-landing switchback).
            List<int> treadCounts = FlightTreadCounts(centerline, going, width, Math.Max(1, totalRisers - 1));
            int flightRuns = 0;
            foreach (StairRun r in runs) if (!r.Landing) flightRuns++;
            if (treadCounts.Count == flightRuns && flightRuns > 0)
            {
                int fi = 0;
                foreach (StairRun r in runs)
                    if (!r.Landing) r.Risers = Math.Max(1, treadCounts[fi++] + 1);
            }

            // Carry each FLIGHT's travel direction from the plan: its sign along the main flight axis
            // (+1 the way the first flight climbs, -1 for a flight that returns). The renderer uses this
            // so a dog-leg's second flight folds BACK instead of continuing the same way. Computed from
            // the same flight segments ClassifySegments found, in order — no new detection.
            Vector3d axis = MainAxis(centerline);
            var flightDirs = new List<int>();
            for (int i = 0; i < isFlight.Length; i++)
                if (isFlight[i])
                {
                    Vector3d d = centerline[i + 1] - centerline[i];
                    flightDirs.Add(d.DotProduct(axis) >= 0 ? +1 : -1);
                }
            int fd = 0;
            foreach (StairRun r in runs)
                if (!r.Landing) r.Dir = fd < flightDirs.Count ? flightDirs[fd++] : +1;

            // The mid (connecting) run's steps come straight from the PLAN: count the treads the plan
            // draws on the PERPENDICULAR connecting run and pin the turn to exactly that. This is what
            // makes the section's stacked mid steps match the plan (e.g. a plan 6/4/6 reads 6/4/6, not
            // 6/3/7). The old code reconstructed the connector as a leftover (design risers − the flight
            // steps), which could quietly shift a step off the mid flight onto a main flight when the
            // stored riser total and the drawn treads didn't perfectly reconcile.
            int connectorTreads = ConnectorTreadCount(centerline, going, width, Math.Max(1, totalRisers));
            StairRun connector = connectorTreads > 0 ? (InteriorSplitLanding(runs) ?? InteriorLanding(runs)) : null;
            if (connector != null)
            {
                // Each flight already carries its plan step count (risers = treads + 1). The CONNECTOR —
                // the perpendicular mid run, whose exact step count is inherently ambiguous in plan —
                // absorbs whatever remains, so the risers stack CONTINUOUSLY and total EXACTLY totalRisers
                // (ground → landing → terrace: floor-to-floor / riser). This is the crux of the alignment
                // fix: the OLD code pinned the connector to its plan treads and pushed the leftover riser
                // onto the LONGEST FLIGHT — that stray riser lengthened one flight, dropped the matching
                // step off the other, and shifted the whole stack. Absorbing it on the connector keeps
                // BOTH flights exactly as the plan draws them and the stack perfectly continuous.
                int flightSum = 0;
                foreach (StairRun r in runs) if (!r.Landing) flightSum += r.Risers;
                int c = totalRisers - flightSum;
                if (c < 1) { AddToLongestFlight(runs, c - 1); c = 1; }   // flights overshot: trim, keep ≥1 step
                connector.Steps = c;
            }
            else
            {
                // No perpendicular connecting run (a straight flight, or a flat/bare turn). Keep the
                // leftover accounting: risers the flights don't reach become an interior turn's split
                // steps when there is one, else extend/trim the longest flight. So a flat half-turn never
                // gets a spurious step, and CCSTAIRSPLIT stays unnecessary for the normal case.
                int flightTotal = 0;
                foreach (StairRun r in runs)
                    if (!r.Landing) flightTotal += r.Risers;
                int extra = totalRisers - flightTotal;
                if (extra > 0)
                {
                    StairRun split = InteriorSplitLanding(runs) ?? InteriorLanding(runs);
                    if (split != null) split.Steps = extra;
                    else AddToLongestFlight(runs, extra);
                }
                else if (extra < 0)
                {
                    AddToLongestFlight(runs, extra);
                }
            }

            // Drop a leading / trailing FLAT landing (a landing with no steps at the very start or end).
            // It sits at floor level — the entry/approach — and is already represented by the section's
            // floor slab; keeping it would put a flat platform under the first riser so the stair would not
            // read as stepping straight from the ground (the "missing bottom step"). It carries 0 risers,
            // so removing it never changes the total. A landing WITH steps, or any landing BETWEEN flights
            // (the real turn), is always kept.
            while (runs.Count > 1 && runs[0].Landing && runs[0].Steps == 0)
                runs.RemoveAt(0);
            while (runs.Count > 1 && runs[runs.Count - 1].Landing && runs[runs.Count - 1].Steps == 0)
                runs.RemoveAt(runs.Count - 1);

            return runs;
        }

        /// <summary>A short interior run (≤ this many risers) sitting between two landings is the
        /// PERPENDICULAR connecting run, not a real flight — it is absorbed into the turn (no
        /// side-profile treads) and only contributes the elevation change.</summary>
        private const int ConnectorMaxRisers = 3;

        /// <summary>Collapse each maximal run of turn members — landings plus any SHORT connecting run
        /// between them — into a single turn that keeps the FIRST and LAST landing platforms' true plan
        /// lengths (Length, Length2). The connecting run is perpendicular to the section cut, so it
        /// carries no horizontal extent (its length is dropped) and is drawn as a pure vertical level
        /// change; its risers flow into the turn's Steps via the leftover-riser accounting in Runs().
        /// A single landing passes through unchanged (Length2 = 0). A lone short flight with NO adjacent
        /// landing is a genuine flight and is left intact.</summary>
        private static List<StairRun> CollapseLandingGroups(IList<StairRun> seg)
        {
            var outp = new List<StairRun>();
            for (int i = 0; i < seg.Count;)
            {
                bool member = seg[i].Landing || seg[i].Risers <= ConnectorMaxRisers;
                if (!member) { outp.Add(seg[i]); i++; continue; }

                int j = i;
                var landings = new List<StairRun>();
                while (j < seg.Count && (seg[j].Landing || seg[j].Risers <= ConnectorMaxRisers))
                {
                    if (seg[j].Landing) landings.Add(seg[j]);
                    j++;
                }
                if (landings.Count == 0)
                {
                    // only short flight(s), no landing in the group — these are real flights, keep them.
                    for (int k = i; k < j; k++) outp.Add(seg[k]);
                }
                else
                {
                    outp.Add(new StairRun
                    {
                        Landing = true,
                        Length = landings[0].Length,                          // landing 1 (first) true plan length
                        Length2 = landings.Count >= 2 ? landings[landings.Count - 1].Length : 0, // landing 2 (last)
                    });
                }
                i = j;
            }
            return outp;
        }

        /// <summary>The interior turn that has TWO distinct plan landings (Length2 &gt; 0) — i.e. a real
        /// connecting run between landing 1 and landing 2. That turn auto-receives the leftover risers as
        /// its split steps. Returns null when no turn has two landings (so the leftover goes to a flight
        /// instead of inventing a step on a plain landing).</summary>
        private static StairRun InteriorSplitLanding(IList<StairRun> runs)
        {
            for (int i = 0; i < runs.Count; i++)
                if (runs[i].Landing && runs[i].Length2 > 0
                    && AnyFlight(runs, 0, i) && AnyFlight(runs, i + 1, runs.Count))
                    return runs[i];
            return null;
        }

        /// <summary>The interior LANDING between two flights (the turn) — where a split belongs.
        /// Falls back to the first landing, then null when the stair has no landing at all.</summary>
        private static StairRun InteriorLanding(IList<StairRun> runs)
        {
            for (int i = 0; i < runs.Count; i++)
                if (runs[i].Landing && AnyFlight(runs, 0, i) && AnyFlight(runs, i + 1, runs.Count))
                    return runs[i];
            foreach (StairRun r in runs)
                if (r.Landing) return r;
            return null;
        }

        private static bool AnyFlight(IList<StairRun> runs, int from, int to)
        {
            for (int j = from; j < to; j++)
                if (!runs[j].Landing) return true;
            return false;
        }

        private static void AddToLongestFlight(IList<StairRun> runs, int delta)
        {
            StairRun big = null;
            foreach (StairRun r in runs)
                if (!r.Landing && (big == null || r.Risers > big.Risers)) big = r;
            if (big != null) big.Risers = Math.Max(1, big.Risers + delta);
        }

        /// <summary>
        /// Force a half-turn profile to carry an EXPLICIT split landing of <paramref name="splitSteps"/>
        /// intermediate steps (lower slab → steps → upper slab), keeping the total at
        /// <paramref name="totalRisers"/>. The plan can't say how many steps a split has, so the count
        /// is set by the user (CCSTAIRSPLIT) rather than measured. If the path drew the steps as their
        /// own middle run (a 3-flight path), that interior flight BECOMES the split; otherwise the
        /// interior turn landing is split. Each remaining flight KEEPS its plan-derived step count;
        /// only the leftover needed for flights + split = total is nudged onto the longest flight.
        /// splitSteps ≤ 0 is a no-op (auto behaviour stays).
        /// </summary>
        public static void ApplySplit(List<StairRun> runs, int totalRisers, int splitSteps)
        {
            if (runs == null || splitSteps <= 0)
                return;

            // Prefer an interior FLIGHT — on a 3-flight path the middle run IS the steps the user drew.
            int idx = -1;
            for (int i = 0; i < runs.Count; i++)
                if (!runs[i].Landing && AnyFlight(runs, 0, i) && AnyFlight(runs, i + 1, runs.Count))
                { idx = i; break; }

            if (idx >= 0)
            {
                runs[idx].Landing = true;
                runs[idx].Risers = 0;
                runs[idx].Steps = splitSteps;
                // The split carries both its lower and upper slab, so drop a flanking FLAT landing
                // on either side (the reserved turns the path inserted around the middle run).
                if (idx + 1 < runs.Count && runs[idx + 1].Landing && runs[idx + 1].Steps == 0)
                    runs.RemoveAt(idx + 1);
                if (idx - 1 >= 0 && runs[idx - 1].Landing && runs[idx - 1].Steps == 0)
                    runs.RemoveAt(idx - 1);
            }
            else
            {
                StairRun land = InteriorLanding(runs);
                if (land == null)
                    return;                 // straight stair, no turn to split
                land.Steps = splitSteps;
            }

            // Reconcile the total WITHOUT disturbing the per-flight step counts: each flight keeps the
            // riser count derived from the plan (its drawn treads); only the small difference needed to
            // make flights + split = total is nudged onto the LONGEST flight. (The old code rebalanced
            // every flight to an equal count, which silently changed how many steps each flight showed
            // — e.g. a 6-step upper flight becoming 8 — so the section no longer matched the plan.)
            int flightSum = 0, flightCount = 0;
            foreach (StairRun r in runs)
                if (!r.Landing) { flightSum += r.Risers; flightCount++; }
            if (flightCount == 0)
                return;
            int diff = (totalRisers - splitSteps) - flightSum;
            if (diff != 0)
                AddToLongestFlight(runs, diff);
        }

        /// <summary>Finish thickness drawn as the second (top) line over the concrete steps.</summary>
        private const double FinishThickness = 40.0;

        /// <summary>Handrail height above the nosing line in the projected section's railing.</summary>
        private const double RailHeight = 900.0;

        /// <summary>One concrete slab of the section, as a SINGLE closed boundary polygon. The renderer
        /// draws it as one closed polyline and (when <see cref="Cut"/>) hangs an associative concrete hatch
        /// off that polyline — so the outline and the hatch share the exact same watertight boundary, with
        /// no loose segments, no gaps and no leak. A boundary with Cut = false is the flight BEYOND the
        /// section: a dashed outline, no hatch.</summary>
        public sealed class StairBoundary
        {
            public readonly List<Point3d> Pts = new List<Point3d>(); // closed loop (close is implicit: last → first)
            public bool Solid;      // true => solid outline; false => HIDDEN (dashed): a flight/connector beyond the plane
            public bool Hatch;      // true => AR-CONC concrete fill (only what the section plane CUTS)
            public string Kind;     // "Flight" / "Landing" / "Connector" / "Floor" (debug only)
            public StairBoundary(IEnumerable<Point3d> pts, bool solid, bool hatch, string kind)
            { Pts.AddRange(pts); Solid = solid; Hatch = hatch; Kind = kind; }
        }

        /// <summary>Which way the section faces relative to the UPPER flight. TOWARD: looking at the upper
        /// flight, so it (and the mid connector) are IN FRONT of the plane — visible, drawn SOLID + bold.
        /// AGAINST: facing away, so they are BEHIND it — drawn HIDDEN (dashed) + bold. Rendering only,
        /// never geometry.</summary>
        public enum SectionDir { Toward, Against }

        /// <summary>Output of <see cref="Folded"/>: every concrete slab as ONE closed boundary polygon
        /// (<see cref="Boundaries"/>), plus the overlay linework drawn on top — the finish double-line over
        /// the cut steps and the turn's step-nosing detail lines.</summary>
        public sealed class FoldedResult
        {
            public readonly List<StairBoundary> Boundaries = new List<StairBoundary>(); // one closed polygon per slab
            public readonly List<StairSeg> FinishSegs = new List<StairSeg>();  // finish (2nd) line over the cut steps
            public readonly List<StairSeg> DetailSegs = new List<StairSeg>();  // overlay detail (turn step nosings)
            public readonly List<string> Trace = new List<string>();          // per-run debug
            public double TotalRise;
            public double MinX;
            public double MaxX;
            public int FlightCount;
        }

        /// <summary>
        /// Concrete stair SWITCHBACK section, drawn to architectural standards. Each concrete element is one
        /// closed boundary polygon (<see cref="FoldedResult.Boundaries"/>):
        ///  • The CUT element(s) the plane slices — the cut flight, the landing on its side, and the floor
        ///    slab on its side — are SOLID, normal weight, filled with AR-CONC.
        ///  • Everything BEYOND the plane — the mid CONNECTOR (drawn as the STACKED steps), the upper flight,
        ///    the far landing/floor — is BOLD and NOT hatched: SOLID when the plane faces TOWARD the upper
        ///    flight (<paramref name="dir"/> = Toward, it is visible) and DASHED (hidden) when facing AGAINST.
        /// A split turn = Landing 1 (cut-side, hatched) + the stacked connector (bold) ; the upper flight
        /// folds back over the lower one. Every cut slab shares one depth (slabT) so neighbours meet on exact
        /// shared edges. +Y is up. <paramref name="cutFlight"/>: 0 = FULL (every flight cut/hatched);
        /// 1 = BOTTOM (first) flight cut; -1 = UPPER (last) flight cut.
        /// </summary>
        public static FoldedResult Folded(Point3d origin, double riser, double going, double width,
                                          IList<StairRun> runs, int cutFlight = 0, SectionDir dir = SectionDir.Toward)
        {
            var res = new FoldedResult();
            // ONE slab depth for every underside and end face, so a flight's vertical end faces sit exactly
            // on the floor/landing/turn it abuts — adjacent slabs then share those edges with zero gap.
            double slabT = Math.Max(riser * 1.5, 150.0);
            double fl = Math.Max(going, 400.0);

            // Flights are counted straight from the stored profile (no expansion); the split turn is
            // drawn as one stacked block in the landing branch below.
            int totalFlights = 0;
            foreach (StairRun r0 in runs) if (!r0.Landing) totalFlights++;
            int cutOrdinal = cutFlight < 0 ? totalFlights : cutFlight;   // -1 => the upper (last) flight

            res.Trace.Add($"{runs.Count} runs:");
            foreach (StairRun r0 in runs)
            {
                string t = r0.Landing ? (r0.Steps > 0 ? "SplitTurn" : "Landing") : "Flight";
                res.Trace.Add($"  {t} risers={r0.Risers} steps={r0.Steps} len={r0.Length:0} dir={(r0.Dir == 0 ? 1 : r0.Dir)}");
            }

            // SWITCHBACK. Each flight is drawn in its plan direction (Dir); a flight that REVERSES folds back
            // from the turn corner and stacks over the one below. A split turn = Landing 1 (cut-side, hatched
            // when its flight is cut) + the CONNECTOR drawn as the STACKED mid-flight steps (bold elevation),
            // landing 2 directly above so the upper flight folds. Toward = the beyond side is visible (solid
            // bold); Against = hidden (dashed bold). +Y is up.
            bool toward = dir == SectionDir.Toward;
            double x = origin.X, y = origin.Y;
            int flightOrdinal = 0;
            int prevDir = +1, firstDir = +1, lastDir = +1;
            bool seenFlight = false;
            double foldX = origin.X;        // the last flight's TOP x — a reversing flight launches from here
            Point3d topEnd = origin;
            double minX = origin.X, maxX = origin.X;

            for (int ri = 0; ri < runs.Count; ri++)
            {
                StairRun rn = runs[ri];

                // ---- a TURN landing (a platform between flights) ----
                if (rn.Landing)
                {
                    int d = prevDir;                        // the turn extends the way the incoming flight ran
                    // Each landing keeps its OWN measured plan length from the centerline geometry —
                    // Length (the landing the flight arrives at) and Length2 (the landing it leaves from on a
                    // two-landing turn) — never normalised to the stair width or a default, so the section
                    // overlays the plan horizontally. Only the landings' HORIZONTAL lengths come from the
                    // plan; vertical geometry (rise, slope, waist, thickness slabT) is unchanged.
                    double lenA = rn.Length > 1.0 ? rn.Length : Math.Max(width, going);
                    double lenB = rn.Length2 > 1.0 ? rn.Length2 : lenA;
                    double xNear = x, aFar = xNear + d * lenA;
                    double bl = Math.Min(xNear, aFar), br = Math.Max(xNear, aFar);
                    // The two landings of a turn belong to DIFFERENT flights: Landing A to the flight just
                    // BELOW it (flightOrdinal), Landing B (the top landing) to the flight just ABOVE it
                    // (flightOrdinal+1). Each is hatched only when ITS flight is the one cut — so sectioning
                    // the lower flight cuts Landing A but leaves the top landing as a beyond elevation.
                    bool landACut = cutFlight == 0 || flightOrdinal == cutOrdinal;
                    bool landBCut = cutFlight == 0 || flightOrdinal + 1 == cutOrdinal;

                    // Landing A — the landing the incoming flight arrives at, at its measured length.
                    AddLandingSlab(res, bl, br, y, slabT, hatch: landACut, solid: landACut || toward);
                    minX = Math.Min(minX, bl);
                    maxX = Math.Max(maxX, br);

                    if (rn.Steps > 0)
                    {
                        // CONNECTOR — the mid flight as STACKED steps (rise = m·riser, UNCHANGED). Landing B
                        // sits at the connector top at ITS OWN measured length; the upper flight still folds
                        // back from the turn corner (flights unchanged).
                        int m = Math.Max(1, rn.Steps);
                        double yTop = y + m * riser;
                        double cFar = xNear + d * Math.Max(lenA, lenB);
                        double cbl = Math.Min(xNear, cFar), cbr = Math.Max(xNear, cFar);
                        res.Boundaries.Add(new StairBoundary(new[]
                        {
                            new Point3d(cbl, y, 0), new Point3d(cbr, y, 0),
                            new Point3d(cbr, yTop, 0), new Point3d(cbl, yTop, 0),
                        }, solid: toward, hatch: false, "Connector"));
                        if (toward)
                            for (int i = 1; i < m; i++)     // stacked step nosings (visible side only)
                                res.DetailSegs.Add(new StairSeg(new Point3d(cbl, y + i * riser, 0), new Point3d(cbr, y + i * riser, 0)));

                        double b2 = xNear + d * lenB;       // Landing B at its OWN measured length
                        double bbl = Math.Min(xNear, b2), bbr = Math.Max(xNear, b2);
                        AddLandingSlab(res, bbl, bbr, yTop, slabT, hatch: landBCut, solid: landBCut || toward);
                        res.Trace.Add($"Turn: LandingA[{bl:0},{br:0}]@{y:0} len={lenA:0}; Connector {m}r to {yTop:0}; LandingB[{bbl:0},{bbr:0}]@{yTop:0} len={lenB:0}");
                        y = yTop;
                        minX = Math.Min(minX, Math.Min(cbl, bbl));
                        maxX = Math.Max(maxX, Math.Max(cbr, bbr));
                        // x stays at the fold corner; the upper flight folds back (flights unchanged).
                    }
                    else
                    {
                        res.Trace.Add($"Landing [{bl:0},{br:0}] at y={y:0} len={lenA:0} hatch={landACut}");
                        x = aFar;
                    }
                    continue;
                }

                // ---- a flight ----
                res.FlightCount++;
                flightOrdinal++;
                // CUT flight (or every flight in FULL) → hatched section, normal weight. A flight beyond the
                // cut → BOLD elevation (solid Toward / dashed Against), no hatch.
                bool isCut = cutFlight == 0 || flightOrdinal == cutOrdinal;

                int fdir = rn.Dir == 0 ? +1 : rn.Dir;       // this flight's plan travel direction
                if (!seenFlight) { firstDir = fdir; seenFlight = true; }
                else if (fdir != prevDir) x = foldX;        // FOLD: a reversing flight starts at the turn corner

                int k = Math.Max(1, rn.Risers);
                var start = new Point3d(x, y, 0);
                var top = new List<Point3d> { start };
                for (int r = 1; r <= k; r++)
                {
                    y += riser;
                    top.Add(new Point3d(x, y, 0));          // riser face (up)
                    if (r < k)                              // a tread follows every riser but the last
                    {
                        x += going * fdir;
                        top.Add(new Point3d(x, y, 0));      // tread (across)
                    }
                }
                var end = new Point3d(x, y, 0);

                // ONE watertight closed loop: stepped top + vertical end faces (depth slabT) + parallel soffit,
                // so the flight shares its end faces with the abutting floor/landing slabs (zero gap).
                Point3d topUnder = new Point3d(end.X, end.Y - slabT, 0);
                Point3d botUnder = new Point3d(start.X, start.Y - slabT, 0);
                var loop = new List<Point3d>(top) { topUnder, botUnder };
                res.Boundaries.Add(new StairBoundary(loop, solid: isCut || toward, hatch: isCut, "Flight"));

                if (isCut)
                {
                    // Finish (the 2nd of the double-line steps): the stepped top shifted +finish UP and BACK.
                    var off = new List<Point3d>();
                    foreach (Point3d p in top)
                        off.Add(new Point3d(p.X - fdir * FinishThickness, p.Y + FinishThickness, 0));
                    for (int i = 0; i < off.Count - 1; i++)
                        res.FinishSegs.Add(new StairSeg(off[i], off[i + 1]));
                    res.FinishSegs.Add(new StairSeg(top[0], off[0]));
                    res.FinishSegs.Add(new StairSeg(top[top.Count - 1], off[off.Count - 1]));
                }

                res.Trace.Add($"Flight{flightOrdinal}[{(isCut ? "Section" : toward ? "Visible" : "Hidden")}] {k}r " +
                              $"({start.X:0},{start.Y:0})->({end.X:0},{end.Y:0})");
                foldX = end.X; prevDir = fdir; lastDir = fdir; topEnd = end;
            }

            res.TotalRise = y - origin.Y;

            // Floor slabs: hatched when the adjacent flight is cut, else a bold elevation line.
            bool botCut = cutFlight == 0 || 1 == cutOrdinal;
            bool topCut = cutFlight == 0 || totalFlights == cutOrdinal;
            AddFloorSlab(res, origin, -firstDir, fl, slabT, botCut, toward);
            AddFloorSlab(res, topEnd, lastDir, fl, slabT, topCut, toward);

            // Drawing extent from every slab boundary (covers the floor slabs and the turn block too).
            foreach (StairBoundary b in res.Boundaries)
                foreach (Point3d p in b.Pts) { minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X); }
            res.MinX = minX;
            res.MaxX = maxX;
            return res;
        }

        /// <summary>
        /// TRUE direction-aware projected stair section (used by CCSECTION). The stair is read straight
        /// from its plan path with SIMPLE math — no main-axis classification, no folding:
        ///   1. COUNT: the same walk the plan draws (a tread every <paramref name="going"/>, skipped in the
        ///      landing zones) gives each path segment its tread count; consecutive treads on one segment
        ///      are one FLIGHT, the zones between are LANDINGS. Total risers = (N−1 treads) + the closing
        ///      riser onto the top floor, so the stack always reconciles to the design count and every
        ///      landing height IS the accumulated risers below it.
        ///   2. RENDER BY VIEW DIRECTION: a flight running ALONG the cut shows as the familiar stepped
        ///      side profile; a flight PERPENDICULAR to the cut (toward/away from the viewer) shows END-ON
        ///      — a band the stair's width with its risers stacked as horizontal lines; a landing is a flat
        ///      slab across its projected span.
        ///   3. POSITION: every element's X comes from PROJECTING its actual plan geometry onto the cut
        ///      (<paramref name="along"/>), so the section sits exactly under the plan with no anchor
        ///      fix-ups, whatever directions the stair takes.
        /// A flight is CUT (hatched) when the plane physically passes through its body: the signed
        /// perpendicular distance (<paramref name="depth"/>) CHANGES SIGN between the run's two ends —
        /// the plane crosses the flight, wherever along it — OR the whole run lies within half the
        /// stair width of the plane (a cut running along the flight). This holds for side-profile AND
        /// end-on flights, so a section cut perpendicular to a flight pochés it too (the old
        /// centre-within-half-width test could never mark an end-on flight cut, which left an
        /// east-west cut through a north-south flight completely unhatched). <paramref name="front"/>
        /// says whether a world point is on the visible side (solid) or behind the plane (dashed).
        /// </summary>
        public static FoldedResult Projected(IList<Point3d> cl, double riser, double going, double width,
                                             int totalRisers, Func<Point3d, double> along,
                                             Func<Point3d, bool> front, Func<Point3d, double> depth,
                                             bool rail)
        {
            var res = new FoldedResult();
            if (cl == null || cl.Count < 2 || going <= 1e-9 || riser <= 1e-9)
                return res;
            double slabT = Math.Max(riser * 1.5, 150.0);
            double half = width / 2.0, fl = Math.Max(going, 400.0);
            double[] vd = CumulativeVertexDist(cl);
            double total = vd[vd.Length - 1];
            int maxTreads = Math.Max(1, totalRisers - 1);

            Point3d W(double d)
            {
                WallBuilder.PointAtDist(cl, Math.Max(0.0, Math.Min(total, d)), out Point3d p, out _);
                return p;
            }

            // 1) COUNT — the SAME tread walk the plan draws (balanced on a folded path), so the
            // section's flights carry exactly the plan's step counts.
            List<(double d, int seg)> treads = TreadWalk(cl, going, width, maxTreads);
            // Consecutive treads on the SAME segment = one flight, in path order.
            var flights = new List<(int seg, double d0, double d1, int t)>();
            foreach ((double d, int seg) tr in treads)
            {
                if (flights.Count > 0 && flights[flights.Count - 1].seg == tr.seg)
                { var f = flights[flights.Count - 1]; flights[flights.Count - 1] = (f.seg, f.d0, tr.d, f.t + 1); }
                else flights.Add((tr.seg, tr.d, tr.d, 1));
            }
            if (flights.Count == 0)
                return res;
            // Reconcile: if the plan couldn't fit all N−1 treads, the remainder extends the longest flight.
            int placedT = 0;
            foreach ((int seg, double d0, double d1, int t) f in flights) placedT += f.t;
            int rem = maxTreads - placedT;
            if (rem != 0)
            {
                int big = 0;
                for (int i = 1; i < flights.Count; i++) if (flights[i].t > flights[big].t) big = i;
                var fb = flights[big];
                flights[big] = (fb.seg, fb.d0, fb.d1, Math.Max(1, fb.t + rem));
            }

            // 2) + 3) STACK & RENDER — risers accumulate continuously; X is projected from the plan.
            double z = 0;
            var cutFlags = new bool[flights.Count];
            bool prevEndOn = false;   // was the previous flight drawn end-on (a mid band)?
            double prevEndX = 0, prevB0 = 0, prevB1 = 0;   // where the previous flight's render ends
            for (int fi = 0; fi < flights.Count; fi++)
            {
                (int seg, double d0, double d1, int t) = flights[fi];
                bool last = fi == flights.Count - 1;
                int risers = t + (last ? 1 : 0);          // the closing riser lands on the top floor
                // Nosing convention: the plan draws its tread LINES at d0..d1 (one every `going`); each
                // riser face in the section lands EXACTLY on its projected plan line, and the tread
                // surface runs one going forward of the nosing — so every step sits precisely over the
                // plan and the landings/mid band inherit the same alignment.
                double xa = along(W(d0)), xb = along(W(d1));
                double pa = along(W(Math.Max(0.0, d0 - going * 0.5)));
                double pb = along(W(Math.Min(total, d1 + going * 0.5)));
                bool parallel = Math.Abs(pb - pa) > 0.5 * (t * going);
                // CUT when the plane passes through this flight's body: depth changes sign along the
                // run (the plane crosses it, side-profile or end-on), or the run sits within half a
                // width of the plane (the cut runs along the flight).
                double dEnter = depth(W(Math.Max(0.0, d0 - going * 0.5)));
                double dExit = depth(W(Math.Min(total, d1 + going * 0.5)));
                bool isCut = dEnter * dExit <= 0.0
                          || Math.Abs(depth(W((d0 + d1) * 0.5))) <= half + 1.0;
                cutFlags[fi] = isCut;
                bool vis = front(W((d0 + d1) * 0.5));

                // The mid (end-on) flight's band footprint — precomputed so the landing at its FOOT can
                // take EXACTLY this span (landing length = the mid flight's width), per drawing convention.
                double b0 = 0, b1 = 0;
                if (!parallel)
                {
                    double xc = along(W((d0 + d1 + going) * 0.5));   // centre of the run's true plan extent
                    b0 = xc - half; b1 = xc + half;
                }

                // LANDING between the previous flight and this one — flat, at the accumulated height,
                // spanning from where the previous flight actually ENDS to where this one STARTS, so
                // flights and landings always CONNECT with no gaps.
                if (fi > 0)
                {
                    double lo = 0, hi = -1; bool lHatch = false;
                    if (prevEndOn)
                    {
                        // The band's top slab IS the landing over its own width; draw only the part that
                        // reaches out to THIS flight's start (outside the band → no line across the steps).
                        double sx = parallel ? xa : b0;
                        if (sx < prevB0) { lo = sx; hi = prevB0; }
                        else if (sx > prevB1) { lo = prevB1; hi = sx; }
                        lHatch = isCut;
                    }
                    else if (!parallel)
                    {
                        // Foot of the mid flight: the band width, stretched to meet the lower flight's end.
                        lo = Math.Min(b0, prevEndX); hi = Math.Max(b1, prevEndX);
                        lHatch = cutFlags[fi - 1];
                    }
                    else
                    {
                        // Between two profile flights: previous rendered end → this flight's first nosing.
                        lo = Math.Min(prevEndX, xa); hi = Math.Max(prevEndX, xa);
                        if (hi - lo < half) { double c = (lo + hi) * 0.5; lo = c - half; hi = c + half; }
                        lHatch = cutFlags[fi - 1] || isCut;
                    }
                    if (hi - lo > 1)
                    {
                        AddLandingSlab(res, lo, hi, z, slabT, hatch: lHatch, solid: lHatch || vis);
                        if (rail && (lHatch || vis))
                            res.DetailSegs.Add(new StairSeg(new Point3d(lo, z + RailHeight, 0),
                                                            new Point3d(hi, z + RailHeight, 0)));
                        res.Trace.Add($"Landing [{lo:0},{hi:0}] @z={z:0}");
                    }
                }

                if (parallel)
                {
                    // SIDE PROFILE — the flight runs along the cut; nosings at d0..d1 project to the plan's
                    // tread lines, so the uniform step is (xb−xa)/(t−1) between them.
                    double step = t > 1 ? (xb - xa) / (t - 1) : (pb >= pa ? going : -going);
                    double x = xa, zStart = z;
                    var top = new List<Point3d> { new Point3d(x, z, 0) };
                    for (int r = 1; r <= risers; r++)
                    {
                        z += riser;
                        top.Add(new Point3d(x, z, 0));
                        if (r <= t) { x += step; top.Add(new Point3d(x, z, 0)); }
                    }
                    var loop = new List<Point3d>(top)
                    {
                        new Point3d(x, z - slabT, 0),
                        new Point3d(top[0].X, top[0].Y - slabT, 0),
                    };
                    res.Boundaries.Add(new StairBoundary(loop, solid: isCut || vis, hatch: isCut, "Flight"));
                    res.FlightCount++;
                    res.Trace.Add($"Flight seg{seg} {t}t/{risers}r profile x[{xa:0}->{x:0}] z->{z:0} cut={isCut}");
                    if (isCut)
                    {
                        int sgn = step >= 0 ? 1 : -1;
                        var off = new List<Point3d>();
                        foreach (Point3d p in top)
                            off.Add(new Point3d(p.X - sgn * FinishThickness, p.Y + FinishThickness, 0));
                        for (int i = 0; i < off.Count - 1; i++) res.FinishSegs.Add(new StairSeg(off[i], off[i + 1]));
                        res.FinishSegs.Add(new StairSeg(top[0], off[0]));
                        res.FinishSegs.Add(new StairSeg(top[top.Count - 1], off[off.Count - 1]));
                    }
                    if (fi == 0) AddFloorSlab(res, top[0], step >= 0 ? -1 : 1, fl, slabT, isCut, vis);
                    if (last) AddFloorSlab(res, new Point3d(x, z, 0), step >= 0 ? 1 : -1, fl, slabT, isCut, vis);

                    // RAILING over the flight (visible flights only): post at each end + the sloped
                    // handrail parallel to the nosing line, RailHeight above it.
                    if (rail && (isCut || vis))
                    {
                        res.DetailSegs.Add(new StairSeg(new Point3d(xa, zStart, 0), new Point3d(xa, zStart + RailHeight, 0)));
                        res.DetailSegs.Add(new StairSeg(new Point3d(xa, zStart + RailHeight, 0), new Point3d(x, z + RailHeight, 0)));
                        res.DetailSegs.Add(new StairSeg(new Point3d(x, z, 0), new Point3d(x, z + RailHeight, 0)));
                    }
                    prevEndX = x;
                }
                else
                {
                    // FRONT VIEW — the flight runs toward/away from the viewer: a band the stair's width
                    // (the width is parallel to the cut) with the risers stacked as horizontal lines. The
                    // band rises the FULL height: its top slab-depth IS the landing above (merged — no
                    // separate slab, no landing bottom line across the band).
                    double zTop = z + risers * riser;
                    double zCap = last ? zTop : zTop - slabT;   // stacked lines stop below the landing mass
                    // A CUT end-on flight is concrete the plane passes through — poché the band like
                    // every other cut slab (the riser stack still reads on top of the fill).
                    res.Boundaries.Add(new StairBoundary(new[]
                    {
                        new Point3d(b0, z, 0), new Point3d(b1, z, 0),
                        new Point3d(b1, zTop, 0), new Point3d(b0, zTop, 0),
                    }, solid: isCut || vis, hatch: isCut, "Connector"));
                    res.FlightCount++;
                    res.Trace.Add($"Flight seg{seg} {t}t/{risers}r end-on x[{b0:0},{b1:0}] z->{zTop:0} cut={isCut}");
                    if (vis || isCut)
                        for (int i = 1; i < risers; i++)
                        {
                            double ly = z + i * riser;
                            if (ly < zCap - 1)
                                res.DetailSegs.Add(new StairSeg(new Point3d(b0, ly, 0), new Point3d(b1, ly, 0)));
                        }
                    z = zTop;
                    if (fi == 0) AddFloorSlab(res, new Point3d(b0, 0, 0), -1, fl, slabT, isCut, vis);
                    if (last) AddFloorSlab(res, new Point3d(b1, z, 0), 1, fl, slabT, isCut, vis);
                    prevB0 = b0; prevB1 = b1; prevEndX = b1;
                }

                prevEndOn = !parallel;
            }

            res.TotalRise = z;
            double minX = double.MaxValue, maxX = double.MinValue;
            foreach (StairBoundary b in res.Boundaries)
                foreach (Point3d p in b.Pts) { if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X; }
            res.MinX = minX; res.MaxX = maxX;
            return res;
        }

        /// <summary>A horizontal platform slab (top y, underside y-depth) from x0 to x1, as ONE closed
        /// boundary polygon. <paramref name="hatch"/> = cut (AR-CONC); <paramref name="solid"/> = solid vs
        /// dashed outline for a beyond (un-hatched, bold) landing.</summary>
        private static void AddLandingSlab(FoldedResult res, double x0, double x1, double y, double depth,
                                           bool hatch, bool solid)
        {
            res.Boundaries.Add(new StairBoundary(new[]
            {
                new Point3d(x0, y, 0),         new Point3d(x1, y, 0),
                new Point3d(x1, y - depth, 0), new Point3d(x0, y - depth, 0),
            }, solid: solid, hatch: hatch, "Landing"));
        }

        private static void AddFloorSlab(FoldedResult res, Point3d at, int dir, double fl, double slabT,
                                         bool hatch, bool toward)
        {
            double x1 = at.X + fl * dir;
            res.Boundaries.Add(new StairBoundary(new[]
            {
                new Point3d(at.X, at.Y, 0), new Point3d(x1, at.Y, 0),
                new Point3d(x1, at.Y - slabT, 0), new Point3d(at.X, at.Y - slabT, 0),
            }, solid: hatch || toward, hatch: hatch, "Floor"));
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
