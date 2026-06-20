using System;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Shared procedural-symbol primitives for door/window/stair types. Everything works in the
    /// opening's local frame (along / across the wall) so symbols are correct at any wall angle.
    /// </summary>
    internal static class Sym
    {
        public static void Line(ObjectParams p, Transaction tr, BlockTableRecord ms, Point3d a, Point3d b)
        {
            p.Add(tr, ms, new Line(a, b));
        }

        /// <summary>Reveal lines closing the opening at both jambs (across the wall).</summary>
        public static void Jambs(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Line(p, tr, ms, p.At(-p.Half, -p.HalfWall), p.At(-p.Half, p.HalfWall));
            Line(p, tr, ms, p.At(p.Half, -p.HalfWall), p.At(p.Half, p.HalfWall));
        }

        /// <summary>The two wall faces drawn across the opening (used by windows).</summary>
        public static void Faces(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Line(p, tr, ms, p.At(-p.Half, -p.HalfWall), p.At(p.Half, -p.HalfWall));
            Line(p, tr, ms, p.At(-p.Half, p.HalfWall), p.At(p.Half, p.HalfWall));
        }

        /// <summary>Two glazing lines inset 1/6 of the wall thickness from the centre.</summary>
        public static void Glazing(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            double g = p.WallWidth / 6.0;
            Line(p, tr, ms, p.At(-p.Half, -g), p.At(p.Half, -g));
            Line(p, tr, ms, p.At(-p.Half, g), p.At(p.Half, g));
        }

        /// <summary>A closed rectangle in the local frame (along0..along1, across0..across1).</summary>
        public static void Rect(ObjectParams p, Transaction tr, BlockTableRecord ms,
                                double a0, double a1, double c0, double c1)
        {
            var pl = new Polyline();
            pl.AddVertexAt(0, Flat(p.At(a0, c0)), 0, 0, 0);
            pl.AddVertexAt(1, Flat(p.At(a1, c0)), 0, 0, 0);
            pl.AddVertexAt(2, Flat(p.At(a1, c1)), 0, 0, 0);
            pl.AddVertexAt(3, Flat(p.At(a0, c1)), 0, 0, 0);
            pl.Closed = true;
            p.Add(tr, ms, pl);
        }

        /// <summary>An open polyline through local-frame (along, across) points.</summary>
        public static void Poly(ObjectParams p, Transaction tr, BlockTableRecord ms, (double a, double c)[] pts)
        {
            var pl = new Polyline();
            for (int i = 0; i < pts.Length; i++)
                pl.AddVertexAt(i, Flat(p.At(pts[i].a, pts[i].c)), 0, 0, 0);
            p.Add(tr, ms, pl);
        }

        /// <summary>A door/casement leaf line + its quarter swing arc, hinged at <paramref name="hinge"/>.</summary>
        public static void Leaf(ObjectParams p, Transaction tr, BlockTableRecord ms,
                                Point3d hinge, Point3d freeJamb, double leafLen)
        {
            Vector3d toFree = (freeJamb - hinge).GetNormal();
            Point3d openTip = hinge + p.SwingDir * leafLen;
            Point3d closedTip = hinge + toFree * leafLen;
            Line(p, tr, ms, hinge, openTip);           // leaf shown open at 90°
            p.Add(tr, ms, MinorArc(hinge, leafLen, closedTip, openTip)); // swing arc
        }

        /// <summary>Arc covering the minor (≤180°) sweep between two points on a circle.</summary>
        public static Arc MinorArc(Point3d c, double r, Point3d a, Point3d b)
        {
            double a1 = Math.Atan2(a.Y - c.Y, a.X - c.X);
            double a2 = Math.Atan2(b.Y - c.Y, b.X - c.X);
            double delta = a2 - a1;
            while (delta <= -Math.PI) delta += 2 * Math.PI;
            while (delta > Math.PI) delta -= 2 * Math.PI;
            return delta >= 0 ? new Arc(c, r, a1, a2) : new Arc(c, r, a2, a1);
        }

        private static Point2d Flat(Point3d q) => new Point2d(q.X, q.Y);
    }
}
