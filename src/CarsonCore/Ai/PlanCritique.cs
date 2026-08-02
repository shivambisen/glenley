#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(CarsonCore.CritiqueCommands))]

namespace CarsonCore
{
    internal enum CritiqueSeverity { Info, Warn, Fail }

    /// <summary>One design finding: what is wrong, how bad, where, and — per the tool-message
    /// convention — what call fixes it. The measured value always appears in the text so the
    /// critique argues with evidence, never taste.</summary>
    internal sealed class CritiqueFinding
    {
        public string Aspect = "";      // grid | proportion | daylight | plumbing | zoning | circulation | adjacency | clearance
        public CritiqueSeverity Severity;
        public string Text = "";
        public Point3d? At;
    }

    /// <summary>The scored critique. FAIL findings are design defects the assistant must fix
    /// before presenting; WARNs are judgement calls the user may accept.</summary>
    internal sealed class CritiqueReport
    {
        public string Floor = "";
        public List<CritiqueFinding> Findings = new List<CritiqueFinding>();

        public string Verdict => Findings.Any(f => f.Severity == CritiqueSeverity.Fail) ? "FAIL"
            : Findings.Any(f => f.Severity == CritiqueSeverity.Warn) ? "WARN" : "PASS";

        public int Score => Math.Max(0, 100
            - 25 * Findings.Count(f => f.Severity == CritiqueSeverity.Fail)
            - 8 * Findings.Count(f => f.Severity == CritiqueSeverity.Warn));

        public IEnumerable<Point3d> FailPoints
            => Findings.Where(f => f.Severity == CritiqueSeverity.Fail && f.At != null).Select(f => f.At!.Value);

        public string Summary()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"PLAN CRITIQUE — {Floor}: {Verdict} (score {Score}/100)");
            foreach (CritiqueFinding f in Findings.OrderByDescending(x => x.Severity))
                sb.AppendLine($"  [{f.Severity.ToString().ToUpperInvariant()}] {f.Aspect}: {f.Text}");
            if (Findings.Count == 0)
                sb.AppendLine("  no findings — sizes differentiated, daylight reached, plumbing clustered, " +
                              "circulation clean");
            else if (Verdict == "FAIL")
                sb.AppendLine("  fix every FAIL before presenting the design (edit_wall / add_door / " +
                              "swap_opening / add_window, or regenerate with generate_layout replace=true), " +
                              "then run critique_plan again.");
            return sb.ToString();
        }
    }

    /// <summary>
    /// Stage 29 — the deterministic design critic: the measurable qualities that separate an
    /// organized plan from a naive grid (differentiated room sizes, honest proportions, daylight
    /// to habitable rooms, clustered plumbing, a public→private gradient), plus a roll-up of the
    /// existing Stage-26/27 engines so one call judges the whole design. Pure over the Stage-16
    /// FloorModel — the layout solver self-checks through this before staging, the eval asserts
    /// it headlessly, and the critique_plan tool runs it over the drawing as built.
    /// </summary>
    internal static class PlanCritique
    {
        private static readonly HashSet<string> Habitable = new HashSet<string>
            { "living", "dining", "master-bed", "bedroom", "study", "kitchen" };
        private static readonly HashSet<string> DaylightMust = new HashSet<string>
            { "living", "master-bed", "bedroom" };
        private static readonly HashSet<string> Wet = new HashSet<string>
            { "kitchen", "toilet", "shower-toilet" };

        /// <summary>How near a door/window centre must sit to a room's clear boundary to count
        /// as serving that room: half an exterior wall plus slack.</summary>
        private const double OpeningNearMm = 320;
        /// <summary>Room edge to wall centerline for "this edge fronts that wall".</summary>
        private const double FrontageGapMax = 320;
        private const double FrontageOverlapMin = 600;
        /// <summary>Wet clusters further apart than this share no plumbing plane (ADJ-04).</summary>
        private const double WetClusterGapMax = 2500;

        internal static CritiqueReport Run(FloorModel m, List<KbRule> kb, List<KbAdjacency> adj)
        {
            var rep = new CritiqueReport { Floor = m.FileName };
            if (m.Rooms.Count == 0)
            {
                rep.Findings.Add(new CritiqueFinding
                {
                    Aspect = "rooms", Severity = CritiqueSeverity.Fail,
                    Text = "no rooms exist — run detect_rooms (or create_room) first; the critique judges " +
                           "rooms, not bare walls",
                });
                return rep;
            }

            GridItis(m, rep);
            Proportion(m, rep);
            Daylight(m, kb, rep);
            Plumbing(m, kb, rep);
            Zoning(m, kb, rep);
            CirculationShare(m, rep);

            // Roll up the existing engines so one call covers the §3 checks too.
            foreach (string v in Circulation.Analyze(m, kb).Violations)
                rep.Findings.Add(new CritiqueFinding { Aspect = "circulation", Severity = CritiqueSeverity.Fail, Text = v });
            foreach (AdjFinding f in AdjacencyCheck.Run(m, "residential", adj).Violations)
                rep.Findings.Add(new CritiqueFinding
                {
                    Aspect = "adjacency",
                    Severity = f.Kind == "no-door" ? CritiqueSeverity.Fail : CritiqueSeverity.Warn,
                    Text = $"{f.A} {f.Kind} {f.B}: {f.Note}" + (f.Rule.Length > 0 ? $" [{f.Rule}]" : ""),
                });
            foreach (string v in ClearanceCheck.Run(m, kb).Violations)
                rep.Findings.Add(new CritiqueFinding { Aspect = "clearance", Severity = CritiqueSeverity.Warn, Text = v });
            return rep;
        }

        // ---- the five design checks ----

        /// <summary>The signature defect of machine-drawn plans: rooms of DIFFERENT programs at
        /// near-identical sizes. Equal same-type bedrooms are legitimate; an apartment whose
        /// living, bedrooms and kitchen all measure alike was subdivided, not designed.</summary>
        private static void GridItis(FloorModel m, CritiqueReport rep)
        {
            var rooms = m.Rooms
                .Select(r => (Room: r, Type: Circulation.EffectiveType(r.Type, r.Name), Area: Area(r)))
                .Where(r => Habitable.Contains(r.Type) && r.Area > 0).ToList();
            if (rooms.Count < 3)
                return;

            double mean = rooms.Average(r => r.Area);
            double cv = Math.Sqrt(rooms.Sum(r => Math.Pow(r.Area - mean, 2)) / rooms.Count) / mean;
            if (cv < 0.10)
            {
                rep.Findings.Add(new CritiqueFinding
                {
                    Aspect = "grid", Severity = CritiqueSeverity.Fail,
                    Text = $"all {rooms.Count} habitable rooms are near the same size (spread {cv:P0} of the " +
                           $"{mean:0.0} m2 mean) — an equal grid, not a program: living/master should be the " +
                           "largest, kitchen/study compact; for a residential brief regenerate with " +
                           "generate_layout instead of hand-slicing",
                });
                return;
            }

            foreach (var seed in rooms)
            {
                var cluster = rooms.Where(r => Math.Abs(r.Area - seed.Area) <= 0.05 * seed.Area).ToList();
                if (cluster.Count >= 3 && cluster.Select(c => c.Type).Distinct().Count() >= 2)
                {
                    rep.Findings.Add(new CritiqueFinding
                    {
                        Aspect = "grid", Severity = CritiqueSeverity.Fail, At = seed.Room.Centroid,
                        Text = $"{cluster.Count} rooms of different programs measure within 5% of " +
                               $"{seed.Area:0.0} m2 ({string.Join(", ", cluster.Select(c => c.Room.Name))}) — " +
                               "size rooms to their use, not to a grid",
                    });
                    return;
                }
            }
        }

        /// <summary>Rooms stretched past their program's honest proportion read as leftover
        /// strips. Limits come from the same standards table the solver aims at.</summary>
        private static void Proportion(FloorModel m, CritiqueReport rep)
        {
            foreach (RoomInfo r in m.Rooms)
            {
                string kind = KindOf(r);
                if (kind.Length == 0 || kind == "corridor")
                    continue;
                double shortSide = Circulation.MinDimension(r.Boundary);
                if (shortSide < 1)
                    continue;
                double longSide = LongDimension(r.Boundary);
                double maxAspect;
                try { maxAspect = ResidentialProgram.Std(kind).MaxAspect; }
                catch { continue; }   // no standard for this kind — nothing honest to assert
                if (longSide / shortSide > maxAspect + 0.01)
                    rep.Findings.Add(new CritiqueFinding
                    {
                        Aspect = "proportion", Severity = CritiqueSeverity.Warn, At = r.Centroid,
                        Text = $"'{r.Name}' is {longSide:0}x{shortSide:0} mm (aspect {longSide / shortSide:0.0} " +
                               $"vs {maxAspect:0.0} max for a {kind}) — a strip, not a room; square it up " +
                               "with edit_wall",
                    });
            }
        }

        /// <summary>ROOM-02: habitable rooms must reach daylight — an exterior frontage carrying
        /// a window (or a door to a balcony). Bedrooms/living FAIL without it; dining/kitchen/
        /// study warn (they may borrow light in an open plan).</summary>
        private static void Daylight(FloorModel m, List<KbRule> kb, CritiqueReport rep)
        {
            List<RoomInfo> balconies = m.Rooms
                .Where(r => Circulation.EffectiveType(r.Type, r.Name) == "balcony").ToList();
            foreach (RoomInfo r in m.Rooms)
            {
                string t = Circulation.EffectiveType(r.Type, r.Name);
                if (!Habitable.Contains(t))
                    continue;
                CritiqueSeverity sev = DaylightMust.Contains(t) ? CritiqueSeverity.Fail : CritiqueSeverity.Warn;

                bool frontage = HasExteriorFrontage(m, r);
                bool balconyDoor = balconies.Any(b => m.Openings.Any(o =>
                    IsDoor(o) && Near(o.Center, r.Boundary) && Near(o.Center, b.Boundary)));
                bool window = m.Openings.Any(o =>
                    string.Equals(o.Family, "window", StringComparison.OrdinalIgnoreCase)
                    && Near(o.Center, r.Boundary)
                    && m.Walls.Any(w => w.Id == o.WallId
                        && w.Role.StartsWith("EXT", StringComparison.OrdinalIgnoreCase)));

                if (!frontage && !balconyDoor)
                    rep.Findings.Add(new CritiqueFinding
                    {
                        Aspect = "daylight", Severity = sev, At = r.Centroid,
                        Text = Cite(kb, "ROOM-02", $"'{r.Name}' has no exterior wall at all — daylight is " +
                            "impossible there; move it to the envelope (regenerate the layout or edit_wall)"),
                    });
                else if (!window && !balconyDoor)
                    rep.Findings.Add(new CritiqueFinding
                    {
                        Aspect = "daylight", Severity = sev, At = r.Centroid,
                        Text = Cite(kb, "ROOM-02", $"'{r.Name}' fronts the exterior but has no window — " +
                            "add_window on its exterior wall"),
                    });
            }
        }

        /// <summary>ADJ-04's plan-view reading: wet rooms (kitchen/toilets/utility) should form
        /// wall-sharing clusters near one another so drainage runs stay short. A wet cluster
        /// beyond ~2.5 m of every other shares no plumbing plane.</summary>
        private static void Plumbing(FloorModel m, List<KbRule> kb, CritiqueReport rep)
        {
            List<RoomInfo> wet = m.Rooms.Where(r =>
                Wet.Contains(Circulation.EffectiveType(r.Type, r.Name))
                || (r.Name ?? "").ToLowerInvariant().Contains("utility")).ToList();
            if (wet.Count < 2)
                return;

            // Union-find over shared walls.
            var cluster = Enumerable.Range(0, wet.Count).ToArray();
            int Root(int i) { while (cluster[i] != i) i = cluster[i] = cluster[cluster[i]]; return i; }
            for (int i = 0; i < wet.Count; i++)
                for (int j = i + 1; j < wet.Count; j++)
                    if (RoomsShareWall(wet[i], wet[j]))
                        cluster[Root(i)] = Root(j);

            var groups = Enumerable.Range(0, wet.Count).GroupBy(Root).ToList();
            if (groups.Count <= 1)
                return;
            foreach (var g in groups)
            {
                double gap = groups.Where(o => o.Key != g.Key)
                    .Min(o => GroupGap(g.Select(i => wet[i]), o.Select(i => wet[i])));
                if (gap > WetClusterGapMax)
                {
                    RoomInfo worst = wet[g.First()];
                    rep.Findings.Add(new CritiqueFinding
                    {
                        Aspect = "plumbing", Severity = CritiqueSeverity.Warn, At = worst.Centroid,
                        Text = Cite(kb, "ADJ-04", $"wet rooms are scattered: {Names(g.Select(i => wet[i]))} " +
                            $"sit {gap / 1000.0:0.0} m from every other wet area — cluster toilets back-to-back " +
                            "and near the kitchen/utility so plumbing shares one plane"),
                    });
                }
            }
        }

        /// <summary>ADJ-03's gradient: a bedroom door straight off the living/dining skips the
        /// private-zone buffer. A corridor (or any non-living buffer) between them clears it.</summary>
        private static void Zoning(FloorModel m, List<KbRule> kb, CritiqueReport rep)
        {
            CircGraph g = Circulation.Build(m);
            foreach (CircEdge e in g.Edges)
            {
                CircNode a = g.Nodes[e.A], b = g.Nodes[e.B];
                if (a.Kind != CircNodeKind.Room || b.Kind != CircNodeKind.Room)
                    continue;
                bool bedLiving =
                    (IsBed(a.Type) && (b.Type == "living" || b.Type == "dining")) ||
                    (IsBed(b.Type) && (a.Type == "living" || a.Type == "dining"));
                if (bedLiving)
                    rep.Findings.Add(new CritiqueFinding
                    {
                        Aspect = "zoning", Severity = CritiqueSeverity.Warn, At = e.At,
                        Text = Cite(kb, "ADJ-03", $"'{(IsBed(a.Type) ? a.Name : b.Name)}' opens directly off " +
                            $"the {(IsBed(a.Type) ? b.Type : a.Type)} — no privacy buffer; reach bedrooms " +
                            "from a corridor/hall instead"),
                    });
            }
        }

        /// <summary>The space-waste check (Stage 30, straight from the field critique): dedicated
        /// circulation should be a compact stub off the living/dining hub — a full-width corridor
        /// band burns floor the rooms should have. Reference plans run 4-10%; past 12% the plan
        /// is paying for hallway, past 18% the layout is organized around its corridors.</summary>
        private static void CirculationShare(FloorModel m, CritiqueReport rep)
        {
            double total = m.Rooms.Sum(Area);
            if (total < 1)
                return;
            double corr = m.Rooms.Where(r => Circulation.EffectiveType(r.Type, r.Name) == "corridor").Sum(Area);
            double share = corr / total;
            if (share <= 0.12)
                return;
            rep.Findings.Add(new CritiqueFinding
            {
                Aspect = "circulation-share",
                Severity = share > 0.18 ? CritiqueSeverity.Fail : CritiqueSeverity.Warn,
                At = m.Rooms.FirstOrDefault(r => Circulation.EffectiveType(r.Type, r.Name) == "corridor")?.Centroid,
                Text = $"circulation consumes {share:P0} of the floor ({corr:0.0} of {total:0.0} m2) — a " +
                       "corridor should be a compact stub off the living/dining hub (~5-10%); absorb the " +
                       "band into the rooms (edit_wall) or regenerate with generate_layout",
            });
        }

        // ---- helpers ----

        private static bool IsBed(string t) => t == "bedroom" || t == "master-bed";

        private static bool IsDoor(OpeningInfo o)
            => string.Equals(o.Family, "door", StringComparison.OrdinalIgnoreCase);

        private static double Area(RoomInfo r)
            => r.AreaM2 > 0 ? r.AreaM2 : RoomGeometry.Area(r.Boundary) / 1e6;

        private static string Names(IEnumerable<RoomInfo> rooms)
            => string.Join(", ", rooms.Select(r => $"'{r.Name}'"));

        private static double LongDimension(IList<Point3d> boundary)
        {
            if (boundary == null || boundary.Count < 3)
                return 0;
            double minX = boundary.Min(p => p.X), maxX = boundary.Max(p => p.X);
            double minY = boundary.Min(p => p.Y), maxY = boundary.Max(p => p.Y);
            return Math.Max(maxX - minX, maxY - minY);
        }

        /// <summary>Standards-table key for a room — utility shares the store taxonomy type, so
        /// the name disambiguates. "" = no standard applies.</summary>
        private static string KindOf(RoomInfo r)
        {
            string t = Circulation.EffectiveType(r.Type, r.Name);
            if (t == "store")
                return (r.Name ?? "").ToLowerInvariant().Contains("utilit") ? "utility" : "store";
            return ResidentialProgram.StandardKinds.Contains(t, StringComparer.OrdinalIgnoreCase) ? t : "";
        }

        private static bool Near(Point3d p, IList<Point3d> boundary)
            => boundary.Count >= 3 && (RoomGeometry.Contains(boundary, p)
                || RoomGeometry.DistanceToEdges(boundary, p) < OpeningNearMm);

        private static bool HasExteriorFrontage(FloorModel m, RoomInfo r)
        {
            foreach (WallInfo w in m.Walls.Where(x => x.Role.StartsWith("EXT", StringComparison.OrdinalIgnoreCase)))
                for (int s = 0; s + 1 < w.Centerline.Count; s++)
                    for (int i = 0; i < r.Boundary.Count; i++)
                        if (PlacementGeometry.ParallelClose(
                                r.Boundary[i], r.Boundary[(i + 1) % r.Boundary.Count],
                                w.Centerline[s], w.Centerline[s + 1], FrontageGapMax, FrontageOverlapMin))
                            return true;
            return false;
        }

        private static bool RoomsShareWall(RoomInfo a, RoomInfo b)
        {
            for (int i = 0; i < a.Boundary.Count; i++)
                for (int j = 0; j < b.Boundary.Count; j++)
                    if (PlacementGeometry.ParallelClose(
                            a.Boundary[i], a.Boundary[(i + 1) % a.Boundary.Count],
                            b.Boundary[j], b.Boundary[(j + 1) % b.Boundary.Count], 500, 600))
                        return true;
            return false;
        }

        /// <summary>Min bounding-box gap between two groups of rooms (0 = touching/overlap).</summary>
        private static double GroupGap(IEnumerable<RoomInfo> a, IEnumerable<RoomInfo> b)
        {
            (double minX, double minY, double maxX, double maxY) Box(IEnumerable<RoomInfo> rooms)
            {
                var pts = rooms.SelectMany(r => r.Boundary).ToList();
                return (pts.Min(p => p.X), pts.Min(p => p.Y), pts.Max(p => p.X), pts.Max(p => p.Y));
            }
            var ba = Box(a);
            var bb = Box(b);
            double dx = Math.Max(0, Math.Max(bb.minX - ba.maxX, ba.minX - bb.maxX));
            double dy = Math.Max(0, Math.Max(bb.minY - ba.maxY, ba.minY - bb.maxY));
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static string Cite(List<KbRule> kb, string id, string finding)
            => (kb != null && kb.Any(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase))
                   ? "[" + id + "] " : "") + finding;
    }

    /// <summary>The db shim: read floors through the Stage-16 reader, critique each, highlight
    /// failures. Used by CCCRITIQUE and the critique_plan tool — the engine above never touches
    /// the database (same split as CirculationRunner).</summary>
    internal static class CritiqueRunner
    {
        internal static string Run(string floorSpec)
        {
            List<KbRule> kb;
            List<KbAdjacency> adj;
            try { kb = RulesKb.LoadFrom(RulesKb.KbPath(), out _); } catch { kb = new List<KbRule>(); }
            try { adj = RulesKb.LoadAdjacencyFrom(RulesKb.KbPath(), out _); } catch { adj = new List<KbAdjacency>(); }

            var sb = new StringBuilder();
            var highlight = new List<Point3d>();
            Txn.Run((tr, db) =>
            {
                var targets = new List<FloorTarget>();
                if (!string.IsNullOrWhiteSpace(floorSpec) && FloorReader.All(tr, db).Count == 0)
                {
                    targets.Add(new FloorTarget());   // non-project drawing: the host IS the plan
                }
                else if (!string.IsNullOrWhiteSpace(floorSpec))
                {
                    FloorTarget? t = FloorReader.Resolve(tr, db, floorSpec, out string err);
                    if (t == null)
                    {
                        sb.Append("error: ").Append(err);
                        return;
                    }
                    targets.Add(t);
                }
                else
                {
                    targets = FloorReader.All(tr, db);
                    if (targets.Count == 0)
                        targets.Add(new FloorTarget());
                }

                foreach (FloorTarget t in targets)
                {
                    FloorModel m = FloorReader.Read(tr, db, t);
                    CritiqueReport rep = PlanCritique.Run(m, kb, adj);
                    sb.AppendLine(rep.Summary());
                    highlight.AddRange(rep.FailPoints.Select(p => p + t.Shift));
                }
            });

            if (highlight.Count > 0)
            {
                try { DryRunHighlight.Show(highlight); }
                catch { /* headless: no graphics pipeline — the text report is the product */ }
            }
            return sb.ToString().TrimEnd();
        }
    }

    /// <summary>CCCRITIQUE — the design critique for the project's floors (or the plan in the
    /// host drawing): the command-line twin of the critique_plan tool.</summary>
    public class CritiqueCommands
    {
        [CommandMethod("CCCRITIQUE")]
        public void CcCritique()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            ed.WriteMessage("\n" + CritiqueRunner.Run("") + "\n");
        }
    }
}
