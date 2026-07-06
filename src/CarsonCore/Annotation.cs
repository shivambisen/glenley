using System;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.Annotation))]

namespace CarsonCore
{
    /// <summary>
    /// Annotation: CCDIM (aligned / continuous dimensions on A-DIMS, scaled from Config), CCTAG
    /// (leader + text on A-ANNO) and CCCALLOUT (detail bubble + leader referencing a detail/sheet).
    /// </summary>
    public class Annotation
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        [CommandMethod("CCDIM")]
        public void CcDim()
        {
            Editor ed = Doc.Editor;

            PromptPointResult p1 = ed.GetPoint("\nFirst extension point: ");
            if (p1.Status != PromptStatus.OK) return;
            PromptPointResult p2 = ed.GetPoint(BasePt("\nSecond extension point: ", p1.Value));
            if (p2.Status != PromptStatus.OK) return;
            PromptPointResult loc = ed.GetPoint(BasePt("\nDimension line location: ", p2.Value));
            if (loc.Status != PromptStatus.OK) return;

            Txn.Run((tr, db) =>
            {
                Annotation.ApplyDimVars(db);
                LayerStandards.EnsureLayer(tr, db, "A-DIMS");
                AddAligned(tr, db, p1.Value, p2.Value, loc.Value);
            });

            // Continuous string: each new point dimensions from the previous, through the same line.
            Point3d prev = p2.Value;
            while (true)
            {
                PromptPointResult n = ed.GetPoint(BaseNone("\nNext point (Enter to finish): ", prev));
                if (n.Status != PromptStatus.OK)
                    break;
                Point3d cur = n.Value;
                Txn.Run((tr, db) =>
                {
                    Annotation.ApplyDimVars(db);
                    AddAligned(tr, db, prev, cur, loc.Value);
                });
                prev = cur;
            }
            ed.WriteMessage("\nDimension(s) added.");
        }

        [CommandMethod("CCTAG")]
        public void CcTag()
        {
            Editor ed = Doc.Editor;
            PromptPointResult arrow = ed.GetPoint("\nPoint to tag: ");
            if (arrow.Status != PromptStatus.OK) return;
            PromptPointResult land = ed.GetPoint(BasePt("\nLeader landing: ", arrow.Value));
            if (land.Status != PromptStatus.OK) return;
            PromptResult txt = ed.GetString("\nTag text: ");
            if (txt.Status != PromptStatus.OK) return;

            Txn.Run((tr, db) => AddTag(tr, db, arrow.Value, land.Value, txt.StringResult));
            ed.WriteMessage("\nTag added.");
        }

        [CommandMethod("CCCALLOUT")]
        public void CcCallout()
        {
            Editor ed = Doc.Editor;
            PromptPointResult target = ed.GetPoint("\nDetail location (what it points at): ");
            if (target.Status != PromptStatus.OK) return;
            PromptPointResult bub = ed.GetPoint(BasePt("\nCallout bubble centre: ", target.Value));
            if (bub.Status != PromptStatus.OK) return;
            PromptResult detail = ed.GetString("\nDetail number: ");
            if (detail.Status != PromptStatus.OK) return;
            PromptResult sheet = ed.GetString("\nSheet: ");
            if (sheet.Status != PromptStatus.OK) return;

            double h = TextH();
            double r = Math.Max(h * 2.2, Config.GridBubbleSize);
            Txn.Run((tr, db) =>
            {
                LayerStandards.EnsureLayer(tr, db, "A-ANNO");
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                Point3d c = bub.Value;
                // Leader from the target to the bubble edge, with an arrowhead at the target.
                Vector3d toC = c - target.Value;
                if (toC.Length > 1e-6)
                {
                    Point3d edge = c - toC.GetNormal() * r;
                    AddLine(tr, ms, target.Value, edge, "A-ANNO");
                    AddArrow(tr, ms, target.Value, toC, h, "A-ANNO");
                }

                var circle = new Circle(c, Vector3d.ZAxis, r) { Layer = "A-ANNO" };
                ms.AppendEntity(circle);
                tr.AddNewlyCreatedDBObject(circle, true);
                AddLine(tr, ms, new Point3d(c.X - r, c.Y, 0), new Point3d(c.X + r, c.Y, 0), "A-ANNO");
                AddText(tr, ms, new Point3d(c.X, c.Y + r * 0.4, 0), h, detail.StringResult, "A-ANNO", TextHorizontalMode.TextCenter);
                AddText(tr, ms, new Point3d(c.X, c.Y - r * 0.4, 0), h, sheet.StringResult, "A-ANNO", TextHorizontalMode.TextCenter);
            });
            ed.WriteMessage("\nCallout added.");
        }

        // ---- helpers ----

        private static double TextH() => Math.Max(2.5 * Config.AnnotationScale, 100.0);

        private static PromptPointOptions BasePt(string msg, Point3d basePt)
            => new PromptPointOptions(msg) { UseBasePoint = true, BasePoint = basePt };

        private static PromptPointOptions BaseNone(string msg, Point3d basePt)
            => new PromptPointOptions(msg) { UseBasePoint = true, BasePoint = basePt, AllowNone = true };

        /// <summary>Set the dimension sysvars so dims read at a sensible model size (templates often
        /// default to tiny imperial values). Public so other commands (e.g. stair section) reuse it.</summary>
        public static void ApplyDimVars(Database db)
        {
            db.Dimscale = Config.AnnotationScale; // overall feature scale (×)
            db.Dimtxt = 3.0;                      // text height (× Dimscale)
            db.Dimasz = 3.0;                      // arrow size
            db.Dimexe = 1.25;                     // extension past dim line
            db.Dimexo = 1.0;                      // extension origin offset
            db.Dimgap = 1.0;                      // text gap
            db.Dimdec = 0;                        // whole-mm
        }

        /// <summary>Deterministic core of CCTAG — leader line + arrowhead + text on A-ANNO.
        /// Shared by the command and the Stage-17 executor tool.</summary>
        internal static void AddTag(Transaction tr, Database db, Point3d arrow, Point3d landing, string text)
        {
            double h = TextH();
            LayerStandards.EnsureLayer(tr, db, "A-ANNO");
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

            AddLine(tr, ms, arrow, landing, "A-ANNO");
            Vector3d dir = landing - arrow;
            AddArrow(tr, ms, arrow, dir, h, "A-ANNO");
            double dx = dir.X >= 0 ? h * 0.4 : -h * 0.4;
            AddText(tr, ms, new Point3d(landing.X + dx, landing.Y + h * 0.3, 0), h, text, "A-ANNO",
                dir.X >= 0 ? TextHorizontalMode.TextLeft : TextHorizontalMode.TextRight);
        }

        /// <summary>One aligned dimension on A-DIMS (whole-mm, Config scale) — the CCDIM core,
        /// shared with the Stage-17 executor tool.</summary>
        internal static void AddAligned(Transaction tr, Database db, Point3d a, Point3d b, Point3d loc)
        {
            var dim = new AlignedDimension(a, b, loc, string.Empty, db.Dimstyle);
            dim.SetDatabaseDefaults();
            dim.Dimscale = Config.AnnotationScale;
            dim.Dimdec = 0; // whole millimetres
            dim.Layer = "A-DIMS";
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
            ms.AppendEntity(dim);
            tr.AddNewlyCreatedDBObject(dim, true);
            try { dim.RecomputeDimensionBlock(true); } catch { }
        }

        private static void AddLine(Transaction tr, BlockTableRecord ms, Point3d a, Point3d b, string layer)
        {
            var ln = new Line(a, b) { Layer = layer };
            ms.AppendEntity(ln);
            tr.AddNewlyCreatedDBObject(ln, true);
        }

        /// <summary>Arrowhead at <paramref name="tip"/>; <paramref name="fromDir"/> points from the tip toward the tail.</summary>
        private static void AddArrow(Transaction tr, BlockTableRecord ms, Point3d tip, Vector3d fromDir, double size, string layer)
        {
            if (fromDir.Length < 1e-6) return;
            Vector3d u = fromDir.GetNormal();
            var perp = new Vector3d(-u.Y, u.X, 0);
            AddLine(tr, ms, tip, tip + u * size + perp * size * 0.35, layer);
            AddLine(tr, ms, tip, tip + u * size - perp * size * 0.35, layer);
        }

        private static void AddText(Transaction tr, BlockTableRecord ms, Point3d pos, double h, string s, string layer,
            TextHorizontalMode hmode)
        {
            var t = new DBText
            {
                TextString = s ?? string.Empty, Height = h, Layer = layer,
                HorizontalMode = hmode, VerticalMode = TextVerticalMode.TextVerticalMid,
                Position = pos, AlignmentPoint = pos,
            };
            ms.AppendEntity(t);
            tr.AddNewlyCreatedDBObject(t, true);
        }
    }
}
