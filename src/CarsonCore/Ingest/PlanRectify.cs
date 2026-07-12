using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Stage-23 dimension-driven rectifier: a hand-drawn/OCR'd plan is skewed and its spans wobble,
    /// but the PRINTED dimensions are the drafter's intent — so the printed numbers must WIN over
    /// the traced pixels (the user's rule: "prioritise the room dimensions given in the drawing").
    ///
    /// A rectilinear plan decouples per axis, which makes this tractable and deterministic: cluster
    /// the wall-endpoint coordinates on each axis into grid LINES (this alone squares the skew and
    /// merges wobbly near-coincident nodes), then treat each printed dimension as a 1-D constraint
    /// "the distance between these two grid lines is L" and solve the grid-line positions to satisfy
    /// them — single-bay dimensions pin one gap, overall dimensions scale the rest, and a dimension
    /// that contradicts an already-pinned span is FLAGGED (never silently forced). The result is a
    /// pair of per-axis coordinate remaps installed on the shared <see cref="ImagePlan.PxMap"/>, so
    /// walls, rooms, openings, columns and labels all move onto the same true-size grid together.
    ///
    /// Pure over points — no database — so the whole solve is headless-eval-testable.
    /// </summary>
    internal static class PlanRectify
    {
        internal sealed class Result
        {
            public Func<double, double> RemapX = x => x;
            public Func<double, double> RemapY = y => y;
            public List<string> Notes = new List<string>();
        }

        internal const double DefaultGridTolMm = 200.0;

        /// <summary>Build the per-axis remaps from the wall centerlines (world mm) and the printed
        /// dimensions (world-mm endpoints + real length).</summary>
        internal static Result Solve(
            List<(Point3d A, Point3d B)> walls,
            List<(Point3d P0, Point3d P1, double Mm)> dims,
            double gridTolMm = DefaultGridTolMm)
        {
            var res = new Result();
            if (walls == null || walls.Count == 0)
                return res;

            var xs = new List<double>();
            var ys = new List<double>();
            foreach ((Point3d a, Point3d b) in walls)
            {
                xs.Add(a.X); xs.Add(b.X);
                ys.Add(a.Y); ys.Add(b.Y);
            }
            double[] repX = Cluster(xs, gridTolMm);
            double[] repY = Cluster(ys, gridTolMm);

            var dimList = dims ?? new List<(Point3d, Point3d, double)>();
            int appliedX = 0, appliedY = 0;
            var conflicts = new List<string>();
            double[] tgtX = SolveAxis(repX, AxisDims(dimList, gridTolMm, xAxis: true, repX),
                                      gridTolMm, ref appliedX, conflicts);
            double[] tgtY = SolveAxis(repY, AxisDims(dimList, gridTolMm, xAxis: false, repY),
                                      gridTolMm, ref appliedY, conflicts);

            res.RemapX = MakeRemap(repX, tgtX, gridTolMm);
            res.RemapY = MakeRemap(repY, tgtY, gridTolMm);

            int applied = appliedX + appliedY;
            if (applied > 0)
                res.Notes.Add($"printed dimensions drive the geometry: {applied} span(s) set to their " +
                              "printed length; the plan was squared to a rectilinear grid");
            else
                res.Notes.Add("the plan was squared to a rectilinear grid (no usable printed dimension " +
                              "to set the spans)");
            foreach (string cf in conflicts.Take(4))
                res.Notes.Add("DIMENSION CONFLICT: " + cf);
            return res;
        }

        // ---- 1-D clustering: endpoint coords within gridTol collapse to one grid line ----

        private static double[] Cluster(List<double> vals, double tol)
        {
            if (vals.Count == 0)
                return new double[0];
            vals.Sort();
            var reps = new List<double>();
            double sum = vals[0];
            int count = 1;
            double last = vals[0];
            for (int i = 1; i < vals.Count; i++)
            {
                if (vals[i] - last <= tol)
                {
                    sum += vals[i]; count++;
                }
                else
                {
                    reps.Add(sum / count);
                    sum = vals[i]; count = 1;
                }
                last = vals[i];
            }
            reps.Add(sum / count);
            return reps.ToArray();
        }

        // ---- per-axis dimension constraints ----

        private struct AxisDim { public int Lo, Hi; public double Mm; }

        /// <summary>Dimensions whose measured axis is this one, mapped to the grid indices they span.
        /// A dimension is X-axis when its span is more horizontal than vertical. Endpoints must land
        /// on a grid line (within 2·tol) and bracket at least one gap.</summary>
        private static List<AxisDim> AxisDims(List<(Point3d P0, Point3d P1, double Mm)> dims,
                                              double tol, bool xAxis, double[] reps)
        {
            var outList = new List<AxisDim>();
            if (reps.Length < 2)
                return outList;
            foreach ((Point3d p0, Point3d p1, double mm) in dims)
            {
                if (mm <= 0)
                    continue;
                double dx = Math.Abs(p1.X - p0.X), dy = Math.Abs(p1.Y - p0.Y);
                bool isX = dx >= dy;
                if (isX != xAxis)
                    continue;
                double c0 = xAxis ? p0.X : p0.Y;
                double c1 = xAxis ? p1.X : p1.Y;
                int i0 = NearestRep(reps, c0, tol * 2);
                int i1 = NearestRep(reps, c1, tol * 2);
                if (i0 < 0 || i1 < 0 || i0 == i1)
                    continue;
                outList.Add(new AxisDim { Lo = Math.Min(i0, i1), Hi = Math.Max(i0, i1), Mm = mm });
            }
            return outList;
        }

        /// <summary>Solve the grid-line targets on one axis. Single-bay dimensions pin their gap
        /// first (most reliable); wider dimensions then scale the still-free gaps in their range to
        /// hit the printed total. A dimension whose range is already fully pinned and disagrees is a
        /// conflict — reported, not forced. Anchored at the first grid line.</summary>
        private static double[] SolveAxis(double[] reps, List<AxisDim> dims, double tol,
                                          ref int applied, List<string> conflicts)
        {
            int n = reps.Length;
            if (n < 2)
                return (double[])reps.Clone();

            var gap = new double[n - 1];
            var fixedGap = new bool[n - 1];
            for (int k = 0; k < n - 1; k++)
                gap[k] = reps[k + 1] - reps[k];

            foreach (AxisDim d in dims.OrderBy(d => d.Hi - d.Lo).ThenBy(d => d.Mm))
            {
                var idx = Enumerable.Range(d.Lo, d.Hi - d.Lo).ToList();
                var free = idx.Where(k => !fixedGap[k]).ToList();
                double sumFixed = idx.Where(k => fixedGap[k]).Sum(k => gap[k]);

                if (free.Count == 0)
                {
                    double total = idx.Sum(k => gap[k]);
                    if (Math.Abs(total - d.Mm) > Math.Max(20.0, d.Mm * 0.03))
                        conflicts.Add($"printed {d.Mm:0} mm span disagrees with the drawn {total:0} mm " +
                                      "(already fixed by another dimension) — kept as fixed");
                    continue;
                }

                double needed = d.Mm - sumFixed;
                if (needed <= 1.0)
                {
                    conflicts.Add($"printed {d.Mm:0} mm span is smaller than its fixed neighbours " +
                                  $"({sumFixed:0} mm) — cannot fit, kept as drawn");
                    continue;
                }

                double sumFree = free.Sum(k => gap[k]);
                if (sumFree <= 1e-6)
                    foreach (int k in free) gap[k] = needed / free.Count;
                else
                {
                    double factor = needed / sumFree;
                    foreach (int k in free) gap[k] *= factor;
                }
                foreach (int k in free) fixedGap[k] = true;
                applied++;
            }

            var tgt = new double[n];
            tgt[0] = reps[0];
            for (int k = 0; k < n - 1; k++)
                tgt[k + 1] = tgt[k] + gap[k];
            return tgt;
        }

        // ---- the remap: snap grid points, interpolate the rest ----

        private static Func<double, double> MakeRemap(double[] reps, double[] tgt, double tol)
        {
            if (reps.Length == 0)
                return v => v;
            if (reps.Length == 1)
            {
                double shift = tgt[0] - reps[0];
                return v => v + shift;
            }
            return v =>
            {
                int k = NearestRep(reps, v, double.MaxValue);
                if (Math.Abs(v - reps[k]) <= tol)
                    return tgt[k];   // a grid point (wall endpoint, on-grid opening) snaps exactly
                // between (or beyond) grid lines: piecewise-linear so mid-bay labels/points ride along
                if (v <= reps[0])
                    return tgt[0] + (v - reps[0]) * Slope(reps, tgt, 0);
                if (v >= reps[reps.Length - 1])
                    return tgt[tgt.Length - 1] + (v - reps[reps.Length - 1]) * Slope(reps, tgt, reps.Length - 2);
                for (int i = 0; i < reps.Length - 1; i++)
                    if (v >= reps[i] && v <= reps[i + 1])
                    {
                        double f = (v - reps[i]) / (reps[i + 1] - reps[i]);
                        return tgt[i] + f * (tgt[i + 1] - tgt[i]);
                    }
                return v;
            };
        }

        private static double Slope(double[] reps, double[] tgt, int k)
        {
            double d = reps[k + 1] - reps[k];
            return Math.Abs(d) < 1e-9 ? 1.0 : (tgt[k + 1] - tgt[k]) / d;
        }

        private static int NearestRep(double[] reps, double v, double maxDist)
        {
            int best = -1;
            double bd = maxDist;
            for (int i = 0; i < reps.Length; i++)
            {
                double d = Math.Abs(reps[i] - v);
                if (d <= bd) { bd = d; best = i; }
            }
            return best;
        }
    }
}
