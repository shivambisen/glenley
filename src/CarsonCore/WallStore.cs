using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    /// <summary>
    /// Authoritative, geometry-independent store of wall records, kept in a named-object
    /// dictionary. A wall therefore survives any change to its drawn geometry — in particular,
    /// healing merges per-wall outlines into role regions, but the records here are untouched.
    /// This is what makes a wall "fully reconstructable from data alone."
    /// </summary>
    public static class WallStore
    {
        public const string DictName = "CARSON_WALLS";

        private static DBDictionary GetDict(Transaction tr, Database db, bool create)
        {
            var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            if (nod.Contains(DictName))
                return (DBDictionary)tr.GetObject(nod.GetAt(DictName), OpenMode.ForWrite);
            if (!create)
                return null;

            nod.UpgradeOpen();
            var dict = new DBDictionary();
            nod.SetAt(DictName, dict);
            tr.AddNewlyCreatedDBObject(dict, true);
            return dict;
        }

        /// <summary>Insert or replace the record for a wall.</summary>
        public static void Save(Transaction tr, Database db, WallData wall)
        {
            DBDictionary dict = GetDict(tr, db, true);
            var xrec = new Xrecord { Data = wall.ToRecordBuffer() };
            dict.SetAt(wall.Id.ToString("N"), xrec); // SetAt replaces any existing entry
            tr.AddNewlyCreatedDBObject(xrec, true);
        }

        /// <summary>Load a single record by id, or null if absent.</summary>
        public static WallData Load(Transaction tr, Database db, Guid id)
        {
            DBDictionary dict = GetDict(tr, db, false);
            if (dict == null)
                return null;
            string key = id.ToString("N");
            if (!dict.Contains(key))
                return null;
            var xrec = (Xrecord)tr.GetObject(dict.GetAt(key), OpenMode.ForRead);
            return WallData.FromRecordBuffer(xrec.Data);
        }

        /// <summary>Remove a record by id (no-op if absent).</summary>
        public static void Remove(Transaction tr, Database db, Guid id)
        {
            DBDictionary dict = GetDict(tr, db, false);
            if (dict == null)
                return;
            string key = id.ToString("N");
            if (dict.Contains(key))
                dict.Remove(key);
        }

        /// <summary>All wall records currently in the store.</summary>
        public static List<WallData> LoadAll(Transaction tr, Database db)
        {
            var list = new List<WallData>();
            DBDictionary dict = GetDict(tr, db, false);
            if (dict == null)
                return list;
            foreach (DBDictionaryEntry e in dict)
            {
                if (tr.GetObject(e.Value, OpenMode.ForRead) is Xrecord xrec)
                {
                    WallData wd = WallData.FromRecordBuffer(xrec.Data);
                    if (wd != null)
                        list.Add(wd);
                }
            }
            return list;
        }
    }
}
