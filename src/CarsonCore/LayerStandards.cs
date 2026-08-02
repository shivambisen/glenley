using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(CarsonCore.LayerCommands))]

namespace CarsonCore
{
    /// <summary>One layer's standard definition: name, ACI color index, linetype, whether it
    /// starts locked (derived-only geometry the user must never grip-edit directly), and whether
    /// it starts hidden (derived data kept for the tools, not for the plot).</summary>
    public readonly struct LayerDef
    {
        public string Name { get; }
        public short Aci { get; }
        public string Linetype { get; }
        public bool Locked { get; }
        public bool Hidden { get; }

        public LayerDef(string name, short aci, string linetype, bool locked = false, bool hidden = false)
        {
            Name = name;
            Aci = aci;
            Linetype = linetype;
            Locked = locked;
            Hidden = hidden;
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
            // Doors read as woodwork (field fix: cyan looked like plumbing), glazing stays blue.
            new LayerDef("A-DOOR",    34, Continuous),  // brown        – doors
            new LayerDef("A-GLAZ",    5, Continuous),   // blue         – glazing / windows
            new LayerDef("A-SECT",    2, Continuous),   // yellow       – section markers
            new LayerDef("A-ELEV",    3, Continuous),   // green        – elevation markers
            new LayerDef("A-STAIR",   6, Continuous),   // magenta      – stairs
            new LayerDef("A-HATCH",   9, Continuous),   // light gray   – hatching / poché
            new LayerDef("A-ANNO",    7, Continuous),   // white/black  – annotation / text (field: match hand-drafted refs)
            // Yellow (field fix): red dimension strings read as errors/markups next to the plan.
            new LayerDef("A-DIMS",    2, Continuous),   // yellow       – dimensions
            new LayerDef("AXIS",      1, "CENTER"),     // red dash-dot – structural grid / axes
            new LayerDef("CENTERLINE", 8, "CENTER"),    // gray dash-dot – wall centerlines
            new LayerDef("COLS",      6, Continuous),   // magenta      – structural columns
            // Furniture/fixtures/equipment in a soft skin tone (field fix): white merged into the
            // white walls, and the loud green/cyan/blue before that shouted over them — ACI 31
            // reads as quiet warm linework distinct from the structure.
            new LayerDef("A-FURN",    31, Continuous),   // skin/tan – furniture
            new LayerDef("A-FLOR-FIXT", 31, Continuous), // skin/tan – plumbing fixtures
            new LayerDef("A-EQPM",    31, Continuous),   // skin/tan – appliances / equipment
            new LayerDef("A-SITE",    3, Continuous),   // green        – car / solar (external)
            // Locked: same reasoning as EXT/INT-WALLS above — RoomBuilder regenerates the boundary
            // wholesale from its wall-loop trace on every heal, and it sits close enough to the wall
            // centerline that leaving it grippable competes for picks with the wall's real master.
            // Hidden (field fix): the boundary crosses every cased/door opening, so on screen it
            // read as "the wall is still there". The polyline stays for the tools; the layer is off.
            new LayerDef("A-AREA",    30, Continuous, locked: true, hidden: true),  // orange – room boundaries / area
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
            ltr.IsOff = def.Hidden;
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

        /// <summary>Re-apply the standard color/linetype to every STANDARD layer that already
        /// exists in the drawing (lock state untouched). This is the explicit, user-invoked
        /// counterpart to the creation-only <see cref="EnsureLayer"/> — how an existing drawing
        /// picks up a palette change without EnsureLayer ever clobbering user edits silently.
        /// Returns how many layers were re-synced.</summary>
        public static int SyncColors(Transaction tr, Database db)
        {
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            int n = 0;
            foreach (LayerDef d in Standard)
            {
                if (!lt.Has(d.Name))
                    continue;
                var ltr = (LayerTableRecord)tr.GetObject(lt[d.Name], OpenMode.ForWrite);
                ltr.Color = Color.FromColorIndex(ColorMethod.ByAci, d.Aci);
                ObjectId lin = EnsureLinetype(tr, db, d.Linetype);
                if (!lin.IsNull)
                    ltr.LinetypeObjectId = lin;
                // Standard-hidden layers (A-AREA) are re-hidden; a layer the USER turned off is
                // never force-shown — visibility only ever syncs in the quieter direction.
                if (d.Hidden)
                    ltr.IsOff = true;
                n++;
            }
            return n;
        }

        /// <summary>The annotation text style (room tags, schedules-adjacent text): SIMPLEX —
        /// the plain single-stroke drafting font of a hand-lettered plan. Created on first use;
        /// an existing style is reused untouched.</summary>
        public static ObjectId EnsureAnnoStyle(Transaction tr, Database db)
        {
            const string name = "CARSON-ANNO";
            var st = (TextStyleTable)tr.GetObject(db.TextStyleTableId, OpenMode.ForRead);
            if (st.Has(name))
                return st[name];
            var rec = new TextStyleTableRecord
            {
                Name = name,
                FileName = "simplex.shx",
            };
            st.UpgradeOpen();
            ObjectId id = st.Add(rec);
            tr.AddNewlyCreatedDBObject(rec, true);
            return id;
        }

        /// <summary>
        /// Resolve a linetype ObjectId, loading it from acad.lin if it is not already in the
        /// table. Falls back to Continuous on any failure so layer creation never aborts.
        /// </summary>
        internal static ObjectId EnsureLinetype(Transaction tr, Database db, string linetype)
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

    /// <summary>CCLAYERSYNC — re-apply the standard palette to the drawing's existing standard
    /// layers (the explicit upgrade path; EnsureLayer itself never recolors — Stage 31).</summary>
    public class LayerCommands
    {
        [CommandMethod("CCLAYERSYNC")]
        public void CcLayerSync()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            int n = 0;
            Txn.Run((tr, db) => n = LayerStandards.SyncColors(tr, db));
            ed.WriteMessage($"\n{n} standard layer(s) re-synced to the Glenley palette " +
                            "(colors + linetypes; lock states untouched).\n");
        }
    }
}
