using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Stage 22 — the single-line reader: every fed line/polyline is a wall CENTERLINE (the user
    /// explicitly selected them as the plan). One modality rule does the whole network analysis:
    ///
    ///   segments → split at crossings/T-touches → snap to nodes → BRIDGE facing gaps (a gap in a
    ///   centerline is a door/window, not two walls) → planar faces → exterior/interior roles →
    ///   collinear chains = wall candidates (double line generated at build) → dimensions set
    ///   thicknesses + VERIFY segment lengths (reported in the dry-run, before anything builds) →
    ///   enclosed loops = room candidates (boundary inset by half of each bordering wall) named
    ///   from the text labels inside them → gaps = opening candidates (a nearby swing arc/window
    ///   block confirms the type; otherwise confirm in review).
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

        private const double SnapMm = 30.0;                    // node/junction snap
        private const double MinGapMm = 500.0, MaxGapMm = 2600.0;   // openable gap range
        private const double MinRoomAreaMm2 = 1.5e6;           // 1.5 m²
        private const double CosCollinear = 0.99863;           // ~3°

        private sealed class Edge
        {
            public int A, B;
            public string Src = "";
            public bool Bridge;
            public int Chain = -1;
            public int FaceAB = -1, FaceBA = -1;   // face to the LEFT of A→B / of B→A
        }

        private sealed class Face
        {
            public List<int> Nodes = new List<int>();     // walk order; segment i = Nodes[i]→Nodes[i+1]
            public List<int> EdgeIdx = new List<int>();
            public double Signed;                          // + = interior (CCW), − = the outer face
        }

        private sealed class Chain
        {
            public List<int> NodePath = new List<int>();
            public List<int> Edges = new List<int>();
            public string Role = "INT-WALLS";
            public Candidate Cand;
        }

        public void Run(ClassifyContext ctx)
        {
            double f = ctx.MmPerUnit;
            double snap = SnapMm / f;

            List<SourceShape> lineShapes = ctx.Free
                .Where(s => s.Kind == "line" || s.Kind == "polyline").ToList();
            var raw = new List<IngestClassifier.Seg>();
            foreach (SourceShape s in lineShapes)
                raw.AddRange(IngestClassifier.Segments(s).Where(g => g.Len > snap * 2));
            if (raw.Count == 0)
                return;

            // ---- graph: split, snap, bridge ----
            var nodes = new List<Point3d>();
            var edges = new List<Edge>();
            foreach ((Point3d a, Point3d b, string src) in SplitAtCrossings(raw, snap))
            {
                int na = NodeAt(nodes, a, snap);
                int nb = NodeAt(nodes, b, snap);
                if (na == nb)
                    continue;
                if (edges.Any(e => (e.A == na && e.B == nb) || (e.A == nb && e.B == na)))
                    continue;   // duplicate line-over-line
                edges.Add(new Edge { A = na, B = nb, Src = src });
            }
            if (edges.Count == 0)
                return;

            List<int> bridgeEdges = BridgeGaps(nodes, edges, MinGapMm / f, MaxGapMm / f);

            // ---- planar faces (interior loops CCW positive; the outer face negative) ----
            List<Face> faces = WalkFaces(nodes, edges);

            // ---- collinear chains → wall candidates ----
            List<Chain> chains = BuildChains(nodes, edges, faces);
            double minRoomArea = MinRoomAreaMm2 / (f * f);
            foreach (Chain ch in chains)
            {
                Candidate c = ctx.Model.Add(CandidateKind.Wall);
                c.Path = ch.NodePath.Select(i => nodes[i]).ToList();
                c.Role = ch.Role;
                c.Width = ctx.Src(ch.Role == "EXT-WALLS" ? extMm : intMm);
                c.Confidence = 0.85;
                int nBridged = ch.Edges.Count(ei => edges[ei].Bridge);
                c.Note = "single-line centerline" +
                         (nBridged > 0 ? $", {nBridged} opening gap(s) bridged" : "");
                foreach (string src in ch.Edges.Select(ei => edges[ei].Src).Distinct())
                    c.SourceIds.Add(src);
                ch.Cand = c;
            }

            // ---- dimensions: thickness overrides + length verification (dry-run report) ----
            ApplyDimensions(ctx, nodes, chains, f);

            // ---- enclosed loops → rooms, named from the labels inside them ----
            List<SourceShape> texts = ctx.Free.Where(s => s.Kind == "text").ToList();
            int unnamed = 0;
            foreach (Face face in faces.Where(fc => fc.Signed > minRoomArea))
            {
                List<Point3d> poly;
                List<double> halfW;
                FacePolygon(face, nodes, edges, chains, out poly, out halfW);
                if (poly.Count < 3)
                    continue;

                SourceShape label =
                    texts.FirstOrDefault(t => RoomGeometry.Contains(poly, t.Anchor)
                                              && RoomTextRule.Match(t.Text) != null)
                    ?? texts.FirstOrDefault(t => RoomGeometry.Contains(poly, t.Anchor));

                List<Point3d> inset = InsetLoop(poly, halfW, f);
                Candidate c = ctx.Model.Add(CandidateKind.Room);
                c.Path = inset.Count >= 3 ? inset : poly;
                c.Center = label != null ? label.Anchor : RoomGeometry.Centroid(poly);
                c.Name = label != null ? (label.Text ?? "").Trim() : "";
                c.RoomType = label != null ? (RoomTextRule.Match(label.Text) ?? "") : "";
                c.Confidence = label != null ? 0.8 : 0.6;
                c.Note = "enclosed centerline loop" +
                         (label != null ? $", named by the '{c.Name}' label" : ", unnamed");
                foreach (string src in face.EdgeIdx.Select(ei => edges[ei].Src).Distinct())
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
            foreach (int be in bridgeEdges)
                AddGapOpening(ctx, nodes, edges[be], f);

            // The fed lines ARE the plan — all consumed (each survives inside some candidate).
            foreach (SourceShape s in lineShapes)
                ctx.Consume(s);
        }

        // ================= graph construction =================

        private static IEnumerable<(Point3d, Point3d, string)> SplitAtCrossings(
            List<IngestClassifier.Seg> raw, double snap)
        {
            for (int i = 0; i < raw.Count; i++)
            {
                IngestClassifier.Seg si = raw[i];
                Vector3d di = si.Dir;
                double li = si.Len;
                var cuts = new List<double> { 0, li };

                for (int j = 0; j < raw.Count; j++)
                {
                    if (j == i)
                        continue;
                    IngestClassifier.Seg sj = raw[j];

                    // T-touch: an endpoint of j lands on the interior of i.
                    foreach (Point3d p in new[] { sj.A, sj.B })
                    {
                        double t = (p - si.A).DotProduct(di);
                        if (t <= snap || t >= li - snap)
                            continue;
                        Point3d proj = si.A + di * t;
                        if (proj.DistanceTo(p) <= snap)
                            cuts.Add(t);
                    }

                    // Proper crossing.
                    Vector3d dj = sj.Dir;
                    double cross = di.X * dj.Y - di.Y * dj.X;
                    if (Math.Abs(cross) < 1e-9)
                        continue;
                    Vector3d w = sj.A - si.A;
                    double ti = (w.X * dj.Y - w.Y * dj.X) / cross;
                    double tj = (w.X * di.Y - w.Y * di.X) / cross;
                    if (ti > snap && ti < li - snap && tj > -snap && tj < sj.Len + snap)
                        cuts.Add(ti);
                }

                cuts.Sort();
                double prev = cuts[0];
                for (int k = 1; k < cuts.Count; k++)
                {
                    if (cuts[k] - prev < snap)
                        continue;
                    yield return (si.A + di * prev, si.A + di * cuts[k], si.SrcId);
                    prev = cuts[k];
                }
            }
        }

        private static int NodeAt(List<Point3d> nodes, Point3d p, double snap)
        {
            for (int i = 0; i < nodes.Count; i++)
                if (nodes[i].DistanceTo(p) <= snap)
                    return i;
            nodes.Add(new Point3d(p.X, p.Y, 0));
            return nodes.Count - 1;
        }

        private static List<List<int>> Adjacency(int nodeCount, List<Edge> edges)
        {
            var adj = new List<List<int>>(nodeCount);
            for (int i = 0; i < nodeCount; i++)
                adj.Add(new List<int>());
            for (int e = 0; e < edges.Count; e++)
            {
                adj[edges[e].A].Add(e);
                adj[edges[e].B].Add(e);
            }
            return adj;
        }

        /// <summary>A gap between two FACING free ends of collinear centerlines is an opening the
        /// drafter left in the wall — bridge it so the wall runs continuous and the loop closes;
        /// the bridge becomes the opening candidate's site.</summary>
        private static List<int> BridgeGaps(List<Point3d> nodes, List<Edge> edges,
                                            double minGap, double maxGap)
        {
            var made = new List<int>();
            List<List<int>> adj = Adjacency(nodes.Count, edges);
            List<int> free = Enumerable.Range(0, nodes.Count).Where(n => adj[n].Count == 1).ToList();

            var pairs = new List<(int A, int B, double D)>();
            for (int x = 0; x < free.Count; x++)
                for (int y = x + 1; y < free.Count; y++)
                {
                    int na = free[x], nb = free[y];
                    double d = nodes[na].DistanceTo(nodes[nb]);
                    if (d < minGap || d > maxGap)
                        continue;
                    if (!PointsInto(nodes, edges, adj, na, nodes[nb])
                        || !PointsInto(nodes, edges, adj, nb, nodes[na]))
                        continue;
                    pairs.Add((na, nb, d));
                }

            var used = new HashSet<int>();
            foreach ((int a, int b, double _) in pairs.OrderBy(p => p.D))
            {
                if (used.Contains(a) || used.Contains(b))
                    continue;
                used.Add(a);
                used.Add(b);
                Edge ea = edges[adj[a][0]];
                edges.Add(new Edge { A = a, B = b, Bridge = true, Src = ea.Src });
                made.Add(edges.Count - 1);
            }
            return made;
        }

        /// <summary>Does the single wall edge at free end <paramref name="n"/> point straight at
        /// <paramref name="target"/> (collinear continuation across the gap)?</summary>
        private static bool PointsInto(List<Point3d> nodes, List<Edge> edges, List<List<int>> adj,
                                       int n, Point3d target)
        {
            Edge e = edges[adj[n][0]];
            int other = e.A == n ? e.B : e.A;
            Vector3d along = (nodes[n] - nodes[other]).GetNormal();
            Vector3d toTarget = (target - nodes[n]).GetNormal();
            return along.DotProduct(toTarget) >= CosCollinear;
        }

        // ================= planar faces =================

        /// <summary>Enumerate the planar faces: at each node the half-edges are sorted by angle
        /// and every walk turns to the next-clockwise edge from the reverse — interior faces come
        /// out counterclockwise (positive signed area), the outer face clockwise (negative).</summary>
        private static List<Face> WalkFaces(List<Point3d> nodes, List<Edge> edges)
        {
            var outAt = new List<List<(int E, int To, double Ang)>>(nodes.Count);
            for (int n = 0; n < nodes.Count; n++)
                outAt.Add(new List<(int, int, double)>());
            for (int e = 0; e < edges.Count; e++)
            {
                Edge ed = edges[e];
                outAt[ed.A].Add((e, ed.B, Math.Atan2(nodes[ed.B].Y - nodes[ed.A].Y,
                                                     nodes[ed.B].X - nodes[ed.A].X)));
                outAt[ed.B].Add((e, ed.A, Math.Atan2(nodes[ed.A].Y - nodes[ed.B].Y,
                                                     nodes[ed.A].X - nodes[ed.B].X)));
            }
            foreach (var list in outAt)
                list.Sort((p, q) => p.Ang.CompareTo(q.Ang));

            var faces = new List<Face>();
            var faceOf = new int[edges.Count * 2];
            for (int i = 0; i < faceOf.Length; i++)
                faceOf[i] = -1;

            for (int e0 = 0; e0 < edges.Count; e0++)
                for (int d0 = 0; d0 < 2; d0++)
                {
                    if (faceOf[e0 * 2 + d0] != -1)
                        continue;
                    var face = new Face();
                    int fid = faces.Count;
                    int e = e0, d = d0;
                    int guard = edges.Count * 4 + 8;
                    while (guard-- > 0)
                    {
                        faceOf[e * 2 + d] = fid;
                        int u = d == 0 ? edges[e].A : edges[e].B;
                        int v = d == 0 ? edges[e].B : edges[e].A;
                        face.Nodes.Add(u);
                        face.EdgeIdx.Add(e);

                        List<(int E, int To, double Ang)> list = outAt[v];
                        int idx = list.FindIndex(t => t.E == e && t.To == u);
                        (int E, int To, double Ang) nxt = list[(idx - 1 + list.Count) % list.Count];
                        e = nxt.E;
                        d = edges[e].A == v ? 0 : 1;
                        if (e == e0 && d == d0)
                            break;
                    }
                    face.Signed = SignedArea(face.Nodes.Select(i => nodes[i]).ToList());
                    faces.Add(face);
                }

            for (int e = 0; e < edges.Count; e++)
            {
                edges[e].FaceAB = faceOf[e * 2];
                edges[e].FaceBA = faceOf[e * 2 + 1];
            }
            return faces;
        }

        private static double SignedArea(IList<Point3d> p)
        {
            double a = 0;
            for (int i = 0; i < p.Count; i++)
            {
                Point3d c = p[i], n = p[(i + 1) % p.Count];
                a += c.X * n.Y - n.X * c.Y;
            }
            return a * 0.5;
        }

        // ================= chains (wall candidates) =================

        private static string RoleOf(Edge e, List<Face> faces)
        {
            bool outer = (e.FaceAB >= 0 && faces[e.FaceAB].Signed < 0)
                      || (e.FaceBA >= 0 && faces[e.FaceBA].Signed < 0);
            bool interior = (e.FaceAB >= 0 && faces[e.FaceAB].Signed > 0)
                         || (e.FaceBA >= 0 && faces[e.FaceBA].Signed > 0);
            return outer && interior ? "EXT-WALLS" : "INT-WALLS";
        }

        /// <summary>Merge edges into maximal COLLINEAR same-role chains (straight runs continue
        /// through T-junctions — one wall master through the junction, like a hand-drawn CCWALL;
        /// the healer resolves the junction itself).</summary>
        private static List<Chain> BuildChains(List<Point3d> nodes, List<Edge> edges, List<Face> faces)
        {
            List<List<int>> adj = Adjacency(nodes.Count, edges);
            var chains = new List<Chain>();

            for (int e0 = 0; e0 < edges.Count; e0++)
            {
                if (edges[e0].Chain != -1)
                    continue;
                var ch = new Chain { Role = RoleOf(edges[e0], faces) };
                int cid = chains.Count;
                edges[e0].Chain = cid;
                ch.Edges.Add(e0);
                ch.NodePath.Add(edges[e0].A);
                ch.NodePath.Add(edges[e0].B);

                Extend(nodes, edges, faces, adj, ch, cid, atEnd: true);
                Extend(nodes, edges, faces, adj, ch, cid, atEnd: false);
                chains.Add(ch);
            }
            return chains;
        }

        private static void Extend(List<Point3d> nodes, List<Edge> edges, List<Face> faces,
                                   List<List<int>> adj, Chain ch, int cid, bool atEnd)
        {
            while (true)
            {
                int tip = atEnd ? ch.NodePath[ch.NodePath.Count - 1] : ch.NodePath[0];
                int prev = atEnd ? ch.NodePath[ch.NodePath.Count - 2] : ch.NodePath[1];
                Vector3d dirIn = (nodes[tip] - nodes[prev]).GetNormal();

                int found = -1, foundOther = -1;
                int count = 0;
                foreach (int ei in adj[tip])
                {
                    Edge e = edges[ei];
                    if (e.Chain != -1 || RoleOf(e, faces) != ch.Role)
                        continue;
                    int other = e.A == tip ? e.B : e.A;
                    Vector3d dirOut = (nodes[other] - nodes[tip]).GetNormal();
                    if (dirIn.DotProduct(dirOut) < CosCollinear)
                        continue;
                    count++;
                    found = ei;
                    foundOther = other;
                }
                if (count != 1)
                    return;   // fork or dead end — the chain stops here

                edges[found].Chain = cid;
                ch.Edges.Add(found);
                if (atEnd)
                    ch.NodePath.Add(foundOther);
                else
                    ch.NodePath.Insert(0, foundOther);
            }
        }

        // ================= dimensions =================

        /// <summary>Thickness-range dimensions (50–600 mm) near a chain SET that wall's width;
        /// every other linear dimension is matched to the two wall nodes it spans and VERIFIED
        /// against the drawn geometry — the result is reported in the dry-run listing, before
        /// anything is built.</summary>
        private static void ApplyDimensions(ClassifyContext ctx, List<Point3d> nodes,
                                            List<Chain> chains, double f)
        {
            List<SourceShape> dims = ctx.Free.Where(s => s.Kind == "dimension").ToList();
            if (dims.Count == 0)
                return;

            int linear = 0, matched = 0, thick = 0;
            double maxDev = 0;
            var problems = new List<string>();

            foreach (SourceShape dim in dims)
            {
                ctx.Consume(dim);
                ctx.Model.DimsRead++;
                if (dim.Measurement <= 0)
                    continue;
                double mm = ctx.Mm(dim.Measurement);
                Point3d anchor = dim.Pts.Count >= 2
                    ? new Point3d((dim.Pts[0].X + dim.Pts[1].X) / 2, (dim.Pts[0].Y + dim.Pts[1].Y) / 2, 0)
                    : dim.Anchor;

                if (mm >= 50 && mm <= 600)
                {
                    // A wall-thickness callout: apply to the nearest chain.
                    Chain best = null;
                    double bestPerp = 800.0 / f;
                    foreach (Chain ch in chains)
                    {
                        WallBuilder.ClosestAlong(ch.Cand.Path, anchor, out _, out double perp);
                        if (perp < bestPerp) { bestPerp = perp; best = ch; }
                    }
                    if (best != null)
                    {
                        best.Cand.Width = dim.Measurement;
                        best.Cand.Note += $" · thickness {mm:0} mm from a dimension";
                        thick++;
                        continue;
                    }
                }

                if (dim.Pts.Count < 2)
                    continue;
                linear++;
                int na = NearestNode(nodes, dim.Pts[0], 300.0 / f);
                int nb = NearestNode(nodes, dim.Pts[1], 300.0 / f);
                if (na < 0 || nb < 0)
                {
                    problems.Add($"a {mm:0} mm dimension spans nothing in the wall network");
                    continue;
                }
                double drawn = nodes[na].DistanceTo(nodes[nb]);
                double dev = Math.Abs(drawn - dim.Measurement);
                if (ctx.Mm(dev) > maxDev)
                    maxDev = ctx.Mm(dev);
                if (dev <= Math.Max(20.0 / f, dim.Measurement * 0.01))
                    matched++;
                else
                    problems.Add($"dimension says {mm:0} mm but the drawn span measures " +
                                 $"{ctx.Mm(drawn):0} mm");
            }

            if (linear > 0)
                ctx.Model.Notes.Add($"dimensions: {matched}/{linear} linear dimension(s) match the " +
                                    $"drawn segments (max deviation {maxDev:0.#} mm)" +
                                    (thick > 0 ? $"; {thick} thickness dimension(s) applied" : ""));
            else if (thick > 0)
                ctx.Model.Notes.Add($"dimensions: {thick} thickness dimension(s) applied");
            foreach (string p in problems.Take(3))
                ctx.Model.Notes.Add("DIMENSION MISMATCH: " + p);
        }

        private static int NearestNode(List<Point3d> nodes, Point3d p, double tol)
        {
            int best = -1;
            double bd = tol;
            for (int i = 0; i < nodes.Count; i++)
            {
                double d = nodes[i].DistanceTo(p);
                if (d <= bd) { bd = d; best = i; }
            }
            return best;
        }

        // ================= rooms =================

        /// <summary>The face's polygon + the half-width of the wall along each of its edges
        /// (consecutive duplicate vertices dropped, widths kept aligned).</summary>
        private static void FacePolygon(Face face, List<Point3d> nodes, List<Edge> edges,
                                        List<Chain> chains, out List<Point3d> poly,
                                        out List<double> halfW)
        {
            poly = new List<Point3d>();
            halfW = new List<double>();
            for (int i = 0; i < face.Nodes.Count; i++)
            {
                Point3d p = nodes[face.Nodes[i]];
                if (poly.Count > 0 && poly[poly.Count - 1].DistanceTo(p) < 1e-9)
                    continue;
                poly.Add(p);
                int chain = edges[face.EdgeIdx[i]].Chain;
                halfW.Add(chain >= 0 && chain < chains.Count ? chains[chain].Cand.Width / 2 : 0);
            }
            if (poly.Count > 1 && poly[0].DistanceTo(poly[poly.Count - 1]) < 1e-9)
            {
                poly.RemoveAt(poly.Count - 1);
                halfW.RemoveAt(halfW.Count - 1);
            }
        }

        /// <summary>Inset the (CCW) centerline loop by each edge's half wall width — the room's
        /// real inner boundary, matching the double-line faces the build will draw. Sharp/spiky
        /// corners are clamped rather than allowed to run away.</summary>
        private static List<Point3d> InsetLoop(List<Point3d> poly, List<double> halfW, double f)
        {
            int n = poly.Count;
            if (n < 3)
                return new List<Point3d>();
            double clamp = 1200.0 / f;   // spike guard
            var res = new List<Point3d>(n);
            for (int i = 0; i < n; i++)
            {
                int iPrev = (i - 1 + n) % n;
                Point3d p0 = poly[iPrev], p1 = poly[i], p2 = poly[(i + 1) % n];
                Vector3d d0 = (p1 - p0).GetNormal(), d1 = (p2 - p1).GetNormal();
                // interior is to the LEFT of a CCW loop
                Vector3d off0 = new Vector3d(-d0.Y, d0.X, 0) * halfW[iPrev];
                Vector3d off1 = new Vector3d(-d1.Y, d1.X, 0) * halfW[i];

                double cross = d0.X * d1.Y - d0.Y * d1.X;
                Point3d pt;
                if (Math.Abs(cross) < 1e-6)
                {
                    pt = p1 + off1;
                }
                else
                {
                    Point3d s0 = p0 + off0, s1 = p1 + off1;
                    Vector3d w = s1 - s0;
                    double t = (w.X * d1.Y - w.Y * d1.X) / cross;
                    pt = s0 + d0 * t;
                    if (pt.DistanceTo(p1) > clamp)
                        pt = p1 + off1;   // spike (stub/reversal) — fall back to the plain offset
                }
                res.Add(pt);
            }
            return res;
        }

        // ================= openings =================

        /// <summary>An opening candidate at a bridged gap. A door-swing arc close by (matching
        /// radius) or a window-ish block confirms the family; a bare gap defaults by width and is
        /// flagged to confirm in the review.</summary>
        private void AddGapOpening(ClassifyContext ctx, List<Point3d> nodes, Edge bridge, double f)
        {
            Point3d a = nodes[bridge.A], b = nodes[bridge.B];
            var mid = new Point3d((a.X + b.X) / 2, (a.Y + b.Y) / 2, 0);
            double gap = a.DistanceTo(b);
            double gapMm = ctx.Mm(gap);
            double near = 1500.0 / f;

            Candidate c = ctx.Model.Add(CandidateKind.Opening);
            c.Center = mid;
            c.Width = gap;
            c.SourceIds.Add(bridge.Src);

            SourceShape arc = ctx.Free.FirstOrDefault(s => s.Kind == "arc"
                && s.SweepDeg >= 60 && s.SweepDeg <= 120
                && Math.Abs(ctx.Mm(s.Radius) - gapMm) <= gapMm * 0.4
                && s.Center.DistanceTo(mid) <= near);
            if (arc != null)
            {
                c.Family = "door";
                c.Confidence = 0.8;
                c.Note = $"gap in the centerline + a matching swing arc ({gapMm:0} mm)";
                c.SourceIds.Add(arc.Id);
                ctx.Consume(arc);
                return;
            }

            SourceShape win = ctx.Free.FirstOrDefault(s => s.Kind == "block"
                && s.Anchor.DistanceTo(mid) <= near
                && (((s.Text ?? "").IndexOf("WIN", StringComparison.OrdinalIgnoreCase) >= 0)
                    || ClassifyContext.LayerHint(s, "GLAZ", "WIN")));
            if (win != null)
            {
                c.Family = "window";
                c.Confidence = 0.75;
                c.Note = $"gap in the centerline + a window block ({gapMm:0} mm)";
                c.SourceIds.Add(win.Id);
                ctx.Consume(win);
                return;
            }

            c.Family = gapMm <= 1100 ? "door" : "window";
            c.Confidence = 0.55;
            c.Note = $"bare {gapMm:0} mm gap in the centerline — confirm the type in review";
        }
    }

    /// <summary>The synthetic single-line 2BHK used by CCTRACETEST and the eval harness — ONE
    /// coordinate table so the drawn sample and the pure-shape sample never drift apart.
    /// Centerlines with three arced door gaps + one bare gap, four true dimensions, five labels.</summary>
    internal static class SingleLineSample
    {
        // Centerlines (x1,y1,x2,y2), mm. Outer 9×7 m shell; y=4000 carries three door gaps;
        // x=6000 (kitchen wall) carries a bare gap.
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
