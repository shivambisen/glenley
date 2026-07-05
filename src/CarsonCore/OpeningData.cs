using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// The authoritative description of one opening (door or window). It has no persistent
    /// geometry of its own — the wall break and the symbol are both derived/regenerated — so it
    /// lives in a named-object dictionary keyed by id. Position is stored relative to the host
    /// wall (distance along the centerline) so the opening follows the wall when it moves.
    /// </summary>
    public sealed class OpeningRecord
    {
        public Guid Id;
        public string Family = "door";   // "door" | "window"
        public string TypeKey = "single-swing";
        public Guid HostId;              // host wall master id
        public double PosDist;           // distance along the host centerline from its start
        public double Width;
        public int Hand;                 // 0..3 orientation

        public string Layer => string.Equals(Family, "window", StringComparison.OrdinalIgnoreCase)
            ? "A-GLAZ" : "A-DOOR";
    }

    /// <summary>Named-object store of openings.</summary>
    public static class OpeningStore
    {
        public const string DictName = "CARSON_OPENINGS";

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

        public static void Save(Transaction tr, Database db, OpeningRecord o)
        {
            DBDictionary dict = GetDict(tr, db, true);
            var rb = new ResultBuffer(
                new TypedValue((int)DxfCode.Text, o.Id.ToString("N")),
                new TypedValue((int)DxfCode.Text, o.Family),
                new TypedValue((int)DxfCode.Text, o.TypeKey),
                new TypedValue((int)DxfCode.Text, o.HostId.ToString("N")),
                new TypedValue((int)DxfCode.Real, o.PosDist),
                new TypedValue((int)DxfCode.Real, o.Width),
                new TypedValue((int)DxfCode.Int16, (short)o.Hand));
            var xrec = new Xrecord { Data = rb };
            dict.SetAt(o.Id.ToString("N"), xrec);
            tr.AddNewlyCreatedDBObject(xrec, true);
        }

        public static OpeningRecord Load(Transaction tr, Database db, Guid id)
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

        public static List<OpeningRecord> LoadAll(Transaction tr, Database db)
        {
            var list = new List<OpeningRecord>();
            DBDictionary dict = GetDict(tr, db, false);
            if (dict == null)
                return list;
            foreach (DBDictionaryEntry e in dict)
            {
                if (tr.GetObject(e.Value, OpenMode.ForRead) is Xrecord xrec)
                {
                    OpeningRecord o = Parse(xrec.Data);
                    if (o != null)
                        list.Add(o);
                }
            }
            return list;
        }

        private static OpeningRecord Parse(ResultBuffer rb)
        {
            if (rb == null)
                return null;
            try
            {
                TypedValue[] v = rb.AsArray();
                if (v.Length < 7)
                    return null;
                return new OpeningRecord
                {
                    Id = Guid.ParseExact(Convert.ToString(v[0].Value), "N"),
                    Family = Convert.ToString(v[1].Value),
                    TypeKey = Convert.ToString(v[2].Value),
                    HostId = Guid.ParseExact(Convert.ToString(v[3].Value), "N"),
                    PosDist = Convert.ToDouble(v[4].Value),
                    Width = Convert.ToDouble(v[5].Value),
                    Hand = Convert.ToInt16(v[6].Value),
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Find the wall master nearest a pick point and the distance-along where the opening
        /// should sit. Returns false if no wall is close enough.
        /// </summary>
        public static bool FindHostWall(Transaction tr, Database db, Point3d pick,
                                        out Guid hostId, out double posDist, out double width, out string role)
        {
            hostId = Guid.Empty;
            posDist = 0;
            width = 0;
            role = "EXT-WALLS";

            // Scope the search to the plan the pick sits in, so an opening placed in one floor plan can
            // never bind to a wall in another (e.g. a copied plan drawn at a different origin). With fewer
            // than two distinct plan origins there is nothing to scope, so this is a no-op.
            List<Point3d> origins = PlanOrigins(tr, db);
            int pickPlan = origins.Count > 1 ? NearestOrigin(pick, origins) : -1;

            double best = double.MaxValue;
            foreach (WallMaster m in WallBuilder.EnumerateMasters(tr, db))
            {
                if (pickPlan >= 0 && NearestOrigin(WallRep(m.Centerline), origins) != pickPlan)
                    continue;   // wall belongs to a different plan → not a candidate host
                WallBuilder.ClosestAlong(m.Centerline, pick, out double da, out double pd);
                double tol = Math.Max(m.Width * 0.5 + 150.0, 600.0);
                if (pd <= tol && pd < best)
                {
                    best = pd;
                    hostId = m.Id;
                    posDist = da;
                    width = m.Width;
                    role = m.Role;
                }
            }
            return best < double.MaxValue;
        }

        /// <summary>Distinct plan origins from the building model (levels sharing a plan collapse to one).</summary>
        private static List<Point3d> PlanOrigins(Transaction tr, Database db)
        {
            var origins = new List<Point3d>();
            foreach (Level l in BuildingModel.Load(tr, db))
            {
                bool dup = false;
                foreach (Point3d o in origins) if (o.DistanceTo(l.PlanOrigin) < 1.0) { dup = true; break; }
                if (!dup) origins.Add(l.PlanOrigin);
            }
            return origins;
        }

        private static int NearestOrigin(Point3d p, List<Point3d> origins)
        {
            int best = 0; double bd = double.MaxValue;
            for (int i = 0; i < origins.Count; i++)
            {
                double d = origins[i].DistanceTo(p);
                if (d < bd) { bd = d; best = i; }
            }
            return best;
        }

        private static Point3d WallRep(List<Point3d> cl)
        {
            double x = 0, y = 0; int n = Math.Max(1, cl.Count);
            foreach (Point3d p in cl) { x += p.X; y += p.Y; }
            return new Point3d(x / n, y / n, 0);
        }
    }
}
