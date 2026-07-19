using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Stage-13 push-down: Glenley geometry drawn in the HOST on top of a floor's xref really belongs
    /// to the FLOOR FILE — this engine migrates it there. Entities over a floor xref are cloned into
    /// that file (translated to file coordinates), their data records (openings on moved walls,
    /// stairs, rooms, placed components) carried into the file's dictionaries, the file healed and
    /// saved, and the originals erased from the host — the ProjectWatcher then reloads the xref, so
    /// the geometry re-appears identically but now LIVES in its floor file. Runs automatically after
    /// host commands (via the watcher) and manually via CCPUSH.
    ///
    /// Never touched: section/elevation output, schedule tables and stair-section views (host-level
    /// derived drawings), plain untagged geometry (host annotation), and anything not over a floor
    /// xref. NOTE: a host-side UNDO after a push restores the host copies but cannot un-save the
    /// floor file — re-running the push would then duplicate; prefer editing forward.
    /// </summary>
    public static class ProjectPush
    {
        /// <summary>Markers that stay in the host even when they sit over a floor xref — derived
        /// host-level views, not plan content.</summary>
        private static bool StaysInHost(string marker)
            => marker == WallXData.SectionMarker || marker == WallXData.SchedMarker
               || marker == WallXData.StairSecMarker;

        private sealed class FloorRegion
        {
            public string Rel = "", Abs = "";
            public Vector3d Offset;
            public Point3d Min, Max;
            public double Area;
        }

        private sealed class Group
        {
            public string Rel = "", Abs = "";
            public Vector3d Offset;
            public readonly List<ObjectId> Ids = new List<ObjectId>();
            public readonly HashSet<Guid> WallIds = new HashSet<Guid>();
            public readonly HashSet<Guid> StairIds = new HashSet<Guid>();
            public readonly HashSet<Guid> RoomIds = new HashSet<Guid>();
            public readonly HashSet<Guid> CompIds = new HashSet<Guid>();
            public List<OpeningRecord> Openings = new List<OpeningRecord>();
            public List<StairRecord> Stairs = new List<StairRecord>();
            public List<RoomRecord> Rooms = new List<RoomRecord>();
            public List<ComponentRecord> Comps = new List<ComponentRecord>();
        }

        /// <summary>True when the most recent <see cref="PushAll"/> had a group fail (locked/unwritable
        /// floor file) — the watcher backs off instead of retrying after every command.</summary>
        public static bool LastRunHadFailures { get; private set; }

        /// <summary>Push every Glenley entity drawn over a floor xref into its floor file. Returns the
        /// number of entities migrated (0 = nothing sat over an xref). Host must be the active doc.</summary>
        public static int PushAll(Document hostDoc)
        {
            LastRunHadFailures = false;
            var groups = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);

            Txn.Run((tr, db) =>
            {
                List<FloorRegion> regions = FloorRegions(tr, db);
                if (regions.Count == 0)
                    return;

                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                foreach (ObjectId oid in ms)
                {
                    if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent))
                        continue;
                    if (ent is BlockReference br
                        && tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) is BlockTableRecord bd
                        && bd.IsFromExternalReference)
                        continue;   // the xrefs themselves
                    string marker = WallXData.Marker(ent);
                    if (marker == null || StaysInHost(marker))
                        continue;

                    Point3d c;
                    try
                    {
                        Extents3d ex = ent.GeometricExtents;
                        c = new Point3d((ex.MinPoint.X + ex.MaxPoint.X) / 2, (ex.MinPoint.Y + ex.MaxPoint.Y) / 2, 0);
                    }
                    catch { continue; }

                    FloorRegion hitR = null;
                    foreach (FloorRegion r in regions)
                        if (c.X >= r.Min.X && c.X <= r.Max.X && c.Y >= r.Min.Y && c.Y <= r.Max.Y
                            && (hitR == null || r.Area < hitR.Area))
                            hitR = r;
                    if (hitR == null)
                        continue;   // host-native geometry in a clear area — stays

                    if (!groups.TryGetValue(hitR.Abs, out Group g))
                        groups[hitR.Abs] = g = new Group { Rel = hitR.Rel, Abs = hitR.Abs, Offset = hitR.Offset };
                    g.Ids.Add(oid);
                    if (marker == WallXData.AxisMarker && WallXData.ReadAxis(ent, out Guid wid, out _, out _, out _))
                        g.WallIds.Add(wid);
                    else if (marker == WallXData.StairMarker && WallXData.TryReadId(ent, WallXData.StairMarker, out Guid sid))
                        g.StairIds.Add(sid);
                    else if ((marker == WallXData.RoomMarker || marker == WallXData.RoomTagMarker)
                             && WallXData.TryReadId(ent, marker, out Guid rid))
                        g.RoomIds.Add(rid);
                    else if (marker == WallXData.CompMarker && WallXData.TryReadId(ent, WallXData.CompMarker, out Guid cid))
                        g.CompIds.Add(cid);
                }

                if (groups.Count == 0)
                    return;

                // The records the moved geometry owns — carried into the floor file's dictionaries.
                List<OpeningRecord> allOps = OpeningStore.LoadAll(tr, db);
                List<RoomRecord> allRooms = RoomStore.LoadAll(tr, db);
                List<ComponentRecord> allComps = ComponentStore.LoadAll(tr, db);
                foreach (Group g in groups.Values)
                {
                    g.Openings = allOps.Where(o => g.WallIds.Contains(o.HostId)).ToList();
                    g.Stairs = g.StairIds.Select(id => StairStore.Load(tr, db, id)).Where(r => r != null).ToList();
                    g.Rooms = allRooms.Where(r => g.RoomIds.Contains(r.Id)).ToList();
                    g.Comps = allComps.Where(cc => g.CompIds.Contains(cc.Id)).ToList();
                }
            });

            int pushed = 0;
            foreach (Group g in groups.Values)
            {
                if (g.Ids.Count == 0)
                    continue;
                if (!PushGroup(hostDoc, g))
                {
                    LastRunHadFailures = true;   // locked file (REFEDIT / sync) — host copy stays
                    continue;
                }

                // The floor file now owns everything — remove the originals from the host.
                WallReactor.Suspend();
                SectionReactor.Suspend();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        foreach (ObjectId oid in g.Ids)
                            if (!oid.IsErased && tr.GetObject(oid, OpenMode.ForWrite, false, true) is Entity e)
                                e.Erase();
                        foreach (OpeningRecord o in g.Openings) OpeningStore.Remove(tr, db, o.Id);
                        foreach (StairRecord s in g.Stairs) StairStore.Remove(tr, db, s.Id);
                        foreach (RoomRecord r in g.Rooms) RoomStore.Remove(tr, db, r.Id);
                        foreach (ComponentRecord c in g.Comps) ComponentStore.Remove(tr, db, c.Id);
                    });
                }
                finally
                {
                    SectionReactor.Resume();
                    WallReactor.Resume();
                }
                pushed += g.Ids.Count;
                Msg(hostDoc, $"[project] {g.Ids.Count} entity(ies) pushed into {g.Rel}" +
                             (g.Openings.Count > 0 ? $" (+{g.Openings.Count} opening record(s))" : "") + ".");
            }
            return pushed;
        }

        /// <summary>The host-space rectangle each floor xref occupies (extents inflated a little, so
        /// walls drawn along an edge still count as "over" the floor).</summary>
        private static List<FloorRegion> FloorRegions(Transaction tr, Database db)
        {
            const double margin = 1000.0;
            var res = new List<FloorRegion>();
            var floorByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Level l in BuildingModel.Load(tr, db))
                if (!string.IsNullOrEmpty(l.SourceFile))
                {
                    string abs = ProjectModel.Resolve(db, l.SourceFile);
                    if (abs != null && !floorByPath.ContainsKey(abs)) floorByPath[abs] = l.SourceFile;
                }
            if (floorByPath.Count == 0)
                return res;

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is BlockReference br)) continue;
                if (!(tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) is BlockTableRecord btr)
                    || !btr.IsFromExternalReference) continue;
                string p = btr.PathName ?? "";
                if (!Path.IsPathRooted(p))
                {
                    string dir = ProjectModel.ProjectDir(db);
                    if (dir == null) continue;
                    p = Path.Combine(dir, p);
                }
                string full;
                try { full = Path.GetFullPath(p); } catch { continue; }
                if (!floorByPath.TryGetValue(full, out string rel)) continue;
                try
                {
                    Extents3d ex = br.GeometricExtents;
                    res.Add(new FloorRegion
                    {
                        Rel = rel,
                        Abs = full,
                        Offset = br.Position.GetAsVector(),
                        Min = new Point3d(ex.MinPoint.X - margin, ex.MinPoint.Y - margin, 0),
                        Max = new Point3d(ex.MaxPoint.X + margin, ex.MaxPoint.Y + margin, 0),
                        Area = (ex.MaxPoint.X - ex.MinPoint.X) * (ex.MaxPoint.Y - ex.MinPoint.Y),
                    });
                }
                catch { /* an empty xref has no extents — nothing can sit "over" it */ }
            }
            return res;
        }

        /// <summary>Clone one group into its floor file (open tab's live db, else side-loaded), shift
        /// to file coordinates, write the carried records, heal, save. False on failure.</summary>
        private static bool PushGroup(Document hostDoc, Group g)
        {
            Database hostDb = hostDoc.Database;
            Database prevWdb = HostApplicationServices.WorkingDatabase;
            WallReactor.Suspend();
            SectionReactor.Suspend();
            try
            {
                Document open = FindOpenDoc(g.Abs);
                if (open != null)
                {
                    using (open.LockDocument())
                    {
                        CloneInto(hostDb, open.Database, g, prevWdb);
                        open.Database.SaveAs(g.Abs, true, DwgVersion.Current, open.Database.SecurityParameters);
                    }
                    return true;
                }
                using (var side = new Database(false, true))
                {
                    side.ReadDwgFile(g.Abs, FileOpenMode.OpenForReadAndAllShare, true, null);
                    side.CloseInput(true);
                    CloneInto(hostDb, side, g, prevWdb);
                    side.SaveAs(g.Abs, DwgVersion.Current);
                }
                return true;
            }
            catch (System.Exception ex)
            {
                Msg(hostDoc, $"[project] push into {g.Rel} failed: {ex.Message} — the host copy was kept.");
                return false;
            }
            finally
            {
                HostApplicationServices.WorkingDatabase = prevWdb;
                SectionReactor.Resume();
                WallReactor.Resume();
            }
        }

        private static void CloneInto(Database src, Database dest, Group g, Database prevWdb)
        {
            ObjectId destMs;
            using (Transaction t = dest.TransactionManager.StartTransaction())
            {
                destMs = ((BlockTable)t.GetObject(dest.BlockTableId, OpenMode.ForRead))[BlockTableRecord.ModelSpace];
                t.Commit();
            }

            var ids = new ObjectIdCollection(g.Ids.ToArray());
            var map = new IdMapping();
            src.WblockCloneObjects(ids, destMs, map, DuplicateRecordCloning.Ignore, false);

            HostApplicationServices.WorkingDatabase = dest;   // hatches/regions in the heal evaluate here
            using (Transaction t = dest.TransactionManager.StartTransaction())
            {
                var disp = Matrix3d.Displacement(-g.Offset);
                foreach (IdPair pair in map)
                    if (pair.IsPrimary && pair.IsCloned
                        && t.GetObject(pair.Value, OpenMode.ForWrite, false, true) is Entity e)
                        e.TransformBy(disp);

                foreach (OpeningRecord o in g.Openings)          // host-relative → no shift
                    OpeningStore.Save(t, dest, o);
                foreach (StairRecord s in g.Stairs)
                {
                    for (int i = 0; i < s.Path.Count; i++) s.Path[i] = s.Path[i] - g.Offset;
                    StairStore.Save(t, dest, s);
                }
                foreach (RoomRecord r in g.Rooms)
                {
                    if (r.Boundary.Count < 3)
                        continue;   // never propagate a degenerate room record into a floor file
                    r.Seed -= g.Offset;
                    r.TagLoc -= g.Offset;
                    for (int i = 0; i < r.Boundary.Count; i++) r.Boundary[i] = r.Boundary[i] - g.Offset;
                    RoomStore.Save(t, dest, r);
                }
                foreach (ComponentRecord c in g.Comps)
                {
                    c.Position -= g.Offset;
                    ComponentStore.Save(t, dest, c);
                }

                WallHealer.HealAll(t, dest);   // regenerate faces/symbols properly in file coords
                t.Commit();
            }
            HostApplicationServices.WorkingDatabase = prevWdb;
        }

        private static Document FindOpenDoc(string absPath)
        {
            foreach (Document d in Application.DocumentManager)
            {
                try
                {
                    if (string.Equals(Path.GetFullPath(d.Database.Filename), absPath,
                                      StringComparison.OrdinalIgnoreCase))
                        return d;
                }
                catch { }
            }
            return null;
        }

        private static void Msg(Document doc, string s)
        {
            try { doc?.Editor.WriteMessage("\n" + s); } catch { }
        }
    }
}
