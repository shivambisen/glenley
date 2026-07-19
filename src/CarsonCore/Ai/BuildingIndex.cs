#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>One indexed CC object (or view) — Cursor's "symbol" (ai-controller.md §3).</summary>
    public sealed class IndexRecord
    {
        public string Key = "";        // File|Handle|shift — unique per displayed instance
        public string File = "";       // project-relative source DWG ("" = the host drawing)
        public string Handle = "";     // entity handle IN ITS FILE ("" for store-only records)
        public string Guid = "";       // Glenley record/master id when the object has one
        public int Level = -1;         // level index (-1 = unknown / not level-bound)
        public string Type = "";       // wall|column|door|window|room|stair|beam|slab|plinth|parapet|component|section|elevation
        public string Sub = "";        // subtype: wall role, opening/stair type key, component family
        public string Layer = "";
        public string Room = "";       // containing room's display name ("" when none)
        public double[] Bbox = new double[4];   // minX,minY,maxX,maxY in HOST display coords
        public string Params = "";     // compact "k=v" pairs from XData / the record
        public string Desc = "";       // short deterministic description (the semantic layer's text)
        public float[] Vec = System.Array.Empty<float>();   // local embedding of Desc
        // Provenance — filled by the LISP-editorial stages; reserved so the schema is stable.
        public string LspBlockId = "";
        public string LineRange = "";
    }

    /// <summary>Structured filter for <see cref="BuildingIndex.Query"/>. All set fields must
    /// match; Text additionally ranks by semantic similarity.</summary>
    public sealed class IndexFilter
    {
        public int? Level;
        public string? Type;      // matches Type OR Sub (so type=wc finds components)
        public string? File;      // substring match on the project-relative file
        public string? Layer;
        public string? Room;      // substring match on the room name
        public string? Text;      // NL retrieval over Desc embeddings
        public int Limit = 25;
    }

    /// <summary>
    /// Stage 15 — the BUILDING INDEX (ai-controller.md §3): a persistent index of every CC object
    /// across ALL project files (host + side-loaded floor/component DWGs, one entry per displayed
    /// instance, host coordinates), each with a short deterministic description embedded LOCALLY
    /// (feature-hashed vector — retrieval, not design; no network). This is the substrate the
    /// Stage-16 target finder queries.
    ///
    /// Freshness: <see cref="IndexTracker"/> marks entries dirty on add/move/edit/delete in open
    /// documents; edits that land straight in floor FILES (routed commands, auto-push) are caught
    /// by comparing each file's write time against the stamp recorded at scan. CCINDEX rebuilds
    /// everything or updates just the stale files. The index persists to
    /// &lt;host&gt;.ccindex.json in the project folder, so it survives reopen.
    /// </summary>
    public static class BuildingIndex
    {
        private const int VecDim = 128;

        private sealed class Snapshot
        {
            public string Host = "";                       // abs path of the host DWG
            public List<IndexRecord> Records = new List<IndexRecord>();
            public Dictionary<string, long> FileTicks = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        }

        private static Snapshot? current;
        private static readonly object Gate = new object();
        // Dirty state from the tracker: file abs path -> handles touched ("" = whole file).
        private static readonly Dictionary<string, HashSet<string>> dirty =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        // ---- freshness (called by IndexTracker + queried by CCINDEX) ----

        public static void MarkDirty(string absFile, string handle)
        {
            if (string.IsNullOrEmpty(absFile))
                return;
            lock (Gate)
            {
                if (!dirty.TryGetValue(absFile, out HashSet<string>? hs))
                    dirty[absFile] = hs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                hs.Add(handle ?? "");
            }
        }

        /// <summary>Files whose index entries are stale: touched by the tracker, changed on disk
        /// since their scan stamp, or never scanned. Call in host context.</summary>
        public static List<string> StaleFiles(Transaction tr, Database hostDb)
        {
            var stale = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            lock (Gate)
                foreach (string f in dirty.Keys)
                    stale.Add(f);

            Snapshot? snap = current;
            foreach (string abs in MemberFiles(tr, hostDb))
            {
                long ticks = SafeTicks(abs);
                if (snap == null || !snap.FileTicks.TryGetValue(abs, out long seen) || seen != ticks)
                    stale.Add(abs);
            }
            return stale.ToList();
        }

        /// <summary>Dirty handles per file, for CCINDEX status reporting.</summary>
        public static Dictionary<string, List<string>> DirtyReport()
        {
            lock (Gate)
                return dirty.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.OrdinalIgnoreCase);
        }

        // ---- build / update ----

        /// <summary>Full rebuild (all files) or incremental update (stale files only — records of
        /// fresh files are kept). Persists the result. Returns (records, scannedFiles).</summary>
        public static (int Records, int Scanned) Build(Transaction tr, Database hostDb, bool full)
        {
            EnsureLoaded(hostDb);
            List<string> stale = full ? MemberFiles(tr, hostDb) : StaleFiles(tr, hostDb);
            var staleSet = new HashSet<string>(stale, StringComparer.OrdinalIgnoreCase);
            if (staleSet.Count == 0 && current != null)
                return (current.Records.Count, 0);

            List<Level> levels = ProjectModel.EffectiveLevels(tr, hostDb, BuildingModel.Load(tr, hostDb));
            var snap = new Snapshot { Host = SafeFull(hostDb.Filename) ?? "" };

            // Keep fresh files' records from the previous snapshot (incremental path).
            if (!full && current != null)
                foreach (IndexRecord r in current.Records)
                {
                    string? abs = AbsOf(hostDb, r.File);
                    if (abs != null && !staleSet.Contains(abs))
                        snap.Records.Add(r);
                }

            var pending = new List<(IndexRecord Rec, Point3d Rep, bool WantsRoom)>();
            var rooms = new List<(RoomRecord Room, Vector3d Shift)>();

            ProjectModel.ForEachSource(tr, hostDb, (t, d, shift) =>
            {
                string? abs = SafeFull(d.Filename);
                string rel = ReferenceEquals(d, hostDb) ? ""
                    : (ProjectModel.RelativeToProject(hostDb, abs) ?? Path.GetFileName(abs ?? "?"));
                bool scanThis = abs == null || staleSet.Contains(abs);
                // Rooms are needed globally for containment even when their file is fresh.
                foreach (RoomRecord room in RoomStore.LoadAll(t, d))
                    rooms.Add((room, shift));
                if (!scanThis)
                    return;
                ScanSource(t, d, shift, rel, levels, pending);
                if (abs != null)
                    snap.FileTicks[abs] = SafeTicks(abs);
            });

            // Carry fresh files' tick stamps forward.
            if (!full && current != null)
                foreach (KeyValuePair<string, long> kv in current.FileTicks)
                    if (!snap.FileTicks.ContainsKey(kv.Key) && !staleSet.Contains(kv.Key))
                        snap.FileTicks[kv.Key] = kv.Value;

            // Second pass: room containment + description + embedding.
            foreach ((IndexRecord rec, Point3d rep, bool wantsRoom) in pending)
            {
                if (wantsRoom)
                    rec.Room = ContainingRoom(rooms, rep);
                if (rec.Room.Length > 0)
                    rec.Desc += $", in room {rec.Room}";
                rec.Vec = Embed(rec.Desc);
                snap.Records.Add(rec);
            }

            lock (Gate)
            {
                current = snap;
                foreach (string f in staleSet)
                    dirty.Remove(f);
                if (full)
                    dirty.Clear();
            }
            Persist(hostDb);
            return (snap.Records.Count, staleSet.Count);
        }

        // ---- query API (what the Stage-16 target finder calls) ----

        /// <summary>Self-serve freshness for chat-time consumers (@-mentions, retrieval): load the
        /// persisted snapshot, full-build when empty, incrementally refresh stale files. Best-effort
        /// — a stale index still answers, a missing one just yields no matches.</summary>
        public static void EnsureFresh(Transaction tr, Database hostDb)
        {
            try
            {
                EnsureLoaded(hostDb);
                if (Count == 0)
                    Build(tr, hostDb, full: true);
                else if (StaleFiles(tr, hostDb).Count > 0)
                    Build(tr, hostDb, full: false);
            }
            catch { }
        }

        public static List<IndexRecord> Query(Database hostDb, IndexFilter f)
        {
            EnsureLoaded(hostDb);
            Snapshot? snap = current;
            if (snap == null)
                return new List<IndexRecord>();

            IEnumerable<IndexRecord> q = snap.Records;
            if (f.Level.HasValue)
                q = q.Where(r => r.Level == f.Level.Value);
            if (!string.IsNullOrEmpty(f.Type))
            {
                string t = Normalize(f.Type!);
                q = q.Where(r => Normalize(r.Type) == t || Normalize(r.Sub) == t);
            }
            if (!string.IsNullOrEmpty(f.File))
                q = q.Where(r => r.File.IndexOf(f.File, StringComparison.OrdinalIgnoreCase) >= 0
                                 || (f.File == "host" && r.File.Length == 0));
            if (!string.IsNullOrEmpty(f.Layer))
                q = q.Where(r => string.Equals(r.Layer, f.Layer, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(f.Room))
                q = q.Where(r => r.Room.IndexOf(f.Room, StringComparison.OrdinalIgnoreCase) >= 0);

            List<IndexRecord> list = q.ToList();
            if (!string.IsNullOrEmpty(f.Text))
            {
                float[] qv = Embed(f.Text!);
                list = list.Select(r => (r, s: Cosine(qv, r.Vec)))
                           .Where(x => x.s > 0.05f)
                           .OrderByDescending(x => x.s)
                           .Select(x => x.r)
                           .ToList();
            }
            return list.Take(Math.Max(1, f.Limit)).ToList();
        }

        public static int Count => current?.Records.Count ?? 0;

        public static IEnumerable<IGrouping<string, IndexRecord>> ByType()
            => (current?.Records ?? new List<IndexRecord>()).GroupBy(r => r.Type);

        // ---- persistence ----

        private static string? IndexPath(Database hostDb)
        {
            string? dir = ProjectModel.ProjectDir(hostDb);
            if (dir == null)
                return null;
            string name = Path.GetFileNameWithoutExtension(hostDb.Filename ?? "project");
            return Path.Combine(dir, name + ".ccindex.json");
        }

        private static void Persist(Database hostDb)
        {
            try
            {
                string? path = IndexPath(hostDb);
                Snapshot? snap = current;
                if (path == null || snap == null)
                    return;
                var opts = new JsonSerializerOptions { IncludeFields = true };
                File.WriteAllText(path, JsonSerializer.Serialize(snap, opts));
            }
            catch { /* persistence is best-effort; the in-memory index still works */ }
        }

        /// <summary>Load the persisted index once per session (survives reopen). A snapshot built
        /// for a DIFFERENT host is discarded.</summary>
        public static void EnsureLoaded(Database hostDb)
        {
            if (current != null && string.Equals(current.Host, SafeFull(hostDb.Filename), StringComparison.OrdinalIgnoreCase))
                return;
            try
            {
                string? path = IndexPath(hostDb);
                if (path == null || !File.Exists(path))
                    return;
                var opts = new JsonSerializerOptions { IncludeFields = true };
                Snapshot? snap = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(path), opts);
                if (snap != null && string.Equals(snap.Host, SafeFull(hostDb.Filename), StringComparison.OrdinalIgnoreCase))
                    lock (Gate) { current = snap; }
            }
            catch { /* corrupt/old index — CCINDEX rebuilds */ }
        }

        // ---- the scanner (one source db, one display instance) ----

        private static void ScanSource(Transaction t, Database d, Vector3d shift, string rel,
                                       List<Level> levels,
                                       List<(IndexRecord, Point3d, bool)> pending)
        {
            string fileName = rel.Length == 0 ? "host" : rel;
            var handleByGuid = new Dictionary<string, string>();   // marker guid -> entity handle
            var indexedStairs = new HashSet<Guid>();               // block-indexed; store pass skips these

            var bt = (BlockTable)t.GetObject(d.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)t.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
            {
                if (!(t.GetObject(oid, OpenMode.ForRead) is Entity ent))
                    continue;
                string? marker = null;
                try { marker = WallXData.Marker(ent); } catch { }
                if (marker == null)
                    continue;

                switch (marker)
                {
                    case WallXData.AxisMarker:
                        if (WallXData.ReadAxis(ent, out Guid wid, out string role, out double ww, out _))
                        {
                            double len = (ent as Polyline)?.Length ?? 0;
                            IndexRecord r = Assign(New(ent, shift, rel, "wall", role, wid), ent, shift, levels);
                            r.Params = $"role={role} width={ww:0} length={len:0}";
                            r.Desc = $"{role.ToLowerInvariant()} wall {ww:0}mm thick, {len / 1000.0:0.0}m long, "
                                   + $"level {LevelName(levels, r.Level)}, file {fileName}";
                            handleByGuid[wid.ToString("N")] = r.Handle;
                            pending.Add((r, Rep(ent, shift), false));
                        }
                        break;

                    case WallXData.ColMarker:
                        if (WallXData.ReadCol(ent, out Guid cid, out string shape, out double a, out double b, out _))
                        {
                            IndexRecord r = Assign(New(ent, shift, rel, "column", shape, cid), ent, shift, levels);
                            r.Params = $"shape={shape} a={a:0} b={b:0}";
                            r.Desc = $"{shape.ToLowerInvariant()} column {a:0}x{b:0}, "
                                   + $"level {LevelName(levels, r.Level)}, file {fileName}";
                            pending.Add((r, Rep(ent, shift), false));
                        }
                        break;

                    case WallXData.BeamMarker:
                    case WallXData.SlabMarker:
                    case WallXData.PlinthMarker:
                    case WallXData.ParapetMarker:
                        if (WallXData.ReadStruct(ent, out string sm, out Guid sid, out int slvl, out double sw, out double sd))
                        {
                            string type = sm.ToLowerInvariant();
                            IndexRecord r = New(ent, shift, rel, type, "", sid);
                            r.Level = slvl;   // structs carry their level explicitly
                            r.Params = $"level={slvl} w={sw:0} d={sd:0}";
                            r.Desc = type == "beam" ? $"beam {sw:0}x{sd:0}, level {LevelName(levels, slvl)}, file {fileName}"
                                   : type == "slab" ? $"floor slab {sw:0}mm thick, level {LevelName(levels, slvl)}, file {fileName}"
                                   : type == "parapet" ? $"parapet wall {sw:0}mm, h {sd:0}, level {LevelName(levels, slvl)}, file {fileName}"
                                   : $"plinth/foundation band {sw:0}mm, file {fileName}";
                            SetBbox(r, ent, shift);
                            pending.Add((r, Rep(ent, shift), false));
                        }
                        break;

                    case WallXData.StairMarker:
                        // Stairs are indexed from their PLAN BLOCKS (a copied plan carries the
                        // block + self-describing XData but no NOD record — the section
                        // generator's lesson); the record store below only adds NOD-only stairs.
                        if (ent is BlockReference stbr
                            && WallXData.TryReadId(ent, WallXData.StairMarker, out Guid stid))
                        {
                            handleByGuid["stair:" + stid.ToString("N")] = ent.Handle.ToString();
                            StairRecord? sinst = null;
                            if (WallXData.TryReadStair(stbr, out StairRecord sfx))
                                sinst = sfx;
                            else
                            {
                                StairRecord? srec = StairStore.Load(t, d, stid);
                                if (srec != null && srec.Path != null && srec.Path.Count >= 2)
                                {
                                    sinst = srec;
                                    Vector3d soff = stbr.Position.GetAsVector();
                                    sinst.Path = srec.Path.Select(p => p + soff).ToList();
                                }
                            }
                            if (sinst != null && sinst.Path.Count > 0)
                            {
                                Point3d scen = new Point3d(sinst.Path.Average(p => p.X),
                                                           sinst.Path.Average(p => p.Y), 0) + shift;
                                var sr = new IndexRecord
                                {
                                    File = rel,
                                    Handle = ent.Handle.ToString(),
                                    Guid = stid.ToString("N"),
                                    Type = "stair",
                                    Sub = sinst.TypeKey,
                                    Layer = ent.Layer ?? "A-STAIR",
                                    Bbox = BoundaryBox(sinst.Path, shift),
                                    Params = $"type={sinst.TypeKey} width={sinst.Width:0} rise={sinst.Height:0} risers={sinst.Risers}",
                                };
                                sr.Key = $"{rel}|stair:{sr.Guid}|{scen.X:0},{scen.Y:0}";
                                sr.Level = NearestLevel(levels, scen);
                                sr.Desc = $"{sinst.TypeKey} stair, {sinst.Width:0}mm wide, rising {sinst.Height:0}mm " +
                                          $"({sinst.Risers} risers), level {LevelName(levels, sr.Level)}, file {fileName}";
                                pending.Add((sr, scen, true));
                                indexedStairs.Add(stid);
                            }
                        }
                        break;

                    case WallXData.RoomMarker:
                        if (WallXData.TryReadId(ent, WallXData.RoomMarker, out Guid rmid))
                            handleByGuid["room:" + rmid.ToString("N")] = ent.Handle.ToString();
                        break;

                    case WallXData.CompMarker:
                        if (WallXData.TryReadId(ent, WallXData.CompMarker, out Guid cpid))
                        {
                            string k = "comp:" + cpid.ToString("N");
                            if (!handleByGuid.ContainsKey(k))
                                handleByGuid[k] = ent.Handle.ToString();
                        }
                        break;

                    case WallXData.SymMarker:
                        if (WallXData.TryReadSymbolId(ent, out Guid opid))
                        {
                            string k = "op:" + opid.ToString("N");
                            if (!handleByGuid.ContainsKey(k))
                                handleByGuid[k] = ent.Handle.ToString();
                        }
                        break;
                }
            }

            // Store-backed objects: richer data than their plan graphics carry.
            List<WallMaster> masters = WallBuilder.EnumerateMasters(t, d);

            foreach (OpeningRecord o in OpeningStore.LoadAll(t, d))
            {
                WallMaster? host = masters.FirstOrDefault(m => m.Id == o.HostId);
                if (host == null || !WallBuilder.PointAtDist(host.Centerline, o.PosDist, out Point3d c, out _))
                    continue;
                Point3d pc = c + shift;
                var r = new IndexRecord
                {
                    File = rel,
                    Handle = handleByGuid.TryGetValue("op:" + o.Id.ToString("N"), out string? oh) ? oh! : "",
                    Guid = o.Id.ToString("N"),
                    Type = o.Family.ToLowerInvariant(),
                    Sub = o.TypeKey,
                    Layer = o.Layer,
                    Bbox = new[] { pc.X - o.Width / 2, pc.Y - o.Width / 2, pc.X + o.Width / 2, pc.Y + o.Width / 2 },
                    Params = $"type={o.TypeKey} width={o.Width:0} wall={host.Role}",
                };
                r.Key = $"{rel}|op:{r.Guid}|{shift.X:0},{shift.Y:0}";
                r.Level = NearestLevel(levels, pc);
                r.Desc = $"{r.Type} ({o.TypeKey}) {o.Width:0}mm wide in a {host.Role.ToLowerInvariant()} wall, "
                       + $"level {LevelName(levels, r.Level)}, file {fileName}";
                pending.Add((r, pc, true));
            }

            foreach (RoomRecord room in RoomStore.LoadAll(t, d))
            {
                if (room.Boundary.Count < 3)
                    continue;
                Point3d rc = Centroid(room.Boundary) + shift;
                var r = new IndexRecord
                {
                    File = rel,
                    Handle = handleByGuid.TryGetValue("room:" + room.Id.ToString("N"), out string? rh) ? rh! : "",
                    Guid = room.Id.ToString("N"),
                    Type = "room",
                    Sub = room.Type,
                    Layer = "A-AREA",
                    Bbox = BoundaryBox(room.Boundary, shift),
                    Params = $"type={room.Type} area_m2={room.Area / 1e6:0.00} doors={room.Doors.Count}",
                };
                r.Key = $"{rel}|room:{r.Guid}|{shift.X:0},{shift.Y:0}";
                r.Level = NearestLevel(levels, rc);
                string disp = !string.IsNullOrWhiteSpace(room.Name) ? room.Name : RoomTypes.Display(room.Type);
                if (string.IsNullOrWhiteSpace(disp)) disp = "room";
                r.Desc = $"room '{disp}' ({room.Type}) {room.Area / 1e6:0.0} m2 with {room.Doors.Count} door(s), "
                       + $"level {LevelName(levels, r.Level)}, file {fileName}";
                pending.Add((r, rc, false));
            }

            foreach (StairRecord s in StairStore.LoadAll(t, d))
            {
                if (s.Path.Count == 0 || indexedStairs.Contains(s.Id))
                    continue;
                Point3d sc = Centroid(s.Path) + shift;
                var r = new IndexRecord
                {
                    File = rel,
                    Handle = handleByGuid.TryGetValue("stair:" + s.Id.ToString("N"), out string? sh) ? sh! : "",
                    Guid = s.Id.ToString("N"),
                    Type = "stair",
                    Sub = s.TypeKey,
                    Layer = "A-STAIR",
                    Bbox = BoundaryBox(s.Path, shift),
                    Params = $"type={s.TypeKey} width={s.Width:0} rise={s.Height:0} risers={s.Risers}",
                };
                r.Key = $"{rel}|stair:{r.Guid}|{shift.X:0},{shift.Y:0}";
                r.Level = NearestLevel(levels, sc);
                r.Desc = $"{s.TypeKey} stair, {s.Width:0}mm wide, rising {s.Height:0}mm ({s.Risers} risers), "
                       + $"level {LevelName(levels, r.Level)}, file {fileName}";
                pending.Add((r, sc, true));
            }

            foreach (ComponentRecord cmp in ComponentStore.LoadAll(t, d))
            {
                Point3d cc = cmp.Position + shift;
                var r = new IndexRecord
                {
                    File = rel,
                    Handle = handleByGuid.TryGetValue("comp:" + cmp.Id.ToString("N"), out string? ch) ? ch! : "",
                    Guid = cmp.Id.ToString("N"),
                    Type = "component",
                    Sub = cmp.Family,
                    Layer = cmp.Layer,
                    Bbox = new[] { cc.X - 300, cc.Y - 300, cc.X + 300, cc.Y + 300 },
                    Params = $"family={cmp.Family} type={cmp.TypeKey} scale={cmp.Scale:0.##}",
                };
                r.Key = $"{rel}|comp:{r.Guid}|{shift.X:0},{shift.Y:0}";
                r.Level = NearestLevel(levels, cc);
                r.Desc = $"{cmp.Family} fixture ({cmp.TypeKey}), level {LevelName(levels, r.Level)}, file {fileName}";
                pending.Add((r, cc, true));
            }

            // Section/elevation views belong in the HOST (derived whole-building drawings) — but
            // one drawn while a floor file was active gets STORED THERE; index it wherever it is
            // and flag the misplacement so mentions/retrieval surface it.
            foreach (SectionView v in SectionStore.LoadAll(t, d))
            {
                Point3d vp = v.Placement + shift;
                var r = new IndexRecord
                {
                    File = rel,
                    Guid = v.Id.ToString("N"),
                    Type = v.Elevation ? "elevation" : "section",
                    Sub = v.Dir.ToString().ToLowerInvariant(),
                    Layer = "A-SECT",
                    Bbox = new[] { vp.X, vp.Y, vp.X, vp.Y },
                    Params = $"refLevel={v.RefLevel} dir={v.Dir}",
                    Level = v.RefLevel,
                    Desc = (v.Elevation ? $"elevation view facing {v.Dir}" : "section view")
                         + $", cut in level {LevelName(levels, v.RefLevel)}'s plan, live-updating"
                         + (rel.Length > 0
                             ? $", MISPLACED — stored in floor file {fileName} instead of the host"
                             : ""),
                };
                r.Key = $"{rel}|view:{r.Guid}|{shift.X:0},{shift.Y:0}";
                pending.Add((r, vp, false));
            }
        }

        // ---- scanner helpers ----

        private static IndexRecord New(Entity ent, Vector3d shift, string rel, string type, string sub, Guid guid)
        {
            var r = new IndexRecord
            {
                File = rel,
                Handle = ent.Handle.ToString(),
                Guid = guid == System.Guid.Empty ? "" : guid.ToString("N"),
                Type = type,
                Sub = sub,
                Layer = ent.Layer ?? "0",
            };
            r.Key = $"{rel}|{r.Handle}|{shift.X:0},{shift.Y:0}";
            return r;
        }

        private static IndexRecord Assign(IndexRecord r, Entity ent, Vector3d shift, List<Level> levels)
        {
            SetBbox(r, ent, shift);
            r.Level = NearestLevel(levels, Rep(ent, shift));
            return r;
        }

        private static void SetBbox(IndexRecord r, Entity ent, Vector3d shift)
        {
            try
            {
                Extents3d ex = ent.GeometricExtents;
                r.Bbox = new[] { ex.MinPoint.X + shift.X, ex.MinPoint.Y + shift.Y,
                                 ex.MaxPoint.X + shift.X, ex.MaxPoint.Y + shift.Y };
            }
            catch { r.Bbox = new double[4]; }
        }

        private static Point3d Rep(Entity ent, Vector3d shift)
        {
            try
            {
                Extents3d ex = ent.GeometricExtents;
                return new Point3d((ex.MinPoint.X + ex.MaxPoint.X) / 2 + shift.X,
                                   (ex.MinPoint.Y + ex.MaxPoint.Y) / 2 + shift.Y, 0);
            }
            catch { return Point3d.Origin; }
        }

        private static Point3d Centroid(IList<Point3d> pts)
        {
            double x = 0, y = 0;
            foreach (Point3d p in pts) { x += p.X; y += p.Y; }
            int n = Math.Max(1, pts.Count);
            return new Point3d(x / n, y / n, 0);
        }

        private static double[] BoundaryBox(IList<Point3d> pts, Vector3d shift)
        {
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (Point3d p in pts)
            {
                minX = Math.Min(minX, p.X + shift.X); maxX = Math.Max(maxX, p.X + shift.X);
                minY = Math.Min(minY, p.Y + shift.Y); maxY = Math.Max(maxY, p.Y + shift.Y);
            }
            return pts.Count == 0 ? new double[4] : new[] { minX, minY, maxX, maxY };
        }

        private static int NearestLevel(List<Level> levels, Point3d repHost)
        {
            int best = -1; double bd = double.MaxValue;
            foreach (Level l in levels)
            {
                double dist = new Vector2d(repHost.X - l.PlanOrigin.X, repHost.Y - l.PlanOrigin.Y).Length;
                if (dist < bd) { bd = dist; best = l.Index; }
            }
            return best;
        }

        private static string LevelName(List<Level> levels, int index)
        {
            Level? l = levels.FirstOrDefault(x => x.Index == index);
            return l == null ? index.ToString() : $"{index} ({l.Name})";
        }

        private static string ContainingRoom(List<(RoomRecord Room, Vector3d Shift)> rooms, Point3d pHost)
        {
            foreach ((RoomRecord room, Vector3d shift) in rooms)
            {
                if (room.Boundary.Count < 3)
                    continue;
                var local = new Point3d(pHost.X - shift.X, pHost.Y - shift.Y, 0);
                if (RoomGeometry.Contains(room.Boundary, local))
                {
                    string disp = !string.IsNullOrWhiteSpace(room.Name) ? room.Name : RoomTypes.Display(room.Type);
                    return string.IsNullOrWhiteSpace(disp) ? "room" : disp;
                }
            }
            return "";
        }

        private static List<string> MemberFiles(Transaction tr, Database hostDb)
        {
            var files = new List<string>();
            string? host = SafeFull(hostDb.Filename);
            if (host != null)
                files.Add(host);
            ProjectManifest? m = null;
            try { m = ProjectModel.Load(tr, hostDb); } catch { }
            if (m != null)
            {
                foreach (FloorEntry f in m.Floors)
                {
                    string? abs = ProjectModel.Resolve(hostDb, f.File);
                    if (abs != null && File.Exists(abs)) files.Add(abs);
                }
                foreach (ComponentEntry c in m.Components)
                {
                    string? abs = ProjectModel.Resolve(hostDb, c.File);
                    if (abs != null && File.Exists(abs)) files.Add(abs);
                }
            }
            return files;
        }

        private static string? AbsOf(Database hostDb, string rel)
            => rel.Length == 0 ? SafeFull(hostDb.Filename) : ProjectModel.Resolve(hostDb, rel);

        private static string? SafeFull(string? path)
        {
            try { return string.IsNullOrEmpty(path) ? null : Path.GetFullPath(path); }
            catch { return null; }
        }

        private static long SafeTicks(string? f)
        {
            try { return f != null && File.Exists(f) ? File.GetLastWriteTimeUtc(f).Ticks : 0; }
            catch { return 0; }
        }

        private static string Normalize(string s)
        {
            s = (s ?? "").Trim().ToLowerInvariant();
            return s.Length > 1 && s.EndsWith("s", StringComparison.Ordinal) ? s.Substring(0, s.Length - 1) : s;
        }

        // ---- the local embedding (deterministic feature hashing — retrieval, not design) ----

        /// <summary>Feature-hash bag-of-words into a fixed small vector, L2-normalized. Stable
        /// across runs/machines (FNV-1a, no string.GetHashCode), needs no network — similarity is
        /// token overlap weighted by rarity of collisions, plenty for candidate retrieval.</summary>
        public static float[] Embed(string text)
        {
            var vec = new float[VecDim];
            foreach (string tok in Tokenize(text))
            {
                uint h = Fnv(tok);
                int idx = (int)(h % VecDim);
                float sign = ((h >> 24) & 1) == 0 ? 1f : -1f;
                vec[idx] += sign;
            }
            double norm = 0;
            for (int i = 0; i < VecDim; i++) norm += vec[i] * vec[i];
            if (norm > 0)
            {
                float inv = (float)(1.0 / Math.Sqrt(norm));
                for (int i = 0; i < VecDim; i++) vec[i] *= inv;
            }
            return vec;
        }

        public static float Cosine(float[] a, float[] b)
        {
            if (a.Length != b.Length || a.Length == 0)
                return 0;
            float dot = 0;
            for (int i = 0; i < a.Length; i++) dot += a[i] * b[i];
            return dot;   // both are unit vectors
        }

        private static IEnumerable<string> Tokenize(string text)
        {
            var sb = new StringBuilder();
            foreach (char c in (text ?? "").ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c)) { sb.Append(c); continue; }
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
            }
            if (sb.Length > 0)
                yield return sb.ToString();
        }

        private static uint Fnv(string s)
        {
            unchecked
            {
                uint h = 2166136261;
                foreach (char c in s)
                {
                    h ^= c;
                    h *= 16777619;
                }
                return h;
            }
        }
    }
}
