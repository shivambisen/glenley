using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;

namespace CarsonCore
{
    /// <summary>
    /// The ingest dry-run overlay: every candidate rendered as a TRANSIENT ghost over the source
    /// geometry (never database-resident — same machinery as the Stage-16 dry-run highlight, but
    /// persistent for the whole review instead of fading). Color = review state: yellow pending,
    /// green accepted, magenta = the one currently under review; a REJECTED candidate simply
    /// disappears — nothing was ever drawn, so rejecting leaves nothing behind. Unclassified
    /// source shapes get a red X so "review these" is visible in the drawing too.
    /// </summary>
    public static class IngestOverlay
    {
        private static readonly List<Drawable> live = new List<Drawable>();

        /// <summary>Redraw the whole overlay for the model (clears the previous one). Safe headless
        /// (no graphics → silently does nothing; the listing text is the fallback).</summary>
        public static void Show(CandidateModel m, int activeSeq = -1)
        {
            Clear();
            if (m == null)
                return;
            try
            {
                TransientManager tm = TransientManager.CurrentTransientManager;
                var vp = new IntegerCollection();
                double f = m.Cal != null && m.Cal.Factor > 1e-12 ? m.Cal.Factor : 1.0;
                double textH = 250.0 / f;   // ~2.5 mm at 1:100, in source units

                foreach (Candidate c in m.Items)
                {
                    if (c.Status == CandidateStatus.Rejected)
                        continue;
                    short color = c.Seq == activeSeq ? (short)6
                        : c.Status == CandidateStatus.Accepted ? (short)3 : (short)2;
                    foreach (Entity e in Ghost(c, f))
                        Add(tm, vp, e, color, dashed: true);

                    var label = new DBText
                    {
                        TextString = $"{c.Label} {c.Confidence:0.00}",
                        Height = textH,
                        Position = c.AnchorPoint() + new Vector3d(textH * 0.4, textH * 0.4, 0),
                    };
                    Add(tm, vp, label, color, dashed: false);
                }

                foreach (SourceShape s in m.Unclassified)
                    foreach (Entity e in Cross(s.Anchor, textH))
                        Add(tm, vp, e, 1, dashed: false);   // red X — review, never dropped
            }
            catch
            {
                // No graphics pipeline (headless) — the overlay is optional by design.
            }
        }

        public static void Clear()
        {
            try
            {
                TransientManager tm = TransientManager.CurrentTransientManager;
                var vp = new IntegerCollection();
                foreach (Drawable d in live)
                {
                    try { tm.EraseTransient(d, vp); } catch { }
                    try { d.Dispose(); } catch { }
                }
            }
            catch { }
            live.Clear();
        }

        private static void Add(TransientManager tm, IntegerCollection vp, Entity e, short color, bool dashed)
        {
            e.ColorIndex = color;
            if (dashed)
                try { e.Linetype = "HIDDEN"; e.LinetypeScale = 40; } catch { }
            tm.AddTransient(e, TransientDrawingMode.Main, 128, vp);
            live.Add(e);
        }

        /// <summary>The ghost geometry for one candidate, in source units.</summary>
        private static IEnumerable<Entity> Ghost(Candidate c, double f)
        {
            switch (c.Kind)
            {
                case CandidateKind.Wall:
                    if (c.Path.Count >= 2)
                    {
                        yield return Poly(WallBuilder.BuildOutline(c.Path, c.Width), closed: true);
                        yield return Poly(c.Path, closed: false);
                    }
                    break;

                case CandidateKind.Opening:
                    yield return new Circle(c.Center, Vector3d.ZAxis, Math.Max(c.Width / 2, 50.0 / f));
                    break;

                case CandidateKind.Room:
                    if (c.Path.Count >= 3)
                        yield return Poly(c.Path, closed: true);
                    else
                        foreach (Entity e in Cross(c.Center, 300.0 / f))
                            yield return e;
                    break;

                case CandidateKind.Column:
                    if (c.Round)
                    {
                        yield return new Circle(c.Center, Vector3d.ZAxis, c.SizeA / 2);
                    }
                    else
                    {
                        double hx = c.SizeA / 2, hy = c.SizeB / 2;
                        yield return Poly(new List<Point3d>
                        {
                            new Point3d(c.Center.X - hx, c.Center.Y - hy, 0),
                            new Point3d(c.Center.X + hx, c.Center.Y - hy, 0),
                            new Point3d(c.Center.X + hx, c.Center.Y + hy, 0),
                            new Point3d(c.Center.X - hx, c.Center.Y + hy, 0),
                        }, closed: true);
                    }
                    break;

                default:   // furniture — footprint unknown until the catalog resolves it
                    yield return new Circle(c.Center, Vector3d.ZAxis, 300.0 / f);
                    break;
            }
        }

        private static Autodesk.AutoCAD.DatabaseServices.Polyline Poly(IList<Point3d> pts, bool closed)
        {
            var pl = new Autodesk.AutoCAD.DatabaseServices.Polyline();
            for (int i = 0; i < pts.Count; i++)
                pl.AddVertexAt(i, new Point2d(pts[i].X, pts[i].Y), 0, 0, 0);
            pl.Closed = closed;
            return pl;
        }

        private static IEnumerable<Entity> Cross(Point3d p, double r)
        {
            yield return new Line(new Point3d(p.X - r, p.Y - r, 0), new Point3d(p.X + r, p.Y + r, 0));
            yield return new Line(new Point3d(p.X - r, p.Y + r, 0), new Point3d(p.X + r, p.Y - r, 0));
        }
    }
}
