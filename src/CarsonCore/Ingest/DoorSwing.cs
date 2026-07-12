using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Deterministic door-swing resolution: which jamb the leaf hinges on and which side of the
    /// wall it opens toward, expressed as the <see cref="OpeningRecord.Hand"/> code
    /// (bit0 = hinge at the +Along jamb, bit1 = swing to −Across; see <see cref="ObjectParams"/>).
    ///
    /// Ingest used to hard-code Hand = 0, so every imported leaf hinged at the same jamb and opened
    /// to the same side — half of them into a wall or out of the building. This resolves the swing
    /// the way a drafter reads it: a leaf ALWAYS opens INTO a room, and hinges next to the nearest
    /// perpendicular wall so it folds back against it. An explicit read of the drawing (the AI's
    /// hinge/swing points, or a single-line swing arc) only DISAMBIGUATES what the geometry leaves
    /// open — the "opens into a room" rule is enforced regardless. Pure over points (no database) so
    /// it is headless-eval-testable.
    /// </summary>
    internal static class DoorSwing
    {
        /// <param name="center">opening centre on the host centerline (world mm)</param>
        /// <param name="along">unit vector along the host wall</param>
        /// <param name="across">unit vector across the wall (Along rotated +90°)</param>
        /// <param name="width">opening width</param>
        /// <param name="swingHint">a point on the side the leaf opens toward, or null</param>
        /// <param name="hingeHint">the hinge/pivot point, or null</param>
        /// <param name="rooms">accepted room boundary polygons (world mm) to find the interior side</param>
        /// <param name="perpCorners">wall corners near the opening to pick the fold-against jamb</param>
        internal static int Resolve(
            Point3d center, Vector3d along, Vector3d across, double width,
            Point3d? swingHint, Point3d? hingeHint,
            IEnumerable<IList<Point3d>> rooms, IEnumerable<Point3d> perpCorners)
        {
            along = Flat(along);
            if (along.Length < 1e-9) along = Vector3d.XAxis;
            along = along.GetNormal();
            across = Flat(across);
            if (across.Length < 1e-9) across = new Vector3d(-along.Y, along.X, 0);
            across = across.GetNormal();

            double half = Math.Max(width, 1.0) / 2.0;
            Point3d jambA = center - along * half;   // −Along jamb
            Point3d jambB = center + along * half;   // +Along jamb

            // ---- swing side: the Across direction that opens INTO a room ----
            int side = 0;   // +1 = +Across, −1 = −Across, 0 = undecided
            if (swingHint is Point3d sh)
                side = Math.Sign((Flat(sh - center)).DotProduct(across));
            if (side == 0)
                side = InteriorSide(center, across, width, rooms);
            bool swingMinus = side < 0;   // bit1 set when the leaf opens to −Across

            // ---- hinge jamb: fold the open leaf against the nearest perpendicular wall ----
            bool hingeB;   // true = hinge at the +Along jamb
            if (hingeHint is Point3d hh)
                hingeB = hh.DistanceTo(jambB) < hh.DistanceTo(jambA);
            else
                hingeB = HingeAtB(jambA, jambB, perpCorners);

            return (hingeB ? 1 : 0) | (swingMinus ? 2 : 0);
        }

        /// <summary>Which side of the wall (across ±) is interior: the side that lands inside a room.
        /// For an interior partition (rooms both sides) the leaf opens into the LARGER room. When no
        /// room is recognized either side, open toward where the plan's rooms mostly lie.</summary>
        private static int InteriorSide(Point3d center, Vector3d across, double width,
                                        IEnumerable<IList<Point3d>> rooms)
        {
            double probe = Math.Max(width, 300.0) * 0.75 + 300.0;
            Point3d pPlus = center + across * probe, pMinus = center - across * probe;
            double areaPlus = 0, areaMinus = 0;

            var list = (rooms ?? Enumerable.Empty<IList<Point3d>>())
                .Where(r => r != null && r.Count >= 3).ToList();
            foreach (IList<Point3d> poly in list)
            {
                double a = RoomGeometry.Area(poly);
                if (RoomGeometry.Contains(poly, pPlus)) areaPlus = Math.Max(areaPlus, a);
                if (RoomGeometry.Contains(poly, pMinus)) areaMinus = Math.Max(areaMinus, a);
            }
            if (areaPlus > 0 || areaMinus > 0)
                return areaPlus >= areaMinus ? +1 : -1;

            if (list.Count > 0)
            {
                double cx = 0, cy = 0;
                foreach (IList<Point3d> poly in list)
                { Point3d c = RoomGeometry.Centroid(poly); cx += c.X; cy += c.Y; }
                var mid = new Point3d(cx / list.Count, cy / list.Count, 0);
                return (Flat(mid - center)).DotProduct(across) >= 0 ? +1 : -1;
            }
            return +1;   // nothing to go on — a stable default (the AI hint usually decides real doors)
        }

        /// <summary>Hinge at the +Along jamb when it sits nearer a perpendicular wall corner.</summary>
        private static bool HingeAtB(Point3d jambA, Point3d jambB, IEnumerable<Point3d> perpCorners)
        {
            double bestA = double.MaxValue, bestB = double.MaxValue;
            foreach (Point3d p in perpCorners ?? Enumerable.Empty<Point3d>())
            {
                bestA = Math.Min(bestA, p.DistanceTo(jambA));
                bestB = Math.Min(bestB, p.DistanceTo(jambB));
            }
            if (bestA == double.MaxValue)
                return false;   // no corners — hinge at jamb A (bit0 = 0)
            return bestB < bestA;
        }

        private static Vector3d Flat(Vector3d v) => new Vector3d(v.X, v.Y, 0);
    }
}
