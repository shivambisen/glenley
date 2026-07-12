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
            "  \"openings\":   [{\"x\":0,\"y\":0,\"width_px\":0,\"kind\":\"door\"," +
            "\"hinge_x\":0,\"hinge_y\":0,\"swing_x\":0,\"swing_y\":0}],\n" +
            "  \"columns\":    [{\"x\":0,\"y\":0,\"size_px\":0}],\n" +
            "  \"labels\":     [{\"x\":0,\"y\":0,\"text\":\"KITCHEN\"}],\n" +
            "  \"dimensions\": [{\"x1\":0,\"y1\":0,\"x2\":0,\"y2\":0,\"text\":\"27'-0\\\"\"," +
            "\"value_mm\":0}],\n" +
            "  \"furniture\":  [{\"x\":0,\"y\":0,\"role\":\"sofa\"}]\n" +
            "}\n" +
            "Rules:\n" +
            "- walls: the CENTERLINE of every wall as straight runs (merge collinear pieces, break " +
            "at corners). Include thickness_px where the double line is legible. Leave a GAP in the " +
            "centerline where a door or window interrupts the wall.\n" +
            "- openings: the centre of each door/window symbol and its clear width in pixels; kind " +
            "is \"door\" or \"window\". A door is drawn as a LEAF line + a quarter-circle SWING arc; a " +
            "window is a thin gap in the wall, often with a straight glazing line and a 'W' tick — " +
            "look hard for windows on EXTERIOR walls, they are easy to miss. For a door, also give " +
            "hinge_x/hinge_y (the pivot point where the leaf/arc meets the jamb) and swing_x/swing_y " +
            "(any point on the side the leaf OPENS INTO — the room the arc bulges toward). Omit " +
            "hinge/swing for windows or when unsure.\n" +
            "- labels: every room-name text, positioned at the text.\n" +
            "- dimensions: every printed dimension string — the two points it spans (pixels) and the " +
            "printed value VERBATIM in \"text\" (e.g. \"27'-0\\\"\", \"5'-4\\\"\", \"3.5m\"); also give " +
            "value_mm as your best millimetre conversion, but the tool re-parses \"text\" itself so " +
            "copy it exactly.\n" +
            "- furniture: recognizable symbols only, role one of: sofa, chair, table, bed-single, " +
            "bed-double, wardrobe, wc, washbasin, bathtub, shower, sink, fridge, stove, car, plant.\n" +
            "- Reconstruct only what is VISIBLE. Do not invent, complete, straighten or beautify " +
            "anything. If the image is not a floor plan, return {\"walls\":[]}.";

        // ---- parsed response ----

        internal sealed class AiWall { public double X1, Y1, X2, Y2, ThickPx; }
        internal sealed class AiOpening
        {
            public double X, Y, WidthPx;
            public string Kind = "door";
            public double HingeX, HingeY, SwingX, SwingY;
            public bool HasHinge, HasSwing;   // the vision read a swing well enough to orient the leaf
        }
        internal sealed class AiColumn { public double X, Y, SizePx; }
        internal sealed class AiLabel { public double X, Y; public string Text = ""; }
        internal sealed class AiDim
        {
            public double X1, Y1, X2, Y2, ValueMm;
            public string Text = "";   // the printed string, verbatim — re-parsed in code (feet-inches)

            /// <summary>The dimension's real length in mm: the DETERMINISTIC parse of the printed
            /// <see cref="Text"/> (feet-inches, metric) wins; the LLM's <see cref="ValueMm"/> is only
            /// the fallback when the text is absent/unparseable — never trust LLM arithmetic on feet.</summary>
            public double Mm() => Calibration.TryParseDistance(Text, out double mm) && mm > 0 ? mm : ValueMm;
        }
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

        /// <summary>Square every NEAR-AXIS traced wall in place (pixel coords). A hand-drawn
        /// "straight" stroke wobbles a few degrees, and the grid clustering alone cannot fix
        /// that: when the wobble exceeds the cluster tolerance the two endpoints land on
        /// DIFFERENT grid lines and the wall survives as a diagonal cutting through the room
        /// (field failure). A run within <paramref name="maxSkewDeg"/> of an axis is the
        /// drafter's straight line — set both ends' off-axis coordinate to their mean. Runs
        /// steeper than that are genuinely diagonal and are left alone (counted for the
        /// review note). Returns how many walls were squared.</summary>
        internal static int SquareWalls(PlanData data, out int diagonals, double maxSkewDeg = 10.0)
        {
            int squared = 0;
            diagonals = 0;
            foreach (AiWall w in data.Walls)
            {
                double dx = Math.Abs(w.X2 - w.X1), dy = Math.Abs(w.Y2 - w.Y1);
                if (dx < 1e-9 && dy < 1e-9)
                    continue;
                double skew = Math.Atan2(Math.Min(dx, dy), Math.Max(dx, dy)) * 180.0 / Math.PI;
                if (skew > maxSkewDeg)
                {
                    diagonals++;
                    continue;
                }
                if (dx >= dy)
                {
                    if (dy <= 1e-9) continue;              // already axis-parallel
                    double y = (w.Y1 + w.Y2) / 2.0;
                    w.Y1 = y; w.Y2 = y;
                }
                else
                {
                    if (dx <= 1e-9) continue;
                    double x = (w.X1 + w.X2) / 2.0;
                    w.X1 = x; w.X2 = x;
                }
                squared++;
            }
            return squared;
        }

        /// <summary>Snap every squared wall's ENDPOINTS onto the perpendicular walls they were
        /// drawn to meet (pixel coords, after <see cref="SquareWalls"/>). Hand-drawn corners and
        /// T-junctions land a few pixels short of — or past — the wall they belong on; the network
        /// only snaps nodes within ~1 px at plan scale, so an UNDERSHOOT leaves the corner open
        /// (the loop never closes, the room vanishes) and an OVERSHOOT leaves a stub whisker
        /// poking through the corner. Both are the same repair: move the endpoint onto the
        /// nearest perpendicular wall line within <paramref name="tolPx"/>. Diagonal walls are
        /// left untouched. Returns how many endpoints were moved.</summary>
        internal static int ExtendToMeet(PlanData data, double tolPx)
        {
            int moved = 0;
            var horiz = new List<AiWall>();
            var vert = new List<AiWall>();
            foreach (AiWall w in data.Walls)
            {
                double dx = Math.Abs(w.X2 - w.X1), dy = Math.Abs(w.Y2 - w.Y1);
                if (dy <= 1e-9 && dx > 1e-9) horiz.Add(w);
                else if (dx <= 1e-9 && dy > 1e-9) vert.Add(w);
            }

            foreach (AiWall w in horiz)
            {
                double y = w.Y1;
                double? s1 = SnapCoord(w.X1, y, vert, tolPx, vertical: true);
                double? s2 = SnapCoord(w.X2, y, vert, tolPx, vertical: true);
                if (s1 is double a && Math.Abs(a - w.X1) > 1e-9) { w.X1 = a; moved++; }
                if (s2 is double b && Math.Abs(b - w.X2) > 1e-9) { w.X2 = b; moved++; }
            }
            foreach (AiWall w in vert)
            {
                double x = w.X1;
                double? s1 = SnapCoord(w.Y1, x, horiz, tolPx, vertical: false);
                double? s2 = SnapCoord(w.Y2, x, horiz, tolPx, vertical: false);
                if (s1 is double a && Math.Abs(a - w.Y1) > 1e-9) { w.Y1 = a; moved++; }
                if (s2 is double b && Math.Abs(b - w.Y2) > 1e-9) { w.Y2 = b; moved++; }
            }
            return moved;
        }

        /// <summary>Cross-check the dimension-derived scale against the traced OUTER-WALL
        /// footprint. Wall runs trace reliably; dimension ENDPOINTS don't — a dim traced
        /// arrowhead-to-text instead of line-to-line reads short, inflating mm-per-px (field
        /// failure: the median came out 38.1 mm/px and staged the 27'x40' plan at double size).
        /// The largest printed dimension on each axis is the overall footprint label, so it must
        /// match the wall bounding box; when BOTH axes agree with each other but disagree with the
        /// estimate by more than 25%, the footprint wins. Returns true when corrected
        /// (<paramref name="note"/> says how); false otherwise (note = the verification line, or
        /// null when the plan has no usable dim pair to verify against).</summary>
        internal static bool VerifyScale(PlanData data, double estMmPerPx, out double corrected,
                                         out string note)
        {
            corrected = estMmPerPx;
            note = null;
            if (data.Walls.Count < 2 || estMmPerPx <= 0)
                return false;

            double minX = double.MaxValue, maxX = double.MinValue;
            double minY = double.MaxValue, maxY = double.MinValue;
            foreach (AiWall w in data.Walls)
            {
                minX = Math.Min(minX, Math.Min(w.X1, w.X2)); maxX = Math.Max(maxX, Math.Max(w.X1, w.X2));
                minY = Math.Min(minY, Math.Min(w.Y1, w.Y2)); maxY = Math.Max(maxY, Math.Max(w.Y1, w.Y2));
            }
            double spanX = maxX - minX, spanY = maxY - minY;
            if (spanX < 40 || spanY < 40)
                return false;

            double bigX = 0, bigY = 0;
            foreach (AiDim d in data.Dims)
            {
                double mm = d.Mm();
                if (mm <= 0)
                    continue;
                if (Math.Abs(d.X2 - d.X1) >= Math.Abs(d.Y2 - d.Y1)) bigX = Math.Max(bigX, mm);
                else bigY = Math.Max(bigY, mm);
            }
            if (bigX <= 0 || bigY <= 0)
                return false;

            double rx = bigX / spanX, ry = bigY / spanY;
            if (Math.Abs(rx - ry) > 0.15 * Math.Max(rx, ry))
                return false;   // the axes disagree — the largest dims are room spans, not the footprint

            double fp = (rx + ry) / 2.0;
            if (Math.Abs(fp - estMmPerPx) <= 0.25 * fp)
            {
                note = $"scale verified against the footprint (outer walls {spanX:0}x{spanY:0} px vs " +
                       $"largest printed dimensions {bigX:0}x{bigY:0} mm)";
                return false;
            }
            corrected = fp;
            note = $"SCALE CORRECTED: the dimension traces implied {estMmPerPx:0.###} mm/px, but the " +
                   $"outer walls span {spanX:0}x{spanY:0} px against the largest printed dimensions " +
                   $"{bigX:0}x{bigY:0} mm = {fp:0.###} mm/px — the footprint wins (dimension endpoint " +
                   "traces often run short)";
            return true;
        }

        /// <summary>Deterministic image↔model completeness check — the "compare the photo with
        /// the CAD" the user asked for, done with numbers instead of eyeballs: every room-ish
        /// label the vision read must end up INSIDE a staged room loop. One that doesn't marks an
        /// area whose walls never closed — the room silently vanished from the trace (field
        /// failure: several sketch rooms simply missing from the staged plan, discovered only by
        /// looking). Compass words, 'up', 'gate' and dimension strings are not rooms.</summary>
        internal static List<string> CoverageNotes(PlanData data, PxMap map, CandidateModel m)
        {
            var notes = new List<string>();
            List<List<Point3d>> roomPaths = m.Items
                .Where(c => c.Kind == CandidateKind.Room && c.Path.Count >= 3
                            && c.Status != CandidateStatus.Rejected)
                .Select(c => c.Path).ToList();
            var never = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "up", "dn", "down", "gate", "west", "east", "north", "south" };

            int expected = 0, enclosed = 0;
            var missing = new List<string>();
            foreach (AiLabel l in data.Labels)
            {
                string t = (l.Text ?? "").Trim();
                if (t.Length < 3 || never.Contains(t) || Calibration.TryParseDistance(t, out _))
                    continue;
                if (RoomTextRule.Match(t) == null && t.Length < 4)
                    continue;
                expected++;
                Point3d p = map.ToWorld(l.X, l.Y);
                if (roomPaths.Any(path => RoomGeometry.Contains(path, p)))
                    enclosed++;
                else
                    missing.Add($"'{t}' @({p.X:0},{p.Y:0})");
            }
            if (expected == 0)
                return notes;
            if (missing.Count == 0)
                notes.Add($"image coverage: all {expected} room label(s) sit inside a staged room loop");
            else
                notes.Add($"IMAGE COVERAGE: only {enclosed}/{expected} room label(s) are inside a " +
                          "staged room loop — the walls around the other(s) never closed, those " +
                          "rooms are MISSING: " + string.Join(", ", missing.Take(6)) +
                          " — draw the missing wall(s) there after building, then create_room");
            return notes;
        }

        /// <summary>The nearest perpendicular wall LINE within tol of coordinate <paramref name="c"/>
        /// (the endpoint's along-axis coordinate), provided the endpoint's cross coordinate
        /// <paramref name="cross"/> falls within that wall's span (± tol). Null = nothing near.</summary>
        private static double? SnapCoord(double c, double cross, List<AiWall> perp, double tolPx,
                                         bool vertical)
        {
            double? best = null;
            double bd = tolPx;
            foreach (AiWall p in perp)
            {
                double line = vertical ? p.X1 : p.Y1;
                double lo = vertical ? Math.Min(p.Y1, p.Y2) : Math.Min(p.X1, p.X2);
                double hi = vertical ? Math.Max(p.Y1, p.Y2) : Math.Max(p.X1, p.X2);
                if (cross < lo - tolPx || cross > hi + tolPx)
                    continue;
                double d = Math.Abs(line - c);
                if (d <= bd) { bd = d; best = line; }
            }
            return best;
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
            {
                var op = new AiOpening { X = Num(o, "x"), Y = Num(o, "y"),
                                         WidthPx = Num(o, "width_px"),
                                         Kind = Str(o, "kind", "door") };
                if (o["hinge_x"] != null && o["hinge_y"] != null)
                { op.HingeX = Num(o, "hinge_x"); op.HingeY = Num(o, "hinge_y"); op.HasHinge = true; }
                if (o["swing_x"] != null && o["swing_y"] != null)
                { op.SwingX = Num(o, "swing_x"); op.SwingY = Num(o, "swing_y"); op.HasSwing = true; }
                d.Openings.Add(op);
            }
            foreach (JsonObject o in Arr(root, "columns"))
                d.Columns.Add(new AiColumn { X = Num(o, "x"), Y = Num(o, "y"), SizePx = Num(o, "size_px") });
            foreach (JsonObject o in Arr(root, "labels"))
                d.Labels.Add(new AiLabel { X = Num(o, "x"), Y = Num(o, "y"), Text = Str(o, "text", "") });
            foreach (JsonObject o in Arr(root, "dimensions"))
                d.Dims.Add(new AiDim { X1 = Num(o, "x1"), Y1 = Num(o, "y1"),
                                       X2 = Num(o, "x2"), Y2 = Num(o, "y2"),
                                       ValueMm = Num(o, "value_mm"), Text = Str(o, "text", "") });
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

            /// <summary>Optional per-axis coordinate remaps applied AFTER the pixel→world transform:
            /// the Stage-23 dimension-driven rectifier installs these so that walls, labels, openings,
            /// columns and furniture all move onto the SAME rectilinear, printed-dimension grid (they
            /// share one map, so nothing drifts off the reshaped walls). Null = identity.</summary>
            public Func<double, double> RemapX, RemapY;

            public PxMap(Point3d basePt, double mmPerPx, double imageHpx)
            { Base = basePt; MmPerPx = mmPerPx; ImageHpx = imageHpx; }

            public Point3d ToWorld(double px, double py)
            {
                double x = Base.X + px * MmPerPx;
                double y = Base.Y + (ImageHpx - py) * MmPerPx;
                if (RemapX != null) x = RemapX(x);
                if (RemapY != null) y = RemapY(y);
                return new Point3d(x, y, 0);
            }
        }

        /// <summary>Robust scale (mm per pixel) from EVERY printed dimension: the median of each
        /// dimension's real-mm ÷ pixel-span. The median shrugs off one mislabelled or mis-traced
        /// dimension (the old "use the single longest" rule let one bad label poison the whole
        /// drawing). Returns false when nothing usable was read. <paramref name="agreeing"/>/<paramref
        /// name="total"/> report how many dimensions fell within 5% of the chosen scale.</summary>
        internal static bool EstimateScale(PlanData d, out double mmPerPx, out int agreeing, out int total)
        {
            mmPerPx = 0; agreeing = 0; total = 0;
            var ratios = new List<double>();
            foreach (AiDim dim in d.Dims)
            {
                double mm = dim.Mm();
                double span = Math.Sqrt((dim.X2 - dim.X1) * (dim.X2 - dim.X1)
                                        + (dim.Y2 - dim.Y1) * (dim.Y2 - dim.Y1));
                if (mm > 0 && span >= 1)
                    ratios.Add(mm / span);
            }
            if (ratios.Count == 0)
                return false;
            ratios.Sort();
            double med = ratios[ratios.Count / 2];   // median — robust to one bad label
            mmPerPx = med;
            total = ratios.Count;
            agreeing = ratios.Count(rr => Math.Abs(rr - med) <= med * 0.05);
            return med > 0;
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
                double mm = dim.Mm();   // feet-inches parsed in code, not trusted from the LLM
                if (mm <= 0)
                    continue;
                Point3d a = map.ToWorld(dim.X1, dim.Y1), b = map.ToWorld(dim.X2, dim.Y2);
                shapes.Add(new SourceShape
                {
                    Id = $"aid{++n}", Kind = "dimension", Layer = "AI-DIM",
                    Measurement = mm,            // world IS mm in the image flow
                    Text = dim.Text ?? "",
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
                bool isWindow = string.Equals(o.Kind, "window", StringComparison.OrdinalIgnoreCase);
                double widthMm = o.WidthPx > 0 ? o.WidthPx * map.MmPerPx
                    : (isWindow ? Config.WindowWidth : Config.DoorWidth);
                double near = Math.Max(ctx.Src(widthMm), ctx.Src(600));

                Candidate dup = ctx.Model.Items.FirstOrDefault(c => c.Kind == CandidateKind.Opening
                                                                    && c.Center.DistanceTo(p) <= near);
                if (dup != null)
                {
                    // The network's bridged gap and the AI symbol agree — confirmation, not a twin.
                    // The vision pass SAW the symbol, so its family wins over the gap's width guess
                    // (a bare gap the network guessed "door" is a window if the AI read a window).
                    dup.Confidence = Math.Min(0.9, dup.Confidence + 0.1);
                    if (dup.Family != (isWindow ? "window" : "door"))
                    {
                        dup.Family = isWindow ? "window" : "door";
                        dup.Note += $" · AI vision reads it as a {dup.Family}";
                    }
                    else
                    {
                        dup.Note += " · confirmed by AI vision";
                    }
                    if (!isWindow)
                        SetSwingHints(dup, o, map);
                    continue;
                }
                Candidate c2 = ctx.Model.Add(CandidateKind.Opening);
                c2.Family = isWindow ? "window" : "door";
                c2.Center = p;
                c2.Width = ctx.Src(widthMm);
                c2.Confidence = 0.6;
                c2.Note = "AI vision — confirm in review";
                if (!isWindow)
                    SetSwingHints(c2, o, map);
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

        /// <summary>Carry the vision pass's read of the door swing onto the candidate (in world mm),
        /// so the build can orient the leaf to match the drawing instead of guessing. The build still
        /// enforces the hard rule that a leaf opens INTO a room — the hint only disambiguates.</summary>
        private static void SetSwingHints(Candidate c, ImagePlan.AiOpening o, ImagePlan.PxMap map)
        {
            if (o.HasHinge)
                c.HingeHint = map.ToWorld(o.HingeX, o.HingeY);
            if (o.HasSwing)
                c.SwingHint = map.ToWorld(o.SwingX, o.SwingY);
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

        // ---- a SKEWED, hand-drawn-style plan for the dimension-driven rectifier ----

        internal const double SkewMmPerPx = 10.0;
        internal const double SkewHpx = 400.0;

        /// <summary>A deliberately wonky single room: the four exterior walls form a skewed
        /// quadrilateral (5750×3700 mm as drawn), but two printed dimensions say the room is really
        /// 6000×4000 mm. The rectifier must square it to a true 6000×4000 rectangle and carry the
        /// STORE label along so the room stays named. Exercises the whole "printed dims win" path.</summary>
        internal const string SkewJson = "{\n" +
            "  \"walls\": [\n" +
            "    {\"x1\":10,\"y1\":390,\"x2\":590,\"y2\":385},\n" +
            "    {\"x1\":590,\"y1\":385,\"x2\":585,\"y2\":15},\n" +
            "    {\"x1\":585,\"y1\":15,\"x2\":15,\"y2\":20},\n" +
            "    {\"x1\":15,\"y1\":20,\"x2\":10,\"y2\":390}\n" +
            "  ],\n" +
            "  \"labels\": [{\"x\":300,\"y\":200,\"text\":\"STORE\"}],\n" +
            "  \"dimensions\": [\n" +
            "    {\"x1\":10,\"y1\":395,\"x2\":590,\"y2\":395,\"text\":\"6000\",\"value_mm\":5750},\n" +
            "    {\"x1\":5,\"y1\":390,\"x2\":5,\"y2\":15,\"text\":\"4000\",\"value_mm\":3700}\n" +
            "  ]\n" +
            "}";
    }
}
