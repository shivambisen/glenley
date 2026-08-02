using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.ComponentCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Places furnishing components from the Type Catalog and imports learned-preset blocks into it.
    /// A component resolves through preset-preference routing (learned preset first, procedural
    /// fallback), is drawn from the catalog, and can be swapped between variants via CCSWAP.
    /// </summary>
    public class ComponentCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;
        private static string lastRole = "bed-double";

        // ---------- placement ----------

        [CommandMethod("CCPLACE")]
        public void CcPlace()
        {
            Editor ed = Doc.Editor;
            EnsureCatalog();

            PromptResult role = ed.GetString($"\nComponent role <{lastRole}> (e.g. bed-double, sofa, wc, car): ");
            if (role.Status != PromptStatus.OK)
                return;
            string roleStr = string.IsNullOrWhiteSpace(role.StringResult) ? lastRole : role.StringResult.Trim();

            IComponentType type = PresetRouting.Resolve(roleStr);
            if (type == null)
            {
                ed.WriteMessage($"\nNo component for role '{roleStr}'. Known roles: {string.Join(", ", PresetRouting.AllRoles())}");
                return;
            }
            lastRole = type.Family;

            PromptPointResult pp = ed.GetPoint($"\nInsertion point for {type.Display}: ");
            if (pp.Status != PromptStatus.OK)
                return;

            var ao = new PromptAngleOptions("\nRotation <0>: ")
            { UseBasePoint = true, BasePoint = pp.Value, DefaultValue = 0.0, UseDefaultValue = true };
            PromptDoubleResult ar = ed.GetAngle(ao);
            double rot = ar.Status == PromptStatus.OK ? ar.Value : 0.0;

            var rec = new ComponentRecord
            {
                Id = Guid.NewGuid(),
                Family = type.Family,
                TypeKey = type.Key,
                Position = pp.Value,
                Rotation = rot,
                Layer = type.FurnitureLayer,
            };
            Txn.Run((tr, db) =>
            {
                ComponentStore.Save(tr, db, rec);
                ComponentBuilder.Draw(tr, db, rec);
            });
            ed.WriteMessage($"\nPlaced {type.Family} ({(type.IsPreset ? "preset block" : "procedural")}): " +
                            $"{type.Display}, {type.Footprint.Width:0}×{type.Footprint.Depth:0} on {type.FurnitureLayer}.");
        }

        // ---------- preset import ----------

        [CommandMethod("CCPRESETIMPORT")]
        public void CcPresetImport()
        {
            Editor ed = Doc.Editor;
            EnsureCatalog();

            var src = new PromptKeywordOptions("\nLearn preset from [Existing block/File]: ");
            src.Keywords.Add("Existing");
            src.Keywords.Add("File");
            src.Keywords.Default = "Existing";
            PromptResult sr = ed.GetKeywords(src);
            if (sr.Status != PromptStatus.OK)
                return;
            bool fromFile = sr.StringResult == "File";

            ObjectId brId = ObjectId.Null;
            string path = null;
            if (fromFile)
            {
                PromptResult pr = ed.GetString("\nPath to .dwg/.dxf block file: ");
                if (pr.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(pr.StringResult))
                    return;
                path = pr.StringResult.Trim().Trim('"');
            }
            else
            {
                var peo = new PromptEntityOptions("\nPick the block to learn: ");
                peo.SetRejectMessage("\nMust be a block reference.");
                peo.AddAllowedClass(typeof(BlockReference), exactMatch: false);
                PromptEntityResult per = ed.GetEntity(peo);
                if (per.Status != PromptStatus.OK)
                    return;
                brId = per.ObjectId;
            }

            PromptResult roleP = ed.GetString("\nRoute to role (e.g. wc, sofa, bed-double, car): ");
            if (roleP.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(roleP.StringResult))
                return;
            string role = roleP.StringResult.Trim();

            PlacementHint hint = PromptHint(ed);
            string layer = PromptLayer(ed);

            try
            {
                Txn.Run((tr, db) =>
                {
                    LayerStandards.EnsureLayer(tr, db, layer);
                    PresetBlockType t = fromFile
                        ? PresetImporter.ImportFromFile(tr, db, path, role, hint, layer)
                        : PresetImporter.LearnFromBlockRef(tr, db, brId, role, hint, layer);
                    ed.WriteMessage($"\nLearned '{t.BlockName}' → role '{t.Role}': " +
                                    $"{t.Footprint.Width:0}×{t.Footprint.Depth:0} on {layer}. " +
                                    $"CCPLACE {t.Role} now uses it (procedural as fallback).");
                });
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage($"\nImport failed: {ex.Message}");
            }
        }

        // ---------- batch library import (auto-routed) ----------

        [CommandMethod("CCLIBIMPORT")]
        public void CcLibImport()
        {
            Editor ed = Doc.Editor;
            EnsureCatalog();

            var k = new PromptKeywordOptions("\nImport block library from [File/Current drawing]: ");
            k.Keywords.Add("File");
            k.Keywords.Add("Current");
            k.Keywords.Default = "File";
            PromptResult kr = ed.GetKeywords(k);
            if (kr.Status != PromptStatus.OK)
                return;

            LibImportResult res;
            try
            {
                if (kr.StringResult == "Current")
                {
                    res = Txn.Run((tr, db) => PresetAutoRouter.ImportCurrent(tr, db, dryRun: false));
                }
                else
                {
                    PromptResult pr = ed.GetString("\nPath to library .dwg/.dxf: ");
                    if (pr.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(pr.StringResult))
                        return;
                    string path = pr.StringResult.Trim().Trim('"');
                    res = PresetAutoRouter.ImportFromFile(Doc, path);
                    if (res.Registered > 0)
                    {
                        // Remember the library machine-wide: from now on every furnish/generate
                        // in ANY drawing auto-imports these presets (Stage 32 field fix).
                        PresetLibrary.Remember(path);
                        ed.WriteMessage("\nLibrary remembered — new drawings load these presets " +
                                        "automatically when furnishing.");
                    }
                }
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage($"\nLibrary import failed: {ex.Message}" +
                                "\n(For a .dxf, try opening it in AutoCAD and running CCLIBIMPORT → Current, or resave as .dwg.)");
                return;
            }
            Report(ed, res, imported: true);
        }

        /// <summary>CCPRESETROT — teach a learned preset which way it faces (Stage 32 field fix:
        /// "toilet seats 180° rotated… there might be issue with each preset"). A library block's
        /// authored orientation is arbitrary and raw linework cannot reveal its front, so the user
        /// turns it a quarter at a time; the correction persists WITH the preset (every future
        /// placement in every drawing uses it) and all placed instances redraw immediately.</summary>
        [CommandMethod("CCPRESETROT")]
        public void CcPresetRot()
        {
            Editor ed = Doc.Editor;
            EnsureCatalog();
            if (CarsonApp.Headless)
            {
                ed.WriteMessage("\nCCPRESETROT is interactive — pick a placed preset in a session with a UI.");
                return;
            }

            var peo = new PromptEntityOptions("\nPick the placed preset that faces the wrong way: ");
            peo.SetRejectMessage("\nMust be a block reference.");
            peo.AddAllowedClass(typeof(BlockReference), exactMatch: false);
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK)
                return;

            ComponentRecord rec = null;
            Txn.Run((tr, db) =>
            {
                if (tr.GetObject(per.ObjectId, OpenMode.ForRead) is Entity ent
                    && WallXData.TryReadId(ent, WallXData.CompMarker, out Guid id))
                    rec = ComponentStore.Load(tr, db, id);
            });
            if (rec == null)
            {
                ed.WriteMessage("\nNot a Glenley component.");
                return;
            }
            if (!(TypeCatalog.Get(rec.Family, rec.TypeKey) is PresetBlockType preset))
            {
                ed.WriteMessage($"\n'{rec.TypeKey}' is a procedural symbol — those already follow the " +
                                "back-to-wall convention; to turn ONE instance use CCSWAP.");
                return;
            }

            preset.RotDeg = (preset.RotDeg + 90) % 360;
            int redrawn = 0;
            Txn.Run((tr, db) =>
            {
                PresetStore.Save(tr, db, preset);
                foreach (ComponentRecord c in ComponentStore.LoadAll(tr, db)
                             .Where(c => string.Equals(c.Family, preset.Family, StringComparison.OrdinalIgnoreCase)
                                      && string.Equals(c.TypeKey, preset.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    ComponentBuilder.Regenerate(tr, db, c);
                    redrawn++;
                }
            });
            ed.WriteMessage($"\n'{preset.Display}' correction is now {preset.RotDeg}° (persisted — every " +
                            $"future placement uses it); {redrawn} placed instance(s) redrawn. " +
                            "Run CCPRESETROT again for another quarter turn.");
        }

        [CommandMethod("CCLIBREPORT")]
        public void CcLibReport()
        {
            Editor ed = Doc.Editor;
            EnsureCatalog();
            LibImportResult res = Txn.Run((tr, db) => PresetAutoRouter.ImportCurrent(tr, db, dryRun: true));
            Report(ed, res, imported: false);
        }

        private static void Report(Editor ed, LibImportResult res, bool imported)
        {
            ed.WriteMessage($"\n{(imported ? "Imported" : "Would import")}: {res.Registered} routed, " +
                            $"{res.Skipped} skipped" + (res.Failed > 0 ? $", {res.Failed} failed" : "") +
                            $" (of {res.All.Count} blocks).");

            var byRole = res.All.Where(x => x.Route.Place)
                .GroupBy(x => PresetRouting.Canonical(x.Route.Role))
                .OrderByDescending(g => g.Count());
            foreach (var g in byRole)
                ed.WriteMessage($"\n  {g.Key} ({g.Count()}): {string.Join(", ", g.Select(x => x.Name))}");

            var skips = res.All.Where(x => !x.Route.Place)
                .GroupBy(x => x.Route.Reason)
                .OrderByDescending(g => g.Count());
            foreach (var g in skips)
                ed.WriteMessage($"\n  — skipped {g.Count()}: {g.Key}");
        }

        // ---------- listing ----------

        [CommandMethod("CCCOMPONENTS")]
        public void CcComponents()
        {
            Editor ed = Doc.Editor;
            EnsureCatalog();
            List<string> roles = PresetRouting.AllRoles();
            ed.WriteMessage($"\n{roles.Count} component roles (★ = has learned preset):");
            foreach (string role in roles)
            {
                var entries = TypeCatalog.ForFamily(role).OfType<IComponentType>().ToList();
                bool preset = entries.Any(t => t.IsPreset);
                IComponentType proc = entries.FirstOrDefault(t => !t.IsPreset);
                string fp = proc != null ? $"{proc.Footprint.Width:0}×{proc.Footprint.Depth:0}" : "—";
                ed.WriteMessage($"\n  {(preset ? "★" : " ")} {role}  ({fp}, {(proc?.Hint.ToString() ?? "")})");
            }
        }

        // ---------- swap (called by CCSWAP / double-click / right-click) ----------

        /// <summary>Edit a placed component: swap variant (procedural ↔ presets) with a live plan
        /// preview, and change rotation + size. Falls back to a command-line picker if no UI.</summary>
        public static void Swap(ObjectId oid)
        {
            Editor ed = Doc.Editor;
            EnsureCatalog();

            ComponentRecord rec = null;
            var types = new List<IComponentType>();
            var previews = new Dictionary<string, ComponentPreview>(StringComparer.OrdinalIgnoreCase);
            Txn.Run((tr, db) =>
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent)
                    || !WallXData.TryReadId(ent, WallXData.CompMarker, out Guid id))
                    return;
                rec = ComponentStore.Load(tr, db, id);
                if (rec == null)
                    return;
                // Respect a manual move/rotate/scale of the block before regenerating.
                if (ent is BlockReference br)
                {
                    rec.Position = br.Position;
                    rec.Rotation = br.Rotation;
                    if (br.ScaleFactors.X > 0) rec.Scale = br.ScaleFactors.X;
                }
                foreach (IComponentType t in TypeCatalog.ForFamily(rec.Family).OfType<IComponentType>())
                {
                    types.Add(t);
                    try { previews[t.Key] = ComponentPreview.For(t, tr, db); } catch { }
                }
            });
            if (rec == null) { ed.WriteMessage("\nNot a Glenley component."); return; }
            if (types.Count == 0) { ed.WriteMessage($"\nNo catalog types for '{rec.Family}'."); return; }

            string key;
            double rotDeg, scale;
            bool ok;
            try
            {
                ok = SwapUi.EditComponent(rec.Family, rec.TypeKey, rec.Rotation * 180.0 / Math.PI,
                    rec.Scale * 100.0, types, previews, out key, out rotDeg, out scale);
            }
            catch // headless / no UI
            {
                key = PromptComponentType(ed, rec.Family, rec.TypeKey);
                rotDeg = rec.Rotation * 180.0 / Math.PI;
                scale = rec.Scale;
                ok = !string.IsNullOrEmpty(key);
            }
            if (!ok)
                return;

            rec.TypeKey = key;
            rec.Rotation = rotDeg * Math.PI / 180.0;
            rec.Scale = scale <= 0 ? 1.0 : scale;
            IComponentType nt = TypeCatalog.Get(rec.Family, key) as IComponentType;
            if (nt != null)
                rec.Layer = nt.FurnitureLayer;
            Txn.Run((tr, db) =>
            {
                ComponentStore.Save(tr, db, rec);
                ComponentBuilder.Regenerate(tr, db, rec);
            });
            ed.WriteMessage($"\nUpdated {nt?.Display ?? key}: {rotDeg:0.#}°, {rec.Scale * 100:0}% size.");
        }

        // ---------- helpers ----------

        private static void EnsureCatalog()
        {
            CarsonTypes.RegisterAll();
            try { Txn.Run((tr, db) => PresetStore.ReloadInto(tr, db)); }
            catch { /* no presets yet / no doc */ }
        }

        private static PlacementHint PromptHint(Editor ed)
        {
            var pko = new PromptKeywordOptions("\nPlacement hint: ");
            foreach (string n in Enum.GetNames(typeof(PlacementHint)))
                pko.Keywords.Add(n);
            pko.Keywords.Default = PlacementHint.Free.ToString();
            PromptResult r = ed.GetKeywords(pko);
            return r.Status == PromptStatus.OK && Enum.TryParse(r.StringResult, out PlacementHint h)
                ? h : PlacementHint.Free;
        }

        private static string PromptLayer(Editor ed)
        {
            var pko = new PromptKeywordOptions($"\nFurniture layer [Furniture/Fixtures/Equipment/Site]: ");
            pko.Keywords.Add("Furniture");
            pko.Keywords.Add("Fixtures");
            pko.Keywords.Add("Equipment");
            pko.Keywords.Add("Site");
            pko.Keywords.Default = "Furniture";
            PromptResult r = ed.GetKeywords(pko);
            if (r.Status != PromptStatus.OK)
                return ComponentCatalog.Furn;
            switch (r.StringResult)
            {
                case "Fixtures": return ComponentCatalog.Fixt;
                case "Equipment": return ComponentCatalog.Eqpm;
                case "Site": return ComponentCatalog.Site;
                default: return ComponentCatalog.Furn;
            }
        }

        /// <summary>Command-line component-type chooser (headless fallback for the dialog).</summary>
        private static string PromptComponentType(Editor ed, string family, string current)
        {
            var types = TypeCatalog.ForFamily(family).OfType<IComponentType>().ToList();
            if (types.Count == 0)
                return current;
            var pko = new PromptKeywordOptions($"\n{family} variant: ");
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (IComponentType t in types)
            {
                string kw = t.IsPreset ? "Preset_" + Sanitize(t.Key) : "Procedural";
                if (!map.ContainsKey(kw)) { map[kw] = t.Key; pko.Keywords.Add(kw); }
            }
            PromptResult r = ed.GetKeywords(pko);
            return r.Status == PromptStatus.OK && map.TryGetValue(r.StringResult, out string key) ? key : current;
        }

        private static string Sanitize(string s)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char c in s)
                sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            return sb.ToString();
        }
    }
}
