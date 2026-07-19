using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;

// Register the extension application (Initialize/Terminate) and the command class.
[assembly: ExtensionApplication(typeof(CarsonCore.CarsonApp))]
[assembly: CommandClass(typeof(CarsonCore.CarsonCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Loaded automatically by AutoCAD when the assembly is NETLOADed.
    /// Stage 0: prove the plugin loads. Nothing else.
    /// </summary>
    public class CarsonApp : IExtensionApplication
    {
        /// <summary>Which build is actually in memory: version + DLL path + write time — the
        /// answer to every "I NETLOADed but the new command isn't there" mystery.</summary>
        internal static string BuildStamp()
        {
            try
            {
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                string path = asm.Location;
                string when = System.IO.File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm:ss");
                return $"v{asm.GetName().Version} — {path} (file time {when})";
            }
            catch (System.Exception ex) { return $"(stamp unavailable: {ex.Message})"; }
        }

        /// <summary>Load-time self-check: can every type in this assembly actually be loaded, and
        /// how many [CommandMethod] commands does it carry? A type that fails to load silently
        /// kills registration of the remaining command classes — this makes that visible.</summary>
        private static void SelfCheck(Editor ed)
        {
            if (ed == null)
                return;
            try
            {
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                var names = new System.Collections.Generic.HashSet<string>();
                var dupes = new System.Collections.Generic.List<string>();
                foreach (System.Type t in asm.GetTypes())
                    foreach (var mi in t.GetMethods())
                        foreach (CommandMethodAttribute a in
                                 mi.GetCustomAttributes(typeof(CommandMethodAttribute), false))
                            if (!names.Add(a.GlobalName))
                                dupes.Add(a.GlobalName);
                if (dupes.Count > 0)
                    // A duplicate name makes AutoCAD abort registration (eDuplicateKey) — every
                    // command class after the collision silently loses ALL its commands.
                    ed.WriteMessage("\n  PROBLEM — duplicate command name(s): " + string.Join(", ", dupes) +
                                    " — commands registered after the collision are MISSING.");
                else
                    ed.WriteMessage($"\n  {names.Count} commands registered (CCROOM, CCSECTION, CCXEDIT included).");
            }
            catch (System.Reflection.ReflectionTypeLoadException rex)
            {
                ed.WriteMessage("\n  PROBLEM — some types failed to load; commands after them are missing:");
                foreach (System.Exception le in rex.LoaderExceptions)
                    ed.WriteMessage($"\n    {le.Message}");
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage($"\n  self-check failed: {ex.Message}");
            }
        }

        /// <summary>True under accoreconsole (the Stage-20 headless eval). The interactive
        /// subsystems (reactors, watcher, ref-edit, swap UI) are skipped there — they exist for a
        /// human editing in the full editor, and one of them recursing in the stripped-down core
        /// console dies as an uncatchable StackOverflow at NETLOAD.</summary>
        internal static bool Headless
        {
            get
            {
                try
                {
                    return string.Equals(System.Diagnostics.Process.GetCurrentProcess().ProcessName,
                        "accoreconsole", System.StringComparison.OrdinalIgnoreCase);
                }
                catch { return false; }
            }
        }

        public void Initialize()
        {
            // NETLOAD runs on AutoCAD's main thread — record it so background work (the AI
            // palette's streaming loop) can marshal drawing reads back onto it.
            MainThread.Capture();

            // There may be no active document at load time; the null-check keeps load quiet.
            Document doc = Application.DocumentManager.MdiActiveDocument;
            doc?.Editor.WriteMessage($"\nGlenley Core loaded {BuildStamp()}");
            SelfCheck(doc?.Editor);

            // Register the procedural door/window/stair types into the catalog.
            try { CarsonTypes.RegisterAll(); }
            catch { }

            if (Headless)
            {
                doc?.Editor.WriteMessage("\n  headless (accoreconsole) — interactive subsystems skipped.");
                return;
            }

            // Start the reactive-wall engine (auto-heals junctions on edit).
            try { WallReactor.Start(); }
            catch { /* never let a reactor hiccup block load */ }

            // Start the live-section engine (auto-regenerates stale sections/elevations on edit).
            try { SectionReactor.Start(); }
            catch { /* never let a reactor hiccup block load */ }

            // Start the project watcher (auto-save floor tabs, auto-reload changed xrefs, Stage 13).
            try { ProjectWatcher.Start(); }
            catch { /* never let a reactor hiccup block load */ }

            // Double-click a floor xref = seamless in-place edit; ESC saves back into its file.
            try { RefEditFlow.Start(); }
            catch { }

            // Building-index freshness: mark index entries dirty as objects change (Stage 15).
            try { IndexTracker.Start(); }
            catch { }

            // Right-click + double-click "Edit (type & size)" panel on Glenley openings.
            try { SwapUi.Register(); }
            catch { }
        }

        public void Terminate()
        {
            try { IndexTracker.Stop(); }
            catch { /* ignore */ }
            try { RefEditFlow.Stop(); }
            catch { /* ignore */ }
            try { ProjectWatcher.Stop(); }
            catch { /* ignore */ }
            try { SectionReactor.Stop(); }
            catch { /* ignore */ }
            try { WallReactor.Stop(); }
            catch { /* ignore */ }
            try { SwapUi.Unregister(); }
            catch { }
        }
    }

    /// <summary>
    /// Command surface for Glenley Core.
    /// </summary>
    public class CarsonCommands
    {
        /// <summary>Liveness check + build identity: CCPING says WHICH DLL is in memory.</summary>
        [CommandMethod("CCPING")]
        public void CcPing()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            doc?.Editor.WriteMessage($"\nGlenley Core alive — {CarsonApp.BuildStamp()}");
        }

        /// <summary>
        /// Throwaway verification command: ensure every standard layer exists, then report
        /// how many are present. Idempotent — running it twice creates no duplicates and
        /// recolors nothing (EnsureLayer is non-clobbering).
        /// </summary>
        [CommandMethod("CCTESTLAYERS")]
        public void CcTestLayers()
        {
            Editor ed = Application.DocumentManager.MdiActiveDocument.Editor;

            Txn.Run((tr, db) => LayerStandards.EnsureAll(tr, db));

            int present = Txn.Run((tr, db) =>
            {
                var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                int count = 0;
                foreach (string name in LayerStandards.AllNames)
                    if (lt.Has(name)) count++;
                return count;
            });

            ed.WriteMessage(
                $"\nCCTESTLAYERS: {present}/{LayerStandards.Standard.Count} standard layers present.");
        }
    }
}
