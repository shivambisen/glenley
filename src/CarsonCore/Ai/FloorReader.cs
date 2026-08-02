#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    // ---- the in-memory working model of one floor (file coordinates) ----

    public sealed class WallInfo
    {
        public Guid Id; public string Role = ""; public double Width;
        public List<Point3d> Centerline = new List<Point3d>();
        public string Handle = "";
        public double Length
        {
            get
            {
                double l = 0;
                for (int i = 0; i + 1 < Centerline.Count; i++) l += Centerline[i].DistanceTo(Centerline[i + 1]);
                return l;
            }
        }
    }

    public sealed class ColumnInfo { public Guid Id; public string Shape = ""; public double A, B; public Point3d Center; public string Handle = ""; }
    public sealed class OpeningInfo { public Guid Id; public string Family = ""; public string TypeKey = ""; public double Width; public Guid WallId; public Point3d Center; }
    public sealed class RoomInfo
    {
        public Guid Id; public string Name = ""; public string Type = ""; public double AreaM2;
        public List<Point3d> Boundary = new List<Point3d>(); public Point3d Centroid; public int Doors;
    }
    public sealed class StairInfo
    {
        public Guid Id; public string TypeKey = ""; public double Width, Height; public int Risers;
        public double Riser;     // riser height, mm
        public double Going;     // tread going, mm
        public int Flights;      // corner-path segments (each = one flight; landings at the turns)
        public List<Point3d> Path = new List<Point3d>(); public Point3d Centroid;
        /// <summary>Unit direction of the first flight (path start → next point) — the run.</summary>
        public Vector3d RunDir = Vector3d.XAxis;
    }
    /// <summary>A placed component with its real catalog footprint (scaled, mm) — 0×0 when the
    /// type is unknown to the catalog, so downstream checks skip it instead of guessing a size.</summary>
    public sealed class ComponentInfo
    {
        public Guid Id; public string Family = ""; public string TypeKey = ""; public Point3d Position;
        public double W, D;           // catalog footprint × record scale (0 = unresolvable)
        public double Rotation;       // radians
    }
    public sealed class StructInfo { public string Kind = ""; public Guid Id; public int Level; public double W, D; public Point3d Center; public string Handle = ""; }
    /// <summary>Anything Glenley-tagged the reader has no dedicated shape for — counted so no
    /// object class is ever silently invisible to the AI.</summary>
    public sealed class OtherInfo { public string Marker = ""; public int Count; }

    /// <summary>An UNTAGGED line/polyline the user drew by hand (a section cut mark, a sketch
    /// line…), WITH its geometry — so "cut along the line I drew" is answerable.</summary>
    public sealed class PlainLineInfo
    {
        public string Kind = "line";   // line | polyline
        public Point3d A, B;           // endpoints (polyline: first -> last vertex)
        public string Layer = "";
        public double Length;
    }

    /// <summary>A stored section/elevation view found in the read database. Views belong in the
    /// HOST; one stored in a floor file is misplaced (drawn while that file was active).</summary>
    public sealed class ViewInfo
    {
        public Guid Id;
        public bool Elevation;
        public string Dir = "";
        public Point3d Placement;   // file coords of the read database
        public int RefLevel;
    }

    /// <summary>A floor that can be read: which file, which level, where its xref sits in the host.</summary>
    public sealed class FloorTarget
    {
        public string File = "";       // project-relative ("" = the plan lives in the host drawing)
        public string AbsPath = "";
        public int Level = -1;
        public string LevelName = "";
        public Vector3d Shift;         // file coords + Shift = host display coords
    }

    /// <summary>
    /// Stage 16A — the cross-xref drawing reader (ai-controller.md §4 step 2→3). The HOST only
    /// shows a floor as one xref BlockReference, so "what's inside the ground floor" is
    /// unanswerable from the host summary. This reads the targeted floor's SOURCE DWG (open tab's
    /// live db when it exists, else side-loaded read-only — the user never has to open the file)
    /// and builds an in-memory <see cref="FloorModel"/> of its REAL CC entities: walls with
    /// centerlines/widths, rooms with boundaries, openings resolved onto their walls, stairs,
    /// columns, structure, fixtures. The 16B analyser queries this model; the chat palette
    /// injects its summary whenever a message targets a floor.
    /// </summary>
    public sealed class FloorModel
    {
        public FloorTarget Target = new FloorTarget();
        public List<WallInfo> Walls = new List<WallInfo>();
        public List<ColumnInfo> Columns = new List<ColumnInfo>();
        public List<OpeningInfo> Openings = new List<OpeningInfo>();
        public List<RoomInfo> Rooms = new List<RoomInfo>();
        public List<StairInfo> Stairs = new List<StairInfo>();
        public List<ComponentInfo> Components = new List<ComponentInfo>();
        public List<StructInfo> Structs = new List<StructInfo>();
        public List<ViewInfo> Views = new List<ViewInfo>();          // stored section/elevation views
        public List<OtherInfo> Others = new List<OtherInfo>();      // tagged-but-unclassified, by marker
        public int PlainEntities;                                    // untagged raw geometry count
        public List<PlainLineInfo> PlainLines = new List<PlainLineInfo>();  // hand-drawn lines, with coords
        /// <summary>The site/plot boundary when one is drawn: the largest CLOSED untagged
        /// polyline on a SITE/BOUNDARY-named layer. Empty = no site — setback checks skip.</summary>
        public List<Point3d> SiteBoundary = new List<Point3d>();

        public string FileName => Target.File.Length == 0 ? "(host drawing)" : Target.File;

        /// <summary>The floor summary for the LLM context / command line — REAL contents, not the
        /// host's "one block reference".</summary>
        public string Summary(int maxLines = 60)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"FLOOR {Target.LevelName} (level {Target.Level}) — file {FileName}, read directly from the source DWG:");

            var byRole = Walls.GroupBy(w => $"{w.Role} {w.Width:0}mm").OrderByDescending(g => g.Count()).ToList();
            sb.AppendLine($"walls: {Walls.Count} ({string.Join(", ", byRole.Select(g => $"{g.Count()}x {g.Key}"))}), " +
                          $"total {Walls.Sum(w => w.Length) / 1000.0:0.0}m");
            int shown = 0;
            foreach (WallInfo w in Walls)
            {
                if (++shown > 16) { sb.AppendLine($"  … +{Walls.Count - 16} more walls"); break; }
                Point3d a = w.Centerline.First(), b = w.Centerline.Last();
                bool closed = w.Centerline.Count > 2 && a.DistanceTo(b) < 1.0;
                sb.AppendLine(closed
                    ? $"  wall {w.Role} {w.Width:0} CLOSED LOOP, {w.Centerline.Count - 1} segment(s), perimeter {w.Length:0}"
                    : $"  wall {w.Role} {w.Width:0} ({a.X:0},{a.Y:0})->({b.X:0},{b.Y:0}), {w.Centerline.Count - 1} segment(s), len {w.Length:0}");
            }

            if (Rooms.Count > 0)
                sb.AppendLine("rooms: " + string.Join("; ", Rooms.Select(r =>
                    $"'{r.Name}' ({r.Type}) {r.AreaM2:0.0} m2, {r.Doors} door(s), centre ({r.Centroid.X:0},{r.Centroid.Y:0})")));
            var doors = Openings.Where(o => o.Family == "door").ToList();
            var windows = Openings.Where(o => o.Family == "window").ToList();
            if (doors.Count + windows.Count > 0)
                sb.AppendLine($"openings: {doors.Count} door(s) [{string.Join(", ", doors.Select(d => $"{d.TypeKey} {d.Width:0} @({d.Center.X:0},{d.Center.Y:0})"))}], " +
                              $"{windows.Count} window(s) [{string.Join(", ", windows.Select(w => $"{w.TypeKey} {w.Width:0}"))}]");
            if (Columns.Count > 0)
                sb.AppendLine($"columns: {Columns.Count} [{string.Join(", ", Columns.Take(12).Select(c => $"{c.Shape} {c.A:0}x{c.B:0} @({c.Center.X:0},{c.Center.Y:0})"))}]");
            if (Stairs.Count > 0)
                foreach (StairInfo s in Stairs)
                {
                    sb.AppendLine($"stair: {s.TypeKey}, width {s.Width:0}, total rise {s.Height:0} = " +
                                  $"{s.Risers} risers x {s.Riser:0.#} high, {Math.Max(0, s.Risers - 1)} treads x " +
                                  $"{s.Going:0.#} going (2R+T = {2 * s.Riser + s.Going:0.#}), {s.Flights} flight(s)" +
                                  (s.Flights > 1 ? $" with {s.Flights - 1} landing(s) at the turns" : "") +
                                  $", centre ({s.Centroid.X:0},{s.Centroid.Y:0}), run direction ({s.RunDir.X:0.##},{s.RunDir.Y:0.##})");
                    sb.AppendLine("  stair corner path: " + string.Join(" -> ",
                        s.Path.Take(6).Select(p => $"({p.X:0},{p.Y:0})")) + (s.Path.Count > 6 ? " …" : ""));
                }
            if (Structs.Count > 0)
                sb.AppendLine("structure: " + string.Join(", ", Structs.GroupBy(s => s.Kind).Select(g => $"{g.Count()}x {g.Key}")));
            if (Components.Count > 0)
                sb.AppendLine("fixtures/furniture: " + string.Join(", ", Components.GroupBy(c => c.Family).Select(g => $"{g.Count()}x {g.Key}")));
            if (Views.Count > 0)
                sb.AppendLine("section/elevation views stored IN THIS FILE: " + string.Join("; ",
                    Views.Select(v => $"{(v.Elevation ? "elevation" : "section")} ({v.Dir}) placed @host " +
                                      $"({v.Placement.X + Target.Shift.X:0},{v.Placement.Y + Target.Shift.Y:0})")) +
                    (Target.File.Length > 0
                        ? " — MISPLACED: a whole-building view belongs in the HOST drawing; " +
                          "delete_objects kind=section at the placement point removes the view AND its record"
                        : ""));
            if (Others.Count > 0)
                sb.AppendLine("other tagged geometry: " + string.Join(", ", Others.Select(o => $"{o.Count}x {o.Marker.ToLowerInvariant()}")));
            if (PlainEntities > 0)
                sb.AppendLine($"plus {PlainEntities} plain (untagged) entities.");
            if (PlainLines.Count > 0)
                sb.AppendLine("hand-drawn (untagged) lines — usable as references, e.g. a marked cut line: " +
                              string.Join("; ", PlainLines.Select(l =>
                                  $"{l.Kind} ({l.A.X:0},{l.A.Y:0})->({l.B.X:0},{l.B.Y:0}) len {l.Length:0} [{l.Layer}]")));

            var lines = sb.ToString().Split('\n');
            return lines.Length <= maxLines ? sb.ToString() : string.Join("\n", lines.Take(maxLines)) + "\n  …";
        }
    }

    public static class FloorReader
    {
        // ---- resolving "which floor" ----

        /// <summary>Every file-bound floor of the project (manifest + levels), with its host shift
        /// — PLUS a "(host drawing)" pseudo-floor whenever the host database itself still holds CC
        /// walls. Without it, registering floor files made host-resident geometry invisible to
        /// every floor-scoped consumer at once (field failure: a full two-storey plan drawn in the
        /// host before/despite setup_project, and analyze_circulation / check_adjacency /
        /// resolve_target / draw_section all answered "No X found in the searched floor(s)" while
        /// the geometry sat in plain sight). The host entry reads through the normal
        /// <see cref="Read"/> path (File = "", shift zero), so reports name it "(host drawing)".</summary>
        public static List<FloorTarget> All(Transaction tr, Database hostDb)
        {
            var list = new List<FloorTarget>();
            List<Level> levels = BuildingModel.Load(tr, hostDb);
            List<ProjectModel.XrefInfo> xrefs = ProjectModel.ListXrefs(tr, hostDb);
            foreach (Level l in levels)
            {
                var t = new FloorTarget { Level = l.Index, LevelName = l.Name, File = l.SourceFile ?? "" };
                if (t.File.Length > 0)
                {
                    string? abs = ProjectModel.Resolve(hostDb, t.File);
                    if (abs == null || !File.Exists(abs))
                        continue;
                    t.AbsPath = abs;
                    ProjectModel.XrefInfo? x = xrefs.FirstOrDefault(v =>
                        string.Equals(v.FullPath, abs, StringComparison.OrdinalIgnoreCase) && v.Inserts.Count > 0);
                    if (x != null)
                        t.Shift = x.Inserts[0].GetAsVector();
                }
                list.Add(t);
            }
            if (list.Count > 0 && list.All(t => t.File.Length > 0)
                && WallBuilder.EnumerateMasters(tr, hostDb).Count > 0)
                list.Add(new FloorTarget { Level = -1, LevelName = "(host drawing)" });
            return list;
        }

        /// <summary>Resolve a floor spec — a level index ("0"), "ground"/"first"/"2nd floor",
        /// "L2", a level name, or a file name fragment. Null with an explanation when nothing
        /// (or the spec is ambiguous).</summary>
        public static FloorTarget? Resolve(Transaction tr, Database hostDb, string spec, out string error)
        {
            error = "";
            List<FloorTarget> all = All(tr, hostDb);
            if (all.Count == 0) { error = "no levels/floors defined — CCLEVEL/CCFLOOR first"; return null; }
            spec = (spec ?? "").Trim();
            if (spec.Length == 0) { error = "empty floor reference"; return null; }

            List<int> lvls = LevelRefs(spec, all);
            var hits = all.Where(t => lvls.Contains(t.Level)).ToList();
            if (hits.Count == 0)
                hits = all.Where(t => t.File.IndexOf(spec, StringComparison.OrdinalIgnoreCase) >= 0
                                   || t.LevelName.IndexOf(spec, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (hits.Count == 1)
                return hits[0];
            error = hits.Count == 0
                ? $"no floor matches '{spec}' — floors: {string.Join(", ", all.Select(t => $"[{t.Level}] {t.LevelName}"))}"
                : $"'{spec}' matches several floors: {string.Join(", ", hits.Select(t => $"[{t.Level}] {t.LevelName}"))}";
            return null;
        }

        /// <summary>The floor(s) a chat request refers to — level words ("ground floor", "2nd
        /// floor", "level 1", "L0"), level names, or floor file names found in the text.</summary>
        public static List<FloorTarget> FromText(Transaction tr, Database hostDb, string text)
        {
            List<FloorTarget> all = All(tr, hostDb);
            var lvls = new HashSet<int>(LevelRefs(text, all));
            var hits = all.Where(t => lvls.Contains(t.Level)).ToList();
            foreach (FloorTarget t in all)
                if (t.File.Length > 0
                    && text.IndexOf(Path.GetFileNameWithoutExtension(t.File), StringComparison.OrdinalIgnoreCase) >= 0
                    && !hits.Contains(t))
                    hits.Add(t);
            return hits;
        }

        /// <summary>Level indices referenced in free text.</summary>
        private static List<int> LevelRefs(string text, List<FloorTarget> all)
        {
            string s = " " + (text ?? "").ToLowerInvariant() + " ";
            var found = new HashSet<int>();

            var words = new (string Word, int Level)[]
            {
                ("ground", 0), ("gf ", 0), ("first", 1), ("1st", 1), ("second", 2), ("2nd", 2),
                ("third", 3), ("3rd", 3), ("fourth", 4), ("4th", 4), ("fifth", 5), ("5th", 5),
                ("sixth", 6), ("6th", 6), ("seventh", 7), ("7th", 7), ("terrace", int.MaxValue),
            };
            foreach ((string w, int lvl) in words)
                if (s.Contains(w) && lvl != int.MaxValue)
                    found.Add(lvl);

            // "level 2", "floor 2", "l2"
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(s, @"\b(?:level|floor|l)\s*(\d+)\b"))
                if (int.TryParse(m.Groups[1].Value, out int n))
                    found.Add(n);

            // exact level-name mention ("Level 1" already caught; custom names like "Mezzanine")
            foreach (FloorTarget t in all)
                if (t.LevelName.Length > 2 && s.Contains(t.LevelName.ToLowerInvariant()))
                    found.Add(t.Level);

            return found.ToList();
        }

        /// <summary>The floor whose FILE is the active document, when it is one (CCFLOOR-style
        /// active-floor context). Null when the active doc is the host / not a project floor.</summary>
        public static FloorTarget? ActiveFloor(Transaction tr, Database hostDb)
        {
            Document? active = Application.DocumentManager.MdiActiveDocument;
            string? path = null;
            try { path = active == null ? null : Path.GetFullPath(active.Database.Filename); } catch { }
            if (path == null)
                return null;
            return All(tr, hostDb).FirstOrDefault(t =>
                string.Equals(t.AbsPath, path, StringComparison.OrdinalIgnoreCase));
        }

        // ---- reading the floor's REAL geometry ----

        /// <summary>Read the floor into a working model. File-bound floors are read from their
        /// SOURCE DWG (open tab live, else side-loaded) — never from the host's block summary.
        /// Host-resident floors ("" file, single-DWG projects) read from the host db.</summary>
        public static FloorModel Read(Transaction hostTr, Database hostDb, FloorTarget target)
        {
            var model = new FloorModel { Target = target };
            if (target.File.Length == 0)
                Collect(hostTr, hostDb, model);
            else
                ProjectEdit.ReadFloor(target.AbsPath, (t, d) => Collect(t, d, model));
            return model;
        }

        // Derived/decoration markers — represented through their master objects, not listed as
        // "other" noise.
        private static readonly HashSet<string> DerivedMarkers = new HashSet<string>
        {
            WallXData.FaceMarker, WallXData.SymMarker, WallXData.StairNumMarker,
            WallXData.RoomMarker, WallXData.RoomTagMarker, WallXData.FurnishMarker,
            WallXData.CompMarker, WallXData.StructEdgeMarker, WallXData.SectionMarker,
            WallXData.StairSecMarker, WallXData.SchedMarker,
        };

        private static void Collect(Transaction t, Database d, FloorModel m)
        {
            // Stored section/elevation views in THIS database — normally only the host has these;
            // one inside a floor file was drawn while that file was active and is misplaced.
            try
            {
                foreach (SectionView v in SectionStore.LoadAll(t, d))
                    m.Views.Add(new ViewInfo
                    {
                        Id = v.Id,
                        Elevation = v.Elevation,
                        Dir = v.Dir.ToString(),
                        Placement = v.Placement,
                        RefLevel = v.RefLevel,
                    });
            }
            catch { }

            var handleByGuid = new Dictionary<Guid, string>();
            var otherCounts = new Dictionary<string, int>();
            var seenStair = new HashSet<string>();

            var bt = (BlockTable)t.GetObject(d.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)t.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
            {
                if (!(t.GetObject(oid, OpenMode.ForRead) is Entity ent))
                    continue;
                string? marker = null;
                try { marker = WallXData.Marker(ent); } catch { }
                if (marker == null)
                {
                    m.PlainEntities++;
                    // A closed polyline on a SITE/BOUNDARY layer is the plot boundary — the
                    // Stage-27 setback checks need its polygon, not just endpoints.
                    if (ent is Polyline site && site.Closed && site.NumberOfVertices >= 3)
                    {
                        string lay = (ent.Layer ?? "").ToUpperInvariant();
                        if (lay.Contains("SITE") || lay.Contains("BOUNDARY") || lay.Contains("PLOT"))
                        {
                            var poly = new List<Point3d>();
                            for (int i = 0; i < site.NumberOfVertices; i++)
                                poly.Add(site.GetPoint3dAt(i));
                            if (RoomGeometry.Area(poly) > RoomGeometry.Area(m.SiteBoundary))
                                m.SiteBoundary = poly;
                        }
                    }
                    // Keep the GEOMETRY of hand-drawn lines (capped) — the user marks cut lines
                    // and references this way, and "cut along the line I drew" needs coordinates.
                    if (m.PlainLines.Count < 12)
                    {
                        if (ent is Line ln && ln.Length > 1.0)
                            m.PlainLines.Add(new PlainLineInfo
                            {
                                Kind = "line", A = ln.StartPoint, B = ln.EndPoint,
                                Layer = ln.Layer, Length = ln.Length,
                            });
                        else if (ent is Polyline ppl && ppl.NumberOfVertices >= 2 && ppl.Length > 1.0)
                            m.PlainLines.Add(new PlainLineInfo
                            {
                                Kind = "polyline",
                                A = ppl.GetPoint3dAt(0), B = ppl.GetPoint3dAt(ppl.NumberOfVertices - 1),
                                Layer = ppl.Layer, Length = ppl.Length,
                            });
                    }
                    continue;
                }

                // Stairs live as PLAN BLOCKS, not store records alone: a copied plan carries the
                // block (with self-describing XData) but no NOD record — the same lesson the
                // section generator learned. Self-describing XData wins (its path is already at
                // this block's world location); a legacy block rebuilds from the shared record
                // shifted by its insertion.
                if (marker == WallXData.StairMarker && ent is BlockReference sbr
                    && WallXData.TryReadId(ent, WallXData.StairMarker, out Guid sgid))
                {
                    StairRecord? inst = null;
                    if (WallXData.TryReadStair(sbr, out StairRecord fromXData))
                        inst = fromXData;
                    else
                    {
                        StairRecord? rec = StairStore.Load(t, d, sgid);
                        if (rec != null && rec.Path != null && rec.Path.Count >= 2)
                        {
                            inst = rec;
                            Vector3d off = sbr.Position.GetAsVector();
                            inst.Path = rec.Path.Select(p => p + off).ToList();
                        }
                    }
                    if (inst == null || inst.Path.Count == 0)
                        continue;
                    Point3d cen = Centroid(inst.Path);
                    if (!seenStair.Add($"{sgid:N}|{cen.X:0}|{cen.Y:0}"))
                        continue;   // duplicate block over the same spot
                    Vector3d run = inst.Path.Count >= 2 && inst.Path[0].DistanceTo(inst.Path[1]) > 1
                        ? (inst.Path[1] - inst.Path[0]).GetNormal()
                        : Vector3d.XAxis;
                    m.Stairs.Add(new StairInfo
                    {
                        Id = sgid,
                        TypeKey = inst.TypeKey,
                        Width = inst.Width,
                        Height = inst.Height,
                        Risers = inst.Risers,
                        Riser = inst.Riser,
                        Going = inst.Going,
                        Flights = Math.Max(1, inst.Path.Count - 1),
                        Path = new List<Point3d>(inst.Path),
                        Centroid = cen,
                        RunDir = run,
                    });
                    continue;
                }

                if (marker == WallXData.AxisMarker
                    && ent is Polyline pl
                    && WallXData.ReadAxis(ent, out Guid wid, out string role, out double ww, out _))
                {
                    var w = new WallInfo { Id = wid, Role = role, Width = ww, Handle = ent.Handle.ToString() };
                    for (int i = 0; i < pl.NumberOfVertices; i++)
                        w.Centerline.Add(pl.GetPoint3dAt(i));
                    m.Walls.Add(w);
                    handleByGuid[wid] = w.Handle;
                }
                else if (marker == WallXData.ColMarker
                         && WallXData.ReadCol(ent, out Guid cid, out string shape, out double a, out double b, out _))
                {
                    Point3d c;
                    try
                    {
                        Extents3d ex = ent.GeometricExtents;
                        c = new Point3d((ex.MinPoint.X + ex.MaxPoint.X) / 2, (ex.MinPoint.Y + ex.MaxPoint.Y) / 2, 0);
                    }
                    catch { continue; }
                    m.Columns.Add(new ColumnInfo { Id = cid, Shape = shape, A = a, B = b, Center = c, Handle = ent.Handle.ToString() });
                }
                else if ((marker == WallXData.BeamMarker || marker == WallXData.SlabMarker
                          || marker == WallXData.PlinthMarker || marker == WallXData.ParapetMarker)
                         && WallXData.ReadStruct(ent, out string sm, out Guid sid, out int slvl, out double sw, out double sd))
                {
                    Point3d c = Point3d.Origin;
                    try
                    {
                        Extents3d ex = ent.GeometricExtents;
                        c = new Point3d((ex.MinPoint.X + ex.MaxPoint.X) / 2, (ex.MinPoint.Y + ex.MaxPoint.Y) / 2, 0);
                    }
                    catch { }
                    m.Structs.Add(new StructInfo { Kind = sm.ToLowerInvariant(), Id = sid, Level = slvl, W = sw, D = sd, Center = c, Handle = ent.Handle.ToString() });
                }
                else if (!DerivedMarkers.Contains(marker) && marker != WallXData.AxisMarker
                         && marker != WallXData.ColMarker && marker != WallXData.StairMarker)
                {
                    // Unknown/future marker — surface it instead of silently dropping it.
                    otherCounts[marker] = otherCounts.TryGetValue(marker, out int n) ? n + 1 : 1;
                }
            }

            foreach (KeyValuePair<string, int> kv in otherCounts)
                m.Others.Add(new OtherInfo { Marker = kv.Key, Count = kv.Value });

            List<WallMaster> masters = WallBuilder.EnumerateMasters(t, d);
            foreach (OpeningRecord o in OpeningStore.LoadAll(t, d))
            {
                WallMaster? host = masters.FirstOrDefault(x => x.Id == o.HostId);
                if (host == null || !WallBuilder.PointAtDist(host.Centerline, o.PosDist, out Point3d c, out _))
                    continue;
                m.Openings.Add(new OpeningInfo
                {
                    Id = o.Id,
                    Family = o.Family.ToLowerInvariant(),
                    TypeKey = o.TypeKey,
                    Width = o.Width,
                    WallId = o.HostId,
                    Center = c,
                });
            }

            foreach (RoomRecord r in RoomStore.LoadAll(t, d))
            {
                if (r.Boundary.Count < 3)
                    continue;
                string disp = !string.IsNullOrWhiteSpace(r.Name) ? r.Name : RoomTypes.Display(r.Type);
                if (string.IsNullOrWhiteSpace(disp)) disp = "room";
                m.Rooms.Add(new RoomInfo
                {
                    Id = r.Id,
                    Name = disp,
                    Type = r.Type,
                    AreaM2 = r.Area / 1e6,
                    Boundary = new List<Point3d>(r.Boundary),
                    Centroid = Centroid(r.Boundary),
                    Doors = r.Doors.Count,
                });
            }

            // NOD-only stair records (no plan block at all — rare) still count.
            foreach (StairRecord s in StairStore.LoadAll(t, d))
            {
                if (s.Path.Count == 0 || m.Stairs.Any(x => x.Id == s.Id))
                    continue;
                Vector3d run = s.Path.Count >= 2 && s.Path[0].DistanceTo(s.Path[1]) > 1
                    ? (s.Path[1] - s.Path[0]).GetNormal() : Vector3d.XAxis;
                m.Stairs.Add(new StairInfo
                {
                    Id = s.Id,
                    TypeKey = s.TypeKey,
                    Width = s.Width,
                    Height = s.Height,
                    Risers = s.Risers,
                    Riser = s.Riser,
                    Going = s.Going,
                    Flights = Math.Max(1, s.Path.Count - 1),
                    Path = new List<Point3d>(s.Path),
                    Centroid = Centroid(s.Path),
                    RunDir = run,
                });
            }

            foreach (ComponentRecord c in ComponentStore.LoadAll(t, d))
            {
                double w = 0, dep = 0;
                try
                {
                    // Real catalog footprint (the same one furnishing placed it with) — an
                    // unknown type stays 0×0 so clearance checks skip it, never invent a size.
                    if (TypeCatalog.Get(c.Family, c.TypeKey) is IComponentType ct)
                    {
                        w = ct.Footprint.Width * c.Scale;
                        dep = ct.Footprint.Depth * c.Scale;
                    }
                }
                catch { }
                m.Components.Add(new ComponentInfo
                {
                    Id = c.Id, Family = c.Family, TypeKey = c.TypeKey, Position = c.Position,
                    W = w, D = dep, Rotation = c.Rotation,
                });
            }
        }

        private static Point3d Centroid(IList<Point3d> pts)
        {
            double x = 0, y = 0;
            foreach (Point3d p in pts) { x += p.X; y += p.Y; }
            int n = Math.Max(1, pts.Count);
            return new Point3d(x / n, y / n, 0);
        }

        // ---- the chat-context hook (16A: replace the host-only summary on demand) ----

        /// <summary>When the user's message targets floor(s), read them and return their real
        /// summaries for the LLM context (appended after the host drawing summary). Empty string
        /// when no floor is referenced. Call on the UI thread (does DB work).</summary>
        public static string AugmentContext(string userText, ICollection<int>? skipLevels = null)
        {
            return MainThread.Invoke(() =>
            {
                Document? doc = Application.DocumentManager.MdiActiveDocument;
                if (doc == null)
                    return "";
                var sb = new StringBuilder();
                try
                {
                    using (doc.LockDocument())
                    using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        List<FloorTarget> targets = FromText(tr, doc.Database, userText);
                        if (skipLevels != null)   // @-mentions already attached these floors
                            targets = targets.Where(t => !skipLevels.Contains(t.Level)).ToList();
                        foreach (FloorTarget t in targets.Take(2))   // cap the context size
                        {
                            FloorModel m = Read(tr, doc.Database, t);
                            sb.AppendLine();
                            sb.AppendLine(m.Summary());
                        }
                        tr.Commit();
                    }
                }
                catch { /* context enrichment is best-effort */ }
                return sb.ToString();
            });
        }
    }
}
