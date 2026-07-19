using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    /// <summary>
    /// Keeps SectionViews LIVE (12E): when a Glenley model object (wall, column, beam, slab, opening,
    /// stair, room…) is added, moved, edited or deleted, every stored section/elevation whose content
    /// hash no longer matches the model is regenerated — automatically, debounced to the next
    /// Application.Idle so a burst of edits costs one rebuild.
    ///
    /// Self-terminating by construction: a rebuild only emits SECTION-tagged geometry, which is
    /// excluded from BOTH the event filter and <see cref="SectionStore.ContentHash"/> — so regenerating
    /// can never make the model look changed and retrigger itself; the stored hash is the fixpoint.
    /// Like <see cref="WallReactor"/> it stands down during UNDO/REDO (regenerating would fight the
    /// undo the user is performing); CCSECTIONUPDATE forces a rebuild at any time.
    /// </summary>
    public static class SectionReactor
    {
        private static Document boundDoc;
        private static Database boundDb;
        private static bool started;
        private static bool idleHooked;
        private static bool dirty;
        private static bool inUndoRedo;
        private static int suspendDepth;

        /// <summary>True while a rebuild is in progress; events are ignored during this window.</summary>
        public static bool Suspended => suspendDepth > 0;
        public static void Suspend() => suspendDepth++;
        public static void Resume() { if (suspendDepth > 0) suspendDepth--; }

        /// <summary>Attach to the document manager and the active document. Idempotent.</summary>
        public static void Start()
        {
            if (started)
                return;
            started = true;
            DocumentCollection dm = Application.DocumentManager;
            dm.DocumentActivated += OnDocumentActivated;
            dm.DocumentToBeDestroyed += OnDocumentToBeDestroyed;
            Enable(dm.MdiActiveDocument);
        }

        /// <summary>Detach everything. Called from CarsonApp.Terminate.</summary>
        public static void Stop()
        {
            try
            {
                DocumentCollection dm = Application.DocumentManager;
                dm.DocumentActivated -= OnDocumentActivated;
                dm.DocumentToBeDestroyed -= OnDocumentToBeDestroyed;
            }
            catch { }
            Disable();
            if (idleHooked)
            {
                try { Application.Idle -= OnIdle; } catch { }
                idleHooked = false;
            }
            started = false;
        }

        private static void Enable(Document doc)
        {
            if (doc == null || doc == boundDoc)
                return;
            Disable();
            boundDoc = doc;
            boundDb = doc.Database;
            boundDb.ObjectAppended += OnObjectEvent;
            boundDb.ObjectModified += OnObjectEvent;
            boundDb.ObjectErased += OnObjectErased;
            boundDoc.CommandWillStart += OnCommandWillStart;
            boundDoc.CommandEnded += OnCommandEnded;
            boundDoc.CommandCancelled += OnCommandEnded;
            boundDoc.CommandFailed += OnCommandEnded;
        }

        private static void Disable()
        {
            if (boundDb != null)
            {
                try
                {
                    boundDb.ObjectAppended -= OnObjectEvent;
                    boundDb.ObjectModified -= OnObjectEvent;
                    boundDb.ObjectErased -= OnObjectErased;
                }
                catch { }
            }
            if (boundDoc != null)
            {
                try
                {
                    boundDoc.CommandWillStart -= OnCommandWillStart;
                    boundDoc.CommandEnded -= OnCommandEnded;
                    boundDoc.CommandCancelled -= OnCommandEnded;
                    boundDoc.CommandFailed -= OnCommandEnded;
                }
                catch { }
            }
            boundDb = null;
            boundDoc = null;
            inUndoRedo = false;
        }

        private static void OnDocumentActivated(object sender, DocumentCollectionEventArgs e)
        {
            if (e?.Document != null)
                Enable(e.Document);
        }

        private static void OnDocumentToBeDestroyed(object sender, DocumentCollectionEventArgs e) => Disable();

        // ---- undo/redo gate (same self-correcting pattern as WallReactor) ----

        private static void OnCommandWillStart(object sender, CommandEventArgs e)
        {
            inUndoRedo = IsUndoRedo(e?.GlobalCommandName);
            // Flush a queued rebuild before a SAVE writes the file (same reasoning as WallReactor:
            // the saved DWG should contain the regenerated views, and nothing should modify the
            // drawing a moment after the save). WallReactor subscribes first, so walls heal first.
            if (IsSave(e?.GlobalCommandName))
                FlushPending();
        }

        private static void OnCommandEnded(object sender, CommandEventArgs e) => inUndoRedo = false;

        private static bool IsSave(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            string n = name.TrimStart('_', '.', '-', '*').ToUpperInvariant();
            return n == "QSAVE" || n == "SAVE" || n == "SAVEAS" || n == "SAVEALL";
        }

        /// <summary>Rebuild stale views immediately (instead of waiting for the next idle).</summary>
        public static void FlushPending()
        {
            if (!dirty)
                return;
            dirty = false;
            try { Regenerate(force: false); } catch { }
        }

        private static bool IsUndoRedo(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            string n = name.TrimStart('_', '.', '-', '*').ToUpperInvariant();
            return n == "U" || n == "UNDO" || n == "REDO" || n == "MREDO";
        }

        // ---- object events ----

        /// <summary>A model object the sections depend on: OURS, and NOT section output itself.</summary>
        private static bool Relevant(DBObject o)
            => o is Autodesk.AutoCAD.DatabaseServices.Entity ent
               && WallXData.IsOurs(ent)
               && WallXData.Marker(ent) != WallXData.SectionMarker;

        private static void OnObjectEvent(object sender, ObjectEventArgs e)
        {
            if (suspendDepth > 0 || inUndoRedo)
                return;
            try { if (Relevant(e.DBObject)) Mark(); }
            catch { /* never throw out of an event handler */ }
        }

        private static void OnObjectErased(object sender, ObjectErasedEventArgs e)
        {
            if (suspendDepth > 0 || inUndoRedo)
                return;
            try { if (e.Erased && Relevant(e.DBObject)) Mark(); }
            catch { /* never throw out of an event handler */ }
        }

        private static void Mark()
        {
            dirty = true;
            if (idleHooked)
                return;
            idleHooked = true;
            try { Application.Idle += OnIdle; }
            catch { idleHooked = false; }
        }

        private static void OnIdle(object sender, EventArgs e)
        {
            // Idle must always disarm and never let an exception escape, or the reactor could
            // lose its ability to re-arm.
            try { Application.Idle -= OnIdle; } catch { }
            idleHooked = false;
            if (!dirty)
                return;
            dirty = false;
            try { Regenerate(force: false); } catch { }
        }

        /// <summary>Rebuild stored section/elevation views: the STALE ones (content hash no longer matches
        /// the model), or every view when <paramref name="force"/>. Returns how many were rebuilt. Both
        /// reactors are suspended for the duration so the rebuild's own output re-triggers nothing.</summary>
        public static int Regenerate(bool force)
        {
            int rebuilt = 0;
            Suspend();
            WallReactor.Suspend();
            try
            {
                Txn.Run((tr, db) =>
                {
                    List<SectionView> views = SectionStore.LoadAll(tr, db);
                    if (views.Count == 0)
                        return;
                    // The rebuild erases/redraws view entities that can sit on the CC-locked
                    // layers (EXT/INT-WALLS, A-AREA lock against hand edits) — unlock for this
                    // programmatic regen exactly like HealAll/RoomBuilder.Draw do, or the whole
                    // update dies with eOnLockedLayer (field: update_views crashed right after
                    // draw_section).
                    LayerStandards.SetLocked(tr, db, "EXT-WALLS", false);
                    LayerStandards.SetLocked(tr, db, "INT-WALLS", false);
                    LayerStandards.SetLocked(tr, db, RoomBuilder.BoundaryLayer, false);
                    try
                    {
                        long h = SectionStore.ContentHash(tr, db);
                        foreach (SectionView v in views)
                        {
                            if (!force && v.Hash == h)
                                continue;   // still current
                            SectionGenerator.Build(tr, db, v);
                            v.Hash = h;
                            SectionStore.Save(tr, db, v);
                            rebuilt++;
                        }
                    }
                    finally
                    {
                        LayerStandards.SetLocked(tr, db, "EXT-WALLS", true);
                        LayerStandards.SetLocked(tr, db, "INT-WALLS", true);
                        LayerStandards.SetLocked(tr, db, RoomBuilder.BoundaryLayer, true);
                    }
                });
            }
            finally
            {
                WallReactor.Resume();
                Resume();
            }
            return rebuilt;
        }
    }
}
