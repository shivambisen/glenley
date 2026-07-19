using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.WallCommands))]

namespace CarsonCore
{
    /// <summary>Wall drawing, inspection, healing and explode commands.</summary>
    public class WallCommands
    {
        /// <summary>
        /// CCWALL: draw a wall. You pick a polyline-style centerline; that centerline is the
        /// editable master (on the CENTERLINE layer) and the double-line faces are generated
        /// from it by healing. Options at the start prompt: Width (presets + free), Exterior /
        /// Interior (role), Hatch (record a poché flag). Enter finishes the chain.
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
            bool fill = false;

            var pts = new List<Point3d>();

            // Live preview of the committed segments so the chain is visible while picking.
            TransientManager tm = TransientManager.CurrentTransientManager;
            var vp = new IntegerCollection();
            var preview = new List<Line>();

            void AddPreview(Point3d a, Point3d b)
            {
                var ln = new Line(a, b) { ColorIndex = 3 }; // green
                tm.AddTransient(ln, TransientDrawingMode.DirectShortTerm, 128, vp);
                preview.Add(ln);
            }
            void DropLastPreview()
            {
                if (preview.Count == 0) return;
                Line ln = preview[preview.Count - 1];
                preview.RemoveAt(preview.Count - 1);
                tm.EraseTransient(ln, vp);
                ln.Dispose();
            }
            void ClearPreview()
            {
                foreach (Line ln in preview) { tm.EraseTransient(ln, vp); ln.Dispose(); }
                preview.Clear();
            }

            try
            {
                // First point (with option keywords).
                while (true)
                {
                    var ppo = new PromptPointOptions(
                        $"\nWall start point or [Width/Exterior/Interior/Hatch] " +
                        $"(w={width:0.#}, {role}, hatch={(fill ? "on" : "off")}): ");
                    ppo.Keywords.Add("Width");
                    ppo.Keywords.Add("Exterior");
                    ppo.Keywords.Add("Interior");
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
                            case "Hatch":
                                fill = !fill;
                                break;
                        }
                        continue;
                    }
                    if (r.Status != PromptStatus.OK)
                        return;
                    pts.Add(r.Value);
                    break;
                }

                // Subsequent points (Enter finishes).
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
                            if (pts.Count > 1) { pts.RemoveAt(pts.Count - 1); DropLastPreview(); }
                            else ed.WriteMessage("\nNothing to undo.");
                        }
                        continue;
                    }
                    if (r.Status == PromptStatus.None)
                        break;
                    if (r.Status != PromptStatus.OK)
                        return;
                    pts.Add(r.Value);
                    AddPreview(pts[pts.Count - 2], pts[pts.Count - 1]);
                }

                if (pts.Count < 2)
                {
                    ed.WriteMessage("\nNeed at least two points; no wall drawn.");
                    return;
                }

                // Stage 13: points picked over a floor XREF draw the wall INTO that floor's file
                // (translated to the file's coordinates, healed there, saved); the ProjectWatcher
                // then reloads the xref so the wall appears right here in the host.
                ProjectEdit.FloorHit hit = null;
                Txn.Run((tr, db) => hit = ProjectEdit.HitTest(tr, db, pts[0]));
                if (hit != null)
                {
                    var filePts = new List<Point3d>(pts.Count);
                    foreach (Point3d p in pts) filePts.Add(p - hit.Offset);
                    Guid fid = Guid.Empty;
                    bool ok = ProjectEdit.EditFloor(hit.AbsPath, (t, d) =>
                    {
                        fid = WallBuilder.CreateAxis(t, d, filePts, width, role, fill);
                        WallHealer.HealAll(t, d);
                        RoomBuilder.RefreshDb(t, d);   // the floor's rooms follow its walls
                    });
                    if (ok)
                        ed.WriteMessage($"\nWall {fid:N} drawn into {hit.File} ({role}, w {width:0.#}) — " +
                                        "the xref reloads automatically (CCWATCH).");
                    return;
                }

                Guid id = Guid.Empty;
                WallReactor.Suspend();
                try { Txn.Run((tr, db) => id = WallBuilder.CreateAxis(tr, db, pts, width, role, fill)); }
                finally { WallReactor.Resume(); }

                WallHealer.Heal();   // generate the clean faces
                WallReactor.Start(); // keep them clean while editing

                ed.WriteMessage(
                    $"\nWall {id:N} drawn: {pts.Count} points, width {width:0.#}, {role}" +
                    $"{(fill ? " +hatch" : string.Empty)}.");
            }
            finally
            {
                ClearPreview();
            }
        }

        /// <summary>CCWALLHEAL: force a re-clean of every wall (manual fallback + test hook).</summary>
        [CommandMethod("CCWALLHEAL")]
        public void CcWallHeal()
        {
            WallHealer.Heal();
            Application.DocumentManager.MdiActiveDocument.Editor.WriteMessage("\nWalls re-healed.");
        }

        /// <summary>CCWALLINFO: pick a wall axis / column and print its stored data.</summary>
        [CommandMethod("CCWALLINFO")]
        public void CcWallInfo()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;

            var peo = new PromptEntityOptions("\nSelect a wall centerline or column: ");
            peo.SetRejectMessage("\nMust be an entity.");
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK)
                return;

            Txn.Run((tr, db) =>
            {
                var ent = (Entity)tr.GetObject(per.ObjectId, OpenMode.ForRead);
                switch (WallXData.Marker(ent))
                {
                    case WallXData.AxisMarker:
                        WallXData.ReadAxis(ent, out Guid id, out string role, out double width, out bool fill);
                        List<Point3d> cl = WallXData.ReadCenterline(ent);
                        ed.WriteMessage($"\nWall id   : {id:N}");
                        ed.WriteMessage($"\n  role    : {role}");
                        ed.WriteMessage($"\n  width   : {width:0.###}");
                        ed.WriteMessage($"\n  hatch   : {(fill ? "yes" : "no")}");
                        ed.WriteMessage($"\n  centerline ({cl.Count} pts):");
                        foreach (Point3d p in cl)
                            ed.WriteMessage($"\n    ({p.X:0.###}, {p.Y:0.###})");
                        break;

                    case WallXData.ColMarker:
                        WallXData.ReadCol(ent, out Guid cid, out string shape, out double a, out double b, out bool poche);
                        ed.WriteMessage($"\nColumn id : {cid:N}");
                        ed.WriteMessage($"\n  shape   : {shape}");
                        ed.WriteMessage(shape == "Round"
                            ? $"\n  diameter: {a:0.###}"
                            : $"\n  size    : {a:0.###} × {b:0.###}");
                        ed.WriteMessage($"\n  poché   : {(poche ? "yes" : "no")}");
                        break;

                    case WallXData.FaceMarker:
                        ed.WriteMessage("\nThis is a derived wall face. Select the wall's centerline " +
                                        "(dash-dot axis) for its data.");
                        break;

                    default:
                        ed.WriteMessage("\nNot a Glenley wall or column.");
                        break;
                }
            });
        }

        /// <summary>
        /// CCWALLEXPLODE: strip the Glenley data from the selected entities so they become plain,
        /// non-reactive geometry (axes stay as plain polylines, faces as plain lines). Opt-in,
        /// one-way. Select with a window to bake whole walls.
        /// </summary>
        [CommandMethod("CCWALLEXPLODE")]
        public void CcWallExplode()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;

            var pso = new PromptSelectionOptions
            {
                MessageForAdding = "\nSelect wall/column geometry to convert to plain entities: ",
            };
            PromptSelectionResult psr = ed.GetSelection(pso);
            if (psr.Status != PromptStatus.OK)
                return;

            int stripped = 0;
            WallReactor.Suspend();
            try
            {
                Txn.Run((tr, db) =>
                {
                    foreach (SelectedObject so in psr.Value)
                    {
                        if (so == null)
                            continue;
                        if (!(tr.GetObject(so.ObjectId, OpenMode.ForWrite) is Entity ent))
                            continue;
                        if (!WallXData.IsOurs(ent))
                            continue;
                        WallXData.Strip(ent);
                        stripped++;
                    }
                });
            }
            finally
            {
                WallReactor.Resume();
            }

            ed.WriteMessage(stripped > 0
                ? $"\nConverted {stripped} entity(ies) to plain geometry (Glenley data removed)."
                : "\nNo Glenley geometry in the selection.");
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
