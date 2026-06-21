using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// How a furnishing component prefers to be placed in a room. Consumed by the Stage-11
    /// arrangement engine; declared on every component (procedural or learned preset).
    /// </summary>
    public enum PlacementHint
    {
        Free,         // no preference (chair, loose item)
        AgainstWall,  // back to a wall (bed, sofa, wardrobe, counter)
        Corner,       // tucked into a corner (corner shower)
        Centered,     // centred in the room / on a wall (dining + conference table)
        WallMounted,  // thin element on a wall face (TV, overhead cabinet, mirror)
        GridUnit,     // tiled in an array with clearances (parking stall, solar panel)
    }

    /// <summary>A component's real-world plan footprint: Width along its local X, Depth along Y (mm).</summary>
    public readonly struct Footprint
    {
        public double Width { get; }   // local X (mm)
        public double Depth { get; }   // local Y (mm)
        public Footprint(double width, double depth) { Width = width; Depth = depth; }
        public double Area => Width * Depth;
    }

    /// <summary>
    /// A furniture / fixture component in the Type Catalog. It is an <see cref="IObjectType"/> like
    /// doors and windows — its <see cref="IObjectType.Family"/> IS its generic <see cref="Role"/>
    /// (e.g. "wc", "bed-double", "sofa"), so the same role's procedural symbol and any learned
    /// preset blocks live in one swap group. Unlike apertures, a component is free-standing: it
    /// carries a measured <see cref="Footprint"/> for collision and a <see cref="Hint"/> for the
    /// arrangement engine, and is drawn in its own LOCAL frame (origin at footprint centre, +X =
    /// Width, +Y = Depth) — the placing block reference applies the world position and rotation.
    /// </summary>
    public interface IComponentType : IObjectType
    {
        /// <summary>Generic role used by preset-preference routing. Equals <see cref="IObjectType.Family"/>.</summary>
        string Role { get; }
        Footprint Footprint { get; }
        PlacementHint Hint { get; }
        bool IsPreset { get; }       // true = learned preset block; false = procedural symbol
        string FurnitureLayer { get; }
    }

    /// <summary>
    /// Local-frame drawing surface for a component symbol. All coordinates are in the component's
    /// own millimetre frame, centred at the origin and spanning [-HW..HW] × [-HD..HD]. A concrete
    /// pen renders the same symbol either into AutoCAD (<see cref="AcadPen"/>) or into a GDI+
    /// preview (<see cref="PreviewPen"/>), so one symbol definition drives both.
    /// </summary>
    public abstract class ComponentPen
    {
        public double W { get; }
        public double D { get; }
        public double HW => W / 2.0;
        public double HD => D / 2.0;

        protected ComponentPen(Footprint f) { W = f.Width; D = f.Depth; }

        public abstract void Line(double x0, double y0, double x1, double y1);
        public abstract void Circle(double cx, double cy, double r);
        public abstract void Arc(double cx, double cy, double r, double a0, double a1);
        public abstract void Oval(double cx, double cy, double rx, double ry);
        public abstract void Poly(bool closed, params (double x, double y)[] pts);

        public virtual void Rect(double x0, double y0, double x1, double y1)
            => Poly(true, (x0, y0), (x1, y0), (x1, y1), (x0, y1));

        /// <summary>The footprint rectangle.</summary>
        public void Outline() => Rect(-HW, -HD, HW, HD);

        /// <summary>A rectangle inset by <paramref name="m"/> on all sides from the footprint.</summary>
        public void InsetRect(double m) => Rect(-HW + m, -HD + m, HW - m, HD - m);
    }

    /// <summary>A <see cref="ComponentPen"/> that appends real AutoCAD geometry on layer "0".</summary>
    public sealed class AcadPen : ComponentPen
    {
        private readonly Transaction tr;
        private readonly BlockTableRecord btr;

        public AcadPen(Transaction tr, BlockTableRecord btr, Footprint f) : base(f)
        {
            this.tr = tr;
            this.btr = btr;
        }

        private void Add(Entity e)
        {
            e.Layer = "0";
            btr.AppendEntity(e);
            tr.AddNewlyCreatedDBObject(e, true);
        }

        public override void Line(double x0, double y0, double x1, double y1)
            => Add(new Line(new Point3d(x0, y0, 0), new Point3d(x1, y1, 0)));

        public override void Rect(double x0, double y0, double x1, double y1)
        {
            var pl = new Polyline();
            pl.AddVertexAt(0, new Point2d(x0, y0), 0, 0, 0);
            pl.AddVertexAt(1, new Point2d(x1, y0), 0, 0, 0);
            pl.AddVertexAt(2, new Point2d(x1, y1), 0, 0, 0);
            pl.AddVertexAt(3, new Point2d(x0, y1), 0, 0, 0);
            pl.Closed = true;
            Add(pl);
        }

        public override void Circle(double cx, double cy, double r)
        {
            if (r > 0)
                Add(new Circle(new Point3d(cx, cy, 0), Vector3d.ZAxis, r));
        }

        public override void Arc(double cx, double cy, double r, double a0, double a1)
        {
            if (r > 0)
                Add(new Arc(new Point3d(cx, cy, 0), r, a0, a1));
        }

        public override void Oval(double cx, double cy, double rx, double ry)
        {
            if (rx <= 0 || ry <= 0)
                return;
            double major = Math.Max(rx, ry), minor = Math.Min(rx, ry);
            Vector3d axis = (rx >= ry ? Vector3d.XAxis : Vector3d.YAxis) * major;
            Add(new Ellipse(new Point3d(cx, cy, 0), Vector3d.ZAxis, axis, minor / major, 0, 2 * Math.PI));
        }

        public override void Poly(bool closed, params (double x, double y)[] pts)
        {
            var pl = new Polyline();
            for (int i = 0; i < pts.Length; i++)
                pl.AddVertexAt(i, new Point2d(pts[i].x, pts[i].y), 0, 0, 0);
            pl.Closed = closed;
            Add(pl);
        }
    }

    /// <summary>
    /// A procedural component: a fixed real-world footprint plus a plan symbol drawn by a small
    /// delegate. New components are added as registrations (data), not new classes.
    /// </summary>
    public sealed class ProceduralComponent : IComponentType
    {
        public const string ProcKey = "procedural";

        public string Family { get; }
        public string Key => ProcKey;
        public string Display { get; }
        public string Role => Family;
        public Footprint Footprint { get; }
        public PlacementHint Hint { get; }
        public bool IsPreset => false;
        public string FurnitureLayer { get; }

        private readonly Action<ComponentPen> draw;

        public ProceduralComponent(string family, string display, double width, double depth,
                                   PlacementHint hint, string layer, Action<ComponentPen> draw)
        {
            Family = family;
            Display = display;
            Footprint = new Footprint(width, depth);
            Hint = hint;
            FurnitureLayer = layer;
            this.draw = draw;
        }

        // Components are drawn into an anonymous block in their LOCAL frame, so the ObjectParams
        // transform is unused — the placing block reference positions and rotates the symbol.
        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms)
            => draw(new AcadPen(tr, ms, Footprint));

        /// <summary>Render the symbol to any pen (used by the preview).</summary>
        public void Paint(ComponentPen pen) => draw(pen);
    }

    /// <summary>Free functions over components (footprint geometry for the solver).</summary>
    public static class Components
    {
        public const string DefaultLayer = "A-FURN";

        /// <summary>True if the catalog entry is a component (vs. a door/window/stair type).</summary>
        public static bool Is(IObjectType t) => t is IComponentType;

        /// <summary>
        /// The four world corners of a component's footprint placed at <paramref name="pos"/> with
        /// rotation <paramref name="rot"/> (radians). Order: −X−Y, +X−Y, +X+Y, −X+Y. Used by the
        /// arrangement engine for containment + anti-collision.
        /// </summary>
        public static Point3d[] FootprintCorners(IComponentType t, Point3d pos, double rot, double scale = 1.0)
        {
            if (scale <= 0) scale = 1.0;
            double hw = t.Footprint.Width * scale / 2.0, hd = t.Footprint.Depth * scale / 2.0;
            double c = Math.Cos(rot), s = Math.Sin(rot);
            Point3d Map(double x, double y) => new Point3d(pos.X + x * c - y * s, pos.Y + x * s + y * c, 0);
            return new[] { Map(-hw, -hd), Map(hw, -hd), Map(hw, hd), Map(-hw, hd) };
        }
    }
}
