#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Stage 33 — deterministic plan copy: the CC model inside a rectangular window (walls,
    /// their hosted openings, rooms with tags, furniture) re-created through the SAME builders
    /// at another spot or in another floor FILE. This is the engine behind copy_objects — the
    /// field fix for "shift it to the ground floor": with no copy capability the assistant
    /// REDREW the plan from scratch, doubling whatever the user had kept. A copy is a faithful
    /// reconstruction (fresh records + XData, one heal); the source is NEVER touched — deleting
    /// the originals stays a separate, user-confirmed delete_objects call. Columns and stairs
    /// carry parametric records this snapshot does not port yet: they are counted and REPORTED,
    /// never silently dropped.
    /// </summary>
    internal static class PlanCopy
    {
        /// <summary>The portable snapshot — plain data in SOURCE-FILE coordinates.</summary>
        internal sealed class Snippet
        {
            public readonly List<(Guid OldId, List<Point3d> Path, double Width, string Role)> Walls
                = new List<(Guid, List<Point3d>, double, string)>();
            public readonly List<(Point3d Center, double Width, string Family, string TypeKey, int Hand)> Openings
                = new List<(Point3d, double, string, string, int)>();
            public readonly List<(Guid OldId, string Name, string Type, List<Point3d> Boundary)> Rooms
                = new List<(Guid, string, string, List<Point3d>)>();
            public readonly List<(Guid OldRoom, string Family, string TypeKey, Point3d Pos, double Rot, double Scale, string Layer)> Furniture
                = new List<(Guid, string, string, Point3d, double, double, string)>();
            public int ColumnsSeen;
            public int StairsSeen;

            public bool IsEmpty => Walls.Count == 0 && Rooms.Count == 0 && Furniture.Count == 0;
        }

        /// <summary>Snapshot everything CC inside [min,max] (file coords). A wall joins only when
        /// its WHOLE centerline is inside (a partial wall cannot be copied honestly); an opening
        /// joins with its host wall; rooms by their full boundary; furniture by its centre.</summary>
        internal static Snippet Gather(Transaction tr, Database db, Point3d min, Point3d max)
        {
            bool In(Point3d p) => p.X >= min.X - 1 && p.X <= max.X + 1
                               && p.Y >= min.Y - 1 && p.Y <= max.Y + 1;
            var s = new Snippet();

            var wallIds = new HashSet<Guid>();
            foreach (WallMaster w in WallBuilder.EnumerateMasters(tr, db))
                if (w.Centerline != null && w.Centerline.Count >= 2 && w.Centerline.All(In))
                {
                    s.Walls.Add((w.Id, w.Centerline.ToList(), w.Width, w.Role));
                    wallIds.Add(w.Id);
                }

            foreach (OpeningRecord o in OpeningStore.LoadAll(tr, db))
            {
                if (!wallIds.Contains(o.HostId))
                    continue;
                WallMaster? host = WallBuilder.GetMaster(tr, db, o.HostId);
                if (host == null
                    || !WallBuilder.PointAtDist(host.Centerline, o.PosDist, out Point3d c, out _))
                    continue;
                s.Openings.Add((c, o.Width, o.Family, o.TypeKey, o.Hand));
            }

            foreach (RoomRecord r in RoomStore.LoadAll(tr, db))
                if (r.Boundary.Count >= 3 && r.Boundary.All(In))
                    s.Rooms.Add((r.Id, r.Name, r.Type, r.Boundary.ToList()));

            foreach (ComponentRecord c in ComponentStore.LoadAll(tr, db))
                if (In(c.Position))
                    s.Furniture.Add((c.RoomId, c.Family, c.TypeKey, c.Position, c.Rotation, c.Scale, c.Layer));

            // Columns/stairs in the window: counted so the report can say what the copy does
            // NOT carry (their parametric records are re-placed with their own tools).
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent))
                    continue;
                string mk = WallXData.Marker(ent);
                if (mk != WallXData.ColMarker && mk != WallXData.StairMarker)
                    continue;
                try
                {
                    Extents3d e = ent.GeometricExtents;
                    var ctr = new Point3d((e.MinPoint.X + e.MaxPoint.X) / 2,
                                          (e.MinPoint.Y + e.MaxPoint.Y) / 2, 0);
                    if (!In(ctr))
                        continue;
                    if (mk == WallXData.ColMarker) s.ColumnsSeen++;
                    else s.StairsSeen++;
                }
                catch { /* extents-less entity — nothing to count */ }
            }
            return s;
        }

        /// <summary>Re-create the snippet in <paramref name="db"/> shifted by <paramref name="delta"/>:
        /// walls → hosted openings → ONE heal → rooms (tags + boundary doors) → furniture. The
        /// caller wraps this in the target's transaction and suspends the wall reactor.</summary>
        internal static string Build(Transaction tr, Database db, Snippet s, Vector3d delta)
        {
            Point3d Sh(Point3d p) => new Point3d(p.X + delta.X, p.Y + delta.Y, 0);

            CarsonTypes.RegisterAll();
            try { PresetStore.ReloadInto(tr, db); } catch { }
            WallXData.EnsureRegApp(tr, db);
            WallHealer.EnsureUniqueIdentities(tr, db);

            foreach ((Guid _, List<Point3d> path, double width, string role) in s.Walls)
                WallBuilder.CreateAxis(tr, db, path.Select(Sh).ToList(), width, role, false);

            int openings = 0;
            foreach ((Point3d center, double width, string family, string typeKey, int hand) in s.Openings)
            {
                Point3d c = Sh(center);
                if (!OpeningStore.FindHostWall(tr, db, c, out Guid host, out double pos, out _, out _))
                    continue;   // its wall was not copied close enough — reported by the count
                OpeningStore.Save(tr, db, new OpeningRecord
                {
                    Id = Guid.NewGuid(),
                    Family = family,
                    TypeKey = typeKey,
                    HostId = host,
                    PosDist = pos,
                    Width = width,
                    Hand = hand,
                });
                openings++;
            }

            if (s.Walls.Count > 0)
                WallHealer.HealAll(tr, db);

            var roomMap = new Dictionary<Guid, Guid>();
            foreach ((Guid oldId, string name, string type, List<Point3d> boundary) in s.Rooms)
            {
                List<Point3d> shifted = boundary.Select(Sh).ToList();
                var rec = new RoomRecord
                {
                    Id = Guid.NewGuid(),
                    Name = name,
                    Type = type,
                    Seed = RoomGeometry.Centroid(shifted),
                    Boundary = shifted,
                    HasTag = true,
                    TagLoc = RoomGeometry.Centroid(shifted),
                };
                rec.Doors = RoomBuilder.FindBoundaryDoors(tr, db, rec.Boundary);
                RoomStore.Save(tr, db, rec);
                RoomBuilder.Draw(tr, db, rec);
                roomMap[oldId] = rec.Id;
            }

            foreach ((Guid oldRoom, string family, string typeKey, Point3d pos, double rot, double scale, string layer) in s.Furniture)
            {
                var rec = new ComponentRecord
                {
                    Id = Guid.NewGuid(),
                    Family = family,
                    TypeKey = typeKey,
                    Position = Sh(pos),
                    Rotation = rot,
                    Scale = scale,
                    Layer = layer,
                    RoomId = roomMap.TryGetValue(oldRoom, out Guid nr) ? nr : Guid.Empty,
                };
                ComponentStore.Save(tr, db, rec);
                ComponentBuilder.Draw(tr, db, rec);
            }

            string report = $"{s.Walls.Count} wall(s), {openings}/{s.Openings.Count} opening(s), " +
                            $"{s.Rooms.Count} room(s) with tags, {s.Furniture.Count} furniture piece(s)" +
                            (s.Walls.Count > 0 ? " — walls healed" : "");
            if (s.ColumnsSeen > 0 || s.StairsSeen > 0)
                report += "\nNOT copied (parametric — re-place at the destination): " +
                          (s.ColumnsSeen > 0 ? $"{s.ColumnsSeen} column(s) (create_column_layout)" : "") +
                          (s.ColumnsSeen > 0 && s.StairsSeen > 0 ? ", " : "") +
                          (s.StairsSeen > 0 ? $"{s.StairsSeen} stair(s) (draw_stair)" : "");
            return report;
        }
    }
}
