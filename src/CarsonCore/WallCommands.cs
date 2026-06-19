using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.WallCommands))]

namespace CarsonCore
{
    /// <summary>Wall drawing + inspection commands.</summary>
    public class WallCommands
    {
        /// <summary>
        /// CCWALL: prompt for width + a polyline-style series of points and draw a continuous
        /// double-line wall. Options (typed at the start-point prompt): Width (presets + free),
        /// Exterior / Interior (layer role), Axis (draw centerline), Hatch (solid fill).
        /// </summary>
        [CommandMethod("CCWALL")]
        public void CcWall()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;

            double width = Config.WallWidthPresets.Length > 0
                ? Config.WallWidthPresets[0]
                : Config.DefaultWallWidth;
            string role = "EXT-WALLS";
            bool drawAxis = false;
            bool fill = false;

            var pts = new List<Point3d>();

            // ---- First point (with option keywords) ----
            while (true)
            {
                var ppo = new PromptPointOptions(
                    $"\nWall start point or [Width/Exterior/Interior/Axis/Hatch] " +
                    $"(w={width:0.#}, {role}, axis={(drawAxis ? "on" : "off")}, hatch={(fill ? "on" : "off")}): ");
                ppo.Keywords.Add("Width");
                ppo.Keywords.Add("Exterior");
                ppo.Keywords.Add("Interior");
                ppo.Keywords.Add("Axis");
                ppo.Keywords.Add("Hatch");

                PromptPointResult r = ed.GetPoint(ppo);
                if (r.Status == PromptStatus.Keyword)
                {
                    switch (r.StringResult)
                    {
                        case "Width":
                            width = PromptWidth(ed, width);
                            break;
                        case "Exterior":
                            role = "EXT-WALLS";
                            if (Math.Abs(width - 150.0) < 1e-6) width = 200.0;
                            break;
                        case "Interior":
                            role = "INT-WALLS";
                            if (Math.Abs(width - 200.0) < 1e-6) width = 150.0;
                            break;
                        case "Axis":
                            drawAxis = !drawAxis;
                            break;
                        case "Hatch":
                            fill = !fill;
                            break;
                    }
                    continue;
                }
                if (r.Status != PromptStatus.OK)
                    return; // cancelled
                pts.Add(r.Value);
                break;
            }

            // ---- Subsequent points (Enter to finish) ----
            while (true)
            {
                var ppo = new PromptPointOptions("\nNext point or [Undo] (Enter to finish): ")
                {
                    AllowNone = true,
                    UseBasePoint = true,
                    BasePoint = pts[pts.Count - 1],
                };
                ppo.Keywords.Add("Undo");

                PromptPointResult r = ed.GetPoint(ppo);
                if (r.Status == PromptStatus.Keyword)
                {
                    if (r.StringResult == "Undo")
                    {
                        if (pts.Count > 1) pts.RemoveAt(pts.Count - 1);
                        else ed.WriteMessage("\nNothing to undo.");
                    }
                    continue;
                }
                if (r.Status == PromptStatus.None)
                    break; // Enter finishes the chain
                if (r.Status != PromptStatus.OK)
                    return; // cancelled

                pts.Add(r.Value);
            }

            if (pts.Count < 2)
            {
                ed.WriteMessage("\nNeed at least two points; no wall drawn.");
                return;
            }

            Guid id = Guid.Empty;
            Txn.Run((tr, db) => id = WallBuilder.DrawWall(tr, db, pts, width, role, drawAxis, fill));

            ed.WriteMessage(
                $"\nWall {id:N} drawn: {pts.Count} points, width {width:0.#}, {role}" +
                $"{(drawAxis ? " +axis" : string.Empty)}{(fill ? " +fill" : string.Empty)}.");
        }

        /// <summary>
        /// CCWALLINFO: pick a wall and print its stored width + centerline, proving the XData
        /// round-trips. Resolves via back-reference if a secondary entity is picked.
        /// </summary>
        [CommandMethod("CCWALLINFO")]
        public void CcWallInfo()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;

            var peo = new PromptEntityOptions("\nSelect a wall: ");
            peo.SetRejectMessage("\nMust be an entity.");
            peo.AllowNone = false;
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK)
                return;

            Txn.Run((tr, db) =>
            {
                var ent = (Entity)tr.GetObject(per.ObjectId, OpenMode.ForRead);
                WallData wd = WallData.Resolve(tr, db, ent);
                if (wd == null)
                {
                    if (WallData.TryReadNetIds(ent, out List<Guid> ids) && ids.Count > 0)
                    {
                        ed.WriteMessage($"\nHealed wall network: {ids.Count} member wall(s).");
                        foreach (Guid mid in ids)
                        {
                            WallData m = WallStore.Load(tr, db, mid);
                            if (m != null)
                                ed.WriteMessage(
                                    $"\n  - {m.Id:N}  {m.Role}  width {m.Width:0.###}  ({m.Centerline.Count} pts)");
                        }
                        return;
                    }
                    ed.WriteMessage("\nNot a Carson wall (no CARSON_WALL XData).");
                    return;
                }

                ed.WriteMessage($"\nWall id   : {wd.Id:N}");
                ed.WriteMessage($"\n  role    : {wd.Role}");
                ed.WriteMessage($"\n  width   : {wd.Width:0.###}");
                ed.WriteMessage($"\n  axis    : {(wd.HasAxis ? "yes" : "no")}");
                ed.WriteMessage($"\n  fill    : {(wd.HasFill ? "yes" : "no")}");
                ed.WriteMessage($"\n  centerline ({wd.Centerline.Count} pts):");
                foreach (Point3d p in wd.Centerline)
                    ed.WriteMessage($"\n    ({p.X:0.###}, {p.Y:0.###})");
            });
        }

        /// <summary>
        /// CCWALLEXPLODE: convert selected wall(s) from the smart closed-polyline form into
        /// plain Line entities on the same layer. This DROPS the wall data model (XData): the
        /// result is dumb linework that can no longer be healed, queried (CCWALLINFO) or edited
        /// as a wall. Opt-in, one-way — use only when you need raw lines (export / hand editing).
        /// The wall's centerline and fill (if any) are left as-is.
        /// </summary>
        [CommandMethod("CCWALLEXPLODE")]
        public void CcWallExplode()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;

            var pso = new PromptSelectionOptions
            {
                MessageForAdding = "\nSelect wall(s) to convert to plain lines: ",
            };
            PromptSelectionResult psr = ed.GetSelection(pso);
            if (psr.Status != PromptStatus.OK)
                return;

            int converted = 0;
            Txn.Run((tr, db) =>
            {
                foreach (SelectedObject so in psr.Value)
                {
                    if (so == null)
                        continue;
                    if (!(tr.GetObject(so.ObjectId, OpenMode.ForRead) is Entity ent))
                        continue;
                    // Convert wall outlines and healed networks; skip everything else.
                    if (!WallData.IsWallGeometry(ent))
                        continue;

                    // Records to drop so a later CCHEAL won't resurrect the exploded walls.
                    var ids = new List<Guid>();
                    WallData full = WallData.TryReadFull(ent);
                    if (full != null)
                        ids.Add(full.Id);
                    else if (WallData.TryReadNetIds(ent, out List<Guid> netIds))
                        ids.AddRange(netIds);

                    var pieces = new DBObjectCollection();
                    ent.Explode(pieces);
                    foreach (DBObject obj in pieces)
                    {
                        if (obj is Entity piece)
                        {
                            piece.SetPropertiesFrom(ent); // keep layer / color
                            Txn.AppendToModelSpace(tr, db, piece);
                        }
                    }

                    ent.UpgradeOpen();
                    ent.Erase();
                    foreach (Guid id in ids)
                        WallStore.Remove(tr, db, id);
                    converted++;
                }
            });

            ed.WriteMessage(converted > 0
                ? $"\nConverted {converted} wall(s) to plain lines (wall data removed)."
                : "\nNo Carson walls in the selection.");
        }

        /// <summary>Prompt for a wall width: a free value or one of the preset keywords.</summary>
        private static double PromptWidth(Editor ed, double current)
        {
            var pdo = new PromptDoubleOptions($"\nWall width <{current:0.#}>: ")
            {
                DefaultValue = current,
                UseDefaultValue = true,
                AllowNegative = false,
                AllowZero = false,
            };
            foreach (double preset in Config.WallWidthPresets)
                pdo.Keywords.Add("P" + (int)preset);

            PromptDoubleResult r = ed.GetDouble(pdo);
            if (r.Status == PromptStatus.Keyword)
            {
                if (double.TryParse(r.StringResult.TrimStart('P'), out double preset))
                    return preset;
                return current;
            }
            return r.Status == PromptStatus.OK ? r.Value : current;
        }
    }
}
