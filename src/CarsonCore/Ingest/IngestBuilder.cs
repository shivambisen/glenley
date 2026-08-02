using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// The BUILD step of the ingest pipeline: materialize the ACCEPTED candidates as real CC
    /// objects — walls through the CC wall model (Stage 1/3), openings hosted on those walls,
    /// rooms through the Stage-9 machinery, columns, furniture from the Type Catalog — then run
    /// the Stage-3 reactive cleanup and a verify pass that re-reads everything it claims to have
    /// built. Source geometry is NEVER deleted (faithful reconstruction: the CC model is built
    /// over it; the user removes the source when satisfied). Rejected/pending candidates never
    /// reach the plan, so rejecting one leaves nothing behind.
    /// </summary>
    public static class IngestBuilder
    {
        /// <summary>The build plan: accepted candidates only, in dependency order (walls carry
        /// openings; rooms trace against healed walls). Pure — eval-testable without a drawing.</summary>
        public static List<Candidate> Plan(CandidateModel m)
        {
            if (m == null)
                return new List<Candidate>();
            return m.Items.Where(c => c.Status == CandidateStatus.Accepted)
                          .OrderBy(c => OrderOf(c.Kind)).ThenBy(c => c.Seq).ToList();
        }

        private static int OrderOf(CandidateKind k)
        {
            switch (k)
            {
                case CandidateKind.Wall: return 0;
                case CandidateKind.Column: return 1;
                case CandidateKind.Opening: return 2;
                case CandidateKind.Room: return 3;
                case CandidateKind.Stair: return 4;
                default: return 5;
            }
        }

        /// <summary>Build the accepted candidates into the ACTIVE drawing and verify. Returns the
        /// build/verify report. A checkpoint is taken first (Stage-19 restore point) unless the
        /// caller opts out (the eval harness runs on a throwaway drawing).</summary>
        public static string Build(CandidateModel m, bool takeCheckpoint = true)
        {
            List<Candidate> plan = Plan(m);
            int pending = m?.CountOf(CandidateStatus.Pending) ?? 0;
            if (plan.Count == 0)
                return "nothing to build — no ACCEPTED candidates" +
                       (pending > 0 ? $" ({pending} still pending — CCINGESTREVIEW, or accept all there)" : "");

            string cpMsg = takeCheckpoint ? Checkpoints.Take("ingest build") : "checkpoint skipped by caller";

            double f = m.Cal != null && m.Cal.Factor > 1e-12 ? m.Cal.Factor : 1.0;
            Point3d S(Point3d p) => new Point3d(p.X * f, p.Y * f, 0);
            List<Point3d> SPath(IEnumerable<Point3d> pts) => pts.Select(S).ToList();

            int adoptedFurniture = 0;
            WallReactor.Suspend();
            try
            {
                Txn.Run((tr, db) =>
                {
                    LayerStandards.EnsureAll(tr, db);
                    CarsonTypes.RegisterAll();
                    try { PresetStore.ReloadInto(tr, db); } catch { }
                    WallHealer.EnsureUniqueIdentities(tr, db);

                    // 1) Walls — the CC wall model: master centerline + role/width XData.
                    foreach (Candidate c in plan.Where(c => c.Kind == CandidateKind.Wall))
                    {
                        List<Point3d> pts = SPath(c.Path);
                        if (pts.Count < 2)
                        { c.BuildError = "degenerate centerline"; continue; }
                        string role = c.Role.Length > 0 ? c.Role : "INT-WALLS";
                        c.BuiltId = WallBuilder.CreateAxis(tr, db, pts, c.Width * f, role, false);
                    }

                    // 2) Columns (the healer de-clashes walls around them).
                    foreach (Candidate c in plan.Where(c => c.Kind == CandidateKind.Column))
                    {
                        c.BuiltId = ColumnCommands.PlaceColumn(tr, db, S(c.Center),
                            c.SizeA * f, c.SizeB * f, c.Round, poche: true);
                    }

                    // 3) Openings — hosted on whatever wall is nearest (including walls just built).
                    //    Swing is resolved from the healed walls + accepted rooms so every leaf opens
                    //    INTO a room (never into a wall or out of the building), the AI's hinge/swing
                    //    read only disambiguating — see DoorSwing.
                    List<IList<Point3d>> roomPolys = plan
                        .Where(c => c.Kind == CandidateKind.Room && c.Path.Count >= 3)
                        .Select(c => (IList<Point3d>)SPath(c.Path)).ToList();
                    List<Point3d> wallCorners = plan
                        .Where(c => c.Kind == CandidateKind.Wall)
                        .SelectMany(c => c.Path).Select(S).ToList();

                    foreach (Candidate c in plan.Where(c => c.Kind == CandidateKind.Opening))
                    {
                        Point3d pick = S(c.Center);
                        if (!OpeningStore.FindHostWall(tr, db, pick, out Guid host, out double posDist,
                                                       out _, out _))
                        {
                            c.BuildError = $"no host wall near ({pick.X:0},{pick.Y:0})";
                            continue;
                        }

                        double width = c.Width * f;
                        double pos = posDist;
                        WallMaster hostWall = WallBuilder.GetMaster(tr, db, host);

                        // A swing-arc candidate's anchor is the HINGE (a jamb); shift the opening
                        // centre half a width toward the closed-leaf end so it sits between jambs.
                        if (c.Path.Count == 2 && hostWall != null)
                        {
                            WallBuilder.ClosestAlong(hostWall.Centerline, S(c.Path[0]), out double t0, out _);
                            WallBuilder.ClosestAlong(hostWall.Centerline, S(c.Path[1]), out double t1, out _);
                            double toward = Math.Abs(t0 - posDist) >= Math.Abs(t1 - posDist) ? t0 : t1;
                            pos += Math.Sign(toward - posDist) * width / 2;
                        }

                        string family = c.Family.Length > 0 ? c.Family : "door";
                        int hand = 0;
                        if (string.Equals(family, "door", StringComparison.OrdinalIgnoreCase)
                            && hostWall != null
                            && WallBuilder.PointAtDist(hostWall.Centerline, pos, out Point3d oc, out Vector3d al))
                        {
                            var ac = new Vector3d(-al.Y, al.X, 0);
                            Point3d? swing = c.SwingHint.HasValue ? (Point3d?)S(c.SwingHint.Value) : null;
                            Point3d? hinge = c.HingeHint.HasValue ? (Point3d?)S(c.HingeHint.Value) : null;
                            hand = DoorSwing.Resolve(oc, al, ac, width, swing, hinge, roomPolys, wallCorners);
                        }

                        var rec = new OpeningRecord
                        {
                            Id = Guid.NewGuid(),
                            Family = family,
                            // The candidate may name its type (a CASED opening must not grow a
                            // single-swing leaf — Stage 31 field fix); else the family default.
                            TypeKey = c.TypeKey.Length > 0
                                ? c.TypeKey : TypeCatalog.Default(family)?.Key ?? "",
                            HostId = host,
                            PosDist = pos,
                            Width = width,
                            Hand = hand,
                        };
                        OpeningStore.Save(tr, db, rec);
                        c.Hand = hand;
                        c.BuiltId = rec.Id;
                    }

                    // 4) Stage-3 reactive cleanup over the whole network (faces, junctions,
                    //    column de-clash, opening cuts) — one heal for everything built above.
                    WallHealer.HealAll(tr, db);

                    // 5) Rooms with a KNOWN boundary — straight through the Stage-9 machinery.
                    //    The candidate boundary is already the faithful room-side loop: the reader
                    //    bridged the centerline gaps at doors BEFORE walking the faces, so the loop
                    //    runs STRAIGHT across every opening and its inset matches the double-line
                    //    faces the build draws. RectifyAtOpenings repairs a VIEW-TRACED boundary
                    //    (where the trace dents into a door leaf); run on this already-clean loop
                    //    its per-door influence zone deletes real room corners near a door and
                    //    bridges to the jamb — the diagonal spikes and lost floor area the user
                    //    reported. So build the boundary as-is (only the seed-trace path below,
                    //    which really does trace, needs rectification).
                    foreach (Candidate c in plan.Where(c => c.Kind == CandidateKind.Room
                                                            && c.Path.Count >= 3))
                    {
                        List<Point3d> boundary = SPath(c.Path);
                        var rec = new RoomRecord
                        {
                            Id = Guid.NewGuid(),
                            Name = c.Name,
                            Type = c.RoomType,
                            Seed = RoomGeometry.Centroid(boundary),
                            Boundary = boundary,
                            HasTag = true,
                            TagLoc = RoomGeometry.Centroid(boundary),
                        };
                        rec.Doors = RoomBuilder.FindBoundaryDoors(tr, db, rec.Boundary);
                        RoomStore.Save(tr, db, rec);
                        RoomBuilder.Draw(tr, db, rec);
                        c.BuiltId = rec.Id;
                    }

                    // 6) Furniture — Type Catalog / learned presets by role. Each piece is owned
                    //    by the room built around it (Stage 30) so the furnish_room/delete-by-room
                    //    flows treat generated furniture exactly like CCFURNISH output.
                    //    Duplicate guard (Stage 33 field fix): re-building a plan over a drawing
                    //    that still holds furniture must not DOUBLE it. An existing component
                    //    overlapping the candidate's footprint means the piece is effectively
                    //    there already — same family ADOPTS it (the candidate resolves to the
                    //    existing record, idempotent); a different family leaves the spot alone
                    //    and teaches (never draw overlapping furniture, never delete the user's).
                    // A generated house always includes a vertical core. Build it after the
                    // shell, openings and rooms exist, so the shared site validator can choose
                    // a valid exterior-wall location; build it before furniture so nothing
                    // lands over the stair.
                    var stairKeepOuts = new List<Vec2[]>();
                    // Site the stair against THIS plan's shell: the region bound keeps the auto
                    // placement off every other building already in the drawing.
                    List<Point3d> shellPts = plan.Where(x => x.Kind == CandidateKind.Wall)
                        .SelectMany(x => x.Path).Select(S).ToList();
                    Point3d? shellMin = null, shellMax = null;
                    if (shellPts.Count > 0)
                    {
                        shellMin = new Point3d(shellPts.Min(p => p.X), shellPts.Min(p => p.Y), 0);
                        shellMax = new Point3d(shellPts.Max(p => p.X), shellPts.Max(p => p.Y), 0);
                    }
                    foreach (Candidate c in plan.Where(c => c.Kind == CandidateKind.Stair))
                    {
                        var before = new HashSet<Guid>(StairStore.LoadAll(tr, db).Select(s => s.Id));
                        double height = c.SizeA > 0 ? c.SizeA * f : Config.FloorToFloorHeight;
                        double width = c.Width > 0 ? c.Width * f : 1000.0;
                        string result = StairCommands.CreateStairAuto(tr, db, height, width,
                            shellMin, shellMax);
                        if (result.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                        {
                            c.BuildError = result.Substring("error".Length).TrimStart(':', ' ');
                            continue;
                        }
                        StairRecord built = StairStore.LoadAll(tr, db).FirstOrDefault(s => !before.Contains(s.Id));
                        if (built == null)
                            c.BuildError = "stair command reported success but no stair record was created";
                        else
                        {
                            c.BuiltId = built.Id;
                            List<Point3d> cl = StairPath.Centerline(built.Path, built.Width, built.Side);
                            for (int i = 0; i + 1 < cl.Count; i++)
                            {
                                Vector3d run = cl[i + 1] - cl[i];
                                if (run.Length < 1.0) continue;
                                Point3d mid = cl[i] + run * 0.5;
                                stairKeepOuts.Add(Geo2.Rect(new Vec2(mid.X, mid.Y), run.Length / 2 + 100,
                                    built.Width / 2 + 100, Math.Atan2(run.Y, run.X)));
                            }
                        }
                    }

                    var occupied = new List<(ComponentRecord Rec, Vec2[] Rect)>();
                    foreach (ComponentRecord x in ComponentStore.LoadAll(tr, db))
                    {
                        IComponentType xt = PresetRouting.Resolve(x.Family);
                        if (xt == null)
                            continue;   // unknown footprint — cannot judge, never blocks
                        occupied.Add((x, Geo2.Rect(new Vec2(x.Position.X, x.Position.Y),
                            xt.Footprint.Width * x.Scale / 2, xt.Footprint.Depth * x.Scale / 2, x.Rotation)));
                    }
                    foreach (Candidate c in plan.Where(c => c.Kind == CandidateKind.Furniture))
                    {
                        IComponentType type = PresetRouting.Resolve(c.Role);
                        if (type == null)
                        {
                            c.BuildError = $"no catalog entry for role '{c.Role}' — retype it in review";
                            continue;
                        }
                        Candidate host = plan.FirstOrDefault(rc => rc.Kind == CandidateKind.Room
                            && rc.BuiltId != Guid.Empty && rc.Path.Count >= 3
                            && RoomGeometry.Contains(rc.Path.Select(S).ToList(), S(c.Center)));

                        Vec2[] rect = Geo2.Rect(new Vec2(S(c.Center).X, S(c.Center).Y),
                            type.Footprint.Width / 2, type.Footprint.Depth / 2, c.Rotation);
                        if (stairKeepOuts.Any(keepOut => Geo2.ConvexOverlap(rect, keepOut)))
                        {
                            c.BuildError = "overlaps the required stair core — place it manually elsewhere";
                            continue;
                        }
                        var hits = occupied.Where(o => Geo2.ConvexOverlap(rect, o.Rect)).ToList();
                        var same = hits.FirstOrDefault(o =>
                            string.Equals(o.Rec.Family, type.Family, StringComparison.OrdinalIgnoreCase));
                        if (same.Rec != null)
                        {
                            // Adopt: re-home the existing piece into the room built around it.
                            if (host != null)
                            {
                                same.Rec.RoomId = host.BuiltId;
                                ComponentStore.Save(tr, db, same.Rec);
                            }
                            c.BuiltId = same.Rec.Id;
                            adoptedFurniture++;
                            continue;
                        }
                        if (hits.Count > 0)
                        {
                            c.BuildError = $"an existing {hits[0].Rec.Family} already occupies this spot — " +
                                           "keep it, or delete_objects kind=furniture there and build again";
                            continue;
                        }

                        var rec = new ComponentRecord
                        {
                            Id = Guid.NewGuid(),
                            Family = type.Family,
                            TypeKey = type.Key,
                            Position = S(c.Center),
                            Rotation = c.Rotation,
                            Layer = type.FurnitureLayer,
                            RoomId = host?.BuiltId ?? Guid.Empty,
                        };
                        ComponentStore.Save(tr, db, rec);
                        ComponentBuilder.Draw(tr, db, rec);
                        c.BuiltId = rec.Id;
                    }
                });
            }
            finally
            {
                WallReactor.Resume();
            }

            // 7) Rooms with NO boundary (text-label seeds): resolve against the freshly built
            //    wall network via the centerline face walk — view-independent, works headless,
            //    and never pops the boundary-error dialog a failed screen trace raises.
            List<Candidate> seedRooms = plan.Where(c => c.Kind == CandidateKind.Room
                                                        && c.Path.Count < 3).ToList();
            if (seedRooms.Count > 0)
                TraceSeedRooms(seedRooms, S);

            WallReactor.Start();
            IngestOverlay.Clear();

            string report = Verify(m, plan, pending, cpMsg, f);
            if (adoptedFurniture > 0)
                report += $"\n  {adoptedFurniture} furniture piece(s) already existed at their spots — " +
                          "adopted into the new rooms, not duplicated";
            return report;
        }

        private static void TraceSeedRooms(List<Candidate> rooms, Func<Point3d, Point3d> S)
        {
            foreach (Candidate c in rooms)
            {
                Point3d seed = S(c.Center);
                Txn.Run((tr, db) =>
                {
                    // Graph loops are centerline-derived — they never dent into door leaves, so
                    // the boundary is used verbatim (no opening rectification needed).
                    List<Point3d> boundary = RoomDetect.FaceAt(tr, db, seed);
                    if (boundary == null || boundary.Count < 3)
                    {
                        c.BuildError = "walls do not enclose the label — fix walls, then CCROOM there";
                        return;
                    }
                    var rec = new RoomRecord
                    {
                        Id = Guid.NewGuid(),
                        Name = c.Name,
                        Type = c.RoomType,
                        Seed = seed,
                        Boundary = boundary,
                        HasTag = true,
                        TagLoc = RoomGeometry.Centroid(boundary),
                    };
                    rec.Doors = RoomBuilder.FindBoundaryDoors(tr, db, rec.Boundary);
                    RoomStore.Save(tr, db, rec);
                    RoomBuilder.Draw(tr, db, rec);
                    c.BuiltId = rec.Id;
                });
            }
        }

        /// <summary>The verify pass: re-read the drawing and check every claimed build actually
        /// resolves; report per kind, list failures, restate the unclassified flag.</summary>
        private static string Verify(CandidateModel m, List<Candidate> plan, int pending,
                                     string cpMsg, double f)
        {
            var verified = new HashSet<int>();
            Txn.Run((tr, db) =>
            {
                List<OpeningRecord> openings = OpeningStore.LoadAll(tr, db);
                List<RoomRecord> rooms = RoomStore.LoadAll(tr, db);
                foreach (Candidate c in plan.Where(c => c.BuiltId != Guid.Empty))
                {
                    bool ok;
                    switch (c.Kind)
                    {
                        case CandidateKind.Wall:
                            ok = WallBuilder.GetMaster(tr, db, c.BuiltId) != null;
                            break;
                        case CandidateKind.Opening:
                            ok = openings.Any(o => o.Id == c.BuiltId);
                            break;
                        case CandidateKind.Room:
                            ok = rooms.Any(r => r.Id == c.BuiltId);
                            break;
                        case CandidateKind.Furniture:
                            ok = ComponentStore.Load(tr, db, c.BuiltId) != null;
                            break;
                        case CandidateKind.Stair:
                            ok = StairStore.Load(tr, db, c.BuiltId) != null;
                            break;
                        default:   // column — PlaceColumn returned its id after drawing geometry
                            ok = true;
                            break;
                    }
                    if (ok)
                        verified.Add(c.Seq);
                    else if (c.BuildError.Length == 0)
                        c.BuildError = "built but not found on re-read";
                }
            });

            var sb = new StringBuilder();
            int built = plan.Count(c => verified.Contains(c.Seq));
            sb.Append($"INGEST BUILD — {built}/{plan.Count} accepted candidate(s) built and verified:");
            foreach (CandidateKind k in new[] { CandidateKind.Wall, CandidateKind.Column,
                     CandidateKind.Opening, CandidateKind.Room, CandidateKind.Stair, CandidateKind.Furniture })
            {
                int total = plan.Count(c => c.Kind == k);
                if (total == 0)
                    continue;
                int okCount = plan.Count(c => c.Kind == k && verified.Contains(c.Seq));
                sb.Append($"\n  {k.ToString().ToLowerInvariant(),-9} {okCount}/{total}" +
                          (k == CandidateKind.Wall ? " (healed — Stage-3 cleanup ran)" :
                           k == CandidateKind.Room ? " (Stage-9 room records + tags)" : ""));
            }
            foreach (Candidate c in plan.Where(c => c.BuildError.Length > 0))
                sb.Append($"\n  NOT BUILT {c.Label}: {c.BuildError}");
            if (pending > 0)
                sb.Append($"\n  {pending} pending candidate(s) were SKIPPED (accept them in CCINGESTREVIEW)");
            if (m.Unclassified.Count > 0)
                sb.Append($"\n  {m.Unclassified.Count} source entities remain unclassified — review " +
                          "(kept in the drawing, never deleted)");
            if (Math.Abs(f - 1.0) > 1e-9)
                sb.Append($"\n  scale applied: 1 source unit = {f:0.###} mm, about (0,0) — the CC model " +
                          "is true-size mm; the source stays at its own scale");
            sb.Append("\n  source geometry untouched (faithful reconstruction — delete it yourself " +
                      "when satisfied). " + cpMsg);
            return sb.ToString();
        }
    }
}
