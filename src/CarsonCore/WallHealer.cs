using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.HealCommands))]

namespace CarsonCore
{
    /// <summary>
    /// CCHEAL: corner healing / wall junction cleanup. Where walls meet (L-corner, T-junction
    /// or cross) the raw per-wall double lines overlap and cross. Healing rebuilds the geometry
    /// from the wall records and unions it into a clean network:
    ///
    ///   - same-role walls are boolean-unioned (L / T / cross corners merge cleanly);
    ///   - the exterior shell is subtracted from the interior partitions, so interiors butt
    ///     the shell's inner face instead of crossing it.
    ///
    /// Each role becomes one region entity, tagged with the ids of its member walls. The
    /// authoritative wall records in <see cref="WallStore"/> are never altered, so a healed
    /// network can be re-healed, queried, or rebuilt at any time.
    /// </summary>
    public class HealCommands
    {
        [CommandMethod("CCHEAL")]
        public void CcHeal()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;

            int wallCount = 0, extCount = 0, intCount = 0;
            bool nothing = false;

            Txn.Run((tr, db) =>
            {
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

                // 1) Collect every wall referenced by existing geometry, plus the entities to
                //    replace. Walls are keyed by id so re-healing never double-counts.
                var walls = new Dictionary<Guid, WallData>();
                var toErase = new List<ObjectId>();

                foreach (ObjectId oid in ms)
                {
                    if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent))
                        continue;

                    WallData full = WallData.TryReadFull(ent);
                    if (full != null)
                    {
                        walls[full.Id] = full;
                        toErase.Add(oid);
                        continue;
                    }
                    if (WallData.TryReadNetIds(ent, out List<Guid> netIds))
                    {
                        foreach (Guid mid in netIds)
                        {
                            WallData w = WallStore.Load(tr, db, mid);
                            if (w != null)
                                walls[w.Id] = w;
                        }
                        toErase.Add(oid);
                        continue;
                    }
                    if (WallData.TryReadId(ent, out _))
                        toErase.Add(oid); // centerline / hatch back-reference
                }

                if (walls.Count == 0)
                {
                    nothing = true;
                    return;
                }
                wallCount = walls.Count;

                var all = new List<WallData>(walls.Values);

                // 2) Re-affirm the authoritative records.
                foreach (WallData w in all)
                    WallStore.Save(tr, db, w);

                // 3) Union per role.
                Region extUnion = BuildUnion(all, "EXT-WALLS", out List<Guid> extIds);
                Region intUnion = BuildUnion(all, "INT-WALLS", out List<Guid> intIds);

                // 4) Interior partitions butt the exterior shell.
                if (extUnion != null && intUnion != null)
                {
                    using (Region clone = (Region)extUnion.Clone())
                    {
                        try { intUnion.BooleanOperation(BooleanOperationType.BoolSubtract, clone); }
                        catch { /* leave interiors as-is on failure */ }
                    }
                }

                // 5) Replace old geometry.
                foreach (ObjectId oid in toErase)
                    ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();

                WallData.EnsureRegApp(tr, db);

                // 6) Append the healed regions, tagged with their members.
                extCount = AppendNetwork(tr, db, extUnion, "EXT-WALLS", extIds);
                intCount = AppendNetwork(tr, db, intUnion, "INT-WALLS", intIds);

                // 7) Redraw centerlines for walls that had the axis toggle.
                foreach (WallData w in all)
                {
                    if (!w.HasAxis || w.Centerline.Count < 2)
                        continue;
                    LayerStandards.EnsureLayer(tr, db, WallBuilder.CenterlineLayer);
                    Polyline axis = GeometryUtils.PolylineFromPoints(w.Centerline, closed: false);
                    axis.SetDatabaseDefaults();
                    axis.Layer = WallBuilder.CenterlineLayer;
                    axis.LinetypeScale = Math.Max(1.0, w.Width * 2.0);
                    Txn.AppendToModelSpace(tr, db, axis);
                    axis.XData = WallData.RefXData(w.Id);
                }
            });

            if (nothing)
            {
                ed.WriteMessage("\nNo Carson walls found to heal.");
                return;
            }
            ed.WriteMessage(
                $"\nHealed {wallCount} wall(s) into a clean network (EXT: {extCount}, INT: {intCount}).");
        }

        /// <summary>Union all walls of a role into a single region; null if there are none.</summary>
        private static Region BuildUnion(List<WallData> walls, string role, out List<Guid> memberIds)
        {
            memberIds = new List<Guid>();
            Region acc = null;
            foreach (WallData w in walls)
            {
                if (!string.Equals(w.Role, role, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (w.Centerline.Count < 2)
                    continue;

                Region r = MakeRegion(w);
                if (r == null)
                    continue;

                memberIds.Add(w.Id);
                if (acc == null)
                {
                    acc = r;
                }
                else
                {
                    try { acc.BooleanOperation(BooleanOperationType.BoolUnite, r); }
                    catch { /* skip an un-unionable region */ }
                    r.Dispose();
                }
            }
            return acc;
        }

        /// <summary>Create a region from one wall's poché outline; null on any failure.</summary>
        private static Region MakeRegion(WallData w)
        {
            Polyline pl = null;
            try
            {
                List<Point3d> outline = WallBuilder.BuildOutline(w.Centerline, w.Width);
                pl = GeometryUtils.PolylineFromPoints(outline, closed: true);

                var curves = new DBObjectCollection { pl };
                DBObjectCollection regions = Region.CreateFromCurves(curves);
                if (regions.Count == 0)
                    return null;

                var region = (Region)regions[0];
                for (int i = 1; i < regions.Count; i++)
                    ((Region)regions[i]).Dispose();
                return region;
            }
            catch
            {
                return null;
            }
            finally
            {
                pl?.Dispose();
            }
        }

        /// <summary>Append a healed region to model space, tagged with member ids. Returns member count.</summary>
        private static int AppendNetwork(Transaction tr, Database db, Region region, string layer, List<Guid> ids)
        {
            if (region == null)
                return 0;
            LayerStandards.EnsureLayer(tr, db, layer);
            region.Layer = layer;
            Txn.AppendToModelSpace(tr, db, region);
            region.XData = WallData.NetXData(ids);
            return ids.Count;
        }
    }
}
