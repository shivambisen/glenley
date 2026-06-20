using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>One drawn line of a stair plan/section (Rail = a handrail line on the open side).</summary>
    public struct StairSeg
    {
        public Point3d A;
        public Point3d B;
        public bool Rail;
        public StairSeg(Point3d a, Point3d b, bool rail = false) { A = a; B = b; Rail = rail; }
    }

    /// <summary>
    /// Path-based stair geometry. A stair is a polyline path (one or more flights with landings at
    /// the turns); the N-1 treads of depth T are laid along it. Stringers follow the offset path
    /// (mitred at turns), tread lines cross at each going, a direction arrow runs up the path, and
    /// railings run along the open side(s). Returned as bare segments so the same code feeds both
    /// the live ghost (WorldDraw) and the committed geometry.
    /// </summary>
    public static class StairPath
    {
        public const double RailInset = 60.0; // handrail offset inside the flight edge

        /// <summary>Plan segments for a stair laid along <paramref name="path"/>.</summary>
        /// <param name="openSide">+1 / −1 = rail on that perpendicular side only; 0 = both sides.</param>
        public static List<StairSeg> Plan(IList<Point3d> path, double going, double width,
                                          int totalTreads, int openSide)
        {
            var segs = new List<StairSeg>();
            if (path == null || path.Count < 2 || going <= 0 || width <= 0)
                return segs;

            double half = width / 2.0;
            Point3d[] left = WallBuilder.VertexOffsets(path, half);
            Point3d[] right = WallBuilder.VertexOffsets(path, -half);
            int n = path.Count;

            // Stringers (both edges) + end caps.
            for (int i = 0; i < n - 1; i++)
            {
                segs.Add(new StairSeg(left[i], left[i + 1]));
                segs.Add(new StairSeg(right[i], right[i + 1]));
            }
            segs.Add(new StairSeg(left[0], right[0]));
            segs.Add(new StairSeg(left[n - 1], right[n - 1]));

            // Tread lines at each going boundary that has been "filled" so far.
            double total = WallBuilder.TotalLength(path);
            int placed = Math.Min(totalTreads, (int)Math.Floor(total / going + 1e-6));
            for (int i = 1; i < placed; i++)
            {
                if (WallBuilder.PointAtDist(path, i * going, out Point3d c, out Vector3d d))
                {
                    var perp = new Vector3d(-d.Y, d.X, 0);
                    segs.Add(new StairSeg(c + perp * half, c - perp * half));
                }
            }

            // Direction arrow up the centerline.
            AddArrow(segs, path, Math.Min(total, Math.Max(placed, 1) * going), going);

            // Railings on the open side(s), just inside the flight edge.
            double railOff = Math.Max(half - RailInset, half * 0.5);
            if (openSide >= 0)
                AddRail(segs, WallBuilder.VertexOffsets(path, railOff), n);
            if (openSide <= 0)
                AddRail(segs, WallBuilder.VertexOffsets(path, -railOff), n);

            return segs;
        }

        /// <summary>Stepped riser/tread section profile (world frame at <paramref name="origin"/>, +X run, +Y up).</summary>
        public static List<StairSeg> Section(Point3d origin, int risers, double riser, double going,
                                             int landingAfter, double landingLen)
        {
            var segs = new List<StairSeg>();
            double x = 0;
            Point3d prev = origin;
            for (int i = 1; i <= risers; i++)
            {
                Point3d riserTop = new Point3d(origin.X + x, origin.Y + i * riser, 0);
                segs.Add(new StairSeg(prev, riserTop));
                prev = riserTop;
                if (i < risers)
                {
                    double step = (landingAfter > 0 && i == landingAfter) ? landingLen : going;
                    x += step;
                    Point3d treadEnd = new Point3d(origin.X + x, origin.Y + i * riser, 0);
                    segs.Add(new StairSeg(prev, treadEnd));
                    prev = treadEnd;
                }
            }
            segs.Add(new StairSeg(origin, new Point3d(origin.X + x, origin.Y, 0)));            // ground
            segs.Add(new StairSeg(origin, new Point3d(origin.X + x, origin.Y + risers * riser, 0))); // underside
            return segs;
        }

        /// <summary>Centre-of-tread points (world) + numbers, for CCSTAIRNUM.</summary>
        public static List<(Point3d Pos, int Num)> TreadCenters(IList<Point3d> path, double going, int totalTreads)
        {
            var list = new List<(Point3d, int)>();
            if (path == null || path.Count < 2)
                return list;
            for (int i = 1; i <= totalTreads; i++)
            {
                if (WallBuilder.PointAtDist(path, (i - 0.5) * going, out Point3d c, out _))
                    list.Add((c, i));
            }
            return list;
        }

        private static void AddArrow(List<StairSeg> segs, IList<Point3d> path, double endDist, double going)
        {
            if (!WallBuilder.PointAtDist(path, Math.Min(going * 0.5, endDist), out Point3d start, out _))
                return;
            if (!WallBuilder.PointAtDist(path, Math.Max(endDist - going * 0.5, going * 0.5), out Point3d tip, out Vector3d dir))
                return;
            segs.Add(new StairSeg(start, tip)); // shaft (straight indicator)
            if (dir.Length < 1e-6) return;
            var perp = new Vector3d(-dir.Y, dir.X, 0);
            double h = 150, w = 80;
            segs.Add(new StairSeg(tip, tip - dir * h + perp * w));
            segs.Add(new StairSeg(tip, tip - dir * h - perp * w));
        }

        private static void AddRail(List<StairSeg> segs, Point3d[] rail, int n)
        {
            for (int i = 0; i < n - 1; i++)
                segs.Add(new StairSeg(rail[i], rail[i + 1], true));
        }
    }
}
