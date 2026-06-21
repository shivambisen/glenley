using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// A placed furnishing component. Free-standing (no host wall): it stores its catalog identity
    /// (role + type key), world position, rotation and layer. The plan symbol is regenerated from
    /// the catalog, so swapping the type key (procedural ↔ learned preset) redraws in place.
    /// </summary>
    public sealed class ComponentRecord
    {
        public Guid Id;
        public string Family = "chair";                 // generic role (== IComponentType.Family)
        public string TypeKey = ProceduralComponent.ProcKey;
        public Point3d Position;
        public double Rotation;                          // radians
        public double Scale = 1.0;                        // uniform size multiplier
        public string Layer = Components.DefaultLayer;
        public Guid RoomId = Guid.Empty;                  // owning room (when placed by furnishing)
    }

    /// <summary>Named-object store of placed components, keyed by id.</summary>
    public static class ComponentStore
    {
        public const string DictName = "CARSON_COMPONENTS";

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

        public static void Save(Transaction tr, Database db, ComponentRecord r)
        {
            DBDictionary dict = GetDict(tr, db, true);
            var rb = new ResultBuffer(
                new TypedValue((int)DxfCode.Text, r.Id.ToString("N")),
                new TypedValue((int)DxfCode.Text, r.Family),
                new TypedValue((int)DxfCode.Text, r.TypeKey),
                new TypedValue((int)DxfCode.Text, r.Layer ?? Components.DefaultLayer),
                new TypedValue((int)DxfCode.XCoordinate, r.Position),
                new TypedValue((int)DxfCode.Real, r.Rotation),
                new TypedValue((int)DxfCode.Real, r.Scale <= 0 ? 1.0 : r.Scale),
                new TypedValue((int)DxfCode.Text, r.RoomId.ToString("N"))); // appended (back-compatible)
            var xrec = new Xrecord { Data = rb };
            dict.SetAt(r.Id.ToString("N"), xrec);
            tr.AddNewlyCreatedDBObject(xrec, true);
        }

        public static ComponentRecord Load(Transaction tr, Database db, Guid id)
        {
            DBDictionary dict = GetDict(tr, db, false);
            if (dict == null)
                return null;
            string key = id.ToString("N");
            if (!dict.Contains(key))
                return null;
            return Parse(((Xrecord)tr.GetObject(dict.GetAt(key), OpenMode.ForRead)).Data);
        }

        public static void Remove(Transaction tr, Database db, Guid id)
        {
            DBDictionary dict = GetDict(tr, db, false);
            string key = id.ToString("N");
            if (dict != null && dict.Contains(key))
                dict.Remove(key);
        }

        public static List<ComponentRecord> LoadAll(Transaction tr, Database db)
        {
            var list = new List<ComponentRecord>();
            DBDictionary dict = GetDict(tr, db, false);
            if (dict == null)
                return list;
            foreach (DBDictionaryEntry e in dict)
            {
                if (tr.GetObject(e.Value, OpenMode.ForRead) is Xrecord xrec)
                {
                    ComponentRecord r = Parse(xrec.Data);
                    if (r != null)
                        list.Add(r);
                }
            }
            return list;
        }

        private static ComponentRecord Parse(ResultBuffer rb)
        {
            if (rb == null)
                return null;
            try
            {
                TypedValue[] v = rb.AsArray();
                if (v.Length < 6)
                    return null;
                return new ComponentRecord
                {
                    Id = Guid.ParseExact(Convert.ToString(v[0].Value), "N"),
                    Family = Convert.ToString(v[1].Value),
                    TypeKey = Convert.ToString(v[2].Value),
                    Layer = Convert.ToString(v[3].Value),
                    Position = (Point3d)v[4].Value,
                    Rotation = Convert.ToDouble(v[5].Value),
                    Scale = v.Length >= 7 ? Convert.ToDouble(v[6].Value) : 1.0,
                    RoomId = v.Length >= 8 && Guid.TryParseExact(Convert.ToString(v[7].Value), "N", out Guid rid)
                        ? rid : Guid.Empty,
                };
            }
            catch
            {
                return null;
            }
        }
    }
}
