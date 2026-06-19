using Autodesk.AutoCAD.ApplicationServices;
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
        }

        public void Terminate()
        {
            // Nothing to clean up yet.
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
    }
}
