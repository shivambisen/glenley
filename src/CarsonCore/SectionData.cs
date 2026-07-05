using System;
using System.Collections.Generic;
using System.IO;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>Which way the section plane LOOKS. Picks which half-plane of the cut is "toward the
    /// viewer": objects on that side are drawn as a visible elevation, objects on the far side hidden
    /// (dashed). Reversing the direction swaps visible↔hidden. Rendering only — never geometry.</summary>
    public enum ViewDir { North, South, East, West }

    /// <summary>How the cutting plane sees one object, so each renderer draws by mode instead of deciding
    /// internally: CUT (the plane slices it → concrete section), VISIBLE (beyond, on the faced side →
    /// solid elevation), HIDDEN (beyond, far side → dashed).</summary>
    public enum VisibilityMode { Cut, Visible, Hidden }

    /// <summary>
    /// A LIVE derived section/elevation. Stores its definition — the cut line (in the reference
    /// plan's coords), the reference level it was drawn in, where the drawing is placed, a scale, and
    /// a content hash of the model it depends on — so it survives save/reload and 12E can detect
    /// staleness and regenerate.
    /// </summary>
    public sealed class SectionView
    {
        public Guid Id;
        public Point3d CutA;        // reference-plan coords
        public Point3d CutB;
        public int RefLevel;        // which level's plan the cut was drawn in
        public Point3d Placement;   // where the section drawing's (along 0, Z 0) sits
        public double Scale = 1.0;
        public bool Elevation;      // false = section (with cut), true = elevation (12E/§5)
        public ViewDir Dir = ViewDir.South;  // viewing direction (which side is visible vs hidden)
        public long Hash;           // content hash of dependent model objects
    }

    /// <summary>Named-object store of section views.</summary>
    public static class SectionStore
    {
        public const string DictName = "CARSON_SECTIONS";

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

        public static void Save(Transaction tr, Database db, SectionView s)
        {
            DBDictionary dict = GetDict(tr, db, true);
            var rb = new ResultBuffer(
                new TypedValue((int)DxfCode.Text, s.Id.ToString("N")),
                new TypedValue((int)DxfCode.XCoordinate, s.CutA),
                new TypedValue((int)DxfCode.XCoordinate, s.CutB),
                new TypedValue((int)DxfCode.Int16, (short)s.RefLevel),
                new TypedValue((int)DxfCode.XCoordinate, s.Placement),
                new TypedValue((int)DxfCode.Real, s.Scale),
                new TypedValue((int)DxfCode.Int16, (short)(s.Elevation ? 1 : 0)),
                new TypedValue((int)DxfCode.Text, s.Hash.ToString()),
                new TypedValue((int)DxfCode.Int16, (short)s.Dir));   // viewing direction (optional tail)
            var xrec = new Xrecord { Data = rb };
            dict.SetAt(s.Id.ToString("N"), xrec);
            tr.AddNewlyCreatedDBObject(xrec, true);
        }

        public static void Remove(Transaction tr, Database db, Guid id)
        {
            DBDictionary dict = GetDict(tr, db, false);
            string key = id.ToString("N");
            if (dict != null && dict.Contains(key))
                dict.Remove(key);
        }

        public static List<SectionView> LoadAll(Transaction tr, Database db)
        {
            var list = new List<SectionView>();
            DBDictionary dict = GetDict(tr, db, false);
            if (dict == null)
                return list;
            foreach (DBDictionaryEntry e in dict)
                if (tr.GetObject(e.Value, OpenMode.ForRead) is Xrecord xrec)
                {
                    SectionView s = Parse(xrec.Data);
                    if (s != null) list.Add(s);
                }
            return list;
        }

        private static SectionView Parse(ResultBuffer rb)
        {
            if (rb == null) return null;
            try
            {
                TypedValue[] v = rb.AsArray();
                if (v.Length < 8) return null;
                return new SectionView
                {
                    Id = Guid.ParseExact(Convert.ToString(v[0].Value), "N"),
                    CutA = (Point3d)v[1].Value,
                    CutB = (Point3d)v[2].Value,
                    RefLevel = Convert.ToInt16(v[3].Value),
                    Placement = (Point3d)v[4].Value,
                    Scale = Convert.ToDouble(v[5].Value),
                    Elevation = Convert.ToInt16(v[6].Value) != 0,
                    Hash = long.TryParse(Convert.ToString(v[7].Value), out long h) ? h : 0,
                    Dir = v.Length >= 9 ? (ViewDir)Convert.ToInt16(v[8].Value) : ViewDir.South,
                };
            }
            catch { return null; }
        }

        /// <summary>A cheap content hash over the CC model objects a section depends on (markers +
        /// extents). Changes when a wall/column/beam/opening/stair is added, moved or edited.</summary>
        public static long ContentHash(Transaction tr, Database db)
        {
            long h = 17;
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent))
                    continue;
                string m = WallXData.Marker(ent);
                if (m == null || m == WallXData.SectionMarker)
                    continue;
                unchecked
                {
                    h = h * 31 + m.GetHashCode();
                    try
                    {
                        Extents3d e = ent.GeometricExtents;
                        h = h * 31 + Q(e.MinPoint.X) * 7 + Q(e.MinPoint.Y) * 13 + Q(e.MaxPoint.X) * 17 + Q(e.MaxPoint.Y) * 19;
                    }
                    catch { }
                }
            }

            // Stage 13: geometry may live in xref'd floor/component files. Fold their on-disk write
            // times in, so a floor saved from its own session reads as a model change (the 12E reactor
            // and CCSECTIONUPDATE then rebuild instead of trusting a stale hash). NOD manifest only —
            // no JSON IO on the idle path.
            try
            {
                unchecked
                {
                    foreach (Level l in BuildingModel.Load(tr, db))
                    {
                        if (string.IsNullOrEmpty(l.SourceFile)) continue;
                        string p = ProjectModel.Resolve(db, l.SourceFile);
                        if (p != null && File.Exists(p)) h = h * 31 + File.GetLastWriteTimeUtc(p).Ticks;
                    }
                    ProjectManifest pm = ProjectModel.LoadNod(tr, db);
                    if (pm != null)
                        foreach (ComponentEntry c in pm.Components)
                        {
                            string p = ProjectModel.Resolve(db, c.File);
                            if (p != null && File.Exists(p)) h = h * 31 + File.GetLastWriteTimeUtc(p).Ticks;
                        }
                }
            }
            catch { }
            return h;
        }

        private static long Q(double v) => (long)Math.Round(v); // quantise to 1mm
    }
}
