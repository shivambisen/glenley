#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    /// <summary>
    /// Stage 14: the short, always-current "what's in this drawing" context block sent with each
    /// chat turn — levels, project floors, Glenley object counts (by XData marker) and raw entity
    /// counts by type/layer. Read-only, one model-space pass, gathered under a document lock on
    /// the AutoCAD main thread (marshal through <see cref="MainThread"/> when off it). It rides
    /// AFTER the cached system prompt, so a changed drawing never busts the prompt cache.
    /// </summary>
    internal static class DrawingSummary
    {
        private const int TopN = 12;

        public static string Build()
        {
            return MainThread.Invoke(() =>
            {
                Document? doc = Application.DocumentManager.MdiActiveDocument;
                if (doc == null)
                    return "No drawing is open.";

                var sb = new StringBuilder();
                sb.AppendLine("CURRENT DRAWING (live summary, read-only):");
                // An unsaved drawing reports its TEMPLATE as the file name (acadiso.dwt) with
                // nothing marking it unsaved — the field session chased "please save" loops for
                // several turns because neither the model nor the user could see the state.
                sb.AppendLine("file: " + SafeName(doc)
                    + (ProjectModel.IsSavedDwg(doc.Database) ? "" :
                       "  [UNSAVED — still running on its template. setup_project/export_sheets " +
                       "need a real saved .dwg: ask the user to File > Save As, then re-read to " +
                       "confirm the file name changed]"));

                using (doc.LockDocument())
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    AppendProject(sb, tr, doc.Database);
                    AppendLevels(sb, tr, doc.Database);
                    AppendCounts(sb, tr, doc.Database);
                    AppendHostPlan(sb, tr, doc.Database);
                    tr.Commit();
                }

                return sb.ToString();
            });
        }

        /// <summary>Field fix — when the PLAN LIVES IN THIS DRAWING (no xref'd floor files), the
        /// summary used to show only entity/marker counts; the AI, blind to its own walls'
        /// coordinates, resorted to reading .lsp regions one by one to see geometry. Append the
        /// same rich read a floor gets (walls with centerlines, rooms, openings, stairs,
        /// columns) via the Stage-16 reader on the host db.</summary>
        private static void AppendHostPlan(StringBuilder sb, Transaction tr, Database db)
        {
            try
            {
                bool project = FloorReader.All(tr, db).Any(t => t.File.Length > 0);
                FloorModel m = FloorReader.Read(tr, db, new FloorTarget());
                if (m.Walls.Count + m.Rooms.Count + m.Stairs.Count + m.Columns.Count
                    + m.Openings.Count + m.Components.Count == 0)
                    return;
                sb.AppendLine();
                // In a real project the floors' geometry comes from the per-floor reads — but CC
                // content sitting DIRECTLY in the host of a project is mis-filed (drawn before or
                // despite setup_project) and used to vanish from every summary: the field model
                // could only see raw entity counts while its whole plan sat here. Show it, say so.
                sb.AppendLine(project
                    ? "PLAN CONTENTS — WARNING, MIS-FILED: this geometry sits DIRECTLY in the HOST " +
                      "while the project's floors live in their own files. It was drawn before/" +
                      "despite setup_project; analyses read it as floor '(host drawing)'. To file " +
                      "it properly, rebuild it inside a floor (draw over the floor's xref spot) " +
                      "and delete the host copy:"
                    : "PLAN CONTENTS (this drawing holds the plan directly — geometry below is " +
                      "authoritative, use these coordinates instead of reading .lsp regions):");
                sb.Append(m.Summary());
            }
            catch { /* summary enrichment is best-effort */ }
        }

        private static void AppendProject(StringBuilder sb, Transaction tr, Database db)
        {
            try
            {
                ProjectManifest? m = ProjectModel.Load(tr, db);
                if (m == null)
                    return;
                sb.AppendLine($"project: '{m.Project}' — this file is the HOST; floors live in xref'd DWGs:");
                foreach (FloorEntry f in m.Floors)
                    sb.AppendLine($"  floor [{f.Level}] {f.Name} -> {f.File} (FFL {f.FFL:0}, h {f.Height:0})");
                foreach (ComponentEntry c in m.Components)
                    sb.AppendLine($"  component '{c.Name}' -> {c.File} (used by levels {string.Join(",", c.UsedBy)})");
            }
            catch { }
        }

        private static void AppendLevels(StringBuilder sb, Transaction tr, Database db)
        {
            try
            {
                List<Level> levels = BuildingModel.Load(tr, db);
                if (levels.Count == 0)
                    return;
                sb.AppendLine("levels: " + string.Join("; ",
                    levels.Select(l => $"[{l.Index}] {l.Name} FFL {l.FFL:0} h {l.Height:0}"
                                       + (string.IsNullOrEmpty(l.SourceFile) ? "" : $" ({l.SourceFile})"))));
            }
            catch { }
        }

        private static void AppendCounts(StringBuilder sb, Transaction tr, Database db)
        {
            var byType = new Dictionary<string, int>();
            var byLayer = new Dictionary<string, int>();
            var byMarker = new Dictionary<string, int>();
            int total = 0;

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent))
                    continue;
                total++;
                Bump(byType, ent.GetType().Name);
                Bump(byLayer, ent.Layer ?? "0");
                string? marker = null;
                try { marker = WallXData.Marker(ent); } catch { }
                if (marker != null)
                    Bump(byMarker, marker);
                // Xrefs are the floors — name them so the model knows the plans it "sees" live
                // in other files.
                if (ent is BlockReference br
                    && tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) is BlockTableRecord btr
                    && btr.IsFromExternalReference)
                    Bump(byType, $"Xref:{Path.GetFileNameWithoutExtension(btr.PathName ?? btr.Name)}");
            }

            sb.AppendLine($"model space: {total} entities");
            if (byMarker.Count > 0)
                sb.AppendLine("carson objects (by marker): " + Fmt(byMarker, byMarker.Count));
            sb.AppendLine("by entity type: " + Fmt(byType, TopN));
            sb.AppendLine("by layer: " + Fmt(byLayer, TopN));
        }

        private static void Bump(Dictionary<string, int> map, string key)
            => map[key] = map.TryGetValue(key, out int n) ? n + 1 : 1;

        private static string Fmt(Dictionary<string, int> map, int top)
        {
            var parts = map.OrderByDescending(kv => kv.Value).Take(top)
                           .Select(kv => $"{kv.Key}={kv.Value}");
            string s = string.Join(", ", parts);
            return map.Count > top ? s + $", … (+{map.Count - top} more)" : s;
        }

        private static string SafeName(Document doc)
        {
            try { return Path.GetFileName(doc.Database.Filename); }
            catch { return doc.Name; }
        }
    }
}
