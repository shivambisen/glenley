using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    /// <summary>One layer's standard definition: name, ACI color index, linetype, and whether it
    /// starts locked (derived-only geometry the user must never grip-edit directly).</summary>
    public readonly struct LayerDef
    {
        public string Name { get; }
        public short Aci { get; }
        public string Linetype { get; }
        public bool Locked { get; }

        public LayerDef(string name, short aci, string linetype, bool locked = false)
        {
            Name = name;
            Aci = aci;
            Linetype = linetype;
            Locked = locked;
        }
    }

    /// <summary>
    /// Central registry of the layers Glenley uses, each mapped to an ACI color and linetype.
    /// <see cref="EnsureLayer"/> is creation-only: it never recolors or otherwise modifies a
    /// layer that already exists, so it is safe to call repeatedly and over user drawings.
    /// </summary>
    public static class LayerStandards
    {
        public const string Continuous = "Continuous";

        /// <summary>The standard layer set. ACI colors are chosen to be visually distinct.</summary>
        public static readonly IReadOnlyList<LayerDef> Standard = new List<LayerDef>
        {
            // Locked: the double-line wall face is DERIVED (WallHealer regenerates it wholesale
            // from the AXIS centerline on every heal). Grip-editing it directly would look like it
            // worked, then get silently erased and redrawn from the untouched AXIS on the next
            // heal — the user's edit vanishes and every tool keeps reporting the old geometry.
            // Locking forces edits onto the AXIS/CENTERLINE layer, the actual editable master.
            new LayerDef("EXT-WALLS", 7, Continuous, locked: true),   // white/black  – exterior walls
            new LayerDef("INT-WALLS", 8, Continuous, locked: true),   // dark gray    – interior walls
            new LayerDef("A-DOOR",    4, Continuous),   // cyan         – doors
            new LayerDef("A-GLAZ",    5, Continuous),   // blue         – glazing / windows
            new LayerDef("A-SECT",    2, Continuous),   // yellow       – section markers
            new LayerDef("A-ELEV",    3, Continuous),   // green        – elevation markers
            new LayerDef("A-STAIR",   6, Continuous),   // magenta      – stairs
            new LayerDef("A-HATCH",   9, Continuous),   // light gray   – hatching / poché
            new LayerDef("A-ANNO",    2, Continuous),   // yellow       – annotation / text
            new LayerDef("A-DIMS",    1, Continuous),   // red          – dimensions
            new LayerDef("AXIS",      1, "CENTER"),     // red dash-dot – structural grid / axes
            new LayerDef("CENTERLINE", 8, "CENTER"),    // gray dash-dot – wall centerlines
            new LayerDef("COLS",      6, Continuous),   // magenta      – structural columns
            new LayerDef("A-FURN",    3, Continuous),   // green        – furniture
            new LayerDef("A-FLOR-FIXT", 4, Continuous), // cyan         – plumbing fixtures
            new LayerDef("A-EQPM",    5, Continuous),   // blue         – appliances / equipment
            new LayerDef("A-SITE",    3, Continuous),   // green        – car / solar (external)
            // Locked: same reasoning as EXT/INT-WALLS above — RoomBuilder regenerates the boundary
            // wholesale from its wall-loop trace on every heal, and it sits close enough to the wall
            // centerline that leaving it grippable competes for picks with the wall's real master.
            new LayerDef("A-AREA",    30, Continuous, locked: true),  // orange – room boundaries / area
            new LayerDef("S-BEAM",    30, "HIDDEN"),    // orange dashed – beams (overhead in plan)
            new LayerDef("S-SLAB",    8,  Continuous),  // gray         – floor slabs
            new LayerDef("S-FNDN",    2,  Continuous),  // yellow       – plinth / foundation
            new LayerDef("S-PARAPET", 4,  Continuous),  // cyan         – parapet / terrace
        };

        /// <summary>All standard layer names, in declaration order.</summary>
        public static IEnumerable<string> AllNames => Standard.Select(d => d.Name);

        /// <summary>
        /// Ensure a single layer exists. If it is already present, its ObjectId is returned
        /// unchanged — color and linetype are NOT touched (non-clobbering). If it is missing,
        /// it is created from its <see cref="LayerDef"/> (or a sensible default if the name is
        /// not in the standard set).
        /// </summary>
        public static ObjectId EnsureLayer(Transaction tr, Database db, string name)
        {
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (lt.Has(name))
                return lt[name]; // already exists – leave it exactly as the user has it

            LayerDef def = FindDef(name);

            var ltr = new LayerTableRecord
            {
                Name = name,
                Color = Color.FromColorIndex(ColorMethod.ByAci, def.Aci),
            };

            ObjectId linetypeId = EnsureLinetype(tr, db, def.Linetype);
            if (!linetypeId.IsNull)
                ltr.LinetypeObjectId = linetypeId;

            lt.UpgradeOpen();
            ObjectId id = lt.Add(ltr);
            tr.AddNewlyCreatedDBObject(ltr, true);
            ltr.IsLocked = def.Locked;   // set after append — IsLocked can't be set pre-add
            return id;
        }

        /// <summary>Lock or unlock a layer for the duration of a programmatic derived-geometry
        /// regen (see EXT-WALLS/INT-WALLS in <see cref="Standard"/>). No-op if the layer doesn't
        /// exist yet — nothing to unlock before its first heal creates it.</summary>
        public static void SetLocked(Transaction tr, Database db, string name, bool locked)
        {
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (!lt.Has(name))
                return;
            var ltr = (LayerTableRecord)tr.GetObject(lt[name], OpenMode.ForWrite);
            ltr.IsLocked = locked;
        }

        /// <summary>Ensure every standard layer exists. Idempotent.</summary>
        public static void EnsureAll(Transaction tr, Database db)
        {
            foreach (LayerDef d in Standard)
                EnsureLayer(tr, db, d.Name);
        }

        private static LayerDef FindDef(string name)
        {
            foreach (LayerDef d in Standard)
                if (string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase))
                    return d;
            // Unknown layer: white + continuous.
            return new LayerDef(name, 7, Continuous);
        }

        /// <summary>
        /// Resolve a linetype ObjectId, loading it from acad.lin if it is not already in the
        /// table. Falls back to Continuous on any failure so layer creation never aborts.
        /// </summary>
        private static ObjectId EnsureLinetype(Transaction tr, Database db, string linetype)
        {
            if (string.IsNullOrEmpty(linetype) ||
                string.Equals(linetype, Continuous, StringComparison.OrdinalIgnoreCase))
                return db.ContinuousLinetype;

            var ltt = (LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead);
            if (ltt.Has(linetype))
                return ltt[linetype];

            try
            {
                db.LoadLineTypeFile(linetype, "acad.lin");
                ltt = (LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead);
                if (ltt.Has(linetype))
                    return ltt[linetype];
            }
            catch
            {
                // Linetype not available – fall through to Continuous.
            }

            return db.ContinuousLinetype;
        }
    }
}
