using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// The authoritative, persistable description of a wall. The drawn double-line geometry
    /// is derived from and fully reconstructable from this data alone — stages 3-5 (corner
    /// healing, openings, etc.) rebuild geometry from here.
    ///
    /// Stored as XData under the single registered application <see cref="AppName"/>:
    ///   [1001] regapp        = CARSON_WALL
    ///   [1000] marker        = "WALL" (canonical) | "WALLREF" (back-reference only)
    ///   [1000] schema        = "1"
    ///   [1000] id            = GUID ("N")
    ///   [1000] role          = layer role (EXT-WALLS / INT-WALLS)
    ///   [1040] width
    ///   [1070] flags         = bit0 axis-drawn, bit1 filled
    ///   [1071] point count
    ///   [1011] centerline points x N
    ///
    /// The canonical wall entity (the outline polyline) carries the full record; secondary
    /// entities (centerline, hatch) carry only a back-reference (id) so any pick resolves.
    /// </summary>
    public class WallData
    {
        public const string AppName = "CARSON_WALL";
        private const string FullMarker = "WALL";
        private const string RefMarker = "WALLREF";
        private const string NetMarker = "WALLNET";
        private const string SchemaVersion = "1";

        public Guid Id;
        public double Width;
        public string Role = "EXT-WALLS";
        public bool HasAxis;
        public bool HasFill;
        public List<Point3d> Centerline = new List<Point3d>();

        /// <summary>Register the application name once per database (no-op if present).</summary>
        public static void EnsureRegApp(Transaction tr, Database db)
        {
            var rat = (RegAppTable)tr.GetObject(db.RegAppTableId, OpenMode.ForRead);
            if (rat.Has(AppName))
                return;

            rat.UpgradeOpen();
            var rec = new RegAppTableRecord { Name = AppName };
            rat.Add(rec);
            tr.AddNewlyCreatedDBObject(rec, true);
        }

        /// <summary>Full XData record for the canonical wall entity.</summary>
        public ResultBuffer ToFullXData()
        {
            int flags = (HasAxis ? 1 : 0) | (HasFill ? 2 : 0);
            var rb = new ResultBuffer(
                new TypedValue((int)DxfCode.ExtendedDataRegAppName, AppName),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, FullMarker),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, SchemaVersion),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, Id.ToString("N")),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, Role ?? "EXT-WALLS"),
                new TypedValue((int)DxfCode.ExtendedDataReal, Width),
                new TypedValue((int)DxfCode.ExtendedDataInteger16, (short)flags),
                new TypedValue((int)DxfCode.ExtendedDataInteger32, Centerline.Count));
            foreach (Point3d p in Centerline)
                rb.Add(new TypedValue((int)DxfCode.ExtendedDataWorldXCoordinate, p));
            return rb;
        }

        /// <summary>Lightweight back-reference XData (id only) for secondary entities.</summary>
        public static ResultBuffer RefXData(Guid id)
        {
            return new ResultBuffer(
                new TypedValue((int)DxfCode.ExtendedDataRegAppName, AppName),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, RefMarker),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, id.ToString("N")));
        }

        /// <summary>XData for a healed wall-network entity: the ids of its member walls.</summary>
        public static ResultBuffer NetXData(IEnumerable<Guid> ids)
        {
            var rb = new ResultBuffer(
                new TypedValue((int)DxfCode.ExtendedDataRegAppName, AppName),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, NetMarker));
            foreach (Guid g in ids)
                rb.Add(new TypedValue((int)DxfCode.ExtendedDataAsciiString, g.ToString("N")));
            return rb;
        }

        /// <summary>
        /// Compact record for the named-object store (no regapp/marker; Xrecord codes):
        /// [1]id [1]role [40]width [70]flags [90]count then [10] points.
        /// </summary>
        public ResultBuffer ToRecordBuffer()
        {
            int flags = (HasAxis ? 1 : 0) | (HasFill ? 2 : 0);
            var rb = new ResultBuffer(
                new TypedValue((int)DxfCode.Text, Id.ToString("N")),
                new TypedValue((int)DxfCode.Text, Role ?? "EXT-WALLS"),
                new TypedValue((int)DxfCode.Real, Width),
                new TypedValue((int)DxfCode.Int16, (short)flags),
                new TypedValue((int)DxfCode.Int32, Centerline.Count));
            foreach (Point3d p in Centerline)
                rb.Add(new TypedValue((int)DxfCode.XCoordinate, p));
            return rb;
        }

        /// <summary>Parse a record produced by <see cref="ToRecordBuffer"/>.</summary>
        public static WallData FromRecordBuffer(ResultBuffer rb)
        {
            if (rb == null)
                return null;
            try
            {
                TypedValue[] v = rb.AsArray();
                if (v.Length < 5)
                    return null;

                var wd = new WallData
                {
                    Id = Guid.ParseExact(Convert.ToString(v[0].Value), "N"),
                    Role = Convert.ToString(v[1].Value),
                    Width = Convert.ToDouble(v[2].Value),
                };
                int flags = Convert.ToInt16(v[3].Value);
                wd.HasAxis = (flags & 1) != 0;
                wd.HasFill = (flags & 2) != 0;

                int count = Convert.ToInt32(v[4].Value);
                for (int i = 0; i < count && 5 + i < v.Length; i++)
                    wd.Centerline.Add((Point3d)v[5 + i].Value);
                return wd;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Parse a full record from an entity, or null if it has none.</summary>
        public static WallData TryReadFull(Entity ent)
        {
            ResultBuffer rb = ent.GetXDataForApplication(AppName);
            if (rb == null)
                return null;

            try
            {
                TypedValue[] v = rb.AsArray();
                if (v.Length < 8 || Convert.ToString(v[1].Value) != FullMarker)
                    return null;

                var wd = new WallData
                {
                    Id = Guid.ParseExact(Convert.ToString(v[3].Value), "N"),
                    Role = Convert.ToString(v[4].Value),
                    Width = Convert.ToDouble(v[5].Value),
                };
                int flags = Convert.ToInt16(v[6].Value);
                wd.HasAxis = (flags & 1) != 0;
                wd.HasFill = (flags & 2) != 0;

                int count = Convert.ToInt32(v[7].Value);
                for (int i = 0; i < count && 8 + i < v.Length; i++)
                    wd.Centerline.Add((Point3d)v[8 + i].Value);
                return wd;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Read the wall id from either a full or a back-reference record.</summary>
        public static bool TryReadId(Entity ent, out Guid id)
        {
            id = Guid.Empty;
            ResultBuffer rb = ent.GetXDataForApplication(AppName);
            if (rb == null)
                return false;

            try
            {
                TypedValue[] v = rb.AsArray();
                string marker = v.Length > 1 ? Convert.ToString(v[1].Value) : null;
                if (marker == FullMarker && v.Length > 3)
                {
                    id = Guid.ParseExact(Convert.ToString(v[3].Value), "N");
                    return true;
                }
                if (marker == RefMarker && v.Length > 2)
                {
                    id = Guid.ParseExact(Convert.ToString(v[2].Value), "N");
                    return true;
                }
            }
            catch
            {
                // fall through
            }
            return false;
        }

        /// <summary>
        /// Resolve the full record for a picked entity, searching model space for the
        /// canonical entity if the pick only carried a back-reference.
        /// </summary>
        public static WallData Resolve(Transaction tr, Database db, Entity picked)
        {
            WallData wd = TryReadFull(picked);
            if (wd != null)
                return wd;
            if (TryReadId(picked, out Guid id))
                return FindById(tr, db, id);
            return null;
        }

        /// <summary>Read the member wall ids from a healed wall-network entity.</summary>
        public static bool TryReadNetIds(Entity ent, out List<Guid> ids)
        {
            ids = new List<Guid>();
            ResultBuffer rb = ent.GetXDataForApplication(AppName);
            if (rb == null)
                return false;
            try
            {
                TypedValue[] v = rb.AsArray();
                if (v.Length < 2 || Convert.ToString(v[1].Value) != NetMarker)
                    return false;
                for (int i = 2; i < v.Length; i++)
                    ids.Add(Guid.ParseExact(Convert.ToString(v[i].Value), "N"));
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>True if the entity is Carson wall geometry (a wall outline or a network).</summary>
        public static bool IsWallGeometry(Entity ent)
        {
            ResultBuffer rb = ent.GetXDataForApplication(AppName);
            if (rb == null)
                return false;
            try
            {
                TypedValue[] v = rb.AsArray();
                string m = v.Length > 1 ? Convert.ToString(v[1].Value) : null;
                return m == FullMarker || m == NetMarker;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Find a wall record by id: the named-object store first (authoritative, survives
        /// healing), then a legacy scan of model space for a full-XData outline.
        /// </summary>
        public static WallData FindById(Transaction tr, Database db, Guid id)
        {
            WallData fromStore = WallStore.Load(tr, db, id);
            if (fromStore != null)
                return fromStore;

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent))
                    continue;
                WallData wd = TryReadFull(ent);
                if (wd != null && wd.Id == id)
                    return wd;
            }
            return null;
        }
    }
}
