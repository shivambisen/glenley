using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Stage 23 — the image reader's deterministic half. The Phase-4 vision LLM only VECTORIZES:
    /// it returns wall centerlines, opening/column/furniture points, room labels and printed
    /// dimensions in raw IMAGE PIXELS (json, schema below). Everything after that is code:
    /// pixels map into real millimetres through the mandatory calibration, the centerlines run
    /// through the Stage-22 network rule (junctions, gap-bridging, loops→rooms, dimension
    /// verification — which doubles as the SCALE SANITY CHECK: a printed dimension that disagrees
    /// with the calibrated span is flagged in the dry-run), and the point classifications land as
    /// confidence-capped candidates the user confirms. Pure over pixels — headless-testable with
    /// canned responses; only the actual LLM call lives in the command.
    /// </summary>
    internal static class ImagePlan
    {
        /// <summary>What the vision model is asked for — JSON only, pixel coordinates, faithful.</summary>
        internal const string VisionPrompt =
            "You are reading ONE architectural floor-plan image (photo, scan or screenshot).\n" +
            "Extract the plan as JSON. All coordinates are IMAGE PIXELS: x to the right, y DOWN " +
            "from the top-left corner.\n" +
            "Return ONLY a JSON object (no prose, no markdown fences) with these arrays — omit " +
            "what the image does not show:\n" +
            "{\n" +
            "  \"walls\":      [{\"x1\":0,\"y1\":0,\"x2\":0,\"y2\":0,\"thickness_px\":0}],\n" +
            "  \"openings\":   [{\"x\":0,\"y\":0,\"width_px\":0,\"kind\":\"door\"}],\n" +
            "  \"columns\":    [{\"x\":0,\"y\":0,\"size_px\":0}],\n" +
            "  \"labels\":     [{\"x\":0,\"y\":0,\"text\":\"KITCHEN\"}],\n" +
            "  \"dimensions\": [{\"x1\":0,\"y1\":0,\"x2\":0,\"y2\":0,\"value_mm\":0}],\n" +
            "  \"furniture\":  [{\"x\":0,\"y\":0,\"role\":\"sofa\"}]\n" +
            "}\n" +
            "Rules:\n" +
            "- walls: the CENTERLINE of every wall as straight runs (merge collinear pieces, break " +
            "at corners). Include thickness_px where the double line is legible. Leave a GAP in the " +
            "centerline where a door or window interrupts the wall.\n" +
            "- openings: the centre of each door/window symbol and its clear width in pixels; kind " +
            "is \"door\" or \"window\".\n" +
            "- labels: every room-name text, positioned at the text.\n" +
            "- dimensions: every printed dimension string — the two points it spans (pixels) and " +
            "its printed value CONVERTED TO MILLIMETRES (3.5m -> 3500, 12'-6\" -> 3810).\n" +
            "- furniture: recognizable symbols only, role one of: sofa, chair, table, bed-single, " +
            "bed-double, wardrobe, wc, washbasin, bathtub, shower, sink, fridge, stove, car, plant.\n" +
            "- Reconstruct only what is VISIBLE. Do not invent, complete, straighten or beautify " +
            "anything. If the image is not a floor plan, return {\"walls\":[]}.";

        // ---- parsed response ----

        internal sealed class AiWall { public double X1, Y1, X2, Y2, ThickPx; }
        internal sealed class AiOpening { public double X, Y, WidthPx; public string Kind = "door"; }
        internal sealed class AiColumn { public double X, Y, SizePx; }
        internal sealed class AiLabel { public double X, Y; public string Text = ""; }
        internal sealed class AiDim { public double X1, Y1, X2, Y2, ValueMm; }
        internal sealed class AiFurniture { public double X, Y; public string Role = ""; }

        internal sealed class PlanData
        {
            public List<AiWall> Walls = new List<AiWall>();
            public List<AiOpening> Openings = new List<AiOpening>();
            public List<AiColumn> Columns = new List<AiColumn>();
            public List<AiLabel> Labels = new List<AiLabel>();
            public List<AiDim> Dims = new List<AiDim>();
            public List<AiFurniture> Furniture = new List<AiFurniture>();
        }

        /// <summary>Parse the vision reply — tolerant of markdown fences and prose around the
        /// JSON, FAIL CLOSED on anything that is not a plan (never guess a building out of noise).</summary>
        internal static PlanData Parse(string llmText)
        {
            if (string.IsNullOrWhiteSpace(llmText))
                throw new InvalidOperationException("the vision reply was empty");
            int start = llmText.IndexOf('{');
            int end = llmText.LastIndexOf('}');
            if (start < 0 || end <= start)
                throw new InvalidOperationException("the vision reply contained no JSON object");

            JsonObject root;
            try { root = JsonNode.Parse(llmText.Substring(start, end - start + 1)) as JsonObject; }
            catch (System.Exception ex)
            { throw new InvalidOperationException("the vision reply was not valid JSON: " + ex.Message); }
            if (root == null)
                throw new InvalidOperationException("the vision reply was not a JSON object");

            var d = new PlanData();
            foreach (JsonObject o in Arr(root, "walls"))
                d.Walls.Add(new AiWall { X1 = Num(o, "x1"), Y1 = Num(o, "y1"),
                                         X2 = Num(o, "x2"), Y2 = Num(o, "y2"),
                                         ThickPx = Num(o, "thickness_px") });
            foreach (JsonObject o in Arr(root, "openings"))
                d.Openings.Add(new AiOpening { X = Num(o, "x"), Y = Num(o, "y"),
                                               WidthPx = Num(o, "width_px"),
                                               Kind = Str(o, "kind", "door") });
            foreach (JsonObject o in Arr(root, "columns"))
                d.Columns.Add(new AiColumn { X = Num(o, "x"), Y = Num(o, "y"), SizePx = Num(o, "size_px") });
            foreach (JsonObject o in Arr(root, "labels"))
                d.Labels.Add(new AiLabel { X = Num(o, "x"), Y = Num(o, "y"), Text = Str(o, "text", "") });
            foreach (JsonObject o in Arr(root, "dimensions"))
                d.Dims.Add(new AiDim { X1 = Num(o, "x1"), Y1 = Num(o, "y1"),
                                       X2 = Num(o, "x2"), Y2 = Num(o, "y2"),
                                       ValueMm = Num(o, "value_mm") });
            foreach (JsonObject o in Arr(root, "furniture"))
                d.Furniture.Add(new AiFurniture { X = Num(o, "x"), Y = Num(o, "y"),
                                                  Role = Str(o, "role", "") });

            if (d.Walls.Count == 0 && d.Labels.Count == 0 && d.Dims.Count == 0)
                throw new InvalidOperationException(
                    "the vision model found no plan in the image (no walls, labels or dimensions)");
            return d;
        }

        private static IEnumerable<JsonObject> Arr(JsonObject root, string key)
            => root[key] is JsonArray a ? a.OfType<JsonObject>() : Enumerable.Empty<JsonObject>();

        private static double Num(JsonObject o, string key, double def = 0)
        {
            JsonNode n = o[key];
            if (n == null)
                return def;
            try { return n.GetValue<double>(); }
            catch
            {
                return double.TryParse(n.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture,
                                       out double v) ? v : def;
            }
        }

        private static string Str(JsonObject o, string key, string def)
            => o[key] is JsonNode n ? (n.ToString() ?? def) : def;

        // ---- pixel → world (real mm) ----

        /// <summary>The pixel→model transform: the underlay's base corner, the calibrated mm per
        /// pixel, and the image height (pixel y runs DOWN, model y runs UP). The image flow always
        /// normalizes the model to REAL MILLIMETRES (the underlay itself is rescaled to match), so
        /// world coordinates ARE mm and the session calibration is 1.</summary>
        internal sealed class PxMap
        {
            public Point3d Base;
            public double MmPerPx = 1;
            public double ImageHpx;

            public PxMap(Point3d basePt, double mmPerPx, double imageHpx)
            { Base = basePt; MmPerPx = mmPerPx; ImageHpx = imageHpx; }

            public Point3d ToWorld(double px, double py)
                => new Point3d(Base.X + px * MmPerPx, Base.Y + (ImageHpx - py) * MmPerPx, 0);
        }

        /// <summary>The vectorized plan as SourceShapes for the Stage-22 network rule: walls →
        /// centerlines, labels → text, printed dimensions → dimension shapes whose value the rule
        /// VERIFIES against the calibrated span (the scale sanity check).</summary>
        internal static List<SourceShape> ToShapes(PlanData d, PxMap map)
        {
            var shapes = new List<SourceShape>();
            int n = 0;
            foreach (AiWall w in d.Walls)
            {
                Point3d a = map.ToWorld(w.X1, w.Y1), b = map.ToWorld(w.X2, w.Y2);
                if (a.DistanceTo(b) < 1.0)
                    continue;
                shapes.Add(new SourceShape
                {
                    Id = $"aiw{++n}", Kind = "line", Layer = "AI-WALL",
                    Pts = { a, b },
                    Anchor = new Point3d((a.X + b.X) / 2, (a.Y + b.Y) / 2, 0),
                });
            }
            foreach (AiLabel l in d.Labels)
            {
                Point3d p = map.ToWorld(l.X, l.Y);
                shapes.Add(new SourceShape
                { Id = $"ail{++n}", Kind = "text", Layer = "AI-TXT", Text = l.Text ?? "",
                  Pts = { p }, Anchor = p });
            }
            foreach (AiDim dim in d.Dims)
            {
                if (dim.ValueMm <= 0)
                    continue;
                Point3d a = map.ToWorld(dim.X1, dim.Y1), b = map.ToWorld(dim.X2, dim.Y2);
                shapes.Add(new SourceShape
                {
                    Id = $"aid{++n}", Kind = "dimension", Layer = "AI-DIM",
                    Measurement = dim.ValueMm,   // world IS mm in the image flow
                    Pts = { a, b },
                    Anchor = new Point3d((a.X + b.X) / 2, (a.Y + b.Y) / 2, 0),
                });
            }
            return shapes;
        }
    }

    /// <summary>The image modality's second rule (runs right after the network rule): the vision
    /// model's POINT classifications — openings, columns, furniture — become confidence-capped
    /// candidates, and legible wall thicknesses override the network chains' default widths. An
    /// AI opening that coincides with a gap the network already bridged CONFIRMS that candidate
    /// instead of duplicating it.</summary>
    internal sealed class ImagePointsRule : IIngestRule
    {
        public string Name => "image points (AI vision)";

        private readonly ImagePlan.PlanData data;
        private readonly ImagePlan.PxMap map;

        public ImagePointsRule(ImagePlan.PlanData data, ImagePlan.PxMap map)
        {
            this.data = data;
            this.map = map;
        }

        public void Run(ClassifyContext ctx)
        {
            // Wall thicknesses read off the image → the matching network chain's width.
            foreach (ImagePlan.AiWall w in data.Walls.Where(w => w.ThickPx > 0))
            {
                double mm = w.ThickPx * map.MmPerPx;
                if (mm < 50 || mm > 600)
                    continue;
                Point3d midT = map.ToWorld((w.X1 + w.X2) / 2, (w.Y1 + w.Y2) / 2);
                Candidate best = null;
                double bestPerp = ctx.Src(300);
                foreach (Candidate c in ctx.Model.Items.Where(c => c.Kind == CandidateKind.Wall
                                                                   && c.Path.Count >= 2))
                {
                    WallBuilder.ClosestAlong(c.Path, midT, out _, out double perp);
                    if (perp < bestPerp) { bestPerp = perp; best = c; }
                }
                if (best != null)
                {
                    best.Width = ctx.Src(mm);
                    if (!best.Note.Contains("thickness read off the image"))
                        best.Note += $" · thickness read off the image ({mm:0} mm)";
                }
            }

            foreach (ImagePlan.AiOpening o in data.Openings)
            {
                Point3d p = map.ToWorld(o.X, o.Y);
                double widthMm = o.WidthPx > 0 ? o.WidthPx * map.MmPerPx
                    : (o.Kind == "window" ? Config.WindowWidth : Config.DoorWidth);
                double near = Math.Max(ctx.Src(widthMm), ctx.Src(600));

                Candidate dup = ctx.Model.Items.FirstOrDefault(c => c.Kind == CandidateKind.Opening
                                                                    && c.Center.DistanceTo(p) <= near);
                if (dup != null)
                {
                    // The network's bridged gap and the AI symbol agree — confirmation, not a twin.
                    dup.Confidence = Math.Min(0.9, dup.Confidence + 0.1);
                    dup.Note += " · confirmed by AI vision";
                    continue;
                }
                Candidate c2 = ctx.Model.Add(CandidateKind.Opening);
                c2.Family = string.Equals(o.Kind, "window", StringComparison.OrdinalIgnoreCase)
                    ? "window" : "door";
                c2.Center = p;
                c2.Width = ctx.Src(widthMm);
                c2.Confidence = 0.6;
                c2.Note = "AI vision — confirm in review";
            }

            foreach (ImagePlan.AiColumn col in data.Columns)
            {
                double mm = col.SizePx > 0 ? col.SizePx * map.MmPerPx : Config.ColumnSize;
                if (mm < 100 || mm > 1200)
                    mm = Config.ColumnSize;
                Candidate c = ctx.Model.Add(CandidateKind.Column);
                c.Center = map.ToWorld(col.X, col.Y);
                c.SizeA = c.SizeB = ctx.Src(mm);
                c.Confidence = 0.6;
                c.Note = "AI vision — confirm in review";
            }

            foreach (ImagePlan.AiFurniture f in data.Furniture.Where(f => !string.IsNullOrWhiteSpace(f.Role)))
            {
                Candidate c = ctx.Model.Add(CandidateKind.Furniture);
                c.Center = map.ToWorld(f.X, f.Y);
                c.Role = f.Role.Trim().ToLowerInvariant();
                c.Confidence = 0.5;
                c.Note = "AI vision — confirm in review";
            }
        }
    }

    /// <summary>A canned vision response (a 1200×1000 px two-room plan, 10 mm/px): CCIMAGETEST and
    /// the eval run the ENTIRE image pipeline — parse → map → network → points — without an API
    /// key or a real photo. The bottom wall carries a legible thickness; the internal wall has a
    /// 90 px door gap that the AI ALSO reports as a door (exercises the dedupe); the printed
    /// dimension matches the calibrated span exactly.</summary>
    internal static class ImageSample
    {
        internal const double MmPerPx = 10.0;
        internal const double ImageHpx = 1000.0;

        internal const string Json = "```json\n{\n" +
            "  \"walls\": [\n" +
            "    {\"x1\":100,\"y1\":100,\"x2\":1100,\"y2\":100},\n" +
            "    {\"x1\":1100,\"y1\":100,\"x2\":1100,\"y2\":900},\n" +
            "    {\"x1\":1100,\"y1\":900,\"x2\":100,\"y2\":900,\"thickness_px\":20},\n" +
            "    {\"x1\":100,\"y1\":900,\"x2\":100,\"y2\":100},\n" +
            "    {\"x1\":600,\"y1\":100,\"x2\":600,\"y2\":455},\n" +
            "    {\"x1\":600,\"y1\":545,\"x2\":600,\"y2\":900}\n" +
            "  ],\n" +
            "  \"openings\": [\n" +
            "    {\"x\":600,\"y\":500,\"width_px\":90,\"kind\":\"door\"},\n" +
            "    {\"x\":350,\"y\":100,\"width_px\":120,\"kind\":\"window\"}\n" +
            "  ],\n" +
            "  \"columns\": [{\"x\":600,\"y\":100,\"size_px\":30}],\n" +
            "  \"labels\": [\n" +
            "    {\"x\":350,\"y\":500,\"text\":\"KITCHEN\"},\n" +
            "    {\"x\":850,\"y\":500,\"text\":\"BEDROOM\"}\n" +
            "  ],\n" +
            "  \"dimensions\": [{\"x1\":100,\"y1\":900,\"x2\":1100,\"y2\":900,\"value_mm\":10000}],\n" +
            "  \"furniture\": [{\"x\":850,\"y\":300,\"role\":\"bed-double\"}]\n" +
            "}\n```";

        /// <summary>The same plan but the printed dimension CONTRADICTS the calibrated span
        /// (8000 mm printed vs 10000 mm measured) — the scale sanity check must flag it.</summary>
        internal static string BadScaleJson
            => Json.Replace("\"value_mm\":10000", "\"value_mm\":8000");
    }
}
