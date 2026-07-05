using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.BuildingCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Building / Levels model commands (Stage 12A). CCLEVEL defines a storey's FFL + height; CCBUILDING
    /// registers where each level's plan sits in the DWG (its plan origin); CCBUILDINGINFO dumps the
    /// model and maps a sample plan point to its building Z. The model is the foundation that lets one
    /// cut line span all floors (12C).
    /// </summary>
    public class BuildingCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        [CommandMethod("CCLEVEL")]
        public void CcLevel()
        {
            Editor ed = Doc.Editor;

            List<Level> levels = null;
            Txn.Run((tr, db) => levels = BuildingModel.Load(tr, db));

            int defIndex = levels.Count == 0 ? 0 : levels.Max(l => l.Index) + 1;
            if (!TryGetInt(ed, "Level index", defIndex, out int index))
                return;

            Level existing = levels.FirstOrDefault(l => l.Index == index);
            Level below = levels.Where(l => l.Index < index).OrderByDescending(l => l.Index).FirstOrDefault();

            string defName = existing?.Name ?? (index == 0 ? "Ground" : $"Level {index}");
            PromptResult nameR = ed.GetString($"\nLevel name <{defName}>: ");
            string name = nameR.Status == PromptStatus.OK && !string.IsNullOrWhiteSpace(nameR.StringResult)
                ? nameR.StringResult.Trim() : defName;

            double defFfl = existing?.FFL ?? (below != null ? below.FFL + below.Height : 0.0);
            if (!TryGetDouble(ed, "FFL (real elevation)", defFfl, true, out double ffl))
                return;

            double defH = existing?.Height ?? Config.FloorToFloorHeight;
            if (!TryGetDouble(ed, "Floor-to-floor height", defH, false, out double height))
                return;

            double defSlab = existing?.SlabThickness ?? 150.0;
            if (!TryGetDouble(ed, "Slab thickness", defSlab, false, out double slab))
                return;

            var lvl = new Level
            {
                Index = index,
                Name = name,
                FFL = ffl,
                Height = height,
                SlabThickness = slab,
                PlanOrigin = existing?.PlanOrigin ?? Point3d.Origin,
                SourceFile = existing?.SourceFile ?? "",
            };
            Txn.Run((tr, db) => BuildingModel.Upsert(tr, db, lvl));
            ed.WriteMessage($"\nLevel {index} '{name}': FFL {ffl:0}, h {height:0}, slab {slab:0}" +
                            (existing == null ? " (created)." : " (updated).") +
                            " Run CCBUILDING to set its plan origin.");
        }

        [CommandMethod("CCBUILDING")]
        public void CcBuilding()
        {
            Editor ed = Doc.Editor;
            List<Level> levels = null;
            Txn.Run((tr, db) => levels = BuildingModel.Load(tr, db));
            if (levels.Count == 0)
            {
                ed.WriteMessage("\nNo levels yet — define them with CCLEVEL first.");
                return;
            }

            ed.WriteMessage("\nLevels: " + string.Join(", ", levels.Select(l => $"{l.Index}:{l.Name}")));
            if (!TryGetInt(ed, "Level index to map a plan origin for", levels[0].Index, out int index))
                return;
            Level lvl = levels.FirstOrDefault(l => l.Index == index);
            if (lvl == null)
            {
                ed.WriteMessage($"\nNo level {index}. Create it with CCLEVEL.");
                return;
            }

            if (!string.IsNullOrEmpty(lvl.SourceFile))
                ed.WriteMessage($"\nNote: level {index} is file-bound to '{lvl.SourceFile}' — its origin is in " +
                                "the FILE's coordinates (normally (0,0), set by CCFLOOR), not this drawing's.");

            PromptPointResult pp = ed.GetPoint($"\nPick this level's plan origin (base point of the {lvl.Name} plan): ");
            if (pp.Status != PromptStatus.OK)
                return;

            lvl.PlanOrigin = pp.Value;
            Txn.Run((tr, db) => BuildingModel.Upsert(tr, db, lvl));
            ed.WriteMessage($"\nLevel {index} '{lvl.Name}' plan origin = ({pp.Value.X:0}, {pp.Value.Y:0}). " +
                            "Tip: give typical floors the SAME origin to share one plan.");
        }

        [CommandMethod("CCBUILDINGINFO")]
        public void CcBuildingInfo()
        {
            Editor ed = Doc.Editor;
            List<Level> levels = null;
            Txn.Run((tr, db) => levels = BuildingModel.Load(tr, db));
            if (levels.Count == 0)
            {
                ed.WriteMessage("\nNo building levels defined. Use CCLEVEL.");
                return;
            }

            ed.WriteMessage($"\nBuilding — {levels.Count} level(s), bottom to top:");
            foreach (Level l in levels)
                ed.WriteMessage($"\n  [{l.Index}] {l.Name,-10} FFL {l.FFL,7:0}  h {l.Height,5:0}  " +
                                $"slab {l.SlabThickness,4:0}  soffit {l.SlabSoffit,7:0}  " +
                                $"origin ({l.PlanOrigin.X:0},{l.PlanOrigin.Y:0})" +
                                (string.IsNullOrEmpty(l.SourceFile) ? "" : $"  file {l.SourceFile}"));

            PromptPointOptions po = new PromptPointOptions("\nPick a sample plan point to map to building Z (Esc to skip): ")
            { AllowNone = true };
            PromptPointResult pp = ed.GetPoint(po);
            if (pp.Status != PromptStatus.OK)
                return;
            ed.WriteMessage($"\nPlan point ({pp.Value.X:0},{pp.Value.Y:0}) maps to building coords per level:");
            foreach (Level l in levels)
            {
                Point3d b = BuildingModel.PlanToBuilding(l, pp.Value);
                ed.WriteMessage($"\n  {l.Name,-10} -> footprint ({b.X:0},{b.Y:0})  Z {b.Z:0}");
            }
        }

        // ---- helpers ----

        private static bool TryGetInt(Editor ed, string msg, int def, out int value)
        {
            var o = new PromptIntegerOptions($"\n{msg} <{def}>: ") { DefaultValue = def, UseDefaultValue = true };
            PromptIntegerResult r = ed.GetInteger(o);
            value = r.Value;
            return r.Status == PromptStatus.OK;
        }

        private static bool TryGetDouble(Editor ed, string msg, double def, bool allowNeg, out double value)
        {
            var o = new PromptDoubleOptions($"\n{msg} <{def:0.#}>: ")
            { DefaultValue = def, UseDefaultValue = true, AllowNegative = allowNeg, AllowZero = true };
            PromptDoubleResult r = ed.GetDouble(o);
            value = r.Value;
            return r.Status == PromptStatus.OK;
        }
    }
}
