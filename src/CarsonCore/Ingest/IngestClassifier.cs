using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>One classification heuristic. Rules are PLUGGABLE per modality: a modality reader
    /// (Stages 22–24) can prepend its own rules (they run before the shared core) — e.g. the
    /// single-line reader replaces the low-confidence centerline fallback with a real one.</summary>
    public interface IIngestRule
    {
        string Name { get; }
        void Run(ClassifyContext ctx);
    }

    /// <summary>Working state a rule sees: the source shapes, what earlier rules already consumed,
    /// the model being filled, and mm↔source-unit conversion via the calibration.</summary>
    public sealed class ClassifyContext
    {
        public List<SourceShape> Shapes = new List<SourceShape>();
        public HashSet<string> Consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public CandidateModel Model;

        public double MmPerUnit => Model?.Cal != null && Model.Cal.Factor > 1e-12 ? Model.Cal.Factor : 1.0;
        public double Mm(double srcUnits) => srcUnits * MmPerUnit;
        public double Src(double mm) => mm / MmPerUnit;

        public IEnumerable<SourceShape> Free => Shapes.Where(s => !Consumed.Contains(s.Id));
        public void Consume(SourceShape s) => Consumed.Add(s.Id);

        public static bool LayerHint(SourceShape s, params string[] words)
        {
            string layer = s.Layer ?? "";
            return words.Any(w => layer.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
        }
    }

    /// <summary>
    /// The shared, name-independent classifier (plan-ingestion.md §2): layer ⊕ shape ⊕ text +
    /// geometry heuristics decide what each source shape probably is, every verdict carries a
    /// confidence and is CONFIRMABLE in the dry-run review, ambiguous leftovers can be handed to
    /// the Phase-4 LLM via <see cref="AiAssist"/>, and whatever still resists classification is
    /// flagged for the user — never silently dropped.
    /// </summary>
    public static class IngestClassifier
    {
        /// <summary>AI-assist hook for ambiguous shapes (set by a Phase-4/vision integration; null =
        /// off). Receives the still-unclassified shapes, returns extra candidates. Suggestions are
        /// capped at confidence 0.6 and marked, so they always go through the dry-run review.</summary>
        public static Func<IReadOnlyList<SourceShape>, List<Candidate>> AiAssist;

        /// <summary>The shared core rules, in the order they claim shapes. Columns run before wall
        /// pairing so a small square's edges cannot be mistaken for a tiny wall pair.</summary>
        public static List<IIngestRule> DefaultRules() => new List<IIngestRule>
        {
            new DimensionRule(),
            new ColumnRule(),
            new DoorArcRule(),
            new WallPairRule(),
            new SingleLineWallRule(),
            new BlockRule(),
            new RoomTextRule(),
        };

        /// <summary>Classify source shapes into a candidate model. Modality rules (if any) run
        /// first, then the shared core, then <paramref name="postRules"/> (rules that ANALYZE the
        /// core's candidates — the Stage-24 adopter derives rooms/roles from the recovered
        /// walls), then the AI-assist hook on whatever is left; the remainder is kept in
        /// <see cref="CandidateModel.Unclassified"/>.</summary>
        public static CandidateModel Classify(List<SourceShape> shapes, Calibration cal,
                                              IEnumerable<IIngestRule> modalityRules = null,
                                              IEnumerable<IIngestRule> postRules = null)
        {
            var model = new CandidateModel { Cal = cal ?? new Calibration() };
            var ctx = new ClassifyContext { Shapes = shapes ?? new List<SourceShape>(), Model = model };

            foreach (IIngestRule rule in (modalityRules ?? Enumerable.Empty<IIngestRule>())
                         .Concat(DefaultRules())
                         .Concat(postRules ?? Enumerable.Empty<IIngestRule>()))
            {
                try { rule.Run(ctx); }
                catch { /* one broken heuristic must not sink the run — its shapes stay unclassified */ }
            }

            if (AiAssist != null)
            {
                List<SourceShape> left = ctx.Free.ToList();
                if (left.Count > 0)
                {
                    try
                    {
                        foreach (Candidate c in AiAssist(left) ?? new List<Candidate>())
                        {
                            c.Confidence = Math.Min(c.Confidence, 0.6);
                            c.Note = (c.Note + " · AI-assist — confirm in review").TrimStart(' ', '·');
                            model.Adopt(c);
                            foreach (string id in c.SourceIds)
                                ctx.Consumed.Add(id);
                        }
                    }
                    catch { /* AI assist is best-effort */ }
                }
            }

            model.Unclassified = ctx.Free.ToList();
            return model;
        }

        // ---- shared geometry bits ----

        internal struct Seg
        {
            public Point3d A, B;
            public string SrcId;
            public string Layer;
            public double Len => A.DistanceTo(B);
            public Vector3d Dir => (B - A).GetNormal();
        }

        internal static List<Seg> Segments(SourceShape s)
        {
            var segs = new List<Seg>();
            if (s.Kind != "line" && s.Kind != "polyline")
                return segs;
            int n = s.Pts.Count;
            int last = s.Closed && n >= 3 && s.Pts[0].DistanceTo(s.Pts[n - 1]) > 1e-6 ? n : n - 1;
            for (int i = 0; i < last; i++)
            {
                Point3d a = s.Pts[i], b = s.Pts[(i + 1) % n];
                if (a.DistanceTo(b) > 1e-6)
                    segs.Add(new Seg { A = a, B = b, SrcId = s.Id, Layer = s.Layer });
            }
            return segs;
        }

        internal static void Bounds(IList<Point3d> pts, out double w, out double h, out Point3d centre)
        {
            double nx = double.MaxValue, ny = double.MaxValue, xx = double.MinValue, xy = double.MinValue;
            foreach (Point3d p in pts)
            {
                if (p.X < nx) nx = p.X;
                if (p.X > xx) xx = p.X;
                if (p.Y < ny) ny = p.Y;
                if (p.Y > xy) xy = p.Y;
            }
            w = xx - nx;
            h = xy - ny;
            centre = new Point3d((nx + xx) / 2, (ny + xy) / 2, 0);
        }
    }

    /// <summary>Dimensions are calibration hints (CCCALIBRATE reads them), not buildable objects —
    /// consume them so they don't land in "unclassified", and count them for the listing.</summary>
    internal sealed class DimensionRule : IIngestRule
    {
        public string Name => "dimensions";
        public void Run(ClassifyContext ctx)
        {
            foreach (SourceShape s in ctx.Free.Where(s => s.Kind == "dimension").ToList())
            {
                ctx.Model.DimsRead++;
                ctx.Consume(s);
            }
        }
    }

    /// <summary>Filled squares/circles of column-ish size → column. Runs BEFORE wall pairing so a
    /// 300 mm square's parallel edges are not claimed as a 300 mm "wall".</summary>
    internal sealed class ColumnRule : IIngestRule
    {
        public string Name => "columns";
        public void Run(ClassifyContext ctx)
        {
            const double minMm = 150, maxMm = 1000;
            List<SourceShape> hatches = ctx.Free.Where(s => s.Kind == "hatch" && s.Filled).ToList();

            foreach (SourceShape s in ctx.Free.ToList())
            {
                bool round = s.Kind == "circle";
                double a, b;
                Point3d centre;
                if (round)
                {
                    a = b = s.Radius * 2;
                    centre = s.Center;
                }
                else if (s.Kind == "polyline" && s.Closed && s.Pts.Count >= 4 && s.Pts.Count <= 6)
                {
                    IngestClassifier.Bounds(s.Pts, out a, out b, out centre);
                }
                else
                {
                    continue;
                }

                double aMm = ctx.Mm(a), bMm = ctx.Mm(b);
                if (aMm < minMm || aMm > maxMm || bMm < minMm || bMm > maxMm)
                    continue;
                if (Math.Max(aMm, bMm) > 3.0 * Math.Min(aMm, bMm))
                    continue;

                double conf = 0.6;
                string why = round ? "small circle" : "small closed rectangle";
                if (ClassifyContext.LayerHint(s, "COL"))
                { conf += 0.2; why += ", column-ish layer"; }
                SourceShape fill = hatches.FirstOrDefault(h =>
                    Math.Abs(h.Anchor.X - centre.X) <= a && Math.Abs(h.Anchor.Y - centre.Y) <= b);
                if (fill != null || s.Filled)
                { conf += 0.1; why += ", filled"; }

                Candidate c = ctx.Model.Add(CandidateKind.Column);
                c.Center = centre;
                c.SizeA = a;
                c.SizeB = b;
                c.Round = round;
                c.Confidence = Math.Min(conf, 0.95);
                c.Note = why;
                c.SourceIds.Add(s.Id);
                ctx.Consume(s);
                if (fill != null)
                {
                    c.SourceIds.Add(fill.Id);
                    ctx.Consume(fill);
                    hatches.Remove(fill);
                }
            }
        }
    }

    /// <summary>A quarter-ish arc of door-leaf radius is a swing symbol → door opening at the arc's
    /// centre (the hinge). The host wall is found at build time; the chord endpoints ride along on
    /// the candidate so the build can tell which side of the hinge the opening extends.</summary>
    internal sealed class DoorArcRule : IIngestRule
    {
        public string Name => "door swings";
        public void Run(ClassifyContext ctx)
        {
            foreach (SourceShape s in ctx.Free.Where(s => s.Kind == "arc").ToList())
            {
                double rMm = ctx.Mm(s.Radius);
                if (s.SweepDeg < 60 || s.SweepDeg > 120 || rMm < 600 || rMm > 1500)
                    continue;

                double conf = 0.55;
                string why = $"door-swing arc (r {rMm:0} mm, {s.SweepDeg:0}°)";
                if (ClassifyContext.LayerHint(s, "DOOR"))
                { conf += 0.2; why += ", door-ish layer"; }

                Candidate c = ctx.Model.Add(CandidateKind.Opening);
                c.Family = "door";
                c.Center = s.Center;         // hinge
                c.Width = s.Radius;          // leaf width ≈ opening width
                c.Path = new List<Point3d>(s.Pts);   // chord endpoints (open/closed leaf tips)
                c.Confidence = Math.Min(conf, 0.95);
                c.Note = why;
                c.SourceIds.Add(s.Id);
                CenterlineNet.SetArcSwing(c, s);   // hinge + swing side for the build to orient the leaf
                ctx.Consume(s);
            }
        }
    }

    /// <summary>The workhorse: parallel segment pairs at a consistent wall-ish offset with real
    /// mutual overlap → wall(centerline, width). Greedy on overlap so each face line is claimed by
    /// its best partner once.</summary>
    internal sealed class WallPairRule : IIngestRule
    {
        public string Name => "wall pairs";

        private sealed class Pair
        {
            public IngestClassifier.Seg I, J;
            public int Ii, Ji;               // segment indexes (for the used[] bookkeeping)
            public double Gap, Overlap, T0, T1;
        }

        public void Run(ClassifyContext ctx)
        {
            const double minWallMm = 50, maxWallMm = 600;
            var owners = new List<SourceShape>();
            var segs = new List<IngestClassifier.Seg>();
            foreach (SourceShape s in ctx.Free)
            {
                List<IngestClassifier.Seg> ss = IngestClassifier.Segments(s)
                    .Where(g => ctx.Mm(g.Len) >= 80).ToList();
                if (ss.Count == 0)
                    continue;
                owners.Add(s);
                segs.AddRange(ss);
            }

            var pairs = new List<Pair>();
            for (int i = 0; i < segs.Count; i++)
                for (int j = i + 1; j < segs.Count; j++)
                {
                    IngestClassifier.Seg a = segs[i], b = segs[j];
                    if (Math.Abs(a.Dir.DotProduct(b.Dir)) < 0.9986)   // > ~3° apart
                        continue;

                    // Perpendicular gap: both of b's ends must sit at the same offset from a's line.
                    var n = new Vector3d(-a.Dir.Y, a.Dir.X, 0);
                    double d0 = (b.A - a.A).DotProduct(n), d1 = (b.B - a.A).DotProduct(n);
                    if (Math.Sign(d0) != Math.Sign(d1))
                        continue;
                    double gap = (Math.Abs(d0) + Math.Abs(d1)) / 2;
                    double gapMm = ctx.Mm(gap);
                    if (gapMm < minWallMm || gapMm > maxWallMm)
                        continue;
                    if (Math.Abs(Math.Abs(d0) - Math.Abs(d1)) > Math.Max(gap * 0.15, ctx.Src(20)))
                        continue;   // not a consistent offset — skew, not a wall pair

                    // Overlap along a's direction.
                    double tb0 = (b.A - a.A).DotProduct(a.Dir), tb1 = (b.B - a.A).DotProduct(a.Dir);
                    if (tb0 > tb1) { double t = tb0; tb0 = tb1; tb1 = t; }
                    double lo = Math.Max(0, tb0), hi = Math.Min(a.Len, tb1);
                    double overlap = hi - lo;
                    if (ctx.Mm(overlap) < Math.Max(400, 1.5 * gapMm))
                        continue;
                    if (overlap < 0.5 * Math.Min(a.Len, b.Len))
                        continue;

                    pairs.Add(new Pair { I = a, J = b, Ii = i, Ji = j, Gap = gap, Overlap = overlap,
                                         T0 = lo, T1 = hi });
                }

            var used = new bool[segs.Count];
            foreach (Pair p in pairs.OrderByDescending(p => p.Overlap))
            {
                if (used[p.Ii] || used[p.Ji])
                    continue;
                used[p.Ii] = used[p.Ji] = true;

                var n = new Vector3d(-p.I.Dir.Y, p.I.Dir.X, 0);
                double side = Math.Sign((p.J.A - p.I.A).DotProduct(n));
                Vector3d toMid = n * (side * p.Gap / 2);
                var c0 = p.I.A + p.I.Dir * p.T0 + toMid;
                var c1 = p.I.A + p.I.Dir * p.T1 + toMid;

                double widthMm = ctx.Mm(p.Gap);
                double conf = 0.7;
                string why = $"paired faces {widthMm:0} mm apart";
                bool wallLayer = p.I.Layer.IndexOf("WALL", StringComparison.OrdinalIgnoreCase) >= 0
                              || p.J.Layer.IndexOf("WALL", StringComparison.OrdinalIgnoreCase) >= 0;
                if (wallLayer)
                { conf += 0.15; why += ", wall-ish layer"; }
                double[] presets = { 100, 115, 150, 200, 230, 300 };
                if (presets.Any(w => Math.Abs(widthMm - w) <= 15))
                    conf += 0.05;

                string role = p.I.Layer.IndexOf("INT", StringComparison.OrdinalIgnoreCase) >= 0
                    ? "INT-WALLS"
                    : p.I.Layer.IndexOf("EXT", StringComparison.OrdinalIgnoreCase) >= 0
                        ? "EXT-WALLS"
                        : widthMm >= 180 ? "EXT-WALLS" : "INT-WALLS";

                Candidate c = ctx.Model.Add(CandidateKind.Wall);
                c.Path = new List<Point3d> { new Point3d(c0.X, c0.Y, 0), new Point3d(c1.X, c1.Y, 0) };
                c.Width = p.Gap;
                c.Role = role;
                c.Confidence = Math.Min(conf, 0.95);
                c.Note = why;
                c.SourceIds.Add(p.I.SrcId);
                if (p.J.SrcId != p.I.SrcId)
                    c.SourceIds.Add(p.J.SrcId);
            }

            // Consume a shape once most of its segments were claimed as wall faces; a shape whose
            // lines were only partly claimed stays visible for review rather than half-vanishing.
            foreach (SourceShape s in owners)
            {
                var idx = Enumerable.Range(0, segs.Count).Where(k => segs[k].SrcId == s.Id).ToList();
                if (idx.Count > 0 && idx.Count(k => used[k]) * 2 >= idx.Count)
                    ctx.Consume(s);
            }
        }
    }

    /// <summary>Single-line fallback (plan-ingestion.md §2 "single lines → wall centerlines"): a
    /// long lone line on a wall-hinting layer becomes a default-width wall centerline at LOW
    /// confidence — Stage 22's dedicated reader supersedes this with the real single-line rules.</summary>
    internal sealed class SingleLineWallRule : IIngestRule
    {
        public string Name => "single-line walls";
        public void Run(ClassifyContext ctx)
        {
            foreach (SourceShape s in ctx.Free.Where(s => s.Kind == "line" || s.Kind == "polyline").ToList())
            {
                if (!ClassifyContext.LayerHint(s, "WALL", "CENTER", "CNTR"))
                    continue;
                List<IngestClassifier.Seg> segs = IngestClassifier.Segments(s);
                if (segs.Count == 0 || ctx.Mm(segs.Sum(g => g.Len)) < 800)
                    continue;

                Candidate c = ctx.Model.Add(CandidateKind.Wall);
                c.Path = new List<Point3d>(s.Pts);
                c.Width = ctx.Src(Config.DefaultWallWidth);
                c.Role = "INT-WALLS";
                c.Confidence = 0.45;
                c.Note = "single line — centerline assumed, width defaulted (confirm in review)";
                c.SourceIds.Add(s.Id);
                ctx.Consume(s);
            }
        }
    }

    /// <summary>Blocks/symbols → Type-Catalog roles by NAME/LAYER keyword (never by exact block
    /// name), windows included. Unknown blocks stay unclassified — review, never guess.</summary>
    internal sealed class BlockRule : IIngestRule
    {
        public string Name => "blocks";

        private static readonly (string Word, string Role)[] RoleWords =
        {
            ("SOFA", "sofa"), ("COUCH", "sofa"),
            ("SINGLE_BED", "bed-single"), ("BED", "bed-double"),
            ("CHAIR", "chair"), ("DINING", "table"), ("TABLE", "table"),
            ("WARDROBE", "wardrobe"), ("CUPBOARD", "wardrobe"), ("CLOSET", "wardrobe"),
            ("TOILET", "wc"), ("WC", "wc"),
            ("BASIN", "washbasin"), ("SINK", "sink"),
            ("BATHTUB", "bathtub"), ("TUB", "bathtub"), ("SHOWER", "shower"),
            ("FRIDGE", "fridge"), ("REFRIG", "fridge"),
            ("STOVE", "stove"), ("COOK", "stove"), ("HOB", "stove"),
            ("CAR", "car"), ("TREE", "plant"), ("PLANT", "plant"),
        };

        public void Run(ClassifyContext ctx)
        {
            foreach (SourceShape s in ctx.Free.Where(s => s.Kind == "block").ToList())
            {
                string name = (s.Text ?? "").ToUpperInvariant();

                // Window/door symbol blocks are OPENINGS, not furniture.
                if (name.Contains("WIN") || name.Contains("GLAZ")
                    || ClassifyContext.LayerHint(s, "GLAZ", "WIN"))
                {
                    Candidate w = ctx.Model.Add(CandidateKind.Opening);
                    w.Family = "window";
                    w.Center = s.Anchor;
                    w.Width = ctx.Src(Config.WindowWidth);
                    w.Confidence = 0.5;
                    w.Note = $"window-ish block '{s.Text}' — width defaulted";
                    w.SourceIds.Add(s.Id);
                    ctx.Consume(s);
                    continue;
                }
                if (name.Contains("DOOR") || ClassifyContext.LayerHint(s, "DOOR"))
                {
                    Candidate d = ctx.Model.Add(CandidateKind.Opening);
                    d.Family = "door";
                    d.Center = s.Anchor;
                    d.Width = ctx.Src(Config.DoorWidth);
                    d.Confidence = 0.5;
                    d.Note = $"door-ish block '{s.Text}' — width defaulted";
                    d.SourceIds.Add(s.Id);
                    ctx.Consume(s);
                    continue;
                }

                (string Word, string Role) hit = RoleWords.FirstOrDefault(rw => name.Contains(rw.Word));
                if (hit.Role == null)
                    continue;   // unknown block — flagged for review, never guessed

                Candidate c = ctx.Model.Add(CandidateKind.Furniture);
                c.Role = hit.Role;
                c.Center = s.Anchor;
                c.Rotation = s.Rotation;
                c.Confidence = ClassifyContext.LayerHint(s, "FURN", "FIXT", "EQPM") ? 0.75 : 0.65;
                c.Note = $"block '{s.Text}' → catalog role '{hit.Role}'";
                c.SourceIds.Add(s.Id);
                ctx.Consume(s);
            }
        }
    }

    /// <summary>Room-name text → a room candidate seeded at the label. The boundary comes from the
    /// wall network at build time (Stage-9 tracing) unless a modality supplied one.</summary>
    internal sealed class RoomTextRule : IIngestRule
    {
        public string Name => "room labels";

        private static readonly (string Word, string Type)[] TypeWords =
        {
            ("MASTER", "master-bed"), ("BED", "bedroom"), ("LIVING", "living"), ("LOUNGE", "living"),
            ("DINING", "dining"), ("KITCHEN", "kitchen"),
            ("TOILET", "toilet"), ("BATH", "toilet"), ("WC", "toilet"), ("WASH", "toilet"),
            ("BALCONY", "balcony"), ("STUDY", "study"), ("STORE", "store"), ("OFFICE", "office"),
            ("CORRIDOR", "corridor"), ("PASSAGE", "corridor"), ("LOBBY", "corridor"), ("HALL", "corridor"),
        };

        /// <summary>Room-type key for a label text, or null when nothing matches. Shared with the
        /// single-line reader (Stage 22), which names loop-rooms from the same keyword map.</summary>
        internal static string Match(string text)
        {
            string t = (text ?? "").ToUpperInvariant();
            return TypeWords.FirstOrDefault(tw => t.Contains(tw.Word)).Type;
        }

        public void Run(ClassifyContext ctx)
        {
            foreach (SourceShape s in ctx.Free.Where(s => s.Kind == "text").ToList())
            {
                string type = Match(s.Text);
                if (type == null)
                    continue;   // other text (notes, titles) — review, don't guess

                Candidate c = ctx.Model.Add(CandidateKind.Room);
                c.Center = s.Anchor;          // seed
                c.Name = (s.Text ?? "").Trim();
                c.RoomType = type;
                c.Confidence = 0.7;
                c.Note = $"label '{c.Name}' reads as a {RoomTaxonomy.Display(type)} room";
                c.SourceIds.Add(s.Id);
                ctx.Consume(s);
            }
        }
    }
}
