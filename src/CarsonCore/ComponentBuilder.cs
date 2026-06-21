using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Draws / erases / regenerates a placed component. The symbol (procedural geometry or an
    /// inserted learned-preset block) is built in the component's local frame inside an anonymous
    /// block; that block is inserted at the record's world position + rotation, tagged so a pick
    /// resolves back to the record and a swap can redraw it in place.
    /// </summary>
    public static class ComponentBuilder
    {
        /// <summary>Resolve a record's catalog type (procedural or learned preset), or null.</summary>
        public static IComponentType Resolve(ComponentRecord rec)
            => TypeCatalog.Get(rec.Family, rec.TypeKey) as IComponentType;

        /// <summary>Draw the component for <paramref name="rec"/>; returns the block reference id.</summary>
        public static ObjectId Draw(Transaction tr, Database db, ComponentRecord rec)
        {
            IComponentType type = Resolve(rec);
            if (type == null)
                return ObjectId.Null;

            string layer = string.IsNullOrEmpty(rec.Layer) ? type.FurnitureLayer : rec.Layer;
            LayerStandards.EnsureLayer(tr, db, layer);
            WallXData.EnsureRegApp(tr, db);

            // Anonymous block holding the local-frame symbol.
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForWrite);
            var btr = new BlockTableRecord { Name = "*U", Origin = Point3d.Origin };
            ObjectId btrId = bt.Add(btr);
            tr.AddNewlyCreatedDBObject(btr, true);

            var local = new ObjectParams
            {
                Id = rec.Id,
                Center = Point3d.Origin,
                Along = Vector3d.XAxis,
                Across = Vector3d.YAxis,
                Width = type.Footprint.Width,
                WallWidth = type.Footprint.Depth,
                Layer = "0",
            };
            type.Draw(local, tr, btr);

            // Insert at world position + rotation, tagged to the record.
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
            var br = new BlockReference(rec.Position, btrId) { Layer = layer, Rotation = rec.Rotation };
            double sc = rec.Scale <= 0 ? 1.0 : rec.Scale;
            if (Math.Abs(sc - 1.0) > 1e-9)
                br.ScaleFactors = new Scale3d(sc);
            ms.AppendEntity(br);
            tr.AddNewlyCreatedDBObject(br, true);
            br.XData = WallXData.IdXData(WallXData.CompMarker, rec.Id);
            return br.ObjectId;
        }

        /// <summary>Erase the geometry of one component (block reference + its anon definition).</summary>
        public static void Erase(Transaction tr, Database db, Guid id)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            var refs = new List<ObjectId>();
            var defs = new List<ObjectId>();
            foreach (ObjectId oid in ms)
            {
                if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent
                    && WallXData.TryReadId(ent, WallXData.CompMarker, out Guid g) && g == id)
                {
                    refs.Add(oid);
                    if (ent is BlockReference br) defs.Add(br.BlockTableRecord);
                }
            }
            foreach (ObjectId oid in refs)
                ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();
            foreach (ObjectId d in defs)
                try { (tr.GetObject(d, OpenMode.ForWrite) as BlockTableRecord)?.Erase(); } catch { }
        }

        /// <summary>Erase the old geometry then redraw from the (possibly edited) record.</summary>
        public static void Regenerate(Transaction tr, Database db, ComponentRecord rec)
        {
            Erase(tr, db, rec.Id);
            Draw(tr, db, rec);
        }
    }
}
