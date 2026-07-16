using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Detects, draws and refreshes Room objects. The boundary is traced from the wall network with
    /// the same boundary tracer CCHATCH uses (the smallest closed loop around the seed point), the
    /// boundary polyline is drawn on A-AREA, and the name/type/area tag goes on A-ANNO. Both are
    /// derived/regenerated, so a wall move just re-traces and redraws.
    /// </summary>
    public static class RoomBuilder
    {
        public const string BoundaryLayer = "A-AREA";

        /// <summary>Door-to-boundary tolerance (an opening centre sits ~½ wall off the inner face).</summary>
        private const double DoorTol = 450.0;

        /// <summary>Run <paramref name="attempt"/>; if the result fails <paramref name="ok"/>, zoom the
        /// view to a window around <paramref name="pt"/>, retry, and RESTORE the user's view.
        /// <see cref="Detect"/> (Editor.TraceBoundary) only sees entities visible on screen — this
        /// covers both the first trace (create_room / hatch_area) and the post-heal re-trace in
        /// <see cref="Refresh"/>, so a wall edit made off-screen doesn't leave the room boundary
        /// silently stale.</summary>
        internal static T ZoomedRetry<T>(Point3d pt, Func<T> attempt, Func<T, bool> ok)
        {
            T result = attempt();
            if (ok(result))
                return result;
            Editor ed = Application.DocumentManager.MdiActiveDocument.Editor;
            ViewTableRecord saved = null;
            try
            {
                saved = ed.GetCurrentView();
                var v = (ViewTableRecord)saved.Clone();
                double aspect = saved.Width > 1e-6 && saved.Height > 1e-6 ? saved.Width / saved.Height : 1.5;
                v.CenterPoint = new Point2d(pt.X, pt.Y);
                v.Height = 30000.0;
                v.Width = 30000.0 * aspect;
                ed.SetCurrentView(v);
                result = attempt();
            }
            catch { }
            finally
            {
                if (saved != null)
                    try { ed.SetCurrentView(saved); } catch { }
            }
            return result;
        }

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

        /// <summary>Re-trace every room from its seed and redraw boundary + tag (called after a heal,
        /// with the reactor suspended). Tracing runs outside the transaction.</summary>
        public static void Refresh(Document doc)
        {
            if (doc == null)
                return;
            Database db = doc.Database;

            List<RoomRecord> rooms = null;
            Txn.Run((tr, _) => rooms = RoomStore.LoadAll(tr, db));
            if (rooms == null || rooms.Count == 0)
                return;

            // Re-trace each room from its seed (must be outside a transaction). Zoom-retry: a wall
            // move that lands outside the current viewport otherwise makes TraceBoundary fail
            // silently, leaving the room's OLD boundary redrawn as if nothing changed.
            foreach (RoomRecord r in rooms)
            {
                List<Point3d> b = ZoomedRetry(r.Seed, () => Detect(doc.Editor, r.Seed),
                    res => res != null && res.Count >= 3);
                if (b != null && b.Count >= 3)
                    r.Boundary = b;
            }

            Txn.Run((tr, d) =>
            {
                foreach (RoomRecord r in rooms)
                {
                    r.Boundary = RectifyAtOpenings(tr, d, r.Boundary);   // straighten door detours
                    r.Doors = FindBoundaryDoors(tr, d, r.Boundary);
                    RoomStore.Save(tr, d, r);
                    Draw(tr, d, r);
                }
            });
        }
    }
}
