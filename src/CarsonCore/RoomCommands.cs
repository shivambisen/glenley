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

            Txn.Run((tr, db) =>
            {
                rec.Doors = RoomBuilder.FindBoundaryDoors(tr, db, boundary);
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

            // Find the room (resolve + apply inside one transaction).
            string summary = null;
            Txn.Run((tr, db) =>
            {
                List<RoomRecord> rooms = RoomStore.LoadAll(tr, db);
                RoomRecord hit = rooms.FirstOrDefault(r => RoomGeometry.Contains(r.Boundary, pp.Value));
                if (hit == null)
                    return;

                ed.WriteMessage($"\nCurrent: {(string.IsNullOrEmpty(hit.Building) ? "—" : RoomTaxonomy.BuildingDisplay(hit.Building))}" +
                                $" / {(string.IsNullOrEmpty(hit.Type) ? "—" : RoomTaxonomy.Display(hit.Type))}");

                string building = PromptBuilding(ed, hit.Building);
                if (building == null)
                {
                    summary = "cancelled";
                    return;
                }
                string type = PromptTaxonomyType(ed, building);
                if (type == null)
                {
                    summary = "cancelled";
                    return;
                }

                hit.Building = building;
                hit.Type = type;
                RoomStore.Save(tr, db, hit);
                RoomBuilder.Draw(tr, db, hit); // refresh the tag with the new type
                summary = FurnishingTemplates.Has(type)
                    ? "\n" + FurnishingTemplates.Describe(type)
                    : $"\n{RoomTaxonomy.Display(type)}: no furnishing template (engine leaves it empty for now).";
            });

            if (summary == null)
                ed.WriteMessage("\nNo room there. Run CCROOM on the space first.");
            else if (summary != "cancelled")
                ed.WriteMessage("\nRoom type set." + summary);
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
