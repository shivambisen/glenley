using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Stage 22 — the single-line reader: every fed line/polyline is a wall CENTERLINE (the user
    /// explicitly selected them as the plan). One modality rule orchestrates the shared
    /// <see cref="CenterlineNet"/> machinery:
    ///
    ///   segments → split/snap → BRIDGE facing gaps (a gap in a centerline is a door/window, not
    ///   two walls) → planar faces → exterior/interior roles → collinear chains = wall candidates
    ///   (double line generated at build) → dimensions set thicknesses + VERIFY segment lengths
    ///   (reported in the dry-run, before anything builds) → enclosed loops = room candidates
    ///   (boundary inset by half of each bordering wall) named from the labels inside them →
    ///   gaps = opening candidates (a nearby swing arc/window block confirms the type).
    ///
    /// Pure geometry over <see cref="SourceShape"/>s — no database — so the whole reader is
    /// eval-testable headlessly. Runs BEFORE the shared core rules; whatever it does not claim
    /// (stray arcs, blocks, off-plan text) falls through to them.
    /// </summary>
    internal sealed class SingleLineNetworkRule : IIngestRule
    {
        public string Name => "single-line network";

        private readonly double extMm, intMm;   // default thicknesses by role, real mm

        public SingleLineNetworkRule(double exteriorMm, double interiorMm)
        {
            extMm = exteriorMm > 0 ? exteriorMm : Config.WallWidthPresets[0];
            intMm = interiorMm > 0 ? interiorMm : Config.WallWidthPresets[Config.WallWidthPresets.Length > 1 ? 1 : 0];
        }

        private const double SnapMm = 30.0;                          // node/junction snap
        /// <summary>Openable gap range — shared with the image modality's wall synthesizer so a
        /// hole it leaves for a door is exactly a hole this rule will bridge.</summary>
        internal const double MinGapMm = 500.0, MaxGapMm = 2600.0;
        private const double MinRoomAreaMm2 = 1.5e6;                 // 1.5 m²

        public void Run(ClassifyContext ctx)
        {
            double f = ctx.MmPerUnit;
            double snap = SnapMm / f;

            List<SourceShape> lineShapes = ctx.Free
                .Where(s => s.Kind == "line" || s.Kind == "polyline").ToList();
            var raw = new List<CenterlineNet.Seg>();
            foreach (SourceShape s in lineShapes)
                foreach (IngestClassifier.Seg g in IngestClassifier.Segments(s))
                    if (g.Len > snap * 2)
                        raw.Add(new CenterlineNet.Seg { A = g.A, B = g.B, Src = g.SrcId });
            if (raw.Count == 0)
                return;

            CenterlineNet.Net net = CenterlineNet.Build(raw, snap);
            if (net.Edges.Count == 0)
                return;
            List<int> bridges = CenterlineNet.BridgeGaps(net, MinGapMm / f, MaxGapMm / f);
            CenterlineNet.WalkFaces(net);

            // ---- collinear same-role chains → wall candidates ----
            List<CenterlineNet.Chain> chains =
                CenterlineNet.BuildChains(net, e => CenterlineNet.RoleOf(net, e));
            var chainCands = new List<Candidate>();
            foreach (CenterlineNet.Chain ch in chains)
            {
                string role = CenterlineNet.RoleOf(net, net.Edges[ch.Edges[0]]);
                Candidate c = ctx.Model.Add(CandidateKind.Wall);
                c.Path = ch.NodePath.Select(i => net.Nodes[i]).ToList();
                c.Role = role;
                c.Width = ctx.Src(role == "EXT-WALLS" ? extMm : intMm);
                c.Confidence = 0.85;
                int nBridged = ch.Edges.Count(ei => net.Edges[ei].Bridge);
                c.Note = "single-line centerline" +
                         (nBridged > 0 ? $", {nBridged} opening gap(s) bridged" : "");
                foreach (string src in ch.Edges.Select(ei => net.Edges[ei].Src).Distinct())
                    c.SourceIds.Add(src);
                chainCands.Add(c);
            }

            // ---- dimensions: thickness overrides + length verification (dry-run report) ----
            CenterlineNet.ApplyDimensions(ctx, ctx.Free.Where(s => s.Kind == "dimension").ToList(),
                                          chainCands, net, consume: true);

            // ---- enclosed loops → rooms, named from the labels inside them ----
            double minRoomArea = MinRoomAreaMm2 / (f * f);
            List<SourceShape> texts = ctx.Free.Where(s => s.Kind == "text").ToList();
            int unnamed = 0;
            foreach (CenterlineNet.Face face in net.Faces.Where(fc => fc.Signed > minRoomArea))
            {
                CenterlineNet.FacePolygon(net, face,
                    ei => net.Edges[ei].Chain >= 0 ? chainCands[net.Edges[ei].Chain].Width / 2 : 0,
                    out List<Point3d> poly, out List<double> halfW);
                if (poly.Count < 3)
                    continue;

                List<SourceShape> inside = texts
                    .Where(t => RoomGeometry.Contains(poly, t.Anchor)).ToList();
                SourceShape label =
                    inside.FirstOrDefault(t => RoomTextRule.Match(t.Text) != null)
                    ?? inside.FirstOrDefault();

                List<Point3d> inset = CenterlineNet.InsetLoop(poly, halfW, 1200.0 / f);
                Candidate c = ctx.Model.Add(CandidateKind.Room);
                c.Path = inset.Count >= 3 ? inset : poly;
                c.Center = label != null ? label.Anchor : RoomGeometry.Centroid(poly);
                c.Name = label != null ? (label.Text ?? "").Trim() : "";
                c.RoomType = label != null ? (RoomTextRule.Match(label.Text) ?? "") : "";
                c.Confidence = label != null ? 0.8 : 0.6;
                c.Note = "enclosed centerline loop" +
                         (label != null ? $", named by the '{c.Name}' label" : ", unnamed");
                if (inside.Count > 1)
                {
                    // Several room labels in ONE loop means the trace is missing the wall(s)
                    // that separate them — the loop has swallowed its neighbours (field case:
                    // the stair hall merged into a giant "Bed Room" that walled off the
                    // circulation). Flag it loudly instead of silently naming by the first.
                    string others = string.Join("', '", inside.Where(t => t != label)
                        .Take(3).Select(t => (t.Text ?? "").Trim()));
                    c.Confidence = Math.Min(c.Confidence, 0.5);
                    c.Note += $" — HOLDS {inside.Count} LABELS ('{c.Name}' + '{others}'): a " +
                              "dividing wall is probably missing from the trace; fix before building";
                    ctx.Model.Notes.Add($"MERGED LOOP: room '{c.Name}' contains {inside.Count} " +
                                        $"labels ('{c.Name}', '{others}') — a dividing wall is " +
                                        "probably missing; review before building");
                }
                foreach (string src in face.EdgeIdx.Select(ei => net.Edges[ei].Src).Distinct())
                    c.SourceIds.Add(src);
                if (label != null)
                {
                    c.SourceIds.Add(label.Id);
                    texts.Remove(label);
                    ctx.Consume(label);
                }
                else
                {
                    unnamed++;
                }
            }
            if (unnamed > 0)
                ctx.Model.Notes.Add($"{unnamed} enclosed loop(s) have no label inside — the room(s) " +
                                    "stay unnamed (fix in review or after build)");

            // ---- bridged gaps → opening candidates (symbol nearby confirms the type) ----
            foreach (int be in bridges)
            {
                CenterlineNet.Edge bridge = net.Edges[be];
                Point3d a = net.Nodes[bridge.A], b = net.Nodes[bridge.B];
                string role = bridge.Chain >= 0 && bridge.Chain < chainCands.Count
                    ? chainCands[bridge.Chain].Role
                    : CenterlineNet.RoleOf(net, bridge);
                CenterlineNet.GapOpening(ctx,
                    new Point3d((a.X + b.X) / 2, (a.Y + b.Y) / 2, 0),
                    a.DistanceTo(b), bridge.Src, role);
            }

            // The fed lines ARE the plan — all consumed (each survives inside some candidate).
            foreach (SourceShape s in lineShapes)
                ctx.Consume(s);
        }
    }

    /// <summary>The synthetic single-line 2BHK used by CCTRACETEST and the eval harness — ONE
    /// coordinate table so the drawn sample and the pure-shape sample never drift apart.
    /// Centerlines with three arced door gaps + one bare gap, four true dimensions, five labels.
    /// The Stage-24 adopter reuses the same table to generate its DOUBLE-line sample.</summary>
    internal static class SingleLineSample
    {
        // Centerlines (x1,y1,x2,y2), mm. Outer 9×7 m shell (the first four rows); y=4000 carries
        // three door gaps; x=6000 (kitchen wall) carries a bare gap.
        internal static readonly double[][] Lines =
        {
            new[] { 0.0, 0, 9000, 0 }, new[] { 9000.0, 0, 9000, 7000 },
            new[] { 9000.0, 7000, 0, 7000 }, new[] { 0.0, 7000, 0, 0 },
            new[] { 0.0, 4000, 1550, 4000 }, new[] { 2450.0, 4000, 4300, 4000 },
            new[] { 5200.0, 4000, 6800, 4000 }, new[] { 7700.0, 4000, 9000, 4000 },
            new[] { 4000.0, 4000, 4000, 7000 }, new[] { 5500.0, 4000, 5500, 7000 },
            new[] { 6000.0, 0, 6000, 1050 }, new[] { 6000.0, 1950, 6000, 3000 },
            new[] { 6000.0, 3000, 9000, 3000 },
        };

        /// <summary>How many leading <see cref="Lines"/> rows are the exterior shell.</summary>
        internal const int OuterLineCount = 4;

        // Door swings (cx,cy,r,startDeg,endDeg) at two of the gaps; the others stay bare.
        internal static readonly double[][] Arcs =
        {
            new[] { 2450.0, 4000, 900, 90, 180 },
            new[] { 7700.0, 4000, 900, 90, 180 },
        };

        internal static readonly (double X, double Y, string Text)[] Labels =
        {
            (2500, 2000, "LIVING"),
            (7500, 1500, "KITCHEN"),
            (2000, 5500, "BED ROOM"),
            (7200, 5500, "MASTER BED"),
            (4750, 5500, "TOILET"),
        };

        // Dimensions (x1,y1,x2,y2,locX,locY) — drawn true, so every one must verify.
        internal static readonly double[][] Dims =
        {
            new[] { 0.0, 0, 9000, 0, 4500, -800 },
            new[] { 0.0, 0, 0, 7000, -800, 3500 },
            new[] { 0.0, 7000, 4000, 7000, 2000, 7800 },
            new[] { 9000.0, 4000, 9000, 7000, 9800, 5500 },
        };

        /// <summary>The sample as pure SourceShapes (no database) — what the eval feeds.</summary>
        internal static List<SourceShape> Shapes(Point3d b)
        {
            var shapes = new List<SourceShape>();
            int n = 0;
            Point3d P(double x, double y) => new Point3d(b.X + x, b.Y + y, 0);

            foreach (double[] l in Lines)
                shapes.Add(new SourceShape
                {
                    Id = $"sl{++n}", Kind = "line", Layer = "P-SL",
                    Pts = { P(l[0], l[1]), P(l[2], l[3]) },
                    Anchor = P((l[0] + l[2]) / 2, (l[1] + l[3]) / 2),
                });
            foreach (double[] a in Arcs)
            {
                double a0 = a[3] * Math.PI / 180, a1 = a[4] * Math.PI / 180;
                shapes.Add(new SourceShape
                {
                    Id = $"sl{++n}", Kind = "arc", Layer = "P-DOOR",
                    Center = P(a[0], a[1]), Radius = a[2], SweepDeg = a[4] - a[3],
                    Pts = { P(a[0] + a[2] * Math.Cos(a0), a[1] + a[2] * Math.Sin(a0)),
                            P(a[0] + a[2] * Math.Cos(a1), a[1] + a[2] * Math.Sin(a1)) },
                    Anchor = P(a[0], a[1]),
                });
            }
            foreach ((double x, double y, string text) in Labels)
                shapes.Add(new SourceShape
                {
                    Id = $"sl{++n}", Kind = "text", Layer = "P-TXT", Text = text,
                    Pts = { P(x, y) }, Anchor = P(x, y),
                });
            foreach (double[] d in Dims)
            {
                Point3d p1 = P(d[0], d[1]), p2 = P(d[2], d[3]);
                shapes.Add(new SourceShape
                {
                    Id = $"sl{++n}", Kind = "dimension", Layer = "P-DIM",
                    Measurement = p1.DistanceTo(p2),
                    Pts = { p1, p2 }, Anchor = P(d[4], d[5]),
                });
            }
            return shapes;
        }
    }
}
