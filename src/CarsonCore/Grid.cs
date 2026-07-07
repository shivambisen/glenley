using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.GridCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Structural axis/grid drawing. Vertical lines are numbered (1,2,3...) along the bottom;
    /// horizontal lines are lettered (A,B,C...) along the left. Lines are real entities so
    /// walls and columns snap to their endpoints/intersections via OSNAP.
    /// </summary>
    public static class GridBuilder
    {
        public const string AxisLayer = "AXIS";

        public static void Draw(Transaction tr, Database db, Point3d origin,
                                int cols, double colSpacing, int rows, double rowSpacing,
                                double markerSize)
        {
            var xs = new List<double>();
            for (int c = 0; c < cols; c++)
                xs.Add(origin.X + c * colSpacing);
            var ys = new List<double>();
            for (int r = 0; r < rows; r++)
                ys.Add(origin.Y + r * rowSpacing);
            Draw(tr, db, xs, ys, markerSize);
        }

        /// <summary>Grid lines at EXPLICIT positions — real structural bays are rarely uniform,
        /// so the lines can land exactly ON the columns. xs = X of each vertical line (numbered
        /// 1,2,3… left→right), ys = Y of each horizontal line (lettered A,B,C… bottom→top).
        /// When one list is empty, that direction is skipped and the missing extent comes from
        /// the span* fallback (so a single added line still gets a sensible length).</summary>
        public static void Draw(Transaction tr, Database db, IList<double> xsIn, IList<double> ysIn,
                                double markerSize,
                                double spanMinX = 0, double spanMinY = 0,
                                double spanMaxX = 0, double spanMaxY = 0)
        {
            List<double> xs = xsIn.OrderBy(v => v).ToList();
            List<double> ys = ysIn.OrderBy(v => v).ToList();
            if (xs.Count == 0 && ys.Count == 0)
                return;
            LayerStandards.EnsureLayer(tr, db, AxisLayer);

            double minX = xs.Count > 0 ? xs[0] : spanMinX;
            double maxX = xs.Count > 0 ? xs[xs.Count - 1] : spanMaxX;
            double minY = ys.Count > 0 ? ys[0] : spanMinY;
            double maxY = ys.Count > 0 ? ys[ys.Count - 1] : spanMaxY;

            double gap = double.MaxValue;
            for (int i = 0; i + 1 < xs.Count; i++)
                gap = Math.Min(gap, xs[i + 1] - xs[i]);
            for (int i = 0; i + 1 < ys.Count; i++)
                gap = Math.Min(gap, ys[i + 1] - ys[i]);
            if (gap == double.MaxValue || gap <= 0)
                gap = 3000.0;
            double ltScale = Math.Max(1.0, gap / 15.0);
            double radius = markerSize / 2.0;

            // Vertical grid lines (constant X) -> numeric bubbles at the bottom.
            for (int c = 0; c < xs.Count; c++)
            {
                var bottom = new Point3d(xs[c], minY - markerSize, 0.0);
                AddLine(tr, db, bottom, new Point3d(xs[c], maxY + markerSize, 0.0), ltScale);
                AddBubble(tr, db, bottom, radius, (c + 1).ToString(), markerSize);
            }

            // Horizontal grid lines (constant Y) -> letter bubbles at the left.
            for (int r = 0; r < ys.Count; r++)
            {
                var left = new Point3d(minX - markerSize, ys[r], 0.0);
                AddLine(tr, db, left, new Point3d(maxX + markerSize, ys[r], 0.0), ltScale);
                AddBubble(tr, db, left, radius, GridLetter(r), markerSize);
            }
        }

        private static void AddLine(Transaction tr, Database db, Point3d a, Point3d b, double ltScale)
        {
            var line = new Line(a, b);
            line.SetDatabaseDefaults();
            line.Layer = AxisLayer;
            line.LinetypeScale = ltScale;
            Txn.AppendToModelSpace(tr, db, line);
        }

        private static void AddBubble(Transaction tr, Database db, Point3d center, double radius,
                                      string label, double markerSize)
        {
            var circle = new Circle(center, Vector3d.ZAxis, radius);
            circle.SetDatabaseDefaults();
            circle.Layer = AxisLayer;
            Txn.AppendToModelSpace(tr, db, circle);

            var text = new DBText();
            text.SetDatabaseDefaults();
            text.TextString = label;
            text.Height = markerSize * 0.35;
            text.HorizontalMode = TextHorizontalMode.TextCenter;
            text.VerticalMode = TextVerticalMode.TextVerticalMid;
            text.Position = center;
            text.AlignmentPoint = center; // justified text is placed at the alignment point
            text.Layer = AxisLayer;
            Txn.AppendToModelSpace(tr, db, text);
        }

        /// <summary>Excel-style column label: A..Z, AA, AB, ... for zero-based index.</summary>
        public static string GridLetter(int index)
        {
            string s = string.Empty;
            int n = index + 1;
            while (n > 0)
            {
                int rem = (n - 1) % 26;
                s = (char)('A' + rem) + s;
                n = (n - 1) / 26;
            }
            return s;
        }
    }

    /// <summary>The CCGRID command.</summary>
    public class GridCommands
    {
        [CommandMethod("CCGRID")]
        public void CcGrid()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;

            // Origin (Enter = 0,0).
            var ppo = new PromptPointOptions("\nGrid origin <0,0>: ") { AllowNone = true };
            PromptPointResult ppr = ed.GetPoint(ppo);
            if (ppr.Status != PromptStatus.OK && ppr.Status != PromptStatus.None)
                return;
            Point3d origin = ppr.Status == PromptStatus.OK ? ppr.Value : Point3d.Origin;

            if (!TryGetInt(ed, "\nNumber of vertical grid lines", 4, out int cols)) return;
            if (!TryGetDouble(ed, "\nColumn spacing (X)", 3000.0, out double colSp)) return;
            if (!TryGetInt(ed, "\nNumber of horizontal grid lines", 4, out int rows)) return;
            if (!TryGetDouble(ed, "\nRow spacing (Y)", 3000.0, out double rowSp)) return;

            Txn.Run((tr, db) =>
                GridBuilder.Draw(tr, db, origin, cols, colSp, rows, rowSp, Config.GridBubbleSize));

            ed.WriteMessage($"\nGrid drawn: {cols} x {rows} lines on the {GridBuilder.AxisLayer} layer.");
        }

        private static bool TryGetInt(Editor ed, string msg, int def, out int value)
        {
            var o = new PromptIntegerOptions($"{msg} <{def}>: ")
            {
                DefaultValue = def,
                UseDefaultValue = true,
                AllowNegative = false,
                AllowZero = false,
                LowerLimit = 1,
            };
            PromptIntegerResult r = ed.GetInteger(o);
            value = r.Value;
            return r.Status == PromptStatus.OK;
        }

        private static bool TryGetDouble(Editor ed, string msg, double def, out double value)
        {
            var o = new PromptDoubleOptions($"{msg} <{def:0.#}>: ")
            {
                DefaultValue = def,
                UseDefaultValue = true,
                AllowNegative = false,
                AllowZero = false,
            };
            PromptDoubleResult r = ed.GetDouble(o);
            value = r.Value;
            return r.Status == PromptStatus.OK;
        }
    }
}
