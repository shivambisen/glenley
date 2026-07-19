#nullable enable
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.AgentCommands))]

namespace CarsonCore
{
    /// <summary>Stage 14 commands: the AI chat shell.</summary>
    public class AgentCommands
    {
        /// <summary>Open the Glenley AI chat palette (WebView2). Plain chat with a live drawing
        /// summary as context — provider/model status printed for orientation. Tools/actions
        /// arrive in Stage 15.</summary>
        [CommandMethod("CCAGENT")]
        public void CcAgent()
        {
            Editor? ed = Application.DocumentManager.MdiActiveDocument?.Editor;
            bool ok = LlmAuth.CredentialsAvailable(out string err);
            ed?.WriteMessage($"\nGlenley AI — provider {LlmAuth.ProviderName}, model {LlmClient.Model}" +
                             (ok ? "" : $"\n  credentials: {err}"));
            AgentPalette.Show();
        }
    }
}
