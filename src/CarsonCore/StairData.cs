using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>The persisted solved staircase: solved step params + the world path it follows.</summary>
    public sealed class StairRecord
    {
        public Guid Id;
        public string TypeKey = "straight";
        public double Height;
        public double RunLength;
        public double Width;
        public int Risers;
        public double Riser;
        public double Going;
        public int Flight1Risers;
        public int Flight2Risers;
        public int Side = 1;                           // which side the width extends (+1/-1)
        public int Rail = (int)RailMode.Auto;          // railing mode (RailMode)
        public List<Point3d> Path = new List<Point3d>(); // world CORNER path (clicked)

        public static StairRecord From(StairSolution s)
        {
            return new StairRecord
            {
                Id = Guid.NewGuid(),
                TypeKey = s.TypeKey,
                Height = s.Height,
                RunLength = s.RunLength,
                Width = s.Width,
                Risers = s.Risers,
                Riser = s.Riser,
                Going = s.Going,
                Flight1Risers = s.Flight1Risers,
                Flight2Risers = s.Flight2Risers,
            };
        }

        /// <summary>Fill an ObjectParams with this stair's solved params (frame set by the caller).</summary>
        public void ApplyTo(ObjectParams p)
        {
            p.Width = Width;
            p.Risers = Risers;
            p.Riser = Riser;
            p.Going = Going;
            p.Flight1Risers = Flight1Risers;
            p.Flight2Risers = Flight2Risers;
            p.Height = Height;
        }
    }

    /// <summary>Named-object store of solved staircases, keyed by id.</summary>
    public static class StairStore
    {
        public const string DictName = "CARSON_STAIRS";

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

        public static void Save(Transaction tr, Database db, StairRecord r)
        {
            DBDictionary dict = GetDict(tr, db, true);
            var rb = new ResultBuffer(
                new TypedValue((int)DxfCode.Text, r.Id.ToString("N")),
                new TypedValue((int)DxfCode.Text, r.TypeKey),
                new TypedValue((int)DxfCode.Real, r.Height),
                new TypedValue((int)DxfCode.Real, r.RunLength),
                new TypedValue((int)DxfCode.Real, r.Width),
                new TypedValue((int)DxfCode.Int32, r.Risers),
                new TypedValue((int)DxfCode.Real, r.Riser),
                new TypedValue((int)DxfCode.Real, r.Going),
                new TypedValue((int)DxfCode.Int32, r.Flight1Risers),
                new TypedValue((int)DxfCode.Int32, r.Flight2Risers),
                new TypedValue((int)DxfCode.Int16, (short)r.Side),
                new TypedValue((int)DxfCode.Int16, (short)r.Rail),
                new TypedValue((int)DxfCode.Int32, r.Path.Count));
            foreach (Point3d p in r.Path)
                rb.Add(new TypedValue((int)DxfCode.XCoordinate, p));
            var xrec = new Xrecord { Data = rb };
            dict.SetAt(r.Id.ToString("N"), xrec);
            tr.AddNewlyCreatedDBObject(xrec, true);
        }

        public static StairRecord Load(Transaction tr, Database db, Guid id)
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

        public static List<StairRecord> LoadAll(Transaction tr, Database db)
        {
            var list = new List<StairRecord>();
            DBDictionary dict = GetDict(tr, db, false);
            if (dict == null)
                return list;
            foreach (DBDictionaryEntry e in dict)
            {
                if (tr.GetObject(e.Value, OpenMode.ForRead) is Xrecord xrec)
                {
                    StairRecord r = Parse(xrec.Data);
                    if (r != null)
                        list.Add(r);
                }
            }
            return list;
        }

        private static StairRecord Parse(ResultBuffer rb)
        {
            if (rb == null)
                return null;
            try
            {
                TypedValue[] v = rb.AsArray();
                if (v.Length < 10)
                    return null;
                var rec = new StairRecord
                {
                    Id = Guid.ParseExact(Convert.ToString(v[0].Value), "N"),
                    TypeKey = Convert.ToString(v[1].Value),
                    Height = Convert.ToDouble(v[2].Value),
                    RunLength = Convert.ToDouble(v[3].Value),
                    Width = Convert.ToDouble(v[4].Value),
                    Risers = Convert.ToInt32(v[5].Value),
                    Riser = Convert.ToDouble(v[6].Value),
                    Going = Convert.ToDouble(v[7].Value),
                    Flight1Risers = Convert.ToInt32(v[8].Value),
                    Flight2Risers = Convert.ToInt32(v[9].Value),
                };
                if (v.Length >= 13)
                {
                    rec.Side = Convert.ToInt16(v[10].Value);
                    rec.Rail = Convert.ToInt16(v[11].Value);
                    int count = Convert.ToInt32(v[12].Value);
                    for (int i = 0; i < count && 13 + i < v.Length; i++)
                        rec.Path.Add((Point3d)v[13 + i].Value);
                }
                return rec;
            }
            catch
            {
                return null;
            }
        }
    }
}
