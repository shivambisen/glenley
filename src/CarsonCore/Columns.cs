using System;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.ColumnCommands))]

namespace CarsonCore
{
    /// <summary>
    /// CCCOL: place a structural column (rectangular or round) on the COLS layer, with its
    /// parameters stored as XData. Columns are masters the reactor watches; healing subtracts
    /// each column from the wall network so the double line reads cleanly around it (de-clash).
    /// </summary>
    public class ColumnCommands
    {
        public const string ColsLayer = "COLS";

        [CommandMethod("CCCOL")]
        public void CcCol()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;

            // Centre (snap to a grid intersection with OSNAP).
            var ppo = new PromptPointOptions("\nColumn centre point: ");
            PromptPointResult ppr = ed.GetPoint(ppo);
            if (ppr.Status != PromptStatus.OK)
                return;
            Point3d centre = ppr.Value;

            // Shape.
            var pko = new PromptKeywordOptions("\nShape [Rectangular/Round] <Rectangular>: ");
            pko.Keywords.Add("Rectangular");
            pko.Keywords.Add("Round");
            pko.Keywords.Default = "Rectangular";
            pko.AllowNone = true;
            PromptResult kr = ed.GetKeywords(pko);
            if (kr.Status != PromptStatus.OK && kr.Status != PromptStatus.None)
                return;
            bool round = kr.StringResult == "Round";

            double a, b;
            if (round)
            {
                if (!TryGetDouble(ed, "\nDiameter", Config.ColumnSize, out double dia))
                    return;
                a = b = dia;
            }
            else
            {
                if (!TryGetDouble(ed, "\nWidth (X)", Config.ColumnSize, out a))
                    return;
                if (!TryGetDouble(ed, "\nDepth (Y)", Config.ColumnSize, out b))
                    return;
            }

            // Poché fill — structural columns read solid in plan, so Yes is the default.
            var pq = new PromptKeywordOptions("\nPoché fill [Yes/No] <Yes>: ");
            pq.Keywords.Add("Yes");
            pq.Keywords.Add("No");
            pq.Keywords.Default = "Yes";
            pq.AllowNone = true;
            PromptResult pr = ed.GetKeywords(pq);
            if (pr.Status != PromptStatus.OK && pr.Status != PromptStatus.None)
                return;
            bool poche = pr.Status != PromptStatus.OK || pr.StringResult == "Yes";

            Guid id = Guid.Empty;
            WallReactor.Suspend();
            try
            {
                Txn.Run((tr, db) => id = PlaceColumn(tr, db, centre, a, b, round, poche));
            }
            finally
            {
                WallReactor.Resume();
            }

            // Re-heal so the wall reads around the new column, and make sure the reactor is live.
            WallHealer.Heal();
            WallReactor.Start();

            ed.WriteMessage(
                $"\nColumn {id:N} placed ({(round ? $"round Ø{a:0.#}" : $"rect {a:0.#}×{b:0.#}")}" +
                $"{(poche ? ", poché" : string.Empty)}) on {ColsLayer}.");
        }

        /// <summary>Deterministic core: create one column (geometry + XData + optional poché) in
        /// model space. Shared by CCCOL and the Stage-17 executor tools. The caller re-heals the
        /// walls afterwards (and suspends the reactor around the write).</summary>
        internal static Guid PlaceColumn(Transaction tr, Database db, Point3d centre, double a, double b,
            bool round, bool poche)
        {
            var id = Guid.NewGuid();
            WallXData.EnsureRegApp(tr, db);
            LayerStandards.EnsureLayer(tr, db, ColsLayer);

            Entity geom = round
                ? (Entity)new Circle(centre, Vector3d.ZAxis, a / 2.0)
                : RectPolyline(centre, a, b);
            geom.SetDatabaseDefaults();
            geom.Layer = ColsLayer;
            ObjectId colId = Txn.AppendToModelSpace(tr, db, geom);
            geom.XData = WallXData.ColXData(id, round ? "Round" : "Rectangular", a, b, poche);

            if (poche)
                AddPoche(tr, db, colId);
            return id;
        }

        private static Polyline RectPolyline(Point3d c, double width, double depth)
        {
            double hx = width / 2.0, hy = depth / 2.0;
            var pl = new Polyline();
            pl.AddVertexAt(0, new Point2d(c.X - hx, c.Y - hy), 0, 0, 0);
            pl.AddVertexAt(1, new Point2d(c.X + hx, c.Y - hy), 0, 0, 0);
            pl.AddVertexAt(2, new Point2d(c.X + hx, c.Y + hy), 0, 0, 0);
            pl.AddVertexAt(3, new Point2d(c.X - hx, c.Y + hy), 0, 0, 0);
            pl.Closed = true;
            return pl;
        }

        private static void AddPoche(Transaction tr, Database db, ObjectId boundaryId)
        {
            try
            {
                LayerStandards.EnsureLayer(tr, db, WallBuilder.HatchLayer);
                var hatch = new Hatch();
                hatch.SetDatabaseDefaults();
                hatch.Layer = WallBuilder.HatchLayer;
                Txn.AppendToModelSpace(tr, db, hatch);

                hatch.SetHatchPattern(HatchPatternType.PreDefined, "SOLID");
                hatch.Associative = true; // poché follows the column if it moves
                var ids = new ObjectIdCollection { boundaryId };
                hatch.AppendLoop(HatchLoopTypes.Outermost, ids);
                hatch.EvaluateHatch(true);
            }
            catch
            {
                // best-effort fill
            }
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
