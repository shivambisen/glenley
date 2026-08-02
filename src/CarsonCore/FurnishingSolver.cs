using System;
using System.Collections.Generic;
using System.Linq;

namespace CarsonCore
{
    /// <summary>A template component already resolved to a concrete catalog entry (footprint + key),
    /// ready for the pure solver. The command builds these from a FurnishingTemplate via the
    /// preset-preference map, so the solver never touches AutoCAD or the catalog.</summary>
    public sealed class SolveItem
    {
        public string Role;
        public string TypeKey;
        public string Layer;
        public bool IsPreset;
        public PlacementRule Rule;
        public PlacementHint Hint;
        public int Priority = 1;
        public int Count = 1;          // 0 = fill
        public double Clearance;
        public double W;               // footprint width (local X), mm
        public double D;               // footprint depth (local Y), mm
        public bool FaceInto;
    }

    public sealed class SolveRequest
    {
        public List<Vec2> Boundary = new List<Vec2>();
        public List<Vec2[]> Obstacles = new List<Vec2[]>();
        public List<SolveItem> Items = new List<SolveItem>();
        public double GridGapX;
        public double GridGapY;
    }

    /// <summary>One solved placement (pure data; the command turns it into a ComponentRecord).</summary>
    public sealed class PlacedItem
    {
        public string Role;
        public string TypeKey;
        public string Layer;
        public bool IsPreset;
        public Vec2 Center;
        public double Rotation;
        public double W, D;
    }

    public sealed class SolveResult
    {
        public readonly List<PlacedItem> Placed = new List<PlacedItem>();
        public readonly List<string> Skipped = new List<string>();
    }

    /// <summary>
    /// Deterministic furnishing solver. Places template components inside a room boundary so that
    /// everything is CONTAINED and NOTHING overlaps obstacles (walls/columns/stairs/door-swings/
    /// other furniture) or each other, honouring per-rule snapping (AgainstWall / Corner / Centered
    /// / WallMounted / CounterRun / GridUnit / Perimeter) and clearances. High-priority items go
    /// first; whatever can't fit is returned in <see cref="SolveResult.Skipped"/> (never overlapped).
    /// Variants give alternate valid arrangements. Pure — no AutoCAD, no drawing.
    ///
    /// ORIENTATION CONTRACT (field fix — "toilet seats 180° rotated"): a component's local frame
    /// puts its BACK on the +Y side (bed pillows, sofa backrest, WC cistern, basin tap — see
    /// ComponentCatalog) and its front toward −Y. Every wall-based rule therefore rotates by the
    /// edge angle PLUS π, so +Y presses against the wall and the piece faces the room; the edge
    /// angle alone put every asymmetric symbol back-to-front.
    /// </summary>
    public static class FurnishingSolver
    {
        private const double DefaultGap = 75.0;   // breathing gap between items, mm
        // Wall-based placements stand 1 mm off the boundary: a knife-edge ON the boundary makes
        // strict containment tests flip on floating-point noise (sin π ≈ 1e-16 pushed corners
        // 1e-13 OUTSIDE, and the room re-sync then saw settled furniture as displaced forever).
        private const double WallGap = 1.0;
        public const int VariantCount = 3;

        private struct Edge { public Vec2 A, B, Dir, Normal; public double Len; }

        public static SolveResult Solve(SolveRequest req, int variant)
        {
            var result = new SolveResult();
            if (req.Boundary.Count < 3)
                return result;

            List<Vec2> poly = Geo2.ToCcw(req.Boundary);
            List<Edge> edges = Edges(poly);
            var occupied = new List<Vec2[]>(req.Obstacles);
            PlacedItem anchor = null;

            foreach (SolveItem item in req.Items.OrderBy(i => i.Priority))
            {
                if (item.W <= 0 || item.D <= 0)
                    continue;
                int target = item.Count == 0 ? 500 : item.Count;
                int placed = 0;

                foreach ((Vec2 center, double rot) in Candidates(item, poly, edges, variant, anchor, req.GridGapX, req.GridGapY))
                {
                    if (placed >= target)
                        break;
                    Vec2[] rect = Geo2.Rect(center, item.W / 2, item.D / 2, rot);
                    if (!Geo2.RectInside(rect, poly))
                        continue;
                    double clr = Math.Max(item.Clearance, DefaultGap);
                    Vec2[] inflated = Geo2.Rect(center, item.W / 2 + clr, item.D / 2 + clr, rot);
                    if (occupied.Any(o => Geo2.ConvexOverlap(inflated, o)))
                        continue;

                    occupied.Add(rect);
                    var pi = new PlacedItem
                    {
                        Role = item.Role, TypeKey = item.TypeKey, Layer = item.Layer, IsPreset = item.IsPreset,
                        Center = center, Rotation = rot, W = item.W, D = item.D,
                    };
                    result.Placed.Add(pi);
                    placed++;
                    if (item.Rule == PlacementRule.Centered)
                        anchor = pi; // chairs (Perimeter) arrange around the centred table
                }

                int needed = item.Count == 0 ? 1 : item.Count;
                if (placed < needed)
                    result.Skipped.Add(item.Count > 1 ? $"{item.Role} ({placed}/{item.Count})" : item.Role);
            }
            return result;
        }

        // ---- candidate generation per placement rule ----

        private static IEnumerable<(Vec2, double)> Candidates(SolveItem item, List<Vec2> poly,
            List<Edge> edges, int variant, PlacedItem anchor, double gapX, double gapY)
        {
            switch (item.Rule)
            {
                case PlacementRule.AgainstWall: return AgainstWall(item, edges, variant);
                case PlacementRule.WallMounted: return WallMounted(item, edges, variant);
                case PlacementRule.Corner: return Corner(item, poly);
                case PlacementRule.Centered: return Centered(item, poly, edges);
                case PlacementRule.CounterRun: return CounterRun(item, edges, variant);
                case PlacementRule.GridUnit:
                    return Grid(item, poly, Math.Max(gapX, item.Clearance), Math.Max(gapY, item.Clearance));
                case PlacementRule.Perimeter: return Perimeter(item, anchor, poly, edges, variant);
                default: return Grid(item, poly, item.Clearance, item.Clearance);
            }
        }

        private static IEnumerable<(Vec2, double)> AgainstWall(SolveItem item, List<Edge> edges, int variant)
        {
            foreach (Edge e in OrderEdges(edges, variant))
            {
                if (e.Len < item.W) continue;
                double rot = e.Dir.Angle + Math.PI;   // back (+Y) to the wall
                foreach (double t in SlideStops(e.Len, item.W, variant))
                {
                    Vec2 c = e.A + e.Dir * (t + item.W / 2) + e.Normal * (item.D / 2 + WallGap);
                    yield return (c, rot);
                }
            }
        }

        private static IEnumerable<(Vec2, double)> WallMounted(SolveItem item, List<Edge> edges, int variant)
        {
            foreach (Edge e in OrderEdges(edges, variant))
            {
                if (e.Len < item.W) continue;
                Vec2 c = e.A + e.Dir * (e.Len / 2) + e.Normal * (item.D / 2 + WallGap);
                yield return (c, e.Dir.Angle + Math.PI);   // back (+Y) to the wall
            }
        }

        private static IEnumerable<(Vec2, double)> CounterRun(SolveItem item, List<Edge> edges, int variant)
        {
            foreach (Edge e in OrderEdges(edges, variant))
            {
                int n = (int)Math.Floor(e.Len / item.W);
                double rot = e.Dir.Angle + Math.PI;   // back (+Y) to the wall
                for (int k = 0; k < n; k++)
                {
                    double t = k * item.W;
                    Vec2 c = e.A + e.Dir * (t + item.W / 2) + e.Normal * (item.D / 2 + WallGap);
                    yield return (c, rot);
                }
            }
        }

        private static IEnumerable<(Vec2, double)> Corner(SolveItem item, List<Vec2> poly)
        {
            int n = poly.Count;
            for (int i = 0; i < n; i++)
            {
                Vec2 v = poly[i];
                Vec2 dPrev = (poly[(i - 1 + n) % n] - v).Unit; // V -> previous
                Vec2 dNext = (poly[(i + 1) % n] - v).Unit;     // V -> next
                // convex interior corner (CCW): left turn
                double cross = dNext.X * dPrev.Y - dNext.Y * dPrev.X;
                if (cross <= 0) continue;
                Vec2 c = v + dNext * (item.W / 2 + WallGap) + dPrev * (item.D / 2 + WallGap);
                yield return (c, dNext.Angle + Math.PI);   // back (+Y) to the corner's near wall
            }
        }

        private static IEnumerable<(Vec2, double)> Centered(SolveItem item, List<Vec2> poly, List<Edge> edges)
        {
            if (item.Hint == PlacementHint.Centered || item.Hint == PlacementHint.WallMounted)
            {
                Vec2 ctr = Geo2.Centroid(poly);
                double pa = edges.OrderByDescending(e => e.Len).First().Dir.Angle;
                yield return (ctr, pa);
                yield return (ctr, pa + Math.PI / 2);
            }
            else // e.g. a bed: centred on the longest wall, headboard (+Y back) pressed to it
            {
                foreach (Edge e in edges.OrderByDescending(e => e.Len))
                {
                    if (e.Len < item.W) continue;
                    Vec2 c = e.A + e.Dir * (e.Len / 2) + e.Normal * (item.D / 2 + WallGap);
                    yield return (c, e.Dir.Angle + Math.PI);
                }
            }
        }

        private static IEnumerable<(Vec2, double)> Grid(SolveItem item, List<Vec2> poly, double gapX, double gapY)
        {
            Geo2.Bounds(poly, out Vec2 min, out Vec2 max);
            // +1 keeps the step strictly past the collision clearance (avoids the touch-test dropping
            // every other unit).
            double sx = item.W + Math.Max(gapX, DefaultGap) + 1.0;
            double sy = item.D + Math.Max(gapY, DefaultGap) + 1.0;
            for (double y = min.Y + item.D / 2; y <= max.Y - item.D / 2 + 1e-6; y += sy)
                for (double x = min.X + item.W / 2; x <= max.X - item.W / 2 + 1e-6; x += sx)
                    yield return (new Vec2(x, y), 0.0);
        }

        private static IEnumerable<(Vec2, double)> Perimeter(SolveItem item, PlacedItem anchor,
            List<Vec2> poly, List<Edge> edges, int variant)
        {
            if (anchor == null)
            {
                foreach (var c in Grid(item, poly, item.Clearance, item.Clearance))
                    yield return c;
                yield break;
            }
            double gap = Math.Max(item.Clearance, 120.0);
            double hx = anchor.W / 2 + gap + item.D / 2;
            double hy = anchor.D / 2 + gap + item.D / 2;
            int n = Math.Max(item.Count, 1);
            foreach (Vec2 p in SamplePerimeter(anchor.Center, hx, hy, anchor.Rotation, n, variant))
            {
                double face = (anchor.Center - p).Angle; // front (−Y) faces the table, back away
                yield return (p, face + Math.PI / 2);
            }
        }

        // ---- helpers ----

        private static List<Edge> Edges(List<Vec2> poly)
        {
            var list = new List<Edge>();
            for (int i = 0; i < poly.Count; i++)
            {
                Vec2 a = poly[i], b = poly[(i + 1) % poly.Count];
                Vec2 dir = (b - a).Unit;
                list.Add(new Edge { A = a, B = b, Dir = dir, Normal = dir.Perp, Len = (b - a).Length });
            }
            return list;
        }

        private static IEnumerable<Edge> OrderEdges(List<Edge> edges, int variant)
        {
            var sorted = edges.OrderByDescending(e => e.Len).ToList();
            if (sorted.Count == 0) return sorted;
            int shift = variant % sorted.Count;
            return sorted.Skip(shift).Concat(sorted.Take(shift));
        }

        private static IEnumerable<double> SlideStops(double len, double w, int variant)
        {
            double room = len - w;
            if (room < 0) yield break;
            yield return room / 2;            // centred first
            double step = Math.Max(w * 0.5, 200.0);
            var stops = new List<double>();
            for (double t = 0; t <= room + 1e-6; t += step)
                stops.Add(t);
            if (stops.Count == 0 || stops[stops.Count - 1] < room - 1e-6)
                stops.Add(room);
            if (variant % 2 == 1)
                stops.Reverse();              // slide from the other end
            foreach (double t in stops)
                yield return t;
        }

        private static IEnumerable<Vec2> SamplePerimeter(Vec2 center, double hx, double hy, double rot, int n, int variant)
        {
            Vec2[] corners = Geo2.Rect(center, hx, hy, rot);
            // perimeter length + cumulative
            double[] seg = new double[4];
            double total = 0;
            for (int i = 0; i < 4; i++) { seg[i] = (corners[(i + 1) % 4] - corners[i]).Length; total += seg[i]; }
            double offset = (variant % 2 == 1) ? total / (2 * n) : 0;
            for (int k = 0; k < n; k++)
            {
                double d = (offset + total * k / n) % total;
                for (int i = 0; i < 4; i++)
                {
                    if (d <= seg[i] || i == 3)
                    {
                        double f = seg[i] < 1e-9 ? 0 : d / seg[i];
                        yield return corners[i] + (corners[(i + 1) % 4] - corners[i]) * f;
                        break;
                    }
                    d -= seg[i];
                }
            }
        }
    }
}
