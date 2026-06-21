using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    /// <summary>A <see cref="ComponentPen"/> that collects the symbol as polylines (curves sampled)
    /// in the local mm frame, for GDI+ preview rendering.</summary>
    public sealed class PreviewPen : ComponentPen
    {
        public readonly List<(double x, double y)[]> Polylines = new List<(double, double)[]>();

        public PreviewPen(Footprint f) : base(f) { }

        public override void Line(double x0, double y0, double x1, double y1)
            => Polylines.Add(new[] { (x0, y0), (x1, y1) });

        public override void Circle(double cx, double cy, double r) => Sample(cx, cy, r, r, 0, 2 * Math.PI);
        public override void Oval(double cx, double cy, double rx, double ry) => Sample(cx, cy, rx, ry, 0, 2 * Math.PI);
        public override void Arc(double cx, double cy, double r, double a0, double a1) => Sample(cx, cy, r, r, a0, a1);

        public override void Poly(bool closed, params (double x, double y)[] pts)
        {
            if (pts == null || pts.Length == 0)
                return;
            if (closed && pts.Length > 2)
            {
                var loop = new (double, double)[pts.Length + 1];
                Array.Copy(pts, loop, pts.Length);
                loop[pts.Length] = pts[0];
                Polylines.Add(loop);
            }
            else
            {
                Polylines.Add(pts);
            }
        }

        private void Sample(double cx, double cy, double rx, double ry, double a0, double a1)
        {
            if (rx <= 0 || ry <= 0)
                return;
            const int N = 32;
            var pts = new (double, double)[N + 1];
            for (int i = 0; i <= N; i++)
            {
                double a = a0 + (a1 - a0) * i / N;
                pts[i] = (cx + rx * Math.Cos(a), cy + ry * Math.Sin(a));
            }
            Polylines.Add(pts);
        }
    }

    /// <summary>A component's plan symbol captured as polylines + its footprint, for the editor preview.</summary>
    public sealed class ComponentPreview
    {
        private readonly List<(double x, double y)[]> shapes;
        public double W { get; }
        public double D { get; }

        /// <summary>The captured symbol as local-frame polylines (used to build the furnish ghost).</summary>
        public IReadOnlyList<(double x, double y)[]> Shapes => shapes;

        private ComponentPreview(List<(double, double)[]> shapes, double w, double d)
        {
            this.shapes = shapes;
            W = w;
            D = d;
        }

        /// <summary>Capture a catalog type's symbol (procedural geometry, or a preset block's curves).</summary>
        public static ComponentPreview For(IComponentType t, Transaction tr, Database db)
        {
            var pen = new PreviewPen(t.Footprint);
            if (t is ProceduralComponent pc) pc.Paint(pen);
            else if (t is PresetBlockType pb) pb.PaintFrom(tr, db, pen);
            else pen.Outline();
            return new ComponentPreview(pen.Polylines, t.Footprint.Width, t.Footprint.Depth);
        }

        /// <summary>Draw the symbol fitted (with margin) into a GDI+ surface.</summary>
        public void Draw(Graphics g, int width, int height)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.White);
            double bw = Math.Max(W, 1), bh = Math.Max(D, 1);
            double m = 14;
            double sc = Math.Min((width - 2 * m) / bw, (height - 2 * m) / bh);
            if (sc <= 0 || double.IsInfinity(sc))
                return;

            PointF P(double x, double y) => new PointF((float)(width / 2.0 + x * sc), (float)(height / 2.0 - y * sc));

            // footprint guide (dashed grey) then the symbol (black)
            using (var guide = new Pen(Color.FromArgb(210, 210, 210), 1f) { DashStyle = DashStyle.Dash })
                g.DrawRectangle(guide, P(-bw / 2, bh / 2).X, P(-bw / 2, bh / 2).Y, (float)(bw * sc), (float)(bh * sc));

            using (var pen = new Pen(Color.Black, 1.4f))
            {
                foreach (var poly in shapes)
                {
                    if (poly.Length < 2)
                        continue;
                    var pf = new PointF[poly.Length];
                    for (int i = 0; i < poly.Length; i++)
                        pf[i] = P(poly[i].x, poly[i].y);
                    g.DrawLines(pen, pf);
                }
            }
        }
    }
}
