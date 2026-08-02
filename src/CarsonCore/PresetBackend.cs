using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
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
        public PlacementHint Hint { get; }
        public bool IsPreset => true;
        public string FurnitureLayer { get; }

        public string BlockName { get; }
        public double OffsetX { get; }         // block-extents centre, so we can centre on the origin
        public double OffsetY { get; }

        /// <summary>Quarter-turn correction (0/90/180/270°), baked into every draw/preview: a
        /// library author draws a block facing whichever way the file happened to be laid out,
        /// and the placement engine cannot see "front" in raw linework — so the user teaches it
        /// ONCE per preset (CCPRESETROT) and the fix persists with the preset. The solver's
        /// back-to-wall convention (+Y = back) then holds for learned blocks too.</summary>
        public int RotDeg { get; set; }

        /// <summary>The footprint as MEASURED on the un-rotated block — what the store persists.</summary>
        public Footprint RawFootprint { get; }

        /// <summary>The placement footprint: W/D swap under an odd quarter-turn correction.</summary>
        public Footprint Footprint
            => RotDeg % 180 == 0 ? RawFootprint : new Footprint(RawFootprint.Depth, RawFootprint.Width);

        public PresetBlockType(string role, string blockName, string display, Footprint fp,
                               double offX, double offY, PlacementHint hint, string layer,
                               int rotDeg = 0)
        {
            Family = role;
            BlockName = blockName;
            Key = blockName;
            Display = string.IsNullOrEmpty(display) ? blockName : display;
            RawFootprint = fp;
            OffsetX = offX;
            OffsetY = offY;
            Hint = hint;
            FurnitureLayer = layer;
            RotDeg = ((rotDeg % 360) + 360) % 360;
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
            double rad = RotDeg * Math.PI / 180.0;
            double rc = Math.Cos(rad), rs = Math.Sin(rad);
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
                        double px = q.X - OffsetX, py = q.Y - OffsetY;
                        pts[i] = (px * rc - py * rs, px * rs + py * rc);   // centre, then quarter-turn fix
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
                // Insert the learned block centred on the local origin with the persisted
                // quarter-turn fix: local point b must land at R·(b − C), and a BlockReference
                // maps b → Position + R·b, so Position = R·(−C).
                double rad = RotDeg * Math.PI / 180.0;
                double rc = Math.Cos(rad), rs = Math.Sin(rad);
                var pos = new Point3d(-(OffsetX * rc - OffsetY * rs), -(OffsetX * rs + OffsetY * rc), 0);
                var br = new BlockReference(pos, bt[BlockName]) { Layer = "0", Rotation = rad };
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
                // RAW footprint (as measured on the un-rotated block): the type re-derives the
                // placement footprint from RotDeg, so persisting the swapped one would double-swap.
                new TypedValue((int)DxfCode.Real, t.RawFootprint.Width),
                new TypedValue((int)DxfCode.Real, t.RawFootprint.Depth),
                new TypedValue((int)DxfCode.Real, t.OffsetX),
                new TypedValue((int)DxfCode.Real, t.OffsetY),
                new TypedValue((int)DxfCode.Int16, (short)t.Hint),
                new TypedValue((int)DxfCode.Text, t.FurnitureLayer),
                new TypedValue((int)DxfCode.Int16, (short)t.RotDeg));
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
                    layer: Convert.ToString(v[8].Value),
                    rotDeg: v.Length >= 10 ? Convert.ToInt16(v[9].Value) : 0);   // pre-Stage-32 records: 0
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Machine-level memory of the user's block library (field fix: "we had imported presets —
    /// use those assets"). Learned presets live PER-DRAWING (NOD records + the block definitions
    /// themselves), so a fresh drawing had none and every furnish fell back to the procedural
    /// symbols even though the user had a beautiful library. CCLIBIMPORT remembers the library
    /// file here; every furnish/generate/build entry point then auto-imports it into a drawing
    /// that has no presets yet. Interactive only — headless (the eval) never auto-imports, so
    /// acceptance runs stay deterministic regardless of what a dev machine remembers.
    /// </summary>
    public static class PresetLibrary
    {
        // Drawings already checked this session — the auto-import must not re-read the library
        // file on every furnish call.
        private static readonly HashSet<string> Checked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static string ConfigPath
            => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "CarsonCore", "preset-library.txt");

        /// <summary>Remember the library file the user imported (called by CCLIBIMPORT → File).</summary>
        public static void Remember(string libraryPath) => Remember(libraryPath, ConfigPath);

        internal static void Remember(string libraryPath, string configPath)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(configPath));
                File.WriteAllText(configPath, libraryPath ?? string.Empty);
            }
            catch { /* remembering is best-effort — the import itself already succeeded */ }
        }

        /// <summary>The remembered library path, or null when none is set or the file is gone.</summary>
        public static string Remembered() => Remembered(ConfigPath);

        internal static string Remembered(string configPath)
        {
            try
            {
                if (!File.Exists(configPath))
                    return null;
                string p = File.ReadAllText(configPath).Trim();
                return p.Length > 0 && File.Exists(p) ? p : null;
            }
            catch { return null; }
        }

        /// <summary>Ensure the remembered library's presets exist in this document's drawing.
        /// No-op headless, with no remembered library, when the drawing already carries presets,
        /// or when this drawing was checked earlier in the session. Returns a short note for the
        /// tool result / command line ("" = nothing to report).</summary>
        public static string AutoImport(Document doc)
        {
            if (CarsonApp.Headless || doc == null)
                return string.Empty;
            string lib = Remembered();
            if (lib == null || !Checked.Add(doc.Name ?? string.Empty))
                return string.Empty;

            bool hasPresets = false;
            try { Txn.Run((tr, db) => hasPresets = PresetStore.ReloadInto(tr, db) > 0); } catch { }
            if (hasPresets)
                return string.Empty;
            try
            {
                LibImportResult res = PresetAutoRouter.ImportFromFile(doc, lib);
                return res.Registered > 0
                    ? $"preset library auto-loaded: {res.Registered} block(s) from {Path.GetFileName(lib)}"
                    : string.Empty;
            }
            catch { return string.Empty; }   // a broken library must never block furnishing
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
