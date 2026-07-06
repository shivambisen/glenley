#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.IndexCommands))]

namespace CarsonCore
{
    /// <summary>Stage 15 commands: build/refresh/inspect the Building Index.</summary>
    public class IndexCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        /// <summary>Build or refresh the Building Index over ALL project files.
        /// Update (default) rescans only stale files — ones the tracker saw edits in, or whose
        /// write time changed since their last scan (routed/side-load edits). Rebuild scans
        /// everything. Status reports counts + staleness without touching anything.
        /// The index persists to &lt;host&gt;.ccindex.json in the project folder.</summary>
        [CommandMethod("CCINDEX")]
        public void CcIndex()
        {
            Editor ed = Doc.Editor;
            var ko = new PromptKeywordOptions("\nBuilding index [Update/Rebuild/Status] <Update>: ");
            ko.Keywords.Add("Update"); ko.Keywords.Add("Rebuild"); ko.Keywords.Add("Status");
            ko.Keywords.Default = "Update"; ko.AllowNone = true;
            PromptResult kr = ed.GetKeywords(ko);
            if (kr.Status != PromptStatus.OK && kr.Status != PromptStatus.None) return;
            string mode = kr.Status == PromptStatus.OK ? kr.StringResult : "Update";

            if (mode == "Status") { Status(ed); return; }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            (int records, int scanned) = Txn.Run((tr, db) =>
                BuildingIndex.Build(tr, db, full: mode == "Rebuild"));
            sw.Stop();
            ed.WriteMessage(scanned == 0
                ? $"\nCCINDEX: up to date — {records} object(s) indexed."
                : $"\nCCINDEX: {records} object(s) across the project — {scanned} file(s) scanned " +
                  $"in {sw.ElapsedMilliseconds} ms. Persisted next to the host DWG (.ccindex.json).");
            foreach (var g in BuildingIndex.ByType().OrderByDescending(g => g.Count()))
                ed.WriteMessage($"\n  {g.Key,-10} {g.Count()}");
        }

        private static void Status(Editor ed)
        {
            Txn.Run((tr, db) =>
            {
                BuildingIndex.EnsureLoaded(db);
                ed.WriteMessage($"\nCCINDEX status: {BuildingIndex.Count} object(s) in the index.");
                List<string> stale = BuildingIndex.StaleFiles(tr, db);
                if (stale.Count == 0)
                {
                    ed.WriteMessage("\n  All project files fresh — nothing to rescan.");
                }
                else
                {
                    ed.WriteMessage($"\n  {stale.Count} file(s) STALE (Update rescans them):");
                    Dictionary<string, List<string>> dirty = BuildingIndex.DirtyReport();
                    foreach (string f in stale)
                    {
                        string why = dirty.TryGetValue(f, out List<string>? hs)
                            ? $"{hs.Count} object(s) touched"
                            : "changed on disk / not yet scanned";
                        ed.WriteMessage($"\n    {Path.GetFileName(f)} — {why}");
                    }
                }
            });
        }

        /// <summary>Query the index from the command line (the Stage-16 target finder uses the
        /// same API). Filter syntax: space-separated key=value pairs + free words.
        ///   level=1 type=stair | type=door room=kitchen | file=L2 layer=A-DOOR | top=10
        /// Free words become a semantic text query over the descriptions.
        /// Example: CCINDEXQ  level=1 type=stair</summary>
        [CommandMethod("CCINDEXQ")]
        public void CcIndexQ()
        {
            Editor ed = Doc.Editor;
            PromptResult pr = ed.GetString(new PromptStringOptions(
                "\nQuery (e.g. level=1 type=stair, or free text): ") { AllowSpaces = true });
            if (pr.Status != PromptStatus.OK) return;

            var f = new IndexFilter();
            var words = new List<string>();
            foreach (string tok in (pr.StringResult ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = tok.IndexOf('=');
                if (eq <= 0) { words.Add(tok); continue; }
                string k = tok.Substring(0, eq).ToLowerInvariant(), v = tok.Substring(eq + 1);
                switch (k)
                {
                    case "level": if (int.TryParse(v, out int lvl)) f.Level = lvl; break;
                    case "type": f.Type = v; break;
                    case "file": f.File = v; break;
                    case "layer": f.Layer = v; break;
                    case "room": f.Room = v; break;
                    case "top": if (int.TryParse(v, out int n)) f.Limit = n; break;
                    default: words.Add(tok); break;
                }
            }
            if (words.Count > 0)
                f.Text = string.Join(" ", words);

            List<IndexRecord> hits = Txn.Run((tr, db) => BuildingIndex.Query(db, f));
            if (hits.Count == 0)
            {
                ed.WriteMessage("\nCCINDEXQ: no matches" +
                    (BuildingIndex.Count == 0 ? " — the index is empty; run CCINDEX first." : "."));
                return;
            }

            ed.WriteMessage($"\nCCINDEXQ: {hits.Count} match(es):");
            foreach (IndexRecord r in hits)
            {
                string sub = r.Sub.Length > 0 ? $"/{r.Sub}" : "";
                string file = r.File.Length == 0 ? "host" : r.File;
                string handle = r.Handle.Length > 0 ? " #" + r.Handle : "";
                ed.WriteMessage($"\n  [{r.Type}{sub}] L{r.Level} {file}{handle} — {r.Desc}");
            }
        }
    }
}
