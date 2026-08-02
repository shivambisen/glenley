#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(CarsonCore.PlacementCommands))]

namespace CarsonCore
{
    // ---- Stage 27 reports (plain data — the brain reasons over these) ----

    internal sealed class AdjFinding
    {
        public string Kind = "";        // near | no-door
        public string A = "", B = "";   // room-type pair from the matrix
        public bool Applicable;         // both types exist in the plan
        public bool Ok;
        public string Rule = "";
        public string Note = "";
    }

    internal sealed class AdjacencyReport
    {
        public string Building = "";
        public List<AdjFinding> Findings = new List<AdjFinding>();
        public IEnumerable<AdjFinding> Violations => Findings.Where(f => f.Applicable && !f.Ok);

        public string Summary()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"ADJACENCY CHECK — building type '{Building}' (desired matrix from the KB vs the actual plan):");
            foreach (AdjFinding f in Findings)
            {
                string cite = f.Rule.Length > 0 ? $" [{f.Rule}]" : "";
                sb.AppendLine(!f.Applicable
                    ? $"  {f.A} {f.Kind} {f.B}: not applicable — the plan has no {f.Note}"
                    : $"  {f.A} {f.Kind} {f.B}: {(f.Ok ? "OK" : "VIOLATED")} — {f.Note}{cite}");
            }
            if (!Findings.Any())
                sb.AppendLine("  (the KB has no adjacency matrix for this building type)");
            return sb.ToString();
        }
    }

    internal sealed class ClearanceReport
    {
        public List<string> Violations = new List<string>();
        public List<string> Notes = new List<string>();
        public List<Point3d> FailPoints = new List<Point3d>();

        public string Summary()
        {
            var sb = new StringBuilder();
            sb.AppendLine("CLEARANCE / OFFSET CHECK (door swings, wall offsets, setbacks, furniture gaps; mm):");
            foreach (string n in Notes)
                sb.AppendLine("  " + n);
            sb.AppendLine(Violations.Count == 0
                ? "  violations: none"
                : "  violations:\n" + string.Join("\n", Violations.Select(v => "    " + v)));
            return sb.ToString();
        }
    }

    internal sealed class ScoreItem
    {
        public string Aspect = "";      // reachability | centrality | fit | openings | grid | stacking
        public double Pts, Max;
        public string Note = "";
    }

    internal sealed class ScoredPlacement
    {
        public Point3d At;
        public double W, D;             // chosen (possibly swapped) footprint orientation
        public string Room = "";
        public bool Feasible;           // inside a room and the footprint fits
        public double Total, MaxTotal;
        public List<ScoreItem> Breakdown = new List<ScoreItem>();

        public double Percent => MaxTotal <= 0 ? 0 : 100.0 * Total / MaxTotal;

        public string Summary()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"candidate @({At.X:0},{At.Y:0}) in {(Room.Length > 0 ? $"'{Room}'" : "no room")}: " +
                          $"score {Percent:0}/100" + (Feasible ? "" : " (NOT FEASIBLE)"));
            foreach (ScoreItem s in Breakdown)
                sb.AppendLine($"    {s.Aspect} {s.Pts:0}/{s.Max:0} — {s.Note}");
            return sb.ToString();
        }
    }

    /// <summary>
    /// Stage 27 — adjacency check (architect-brain.md §3): the KB's desired-adjacency matrix per
    /// building type vs the plan as built. "Near" is satisfied by a shared wall stretch OR a
    /// connecting door; "no-door" is violated by a DIRECT door between the two types (ADJ-02's
    /// "toilet must not open into the kitchen"). Pure over the FloorModel + the Stage-26 graph —
    /// door topology comes from the same probe logic circulation uses, never re-derived.
    /// </summary>
    internal static class AdjacencyCheck
    {
        private const double SharedWallGapMax = 500;    // inner faces across one wall
        private const double SharedWallOverlapMin = 600;

        internal static AdjacencyReport Run(FloorModel m, string building, List<KbAdjacency> matrix)
        {
            var rep = new AdjacencyReport { Building = building };
            CircGraph g = Circulation.Build(m);

            // Door pairs between room TYPES (both endpoints are rooms).
            var doorPairs = new List<(string A, string B, Point3d At)>();
            foreach (CircEdge e in g.Edges)
            {
                CircNode a = g.Nodes[e.A], b = g.Nodes[e.B];
                if (a.Kind == CircNodeKind.Room && b.Kind == CircNodeKind.Room)
                    doorPairs.Add((a.Type, b.Type, e.At));
            }

            var types = new HashSet<string>(m.Rooms.Select(r => Circulation.EffectiveType(r.Type, r.Name)));

            foreach (KbAdjacency want in matrix.Where(x =>
                         string.Equals(x.Building, building, StringComparison.OrdinalIgnoreCase)))
            {
                var f = new AdjFinding { Kind = want.Kind, A = want.A, B = want.B, Rule = want.Rule };
                bool hasA = types.Contains(want.A), hasB = types.Contains(want.B);
                if (!hasA || !hasB)
                {
                    f.Applicable = false;
                    f.Note = (!hasA ? want.A : want.B) + " room";
                    rep.Findings.Add(f);
                    continue;
                }
                f.Applicable = true;

                if (want.Kind == "near")
                {
                    bool viaDoor = doorPairs.Any(p => Match(p.A, p.B, want.A, want.B));
                    bool viaWall = !viaDoor && SharesWall(m, want.A, want.B);
                    f.Ok = viaDoor || viaWall;
                    f.Note = f.Ok
                        ? (viaDoor ? "connected by a door" : "they share a wall")
                        : "no shared wall and no connecting door between them";
                }
                else // no-door
                {
                    (string A, string B, Point3d At) hit = doorPairs.FirstOrDefault(p => Match(p.A, p.B, want.A, want.B));
                    f.Ok = hit.A == null;
                    f.Note = f.Ok
                        ? "no direct door between them"
                        : $"a door @({hit.At.X:0},{hit.At.Y:0}) opens the {want.A} directly into the {want.B} — " +
                          "interpose a lobby/passage";
                }
                rep.Findings.Add(f);
            }
            return rep;
        }

        private static bool Match(string a, string b, string wantA, string wantB)
            => (a == wantA && b == wantB) || (a == wantB && b == wantA);

        /// <summary>Two room types share a wall when any boundary edge pair runs parallel within
        /// one wall's thickness of each other for a real stretch (≥600 mm).</summary>
        private static bool SharesWall(FloorModel m, string typeA, string typeB)
        {
            List<RoomInfo> asRooms = m.Rooms.Where(r => Circulation.EffectiveType(r.Type, r.Name) == typeA).ToList();
            List<RoomInfo> bsRooms = m.Rooms.Where(r => Circulation.EffectiveType(r.Type, r.Name) == typeB).ToList();
            foreach (RoomInfo ra in asRooms)
                foreach (RoomInfo rb in bsRooms)
                    for (int i = 0; i < ra.Boundary.Count; i++)
                        for (int j = 0; j < rb.Boundary.Count; j++)
                        {
                            Point3d a1 = ra.Boundary[i], a2 = ra.Boundary[(i + 1) % ra.Boundary.Count];
                            Point3d b1 = rb.Boundary[j], b2 = rb.Boundary[(j + 1) % rb.Boundary.Count];
                            if (PlacementGeometry.ParallelClose(a1, a2, b1, b2,
                                    SharedWallGapMax, SharedWallOverlapMin))
                                return true;
                        }
            return false;
        }
    }

    /// <summary>
    /// Stage 27 — clearance / offset checks (architect-brain.md §2 "offsets/setbacks/clearances"):
    /// door swings (a door must be able to open 90° into SOME room on SOME hinge — only a door
    /// blocked on every side and hand is a defect, because a drafter can always flip the hand),
    /// sliver wall offsets (CLR-04), plot setbacks when a site boundary exists (CLR-01), and
    /// furniture gaps from the real catalog footprints (CLR-03). Thresholds come from the
    /// editable KB; every violation carries a measured value.
    /// </summary>
    internal static class ClearanceCheck
    {
        internal static ClearanceReport Run(FloorModel m, List<KbRule> kb)
        {
            var rep = new ClearanceReport();
            DoorSwings(m, kb, rep);
            WallOffsets(m, kb, rep);
            Setbacks(m, kb, rep);
            FurnitureGaps(m, kb, rep);
            return rep;
        }

        private static void DoorSwings(FloorModel m, List<KbRule> kb, ClearanceReport rep)
        {
            foreach (OpeningInfo o in m.Openings.Where(x =>
                         string.Equals(x.Family, "door", StringComparison.OrdinalIgnoreCase)))
            {
                WallInfo? host = m.Walls.FirstOrDefault(w => w.Id == o.WallId);
                if (host == null || host.Centerline.Count < 2 || o.Width <= 0)
                    continue;
                Vector3d dir = PlacementGeometry.WallDirAt(host, o.Center);
                var n = new Vector3d(-dir.Y, dir.X, 0);

                bool anyRoomSide = false, anyClear = false;
                foreach (double side in new[] { 1.0, -1.0 })
                {
                    Point3d probe = o.Center + n * side * (host.Width / 2.0 + 150);
                    RoomInfo? room = m.Rooms.FirstOrDefault(r => RoomGeometry.Contains(r.Boundary, probe));
                    if (room == null)
                        continue;
                    anyRoomSide = true;
                    // The leaf hangs from the wall FACE (not the centerline): arc origin there.
                    Point3d faceC = o.Center + n * side * (host.Width / 2.0);
                    foreach (double hand in new[] { 1.0, -1.0 })
                    {
                        Point3d hinge = faceC + dir * hand * (o.Width / 2.0);
                        if (SwingClear(room.Boundary, hinge, dir * -hand, n * side, o.Width))
                        { anyClear = true; break; }
                    }
                    if (anyClear)
                        break;
                }
                if (anyRoomSide && !anyClear)
                {
                    rep.Violations.Add(Cite(kb, "CLR-02",
                        $"door @({o.Center.X:0},{o.Center.Y:0}) ({o.Width:0} mm) cannot swing open 90° on any " +
                        "hinge or side — the swing hits a wall; widen the space or relocate the door"));
                    rep.FailPoints.Add(o.Center);
                }
            }
        }

        /// <summary>The 90° swing test: rotate the leaf from the closed position (along the wall)
        /// into the room in 15° steps; tip and mid-leaf must stay inside the room polygon the
        /// whole way. Any sample outside = the leaf hits that boundary wall.</summary>
        private static bool SwingClear(IList<Point3d> room, Point3d hinge, Vector3d leafDir,
            Vector3d intoRoom, double width)
        {
            for (int deg = 15; deg <= 90; deg += 15)
            {
                double t = deg * Math.PI / 180.0;
                Vector3d v = leafDir * Math.Cos(t) + intoRoom * Math.Sin(t);
                if (!RoomGeometry.Contains(room, hinge + v * width)
                    || !RoomGeometry.Contains(room, hinge + v * (width * 0.5)))
                    return false;
            }
            return true;
        }

        private static void WallOffsets(FloorModel m, List<KbRule> kb, ClearanceReport rep)
        {
            double min = KbVal(kb, "CLR-04", "min_parallel_gap_mm", 600);
            for (int i = 0; i < m.Walls.Count; i++)
                for (int j = i + 1; j < m.Walls.Count; j++)
                {
                    WallInfo a = m.Walls[i], b = m.Walls[j];
                    for (int si = 0; si + 1 < a.Centerline.Count; si++)
                        for (int sj = 0; sj + 1 < b.Centerline.Count; sj++)
                        {
                            double gap = PlacementGeometry.ParallelGap(
                                a.Centerline[si], a.Centerline[si + 1],
                                b.Centerline[sj], b.Centerline[sj + 1], SharedOverlapMin);
                            if (gap < 0)
                                continue;   // not parallel / no overlap
                            double clear = gap - (a.Width + b.Width) / 2.0;
                            if (clear > 5 && clear < min)
                            {
                                Point3d at = a.Centerline[si] + (a.Centerline[si + 1] - a.Centerline[si]) * 0.5;
                                rep.Violations.Add(Cite(kb, "CLR-04",
                                    $"parallel walls near ({at.X:0},{at.Y:0}) leave a {clear:0} mm sliver — " +
                                    $"under the {min:0} mm minimum; merge them or absorb the offset"));
                                rep.FailPoints.Add(at);
                            }
                        }
                }
        }

        private const double SharedOverlapMin = 600;

        private static void Setbacks(FloorModel m, List<KbRule> kb, ClearanceReport rep)
        {
            if (m.SiteBoundary.Count < 3)
                return;   // no site boundary drawn — setbacks not judgeable, and we never invent one
            double min = KbVal(kb, "CLR-01", "side_mm", 1500);
            double worst = double.MaxValue;
            Point3d worstAt = Point3d.Origin;
            bool outside = false;
            foreach (WallInfo w in m.Walls.Where(x => x.Role.StartsWith("EXT", StringComparison.OrdinalIgnoreCase)))
                for (int i = 0; i + 1 < w.Centerline.Count; i++)
                    foreach (double t in new[] { 0.0, 0.5, 1.0 })
                    {
                        Point3d p = w.Centerline[i] + (w.Centerline[i + 1] - w.Centerline[i]) * t;
                        if (!RoomGeometry.Contains(m.SiteBoundary, p))
                        { outside = true; worstAt = p; break; }
                        double dist = RoomGeometry.DistanceToEdges(m.SiteBoundary, p) - w.Width / 2.0;
                        if (dist < worst) { worst = dist; worstAt = p; }
                    }

            if (outside)
            {
                rep.Violations.Add(Cite(kb, "CLR-01",
                    $"the building crosses the site boundary near ({worstAt.X:0},{worstAt.Y:0})"));
                rep.FailPoints.Add(worstAt);
            }
            else if (worst < double.MaxValue)
            {
                rep.Notes.Add($"minimum setback to the site boundary: {worst:0} mm (near {worstAt.X:0},{worstAt.Y:0})");
                if (worst < min)
                {
                    rep.Violations.Add(Cite(kb, "CLR-01",
                        $"setback {worst:0} mm near ({worstAt.X:0},{worstAt.Y:0}) — under the {min:0} mm side minimum " +
                        "(check front/rear against the local bylaws too)"));
                    rep.FailPoints.Add(worstAt);
                }
            }
        }

        /// <summary>Pieces designed to sit together (or hang above the floor): a chair tucks
        /// under its table, a bedside table touches the bed, a counter run tiles edge to edge,
        /// bathroom fixtures cluster — their small gaps are the arrangement, not a blocked
        /// walking route. CLR-03 predates furnished generated plans (Stage 30); without this
        /// exemption every real furnishing template reads as a violation.</summary>
        private static readonly HashSet<string> Accent = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "chair", "bedside-table", "coffee-table", "plant", "shoe-rack", "showcase", "console" };
        private static readonly HashSet<string> Mounted = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "tv", "mirror", "kitchen-overhead" };
        private static readonly HashSet<string> KitchenRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "kitchen-base", "sink", "hob", "fridge" };
        private static readonly HashSet<string> BathSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "wc", "washbasin", "shower", "bathtub" };

        private static bool Companions(string a, string b)
            => Accent.Contains(a) || Accent.Contains(b)
               || Mounted.Contains(a) || Mounted.Contains(b)
               || (KitchenRun.Contains(a) && KitchenRun.Contains(b))
               || (BathSet.Contains(a) && BathSet.Contains(b))
               // The wardrobe fronts the bed across the dressing gap — that gap IS the
               // arrangement (the reference plans run 400-500 mm there), not a blocked route.
               || (a.Equals("wardrobe", StringComparison.OrdinalIgnoreCase) && b.StartsWith("bed-", StringComparison.OrdinalIgnoreCase))
               || (b.Equals("wardrobe", StringComparison.OrdinalIgnoreCase) && a.StartsWith("bed-", StringComparison.OrdinalIgnoreCase));

        private static void FurnitureGaps(FloorModel m, List<KbRule> kb, ClearanceReport rep)
        {
            double min = KbVal(kb, "CLR-03", "min_gap_mm", 600);
            List<ComponentInfo> furn = m.Components.Where(c => c.W > 0 && c.D > 0).ToList();
            for (int i = 0; i < furn.Count; i++)
                for (int j = i + 1; j < furn.Count; j++)
                {
                    if (Companions(furn[i].Family, furn[j].Family))
                        continue;
                    double gap = PlacementGeometry.RectGap(
                        PlacementGeometry.RectCorners(furn[i].Position, furn[i].W, furn[i].D, furn[i].Rotation),
                        PlacementGeometry.RectCorners(furn[j].Position, furn[j].W, furn[j].D, furn[j].Rotation));
                    if (gap >= min)
                        continue;
                    string what = $"{furn[i].Family} and {furn[j].Family} near " +
                                  $"({furn[i].Position.X:0},{furn[i].Position.Y:0})";
                    rep.Violations.Add(Cite(kb, "CLR-03", gap < 5
                        ? $"{what} touch/overlap"
                        : $"{what} leave only a {gap:0} mm gap — under the {min:0} mm walking minimum"));
                    rep.FailPoints.Add(furn[i].Position);
                }
        }

        private static double KbVal(List<KbRule> kb, string id, string key, double fallback)
        {
            KbRule? r = kb?.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            return r != null && r.Values.TryGetValue(key, out double v) ? v : fallback;
        }

        private static string Cite(List<KbRule> kb, string id, string finding)
            => (kb != null && kb.Any(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase))
                   ? "[" + id + "] " : "") + finding;
    }

    /// <summary>
    /// Stage 27 — placement scoring + candidate generation (architect-brain.md §3): score a
    /// candidate location for an element (stair, room, column, …) against the KB rules and
    /// return the PER-ASPECT breakdown, so the brain can explain "why here" with measured values
    /// instead of taste. Aspects that cannot be judged on this plan (no column grid, no other
    /// floors) are EXCLUDED from the total rather than awarded — a score never contains invented
    /// evidence. Candidate generation proposes wall-adjacent positions in reachable public rooms
    /// (Stage 28 will present these); it ranks, it never places.
    /// </summary>
    internal static class PlacementEngine
    {
        internal static List<ScoredPlacement> Score(FloorModel m, List<KbRule> kb, string element,
            double w, double d, IList<Point3d> candidates, IList<Point3d>? otherFloorStairs = null)
        {
            CirculationReport circ = Circulation.Analyze(m, kb);
            List<Point3d> doors = m.Openings
                .Where(o => string.Equals(o.Family, "door", StringComparison.OrdinalIgnoreCase))
                .Select(o => o.Center).ToList();
            Point3d core = doors.Count > 0
                ? new Point3d(doors.Average(p => p.X), doors.Average(p => p.Y), 0)
                : Point3d.Origin;
            double normDist = PlanHalfDiagonal(m);
            List<(List<double> xs, List<double> ys)> grid = ColumnGrid(m);

            var list = new List<ScoredPlacement>();
            foreach (Point3d at in candidates)
                list.Add(ScoreOne(m, kb, element, w, d, at, circ, doors.Count > 0 ? core : (Point3d?)null,
                    normDist, grid, otherFloorStairs));
            return list.OrderByDescending(s => s.Percent).ToList();
        }

        private static ScoredPlacement ScoreOne(FloorModel m, List<KbRule> kb, string element,
            double w, double d, Point3d at, CirculationReport circ, Point3d? core, double normDist,
            List<(List<double> xs, List<double> ys)> grid, IList<Point3d>? otherStairs)
        {
            var s = new ScoredPlacement { At = at, W = w, D = d };
            RoomInfo? room = m.Rooms.FirstOrDefault(r => RoomGeometry.Contains(r.Boundary, at));
            if (room == null)
            {
                s.Feasible = false;
                s.Breakdown.Add(new ScoreItem
                {
                    Aspect = "location", Pts = 0, Max = 30,
                    Note = "not inside any traced room — cannot judge; pick a point inside a room",
                });
                s.MaxTotal = 30;
                return s;
            }
            s.Room = room.Name;
            string type = Circulation.EffectiveType(room.Type, room.Name);
            RoomFinding? rf = circ.Rooms.FirstOrDefault(f => f.Room == room.Name);

            // location: public + reachable (STAIR-05 for stairs; CIRC-01 generally)
            var loc = new ScoreItem { Aspect = "location", Max = 30 };
            bool isPrivate = Circulation.IsPrivateType(type);
            if (isPrivate)
                loc.Note = $"inside private '{room.Name}' ({type}) — a {element} belongs on circulation, " +
                           "not in a private room [STAIR-05]";
            else if (rf != null && !rf.Reachable)
                loc.Note = $"'{room.Name}' is itself unreachable from the entrance [CIRC-01]";
            else
            {
                loc.Pts = 30;
                loc.Note = $"in '{room.Name}' ({type}), reachable from the entrance" +
                           (rf != null ? $", narrowest approach {rf.NarrowestMm:0} mm" : "") + " [STAIR-05]";
            }
            s.Breakdown.Add(loc);

            // centrality: near the circulation core (the doors' centre of mass)
            if (core != null)
            {
                double dist = at.DistanceTo(core.Value);
                var cen = new ScoreItem
                {
                    Aspect = "centrality", Max = 20,
                    Pts = 20 * Math.Max(0, 1 - dist / Math.Max(1, normDist)),
                    Note = $"{dist:0} mm from the circulation core (door centre of mass)",
                };
                s.Breakdown.Add(cen);
            }

            // fit + wall clearance: the footprint (either orientation) inside the room
            var fit = new ScoreItem { Aspect = "fit", Max = 20 };
            (bool fits, double margin, double fw, double fd) = BestFit(room.Boundary, at, w, d);
            s.W = fw; s.D = fd;
            s.Feasible = fits;
            if (!fits)
                fit.Note = $"the {w:0}x{d:0} footprint does not fit inside '{room.Name}' at this point (either orientation)";
            else
            {
                fit.Pts = 10 + 10 * Math.Min(1.0, margin / 300.0);
                fit.Note = $"fits as {fw:0}x{fd:0}, {margin:0} mm clear of the room's walls";
            }
            s.Breakdown.Add(fit);

            // openings: do not block a door or window (STAIR-07)
            var open = new ScoreItem { Aspect = "openings", Max = 15, Pts = 15, Note = "blocks no door or window [STAIR-07]" };
            if (fits)
            {
                Point3d[] rect = PlacementGeometry.RectCorners(at, fw, fd, 0);
                foreach (OpeningInfo o in m.Openings)
                {
                    double gap = PlacementGeometry.RectToPoint(rect, o.Center);
                    if (gap < o.Width)
                    {
                        open.Pts = 0;
                        open.Note = $"BLOCKS the {o.Width:0} mm {o.Family} @({o.Center.X:0},{o.Center.Y:0}) " +
                                    $"({gap:0} mm away) [STAIR-07]";
                        break;
                    }
                    if (gap < o.Width + 300 && open.Pts > 7)
                    {
                        open.Pts = 7;
                        open.Note = $"tight to the {o.Width:0} mm {o.Family} @({o.Center.X:0},{o.Center.Y:0}) " +
                                    $"({gap:0} mm) [STAIR-07]";
                    }
                }
            }
            s.Breakdown.Add(open);

            // grid alignment: only when the plan HAS a column grid (else excluded, not awarded)
            if (grid.Count > 0)
            {
                (List<double> xs, List<double> ys) = grid[0];
                double gx = xs.Count > 0 ? xs.Min(x => Math.Abs(x - at.X)) : double.MaxValue;
                double gy = ys.Count > 0 ? ys.Min(y => Math.Abs(y - at.Y)) : double.MaxValue;
                double g = Math.Min(gx, gy);
                s.Breakdown.Add(new ScoreItem
                {
                    Aspect = "grid", Max = 10,
                    Pts = g <= 200 ? 10 : 10 * Math.Max(0, 1 - (g - 200) / 1300.0),
                    Note = $"{g:0} mm off the nearest column grid line [STRUCT-01]",
                });
            }

            // vertical stacking: only when other floors have stairs to stack against
            if (otherStairs != null && otherStairs.Count > 0)
            {
                double dist = otherStairs.Min(p => p.DistanceTo(at));
                s.Breakdown.Add(new ScoreItem
                {
                    Aspect = "stacking", Max = 15,
                    Pts = dist <= 500 ? 15 : 15 * Math.Max(0, 1 - dist / 5000.0),
                    Note = dist <= 500
                        ? $"stacks over the other floor's stair ({dist:0} mm off) [STAIR-06]"
                        : $"{dist:0} mm away from the other floor's stair position [STAIR-06]",
                });
            }

            s.Total = s.Breakdown.Sum(x => x.Pts);
            s.MaxTotal = s.Breakdown.Sum(x => x.Max);
            return s;
        }

        /// <summary>Try both footprint orientations centred at the point; prefer the one that fits
        /// with the larger wall margin. Returns fits=false when neither does.</summary>
        private static (bool fits, double margin, double w, double d) BestFit(
            IList<Point3d> room, Point3d at, double w, double d)
        {
            (bool ok, double margin) a = FitMargin(room, at, w, d);
            (bool ok, double margin) b = Math.Abs(w - d) < 1 ? a : FitMargin(room, at, d, w);
            if (a.ok && (!b.ok || a.margin >= b.margin)) return (true, a.margin, w, d);
            if (b.ok) return (true, b.margin, d, w);
            return (false, 0, w, d);
        }

        private static (bool ok, double margin) FitMargin(IList<Point3d> room, Point3d at, double w, double d)
        {
            Point3d[] rect = PlacementGeometry.RectCorners(at, w, d, 0);
            double margin = double.MaxValue;
            foreach (Point3d c in rect.Concat(PlacementGeometry.EdgeMids(rect)))
            {
                if (!RoomGeometry.Contains(room, c))
                    return (false, 0);
                margin = Math.Min(margin, RoomGeometry.DistanceToEdges(room, c));
            }
            return (true, margin);
        }

        /// <summary>Candidate generation: wall-adjacent positions (elements like stairs live
        /// against walls) at each boundary-edge midpoint of every PUBLIC room, plus the room
        /// centre — scored and ranked, infeasible ones dropped. Nothing is placed.</summary>
        internal static List<ScoredPlacement> Candidates(FloorModel m, List<KbRule> kb, string element,
            double w, double d, IList<Point3d>? otherFloorStairs = null, int top = 5)
        {
            var pts = new List<Point3d>();
            foreach (RoomInfo room in m.Rooms)
            {
                if (Circulation.IsPrivateType(Circulation.EffectiveType(room.Type, room.Name)))
                    continue;   // private rooms are never proposed
                for (int i = 0; i < room.Boundary.Count; i++)
                {
                    Point3d a = room.Boundary[i], b = room.Boundary[(i + 1) % room.Boundary.Count];
                    if (a.DistanceTo(b) < Math.Max(w, d) + 600)
                        continue;   // the element (plus passing space) cannot run along this edge
                    Point3d mid = a + (b - a) * 0.5;
                    Vector3d dir = (b - a).GetNormal();
                    var nrm = new Vector3d(-dir.Y, dir.X, 0);
                    double inset = Math.Min(w, d) / 2.0 + 150;
                    Point3d c1 = mid + nrm * inset;
                    pts.Add(RoomGeometry.Contains(room.Boundary, c1) ? c1 : mid - nrm * inset);
                }
                pts.Add(room.Centroid);
            }
            return Score(m, kb, element, w, d, pts, otherFloorStairs)
                .Where(s => s.Feasible)
                .Take(top)
                .ToList();
        }

        private static double PlanHalfDiagonal(FloorModel m)
        {
            var all = m.Rooms.SelectMany(r => r.Boundary)
                .Concat(m.Walls.SelectMany(w => w.Centerline)).ToList();
            if (all.Count == 0)
                return 1;
            double dx = all.Max(p => p.X) - all.Min(p => p.X);
            double dy = all.Max(p => p.Y) - all.Min(p => p.Y);
            return Math.Max(1, Math.Sqrt(dx * dx + dy * dy) / 2);
        }

        /// <summary>Column grid lines: distinct clustered Xs and Ys of the column centres —
        /// meaningful only with 2+ columns.</summary>
        private static List<(List<double> xs, List<double> ys)> ColumnGrid(FloorModel m)
        {
            if (m.Columns.Count < 2)
                return new List<(List<double>, List<double>)>();
            return new List<(List<double>, List<double>)>
            {
                (Cluster(m.Columns.Select(c => c.Center.X)), Cluster(m.Columns.Select(c => c.Center.Y))),
            };
        }

        private static List<double> Cluster(IEnumerable<double> vals)
        {
            var lines = new List<double>();
            foreach (double v in vals.OrderBy(x => x))
            {
                if (lines.Count > 0 && Math.Abs(lines[lines.Count - 1] - v) < 100)
                    continue;
                lines.Add(v);
            }
            return lines;
        }
    }

    /// <summary>Small pure geometry shared by the Stage-27 checks (rect corners, parallel-segment
    /// gaps, rect distances). Kept out of RoomGeometry: these are analysis helpers, not the room
    /// model's vocabulary.</summary>
    internal static class PlacementGeometry
    {
        internal static Vector3d WallDirAt(WallInfo w, Point3d at)
        {
            double best = double.MaxValue;
            Vector3d dir = Vector3d.XAxis;
            for (int i = 0; i + 1 < w.Centerline.Count; i++)
            {
                Point3d a = w.Centerline[i], b = w.Centerline[i + 1];
                if (a.DistanceTo(b) < 1e-6)
                    continue;
                double d = SegDist(a, b, at);
                if (d < best) { best = d; dir = (b - a).GetNormal(); }
            }
            return dir;
        }

        internal static Point3d[] RectCorners(Point3d c, double w, double d, double rot)
        {
            var ux = new Vector3d(Math.Cos(rot), Math.Sin(rot), 0);
            var uy = new Vector3d(-Math.Sin(rot), Math.Cos(rot), 0);
            Vector3d hw = ux * (w / 2), hd = uy * (d / 2);
            return new[] { c - hw - hd, c + hw - hd, c + hw + hd, c - hw + hd };
        }

        internal static IEnumerable<Point3d> EdgeMids(Point3d[] rect)
        {
            for (int i = 0; i < rect.Length; i++)
                yield return rect[i] + (rect[(i + 1) % rect.Length] - rect[i]) * 0.5;
        }

        /// <summary>Minimum distance from a rectangle's edges to a point (0 when inside).</summary>
        internal static double RectToPoint(Point3d[] rect, Point3d p)
        {
            if (RoomGeometry.Contains(rect, p))
                return 0;
            double best = double.MaxValue;
            for (int i = 0; i < rect.Length; i++)
                best = Math.Min(best, SegDist(rect[i], rect[(i + 1) % rect.Length], p));
            return best;
        }

        /// <summary>Minimum edge-to-edge distance between two rectangles (0 when overlapping).</summary>
        internal static double RectGap(Point3d[] a, Point3d[] b)
        {
            if (a.Any(p => RoomGeometry.Contains(b, p)) || b.Any(p => RoomGeometry.Contains(a, p)))
                return 0;
            double best = double.MaxValue;
            for (int i = 0; i < a.Length; i++)
                for (int j = 0; j < b.Length; j++)
                    best = Math.Min(best, SegSegDist(
                        a[i], a[(i + 1) % a.Length], b[j], b[(j + 1) % b.Length]));
            return best;
        }

        /// <summary>True when two segments run parallel within <paramref name="gapMax"/> of each
        /// other with at least <paramref name="overlapMin"/> of longitudinal overlap.</summary>
        internal static bool ParallelClose(Point3d a1, Point3d a2, Point3d b1, Point3d b2,
            double gapMax, double overlapMin)
        {
            double gap = ParallelGap(a1, a2, b1, b2, overlapMin);
            return gap >= 0 && gap <= gapMax;
        }

        /// <summary>The lateral gap between two parallel overlapping segments; -1 when they are
        /// not parallel or the overlap is under <paramref name="overlapMin"/>.</summary>
        internal static double ParallelGap(Point3d a1, Point3d a2, Point3d b1, Point3d b2, double overlapMin)
        {
            Vector3d da = a2 - a1, db = b2 - b1;
            if (da.Length < 1e-6 || db.Length < 1e-6)
                return -1;
            Vector3d ua = da.GetNormal(), ub = db.GetNormal();
            if (Math.Abs(ua.X * ub.Y - ua.Y * ub.X) > 0.05)
                return -1;   // not parallel
            // Longitudinal overlap along ua.
            double s1 = 0, s2 = da.Length;
            double t1 = (b1 - a1).DotProduct(ua), t2 = (b2 - a1).DotProduct(ua);
            double lo = Math.Max(Math.Min(s1, s2), Math.Min(t1, t2));
            double hi = Math.Min(Math.Max(s1, s2), Math.Max(t1, t2));
            if (hi - lo < overlapMin)
                return -1;
            var n = new Vector3d(-ua.Y, ua.X, 0);
            return Math.Abs((b1 - a1).DotProduct(n));
        }

        internal static double SegDist(Point3d a, Point3d b, Point3d q)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len2 = dx * dx + dy * dy;
            double t = len2 < 1e-9 ? 0 : ((q.X - a.X) * dx + (q.Y - a.Y) * dy) / len2;
            t = Math.Max(0, Math.Min(1, t));
            return Math.Sqrt(Math.Pow(q.X - (a.X + t * dx), 2) + Math.Pow(q.Y - (a.Y + t * dy), 2));
        }

        /// <summary>Minimum distance between two segments — 0 when they properly cross. The
        /// crossing test matters: endpoint distances alone report a large "distance" for two
        /// segments that intersect mid-span (a stair body edge crossing a wall band, two rects
        /// overlapping in a plus shape), which is exactly the collision the callers exist to
        /// catch.</summary>
        internal static double SegSegDist(Point3d a1, Point3d a2, Point3d b1, Point3d b2)
        {
            if (SegsCross(a1, a2, b1, b2))
                return 0.0;
            return Math.Min(Math.Min(SegDist(a1, a2, b1), SegDist(a1, a2, b2)),
                            Math.Min(SegDist(b1, b2, a1), SegDist(b1, b2, a2)));
        }

        /// <summary>Proper (strict) segment intersection via orientation signs. Touching or
        /// collinear contact is left to the endpoint distances — those cases already yield ~0.</summary>
        private static bool SegsCross(Point3d a1, Point3d a2, Point3d b1, Point3d b2)
        {
            double d1 = Cross2(b1, b2, a1), d2 = Cross2(b1, b2, a2);
            double d3 = Cross2(a1, a2, b1), d4 = Cross2(a1, a2, b2);
            return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0))
                && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
        }

        private static double Cross2(Point3d o, Point3d a, Point3d b)
            => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
    }

    /// <summary>
    /// Stage 27 shared sample plans (one table for CCPLACETEST and the eval): the Stage-26 2BHK
    /// extended with windows (for scoring), plus plans that violate exactly one thing each — a
    /// toilet opening into the kitchen, a door that cannot swing, sliver walls, clashing sofas,
    /// a site boundary hugging the building.
    /// </summary>
    internal static class PlacementSample
    {
        /// <summary>The 2BHK with a window in bedroom 2's exterior wall @(7700,6000) and one in
        /// the living room's west wall — the "don't block the window" scoring material.</summary>
        internal static FloorModel WithWindows()
        {
            FloorModel m = CirculationSample.TwoBhk();
            Window(m, FindWall(m, 0, 6000, 9000, 6000), 7700, 6000, 1200);   // bedroom 2, north
            Window(m, FindWall(m, 0, 0, 0, 6000), 0, 3000, 1200);            // living, west
            return m;
        }

        /// <summary>Residential plan where the toilet opens DIRECTLY into the kitchen (ADJ-02)
        /// and the kitchen sits two rooms away from the dining (ADJ-01 'near' violated).</summary>
        internal static FloorModel BadKitchen()
        {
            var m = new FloorModel();
            Guid s = CirculationSample.Wall(m, 0, 0, 9000, 0, "EXT-WALLS");
            CirculationSample.Wall(m, 9000, 0, 9000, 6000, "EXT-WALLS");
            CirculationSample.Wall(m, 9000, 6000, 0, 6000, "EXT-WALLS");
            CirculationSample.Wall(m, 0, 6000, 0, 0, "EXT-WALLS");
            Guid v1 = CirculationSample.Wall(m, 3000, 0, 3000, 6000, "INT-WALLS");
            Guid v2 = CirculationSample.Wall(m, 6000, 0, 6000, 6000, "INT-WALLS");
            Guid h1 = CirculationSample.Wall(m, 0, 4000, 3000, 4000, "INT-WALLS");

            CirculationSample.Room(m, "Kitchen", "kitchen", 100, 100, 2900, 3900);
            CirculationSample.Room(m, "Toilet", "toilet", 100, 4100, 2900, 5900);
            CirculationSample.Room(m, "Living", "living", 3100, 100, 5900, 5900);
            CirculationSample.Room(m, "Dining", "dining", 6100, 100, 8900, 5900);

            CirculationSample.Door(m, s, 4500, 0, 1000);     // entrance -> Living
            CirculationSample.Door(m, v1, 3000, 2000, 900);  // Kitchen <-> Living
            CirculationSample.Door(m, v2, 6000, 2000, 900);  // Living <-> Dining
            CirculationSample.Door(m, h1, 1500, 4000, 750);  // Toilet -> Kitchen (the defect)
            return m;
        }

        /// <summary>A 900 mm door into an 800 mm-deep store: the leaf hits the facing wall on
        /// every hinge — the CLR-02 material.</summary>
        internal static FloorModel SwingBlocked()
        {
            var m = new FloorModel();
            Guid s = CirculationSample.Wall(m, 0, 0, 3000, 0, "EXT-WALLS");
            CirculationSample.Wall(m, 3000, 0, 3000, 1000, "EXT-WALLS");
            CirculationSample.Wall(m, 3000, 1000, 0, 1000, "EXT-WALLS");
            CirculationSample.Wall(m, 0, 1000, 0, 0, "EXT-WALLS");
            CirculationSample.Room(m, "Store", "store", 100, 100, 2900, 900);
            CirculationSample.Door(m, s, 1500, 0, 900);
            return m;
        }

        /// <summary>Two parallel walls leaving a 300 mm sliver (CLR-04).</summary>
        internal static FloorModel SliverWalls()
        {
            var m = new FloorModel();
            CirculationSample.Wall(m, 0, 0, 4000, 0, "INT-WALLS");
            CirculationSample.Wall(m, 0, 500, 4000, 500, "INT-WALLS");
            return m;
        }

        /// <summary>The 2BHK with two sofas 400 mm apart in the living room (CLR-03).</summary>
        internal static FloorModel FurnitureClash()
        {
            FloorModel m = CirculationSample.TwoBhk();
            m.Components.Add(Sofa(2000, 2000));
            m.Components.Add(Sofa(2000, 3300));   // 900-deep sofas -> 400 mm gap
            return m;
        }

        /// <summary>The 2BHK with a site boundary only 1000 mm off the west wall — a 900 mm
        /// setback after the wall face (CLR-01).</summary>
        internal static FloorModel WithSite()
        {
            FloorModel m = CirculationSample.TwoBhk();
            m.SiteBoundary = new List<Point3d>
            {
                new Point3d(-1000, -2000, 0), new Point3d(11000, -2000, 0),
                new Point3d(11000, 8000, 0), new Point3d(-1000, 8000, 0),
            };
            return m;
        }

        private static ComponentInfo Sofa(double x, double y) => new ComponentInfo
        {
            Id = Guid.NewGuid(), Family = "sofa", TypeKey = "proc",
            Position = new Point3d(x, y, 0), W = 2000, D = 900, Rotation = 0,
        };

        private static Guid FindWall(FloorModel m, double x1, double y1, double x2, double y2)
        {
            var a = new Point3d(x1, y1, 0);
            var b = new Point3d(x2, y2, 0);
            WallInfo? w = m.Walls.FirstOrDefault(x => x.Centerline.Count >= 2
                && ((x.Centerline[0].DistanceTo(a) < 1 && x.Centerline[x.Centerline.Count - 1].DistanceTo(b) < 1)
                 || (x.Centerline[0].DistanceTo(b) < 1 && x.Centerline[x.Centerline.Count - 1].DistanceTo(a) < 1)));
            if (w == null)
                throw new InvalidOperationException($"sample wall ({x1},{y1})-({x2},{y2}) not found");
            return w.Id;
        }

        private static void Window(FloorModel m, Guid wallId, double x, double y, double width)
            => m.Openings.Add(new OpeningInfo
            {
                Id = Guid.NewGuid(), Family = "window", TypeKey = "fixed",
                Width = width, WallId = wallId, Center = new Point3d(x, y, 0),
            });
    }

    /// <summary>
    /// The db shim for the Stage-27 engines: floor resolution + KB loading + transient highlight,
    /// shared by CCDESIGNCHECK and the check_adjacency / check_clearances / score_placement tools.
    /// </summary>
    internal static class DesignRunner
    {
        internal static string RunAdjacency(string floorSpec, string building)
        {
            if (string.IsNullOrWhiteSpace(building))
                building = "residential";
            List<KbAdjacency> matrix;
            try { matrix = RulesKb.LoadAdjacencyFrom(RulesKb.KbPath(), out _); }
            catch { matrix = new List<KbAdjacency>(); }
            return ForFloors(floorSpec, (m, kb) => AdjacencyCheck.Run(m, building, matrix).Summary(), null);
        }

        internal static string RunClearances(string floorSpec)
        {
            var fails = new List<Point3d>();
            string outp = ForFloors(floorSpec, (m, kb) =>
            {
                ClearanceReport rep = ClearanceCheck.Run(m, kb);
                fails.AddRange(rep.FailPoints);
                return rep.Summary();
            }, fails);
            return outp;
        }

        internal static string RunPlacement(string floorSpec, string element, double w, double d,
            List<Point3d>? candidates)
        {
            List<KbRule> kb;
            try { kb = RulesKb.LoadFrom(RulesKb.KbPath(), out _); }
            catch { kb = new List<KbRule>(); }

            var sb = new StringBuilder();
            var highlight = new List<Point3d>();
            Txn.Run((tr, db) =>
            {
                FloorTarget? target;
                List<FloorTarget> all = FloorReader.All(tr, db);
                if (!string.IsNullOrWhiteSpace(floorSpec) && all.Count == 0)
                    target = new FloorTarget();   // non-project drawing: the host IS the plan
                else if (!string.IsNullOrWhiteSpace(floorSpec))
                {
                    target = FloorReader.Resolve(tr, db, floorSpec, out string err);
                    if (target == null) { sb.Append("error: ").Append(err); return; }
                }
                else
                    target = all.Count > 0 ? all[0] : new FloorTarget();

                FloorModel m = FloorReader.Read(tr, db, target);
                // Vertical stacking evidence: the stair positions of the OTHER floors.
                var otherStairs = new List<Point3d>();
                foreach (FloorTarget t in all.Where(t => t.Level != target.Level))
                    try { otherStairs.AddRange(FloorReader.Read(tr, db, t).Stairs.Select(x => x.Centroid)); }
                    catch { }

                List<ScoredPlacement> scored = candidates != null && candidates.Count > 0
                    ? PlacementEngine.Score(m, kb, element, w, d, candidates,
                        otherStairs.Count > 0 ? otherStairs : null)
                    : PlacementEngine.Candidates(m, kb, element, w, d,
                        otherStairs.Count > 0 ? otherStairs : null);

                sb.AppendLine($"PLACEMENT SCORING — {element} {w:0}x{d:0} mm on floor {m.FileName} " +
                              "(deterministic; per-aspect breakdown, higher = better; ANALYSIS ONLY — nothing placed):");
                if (scored.Count == 0)
                    sb.AppendLine(candidates != null && candidates.Count > 0
                        ? "  no candidate could be scored"
                        : "  no feasible candidate found — no public room fits the footprint; " +
                          "pass explicit points to score a specific spot");
                foreach (ScoredPlacement s in scored)
                {
                    sb.Append("  ").Append(s.Summary());
                    highlight.Add(s.At + target.Shift);
                }
            });

            if (highlight.Count > 0)
            {
                try { DryRunHighlight.Show(highlight); }
                catch { /* headless */ }
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>Run a per-floor engine over the spec'd floor (or every floor), highlighting
        /// any failure points the callback collected.</summary>
        private static string ForFloors(string floorSpec, Func<FloorModel, List<KbRule>, string> run,
            List<Point3d>? failPoints)
        {
            List<KbRule> kb;
            try { kb = RulesKb.LoadFrom(RulesKb.KbPath(), out _); }
            catch { kb = new List<KbRule>(); }

            var sb = new StringBuilder();
            var highlight = new List<Point3d>();
            Txn.Run((tr, db) =>
            {
                var targets = new List<FloorTarget>();
                if (!string.IsNullOrWhiteSpace(floorSpec) && FloorReader.All(tr, db).Count == 0)
                {
                    // A floor spec in a NON-project drawing can only mean the plan on screen —
                    // fall through to the host instead of erroring to CCLEVEL.
                    targets.Add(new FloorTarget());
                }
                else if (!string.IsNullOrWhiteSpace(floorSpec))
                {
                    FloorTarget? t = FloorReader.Resolve(tr, db, floorSpec, out string err);
                    if (t == null) { sb.Append("error: ").Append(err); return; }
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
                    int before = failPoints?.Count ?? 0;
                    FloorModel m = FloorReader.Read(tr, db, t);
                    sb.AppendLine($"— floor {m.FileName} —");
                    sb.AppendLine(run(m, kb));
                    if (failPoints != null)
                        for (int i = before; i < failPoints.Count; i++)
                            highlight.Add(failPoints[i] + t.Shift);
                }
            });

            if (highlight.Count > 0)
            {
                try { DryRunHighlight.Show(highlight); }
                catch { /* headless */ }
            }
            return sb.ToString().TrimEnd();
        }
    }

    /// <summary>CCDESIGNCHECK — adjacency (residential matrix) + clearance report for the plan;
    /// CCPLACETEST — the Stage-27 engines over the built-in sample plans (pure, any drawing).</summary>
    public class PlacementCommands
    {
        [CommandMethod("CCDESIGNCHECK")]
        public void CcDesignCheck()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            ed.WriteMessage("\n" + DesignRunner.RunAdjacency("", "residential"));
            ed.WriteMessage("\n" + DesignRunner.RunClearances("") + "\n");
        }

        [CommandMethod("CCPLACETEST")]
        public void CcPlaceTest()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            List<KbRule> kb = RulesKb.Parse(RulesKb.DefaultJson());
            List<KbAdjacency> matrix = RulesKb.ParseAdjacency(RulesKb.DefaultJson());

            ed.WriteMessage("\n==== placement scoring: stair 1000x2000, central hall vs bedroom window ====\n");
            FloorModel ww = PlacementSample.WithWindows();
            foreach (ScoredPlacement s in PlacementEngine.Score(ww, kb, "stair", 1000, 2000,
                         new List<Point3d> { new Point3d(2000, 3000, 0), new Point3d(7700, 5300, 0) }))
                ed.WriteMessage(s.Summary());

            ed.WriteMessage("\n==== stair candidates (auto-generated, ranked) ====\n");
            foreach (ScoredPlacement s in PlacementEngine.Candidates(ww, kb, "stair", 1000, 2000))
                ed.WriteMessage(s.Summary());

            ed.WriteMessage("\n==== adjacency: toilet into kitchen / kitchen far from dining ====\n");
            ed.WriteMessage(AdjacencyCheck.Run(PlacementSample.BadKitchen(), "residential", matrix).Summary());

            ed.WriteMessage("\n==== clearances ====\n");
            ed.WriteMessage("- blocked swing:\n" + ClearanceCheck.Run(PlacementSample.SwingBlocked(), kb).Summary());
            ed.WriteMessage("- sliver walls:\n" + ClearanceCheck.Run(PlacementSample.SliverWalls(), kb).Summary());
            ed.WriteMessage("- furniture clash:\n" + ClearanceCheck.Run(PlacementSample.FurnitureClash(), kb).Summary());
            ed.WriteMessage("- tight site:\n" + ClearanceCheck.Run(PlacementSample.WithSite(), kb).Summary());
        }
    }
}
