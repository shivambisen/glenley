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
        public void Initialize()
        {
            // There may be no active document at load time; the null-check keeps load quiet.
            Document doc = Application.DocumentManager.MdiActiveDocument;
            doc?.Editor.WriteMessage("\nCarson Core loaded");

            // Register the procedural door/window/stair types into the catalog.
            try { CarsonTypes.RegisterAll(); }
            catch { }

            // Start the reactive-wall engine (auto-heals junctions on edit).
            try { WallReactor.Start(); }
            catch { /* never let a reactor hiccup block load */ }

            // Start the live-section engine (auto-regenerates stale sections/elevations on edit).
            try { SectionReactor.Start(); }
            catch { /* never let a reactor hiccup block load */ }

            // Right-click + double-click "Edit (type & size)" panel on Carson openings.
            try { SwapUi.Register(); }
            catch { }
        }

        public void Terminate()
        {
            try { SectionReactor.Stop(); }
            catch { /* ignore */ }
            try { WallReactor.Stop(); }
            catch { /* ignore */ }
            try { SwapUi.Unregister(); }
            catch { }
        }
    }

    /// <summary>
    /// Command surface for Carson Core.
    /// </summary>
    public class CarsonCommands
    {
        /// <summary>Trivial liveness check: CCPING -> "Carson Core alive".</summary>
        [CommandMethod("CCPING")]
        public void CcPing()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            doc?.Editor.WriteMessage("\nCarson Core alive");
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
