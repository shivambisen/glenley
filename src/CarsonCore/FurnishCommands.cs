using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using Autodesk.AutoCAD.Runtime;
using DbPolyline = Autodesk.AutoCAD.DatabaseServices.Polyline;

[assembly: CommandClass(typeof(CarsonCore.FurnishCommands))]

namespace CarsonCore
{
    /// <summary>
    /// CCFURNISH — fill a room with its furnishing template so everything fits inside and nothing
    /// collides with walls, columns, stairs, door swings or other furniture. Resolves each template
    /// component through the preset-preference map (learned block first, procedural fallback), runs
    /// the deterministic solver, previews the result as a live transient GHOST (cycle arrangements),
    /// and on Accept commits real geometry + counter/floor tile hatch. Reports what it skipped.
    /// </summary>
    public class FurnishCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        [CommandMethod("CCFURNISH")]
        public void CcFurnish()
        {
            Editor ed = Doc.Editor;
            CarsonTypes.RegisterAll();
            string libNote = PresetLibrary.AutoImport(Doc);
            if (libNote.Length > 0)
                ed.WriteMessage("\n" + libNote);
            try { Txn.Run((tr, db) => PresetStore.ReloadInto(tr, db)); } catch { }

            // 1) pick a room
            PromptPointResult pp = ed.GetPoint("\nPick a point inside the room to furnish: ");
            if (pp.Status != PromptStatus.OK)
                return;
            RoomRecord room = null;
            Txn.Run((tr, db) =>
                room = RoomStore.LoadAll(tr, db).FirstOrDefault(r => RoomGeometry.Contains(r.Boundary, pp.Value)));

            // Stage 13: no room here — the pick may be over a floor XREF whose room (and walls,
            // openings, fixtures) live in the floor FILE. Solve there, in FILE coordinates; only the
            // ghost preview is shifted to where the host displays the plan.
            ProjectEdit.FloorHit hit = null;
            if (room == null)
            {
                Txn.Run((tr, db) => hit = ProjectEdit.HitTest(tr, db, pp.Value));
                if (hit != null)
                {
                    Point3d filePick = pp.Value - hit.Offset;
                    ProjectEdit.ReadFloor(hit.AbsPath, (t, d) =>
                    {
                        try { PresetStore.ReloadInto(t, d); } catch { }
                        room = RoomStore.LoadAll(t, d).FirstOrDefault(r => RoomGeometry.Contains(r.Boundary, filePick));
                    });
                    if (room == null) hit = null;
                }
            }
            if (room == null)
            {
                ed.WriteMessage("\nNo room there. Run CCROOM on the space first.");
                return;
            }

            // 2) confirm / assign a room type that has a template
            string type = room.Type;
            if (!FurnishingTemplates.Has(type))
            {
                type = PromptTemplatedType(ed);
                if (type == null)
                {
                    ed.WriteMessage("\nNo furnishing template chosen.");
                    return;
                }
                room.Type = type;
                if (hit != null)
                    ProjectEdit.EditFloor(hit.AbsPath, (t, d) => { RoomStore.Save(t, d, room); RoomBuilder.Draw(t, d, room); });
                else
                    Txn.Run((tr, db) => { RoomStore.Save(tr, db, room); RoomBuilder.Draw(tr, db, room); });
            }
            FurnishingTemplate tmpl = FurnishingTemplates.For(type);
            ed.WriteMessage($"\nFurnishing as {RoomTaxonomy.Display(type)} ({tmpl.Strategy}).");

            // 3) build the solve request (obstacles + resolved items) once — from the room's own db
            SolveRequest req = null;
            var unresolved = new List<string>();
            if (hit != null)
                ProjectEdit.ReadFloor(hit.AbsPath, (t, d) => req = BuildRequest(t, d, room, tmpl, unresolved));
            else
                Txn.Run((tr, db) => req = BuildRequest(tr, db, room, tmpl, unresolved));
            if (req == null || req.Items.Count == 0)
            {
                ed.WriteMessage("\nTemplate has no resolvable components.");
                return;
            }

            // 4) ghost-preview loop (routed rooms: solved in file coords, GHOSTED at the xref spot)
            Vector3d ghostShift = hit?.Offset ?? new Vector3d(0, 0, 0);
            int variant = 0;
            SolveResult res = FurnishingSolver.Solve(req, variant);
            var ghost = new TransientGhost();
            ShowGhost(ghost, Shifted(res, ghostShift));

            var pko = new PromptKeywordOptions("\nPreview — [Next arrangement/Accept/Cancel] <Accept>: ")
            { AllowNone = true };
            pko.Keywords.Add("Next");
            pko.Keywords.Add("Accept");
            pko.Keywords.Add("Cancel");
            pko.Keywords.Default = "Accept";

            while (true)
            {
                PromptResult r = ed.GetKeywords(pko);
                string kw = r.Status == PromptStatus.None ? "Accept"
                          : r.Status == PromptStatus.OK ? r.StringResult : "Cancel";

                if (kw == "Next")
                {
                    variant = (variant + 1) % FurnishingSolver.VariantCount;
                    res = FurnishingSolver.Solve(req, variant);
                    ghost.Clear();
                    ShowGhost(ghost, Shifted(res, ghostShift));
                    continue;
                }
                ghost.Clear();
                if (kw != "Accept")
                {
                    ed.WriteMessage("\nFurnishing cancelled — nothing drawn.");
                    return;
                }
                break;
            }

            // 5) commit — into the floor FILE for a routed room (records + tile live with the walls)
            if (hit != null)
            {
                bool ok = ProjectEdit.EditFloor(hit.AbsPath, (t, d) => Commit(t, d, room, tmpl, res));
                if (!ok)
                {
                    ed.WriteMessage($"\nFurnishing commit into {hit.File} failed — nothing drawn.");
                    return;
                }
            }
            else
                Txn.Run((tr, db) => Commit(tr, db, room, tmpl, res));
            var skipped = new List<string>(res.Skipped);
            skipped.AddRange(unresolved.Select(u => u + " (no catalog entry)"));
            ed.WriteMessage($"\nFurnished {RoomTaxonomy.Display(type)}: placed {res.Placed.Count} item(s)" +
                            (tmpl.FloorTileHatch ? " + floor tile" : "") +
                            (hit != null ? $" — written into {hit.File}; the xref reloads automatically." : "."));
            if (skipped.Count > 0)
                ed.WriteMessage("\n  Skipped (didn't fit): " + string.Join(", ", skipped));
        }

        // ---- request building ----

        internal static SolveRequest BuildRequest(Transaction tr, Database db, RoomRecord room,
            FurnishingTemplate tmpl, List<string> unresolved)
        {
            var req = new SolveRequest
            {
                Boundary = room.Boundary.Select(p => new Vec2(p.X, p.Y)).ToList(),
                GridGapX = tmpl.GridGapX,
                GridGapY = tmpl.GridGapY,
            };

            foreach (TemplateItem ti in FurnishingTemplates.EffectiveItems(tmpl))
            {
                IComponentType t = PresetRouting.Resolve(ti.Role);
                if (t == null) { unresolved.Add(ti.Role); continue; }
                req.Items.Add(new SolveItem
                {
                    Role = t.Family, TypeKey = t.Key, Layer = t.FurnitureLayer, IsPreset = t.IsPreset,
                    Rule = ti.Rule, Hint = t.Hint, Priority = ti.Priority, Count = ti.Count,
                    Clearance = ti.Clearance, W = t.Footprint.Width, D = t.Footprint.Depth, FaceInto = ti.FaceInto,
                });
            }

            req.Obstacles = BuildObstacles(tr, db, room);
            return req;
        }

        private static List<Vec2[]> BuildObstacles(Transaction tr, Database db, RoomRecord room)
        {
            var obstacles = new List<Vec2[]>();
            List<ComponentRecord> comps = ComponentStore.LoadAll(tr, db);
            var thisRoom = new HashSet<Guid>(comps.Where(c => c.RoomId == room.Id).Select(c => c.Id));

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent))
                    continue;
                string m = WallXData.Marker(ent);
                if (m == WallXData.StairMarker || m == WallXData.ColMarker)
                {
                    if (TryExtents(ent, out Vec2[] r)) obstacles.Add(r);
                }
                else if (m == WallXData.CompMarker
                         && WallXData.TryReadId(ent, WallXData.CompMarker, out Guid cid) && !thisRoom.Contains(cid))
                {
                    if (TryExtents(ent, out Vec2[] r)) obstacles.Add(r);
                }
            }

            // Door-swing keep-clear zones on the room's boundary openings.
            Vec2 ctr = Geo2.Centroid(room.Boundary.Select(p => new Vec2(p.X, p.Y)).ToList());
            foreach (Guid did in room.Doors)
            {
                OpeningRecord o = OpeningStore.Load(tr, db, did);
                if (o == null) continue;
                WallMaster host = WallBuilder.GetMaster(tr, db, o.HostId);
                if (host == null || !WallBuilder.PointAtDist(host.Centerline, o.PosDist, out Point3d c3, out Vector3d al))
                    continue;
                var c = new Vec2(c3.X, c3.Y);
                Vec2 u = new Vec2(al.X, al.Y).Unit;
                Vec2 perp = u.Perp;
                Vec2 inward = (ctr - c).Dot(perp) >= 0 ? perp : perp * -1;
                double hw = o.Width / 2, depth = o.Width;
                obstacles.Add(new[] { c - u * hw, c + u * hw, c + u * hw + inward * depth, c - u * hw + inward * depth });
            }
            return obstacles;
        }

        private static bool TryExtents(Entity ent, out Vec2[] rect)
        {
            rect = null;
            try
            {
                Extents3d e = ent.GeometricExtents;
                rect = new[]
                {
                    new Vec2(e.MinPoint.X, e.MinPoint.Y), new Vec2(e.MaxPoint.X, e.MinPoint.Y),
                    new Vec2(e.MaxPoint.X, e.MaxPoint.Y), new Vec2(e.MinPoint.X, e.MaxPoint.Y),
                };
                return true;
            }
            catch { return false; }
        }

        // ---- ghost ----

        /// <summary>A display copy of the result with every placement shifted — a routed room is
        /// solved in its FILE's coordinates, but the ghost must appear where the host shows the xref.</summary>
        private static SolveResult Shifted(SolveResult res, Vector3d off)
        {
            if (off.Length < 1e-9)
                return res;
            var sh = new Vec2(off.X, off.Y);
            var s = new SolveResult();
            foreach (PlacedItem pi in res.Placed)
                s.Placed.Add(new PlacedItem
                {
                    Role = pi.Role, TypeKey = pi.TypeKey, Layer = pi.Layer, IsPreset = pi.IsPreset,
                    Center = pi.Center + sh, Rotation = pi.Rotation, W = pi.W, D = pi.D,
                });
            return s;
        }

        private static void ShowGhost(TransientGhost ghost, SolveResult res)
        {
            var ents = new List<Entity>();
            Txn.Run((tr, db) => ents = GhostEntities(tr, db, res));
            foreach (Entity e in ents)
                ghost.Add(e);
        }

        private static List<Entity> GhostEntities(Transaction tr, Database db, SolveResult res)
        {
            var ents = new List<Entity>();
            var cache = new Dictionary<string, ComponentPreview>();
            foreach (PlacedItem pi in res.Placed)
            {
                string key = pi.Role + "|" + pi.TypeKey;
                if (!cache.TryGetValue(key, out ComponentPreview pv))
                {
                    if (TypeCatalog.Get(pi.Role, pi.TypeKey) is IComponentType t)
                        pv = ComponentPreview.For(t, tr, db);
                    cache[key] = pv;
                }
                if (pv != null)
                {
                    foreach ((double x, double y)[] poly in pv.Shapes)
                    {
                        if (poly.Length < 2) continue;
                        var pl = new DbPolyline { ColorIndex = 8 };
                        for (int i = 0; i < poly.Length; i++)
                        {
                            Vec2 w = pi.Center + new Vec2(poly[i].x, poly[i].y).Rotate(pi.Rotation);
                            pl.AddVertexAt(i, new Point2d(w.X, w.Y), 0, 0, 0);
                        }
                        ents.Add(pl);
                    }
                }
                // dim footprint outline
                Vec2[] rc = Geo2.Rect(pi.Center, pi.W / 2, pi.D / 2, pi.Rotation);
                var fr = new DbPolyline { Closed = true, ColorIndex = 252 };
                for (int i = 0; i < 4; i++)
                    fr.AddVertexAt(i, new Point2d(rc[i].X, rc[i].Y), 0, 0, 0);
                ents.Add(fr);
            }
            return ents;
        }

        // ---- commit ----

        internal static void Commit(Transaction tr, Database db, RoomRecord room, FurnishingTemplate tmpl, SolveResult res)
        {
            // Clear this room's previous furnishing (components + floor tile).
            foreach (ComponentRecord c in ComponentStore.LoadAll(tr, db).Where(c => c.RoomId == room.Id).ToList())
            {
                ComponentBuilder.Erase(tr, db, c.Id);
                ComponentStore.Remove(tr, db, c.Id);
            }
            EraseTagged(tr, db, WallXData.FurnishMarker, room.Id);

            if (tmpl.FloorTileHatch)
                HatchBoundary(tr, db, room, "NET", 100.0, res.Placed);

            foreach (PlacedItem pi in res.Placed)
            {
                var rec = new ComponentRecord
                {
                    Id = Guid.NewGuid(),
                    Family = pi.Role,
                    TypeKey = pi.TypeKey,
                    Position = new Point3d(pi.Center.X, pi.Center.Y, 0),
                    Rotation = pi.Rotation,
                    Layer = pi.Layer,
                    RoomId = room.Id,
                };
                ComponentStore.Save(tr, db, rec);
                ComponentBuilder.Draw(tr, db, rec);
            }
        }

        /// <summary>The wet-room floor tile: light (transparent) so it reads as a finish, and ISLANDED
        /// around every placed fixture so the grid never draws over a WC/basin/shower symbol.</summary>
        private static void HatchBoundary(Transaction tr, Database db, RoomRecord room, string pattern,
                                          double scale, IReadOnlyList<PlacedItem> placed = null)
        {
            if (room.Boundary.Count < 3)
                return;
            try
            {
                LayerStandards.EnsureLayer(tr, db, WallBuilder.HatchLayer);
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                var hatch = new Hatch { Layer = WallBuilder.HatchLayer };
                hatch.SetDatabaseDefaults();
                hatch.Layer = WallBuilder.HatchLayer;
                ms.AppendEntity(hatch);
                tr.AddNewlyCreatedDBObject(hatch, true);

                hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);
                hatch.PatternScale = scale <= 0 ? 1.0 : scale;
                hatch.HatchStyle = HatchStyle.Normal;                                // islands punch holes
                hatch.Transparency = new Autodesk.AutoCAD.Colors.Transparency(76);   // ~70% transparent

                var verts = new Point2dCollection();
                var bulges = new DoubleCollection();
                foreach (Point3d p in room.Boundary) { verts.Add(new Point2d(p.X, p.Y)); bulges.Add(0.0); }
                hatch.AppendLoop(HatchLoopTypes.Polyline, verts, bulges);

                // One island per placed fixture footprint — the tile stops at the WC/basin/shower.
                if (placed != null)
                    foreach (PlacedItem pi in placed)
                    {
                        Vec2[] rect = Geo2.Rect(pi.Center, pi.W / 2.0, pi.D / 2.0, pi.Rotation);
                        var iv = new Point2dCollection();
                        var ib = new DoubleCollection();
                        foreach (Vec2 q in rect) { iv.Add(new Point2d(q.X, q.Y)); ib.Add(0.0); }
                        try { hatch.AppendLoop(HatchLoopTypes.Polyline, iv, ib); }
                        catch { /* a footprint straddling the boundary can fail — tile just runs under it */ }
                    }

                // Re-apply the pattern AFTER the loops: SetHatchPattern bakes the pattern's line
                // geometry with the CURRENT PatternScale — applied only before the loops, the hatch
                // evaluates dense (scale-1 lines) while its scale property reads 100.
                hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);
                hatch.EvaluateHatch(true);
                hatch.XData = WallXData.IdXData(WallXData.FurnishMarker, room.Id);

                var dot = (DrawOrderTable)tr.GetObject(ms.DrawOrderTableId, OpenMode.ForWrite);
                dot.MoveToBottom(new ObjectIdCollection { hatch.ObjectId });
            }
            catch { /* tile fill is best-effort */ }
        }

        private static void EraseTagged(Transaction tr, Database db, string marker, Guid id)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            var hits = new List<ObjectId>();
            foreach (ObjectId oid in ms)
                if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent
                    && WallXData.TryReadId(ent, marker, out Guid g) && g == id)
                    hits.Add(oid);
            foreach (ObjectId oid in hits)
                ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();
        }

        private static string PromptTemplatedType(Editor ed)
        {
            var pko = new PromptKeywordOptions("\nNo type set — furnish as: ");
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rt in FurnishingTemplates.RoomTypes.OrderBy(x => x))
            {
                string kw = Keyword(rt);
                if (map.ContainsKey(kw)) kw += map.Count.ToString();
                map[kw] = rt;
                pko.Keywords.Add(kw);
            }
            if (pko.Keywords.Count == 0)
                return null;
            pko.Keywords.Default = map.Keys.First();
            PromptResult r = ed.GetKeywords(pko);
            return r.Status == PromptStatus.OK && map.TryGetValue(r.StringResult, out string k) ? k : null;
        }

        private static string Keyword(string s)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char c in s)
                if (char.IsLetterOrDigit(c)) sb.Append(c);
            return sb.Length == 0 ? "T" : sb.ToString();
        }
    }

    /// <summary>A set of faded transient entities shown as the furnish ghost; removed on accept/cancel.</summary>
    internal sealed class TransientGhost
    {
        private readonly List<Entity> ents = new List<Entity>();
        private readonly IntegerCollection vps = new IntegerCollection();

        public void Add(Entity e)
        {
            ents.Add(e);
            TransientManager.CurrentTransientManager.AddTransient(e, TransientDrawingMode.Main, 128, vps);
        }

        public void Clear()
        {
            foreach (Entity e in ents)
            {
                try { TransientManager.CurrentTransientManager.EraseTransient(e, vps); } catch { }
                try { e.Dispose(); } catch { }
            }
            ents.Clear();
        }
    }
}
