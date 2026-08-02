using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>One floor of the project: a Building level bound to its own DWG, xref'd into the host
    /// at <see cref="Insert"/>. FFL/height mirror the levels model (the manifest is the readable index,
    /// the NOD levels record is the truth — CCSYNC refreshes the mirror).</summary>
    public sealed class FloorEntry
    {
        public int Level;
        public string Name = "";
        public string File = "";     // relative to the project folder
        public double FFL;
        public double Height;
        public Point3d Insert;       // where the floor's xref sits in the host
    }

    /// <summary>A shared component (stair-core, lift-core, grid …) living in its own DWG and xref'd
    /// into the floors that use it.</summary>
    public sealed class ComponentEntry
    {
        public string Name = "";
        public string File = "";     // relative to the project folder
        public List<int> UsedBy = new List<int>();   // level indices whose floor files attach it
    }

    /// <summary>The project manifest: which files make up the building — host/coordinator DWG, one DWG
    /// per floor (bound to a level), and the shared component DWGs with the floors that use them.
    /// Persisted as JSON in the project folder AND mirrored into the host's NOD, so the project
    /// survives with the drawing even if the JSON is lost (and vice versa).</summary>
    public sealed class ProjectManifest
    {
        public string Project = "";
        public string Host = "";
        public List<FloorEntry> Floors = new List<FloorEntry>();
        public List<ComponentEntry> Components = new List<ComponentEntry>();

        public FloorEntry Floor(int level) => Floors.FirstOrDefault(f => f.Level == level);
        public ComponentEntry Component(string name)
            => Components.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Stage 13 — the multi-file project model. A building is organised as a HOST/coordinator DWG plus
    /// one DWG per floor plus shared component DWGs, linked by xref and described by the manifest.
    /// This class owns: manifest persistence (JSON + NOD mirror), path/xref resolution, the file-aware
    /// generalisation of the Stage-12A levels model (<see cref="EffectiveLevels"/>), and the multi-file
    /// read seam the section/elevation generator uses (<see cref="ForEachSource"/>).
    /// </summary>
    public static class ProjectModel
    {
        public const string DictName = "CARSON_PROJECT";
        private const string RecKey = "MANIFEST";
        private const int ChunkLen = 240;   // NOD mirror text chunk size (safely under DXF text limits)

        // ---- project folder & paths ----

        /// <summary>The project folder = the host DWG's folder; null while the drawing is unsaved.</summary>
        public static string ProjectDir(Database db)
        {
            try
            {
                string f = db.Filename;
                if (string.IsNullOrEmpty(f) || !Path.IsPathRooted(f)) return null;
                return Path.GetDirectoryName(Path.GetFullPath(f));
            }
            catch { return null; }
        }

        /// <summary>Whether the drawing is a real SAVED .dwg on disk. An unsaved drawing is NOT
        /// "no path": its db.Filename points at the TEMPLATE it was cloned from (acadiso.dwt in
        /// the AutoCAD program folders) — rooted, with a perfectly valid directory — so any
        /// path-presence check (<see cref="ProjectDir"/> != null) passes and file-per-floor
        /// scaffolding lands NEXT TO THE TEMPLATE. Field failure: a whole project was scaffolded
        /// beside acadiso.dwt, the floors stayed empty, and every floor-scoped read/analysis went
        /// blind for the rest of the session. The extension is the reliable tell — a database
        /// still backed by a .dwt (or an unrooted name) was never saved as a drawing.</summary>
        public static bool IsSavedDwg(Database db)
        {
            try
            {
                string f = db.Filename;
                if (string.IsNullOrEmpty(f) || !Path.IsPathRooted(f))
                    return false;
                if (!string.Equals(Path.GetExtension(f), ".dwg", StringComparison.OrdinalIgnoreCase))
                    return false;
                return File.Exists(f);
            }
            catch { return false; }
        }

        /// <summary>Manifest path: `&lt;host&gt;.ccproj.json` next to the host DWG.</summary>
        public static string ManifestPath(Database db)
        {
            string dir = ProjectDir(db);
            if (dir == null) return null;
            return Path.Combine(dir, Path.GetFileNameWithoutExtension(db.Filename) + ".ccproj.json");
        }

        /// <summary>A manifest-relative file resolved against the project folder (absolute paths pass
        /// through). Null when it can't be resolved (unsaved host).</summary>
        public static string Resolve(Database db, string file)
        {
            if (string.IsNullOrEmpty(file)) return null;
            try
            {
                if (Path.IsPathRooted(file)) return Path.GetFullPath(file);
                string dir = ProjectDir(db);
                return dir == null ? null : Path.GetFullPath(Path.Combine(dir, file));
            }
            catch { return null; }
        }

        /// <summary>An absolute path expressed relative to the project folder when it lives inside it
        /// (what the manifest stores); the absolute path otherwise.</summary>
        public static string RelativeToProject(Database db, string absPath)
        {
            string dir = ProjectDir(db);
            if (dir == null) return absPath;
            string full;
            try { full = Path.GetFullPath(absPath); } catch { return absPath; }
            string baseDir = dir.EndsWith("\\") ? dir : dir + "\\";
            return full.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase)
                ? full.Substring(baseDir.Length) : full;
        }

        // ---- manifest persistence (JSON file + NOD mirror) ----

        /// <summary>Load the manifest: the JSON in the project folder is preferred (it is the shareable,
        /// human-diffable artifact); the NOD mirror is the fallback when the JSON is missing.</summary>
        public static ProjectManifest Load(Transaction tr, Database db)
        {
            string path = ManifestPath(db);
            if (path != null && File.Exists(path))
                try
                {
                    ProjectManifest m = ManifestJson.Parse(File.ReadAllText(path));
                    if (m != null) return m;
                }
                catch { /* corrupt JSON → fall back to the NOD mirror */ }
            return LoadNod(tr, db);
        }

        /// <summary>Write the manifest to BOTH stores (NOD first — it rolls back with the transaction
        /// if the JSON write throws, keeping the two in step).</summary>
        public static void Save(Transaction tr, Database db, ProjectManifest m)
        {
            m.Floors = m.Floors.OrderBy(f => f.Level).ToList();
            m.Components = m.Components.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
            string json = ManifestJson.Write(m);
            SaveNod(tr, db, json);
            string path = ManifestPath(db);
            if (path != null)
                File.WriteAllText(path, json);
            ProjectWatcher.NotifyManifestChanged();   // membership follows the manifest
        }

        /// <summary>The NOD mirror alone — cheap (no file IO), used by the content hash on idle.</summary>
        public static ProjectManifest LoadNod(Transaction tr, Database db)
        {
            var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            if (!nod.Contains(DictName)) return null;
            var dict = (DBDictionary)tr.GetObject(nod.GetAt(DictName), OpenMode.ForRead);
            if (!dict.Contains(RecKey)) return null;
            var xrec = (Xrecord)tr.GetObject(dict.GetAt(RecKey), OpenMode.ForRead);
            TypedValue[] v = xrec.Data?.AsArray();
            if (v == null) return null;
            var sb = new StringBuilder();
            foreach (TypedValue t in v)
                if (t.TypeCode == (short)DxfCode.Text) sb.Append(Convert.ToString(t.Value));
            try { return ManifestJson.Parse(sb.ToString()); } catch { return null; }
        }

        private static void SaveNod(Transaction tr, Database db, string json)
        {
            var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            DBDictionary dict;
            if (nod.Contains(DictName))
                dict = (DBDictionary)tr.GetObject(nod.GetAt(DictName), OpenMode.ForWrite);
            else
            {
                nod.UpgradeOpen();
                dict = new DBDictionary();
                nod.SetAt(DictName, dict);
                tr.AddNewlyCreatedDBObject(dict, true);
            }
            var rb = new ResultBuffer();
            for (int i = 0; i < json.Length; i += ChunkLen)
                rb.Add(new TypedValue((int)DxfCode.Text, json.Substring(i, Math.Min(ChunkLen, json.Length - i))));
            var xrec = new Xrecord { Data = rb };
            dict.SetAt(RecKey, xrec);
            tr.AddNewlyCreatedDBObject(xrec, true);
        }

        // ---- xref inspection ----

        /// <summary>An xref definition in a database + where it is inserted in that model space.</summary>
        public sealed class XrefInfo
        {
            public ObjectId BtrId;                             // the xref's BlockTableRecord (for reloads)
            public string BlockName = "";
            public string FullPath = "";                       // resolved absolute path
            public List<Point3d> Inserts = new List<Point3d>();
        }

        /// <summary>Block name a file is xref'd under (letters/digits/_/- only).</summary>
        public static string XrefBlockName(string file)
        {
            string stem = Path.GetFileNameWithoutExtension(file);
            var sb = new StringBuilder(stem.Length);
            foreach (char c in stem)
                sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
            return sb.Length == 0 ? "XREF" : sb.ToString();
        }

        /// <summary>All xref definitions in <paramref name="db"/> with their model-space insertions.
        /// Relative xref paths resolve against <paramref name="baseDir"/> (default: the db's folder).</summary>
        public static List<XrefInfo> ListXrefs(Transaction tr, Database db, string baseDir = null)
        {
            var res = new List<XrefInfo>();
            if (baseDir == null) baseDir = ProjectDir(db) ?? "";
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            ObjectId msId = bt[BlockTableRecord.ModelSpace];
            foreach (ObjectId bid in bt)
            {
                var btr = (BlockTableRecord)tr.GetObject(bid, OpenMode.ForRead);
                if (!btr.IsFromExternalReference) continue;
                string p = btr.PathName ?? "";
                if (!Path.IsPathRooted(p) && baseDir.Length > 0) p = Path.Combine(baseDir, p);
                string full;
                try { full = Path.GetFullPath(p); } catch { full = p; }
                var info = new XrefInfo { BtrId = bid, BlockName = btr.Name, FullPath = full };
                foreach (ObjectId rid in btr.GetBlockReferenceIds(true, false))
                    if (tr.GetObject(rid, OpenMode.ForRead) is BlockReference br && br.OwnerId == msId)
                        info.Inserts.Add(br.Position);
                res.Add(info);
            }
            return res;
        }

        /// <summary>Xrefs of a DWG on disk (side-loaded read-only).</summary>
        public static List<XrefInfo> ListXrefsInFile(string absPath)
        {
            using (var side = new Database(false, true))
            {
                side.ReadDwgFile(absPath, FileOpenMode.OpenForReadAndAllShare, true, null);
                side.CloseInput(true);
                using (Transaction t = side.TransactionManager.StartTransaction())
                {
                    List<XrefInfo> res = ListXrefs(t, side, Path.GetDirectoryName(absPath));
                    t.Commit();
                    return res;
                }
            }
        }

        /// <summary>Where <paramref name="file"/>'s xref is inserted in this drawing (first model-space
        /// instance). False when the file isn't attached (or has no insertion).</summary>
        public static bool XrefOffset(Transaction tr, Database db, string file, out Vector3d off)
        {
            off = new Vector3d(0, 0, 0);
            string target = Resolve(db, file);
            if (target == null) return false;
            foreach (XrefInfo x in ListXrefs(tr, db))
                if (string.Equals(x.FullPath, target, StringComparison.OrdinalIgnoreCase) && x.Inserts.Count > 0)
                {
                    off = x.Inserts[0].GetAsVector();
                    return true;
                }
            return false;
        }

        // ---- the file-aware levels model (generalised Stage 12A) ----

        /// <summary>
        /// The Stage-13 seam over the Stage-12A model: a level whose plan lives in ANOTHER file
        /// (<see cref="Level.SourceFile"/>) has its PlanOrigin re-based to where that file's xref sits
        /// in THIS drawing — so the host display becomes the one shared coordinate space and every
        /// downstream consumer (origin matching, cut mapping, footprint transforms) works identically
        /// whether the building lives in one file or many. In-file levels pass through unchanged.
        /// Fallback when a floor xref is detached: the manifest's recorded insert, then zero.
        /// </summary>
        public static List<Level> EffectiveLevels(Transaction tr, Database db, List<Level> raw)
        {
            List<XrefInfo> xrefs = null;                 // resolved lazily — single-file models never pay
            ProjectManifest manifest = null;
            bool manifestLoaded = false;
            var eff = new List<Level>(raw.Count);
            foreach (Level l in raw)
            {
                if (string.IsNullOrEmpty(l.SourceFile)) { eff.Add(l); continue; }
                if (xrefs == null) xrefs = ListXrefs(tr, db);
                var off = new Vector3d(0, 0, 0);
                string target = Resolve(db, l.SourceFile);
                XrefInfo x = target == null ? null : xrefs.FirstOrDefault(v =>
                    string.Equals(v.FullPath, target, StringComparison.OrdinalIgnoreCase) && v.Inserts.Count > 0);
                if (x != null)
                    off = x.Inserts[0].GetAsVector();
                else
                {
                    if (!manifestLoaded) { manifest = Load(tr, db); manifestLoaded = true; }
                    FloorEntry f = manifest?.Floors.FirstOrDefault(v =>
                        string.Equals(v.File, l.SourceFile, StringComparison.OrdinalIgnoreCase));
                    if (f != null) off = f.Insert.GetAsVector();
                }
                eff.Add(new Level
                {
                    Index = l.Index,
                    Name = l.Name,
                    FFL = l.FFL,
                    Height = l.Height,
                    SlabThickness = l.SlabThickness,
                    SourceFile = l.SourceFile,
                    PlanOrigin = l.PlanOrigin + off,
                });
            }
            return eff;
        }

        // ---- multi-file model reads ----

        /// <summary>
        /// Visit every DWG the model spans: this drawing (shift zero), then each distinct floor file
        /// (side-loaded, shifted by its xref insertion so its geometry lands where the host DISPLAYS
        /// it), then the component files xref'd INTO each floor (shifted by floor + component inserts —
        /// once per instance, so a component used by three floors is read at all three positions).
        /// The visited databases are disposed after the callback: collect plain data, keep no handles.
        /// </summary>
        public static void ForEachSource(Transaction tr, Database db, Action<Transaction, Database, Vector3d> visit)
        {
            visit(tr, db, new Vector3d(0, 0, 0));

            List<Level> raw = BuildingModel.Load(tr, db);
            if (raw.All(l => string.IsNullOrEmpty(l.SourceFile))) return;

            string hostFull = null;
            try { hostFull = string.IsNullOrEmpty(db.Filename) ? null : Path.GetFullPath(db.Filename); } catch { }

            ProjectManifest manifest = null;
            bool manifestLoaded = false;
            List<XrefInfo> hostXrefs = ListXrefs(tr, db);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Level l in raw)
            {
                if (string.IsNullOrEmpty(l.SourceFile)) continue;
                string abs = Resolve(db, l.SourceFile);
                if (abs == null || !File.Exists(abs) || !visited.Add(abs)) continue;
                if (hostFull != null && string.Equals(abs, hostFull, StringComparison.OrdinalIgnoreCase)) continue;

                // Same offset rule as EffectiveLevels: xref insertion, else manifest insert, else zero.
                var shift = new Vector3d(0, 0, 0);
                XrefInfo x = hostXrefs.FirstOrDefault(v =>
                    string.Equals(v.FullPath, abs, StringComparison.OrdinalIgnoreCase) && v.Inserts.Count > 0);
                if (x != null)
                    shift = x.Inserts[0].GetAsVector();
                else
                {
                    if (!manifestLoaded) { manifest = Load(tr, db); manifestLoaded = true; }
                    FloorEntry f = manifest?.Floors.FirstOrDefault(v =>
                        string.Equals(v.File, l.SourceFile, StringComparison.OrdinalIgnoreCase));
                    if (f != null) shift = f.Insert.GetAsVector();
                }

                var chain = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { abs };
                if (hostFull != null) chain.Add(hostFull);
                VisitFile(abs, shift, visit, chain, 0);
            }
        }

        private static void VisitFile(string abs, Vector3d shift,
                                      Action<Transaction, Database, Vector3d> visit,
                                      HashSet<string> chain, int depth)
        {
            try
            {
                using (var side = new Database(false, true))
                {
                    side.ReadDwgFile(abs, FileOpenMode.OpenForReadAndAllShare, true, null);
                    side.CloseInput(true);
                    using (Transaction t = side.TransactionManager.StartTransaction())
                    {
                        visit(t, side, shift);
                        if (depth < 2)   // floor → component (→ one nested level of component-in-component)
                            foreach (XrefInfo x in ListXrefs(t, side, Path.GetDirectoryName(abs)))
                            {
                                if (!File.Exists(x.FullPath) || chain.Contains(x.FullPath)) continue;
                                foreach (Point3d ins in x.Inserts)
                                {
                                    chain.Add(x.FullPath);
                                    VisitFile(x.FullPath, shift + ins.GetAsVector(), visit, chain, depth + 1);
                                    chain.Remove(x.FullPath);
                                }
                            }
                        t.Commit();
                    }
                }
            }
            catch (System.Exception ex)
            {
                try
                {
                    Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument?
                        .Editor.WriteMessage($"\n[project] Could not read '{Path.GetFileName(abs)}': {ex.Message}");
                }
                catch { }
            }
        }

        /// <summary>Every wall centerline across all project files, shifted to host display coords —
        /// for commands (CCELEVATION extents) that need the building footprint without a full collect.</summary>
        public static List<List<Point3d>> AllWallCenterlines(Transaction tr, Database db)
        {
            var res = new List<List<Point3d>>();
            ForEachSource(tr, db, (t, d, shift) =>
            {
                foreach (WallMaster m in WallBuilder.EnumerateMasters(t, d))
                {
                    if (m.Centerline == null || m.Centerline.Count == 0) continue;
                    var pts = new List<Point3d>(m.Centerline.Count);
                    foreach (Point3d p in m.Centerline) pts.Add(p + shift);
                    res.Add(pts);
                }
            });
            return res;
        }

        // ---- file creation & xref attachment ----

        /// <summary>Create a blank DWG (a floor/component file about to be drawn).</summary>
        public static void CreateEmptyDwg(string absPath)
        {
            using (var d = new Database(true, true))
                d.SaveAs(absPath, DwgVersion.Current);
        }

        /// <summary>Attach <paramref name="absPath"/> as an xref in THIS drawing at
        /// <paramref name="insert"/>, reusing the definition if already attached once.</summary>
        public static ObjectId AttachIntoHost(Transaction tr, Database db, string absPath, Point3d insert)
        {
            string name = XrefBlockName(absPath);
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            ObjectId btrId = bt.Has(name) ? bt[name] : db.AttachXref(absPath, name);
            var br = new BlockReference(insert, btrId);
            return Txn.AppendToModelSpace(tr, db, br);
        }

        /// <summary>Attach a component xref into a floor FILE on disk: side-load, attach at
        /// <paramref name="insert"/> (the floor's plan origin in file coords), save back.
        /// False = already attached there; IO/attach errors surface to the caller.</summary>
        public static bool AttachIntoFile(string floorAbs, string compAbs, Point3d insert)
        {
            Database prev = HostApplicationServices.WorkingDatabase;
            using (var side = new Database(false, true))
            {
                side.ReadDwgFile(floorAbs, FileOpenMode.OpenForReadAndAllShare, true, null);
                side.CloseInput(true);
                HostApplicationServices.WorkingDatabase = side;   // AttachXref resolves against this
                try
                {
                    string name = XrefBlockName(compAbs);
                    using (Transaction t = side.TransactionManager.StartTransaction())
                    {
                        var bt = (BlockTable)t.GetObject(side.BlockTableId, OpenMode.ForRead);
                        if (bt.Has(name)) { t.Commit(); return false; }
                        ObjectId btrId = side.AttachXref(compAbs, name);
                        var br = new BlockReference(insert, btrId);
                        var msr = (BlockTableRecord)t.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                        msr.AppendEntity(br);
                        t.AddNewlyCreatedDBObject(br, true);
                        t.Commit();
                    }
                    side.SaveAs(floorAbs, DwgVersion.Current);
                    return true;
                }
                finally { HostApplicationServices.WorkingDatabase = prev; }
            }
        }
    }

    /// <summary>Minimal deterministic JSON for the manifest — no external dependency (.NET 4.8 inside
    /// AutoCAD). Writes a stable, human-diffable layout; parses the subset it writes (objects, arrays,
    /// strings, numbers, booleans, null). Culture-invariant throughout.</summary>
    internal static class ManifestJson
    {
        // ---- write ----

        public static string Write(ProjectManifest m)
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"project\": ").Append(Str(m.Project)).Append(",\n");
            sb.Append("  \"host\": ").Append(Str(m.Host)).Append(",\n");
            sb.Append("  \"floors\": [");
            for (int i = 0; i < m.Floors.Count; i++)
            {
                FloorEntry f = m.Floors[i];
                sb.Append(i == 0 ? "\n" : ",\n")
                  .Append("    { \"level\": ").Append(f.Level)
                  .Append(", \"name\": ").Append(Str(f.Name))
                  .Append(", \"file\": ").Append(Str(f.File))
                  .Append(", \"ffl\": ").Append(Num(f.FFL))
                  .Append(", \"height\": ").Append(Num(f.Height))
                  .Append(", \"insert\": [").Append(Num(f.Insert.X)).Append(", ").Append(Num(f.Insert.Y)).Append("] }");
            }
            sb.Append(m.Floors.Count > 0 ? "\n  " : "").Append("],\n");
            sb.Append("  \"components\": [");
            for (int i = 0; i < m.Components.Count; i++)
            {
                ComponentEntry c = m.Components[i];
                sb.Append(i == 0 ? "\n" : ",\n")
                  .Append("    { \"name\": ").Append(Str(c.Name))
                  .Append(", \"file\": ").Append(Str(c.File))
                  .Append(", \"usedBy\": [").Append(string.Join(", ", c.UsedBy)).Append("] }");
            }
            sb.Append(m.Components.Count > 0 ? "\n  " : "").Append("]\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        private static string Num(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);

        private static string Str(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        // ---- parse ----

        public static ProjectManifest Parse(string text)
        {
            int i = 0;
            if (!(ParseValue(text, ref i) is Dictionary<string, object> o)) return null;
            var m = new ProjectManifest { Project = S(o, "project"), Host = S(o, "host") };
            if (o.TryGetValue("floors", out object fv) && fv is List<object> fl)
                foreach (object it in fl)
                    if (it is Dictionary<string, object> f)
                        m.Floors.Add(new FloorEntry
                        {
                            Level = (int)Math.Round(N(f, "level")),
                            Name = S(f, "name"),
                            File = S(f, "file"),
                            FFL = N(f, "ffl"),
                            Height = N(f, "height"),
                            Insert = Pt(f, "insert"),
                        });
            if (o.TryGetValue("components", out object cv) && cv is List<object> cl)
                foreach (object it in cl)
                    if (it is Dictionary<string, object> c)
                    {
                        var e = new ComponentEntry { Name = S(c, "name"), File = S(c, "file") };
                        if (c.TryGetValue("usedBy", out object uv) && uv is List<object> ul)
                            foreach (object u in ul)
                                if (u is double du) e.UsedBy.Add((int)Math.Round(du));
                        m.Components.Add(e);
                    }
            m.Floors.Sort((a, b) => a.Level.CompareTo(b.Level));
            return m;
        }

        private static string S(Dictionary<string, object> o, string k)
            => o.TryGetValue(k, out object v) && v is string s ? s : "";

        private static double N(Dictionary<string, object> o, string k)
            => o.TryGetValue(k, out object v) && v is double d ? d : 0.0;

        private static Point3d Pt(Dictionary<string, object> o, string k)
        {
            if (o.TryGetValue(k, out object v) && v is List<object> l
                && l.Count >= 2 && l[0] is double x && l[1] is double y)
                return new Point3d(x, y, 0);
            return Point3d.Origin;
        }

        private static object ParseValue(string s, ref int i)
        {
            SkipWs(s, ref i);
            if (i >= s.Length) throw new FormatException("json: unexpected end");
            char c = s[i];
            if (c == '{')
            {
                i++;
                var o = new Dictionary<string, object>();
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return o; }
                while (true)
                {
                    SkipWs(s, ref i);
                    string key = ParseString(s, ref i);
                    SkipWs(s, ref i);
                    if (i >= s.Length || s[i] != ':') throw new FormatException("json: ':' expected");
                    i++;
                    o[key] = ParseValue(s, ref i);
                    SkipWs(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == '}') { i++; return o; }
                    throw new FormatException("json: ',' or '}' expected");
                }
            }
            if (c == '[')
            {
                i++;
                var l = new List<object>();
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(ParseValue(s, ref i));
                    SkipWs(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == ']') { i++; return l; }
                    throw new FormatException("json: ',' or ']' expected");
                }
            }
            if (c == '"') return ParseString(s, ref i);
            if (c == 't' && Match(s, ref i, "true")) return true;
            if (c == 'f' && Match(s, ref i, "false")) return false;
            if (c == 'n' && Match(s, ref i, "null")) return null;
            int start = i;
            while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '-' || s[i] == '+' || s[i] == '.' || s[i] == 'e' || s[i] == 'E'))
                i++;
            if (i == start) throw new FormatException($"json: unexpected '{c}'");
            return double.Parse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        private static string ParseString(string s, ref int i)
        {
            if (i >= s.Length || s[i] != '"') throw new FormatException("json: string expected");
            i++;
            var sb = new StringBuilder();
            while (i < s.Length && s[i] != '"')
            {
                char c = s[i++];
                if (c == '\\' && i < s.Length)
                {
                    char e = s[i++];
                    switch (e)
                    {
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (i + 4 <= s.Length && int.TryParse(s.Substring(i, 4), NumberStyles.HexNumber,
                                                                  CultureInfo.InvariantCulture, out int cp))
                            { sb.Append((char)cp); i += 4; }
                            break;
                        default: sb.Append(e); break;   // \" \\ \/
                    }
                }
                else sb.Append(c);
            }
            if (i >= s.Length) throw new FormatException("json: unterminated string");
            i++;
            return sb.ToString();
        }

        private static bool Match(string s, ref int i, string word)
        {
            if (i + word.Length > s.Length || string.CompareOrdinal(s, i, word, 0, word.Length) != 0)
                return false;
            i += word.Length;
            return true;
        }

        private static void SkipWs(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }
    }
}
