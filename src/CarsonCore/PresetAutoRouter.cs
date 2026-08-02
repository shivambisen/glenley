using System;
using System.Collections.Generic;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    /// <summary>The routing decision for one library block: where it goes, or why it was skipped.</summary>
    public struct RouteResult
    {
        public bool Place;            // true → import as a furnishing component
        public string Role;           // canonical role (when Place)
        public PlacementHint Hint;
        public string Layer;
        public string Reason;         // skip reason, or the role name when placed

        public static RouteResult Skip(string why) => new RouteResult { Place = false, Reason = why };
        public static RouteResult To(string role, PlacementHint hint, string layer)
            => new RouteResult { Place = true, Role = role, Hint = hint, Layer = layer, Reason = role };
    }

    /// <summary>Outcome of a batch library import / dry-run report.</summary>
    public sealed class LibImportResult
    {
        public int Registered;
        public int Skipped;
        public int Failed;
        public readonly List<(string Name, RouteResult Route)> All = new List<(string, RouteResult)>();
    }

    /// <summary>
    /// Auto-classifies the blocks in a library DWG/DXF into component roles by NAME — so the user
    /// hands over a 100-block library and the plugin decides where each goes (sofa, wc, bed, car…),
    /// skips the views the plugin draws itself (elevations, doors, stairs), measures each plan
    /// block's footprint, and registers + persists it as a learned preset. No manual routing.
    /// </summary>
    public static class PresetAutoRouter
    {
        /// <summary>Route a block name to a component role + placement hint + layer, or skip it.</summary>
        public static RouteResult Classify(string name)
        {
            string u = (name ?? string.Empty).ToUpperInvariant();
            bool Has(string s) => u.IndexOf(s, StringComparison.Ordinal) >= 0;

            // Views Glenley draws procedurally, not furniture symbols — leave them out.
            if (Has("ELEVA") || ((u.EndsWith("_SIDE") || u.EndsWith("_FRONT")) && !Has("EQUAL")))
                return RouteResult.Skip("elevation view");
            if (Has("STARE_CASE") || Has("STAIRCASE") || Has("STAIR"))
                return RouteResult.Skip("stair — use CCSTAIR");
            if (Has("_DOOR") || u.StartsWith("DOOR")) // "_DOOR" so INDOOR_TREE is NOT a door
                return RouteResult.Skip("door — use CCDOOR");
            if (Has("GATE")) return RouteResult.Skip("gate");
            if (Has("NORTH")) return RouteResult.Skip("north mark / annotation");

            bool corner = Has("CORNER") || Has("L_SHAPE") || Has("L-SHAPE");
            PlacementHint Wall() => corner ? PlacementHint.Corner : PlacementHint.AgainstWall;

            // Specific kitchen pieces BEFORE the whole-run check: "KITCHEN_SINK" is a sink, not
            // a full counter. (Field fix: the user's library carries cooktop/sink/fridge blocks
            // that fell through as "unrecognized".)
            if (Has("SINK"))                  return RouteResult.To("sink", PlacementHint.AgainstWall, ComponentCatalog.Fixt);
            if (Has("HOB") || Has("STOVE") || Has("COOKTOP") || Has("COOK_TOP") || Has("BURNER") || Has("GAS"))
                return RouteResult.To("hob", PlacementHint.AgainstWall, ComponentCatalog.Eqpm);
            if (Has("FRIDGE") || Has("REFRIGERATOR"))
                return RouteResult.To("fridge", PlacementHint.AgainstWall, ComponentCatalog.Eqpm);

            // Whole kitchen counter runs (note the "kithen" misspelling in some libraries).
            if (Has("KITCHEN") || Has("KITHEN")) return RouteResult.To("kitchen-counter", PlacementHint.AgainstWall, ComponentCatalog.Furn);

            if (Has("GYM") && Has("MACHINE")) return RouteResult.To("gym-equipment", PlacementHint.Free, ComponentCatalog.Eqpm);
            if (Has("WARDROBE") || Has("ALMIRAH")) return RouteResult.To("wardrobe", Wall(), ComponentCatalog.Furn);
            if (Has("SHOWER"))                return RouteResult.To("shower", Wall(), ComponentCatalog.Fixt);
            if (Has("MIRROR"))                return RouteResult.To("mirror", PlacementHint.WallMounted, ComponentCatalog.Furn);
            if (Has("TELEVISION") || u == "TV" || Has("TV_") || Has("_TV"))
                return RouteResult.To("tv", PlacementHint.WallMounted, ComponentCatalog.Eqpm);
            if (Has("SHOE"))                  return RouteResult.To("shoe-rack", PlacementHint.AgainstWall, ComponentCatalog.Furn);
            if (Has("SHOWCASE"))              return RouteResult.To("showcase", PlacementHint.AgainstWall, ComponentCatalog.Furn);
            if (Has("CENTER_TABLE") || Has("CENTRE_TABLE") || Has("COFFEE"))
                return RouteResult.To("coffee-table", PlacementHint.Centered, ComponentCatalog.Furn);
            if (Has("DESK") || (Has("STUDY") && Has("TABLE")))
                return RouteResult.To("desk", Wall(), ComponentCatalog.Furn);
            if (Has("WASHING_MACHINE"))       return RouteResult.To("washing-machine", PlacementHint.AgainstWall, ComponentCatalog.Eqpm);
            if (Has("URINAL"))                return RouteResult.To("urinal", PlacementHint.AgainstWall, ComponentCatalog.Fixt);
            if (Has("TOILET"))                return RouteResult.To("wc", PlacementHint.AgainstWall, ComponentCatalog.Fixt);
            if (Has("BASIN"))                 return RouteResult.To("washbasin", Wall(), ComponentCatalog.Fixt);
            if (Has("BATHTUB"))               return RouteResult.To("bathtub", Wall(), ComponentCatalog.Fixt);
            if (Has("CUPBOARD"))              return RouteResult.To("wardrobe", Wall(), ComponentCatalog.Furn);
            if (Has("SINGLE_BED"))            return RouteResult.To("bed-single", PlacementHint.AgainstWall, ComponentCatalog.Furn);
            if (Has("BED"))                   return RouteResult.To("bed-double", PlacementHint.AgainstWall, ComponentCatalog.Furn);
            if (Has("DINNING") || Has("DINING")) return RouteResult.To("dining-table", PlacementHint.Centered, ComponentCatalog.Furn);
            if (Has("SOFA") || Has("SEATER") || Has("SEAT_ARRANGEMENT") || Has("COUCH"))
                return RouteResult.To("sofa", Wall(), ComponentCatalog.Furn);
            if (Has("CHAIR"))                 return RouteResult.To("chair", PlacementHint.Free, ComponentCatalog.Furn);
            if (Has("CAR"))                   return RouteResult.To("car", PlacementHint.GridUnit, ComponentCatalog.Site);
            if (Has("TREE") || Has("PLANT"))  return RouteResult.To("plant", PlacementHint.Free, ComponentCatalog.Furn);
            if (Has("JALI"))                  return RouteResult.To("screen", PlacementHint.WallMounted, ComponentCatalog.Furn);
            if (Has("DECOR") || Has("DOCORATIVE")) return RouteResult.To("decor", PlacementHint.Free, ComponentCatalog.Furn);

            return RouteResult.Skip("unrecognized");
        }

        /// <summary>
        /// Classify every named block in the CURRENT drawing; when <paramref name="dryRun"/> is
        /// false, measure + register + persist each placeable block as a learned preset.
        /// </summary>
        public static LibImportResult ImportCurrent(Transaction tr, Database db, bool dryRun)
        {
            var result = new LibImportResult();
            if (!dryRun)
                WallXData.EnsureRegApp(tr, db);
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            foreach (ObjectId id in bt)
            {
                if (!(tr.GetObject(id, OpenMode.ForRead) is BlockTableRecord def))
                    continue;
                if (def.IsLayout || def.IsAnonymous || def.IsFromExternalReference)
                    continue;
                string name = def.Name;
                if (string.IsNullOrEmpty(name) || name.StartsWith("*"))
                    continue;

                RouteResult r = Classify(name);
                result.All.Add((name, r));
                if (!r.Place) { result.Skipped++; continue; }
                if (dryRun) { result.Registered++; continue; }
                try { RegisterOne(tr, db, name, def, r); result.Registered++; }
                catch { result.Failed++; }
            }
            return result;
        }

        /// <summary>
        /// Read a library DWG/DXF, clone every placeable block into the current drawing, then
        /// measure + register + persist each as a learned preset. Best-effort for DXF (DxfIn).
        /// </summary>
        public static LibImportResult ImportFromFile(Document doc, string path)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("Library file not found.", path);

            var result = new LibImportResult();
            Database destDb = doc.Database;
            var routes = new List<(string Name, RouteResult Route)>();
            var toClone = new ObjectIdCollection();

            using (var src = new Database(false, true))
            {
                if (Path.GetExtension(path).Equals(".dxf", StringComparison.OrdinalIgnoreCase))
                    src.DxfIn(path, null);
                else
                    src.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, false, null);

                using (Transaction st = src.TransactionManager.StartTransaction())
                {
                    var sbt = (BlockTable)st.GetObject(src.BlockTableId, OpenMode.ForRead);
                    foreach (ObjectId id in sbt)
                    {
                        if (!(st.GetObject(id, OpenMode.ForRead) is BlockTableRecord def))
                            continue;
                        if (def.IsLayout || def.IsAnonymous || def.IsFromExternalReference)
                            continue;
                        string name = def.Name;
                        if (string.IsNullOrEmpty(name) || name.StartsWith("*"))
                            continue;

                        RouteResult r = Classify(name);
                        result.All.Add((name, r));
                        if (r.Place) { toClone.Add(id); routes.Add((name, r)); }
                        else result.Skipped++;
                    }
                    st.Commit();
                }

                if (toClone.Count > 0)
                {
                    using (doc.LockDocument())
                    {
                        var map = new IdMapping();
                        destDb.WblockCloneObjects(toClone, destDb.BlockTableId, map,
                            DuplicateRecordCloning.Replace, false);
                    }
                }
            }

            using (doc.LockDocument())
            using (Transaction tr = destDb.TransactionManager.StartTransaction())
            {
                WallXData.EnsureRegApp(tr, destDb);
                var bt = (BlockTable)tr.GetObject(destDb.BlockTableId, OpenMode.ForRead);
                foreach ((string name, RouteResult r) in routes)
                {
                    if (!bt.Has(name)) { result.Failed++; continue; }
                    try
                    {
                        var def = (BlockTableRecord)tr.GetObject(bt[name], OpenMode.ForRead);
                        RegisterOne(tr, destDb, name, def, r);
                        result.Registered++;
                    }
                    catch { result.Failed++; }
                }
                tr.Commit();
            }
            return result;
        }

        private static void RegisterOne(Transaction tr, Database db, string name, BlockTableRecord def, RouteResult r)
        {
            LayerStandards.EnsureLayer(tr, db, r.Layer);
            PresetImporter.Measure(tr, def, out Footprint fp, out double cx, out double cy);
            var t = new PresetBlockType(PresetRouting.Canonical(r.Role), name, name, fp, cx, cy, r.Hint, r.Layer);
            TypeCatalog.Register(t);
            PresetStore.Save(tr, db, t);
        }
    }
}
