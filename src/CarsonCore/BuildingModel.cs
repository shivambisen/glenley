using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// One storey in the Building model: its real elevation (FFL), floor-to-floor height, slab
    /// thickness, and the base point of its plan (<see cref="PlanOrigin"/>) — the seam that lets a
    /// single cut line, drawn in one reference plan, be mapped into every level's plan and stacked
    /// by FFL into a combined full-height section.
    ///
    /// Stage 13 generalises the mapping: a level maps to a FILE + origin, not just a region of this
    /// DWG. <see cref="SourceFile"/> names the DWG the plan lives in ("" = this drawing); for a
    /// file-bound level <see cref="PlanOrigin"/> is in the FILE's coordinates (conventionally (0,0)
    /// — the plan is drawn around the file's origin) and <see cref="ProjectModel.EffectiveLevels"/>
    /// re-bases it to where the file's xref sits in the host.
    /// </summary>
    public sealed class Level
    {
        public int Index;
        public string Name = "";
        public double FFL;                  // real finished-floor-level elevation, mm
        public double Height;               // floor-to-floor height, mm
        public double SlabThickness = 150;  // slab above this level, mm
        public Point3d PlanOrigin;          // plan base point (in SourceFile's coords when file-bound)
        public string SourceFile = "";      // DWG this plan lives in, relative to the project folder ("" = this drawing)

        /// <summary>Underside of the slab above (FFL + height − slab).</summary>
        public double SlabSoffit => FFL + Height - SlabThickness;
    }

    /// <summary>
    /// Ordered list of <see cref="Level"/>s, persisted in the NOD so the building survives
    /// save/reload, plus the plan↔building coordinate transforms. Floors are drawn separately in
    /// the DWG; each level records where its plan sits (<see cref="Level.PlanOrigin"/>). Distinct
    /// floors point to different plans; several levels may share one plan (typical-floor instancing).
    /// </summary>
    public static class BuildingModel
    {
        public const string DictName = "CARSON_BUILDING";
        private const string RecKey = "LEVELS";

        // ---- persistence ----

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

        public static List<Level> Load(Transaction tr, Database db)
        {
            var levels = new List<Level>();
            DBDictionary dict = GetDict(tr, db, false);
            if (dict == null || !dict.Contains(RecKey))
                return levels;
            var xrec = (Xrecord)tr.GetObject(dict.GetAt(RecKey), OpenMode.ForRead);
            TypedValue[] v = xrec.Data?.AsArray();
            if (v == null || v.Length == 0)
                return levels;
            try
            {
                int count = Convert.ToInt32(v[0].Value);
                int i = 1;
                for (int k = 0; k < count && i + 5 < v.Length; k++)
                {
                    var lvl = new Level
                    {
                        Index = Convert.ToInt32(v[i++].Value),
                        Name = Convert.ToString(v[i++].Value),
                        FFL = Convert.ToDouble(v[i++].Value),
                        Height = Convert.ToDouble(v[i++].Value),
                        SlabThickness = Convert.ToDouble(v[i++].Value),
                        PlanOrigin = (Point3d)v[i++].Value,
                    };
                    // Stage-13 tail, type-peeked so pre-13 records still parse: the next value is the
                    // source file only if it's Text (a new level always starts with an Int32 index).
                    if (i < v.Length && v[i].TypeCode == (short)DxfCode.Text)
                        lvl.SourceFile = Convert.ToString(v[i++].Value) ?? "";
                    levels.Add(lvl);
                }
            }
            catch { /* return what parsed */ }
            return levels.OrderBy(l => l.Index).ToList();
        }

        public static void Save(Transaction tr, Database db, List<Level> levels)
        {
            DBDictionary dict = GetDict(tr, db, true);
            List<Level> sorted = levels.OrderBy(l => l.Index).ToList();
            var rb = new ResultBuffer(new TypedValue((int)DxfCode.Int32, sorted.Count));
            foreach (Level l in sorted)
            {
                rb.Add(new TypedValue((int)DxfCode.Int32, l.Index));
                rb.Add(new TypedValue((int)DxfCode.Text, l.Name ?? ""));
                rb.Add(new TypedValue((int)DxfCode.Real, l.FFL));
                rb.Add(new TypedValue((int)DxfCode.Real, l.Height));
                rb.Add(new TypedValue((int)DxfCode.Real, l.SlabThickness));
                rb.Add(new TypedValue((int)DxfCode.XCoordinate, l.PlanOrigin));
                rb.Add(new TypedValue((int)DxfCode.Text, l.SourceFile ?? ""));
            }
            var xrec = new Xrecord { Data = rb };
            dict.SetAt(RecKey, xrec);
            tr.AddNewlyCreatedDBObject(xrec, true);
        }

        public static Level Get(Transaction tr, Database db, int index)
            => Load(tr, db).FirstOrDefault(l => l.Index == index);

        /// <summary>Add the level, or replace the existing one with the same index. Kept sorted.</summary>
        public static void Upsert(Transaction tr, Database db, Level lvl)
        {
            List<Level> levels = Load(tr, db);
            levels.RemoveAll(l => l.Index == lvl.Index);
            levels.Add(lvl);
            Save(tr, db, levels);
        }

        // ---- coordinate transforms ----

        /// <summary>A plan point expressed relative to the level's plan origin (the shared footprint XY).</summary>
        public static Point3d PlanToFootprint(Level lvl, Point3d planPt)
            => planPt - lvl.PlanOrigin.GetAsVector();

        /// <summary>The footprint point placed back into this level's plan in the DWG.</summary>
        public static Point3d FootprintToPlan(Level lvl, Point3d footprint)
            => new Point3d(footprint.X + lvl.PlanOrigin.X, footprint.Y + lvl.PlanOrigin.Y, 0);

        /// <summary>Building (stacked) coordinate of a plan point: footprint XY at the level's real Z.</summary>
        public static Point3d PlanToBuilding(Level lvl, Point3d planPt)
        {
            Point3d f = PlanToFootprint(lvl, planPt);
            return new Point3d(f.X, f.Y, lvl.FFL + planPt.Z);
        }

        /// <summary>Map a point picked in <paramref name="reference"/>'s plan into <paramref name="target"/>'s
        /// plan — the basis for propagating one cut line to every floor (shared building footprint).</summary>
        public static Point3d MapCutToLevel(Point3d refPlanPt, Level reference, Level target)
            => FootprintToPlan(target, PlanToFootprint(reference, refPlanPt));
    }
}
