#nullable enable
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.LspCommands))]

namespace CarsonCore
{
    /// <summary>Stage 18 command-line face of the canonical script (test hook + human access).</summary>
    public class LspCommands
    {
        /// <summary>CCLSP: export the canonical .lsp of a floor (Enter = active floor / host) and
        /// print its block index — the same regions the AI edits via apply_lsp_edit.</summary>
        [CommandMethod("CCLSP")]
        public void CcLsp()
        {
            Editor ed = Application.DocumentManager.MdiActiveDocument.Editor;
            PromptResult pr = ed.GetString(new PromptStringOptions(
                "\nFloor to export (ground / L1 / name; Enter = active floor or host): ") { AllowSpaces = true });
            if (pr.Status != PromptStatus.OK && pr.Status != PromptStatus.None)
                return;
            string spec = pr.Status == PromptStatus.OK ? (pr.StringResult ?? "").Trim() : "";

            try
            {
                (FloorTarget t, string abs) = LspEditor.ResolveFloor(spec);
                LspDoc doc = LspEditor.ExportFor(t, abs);
                ed.WriteMessage("\n" + doc.Index());
                ed.WriteMessage($"\nWritten to {doc.LspPath}");
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage("\n" + ex.Message);
            }
        }
    }
}
