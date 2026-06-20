using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace CarsonCore
{
    /// <summary>
    /// Lightweight GDI+ preview of a door/window type for the edit panel — a schematic of the
    /// symbol sitting in a wall stub. Not pixel-identical to the drawn symbol, just a clear cue.
    /// </summary>
    internal static class PreviewRenderer
    {
        public static void Draw(Graphics g, int w, int h, string family, string typeKey, int hand)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.White);

            using (var wall = new Pen(Color.Black, 2f))
            using (var sym = new Pen(Color.FromArgb(0, 120, 215), 1.5f))
            {
                float m = 18f;
                float cx = w / 2f, cy = h / 2f;
                float wallHalf = h * 0.13f;
                float openHalf = Math.Min(w * 0.20f, w / 2f - m - 8f);
                float jL = cx - openHalf, jR = cx + openHalf;
                float fT = cy - wallHalf, fB = cy + wallHalf;
                bool window = string.Equals(family, "window", StringComparison.OrdinalIgnoreCase);

                // Wall faces left and right of the opening + jambs.
                g.DrawLine(wall, m, fT, jL, fT);
                g.DrawLine(wall, jR, fT, w - m, fT);
                g.DrawLine(wall, m, fB, jL, fB);
                g.DrawLine(wall, jR, fB, w - m, fB);
                g.DrawLine(wall, jL, fT, jL, fB);
                g.DrawLine(wall, jR, fT, jR, fB);

                float open = openHalf * 2f;
                bool hingeR = (hand & 1) != 0;
                bool swingDown = (hand & 2) != 0;
                float hx = hingeR ? jR : jL;
                float fx = hingeR ? jL : jR;
                float dir = swingDown ? 1f : -1f;

                switch (typeKey)
                {
                    case "single-swing":
                        Leaf(g, sym, hx, cy, fx, dir, open);
                        break;
                    case "double-swing":
                        Leaf(g, sym, jL, cy, cx, dir, open / 2f);
                        Leaf(g, sym, jR, cy, cx, dir, open / 2f);
                        break;
                    case "double-casement":
                        Glazing(g, sym, jL, jR, cy, wallHalf);
                        Leaf(g, sym, jL, cy, cx, dir, open / 2f);
                        Leaf(g, sym, jR, cy, cx, dir, open / 2f);
                        break;
                    case "casement":
                        Glazing(g, sym, jL, jR, cy, wallHalf);
                        Leaf(g, sym, hx, cy, fx, dir, open);
                        break;
                    case "sliding":
                        g.DrawLine(sym, jL, cy, jR, cy);
                        g.DrawRectangle(sym, jL, cy - wallHalf * 0.6f, open * 0.55f, wallHalf * 0.6f);
                        g.DrawRectangle(sym, cx - open * 0.05f, cy, open * 0.55f, wallHalf * 0.6f);
                        if (window) Glazing(g, sym, jL, jR, cy, wallHalf);
                        break;
                    case "pocket":
                        g.DrawRectangle(sym, jL, cy - wallHalf * 0.3f, open * 0.5f, wallHalf * 0.6f);
                        g.DrawLine(sym, hx, cy, hingeR ? hx + open : hx - open, cy);
                        if (window) Glazing(g, sym, jL, jR, cy, wallHalf);
                        break;
                    case "bay":
                        float proj = wallHalf * 2.2f;
                        g.DrawLines(sym, new[]
                        {
                            new PointF(jL, fB),
                            new PointF(jL + open * 0.2f, fB + proj),
                            new PointF(jR - open * 0.2f, fB + proj),
                            new PointF(jR, fB),
                        });
                        break;
                    case "fixed":
                        Glazing(g, sym, jL, jR, cy, wallHalf);
                        break;
                    // "opening" => hole only (jambs already drawn)
                }
            }
        }

        private static void Leaf(Graphics g, Pen p, float hx, float hy, float fx, float dir, float len)
        {
            g.DrawLine(p, hx, hy, hx, hy + dir * len); // leaf shown open at 90°
            var rect = new RectangleF(hx - len, hy - len, 2 * len, 2 * len);
            float a0 = fx >= hx ? 0f : 180f;     // closed direction along the wall
            float a1 = dir > 0 ? 90f : 270f;     // open direction (GDI: 90 = down, 270 = up)
            float sweep = a1 - a0;
            while (sweep > 180f) sweep -= 360f;
            while (sweep < -180f) sweep += 360f;
            g.DrawArc(p, rect, a0, sweep);
        }

        private static void Glazing(Graphics g, Pen p, float jL, float jR, float cy, float wallHalf)
        {
            float off = wallHalf * 0.35f;
            g.DrawLine(p, jL, cy - off, jR, cy - off);
            g.DrawLine(p, jL, cy + off, jR, cy + off);
        }
    }
}
