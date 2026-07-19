#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    /// <summary>
    /// Stage 15 freshness: marks Building-Index entries DIRTY as objects are added / moved /
    /// edited / deleted in any open document — add, grip-move, CC command, erase all raise the
    /// database Object* events. Only Glenley-marked entities matter (plain sketch lines aren't
    /// indexed). Edits that never pass through an open document (routed EditFloor side-loads,
    /// auto-push) are caught separately by the index's file write-time stamps, so between the two
    /// paths CCINDEX's incremental update always knows which files to rescan.
    ///
    /// Handlers only record (file, handle) into <see cref="BuildingIndex.MarkDirty"/> — no DB
    /// reads beyond the entity's own XData, no UI work, never throws.
    /// </summary>
    internal static class IndexTracker
    {
        private static bool started;
        private static readonly HashSet<Database> hooked = new HashSet<Database>();

        public static void Start()
        {
            if (started)
                return;
            started = true;
            DocumentCollection dm = Application.DocumentManager;
            dm.DocumentCreated += OnDocEvent;
            dm.DocumentActivated += OnDocEvent;
            foreach (Document d in dm)
                Hook(d);
        }

        public static void Stop()
        {
            if (!started)
                return;
            started = false;
            try
            {
                DocumentCollection dm = Application.DocumentManager;
                dm.DocumentCreated -= OnDocEvent;
                dm.DocumentActivated -= OnDocEvent;
            }
            catch { }
            foreach (Database db in hooked)
                Unhook(db);
            hooked.Clear();
        }

        private static void OnDocEvent(object? sender, DocumentCollectionEventArgs e)
        {
            try { Hook(e?.Document); } catch { }
        }

        private static void Hook(Document? doc)
        {
            Database? db = doc?.Database;
            if (db == null || hooked.Contains(db))
                return;
            db.ObjectAppended += OnObjectTouched;
            db.ObjectModified += OnObjectTouched;
            db.ObjectErased += OnObjectErased;
            hooked.Add(db);
        }

        private static void Unhook(Database db)
        {
            try
            {
                db.ObjectAppended -= OnObjectTouched;
                db.ObjectModified -= OnObjectTouched;
                db.ObjectErased -= OnObjectErased;
            }
            catch { }
        }

        private static void OnObjectTouched(object? sender, ObjectEventArgs e)
        {
            try { Mark(sender as Database, e?.DBObject, requireMarker: true); } catch { }
        }

        private static void OnObjectErased(object? sender, ObjectErasedEventArgs e)
        {
            // An erased object may refuse the XData read — the erase of an indexed object must
            // not be missed, so on any doubt the whole file goes dirty.
            try { Mark(sender as Database, e?.DBObject, requireMarker: false); } catch { }
        }

        private static void Mark(Database? db, DBObject? obj, bool requireMarker)
        {
            if (db == null || !(obj is Entity ent))
                return;
            string? marker = null;
            try { marker = WallXData.Marker(ent); } catch { }
            if (marker == null && requireMarker)
                return;

            string? file;
            try { file = string.IsNullOrEmpty(db.Filename) ? null : Path.GetFullPath(db.Filename); }
            catch { file = null; }
            if (file == null)
                return;

            string handle = "";
            try { handle = ent.Handle.ToString(); } catch { }
            BuildingIndex.MarkDirty(file, handle);
        }
    }
}
