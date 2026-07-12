#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>The contract the Stage-17 executor consumes — resolved, reviewable, NOT executed
    /// (ai-controller.md §4). Points are in HOST display coordinates.</summary>
    public sealed class ResolvedIntent
    {
        public string Action = "query";                 // create|modify|delete|annotate|query
        public List<string> TargetFiles = new List<string>();
        public List<string> TargetHandles = new List<string>();
        public List<Point3d> TargetPoints = new List<Point3d>();
        public List<Point3d> ProposedPolyline = new List<Point3d>();   // ghost preview path (e.g. a cut line)
        public List<string> LspRegions = new List<string>();   // provenance — empty until tracked
        public string IntendedChange = "";
        public string ProposedPath = "tool-call";       // proposed, NOT executed: tool-call | lisp-editorial
        public double Confidence;
        public string ClarifyingQuestion = "";          // non-empty when ambiguous / not found
        public string Report = "";                      // the human-readable dry-run text

        public string ToJson()
        {
            var o = new System.Text.Json.Nodes.JsonObject
            {
                ["action"] = Action,
                ["targetFiles"] = new System.Text.Json.Nodes.JsonArray(TargetFiles.Select(f => (System.Text.Json.Nodes.JsonNode)f).ToArray()),
                ["targetHandles"] = new System.Text.Json.Nodes.JsonArray(TargetHandles.Select(h => (System.Text.Json.Nodes.JsonNode)h).ToArray()),
                ["targetPoints"] = new System.Text.Json.Nodes.JsonArray(TargetPoints.Select(p =>
                    (System.Text.Json.Nodes.JsonNode)$"{p.X:0},{p.Y:0}").ToArray()),
                ["lspRegions"] = new System.Text.Json.Nodes.JsonArray(LspRegions.Select(r => (System.Text.Json.Nodes.JsonNode)r).ToArray()),
                ["intendedChange"] = IntendedChange,
                ["proposedPath"] = ProposedPath,
                ["confidence"] = Math.Round(Confidence, 2),
            };
            if (ClarifyingQuestion.Length > 0)
                o["clarifyingQuestion"] = ClarifyingQuestion;
            return o.ToJsonString();
        }
    }

    /// <summary>A wall-graph node found by the spatial analysis: where wall centerlines meet.</summary>
    public sealed class WallNode
    {
        public Point3d P;                 // file coords of the analysed floor
        public int Arms;                  // distinct incident directions
        public string Kind = "";          // endpoint | corner | tee | cross
        public List<Guid> Walls = new List<Guid>();
    }

    /// <summary>
    /// Stage 16B — target identification + spatial analysis, as a DRY-RUN (ai-controller.md §4,
    /// §5). Understands a request deterministically (action verb + floor + object/room/feature
    /// qualifiers), loads the targeted floor's REAL geometry through the 16A reader, identifies
    /// the targets — named objects, rooms, and GEOMETRIC FEATURES (corners, T/X junctions, wall
    /// endpoints, derived from the same wall centerline masters the Stage-3 healer cleans up) —
    /// and emits a <see cref="ResolvedIntent"/> with real counts + locations. It NEVER executes:
    /// ambiguity produces a clarifying question, and presentation is a transient highlight +
    /// report only.
    /// </summary>
    public static class TargetFinder
    {
        private const double NodeTol = 25.0;      // vertices this close meet at one node (OSNAP slack)
        private const double ArmTolDeg = 12.0;    // directions closer than this are the same arm
        private const double StraightDeg = 15.0;  // 2 arms within this of 180° = a straight run

        // ---- the wall-graph spatial analysis (corners / junctions / endpoints) ----

        /// <summary>Nodes of the floor's wall graph, classified. Derived from the wall CENTERLINE
        /// masters — the same geometry the reactive-wall healer unions — so counts match how the
        /// walls actually clean up. File coordinates.</summary>
        public static List<WallNode> Analyze(FloorModel m)
        {
            // Every segment contributes a (point, direction, wall) at each end; interior polyline
            // vertices contribute both of their segment directions (a bent wall corners with
            // itself).
            var pts = new List<(Point3d P, Vector3d Dir, Guid Wall)>();
            foreach (WallInfo w in m.Walls)
                for (int i = 0; i + 1 < w.Centerline.Count; i++)
                {
                    Point3d a = w.Centerline[i], b = w.Centerline[i + 1];
                    if (a.DistanceTo(b) < 1.0)
                        continue;
                    Vector3d d = (b - a).GetNormal();
                    pts.Add((a, d, w.Id));
                    pts.Add((b, -d, w.Id));
                }

            // Cluster coincident points into nodes.
            var nodes = new List<List<(Point3d P, Vector3d Dir, Guid Wall)>>();
            foreach ((Point3d P, Vector3d Dir, Guid Wall) e in pts)
            {
                List<(Point3d, Vector3d, Guid)>? node = nodes.FirstOrDefault(n => n[0].Item1.DistanceTo(e.P) <= NodeTol);
                if (node == null) { node = new List<(Point3d, Vector3d, Guid)>(); nodes.Add(node); }
                node.Add((e.P, e.Dir, e.Wall));
            }

            // A wall ENDING on another wall's segment interior is a T: give that node the crossing
            // wall's two along-directions too.
            foreach (List<(Point3d P, Vector3d Dir, Guid Wall)> node in nodes)
            {
                Point3d p = node[0].P;
                foreach (WallInfo w in m.Walls)
                {
                    if (node.Any(e => e.Wall == w.Id))
                        continue;
                    for (int i = 0; i + 1 < w.Centerline.Count; i++)
                    {
                        Point3d a = w.Centerline[i], b = w.Centerline[i + 1];
                        double len = a.DistanceTo(b);
                        if (len < 1.0) continue;
                        Vector3d d = (b - a) / len;
                        double s = (p - a).DotProduct(d);
                        if (s < NodeTol || s > len - NodeTol) continue;       // ends handled by clustering
                        Point3d foot = a + d * s;
                        if (foot.DistanceTo(p) > NodeTol) continue;
                        node.Add((p, d, w.Id));
                        node.Add((p, -d, w.Id));
                        break;
                    }
                }
            }

            // Mid-segment X crossings (no vertex on either wall).
            var segs = new List<(Point3d A, Point3d B, Guid Wall)>();
            foreach (WallInfo w in m.Walls)
                for (int i = 0; i + 1 < w.Centerline.Count; i++)
                    segs.Add((w.Centerline[i], w.Centerline[i + 1], w.Id));
            for (int i = 0; i < segs.Count; i++)
                for (int j = i + 1; j < segs.Count; j++)
                {
                    if (segs[i].Wall == segs[j].Wall) continue;
                    if (!SegCross(segs[i].A, segs[i].B, segs[j].A, segs[j].B, out Point3d x)) continue;
                    if (nodes.Any(n => n[0].P.DistanceTo(x) <= NodeTol)) continue;
                    Vector3d di = (segs[i].B - segs[i].A).GetNormal(), dj = (segs[j].B - segs[j].A).GetNormal();
                    nodes.Add(new List<(Point3d, Vector3d, Guid)>
                    {
                        (x, di, segs[i].Wall), (x, -di, segs[i].Wall),
                        (x, dj, segs[j].Wall), (x, -dj, segs[j].Wall),
                    });
                }

            // Classify: distinct arm directions decide the node kind.
            var result = new List<WallNode>();
            foreach (List<(Point3d P, Vector3d Dir, Guid Wall)> node in nodes)
            {
                var arms = new List<Vector3d>();
                foreach ((Point3d _, Vector3d dir, Guid _) in node)
                    if (!arms.Any(a => a.GetAngleTo(dir) < ArmTolDeg * Math.PI / 180.0))
                        arms.Add(dir);

                string kind;
                if (arms.Count <= 1) kind = "endpoint";
                else if (arms.Count == 2)
                {
                    double deg = arms[0].GetAngleTo(arms[1]) * 180.0 / Math.PI;
                    if (Math.Abs(180.0 - deg) < StraightDeg)
                        continue;   // straight continuation — not a feature
                    kind = "corner";
                }
                else if (arms.Count == 3) kind = "tee";
                else kind = "cross";

                result.Add(new WallNode
                {
                    P = node[0].P,
                    Arms = arms.Count,
                    Kind = kind,
                    Walls = node.Select(e => e.Wall).Distinct().ToList(),
                });
            }
            return result;
        }

        private static bool SegCross(Point3d a, Point3d b, Point3d c, Point3d d, out Point3d x)
        {
            x = Point3d.Origin;
            double rx = b.X - a.X, ry = b.Y - a.Y, sx = d.X - c.X, sy = d.Y - c.Y;
            double den = rx * sy - ry * sx;
            if (Math.Abs(den) < 1e-9) return false;
            double t = ((c.X - a.X) * sy - (c.Y - a.Y) * sx) / den;
            double u = ((c.X - a.X) * ry - (c.Y - a.Y) * rx) / den;
            double lenAB = a.DistanceTo(b), lenCD = c.DistanceTo(d);
            // strictly interior on BOTH (endpoint meetings are handled by clustering / T-test)
            if (t * lenAB < NodeTol || (1 - t) * lenAB < NodeTol) return false;
            if (u * lenCD < NodeTol || (1 - u) * lenCD < NodeTol) return false;
            x = new Point3d(a.X + t * rx, a.Y + t * ry, 0);
            return true;
        }

        // ---- request parsing (deterministic — no LLM in the resolver) ----

        private sealed class Parsed
        {
            public string Action = "query";
            public string NewType = "";                       // what a create wants to add
            public readonly List<string> Features = new List<string>();   // corner|junction|endpoint
            public readonly List<string> ObjectTypes = new List<string>();
            public string RoomWord = "";
            public bool Plural;
            public bool SectionThrough;                       // "section/cut through <target>"
            public string CutDir = "";                        // horizontal|vertical|along|across
            public string Anchor = "";                        // start|end — "lower landing", "top"…
        }

        private static Parsed Parse(string request)
        {
            string s = " " + (request ?? "").ToLowerInvariant() + " ";
            var p = new Parsed();

            if (HasAny(s, "add ", "create ", "place ", "draw ", "insert ", "put ")) p.Action = "create";
            else if (HasAny(s, "delete ", "remove ", "erase ")) p.Action = "delete";
            else if (HasAny(s, "move ", "change ", "resize ", "swap ", "modify ", "edit ", "widen ", "shift ", "replace ")) p.Action = "modify";
            else if (HasAny(s, "label ", "tag ", "annotate ", "dimension ")) p.Action = "annotate";

            if (HasAny(s, "corner")) p.Features.Add("corner");
            if (HasAny(s, "junction", "intersection", "t-junction", "crossing")) p.Features.Add("junction");
            if (HasAny(s, "endpoint", "end point", "free end")) p.Features.Add("endpoint");

            var types = new (string Word, string Type)[]
            {
                ("staircase", "stair"), ("stairs", "stair"), ("stair", "stair"),
                ("column", "column"), ("pillar", "column"),
                ("door", "door"), ("window", "window"), ("wall", "wall"),
                ("beam", "beam"), ("slab", "slab"), ("parapet", "parapet"),
                ("room", "room"), ("section", "section"), ("elevation", "elevation"),
            };
            foreach ((string w, string ty) in types)
                if (s.Contains(w) && !p.ObjectTypes.Contains(ty))
                    p.ObjectTypes.Add(ty);

            var roomWords = new (string Word, string Type)[]
            {
                ("kitchen", "kitchen"), ("toilet", "toiletbath"), ("bathroom", "toiletbath"),
                ("bath", "toiletbath"), ("wc", "toiletbath"), ("bedroom", "bedroom"),
                ("master bed", "masterbed"), ("living", "living"), ("hall", "living"),
                ("dining", "dining"), ("balcony", "balcony"), ("study", "study"),
                ("store", "store"), ("office", "office"), ("corridor", "corridor"),
            };
            foreach ((string w, string ty) in roomWords)
                if (s.Contains(w)) { p.RoomWord = ty; break; }

            p.Plural = HasAny(s, "every ", "all ", "each ")
                       || p.Features.Count > 0
                       || HasAny(s, "corners", "junctions", "columns", "doors", "windows", "walls", "rooms");

            // "cut a section through the staircase" — a section whose CUT LINE passes through a
            // target object; the object word is the target, not the thing created.
            // "cut/draw a section <anything> <target>" — any cut-ish verb + the section word +
            // a concrete target makes it a section-through; the connector ("through", "from",
            // "at the lower landing"…) is free-form, so don't demand a specific preposition.
            bool cutIntent = p.Action == "create" || HasAny(s, " cut ", " cutting ");
            if (cutIntent
                && (p.ObjectTypes.Contains("section") || HasAny(s, " cut ", " cutting "))
                && (p.ObjectTypes.Count(ty => ty != "section" && ty != "elevation") > 0 || p.RoomWord.Length > 0))
            {
                p.SectionThrough = true;
                p.Action = "create";
                p.NewType = "section";
                p.ObjectTypes.Remove("section");
                if (HasAny(s, "horizontal", "east to west", "west to east", "east-west", "west-east",
                              " e-w ", " w-e ", " ew ", " we cut"))
                    p.CutDir = "horizontal";
                else if (HasAny(s, "vertical", "north to south", "south to north", "north-south",
                                   "south-north", " n-s ", " s-n "))
                    p.CutDir = "vertical";
                else if (HasAny(s, "along")) p.CutDir = "along";
                else if (HasAny(s, "across")) p.CutDir = "across";

                // Anchor qualifier: "lower landing" / "bottom" cut through the target's START,
                // "upper landing" / "top" through its END (a stair path runs bottom -> top).
                if (HasAny(s, "lower landing", "bottom landing", " bottom ", "first step", "foot of", "lower end", " start "))
                    p.Anchor = "start";
                else if (HasAny(s, "upper landing", "top landing", " top ", "last step", "head of", "upper end", " end "))
                    p.Anchor = "end";
            }

            // "add a column …" — the created type is an object word used with a create verb.
            if (p.Action == "create" && p.NewType.Length == 0 && p.ObjectTypes.Count > 0)
                p.NewType = p.ObjectTypes[0];

            return p;
        }

        private static bool HasAny(string s, params string[] words) => words.Any(s.Contains);

        // ---- the resolver ----

        /// <summary>Resolve a natural-language request against the project — READ ONLY. Loads the
        /// targeted floor(s) through the 16A reader, identifies objects/rooms/features, and
        /// returns the dry-run ResolvedIntent (counts, points, files, proposed path, confidence,
        /// clarifying question when ambiguous). Makes no changes.</summary>
        /// <summary>Stage 20 — split a COMPOUND request into ordered steps ("lay out columns on
        /// floor 3, then section through the core, then label it" → 3). Separators: then /
        /// and-then / after-that connectors, semicolons, and numbered items. A request with no
        /// separators comes back as itself; steps are capped so a runaway list can't explode the
        /// plan.</summary>
        public static List<string> SplitSteps(string request)
        {
            string s = (request ?? "").Trim();
            if (s.Length == 0)
                return new List<string>();

            // Numbered list ("1. …  2) …") wins when it yields at least two real items.
            List<string> parts = System.Text.RegularExpressions.Regex
                .Split(s, @"(?:^|\s)\d{1,2}[\.\)]\s+")
                .Select(t => t.Trim()).Where(t => t.Length >= 4).ToList();

            if (parts.Count < 2)
                parts = System.Text.RegularExpressions.Regex
                    .Split(s, @"\s*(?:[,;]\s*)?\b(?:and\s+)?then\b\s*|\s*;\s*|\s+after\s+that\s*,?\s*",
                           System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    .Select(t => t.Trim().TrimStart(',').Trim()).Where(t => t.Length >= 4).ToList();

            if (parts.Count < 2)
                return new List<string> { s };
            return parts.Take(6).ToList();
        }

        public static ResolvedIntent Resolve(Transaction tr, Database hostDb, string request)
        {
            Parsed p = Parse(request);
            var intent = new ResolvedIntent { Action = p.Action };
            var report = new StringBuilder();
            report.AppendLine("DRY-RUN — no changes made.");

            // Which floor(s)? explicit mention > "each/every/all floors" (the whole project) >
            // active floor file > the only floor.
            List<FloorTarget> floors = FloorReader.FromText(tr, hostDb, request);
            List<FloorTarget> all = FloorReader.All(tr, hostDb);
            // A NON-PROJECT drawing (no CCLEVEL/CCFLOOR yet) has no floor list — the plan lives
            // in the HOST drawing itself, so the host is the one searchable floor. Without this
            // every search below runs over ZERO floors and answers "No X found in the searched
            // floor(s)" for entities that plainly exist, which then blocks every mutating tool.
            if (all.Count == 0)
                all.Add(new FloorTarget { LevelName = "the host drawing" });
            if (floors.Count == 0 && System.Text.RegularExpressions.Regex.IsMatch(
                    request, @"\b(?:every|each|all)\s+(?:floor|level|storey|story|stories)s?\b",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                floors.AddRange(all);
            if (floors.Count == 0)
            {
                FloorTarget? active = FloorReader.ActiveFloor(tr, hostDb);
                if (active != null) floors.Add(active);
                else if (all.Count == 1) floors.Add(all[0]);
            }
            bool needsFloor = p.Features.Count > 0;
            if (floors.Count == 0 && needsFloor)
            {
                intent.Confidence = 0.3;
                intent.ClarifyingQuestion = "Which floor? " +
                    string.Join(", ", all.Select(t => $"[{t.Level}] {t.LevelName}"));
                intent.Report = report.Append(intent.ClarifyingQuestion).ToString();
                return intent;
            }
            if (floors.Count == 0)
                floors = all;   // object search without a floor qualifier spans the project

            var models = new List<FloorModel>();
            foreach (FloorTarget t in floors)
                models.Add(FloorReader.Read(tr, hostDb, t));

            // --- "section through <target>": propose the actual CUT LINE (dry-run) ---
            if (p.SectionThrough)
            {
                ResolveSectionThrough(intent, report, p, models);
                return intent;
            }

            // --- geometric features: corners / junctions / endpoints ---
            if (p.Features.Count > 0)
            {
                foreach (FloorModel m in models)
                {
                    List<WallNode> nodes = Analyze(m);
                    var wanted = new List<WallNode>();
                    if (p.Features.Contains("corner"))
                        wanted.AddRange(nodes.Where(n => n.Kind == "corner"));
                    if (p.Features.Contains("junction"))
                        wanted.AddRange(nodes.Where(n => n.Kind == "tee" || n.Kind == "cross"));
                    if (p.Features.Contains("endpoint"))
                        wanted.AddRange(nodes.Where(n => n.Kind == "endpoint"));

                    int corners = nodes.Count(n => n.Kind == "corner");
                    int tees = nodes.Count(n => n.Kind == "tee");
                    int crosses = nodes.Count(n => n.Kind == "cross");
                    int ends = nodes.Count(n => n.Kind == "endpoint");
                    report.AppendLine($"{m.Target.LevelName} ({m.FileName}): {m.Walls.Count} walls -> " +
                                      $"{corners} corner(s) + {tees} T-junction(s) + {crosses} X-crossing(s)" +
                                      (p.Features.Contains("endpoint") ? $" + {ends} free end(s)" : "") +
                                      $" = {wanted.Count} candidate point(s).");
                    foreach (WallNode n in wanted)
                    {
                        Point3d host = n.P + m.Target.Shift;
                        intent.TargetPoints.Add(host);
                        report.AppendLine($"  {n.Kind,-8} ({host.X:0},{host.Y:0})  [{n.Arms} walls meet]");
                    }
                    if (!intent.TargetFiles.Contains(m.FileName))
                        intent.TargetFiles.Add(m.Target.File.Length == 0 ? "host" : m.Target.File);
                }

                intent.IntendedChange = p.Action == "create" && p.NewType.Length > 0
                    ? $"{p.Action} one {p.NewType} at each of {intent.TargetPoints.Count} point(s)"
                    : $"{p.Action} at {intent.TargetPoints.Count} feature point(s)";
                intent.ProposedPath = ToolFor(p.NewType) != null ? "tool-call" : "lisp-editorial";
                intent.Confidence = intent.TargetPoints.Count > 0 ? 0.85 : 0.2;
                if (intent.TargetPoints.Count == 0)
                    intent.ClarifyingQuestion = "No matching wall corners/junctions found on that floor — is the plan drawn with CC walls?";
                if (intent.ProposedPath == "tool-call" && p.NewType.Length > 0)
                    report.AppendLine($"Proposed path: tool-call ({ToolFor(p.NewType)} at each point). NOT executed.");
                intent.Report = report.ToString();
                return intent;
            }

            // --- rooms ---
            if (p.RoomWord.Length > 0 || p.ObjectTypes.Contains("room"))
            {
                var hits = new List<(FloorModel M, RoomInfo R)>();
                foreach (FloorModel m in models)
                    foreach (RoomInfo r in m.Rooms)
                        if (p.RoomWord.Length == 0
                            || r.Type.IndexOf(p.RoomWord, StringComparison.OrdinalIgnoreCase) >= 0
                            || r.Name.IndexOf(p.RoomWord, StringComparison.OrdinalIgnoreCase) >= 0)
                            hits.Add((m, r));
                Finish(intent, report, p,
                    hits.Select(h => (h.M, Desc: $"room '{h.R.Name}' ({h.R.Type}) {h.R.AreaM2:0.0} m2",
                                      Pt: h.R.Centroid + h.M.Target.Shift, Handle: "")).ToList(),
                    p.RoomWord.Length > 0 ? p.RoomWord + " room" : "room",
                    createNew: p.Action == "create" && p.NewType == "room");
                return intent;
            }

            // --- named object types ---
            if (p.ObjectTypes.Count > 0)
            {
                string ty = p.ObjectTypes[0];
                var hits = new List<(FloorModel M, string Desc, Point3d Pt, string Handle)>();
                foreach (FloorModel m in models)
                {
                    Vector3d sh = m.Target.Shift;
                    switch (ty)
                    {
                        case "stair":
                            hits.AddRange(m.Stairs.Select(s => (m, $"{s.TypeKey} stair on {m.Target.LevelName}", s.Centroid + sh, "")));
                            break;
                        case "column":
                            hits.AddRange(m.Columns.Select(c => (m, $"{c.Shape} column {c.A:0}x{c.B:0} on {m.Target.LevelName}", c.Center + sh, c.Handle)));
                            break;
                        case "wall":
                            hits.AddRange(m.Walls.Select(w => (m, $"{w.Role} wall {w.Width:0} len {w.Length:0} on {m.Target.LevelName}",
                                Mid(w.Centerline) + sh, w.Handle)));
                            break;
                        case "door":
                        case "window":
                            hits.AddRange(m.Openings.Where(o => o.Family == ty)
                                .Select(o => (m, $"{o.TypeKey} {ty} {o.Width:0} on {m.Target.LevelName}", o.Center + sh, "")));
                            break;
                        case "beam":
                        case "slab":
                        case "parapet":
                            hits.AddRange(m.Structs.Where(s => s.Kind == ty)
                                .Select(s => (m, $"{ty} {s.W:0}x{s.D:0} on {m.Target.LevelName}", s.Center + sh, s.Handle)));
                            break;

                        case "section":
                        case "elevation":
                            // Stored views found in floor FILES are misplaced whole-building views
                            // (drawn while that file was active) — surfaced so they can be removed.
                            hits.AddRange(m.Views.Where(v => v.Elevation == (ty == "elevation"))
                                .Select(v => (m, $"{ty} view ({v.Dir}) stored in {m.FileName}" +
                                                 (m.Target.File.Length > 0 ? " (MISPLACED — belongs in the host)" : ""),
                                              v.Placement + sh, "")));
                            break;
                    }
                }

                // Views also live in the drawing the resolver runs against (the host, or the floor
                // file itself when that is the active document) — floor models don't cover it.
                if (ty == "section" || ty == "elevation")
                {
                    try
                    {
                        var hostModel = new FloorModel();
                        foreach (SectionView v in SectionStore.LoadAll(tr, hostDb)
                                     .Where(v => v.Elevation == (ty == "elevation")))
                            if (!hits.Any(h => h.Pt.DistanceTo(v.Placement) < 1.0))
                                hits.Add((hostModel, $"{ty} view ({v.Dir}) in this drawing", v.Placement, ""));
                    }
                    catch { }
                }

                Finish(intent, report, p, hits, ty,
                    createNew: p.Action == "create" && p.NewType == ty);
                return intent;
            }

            // --- nothing structured recognized ---
            intent.Confidence = 0.1;
            intent.ClarifyingQuestion =
                "I couldn't identify a target in that request — name an object type (wall/column/door/stair/room), " +
                "a room (kitchen…), or a feature (corners, junctions), optionally with a floor.";
            intent.Report = report.Append(intent.ClarifyingQuestion).ToString();
            return intent;
        }

        /// <summary>"Section through the staircase (horizontal)" → the concrete cut line CCSECTION
        /// would be drawn with: anchored on the target's centre, oriented by the direction word
        /// (default: a stair cuts ALONG its run so the flights/risers show; anything else E-W),
        /// spanning the floor's wall extents. Reports the endpoints + what the line crosses.
        /// Dry-run: nothing is drawn.</summary>
        private static void ResolveSectionThrough(ResolvedIntent intent, StringBuilder report, Parsed p,
                                                  List<FloorModel> models)
        {
            string ty = p.ObjectTypes.FirstOrDefault() ?? (p.RoomWord.Length > 0 ? "room" : "");
            if (ty.Length == 0)
            {
                intent.Confidence = 0.3;
                intent.ClarifyingQuestion = "Section through what — a stair, a room, a door…?";
                intent.Report = report.Append(intent.ClarifyingQuestion).ToString();
                return;
            }

            // Candidate targets, with the direction their geometry runs in.
            var hits = new List<(FloorModel M, string Desc, Point3d Pt, Vector3d Run)>();
            foreach (FloorModel m in models)
            {
                Vector3d sh = m.Target.Shift;
                switch (ty)
                {
                    case "stair":
                        // Anchor: default the stair CENTRE; "lower landing"/"bottom" = the path
                        // start (first riser), "upper landing"/"top" = the path end.
                        hits.AddRange(m.Stairs.Select(s =>
                        {
                            Point3d anchor = p.Anchor == "start" && s.Path.Count > 0 ? s.Path[0]
                                           : p.Anchor == "end" && s.Path.Count > 0 ? s.Path[s.Path.Count - 1]
                                           : s.Centroid;
                            string where = p.Anchor == "start" ? " (at the lower landing)"
                                         : p.Anchor == "end" ? " (at the upper landing)" : "";
                            return (m, $"{s.TypeKey} stair on {m.Target.LevelName}{where}", anchor + sh, s.RunDir);
                        }));
                        break;
                    case "room":
                        hits.AddRange(m.Rooms
                            .Where(r => p.RoomWord.Length == 0
                                        || r.Type.IndexOf(p.RoomWord, StringComparison.OrdinalIgnoreCase) >= 0
                                        || r.Name.IndexOf(p.RoomWord, StringComparison.OrdinalIgnoreCase) >= 0)
                            .Select(r => (m, $"room '{r.Name}' on {m.Target.LevelName}", r.Centroid + sh, Vector3d.XAxis)));
                        break;
                    case "door":
                    case "window":
                        hits.AddRange(m.Openings.Where(o => o.Family == ty)
                            .Select(o => (m, $"{o.TypeKey} {ty} on {m.Target.LevelName}", o.Center + sh, Vector3d.XAxis)));
                        break;
                    case "column":
                        hits.AddRange(m.Columns.Select(c =>
                            (m, $"{c.Shape} column on {m.Target.LevelName}", c.Center + sh, Vector3d.XAxis)));
                        break;
                    default:
                        break;
                }
            }
            if (hits.Count == 0)
            {
                intent.Confidence = 0.2;
                intent.ClarifyingQuestion = $"No {ty} found in the searched floor(s) to cut through.";
                intent.Report = report.Append(intent.ClarifyingQuestion).ToString();
                return;
            }

            hits = hits.OrderByDescending(h => IsActive(h.M)).ThenBy(h => h.M.Target.Level).ToList();
            if (hits.Count > 1 && !p.Plural)
            {
                intent.Confidence = 0.5;
                intent.ClarifyingQuestion = $"Which {ty}? " + string.Join("; ",
                    hits.Select((h, i) => $"[{i + 1}] {h.Desc} @({h.Pt.X:0},{h.Pt.Y:0})"));
                report.AppendLine($"Found {hits.Count} {ty}s:");
                foreach ((FloorModel _, string desc, Point3d pt, Vector3d _) in hits)
                    report.AppendLine($"  {desc} @({pt.X:0},{pt.Y:0})");
                report.AppendLine(intent.ClarifyingQuestion);
                intent.Report = report.ToString();
                foreach ((FloorModel _, string _, Point3d pt, Vector3d _) in hits)
                    intent.TargetPoints.Add(pt);
                return;
            }

            (FloorModel M, string Desc, Point3d Pt, Vector3d Run) target = hits[0];

            // Direction of the cut line in plan.
            Vector3d dir;
            string dirWord;
            switch (p.CutDir)
            {
                case "horizontal": dir = Vector3d.XAxis; dirWord = "horizontal (E-W)"; break;
                case "vertical": dir = Vector3d.YAxis; dirWord = "vertical (N-S)"; break;
                case "along": dir = target.Run; dirWord = "along the run"; break;
                case "across": dir = target.Run.RotateBy(Math.PI / 2, Vector3d.ZAxis); dirWord = "across the run"; break;
                default:
                    // A stair section defaults to ALONG the run (shows flights + risers);
                    // everything else defaults to E-W.
                    if (ty == "stair") { dir = target.Run; dirWord = "along the stair run (shows the flights)"; }
                    else { dir = Vector3d.XAxis; dirWord = "horizontal (E-W)"; }
                    break;
            }
            if (dir.Length < 1e-9) dir = Vector3d.XAxis;
            dir = dir.GetNormal();

            // Span the floor's walls (host coords) + margin, clipped to the line through the anchor.
            (Point3d min, Point3d max) = WallExtents(target.M);
            double margin = 1000;
            double tMin = double.MaxValue, tMax = double.MinValue;
            foreach (double t in new[]
            {
                Math.Abs(dir.X) > 1e-9 ? (min.X - margin - target.Pt.X) / dir.X : double.NaN,
                Math.Abs(dir.X) > 1e-9 ? (max.X + margin - target.Pt.X) / dir.X : double.NaN,
                Math.Abs(dir.Y) > 1e-9 ? (min.Y - margin - target.Pt.Y) / dir.Y : double.NaN,
                Math.Abs(dir.Y) > 1e-9 ? (max.Y + margin - target.Pt.Y) / dir.Y : double.NaN,
            })
            {
                if (double.IsNaN(t)) continue;
                tMin = Math.Min(tMin, t);
                tMax = Math.Max(tMax, t);
            }
            if (tMin > tMax) { tMin = -6000; tMax = 6000; }
            Point3d a = target.Pt + dir * tMin, b = target.Pt + dir * tMax;

            // What the proposed line crosses (real numbers, from the loaded floor).
            int wallsCrossed = 0;
            Vector3d shf = target.M.Target.Shift;
            foreach (WallInfo w in target.M.Walls)
                for (int i = 0; i + 1 < w.Centerline.Count; i++)
                    if (SegCross2(a, b, w.Centerline[i] + shf, w.Centerline[i + 1] + shf))
                    { wallsCrossed++; break; }

            intent.TargetFiles.Add(target.M.Target.File.Length == 0 ? "host" : target.M.Target.File);
            intent.TargetPoints.Add(a);
            intent.TargetPoints.Add(target.Pt);
            intent.TargetPoints.Add(b);
            intent.ProposedPolyline.Add(a);      // the ghost preview draws the proposed cut line itself
            intent.ProposedPolyline.Add(b);
            intent.IntendedChange = $"create section: cut line through the {ty} at ({target.Pt.X:0},{target.Pt.Y:0}), {dirWord}";
            intent.ProposedPath = "tool-call";
            intent.Confidence = 0.85;
            report.AppendLine($"Proposed CCSECTION cut (through {target.Desc}):");
            report.AppendLine($"  anchor: the {ty}'s centre ({target.Pt.X:0},{target.Pt.Y:0})");
            report.AppendLine($"  direction: {dirWord}");
            report.AppendLine($"  cut line: ({a.X:0},{a.Y:0}) -> ({b.X:0},{b.Y:0}), crossing {wallsCrossed} wall(s)");
            report.AppendLine("  run CCSECTION and pick those two points (then a placement point). NOT executed.");
            intent.Report = report.ToString();
        }

        private static (Point3d Min, Point3d Max) WallExtents(FloorModel m)
        {
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            Vector3d sh = m.Target.Shift;
            foreach (WallInfo w in m.Walls)
                foreach (Point3d p in w.Centerline)
                {
                    minX = Math.Min(minX, p.X + sh.X); maxX = Math.Max(maxX, p.X + sh.X);
                    minY = Math.Min(minY, p.Y + sh.Y); maxY = Math.Max(maxY, p.Y + sh.Y);
                }
            if (minX > maxX)
                return (new Point3d(-6000, -6000, 0), new Point3d(6000, 6000, 0));
            return (new Point3d(minX, minY, 0), new Point3d(maxX, maxY, 0));
        }

        private static bool SegCross2(Point3d a, Point3d b, Point3d c, Point3d d)
        {
            double rx = b.X - a.X, ry = b.Y - a.Y, sx = d.X - c.X, sy = d.Y - c.Y;
            double den = rx * sy - ry * sx;
            if (Math.Abs(den) < 1e-9) return false;
            double t = ((c.X - a.X) * sy - (c.Y - a.Y) * sx) / den;
            double u = ((c.X - a.X) * ry - (c.Y - a.Y) * rx) / den;
            return t >= 0 && t <= 1 && u >= 0 && u <= 1;
        }

        /// <summary>Shared tail: counts, disambiguation (0 → not found; singular×many → ask,
        /// ranked active-floor-first), files/handles/points, path + confidence.
        /// <paramref name="createNew"/> = the searched type IS the thing being created (not an
        /// anchor like the room a door goes into): existing instances are context, not targets —
        /// zero of them can never block the creation, and many never need disambiguating.</summary>
        private static void Finish(ResolvedIntent intent, StringBuilder report, Parsed p,
                                   List<(FloorModel M, string Desc, Point3d Pt, string Handle)> hits, string what,
                                   bool createNew = false)
        {
            if (hits.Count == 0)
            {
                if (createNew)
                {
                    // Field failure this guards: "place a door" on a drawing with no doors yet
                    // resolved to "No door found" and the clarify gate then blocked add_door —
                    // a creation must never require an existing instance of its own type.
                    intent.Confidence = 0.75;
                    intent.IntendedChange = $"create a new {what}";
                    intent.ProposedPath = ToolFor(p.NewType) != null ? "tool-call" : "lisp-editorial";
                    report.AppendLine($"No existing {what} in the searched floor(s) — nothing blocks " +
                                      "creating one; call the drawing tool with explicit coordinates" +
                                      (ToolFor(p.NewType) != null ? $" ({ToolFor(p.NewType)})." : "."));
                    intent.Report = report.ToString();
                    return;
                }
                intent.Confidence = 0.2;
                intent.ClarifyingQuestion = $"No {what} found in the searched floor(s).";
                intent.Report = report.Append(intent.ClarifyingQuestion).ToString();
                return;
            }

            // Rank: active floor first, then by level.
            hits = hits.OrderByDescending(h => IsActive(h.M)).ThenBy(h => h.M.Target.Level).ToList();

            foreach ((FloorModel m, string desc, Point3d pt, string handle) in hits)
            {
                string file = m.Target.File.Length == 0 ? "host" : m.Target.File;
                if (!intent.TargetFiles.Contains(file))
                    intent.TargetFiles.Add(file);
                if (handle.Length > 0)
                    intent.TargetHandles.Add(handle);
                intent.TargetPoints.Add(pt);
                report.AppendLine($"  {desc}  @({pt.X:0},{pt.Y:0})");
            }
            report.Insert(0, $"Found {hits.Count} {what}(s):\n".Replace("(s)", hits.Count == 1 ? "" : "s"));

            bool ambiguous = !p.Plural && hits.Count > 1 && intent.Action != "query" && !createNew;
            if (ambiguous)
            {
                intent.Confidence = 0.5;
                intent.ClarifyingQuestion = $"Which {what}? " + string.Join("; ",
                    hits.Select((h, i) => $"[{i + 1}] {h.Desc}"));
                report.AppendLine(intent.ClarifyingQuestion);
            }
            else
            {
                intent.Confidence = 0.9;
            }
            intent.IntendedChange = createNew
                ? $"create a new {what} ({hits.Count} existing listed for context)"
                : $"{intent.Action} {hits.Count} {what}(s)";
            intent.ProposedPath = ToolFor(what) != null || intent.Action == "query" ? "tool-call" : "lisp-editorial";
            intent.Report = "DRY-RUN — no changes made.\n" + report.ToString();
        }

        private static bool IsActive(FloorModel m)
        {
            try
            {
                string? f = Autodesk.AutoCAD.ApplicationServices.Application
                    .DocumentManager.MdiActiveDocument?.Database.Filename;
                return f != null && string.Equals(System.IO.Path.GetFullPath(f), m.Target.AbsPath,
                    StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static Point3d Mid(List<Point3d> pts)
            => pts.Count == 0 ? Point3d.Origin : pts[pts.Count / 2];

        /// <summary>The deterministic CC command a created/edited type maps to — non-null means
        /// the tool-call path can express the change.</summary>
        public static string? ToolFor(string type)
        {
            switch ((type ?? "").ToLowerInvariant())
            {
                case "column": return "CCCOL";
                case "wall": return "CCWALL";
                case "door": return "CCDOOR";
                case "window": return "CCWINDOW";
                case "stair": return "CCSTAIR";
                case "beam": return "CCBEAM";
                case "slab": return "CCSLAB";
                case "parapet": return "CCPARAPET";
                case "room": case "kitchen room": return "CCROOM";
                case "section": return "CCSECTION";
                case "elevation": return "CCELEVATION";
                default: return type != null && type.EndsWith("room") ? "CCROOM" : null;
            }
        }
    }
}
