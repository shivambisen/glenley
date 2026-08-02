#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(CarsonCore.RoomDetectCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Field fix — rooms from the WALL GRAPH, view-independently. The palette AI could draw a
    /// whole house of walls but had no deterministic way to turn them into rooms: create_room
    /// needs corners it would have to invent, and the interactive trace (RoomBuilder.Detect) is
    /// view-dependent — so plans ended up with zero rooms, which starves the circulation/
    /// adjacency engines and the field user saw "no corridors, no circulation space". This runs
    /// the SAME planar-face walk the Stage-22 ingest reader trusts (CenterlineNet: split at
    /// crossings/T-touches, interior CCW faces, loop inset by each edge's half wall width) over
    /// the CC wall MASTERS already in the database — no screen, no tracing, exact coordinates.
    /// Idempotent: loops already covered by a room are skipped, so re-running never duplicates.
    /// </summary>
    internal static class RoomDetect
    {
        private const double SnapMm = 25.0;            // CC junctions are healed exact; tiny snap
        private const double MinRoomAreaMm2 = 1.5e6;   // under 1.5 m² is a shaft/pocket, not a room
        private const double InsetClampMm = 1200.0;

        /// <summary>Corridor naming heuristic: a walkable-width, elongated loop reads as
        /// circulation space. It is a DEFAULT (stated in the room's name and the report), not an
        /// assertion — the user/AI can retype; typing corridors matters because the Stage-26/27
        /// engines key their corridor checks off the room type.</summary>
        private static bool CorridorShaped(IList<Point3d> boundary)
        {
            double minX = boundary.Min(p => p.X), maxX = boundary.Max(p => p.X);
            double minY = boundary.Min(p => p.Y), maxY = boundary.Max(p => p.Y);
            double a = Math.Min(maxX - minX, maxY - minY), b = Math.Max(maxX - minX, maxY - minY);
            return a >= 700 && a <= 2000 && b / Math.Max(1, a) >= 2.5;
        }

        /// <summary>A pointed-at loop can be legitimately tiny (a 1.2 m² WC cubicle — the field
        /// plan's toilet was 1.3 m²); only the blanket detect-everything pass uses the full
        /// room-size threshold.</summary>
        internal const double MinPointedLoopMm2 = 0.4e6;

        /// <summary>Every enclosed wall loop of at least <paramref name="minAreaMm2"/>, as
        /// ready-to-use room boundaries (the face polygon inset by each edge's half wall width).
        /// This is the single geometry source behind detect_rooms, <see cref="FaceAt"/> and the
        /// post-heal room refresh — pure data in, exact coordinates out, no view involved.</summary>
        internal static List<List<Point3d>> LoopBoundaries(Transaction tr, Database db,
            double minAreaMm2 = MinRoomAreaMm2)
            => LoopsWithAreas(tr, db, minAreaMm2).Select(l => l.Boundary).ToList();

        /// <summary>The loops with their FACE (centerline-loop) areas — the size measure every
        /// threshold here uses. The inset boundary is always smaller than its face (a 1.35 m²
        /// face insets to ~1.0 m²), so deciding create-vs-skip on the inset polygon would
        /// silently reclassify smallish rooms; callers that partition by size must use FaceMm2.</summary>
        internal static List<(List<Point3d> Boundary, double FaceMm2)> LoopsWithAreas(
            Transaction tr, Database db, double minAreaMm2)
        {
            var found = new List<(List<Point3d> Boundary, double FaceMm2)>();
            List<WallMaster> masters = WallBuilder.EnumerateMasters(tr, db);
            if (masters.Count == 0)
                return found;

            var raw = new List<CenterlineNet.Seg>();
            for (int wi = 0; wi < masters.Count; wi++)
            {
                List<Point3d> cl = masters[wi].Centerline;
                for (int i = 0; i + 1 < cl.Count; i++)
                    if (cl[i].DistanceTo(cl[i + 1]) > SnapMm)
                        raw.Add(new CenterlineNet.Seg { A = cl[i], B = cl[i + 1], Owner = wi });
            }
            CenterlineNet.Net net = CenterlineNet.Build(raw, SnapMm);
            CenterlineNet.WalkFaces(net);

            foreach (CenterlineNet.Face face in net.Faces.Where(f => f.Signed > minAreaMm2))
            {
                CenterlineNet.FacePolygon(net, face,
                    ei => net.Edges[ei].Owner >= 0 ? masters[net.Edges[ei].Owner].Width / 2.0 : 75.0,
                    out List<Point3d> poly, out List<double> halfW);
                if (poly.Count < 3)
                    continue;
                List<Point3d> inset = CenterlineNet.InsetLoop(poly, halfW, InsetClampMm);
                found.Add((inset.Count >= 3 ? inset : poly, face.Signed));
            }
            return found;
        }

        /// <summary>The enclosed wall loop CONTAINING a point — the deterministic replacement for
        /// Editor.TraceBoundary in every AI-reachable path. A failed TraceBoundary pops AutoCAD's
        /// modal "Boundary Definition Error" dialog (once per attempt, twice with the zoom-retry),
        /// which the field user hit over and over while the agent worked; the wall-graph walk
        /// yields the same loop from the stored centerlines with no view and no dialog. Returns
        /// the inset room boundary, or null when no wall loop encloses the point — the caller
        /// returns its teach-the-fix error instead of tracing. Pointed-at loops accept far
        /// smaller areas than the detect-all pass: the user aiming inside a 1.3 m² WC cubicle
        /// IS the evidence it's a room (the field toilet was refused by the blanket
        /// threshold).</summary>
        internal static List<Point3d>? FaceAt(Transaction tr, Database db, Point3d pt)
            => LoopBoundaries(tr, db, MinPointedLoopMm2).FirstOrDefault(b => RoomGeometry.Contains(b, pt));

        /// <summary>Detect every enclosed wall loop with no room yet and create the rooms
        /// (record + boundary + tag + boundary doors). Returns the honest report: created /
        /// already-covered counts, per-room lines, and the teach-the-next-step tail.</summary>
        internal static string Run(Transaction tr, Database db)
        {
            if (WallBuilder.EnumerateMasters(tr, db).Count == 0)
                return "error: no CC walls in this drawing — draw the wall layout first (draw_wall), " +
                       "then detect_rooms turns its enclosed loops into rooms";

            List<RoomRecord> existing = RoomStore.LoadAll(tr, db);
            int made = 0, covered = 0, corridors = 0;
            var lines = new List<string>();
            var skipped = new List<string>();
            // Walk every loop down to the pointed threshold so the under-1.5 m² ones can be
            // REPORTED instead of silently dropped: the field plan's two ~1.1 m² toilets simply
            // never appeared and the model was left guessing why 5 of 7 rooms existed.
            foreach ((List<Point3d> boundary, double faceMm2) in LoopsWithAreas(tr, db, MinPointedLoopMm2))
            {
                Point3d cen = RoomGeometry.Centroid(boundary);

                // A loop already represented by a room (either contains the other's centroid) is
                // left alone — re-running after more walls only fills the NEW loops.
                if (existing.Any(x => x.Boundary.Count >= 3
                        && (RoomGeometry.Contains(x.Boundary, cen)
                            || RoomGeometry.Contains(boundary, RoomGeometry.Centroid(x.Boundary)))))
                {
                    covered++;
                    continue;
                }
                if (faceMm2 < MinRoomAreaMm2)
                {
                    skipped.Add($"{RoomGeometry.Area(boundary) / 1e6:0.0} m2 at ({cen.X:0},{cen.Y:0})");
                    continue;
                }

                bool corridor = CorridorShaped(boundary);
                if (corridor)
                    corridors++;
                var rec = new RoomRecord
                {
                    Id = Guid.NewGuid(),
                    Name = corridor ? $"Corridor {corridors}" : $"Room {existing.Count + made + 1}",
                    Type = corridor ? "corridor" : "",
                    Seed = cen,
                    Boundary = boundary,
                    TagLoc = cen,
                    HasTag = false,
                };
                rec.Doors = RoomBuilder.FindBoundaryDoors(tr, db, boundary);
                RoomStore.Save(tr, db, rec);
                RoomBuilder.Draw(tr, db, rec);
                made++;
                lines.Add($"  '{rec.Name}'{(corridor ? " (corridor-shaped — retype if wrong)" : "")}: " +
                          $"{rec.Area / 1e6:0.0} m2, {rec.Doors.Count} door(s), centre ({cen.X:0},{cen.Y:0})");
            }

            // Never silent: an under-threshold loop is exactly where the model would otherwise
            // guess ("why did only 5 of my 7 rooms appear?") — name each one and teach the fix.
            string skippedNote = skipped.Count == 0 ? "" :
                $"\n{skipped.Count} enclosed loop(s) under 1.5 m2 were NOT made into rooms (WC/shaft-" +
                "sized pockets): " + string.Join("; ", skipped) + " — for each that IS a room " +
                "(a small toilet), call create_room with x,y at its centre.";

            if (made == 0)
                return (covered > 0
                    ? $"nothing to do: all {covered} enclosed loop(s) of room size already have rooms — " +
                      "detect_rooms is idempotent. To reshape a room, delete it (delete_objects " +
                      "kind=room) and re-detect."
                    : "error: the walls enclose no loop of at least 1.5 m2 — the layout is not closed. " +
                      "Check the wall endpoints meet (read_drawing lists the centerlines), close the gaps " +
                      "with draw_wall/edit_wall, then re-run detect_rooms.") + skippedNote;

            var sb = new StringBuilder();
            sb.AppendLine($"{made} room(s) created from the walls' enclosed loops" +
                          (covered > 0 ? $" ({covered} loop(s) already had rooms)" : "") + ":");
            foreach (string l in lines)
                sb.AppendLine(l);
            sb.Append("Names/types are defaults — set real ones per room with create_room (same corners, " +
                      "name/room_type) or ask the user; corridor typing feeds the circulation checks. " +
                      "Next: add_door for missing doors, then analyze_circulation to verify reachability." +
                      skippedNote);
            return sb.ToString();
        }
    }

    /// <summary>CCDETECTROOMS — create rooms from the active drawing's enclosed wall loops (the
    /// command form of the detect_rooms tool; works headless, no zoom dependency).</summary>
    public class RoomDetectCommands
    {
        [CommandMethod("CCDETECTROOMS")]
        public void CcDetectRooms()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            string msg = Txn.Run((tr, db) => RoomDetect.Run(tr, db));
            ed.WriteMessage("\n" + msg + "\n");
        }
    }
}
