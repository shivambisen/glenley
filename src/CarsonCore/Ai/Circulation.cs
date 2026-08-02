#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(CarsonCore.CirculationCommands))]

namespace CarsonCore
{
    // ---- the connectivity graph (plain data — pure, headless-testable) ----

    internal enum CircNodeKind { Outside, Room, Stair, Untraced }

    /// <summary>A graph node: the outside world (the entrance side of exterior doors), one per
    /// room, the stair, and at most one honest "(untraced space)" node for door sides no traced
    /// room covers — merged into ONE node deliberately (we cannot tell untraced pockets apart
    /// without a space decomposition), so its findings say "unknown", never "connected".</summary>
    internal sealed class CircNode
    {
        public CircNodeKind Kind;
        public string Name = "";
        public string Type = "";        // effective room-type key ("" for non-rooms)
        public bool Private;            // bedroom/toilet family — room-through-room targets
        public bool Corridor;           // circulation space — width + dead-end checks apply
        public double WidthMm;          // corridor: min boundary dimension; stair: flight width
        public Point3d At;              // centroid (file coords) — highlight target
    }

    /// <summary>An edge = one door (or the stair standing in a room): the clear width is the
    /// bottleneck value routing minimizes over.</summary>
    internal sealed class CircEdge
    {
        public int A, B;
        public double WidthMm;
        public Point3d At;              // door centre (file coords)
        public bool Entrance;           // an exterior door — connects to the Outside node
    }

    internal sealed class CircGraph
    {
        public List<CircNode> Nodes = new List<CircNode>();
        public List<CircEdge> Edges = new List<CircEdge>();
        public const int OutsideIndex = 0;
        public int StairIndex = -1;     // -1 = no stair on this floor
        public int UntracedIndex = -1;

        public IEnumerable<CircEdge> EdgesAt(int node) => Edges.Where(e => e.A == node || e.B == node);
        public int Degree(int node) => Edges.Count(e => e.A == node || e.B == node);
    }

    /// <summary>Per-room circulation finding — the structured row the brain reasons over.</summary>
    internal sealed class RoomFinding
    {
        public string Room = "";
        public string Type = "";
        public bool Reachable;
        public double NarrowestMm;               // bottleneck width of the WIDEST route (0 = unreachable)
        public List<string> Route = new List<string>();
        public bool ThroughPrivate;              // every route passes through a private room
        public bool EnSuite;                     // …but it is a toilet off its own bedroom (allowed)
        public Point3d Centroid;                 // file coords — highlight target
    }

    internal sealed class CirculationReport
    {
        public string Floor = "";
        public string Entrance = "";             // "" = no exterior door found
        public List<RoomFinding> Rooms = new List<RoomFinding>();
        public bool StairPresent;
        public bool StairReachable;
        public double StairNarrowestMm;
        public string StairNote = "";
        public List<string> Violations = new List<string>();
        public List<Point3d> FailPoints = new List<Point3d>();   // centroids/doors to highlight (file coords)

        /// <summary>The text form for the LLM / command line — every number is measured, every
        /// violation carries its KB rule id, so the brain can cite instead of estimate.</summary>
        public string Summary()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"CIRCULATION ANALYSIS — floor {Floor} (deterministic graph: entrance/rooms/stair as " +
                          "nodes, doors as edges; widths in mm):");
            sb.AppendLine(Entrance.Length > 0 ? "entrance: " + Entrance
                : "entrance: NONE — no door found on an exterior wall; reachability is judged from outside and " +
                  "everything is unreachable until an entrance exists");
            if (StairPresent)
                sb.AppendLine($"stair: present, {(StairReachable ? $"reachable (narrowest {StairNarrowestMm:0} mm)" : "NOT reachable from the entrance")}" +
                              (StairNote.Length > 0 ? " — " + StairNote : ""));
            else
                sb.AppendLine("stair: none on this floor" + (StairNote.Length > 0 ? " — " + StairNote : ""));
            sb.AppendLine("rooms:");
            foreach (RoomFinding f in Rooms)
            {
                string route = f.Route.Count > 0 ? " via " + string.Join(" -> ", f.Route) : "";
                sb.AppendLine(f.Reachable
                    ? $"  {f.Room} ({f.Type}): reachable, narrowest {f.NarrowestMm:0} mm{route}" +
                      (f.EnSuite ? " (en-suite: through its own bedroom — allowed)"
                       : f.ThroughPrivate ? " (ONLY through a private room)" : "")
                    : $"  {f.Room} ({f.Type}): UNREACHABLE from the entrance");
            }
            sb.AppendLine(Violations.Count == 0
                ? "violations: none"
                : "violations:\n" + string.Join("\n", Violations.Select(v => "  " + v)));
            return sb.ToString();
        }
    }

    /// <summary>
    /// Stage 26 — the circulation / connectivity engine (architect-brain.md §3): a pure analysis
    /// over the Stage-16 <see cref="FloorModel"/> (Stage-9 room boundaries + Stage-4 doors resolved
    /// onto their Stage-3 wall masters). Doors become edges by probing a point just inside each
    /// face of the host wall and asking which room polygon contains it — the same inner-face
    /// convention Stage 9 stores, so no new geometry model is invented. Routing maximizes the
    /// BOTTLENECK width (the widest route's narrowest door/corridor), because "can a person/
    /// furniture pass" is a min-width question, not a shortest-path one. Every check cites the
    /// Stage-25 KB rule it applies, reading the thresholds from the SAME editable KB the persona
    /// quotes — tune the KB and the engine follows, no recompile.
    /// </summary>
    internal static class Circulation
    {
        private const double ProbeBeyondFace = 150.0;   // past the wall face, safely inside the room
        private const double StairSnapMm = 500.0;       // stair centroid within this of a room counts as "in it"

        private static readonly HashSet<string> PrivateTypes = new HashSet<string>
            { "bedroom", "master-bed", "toilet", "shower-toilet" };
        private static readonly HashSet<string> ToiletTypes = new HashSet<string>
            { "toilet", "shower-toilet" };
        private static readonly HashSet<string> CorridorTypes = new HashSet<string>
            { "corridor", "lobby", "foyer", "stair-core" };

        /// <summary>Whether a room type is private (bedroom/toilet family) — shared by the
        /// through-room check and the Stage-27 placement rules.</summary>
        internal static bool IsPrivateType(string type) => PrivateTypes.Contains(type);

        /// <summary>Room type used for classification: the stored type when known, else inferred
        /// from the label (ingested plans often carry only names like "Bed 1") — deterministic
        /// keyword mapping, never a guess beyond it.</summary>
        internal static string EffectiveType(string type, string name)
        {
            if (!string.IsNullOrWhiteSpace(type) && RoomTaxonomy.IsKnownRoomType(type))
                return type;
            string n = (name ?? "").ToLowerInvariant();
            if (n.Contains("master")) return "master-bed";
            if (n.Contains("bed")) return "bedroom";
            if (n.Contains("toilet") || n.Contains("bath") || n.Contains("wc")) return "toilet";
            if (n.Contains("kitchen")) return "kitchen";
            if (n.Contains("corridor") || n.Contains("passage") || n.Contains("lobby")
                || n.Contains("foyer") || n.Contains("hall")) return "corridor";
            if (n.Contains("living")) return "living";
            if (n.Contains("dining")) return "dining";
            return string.IsNullOrWhiteSpace(type) ? "other" : type;
        }

        // ---- graph construction ----

        internal static CircGraph Build(FloorModel m)
        {
            var g = new CircGraph();
            g.Nodes.Add(new CircNode { Kind = CircNodeKind.Outside, Name = "outside" });

            var roomIndex = new List<int>();
            foreach (RoomInfo r in m.Rooms)
            {
                string t = EffectiveType(r.Type, r.Name);
                g.Nodes.Add(new CircNode
                {
                    Kind = CircNodeKind.Room,
                    Name = r.Name,
                    Type = t,
                    Private = PrivateTypes.Contains(t),
                    Corridor = CorridorTypes.Contains(t),
                    WidthMm = MinDimension(r.Boundary),
                    At = r.Centroid,
                });
                roomIndex.Add(g.Nodes.Count - 1);
            }

            foreach (OpeningInfo o in m.Openings)
            {
                if (!string.Equals(o.Family, "door", StringComparison.OrdinalIgnoreCase))
                    continue;   // windows are light, not circulation
                WallInfo? host = m.Walls.FirstOrDefault(w => w.Id == o.WallId);
                if (host == null || host.Centerline.Count < 2)
                    continue;
                Vector3d n = WallNormalAt(host, o.Center);
                double off = host.Width / 2.0 + ProbeBeyondFace;
                Point3d pA = o.Center + n * off, pB = o.Center - n * off;
                int a = SideNode(g, m, roomIndex, pA, host);
                int b = SideNode(g, m, roomIndex, pB, host);
                // BOTH sides "Outside" happens only when an exterior door's INNER room is
                // untraced (stale/deleted record): the a == b drop below then erased the door
                // from the graph entirely and the report said "entrance: NONE — no door found
                // on an exterior wall" while the door plainly existed (the field session's
                // flapping entrance, healed each time the living room was re-traced). The wall
                // extents tell the sides apart: the inner probe joins the honest untraced node,
                // so the entrance edge survives and the rooms still read unreachable/unknown.
                if (a == CircGraph.OutsideIndex && b == CircGraph.OutsideIndex)
                {
                    if (InsideWallExtents(m, pA))
                        a = UntracedNode(g);
                    else if (InsideWallExtents(m, pB))
                        b = UntracedNode(g);
                }
                if (a == b)
                    continue;   // both probes landed in the same space — no traversal, no edge
                g.Edges.Add(new CircEdge
                {
                    A = a, B = b, WidthMm = o.Width, At = o.Center,
                    Entrance = a == CircGraph.OutsideIndex || b == CircGraph.OutsideIndex,
                });
            }

            // The stair is a node linked to the room it stands in — that room is where the
            // vertical circulation lands on this floor.
            if (m.Stairs.Count > 0)
            {
                StairInfo s = m.Stairs[0];
                g.Nodes.Add(new CircNode
                {
                    Kind = CircNodeKind.Stair, Name = "stair", WidthMm = s.Width, At = s.Centroid,
                });
                g.StairIndex = g.Nodes.Count - 1;
                int inRoom = -1;
                for (int i = 0; i < m.Rooms.Count; i++)
                    if (RoomGeometry.Contains(m.Rooms[i].Boundary, s.Centroid)
                        || RoomGeometry.DistanceToEdges(m.Rooms[i].Boundary, s.Centroid) < StairSnapMm)
                    { inRoom = roomIndex[i]; break; }
                if (inRoom >= 0)
                    g.Edges.Add(new CircEdge { A = g.StairIndex, B = inRoom, WidthMm = s.Width, At = s.Centroid });
                // no containing room → the stair node stays isolated; Analyze reports "unknown",
                // never a fabricated connection.
            }
            return g;
        }

        /// <summary>Which node a door-side probe belongs to: the containing room; else OUTSIDE
        /// when the host wall is exterior (this door is an entrance); else the shared untraced
        /// node (interior door into space no room covers).</summary>
        private static int SideNode(CircGraph g, FloorModel m, List<int> roomIndex, Point3d probe, WallInfo host)
        {
            for (int i = 0; i < m.Rooms.Count; i++)
                if (RoomGeometry.Contains(m.Rooms[i].Boundary, probe))
                    return roomIndex[i];
            if (host.Role.StartsWith("EXT", StringComparison.OrdinalIgnoreCase))
                return CircGraph.OutsideIndex;
            return UntracedNode(g);
        }

        /// <summary>The shared untraced node, created on first use.</summary>
        private static int UntracedNode(CircGraph g)
        {
            if (g.UntracedIndex < 0)
            {
                g.Nodes.Add(new CircNode { Kind = CircNodeKind.Untraced, Name = "(untraced space)" });
                g.UntracedIndex = g.Nodes.Count - 1;
            }
            return g.UntracedIndex;
        }

        /// <summary>Rough building-interior test: inside the bounding box of every wall
        /// centerline. Only arbitrates the both-sides-Outside case below — a perimeter door's
        /// outside probe sits half a wall + 150 mm beyond the outermost centerline (outside this
        /// box) while its inside probe sits the same distance within it.</summary>
        private static bool InsideWallExtents(FloorModel m, Point3d p)
        {
            double minX = double.MaxValue, minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;
            foreach (WallInfo w in m.Walls)
                foreach (Point3d q in w.Centerline)
                {
                    if (q.X < minX) minX = q.X;
                    if (q.X > maxX) maxX = q.X;
                    if (q.Y < minY) minY = q.Y;
                    if (q.Y > maxY) maxY = q.Y;
                }
            return minX <= maxX && p.X >= minX && p.X <= maxX && p.Y >= minY && p.Y <= maxY;
        }

        /// <summary>Unit normal of the wall segment nearest the door centre.</summary>
        private static Vector3d WallNormalAt(WallInfo w, Point3d at)
        {
            double best = double.MaxValue;
            Vector3d dir = Vector3d.XAxis;
            for (int i = 0; i + 1 < w.Centerline.Count; i++)
            {
                Point3d a = w.Centerline[i], b = w.Centerline[i + 1];
                double d = SegDist(a, b, at);
                if (d < best && a.DistanceTo(b) > 1e-6)
                {
                    best = d;
                    dir = (b - a).GetNormal();
                }
            }
            return new Vector3d(-dir.Y, dir.X, 0);
        }

        private static double SegDist(Point3d a, Point3d b, Point3d q)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len2 = dx * dx + dy * dy;
            double t = len2 < 1e-9 ? 0 : ((q.X - a.X) * dx + (q.Y - a.Y) * dy) / len2;
            t = Math.Max(0, Math.Min(1, t));
            double px = a.X + t * dx, py = a.Y + t * dy;
            return Math.Sqrt((q.X - px) * (q.X - px) + (q.Y - py) * (q.Y - py));
        }

        /// <summary>Min axis-aligned extent of a boundary — the corridor-width approximation
        /// (exact for the rectilinear corridors Glenley draws; a skewed corridor reads slightly
        /// wide, never narrow, so it can only under-flag).</summary>
        internal static double MinDimension(IList<Point3d> boundary)
        {
            if (boundary == null || boundary.Count < 3)
                return 0;
            double minX = boundary.Min(p => p.X), maxX = boundary.Max(p => p.X);
            double minY = boundary.Min(p => p.Y), maxY = boundary.Max(p => p.Y);
            return Math.Min(maxX - minX, maxY - minY);
        }

        // ---- analysis ----

        /// <summary>Run every §3 circulation check over the floor. Pure: model + KB in, report
        /// out. KB thresholds fall back to the shipped defaults when a rule id is missing, and a
        /// citation is only printed when the rule actually exists in the loaded KB.</summary>
        internal static CirculationReport Analyze(FloorModel m, List<KbRule> kb)
        {
            CircGraph g = Build(m);
            var rep = new CirculationReport { Floor = m.FileName };

            // KB thresholds (CIRC-02 corridors, CIRC-05 doors) — same data the persona cites.
            double corridorMin = KbVal(kb, "CIRC-02", "min_width_mm", 900);
            double entranceMin = KbVal(kb, "CIRC-05", "entrance_min_mm", 900);
            double doorMin = KbVal(kb, "CIRC-05", "internal_min_mm", 750);
            double toiletDoorMin = KbVal(kb, "CIRC-05", "toilet_min_mm", 700);

            CircEdge? mainDoor = g.Edges.Where(e => e.Entrance).OrderByDescending(e => e.WidthMm).FirstOrDefault();
            if (mainDoor != null)
                rep.Entrance = $"door {mainDoor.WidthMm:0} mm on an exterior wall @({mainDoor.At.X:0},{mainDoor.At.Y:0})" +
                               (g.Edges.Count(e => e.Entrance) > 1
                                   ? $" (+{g.Edges.Count(e => e.Entrance) - 1} more exterior door(s))" : "");
            else
                rep.Violations.Add(Cite(kb, "CIRC-01", "no entrance: no door on any exterior wall — every room is " +
                                                       "unreachable from outside"));

            (double[] width, int[] parent) = WidestPaths(g, exclude: null, target: -1);

            for (int i = 0; i < g.Nodes.Count; i++)
            {
                CircNode node = g.Nodes[i];
                if (node.Kind != CircNodeKind.Room)
                    continue;
                var f = new RoomFinding
                {
                    Room = node.Name,
                    Type = node.Type,
                    Reachable = width[i] > 0,
                    NarrowestMm = width[i] > 0 ? width[i] : 0,
                    Route = width[i] > 0 ? RouteNames(g, parent, i) : new List<string>(),
                    Centroid = node.At,
                };

                if (!f.Reachable)
                {
                    bool hasDoor = g.Degree(i) > 0;
                    rep.Violations.Add(Cite(kb, "CIRC-01",
                        $"'{node.Name}' is unreachable from the entrance" +
                        (hasDoor ? " — its doors connect to space with no path from outside"
                                 : " — no door on its boundary at all")));
                    rep.FailPoints.Add(node.At);
                }
                else
                {
                    // Room-through-room: unreachable once every OTHER private room is removed
                    // means each route crosses one. En-suite exception: a toilet whose only door
                    // opens off one bedroom is that bedroom's en-suite (CIRC-01's carve-out).
                    (double[] w2, _) = WidestPaths(g, exclude: n => n.Private, target: i);
                    f.ThroughPrivate = w2[i] <= 0;
                    if (f.ThroughPrivate)
                    {
                        List<CircEdge> mine = g.EdgesAt(i).ToList();
                        f.EnSuite = ToiletTypes.Contains(node.Type) && mine.Count == 1
                                    && g.Nodes[mine[0].A == i ? mine[0].B : mine[0].A].Private;
                        if (!f.EnSuite)
                        {
                            rep.Violations.Add(Cite(kb, "CIRC-01",
                                $"'{node.Name}' is reachable ONLY through a private room (route: " +
                                string.Join(" -> ", f.Route) + ")"));
                            rep.FailPoints.Add(node.At);
                        }
                    }
                }
                rep.Rooms.Add(f);

                if (node.Corridor)
                {
                    if (node.WidthMm > 0 && node.WidthMm < corridorMin)
                    {
                        rep.Violations.Add(Cite(kb, "CIRC-02",
                            $"corridor '{node.Name}' is {node.WidthMm:0} mm wide — under the {corridorMin:0} mm minimum"));
                        rep.FailPoints.Add(node.At);
                    }
                    if (g.Degree(i) <= 1)
                    {
                        rep.Violations.Add(Cite(kb, "CIRC-03",
                            $"corridor '{node.Name}' is a dead end ({g.Degree(i)} door(s))"));
                        rep.FailPoints.Add(node.At);
                    }
                }
            }

            // Door widths vs the KB minimums (CIRC-05): the entrance leaf, then every internal door.
            foreach (CircEdge e in g.Edges.Where(x => x.WidthMm > 0))
            {
                bool toToilet = ToiletTypes.Contains(g.Nodes[e.A].Type) || ToiletTypes.Contains(g.Nodes[e.B].Type);
                double min = e.Entrance ? entranceMin : toToilet ? toiletDoorMin : doorMin;
                if (e.WidthMm < min)
                {
                    rep.Violations.Add(Cite(kb, "CIRC-05",
                        $"{(e.Entrance ? "entrance" : toToilet ? "toilet" : "internal")} door " +
                        $"@({e.At.X:0},{e.At.Y:0}) is {e.WidthMm:0} mm — under the {min:0} mm minimum"));
                    rep.FailPoints.Add(e.At);
                }
            }

            if (g.StairIndex >= 0)
            {
                rep.StairPresent = true;
                rep.StairReachable = width[g.StairIndex] > 0;
                rep.StairNarrowestMm = Math.Max(0, width[g.StairIndex]);
                if (g.Degree(g.StairIndex) == 0)
                    rep.StairNote = "the stair stands in space no traced room covers — its reachability is " +
                                    "UNKNOWN (trace/create the room around it to analyze)";
                else if (!rep.StairReachable)
                {
                    rep.Violations.Add(Cite(kb, "CIRC-04",
                        "the stair is not reachable from the entrance on this floor"));
                    rep.FailPoints.Add(g.Nodes[g.StairIndex].At);
                }
            }
            return rep;
        }

        /// <summary>Maximum-bottleneck widths from OUTSIDE to every node (Dijkstra variant that
        /// maximizes the minimum width along the route). A corridor's own width constrains routes
        /// PASSING THROUGH it (applied on departure), never the corridor as a destination.
        /// <paramref name="exclude"/> drops nodes (the room-through-room filter) except the
        /// <paramref name="target"/> itself.</summary>
        private static (double[] width, int[] parent) WidestPaths(CircGraph g,
            Func<CircNode, bool>? exclude, int target)
        {
            int n = g.Nodes.Count;
            var width = new double[n];
            var parent = new int[n];
            var done = new bool[n];
            for (int i = 0; i < n; i++) { width[i] = -1; parent[i] = -1; }
            width[CircGraph.OutsideIndex] = double.MaxValue;

            for (int step = 0; step < n; step++)
            {
                int v = -1;
                for (int i = 0; i < n; i++)
                    if (!done[i] && width[i] > 0 && (v < 0 || width[i] > width[v]))
                        v = i;
                if (v < 0)
                    break;
                done[v] = true;
                double outCap = width[v];
                if (g.Nodes[v].Corridor && g.Nodes[v].WidthMm > 0)
                    outCap = Math.Min(outCap, g.Nodes[v].WidthMm);
                foreach (CircEdge e in g.EdgesAt(v))
                {
                    int u = e.A == v ? e.B : e.A;
                    if (done[u] || (exclude != null && u != target && exclude(g.Nodes[u])))
                        continue;
                    double cand = Math.Min(outCap, e.WidthMm);
                    if (cand > width[u])
                    {
                        width[u] = cand;
                        parent[u] = v;
                    }
                }
            }
            return (width, parent);
        }

        private static List<string> RouteNames(CircGraph g, int[] parent, int node)
        {
            var names = new List<string>();
            for (int v = node; v >= 0 && names.Count <= g.Nodes.Count; v = parent[v])
                names.Add(g.Nodes[v].Name);
            names.Reverse();
            return names;
        }

        private static double KbVal(List<KbRule> kb, string id, string key, double fallback)
        {
            KbRule? r = kb?.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            return r != null && r.Values.TryGetValue(key, out double v) ? v : fallback;
        }

        /// <summary>Prefix a finding with its KB citation — only when the rule actually exists in
        /// the loaded (possibly user-edited) KB; the geometric finding stands either way.</summary>
        private static string Cite(List<KbRule> kb, string id, string finding)
            => (kb != null && kb.Any(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase))
                   ? "[" + id + "] " : "") + finding;
    }

    /// <summary>
    /// The db shim: read floors through the Stage-16 reader, analyze each, aggregate the
    /// cross-floor stair view, highlight failures. Used by CCCIRC and the analyze_circulation
    /// tool — the pure engine above never touches the database.
    /// </summary>
    internal static class CirculationRunner
    {
        /// <summary>Analyze one floor (spec as FloorReader.Resolve takes) or, with an empty spec,
        /// every floor of the project — plus the vertical-link check: in a multi-storey project
        /// every floor must reach a stair (KB CIRC-04 / STAIR-06 territory; reported, and the
        /// failing rooms are ghost-highlighted transiently).</summary>
        internal static string Run(string floorSpec)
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
                    // analyze the host instead of bouncing to CCLEVEL (field: the first
                    // analyze_circulation of a fresh design errored; the retry without the
                    // spec worked, so the tool should have made that hop itself).
                    targets.Add(new FloorTarget());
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
                        targets.Add(new FloorTarget());   // non-project drawing: the host IS the plan
                }

                int floorsWithReachableStair = 0;
                foreach (FloorTarget t in targets)
                {
                    FloorModel m = FloorReader.Read(tr, db, t);
                    CirculationReport rep = Circulation.Analyze(m, kb);
                    if (rep.StairPresent && rep.StairReachable)
                        floorsWithReachableStair++;
                    sb.AppendLine(rep.Summary());
                    highlight.AddRange(rep.FailPoints.Select(p => p + t.Shift));
                }
                if (targets.Count > 1)
                    sb.AppendLine($"VERTICAL LINK: {floorsWithReachableStair}/{targets.Count} floor(s) have a " +
                                  "reachable stair — in a multi-storey building every floor needs one, stacked " +
                                  "vertically [STAIR-06].");
            });

            if (highlight.Count > 0)
            {
                try { DryRunHighlight.Show(highlight); }
                catch { /* headless: no graphics pipeline — the text report is the product */ }
            }
            return sb.ToString().TrimEnd();
        }
    }

    /// <summary>
    /// The shared sample plans (one coordinate table for CCCIRCTEST and the eval, so they can
    /// never drift): a 5-room 2BHK — entrance into the living room, a hall (corridor) feeding two
    /// bedrooms, an en-suite toilet off bedroom 1, the stair in the living room — plus mutations
    /// that break it in exactly the ways the checks must catch.
    /// </summary>
    internal static class CirculationSample
    {
        /// <summary>The healthy 2BHK: everything reachable; narrowest to bedroom 2 = its 900 door;
        /// toilet reached through bedroom 1 = en-suite (allowed, not a violation).</summary>
        internal static FloorModel TwoBhk() => Build(blockBedroom2: false, throughRoom: false);

        /// <summary>Bedroom 2's door removed — the deliberately blocked room.</summary>
        internal static FloorModel Blocked() => Build(blockBedroom2: true, throughRoom: false);

        /// <summary>Bedroom 1's corridor door removed and a toilet↔bedroom-2 door added: bedroom 1
        /// is now reachable only THROUGH bedroom 2 + the toilet (room-through-room).</summary>
        internal static FloorModel ThroughRoom() => Build(blockBedroom2: false, throughRoom: true);

        /// <summary>Linear plan A — corridor — B whose corridor is 800 mm wide (under CIRC-02).</summary>
        internal static FloorModel NarrowCorridor() => Linear(deadEnd: false);

        /// <summary>The same linear plan with room B's door removed: the corridor dead-ends
        /// (CIRC-03) and B is unreachable (CIRC-01).</summary>
        internal static FloorModel DeadEnd() => Linear(deadEnd: true);

        private static FloorModel Build(bool blockBedroom2, bool throughRoom)
        {
            var m = new FloorModel();
            Guid s = Wall(m, 0, 0, 9000, 0, "EXT-WALLS");
            Wall(m, 9000, 0, 9000, 6000, "EXT-WALLS");
            Wall(m, 9000, 6000, 0, 6000, "EXT-WALLS");
            Wall(m, 0, 6000, 0, 0, "EXT-WALLS");
            Guid spine = Wall(m, 4000, 0, 4000, 6000, "INT-WALLS");
            Guid split = Wall(m, 4000, 3000, 9000, 3000, "INT-WALLS");
            Guid tw = Wall(m, 5500, 3000, 5500, 6000, "INT-WALLS");
            Guid tw2 = Wall(m, 6500, 3000, 6500, 6000, "INT-WALLS");

            Room(m, "Living", "living", 100, 100, 3900, 5900);
            Room(m, "Hall", "corridor", 4100, 100, 8900, 2900);
            Room(m, "Bedroom 1", "bedroom", 4100, 3100, 5400, 5900);
            Room(m, "Toilet", "toilet", 5600, 3100, 6400, 5900);
            Room(m, "Bedroom 2", "master-bed", 6600, 3100, 8900, 5900);

            Door(m, s, 2000, 0, 1000);          // entrance -> Living
            Door(m, spine, 4000, 1500, 1000);   // Living <-> Hall
            if (!throughRoom)
                Door(m, split, 4700, 3000, 900);  // Hall <-> Bedroom 1
            if (!blockBedroom2)
                Door(m, split, 7700, 3000, 900);  // Hall <-> Bedroom 2
            Door(m, tw, 5500, 4500, 750);       // Bedroom 1 <-> Toilet (en-suite)
            if (throughRoom)
                Door(m, tw2, 6500, 4500, 750);    // Toilet <-> Bedroom 2 (forces the through-room route)

            m.Stairs.Add(new StairInfo
            {
                Id = Guid.NewGuid(), TypeKey = "straight", Width = 1000, Height = 3000, Risers = 20,
                Riser = 150, Going = 250, Flights = 1,
                Path = new List<Point3d> { new Point3d(2000, 3800, 0), new Point3d(2000, 5200, 0) },
                Centroid = new Point3d(2000, 4500, 0), RunDir = Vector3d.YAxis,
            });
            return m;
        }

        private static FloorModel Linear(bool deadEnd)
        {
            var m = new FloorModel();
            Wall(m, 0, 0, 9000, 0, "EXT-WALLS");
            Wall(m, 9000, 0, 9000, 3000, "EXT-WALLS");
            Wall(m, 9000, 3000, 0, 3000, "EXT-WALLS");
            Guid west = Wall(m, 0, 3000, 0, 0, "EXT-WALLS");
            Guid d1 = Wall(m, 3000, 0, 3000, 3000, "INT-WALLS");
            Guid d2 = Wall(m, 6000, 0, 6000, 3000, "INT-WALLS");

            Room(m, "Room A", "living", 100, 100, 2900, 2900);
            Room(m, "Passage", "corridor", 3100, 100, 5900, 900);   // 800 mm wide — under CIRC-02
            Room(m, "Room B", "bedroom", 6100, 100, 8900, 2900);

            Door(m, west, 0, 500, 900);    // entrance -> Room A
            Door(m, d1, 3000, 500, 900);   // Room A <-> Passage
            if (!deadEnd)
                Door(m, d2, 6000, 500, 900); // Passage <-> Room B
            return m;
        }

        // Internal (not private): PlacementSample (Stage 27) builds its variants from the same
        // primitives, so the two stages' samples share one construction vocabulary.
        internal static Guid Wall(FloorModel m, double x1, double y1, double x2, double y2, string role)
        {
            var w = new WallInfo
            {
                Id = Guid.NewGuid(), Role = role, Width = 200,
                Centerline = { new Point3d(x1, y1, 0), new Point3d(x2, y2, 0) },
            };
            m.Walls.Add(w);
            return w.Id;
        }

        internal static void Room(FloorModel m, string name, string type,
            double minX, double minY, double maxX, double maxY)
        {
            var b = new List<Point3d>
            {
                new Point3d(minX, minY, 0), new Point3d(maxX, minY, 0),
                new Point3d(maxX, maxY, 0), new Point3d(minX, maxY, 0),
            };
            m.Rooms.Add(new RoomInfo
            {
                Id = Guid.NewGuid(), Name = name, Type = type,
                AreaM2 = RoomGeometry.Area(b) / 1e6, Boundary = b, Centroid = RoomGeometry.Centroid(b),
            });
        }

        internal static void Door(FloorModel m, Guid wallId, double x, double y, double width)
            => m.Openings.Add(new OpeningInfo
            {
                Id = Guid.NewGuid(), Family = "door", TypeKey = "single-swing",
                Width = width, WallId = wallId, Center = new Point3d(x, y, 0),
            });
    }

    /// <summary>CCCIRC — circulation report for the project's floors (or the plan in the host);
    /// CCCIRCTEST — run the built-in sample plans through the engine (pure, works on any drawing,
    /// no database writes) so the checks can be seen without building a plan first.</summary>
    public class CirculationCommands
    {
        [CommandMethod("CCCIRC")]
        public void CcCirc()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            string report = CirculationRunner.Run("");
            ed.WriteMessage("\n" + report + "\n");
        }

        [CommandMethod("CCCIRCTEST")]
        public void CcCircTest()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            List<KbRule> kb = RulesKb.Parse(RulesKb.DefaultJson());
            foreach ((string title, FloorModel m) in new[]
            {
                ("2BHK (healthy)", CirculationSample.TwoBhk()),
                ("2BHK, bedroom 2 blocked", CirculationSample.Blocked()),
                ("2BHK, bedroom 1 only via bedroom 2", CirculationSample.ThroughRoom()),
                ("linear plan, 800mm corridor", CirculationSample.NarrowCorridor()),
                ("linear plan, dead-end corridor", CirculationSample.DeadEnd()),
            })
            {
                ed.WriteMessage($"\n==== {title} ====\n");
                ed.WriteMessage(Circulation.Analyze(m, kb).Summary() + "\n");
            }
        }
    }
}
