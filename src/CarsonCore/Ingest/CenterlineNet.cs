using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// The shared centerline-network machinery behind the Stage-22 single-line reader AND the
    /// Stage-24 DWG adopter: split segments at crossings/T-touches, snap endpoints to nodes,
    /// BRIDGE facing gaps (a gap in a wall run is an opening, not two walls), enumerate the
    /// planar faces (interior loops counterclockwise/positive, the outer face negative), merge
    /// collinear same-class runs into chains, inset room loops by each wall's half width, and
    /// verify dimensions against the network. Pure geometry over points — no database — so every
    /// consumer stays headless-eval-testable.
    /// </summary>
    internal static class CenterlineNet
    {
        internal const double CosCollinear = 0.99863;   // ~3° — "still the same straight run"

        internal sealed class Seg
        {
            public Point3d A, B;
            public string Src = "";   // SourceShape id the segment came from
            public int Owner = -1;    // consumer-defined (the adopter: index of the wall candidate)
        }

        internal sealed class Edge
        {
            public int A, B;
            public string Src = "";
            public int Owner = -1;
            public bool Bridge;
            public int Chain = -1;
            public int FaceAB = -1, FaceBA = -1;   // face to the LEFT of A→B / of B→A
        }

        internal sealed class Face
        {
            public List<int> Nodes = new List<int>();     // walk order; segment i = Nodes[i]→Nodes[i+1]
            public List<int> EdgeIdx = new List<int>();
            public double Signed;                          // + = interior (CCW), − = the outer face
        }

        internal sealed class Chain
        {
            public List<int> NodePath = new List<int>();
            public List<int> Edges = new List<int>();
        }

        internal sealed class Net
        {
            public List<Point3d> Nodes = new List<Point3d>();
            public List<Edge> Edges = new List<Edge>();
            public List<Face> Faces = new List<Face>();
            public double Snap;
        }

        // ================= build: split + snap =================

        internal static Net Build(List<Seg> raw, double snap)
        {
            var net = new Net { Snap = snap };
            foreach ((Point3d a, Point3d b, string src, int owner) in SplitAtCrossings(raw, snap))
            {
                int na = NodeAt(net.Nodes, a, snap);
                int nb = NodeAt(net.Nodes, b, snap);
                if (na == nb)
                    continue;
                if (net.Edges.Any(e => (e.A == na && e.B == nb) || (e.A == nb && e.B == na)))
                    continue;   // duplicate line-over-line
                net.Edges.Add(new Edge { A = na, B = nb, Src = src, Owner = owner });
            }
            return net;
        }

        private static IEnumerable<(Point3d, Point3d, string, int)> SplitAtCrossings(
            List<Seg> raw, double snap)
        {
            for (int i = 0; i < raw.Count; i++)
            {
                Seg si = raw[i];
                Vector3d di = (si.B - si.A).GetNormal();
                double li = si.A.DistanceTo(si.B);
                var cuts = new List<double> { 0, li };

                for (int j = 0; j < raw.Count; j++)
                {
                    if (j == i)
                        continue;
                    Seg sj = raw[j];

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
                    Vector3d dj = (sj.B - sj.A).GetNormal();
                    double lj = sj.A.DistanceTo(sj.B);
                    double cross = di.X * dj.Y - di.Y * dj.X;
                    if (Math.Abs(cross) < 1e-9)
                        continue;
                    Vector3d w = sj.A - si.A;
                    double ti = (w.X * dj.Y - w.Y * dj.X) / cross;
                    double tj = (w.X * di.Y - w.Y * di.X) / cross;
                    if (ti > snap && ti < li - snap && tj > -snap && tj < lj + snap)
                        cuts.Add(ti);
                }

                cuts.Sort();
                double prev = cuts[0];
                for (int k = 1; k < cuts.Count; k++)
                {
                    if (cuts[k] - prev < snap)
                        continue;
                    yield return (si.A + di * prev, si.A + di * cuts[k], si.Src, si.Owner);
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

        internal static List<List<int>> Adjacency(Net net)
        {
            var adj = new List<List<int>>(net.Nodes.Count);
            for (int i = 0; i < net.Nodes.Count; i++)
                adj.Add(new List<int>());
            for (int e = 0; e < net.Edges.Count; e++)
            {
                adj[net.Edges[e].A].Add(e);
                adj[net.Edges[e].B].Add(e);
            }
            return adj;
        }

        // ================= gap bridging =================

        /// <summary>A gap between two FACING free ends of collinear runs is an opening the
        /// drafter left in the wall — bridge it so the wall reads continuous and loops close.
        /// The bridge edge inherits the flank's Src/Owner. Returns the new edge indices.</summary>
        internal static List<int> BridgeGaps(Net net, double minGap, double maxGap)
        {
            var made = new List<int>();
            List<List<int>> adj = Adjacency(net);
            List<int> free = Enumerable.Range(0, net.Nodes.Count).Where(n => adj[n].Count == 1).ToList();

            var pairs = new List<(int A, int B, double D)>();
            for (int x = 0; x < free.Count; x++)
                for (int y = x + 1; y < free.Count; y++)
                {
                    int na = free[x], nb = free[y];
                    double d = net.Nodes[na].DistanceTo(net.Nodes[nb]);
                    if (d < minGap || d > maxGap)
                        continue;
                    if (!PointsInto(net, adj, na, net.Nodes[nb])
                        || !PointsInto(net, adj, nb, net.Nodes[na]))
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
                Edge ea = net.Edges[adj[a][0]];
                net.Edges.Add(new Edge { A = a, B = b, Bridge = true, Src = ea.Src, Owner = ea.Owner });
                made.Add(net.Edges.Count - 1);
            }
            return made;
        }

        private static bool PointsInto(Net net, List<List<int>> adj, int n, Point3d target)
        {
            Edge e = net.Edges[adj[n][0]];
            int other = e.A == n ? e.B : e.A;
            Vector3d along = (net.Nodes[n] - net.Nodes[other]).GetNormal();
            Vector3d toTarget = (target - net.Nodes[n]).GetNormal();
            return along.DotProduct(toTarget) >= CosCollinear;
        }

        // ================= planar faces =================

        /// <summary>Enumerate the planar faces: half-edges sorted by angle at each node, every
        /// walk turning to the next-clockwise edge from the reverse — interior faces come out
        /// counterclockwise (positive signed area), the outer face clockwise (negative).</summary>
        internal static void WalkFaces(Net net)
        {
            var outAt = new List<List<(int E, int To, double Ang)>>(net.Nodes.Count);
            for (int n = 0; n < net.Nodes.Count; n++)
                outAt.Add(new List<(int, int, double)>());
            for (int e = 0; e < net.Edges.Count; e++)
            {
                Edge ed = net.Edges[e];
                outAt[ed.A].Add((e, ed.B, Math.Atan2(net.Nodes[ed.B].Y - net.Nodes[ed.A].Y,
                                                     net.Nodes[ed.B].X - net.Nodes[ed.A].X)));
                outAt[ed.B].Add((e, ed.A, Math.Atan2(net.Nodes[ed.A].Y - net.Nodes[ed.B].Y,
                                                     net.Nodes[ed.A].X - net.Nodes[ed.B].X)));
            }
            foreach (var list in outAt)
                list.Sort((p, q) => p.Ang.CompareTo(q.Ang));

            net.Faces.Clear();
            var faceOf = new int[net.Edges.Count * 2];
            for (int i = 0; i < faceOf.Length; i++)
                faceOf[i] = -1;

            for (int e0 = 0; e0 < net.Edges.Count; e0++)
                for (int d0 = 0; d0 < 2; d0++)
                {
                    if (faceOf[e0 * 2 + d0] != -1)
                        continue;
                    var face = new Face();
                    int fid = net.Faces.Count;
                    int e = e0, d = d0;
                    int guard = net.Edges.Count * 4 + 8;
                    while (guard-- > 0)
                    {
                        faceOf[e * 2 + d] = fid;
                        int u = d == 0 ? net.Edges[e].A : net.Edges[e].B;
                        int v = d == 0 ? net.Edges[e].B : net.Edges[e].A;
                        face.Nodes.Add(u);
                        face.EdgeIdx.Add(e);

                        List<(int E, int To, double Ang)> list = outAt[v];
                        int idx = list.FindIndex(t => t.E == e && t.To == u);
                        (int E, int To, double Ang) nxt = list[(idx - 1 + list.Count) % list.Count];
                        e = nxt.E;
                        d = net.Edges[e].A == v ? 0 : 1;
                        if (e == e0 && d == d0)
                            break;
                    }
                    face.Signed = SignedArea(face.Nodes.Select(i => net.Nodes[i]).ToList());
                    net.Faces.Add(face);
                }

            for (int e = 0; e < net.Edges.Count; e++)
            {
                net.Edges[e].FaceAB = faceOf[e * 2];
                net.Edges[e].FaceBA = faceOf[e * 2 + 1];
            }
        }

        internal static double SignedArea(IList<Point3d> p)
        {
            double a = 0;
            for (int i = 0; i < p.Count; i++)
            {
                Point3d c = p[i], n = p[(i + 1) % p.Count];
                a += c.X * n.Y - n.X * c.Y;
            }
            return a * 0.5;
        }

        /// <summary>EXT when the edge separates the outside from a room, INT otherwise —
        /// the face-adjacency truth that beats any layer-name or width guess.</summary>
        internal static string RoleOf(Net net, Edge e)
        {
            bool outer = (e.FaceAB >= 0 && net.Faces[e.FaceAB].Signed < 0)
                      || (e.FaceBA >= 0 && net.Faces[e.FaceBA].Signed < 0);
            bool interior = (e.FaceAB >= 0 && net.Faces[e.FaceAB].Signed > 0)
                         || (e.FaceBA >= 0 && net.Faces[e.FaceBA].Signed > 0);
            return outer && interior ? "EXT-WALLS" : "INT-WALLS";
        }

        // ================= chains =================

        /// <summary>Merge edges into maximal COLLINEAR chains of the same class (straight runs
        /// continue through T-junctions — one wall master through the junction, like a hand-drawn
        /// CCWALL; the healer resolves the junction itself). <paramref name="classOf"/> decides
        /// what may merge (the single-line reader: face role; the adopter: role + width).</summary>
        internal static List<Chain> BuildChains(Net net, Func<Edge, string> classOf)
        {
            List<List<int>> adj = Adjacency(net);
            var chains = new List<Chain>();

            for (int e0 = 0; e0 < net.Edges.Count; e0++)
            {
                if (net.Edges[e0].Chain != -1)
                    continue;
                var ch = new Chain();
                int cid = chains.Count;
                string cls = classOf(net.Edges[e0]);
                net.Edges[e0].Chain = cid;
                ch.Edges.Add(e0);
                ch.NodePath.Add(net.Edges[e0].A);
                ch.NodePath.Add(net.Edges[e0].B);

                Extend(net, adj, ch, cid, cls, classOf, atEnd: true);
                Extend(net, adj, ch, cid, cls, classOf, atEnd: false);
                chains.Add(ch);
            }
            return chains;
        }

        private static void Extend(Net net, List<List<int>> adj, Chain ch, int cid, string cls,
                                   Func<Edge, string> classOf, bool atEnd)
        {
            while (true)
            {
                int tip = atEnd ? ch.NodePath[ch.NodePath.Count - 1] : ch.NodePath[0];
                int prev = atEnd ? ch.NodePath[ch.NodePath.Count - 2] : ch.NodePath[1];
                Vector3d dirIn = (net.Nodes[tip] - net.Nodes[prev]).GetNormal();

                int found = -1, foundOther = -1, count = 0;
                foreach (int ei in adj[tip])
                {
                    Edge e = net.Edges[ei];
                    if (e.Chain != -1 || classOf(e) != cls)
                        continue;
                    int other = e.A == tip ? e.B : e.A;
                    Vector3d dirOut = (net.Nodes[other] - net.Nodes[tip]).GetNormal();
                    if (dirIn.DotProduct(dirOut) < CosCollinear)
                        continue;
                    count++;
                    found = ei;
                    foundOther = other;
                }
                if (count != 1)
                    return;   // fork or dead end — the chain stops here

                net.Edges[found].Chain = cid;
                ch.Edges.Add(found);
                if (atEnd)
                    ch.NodePath.Add(foundOther);
                else
                    ch.NodePath.Insert(0, foundOther);
            }
        }

        // ================= room loops =================

        /// <summary>The face's polygon + the half wall width along each of its edges (consecutive
        /// duplicates dropped, widths kept aligned). Width comes from the consumer via
        /// <paramref name="halfWidthOf"/> (edge index → half width in source units).</summary>
        internal static void FacePolygon(Net net, Face face, Func<int, double> halfWidthOf,
                                         out List<Point3d> poly, out List<double> halfW)
        {
            poly = new List<Point3d>();
            halfW = new List<double>();
            for (int i = 0; i < face.Nodes.Count; i++)
            {
                Point3d p = net.Nodes[face.Nodes[i]];
                if (poly.Count > 0 && poly[poly.Count - 1].DistanceTo(p) < 1e-9)
                    continue;
                poly.Add(p);
                halfW.Add(halfWidthOf(face.EdgeIdx[i]));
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
        internal static List<Point3d> InsetLoop(List<Point3d> poly, List<double> halfW, double clamp)
        {
            int n = poly.Count;
            if (n < 3)
                return new List<Point3d>();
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

        internal static int NearestNode(Net net, Point3d p, double tol)
        {
            int best = -1;
            double bd = tol;
            for (int i = 0; i < net.Nodes.Count; i++)
            {
                double d = net.Nodes[i].DistanceTo(p);
                if (d <= bd) { bd = d; best = i; }
            }
            return best;
        }

        // ================= openings at bridged gaps =================

        /// <summary>An opening candidate at a bridged gap. A door-swing arc close by (matching
        /// radius) or a window-ish block confirms the family; a bare gap defaults by ROLE + width
        /// (a gap in an exterior wall with no swing is a window, not a door) and is flagged to
        /// confirm in the review. <paramref name="role"/> is the host chain's EXT/INT role.</summary>
        internal static Candidate GapOpening(ClassifyContext ctx, Point3d mid, double gap, string srcId,
                                             string role = "")
        {
            double gapMm = ctx.Mm(gap);
            double near = ctx.Src(1500);

            Candidate c = ctx.Model.Add(CandidateKind.Opening);
            c.Center = mid;
            c.Width = gap;
            c.SourceIds.Add(srcId);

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
                SetArcSwing(c, arc);
                ctx.Consume(arc);
                return c;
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
                return c;
            }

            if (role == "EXT-WALLS")
            {
                // A bare gap in an EXTERIOR wall with no swing arc is almost always a window — a
                // front door would carry a visible swing. Default to window; still confirmable.
                c.Family = "window";
                c.Confidence = 0.5;
                c.Note = $"bare {gapMm:0} mm gap in an exterior wall — likely a window; confirm in review";
            }
            else
            {
                c.Family = gapMm <= 1100 ? "door" : "window";
                c.Confidence = 0.55;
                c.Note = $"bare {gapMm:0} mm gap in the centerline — confirm the type in review";
            }
            return c;
        }

        /// <summary>Carry a swing arc's read onto a door candidate: the arc centre is the HINGE and
        /// its chord midpoint sits on the side the leaf opens toward — enough for DoorSwing to
        /// orient the leaf to match the drawing.</summary>
        internal static void SetArcSwing(Candidate c, SourceShape arc)
        {
            c.HingeHint = arc.Center;
            if (arc.Pts.Count >= 2)
                c.SwingHint = new Point3d((arc.Pts[0].X + arc.Pts[1].X) / 2,
                                          (arc.Pts[0].Y + arc.Pts[1].Y) / 2, 0);
        }

        // ================= dimensions =================

        /// <summary>Thickness-range dimensions (50–600 mm) near a wall SET that wall's width;
        /// every other linear dimension is matched to the two network nodes it spans and VERIFIED
        /// against the drawn geometry — reported in the dry-run listing, before anything builds.
        /// <paramref name="consume"/> is false when an earlier rule already consumed the dims.</summary>
        internal static void ApplyDimensions(ClassifyContext ctx, List<SourceShape> dims,
                                             List<Candidate> walls, Net net, bool consume)
        {
            if (dims.Count == 0)
                return;
            double f = ctx.MmPerUnit;
            int linear = 0, matched = 0, thick = 0;
            double maxDev = 0;
            var problems = new List<string>();

            foreach (SourceShape dim in dims)
            {
                if (consume)
                {
                    ctx.Consume(dim);
                    ctx.Model.DimsRead++;
                }
                if (dim.Measurement <= 0)
                    continue;
                double mm = ctx.Mm(dim.Measurement);
                Point3d anchor = dim.Pts.Count >= 2
                    ? new Point3d((dim.Pts[0].X + dim.Pts[1].X) / 2, (dim.Pts[0].Y + dim.Pts[1].Y) / 2, 0)
                    : dim.Anchor;

                if (mm >= 50 && mm <= 600)
                {
                    // A wall-thickness callout: apply to the nearest wall candidate.
                    Candidate best = null;
                    double bestPerp = 800.0 / f;
                    foreach (Candidate w in walls.Where(w => w.Path.Count >= 2))
                    {
                        WallBuilder.ClosestAlong(w.Path, anchor, out _, out double perp);
                        if (perp < bestPerp) { bestPerp = perp; best = w; }
                    }
                    if (best != null)
                    {
                        best.Width = dim.Measurement;
                        best.Note += $" · thickness {mm:0} mm from a dimension";
                        thick++;
                        continue;
                    }
                }

                if (dim.Pts.Count < 2)
                    continue;
                linear++;
                // A dimension line sits OFFSET from the wall on its extension lines (and hand-drawn/
                // AI endpoints wobble), so match the span end to the nearest wall node with a tolerance
                // that scales with the span — otherwise every real-world dimension reads "spans nothing".
                double snap = Math.Max(800.0 / f, dim.Measurement * 0.1);
                int na = NearestNode(net, dim.Pts[0], snap);
                int nb = NearestNode(net, dim.Pts[1], snap);
                if (na < 0 || nb < 0 || na == nb)
                {
                    problems.Add($"a {mm:0} mm dimension's endpoints don't line up with any wall — " +
                                 "check that wall's trace");
                    continue;
                }
                double drawn = net.Nodes[na].DistanceTo(net.Nodes[nb]);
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
    }
}
