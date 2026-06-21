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

        /// <summary>Erase + redraw the room's boundary polyline (A-AREA) and, if tagged, its label.</summary>
        public static void Draw(Transaction tr, Database db, RoomRecord r)
        {
            EraseTagged(tr, db, WallXData.RoomMarker, r.Id);
            EraseTagged(tr, db, WallXData.RoomTagMarker, r.Id);
            WallXData.EnsureRegApp(tr, db);

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

            if (r.Boundary.Count >= 3)
            {
                LayerStandards.EnsureLayer(tr, db, BoundaryLayer);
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

            // Re-trace each room from its seed (must be outside a transaction).
            foreach (RoomRecord r in rooms)
            {
                List<Point3d> b = Detect(doc.Editor, r.Seed);
                if (b != null && b.Count >= 3)
                    r.Boundary = b;
            }

            Txn.Run((tr, d) =>
            {
                foreach (RoomRecord r in rooms)
                {
                    r.Doors = FindBoundaryDoors(tr, d, r.Boundary);
                    RoomStore.Save(tr, d, r);
                    Draw(tr, d, r);
                }
            });
        }
    }
}
