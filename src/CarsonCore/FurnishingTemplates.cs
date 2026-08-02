using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace CarsonCore
{
    /// <summary>Primary placement rule for a template component (the §3 vocabulary).</summary>
    public enum PlacementRule
    {
        AgainstWall,   // back to a wall
        Corner,        // tucked into a corner
        Centered,      // centred in the room / on a wall
        WallMounted,   // thin element on a wall face (TV, mirror, overhead)
        CounterRun,    // run along the wall(s) (kitchen counter / overhead)
        GridUnit,      // tile across the room (parking, solar, seating)
        Perimeter,     // arrange around a centred item (chairs around a table)
        Free,          // no constraint
    }

    /// <summary>Template arrangement (rule-placed list) vs. grid/array tiling.</summary>
    public enum FurnishStrategy { Template, Grid }

    /// <summary>
    /// One component in a furnishing template: a Stage-8 catalog role + its placement rule and
    /// modifiers. <see cref="Priority"/> ranks importance (1 = highest, placed first / dropped last
    /// when space is tight). <see cref="Count"/> = how many (0 = "as many as fit").
    /// </summary>
    public sealed class TemplateItem
    {
        public string Role;
        public PlacementRule Rule;
        public int Priority = 1;
        public int Count = 1;          // 0 = fill (grid / run)
        public double Clearance;       // required gap around it, mm (0 = engine default)
        public bool FaceInto;          // orient toward the room centre
        public bool TileHatch;         // counter/floor tile hatch under/around it
        // Stage 32: an item that only joins when a LEARNED PRESET is routed to its role (there
        // is no procedural fallback for it), replacing the itemized roles it Covers — e.g. a
        // library's full kitchen-counter block stands in for base run + sink + hob + overheads.
        public bool PresetOnly;
        public string[] Covers = Array.Empty<string>();

        public override string ToString()
        {
            var mods = new List<string>();
            if (Count == 0) mods.Add("fill"); else if (Count > 1) mods.Add($"×{Count}");
            if (Clearance > 0) mods.Add($"clear {Clearance:0}");
            if (FaceInto) mods.Add("face-in");
            if (TileHatch) mods.Add("tile");
            if (PresetOnly) mods.Add("preset-only");
            string m = mods.Count > 0 ? "  (" + string.Join(", ", mods) + ")" : "";
            return $"P{Priority}  {Role,-16} {Rule}{m}";
        }
    }

    /// <summary>A per-room-type furnishing recipe: components + rules (or a grid unit), data-driven.</summary>
    public sealed class FurnishingTemplate
    {
        public string RoomType;
        public FurnishStrategy Strategy = FurnishStrategy.Template;
        public List<TemplateItem> Items = new List<TemplateItem>();
        public bool FloorTileHatch;    // wet rooms / kitchens get a floor tile fill
        public double GridGapX;        // grid strategy: gap between units across, mm
        public double GridGapY;        // grid strategy: gap between rows, mm
        public string Note = "";       // free note (tilt, accessible-stall sizing, etc.)
    }

    /// <summary>
    /// The authored furnishing templates (room-types-and-furnishing.md §3), as pure data. Each
    /// references Stage-8 catalog roles only; <see cref="Validate"/> confirms every role resolves.
    /// No placement/collision solving here — that is Stage 11.
    /// </summary>
    public static class FurnishingTemplates
    {
        private static readonly Dictionary<string, FurnishingTemplate> ByRoomType = Build();

        public static FurnishingTemplate For(string roomType)
            => roomType != null && ByRoomType.TryGetValue(roomType, out FurnishingTemplate t) ? t : null;

        public static bool Has(string roomType) => roomType != null && ByRoomType.ContainsKey(roomType);

        public static IEnumerable<string> RoomTypes => ByRoomType.Keys;

        private static TemplateItem It(string role, PlacementRule rule, int prio, int count = 1,
                                       double clr = 0, bool face = false, bool tile = false)
            => new TemplateItem { Role = role, Rule = rule, Priority = prio, Count = count, Clearance = clr, FaceInto = face, TileHatch = tile };

        private static Dictionary<string, FurnishingTemplate> Build()
        {
            var d = new Dictionary<string, FurnishingTemplate>(StringComparer.OrdinalIgnoreCase);
            void Add(FurnishingTemplate t) => d[t.RoomType] = t;

            // Toilet / bath: WC + vanity + corner shower + mirror + floor/wall tile.
            Add(new FurnishingTemplate
            {
                RoomType = "toilet", FloorTileHatch = true,
                Items =
                {
                    It("wc", PlacementRule.AgainstWall, 1),
                    It("washbasin", PlacementRule.AgainstWall, 2, tile: true),
                    It("shower", PlacementRule.Corner, 3, clr: 600),
                    It("mirror", PlacementRule.WallMounted, 4),
                },
            });

            // Kitchen: counter run (base + overhead) + sink + hob + fridge + floor tile. When
            // the user's library carries a whole counter-run block (routed to kitchen-counter),
            // that ONE beautiful preset stands in for the itemized run/sink/hob/overheads — the
            // fridge stays separate either way. See EffectiveItems.
            Add(new FurnishingTemplate
            {
                RoomType = "kitchen", FloorTileHatch = true,
                Items =
                {
                    new TemplateItem
                    {
                        Role = "kitchen-counter", Rule = PlacementRule.AgainstWall, Priority = 1,
                        PresetOnly = true,
                        Covers = new[] { "kitchen-base", "sink", "hob", "kitchen-overhead" },
                    },
                    It("kitchen-base", PlacementRule.CounterRun, 1, count: 0, tile: true),
                    It("sink", PlacementRule.AgainstWall, 2),
                    It("hob", PlacementRule.AgainstWall, 3, clr: 300),
                    It("fridge", PlacementRule.AgainstWall, 4),
                    It("kitchen-overhead", PlacementRule.CounterRun, 5, count: 0),
                },
            });

            // Bedroom: bed centred on a wall + bedside tables + wardrobe + wall-mounted TV.
            Add(new FurnishingTemplate
            {
                RoomType = "bedroom",
                Items =
                {
                    It("bed-double", PlacementRule.Centered, 1, face: true, clr: 600),
                    It("wardrobe", PlacementRule.AgainstWall, 2),
                    It("bedside-table", PlacementRule.AgainstWall, 3, count: 2),
                    It("tv", PlacementRule.WallMounted, 4, face: true),
                },
            });

            // Master bedroom: as bedroom, king bed.
            Add(new FurnishingTemplate
            {
                RoomType = "master-bed",
                Items =
                {
                    // 600 like the double bed: 700 of all-round inflation starves the pose search
                    // in a program-minimum master (3.5 m) once the door swings are keep-outs.
                    It("bed-king", PlacementRule.Centered, 1, face: true, clr: 600),
                    It("wardrobe", PlacementRule.AgainstWall, 2),
                    It("bedside-table", PlacementRule.AgainstWall, 3, count: 2),
                    It("tv", PlacementRule.WallMounted, 4, face: true),
                },
            });

            // Living: sofa set + coffee table + wall-mounted TV + console + armchairs.
            Add(new FurnishingTemplate
            {
                RoomType = "living",
                Items =
                {
                    It("sofa", PlacementRule.AgainstWall, 1, face: true),
                    It("coffee-table", PlacementRule.Centered, 2),
                    It("tv", PlacementRule.WallMounted, 3, face: true),
                    It("console", PlacementRule.AgainstWall, 4),
                    It("chair", PlacementRule.Free, 5, count: 2, face: true),
                },
            });

            // Dining: table centred + chairs around it.
            Add(new FurnishingTemplate
            {
                RoomType = "dining",
                Items =
                {
                    It("dining-table", PlacementRule.Centered, 1),
                    It("chair", PlacementRule.Perimeter, 2, count: 6, clr: 150),
                },
            });

            // Conference hall: table centred + chairs around + screen on the end wall.
            Add(new FurnishingTemplate
            {
                RoomType = "conference",
                Items =
                {
                    It("conference-table", PlacementRule.Centered, 1),
                    It("chair", PlacementRule.Perimeter, 2, count: 8, clr: 150),
                    It("tv", PlacementRule.WallMounted, 3, face: true),
                },
            });

            // ICU: patient bed against wall + hand basin + visitor chair.
            Add(new FurnishingTemplate
            {
                RoomType = "icu", FloorTileHatch = true,
                Items =
                {
                    It("bed-single", PlacementRule.AgainstWall, 1, face: true, clr: 800),
                    It("washbasin", PlacementRule.AgainstWall, 2),
                    It("chair", PlacementRule.AgainstWall, 3),
                },
            });

            // Waiting / reception: seating rows + a coffee table + a corner plant.
            Add(new FurnishingTemplate
            {
                RoomType = "waiting",
                Items =
                {
                    It("chair", PlacementRule.GridUnit, 1, count: 0, clr: 700),
                    It("coffee-table", PlacementRule.Centered, 2),
                    It("plant", PlacementRule.Corner, 3),
                },
            });

            // Open workstations: desk grid.
            Add(new FurnishingTemplate
            {
                RoomType = "workstations", Strategy = FurnishStrategy.Grid,
                GridGapX = 400, GridGapY = 1200,
                Note = "Desks tiled with a 1200 mm circulation gap between rows.",
                Items = { It("desk", PlacementRule.GridUnit, 1, count: 0, clr: 800) },
            });

            // Parking lot: stall grid (grid strategy).
            Add(new FurnishingTemplate
            {
                RoomType = "parking-lot", Strategy = FurnishStrategy.Grid,
                GridGapX = 0, GridGapY = 6000,
                Note = "Stalls 2500×5000 (accessible 3600×5000); drive aisle ≥ 6000 between rows.",
                Items = { It("car", PlacementRule.GridUnit, 1, count: 0) },
            });

            // Rooftop solar grid (grid strategy).
            Add(new FurnishingTemplate
            {
                RoomType = "solar-grid", Strategy = FurnishStrategy.Grid,
                GridGapX = 200, GridGapY = 1500,
                Note = "Panels in rows; tilt 10–30°, row spacing per latitude to avoid self-shading.",
                Items = { It("solar-panel", PlacementRule.GridUnit, 1, count: 0) },
            });

            return d;
        }

        /// <summary>The template's items with preset-only entries resolved against the CURRENT
        /// catalog: a preset-only item joins only when a learned preset is actually routed to
        /// its role (never a procedural fallback — it has none), and then removes the itemized
        /// roles it covers. Every furnish path expands through this, so an imported library
        /// upgrades the recipe without touching the authored data.</summary>
        public static List<TemplateItem> EffectiveItems(FurnishingTemplate t)
        {
            var items = new List<TemplateItem>(t.Items);
            foreach (TemplateItem po in t.Items)
            {
                if (!po.PresetOnly)
                    continue;
                IComponentType res = PresetRouting.Resolve(po.Role);
                if (res != null && res.IsPreset)
                    items.RemoveAll(x => x != po && po.Covers.Contains(x.Role, StringComparer.OrdinalIgnoreCase));
                else
                    items.Remove(po);
            }
            return items;
        }

        /// <summary>Every (roomType, role) whose role does NOT resolve to a catalog component.
        /// Preset-only items are exempt — they are DESIGNED to be absent until a library import
        /// routes a preset to their role.</summary>
        public static List<(string RoomType, string Role)> Validate()
        {
            var bad = new List<(string, string)>();
            foreach (FurnishingTemplate t in ByRoomType.Values)
                foreach (TemplateItem it in t.Items)
                    if (!it.PresetOnly && PresetRouting.Resolve(it.Role) == null)
                        bad.Add((t.RoomType, it.Role));
            return bad;
        }

        /// <summary>Human-readable dump of a template (component + rule list).</summary>
        public static string Describe(string roomType)
        {
            FurnishingTemplate t = For(roomType);
            if (t == null)
                return $"No furnishing template for '{roomType}'.";
            var sb = new StringBuilder();
            sb.Append($"{RoomTaxonomy.Display(roomType)} [{roomType}] — {t.Strategy}");
            if (t.FloorTileHatch) sb.Append(" + floor tile");
            sb.AppendLine();
            foreach (TemplateItem it in t.Items.OrderBy(i => i.Priority))
                sb.AppendLine("    " + it);
            if (!string.IsNullOrEmpty(t.Note))
                sb.AppendLine("    note: " + t.Note);
            return sb.ToString().TrimEnd();
        }
    }
}
