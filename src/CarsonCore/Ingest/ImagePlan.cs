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
            "  \"rooms\":      [{\"x1\":0,\"y1\":0,\"x2\":0,\"y2\":0,\"name\":\"BED ROOM\"," +
            "\"size_text\":\"9'-4\\\" x 10'-6\\\"\"}],\n" +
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
            "- rooms: EVERY named room/space as its axis-aligned floor rectangle x1,y1 (top-left) to " +
            "x2,y2 (bottom-right), hugging the inside faces of its walls. Copy the room's name and, " +
            "when a size is written in or by the room (e.g. \"9'-4\\\" x 10'-6\\\"\"), copy that size " +
            "string VERBATIM into size_text (the tool parses it itself). List every room even when " +
            "some of its walls are hard to trace — the rectangle is used to recover missed walls.\n" +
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

        internal sealed class AiWall
        {
            public double X1, Y1, X2, Y2, ThickPx;
            public bool Synth;   // drafted from a room box, not traced by the vision pass
        }

        /// <summary>A named room read as its floor rectangle plus the size string written in it —
        /// the sketch's own statement of what the room measures. The box recovers walls the trace
        /// missed; the parsed size becomes a rectifier constraint so the mentioned sizes WIN.</summary>
        internal sealed class AiRoom
        {
            public double X1, Y1, X2, Y2;
            public string Name = "", SizeText = "";

            /// <summary>The printed size parsed in code ("9'-4\" x 10'-6\"" → mm pair, wider px span
            /// first is NOT assumed — A maps to the box's x span, B to its y span only when both
            /// parse). False when no usable size was written.</summary>
            public bool TrySize(out double aMm, out double bMm)
                => TryParseSizePair(SizeText, out aMm, out bMm);
        }

        /// <summary>Parse a written room size "A x B" ("9'-4\" x 10'-6\"", "3.5m × 4m", "4000x3000")
        /// into two millimetre lengths — deterministically, via <see cref="Calibration.TryParseDistance"/>
        /// on each half; never the LLM's arithmetic.</summary>
        internal static bool TryParseSizePair(string text, out double aMm, out double bMm)
        {
            aMm = 0; bMm = 0;
            if (string.IsNullOrWhiteSpace(text))
                return false;
            string[] halves = text.Split(new[] { 'x', 'X', '×', '*' }, 2);
            if (halves.Length != 2)
                return false;
            return Calibration.TryParseDistance(halves[0].Trim(), out aMm) && aMm > 0
                   && Calibration.TryParseDistance(halves[1].Trim(), out bMm) && bMm > 0;
        }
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
            public List<AiRoom> Rooms = new List<AiRoom>();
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

        /// <summary>Every room name the vision read must survive as a label: a room box with no
        /// label inside it gains one at the box centre, so the network rule can NAME the loop and
        /// the coverage check counts the room (sketches write each name once, and the vision pass
        /// often reports it under rooms only).</summary>
        internal static int AdoptRoomLabels(PlanData data)
        {
            int added = 0;
            foreach (AiRoom r in data.Rooms)
            {
                string name = (r.Name ?? "").Trim();
                if (name.Length < 3)
                    continue;
                bool have = data.Labels.Any(l => !string.IsNullOrWhiteSpace(l.Text)
                                                 && l.X >= r.X1 && l.X <= r.X2
                                                 && l.Y >= r.Y1 && l.Y <= r.Y2);
                if (have)
                    continue;
                data.Labels.Add(new AiLabel { X = (r.X1 + r.X2) / 2, Y = (r.Y1 + r.Y2) / 2,
                                              Text = name });
                added++;
            }
            return added;
        }

        /// <summary>Draft the wall runs the vision trace MISSED from the room boxes (pixel coords,
        /// after <see cref="SquareWalls"/>/<see cref="ExtendToMeet"/>). The field failure this
        /// repairs: a busy hand-drawn photo defeats the wall trace, whole rooms never close, and
        /// the staged plan comes out "completely different" from the sketch — yet the sketch
        /// STATES every room as a name + extent (+ written size). So each box edge becomes a wall
        /// claim, the claims are deduped against the traced walls (interval subtraction along the
        /// shared grid line — "draw every wall mentioned, then drop the ones already there"), a
        /// door-sized hole adjacent to traced wall is left OPEN for the network's gap-bridge, and
        /// only the genuinely missing runs are added, flagged <see cref="AiWall.Synth"/> so review
        /// sees them at reduced confidence. Returns how many runs were drafted.</summary>
        internal static int SynthesizeWalls(PlanData data, double tolPx, double minOpenPx,
                                            double maxOpenPx, double boxSnapPx, out int teesClosed)
        {
            int drafted = SynthAxis(data, vertical: true, tolPx, minOpenPx, maxOpenPx, boxSnapPx)
                        + SynthAxis(data, vertical: false, tolPx, minOpenPx, maxOpenPx, boxSnapPx);
            teesClosed = drafted > 0 ? CloseSynthTees(data, tolPx, maxOpenPx) : 0;
            return drafted;
        }

        /// <summary>Connect every drafted wall's endpoints into the perpendicular wall they meet.
        /// The network splits T-touches and snaps nodes, so an endpoint ON material is fine — but
        /// an endpoint landing in a door HOLE of the perpendicular run is not: the gap-bridge
        /// refuses ends that are junctions (both hole ends must stay plain), so the tee would
        /// dangle and the face walk would leak the two rooms into one. The repair is to CLOSE
        /// that hole with a drafted run — the door is not lost, it survives as the AI-read
        /// opening candidate on the now-continuous wall. An endpoint just past the end of the
        /// perpendicular run gets a short extension instead. Returns how many holes/extensions
        /// were closed.</summary>
        private static int CloseSynthTees(PlanData data, double tol, double maxOpen)
        {
            int closed = 0;
            foreach (AiWall w in data.Walls.Where(x => x.Synth).ToList())
            {
                bool horiz = Math.Abs(w.Y2 - w.Y1) <= 1e-9 && Math.Abs(w.X2 - w.X1) > 1e-9;
                bool vert = Math.Abs(w.X2 - w.X1) <= 1e-9 && Math.Abs(w.Y2 - w.Y1) > 1e-9;
                if (!horiz && !vert)
                    continue;
                for (int end = 0; end < 2; end++)
                {
                    double ex = end == 0 ? w.X1 : w.X2;
                    double ey = end == 0 ? w.Y1 : w.Y2;
                    double lineCoord = horiz ? ex : ey;   // where the perpendicular line should be

                    // The nearest perpendicular wall line within tol, then everything on it.
                    double lineC = double.NaN, bd = tol;
                    foreach (AiWall p in data.Walls)
                    {
                        if (ReferenceEquals(p, w) || !IsPerp(p, horiz))
                            continue;
                        double c = horiz ? p.X1 : p.Y1;
                        double d = Math.Abs(c - lineCoord);
                        if (d <= bd) { bd = d; lineC = c; }
                    }
                    if (double.IsNaN(lineC))
                        continue;   // nothing to meet — review will show the open end
                    var spans = new List<(double Lo, double Hi)>();
                    foreach (AiWall p in data.Walls)
                    {
                        if (ReferenceEquals(p, w) || !IsPerp(p, horiz)
                            || Math.Abs((horiz ? p.X1 : p.Y1) - lineC) > tol)
                            continue;
                        spans.Add(horiz ? (Math.Min(p.Y1, p.Y2), Math.Max(p.Y1, p.Y2))
                                        : (Math.Min(p.X1, p.X2), Math.Max(p.X1, p.X2)));
                    }
                    spans = UnionSpans(spans);

                    // Straighten the endpoint onto the line (moves it along the wall's own axis).
                    if (horiz) { if (end == 0) w.X1 = lineC; else w.X2 = lineC; }
                    else { if (end == 0) w.Y1 = lineC; else w.Y2 = lineC; }

                    double along = horiz ? ey : ex;
                    if (spans.Any(s => along >= s.Lo - 1e-6 && along <= s.Hi + 1e-6))
                        continue;   // lands ON material — the network's T-split connects it
                    double belowHi = double.NaN, aboveLo = double.NaN;
                    foreach ((double lo, double hi) in spans)
                    {
                        if (hi <= along && (double.IsNaN(belowHi) || hi > belowHi)) belowHi = hi;
                        if (lo >= along && (double.IsNaN(aboveLo) || lo < aboveLo)) aboveLo = lo;
                    }
                    double fillLo = double.NaN, fillHi = double.NaN;
                    if (!double.IsNaN(belowHi) && !double.IsNaN(aboveLo))
                    { fillLo = belowHi; fillHi = aboveLo; }              // a hole — close it whole
                    else if (!double.IsNaN(belowHi) && along - belowHi <= maxOpen)
                    { fillLo = belowHi; fillHi = along; }                // just past the run's end
                    else if (!double.IsNaN(aboveLo) && aboveLo - along <= maxOpen)
                    { fillLo = along; fillHi = aboveLo; }
                    if (double.IsNaN(fillLo) || fillHi - fillLo < 1e-6)
                        continue;
                    data.Walls.Add(horiz
                        ? new AiWall { X1 = lineC, Y1 = fillLo, X2 = lineC, Y2 = fillHi, Synth = true }
                        : new AiWall { X1 = fillLo, Y1 = lineC, X2 = fillHi, Y2 = lineC, Synth = true });
                    closed++;
                }
            }
            return closed;
        }

        /// <summary>Is <paramref name="p"/> axis-parallel and PERPENDICULAR to a wall whose own
        /// orientation is <paramref name="horiz"/>?</summary>
        private static bool IsPerp(AiWall p, bool horiz)
        {
            bool pv = Math.Abs(p.X2 - p.X1) <= 1e-9 && Math.Abs(p.Y2 - p.Y1) > 1e-9;
            bool ph = Math.Abs(p.Y2 - p.Y1) <= 1e-9 && Math.Abs(p.X2 - p.X1) > 1e-9;
            return horiz ? pv : ph;
        }

        /// <summary>One wall claim on a grid line: a traced run or a room-box edge (Room set;
        /// FirstEdge = the box's low-coordinate edge, for writing the snapped line back;
        /// Snapped = the edge landed on a traced wall line and must not move again).</summary>
        private sealed class LineClaim
        {
            public double C, Lo, Hi;
            public bool Traced;
            public AiRoom Room;
            public bool FirstEdge;
            public bool Snapped;
        }

        private static int SynthAxis(PlanData data, bool vertical, double tol, double minOpen,
                                     double maxOpen, double boxSnap)
        {
            var claims = new List<LineClaim>();
            foreach (AiWall w in data.Walls)
            {
                double dx = Math.Abs(w.X2 - w.X1), dy = Math.Abs(w.Y2 - w.Y1);
                if (vertical && dx <= 1e-9 && dy > 1e-9)
                    claims.Add(new LineClaim { C = w.X1, Lo = Math.Min(w.Y1, w.Y2),
                                               Hi = Math.Max(w.Y1, w.Y2), Traced = true });
                else if (!vertical && dy <= 1e-9 && dx > 1e-9)
                    claims.Add(new LineClaim { C = w.Y1, Lo = Math.Min(w.X1, w.X2),
                                               Hi = Math.Max(w.X1, w.X2), Traced = true });
            }
            foreach (AiRoom r in data.Rooms)
            {
                if (r.X2 - r.X1 < 2 * tol || r.Y2 - r.Y1 < 2 * tol)
                    continue;   // a degenerate box is a bad read, not a room
                if (vertical)
                {
                    claims.Add(new LineClaim { C = r.X1, Lo = r.Y1, Hi = r.Y2, Room = r, FirstEdge = true });
                    claims.Add(new LineClaim { C = r.X2, Lo = r.Y1, Hi = r.Y2, Room = r });
                }
                else
                {
                    claims.Add(new LineClaim { C = r.Y1, Lo = r.X1, Hi = r.X2, Room = r, FirstEdge = true });
                    claims.Add(new LineClaim { C = r.Y2, Lo = r.X1, Hi = r.X2, Room = r });
                }
            }
            if (claims.Count == 0)
                return 0;

            // A box hugs the room's INSIDE faces (or the label's text extents), so its edge sits
            // HUNDREDS of mm off the wall line the trace found — snap box edges onto the nearest
            // traced line BEFORE clustering, or the same wall splits into two parallel lines and
            // fences a sliver room the sketch never had (field failure: a 1.2 m² "kitchen"). The
            // snap reach is boxSnap (≈500 mm real), but never more than 30% of the room's own
            // span on this axis, so a genuinely narrow room cannot be collapsed by the snap.
            double CapOf(LineClaim c) => Math.Min(boxSnap,
                0.3 * (vertical ? c.Room.X2 - c.Room.X1 : c.Room.Y2 - c.Room.Y1));

            List<LineClaim> tracedAll = claims.Where(c => c.Traced).ToList();
            foreach (LineClaim bc in claims.Where(c => c.Room != null))
            {
                double best = double.NaN, bd = CapOf(bc);
                foreach (LineClaim t in tracedAll)
                {
                    double d = Math.Abs(t.C - bc.C);
                    if (d <= bd) { bd = d; best = t.C; }
                }
                if (!double.IsNaN(best)) { bc.C = best; bc.Snapped = true; }
            }

            // Merge near-coincident BOX edges: two rooms' SHARED wall is often read twice, a few
            // hundred mm apart — drafting both walls builds the overlapping double wall the field
            // user saw. A group containing a traced-snapped edge collapses onto that wall line;
            // a free group collapses onto its mean.
            List<LineClaim> boxes = claims.Where(c => c.Room != null).OrderBy(c => c.C).ToList();
            int gi = 0;
            while (gi < boxes.Count)
            {
                int gj = gi + 1;
                while (gj < boxes.Count
                       && boxes[gj].C - boxes[gj - 1].C
                          <= Math.Min(CapOf(boxes[gj]), CapOf(boxes[gj - 1])))
                    gj++;
                List<LineClaim> grp = boxes.GetRange(gi, gj - gi);
                gi = gj;
                if (grp.Count < 2)
                    continue;
                LineClaim anchor = grp.FirstOrDefault(c => c.Snapped);
                double target = anchor != null ? anchor.C : grp.Average(c => c.C);
                foreach (LineClaim c in grp.Where(c => !c.Snapped))
                    c.C = target;
            }

            claims.Sort((a, b) => a.C.CompareTo(b.C));
            int drafted = 0;
            int i = 0;
            while (i < claims.Count)
            {
                int j = i + 1;
                while (j < claims.Count && claims[j].C - claims[j - 1].C <= tol)
                    j++;
                List<LineClaim> line = claims.GetRange(i, j - i);
                i = j;

                List<LineClaim> traced = line.Where(c => c.Traced).ToList();
                double rep = traced.Count > 0 ? traced.Average(c => c.C) : line.Average(c => c.C);
                foreach (LineClaim bc in line.Where(c => c.Room != null))
                {
                    // The box rides the wall grid from here on — the rectifier's room-size
                    // constraints need edges that ARE grid lines.
                    if (vertical) { if (bc.FirstEdge) bc.Room.X1 = rep; else bc.Room.X2 = rep; }
                    else { if (bc.FirstEdge) bc.Room.Y1 = rep; else bc.Room.Y2 = rep; }
                }

                List<(double Lo, double Hi)> boxIv =
                    UnionSpans(line.Where(c => c.Room != null).Select(c => (c.Lo, c.Hi)));
                if (boxIv.Count == 0)
                    continue;
                List<(double Lo, double Hi)> cover = UnionSpans(traced.Select(c => (c.Lo, c.Hi)));
                foreach ((double lo, double hi) in SubtractSpans(boxIv, cover))
                {
                    double len = hi - lo;
                    if (len < tol / 2)
                        continue;   // junction noise where box meets trace
                    bool besideTrace = cover.Any(cv => Math.Abs(cv.Hi - lo) <= tol)
                                       || cover.Any(cv => Math.Abs(cv.Lo - hi) <= tol);
                    if (besideTrace && len >= minOpen && len <= maxOpen)
                        continue;   // a door/window hole in a traced wall — the network bridges it
                    // A run that SHADOWS a traced wall on a parallel line just beyond the snap
                    // reach is still that wall (no real room is that narrow) — drafting it would
                    // fence a sliver room between the pair. Suppress it; if a room really never
                    // closes here, the coverage note names it.
                    double dup = boxSnap * 1.2;
                    bool shadowed = tracedAll.Any(t =>
                    {
                        double d = Math.Abs(t.C - rep);
                        if (d <= tol || d > dup)
                            return false;
                        return Math.Min(hi, t.Hi) - Math.Max(lo, t.Lo) >= 0.6 * len;
                    });
                    if (shadowed)
                        continue;
                    if (vertical)
                        data.Walls.Add(new AiWall { X1 = rep, Y1 = lo, X2 = rep, Y2 = hi, Synth = true });
                    else
                        data.Walls.Add(new AiWall { X1 = lo, Y1 = rep, X2 = hi, Y2 = rep, Synth = true });
                    drafted++;
                }
            }
            return drafted;
        }

        /// <summary>Merge overlapping 1-D spans (sorted result).</summary>
        private static List<(double Lo, double Hi)> UnionSpans(IEnumerable<(double Lo, double Hi)> spans)
        {
            List<(double Lo, double Hi)> s = spans.Where(v => v.Hi > v.Lo).OrderBy(v => v.Lo).ToList();
            var merged = new List<(double Lo, double Hi)>();
            foreach ((double Lo, double Hi) v in s)
            {
                if (merged.Count > 0 && v.Lo <= merged[merged.Count - 1].Hi)
                {
                    (double lo, double hi) = merged[merged.Count - 1];
                    if (v.Hi > hi)
                        merged[merged.Count - 1] = (lo, v.Hi);
                }
                else
                {
                    merged.Add(v);
                }
            }
            return merged;
        }

        /// <summary>The parts of <paramref name="spans"/> not covered by <paramref name="cover"/>
        /// (both sorted, non-overlapping — i.e. <see cref="UnionSpans"/> output).</summary>
        private static List<(double Lo, double Hi)> SubtractSpans(
            List<(double Lo, double Hi)> spans, List<(double Lo, double Hi)> cover)
        {
            var gaps = new List<(double Lo, double Hi)>();
            foreach ((double Lo, double Hi) s in spans)
            {
                double at = s.Lo;
                foreach ((double Lo, double Hi) c in cover)
                {
                    if (c.Hi <= at || c.Lo >= s.Hi)
                        continue;
                    if (c.Lo > at)
                        gaps.Add((at, c.Lo));
                    at = Math.Max(at, c.Hi);
                    if (at >= s.Hi)
                        break;
                }
                if (at < s.Hi)
                    gaps.Add((at, s.Hi));
            }
            return gaps;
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
            foreach (JsonObject o in Arr(root, "rooms"))
            {
                var rm = new AiRoom { X1 = Num(o, "x1"), Y1 = Num(o, "y1"),
                                      X2 = Num(o, "x2"), Y2 = Num(o, "y2"),
                                      Name = Str(o, "name", ""), SizeText = Str(o, "size_text", "") };
                if (rm.X2 < rm.X1) { double t = rm.X1; rm.X1 = rm.X2; rm.X2 = t; }
                if (rm.Y2 < rm.Y1) { double t = rm.Y1; rm.Y1 = rm.Y2; rm.Y2 = t; }
                d.Rooms.Add(rm);
            }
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

            if (d.Walls.Count == 0 && d.Rooms.Count == 0 && d.Labels.Count == 0 && d.Dims.Count == 0)
                throw new InvalidOperationException(
                    "the vision model found no plan in the image (no walls, rooms, labels or dimensions)");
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

        /// <summary>Robust scale (mm per pixel) from EVERY printed dimension AND every written room
        /// size against its box span: the median of all the real-mm ÷ pixel-span ratios. The median
        /// shrugs off one mislabelled or mis-traced dimension (the old "use the single longest" rule
        /// let one bad label poison the whole drawing), and the room-size ratios anchor better than
        /// dimension traces (a box span is wall-to-wall by construction; a dim trace often runs
        /// arrowhead-to-text). Returns false when nothing usable was read. <paramref
        /// name="agreeing"/>/<paramref name="total"/> report how many fell within 5% of the median.</summary>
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
            foreach (AiRoom rm in d.Rooms)
            {
                if (!rm.TrySize(out double aMm, out double bMm))
                    continue;
                double wPx = rm.X2 - rm.X1, hPx = rm.Y2 - rm.Y1;
                // "A x B" is usually written x-by-y; trust the box aspect when it clearly disagrees.
                if ((aMm >= bMm) != (wPx >= hPx))
                { double t = aMm; aMm = bMm; bMm = t; }
                if (wPx >= 10)
                    ratios.Add(aMm / wPx);
                if (hPx >= 10)
                    ratios.Add(bMm / hPx);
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
                    // Synth runs keep a distinct id prefix so the point rule can find the wall
                    // candidates that contain them and mark them for review.
                    Id = w.Synth ? $"aiws{++n}" : $"aiw{++n}",
                    Kind = "line", Layer = "AI-WALL",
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

            // Walls that include a run DRAFTED from a room box were never traced in the image —
            // they must not ride the network's traced-centerline confidence into the build.
            foreach (Candidate c in ctx.Model.Items.Where(c => c.Kind == CandidateKind.Wall
                         && c.SourceIds.Any(id => id.StartsWith("aiws", StringComparison.Ordinal))))
            {
                c.Confidence = Math.Min(c.Confidence, 0.65);
                if (!c.Note.Contains("drafted from the room box"))
                    c.Note += " · includes run(s) drafted from the room box the vision read, not " +
                              "traced — confirm in review";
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

        // ---- an UNDER-TRACED plan whose room boxes must recover the missing wall ----

        internal const double RoomsMmPerPx = 10.0;
        internal const double RoomsHpx = 800.0;

        /// <summary>The field failure in miniature (a busy sketch defeats the wall trace): the
        /// vision pass traced the shell and one interior wall (with a 900 mm door hole) but MISSED
        /// the wall between BED ROOM and KITCHEN — yet it read all three room boxes with their
        /// written sizes. The synthesizer must draft exactly the missing run (never re-draw the
        /// walls that exist, never fill the door hole), the written sizes must pull the interior
        /// wall from its sloppily-traced x=520 onto the true 4000 mm grid line, and KITCHEN —
        /// named only by its room box — must still come out a named room.</summary>
        internal const string RoomsJson = "{\n" +
            "  \"walls\": [\n" +
            "    {\"x1\":100,\"y1\":100,\"x2\":900,\"y2\":100},\n" +
            "    {\"x1\":900,\"y1\":100,\"x2\":900,\"y2\":700},\n" +
            "    {\"x1\":900,\"y1\":700,\"x2\":100,\"y2\":700},\n" +
            "    {\"x1\":100,\"y1\":700,\"x2\":100,\"y2\":100},\n" +
            "    {\"x1\":520,\"y1\":100,\"x2\":520,\"y2\":380},\n" +
            "    {\"x1\":520,\"y1\":470,\"x2\":520,\"y2\":700}\n" +
            "  ],\n" +
            "  \"rooms\": [\n" +
            "    {\"x1\":100,\"y1\":100,\"x2\":520,\"y2\":700,\"name\":\"LIVING\"," +
            "\"size_text\":\"4000 x 6000\"},\n" +
            "    {\"x1\":520,\"y1\":100,\"x2\":900,\"y2\":400,\"name\":\"BED ROOM\"," +
            "\"size_text\":\"4000 x 3000\"},\n" +
            "    {\"x1\":520,\"y1\":400,\"x2\":900,\"y2\":700,\"name\":\"KITCHEN\"," +
            "\"size_text\":\"4000 x 3000\"}\n" +
            "  ],\n" +
            "  \"openings\": [{\"x\":520,\"y\":425,\"width_px\":90,\"kind\":\"door\"}],\n" +
            "  \"labels\": [\n" +
            "    {\"x\":300,\"y\":400,\"text\":\"LIVING\"},\n" +
            "    {\"x\":700,\"y\":250,\"text\":\"BED ROOM\"}\n" +
            "  ],\n" +
            "  \"dimensions\": [{\"x1\":100,\"y1\":700,\"x2\":900,\"y2\":700,\"text\":\"8000\"," +
            "\"value_mm\":8000}]\n" +
            "}";
    }
}
