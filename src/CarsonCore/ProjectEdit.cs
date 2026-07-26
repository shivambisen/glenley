using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Stage-13 cross-file edit routing: lets a CC command issued in the HOST act on a floor that
    /// lives in its own xref'd DWG. An xref is a read-only display, so the edit can't happen on the
    /// xref itself — instead the pick is hit-tested to a floor file, translated into that file's
    /// coordinates, executed against that file's DATABASE (the open tab's live db when the floor is
    /// open, else side-loaded), healed there, and saved. The ProjectWatcher then reloads the host's
    /// xref and regenerates stale sections — so from the user's side, the edit "happened in the
    /// host and kept saving into the xref file".
    /// </summary>
    public static class ProjectEdit
    {
        /// <summary>A floor xref under a picked host point: its file + the display offset
        /// (host coords = file coords + <see cref="Offset"/>).</summary>
        public sealed class FloorHit
        {
            public string File = "";       // manifest-relative
            public string AbsPath = "";
            public Vector3d Offset;        // the xref's insertion in the host
        }

        /// <summary>True while a REFEDIT (edit-reference-in-place) session is open — the xref source
        /// file is locked by AutoCAD, so file-routed edits and pushes must wait for REFCLOSE.</summary>
        public static bool InRefEdit()
        {
            try { return !string.IsNullOrEmpty(Convert.ToString(Application.GetSystemVariable("REFEDITNAME"))); }
            catch { return false; }
        }

        /// <summary>Which file-bound floor's xref the pick sits over — containment in the xref's
        /// extents (smallest wins; a small margin catches edge walls). Null when the pick isn't over
        /// any floor xref, i.e. the command should act on the host natively.</summary>
        public static FloorHit HitTest(Transaction tr, Database db, Point3d pick)
        {
            const double margin = 500.0;
            var floorByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Level l in BuildingModel.Load(tr, db))
                if (!string.IsNullOrEmpty(l.SourceFile))
                {
                    string abs = ProjectModel.Resolve(db, l.SourceFile);
                    if (abs != null && !floorByPath.ContainsKey(abs)) floorByPath[abs] = l.SourceFile;
                }
            if (floorByPath.Count == 0)
                return null;

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            FloorHit best = null;
            double bestArea = double.MaxValue;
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
                // FIELD FIX — an EMPTY floor xref (freshly scaffolded, nothing drawn yet) has no
                // usable extents, so it was skipped and the first walls "drawn on the new floor"
                // silently landed in the HOST instead of the floor file. Until real geometry
                // exists (or while it is still tiny), the floor claims a working square around
                // its insertion point — draw over the xref's spot and it routes correctly.
                const double emptyClaim = 12000.0;
                bool contains;
                double area;
                try
                {
                    Extents3d ex = br.GeometricExtents;
                    double w = ex.MaxPoint.X - ex.MinPoint.X, h = ex.MaxPoint.Y - ex.MinPoint.Y;
                    if (w >= 2000 || h >= 2000)
                    {
                        contains = pick.X >= ex.MinPoint.X - margin && pick.X <= ex.MaxPoint.X + margin
                                && pick.Y >= ex.MinPoint.Y - margin && pick.Y <= ex.MaxPoint.Y + margin;
                        area = w * h;
                    }
                    else
                    {
                        contains = Math.Abs(pick.X - br.Position.X) <= emptyClaim
                                && Math.Abs(pick.Y - br.Position.Y) <= emptyClaim;
                        area = 4 * emptyClaim * emptyClaim;
                    }
                }
                catch
                {
                    contains = Math.Abs(pick.X - br.Position.X) <= emptyClaim
                            && Math.Abs(pick.Y - br.Position.Y) <= emptyClaim;
                    area = 4 * emptyClaim * emptyClaim;
                }
                if (contains && area < bestArea)
                {
                    bestArea = area;
                    best = new FloorHit { File = rel, AbsPath = full, Offset = br.Position.GetAsVector() };
                }
            }
            return best;
        }

        /// <summary>Read-only visit of a floor file's database — the open tab's live db when the
        /// floor is open (so unsaved edits are seen), else side-loaded from disk.</summary>
        public static void ReadFloor(string absPath, Action<Transaction, Database> read)
        {
            Document open = FindOpenDoc(absPath);
            if (open != null)
            {
                using (open.LockDocument())
                using (Transaction t = open.Database.TransactionManager.StartTransaction())
                {
                    read(t, open.Database);
                    t.Commit();
                }
                return;
            }
            using (var side = new Database(false, true))
            {
                side.ReadDwgFile(absPath, FileOpenMode.OpenForReadAndAllShare, true, null);
                side.CloseInput(true);
                using (Transaction t = side.TransactionManager.StartTransaction())
                {
                    read(t, side);
                    t.Commit();
                }
            }
        }

        /// <summary>Run an edit INSIDE a floor file and persist it to disk. The floor's open tab is
        /// edited live when it exists (then saved, so the host xref sees it); otherwise the file is
        /// side-loaded, edited and saved back. Reactors are suspended (the heal runs explicitly in
        /// the edit callback) and WorkingDatabase is pointed at the target so hatches/regions the
        /// heal creates evaluate against the right database. False on failure (reported).</summary>
        public static bool EditFloor(string absPath, Action<Transaction, Database> edit)
        {
            if (InRefEdit())
            {
                RefEditFlow.QueueClose();   // save & close the session for the user right away
                try
                {
                    Application.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(
                        $"\n[project] {Path.GetFileName(absPath)} was locked by the in-place edit session — " +
                        "the session is being saved & closed now; run the command again.");
                }
                catch { }
                return false;
            }
            Document open = FindOpenDoc(absPath);
            Database prevWdb = HostApplicationServices.WorkingDatabase;
            WallReactor.Suspend();
            SectionReactor.Suspend();
            try
            {
                if (open != null)
                {
                    using (open.LockDocument())
                    {
                        HostApplicationServices.WorkingDatabase = open.Database;
                        try
                        {
                            using (Transaction t = open.Database.TransactionManager.StartTransaction())
                            {
                                edit(t, open.Database);
                                t.Commit();
                            }
                        }
                        finally { HostApplicationServices.WorkingDatabase = prevWdb; }
                        open.Database.SaveAs(absPath, true, DwgVersion.Current, open.Database.SecurityParameters);
                    }
                    return true;
                }

                // Never SaveAs directly over a DWG that the host currently has loaded as an
                // xref. AutoCAD can still own an input handle for that path even after this side
                // database closes its input, producing the modal "Error writing/closing file."
                // Write a complete sibling DWG first, dispose the database (closing every output
                // handle), then swap files at the OS level. A transient watcher/xref handle gets
                // three short retries; the original remains intact until the swap succeeds.
                string stagedPath = StagedSavePath(absPath);
                using (var side = new Database(false, true))
                {
                    side.ReadDwgFile(absPath, FileOpenMode.OpenForReadAndAllShare, true, null);
                    side.CloseInput(true);
                    HostApplicationServices.WorkingDatabase = side;
                    try
                    {
                        using (Transaction t = side.TransactionManager.StartTransaction())
                        {
                            edit(t, side);
                            t.Commit();
                        }
                    }
                    finally { HostApplicationServices.WorkingDatabase = prevWdb; }
                    side.SaveAs(stagedPath, DwgVersion.Current);
                }
                ReplaceSavedDwg(stagedPath, absPath);
                return true;
            }
            catch (System.Exception ex)
            {
                try
                {
                    Application.DocumentManager.MdiActiveDocument?.Editor
                        .WriteMessage($"\n[project] edit in {Path.GetFileName(absPath)} failed: {ex.Message}");
                }
                catch { }
                return false;
            }
            finally
            {
                SectionReactor.Resume();
                WallReactor.Resume();
            }
        }

        private static string StagedSavePath(string absPath)
        {
            string dir = Path.GetDirectoryName(absPath) ?? ".";
            string name = Path.GetFileNameWithoutExtension(absPath);
            return Path.Combine(dir, $".{name}.carson-{Guid.NewGuid():N}.dwg");
        }

        private static void ReplaceSavedDwg(string stagedPath, string absPath)
        {
            string backupPath = Path.ChangeExtension(absPath, ".bak");
            Exception last = null;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    File.Replace(stagedPath, absPath, backupPath, true);
                    return;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    last = ex;
                    if (attempt < 3)
                        Thread.Sleep(150 * attempt);
                }
            }

            // Deliberately keep stagedPath: it contains the completed edit while absPath is still
            // the untouched original. The command-line error names it for manual recovery.
            throw new IOException(
                "could not replace the floor DWG after 3 attempts; the original is unchanged and " +
                "the edited recovery file is " + stagedPath + ": " + last?.Message,
                last);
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
    }
}
