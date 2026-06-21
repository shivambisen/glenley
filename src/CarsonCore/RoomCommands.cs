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
