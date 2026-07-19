using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Keeps wall junctions correct when walls/columns are edited. It listens to the active
    /// database's ObjectModified / ObjectErased events, ignores anything that isn't ours (no
    /// CARSON_WALL XData), coalesces a burst of edits into one re-heal deferred to the next
    /// Application.Idle, and guards against re-entrancy so its own regeneration edits don't
    /// re-trigger it.
    ///
    /// It also stands down during UNDO / REDO. The undo engine itself modifies our objects, and
    /// healing in response would fight the undo (re-adding geometry the user is trying to remove)
    /// and leave the reactor wedged. While an undo/redo command runs we simply do nothing; the
    /// next genuine edit heals again (or CCWALLHEAL forces it).
    /// </summary>
    public static class WallReactor
    {
        private static Document boundDoc;
        private static Database boundDb;
        private static bool started;
        private static bool idleHooked;
        private static bool dirty;
        private static bool inUndoRedo;
        private static int suspendDepth;
        // Openings / stairs the user erased (Delete key) — records removed on the next idle.
        private static readonly HashSet<Guid> pendingDeletes = new HashSet<Guid>();
        private static readonly HashSet<Guid> pendingStairDeletes = new HashSet<Guid>();
        private static readonly HashSet<Guid> pendingComponentDeletes = new HashSet<Guid>();
        private static readonly HashSet<Guid> pendingRoomDeletes = new HashSet<Guid>();
        // Plan regions touched since the last heal (edited entities' extents centres). Lets the heal scope
        // itself to the edited plan instead of regenerating every plan in the drawing. globalDirty forces a
        // full heal when an edit can't be localised, so we never under-heal.
        private static readonly List<Point3d> dirtyPoints = new List<Point3d>();
        private static bool globalDirty;

        /// <summary>Markers whose own movement must NOT trigger a wall heal — derived geometry we
        /// regenerate, plus structural objects (beams/slabs/…) that don't affect wall junctions.
        /// SCHED is here for a field bug: a moved/erased schedule table triggered a heal, whose
        /// Schedules.Refresh redrew the stack from the stored anchor — the user could neither
        /// move nor delete the tables (they snapped back on the next idle).</summary>
        private static bool IsDerived(string marker)
            => marker == WallXData.CompMarker || marker == WallXData.RoomMarker
               || marker == WallXData.RoomTagMarker || marker == WallXData.FurnishMarker
               || marker == WallXData.BeamMarker || marker == WallXData.SlabMarker
               || marker == WallXData.PlinthMarker || marker == WallXData.ParapetMarker
               || marker == WallXData.SectionMarker || marker == WallXData.SchedMarker;

        /// <summary>True while a heal is in progress; events are ignored during this window.</summary>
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

        /// <summary>Bind to one document (database object events + command events), rebinding on switch.</summary>
        public static void Enable(Document doc)
        {
            if (doc == null || doc == boundDoc)
                return;
            Disable();

            boundDoc = doc;
            boundDb = doc.Database;
            boundDb.ObjectModified += OnObjectModified;
            boundDb.ObjectErased += OnObjectErased;
            boundDb.ObjectAppended += OnObjectAppended;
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
                    boundDb.ObjectModified -= OnObjectModified;
                    boundDb.ObjectErased -= OnObjectErased;
                    boundDb.ObjectAppended -= OnObjectAppended;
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

        private static void OnDocumentToBeDestroyed(object sender, DocumentCollectionEventArgs e)
        {
            Disable();
        }

        // ---- undo/redo gate ----
        // Setting the flag from the *starting* command (and clearing it on any command end)
        // makes it self-correcting: it can never stick true and wedge the reactor.

        private static void OnCommandWillStart(object sender, CommandEventArgs e)
        {
            inUndoRedo = IsUndoRedo(e?.GlobalCommandName);
            // A SAVE is about to write the file: flush any queued heal NOW, so the saved DWG contains
            // the healed state and nothing modifies the drawing right after the save (the coalesced
            // idle heal landing just behind QSAVE is what kept re-flagging the tab as modified).
            if (IsSave(e?.GlobalCommandName))
                FlushPending();
        }

        private static bool IsSave(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            string n = name.TrimStart('_', '.', '-', '*').ToUpperInvariant();
            return n == "QSAVE" || n == "SAVE" || n == "SAVEAS" || n == "SAVEALL";
        }

        /// <summary>Run any queued deletes/heal immediately (instead of waiting for the next idle).</summary>
        public static void FlushPending()
        {
            try { Process(); } catch { }
        }

        private static void OnCommandEnded(object sender, CommandEventArgs e)
        {
            inUndoRedo = false;
        }

        private static bool IsUndoRedo(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            string n = name.TrimStart('_', '.', '-', '*').ToUpperInvariant();
            return n == "U" || n == "UNDO" || n == "REDO" || n == "MREDO";
        }

        // ---- object events ----

        /// <summary>Markers whose identity must be unique per entity — a copy of one shares its XData GUID
        /// until <see cref="WallHealer.HealAll"/>'s de-dup gives it a fresh one.</summary>
        private static bool NeedsDedup(string marker)
            => marker == WallXData.AxisMarker || marker == WallXData.ColMarker || marker == WallXData.SymMarker;

        /// <summary>A COPY / PASTE / ARRAY of plan geometry APPENDS clones that carry the SAME Glenley id as
        /// the original (AutoCAD copies XData verbatim). ObjectModified/Erased never fire for a plain copy, so
        /// without this the de-dup would not run until some later edit — and any operation done first (placing
        /// a window, deleting a door) would act on the shared identity and corrupt BOTH plans. Scheduling a
        /// heal here makes <see cref="WallHealer"/> de-duplicate the copy into its own independent identity
        /// (and re-host its openings onto the copied walls) on the very next idle, before anything else runs.</summary>
        private static void OnObjectAppended(object sender, ObjectEventArgs e)
        {
            if (suspendDepth > 0 || inUndoRedo)
                return;   // our own drawing (suspended) or the undo engine — not a user copy
            try
            {
                // A copy can land anywhere and the de-dup is global, so force a FULL heal (never a
                // plan-scoped one that could miss geometry dropped away from a registered origin).
                if (e.DBObject is Entity ent && WallXData.IsOurs(ent) && NeedsDedup(WallXData.Marker(ent)))
                    RequestHeal();
            }
            catch { /* never throw out of an event handler */ }
        }

        private static void OnObjectModified(object sender, ObjectEventArgs e)
        {
            if (suspendDepth > 0 || inUndoRedo)
                return;
            try
            {
                // React ONLY to walls/columns/openings — a moved component or room label is derived
                // and doesn't affect wall junctions, so don't trigger a heal for it.
                if (e.DBObject is Entity ent && WallXData.IsOurs(ent) && !IsDerived(WallXData.Marker(ent)))
                {
                    NotePoint(ent);
                    Mark();
                }
            }
            catch { /* never throw out of an event handler */ }
        }

        private static void OnObjectErased(object sender, ObjectErasedEventArgs e)
        {
            if (suspendDepth > 0 || inUndoRedo)
                return;
            try
            {
                if (!e.Erased || !(e.DBObject is Entity ent) || !WallXData.IsOurs(ent))
                    return;
                // Erasing a schedule table is an ORDER to remove it, never a reason to heal —
                // the heal's Refresh used to resurrect the stack instantly (field bug).
                if (WallXData.Marker(ent) == WallXData.SchedMarker)
                    return;
                // Delete key on a door/window symbol -> delete the opening; on a stair -> the stair;
                // on a component -> its record.
                if (WallXData.TryReadSymbolId(ent, out Guid openingId))
                    pendingDeletes.Add(openingId);
                else if (WallXData.TryReadId(ent, WallXData.StairMarker, out Guid stairId))
                    pendingStairDeletes.Add(stairId);
                else if (WallXData.TryReadId(ent, WallXData.CompMarker, out Guid compId))
                    pendingComponentDeletes.Add(compId);
                else if (WallXData.TryReadId(ent, WallXData.RoomMarker, out Guid roomId))
                    pendingRoomDeletes.Add(roomId);
                NotePoint(ent);   // re-heal the deleted object's plan (so e.g. a removed opening closes its wall)
                Mark();
            }
            catch { /* never throw out of an event handler */ }
        }

        /// <summary>Ask for a re-heal on the next idle (used by the slide grip). Unlocalised → full heal.</summary>
        public static void RequestHeal() { globalDirty = true; Mark(); }

        /// <summary>Record the plan region an edited/erased entity sits in, so the heal can scope to it.
        /// If its position can't be read, fall back to a full heal (never under-heal).</summary>
        private static void NotePoint(Entity e)
        {
            try
            {
                Extents3d ex = e.GeometricExtents;
                dirtyPoints.Add(new Point3d((ex.MinPoint.X + ex.MaxPoint.X) / 2, (ex.MinPoint.Y + ex.MaxPoint.Y) / 2, 0));
            }
            catch { globalDirty = true; }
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
            // Fully guarded: idle must always disarm and never let an exception escape, or the
            // reactor could lose its ability to re-arm.
            try { Application.Idle -= OnIdle; } catch { }
            idleHooked = false;
            Process();
        }

        private static void Process()
        {
            bool hasDeletes = pendingDeletes.Count > 0 || pendingStairDeletes.Count > 0
                              || pendingComponentDeletes.Count > 0 || pendingRoomDeletes.Count > 0;
            if (!dirty && !hasDeletes)
                return;
            dirty = false;

            if (hasDeletes)
            {
                var ops = new List<Guid>(pendingDeletes);
                var stairs = new List<Guid>(pendingStairDeletes);
                var comps = new List<Guid>(pendingComponentDeletes);
                var rooms = new List<Guid>(pendingRoomDeletes);
                pendingDeletes.Clear();
                pendingStairDeletes.Clear();
                pendingComponentDeletes.Clear();
                pendingRoomDeletes.Clear();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        foreach (Guid id in ops) OpeningStore.Remove(tr, db, id);
                        foreach (Guid id in stairs) StairStore.Remove(tr, db, id);
                        foreach (Guid id in comps) ComponentStore.Remove(tr, db, id);
                        foreach (Guid id in rooms) RoomStore.Remove(tr, db, id);
                    });
                }
                catch { }
            }

            // Heal only the plan(s) that were edited; an unlocalisable edit forces a full heal.
            List<Point3d> dirtyPts = globalDirty ? null : new List<Point3d>(dirtyPoints);
            dirtyPoints.Clear();
            globalDirty = false;
            try { WallHealer.Heal(dirtyPts); } catch { }
        }
    }
}
