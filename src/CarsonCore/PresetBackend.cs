using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// A learned-preset component: it draws by inserting an imported block definition (a real
    /// DWG/DXF block the user has ingested) and carries a MEASURED footprint so the solver places +
    /// collision-checks it exactly like a procedural component. Registered into the SAME TypeCatalog
    /// under its routed <see cref="Role"/>, so a role's procedural symbol and its presets share one
    /// swap group. This is the primary furniture source; procedural is the fallback.
    /// </summary>
    public sealed class PresetBlockType : IComponentType
    {
        public string Family { get; }          // routed role (== Role)
        public string Key { get; }             // == BlockName (unique within the role)
        public string Display { get; }
        public string Role => Family;
        public Footprint Footprint { get; }
        public PlacementHint Hint { get; }
        public bool IsPreset => true;
        public string FurnitureLayer { get; }

        public string BlockName { get; }
        public double OffsetX { get; }         // block-extents centre, so we can centre on the origin
        public double OffsetY { get; }

        public PresetBlockType(string role, string blockName, string display, Footprint fp,
                               double offX, double offY, PlacementHint hint, string layer)
        {
            Family = role;
            BlockName = blockName;
            Key = blockName;
            Display = string.IsNullOrEmpty(display) ? blockName : display;
            Footprint = fp;
            OffsetX = offX;
            OffsetY = offY;
            Hint = hint;
            FurnitureLayer = layer;
        }

        /// <summary>Render the learned block's geometry to a pen (used by the preview): every
        /// curve is sampled to a polyline in the local, centred frame.</summary>
        public void PaintFrom(Transaction tr, Database db, ComponentPen pen)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            if (!bt.Has(BlockName))
            {
                pen.Outline();
                return;
            }
            var def = (BlockTableRecord)tr.GetObject(bt[BlockName], OpenMode.ForRead);
            foreach (ObjectId id in def)
            {
                if (!(tr.GetObject(id, OpenMode.ForRead) is Curve cv))
                    continue;
                try
                {
                    Autodesk.AutoCAD.Geometry.Curve3d ge = cv.GetGeCurve();
                    Autodesk.AutoCAD.Geometry.Interval iv = ge.GetInterval();
                    const int N = 24;
                    var pts = new (double x, double y)[N + 1];
                    for (int i = 0; i <= N; i++)
                    {
                        double t = iv.LowerBound + (iv.UpperBound - iv.LowerBound) * i / N;
                        Point3d q = ge.EvaluatePoint(t);
                        pts[i] = (q.X - OffsetX, q.Y - OffsetY);
                    }
                    pen.Poly(false, pts);
                }
                catch { /* skip un-sampleable geometry (text, etc.) */ }
            }
        }

        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord btr)
        {
            Database db = btr.Database;
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            if (bt.Has(BlockName))
            {
                // Insert the learned block, shifted so its extents centre sits on the local origin.
                var br = new BlockReference(new Point3d(-OffsetX, -OffsetY, 0), bt[BlockName]) { Layer = "0" };
                btr.AppendEntity(br);
                tr.AddNewlyCreatedDBObject(br, true);
            }
            else
            {
                // Block definition not present in this drawing — draw the measured footprint as a
                // placeholder so placement + collision still work.
                new AcadPen(tr, btr, Footprint).Outline();
            }
        }
    }

    /// <summary>
    /// Imports DWG/DXF blocks into the catalog: measures each block's footprint (extents) so it can
    /// be placed + collision-checked, routes it to a role, and registers a <see cref="PresetBlockType"/>.
    /// </summary>
    public static class PresetImporter
    {
        /// <summary>Learn an existing (named) block reference already in the drawing.</summary>
        public static PresetBlockType LearnFromBlockRef(Transaction tr, Database db, ObjectId brId,
                                                        string role, PlacementHint hint, string layer)
        {
            if (!(tr.GetObject(brId, OpenMode.ForRead) is BlockReference br))
                throw new InvalidOperationException("Not a block reference.");
            var def = (BlockTableRecord)tr.GetObject(br.BlockTableRecord, OpenMode.ForRead);
            if (def.IsAnonymous || def.IsFromExternalReference)
                throw new InvalidOperationException("Pick a named (non-anonymous) block.");

            Measure(tr, def, out Footprint fp, out double cx, out double cy);
            return Build(tr, db, def.Name, role, fp, cx, cy, hint, layer);
        }

        /// <summary>Import a block from a DWG/DXF file as a new block definition, then learn it.</summary>
        public static PresetBlockType ImportFromFile(Transaction tr, Database db, string path,
                                                     string role, PlacementHint hint, string layer)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("Block file not found.", path);

            string blockName = SafeBlockName(Path.GetFileNameWithoutExtension(path));
            using (var src = new Database(false, true))
            {
                src.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, false, null);
                // Bring the source model space in as a block definition named after the file.
                db.Insert(blockName, src, true);
            }

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            if (!bt.Has(blockName))
                throw new InvalidOperationException("Import produced no block.");
            var def = (BlockTableRecord)tr.GetObject(bt[blockName], OpenMode.ForRead);
            Measure(tr, def, out Footprint fp, out double cx, out double cy);
            return Build(tr, db, blockName, role, fp, cx, cy, hint, layer);
        }

        private static PresetBlockType Build(Transaction tr, Database db, string blockName, string role,
                                             Footprint fp, double cx, double cy, PlacementHint hint, string layer)
        {
            string canon = PresetRouting.Canonical(role);
            var preset = new PresetBlockType(canon, blockName, blockName, fp, cx, cy, hint, layer);
            TypeCatalog.Register(preset);
            PresetStore.Save(tr, db, preset);
            return preset;
        }

        /// <summary>Footprint (W×D) and extents centre of a block definition, in its own coords.</summary>
        internal static void Measure(Transaction tr, BlockTableRecord def, out Footprint fp, out double cx, out double cy)
        {
            bool any = false;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (ObjectId oid in def)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent))
                    continue;
                Extents3d ext;
                try { ext = ent.GeometricExtents; }
                catch { continue; }
                any = true;
                minX = Math.Min(minX, ext.MinPoint.X); minY = Math.Min(minY, ext.MinPoint.Y);
                maxX = Math.Max(maxX, ext.MaxPoint.X); maxY = Math.Max(maxY, ext.MaxPoint.Y);
            }
            if (!any)
            {
                fp = new Footprint(600, 600); cx = 0; cy = 0; return;
            }
            fp = new Footprint(Math.Max(1.0, maxX - minX), Math.Max(1.0, maxY - minY));
            cx = (minX + maxX) / 2.0;
            cy = (minY + maxY) / 2.0;
        }

        private static string SafeBlockName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return "PRESET";
            var sb = new System.Text.StringBuilder();
            foreach (char c in raw)
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.ToString();
        }
    }

    /// <summary>
    /// Persists learned presets in a named-object dictionary so they re-register on reopening the
    /// drawing (the block definitions live in the same drawing). Mirrors the catalog at the data level.
    /// </summary>
    public static class PresetStore
    {
        public const string DictName = "CARSON_PRESETS";

        private static DBDictionary GetDict(Transaction tr, Database db, bool create)
        {
            var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            if (nod.Contains(DictName))
                return (DBDictionary)tr.GetObject(nod.GetAt(DictName), OpenMode.ForWrite);
            if (!create)
                return null;
            nod.UpgradeOpen();
            var dict = new DBDictionary();
            nod.SetAt(DictName, dict);
            tr.AddNewlyCreatedDBObject(dict, true);
            return dict;
        }

        public static void Save(Transaction tr, Database db, PresetBlockType t)
        {
            DBDictionary dict = GetDict(tr, db, true);
            var rb = new ResultBuffer(
                new TypedValue((int)DxfCode.Text, t.BlockName),
                new TypedValue((int)DxfCode.Text, t.Role),
                new TypedValue((int)DxfCode.Text, t.Display),
                new TypedValue((int)DxfCode.Real, t.Footprint.Width),
                new TypedValue((int)DxfCode.Real, t.Footprint.Depth),
                new TypedValue((int)DxfCode.Real, t.OffsetX),
                new TypedValue((int)DxfCode.Real, t.OffsetY),
                new TypedValue((int)DxfCode.Int16, (short)t.Hint),
                new TypedValue((int)DxfCode.Text, t.FurnitureLayer));
            var xrec = new Xrecord { Data = rb };
            dict.SetAt(t.BlockName, xrec);
            tr.AddNewlyCreatedDBObject(xrec, true);
        }

        /// <summary>Re-register every stored preset into the catalog (idempotent). Returns the count.</summary>
        public static int ReloadInto(Transaction tr, Database db)
        {
            DBDictionary dict = GetDict(tr, db, false);
            if (dict == null)
                return 0;
            int n = 0;
            foreach (DBDictionaryEntry e in dict)
            {
                if (!(tr.GetObject(e.Value, OpenMode.ForRead) is Xrecord xrec))
                    continue;
                PresetBlockType t = Parse(xrec.Data);
                if (t != null) { TypeCatalog.Register(t); n++; }
            }
            return n;
        }

        private static PresetBlockType Parse(ResultBuffer rb)
        {
            if (rb == null)
                return null;
            try
            {
                TypedValue[] v = rb.AsArray();
                if (v.Length < 9)
                    return null;
                return new PresetBlockType(
                    role: Convert.ToString(v[1].Value),
                    blockName: Convert.ToString(v[0].Value),
                    display: Convert.ToString(v[2].Value),
                    fp: new Footprint(Convert.ToDouble(v[3].Value), Convert.ToDouble(v[4].Value)),
                    offX: Convert.ToDouble(v[5].Value),
                    offY: Convert.ToDouble(v[6].Value),
                    hint: (PlacementHint)Convert.ToInt16(v[7].Value),
                    layer: Convert.ToString(v[8].Value));
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Preset-preference routing: maps a generic component ROLE (wc, kitchen-counter, bed-double,
    /// sofa, car…) to the best matching catalog entry — a learned preset first, the procedural
    /// component as fallback. Mirrors the old repo's CategoryAliases / TryBuildPreferred. The
    /// furnishing engine (Stage 11) resolves every template component through this.
    /// </summary>
    public static class PresetRouting
    {
        // Synonym → canonical role/family. Keys are normalised (lower, hyphenated).
        private static readonly Dictionary<string, string> Aliases =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "toilet", "wc" }, { "water-closet", "wc" }, { "loo", "wc" },
            { "basin", "washbasin" }, { "lavatory", "washbasin" }, { "vanity", "washbasin" }, { "wash-basin", "washbasin" },
            { "couch", "sofa" }, { "settee", "sofa" },
            { "bed", "bed-double" }, { "double-bed", "bed-double" }, { "queen", "bed-double" },
            { "king", "bed-king" }, { "king-bed", "bed-king" }, { "single-bed", "bed-single" },
            // "kitchen-counter" is its own role (full counter-run layouts); a single cabinet is "kitchen-base".
            { "counter", "kitchen-counter" }, { "kitchen-layout", "kitchen-counter" },
            { "base-cabinet", "kitchen-base" }, { "cabinet", "kitchen-base" },
            { "overhead", "kitchen-overhead" }, { "wall-cabinet", "kitchen-overhead" }, { "overhead-cabinet", "kitchen-overhead" },
            { "cooktop", "hob" }, { "stove", "hob" }, { "range", "hob" },
            { "refrigerator", "fridge" }, { "freezer", "fridge" },
            { "television", "tv" },
            { "parking", "car" }, { "vehicle", "car" }, { "stall", "car" }, { "parking-stall", "car" },
            { "pv", "solar-panel" }, { "panel", "solar-panel" }, { "solar", "solar-panel" },
            { "table", "dining-table" }, { "dining", "dining-table" },
            { "conference", "conference-table" }, { "coffee", "coffee-table" },
            { "tub", "bathtub" }, { "bath", "bathtub" },
            { "closet", "wardrobe" }, { "almirah", "wardrobe" }, { "cupboard", "wardrobe" },
        };

        /// <summary>Normalise a role string and resolve aliases to the canonical family.</summary>
        public static string Canonical(string role)
        {
            if (string.IsNullOrWhiteSpace(role))
                return role;
            string norm = role.Trim().ToLowerInvariant().Replace(' ', '-').Replace("_", "-");
            return Aliases.TryGetValue(norm, out string canon) ? canon : norm;
        }

        /// <summary>
        /// Resolve a role to the best catalog entry: a learned preset if one is routed to this role,
        /// otherwise the procedural component, otherwise null.
        /// </summary>
        public static IComponentType Resolve(string role)
        {
            string family = Canonical(role);
            var entries = TypeCatalog.ForFamily(family).OfType<IComponentType>().ToList();
            if (entries.Count == 0)
                return null;
            return entries.FirstOrDefault(t => t.IsPreset) ?? entries.FirstOrDefault(t => !t.IsPreset) ?? entries[0];
        }

        public static bool TryResolvePreferred(string role, out IComponentType type)
        {
            type = Resolve(role);
            return type != null;
        }

        /// <summary>All component roles currently in the catalog (canonical families), sorted.</summary>
        public static List<string> AllRoles()
        {
            var roles = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string fam in TypeCatalog.Families())
                if (TypeCatalog.ForFamily(fam).Any(t => t is IComponentType))
                    roles.Add(fam);
            return roles.ToList();
        }
    }
}
