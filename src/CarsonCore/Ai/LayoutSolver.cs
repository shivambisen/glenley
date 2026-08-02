#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(CarsonCore.LayoutCommands))]

namespace CarsonCore
{
    // ---- Stage 29/30 layout plan (plain data — the solver's output, before any database) ----

    /// <summary>One wall the layout wants: a centerline path in host mm, exactly what a wall
    /// candidate stages.</summary>
    internal sealed class LayoutWall
    {
        public List<Point3d> Path = new List<Point3d>();
        public double WidthMm;
        public string Role = "";        // EXT-WALLS | INT-WALLS
    }

    /// <summary>One door/window: the centre sits EXACTLY on a wall centerline (the ingest build
    /// hosts by nearest wall, so an off-axis centre risks a mis-host or a skip). The room pair is
    /// metadata the critique/eval read — the build re-derives hosting itself.</summary>
    internal sealed class LayoutOpening
    {
        public Point3d Center;
        public double WidthMm;
        public string Family = "";      // door | window
        public string TypeKey = "";     // catalog type ("" = family default; "opening" = cased)
        public string FromRoom = "", ToRoom = "";   // "" = outside
        public int HostWall = -1;       // index into LayoutPlan.Walls
        public Point3d? SwingHint;      // a point on the side the leaf opens toward
        public Point3d? HingeHint;      // the jamb the leaf hangs from (corner-hinged doors)
        public string Note = "";
    }

    /// <summary>One room with its explicit clear boundary (CCW) — staged as-is, never traced.</summary>
    internal sealed class LayoutRoom
    {
        public string Name = "", Type = "";
        public List<Point3d> Boundary = new List<Point3d>();
        public string Note = "";
    }

    /// <summary>One furniture piece (Stage 30): the pose the ingest build materializes via the
    /// catalog — footprint comes from the resolved component type, never stored here.</summary>
    internal sealed class LayoutFurniture
    {
        public string Role = "";
        public Point3d Center;
        public double Rotation;         // radians; 0 = width along +X
        public string Room = "";
    }

    internal sealed class LayoutPlan
    {
        public List<LayoutWall> Walls = new List<LayoutWall>();
        public List<LayoutOpening> Openings = new List<LayoutOpening>();
        public List<LayoutRoom> Rooms = new List<LayoutRoom>();
        public List<LayoutFurniture> Furniture = new List<LayoutFurniture>();
        public List<string> Notes = new List<string>();
    }

    /// <summary>
    /// Stage 29/30 — the deterministic residential layout solver: program + footprint in, a
    /// fully organized plan out. This is the engine fix for the field failure where "design a
    /// 2BHK" produced an equal grid: the LLM never invents wall coordinates — it only picks the
    /// brief, and geometry comes from here. Pure arithmetic, no RNG, no LLM, no database; the
    /// same brief always yields the identical plan (asserted by the eval).
    ///
    /// The Stage-30 scheme (after the field critique "corridors waste space; plans are bare"):
    /// a PUBLIC band (living+balcony | dining hub | kitchen with the utility carved off its
    /// front) along the fronting edge, then ONE spine wall, then the private region where the
    /// master and the outermost bedroom run the FULL depth and circulation shrinks to a compact
    /// STUB under the toilet column — fed from the dining hub through a cased opening, exactly
    /// the reference organization (dining distributes; corridor ≈ 3-7 m², not a full-width
    /// band). Toilets stack back-to-back in the column; doors hinge near corners so furniture
    /// walls stay unbroken; every room is then furnished through the Stage-10 furnishing solver
    /// and a foyer (shoe rack / showcase) lands beside the entrance.
    /// </summary>
    internal static class LayoutSolver
    {
        internal const double ExtWallMm = 230;    // matches ingest_stage's staged-wall defaults
        internal const double IntWallMm = 115;
        private const double BalconyDepth = 1200; // minimum; deepens with a wide living slice
        private const double StubDepth = 1250;    // corridor stub: fits a 900 side door + jambs
        private const double Jamb = 240;          // clear kept between an opening edge and a wall end

        /// <summary>Solve the program into a furnished plan. Local design coords put the
        /// fronting edge at the bottom; the finished plan is rigidly rotated for N/E/W and
        /// translated to (baseX, baseY). Throws with a teaching message on any footprint/program
        /// it cannot honestly satisfy — and re-reads its own output through
        /// <see cref="PlanCritique"/>, refusing to hand over a FAIL.
        ///
        /// Dims prefer the 0.5 m grid (field fix: "2.63 x 4.43" reads like an accident; 2.5 x 4.5
        /// is a dimension a builder sets out) — but the preference is SOFT: if the rounded dims
        /// cannot satisfy the program minima or the self-critique, the exact weighted dims ship
        /// instead, with a note.
        ///
        /// <paramref name="variant"/> (0-5, Stage 34 — "it spits out the same arrangement every
        /// time"): the same brief + variant is still ALWAYS the identical plan, but each variant
        /// is a genuinely different arrangement — odd variants MIRROR the plan left↔right (the
        /// living corner swaps sides; every invariant is reflection-proof), and variant/2 picks
        /// the furnishing arrangement set. Every variant passes the same validation + critique.</summary>
        internal static LayoutPlan Solve(List<ProgramRow> program, double wMm, double dMm,
            char entrance, double baseX, double baseY, List<KbRule> kb, List<KbAdjacency> adj,
            int variant = 0)
        {
            try
            {
                return SolveCore(program, wMm, dMm, entrance, baseX, baseY, kb, adj, round: true, variant);
            }
            catch (InvalidOperationException)
            {
                // A brief the ROUNDED dims cannot honestly serve may still have an exact answer;
                // a brief with no answer at all throws the same teaching error from this retry.
                LayoutPlan plan = SolveCore(program, wMm, dMm, entrance, baseX, baseY, kb, adj,
                    round: false, variant);
                plan.Notes.Add("dims: the 0.5 m rounding preference was dropped — rounded dims " +
                               "could not honestly satisfy this brief");
                return plan;
            }
        }

        private static LayoutPlan SolveCore(List<ProgramRow> program, double wMm, double dMm,
            char entrance, double baseX, double baseY, List<KbRule> kb, List<KbAdjacency> adj,
            bool round, int variant = 0)
        {
            entrance = char.ToUpperInvariant(entrance);
            if (entrance != 'S' && entrance != 'N' && entrance != 'E' && entrance != 'W')
                throw new InvalidOperationException("error: entrance must be S, N, E or W — the envelope edge the plan fronts");

            // E/W fronting solves in rotated local coords (front = local bottom edge).
            double wl = entrance == 'E' || entrance == 'W' ? dMm : wMm;
            double dl = entrance == 'E' || entrance == 'W' ? wMm : dMm;

            double clearM2 = (wl - 2 * ExtWallMm) * (dl - 2 * ExtWallMm) / 1e6;
            double needM2 = ResidentialProgram.MinClearAreaM2(program);
            if (wl < 4000 || dl < 4000 || clearM2 < needM2)
            {
                (double sw, double sd) = ResidentialProgram.DeriveFootprint(program, ExtWallMm);
                throw new InvalidOperationException(
                    $"error: a {wMm:0}x{dMm:0} mm envelope gives {Math.Max(0, clearM2):0.0} m2 clear but this " +
                    $"program needs at least {needM2:0.0} m2 — pass width_mm/depth_mm of about {sw:0}x{sd:0} " +
                    "(or omit both to use that derived footprint), or reduce the brief (fewer bhk/extras)");
            }

            var plan = new LayoutPlan();
            double corridorClear = KbVal(kb, "CIRC-02", "preferred_width_mm", 1000);
            double stubD = Math.Max(StubDepth, corridorClear);

            // ---- program partition ----
            ProgramRow living = program.First(r => r.Kind == "living");
            ProgramRow? dining = program.FirstOrDefault(r => r.Kind == "dining");
            ProgramRow kitchen = program.First(r => r.Kind == "kitchen");
            ProgramRow? utility = program.FirstOrDefault(r => r.Kind == "utility");
            ProgramRow? balcony = program.FirstOrDefault(r => r.Kind == "balcony");
            if (program.Any(r => r.Kind == "store"))
                throw new InvalidOperationException(
                    "error: the generated scheme does not place a walk-in store yet — regenerate without " +
                    "'store', then enclose one manually (draw_wall off the corridor + create_room type store)");
            ProgramRow master = program.First(r => r.Kind == "master-bed");
            List<ProgramRow> beds = program.Where(r => r.Kind == "bedroom").ToList();
            ProgramRow? study = program.FirstOrDefault(r => r.Kind == "study");
            List<ProgramRow> toilets = program.Where(r => r.Kind == "toilet").ToList();
            ProgramRow? commonWc = toilets.FirstOrDefault(t => t.AttachedTo.Length == 0);
            ProgramRow? masterWc = toilets.FirstOrDefault(t => t.AttachedTo == master.Name);
            ProgramRow? bed2Wc = toilets.FirstOrDefault(t => t.AttachedTo.StartsWith("Bedroom", StringComparison.Ordinal));

            // ---- public band slice widths (before depths: the balcony strip scales with the
            //      living slice, and the living hub gets a width premium — the showcase room
            //      must read larger than the dining/master, or nothing differentiates) ----
            double clearW = wl - 2 * ExtWallMm;
            var pubRows = new List<(ProgramRow Row, double Weight, double Min)>
            {
                (living, living.TargetM2 * 1.35 + (balcony?.TargetM2 ?? 0), living.MinWmm),
            };
            if (dining != null)
                pubRows.Add((dining, dining.TargetM2, dining.MinWmm));
            pubRows.Add((kitchen, kitchen.TargetM2 + (utility?.TargetM2 ?? 0), kitchen.MinWmm));
            double[] pubW = SliceWidths(clearW - (pubRows.Count - 1) * IntWallMm,
                pubRows.Select(r => (r.Weight, r.Min)).ToArray(), "public band (living/dining/kitchen)",
                round, flagship: 0);   // the living slice never rounds — it holds "biggest room"

            // ---- band depths: public + spine wall + private region (with the stub inside) ----
            double usable = dl - 2 * ExtWallMm - IntWallMm;
            double aPub = living.TargetM2 + (dining?.TargetM2 ?? 0) + kitchen.TargetM2
                        + (utility?.TargetM2 ?? 0) + (balcony?.TargetM2 ?? 0);
            double aPriv = master.TargetM2 + beds.Sum(b => b.TargetM2) + (study?.TargetM2 ?? 0)
                         + toilets.Sum(t => t.TargetM2);
            double balD = balcony != null ? Snap(Math.Max(BalconyDepth, pubW[0] / 4.0)) : 0;
            // The balcony sits OUTSIDE the thermal envelope (field fix): the living↔balcony
            // line is the real 230 exterior wall, so the strip costs a full ExtWall of depth.
            double balconyStrip = balcony != null ? balD + ExtWallMm : 0;

            // Private slices right→left: master | toilet col | beds… | study. Master and the
            // LEFTMOST slice run the full private depth; everything between sits above the stub.
            var privRows = new List<(ProgramRow Row, double Weight, double Min)>
            {
                (master, master.TargetM2, master.MinWmm),
            };
            foreach (ProgramRow b in beds)
                privRows.Add((b, b.TargetM2, b.MinWmm));
            if (study != null)
                privRows.Add((study, study.TargetM2, study.MinWmm));
            int wcCells = toilets.Count;

            // The private depth must hold: the master's narrow side, the toilet cells stacked
            // above the stub, and any middle bedroom's narrow side above the stub.
            double dnMin = Math.Max(3000, program.Where(x => x.Zone == RoomZone.Private).Max(x => x.MinWmm));
            if (wcCells > 0)
                dnMin = Math.Max(dnMin, 1200 * wcCells + wcCells * IntWallMm + stubD);
            if (privRows.Count >= 3)
                dnMin = Math.Max(dnMin, privRows[1].Min + stubD + IntWallMm);

            double dpMin = 3000 + balconyStrip;
            double dp = usable * aPub / (aPub + aPriv) + balconyStrip;
            dp = Snap(Clamp(dp, dpMin, 4800 + balconyStrip));
            if (dp > usable - dnMin)
                dp = Math.Floor((usable - dnMin) / 5.0) * 5.0;
            if (dp < dpMin)
            {
                (double sw, double sd) = ResidentialProgram.DeriveFootprint(program, ExtWallMm);
                throw new InvalidOperationException(
                    $"error: depth {dMm:0} mm cannot stack a {dpMin:0} mm living band and a {dnMin:0} mm " +
                    $"bedroom band — use a footprint of about {sw:0}x{sd:0} mm, or omit width_mm/depth_mm " +
                    "to derive one");
            }
            // Field preference: dining/kitchen read their full band depth in the tag — land it
            // on the 0.5 m grid when the program's floors and the private band allow it.
            if (round && TryGrid(dp, dpMin, Math.Min(4800 + balconyStrip, usable - dnMin), out double dpG))
                dp = dpG;
            double dn = usable - dp;
            double midDepth = dn - stubD - IntWallMm;   // depth of rooms sitting above the stub

            double yPub0 = ExtWallMm;                        // public band clear bottom
            double yA = ExtWallMm + dp + IntWallMm / 2;      // the spine wall centerline
            double yAclear = yA - IntWallMm / 2;             // public band clear top
            double yN0 = ExtWallMm + dp + IntWallMm;         // private region clear bottom
            double yT = yN0 + stubD + IntWallMm / 2;         // stub top wall centerline
            double yMid0 = yN0 + stubD + IntWallMm;          // above-stub rooms clear bottom
            double yPriv1 = dl - ExtWallMm;                  // private region clear top

            // ---- walls: exterior loop (rerouted AROUND a balcony) + the spine ----
            // With a balcony, the envelope notches: the living↔balcony line and the dining-side
            // return are real EXT walls, and the balcony's open west+front edges carry only a
            // thin railing — a balcony is outside, not a room wrapped in 230 of masonry.
            double ec = ExtWallMm / 2;
            double livL = ExtWallMm, livR = ExtWallMm + pubW[0];
            double divX = livR + IntWallMm / 2;              // living|dining divider line
            double yBal = balcony != null ? yPub0 + balD + ExtWallMm / 2 : 0;
            const double RailMm = 100;
            int extLoop;
            if (balcony != null)
            {
                extLoop = AddWall(plan, ExtWallMm, "EXT-WALLS",
                    P(divX, ec), P(wl - ec, ec), P(wl - ec, dl - ec), P(ec, dl - ec),
                    P(ec, yBal), P(divX, yBal), P(divX, ec));
                AddWall(plan, RailMm, "INT-WALLS", P(ec, yBal), P(ec, ec), P(divX, ec));
            }
            else
            {
                extLoop = AddWall(plan, ExtWallMm, "EXT-WALLS",
                    P(ec, ec), P(wl - ec, ec), P(wl - ec, dl - ec), P(ec, dl - ec), P(ec, ec));
            }
            int spine = AddWall(plan, IntWallMm, "INT-WALLS", P(ec, yA), P(wl - ec, yA));

            // ---- public band slices (left→right): living(+balcony) | dining | kitchen(+utility) ----
            var pubX = new double[pubRows.Count + 1];
            pubX[0] = ExtWallMm;
            for (int i = 0; i < pubRows.Count; i++)
            {
                pubX[i + 1] = pubX[i] + pubW[i] + (i < pubRows.Count - 1 ? IntWallMm : 0);
                if (i < pubRows.Count - 1)
                {
                    double dx = pubX[i] + pubW[i] + IntWallMm / 2;
                    // The living|dining divider's front stretch is the EXT return around the
                    // balcony — emit only its interior remainder there.
                    double from = balcony != null && i == 0 ? yBal : ec;
                    AddWall(plan, IntWallMm, "INT-WALLS", P(dx, from), P(dx, yA));
                }
            }

            double livY0 = yPub0;
            if (balcony != null)
            {
                livY0 = yBal + ExtWallMm / 2;
                plan.Rooms.Add(new LayoutRoom
                {
                    Name = balcony.Name, Type = balcony.Type,
                    Boundary = Rect(ec + RailMm / 2, ec + RailMm / 2, divX - ExtWallMm / 2, yBal - ExtWallMm / 2),
                    Note = $"open balcony behind the railing, " +
                           $"{(divX - ExtWallMm / 2 - ec - RailMm / 2) * (yBal - ExtWallMm / 2 - ec - RailMm / 2) / 1e6:0.0} m2",
                });
                AddDoor(plan, extLoop, P((livL + livR) / 2, yBal), 1800, living.Name, balcony.Name,
                    P((livL + livR) / 2, yBal - 400), null, "french door to the balcony", "double-swing");
            }
            AddRoom(plan, living, livL, livR, livY0, yAclear);

            if (dining != null)
                AddRoom(plan, dining, pubX[1], pubX[1] + pubW[1], yPub0, yAclear);

            double kL = pubX[pubRows.Count - 1], kR = kL + pubW[pubRows.Count - 1];
            double kitY0 = yPub0;
            if (utility != null)
            {
                double utilDMax = dp - IntWallMm - kitchen.MinWmm;
                if (utilDMax < utility.MinWmm)
                    throw new InvalidOperationException(
                        $"error: the public band ({dp:0} mm deep) cannot stack a {utility.MinWmm:0} mm utility " +
                        $"in front of a {kitchen.MinWmm:0} mm kitchen — deepen depth_mm, or omit width_mm/" +
                        "depth_mm to derive a fitting footprint");
                double utilD = Snap(Clamp(utility.TargetM2 * 1e6 / pubW[pubRows.Count - 1],
                    utility.MinWmm, utilDMax));
                // Round the KITCHEN's clear depth (the room the tag reader cares about) — the
                // utility absorbs the odd remainder, not the kitchen.
                if (round && TryGrid(dp - IntWallMm - utilD, kitchen.MinWmm,
                        dp - IntWallMm - utility.MinWmm, out double kdG)
                    && dp - IntWallMm - kdG <= utilDMax)
                    utilD = dp - IntWallMm - kdG;
                double yU = yPub0 + utilD + IntWallMm / 2;
                int utilWall = AddWall(plan, IntWallMm, "INT-WALLS", P(kL - IntWallMm / 2, yU), P(wl - ec, yU));
                AddRoom(plan, utility, kL, kR, yPub0, yPub0 + utilD);
                kitY0 = yPub0 + utilD + IntWallMm;
                // Corner-hinged: the leaf folds against the east wall, keeping the run clear.
                AddDoor(plan, utilWall, P(kR - Jamb - 375, yU), 750, kitchen.Name, utility.Name,
                    P(kR - Jamb - 375, yU - 400), P(kR - Jamb, yU), "kitchen to utility");
            }
            AddRoom(plan, kitchen, kL, kR, kitY0, yAclear);

            // ---- private region: toilet column sizing ----
            double colW = 0, cellD = 0;
            if (wcCells > 0)
            {
                cellD = (dn - stubD - IntWallMm - (wcCells - 1) * IntWallMm) / wcCells;
                if (cellD < 1200)
                    throw new InvalidOperationException(
                        $"error: {wcCells} stacked toilets over the corridor stub need at least " +
                        $"{1200 * wcCells + wcCells * IntWallMm + stubD + 3000:0} mm of depth behind the living " +
                        "band — deepen the footprint or reduce toilets");
                ProgramRow wc0 = toilets[0];
                colW = Snap(Clamp(Math.Max(wc0.TargetM2 * 1e6 / cellD, cellD / wc0.MaxAspect), wc0.MinWmm, 2400));
                if (round && TryGrid(colW, Math.Max(wc0.MinWmm, cellD / wc0.MaxAspect), 2400, out double colG))
                    colW = colG;
            }

            // Middle slices sit above the stub at reduced depth — their width floor must also
            // satisfy their AREA floor at that depth, or Validate would refuse honest output.
            var privMins = new double[privRows.Count];
            for (int i = 0; i < privRows.Count; i++)
            {
                bool middle = i > 0 && i < privRows.Count - 1;
                privMins[i] = middle
                    ? Math.Max(privRows[i].Min, Math.Ceiling(privRows[i].Row.MinM2 * 1e6 / midDepth / 5.0) * 5.0)
                    : privRows[i].Min;
            }
            int privWalls = privRows.Count - 1 + (wcCells > 0 ? 1 : 0);
            double[] privW = SliceWidths(clearW - colW - privWalls * IntWallMm,
                Enumerable.Range(0, privRows.Count).Select(i => (privRows[i].Weight, privMins[i])).ToArray(),
                "bedroom band (master/bedrooms/study)", round);

            // ---- lay out left→right: master (full depth) | col | middle beds | rightmost (full).
            //      The master anchors the ENTRANCE-side corner so the toilet column — and the
            //      corridor stub beneath it — lands over the dining hub, guaranteeing the cased
            //      opening its span (the mirror of this failed: the overlap starved). ----
            double cursor = ExtWallMm;
            double masterR = cursor + privW[0];
            AddWall(plan, IntWallMm, "INT-WALLS", P(masterR + IntWallMm / 2, yA), P(masterR + IntWallMm / 2, dl - ec));
            AddRoom(plan, master, cursor, masterR, yN0, yPriv1);
            cursor = masterR + IntWallMm;

            double colL = 0, colR = 0;
            if (wcCells > 0)
            {
                colL = cursor;
                colR = colL + colW;
                bool colRightIsFull = privRows.Count == 2;   // 2BHK: bed2 (the rightmost) is next
                if (privRows.Count > 1)
                    AddWall(plan, IntWallMm, "INT-WALLS",
                        P(colR + IntWallMm / 2, colRightIsFull ? yA : yT), P(colR + IntWallMm / 2, dl - ec));
                cursor = colR + IntWallMm;

                // Cells bottom→top above the stub: common WC (stub door), Bedroom 2's (doors
                // east), the master's at the rear (doors west + rear ventilator) — one wet stack.
                var cells = new List<ProgramRow>();
                if (commonWc != null) cells.Add(commonWc);
                if (bed2Wc != null) cells.Add(bed2Wc);
                if (masterWc != null) cells.Add(masterWc);
                double cy = yMid0;
                for (int i = 0; i < cells.Count; i++)
                {
                    double top = i == cells.Count - 1 ? yPriv1 : cy + cellD;
                    AddRoom(plan, cells[i], colL, colR, cy, top);
                    if (i < cells.Count - 1)
                        AddWall(plan, IntWallMm, "INT-WALLS",
                            P(colL - IntWallMm / 2, top + IntWallMm / 2), P(colR + IntWallMm / 2, top + IntWallMm / 2));

                    double midY = (cy + top) / 2;
                    if (cells[i] == commonWc)
                    {
                        cy = top + IntWallMm;
                        continue;   // its door lands on the stub top wall, added below
                    }
                    if (cells[i] == masterWc)
                        AddDoor(plan, WallAt(plan, colL - IntWallMm / 2), P(colL - IntWallMm / 2, midY), 750,
                            master.Name, cells[i].Name, P(colL + 400, midY),
                            P(colL - IntWallMm / 2, Math.Min(top + IntWallMm / 2, midY + 375 + Jamb)),
                            "en-suite from the master bedroom");
                    else
                        AddDoor(plan, WallAt(plan, colR + IntWallMm / 2), P(colR + IntWallMm / 2, midY), 750,
                            "Bedroom 2", cells[i].Name, P(colR - 400, midY),
                            P(colR + IntWallMm / 2, Math.Min(top + IntWallMm / 2, midY + 375 + Jamb)),
                            "en-suite from bedroom 2");
                    cy = top + IntWallMm;
                }
            }

            // Middle bedrooms/study (above the stub), then the rightmost slice at full depth.
            var middleRooms = new List<(ProgramRow Row, double L, double R)>();
            for (int i = 1; i < privRows.Count; i++)
            {
                double l = cursor, rr = l + privW[i];
                bool isLast = i == privRows.Count - 1;
                if (!isLast)
                {
                    // Divider to the NEXT slice right: full when that next slice is the last.
                    bool nextIsFull = i + 1 == privRows.Count - 1;
                    AddWall(plan, IntWallMm, "INT-WALLS",
                        P(rr + IntWallMm / 2, nextIsFull ? yA : yT), P(rr + IntWallMm / 2, dl - ec));
                    AddRoom(plan, privRows[i].Row, l, rr, yMid0, yPriv1);
                    middleRooms.Add((privRows[i].Row, l, rr));
                }
                else
                {
                    AddRoom(plan, privRows[i].Row, l, rr, yN0, yPriv1);
                }
                cursor = rr + IntWallMm;
            }

            // ---- the corridor stub + its top wall ----
            (ProgramRow Row, double L, double R)? fullRight = privRows.Count >= 2
                ? (privRows[privRows.Count - 1].Row, wl - ExtWallMm - privW[privRows.Count - 1], wl - ExtWallMm)
                : ((ProgramRow, double, double)?)null;
            double stubL = masterR + IntWallMm;
            double stubR = fullRight != null ? fullRight.Value.L - IntWallMm : wl - ExtWallMm;
            AddWall(plan, IntWallMm, "INT-WALLS",
                P(stubL - IntWallMm / 2, yT), P(stubR + (fullRight != null ? IntWallMm / 2 : IntWallMm), yT));
            plan.Rooms.Add(new LayoutRoom
            {
                Name = "Corridor", Type = "corridor",
                Boundary = Rect(stubL, yN0, stubR, yN0 + stubD),
                Note = $"compact circulation stub, {stubD:0} mm clear — the dining hub distributes",
            });

            // ---- circulation doors ----
            // Entrance: on the fronting wall into the living room; a balcony claims that
            // frontage, so the entrance hops to the side wall by the front corner (the foyer
            // wall). Cased openings knit living↔dining↔stub — doors are the ONLY circulation
            // edges the graph has.
            if (balcony == null)
                AddDoor(plan, extLoop, P(livL + pubW[0] / 2, ec), 1000, "", living.Name,
                    P(livL + pubW[0] / 2, ExtWallMm + 400), null, "main entrance");
            else
                AddDoor(plan, extLoop, P(ec, livY0 + Jamb + 500), 1000, "", living.Name,
                    P(ExtWallMm + 400, livY0 + Jamb + 500), P(ec, livY0 + Jamb),
                    "main entrance (side — the balcony fronts the plan)");

            ProgramRow hub = dining ?? living;
            double hubL = dining != null ? pubX[1] : livL;
            double hubR = dining != null ? pubX[1] + pubW[1] : livR;
            if (dining != null)
                AddDoor(plan, WallAt(plan, livR + IntWallMm / 2), P(livR + IntWallMm / 2, (livY0 + yAclear) / 2),
                    1500, living.Name, dining.Name, null, null,
                    "cased opening — living opens to the dining", "opening");

            // Dining(hub)↔stub cased opening on the spine, sized to the overlap.
            double ovL = Math.Max(stubL, hubL), ovR = Math.Min(stubR, hubR);
            double cased = Math.Min(1200, Math.Floor((ovR - ovL - 2 * Jamb) / 5.0) * 5.0);
            if (cased < 1000)
                throw new InvalidOperationException(
                    $"error: solver defect — the {hub.Name}↔corridor overlap is {ovR - ovL:0} mm, too short " +
                    "for a cased opening; report this brief");
            AddDoor(plan, spine, P((ovL + ovR) / 2, yA), cased, hub.Name, "Corridor",
                null, null, "cased opening — open connection to the corridor stub", "opening");

            // Hinged at the TOP of the divider (the corridor side): its swing then clears the
            // dining centre, where the dining table belongs — a mid-height door starved it.
            double kitDoorY = yAclear - Jamb - 500;
            AddDoor(plan, WallAt(plan, kL - IntWallMm / 2), P(kL - IntWallMm / 2, kitDoorY), 1000,
                hub.Name, kitchen.Name, P(kL + 400, kitDoorY), P(kL - IntWallMm / 2, yAclear - Jamb),
                dining != null ? "kitchen off the dining hub" : "kitchen off the living/dining room");

            // Bedroom doors: master and the rightmost open from the stub's end walls (mid-stub =
            // their corner by construction); middle rooms and the common WC from the stub's top
            // wall, hinged toward the column so leaves fold flat.
            double stubDoorY = yN0 + stubD / 2;
            AddDoor(plan, WallAt(plan, masterR + IntWallMm / 2), P(masterR + IntWallMm / 2, stubDoorY), 900,
                "Corridor", master.Name, P(masterR - 400, stubDoorY),
                P(masterR + IntWallMm / 2, yN0 + stubD + IntWallMm / 2 - Jamb), master.Name + " off the corridor");
            if (fullRight != null)
                AddDoor(plan, WallAt(plan, stubR + IntWallMm / 2), P(stubR + IntWallMm / 2, stubDoorY), 900,
                    "Corridor", fullRight.Value.Row.Name, P(stubR + IntWallMm + 400, stubDoorY),
                    P(stubR + IntWallMm / 2, yN0 + stubD + IntWallMm / 2 - Jamb),
                    fullRight.Value.Row.Name + " off the corridor");
            foreach (var mr in middleRooms)
                AddDoor(plan, WallAt2(plan, yT, horizontal: true), P(mr.L + Jamb + 450, yT), 900,
                    "Corridor", mr.Row.Name, P(mr.L + Jamb + 450, yT + 400), P(mr.L + Jamb, yT),
                    mr.Row.Name + " off the corridor");
            if (commonWc != null)
                AddDoor(plan, WallAt2(plan, yT, horizontal: true), P(colL + Jamb + 375, yT), 750,
                    "Corridor", commonWc.Name, P(colL + Jamb + 375, yT + 400), P(colL + Jamb, yT),
                    "common toilet off the corridor");

            // ---- windows, variant mirror, furniture, validation, orientation, self-check ----
            AddWindows(plan, extLoop, wl, dl);
            Validate(plan, program, wMm, dMm);
            bool mirrored = (variant & 1) == 1;
            int furnSet = (variant >> 1) % FurnishingSolver.VariantCount;
            if (mirrored)
                MirrorX(plan, wl);
            Transform(plan, entrance, wMm, dMm, baseX, baseY);
            Furnish(plan, furnSet);

            CritiqueReport check = PlanCritique.Run(ToFloorModel(plan), kb, adj);
            if (check.Findings.Any(f => f.Severity == CritiqueSeverity.Fail))
                throw new InvalidOperationException(
                    "error: solver self-check failed — this is a solver defect, report it:\n" + check.Summary());
            if (variant > 0)
                plan.Notes.Add($"arrangement variant {variant} of 6" +
                               (mirrored ? " (plan mirrored left-right" : " (same orientation") +
                               $", furnishing set {furnSet})");
            plan.Notes.Add($"self-check: {check.Verdict} (score {check.Score}/100)");
            return plan;
        }

        /// <summary>Reflect the whole solved plan across the vertical mid-axis of its LOCAL
        /// frame (x → wl − x): the living corner swaps sides, doors/windows/hints ride along,
        /// and room boundaries are re-reversed so they stay CCW. A reflection preserves every
        /// distance and area, so validation and hosting margins survive untouched.</summary>
        private static void MirrorX(LayoutPlan plan, double wl)
        {
            Point3d M(Point3d p) => new Point3d(wl - p.X, p.Y, 0);
            foreach (LayoutWall w in plan.Walls)
                for (int i = 0; i < w.Path.Count; i++)
                    w.Path[i] = M(w.Path[i]);
            foreach (LayoutOpening o in plan.Openings)
            {
                o.Center = M(o.Center);
                if (o.SwingHint != null)
                    o.SwingHint = M(o.SwingHint.Value);
                if (o.HingeHint != null)
                    o.HingeHint = M(o.HingeHint.Value);
            }
            foreach (LayoutRoom r in plan.Rooms)
            {
                for (int i = 0; i < r.Boundary.Count; i++)
                    r.Boundary[i] = M(r.Boundary[i]);
                r.Boundary.Reverse();   // reflection flips the winding — restore CCW
            }
        }

        // ---- Stage 30: furnishing (pure — the Stage-10 solver over the plan's own rooms) ----

        /// <summary>Furnish every room that has a template, plus the entrance foyer. Door swings
        /// become keep-out rectangles (the same math CCFURNISH bakes from the database, minus the
        /// database); pieces that do not fit are skipped with an honest note, never overlapped.
        /// <paramref name="variant"/> picks the Stage-10 solver's arrangement set (0-2).</summary>
        internal static void Furnish(LayoutPlan plan, int variant = 0)
        {
            CarsonTypes.RegisterAll();   // catalog roles must resolve (idempotent, headless-safe)

            // The foyer first: pieces beside the entrance door, then fed to the entry room's
            // solve as obstacles so the sofa/dining set respects them.
            var foyerRects = new List<Vec2[]>();
            LayoutOpening? entry = plan.Openings.FirstOrDefault(o => o.Note.StartsWith("main entrance", StringComparison.Ordinal));
            if (entry != null)
                PlaceFoyer(plan, entry, foyerRects);

            foreach (LayoutRoom room in plan.Rooms)
            {
                FurnishingTemplate? tmpl = FurnishingTemplates.For(room.Type);
                if (tmpl == null)
                    continue;   // utility/balcony/corridor stay open — honest, not an error

                var req = new SolveRequest
                {
                    GridGapX = tmpl.GridGapX,
                    GridGapY = tmpl.GridGapY,
                };
                req.Boundary.AddRange(room.Boundary.Select(p => new Vec2(p.X, p.Y)));
                Vec2 ctr = Geo2.Centroid(req.Boundary);

                // Door keep-outs: a leaf needs its full swing square; a cased opening has NO
                // leaf — it only needs a 600 mm passage strip so furniture never blocks the
                // walk-through (the full square starved the dining hub of its own table).
                foreach (LayoutOpening o in plan.Openings.Where(x => x.Family == "door"))
                {
                    if (!(RoomGeometry.Contains(room.Boundary, o.Center)
                          || RoomGeometry.DistanceToEdges(room.Boundary, o.Center) < 320))
                        continue;
                    Vec2 u = WallDirAt(plan, o);
                    Vec2 perp = u.Perp;
                    var c = new Vec2(o.Center.X, o.Center.Y);
                    Vec2 inward = (ctr - c).Dot(perp) >= 0 ? perp : perp * -1;
                    double hw = o.WidthMm / 2;
                    double depth = o.Note.Contains("cased") ? 600 : o.WidthMm;
                    req.Obstacles.Add(new[]
                        { c - u * hw, c + u * hw, c + u * hw + inward * depth, c - u * hw + inward * depth });
                }
                if (entry != null && plan.Openings.Contains(entry)
                    && (RoomGeometry.Contains(room.Boundary, entry.Center)
                        || RoomGeometry.DistanceToEdges(room.Boundary, entry.Center) < 320))
                    req.Obstacles.AddRange(foyerRects);

                foreach (TemplateItem ti in FurnishingTemplates.EffectiveItems(tmpl))
                {
                    IComponentType? t = PresetRouting.Resolve(ti.Role);
                    if (t == null)
                    {
                        plan.Notes.Add($"{room.Name}: no catalog entry for '{ti.Role}' — skipped");
                        continue;
                    }
                    req.Items.Add(new SolveItem
                    {
                        Role = ti.Role, TypeKey = t.Key, Layer = t.FurnitureLayer, IsPreset = t.IsPreset,
                        Rule = ti.Rule, Hint = t.Hint, Priority = ti.Priority, Count = ti.Count,
                        Clearance = ti.Clearance, W = t.Footprint.Width, D = t.Footprint.Depth,
                        FaceInto = ti.FaceInto,
                    });
                }
                if (req.Items.Count == 0)
                    continue;

                SolveResult res = FurnishingSolver.Solve(req, variant % FurnishingSolver.VariantCount);
                foreach (PlacedItem pi in res.Placed)
                    plan.Furniture.Add(new LayoutFurniture
                    {
                        Role = pi.Role, Center = P(pi.Center.X, pi.Center.Y),
                        Rotation = pi.Rotation, Room = room.Name,
                    });
                foreach (string s in res.Skipped)
                    plan.Notes.Add($"{room.Name}: {s} skipped — no clear spot (add manually if wanted)");
            }
        }

        /// <summary>The entrance foyer: a shoe rack and a showcase against the entrance wall,
        /// flanking the door beyond its swing — the small things that make the entry a place.
        /// Each piece must sit fully inside the entry room, else it is skipped with a note.</summary>
        private static void PlaceFoyer(LayoutPlan plan, LayoutOpening entry, List<Vec2[]> foyerRects)
        {
            LayoutRoom? room = plan.Rooms.FirstOrDefault(r =>
                r.Name == entry.ToRoom && r.Boundary.Count >= 3);
            if (room == null)
                return;
            Vec2 u = WallDirAt(plan, entry);
            var c = new Vec2(entry.Center.X, entry.Center.Y);
            Vec2 ctr = Geo2.Centroid(room.Boundary.Select(p => new Vec2(p.X, p.Y)).ToList());
            Vec2 inward = (ctr - c).Dot(u.Perp) >= 0 ? u.Perp : u.Perp * -1;
            double rot = Math.Atan2(inward.Y, inward.X) + Math.PI / 2;   // back (+Y) to the entrance wall

            var cursors = new double[] { entry.WidthMm / 2 + Jamb, entry.WidthMm / 2 + Jamb };
            foreach ((string role, string what) in new[] { ("shoe-rack", "shoe rack"), ("showcase", "showcase") })
            {
                IComponentType? t = PresetRouting.Resolve(role);
                if (t == null)
                    continue;
                bool placed = false;
                for (int s = 0; s < 2 && !placed; s++)
                {
                    Vec2 along = s == 0 ? u : u * -1;
                    // +5 mm off the wall face so the containment test never lands exactly on the
                    // boundary edge (an on-edge corner reads as outside).
                    Vec2 center = c + along * (cursors[s] + t.Footprint.Width / 2)
                                    + inward * (ExtWallMm / 2 + t.Footprint.Depth / 2 + 5);
                    Point3d[] corners = PlacementGeometry.RectCorners(
                        P(center.X, center.Y), t.Footprint.Width, t.Footprint.Depth, rot);
                    if (!corners.All(q => RoomGeometry.Contains(room.Boundary, q)))
                        continue;
                    plan.Furniture.Add(new LayoutFurniture
                    { Role = role, Center = P(center.X, center.Y), Rotation = rot, Room = room.Name });
                    foyerRects.Add(corners.Select(q => new Vec2(q.X, q.Y)).ToArray());
                    cursors[s] += t.Footprint.Width + 100;
                    placed = true;
                }
                if (!placed)
                    plan.Notes.Add($"foyer: no wall run for the {what} beside the entrance — skipped");
            }
        }

        /// <summary>Unit direction of the opening's host wall segment nearest its centre.</summary>
        private static Vec2 WallDirAt(LayoutPlan plan, LayoutOpening o)
        {
            List<Point3d> path = plan.Walls[o.HostWall].Path;
            double best = double.MaxValue;
            var dir = new Vec2(1, 0);
            for (int i = 0; i + 1 < path.Count; i++)
            {
                double d = PlacementGeometry.SegDist(path[i], path[i + 1], o.Center);
                var v = new Vec2(path[i + 1].X - path[i].X, path[i + 1].Y - path[i].Y);
                if (d < best && v.Length > 1e-6)
                {
                    best = d;
                    dir = v.Unit;
                }
            }
            return dir;
        }

        // ---- adapters ----

        /// <summary>The plan as a Stage-16 FloorModel — lets the critique (and the eval) judge
        /// the layout, furniture included, BEFORE anything is staged or built.</summary>
        internal static FloorModel ToFloorModel(LayoutPlan plan)
        {
            var m = new FloorModel();
            var ids = new List<Guid>();
            foreach (LayoutWall w in plan.Walls)
            {
                var wi = new WallInfo { Id = Guid.NewGuid(), Role = w.Role, Width = w.WidthMm };
                wi.Centerline.AddRange(w.Path);
                m.Walls.Add(wi);
                ids.Add(wi.Id);
            }
            foreach (LayoutRoom r in plan.Rooms)
                m.Rooms.Add(new RoomInfo
                {
                    Id = Guid.NewGuid(), Name = r.Name, Type = r.Type, Boundary = r.Boundary.ToList(),
                    AreaM2 = RoomGeometry.Area(r.Boundary) / 1e6, Centroid = RoomGeometry.Centroid(r.Boundary),
                });
            foreach (LayoutOpening o in plan.Openings)
                m.Openings.Add(new OpeningInfo
                {
                    Id = Guid.NewGuid(), Family = o.Family, Width = o.WidthMm,
                    WallId = o.HostWall >= 0 && o.HostWall < ids.Count ? ids[o.HostWall] : Guid.Empty,
                    Center = o.Center,
                });
            foreach (LayoutFurniture f in plan.Furniture)
            {
                IComponentType? t = PresetRouting.Resolve(f.Role);
                m.Components.Add(new ComponentInfo
                {
                    Id = Guid.NewGuid(), Family = f.Role, TypeKey = t?.Key ?? "",
                    Position = f.Center, Rotation = f.Rotation,
                    W = t?.Footprint.Width ?? 0, D = t?.Footprint.Depth ?? 0,
                });
            }
            return m;
        }

        /// <summary>The plan as an ingest staging model: every wall/opening/room/furniture piece
        /// becomes an ACCEPTED candidate (deterministic output, confidence 1.0) so the standard
        /// review → user go-ahead → ingest_build flow materializes it — rule 4's dry-run gate
        /// for free. Calibration factor 1: the solver already works in real mm.
        /// <paramref name="includeStair"/> (extras "stair" — duplex/multi-storey briefs) stages
        /// the required U staircase too; a single-storey flat never gets one uninvited.</summary>
        internal static CandidateModel ToCandidates(LayoutPlan plan, string sourceDesc,
            bool includeStair = false)
        {
            var m = new CandidateModel { Cal = new Calibration(), SourceDesc = sourceDesc };
            m.Notes.AddRange(plan.Notes);
            foreach (LayoutWall w in plan.Walls)
            {
                Candidate c = m.Add(CandidateKind.Wall);
                c.Path = w.Path.ToList();
                c.Width = w.WidthMm;
                c.Role = w.Role;
                c.Confidence = 1.0;
                c.Status = CandidateStatus.Accepted;
                c.Note = "generated layout";
            }
            foreach (LayoutOpening o in plan.Openings)
            {
                Candidate c = m.Add(CandidateKind.Opening);
                c.Center = o.Center;
                c.Family = o.Family;
                c.TypeKey = o.TypeKey;
                c.Width = o.WidthMm;
                c.SwingHint = o.SwingHint;
                c.HingeHint = o.HingeHint;
                c.Confidence = 1.0;
                c.Status = CandidateStatus.Accepted;
                c.Note = o.Note.Length > 0 ? o.Note : $"{o.FromRoom}↔{o.ToRoom}";
            }
            foreach (LayoutRoom r in plan.Rooms)
            {
                Candidate c = m.Add(CandidateKind.Room);
                c.Path = r.Boundary.ToList();
                c.Center = RoomGeometry.Centroid(r.Boundary);
                c.Name = r.Name;
                c.RoomType = r.Type;
                c.Confidence = 1.0;
                c.Status = CandidateStatus.Accepted;
                c.Note = r.Note;
            }
            if (includeStair)
            {
                // The duplex/multi-storey contract includes a staircase. The exact U footprint
                // is sited against the accepted exterior shell DURING THE BUILD (the shared
                // stair site validator picks the spot), never guessed here.
                Candidate stair = m.Add(CandidateKind.Stair);
                stair.Center = plan.Rooms.Count > 0
                    ? RoomGeometry.Centroid(plan.Rooms[0].Boundary) : Point3d.Origin;
                stair.Width = 1000.0;
                stair.SizeA = Config.FloorToFloorHeight;
                stair.Confidence = 1.0;
                stair.Status = CandidateStatus.Accepted;
                stair.Note = "house stair — standard U, sited along the shell's exterior wall at build";
            }
            foreach (LayoutFurniture f in plan.Furniture)
            {
                Candidate c = m.Add(CandidateKind.Furniture);
                c.Role = f.Role;
                c.Center = f.Center;
                c.Rotation = f.Rotation;
                c.Confidence = 1.0;
                c.Status = CandidateStatus.Accepted;
                c.Note = f.Room;
            }
            return m;
        }

        // ---- internals ----

        private static Point3d P(double x, double y) => new Point3d(x, y, 0);

        private static double Snap(double v) => Math.Round(v / 5.0) * 5.0;

        private static double Clamp(double v, double lo, double hi) => Math.Max(lo, Math.Min(hi, v));

        private static double KbVal(List<KbRule> kb, string id, string key, double fallback)
        {
            KbRule? r = kb?.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            return r != null && r.Values.TryGetValue(key, out double v) ? v : fallback;
        }

        private static int AddWall(LayoutPlan plan, double width, string role, params Point3d[] pts)
        {
            plan.Walls.Add(new LayoutWall { WidthMm = width, Role = role, Path = pts.ToList() });
            return plan.Walls.Count - 1;
        }

        /// <summary>Index of the vertical wall whose centerline runs at x.</summary>
        private static int WallAt(LayoutPlan plan, double x)
        {
            for (int i = 0; i < plan.Walls.Count; i++)
            {
                List<Point3d> p = plan.Walls[i].Path;
                if (p.Count == 2 && Math.Abs(p[0].X - p[1].X) < 1e-6 && Math.Abs(p[0].X - x) < 1.0)
                    return i;
            }
            throw new InvalidOperationException($"solver defect: no vertical wall at x={x:0}");
        }

        /// <summary>Index of the horizontal wall whose centerline runs at y.</summary>
        private static int WallAt2(LayoutPlan plan, double y, bool horizontal)
        {
            for (int i = 0; i < plan.Walls.Count; i++)
            {
                List<Point3d> p = plan.Walls[i].Path;
                if (p.Count == 2 && Math.Abs(p[0].Y - p[1].Y) < 1e-6 && Math.Abs(p[0].Y - y) < 1.0)
                    return i;
            }
            throw new InvalidOperationException($"solver defect: no horizontal wall at y={y:0}");
        }

        private static void AddDoor(LayoutPlan plan, int host, Point3d center, double width,
            string from, string to, Point3d? swingInto, Point3d? hinge, string note,
            string typeKey = "")
            => plan.Openings.Add(new LayoutOpening
            {
                Center = center, WidthMm = width, Family = "door", TypeKey = typeKey,
                FromRoom = from, ToRoom = to,
                HostWall = host, SwingHint = swingInto, HingeHint = hinge, Note = note,
            });

        private static void AddRoom(LayoutPlan plan, ProgramRow row, double x0, double x1, double y0, double y1)
        {
            double areaM2 = (x1 - x0) * (y1 - y0) / 1e6;
            string note = areaM2 < row.TargetM2 * 0.85
                ? $"{areaM2:0.0} m2 vs target {row.TargetM2:0.0} — footprint-bound"
                : areaM2 > row.TargetM2 * 1.4
                    ? $"{areaM2:0.0} m2 — absorbs the footprint surplus (target {row.TargetM2:0.0})"
                    : $"{areaM2:0.0} m2 (target {row.TargetM2:0.0})";
            plan.Rooms.Add(new LayoutRoom { Name = row.Name, Type = row.Type, Boundary = Rect(x0, y0, x1, y1), Note = note });
        }

        private static List<Point3d> Rect(double x0, double y0, double x1, double y1)
            => new List<Point3d> { P(x0, y0), P(x1, y0), P(x1, y1), P(x0, y1) };

        /// <summary>One window per habitable room on its longest exterior frontage; 600 mm
        /// ventilators for wet rooms that touch the envelope. A room whose only frontage carries
        /// the entrance door skips the window (noted) rather than crowd two openings into one
        /// short wall segment.</summary>
        private static void AddWindows(LayoutPlan plan, int extLoop, double wl, double dl)
        {
            var habitable = new HashSet<string> { "living", "dining", "master-bed", "bedroom", "study", "kitchen" };
            var wet = new HashSet<string> { "toilet" };
            foreach (LayoutRoom r in plan.Rooms)
            {
                bool hab = habitable.Contains(r.Type);
                bool vent = wet.Contains(r.Type) || r.Name == "Utility";
                if (!hab && !vent)
                    continue;

                var edges = new List<(Point3d A, Point3d B, Point3d Out)>();
                for (int i = 0; i < r.Boundary.Count; i++)
                {
                    Point3d a = r.Boundary[i], b = r.Boundary[(i + 1) % r.Boundary.Count];
                    if (Math.Abs(a.X - b.X) < 1e-6 && Math.Abs(a.X - ExtWallMm) < 1.0)
                        edges.Add((a, b, P(-1, 0)));
                    else if (Math.Abs(a.X - b.X) < 1e-6 && Math.Abs(a.X - (wl - ExtWallMm)) < 1.0)
                        edges.Add((a, b, P(1, 0)));
                    else if (Math.Abs(a.Y - b.Y) < 1e-6 && Math.Abs(a.Y - ExtWallMm) < 1.0)
                        edges.Add((a, b, P(0, -1)));
                    else if (Math.Abs(a.Y - b.Y) < 1e-6 && Math.Abs(a.Y - (dl - ExtWallMm)) < 1.0)
                        edges.Add((a, b, P(0, 1)));
                }
                if (edges.Count == 0)
                    continue;   // interior room — toilets may be internal, habitables are validated later

                // Drop edges an exterior door already occupies (the entrance), then take the
                // longest that still holds the window plus safe jambs — 600 mm to each
                // perpendicular wall centerline, protecting FindHostWall's nearest-wall pick.
                var open = edges.Where(e => !plan.Openings.Any(o =>
                        o.Family == "door" && o.HostWall == extLoop && DoorOnEdge(o.Center, e.A, e.B)))
                    .OrderByDescending(e => e.A.DistanceTo(e.B)).ToList();
                if (open.Count == 0)
                {
                    plan.Notes.Add($"{r.Name}: the entrance holds its exterior frontage — no window added");
                    continue;
                }
                var best = open[0];
                double len = best.A.DistanceTo(best.B);
                double width = r.Type == "master-bed" ? 1500 : hab ? 1200 : 600;
                if (len < width + 1200)
                    width = Math.Max(600, Snap(len - 1200));
                if (len < width + 1200)
                {
                    plan.Notes.Add($"{r.Name}: exterior frontage too short for a window — add one manually if needed");
                    continue;
                }
                Point3d mid = P((best.A.X + best.B.X) / 2, (best.A.Y + best.B.Y) / 2);
                Point3d center = P(mid.X + best.Out.X * ExtWallMm / 2, mid.Y + best.Out.Y * ExtWallMm / 2);
                plan.Openings.Add(new LayoutOpening
                {
                    Center = center, WidthMm = width, Family = "window", FromRoom = r.Name, ToRoom = "",
                    HostWall = extLoop, Note = hab ? "daylight window" : "ventilator",
                });
            }
        }

        /// <summary>Whether a door center lies along an edge's span (within the same wall line):
        /// lateral within half the exterior wall plus slack, longitudinal inside the edge with a
        /// 600 mm margin — the "two openings crowd one short segment" test.</summary>
        private static bool DoorOnEdge(Point3d door, Point3d a, Point3d b)
        {
            double len = a.DistanceTo(b);
            if (len < 1e-6)
                return false;
            var u = new Vector3d((b.X - a.X) / len, (b.Y - a.Y) / len, 0);
            double t = (door.X - a.X) * u.X + (door.Y - a.Y) * u.Y;
            double lat = Math.Abs(-(door.X - a.X) * u.Y + (door.Y - a.Y) * u.X);
            return lat < ExtWallMm && t > -600 && t < len + 600;
        }

        /// <summary>Every room must satisfy its own program floor — the coarse pre-check can pass
        /// footprints the slicing then cannot honestly fill, and those must throw here instead of
        /// staging an under-sized room.</summary>
        private static void Validate(LayoutPlan plan, List<ProgramRow> program, double wMm, double dMm)
        {
            var fails = new List<string>();
            foreach (LayoutRoom r in plan.Rooms)
            {
                ProgramRow? row = program.FirstOrDefault(p => p.Name == r.Name);
                if (row == null)
                    continue;   // corridor
                double area = RoomGeometry.Area(r.Boundary) / 1e6;
                double minDim = Circulation.MinDimension(r.Boundary);
                if (area < row.MinM2 - 0.05)
                    fails.Add($"{r.Name}: {area:0.0} m2 under its {row.MinM2:0.0} m2 minimum");
                if (minDim < row.MinWmm - 1 && row.Kind != "store")
                    fails.Add($"{r.Name}: {minDim:0} mm narrow side under its {row.MinWmm:0} mm minimum");
            }
            if (fails.Count > 0)
            {
                (double sw, double sd) = ResidentialProgram.DeriveFootprint(program, ExtWallMm);
                throw new InvalidOperationException(
                    $"error: the {wMm:0}x{dMm:0} mm footprint cannot fit this program honestly — " +
                    string.Join("; ", fails) + $". Use about {sw:0}x{sd:0} mm (or omit width_mm/depth_mm), " +
                    "or reduce the brief.");
            }
        }

        /// <summary>Rigid map from local coords (fronting edge at the bottom) to world: rotate
        /// for N/E/W, then translate. All four maps preserve orientation (det +1), so CCW room
        /// boundaries stay CCW.</summary>
        private static void Transform(LayoutPlan plan, char entrance, double wMm, double dMm,
            double baseX, double baseY)
        {
            Func<Point3d, Point3d> f;
            switch (entrance)
            {
                case 'N': f = p => P(wMm - p.X + baseX, dMm - p.Y + baseY); break;
                case 'E': f = p => P(wMm - p.Y + baseX, p.X + baseY); break;
                case 'W': f = p => P(p.Y + baseX, dMm - p.X + baseY); break;
                default: f = p => P(p.X + baseX, p.Y + baseY); break;
            }
            foreach (LayoutWall w in plan.Walls)
                for (int i = 0; i < w.Path.Count; i++)
                    w.Path[i] = f(w.Path[i]);
            foreach (LayoutOpening o in plan.Openings)
            {
                o.Center = f(o.Center);
                if (o.SwingHint != null)
                    o.SwingHint = f(o.SwingHint.Value);
                if (o.HingeHint != null)
                    o.HingeHint = f(o.HingeHint.Value);
            }
            foreach (LayoutRoom r in plan.Rooms)
                for (int i = 0; i < r.Boundary.Count; i++)
                    r.Boundary[i] = f(r.Boundary[i]);
            // Furniture is placed AFTER the transform (world coords) — nothing to map here.
        }

        /// <summary>Iteratively distribute clear width by target-area weight with per-room
        /// minimum clamps; the last slice absorbs snapping residue so the total is exact.
        /// With <paramref name="round"/>, each non-last slice lands on the 0.5 m grid when its
        /// minimum and the remaining slices' minima allow it (the field preference — soft).
        /// <paramref name="flagship"/> exempts one slice from rounding: the living room HOLDS
        /// the plan's size hierarchy (largest habitable — the anti-grid contract), and even a
        /// bounded snap of its width can hand that title to the master.</summary>
        private static double[] SliceWidths(double avail, (double Weight, double Min)[] items, string what,
            bool round, int flagship = -1)
        {
            if (items.Sum(i => i.Min) > avail + 1)
                throw new InvalidOperationException(
                    $"error: the {what} needs at least {items.Sum(i => i.Min):0} mm of clear width but only " +
                    $"{avail:0} mm is available — widen the footprint or reduce the brief");

            var w = new double[items.Length];
            var fixedAt = new bool[items.Length];
            while (true)
            {
                double freeW = avail - Enumerable.Range(0, items.Length).Where(i => fixedAt[i]).Sum(i => w[i]);
                double freeWt = Enumerable.Range(0, items.Length).Where(i => !fixedAt[i]).Sum(i => items[i].Weight);
                bool changed = false;
                for (int i = 0; i < items.Length; i++)
                {
                    if (fixedAt[i])
                        continue;
                    w[i] = freeW * items[i].Weight / freeWt;
                    if (w[i] < items[i].Min)
                    {
                        w[i] = items[i].Min;
                        fixedAt[i] = true;
                        changed = true;
                    }
                }
                if (!changed)
                    break;
            }
            double used = 0;
            for (int i = 0; i < w.Length - 1; i++)
            {
                double remMin = 0;
                for (int j = i + 1; j < items.Length; j++)
                    remMin += items[j].Min;
                double hi = avail - used - remMin;
                if (round && i != flagship && TryGrid(w[i], items[i].Min, hi, out double g))
                    w[i] = g;
                else
                    w[i] = Math.Max(items[i].Min, Math.Floor(Math.Min(w[i], hi) / 5.0) * 5.0);
                used += w[i];
            }
            w[w.Length - 1] = avail - used;
            if (w[w.Length - 1] < items[items.Length - 1].Min - 1)
                throw new InvalidOperationException(
                    $"error: the {what} does not fit its minimum widths into {avail:0} mm — widen the footprint");
            return w;
        }

        /// <summary>Best-effort snap of <paramref name="v"/> to the 0.5 m grid inside [lo, hi] —
        /// NEAREST multiple only, and never moved more than 200 mm: a set-out nicety must not
        /// redesign the room (an unbounded snap once stole 445 mm of living depth and made the
        /// master the biggest room). False = keep the exact value; the rule is soft.</summary>
        private static bool TryGrid(double v, double lo, double hi, out double snapped)
        {
            const double G = 500.0;
            const double MaxShift = 200.0;
            snapped = Math.Round(v / G) * G;
            return Math.Abs(snapped - v) <= MaxShift + 1e-9
                   && snapped >= lo - 1e-9 && snapped <= hi + 1e-9;
        }
    }

    /// <summary>The shared sample briefs — ONE table for CCLAYOUTTEST and the eval, so the
    /// interactive demo and the acceptance cases can never drift apart.</summary>
    internal static class LayoutSample
    {
        /// <summary>A comfortable 2BHK: default extras (balcony + utility come standard).</summary>
        internal static ResidentialBrief Brief2Bhk() => new ResidentialBrief
        { Bhk = 2, WidthMm = 9600, DepthMm = 9400, Entrance = 'S' };

        /// <summary>A 3BHK — exercises the middle-bedroom-over-the-stub geometry.</summary>
        internal static ResidentialBrief Brief3Bhk() => new ResidentialBrief
        { Bhk = 3, WidthMm = 13400, DepthMm = 10600, Entrance = 'S' };

        /// <summary>Solve a brief end to end (program → plan) with the shipped KB — the shared
        /// entry the test command, the tool handler and the eval all use.</summary>
        internal static LayoutPlan Solve(ResidentialBrief b, double baseX, double baseY, int variant = 0)
        {
            List<KbRule> kb;
            List<KbAdjacency> adj;
            try { kb = RulesKb.LoadFrom(RulesKb.KbPath(), out _); } catch { kb = new List<KbRule>(); }
            try { adj = RulesKb.LoadAdjacencyFrom(RulesKb.KbPath(), out _); } catch { adj = new List<KbAdjacency>(); }
            List<ProgramRow> program = ResidentialProgram.Synthesize(b);
            double w = b.WidthMm, d = b.DepthMm;
            if (w <= 0 || d <= 0)
                (w, d) = ResidentialProgram.DeriveFootprint(program, LayoutSolver.ExtWallMm);
            return LayoutSolver.Solve(program, w, d, b.Entrance, baseX, baseY, kb, adj, variant);
        }
    }

    /// <summary>CCLAYOUTTEST — solve the sample 2BHK brief and stage it for review (the same
    /// pipeline the generate_layout tool drives), so the solver can be exercised without the
    /// palette. Headless-safe: the base-point prompt defaults to the origin.</summary>
    public class LayoutCommands
    {
        [CommandMethod("CCLAYOUTTEST")]
        public void CcLayoutTest()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            var basePt = new Point3d(0, 0, 0);
            if (!CarsonApp.Headless)
            {
                PromptPointResult pr = ed.GetPoint("\nBase point for the generated 2BHK (Enter = origin): ");
                if (pr.Status == PromptStatus.OK)
                    basePt = pr.Value;
                else if (pr.Status != PromptStatus.None)
                    return;
            }
            try
            {
                CarsonTypes.RegisterAll();
                string libNote = PresetLibrary.AutoImport(AcadApp.DocumentManager.MdiActiveDocument);
                if (libNote.Length > 0)
                    ed.WriteMessage("\n" + libNote);
                try { Txn.Run((tr, db) => PresetStore.ReloadInto(tr, db)); } catch { }
                LayoutPlan plan = LayoutSample.Solve(LayoutSample.Brief2Bhk(), basePt.X, basePt.Y);
                CandidateModel m = LayoutSolver.ToCandidates(plan, "generated layout — sample 2BHK (CCLAYOUTTEST)");
                IngestSession.Current = m;
                IngestOverlay.Show(m);
                ed.WriteMessage("\n" + m.Listing() + "\n");
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage("\n" + ex.Message + "\n");
            }
        }
    }
}
