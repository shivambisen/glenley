using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Stage 24 — the DWG adopter's structuring pass. It runs AFTER the shared core rules (a
    /// POST rule): by then the core has recovered wall candidates from parallel-line pairs
    /// (double-line walls) and wall-ish single lines, and classified columns / door swings /
    /// blocks / labels. This rule derives the STRUCTURE the flat candidate list can't see:
    ///
    ///   the recovered centerlines form a network (same <see cref="CenterlineNet"/> as Stage 22)
    ///   → collinear same-role/width runs MERGE into one wall through junctions and across
    ///   opening gaps (so a door hosts mid-wall, not at a stump end) → planar faces re-role
    ///   walls by adjacency (outside↔room = EXT) → enclosed loops become rooms, upgrading the
    ///   label-seeded candidates with a real inset boundary → gaps confirm/center the swing-arc
    ///   openings or add bare-gap ones → dimensions verify the recovered geometry → and a
    ///   source-layer → LayerStandards map is reported for the dry-run.
    /// </summary>
    internal sealed class AdoptPlanRule : IIngestRule
    {
        public string Name => "adopt structure";

        private const double SnapMm = 30.0;
        private const double MinGapMm = 500.0, MaxGapMm = 2600.0;
        private const double MinRoomAreaMm2 = 1.5e6;

        public void Run(ClassifyContext ctx)
        {
            double f = ctx.MmPerUnit;
            double snap = SnapMm / f;

            List<Candidate> wallCands = ctx.Model.Items
                .Where(c => c.Kind == CandidateKind.Wall && c.Path.Count >= 2).ToList();
            if (wallCands.Count == 0)
                return;

            // ---- the recovered centerlines as a network ----
            var raw = new List<CenterlineNet.Seg>();
            for (int i = 0; i < wallCands.Count; i++)
                for (int k = 0; k < wallCands[i].Path.Count - 1; k++)
                {
                    Point3d a = wallCands[i].Path[k], b = wallCands[i].Path[k + 1];
                    if (a.DistanceTo(b) > snap * 2)
                        raw.Add(new CenterlineNet.Seg
                        {
                            A = a, B = b, Owner = i,
                            Src = wallCands[i].SourceIds.FirstOrDefault() ?? "",
                        });
                }
            CenterlineNet.Net net = CenterlineNet.Build(raw, snap);
            if (net.Edges.Count == 0)
                return;
            List<int> bridges = CenterlineNet.BridgeGaps(net, MinGapMm / f, MaxGapMm / f);
            CenterlineNet.WalkFaces(net);

            // ---- merge collinear same-role/width runs into ONE wall per chain ----
            string ClassOf(CenterlineNet.Edge e) => e.Owner < 0 ? "?"
                : wallCands[e.Owner].Role + "|" + Math.Round(ctx.Mm(wallCands[e.Owner].Width) / 10.0);
            List<CenterlineNet.Chain> chains = CenterlineNet.BuildChains(net, ClassOf);

            foreach (Candidate old in wallCands)
                ctx.Model.Items.Remove(old);

            var chainCands = new Candidate[chains.Count];
            for (int ci = 0; ci < chains.Count; ci++)
            {
                CenterlineNet.Chain ch = chains[ci];
                List<int> owners = ch.Edges.Select(ei => net.Edges[ei].Owner)
                                           .Where(o => o >= 0).Distinct().ToList();
                if (owners.Count == 0)
                    continue;
                List<Candidate> members = owners.Select(o => wallCands[o]).ToList();

                Candidate c = ctx.Model.Add(CandidateKind.Wall);
                c.Path = ch.NodePath.Select(i => net.Nodes[i]).ToList();
                c.Width = members[0].Width;
                c.Confidence = members.Max(m => m.Confidence);
                foreach (string src in members.SelectMany(m => m.SourceIds).Distinct())
                    c.SourceIds.Add(src);

                // Face-adjacency truth beats the pairing rule's width/layer guess.
                string role = CenterlineNet.RoleOf(net, net.Edges[ch.Edges[0]]);
                c.Role = role;

                int nBridged = ch.Edges.Count(ei => net.Edges[ei].Bridge);
                c.Note = members[0].Note;
                if (members.Count > 1)
                    c.Note += $" · {members.Count} collinear runs merged";
                if (nBridged > 0)
                    c.Note += $" · {nBridged} opening gap(s) bridged";
                if (members.Any(m => m.Role != role))
                    c.Note += $" · re-roled {role} by loop adjacency";
                chainCands[ci] = c;
            }
            List<Candidate> walls = chainCands.Where(c => c != null).ToList();

            // ---- gaps: confirm the swing-arc/block openings the core already made, else add ----
            foreach (int be in bridges)
            {
                Point3d a = net.Nodes[net.Edges[be].A], b = net.Nodes[net.Edges[be].B];
                var mid = new Point3d((a.X + b.X) / 2, (a.Y + b.Y) / 2, 0);
                double gap = a.DistanceTo(b);
                Candidate dup = ctx.Model.Items.FirstOrDefault(c => c.Kind == CandidateKind.Opening
                    && c.Center.DistanceTo(mid) <= Math.Max(1.2 * gap, ctx.Src(600)));
                if (dup != null)
                {
                    // The symbol's hinge and the wall gap agree — recentre on the gap (the
                    // geometric truth) and treat the agreement as confirmation. The swing-arc
                    // chord must go: the build's hinge-shift would displace an already-centred
                    // opening by half its width.
                    dup.Center = mid;
                    dup.Width = gap;
                    dup.Path.Clear();
                    dup.Confidence = Math.Min(0.9, dup.Confidence + 0.15);
                    dup.Note += " · matches a gap in the recovered wall run";
                    dup.SourceIds.Add(net.Edges[be].Src);
                }
                else
                {
                    CenterlineNet.GapOpening(ctx, mid, gap, net.Edges[be].Src);
                }
            }

            // ---- enclosed loops → rooms (upgrade the label-seeded candidates) ----
            double minRoomArea = MinRoomAreaMm2 / (f * f);
            List<Candidate> seeds = ctx.Model.Items
                .Where(c => c.Kind == CandidateKind.Room && c.Path.Count < 3).ToList();
            List<SourceShape> texts = ctx.Free.Where(s => s.Kind == "text").ToList();
            foreach (CenterlineNet.Face face in net.Faces.Where(fc => fc.Signed > minRoomArea))
            {
                CenterlineNet.FacePolygon(net, face,
                    ei => net.Edges[ei].Chain >= 0 && chainCands[net.Edges[ei].Chain] != null
                        ? chainCands[net.Edges[ei].Chain].Width / 2 : 0,
                    out List<Point3d> poly, out List<double> halfW);
                if (poly.Count < 3)
                    continue;
                List<Point3d> inset = CenterlineNet.InsetLoop(poly, halfW, 1200.0 / f);
                List<Point3d> boundary = inset.Count >= 3 ? inset : poly;

                Candidate seed = seeds.FirstOrDefault(s => RoomGeometry.Contains(poly, s.Center));
                if (seed != null)
                {
                    seed.Path = boundary;
                    seed.Confidence = Math.Max(seed.Confidence, 0.8);
                    seed.Note += " · boundary from the recovered wall loop";
                    seeds.Remove(seed);
                    continue;
                }

                SourceShape label = texts.FirstOrDefault(t => RoomGeometry.Contains(poly, t.Anchor));
                Candidate c = ctx.Model.Add(CandidateKind.Room);
                c.Path = boundary;
                c.Center = label != null ? label.Anchor : RoomGeometry.Centroid(poly);
                c.Name = label != null ? (label.Text ?? "").Trim() : "";
                c.RoomType = label != null ? (RoomTextRule.Match(label.Text) ?? "") : "";
                c.Confidence = label != null ? 0.8 : 0.6;
                c.Note = "enclosed loop of recovered walls" + (label == null ? ", unnamed" : "");
                if (label != null)
                {
                    c.SourceIds.Add(label.Id);
                    texts.Remove(label);
                    ctx.Consume(label);
                }
            }

            // ---- dimensions verify the RECOVERED geometry (core already consumed/counted) ----
            CenterlineNet.ApplyDimensions(ctx,
                ctx.Shapes.Where(s => s.Kind == "dimension").ToList(), walls, net, consume: false);

            // ---- source-layer → standards map (the acceptance's "layers mapped" evidence) ----
            AddLayerMapNote(ctx);
        }

        private static void AddLayerMapNote(ClassifyContext ctx)
        {
            var layerOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (SourceShape s in ctx.Shapes)
                if (!layerOf.ContainsKey(s.Id))
                    layerOf[s.Id] = s.Layer ?? "";

            string From(CandidateKind k) => string.Join(",",
                ctx.Model.Items.Where(c => c.Kind == k)
                   .SelectMany(c => c.SourceIds)
                   .Select(id => layerOf.TryGetValue(id, out string l) ? l : null)
                   .Where(l => !string.IsNullOrEmpty(l)).Distinct().OrderBy(l => l));

            var parts = new List<string>();
            string w = From(CandidateKind.Wall);
            if (w.Length > 0) parts.Add($"{w} → EXT-WALLS/INT-WALLS");
            string col = From(CandidateKind.Column);
            if (col.Length > 0) parts.Add($"{col} → COLS");
            string op = From(CandidateKind.Opening);
            if (op.Length > 0) parts.Add($"{op} → A-DOOR/A-GLAZ");
            string fu = From(CandidateKind.Furniture);
            if (fu.Length > 0) parts.Add($"{fu} → furniture layers (per catalog)");
            if (parts.Count > 0)
                ctx.Model.Notes.Add("layer map: " + string.Join(" · ", parts));
        }
    }

    /// <summary>Idempotency for re-runs: a candidate that matches an ALREADY-BUILT CC object is
    /// rejected with a note, so adopting the same drawing twice builds nothing the second time
    /// (the source geometry stays in place forever — faithful reconstruction never deletes it).</summary>
    internal static class AdoptDedupe
    {
        internal static void Run(Transaction tr, Database db, CandidateModel m)
        {
            double f = m.Cal != null && m.Cal.Factor > 1e-12 ? m.Cal.Factor : 1.0;
            Point3d S(Point3d p) => new Point3d(p.X * f, p.Y * f, 0);

            List<WallMaster> masters = WallBuilder.EnumerateMasters(tr, db);
            List<RoomRecord> rooms = RoomStore.LoadAll(tr, db);
            List<ComponentRecord> comps = ComponentStore.LoadAll(tr, db);
            var openPts = new List<(Point3d P, double W)>();
            foreach (OpeningRecord o in OpeningStore.LoadAll(tr, db))
            {
                WallMaster host = WallBuilder.GetMaster(tr, db, o.HostId);
                if (host != null && WallBuilder.PointAtDist(host.Centerline, o.PosDist,
                                                            out Point3d c, out _))
                    openPts.Add((c, o.Width));
            }
            var colPts = new List<Point3d>();
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
                if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent
                    && WallXData.Marker(ent) == WallXData.ColMarker)
                {
                    try
                    {
                        Extents3d ex = ent.GeometricExtents;
                        colPts.Add(new Point3d((ex.MinPoint.X + ex.MaxPoint.X) / 2,
                                               (ex.MinPoint.Y + ex.MaxPoint.Y) / 2, 0));
                    }
                    catch { }
                }

            int skipped = 0;
            foreach (Candidate c in m.Items.Where(c => c.Status != CandidateStatus.Rejected))
            {
                bool dup = false;
                switch (c.Kind)
                {
                    case CandidateKind.Wall when c.Path.Count >= 2:
                        Point3d a = S(c.Path[0]), b = S(c.Path[c.Path.Count - 1]);
                        double wMm = c.Width * f;
                        double tol = Math.Max(wMm, 150);
                        dup = masters.Any(w =>
                        {
                            WallBuilder.ClosestAlong(w.Centerline, a, out _, out double pa);
                            WallBuilder.ClosestAlong(w.Centerline, b, out _, out double pb);
                            return pa <= tol && pb <= tol && Math.Abs(w.Width - wMm) <= 30;
                        });
                        break;
                    case CandidateKind.Opening:
                        dup = openPts.Any(o => o.P.DistanceTo(S(c.Center))
                                               <= Math.Max(c.Width * f, 300));
                        break;
                    case CandidateKind.Column:
                        dup = colPts.Any(p => p.DistanceTo(S(c.Center))
                                              <= Math.Max(c.SizeA * f, 300));
                        break;
                    case CandidateKind.Room:
                        Point3d seed = c.Path.Count >= 3 ? RoomGeometry.Centroid(c.Path) : c.Center;
                        dup = rooms.Any(r => RoomGeometry.Contains(r.Boundary, S(seed)));
                        break;
                    case CandidateKind.Furniture:
                        dup = comps.Any(p => p.Position.DistanceTo(S(c.Center)) <= 300);
                        break;
                }
                if (dup)
                {
                    c.Status = CandidateStatus.Rejected;
                    c.Note += " · already adopted — skipped (idempotent re-run)";
                    skipped++;
                }
            }
            if (skipped > 0)
                m.Notes.Add($"{skipped} candidate(s) match already-built CC objects — skipped " +
                            "(re-running CCADOPT is idempotent)");
        }
    }

    /// <summary>The vanilla-CAD 2BHK sample for CCADOPTTEST and the eval: the SAME coordinate
    /// table as the single-line sample, rendered the way a plain drafter would — every wall as
    /// its two FACE lines (outer 230, internal 115) on a generic A-WALL layer, the door swings,
    /// labels and true dimensions, plus a column square and a block nobody can name (which must
    /// surface as unclassified, never dropped).</summary>
    internal static class AdoptSample
    {
        internal static List<SourceShape> Shapes(Point3d b)
        {
            var shapes = new List<SourceShape>();
            int n = 0;
            Point3d P(double x, double y) => new Point3d(b.X + x, b.Y + y, 0);
            void Line(Point3d a, Point3d c, string layer) => shapes.Add(new SourceShape
            {
                Id = $"ad{++n}", Kind = "line", Layer = layer,
                Pts = { a, c },
                Anchor = new Point3d((a.X + c.X) / 2, (a.Y + c.Y) / 2, 0),
            });

            // Double-line walls: the centerline table rendered as two offset face lines.
            for (int i = 0; i < SingleLineSample.Lines.Length; i++)
            {
                double[] l = SingleLineSample.Lines[i];
                double half = (i < SingleLineSample.OuterLineCount ? 230.0 : 115.0) / 2;
                Point3d a = P(l[0], l[1]), c = P(l[2], l[3]);
                Vector3d d = (c - a).GetNormal();
                var nrm = new Vector3d(-d.Y, d.X, 0);
                Line(a + nrm * half, c + nrm * half, "A-WALL");
                Line(a - nrm * half, c - nrm * half, "A-WALL");
            }

            foreach (double[] a in SingleLineSample.Arcs)
            {
                double a0 = a[3] * Math.PI / 180, a1 = a[4] * Math.PI / 180;
                shapes.Add(new SourceShape
                {
                    Id = $"ad{++n}", Kind = "arc", Layer = "DOOR",
                    Center = P(a[0], a[1]), Radius = a[2], SweepDeg = a[4] - a[3],
                    Pts = { P(a[0] + a[2] * Math.Cos(a0), a[1] + a[2] * Math.Sin(a0)),
                            P(a[0] + a[2] * Math.Cos(a1), a[1] + a[2] * Math.Sin(a1)) },
                    Anchor = P(a[0], a[1]),
                });
            }
            foreach ((double x, double y, string text) in SingleLineSample.Labels)
                shapes.Add(new SourceShape
                {
                    Id = $"ad{++n}", Kind = "text", Layer = "TEXT", Text = text,
                    Pts = { P(x, y) }, Anchor = P(x, y),
                });
            foreach (double[] d in SingleLineSample.Dims)
            {
                Point3d p1 = P(d[0], d[1]), p2 = P(d[2], d[3]);
                shapes.Add(new SourceShape
                {
                    Id = $"ad{++n}", Kind = "dimension", Layer = "DIM",
                    Measurement = p1.DistanceTo(p2),
                    Pts = { p1, p2 }, Anchor = P(d[4], d[5]),
                });
            }

            // A 300 column square at the bed-room/toilet junction.
            shapes.Add(new SourceShape
            {
                Id = $"ad{++n}", Kind = "polyline", Layer = "S-COL", Closed = true,
                Pts = { P(3850, 3850), P(4150, 3850), P(4150, 4150), P(3850, 4150) },
                Anchor = P(4000, 4000),
            });

            // A block nobody can classify by name — must be FLAGGED, never dropped.
            shapes.Add(new SourceShape
            {
                Id = $"ad{++n}", Kind = "block", Layer = "MISC", Text = "MYSTERY-01",
                Pts = { P(8000, 6500) }, Anchor = P(8000, 6500),
            });
            return shapes;
        }
    }
}
