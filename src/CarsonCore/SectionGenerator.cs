using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Object-based building section. ONE cut line is propagated to every <see cref="Level"/> (re-based
    /// by the level's plan origin) and the building is COMPOSED from the model: every wall, column, beam,
    /// slab, opening and stair is read from its own object, classified against the cutting plane, and
    /// rendered. Nothing structural is fabricated and the source drawing is never mutated (all emitted
    /// geometry is NEW and tagged SECTION+id).
    ///
    /// Composition rules (the renderer's only job — what's cut, what's beyond, where to project it):
    ///   • Foundation/plinth, walls, columns, beams, slabs, parapet  → CUT concrete/masonry poché of the
    ///     REAL sliced extent, hatched by MATERIAL (walls/parapet = masonry, the rest = AR-CONC concrete).
    ///   • A beam sitting over a wall SUBTRACTS its volume from the wall (the wall stops at the beam
    ///     underside) — no wall lines behind a beam.
    ///   • Doors/windows: CUT → section void; VISIBLE-BEYOND → elevation; else nothing.
    ///   • Stair: inserted ONCE from the CCSTAIRSEC engine at the stair centerline ∩ section line, at a
    ///     single consistent normal lineweight (no bold outline, no duplicate, no extra offset).
    ///
    /// Draw order: foundation → walls → columns → beams → slabs → stair → openings, with all hatches sent
    /// behind the linework. Section coords are (X = distance along the cut, Y = real elevation).
    /// </summary>
    public sealed class SectionGenerator
    {
        private readonly Transaction tr;
        private readonly Database db;
        private readonly BlockTableRecord ms;
        private readonly Guid id;
        private readonly Point3d place;
        private readonly Vec2 viewVec;   // which way the plane looks (picks visible vs hidden side)

        /// <summary>Cut material — drives which hatch a cut element gets.</summary>
        private enum Material { Masonry, Concrete }

        // Cut element OUTLINES are drawn INLINE (in draw order) on their own layer; their hatches are
        // deferred and applied at the very end so every fill sits BEHIND the linework.
        private readonly List<(Polyline outline, Material mat)> cuts = new List<(Polyline, Material)>();

        // The model, collected ONCE. Structural objects carry an explicit level; the rest carry the plan
        // origin they belong to, so the per-level slice only touches objects that belong to that level.
        private List<(WallMaster M, Vec2 Origin)> walls;
        private List<(Vec2 C, double A, double B, Vec2 Origin)> cols;
        // Structural objects (beam/slab/plinth/parapet) are assigned to a level SPATIALLY, by the plan
        // origin their geometry sits over — the SAME rule as walls — NOT by the level index baked into
        // their XData. A copied+re-levelled plan keeps the source level index, so index-matching would
        // strand its beams/slabs on the old floor; nearest-origin follows the geometry to the new one
        // (and lets a shared plan's members serve every level that reuses it).
        private List<(string Marker, Vec2 Origin, List<Point3d> Path, double W, double D)> structs;
        private Dictionary<Guid, List<OpeningRecord>> opsByHost;
        private List<(OpeningRecord O, Vec2 Center, Vec2 Origin, Vec2 Tan)> ops;
        private List<(StairRecord S, Vec2 Origin)> stairs;
        private List<RoomRecord> rooms;   // for mumty detection (a room above a stair)
        private List<Vec2> origins;   // distinct level plan origins
        // Multi-file collection state (Stage 13): stair dedup spans sources; legacy stairs warned once.
        private readonly HashSet<string> seenStair = new HashSet<string>();
        private readonly HashSet<string> seenRoom = new HashSet<string>();
        private int stairNoData;
        // Plan grid candidates (AXIS-layer lines + bubble texts, no Glenley XData), collected across all
        // files so a shared "grid" component xref'd into the floors still annotates the section.
        private readonly List<(Vec2 pos, string s)> gridTexts = new List<(Vec2, string)>();
        private readonly List<(Vec2 a, Vec2 b)> gridLines = new List<(Vec2, Vec2)>();
        // Cut-wall along-spans per level, so a stair's floor slab can embed into the wall that supports it.
        private readonly Dictionary<int, List<(double lo, double hi)>> wallSpans = new Dictionary<int, List<(double, double)>>();

        // Annotation gating + roof cap: a level mark is shown only when its element actually exists, and the
        // terrace slab + parapet wall sit on the building envelope (the cut exterior walls of the top level).
        private bool anyParapetObject;                                       // model carries a CCPARAPET object
        private bool hasParapet;                                             // a parapet was drawn (object or synthesised)
        private readonly HashSet<int> slabObjectLevels = new HashSet<int>(); // levels whose floor band a CCSLAB object drew
        private readonly HashSet<int> beamLevels = new HashSet<int>();       // levels that carry a beam object
        private readonly HashSet<int> openingCutLevels = new HashSet<int>(); // levels with an opening the cut crosses
        private readonly Dictionary<int, List<(double a0, double a1)>> extWallSpans = new Dictionary<int, List<(double, double)>>();
        // Open stairwell along-spans: EVERY slab above the stair base (object slabs + the terrace slab) is
        // trimmed by these so the floor is never drawn across the stair void (unless a mumty closes it).
        private List<(double a0, double a1)> stairVoids = new List<(double, double)>();
        private double voidBaseFFL = double.MaxValue;   // lowest open-stairwell base FFL; slabs at/below it stay solid
        // Stair exits: section-X of each stair's top end + its home FFL. The TOPMOST stair arriving at
        // an open terrace void decides which side the STAIR TOWER's (mumty's) exit door goes.
        private readonly List<(double X, double FFL)> towerExits = new List<(double, double)>();

        private const double ConcScale = 0.5;       // AR-CONC poché scale (concrete members)
        private const string MasonryPattern = "ANSI31";
        private const double MasonryScale = 12.0;   // masonry hatch scale (walls/parapet)
        private const double HiddenLt = 30.0;       // HIDDEN linetype dash scale for beyond/hidden lines
        private const string StairLayer = "A-SECT"; // stair drawn at normal weight here, never a bold layer
        private const double StairBeamDepth = 350.0; // bearing beam under a stair landing/floor at a wall
        private const double StairHeadroom = 2100.0;  // roof slab is cut only where the stair rises within this of its ceiling

        private SectionGenerator(Transaction tr, Database db, Guid id, Point3d place, ViewDir dir)
        {
            this.tr = tr;
            this.db = db;
            this.id = id;
            this.place = place;
            viewVec =
                dir == ViewDir.North ? new Vec2(0, 1) :
                dir == ViewDir.South ? new Vec2(0, -1) :
                dir == ViewDir.East ? new Vec2(1, 0) : new Vec2(-1, 0);
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
        }

        public static void Build(Transaction tr, Database db, SectionView view)
        {
            var g = new SectionGenerator(tr, db, view.Id, view.Placement, view.Dir);
            g.EraseOld();

            List<Level> levels = BuildingModel.Load(tr, db);
            if (levels.Count == 0)
                return;
            // Stage 13: a level's plan may live in its OWN file (xref'd in). Re-base every file-bound
            // level to where its xref sits in this drawing, so origins, the cut line and all footprint
            // math see one coordinate space whether the building is one file or many.
            levels = ProjectModel.EffectiveLevels(tr, db, levels);
            Level refLvl = levels.FirstOrDefault(l => l.Index == view.RefLevel) ?? levels[0];

            Vec2 fA = V(view.CutA) - V(refLvl.PlanOrigin);
            Vec2 fB = V(view.CutB) - V(refLvl.PlanOrigin);
            Vec2 u = (fB - fA).Unit;
            double len = (fB - fA).Length;
            if (len < 1.0)
                return;

            g.Collect(levels);

            if (view.Elevation)
            {
                // ELEVATION (12F): the outward face across all levels — no cut, no poché. Storey face
                // outlines + floor lines, openings on the FRONT-most wall at each position (each with its
                // chajja), terrace + parapet cap, then the same 12D annotation (grids / level ladder /
                // dims; room labels are section-only).
                g.DrawSite(levels, len);
                foreach (Level L in levels)
                    g.ElevateLevel(L, new Plane { A = fA + V(L.PlanOrigin), U = u, N = u.Perp, Len = len });
                g.DrawElevationCap(levels, fA, u, len);
                g.Annotate(levels, view, u, len);
                return;
            }

            g.ComputeStairVoids(fA, u, len, levels);   // open stairwells → every slab above is trimmed by these

            // Draw order: foundation (site) → walls/columns/beams/slabs per level → stair → openings.
            g.DrawSite(levels, len);
            foreach (Level L in levels)
            {
                var pl = new Plane { A = fA + V(L.PlanOrigin), U = u, N = u.Perp, Len = len };
                g.SliceLevel(L, pl);
            }
            g.DrawFloorSlabs(levels, fA, u, len);   // intermediate floor slabs (sunk under wet rooms)
            g.DrawRoofAndParapet(levels);       // terrace slab (open over the stair) + perimeter parapet
            g.DrawStairTowers(levels);          // mumty + exit door over each terrace stair exit
            g.DrawStairs(levels, fA, u, len);   // exactly once each, via the CCSTAIRSEC engine
            g.HatchCuts();                      // all hatches LAST, sent behind the linework
            g.RaiseCutsAboveStair();            // cut walls/slabs/beams occlude beyond + stair geometry
            g.Annotate(levels, view, u, len);   // grids / level ladder / dim chains / room labels (on top)
        }

        // ---- collection (once, across every project file) + level assignment ----

        private void Collect(List<Level> levels)
        {
            origins = new List<Vec2>();
            foreach (Level L in levels)
            {
                Vec2 o = V(L.PlanOrigin);
                if (!origins.Any(x => (x - o).Length < 1.0)) origins.Add(o);
            }
            if (origins.Count == 0) origins.Add(new Vec2(0, 0));

            walls = new List<(WallMaster, Vec2)>();
            cols = new List<(Vec2, double, double, Vec2)>();
            structs = new List<(string, Vec2, List<Point3d>, double, double)>();
            opsByHost = new Dictionary<Guid, List<OpeningRecord>>();
            ops = new List<(OpeningRecord, Vec2, Vec2, Vec2)>();
            stairs = new List<(StairRecord, Vec2)>();
            rooms = new List<RoomRecord>();

            // Stage 13: the model may span FILES — this drawing plus one DWG per floor plus the shared
            // components xref'd into those floors. Every source is read with the shift that maps its
            // geometry to where THIS drawing displays it (its xref insertion), so origins, Belongs and
            // the cut math work identically whether the building lives in one file or many.
            ProjectModel.ForEachSource(tr, db, (t, d, shift) => CollectFrom(t, d, shift));

            if (stairNoData > 0)
                Log($"[sec] {stairNoData} stair block(s) carry neither XData params nor a NOD record "
                  + "(pasted via clipboard before the fix) — redraw them once with CCSTAIR.");

            // Which level marks are real: a level carries a beam if a beam object sits on it; a parapet
            // mark is shown only if a parapet exists (object or, failing that, synthesised on the envelope).
            anyParapetObject = structs.Any(s => s.Marker == WallXData.ParapetMarker);
            foreach ((string Marker, Vec2 Origin, List<Point3d> Path, double W, double D) s in structs)
                if (s.Marker == WallXData.BeamMarker)
                    foreach (Level L in levels)
                        if (Belongs(s.Origin, L)) beamLevels.Add(L.Index);
        }

        /// <summary>Read one source database's model objects into the shared collection, every point
        /// shifted by <paramref name="shift"/> — zero for this drawing; a floor file's xref insertion
        /// (plus the component's insertion within the floor, for nested components) otherwise. The side
        /// database is disposed after this returns, so only plain data leaves here.</summary>
        private void CollectFrom(Transaction t, Database d, Vector3d shift)
        {
            var sh = new Vec2(shift.X, shift.Y);

            foreach (WallMaster m in WallBuilder.EnumerateMasters(t, d))
            {
                m.Centerline = Shifted(m.Centerline, shift);
                walls.Add((m, NearestOrigin(Centroid(m.Centerline))));
            }

            foreach (Entity ent in Entities(t, d))
                if (WallXData.Marker(ent) == WallXData.ColMarker
                    && WallXData.ReadCol(ent, out _, out _, out double a, out double b, out _))
                {
                    Vec2 c = ExtentsCenter(ent);
                    if (c.X != double.MinValue) { c = c + sh; cols.Add((c, a, b, NearestOrigin(c))); }
                }

            foreach (Entity ent in Entities(t, d))
                if (WallXData.ReadStruct(ent, out string mk, out _, out int _, out double w, out double dp))
                {
                    List<Point3d> pts = WallXData.ReadCenterline(ent);
                    if (pts.Count >= 2)
                    {
                        pts = Shifted(pts, shift);
                        structs.Add((mk, NearestOrigin(Centroid(pts)), pts, w, dp));
                    }
                }

            foreach (OpeningRecord o in OpeningStore.LoadAll(t, d))
            {
                if (!opsByHost.TryGetValue(o.HostId, out List<OpeningRecord> list))
                    opsByHost[o.HostId] = list = new List<OpeningRecord>();
                list.Add(o);

                // The host wall's TANGENT at the opening decides how the opening reads in a view: a host
                // running ALONG the cut shows the opening face-on; one running INTO the view is edge-on
                // (only a jamb) and must not be drawn as a face elevation.
                WallMaster host = WallBuilder.GetMaster(t, d, o.HostId);
                if (host != null && WallBuilder.PointAtDist(host.Centerline, o.PosDist, out Point3d c3, out Vector3d tan3))
                {
                    Vec2 c = V(c3) + sh;
                    ops.Add((o, c, NearestOrigin(c), new Vec2(tan3.X, tan3.Y).Unit));
                }
            }

            // Stairs are collected from their PLAN block references, NOT the CARSON_STAIRS records alone:
            // AutoCAD's COPY duplicates the block (carrying the stair GUID) but NOT the NOD record, so a
            // copied plan owns a stair block with no record of its own — reading records alone would miss
            // it. Each stair block is inserted at origin with world-coord geometry, so its insertion
            // Position IS the copy offset; we load the shared record and shift its path by that offset to
            // place THIS instance on THIS plan. (Editing a copied stair still edits the shared record —
            // full per-copy stair identity is a separate follow-up — but the section renders every copy.)
            foreach (Entity ent in Entities(t, d))
            {
                if (!(ent is BlockReference sbr) || !WallXData.TryReadId(ent, WallXData.StairMarker, out Guid sgid))
                    continue;
                StairRecord inst;
                if (WallXData.TryReadStair(sbr, out StairRecord fromXData))
                {
                    // Self-describing block: its 1011 path is ALREADY at this block's world location
                    // (AutoCAD transforms 1011 XData with the entity through COPY/MOVE/PASTECLIP), so it
                    // needs no offset and no NOD record. This is what survives a clipboard paste.
                    inst = ShiftStair(fromXData, shift);
                }
                else
                {
                    // Legacy block (marker+id only): rebuild from the NOD record, shifted by the block's
                    // insertion offset (a plain in-drawing COPY shares the record and offsets the block).
                    StairRecord rec = StairStore.Load(t, d, sgid);
                    if (rec == null || rec.Path == null || rec.Path.Count < 2) { stairNoData++; continue; }
                    inst = ShiftStair(rec, sbr.Position.GetAsVector() + shift);
                }
                // Guard against two blocks landing at the same spot (double-render): key by id + centroid.
                // A component stair xref'd into several floors lands at DIFFERENT spots — all kept.
                Vec2 cc = Centroid(inst.Path);
                if (!seenStair.Add($"{sgid:N}|{cc.X:0}|{cc.Y:0}")) continue;
                stairs.Add((inst, NearestOrigin(cc)));
            }

            foreach (RoomRecord room in RoomStore.LoadAll(t, d))   // mumty detection + room labels
            {
                if (shift.Length > 1e-9)
                {
                    room.Boundary = Shifted(room.Boundary, shift);
                    room.Seed += shift;
                }
                // The same record can exist in the host AND its floor file (a host-side undo after
                // a push resurrects the host copy) — one label/wet-span per room, not two.
                Vec2 rc = room.Boundary != null && room.Boundary.Count > 0 ? Centroid(room.Boundary) : V(room.Seed);
                if (!seenRoom.Add($"{room.Id:N}|{rc.X:0}|{rc.Y:0}")) continue;
                rooms.Add(room);
            }

            foreach (Entity ent in Entities(t, d))   // plan grid (12D annotation), see ScanGrid
            {
                if (ent.Layer != GridBuilder.AxisLayer || WallXData.Marker(ent) != null) continue;
                if (ent is DBText tx)
                    gridTexts.Add((new Vec2(tx.Position.X + sh.X, tx.Position.Y + sh.Y), tx.TextString));
                else if (ent is Line ln)
                    gridLines.Add((new Vec2(ln.StartPoint.X + sh.X, ln.StartPoint.Y + sh.Y),
                                   new Vec2(ln.EndPoint.X + sh.X, ln.EndPoint.Y + sh.Y)));
            }
        }

        private Vec2 NearestOrigin(Vec2 rep)
        {
            Vec2 best = origins[0]; double bd = double.MaxValue;
            foreach (Vec2 o in origins) { double d = (rep - o).Length; if (d < bd) { bd = d; best = o; } }
            return best;
        }

        private static bool Belongs(Vec2 objOrigin, Level L) => (objOrigin - V(L.PlanOrigin)).Length < 1.0;

        // ---- the section plane ----

        private struct Plane
        {
            public Vec2 A, U, N;
            public double Len;
            public double Along(Vec2 p) => (p - A).Dot(U);
            public double Depth(Vec2 p) => (p - A).Dot(N);
        }

        private enum Rel { Cut, VisibleBeyond, Hidden, NotVisible }

        private bool Front(Plane pl, Vec2 p)
        {
            double od = pl.Depth(p), vd = viewVec.Dot(pl.N);
            if (Math.Abs(od) < 1e-6) return true;
            return Math.Sign(od) == Math.Sign(vd);
        }

        // ---- per-level slice (draw order: foundation, walls, columns, beams, slabs, parapet, openings) ----

        private void SliceLevel(Level L, Plane pl)
        {
            double ffl = L.FFL, top = L.FFL + L.Height, soffit = L.SlabSoffit;
            var cutOpenings = new HashSet<Guid>();

            // FOUNDATION / plinth (concrete).
            foreach ((string marker, Vec2 origin, List<Point3d> path, double w, double d) in structs)
                if (Belongs(origin, L) && marker == WallXData.PlinthMarker)
                    foreach ((double a0, double a1) in CutSpans(ToVec(path), pl))
                        Cut(Rect(a0, a1, ffl - Math.Max(w, 300), ffl), Material.Concrete, "S-FNDN");

            // WALLS (masonry) — only the sliced portion, SUBTRACTING any beam that sits over the wall
            // (the wall stops at the beam underside) and SPLIT around any opening the plane crosses.
            foreach ((WallMaster m, Vec2 origin) in walls)
            {
                if (!Belongs(origin, L)) continue;
                string layer = string.Equals(m.Role, "INT-WALLS", StringComparison.OrdinalIgnoreCase) ? "INT-WALLS" : "EXT-WALLS";
                opsByHost.TryGetValue(m.Id, out List<OpeningRecord> wallOps);
                foreach ((double a0, double a1) in LinearCutSpans(m.Centerline, m.Width, pl))
                {
                    RecordWallSpan(L.Index, a0, a1);   // so a stair floor slab can embed into this wall
                    if (layer == "EXT-WALLS") RecordExtWallSpan(L.Index, a0, a1);   // building envelope (roof/parapet)
                    Vec2 mid = pl.A + pl.U * ((a0 + a1) * 0.5);
                    OpeningRecord co = CutOpeningAt(wallOps, m.Centerline, mid);
                    double coAlong = double.NaN;
                    if (co != null)
                    {
                        cutOpenings.Add(co.Id);
                        openingCutLevels.Add(L.Index);   // a real opening here → the LINTEL mark is meaningful
                        if (WallBuilder.PointAtDist(m.Centerline, co.PosDist, out Point3d cc, out _)) coAlong = pl.Along(V(cc));
                    }
                    // Beam-subtraction: split the span where beams sit over it and lower the top to the
                    // beam underside there, so no wall is drawn behind a beam.
                    foreach ((double x0, double x1, double topZ) in WallTopProfile(a0, a1, soffit, top, L, pl))
                    {
                        bool hasOp = co != null && !double.IsNaN(coAlong) && coAlong >= x0 - 1 && coAlong <= x1 + 1;
                        EmitWallPiece(x0, x1, ffl, topZ, hasOp ? co : null, layer);
                    }
                }
            }

            // COLUMNS (concrete) — sliced footprint, FFL up to the TRUE underside of the beam/slab above.
            foreach ((Vec2 c, double a, double b, Vec2 origin) in cols)
            {
                if (!Belongs(origin, L)) continue;
                double z1 = ColumnTopZ(c, L, top);
                foreach ((double a0, double a1) in CutSpans(ColumnFootprint(c, a, b), pl))
                    Cut(Rect(a0, a1, ffl, z1), Material.Concrete, "COLS");
            }

            // BEAMS (concrete) — only the real sliced portion of the beam path.
            foreach ((string marker, Vec2 origin, List<Point3d> path, double w, double d) in structs)
                if (Belongs(origin, L) && marker == WallXData.BeamMarker)
                    foreach ((double a0, double a1) in LinearCutSpans(path, w, pl))
                        Cut(Rect(a0, a1, top - d, top), Material.Concrete, "S-BEAM");

            // SLABS (concrete) — every slab object the cut crosses, at its true edges (cantilevers kept), but
            // TRIMMED by any open stairwell/void so the floor is never drawn across the opening.
            foreach ((string marker, Vec2 origin, List<Point3d> path, double w, double d) in structs)
                if (Belongs(origin, L) && marker == WallXData.SlabMarker)
                    foreach ((double a0, double a1) in CutSpans(ToVec(path), pl))
                    {
                        slabObjectLevels.Add(L.Index);   // a modeled slab owns this level's floor band
                        foreach ((double s0, double s1) in TrimSlabByVoids(a0, a1, ffl, L.Index))
                            if (s1 - s0 > 1) Cut(Rect(s0, s1, ffl - w, ffl), Material.Concrete, "S-SLAB");
                    }

            // PARAPET (masonry) — from a CCPARAPET object on this level.
            foreach ((string marker, Vec2 origin, List<Point3d> path, double w, double d) in structs)
                if (Belongs(origin, L) && marker == WallXData.ParapetMarker)
                    foreach ((double a0, double a1) in LinearCutSpans(path, w, pl))
                    { Cut(Rect(a0, a1, top, top + d), Material.Masonry, "S-PARAPET"); hasParapet = true; }

            // OPENINGS not cut → an elevation only when VISIBLE-BEYOND; hidden / off-view → nothing.
            foreach ((OpeningRecord o, Vec2 center, Vec2 origin, Vec2 tan) in ops)
            {
                if (!Belongs(origin, L) || cutOpenings.Contains(o.Id)) continue;
                // Only an opening whose host wall runs ALONG the view reads face-on; one in a wall running
                // INTO the view is edge-on (you'd see only its jamb) — drawing it face-on painted phantom
                // door/window frames into the section.
                if (Math.Abs(tan.Dot(pl.U)) < 0.7) continue;
                if (ClassifyPoint(pl, center, o.Width) != Rel.VisibleBeyond) continue;
                (double sill, double head) = Aperture(o.Family);
                DrawBeyondOpening(pl.Along(center), o.Width, ffl + sill, ffl + head, o.Family, pl.Len);
            }
        }

        /// <summary>Split [a0,a1] where beams sit over the wall and lower the top to the beam underside
        /// there (a Boolean subtraction of the beam volume from the wall). Without beams it's one piece at
        /// the slab soffit.</summary>
        private List<(double x0, double x1, double top)> WallTopProfile(double a0, double a1, double soffit, double levelTop, Level L, Plane pl)
        {
            var beams = new List<(double lo, double hi, double bottom)>();
            foreach ((string marker, Vec2 origin, List<Point3d> path, double w, double d) in structs)
            {
                if (!Belongs(origin, L) || marker != WallXData.BeamMarker) continue;
                foreach ((double b0, double b1) in LinearCutSpans(path, w, pl))
                {
                    double lo = Math.Max(a0, b0), hi = Math.Min(a1, b1);
                    if (hi - lo > 1) beams.Add((lo, hi, levelTop - d));
                }
            }
            if (beams.Count == 0)
                return new List<(double, double, double)> { (a0, a1, soffit) };

            var xs = new List<double> { a0, a1 };
            foreach ((double lo, double hi, double _) in beams) { xs.Add(lo); xs.Add(hi); }
            xs.Sort();
            var outp = new List<(double, double, double)>();
            for (int i = 0; i + 1 < xs.Count; i++)
            {
                double x0 = xs[i], x1 = xs[i + 1];
                if (x1 - x0 < 1) continue;
                double m = (x0 + x1) * 0.5, topZ = soffit;
                foreach ((double lo, double hi, double bottom) in beams)
                    if (m >= lo && m <= hi) topZ = Math.Min(topZ, bottom);
                outp.Add((x0, x1, topZ));
            }
            return outp;
        }

        /// <summary>One wall piece [a0,a1] up to <paramref name="topZ"/>: solid masonry, or split into
        /// below-sill + lintel with a framed void when an opening sits here.</summary>
        private void EmitWallPiece(double a0, double a1, double ffl, double topZ, OpeningRecord op, string layer)
        {
            if (topZ - ffl < 1) return;
            if (op == null) { Cut(Rect(a0, a1, ffl, topZ), Material.Masonry, layer); return; }
            (double sill, double head) = Aperture(op.Family);
            double s = ffl + sill, h = ffl + head;
            if (s - ffl > 1) Cut(Rect(a0, a1, ffl, s), Material.Masonry, layer);          // wall below a window sill
            if (topZ - h > 1) Cut(Rect(a0, a1, h, topZ), Material.Masonry, layer);         // lintel up to the (clipped) top
            Point3d[] frame = { SP(a0, s), SP(a1, s), SP(a1, h), SP(a0, h) };
            Outline(frame, op.Layer);
            if (string.Equals(op.Family, "window", StringComparison.OrdinalIgnoreCase))
                Line(SP((a0 + a1) / 2, s), SP((a0 + a1) / 2, h), op.Layer);
        }

        private double ColumnTopZ(Vec2 c, Level L, double top)
        {
            double z1 = top; bool beamOver = false;
            foreach ((string marker, Vec2 origin, List<Point3d> path, double w, double d) in structs)
            {
                if (!Belongs(origin, L) || marker != WallXData.BeamMarker) continue;
                for (int i = 0; i < path.Count - 1; i++)
                    if (Geo2.PointInPoly(SegRect(V(path[i]), V(path[i + 1]), w), c))
                    { z1 = Math.Min(z1, top - d); beamOver = true; }
            }
            return beamOver ? z1 : top;
        }

        private Rel ClassifyPoint(Plane pl, Vec2 p, double width)
        {
            if (!Front(pl, p)) return Rel.Hidden;
            double a = pl.Along(p);
            if (a < -width || a > pl.Len + width) return Rel.NotVisible;
            return Rel.VisibleBeyond;
        }

        // ---- stairs: the CCSTAIRSEC engine, inserted ONCE at its true position, normal weight ----

        /// <summary>Locate where the section plane meets a stair and which flight it runs through.
        /// FIRST tries a point crossing of the centerline (a cut that crosses the stair perpendicular);
        /// if that finds nothing — the usual case, where the section is cut ALONG the flights so they read
        /// as rising, making the cut collinear with the centerline and a point-crossing impossible — it
        /// FALLS BACK to the flight FOOTPRINT (each centerline segment's width rectangle, like a wall) and
        /// takes the flight whose footprint the plane overlaps most. Returns false only if the plane misses
        /// the stair entirely. <paramref name="along0"/> is the section-X at which to place the folded stair.</summary>
        private bool StairCut(List<Point3d> cl, Plane pl, double width, out int segHit, out double along0)
        {
            segHit = -1; along0 = 0;
            Vec2 cutA = pl.A, cutB = pl.A + pl.U * pl.Len;
            for (int i = 0; i < cl.Count - 1 && segHit < 0; i++)
                if (Geo2.SegIntersectPoint(cutA, cutB, V(cl[i]), V(cl[i + 1]), out Vec2 ip)
                    && pl.Along(ip) >= -1 && pl.Along(ip) <= pl.Len + 1)
                { segHit = i; along0 = pl.Along(ip); }
            if (segHit >= 0) return true;

            // Fallback: the cut runs ALONG a flight (collinear) — detect via the flight footprint.
            double bestSpan = 1.0;
            for (int i = 0; i < cl.Count - 1; i++)
                foreach ((double a0, double a1) in CutSpans(SegRect(V(cl[i]), V(cl[i + 1]), width), pl))
                    if (a1 - a0 > bestSpan) { bestSpan = a1 - a0; segHit = i; along0 = a0; }
            return segHit >= 0;
        }

        /// <summary>Render each stair EXACTLY ONCE via the CCSTAIRSEC engine, inserted at the stair
        /// centerline ∩ section line (no min-projected shift, no extra offset). One consistent normal
        /// lineweight — no bold outline (issues #1, #4). CUT → cut flight hatched + beyond flight normal/
        /// HIDDEN; VISIBLE-BEYOND → dashed elevation; otherwise nothing.</summary>
        private void DrawStairs(List<Level> levels, Vec2 fA, Vec2 u, double len)
        {
            foreach ((StairRecord s, Vec2 origin) in stairs)
            {
                Level home = levels.Where(l => Belongs(origin, l)).OrderBy(l => l.FFL).FirstOrDefault()
                             ?? levels.OrderBy(l => l.FFL).First();
                var pl = new Plane { A = fA + V(home.PlanOrigin), U = u, N = u.Perp, Len = len };

                // CUT when the section line meets the stair (centerline crossing, or — for a cut running
                // along the flights — the flight footprint the plane overlaps); otherwise a beyond
                // elevation when the stair is in front of the plane and inside the view.
                List<Point3d> cl = StairPath.Centerline(s.Path, s.Width, s.Side);
                StairCut(cl, pl, s.Width, out int segHit, out double _);
                double amin = cl.Min(p => pl.Along(V(p))), amax = cl.Max(p => pl.Along(V(p)));

                if (segHit >= 0)
                    DrawStair(s, pl, home.FFL, home.Index, beyond: false);
                else if (Front(pl, Centroid(s.Path)) && amax >= 0 && amin <= pl.Len)
                    DrawStair(s, pl, home.FFL, home.Index, beyond: true);
            }
        }

        /// <summary>Direction-aware PROJECTED stair section: counts per plan segment, risers stacked
        /// continuously, each flight rendered by its direction relative to the cut (side profile when
        /// parallel, front-view band when perpendicular), positions projected straight from the plan —
        /// so the section always sits exactly where the plan says, whatever directions the stair takes.</summary>
        private void DrawStair(StairRecord s, Plane pl, double ffl, int homeLevel, bool beyond)
        {
            List<Point3d> cl = StairPath.Centerline(s.Path, s.Width, s.Side);
            StairPath.FoldedResult sec = StairPath.Projected(cl, s.Riser, s.Going, s.Width, s.Risers,
                p => pl.Along(V(p)), p => Front(pl, V(p)), p => pl.Depth(V(p)),
                rail: s.Rail != (int)RailMode.None);
            DrawFolded(sec, 0.0, ffl, Math.Max(s.Going * 0.12, 12.0), beyond, homeLevel, s.Width);
        }

        /// <summary>Insert a stair <see cref="StairPath.FoldedResult"/> at (along0, ffl) — ONE consistent
        /// NORMAL lineweight (no bold layer). The cut concrete (waist + landing + floor) is UNIONED into a
        /// single member with one continuous AR-CONC hatch and a clean closed outline (no internal seams),
        /// with its floor slabs EMBEDDED into the wall that supports them. The beyond flight is a normal
        /// outline (HIDDEN linetype when hidden); finish + nosing detail at normal weight.</summary>
        private void DrawFolded(StairPath.FoldedResult sec, double along0, double ffl, double ltScale, bool beyond, int homeLevel, double stairWidth)
        {
            List<(double lo, double hi)> wallsA = wallSpans.TryGetValue(homeLevel, out var ws) ? ws : null;
            double reach = Math.Max(stairWidth * 2.0, 1200.0);   // how far a slab may reach a wall to bear on it

            // Walls in the SAME (world) coords as the emitted stair geometry, so bearing/clipping is correct
            // regardless of where the section is placed (place.X can be non-zero).
            var walls = new List<(double lo, double hi)>();
            if (wallsA != null)
                foreach ((double lo, double hi) w in wallsA)
                    walls.Add((place.X + Math.Min(w.lo, w.hi), place.X + Math.Max(w.lo, w.hi)));

            // Transform every slab boundary to world points up front.
            var items = new List<(StairPath.StairBoundary B, Point3d[] Pts)>();
            foreach (StairPath.StairBoundary b in sec.Boundaries)
            {
                if (b.Pts.Count < 3) continue;
                var pts = new Point3d[b.Pts.Count];
                for (int i = 0; i < b.Pts.Count; i++) pts[i] = SP(along0 + b.Pts[i].X, ffl + b.Pts[i].Y);
                items.Add((b, pts));
            }

            // The mid flight (its landings + the stacked connector + their nosing lines) must STOP at the wall
            // it runs into — nothing may cross the wall. Find the wall the turn reaches and clamp every turn
            // element to that wall's NEAR (stair-side) face; the cut landing then drops a bearing beam at the
            // wall (below). Flights are left untouched — the upper flight runs in the open void.
            double turnMin = double.MaxValue, turnMax = double.MinValue;
            foreach ((StairPath.StairBoundary B, Point3d[] Pts) it in items)
                if (it.B.Kind == "Landing" || it.B.Kind == "Connector")
                    foreach (Point3d p in it.Pts) { if (p.X < turnMin) turnMin = p.X; if (p.X > turnMax) turnMax = p.X; }

            bool hasWall = false; double nearLimit = turnMax;
            if (turnMax > double.MinValue)
            {
                double bestLo = double.MinValue;
                foreach ((double lo, double hi) w in walls)
                    // the rightmost wall the turn reaches: its near face sits inside the turn span, within reach
                    if (w.lo > turnMin && w.lo <= turnMax + 1 && turnMax - w.lo <= reach && w.lo > bestLo)
                    { bestLo = w.lo; nearLimit = w.lo; hasWall = true; }
            }
            // Clamp the turn (landings, connector, nosings) to the wall's near face → it never crosses the wall.
            Func<double, double> clip = x => !hasWall ? x : Math.Min(x, nearLimit);

            var cutLoops = new List<Point3d[]>();
            foreach ((StairPath.StairBoundary b, Point3d[] pts) in items)
            {
                if (b.Kind == "Landing" || b.Kind == "Connector")
                    for (int i = 0; i < pts.Length; i++) pts[i] = new Point3d(clip(pts[i].X), pts[i].Y, 0.0);

                if (beyond) { StairOutline(pts, false, ltScale); continue; }    // whole stair beyond → hidden
                if (b.Hatch)
                {
                    if (b.Kind == "Floor") EmbedFloorIntoWalls(pts, walls, reach);   // floor stretches to its wall
                    cutLoops.Add(pts);                                                // merged below into one member
                    BearingBeam(pts, walls, cutLoops);     // 350-deep beam where the slab bears on a wall
                    continue;
                }
                StairOutline(pts, b.Solid, ltScale);                            // beyond flight: normal, HIDDEN if hidden
            }

            if (!beyond)
                DrawStairConcrete(cutLoops);   // ONE continuous member: union → outline + continuous hatch

            if (beyond)
            {
                foreach (StairSeg sg in sec.DetailSegs)
                    DrawClippedSeg(along0, ffl, sg, dashed: true, ltScale, clip);
                return;
            }
            foreach (StairSeg sg in sec.FinishSegs) StairSegLine(along0, ffl, sg, dashed: false, ltScale);
            foreach (StairSeg sg in sec.DetailSegs) DrawClippedSeg(along0, ffl, sg, dashed: false, ltScale, clip);
        }

        /// <summary>Where a cut horizontal stair slab (landing or floor) bears on a wall, add a
        /// <see cref="StairBeamDepth"/>-deep concrete beam over that wall's thickness — top flush with the slab
        /// top — merged into the stair's cut concrete. Detects a slab edge sitting on EITHER wall face (the
        /// landing clamps to the near face, a floor slab stretches to the far face) or the slab spanning it.</summary>
        private void BearingBeam(Point3d[] slab, List<(double lo, double hi)> walls, List<Point3d[]> cutLoops)
        {
            if (walls == null || walls.Count == 0 || slab.Length < 3) return;
            double x0 = double.MaxValue, x1 = double.MinValue, topY = double.MinValue;
            foreach (Point3d p in slab) { if (p.X < x0) x0 = p.X; if (p.X > x1) x1 = p.X; if (p.Y > topY) topY = p.Y; }
            foreach ((double lo, double hi) w in walls)
            {
                bool bears = Math.Abs(x1 - w.lo) < 2.0 || Math.Abs(x1 - w.hi) < 2.0   // right edge on a wall face
                          || Math.Abs(x0 - w.lo) < 2.0 || Math.Abs(x0 - w.hi) < 2.0   // left edge on a wall face
                          || (x0 <= w.lo + 1 && x1 >= w.hi - 1);                       // or the slab spans the wall
                if (!bears) continue;
                double lo = w.lo, hi = w.hi;   // beam over the bearing wall's thickness
                if (hi - lo < 1) continue;
                cutLoops.Add(new[]
                {
                    new Point3d(lo, topY - StairBeamDepth, 0), new Point3d(hi, topY - StairBeamDepth, 0),
                    new Point3d(hi, topY, 0),                  new Point3d(lo, topY, 0),
                });
            }
        }

        /// <summary>Draw a stair overlay segment with its X clipped by <paramref name="clip"/> (so connector
        /// step nosings stop at the bearing wall like the slabs they sit on).</summary>
        private void DrawClippedSeg(double along0, double ffl, StairSeg sg, bool dashed, double ltScale, Func<double, double> clip)
        {
            LayerStandards.EnsureLayer(tr, db, StairLayer);
            Point3d a = SP(along0 + sg.A.X, ffl + sg.A.Y), b = SP(along0 + sg.B.X, ffl + sg.B.Y);
            a = new Point3d(clip(a.X), a.Y, 0); b = new Point3d(clip(b.X), b.Y, 0);
            var ln = new Line(a, b) { Layer = StairLayer };
            if (dashed) { try { ln.Linetype = "HIDDEN"; } catch { } ln.LinetypeScale = ltScale; }
            ms.AppendEntity(ln); tr.AddNewlyCreatedDBObject(ln, true); Tag(ln);
        }

        /// <summary>Stretch a horizontal floor slab's vertical edge to embed into the nearest cut wall on
        /// that side (within <paramref name="reach"/>), so the stair bears on the wall with no daylight.
        /// <paramref name="walls"/> are in the SAME (world) coords as <paramref name="rect"/>.</summary>
        private static void EmbedFloorIntoWalls(Point3d[] rect, List<(double lo, double hi)> walls, double reach)
        {
            if (walls == null || walls.Count == 0 || rect.Length < 4) return;
            double x0 = rect.Min(p => p.X), x1 = rect.Max(p => p.X);
            double nx0 = x0, nx1 = x1;
            foreach ((double lo, double hi) in walls)
            {
                if (hi <= x0 + 1 && x0 - hi <= reach) nx0 = Math.Min(nx0, lo);   // wall to the left → embed to its far face
                if (lo >= x1 - 1 && lo - x1 <= reach) nx1 = Math.Max(nx1, hi);   // wall to the right → embed to its far face
            }
            for (int i = 0; i < rect.Length; i++)
            {
                if (Math.Abs(rect[i].X - x0) < 1) rect[i] = new Point3d(nx0, rect[i].Y, 0);
                else if (Math.Abs(rect[i].X - x1) < 1) rect[i] = new Point3d(nx1, rect[i].Y, 0);
            }
        }

        /// <summary>Draw the stair's cut concrete as ONE member: union the loops into a single region and
        /// draw its merged outline + one continuous AR-CONC hatch (behind). Falls back to per-member outline
        /// + hatch only if the union can't be formed, so the stair is never left unfilled.</summary>
        private void DrawStairConcrete(List<Point3d[]> loops)
        {
            if (loops.Count == 0) return;
            Region merged = UnionLoops(loops);
            if (merged != null)
            {
                merged.Layer = StairLayer;
                ms.AppendEntity(merged); tr.AddNewlyCreatedDBObject(merged, true); Tag(merged);
                if (HatchRegion(merged, "AR-CONC", ConcScale)) return;
                try { merged.Erase(); } catch { }
            }
            foreach (Point3d[] loop in loops) Cut(loop, Material.Concrete, StairLayer);   // fallback
        }

        private void StairOutline(Point3d[] pts, bool solid, double ltScale)
        {
            LayerStandards.EnsureLayer(tr, db, StairLayer);
            var pl = new Polyline { Layer = StairLayer, Closed = true };
            for (int i = 0; i < pts.Length; i++) pl.AddVertexAt(i, new Point2d(pts[i].X, pts[i].Y), 0, 0, 0);
            if (!solid) { try { pl.Linetype = "HIDDEN"; } catch { } pl.LinetypeScale = ltScale; }
            ms.AppendEntity(pl); tr.AddNewlyCreatedDBObject(pl, true); Tag(pl);
        }

        private void StairSegLine(double along0, double ffl, StairSeg sg, bool dashed, double ltScale)
        {
            LayerStandards.EnsureLayer(tr, db, StairLayer);
            var ln = new Line(SP(along0 + sg.A.X, ffl + sg.A.Y), SP(along0 + sg.B.X, ffl + sg.B.Y)) { Layer = StairLayer };
            if (dashed) { try { ln.Linetype = "HIDDEN"; } catch { } ln.LinetypeScale = ltScale; }
            ms.AppendEntity(ln); tr.AddNewlyCreatedDBObject(ln, true); Tag(ln);
        }

        // ---- site context (ground + earth) ----

        private void DrawSite(List<Level> levels, double len)
        {
            double g = levels[0].FFL;
            double margin = Math.Max(len * 0.08, 500);
            Line(SP(-margin, g), SP(len + margin, g)); // ground line
            double depth = 1500;
            Point3d[] earth = { SP(-margin, g), SP(len + margin, g), SP(len + margin, g - depth), SP(-margin, g - depth) };
            FillHatch(earth, "ANSI31", Math.Max(len * 0.02, 60), "S-FNDN", 0);
            Outline(earth, "S-FNDN");
        }

        // ---- elevation (12F): the outward face — projection only, no cut, no poché ----

        /// <summary>Projected along-spans of a level's EXTERIOR walls (fallback: all its walls) — the
        /// building face extent this level presents to the viewer. Walls perpendicular to the view (span
        /// thinner than their own width) contribute nothing.</summary>
        private List<(double a0, double a1)> EnvelopeSpans(Level L, Plane pl)
        {
            var ext = new List<(double, double)>();
            var all = new List<(double, double)>();
            foreach ((WallMaster m, Vec2 origin) in walls)
            {
                if (!Belongs(origin, L)) continue;
                for (int i = 0; i < m.Centerline.Count - 1; i++)
                {
                    double a0 = pl.Along(V(m.Centerline[i])), a1 = pl.Along(V(m.Centerline[i + 1]));
                    double lo = Math.Max(Math.Min(a0, a1), 0), hi = Math.Min(Math.Max(a0, a1), pl.Len);
                    if (hi - lo <= Math.Max(m.Width, 1)) continue;
                    all.Add((lo, hi));
                    if (!string.Equals(m.Role, "INT-WALLS", StringComparison.OrdinalIgnoreCase))
                        ext.Add((lo, hi));
                }
            }
            return MergeSpans(ext.Count > 0 ? ext : all);
        }

        /// <summary>One storey of the elevation: the face outline (floor line + end verticals) and every
        /// opening that sits on the FRONT-most wall at its position — an opening with a NEARER wall
        /// covering its spot is behind the face and not drawn. Each drawn opening gets its frame, glazing/
        /// leaf line and chajja from <see cref="DrawBeyondOpening"/>.</summary>
        private void ElevateLevel(Level L, Plane pl)
        {
            List<(double a0, double a1)> spans = EnvelopeSpans(L, pl);
            if (spans.Count == 0) return;
            double env0 = spans[0].a0, env1 = spans[spans.Count - 1].a1;
            double ffl = L.FFL, top = L.FFL + L.Height;

            Line(SP(env0, ffl), SP(env1, ffl));   // floor line
            Line(SP(env0, ffl), SP(env0, top));   // face edges
            Line(SP(env1, ffl), SP(env1, top));

            // Occluders: this level's along-running walls with their distance from the view plane.
            var occ = new List<(double lo, double hi, double dist)>();
            foreach ((WallMaster m, Vec2 origin) in walls)
            {
                if (!Belongs(origin, L)) continue;
                for (int i = 0; i < m.Centerline.Count - 1; i++)
                {
                    double a0 = pl.Along(V(m.Centerline[i])), a1 = pl.Along(V(m.Centerline[i + 1]));
                    double lo = Math.Min(a0, a1), hi = Math.Max(a0, a1);
                    if (hi - lo <= Math.Max(m.Width, 1)) continue;
                    double dist = (Math.Abs(pl.Depth(V(m.Centerline[i])))
                                 + Math.Abs(pl.Depth(V(m.Centerline[i + 1])))) * 0.5;
                    occ.Add((lo, hi, dist));
                }
            }

            foreach ((OpeningRecord o, Vec2 center, Vec2 origin, Vec2 tan) in ops)
            {
                if (!Belongs(origin, L)) continue;
                if (Math.Abs(tan.Dot(pl.U)) < 0.7) continue;   // edge-on host wall → no face elevation
                double a = pl.Along(center);
                if (a < -o.Width || a > pl.Len + o.Width) continue;
                double dist = Math.Abs(pl.Depth(center));
                bool occluded = occ.Any(w => w.lo <= a - 1 && w.hi >= a + 1 && w.dist < dist - 200.0);
                if (occluded) continue;   // a nearer wall covers this spot → the opening is behind the face
                (double sill, double head) = Aperture(o.Family);
                DrawBeyondOpening(a, o.Width, ffl + sill, ffl + head, o.Family, pl.Len);
            }
        }

        /// <summary>The elevation's roof cap: the terrace line across the top level's face and the parapet
        /// outline above it (marking <see cref="hasParapet"/> so the level ladder shows PARAPET).</summary>
        private void DrawElevationCap(List<Level> levels, Vec2 fA, Vec2 u, double len)
        {
            Level topL = levels[levels.Count - 1];
            var pl = new Plane { A = fA + V(topL.PlanOrigin), U = u, N = u.Perp, Len = len };
            List<(double a0, double a1)> spans = EnvelopeSpans(topL, pl);
            if (spans.Count == 0) return;
            double env0 = spans[0].a0, env1 = spans[spans.Count - 1].a1;
            double roof = topL.FFL + topL.Height;
            Line(SP(env0, roof), SP(env1, roof));   // terrace line
            if (Config.ParapetHeight > 1)
            {
                double pTop = roof + Config.ParapetHeight;
                Line(SP(env0, roof), SP(env0, pTop));
                Line(SP(env1, roof), SP(env1, pTop));
                Line(SP(env0, pTop), SP(env1, pTop));
                hasParapet = true;
            }
        }

        private const double ToiletSunk = 200.0;   // wet-room slab sunk for the floor traps/pipes, mm

        /// <summary>Intermediate FLOOR slabs between storeys, synthesised on the building envelope the same
        /// way the terrace slab is — but ONLY for a level whose floor band no modeled CCSLAB object drew
        /// (a modeled slab owns its true edges/cantilevers; never doubled). Each band spans the level
        /// below's cut exterior walls at that level's slab thickness, filling exactly the gap the walls
        /// already leave (they stop at their soffit), and is BROKEN over the open stairwell so the floor
        /// never crosses the stair void. Where the cut passes through a WET room (toilet/bath), the band
        /// is SUNK by <see cref="ToiletSunk"/> — the dropped structural slab that carries the floor traps
        /// and pipes, stepping back up at the room's walls.</summary>
        private void DrawFloorSlabs(List<Level> levels, Vec2 fA, Vec2 u, double len)
        {
            for (int i = 1; i < levels.Count; i++)
            {
                Level below = levels[i - 1], above = levels[i];
                if (slabObjectLevels.Contains(above.Index)) continue;
                if (!extWallSpans.TryGetValue(below.Index, out List<(double, double)> raw) || raw == null || raw.Count == 0)
                    continue;   // nothing cut at the level below to bear this floor on
                List<(double a0, double a1)> spans = MergeSpans(new List<(double, double)>(raw));
                if (spans.Count == 0) continue;
                double env0 = spans[0].a0, env1 = spans[spans.Count - 1].a1;
                double top = below.FFL + below.Height, thk = below.SlabThickness;
                if (env1 - env0 <= 1 || thk <= 1) continue;

                // Wet-room spans on the level ABOVE this slab (the toilet whose floor it is).
                var plane = new Plane { A = fA + V(above.PlanOrigin), U = u, N = u.Perp, Len = len };
                List<(double a0, double a1)> wet = WetRoomSpans(above, plane);

                foreach ((double s0, double s1) in TrimSlabByVoids(env0, env1, top, above.Index))
                {
                    if (s1 - s0 <= 1) continue;
                    foreach ((double d0, double d1) in SubtractSpans(s0, s1, wet))
                        if (d1 - d0 > 1) Cut(Rect(d0, d1, top - thk, top), Material.Concrete, "S-SLAB");
                    foreach ((double w0, double w1) in wet)
                    {
                        double lo = Math.Max(s0, w0), hi = Math.Min(s1, w1);
                        if (hi - lo > 1) Cut(Rect(lo, hi, top - thk - ToiletSunk, top - ToiletSunk),
                                             Material.Concrete, "S-SLAB");
                    }
                }
            }
        }

        /// <summary>Along-spans where the cut passes through a WET room (toilet/bath) of this level —
        /// read from the room model (never invented), merged, clamped to the section length.</summary>
        private List<(double a0, double a1)> WetRoomSpans(Level L, Plane pl)
        {
            var spans = new List<(double, double)>();
            if (rooms == null) return spans;
            foreach (RoomRecord room in rooms)
            {
                if (room.Boundary == null || room.Boundary.Count < 3 || !IsWetRoom(room.Type)) continue;
                if (!Belongs(NearestOrigin(Centroid(room.Boundary)), L)) continue;   // another level's room
                var xs = new List<double>();
                for (int i = 0; i < room.Boundary.Count; i++)
                {
                    Vec2 p = V(room.Boundary[i]), q = V(room.Boundary[(i + 1) % room.Boundary.Count]);
                    double dp = pl.Depth(p), dq = pl.Depth(q);
                    if (dp * dq >= 0 || Math.Abs(dp - dq) < 1e-9) continue;   // edge doesn't straddle the cut
                    double t = dp / (dp - dq);
                    xs.Add(pl.Along(p + (q - p) * t));
                }
                xs.Sort();
                for (int i = 0; i + 1 < xs.Count; i += 2)
                {
                    double lo = Math.Max(0, xs[i]), hi = Math.Min(pl.Len, xs[i + 1]);
                    if (hi - lo > 1) spans.Add((lo, hi));
                }
            }
            return MergeSpans(spans);
        }

        private static bool IsWetRoom(string typeKey)
        {
            if (string.IsNullOrEmpty(typeKey)) return false;
            string t = typeKey.ToLowerInvariant();
            return t.Contains("toilet") || t.Contains("bath") || t.Contains("wc") || t.Contains("wash");
        }

        /// <summary>Cap the building: the TERRACE slab and the PARAPET wall, sat on the top level's cut
        /// EXTERIOR walls (the building envelope). The slab spans the envelope at the top level's slab
        /// thickness but is BROKEN OVER THE STAIRWELL (the stair void stays open up to the terrace) — unless
        /// a room sits directly above the stair (a mumty), in which case the slab stays continuous there.
        /// The parapet is raised only on the PERIMETER (outermost) exterior walls — interior partitions stop
        /// at the roof slab — and only synthesised when the model has no CCPARAPET object (never doubled),
        /// <see cref="Config.ParapetHeight"/> above the terrace in the same masonry as the walls.</summary>
        private void DrawRoofAndParapet(List<Level> levels)
        {
            if (levels.Count == 0) return;
            Level topL = levels[levels.Count - 1];
            double roof = topL.FFL + topL.Height;
            if (!extWallSpans.TryGetValue(topL.Index, out List<(double, double)> raw) || raw == null || raw.Count == 0)
                return;   // no cut exterior walls at the top → nothing to bear the roof/parapet on
            List<(double a0, double a1)> spans = MergeSpans(new List<(double, double)>(raw));
            if (spans.Count == 0) return;
            double env0 = spans[0].a0, env1 = spans[spans.Count - 1].a1;

            // TERRACE slab across the envelope, MINUS only the CLEAR stair opening (clamped to the stairwell
            // walls, so the slab still bears on them). The roof is above every stair base.
            if (env1 - env0 > 1 && topL.SlabThickness > 1)
                foreach ((double a0, double a1) in SubtractSpans(env0, env1, ClearVoidsAt(topL.Index)))
                    if (a1 - a0 > 1) Cut(Rect(a0, a1, roof - topL.SlabThickness, roof), Material.Concrete, "S-SLAB");

            // PARAPET on the PERIMETER walls only (leftmost + rightmost exterior spans).
            if (!anyParapetObject && Config.ParapetHeight > 1)
            {
                var perimeter = spans.Count == 1
                    ? new[] { spans[0] }
                    : new[] { spans[0], spans[spans.Count - 1] };
                foreach ((double a0, double a1) in perimeter)
                    Cut(Rect(a0, a1, roof, roof + Config.ParapetHeight), Material.Masonry, "S-PARAPET");
                hasParapet = true;
            }
        }

        /// <summary>Raise a STAIR TOWER (mumty) on the terrace over each open stairwell whose stair serves
        /// the top level: masonry walls on the void's supporting edges up to door-head + lintel, a concrete
        /// roof slab across, and the EXIT DOOR in the wall the stair arrives at — the cut passes through
        /// that doorway, so it reads as a framed void under a lintel, the same convention as any cut
        /// opening. Drawn only when the void is open (a real room above the stair suppresses the void, and
        /// with it the synthesized tower).</summary>
        private void DrawStairTowers(List<Level> levels)
        {
            if (levels.Count == 0) return;
            Level topL = levels[levels.Count - 1];
            double roof = topL.FFL + topL.Height;
            const double thk = 230.0, doorH = 2100.0, lintel = 150.0, slabT = 150.0;
            double wTop = roof + doorH + lintel;

            // EVERY open clear void in the terrace slab gets a tower — an uncapped hole in the roof is
            // never intended; a void only exists where a stair rises through it, so a mumty belongs.
            List<(double a0, double a1)> clear = ClearVoidsAt(topL.Index);
            if (clear == null || clear.Count == 0) return;
            foreach ((double v0, double v1) in clear)
            {
                if (v1 - v0 <= 1) continue;

                // The TOPMOST stair arriving at/near this void decides which side the exit door goes.
                double exit = double.NaN, bestF = double.MinValue;
                foreach ((double x, double f) in towerExits)
                {
                    double d = x < v0 ? v0 - x : x > v1 ? x - v1 : 0;
                    if (d > 2000.0) continue;
                    if (f > bestF) { bestF = f; exit = x; }
                }
                bool hasDoor = !double.IsNaN(exit);
                bool exitLeft = hasDoor && Math.Abs(exit - v0) <= Math.Abs(exit - v1);

                // Walls sit OVER the void's supporting edges (where the terrace slab bears), the exit door
                // in the side the stair arrives at, and the tower's own roof slab across the top.
                DrawTowerWall(v0 - thk, v0, roof, wTop, door: hasDoor && exitLeft, doorH);
                DrawTowerWall(v1, v1 + thk, roof, wTop, door: hasDoor && !exitLeft, doorH);
                Cut(Rect(v0 - thk, v1 + thk, wTop, wTop + slabT), Material.Concrete, "S-SLAB");
            }
        }

        /// <summary>One tower wall [x0,x1] from the terrace to <paramref name="top"/> — full masonry, or,
        /// when it carries the stair's EXIT DOOR, a lintel band over a framed door void.</summary>
        private void DrawTowerWall(double x0, double x1, double roof, double top, bool door, double doorH)
        {
            if (!door) { Cut(Rect(x0, x1, roof, top), Material.Masonry, "EXT-WALLS"); return; }
            double head = roof + doorH;
            Cut(Rect(x0, x1, head, top), Material.Masonry, "EXT-WALLS");   // lintel over the doorway
            Point3d[] frame = { SP(x0, roof), SP(x1, roof), SP(x1, head), SP(x0, head) };
            Outline(frame, "A-DOOR");
            Line(SP(x0 + (x1 - x0) * 0.85, roof), SP(x0 + (x1 - x0) * 0.85, head), "A-DOOR");
        }

        /// <summary>Compute the open stairwell along-spans (<see cref="stairVoids"/>) and the lowest stair base
        /// FFL (<see cref="voidBaseFFL"/>). The opening is HEADROOM-based: only the part of the stair that rises
        /// within <see cref="StairHeadroom"/> of its ceiling (so a person emerging would meet the slab) is cut;
        /// the slab is kept over the low steps that have clearance. Computed from the SAME folded geometry the
        /// renderer draws, so the opening lines up with the stair. A stair with a room directly above it (a
        /// mumty) is skipped, so its slab stays solid.</summary>
        private void ComputeStairVoids(Vec2 fA, Vec2 u, double len, List<Level> levels)
        {
            var voids = new List<(double, double)>();
            voidBaseFFL = double.MaxValue;
            foreach ((StairRecord s, Vec2 origin) in stairs)
            {
                Level home = levels.Where(l => Belongs(origin, l)).OrderBy(l => l.FFL).FirstOrDefault() ?? levels[0];
                if (MumtyAboveStair(s, levels, home.Index)) continue;   // room above → keep the slab, no void

                var pl = new Plane { A = fA + V(home.PlanOrigin), U = u, N = u.Perp, Len = len };
                List<Point3d> cl = StairPath.Centerline(s.Path, s.Width, s.Side);
                if (!StairCut(cl, pl, s.Width, out int _, out double _))
                    continue;   // the cut doesn't meet this stair

                // The SAME projected geometry the renderer draws, so the opening lines up with the stair.
                // (rail: false — the railing is overlay linework and never widens the stairwell void.)
                StairPath.FoldedResult sec = StairPath.Projected(cl, s.Riser, s.Going, s.Width, s.Risers,
                    p => pl.Along(V(p)), p => Front(pl, V(p)), p => pl.Depth(V(p)), rail: false);

                // Cut the ceiling only where the stair is within StairHeadroom of it.
                double threshold = (home.FFL + home.Height) - StairHeadroom;
                double lo = double.MaxValue, hi = double.MinValue;
                foreach (StairPath.StairBoundary b in sec.Boundaries)
                    foreach (Point3d p in b.Pts)
                    {
                        if (home.FFL + p.Y <= threshold) continue;   // enough headroom here → slab stays
                        double aw = p.X;   // projected coords are already section-along
                        if (aw < lo) lo = aw; if (aw > hi) hi = aw;
                    }
                lo = Math.Max(lo, 0); hi = Math.Min(hi, len);
                if (hi - lo > 1)
                {
                    voids.Add((lo, hi));
                    if (home.FFL < voidBaseFFL) voidBaseFFL = home.FFL;
                    // Every stair's top-end X is a candidate exit; DrawStairTowers picks the TOPMOST
                    // one near each open terrace void for the mumty's door side. (Recording all of
                    // them — not just the top level's — means the mumty never silently disappears
                    // when the top stair instance isn't detected as home to the top level.)
                    towerExits.Add((pl.Along(V(cl[cl.Count - 1])), home.FFL));
                }
            }
            stairVoids = MergeSpans(voids);
        }

        /// <summary>[a0,a1] trimmed by the open stairwell(s) — but only for a slab ABOVE the stair base; a slab
        /// at/below the base (the floor the stair stands on) is never cut. The void is first clamped to the
        /// CLEAR opening between the stairwell's bounding walls, so the slab still bears on those walls (it
        /// only loses the stair opening itself, nothing else).</summary>
        private IEnumerable<(double a0, double a1)> TrimSlabByVoids(double a0, double a1, double ffl, int levelIndex)
        {
            if (stairVoids == null || stairVoids.Count == 0 || ffl <= voidBaseFFL + 1.0)
                return new[] { (a0, a1) };
            return SubtractSpans(a0, a1, ClearVoidsAt(levelIndex));
        }

        /// <summary>The open-stairwell spans clamped to the CLEAR opening. The stair opening is a SINGLE clear
        /// span bounded by its framing walls, so at each level the wall spans are removed and only the WIDEST
        /// remaining fragment per void is kept. This does two things: a void never eats into a wall (the slab
        /// keeps bearing on the stairwell walls), and where the folded stair overshoots the wall its flight
        /// lands against, that far-side sliver is dropped — so the slab stays solid up to the wall/beam instead
        /// of leaving an accidental gap between the beam and the slab. The opening's own edges are untouched.</summary>
        private List<(double a0, double a1)> ClearVoidsAt(int levelIndex)
        {
            if (stairVoids == null || stairVoids.Count == 0) return stairVoids;
            if (!wallSpans.TryGetValue(levelIndex, out List<(double, double)> w) || w == null || w.Count == 0)
                return stairVoids;
            List<(double a0, double a1)> wallsM = MergeSpans(new List<(double, double)>(w));
            var res = new List<(double, double)>();
            foreach ((double v0, double v1) in stairVoids)
            {
                List<(double a0, double a1)> frags = SubtractSpans(v0, v1, wallsM);
                if (frags.Count == 0) continue;
                (double a0, double a1) main = frags[0];   // the real opening is the widest clear span
                foreach ((double a0, double a1) f in frags)
                    if (f.a1 - f.a0 > main.a1 - main.a0) main = f;
                res.Add(main);   // any narrower fragment is a folded-stair overshoot past a wall → keep the slab
            }
            return res;
        }

        /// <summary>True when an enclosed room on a level ABOVE the stair sits directly over it (a mumty /
        /// stairhead) — so the roof slab should stay continuous there instead of leaving the void open.
        /// Conservative: false unless such a room is found, so a mumty is never invented.</summary>
        private bool MumtyAboveStair(StairRecord s, List<Level> levels, int homeIndex)
        {
            if (rooms == null || rooms.Count == 0) return false;
            Level home = levels.FirstOrDefault(l => l.Index == homeIndex);
            if (home == null) return false;
            Vec2 stairF = Centroid(s.Path) - V(home.PlanOrigin);   // footprint-relative stair centre
            foreach (RoomRecord room in rooms)
            {
                if (room.Boundary == null || room.Boundary.Count < 3) continue;
                Level rl = levels.OrderBy(l => (Centroid(room.Boundary) - V(l.PlanOrigin)).Length).FirstOrDefault();
                if (rl == null || rl.Index <= homeIndex) continue;   // only a room on a HIGHER level counts
                var fb = new List<Point3d>(room.Boundary.Count);
                foreach (Point3d p in room.Boundary) fb.Add(new Point3d(p.X - rl.PlanOrigin.X, p.Y - rl.PlanOrigin.Y, 0));
                if (RoomGeometry.Contains(fb, new Point3d(stairF.X, stairF.Y, 0))) return true;
            }
            return false;
        }

        /// <summary>[lo,hi] with each hole interval removed — the slab segments left between the stairwell(s).</summary>
        private static List<(double a0, double a1)> SubtractSpans(double lo, double hi, List<(double a0, double a1)> holes)
        {
            var segs = new List<(double, double)> { (lo, hi) };
            foreach ((double h0, double h1) in holes)
            {
                var next = new List<(double, double)>();
                foreach ((double s0, double s1) in segs)
                {
                    double clo = Math.Max(s0, h0), chi = Math.Min(s1, h1);
                    if (chi <= clo) { next.Add((s0, s1)); continue; }   // no overlap → keep whole
                    if (s0 < clo - 1) next.Add((s0, clo));              // left remainder
                    if (chi < s1 - 1) next.Add((chi, s1));              // right remainder
                }
                segs = next;
            }
            return segs;
        }

        /// <summary>Cut elements (walls/slabs/beams/parapet/foundation outlines) take drawing priority over
        /// the stair and everything beyond the plane — raise their linework above it so nothing behind a cut
        /// wall draws over it. (Hatches stay at the very bottom; annotation is added afterwards, on top.)</summary>
        private void RaiseCutsAboveStair()
        {
            if (cuts.Count == 0) return;
            var ids = new ObjectIdCollection();
            foreach ((Polyline outline, Material _) in cuts)
                if (outline != null && !outline.IsErased) ids.Add(outline.ObjectId);
            if (ids.Count > 0)
                ((DrawOrderTable)tr.GetObject(ms.DrawOrderTableId, OpenMode.ForWrite)).MoveToTop(ids);
        }

        // ---- 12D annotation (grids / level ladder / dim chains / room labels) ----
        // All derived from the Building model + plan grid + rooms, and tagged SECTION+id, so it can't
        // drift from the model and a regen erases + redraws it with the rest of the section.

        private void Annotate(List<Level> levels, SectionView view, Vec2 u, double len)
        {
            double th = Math.Max(2.5 * Config.AnnotationScale, 100.0);
            Level top = levels[levels.Count - 1];
            double roof = top.FFL + top.Height;
            double parapet = roof + Config.ParapetHeight;
            double botElev = Math.Min(0.0, levels[0].FFL) - 1500.0;     // road / earth bottom

            Annotation.ApplyDimVars(db);
            LayerStandards.EnsureLayer(tr, db, "A-GRID");
            LayerStandards.EnsureLayer(tr, db, "A-DIMS");
            LayerStandards.EnsureLayer(tr, db, "A-ANNO");

            DrawGridDatums(view, u, len, botElev, parapet, th);
            DrawLevelLadder(levels, roof, parapet, len, th);
            DrawVerticalDims(levels, roof, parapet, len, th);
            if (!view.Elevation)
                DrawRoomLabels(levels, view, u, len, th);   // rooms show in a section, not on a face
        }

        /// <summary>Vertical datum lines + numbered/lettered bubbles dropped from the PLAN grid: scan the
        /// AXIS-layer grid lines, intersect each with the cut, and place a datum at that section X. No grid
        /// → nothing drawn.</summary>
        private void DrawGridDatums(SectionView view, Vec2 u, double len, double botY, double topY, double th)
        {
            Vec2 cutA = V(view.CutA), cutB = V(view.CutB);
            double r = Config.GridBubbleSize / 2.0;
            double bubbleY = topY + Config.GridBubbleSize * 2.0;
            foreach ((double along, string label) in ScanGrid(cutA, cutB, u))
            {
                if (along < -1 || along > len + 1) continue;
                Line(SP(along, botY), SP(along, bubbleY - r), "A-GRID");           // dropped datum
                Point3d c = SP(along, bubbleY);
                var circ = new Circle(c, Vector3d.ZAxis, r) { Layer = "A-GRID" };
                ms.AppendEntity(circ); tr.AddNewlyCreatedDBObject(circ, true); Tag(circ);
                AddText(c, Config.GridBubbleSize * 0.4, label, "A-GRID", TextHorizontalMode.TextCenter);
            }
        }

        /// <summary>Grid lines the cut crosses, as (section-X, bubble label), read from the plan grid (AXIS
        /// layer, no Glenley XData) collected across all project files. The label is the nearest grid
        /// bubble text to the line.</summary>
        private List<(double along, string label)> ScanGrid(Vec2 cutA, Vec2 cutB, Vec2 u)
        {
            List<(Vec2 pos, string s)> texts = gridTexts;
            var res = new List<(double, string)>();
            foreach ((Vec2 a, Vec2 b) in gridLines)
            {
                // Intersect with the CUT as an infinite line and the grid line extended a little: an
                // ELEVATION's view line sits OUTSIDE the plan, just past where the grid lines end, so a
                // strict segment∩segment test would drop every bubble. Near-parallel lines are skipped.
                Vec2 r = cutB - cutA, s = b - a;
                double den = r.X * s.Y - r.Y * s.X;
                if (Math.Abs(den) < 1e-9) continue;
                Vec2 d = a - cutA;
                double w = (d.X * r.Y - d.Y * r.X) / den;          // parameter along the grid segment
                double ext = s.Length > 1 ? 3000.0 / s.Length : 0; // allow ~3m past each grid-line end
                if (w < -ext || w > 1 + ext) continue;
                Vec2 ip = a + s * w;
                res.Add(((ip - cutA).Dot(u), NearestLabel(texts, a, b)));
            }
            res.Sort((x, y) => x.Item1.CompareTo(y.Item1));
            return res;
        }

        private static string NearestLabel(List<(Vec2 pos, string s)> texts, Vec2 a, Vec2 b)
        {
            double best = double.MaxValue; string lab = "";
            foreach ((Vec2 pos, string s) in texts)
            {
                double d = Math.Min((pos - a).Length, (pos - b).Length);
                if (d < best) { best = d; lab = s; }
            }
            return best <= Config.GridBubbleSize * 2.5 ? lab : "";
        }

        /// <summary>Level/FFL ladder down the right side: ROAD, PLINTH, each FFL, LINTEL, BEAM BOTTOM,
        /// TERRACE, PARAPET — elevations straight from the Building model + Config heights. Major levels get
        /// a full datum line across the section; lintel/beam-bottom get a short tick on the right.</summary>
        private void DrawLevelLadder(List<Level> levels, double roof, double parapet, double len, double th)
        {
            var marks = new List<(double e, string lab, bool major)>();
            marks.Add((0, "ROAD", true));
            if (levels[0].FFL > 1) marks.Add((levels[0].FFL, "PLINTH", true));
            foreach (Level L in levels)
            {
                string nm = string.IsNullOrWhiteSpace(L.Name) ? $"LEVEL {L.Index}" : L.Name.ToUpperInvariant();
                marks.Add((L.FFL, nm + " FFL", true));
                if (openingCutLevels.Contains(L.Index))                  // LINTEL only if the cut crosses an opening
                    marks.Add((L.FFL + Config.LintelHeight, "LINTEL", false));
                if (beamLevels.Contains(L.Index))                        // BEAM BOTTOM only if a beam sits on this level
                    marks.Add((L.FFL + L.Height - Config.BeamDepth, "BEAM BOTTOM", false));
            }
            marks.Add((roof, "TERRACE", true));
            if (hasParapet) marks.Add((parapet, "PARAPET", true));       // PARAPET only if one was actually drawn

            // Merge marks at (near-)equal elevations so labels never overprint.
            marks.Sort((x, y) => x.e.CompareTo(y.e));
            var merged = new List<(double e, string lab, bool major)>();
            foreach ((double e, string lab, bool major) m in marks)
            {
                if (merged.Count > 0 && Math.Abs(merged[merged.Count - 1].e - m.e) < 1.0)
                {
                    var p = merged[merged.Count - 1];
                    merged[merged.Count - 1] = (p.e, p.lab + " / " + m.lab, p.major || m.major);
                }
                else merged.Add(m);
            }

            double labelH = Math.Max(th * 0.6, 80.0);        // smaller, CAD-style level labels (height only — same style)
            double rx = len + Math.Max(len * 0.04, 400);     // right margin: where the level markers sit
            double r = Math.Max(labelH * 0.6, 90);
            foreach ((double e, string lab, bool major) in merged)
            {
                Line(SP(major ? 0 : len, e), SP(rx, e), "A-GRID");   // full datum (major) or short tick (minor)
                Point3d c = SP(rx + r, e);
                var circ = new Circle(c, Vector3d.ZAxis, r) { Layer = "A-ANNO" };
                ms.AppendEntity(circ); tr.AddNewlyCreatedDBObject(circ, true); Tag(circ);
                AddText(SP(rx + 2 * r + labelH * 0.4, e), labelH, $"{lab}  {Fmt(e)}", "A-ANNO", TextHorizontalMode.TextLeft);
            }
        }

        /// <summary>Vertical dimension chains down the LEFT: an outer floor-to-floor chain (road → each FFL
        /// → terrace → parapet) and an inner per-storey chain (FFL → sill → lintel → ceiling).</summary>
        private void DrawVerticalDims(List<Level> levels, double roof, double parapet, double len, double th)
        {
            double innerOff = Math.Max(len * 0.05, 600);
            double outerOff = innerOff + Math.Max(th * 4, 700);

            double prev = Math.Min(0.0, levels[0].FFL);                 // outer: floor-to-floor
            foreach (Level L in levels) { AddSecDim(prev, L.FFL, outerOff); prev = L.FFL; }
            AddSecDim(prev, roof, outerOff);
            if (hasParapet) AddSecDim(roof, parapet, outerOff);         // only when a parapet exists

            foreach (Level L in levels)                                 // inner: sill / lintel / ceiling
            {
                double f = L.FFL;
                AddSecDim(f, f + Config.SillHeight, innerOff);
                AddSecDim(f + Config.SillHeight, f + Config.LintelHeight, innerOff);
                AddSecDim(f + Config.LintelHeight, f + L.Height, innerOff);
            }
        }

        /// <summary>Name labels in the cut rooms: for each room the cut passes through, place its name at the
        /// mid of the cut span, centred in each storey. Read from the collected room model (never
        /// invented; spans every project file).</summary>
        private void DrawRoomLabels(List<Level> levels, SectionView view, Vec2 u, double len, double th)
        {
            Vec2 cutA = V(view.CutA), cutB = V(view.CutB);
            foreach (RoomRecord room in rooms)
            {
                if (room.Boundary == null || room.Boundary.Count < 3) continue;
                var xs = new List<double>();
                for (int i = 0; i < room.Boundary.Count; i++)
                {
                    Vec2 e0 = V(room.Boundary[i]), e1 = V(room.Boundary[(i + 1) % room.Boundary.Count]);
                    if (Geo2.SegIntersectPoint(cutA, cutB, e0, e1, out Vec2 ip)) xs.Add((ip - cutA).Dot(u));
                }
                double a0, a1;
                if (xs.Count >= 2) { xs.Sort(); a0 = xs[0]; a1 = xs[xs.Count - 1]; }
                else
                {
                    var midPt = new Point3d((view.CutA.X + view.CutB.X) / 2, (view.CutA.Y + view.CutB.Y) / 2, 0);
                    if (!RoomGeometry.Contains(room.Boundary, midPt)) continue;   // cut doesn't enter this room
                    a0 = 0; a1 = len;
                }
                double mid = (a0 + a1) / 2;
                if (mid < 0 || mid > len) continue;
                string name = !string.IsNullOrWhiteSpace(room.Name) ? room.Name : RoomTypes.Display(room.Type);
                if (string.IsNullOrWhiteSpace(name)) continue;
                // Only in the storey the room actually lives in (its plan's level) — stamping every
                // level doubled the label wherever floors stack the same layout.
                Level L = levels.FirstOrDefault(l => Belongs(NearestOrigin(Centroid(room.Boundary)), l));
                if (L == null) continue;
                AddText(SP(mid, L.FFL + L.Height * 0.5), th * 0.75, name.ToUpperInvariant(), "A-ANNO", TextHorizontalMode.TextCenter);
            }
        }

        /// <summary>A vertical aligned dimension between two elevations, dim line offset to the left of the
        /// section (extension lines run from the section's left edge at X=0).</summary>
        private void AddSecDim(double yA, double yB, double off)
        {
            if (Math.Abs(yB - yA) < 1) return;
            var dim = new AlignedDimension(SP(0, yA), SP(0, yB), SP(-off, (yA + yB) / 2), string.Empty, db.Dimstyle);
            dim.SetDatabaseDefaults();
            dim.Dimscale = Config.AnnotationScale;
            dim.Dimdec = 0;
            dim.Layer = "A-DIMS";
            ms.AppendEntity(dim); tr.AddNewlyCreatedDBObject(dim, true);
            try { dim.RecomputeDimensionBlock(true); } catch { }
            Tag(dim);
        }

        private void AddText(Point3d pos, double h, string s, string layer, TextHorizontalMode hmode)
        {
            if (string.IsNullOrEmpty(s)) return;
            LayerStandards.EnsureLayer(tr, db, layer);
            var t = new DBText
            {
                TextString = s, Height = h, Layer = layer,
                HorizontalMode = hmode, VerticalMode = TextVerticalMode.TextVerticalMid,
                Position = pos, AlignmentPoint = pos,
            };
            ms.AppendEntity(t); tr.AddNewlyCreatedDBObject(t, true); Tag(t);
        }

        /// <summary>Real-elevation label: "±0" at datum, "+nnn" above, "-nnn" below (mm).</summary>
        private static string Fmt(double e) => Math.Abs(e) < 1 ? "±0" : (e > 0 ? $"+{e:0}" : $"{e:0}");

        // ---- cut-extent geometry: the plane ∩ a footprint ----

        private static List<(double a0, double a1)> CutSpans(IList<Vec2> poly, Plane pl)
        {
            var ts = new List<double>();
            int n = poly.Count;
            for (int i = 0; i < n; i++)
            {
                Vec2 q0 = poly[i], q1 = poly[(i + 1) % n];
                double d0 = pl.Depth(q0), d1 = pl.Depth(q1);
                if (d0 == 0) d0 = 1e-9;
                if (d1 == 0) d1 = 1e-9;
                if ((d0 < 0) == (d1 < 0)) continue;
                double s = d0 / (d0 - d1);
                ts.Add(pl.Along(q0 + (q1 - q0) * s));
            }
            ts.Sort();
            var spans = new List<(double, double)>();
            for (int i = 0; i + 1 < ts.Count; i += 2)
            {
                double a0 = Math.Max(ts[i], 0), a1 = Math.Min(ts[i + 1], pl.Len);
                if (a1 - a0 > 1) spans.Add((a0, a1));
            }
            return spans;
        }

        private static List<(double a0, double a1)> LinearCutSpans(IList<Point3d> path, double width, Plane pl)
        {
            var all = new List<(double, double)>();
            for (int i = 0; i < path.Count - 1; i++)
            {
                Vec2 p0 = V(path[i]), p1 = V(path[i + 1]);
                if ((p1 - p0).Length < 1e-6) continue;
                all.AddRange(CutSpans(SegRect(p0, p1, width), pl));
            }
            return MergeSpans(all);
        }

        private static List<(double, double)> MergeSpans(List<(double a0, double a1)> spans)
        {
            if (spans.Count <= 1) return spans;
            spans.Sort((x, y) => x.a0.CompareTo(y.a0));
            var outp = new List<(double, double)> { spans[0] };
            for (int i = 1; i < spans.Count; i++)
            {
                (double pa0, double pa1) = outp[outp.Count - 1];
                if (spans[i].a0 <= pa1 + 1) outp[outp.Count - 1] = (pa0, Math.Max(pa1, spans[i].a1));
                else outp.Add(spans[i]);
            }
            return outp;
        }

        private static List<Vec2> SegRect(Vec2 p0, Vec2 p1, double width)
        {
            Vec2 perp = (p1 - p0).Unit.Perp * (width / 2.0);
            return new List<Vec2> { p0 + perp, p1 + perp, p1 - perp, p0 - perp };
        }

        private static List<Vec2> ColumnFootprint(Vec2 c, double a, double b)
        {
            double ha = Math.Max(a, 1) / 2, hb = Math.Max(b > 0 ? b : a, 1) / 2;
            return new List<Vec2>
            {
                new Vec2(c.X - ha, c.Y - hb), new Vec2(c.X + ha, c.Y - hb),
                new Vec2(c.X + ha, c.Y + hb), new Vec2(c.X - ha, c.Y + hb),
            };
        }

        private static List<Vec2> ToVec(IList<Point3d> pts)
        {
            var v = new List<Vec2>(pts.Count);
            foreach (Point3d p in pts) v.Add(new Vec2(p.X, p.Y));
            return v;
        }

        private Point3d[] Rect(double a0, double a1, double z0, double z1)
            => new[] { SP(a0, z0), SP(a1, z0), SP(a1, z1), SP(a0, z1) };

        // ---- cut linework (inline, in draw order) + deferred hatching (behind) ----

        /// <summary>Draw a cut element's outline NOW (so linework keeps draw order) and queue its hatch for
        /// <see cref="HatchCuts"/>. Each member is its own exact closed boundary, hatched by material.</summary>
        private void Cut(Point3d[] loop, Material mat, string layer)
        {
            if (loop == null || loop.Length < 3) return;
            cuts.Add((ClosedPolyline(loop, layer), mat));
        }

        /// <summary>Hatch every cut member to its own boundary, by material (walls/parapet = masonry,
        /// concrete members = AR-CONC), and send the fills BEHIND all linework.</summary>
        private void HatchCuts()
        {
            foreach ((Polyline outline, Material mat) in cuts)
            {
                bool masonry = mat == Material.Masonry;
                HatchBoundary(outline, masonry ? MasonryPattern : "AR-CONC", masonry ? MasonryScale : ConcScale);
            }
        }

        private Polyline ClosedPolyline(Point3d[] loop, string layer)
        {
            LayerStandards.EnsureLayer(tr, db, layer);
            var pl = new Polyline { Layer = layer, Closed = true };
            for (int i = 0; i < loop.Length; i++) pl.AddVertexAt(i, new Point2d(loop[i].X, loop[i].Y), 0, 0, 0);
            ms.AppendEntity(pl); tr.AddNewlyCreatedDBObject(pl, true); Tag(pl);
            return pl;
        }

        private void HatchBoundary(Polyline boundary, string pattern, double scale)
        {
            try
            {
                LayerStandards.EnsureLayer(tr, db, "A-HATCH");
                var hatch = new Hatch { Layer = "A-HATCH" };
                hatch.SetDatabaseDefaults();
                hatch.Layer = "A-HATCH";
                ms.AppendEntity(hatch); tr.AddNewlyCreatedDBObject(hatch, true);
                hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);
                hatch.PatternScale = scale <= 0 ? 1.0 : scale;
                hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);
                bool assoc = false;
                try
                {
                    hatch.Associative = true;
                    hatch.AppendLoop(HatchLoopTypes.Outermost, new ObjectIdCollection { boundary.ObjectId });
                    assoc = true;
                }
                catch { assoc = false; }
                if (!assoc)
                {
                    var verts = new Point2dCollection();
                    var bulges = new DoubleCollection();
                    for (int i = 0; i < boundary.NumberOfVertices; i++) { verts.Add(boundary.GetPoint2dAt(i)); bulges.Add(0.0); }
                    hatch.AppendLoop(HatchLoopTypes.Polyline, verts, bulges);
                }
                hatch.EvaluateHatch(true);
                Tag(hatch);
                ((DrawOrderTable)tr.GetObject(ms.DrawOrderTableId, OpenMode.ForWrite))
                    .MoveToBottom(new ObjectIdCollection { hatch.ObjectId });
            }
            catch { /* fill is best-effort; the outline still shows */ }
        }

        private void RecordWallSpan(int level, double a0, double a1)
        {
            if (!wallSpans.TryGetValue(level, out List<(double, double)> list))
                wallSpans[level] = list = new List<(double, double)>();
            list.Add((Math.Min(a0, a1), Math.Max(a0, a1)));
        }

        private void RecordExtWallSpan(int level, double a0, double a1)
        {
            if (!extWallSpans.TryGetValue(level, out List<(double, double)> list))
                extWallSpans[level] = list = new List<(double, double)>();
            list.Add((Math.Min(a0, a1), Math.Max(a0, a1)));
        }

        /// <summary>Boolean-union closed loops into one region (null if any loop won't form / the union
        /// fails), used to fuse the stair's cut concrete into a single continuous member.</summary>
        private Region UnionLoops(List<Point3d[]> loops)
        {
            var regions = new List<Region>();
            try
            {
                foreach (Point3d[] loop in loops)
                {
                    Region rg = MakeRegion(loop);
                    if (rg == null) { foreach (Region x in regions) x.Dispose(); return null; }
                    regions.Add(rg);
                }
                if (regions.Count == 0) return null;
                Region acc = regions[0];
                for (int i = 1; i < regions.Count; i++)
                {
                    try { acc.BooleanOperation(BooleanOperationType.BoolUnite, regions[i]); } catch { }
                    regions[i].Dispose();
                }
                return acc;
            }
            catch { foreach (Region x in regions) { try { x.Dispose(); } catch { } } return null; }
        }

        private static Region MakeRegion(Point3d[] loop)
        {
            if (loop == null || loop.Length < 3) return null;
            try
            {
                using (var pl = new Polyline())
                {
                    for (int i = 0; i < loop.Length; i++) pl.AddVertexAt(i, new Point2d(loop[i].X, loop[i].Y), 0, 0, 0);
                    pl.Closed = true;
                    using (var curves = new DBObjectCollection { pl })
                    {
                        DBObjectCollection regs = Region.CreateFromCurves(curves);
                        if (regs.Count == 0) return null;
                        var r = (Region)regs[0];
                        for (int i = 1; i < regs.Count; i++) ((DBObject)regs[i]).Dispose();
                        return r;
                    }
                }
            }
            catch { return null; }
        }

        private bool HatchRegion(Region rg, string pattern, double scale)
        {
            try
            {
                LayerStandards.EnsureLayer(tr, db, "A-HATCH");
                var hatch = new Hatch { Layer = "A-HATCH" };
                hatch.SetDatabaseDefaults();
                hatch.Layer = "A-HATCH";
                ms.AppendEntity(hatch); tr.AddNewlyCreatedDBObject(hatch, true);
                hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);
                hatch.PatternScale = scale <= 0 ? 1.0 : scale;
                hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);
                hatch.Associative = true;
                hatch.AppendLoop(HatchLoopTypes.Outermost, new ObjectIdCollection { rg.ObjectId });
                hatch.EvaluateHatch(true);
                Tag(hatch);
                ((DrawOrderTable)tr.GetObject(ms.DrawOrderTableId, OpenMode.ForWrite))
                    .MoveToBottom(new ObjectIdCollection { hatch.ObjectId });
                return true;
            }
            catch { return false; }
        }

        // ---- openings: section (cut) vs elevation (beyond) ----

        private static OpeningRecord CutOpeningAt(List<OpeningRecord> wallOps, IList<Point3d> centerline, Vec2 ip)
        {
            if (wallOps == null) return null;
            foreach (OpeningRecord o in wallOps)
                if (WallBuilder.PointAtDist(centerline, o.PosDist, out Point3d c3, out _)
                    && (new Vec2(c3.X, c3.Y) - ip).Length <= o.Width / 2 + 1)
                    return o;
            return null;
        }

        private void DrawBeyondOpening(double along, double width, double z0, double z1, string family, double len)
        {
            double a0 = Math.Max(0, along - width / 2), a1 = Math.Min(len, along + width / 2);
            if (a1 - a0 < 1 || Math.Abs(z1 - z0) < 1) return;
            bool win = string.Equals(family, "window", StringComparison.OrdinalIgnoreCase);
            string layer = win ? "A-GLAZ" : "A-DOOR";
            Point3d[] frame = { SP(a0, z0), SP(a1, z0), SP(a1, z1), SP(a0, z1) };
            Outline(frame, layer);
            if (win) Line(SP((a0 + a1) / 2, z0), SP((a0 + a1) / 2, z1), layer);
            else Line(SP(a0 + (a1 - a0) * 0.85, z0), SP(a0 + (a1 - a0) * 0.85, z1), layer);

            // CHAJJA over the elevation opening: the projecting sunshade slab above the head, seen in
            // elevation as a thin band extending a little past each jamb (windows and doors alike).
            double cExt = 150.0, cThk = 75.0;
            double c0 = Math.Max(0, a0 - cExt), c1 = Math.Min(len, a1 + cExt);
            if (c1 - c0 > 1)
                Outline(new[] { SP(c0, z1), SP(c1, z1), SP(c1, z1 + cThk), SP(c0, z1 + cThk) }, "S-SLAB");
        }

        // ---- primitives ----

        private Point3d SP(double along, double z) => new Point3d(place.X + along, place.Y + z, 0);

        private void Line(Point3d a, Point3d b, string layer = "A-SECT")
        {
            LayerStandards.EnsureLayer(tr, db, layer);
            var ln = new Line(a, b) { Layer = layer };
            ms.AppendEntity(ln);
            tr.AddNewlyCreatedDBObject(ln, true);
            Tag(ln);
        }

        private void Outline(Point3d[] r, string layer)
        {
            LayerStandards.EnsureLayer(tr, db, layer);
            var pl = new Polyline { Layer = layer, Closed = true };
            for (int i = 0; i < r.Length; i++)
                pl.AddVertexAt(i, new Point2d(r[i].X, r[i].Y), 0, 0, 0);
            ms.AppendEntity(pl);
            tr.AddNewlyCreatedDBObject(pl, true);
            Tag(pl);
        }

        private void FillHatch(Point3d[] r, string pattern, double scale, string layer, int colorIndex)
        {
            try
            {
                LayerStandards.EnsureLayer(tr, db, layer);
                var hatch = new Hatch { Layer = layer };
                hatch.SetDatabaseDefaults();
                hatch.Layer = layer;
                if (colorIndex > 0) hatch.ColorIndex = colorIndex;
                ms.AppendEntity(hatch);
                tr.AddNewlyCreatedDBObject(hatch, true);
                hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);
                hatch.PatternScale = scale <= 0 ? 1.0 : scale;
                hatch.SetHatchPattern(HatchPatternType.PreDefined, pattern);
                var verts = new Point2dCollection();
                var bulges = new DoubleCollection();
                foreach (Point3d p in r) { verts.Add(new Point2d(p.X, p.Y)); bulges.Add(0.0); }
                hatch.AppendLoop(HatchLoopTypes.Polyline, verts, bulges);
                hatch.EvaluateHatch(true);
                Tag(hatch);
                var dot = (DrawOrderTable)tr.GetObject(ms.DrawOrderTableId, OpenMode.ForWrite);
                dot.MoveToBottom(new ObjectIdCollection { hatch.ObjectId });
            }
            catch { /* fill is best-effort; outline still shows */ }
        }

        private void Tag(Entity e) => e.XData = WallXData.IdXData(WallXData.SectionMarker, id);

        // ---- model queries ----

        private static IEnumerable<Entity> Entities(Transaction t, Database d)
        {
            var bt = (BlockTable)t.GetObject(d.BlockTableId, OpenMode.ForRead);
            var rec = (BlockTableRecord)t.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in rec)
                if (t.GetObject(oid, OpenMode.ForRead) is Entity ent)
                    yield return ent;
        }

        private static List<Point3d> Shifted(List<Point3d> pts, Vector3d off)
        {
            if (off.Length < 1e-9) return pts;
            var res = new List<Point3d>(pts.Count);
            foreach (Point3d p in pts) res.Add(p + off);
            return res;
        }

        private Vec2 ExtentsCenter(Entity ent)
        {
            try
            {
                Extents3d e = ent.GeometricExtents;
                return new Vec2((e.MinPoint.X + e.MaxPoint.X) / 2, (e.MinPoint.Y + e.MaxPoint.Y) / 2);
            }
            catch { return new Vec2(double.MinValue, double.MinValue); }
        }

        private void EraseOld()
        {
            var hits = new List<ObjectId>();
            foreach (ObjectId oid in ms)
                if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent
                    && WallXData.TryReadId(ent, WallXData.SectionMarker, out Guid g) && g == id)
                    hits.Add(oid);
            foreach (ObjectId oid in hits)
                ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();
        }

        private static (double sill, double head) Aperture(string family)
            => string.Equals(family, "window", StringComparison.OrdinalIgnoreCase) ? (900.0, 2100.0) : (0.0, 2100.0);

        private static Vec2 Centroid(IList<Point3d> pts)
        {
            double sx = 0, sy = 0; int n = Math.Max(1, pts.Count);
            foreach (Point3d p in pts) { sx += p.X; sy += p.Y; }
            return new Vec2(sx / n, sy / n);
        }

        /// <summary>An in-memory clone of a stair record with its world PATH shifted by <paramref name="off"/>
        /// (the plan block's insertion offset), so a copied plan's stair renders at ITS location without
        /// mutating the shared record. Zero offset returns the record unchanged.</summary>
        private static StairRecord ShiftStair(StairRecord r, Vector3d off)
        {
            if (off.Length < 1e-6) return r;
            var shifted = new List<Point3d>(r.Path.Count);
            foreach (Point3d p in r.Path) shifted.Add(p + off);
            return new StairRecord
            {
                Id = r.Id, TypeKey = r.TypeKey, Height = r.Height, RunLength = r.RunLength,
                Width = r.Width, Risers = r.Risers, Riser = r.Riser, Going = r.Going,
                Flight1Risers = r.Flight1Risers, Flight2Risers = r.Flight2Risers,
                Side = r.Side, Rail = r.Rail, Path = shifted, Profile = r.Profile,
            };
        }

        private static Vec2 V(Point3d p) => new Vec2(p.X, p.Y);

        /// <summary>Concise section trace to the command line (stair diagnosis). Best-effort; never throws.</summary>
        private static void Log(string s)
        {
            try { Application.DocumentManager.MdiActiveDocument?.Editor.WriteMessage("\n" + s); } catch { }
        }
    }
}
