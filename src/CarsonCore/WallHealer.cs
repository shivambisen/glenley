using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Corner healing / junction cleanup. Rebuilds every wall's visible double-line faces from
    /// the master centerlines so junctions are always clean:
    ///
    ///   - same-role walls are boolean-unioned (L / T / cross corners merge cleanly);
    ///   - the exterior shell is subtracted from interior partitions (interiors butt the shell);
    ///   - every column is subtracted from both, so walls read cleanly around columns (de-clash).
    ///
    /// The unioned region per role is exploded back into face LINES (tagged FACE) on the role
    /// layer. Masters and columns are never touched, so this is safe to run repeatedly and from
    /// the reactor.
    /// </summary>
    public static class WallHealer
    {
        private sealed class Axis
        {
            public Guid Id;
            public List<Point3d> Centerline;
            public double Width;
            public string Role;
        }

        /// <summary>Guarded, single-transaction entry. Used by CCWALLHEAL, CCWALL/CCCOL and the reactor.</summary>
        public static void Heal()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            if (doc == null)
                return;

            WallReactor.Suspend();
            try
            {
                Txn.Run((tr, db) => HealAll(tr, db));
                // Re-trace rooms against the now-committed walls (boundary tracing must run outside
                // the heal transaction). Reactor stays suspended so the redraw doesn't re-trigger.
                try { RoomBuilder.Refresh(doc); } catch { }
            }
            catch (Exception ex)
            {
                doc.Editor.WriteMessage("\nWall heal failed: " + ex.Message);
            }
            finally
            {
                WallReactor.Resume();
            }
        }

        /// <summary>Regenerate all wall faces + opening symbols. Must run inside a transaction
        /// (and with the reactor suspended).</summary>
        public static void HealAll(Transaction tr, Database db)
        {
            WallXData.EnsureRegApp(tr, db);
            CarsonTypes.RegisterAll(); // ensure the catalog is populated

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

            var extMasters = new List<Axis>();
            var intMasters = new List<Axis>();
            var byId = new Dictionary<Guid, Axis>();
            var columnIds = new List<ObjectId>();
            var faceIds = new List<ObjectId>();
            var symIds = new List<ObjectId>();
            var oldSymDefIds = new List<ObjectId>(); // anonymous block defs to purge
            // Where each opening's block currently sits (so a user move can be detected -> slide).
            var existingRefPos = new Dictionary<Guid, Point3d>();

            foreach (ObjectId oid in ms)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent))
                    continue;

                switch (WallXData.Marker(ent))
                {
                    case WallXData.AxisMarker:
                        if (WallXData.ReadAxis(ent, out Guid id, out string role, out double width, out _))
                        {
                            List<Point3d> pts = WallXData.ReadCenterline(ent);
                            if (pts.Count >= 2)
                            {
                                var ax = new Axis { Id = id, Centerline = pts, Width = width, Role = role };
                                byId[id] = ax;
                                if (string.Equals(role, "INT-WALLS", StringComparison.OrdinalIgnoreCase))
                                    intMasters.Add(ax);
                                else
                                    extMasters.Add(ax);
                            }
                        }
                        break;
                    case WallXData.ColMarker:
                        columnIds.Add(oid);
                        break;
                    case WallXData.FaceMarker:
                        faceIds.Add(oid);
                        break;
                    case WallXData.SymMarker:
                        symIds.Add(oid);
                        if (ent is BlockReference br)
                        {
                            oldSymDefIds.Add(br.BlockTableRecord);
                            if (WallXData.TryReadSymbolId(br, out Guid sid))
                                existingRefPos[sid] = br.Position;
                        }
                        break;
                }
            }

            // Erase the previous derived geometry (faces + opening symbol blocks), then purge the
            // now-unreferenced anonymous symbol block definitions so they don't accumulate.
            foreach (ObjectId oid in faceIds)
                ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();
            foreach (ObjectId oid in symIds)
                ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();
            foreach (ObjectId defId in oldSymDefIds)
            {
                try { (tr.GetObject(defId, OpenMode.ForWrite) as BlockTableRecord)?.Erase(); }
                catch { /* still referenced / shared — leave it */ }
            }

            // Union per role (from per-segment quads — robust for loops / overlaps).
            Region ext = UnionMasters(extMasters);
            Region inter = UnionMasters(intMasters);

            // If a union failed entirely but walls exist, we'll fall back to raw outlines so
            // walls are NEVER invisible (only their junctions go un-healed).
            bool extRaw = ext == null && extMasters.Count > 0;
            bool intRaw = inter == null && intMasters.Count > 0;

            // Interior partitions butt the exterior shell.
            if (ext != null && inter != null)
                Subtract(inter, ext);

            // Columns cut both so walls read around them.
            foreach (ObjectId cid in columnIds)
            {
                Region col = ColumnRegion(tr, cid);
                if (col == null)
                    continue;
                if (ext != null) Subtract(ext, col);
                if (inter != null) Subtract(inter, col);
                col.Dispose();
            }

            // Openings: place each from its host wall, cut the break, remember for the symbol pass.
            var placed = new List<Placement>();
            foreach (OpeningRecord o in OpeningStore.LoadAll(tr, db))
            {
                if (!byId.TryGetValue(o.HostId, out Axis host))
                    continue; // orphaned (host wall gone)

                // Slide: if the user dragged/moved the opening's block, project its new position
                // back onto the host centerline and adopt that as the new distance-along.
                if (existingRefPos.TryGetValue(o.Id, out Point3d refPos)
                    && WallBuilder.PointAtDist(host.Centerline, o.PosDist, out Point3d expected, out _)
                    && expected.DistanceTo(refPos) > 1.0)
                {
                    WallBuilder.ClosestAlong(host.Centerline, refPos, out double newDist, out _);
                    o.PosDist = newDist;
                    OpeningStore.Save(tr, db, o);
                }

                if (!WallBuilder.PointAtDist(host.Centerline, o.PosDist, out Point3d c, out Vector3d along))
                    continue;

                Region brk = BreakRegion(c, along, o.Width, host.Width);
                if (brk != null)
                {
                    bool isInt = string.Equals(host.Role, "INT-WALLS", StringComparison.OrdinalIgnoreCase);
                    if (isInt && inter != null) Subtract(inter, brk);
                    else if (!isInt && ext != null) Subtract(ext, brk);
                    brk.Dispose();
                }
                placed.Add(new Placement { Rec = o, Center = c, Along = along, WallWidth = host.Width });
            }

            DrawFaces(tr, db, ms, ext, "EXT-WALLS");
            DrawFaces(tr, db, ms, inter, "INT-WALLS");
            ext?.Dispose();
            inter?.Dispose();

            if (extRaw) DrawRawOutlines(tr, db, ms, extMasters, "EXT-WALLS");
            if (intRaw) DrawRawOutlines(tr, db, ms, intMasters, "INT-WALLS");

            // Symbols (doors/windows) on top of the cut walls.
            foreach (Placement pl in placed)
                DrawSymbol(tr, db, ms, pl);

            // Keep any placed schedule in sync with the model.
            try { Schedules.Refresh(tr, db); } catch { }
        }

        private struct Placement
        {
            public OpeningRecord Rec;
            public Point3d Center;
            public Vector3d Along;
            public double WallWidth;
        }

        /// <summary>Rectangle spanning the opening width × (wall thickness + margin), as a region.</summary>
        private static Region BreakRegion(Point3d center, Vector3d along, double width, double wallWidth)
        {
            var across = new Vector3d(-along.Y, along.X, 0.0);
            double ha = width / 2.0;
            double ht = wallWidth / 2.0 + 1.0; // extend past both faces for a clean cut
            var quad = new[]
            {
                center - along * ha - across * ht,
                center + along * ha - across * ht,
                center + along * ha + across * ht,
                center - along * ha + across * ht,
            };
            return MakeQuadRegion(quad);
        }

        /// <summary>
        /// Draw one opening as a single anonymous block reference, so it selects, moves and
        /// deletes as one object. The symbol is built in the block's LOCAL frame (origin = centre,
        /// +X = along the wall) and the reference carries the placement (position + rotation).
        /// </summary>
        private static void DrawSymbol(Transaction tr, Database db, BlockTableRecord ms, Placement pl)
        {
            IObjectType type = TypeCatalog.Get(pl.Rec.Family, pl.Rec.TypeKey);
            if (type == null)
                return;

            string layer = pl.Rec.Layer;
            LayerStandards.EnsureLayer(tr, db, layer);

            // 1) Build an ANONYMOUS block definition (symbol in local coords). Anonymous so a
            //    double-click can't open it in the Block Editor — it goes straight to our panel.
            ObjectId btrId = CreateAnonBlock(tr, db, btr =>
            {
                var p = new ObjectParams
                {
                    Id = pl.Rec.Id,
                    Center = Point3d.Origin,
                    Along = Vector3d.XAxis,
                    Across = Vector3d.YAxis,
                    Width = pl.Rec.Width,
                    WallWidth = pl.WallWidth,
                    Hand = pl.Rec.Hand,
                    Layer = "0", // inherit the reference's layer
                };
                try { type.Draw(p, tr, btr); }
                catch { /* a bad symbol shouldn't abort the heal */ }
            });
            if (btrId.IsNull)
                return;

            // 2) Insert the reference at the world placement.
            double angle = Math.Atan2(pl.Along.Y, pl.Along.X);
            var bref = new BlockReference(pl.Center, btrId) { Layer = layer, Rotation = angle };
            ms.AppendEntity(bref);
            tr.AddNewlyCreatedDBObject(bref, true);
            bref.XData = WallXData.SymbolXData(pl.Rec.Id, pl.Center);
        }

        /// <summary>Create a fresh anonymous block definition and draw into it.</summary>
        private static ObjectId CreateAnonBlock(Transaction tr, Database db, Action<BlockTableRecord> draw)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForWrite);
            var btr = new BlockTableRecord { Name = "*U", Origin = Point3d.Origin }; // "*U" => anonymous
            ObjectId id = bt.Add(btr);
            tr.AddNewlyCreatedDBObject(btr, true);
            draw(btr);
            return id;
        }

        private static Region UnionMasters(List<Axis> masters)
        {
            Region acc = null;
            foreach (Axis a in masters)
            {
                foreach (Point3d[] quad in WallBuilder.SegmentQuads(a.Centerline, a.Width))
                {
                    Region r = MakeQuadRegion(quad);
                    if (r == null)
                        continue;
                    if (acc == null)
                    {
                        acc = r;
                    }
                    else
                    {
                        try { acc.BooleanOperation(BooleanOperationType.BoolUnite, r); }
                        catch { }
                        r.Dispose();
                    }
                }
            }
            return acc;
        }

        /// <summary>Safety net: draw each wall's raw double-line outline (un-healed but visible).</summary>
        private static void DrawRawOutlines(Transaction tr, Database db, BlockTableRecord ms,
                                            List<Axis> masters, string layer)
        {
            LayerStandards.EnsureLayer(tr, db, layer);
            foreach (Axis a in masters)
            {
                try
                {
                    List<Point3d> outline = WallBuilder.BuildOutline(a.Centerline, a.Width);
                    Polyline pl = GeometryUtils.PolylineFromPoints(outline, closed: true);
                    pl.SetDatabaseDefaults();
                    pl.Layer = layer;
                    Txn.AppendToModelSpace(tr, db, pl);
                    pl.XData = WallXData.FaceXData();
                }
                catch { }
            }
        }

        private static Region MakeQuadRegion(Point3d[] quad)
        {
            Polyline pl = null;
            try
            {
                pl = GeometryUtils.PolylineFromPoints(quad, closed: true);
                return RegionFromCurve(pl);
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

        private static void Subtract(Region target, Region cutter)
        {
            try
            {
                using (var clone = (Region)cutter.Clone())
                    target.BooleanOperation(BooleanOperationType.BoolSubtract, clone);
            }
            catch
            {
                // leave target unchanged on failure
            }
        }

        private static Region ColumnRegion(Transaction tr, ObjectId colId)
        {
            Entity clone = null;
            try
            {
                if (!(tr.GetObject(colId, OpenMode.ForRead) is Curve curve))
                    return null;
                clone = (Entity)curve.Clone();
                return RegionFromCurve(clone);
            }
            catch
            {
                return null;
            }
            finally
            {
                clone?.Dispose();
            }
        }

        private static Region RegionFromCurve(Entity closedCurve)
        {
            var curves = new DBObjectCollection { closedCurve };
            DBObjectCollection regions = Region.CreateFromCurves(curves);
            if (regions.Count == 0)
                return null;
            var region = (Region)regions[0];
            for (int i = 1; i < regions.Count; i++)
                ((Region)regions[i]).Dispose();
            return region;
        }

        private static void DrawFaces(Transaction tr, Database db, BlockTableRecord ms, Region region, string layer)
        {
            if (region == null)
                return;
            try
            {
                if (region.Area < 1e-6)
                    return;
            }
            catch
            {
                return;
            }

            LayerStandards.EnsureLayer(tr, db, layer);

            var pieces = new DBObjectCollection();
            region.Explode(pieces);
            foreach (DBObject obj in pieces)
            {
                if (obj is Entity e)
                {
                    e.Layer = layer;
                    Txn.AppendToModelSpace(tr, db, e);
                    e.XData = WallXData.FaceXData();
                }
            }
        }
    }
}
