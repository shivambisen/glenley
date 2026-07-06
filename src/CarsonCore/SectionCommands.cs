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

            // Effective levels (Stage 13): file-bound plans read at their xref position in this drawing,
            // so the cut line is picked over what the host actually displays.
            List<Level> levels = null;
            Txn.Run((tr, db) => levels = ProjectModel.EffectiveLevels(tr, db, BuildingModel.Load(tr, db)));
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

            CreateSection(a.Value, b.Value, vdir, p.Value, out string msg);
            ed.WriteMessage("\n" + msg);
        }

        /// <summary>Deterministic core of CCSECTION — build + store a LIVE section view from a cut
        /// line, viewing direction and placement point. Shared by the command and the Stage-17
        /// executor tool. false = nothing drawn (see message).</summary>
        internal static bool CreateSection(Point3d a, Point3d b, ViewDir vdir, Point3d placement, out string message)
        {
            List<Level> levels = null;
            Txn.Run((tr, db) => levels = ProjectModel.EffectiveLevels(tr, db, BuildingModel.Load(tr, db)));
            if (levels.Count == 0)
            {
                message = "No building levels — define them with CCLEVEL first.";
                return false;
            }

            // Reference level = the plan the cut was drawn in (nearest plan origin to the cut midpoint).
            var mid = new Point3d((a.X + b.X) / 2, (a.Y + b.Y) / 2, 0);
            int refLevel = levels.OrderBy(l => l.PlanOrigin.DistanceTo(mid)).First().Index;

            var view = new SectionView
            {
                Id = Guid.NewGuid(),
                CutA = a,
                CutB = b,
                RefLevel = refLevel,
                Placement = placement,
                Scale = 1.0,
                Dir = vdir,
            };

            Txn.Run((tr, db) =>
            {
                view.Hash = SectionStore.ContentHash(tr, db);
                SectionGenerator.Build(tr, db, view);
                SectionStore.Save(tr, db, view);
            });
            SectionReactor.Start();   // the view is LIVE from now on (12E)
            message = $"Section generated across {levels.Count} level(s), reference level {refLevel}.";
            return true;
        }

        /// <summary>Force-rebuild every stored section/elevation NOW (12E's manual override — the auto
        /// reactor normally does this on idle whenever the model changes).</summary>
        [CommandMethod("CCSECTIONUPDATE")]
        public void CcSectionUpdate()
        {
            Editor ed = Doc.Editor;
            SectionReactor.Start();
            int n = SectionReactor.Regenerate(force: true);
            ed.WriteMessage(n > 0
                ? $"\n{n} section/elevation view(s) rebuilt."
                : "\nNo section/elevation views stored — draw one with CCSECTION or CCELEVATION.");
        }

        /// <summary>CCELEVATION (12F): pick which FACE of the building to elevate; the view line is placed
        /// automatically just outside that face (spanning the whole reference plan) looking INTO the
        /// building, and the outward face is drawn across all Building levels — storey outlines, floor
        /// lines, openings at true heights with chajjas, NO poché — with the 12D grid bubbles + level
        /// ladder. Stored as a SectionView (elevation mode) so it survives save/reload and regenerates
        /// like a section.</summary>
        [CommandMethod("CCELEVATION")]
        public void CcElevation()
        {
            Editor ed = Doc.Editor;

            // Effective levels (Stage 13): file-bound plans read at their xref position in this drawing.
            List<Level> levels = null;
            Txn.Run((tr, db) => levels = ProjectModel.EffectiveLevels(tr, db, BuildingModel.Load(tr, db)));
            if (levels.Count == 0)
            {
                ed.WriteMessage("\nNo building levels — define them with CCLEVEL first.");
                return;
            }

            var pkd = new PromptKeywordOptions("\nElevation of which face [North/South/East/West] <South>: ");
            pkd.Keywords.Add("North"); pkd.Keywords.Add("South");
            pkd.Keywords.Add("East"); pkd.Keywords.Add("West");
            pkd.Keywords.Default = "South";
            pkd.AllowNone = true;
            PromptResult fr = ed.GetKeywords(pkd);
            if (fr.Status != PromptStatus.OK && fr.Status != PromptStatus.None) return;
            string face = fr.Status == PromptStatus.OK ? fr.StringResult : "South";

            // WHICH building? A file can carry several plans (levels at different origins, or more than
            // one building drawn side by side) — the picked point selects the plan the view wraps around.
            PromptPointResult bp = ed.GetPoint("\nPick a point INSIDE the building/plan to elevate: ");
            if (bp.Status != PromptStatus.OK) return;

            PromptPointResult p = ed.GetPoint("\nElevation placement point (clear area): ");
            if (p.Status != PromptStatus.OK) return;

            CreateElevation(face, bp.Value, p.Value, out string msg);
            ed.WriteMessage("\n" + msg);
        }

        /// <summary>Deterministic core of CCELEVATION — face + a point inside the building + a
        /// placement point → auto-computed view line + stored live elevation view. Shared by the
        /// command and the Stage-17 executor tool. false = nothing drawn (see message).</summary>
        internal static bool CreateElevation(string face, Point3d inside, Point3d placement, out string message)
        {
            List<Level> levels = null;
            Txn.Run((tr, db) => levels = ProjectModel.EffectiveLevels(tr, db, BuildingModel.Load(tr, db)));
            if (levels.Count == 0)
            {
                message = "No building levels — define them with CCLEVEL first.";
                return false;
            }

            // Reference plan = the one whose registered origin is nearest the picked point.
            Level refLvl = levels[0];
            double bestD = double.MaxValue;
            foreach (Level l in levels)
            {
                double d = l.PlanOrigin.DistanceTo(inside);
                if (d < bestD) { bestD = d; refLvl = l; }
            }
            var origins = new List<Point3d>();
            foreach (Level l in levels)
                if (!origins.Exists(o => o.DistanceTo(l.PlanOrigin) < 1.0)) origins.Add(l.PlanOrigin);
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            // Walls across ALL project files (a floor drawn in its own DWG counts at its xref position).
            List<List<Point3d>> centerlines = null;
            Txn.Run((tr, db) => centerlines = ProjectModel.AllWallCenterlines(tr, db));
            foreach (List<Point3d> cl in centerlines)
            {
                if (cl.Count == 0) continue;
                if (origins.Count > 1)
                {
                    double sx = 0, sy = 0;
                    foreach (Point3d q in cl) { sx += q.X; sy += q.Y; }
                    var c = new Point3d(sx / cl.Count, sy / cl.Count, 0);
                    Point3d best = origins[0];
                    foreach (Point3d o in origins) if (o.DistanceTo(c) < best.DistanceTo(c)) best = o;
                    if (best.DistanceTo(refLvl.PlanOrigin) > 1.0) continue;   // another plan's wall
                }
                foreach (Point3d q in cl)
                {
                    if (q.X < minX) minX = q.X;
                    if (q.X > maxX) maxX = q.X;
                    if (q.Y < minY) minY = q.Y;
                    if (q.Y > maxY) maxY = q.Y;
                }
            }
            if (minX > maxX)
            {
                message = "No walls found to elevate.";
                return false;
            }

            // View line just OUTSIDE the chosen face, running so the face reads the right way round
            // (viewer's left = drawing left), looking INTO the building.
            const double margin = 2000.0, off = 1200.0;
            Point3d a, b; ViewDir dir;
            switch (face)
            {
                case "North": a = new Point3d(maxX + margin, maxY + off, 0); b = new Point3d(minX - margin, maxY + off, 0); dir = ViewDir.South; break;
                case "East": a = new Point3d(maxX + off, maxY + margin, 0); b = new Point3d(maxX + off, minY - margin, 0); dir = ViewDir.West; break;
                case "West": a = new Point3d(minX - off, minY - margin, 0); b = new Point3d(minX - off, maxY + margin, 0); dir = ViewDir.East; break;
                default: a = new Point3d(minX - margin, minY - off, 0); b = new Point3d(maxX + margin, minY - off, 0); dir = ViewDir.North; break;   // South
            }

            var view = new SectionView
            {
                Id = Guid.NewGuid(),
                CutA = a,
                CutB = b,
                RefLevel = refLvl.Index,
                Placement = placement,
                Scale = 1.0,
                Dir = dir,
                Elevation = true,
            };
            Txn.Run((tr, db) =>
            {
                view.Hash = SectionStore.ContentHash(tr, db);
                SectionGenerator.Build(tr, db, view);
                SectionStore.Save(tr, db, view);
            });
            SectionReactor.Start();   // the view is LIVE from now on (12E)
            message = $"{face} elevation generated across {levels.Count} level(s).";
            return true;
        }
    }
}
