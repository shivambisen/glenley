#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(CarsonCore.CheckpointCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Stage 19e — checkpoints (ai-controller.md §7): a SNAPSHOT before each AI edit, one-click
    /// restore. Taken automatically by the executor before the FIRST mutating tool of a turn:
    /// every project floor/component DWG is copied into <c>.cccheckpoints\</c> (the xref-per-floor
    /// model makes the real edits file-based, so file copies ARE the drawing state), and the host's
    /// model-space handles + section-view ids are recorded. Restore copies the files back (the
    /// project watcher reloads the xrefs), erases host entities ADDED since the snapshot (sections,
    /// annotations, hatches — the host is mostly derived output) and drops section-view records
    /// added since, so a restored view doesn't resurrect on the next update. Host entities
    /// MODIFIED in place are the one thing a restore cannot revert — the result message says so.
    /// </summary>
    internal static class Checkpoints
    {
        internal sealed class Checkpoint
        {
            public int Seq;
            public string Label = "";
            public DateTime At;
            public string Dir = "";
            public List<(string Abs, string Bak)> Files = new List<(string, string)>();
            public HashSet<string> HostHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<Guid> ViewIds = new HashSet<Guid>();
        }

        private const int Keep = 8;   // checkpoint folders kept on disk
        private static readonly List<Checkpoint> stack = new List<Checkpoint>();
        private static int seq;

        internal static int Count => stack.Count;
        internal static Checkpoint? Last => stack.Count > 0 ? stack[stack.Count - 1] : null;

        /// <summary>Take a checkpoint of the whole project state (call on the main thread).
        /// Returns a one-line summary, or "" when nothing could be snapshotted.</summary>
        internal static string Take(string label)
        {
            try
            {
                var cp = new Checkpoint { Seq = ++seq, Label = label, At = DateTime.Now };
                Txn.Run((tr, db) =>
                {
                    // 1) Floor/component FILES — the real drawing state in the xref-per-floor model.
                    string? projDir = ProjectModel.ProjectDir(db);
                    if (projDir != null)
                    {
                        cp.Dir = Path.Combine(projDir, ".cccheckpoints", $"cp{cp.Seq}-{cp.At:HHmmss}");
                        Directory.CreateDirectory(cp.Dir);
                        foreach (string abs in MemberFiles(tr, db))
                        {
                            try
                            {
                                string bak = Path.Combine(cp.Dir, Path.GetFileName(abs));
                                File.Copy(abs, bak, true);
                                cp.Files.Add((abs, bak));
                            }
                            catch { /* an unsnapshottable file just isn't restorable */ }
                        }
                    }

                    // 2) HOST additive state — every model-space handle + section-view id now.
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                    foreach (ObjectId oid in ms)
                        cp.HostHandles.Add(oid.Handle.ToString());
                    foreach (SectionView v in SectionStore.LoadAll(tr, db))
                        cp.ViewIds.Add(v.Id);
                });

                stack.Add(cp);
                Prune();
                return $"checkpoint #{cp.Seq} taken before '{label}' — {cp.Files.Count} project file(s) + " +
                       "host state snapshotted (RESTORE undoes this AI change)";
            }
            catch (System.Exception ex)
            {
                return "checkpoint failed: " + ex.Message + " — the change will proceed WITHOUT a restore point";
            }
        }

        /// <summary>Restore the most recent checkpoint (call on the main thread). Returns a
        /// summary of exactly what was and wasn't reverted.</summary>
        internal static string RestoreLast()
        {
            Checkpoint? cp = Last;
            if (cp == null)
                return "no checkpoint to restore — one is taken automatically before each AI change";
            stack.RemoveAt(stack.Count - 1);

            int filesOk = 0;
            var locked = new List<string>();
            int erased = 0, viewsDropped = 0;

            WallReactor.Suspend();
            try
            {
                // Floor/component files back to their snapshots — the watcher reloads the xrefs.
                foreach ((string abs, string bak) in cp.Files)
                {
                    try { File.Copy(bak, abs, true); filesOk++; }
                    catch { locked.Add(Path.GetFileName(abs)); }
                }

                // Host: erase entities ADDED since the snapshot; drop section-view records added
                // since (otherwise the next update_views would redraw the erased view).
                Txn.Run((tr, db) =>
                {
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                    var added = new List<ObjectId>();
                    foreach (ObjectId oid in ms)
                        if (!cp.HostHandles.Contains(oid.Handle.ToString()))
                            added.Add(oid);
                    foreach (ObjectId oid in added)
                    {
                        try
                        {
                            ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();
                            erased++;
                        }
                        catch { }
                    }
                    foreach (SectionView v in SectionStore.LoadAll(tr, db).Where(v => !cp.ViewIds.Contains(v.Id)).ToList())
                    {
                        try { SectionStore.Remove(tr, db, v.Id); viewsDropped++; } catch { }
                    }
                });
            }
            finally
            {
                WallReactor.Resume();
                WallReactor.Start();
            }

            string msg = $"checkpoint #{cp.Seq} ('{cp.Label}', {cp.At:HH:mm:ss}) restored: " +
                         $"{filesOk} project file(s) reverted, {erased} host entit{(erased == 1 ? "y" : "ies")} " +
                         "added since removed" +
                         (viewsDropped > 0 ? $", {viewsDropped} view record(s) dropped" : "");
            if (locked.Count > 0)
                msg += $". NOT reverted (file in use): {string.Join(", ", locked)} — close that tab and restore again";
            msg += ". Host entities modified in place (not added) are not reverted.";
            return msg;
        }

        private static List<string> MemberFiles(Transaction tr, Database db)
        {
            var files = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ProjectManifest? m = null;
            try { m = ProjectModel.Load(tr, db); } catch { }
            if (m == null)
                return files;
            foreach (FloorEntry f in m.Floors)
            {
                string? abs = ProjectModel.Resolve(db, f.File);
                if (abs != null && File.Exists(abs) && seen.Add(abs)) files.Add(abs);
            }
            foreach (ComponentEntry c in m.Components)
            {
                string? abs = ProjectModel.Resolve(db, c.File);
                if (abs != null && File.Exists(abs) && seen.Add(abs)) files.Add(abs);
            }
            return files;
        }

        /// <summary>Keep the last <see cref="Keep"/> snapshot folders; older ones are disk noise.</summary>
        private static void Prune()
        {
            while (stack.Count > Keep)
            {
                Checkpoint old = stack[0];
                stack.RemoveAt(0);
                try { if (old.Dir.Length > 0 && Directory.Exists(old.Dir)) Directory.Delete(old.Dir, true); }
                catch { }
            }
        }
    }

    /// <summary>Command-line parity for the palette's RESTORE button.</summary>
    public class CheckpointCommands
    {
        [CommandMethod("CCRESTORE")]
        public void CcRestore()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            ed.WriteMessage("\n" + Checkpoints.RestoreLast());
        }

        [CommandMethod("CCCHECKPOINT")]
        public void CcCheckpoint()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            ed.WriteMessage("\n" + Checkpoints.Take("manual checkpoint"));
        }
    }
}
