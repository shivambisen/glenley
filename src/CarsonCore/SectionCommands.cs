using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.SectionCommands))]

namespace CarsonCore
{
    /// <summary>
    /// CCSECTION (Stage 12C): pick a cut line in a reference plan + a placement point → generate a
    /// combined full-height section across all Building levels (walls/columns poché, beams solid,
    /// slab bands, stair, openings, plinth/parapet, ground + earth) and store it as a live SectionView.
    /// </summary>
    public class SectionCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        [CommandMethod("CCSECTION")]
        public void CcSection()
        {
            Editor ed = Doc.Editor;

            List<Level> levels = null;
            Txn.Run((tr, db) => levels = BuildingModel.Load(tr, db));
            if (levels.Count == 0)
            {
                ed.WriteMessage("\nNo building levels — define them with CCLEVEL first.");
                return;
            }

            PromptPointResult a = ed.GetPoint("\nCut line — first point (in a reference plan): ");
            if (a.Status != PromptStatus.OK) return;
            PromptPointResult b = ed.GetPoint(new PromptPointOptions("\nCut line — second point: ")
            { UseBasePoint = true, BasePoint = a.Value });
            if (b.Status != PromptStatus.OK) return;

            // Viewing direction — which way the plane looks. Picks which side of the cut is the visible
            // elevation and which becomes hidden (e.g. a stair's upper flight reads solid one way, dashed
            // the other). Rendering only; the model is untouched.
            var pkd = new PromptKeywordOptions("\nViewing direction [North/South/East/West] <South>: ");
            pkd.Keywords.Add("North"); pkd.Keywords.Add("South");
            pkd.Keywords.Add("East"); pkd.Keywords.Add("West");
            pkd.Keywords.Default = "South";
            pkd.AllowNone = true;
            PromptResult dr = ed.GetKeywords(pkd);
            if (dr.Status != PromptStatus.OK && dr.Status != PromptStatus.None) return;
            ViewDir vdir =
                (dr.Status == PromptStatus.OK && dr.StringResult == "North") ? ViewDir.North :
                (dr.Status == PromptStatus.OK && dr.StringResult == "East") ? ViewDir.East :
                (dr.Status == PromptStatus.OK && dr.StringResult == "West") ? ViewDir.West : ViewDir.South;

            PromptPointResult p = ed.GetPoint("\nSection placement point (clear area): ");
            if (p.Status != PromptStatus.OK) return;

            // Reference level = the plan the cut was drawn in (nearest plan origin to the cut midpoint).
            var mid = new Point3d((a.Value.X + b.Value.X) / 2, (a.Value.Y + b.Value.Y) / 2, 0);
            int refLevel = levels.OrderBy(l => l.PlanOrigin.DistanceTo(mid)).First().Index;

            var view = new SectionView
            {
                Id = Guid.NewGuid(),
                CutA = a.Value,
                CutB = b.Value,
                RefLevel = refLevel,
                Placement = p.Value,
                Scale = 1.0,
                Dir = vdir,
            };

            Txn.Run((tr, db) =>
            {
                view.Hash = SectionStore.ContentHash(tr, db);
                SectionGenerator.Build(tr, db, view);
                SectionStore.Save(tr, db, view);
            });
            ed.WriteMessage($"\nSection generated across {levels.Count} level(s), reference level {refLevel}.");
        }
    }
}
