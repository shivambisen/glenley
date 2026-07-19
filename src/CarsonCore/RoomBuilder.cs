using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Detects, draws and refreshes Room objects. The boundary comes from the wall network:
    /// interactive CCROOM still uses the on-screen tracer (the smallest closed loop around the
    /// picked point), while every non-interactive path — the AI tools and the post-heal refresh —
    /// walks the stored centerline graph instead (RoomDetect), which needs no view and can never
    /// pop the boundary-error dialog. The boundary polyline is drawn on A-AREA, the name/type/area
    /// tag on A-ANNO; both are derived/regenerated, so a wall move just re-derives and redraws.
    /// </summary>
    public static class RoomBuilder
    {
        public const string BoundaryLayer = "A-AREA";

        /// <summary>Door-to-boundary tolerance (an opening centre sits ~½ wall off the inner face).</summary>
        private const double DoorTol = 450.0;

        /// <summary>Trace the closed loop around <paramref name="seed"/>; smallest positive area wins.
        /// Must be called OUTSIDE a transaction (mirrors CCHATCH). Returns null if nothing encloses it.</summary>
        public static List<Point3d> Detect(Editor ed, Point3d seed)
        {
            DBObjectCollection bounds = null;
            try { bounds = ed.TraceBoundary(seed, false); }
            catch { }
            if (bounds == null)
                return null;

            List<Point3d> best = null;
            double bestArea = double.MaxValue;
            foreach (DBObject o in bounds)
            {
                if (o is Polyline pl && pl.NumberOfVertices >= 3)
                {
                    var pts = new List<Point3d>();
                    for (int i = 0; i < pl.NumberOfVertices; i++)
                        pts.Add(pl.GetPoint3dAt(i));
                    double a = RoomGeometry.Area(pts);
                    if (a > 1.0 && a < bestArea) { bestArea = a; best = pts; }
                }
                o.Dispose();
            }
            return best;
        }

        /// <summary>
        /// Straighten a VIEW-TRACED boundary across door/window openings. TraceBoundary follows
        /// whatever linework closes the loop — at an opening that is the door leaf/arc, which dents
        /// the room shape (the diagonal kink at every door). For each opening on this boundary the
        /// detour vertices are replaced by the straight ROOM-SIDE face segment across the opening,
        /// so the boundary reads as the room's true shape and its area excludes no floor.
        ///
        /// Call this ONLY on a boundary that was traced (CCROOM / TraceBoundary). A boundary that is
        /// already the room's true shape — explicit corners, or an ingest inset loop whose door gaps
        /// were bridged before the face walk — must be used verbatim: the per-door influence zone
        /// here would delete a real corner near a door and bridge to the jamb, spiking the boundary.
        /// </summary>
        public static List<Point3d> RectifyAtOpenings(Transaction tr, Database db, List<Point3d> boundary)
        {
            if (boundary == null || boundary.Count < 3)
                return boundary;
            Point3d centroid = RoomGeometry.Centroid(boundary);
            foreach (OpeningRecord o in OpeningStore.LoadAll(tr, db))
            {
                WallMaster host = WallBuilder.GetMaster(tr, db, o.HostId);
                if (host == null || !WallBuilder.PointAtDist(host.Centerline, o.PosDist, out Point3d c, out Vector3d tan))
                    continue;
                if (RoomGeometry.DistanceToEdges(boundary, c) > DoorTol)
                    continue;   // not on this room's boundary

                // The room-side wall face across the opening: centre ± half the opening width along
                // the wall, offset half the wall width toward the room.
                var n = new Vector3d(-tan.Y, tan.X, 0);
                double side = ((centroid - c).DotProduct(n) >= 0) ? 1.0 : -1.0;
                Vector3d off = n * (side * host.Width / 2.0);
                Point3d j1 = c - tan * (o.Width / 2.0) + off;
                Point3d j2 = c + tan * (o.Width / 2.0) + off;
                boundary = ReplaceDetour(boundary, c, tan, n * side, o.Width, host.Width, j1, j2);
            }
            return boundary;
        }

        /// <summary>Swap the boundary vertices inside the opening's influence zone (the door-leaf
        /// detour) for the straight jamb-to-jamb segment. The zone is an ORIENTED RECTANGLE — the
        /// opening's span along the wall (a hair past the jambs) by the full leaf depth into the
        /// room. A circle around the opening centre gets both cases wrong: the leaf TIP sits a whole
        /// door-width into the room (outside the circle, so the flattened swing chord survived as a
        /// diagonal kink), while sideways the circle over-reached and could eat the room's true
        /// corner vertices next to the door. Leaves the boundary untouched when the removal would be
        /// ambiguous (no detour, several separate runs, or a degenerate remainder).</summary>
        private static List<Point3d> ReplaceDetour(List<Point3d> b, Point3d c, Vector3d tan, Vector3d nRoom,
                                                   double openW, double wallW, Point3d j1, Point3d j2)
        {
            const double m = 60.0;                       // trace fuzz + jamb reveal corners
            double alongMax = openW / 2.0 + m;           // just past the jambs — room corners survive
            double depthMin = -(wallW / 2.0 + m);        // through the wall to its far face
            double depthMax = wallW / 2.0 + openW + m;   // to the swing/leaf tip inside the room
            int n = b.Count;
            var keep = new bool[n];
            int removed = 0;
            for (int i = 0; i < n; i++)
            {
                Vector3d v = b[i] - c;
                double along = v.DotProduct(tan), depth = v.DotProduct(nRoom);
                keep[i] = Math.Abs(along) > alongMax || depth < depthMin || depth > depthMax;
                if (!keep[i]) removed++;
            }
            if (removed == 0 || removed >= n - 2)
                return b;

            int start = Array.IndexOf(keep, true);
            var outPts = new List<Point3d>(n);
            int runs = 0;
            for (int k = 0; k < n; k++)
            {
                int i = (start + k) % n;
                if (keep[i]) { outPts.Add(b[i]); continue; }
                int prev = (start + k - 1 + n) % n;
                if (k == 0 || keep[prev])
                {
                    runs++;
                    // Entering the detour: bridge it, jambs ordered to continue the walk direction.
                    Point3d last = outPts.Count > 0 ? outPts[outPts.Count - 1] : b[prev];
                    if (last.DistanceTo(j1) <= last.DistanceTo(j2)) { outPts.Add(j1); outPts.Add(j2); }
                    else { outPts.Add(j2); outPts.Add(j1); }
                }
            }
            return runs == 1 ? outPts : b;
        }

        /// <summary>Openings whose world centre lies on this boundary (the room's doors/windows).</summary>
        public static List<Guid> FindBoundaryDoors(Transaction tr, Database db, IList<Point3d> boundary)
        {
            var ids = new List<Guid>();
            if (boundary == null || boundary.Count < 3)
                return ids;
            foreach (OpeningRecord o in OpeningStore.LoadAll(tr, db))
            {
                WallMaster host = WallBuilder.GetMaster(tr, db, o.HostId);
                if (host == null || !WallBuilder.PointAtDist(host.Centerline, o.PosDist, out Point3d c, out _))
                    continue;
                if (RoomGeometry.DistanceToEdges(boundary, c) <= DoorTol)
                    ids.Add(o.Id);
            }
            return ids;
        }

        /// <summary>Erase + redraw the room's boundary polyline (A-AREA) and, if tagged, its label.
        /// A-AREA is locked (see LayerStandards.Standard) so the boundary can never be grip-edited
        /// out of sync with the walls it was traced from — this regen is the one legitimate writer,
        /// so it unlocks for its own duration and always relocks, even if it throws partway.</summary>
        public static void Draw(Transaction tr, Database db, RoomRecord r)
        {
            LayerStandards.EnsureLayer(tr, db, BoundaryLayer);
            LayerStandards.SetLocked(tr, db, BoundaryLayer, false);
            try
            {
                EraseTagged(tr, db, WallXData.RoomMarker, r.Id);
                EraseTagged(tr, db, WallXData.RoomTagMarker, r.Id);
                WallXData.EnsureRegApp(tr, db);

                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                if (r.Boundary.Count >= 3)
                {
                    var pl = new Polyline { Layer = BoundaryLayer, Closed = true };
                    for (int i = 0; i < r.Boundary.Count; i++)
                        pl.AddVertexAt(i, new Point2d(r.Boundary[i].X, r.Boundary[i].Y), 0, 0, 0);
                    ms.AppendEntity(pl);
                    tr.AddNewlyCreatedDBObject(pl, true);
                    pl.XData = WallXData.IdXData(WallXData.RoomMarker, r.Id);
                }

                if (r.HasTag)
                    DrawTag(tr, db, ms, r);
            }
            finally
            {
                LayerStandards.SetLocked(tr, db, BoundaryLayer, true);
            }
        }

        private static void DrawTag(Transaction tr, Database db, BlockTableRecord ms, RoomRecord r)
        {
            LayerStandards.EnsureLayer(tr, db, "A-ANNO");
            double h = Math.Max(2.5 * Config.AnnotationScale, 100.0);

            string title = r.Name;
            string typeDisp = RoomTypes.Display(r.Type);
            if (string.IsNullOrEmpty(title))
                title = string.IsNullOrEmpty(typeDisp) ? "Room" : typeDisp;
            else if (!string.IsNullOrEmpty(typeDisp))
                title = $"{title} · {typeDisp}";

            string area = $"{r.Area / 1.0e6:0.00} m²"; // mm² → m²

            Text(tr, ms, new Point3d(r.TagLoc.X, r.TagLoc.Y + h * 0.8, 0), h, title, r.Id);
            Text(tr, ms, new Point3d(r.TagLoc.X, r.TagLoc.Y - h * 0.8, 0), h, area, r.Id);
        }

        private static void Text(Transaction tr, BlockTableRecord ms, Point3d pos, double h, string s, Guid id)
        {
            var t = new DBText
            {
                TextString = s ?? "",
                Height = h,
                Layer = "A-ANNO",
                HorizontalMode = TextHorizontalMode.TextCenter,
                VerticalMode = TextVerticalMode.TextVerticalMid,
                Position = pos,
                AlignmentPoint = pos,
            };
            ms.AppendEntity(t);
            tr.AddNewlyCreatedDBObject(t, true);
            t.XData = WallXData.IdXData(WallXData.RoomTagMarker, id);
        }

        private static void EraseTagged(Transaction tr, Database db, string marker, Guid id)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            var hits = new List<ObjectId>();
            foreach (ObjectId oid in ms)
                if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent
                    && WallXData.TryReadId(ent, marker, out Guid g) && g == id)
                    hits.Add(oid);
            foreach (ObjectId oid in hits)
                ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();
        }

        /// <summary>Re-derive every room's boundary from the WALL GRAPH and redraw boundary + tag
        /// (called after a heal, with the reactor suspended). This used to re-trace each seed with
        /// Editor.TraceBoundary — view-dependent, and every trace that failed mid-edit popped
        /// AutoCAD's modal "Boundary Definition Error" dialog, once per room per heal (the field
        /// user saw it "many times" while the agent drew). The centerline face walk gives the same
        /// loop from stored data: no view, no dialog, no zoom flicker.</summary>
        public static void Refresh(Document doc)
        {
            if (doc == null)
                return;
            Txn.Run((tr, d) => RefreshDb(tr, d));
        }

        /// <summary>The database-scoped refresh — usable inside an EditFloor lambda, so a wall
        /// edited in a floor FILE re-syncs that floor's rooms too (before this, only the active
        /// document refreshed and a routed wall edit left the floor's area lines stale).
        ///
        /// Matching: each room follows the loop that best CONTINUES its OLD boundary (greedy on
        /// the overlap score, best pair first — one loop per room, one room per loop), with seed
        /// containment only as the fallback for a room whose old boundary overlaps nothing. The
        /// old seed-first rule failed exactly when a wall SHIFTED past a room's seed: the seed
        /// then sat in the NEIGHBOUR's new loop (adopting the wrong shape) or inside the moved
        /// wall itself (no loop — the room kept redrawing its STALE boundary, so the old area
        /// lines never left; field failure). After a match the seed (and an out-of-room tag) is
        /// re-anchored inside the new shape. A room whose loop truly vanished (walls deleted/
        /// opened) keeps its old boundary, straightened at openings, exactly as the failed
        /// trace used to.</summary>
        public static void RefreshDb(Transaction tr, Database d)
        {
            List<RoomRecord> rooms = RoomStore.LoadAll(tr, d);
            if (rooms.Count == 0)
                return;
            // Pointed threshold: a room's loop can be legitimately tiny (a 1.3 m² WC), so it
            // must keep refreshing like any other.
            List<List<Point3d>> loops = RoomDetect.LoopBoundaries(tr, d, RoomDetect.MinPointedLoopMm2);

            // Greedy best-pair-first assignment on the succession score.
            var pairs = new List<(int Room, int Loop, double Score)>();
            for (int i = 0; i < rooms.Count; i++)
                for (int k = 0; k < loops.Count; k++)
                {
                    double s = SuccessorScore(loops[k], rooms[i].Boundary);
                    if (s > 0)
                        pairs.Add((i, k, s));
                }
            pairs.Sort((a, b) =>
            {
                int c = b.Score.CompareTo(a.Score);
                if (c != 0) return c;
                c = a.Room.CompareTo(b.Room);
                return c != 0 ? c : a.Loop.CompareTo(b.Loop);
            });
            var chosen = new List<Point3d>[rooms.Count];
            var claimed = new HashSet<int>();
            foreach ((int i, int k, double _) in pairs)
            {
                if (chosen[i] != null || claimed.Contains(k))
                    continue;
                chosen[i] = loops[k];
                claimed.Add(k);
            }
            // Fallback: a room with no boundary succession (fresh/degenerate) matches by seed.
            for (int i = 0; i < rooms.Count; i++)
            {
                if (chosen[i] != null)
                    continue;
                int k = loops.FindIndex(x => RoomGeometry.Contains(x, rooms[i].Seed));
                if (k >= 0 && !claimed.Contains(k)) { chosen[i] = loops[k]; claimed.Add(k); }
            }

            for (int i = 0; i < rooms.Count; i++)
            {
                RoomRecord r = rooms[i];
                List<Point3d> b = chosen[i];
                // A graph loop is built from centerlines — it never dents into door leaves,
                // so only a kept-as-was boundary needs the opening straightener.
                r.Boundary = b != null && b.Count >= 3 ? b : RectifyAtOpenings(tr, d, r.Boundary);
                if (r.Boundary == null || r.Boundary.Count < 3)
                    continue;   // never persist (or draw) a degenerate boundary
                if (b != null && !RoomGeometry.Contains(r.Boundary, r.Seed))
                {
                    Point3d c = RoomGeometry.Centroid(r.Boundary);
                    r.Seed = c;
                    if (r.HasTag && !RoomGeometry.Contains(r.Boundary, r.TagLoc))
                        r.TagLoc = c;
                }
                r.Doors = FindBoundaryDoors(tr, d, r.Boundary);
                RoomStore.Save(tr, d, r);
                Draw(tr, d, r);
            }
        }

        /// <summary>How strongly a wall loop reads as the SUCCESSOR of a room's old boundary:
        /// zero unless one contains the other's centroid (so loops from another plan in the same
        /// drawing can never be adopted); then the overlap area of their bounding boxes ranks the
        /// candidates, because bare containment cannot split ties between nested loops.</summary>
        private static double SuccessorScore(List<Point3d> loop, List<Point3d> oldB)
        {
            if (oldB == null || oldB.Count < 3)
                return 0;
            if (!RoomGeometry.Contains(loop, RoomGeometry.Centroid(oldB))
                && !RoomGeometry.Contains(oldB, RoomGeometry.Centroid(loop)))
                return 0;
            double w = Math.Min(loop.Max(p => p.X), oldB.Max(p => p.X))
                       - Math.Max(loop.Min(p => p.X), oldB.Min(p => p.X));
            double h = Math.Min(loop.Max(p => p.Y), oldB.Max(p => p.Y))
                       - Math.Max(loop.Min(p => p.Y), oldB.Min(p => p.Y));
            return w > 0 && h > 0 ? w * h : 0;
        }
    }
}
