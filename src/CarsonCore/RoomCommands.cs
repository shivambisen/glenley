using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.RoomCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Rooms: CCROOM detects the closed wall loop around a picked point and creates a Room (boundary
    /// + name/type + boundary doors); CCAREA tags a room with its name/type + area. Rooms re-trace
    /// and re-tag automatically when a bounding wall moves (via the heal cycle).
    /// </summary>
    public class RoomCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        [CommandMethod("CCROOM")]
        public void CcRoom()
        {
            Editor ed = Doc.Editor;

            PromptPointResult pp = ed.GetPoint("\nPick a point inside the room: ");
            if (pp.Status != PromptStatus.OK)
                return;

            // Trace the enclosing wall loop (outside any transaction).
            List<Point3d> boundary = RoomBuilder.Detect(ed, pp.Value);
            if (boundary == null || boundary.Count < 3)
            {
                ed.WriteMessage("\nNo enclosed area found there — the walls may not form a closed loop.");
                return;
            }

            string type = PromptType(ed);
            PromptResult nameR = ed.GetString("\nRoom name (Enter to skip): ");
            string name = nameR.Status == PromptStatus.OK ? (nameR.StringResult ?? "").Trim() : "";

            var rec = new RoomRecord
            {
                Id = Guid.NewGuid(),
                Seed = pp.Value,
                Boundary = boundary,
                Type = type,
                Name = name,
                TagLoc = RoomGeometry.Centroid(boundary),
                HasTag = false,
            };

            // Stage 13: a room traced over a floor XREF belongs to the floor FILE — its record and
            // boundary are written there (shifted to file coordinates) so furnishing, schedules and
            // sections all find it where the walls live. The watcher reloads the xref to show it.
            ProjectEdit.FloorHit hit = null;
            Txn.Run((tr, db) => hit = ProjectEdit.HitTest(tr, db, pp.Value));
            if (hit != null)
            {
                rec.Seed = pp.Value - hit.Offset;
                var fileB = new List<Point3d>(boundary.Count);
                foreach (Point3d p in boundary) fileB.Add(p - hit.Offset);
                bool ok = ProjectEdit.EditFloor(hit.AbsPath, (t, d) =>
                {
                    rec.Boundary = RoomBuilder.RectifyAtOpenings(t, d, fileB);
                    rec.TagLoc = RoomGeometry.Centroid(rec.Boundary);
                    rec.Doors = RoomBuilder.FindBoundaryDoors(t, d, rec.Boundary);
                    RoomStore.Save(t, d, rec);
                    RoomBuilder.Draw(t, d, rec);
                });
                ed.WriteMessage(ok
                    ? $"\nRoom created in {hit.File}: {rec.Area / 1.0e6:0.00} m², {rec.Doors.Count} boundary " +
                      "opening(s) — the xref reloads automatically. CCFURNISH/CCAREA find it right here."
                    : $"\nRoom creation in {hit.File} failed.");
                return;
            }

            Txn.Run((tr, db) =>
            {
                rec.Boundary = RoomBuilder.RectifyAtOpenings(tr, db, boundary);   // straighten door detours
                rec.TagLoc = RoomGeometry.Centroid(rec.Boundary);
                rec.Doors = RoomBuilder.FindBoundaryDoors(tr, db, rec.Boundary);
                RoomStore.Save(tr, db, rec);
                RoomBuilder.Draw(tr, db, rec);
            });
            WallReactor.Start();
            ed.WriteMessage($"\nRoom created: {rec.Area / 1.0e6:0.00} m², {rec.Doors.Count} boundary opening(s)." +
                            " Run CCAREA to tag it.");
        }

        [CommandMethod("CCAREA")]
        public void CcArea()
        {
            Editor ed = Doc.Editor;
            PromptPointResult pp = ed.GetPoint("\nPick a point inside a room to tag: ");
            if (pp.Status != PromptStatus.OK)
                return;

            double area = 0;
            bool found = false;
            Txn.Run((tr, db) =>
            {
                List<RoomRecord> rooms = RoomStore.LoadAll(tr, db);
                RoomRecord hit = rooms.FirstOrDefault(r => RoomGeometry.Contains(r.Boundary, pp.Value));
                if (hit == null)
                    return;
                hit.HasTag = true;
                hit.TagLoc = RoomGeometry.Centroid(hit.Boundary);
                RoomStore.Save(tr, db, hit);
                RoomBuilder.Draw(tr, db, hit); // redraws boundary + (now) the tag
                area = hit.Area;
                found = true;
            });

            // Stage 13: the pick may be over a floor XREF whose room lives in the floor file.
            if (!found && FindFloorRoom(pp.Value, out ProjectEdit.FloorHit fh, out Point3d filePick))
            {
                bool ok = ProjectEdit.EditFloor(fh.AbsPath, (t, d) =>
                {
                    RoomRecord hit = RoomStore.LoadAll(t, d).FirstOrDefault(r => RoomGeometry.Contains(r.Boundary, filePick));
                    if (hit == null) throw new InvalidOperationException("room not found in the floor file");
                    hit.HasTag = true;
                    hit.TagLoc = RoomGeometry.Centroid(hit.Boundary);
                    RoomStore.Save(t, d, hit);
                    RoomBuilder.Draw(t, d, hit);
                    area = hit.Area;
                });
                if (ok)
                {
                    ed.WriteMessage($"\nArea tag in {fh.File}: {area / 1.0e6:0.00} m² — the xref reloads automatically.");
                    return;
                }
            }

            ed.WriteMessage(found
                ? $"\nArea tag: {area / 1.0e6:0.00} m²."
                : "\nNo room there. Run CCROOM on the space first.");
        }

        [CommandMethod("CCROOMTYPE")]
        public void CcRoomType()
        {
            Editor ed = Doc.Editor;
            PromptPointResult pp = ed.GetPoint("\nPick a point inside the room to type: ");
            if (pp.Status != PromptStatus.OK)
                return;

            // Find the room — in THIS drawing, or (Stage 13) in the floor file whose xref the pick
            // sits over. The prompts run outside any file session; only the save routes.
            RoomRecord room = null;
            Txn.Run((tr, db) =>
                room = RoomStore.LoadAll(tr, db).FirstOrDefault(r => RoomGeometry.Contains(r.Boundary, pp.Value)));
            ProjectEdit.FloorHit fh = null;
            Point3d filePick = pp.Value;
            if (room == null && FindFloorRoom(pp.Value, out fh, out filePick))
                ProjectEdit.ReadFloor(fh.AbsPath, (t, d) =>
                    room = RoomStore.LoadAll(t, d).FirstOrDefault(r => RoomGeometry.Contains(r.Boundary, filePick)));
            if (room == null)
            {
                ed.WriteMessage("\nNo room there. Run CCROOM on the space first.");
                return;
            }

            ed.WriteMessage($"\nCurrent: {(string.IsNullOrEmpty(room.Building) ? "—" : RoomTaxonomy.BuildingDisplay(room.Building))}" +
                            $" / {(string.IsNullOrEmpty(room.Type) ? "—" : RoomTaxonomy.Display(room.Type))}");

            string building = PromptBuilding(ed, room.Building);
            if (building == null)
                return;
            string type = PromptTaxonomyType(ed, building);
            if (type == null)
                return;

            room.Building = building;
            room.Type = type;
            bool saved;
            if (fh != null && !RoomGeometry.Contains(room.Boundary, pp.Value))
            {
                saved = ProjectEdit.EditFloor(fh.AbsPath, (t, d) =>
                {
                    RoomStore.Save(t, d, room);
                    RoomBuilder.Draw(t, d, room);
                });
                if (saved) ed.WriteMessage($"\n(saved into {fh.File} — the xref reloads automatically)");
            }
            else
            {
                Txn.Run((tr, db) =>
                {
                    RoomStore.Save(tr, db, room);
                    RoomBuilder.Draw(tr, db, room); // refresh the tag with the new type
                });
                saved = true;
            }
            if (saved)
                ed.WriteMessage("\nRoom type set." + (FurnishingTemplates.Has(type)
                    ? "\n" + FurnishingTemplates.Describe(type)
                    : $"\n{RoomTaxonomy.Display(type)}: no furnishing template (engine leaves it empty for now)."));
        }

        [CommandMethod("CCTEMPLATE")]
        public void CcTemplate()
        {
            Editor ed = Doc.Editor;
            PromptResult r = ed.GetString("\nRoom type to dump (Enter = list all templates): ");
            if (r.Status != PromptStatus.OK)
                return;
            string key = (r.StringResult ?? "").Trim();

            if (string.IsNullOrEmpty(key))
            {
                ed.WriteMessage($"\n{FurnishingTemplates.RoomTypes.Count()} furnishing templates:");
                foreach (string rt in FurnishingTemplates.RoomTypes.OrderBy(x => x))
                {
                    FurnishingTemplate t = FurnishingTemplates.For(rt);
                    ed.WriteMessage($"\n  {rt} ({t.Strategy}, {t.Items.Count} item(s))");
                }
                List<(string RoomType, string Role)> bad = FurnishingTemplates.Validate();
                ed.WriteMessage(bad.Count == 0
                    ? "\nAll template components resolve to catalog entries. ✓"
                    : "\nMISSING components: " + string.Join(", ", bad.Select(b => $"{b.RoomType}:{b.Role}")));
                return;
            }
            ed.WriteMessage("\n" + FurnishingTemplates.Describe(key));
        }

        /// <summary>Building-type chooser. Returns key, or null on cancel.</summary>
        private static string PromptBuilding(Editor ed, string current)
        {
            var pko = new PromptKeywordOptions("\nBuilding type: ");
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (BuildingType b in RoomTaxonomy.Buildings)
            {
                string kw = Keyword(b.Key);
                map[kw] = b.Key;
                pko.Keywords.Add(kw);
            }
            pko.Keywords.Default = map.FirstOrDefault(kv => kv.Value == current).Key ?? Keyword(RoomTaxonomy.Buildings[0].Key);
            PromptResult r = ed.GetKeywords(pko);
            return r.Status == PromptStatus.OK && map.TryGetValue(r.StringResult, out string k) ? k : null;
        }

        /// <summary>Room-type chooser within a building (own types + common spaces). Null on cancel.</summary>
        private static string PromptTaxonomyType(Editor ed, string building)
        {
            var pko = new PromptKeywordOptions("\nRoom type: ");
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rt in RoomTaxonomy.RoomTypesFor(building))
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

        /// <summary>The floor xref under the pick + the pick translated to file coordinates —
        /// for routing room reads/edits into the floor file (Stage 13).</summary>
        private static bool FindFloorRoom(Point3d pick, out ProjectEdit.FloorHit hit, out Point3d filePick)
        {
            ProjectEdit.FloorHit h = null;
            Txn.Run((tr, db) => h = ProjectEdit.HitTest(tr, db, pick));
            hit = h;
            filePick = h == null ? pick : pick - h.Offset;
            return h != null;
        }

        /// <summary>Optional room-type chooser (stub taxonomy + None).</summary>
        private static string PromptType(Editor ed)
        {
            var pko = new PromptKeywordOptions("\nRoom type: ") { AllowNone = true };
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach ((string key, string disp) in RoomTypes.Stub)
            {
                string kw = Keyword(disp);
                if (map.ContainsKey(kw)) kw += map.Count.ToString();
                map[kw] = key;
                pko.Keywords.Add(kw);
            }
            pko.Keywords.Add("None");
            pko.Keywords.Default = "None";
            PromptResult r = ed.GetKeywords(pko);
            if (r.Status != PromptStatus.OK || r.StringResult == "None")
                return "";
            return map.TryGetValue(r.StringResult, out string k) ? k : "";
        }

        private static string Keyword(string display)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char c in display)
                if (char.IsLetterOrDigit(c))
                    sb.Append(c);
            return sb.Length == 0 ? "T" : sb.ToString();
        }
    }
}
