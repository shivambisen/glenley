using System;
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
            LayerStandards.EnsureLayer(tr, db, AxisLayer);

            double minX = origin.X;
            double minY = origin.Y;
            double maxX = origin.X + Math.Max(0, cols - 1) * colSpacing;
            double maxY = origin.Y + Math.Max(0, rows - 1) * rowSpacing;
            double radius = markerSize / 2.0;
            double ltScale = Math.Max(1.0, Math.Min(colSpacing, rowSpacing) / 15.0);

            // Vertical grid lines (constant X) -> numeric bubbles at the bottom.
            for (int c = 0; c < cols; c++)
            {
                double x = origin.X + c * colSpacing;
                var bottom = new Point3d(x, minY - markerSize, 0.0);
                AddLine(tr, db, bottom, new Point3d(x, maxY + markerSize, 0.0), ltScale);
                AddBubble(tr, db, bottom, radius, (c + 1).ToString(), markerSize);
            }

            // Horizontal grid lines (constant Y) -> letter bubbles at the left.
            for (int r = 0; r < rows; r++)
            {
                double y = origin.Y + r * rowSpacing;
                var left = new Point3d(minX - markerSize, y, 0.0);
                AddLine(tr, db, left, new Point3d(maxX + markerSize, y, 0.0), ltScale);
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
