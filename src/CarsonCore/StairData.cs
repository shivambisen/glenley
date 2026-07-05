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

        /// <summary>The developed profile captured when the stair was drawn: the ordered runs —
        /// flights (each with its actual step count) and the landings/turns between them. The
        /// section is drawn straight from this, so it always matches the plan. Empty for records
        /// saved before this was added (the section then re-derives it from <see cref="Path"/>).</summary>
        public List<StairPath.StairRun> Profile = new List<StairPath.StairRun>();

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

        /// <summary>Walk the developed profile once and stamp each run's START elevation (Z). A flight
        /// climbs Risers·Riser; a SPLIT landing climbs Steps·Riser (lower slab → upper slab); a flat
        /// landing doesn't climb. Derived in a single pass so the per-landing Z can never drift from
        /// the step counts that produce it — this is the "explicit Z of every landing" the section reads.</summary>
        public void ComputeElevations()
        {
            double z = 0;
            if (Profile == null)
                return;
            foreach (StairPath.StairRun run in Profile)
            {
                run.Z = z;
                z += run.Rise * Riser;
            }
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
            // Developed profile (flights + turns) appended after the path; each run is
            // [landing-flag, risers, length, steps, length2]. Older records simply omit this tail (or
            // omit later fields — Parse keys off the stride).
            rb.Add(new TypedValue((int)DxfCode.Int32, r.Profile?.Count ?? 0));
            if (r.Profile != null)
                foreach (StairPath.StairRun run in r.Profile)
                {
                    rb.Add(new TypedValue((int)DxfCode.Int16, (short)(run.Landing ? 1 : 0)));
                    rb.Add(new TypedValue((int)DxfCode.Int32, run.Risers));
                    rb.Add(new TypedValue((int)DxfCode.Real, run.Length));
                    rb.Add(new TypedValue((int)DxfCode.Int32, run.Steps));   // split-landing intermediate risers
                    rb.Add(new TypedValue((int)DxfCode.Real, run.Length2));  // second landing platform's depth (0 = single)
                }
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

        /// <summary>Raw dictionary keys (id strings) in CARSON_STAIRS, BEFORE parsing — so a diagnostic can
        /// tell "dictionary empty / absent" (data truly gone, e.g. a cross-drawing paste that didn't carry
        /// the NOD) apart from "entries present but failing to parse" (recoverable). Read-only.</summary>
        public static List<string> RawKeys(Transaction tr, Database db)
        {
            var keys = new List<string>();
            DBDictionary dict = GetDict(tr, db, false);
            if (dict == null) return keys;
            foreach (DBDictionaryEntry e in dict) keys.Add(e.Key);
            return keys;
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
                    int i = 13;
                    for (int k = 0; k < count && i < v.Length; k++, i++)
                        rec.Path.Add((Point3d)v[i].Value);
                    // Developed profile tail (optional — absent in older records). The profile is the
                    // last section written, so the remaining values are exactly count × stride: a
                    // 5-wide run carries Steps + the second landing length; a 4-wide run has Steps only;
                    // a 3-wide run is the oldest format (Steps = 0, Length2 = 0).
                    if (i < v.Length)
                    {
                        int pc = Convert.ToInt32(v[i++].Value);
                        int stride = 3;
                        if (pc > 0)
                        {
                            if (v.Length - i == pc * 5) stride = 5;
                            else if (v.Length - i == pc * 4) stride = 4;
                        }
                        for (int k = 0; k < pc && i + stride - 1 < v.Length; k++)
                        {
                            bool landing = Convert.ToInt16(v[i++].Value) != 0;
                            int risers = Convert.ToInt32(v[i++].Value);
                            double len = Convert.ToDouble(v[i++].Value);
                            int steps = stride >= 4 ? Convert.ToInt32(v[i++].Value) : 0;
                            double len2 = stride >= 5 ? Convert.ToDouble(v[i++].Value) : 0;
                            rec.Profile.Add(new StairPath.StairRun
                            { Landing = landing, Risers = risers, Length = len, Steps = steps, Length2 = len2 });
                        }
                    }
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
