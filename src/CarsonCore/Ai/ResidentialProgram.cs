#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace CarsonCore
{
    /// <summary>The planning band a room belongs to (Stage 29). PUBLIC rooms form the
    /// entrance-facing day zone (living/dining), PRIVATE the quiet band behind the corridor
    /// (bedrooms/study), SERVICE the wet/support spaces (kitchen/toilets/utility/store) that
    /// must cluster on shared plumbing walls. The zone decides WHERE the solver places a room —
    /// which is exactly the organization a naive equal-grid subdivision lacks.</summary>
    internal enum RoomZone { Public, Private, Service }

    /// <summary>A minimal residential design brief ("design a 2BHK", "3 bed house 12x9m") in
    /// structured form. Everything not stated — the room list, sizes, adjacencies — is derived
    /// from the standards table, so a one-line prompt still yields a fully specified program
    /// instead of leaving the LLM to invent coordinates.</summary>
    internal sealed class ResidentialBrief
    {
        public int Bhk = 2;                   // bedrooms incl. the master (1..4)
        public double WidthMm, DepthMm;       // overall external envelope; 0,0 = derive from program
        public int Toilets;                   // 0 = the BHK default (1BHK:1, 2/3BHK:2, 4BHK:3)
        public HashSet<string> Extras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public char Entrance = 'S';           // envelope edge the entrance faces: S|N|E|W
    }

    /// <summary>One room the plan must contain, with its design standards resolved: the target
    /// the solver aims for, the floor it must never go under (KB ROOM-01 territory), preferred
    /// proportions, and the placement traits (zone / daylight / plumbing / en-suite host) that
    /// the layout solver and the plan critique both read. Plain data — the program IS the
    /// missing design knowledge, kept out of the LLM's hands.</summary>
    internal sealed class ProgramRow
    {
        public string Kind = "";              // standards-table key (utility and store differ here)
        public string Type = "";              // RoomTaxonomy key stored on the built room record
        public string Name = "";
        public double TargetM2;               // what the solver aims for
        public double MinM2;                  // never under this (consistent with KB ROOM-01)
        public double MinWmm;                 // narrowest acceptable clear dimension
        public double PrefWmm, PrefDmm;       // preferred proportions at target area
        public double MaxAspect;              // critique flags rooms stretched past this
        public RoomZone Zone;
        public bool NeedsExternalWall;        // daylight: must sit on the envelope
        public bool IsPlumbing;               // must join the wet cluster
        public string AttachedTo = "";        // en-suite: Name of the bedroom it opens from ("" = corridor)

        public ProgramRow Clone() => (ProgramRow)MemberwiseClone();
    }

    /// <summary>
    /// Stage 29 — residential program synthesis: expand a minimal brief into the explicit room
    /// program a layout can be solved from. The standards table is the per-room-type design
    /// knowledge (target areas, minimum dimensions, proportions, zones) that existed nowhere in
    /// the codebase — the rules KB carries only the coarse legal minima (ROOM-01), which the
    /// table must stay consistent with (asserted by the eval). Pure: brief in, rows out, throws
    /// with a teaching message on anything it cannot honestly program.
    /// </summary>
    internal static class ResidentialProgram
    {
        /// <summary>Extras a brief may request. Utility and balcony are included by default for
        /// 2BHK+ (every real flat of that size has both — the user's reference plans do);
        /// naming them here only matters for a 1BHK, and "no-balcony" opts a bigger flat out. A
        /// walk-in store is in the standards (the critique needs its proportions) but not in the
        /// generated scheme yet — the solver teaches the manual route instead. "stair" (duplex /
        /// multi-storey briefs) is not a room: it stages the required U staircase, sited against
        /// the generated shell's exterior wall during the build — never default, because a
        /// single-storey flat has no internal stair.</summary>
        internal static readonly string[] KnownExtras = { "balcony", "no-balcony", "study", "utility", "stair" };

        /// <summary>The authored standards, keyed by <see cref="ProgramRow.Kind"/>. Indian
        /// residential practice, mm/m² — targets sit comfortably above the KB ROOM-01 minima so
        /// a solved plan passes the same checks the persona cites.</summary>
        private static readonly Dictionary<string, ProgramRow> Standards =
            new Dictionary<string, ProgramRow>(StringComparer.OrdinalIgnoreCase)
        {
            ["living"] = new ProgramRow { Kind = "living", Type = "living", TargetM2 = 16.0, MinM2 = 9.5, MinWmm = 3000, PrefWmm = 3300, PrefDmm = 4800, MaxAspect = 1.8, Zone = RoomZone.Public, NeedsExternalWall = true },
            ["dining"] = new ProgramRow { Kind = "dining", Type = "dining", TargetM2 = 12.0, MinM2 = 7.0, MinWmm = 2700, PrefWmm = 3000, PrefDmm = 3900, MaxAspect = 2.0, Zone = RoomZone.Public },
            ["kitchen"] = new ProgramRow { Kind = "kitchen", Type = "kitchen", TargetM2 = 9.0, MinM2 = 5.0, MinWmm = 2100, PrefWmm = 2700, PrefDmm = 3300, MaxAspect = 1.8, Zone = RoomZone.Service, NeedsExternalWall = true, IsPlumbing = true },
            ["utility"] = new ProgramRow { Kind = "utility", Type = "store", TargetM2 = 3.0, MinM2 = 1.8, MinWmm = 1200, PrefWmm = 1500, PrefDmm = 2100, MaxAspect = 3.0, Zone = RoomZone.Service, IsPlumbing = true },
            ["master-bed"] = new ProgramRow { Kind = "master-bed", Type = "master-bed", TargetM2 = 15.5, MinM2 = 10.5, MinWmm = 3300, PrefWmm = 3600, PrefDmm = 4300, MaxAspect = 1.5, Zone = RoomZone.Private, NeedsExternalWall = true },
            ["bedroom"] = new ProgramRow { Kind = "bedroom", Type = "bedroom", TargetM2 = 12.5, MinM2 = 9.5, MinWmm = 3000, PrefWmm = 3300, PrefDmm = 3800, MaxAspect = 1.6, Zone = RoomZone.Private, NeedsExternalWall = true },
            ["toilet"] = new ProgramRow { Kind = "toilet", Type = "toilet", TargetM2 = 3.6, MinM2 = 1.8, MinWmm = 1200, PrefWmm = 1500, PrefDmm = 2400, MaxAspect = 2.2, Zone = RoomZone.Service, IsPlumbing = true },
            ["balcony"] = new ProgramRow { Kind = "balcony", Type = "balcony", TargetM2 = 4.0, MinM2 = 2.5, MinWmm = 1200, PrefWmm = 1200, PrefDmm = 3300, MaxAspect = 4.5, Zone = RoomZone.Public, NeedsExternalWall = true },
            ["study"] = new ProgramRow { Kind = "study", Type = "study", TargetM2 = 7.5, MinM2 = 5.5, MinWmm = 2400, PrefWmm = 2700, PrefDmm = 3000, MaxAspect = 1.5, Zone = RoomZone.Private, NeedsExternalWall = true },
            ["store"] = new ProgramRow { Kind = "store", Type = "store", TargetM2 = 2.5, MinM2 = 1.5, MinWmm = 1000, PrefWmm = 1400, PrefDmm = 1800, MaxAspect = 2.5, Zone = RoomZone.Service },
        };

        /// <summary>Standards row for a table key (cloned — callers name and mutate freely).
        /// Exposed for the critique's proportion limits and the eval's KB-consistency case.</summary>
        internal static ProgramRow Std(string kind)
        {
            if (!Standards.TryGetValue(kind, out ProgramRow? row))
                throw new InvalidOperationException(
                    $"no residential standard for '{kind}' — known kinds: {string.Join(", ", Standards.Keys)}");
            return row.Clone();
        }

        internal static IEnumerable<string> StandardKinds => Standards.Keys;

        /// <summary>Expand the brief into the explicit room program. Ordering is the solver's
        /// placement order within each zone (public left→right, private right→left), so the
        /// program is deterministic end to end.</summary>
        internal static List<ProgramRow> Synthesize(ResidentialBrief b)
        {
            if (b.Bhk < 1 || b.Bhk > 4)
                throw new InvalidOperationException(
                    "error: bhk must be 1..4 — pass the bedroom count (a '3BHK' has bhk:3); larger " +
                    "or non-residential programs need the manual draw_wall flow");
            foreach (string x in b.Extras)
                if (!KnownExtras.Contains(x, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"error: unknown extra '{x}' — supported extras: {string.Join(", ", KnownExtras)}");

            var rows = new List<ProgramRow>();

            // Public band, left to right: living gets the daylight corner; dining is the hub the
            // entrance lands in; kitchen and utility close the band's wet end.
            ProgramRow living = Std("living");
            living.Name = b.Bhk == 1 ? "Living / Dining" : "Living";
            if (b.Bhk == 1)
                living.TargetM2 += 4.0;   // the combined room absorbs the dining function
            rows.Add(living);
            if (b.Bhk >= 2)
            {
                ProgramRow dining = Std("dining");
                dining.Name = "Dining";
                rows.Add(dining);
            }
            ProgramRow kitchen = Std("kitchen");
            kitchen.Name = "Kitchen";
            rows.Add(kitchen);
            if (b.Bhk >= 2 || b.Extras.Contains("utility"))
            {
                ProgramRow utility = Std("utility");
                utility.Name = "Utility";
                rows.Add(utility);
            }

            // Private band: the master anchors the far corner; further bedrooms follow.
            ProgramRow master = Std("master-bed");
            master.Name = "Master Bedroom";
            rows.Add(master);
            for (int i = 2; i <= b.Bhk; i++)
            {
                ProgramRow bed = Std("bedroom");
                bed.Name = $"Bedroom {i}";
                rows.Add(bed);
            }
            if (b.Extras.Contains("study"))
            {
                ProgramRow study = Std("study");
                study.Name = "Study";
                rows.Add(study);
            }

            // Toilets: the first serves the corridor (common), the second is the master's
            // en-suite, the third attaches to Bedroom 2 — the reference organization the brief
            // scope targets. AttachedTo is what makes the en-suite an explicit program fact.
            int toilets = b.Toilets > 0 ? b.Toilets : (b.Bhk == 1 ? 1 : b.Bhk == 4 ? 3 : 2);
            int maxToilets = 1 + Math.Min(2, b.Bhk - 1);
            if (toilets > maxToilets)
                throw new InvalidOperationException(
                    $"error: {toilets} toilets do not fit a {b.Bhk}BHK program — at most {maxToilets} " +
                    "(one common + one en-suite per master/second bedroom); reduce toilets or raise bhk");
            for (int i = 1; i <= toilets; i++)
            {
                ProgramRow t = Std("toilet");
                t.Name = i == 1 ? "Common Toilet" : i == 2 ? "Master Toilet" : "Bedroom 2 Toilet";
                t.AttachedTo = i == 2 ? "Master Bedroom" : i == 3 ? "Bedroom 2" : "";
                rows.Add(t);
            }

            bool balcony = b.Extras.Contains("balcony")
                           || (b.Bhk >= 2 && !b.Extras.Contains("no-balcony"));
            if (balcony)
            {
                ProgramRow balc = Std("balcony");
                balc.Name = "Balcony";
                rows.Add(balc);
            }
            return rows;
        }

        /// <summary>The clear (inside-the-envelope) floor area a program cannot be solved under:
        /// the sum of the room minima plus 20% for the corridor and internal walls. The teaching
        /// errors quote this so the model can fix its own brief.</summary>
        internal static double MinClearAreaM2(IList<ProgramRow> rows)
            => rows.Sum(r => r.MinM2) * 1.20;

        /// <summary>Derive an external envelope for a program-only brief: target areas plus a
        /// 35% circulation/wall allowance, proportioned slightly wide (aspect 1.15 — the corridor
        /// runs the long way), snapped to 100 mm. Returns overall envelope mm including the
        /// exterior wall thickness.</summary>
        internal static (double W, double D) DeriveFootprint(IList<ProgramRow> rows, double extWallMm)
        {
            double clearM2 = rows.Sum(r => r.TargetM2) * 1.35;
            double clearW = Math.Sqrt(clearM2 * 1e6 * 1.15);
            double clearD = clearM2 * 1e6 / clearW;
            double w = Math.Ceiling((clearW + 2 * extWallMm) / 100.0) * 100.0;
            double d = Math.Ceiling((clearD + 2 * extWallMm) / 100.0) * 100.0;
            return (w, d);
        }
    }
}
