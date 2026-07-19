using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Stub room-type registry. The full taxonomy (grouped by building type) is Stage 10; for now a
    /// flat list of common types so a Room can carry a type at creation. A type is stored as its key.
    /// </summary>
    public static class RoomTypes
    {
        public static readonly (string Key, string Display)[] Stub =
        {
            ("living", "Living"),
            ("dining", "Dining"),
            ("bedroom", "Bedroom"),
            ("master-bed", "Master bed"),
            ("kitchen", "Kitchen"),
            ("toilet", "Toilet / Bath"),
            ("balcony", "Balcony"),
            ("study", "Study"),
            ("store", "Store"),
            ("office", "Office"),
            ("corridor", "Corridor"),
            ("other", "Other"),
        };

        /// <summary>Resolve any room-type key to its label via the full Stage-10 taxonomy.</summary>
        public static string Display(string key) => RoomTaxonomy.Display(key);
    }

    /// <summary>Polygon helpers over a boundary (XY plane, mm).</summary>
    public static class RoomGeometry
    {
        /// <summary>Absolute polygon area (shoelace), in drawing units².</summary>
        public static double Area(IList<Point3d> p)
        {
            if (p == null || p.Count < 3)
                return 0;
            double a = 0;
            for (int i = 0; i < p.Count; i++)
            {
                Point3d c = p[i], n = p[(i + 1) % p.Count];
                a += c.X * n.Y - n.X * c.Y;
            }
            return Math.Abs(a) * 0.5;
        }

        /// <summary>Area-weighted centroid; falls back to the vertex average for degenerate loops.</summary>
        public static Point3d Centroid(IList<Point3d> p)
        {
            if (p == null || p.Count == 0)
                return Point3d.Origin;
            double a = 0, cx = 0, cy = 0;
            for (int i = 0; i < p.Count; i++)
            {
                Point3d c = p[i], n = p[(i + 1) % p.Count];
                double cross = c.X * n.Y - n.X * c.Y;
                a += cross;
                cx += (c.X + n.X) * cross;
                cy += (c.Y + n.Y) * cross;
            }
            if (Math.Abs(a) < 1e-6)
            {
                double sx = 0, sy = 0;
                foreach (Point3d q in p) { sx += q.X; sy += q.Y; }
                return new Point3d(sx / p.Count, sy / p.Count, 0);
            }
            a *= 0.5;
            return new Point3d(cx / (6 * a), cy / (6 * a), 0);
        }

        /// <summary>Ray-cast point-in-polygon test (XY).</summary>
        public static bool Contains(IList<Point3d> p, Point3d q)
        {
            if (p == null || p.Count < 3)
                return false;
            bool inside = false;
            for (int i = 0, j = p.Count - 1; i < p.Count; j = i++)
            {
                bool cross = (p[i].Y > q.Y) != (p[j].Y > q.Y);
                if (cross && q.X < (p[j].X - p[i].X) * (q.Y - p[i].Y) / (p[j].Y - p[i].Y) + p[i].X)
                    inside = !inside;
            }
            return inside;
        }

        /// <summary>Minimum distance from a point to the polygon's edges (XY).</summary>
        public static double DistanceToEdges(IList<Point3d> p, Point3d q)
        {
            if (p == null || p.Count < 2)
                return double.MaxValue;
            double best = double.MaxValue;
            for (int i = 0; i < p.Count; i++)
            {
                Point3d a = p[i], b = p[(i + 1) % p.Count];
                best = Math.Min(best, SegDist(a, b, q));
            }
            return best;
        }

        private static double SegDist(Point3d a, Point3d b, Point3d q)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len2 = dx * dx + dy * dy;
            double t = len2 < 1e-9 ? 0 : ((q.X - a.X) * dx + (q.Y - a.Y) * dy) / len2;
            t = Math.Max(0, Math.Min(1, t));
            double px = a.X + t * dx, py = a.Y + t * dy;
            return Math.Sqrt((q.X - px) * (q.X - px) + (q.Y - py) * (q.Y - py));
        }
    }

    /// <summary>
    /// A first-class Room: a closed boundary derived from the wall network, with a name, type, the
    /// openings on its boundary, and a seed point so the boundary can be re-traced when walls move.
    /// Geometry-free authoritative record (the boundary polyline + area tag are derived).
    /// </summary>
    public sealed class RoomRecord
    {
        public Guid Id;
        public string Name = "";
        public string Building = "";             // RoomTaxonomy building key
        public string Type = "";                 // RoomTypes / RoomTaxonomy room-type key
        public Point3d Seed;                     // pick point for re-detection
        public List<Point3d> Boundary = new List<Point3d>();
        public List<Guid> Doors = new List<Guid>();
        public bool HasTag;
        public Point3d TagLoc;

        public double Area => RoomGeometry.Area(Boundary);
    }

    /// <summary>Named-object store of rooms, keyed by id.</summary>
    public static class RoomStore
    {
        public const string DictName = "CARSON_ROOMS";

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

        public static void Save(Transaction tr, Database db, RoomRecord r)
        {
            // FAIL CLOSED: a room without a real polygon is invisible to every reader
            // (FloorReader skips Boundary.Count < 3), so persisting one is silent data loss —
            // the field session "lost" four rooms that were still in the store but degenerate.
            // Whatever path produces such a record must surface as an error, not vanish.
            if (r.Boundary == null || r.Boundary.Count < 3)
                throw new InvalidOperationException(
                    $"room '{r.Name ?? ""}' has a degenerate boundary ({r.Boundary?.Count ?? 0} " +
                    "point(s)) — refusing to save an invisible room record; supply the loop polygon");

            DBDictionary dict = GetDict(tr, db, true);
            var rb = new ResultBuffer(
                new TypedValue((int)DxfCode.Text, r.Id.ToString("N")),
                new TypedValue((int)DxfCode.Text, r.Name ?? ""),
                new TypedValue((int)DxfCode.Text, r.Type ?? ""),
                new TypedValue((int)DxfCode.XCoordinate, r.Seed),
                new TypedValue((int)DxfCode.Int16, (short)(r.HasTag ? 1 : 0)),
                new TypedValue((int)DxfCode.XCoordinate, r.TagLoc),
                new TypedValue((int)DxfCode.Int32, r.Boundary.Count));
            foreach (Point3d p in r.Boundary)
                rb.Add(new TypedValue((int)DxfCode.XCoordinate, p));
            rb.Add(new TypedValue((int)DxfCode.Int32, r.Doors.Count));
            foreach (Guid d in r.Doors)
                rb.Add(new TypedValue((int)DxfCode.Text, d.ToString("N")));
            rb.Add(new TypedValue((int)DxfCode.Text, r.Building ?? "")); // appended (back-compatible)

            var xrec = new Xrecord { Data = rb };
            dict.SetAt(r.Id.ToString("N"), xrec);
            tr.AddNewlyCreatedDBObject(xrec, true);
        }

        public static void Remove(Transaction tr, Database db, Guid id)
        {
            DBDictionary dict = GetDict(tr, db, false);
            string key = id.ToString("N");
            if (dict != null && dict.Contains(key))
                dict.Remove(key);
        }

        public static List<RoomRecord> LoadAll(Transaction tr, Database db)
        {
            var list = new List<RoomRecord>();
            DBDictionary dict = GetDict(tr, db, false);
            if (dict == null)
                return list;
            foreach (DBDictionaryEntry e in dict)
            {
                if (tr.GetObject(e.Value, OpenMode.ForRead) is Xrecord xrec)
                {
                    RoomRecord r = Parse(xrec.Data);
                    if (r != null)
                        list.Add(r);
                }
            }
            return list;
        }

        private static RoomRecord Parse(ResultBuffer rb)
        {
            if (rb == null)
                return null;
            try
            {
                TypedValue[] v = rb.AsArray();
                if (v.Length < 7)
                    return null;
                var r = new RoomRecord
                {
                    Id = Guid.ParseExact(Convert.ToString(v[0].Value), "N"),
                    Name = Convert.ToString(v[1].Value),
                    Type = Convert.ToString(v[2].Value),
                    Seed = (Point3d)v[3].Value,
                    HasTag = Convert.ToInt16(v[4].Value) != 0,
                    TagLoc = (Point3d)v[5].Value,
                };
                int bn = Convert.ToInt32(v[6].Value);
                int i = 7;
                for (int k = 0; k < bn && i < v.Length; k++, i++)
                    r.Boundary.Add((Point3d)v[i].Value);
                if (i < v.Length)
                {
                    int dn = Convert.ToInt32(v[i].Value); i++;
                    for (int k = 0; k < dn && i < v.Length; k++, i++)
                        r.Doors.Add(Guid.ParseExact(Convert.ToString(v[i].Value), "N"));
                }
                if (i < v.Length) // Building appended after doors (older records omit it)
                    r.Building = Convert.ToString(v[i].Value);
                return r;
            }
            catch
            {
                return null;
            }
        }
    }
}
