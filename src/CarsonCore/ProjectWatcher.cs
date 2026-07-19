using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;

namespace CarsonCore
{
    /// <summary>
    /// Stage-13 automation: keeps the multi-file project in step with NO manual saves/reloads.
    ///
    /// - AUTO-SAVE — switching away from a modified floor/component drawing saves it to disk first
    ///   (the host reads project FILES, not open sessions, so an unsaved tab is invisible to it).
    /// - AUTO-RELOAD — when a project file changes on disk (saved here, or in another AutoCAD), the
    ///   host's xref of it is reloaded on the next idle; a changed COMPONENT reloads the floor xrefs
    ///   that use it (nested xrefs re-resolve with their parent).
    /// - AUTO-REGEN — after a reload the stale sections/elevations rebuild via the 12E reactor (the
    ///   content hash folds in project-file write times, so "stale" is detected from disk state).
    ///
    /// A FileSystemWatcher on the project folder only sets a flag — all real work runs on the UI
    /// thread at Application.Idle under a document lock. The host also reconciles whenever it is
    /// activated, which catches anything that changed while it sat in the background (or that the
    /// watcher missed). CCWATCH toggles the automation; everything degrades to the manual
    /// save + XREF-Reload workflow when off.
    /// </summary>
    public static class ProjectWatcher
    {
        private sealed class HostState
        {
            public string Dir;
            public FileSystemWatcher Fsw;
            public bool CmdHooked;
            // Member file (abs path) -> write ticks at the content the host currently shows.
            public readonly Dictionary<string, long> LastSeen = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private static bool started;
        private static bool enabled = true;                 // CCWATCH On/Off
        private static volatile bool pinged;                // FSW saw a *.dwg change (worker thread)
        private static volatile bool manifestDirty;         // manifest saved → refresh membership
        private static volatile bool pushPending;           // a host command ran → sweep for overlay to push
        private static volatile bool pushBlocked;           // last auto-push failed (locked file) → back off
        private static readonly Dictionary<Document, HostState> hosts = new Dictionary<Document, HostState>();

        /// <summary>True while a REFEDIT (edit-reference-in-place) session is open — the xref source
        /// file is locked, so pushes/reloads must wait for REFCLOSE.</summary>
        private static bool InRefEdit() => ProjectEdit.InRefEdit();

        public static bool Enabled => enabled;

        public static void SetEnabled(bool on)
        {
            enabled = on;
            if (on) pinged = true;   // reconcile promptly on re-enable
        }

        /// <summary>Called by <see cref="ProjectModel.Save"/> so membership follows the manifest.</summary>
        public static void NotifyManifestChanged() { manifestDirty = true; pinged = true; }

        // ---- lifecycle ----

        /// <summary>Attach to the document manager. Idempotent; called at plugin load.</summary>
        public static void Start()
        {
            if (started)
                return;
            started = true;
            DocumentCollection dm = Application.DocumentManager;
            dm.DocumentActivated += OnDocumentActivated;
            dm.DocumentToBeDeactivated += OnDocumentToBeDeactivated;
            dm.DocumentToBeDestroyed += OnDocumentToBeDestroyed;
            Application.Idle += OnIdle;                     // permanent, exits fast when nothing pending
            RegisterOrRefresh(dm.MdiActiveDocument);
        }

        /// <summary>Detach everything. Called from CarsonApp.Terminate.</summary>
        public static void Stop()
        {
            try
            {
                DocumentCollection dm = Application.DocumentManager;
                dm.DocumentActivated -= OnDocumentActivated;
                dm.DocumentToBeDeactivated -= OnDocumentToBeDeactivated;
                dm.DocumentToBeDestroyed -= OnDocumentToBeDestroyed;
            }
            catch { }
            try { Application.Idle -= OnIdle; } catch { }
            foreach (KeyValuePair<Document, HostState> kv in hosts)
            {
                if (kv.Value.CmdHooked)
                    try { kv.Key.CommandEnded -= OnHostCommandEnded; } catch { }
                DisposeFsw(kv.Value);
            }
            hosts.Clear();
            started = false;
        }

        /// <summary>CCWATCH status dump.</summary>
        public static void Report(Editor ed)
        {
            ed.WriteMessage($"\nProject watcher: {(enabled ? "ON" : "OFF")} — " +
                            "auto-save on tab switch, auto-reload changed xrefs, auto-regen stale sections.");
            if (hosts.Count == 0)
            {
                ed.WriteMessage("\n  No project host registered (open a drawing that has a CCPROJECT manifest).");
                return;
            }
            foreach (KeyValuePair<Document, HostState> kv in hosts)
                ed.WriteMessage($"\n  host {Path.GetFileName(SafePath(kv.Key))} — watching " +
                                $"{kv.Value.Members.Count} project file(s) in {kv.Value.Dir}");
        }

        // ---- document events ----

        private static void OnDocumentActivated(object sender, DocumentCollectionEventArgs e)
        {
            try
            {
                RegisterOrRefresh(e?.Document);
                if (enabled && e?.Document != null && hosts.ContainsKey(e.Document))
                {
                    pushPending = true;      // sweep for host geometry drawn over floor xrefs
                    pushBlocked = false;     // a fresh activation retries a previously failed push
                    Reconcile(e.Document);   // catch changes made while the host was in the background
                }
            }
            catch { /* never throw out of an event handler */ }
        }

        /// <summary>After a command in a HOST doc, sweep for Glenley geometry drawn over a floor xref
        /// (deferred to idle) — that geometry belongs to the floor FILE and is pushed into it.</summary>
        private static void OnHostCommandEnded(object sender, CommandEventArgs e)
        {
            if (!enabled)
                return;
            string n = (e?.GlobalCommandName ?? "").TrimStart('_', '.', '-', '*').ToUpperInvariant();
            switch (n)
            {
                case "":
                case "U": case "UNDO": case "REDO": case "MREDO":   // undo restores host copies — don't re-push
                case "ZOOM": case "PAN": case "REGEN": case "REGENALL":
                case "QSAVE": case "SAVE": case "SAVEAS":
                case "CCPUSH":
                    return;
            }
            pushPending = true;
        }

        /// <summary>AUTO-SAVE: leaving a modified project member drawing writes it to disk, so the
        /// host's reload (and the section content hash) see the state you just drew.</summary>
        private static void OnDocumentToBeDeactivated(object sender, DocumentCollectionEventArgs e)
        {
            if (!enabled)
                return;
            try
            {
                Document doc = e?.Document;
                string path = SafePath(doc);
                if (path == null || !IsMember(path))
                    return;
                short dbmod = 0;
                try { dbmod = Convert.ToInt16(Application.GetSystemVariable("DBMOD")); } catch { }
                if (dbmod == 0)
                    return;   // nothing unsaved
                using (doc.LockDocument())
                    doc.Database.SaveAs(path, true, DwgVersion.Current, doc.Database.SecurityParameters);
                Msg(doc, $"[project] auto-saved {Path.GetFileName(path)}.");
                pinged = true;   // the host reconciles on its activation / next idle
            }
            catch (System.Exception ex)
            {
                try { Msg(e?.Document, $"[project] auto-save failed: {ex.Message}"); } catch { }
            }
        }

        private static void OnDocumentToBeDestroyed(object sender, DocumentCollectionEventArgs e)
        {
            try
            {
                if (e?.Document != null && hosts.TryGetValue(e.Document, out HostState st))
                {
                    if (st.CmdHooked)
                        try { e.Document.CommandEnded -= OnHostCommandEnded; } catch { }
                    DisposeFsw(st);
                    hosts.Remove(e.Document);
                }
            }
            catch { }
        }

        private static void OnIdle(object sender, EventArgs e)
        {
            try
            {
                Document doc = Application.DocumentManager.MdiActiveDocument;
                if (manifestDirty)
                {
                    manifestDirty = false;
                    RegisterOrRefresh(doc);
                }
                if (!enabled)
                    return;
                // A REFEDIT session holds a LOCK on the xref source file — saving into it (push) or
                // reloading it fails with eFilerError until REFCLOSE. Leave the flags armed and wait.
                if (InRefEdit())
                    return;

                // Push-down first: host geometry drawn over a floor xref migrates into the floor file
                // (which changes it on disk), then the reconcile below reloads the affected xrefs.
                if (pushPending && !pushBlocked && doc != null && hosts.ContainsKey(doc)
                    && string.IsNullOrEmpty(doc.CommandInProgress))
                {
                    pushPending = false;
                    int n = 0;
                    try { n = ProjectPush.PushAll(doc); } catch { }
                    if (ProjectPush.LastRunHadFailures)
                        pushBlocked = true;   // stop retrying after every command; re-tried on activation / CCPUSH
                    if (n > 0)
                        pinged = true;   // floor files changed on disk → reload their xrefs now
                }

                if (!pinged)
                    return;
                pinged = false;
                if (doc != null && hosts.ContainsKey(doc))
                    Reconcile(doc);
                // If a floor doc is active, nothing to do here — its host reconciles on activation.
            }
            catch { /* idle must never throw */ }
        }

        // ---- registration ----

        /// <summary>Register a document as a project HOST if it carries a manifest, or refresh its
        /// member list (floors + components) if already registered. Non-hosts are ignored.</summary>
        private static void RegisterOrRefresh(Document doc)
        {
            if (doc == null)
                return;
            ProjectManifest m = TryLoadManifest(doc);
            if (m == null)
            {
                if (hosts.TryGetValue(doc, out HostState old)) { DisposeFsw(old); hosts.Remove(doc); }
                return;
            }

            if (!hosts.TryGetValue(doc, out HostState st))
                hosts[doc] = st = new HostState();
            st.Dir = ProjectModel.ProjectDir(doc.Database);
            if (!st.CmdHooked)
            {
                try { doc.CommandEnded += OnHostCommandEnded; st.CmdHooked = true; } catch { }
            }

            st.Members.Clear();
            foreach (FloorEntry f in m.Floors)
                AddMember(st, ProjectModel.Resolve(doc.Database, f.File));
            foreach (ComponentEntry c in m.Components)
                AddMember(st, ProjectModel.Resolve(doc.Database, c.File));

            if (st.Fsw == null || !string.Equals(st.Fsw.Path, st.Dir, StringComparison.OrdinalIgnoreCase))
            {
                DisposeFsw(st);
                if (st.Dir != null && Directory.Exists(st.Dir))
                    try
                    {
                        st.Fsw = new FileSystemWatcher(st.Dir, "*.dwg")
                        {
                            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                            IncludeSubdirectories = false,
                        };
                        // Worker-thread events: ONLY set the flag; the idle handler does the work.
                        st.Fsw.Changed += (s, a) => pinged = true;
                        st.Fsw.Created += (s, a) => pinged = true;
                        st.Fsw.Renamed += (s, a) => pinged = true;
                        st.Fsw.EnableRaisingEvents = true;
                    }
                    catch { st.Fsw = null; /* watcher is best-effort; activation reconcile still works */ }
            }
        }

        /// <summary>A new member starts "seen" at its current write time — the host attached/loaded
        /// that content, so only LATER changes trigger a reload.</summary>
        private static void AddMember(HostState st, string abs)
        {
            if (abs == null)
                return;
            st.Members.Add(abs);
            if (!st.LastSeen.ContainsKey(abs))
                st.LastSeen[abs] = SafeTicks(abs);
        }

        // ---- the reconcile (host active, UI thread) ----

        /// <summary>Compare every member file's write time against what the host last loaded; reload
        /// the changed xrefs (a changed component reloads the floors that use it) and regenerate the
        /// now-stale sections. No-op when nothing changed.</summary>
        private static void Reconcile(Document doc)
        {
            if (!hosts.TryGetValue(doc, out HostState st))
                return;
            if (!string.IsNullOrEmpty(doc.CommandInProgress))
            {
                pinged = true;   // mid-command — try again on a later idle
                return;
            }

            var stale = new List<string>();
            foreach (string f in st.Members)
            {
                long t = SafeTicks(f);
                if (t == 0)
                    continue;
                if (!st.LastSeen.TryGetValue(f, out long seen)) { st.LastSeen[f] = t; continue; }
                if (t != seen)
                    stale.Add(f);
            }
            if (stale.Count == 0)
                return;

            // A changed COMPONENT is nested inside floor xrefs — reloading the floors that use it
            // re-resolves the nested reference; a changed floor reloads directly.
            ProjectManifest m = TryLoadManifest(doc);
            var toReload = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in stale)
            {
                ComponentEntry comp = m?.Components.FirstOrDefault(c =>
                    string.Equals(ProjectModel.Resolve(doc.Database, c.File), f, StringComparison.OrdinalIgnoreCase));
                if (comp != null)
                {
                    foreach (int lvl in comp.UsedBy)
                    {
                        FloorEntry fe = m.Floor(lvl);
                        string fabs = fe == null ? null : ProjectModel.Resolve(doc.Database, fe.File);
                        if (fabs != null) toReload.Add(fabs);
                    }
                }
                else
                    toReload.Add(f);
            }

            int reloaded = 0;
            try
            {
                using (doc.LockDocument())
                {
                    var ids = new ObjectIdCollection();
                    using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        foreach (ProjectModel.XrefInfo x in ProjectModel.ListXrefs(tr, doc.Database))
                            if (toReload.Contains(x.FullPath))
                                ids.Add(x.BtrId);
                        tr.Commit();
                    }
                    if (ids.Count > 0)
                    {
                        doc.Database.ReloadXrefs(ids);
                        reloaded = ids.Count;
                    }
                }
            }
            catch (System.Exception ex)
            {
                Msg(doc, $"[project] xref auto-reload failed: {ex.Message}");
                return;   // LastSeen untouched → retried on the next reconcile
            }

            foreach (string f in stale)
                st.LastSeen[f] = SafeTicks(f);

            int rebuilt = 0;
            try { rebuilt = SectionReactor.Regenerate(force: false); } catch { }
            Msg(doc, $"[project] {stale.Count} project file(s) changed — {reloaded} xref(s) reloaded" +
                     (rebuilt > 0 ? $", {rebuilt} section/elevation view(s) rebuilt." : "."));
        }

        // ---- helpers ----

        private static bool IsMember(string absPath)
            => hosts.Values.Any(s => s.Members.Contains(absPath));

        private static ProjectManifest TryLoadManifest(Document doc)
        {
            try
            {
                Database db = doc.Database;
                string mp = ProjectModel.ManifestPath(db);
                if (mp == null)
                    return null;   // unsaved drawing — cannot be a project host
                if (File.Exists(mp))
                    try
                    {
                        ProjectManifest m = ManifestJson.Parse(File.ReadAllText(mp));
                        if (m != null) return m;
                    }
                    catch { }
                using (doc.LockDocument())
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    ProjectManifest m = ProjectModel.LoadNod(tr, db);
                    tr.Commit();
                    return m;
                }
            }
            catch { return null; }
        }

        private static string SafePath(Document doc)
        {
            try
            {
                string f = doc?.Database?.Filename;
                if (string.IsNullOrEmpty(f) || !Path.IsPathRooted(f)) return null;
                return Path.GetFullPath(f);
            }
            catch { return null; }
        }

        private static long SafeTicks(string f)
        {
            try { return File.Exists(f) ? File.GetLastWriteTimeUtc(f).Ticks : 0; }
            catch { return 0; }
        }

        private static void DisposeFsw(HostState st)
        {
            if (st?.Fsw == null)
                return;
            try { st.Fsw.EnableRaisingEvents = false; st.Fsw.Dispose(); } catch { }
            st.Fsw = null;
        }

        private static void Msg(Document doc, string s)
        {
            try { doc?.Editor.WriteMessage("\n" + s); } catch { }
        }
    }
}
