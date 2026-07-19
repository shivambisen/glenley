#nullable enable
using System;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(CarsonCore.RulesCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Stage 19b — <c>.carsonrules</c> (ai-controller.md §6, Cursor's <c>.cursorrules</c>): a plain-
    /// text project conventions file next to the host DWG — layer standards, naming, units, default
    /// sizes, office habits — injected as SYSTEM context on every palette turn, so the agent follows
    /// THIS project's rules without being told each time. Cached by write-time; absent file = no
    /// injection. The block is capped so a runaway rules file can never crowd out the drawing
    /// context.
    /// </summary>
    internal static class ProjectRules
    {
        public const string FileName = ".carsonrules";
        private const int MaxChars = 4000;

        private static string cachedPath = "";
        private static long cachedTicks = -1;
        private static string cachedBlock = "";

        /// <summary>The rules block to append to the system prompt ("" when no rules file).
        /// Safe on the UI thread — file IO only, no transaction.</summary>
        internal static string SystemBlock()
        {
            string? path = RulesPath();
            if (path == null || !File.Exists(path))
            {
                cachedPath = ""; cachedTicks = -1;
                return cachedBlock = "";
            }
            long ticks = SafeTicks(path);
            if (string.Equals(path, cachedPath, StringComparison.OrdinalIgnoreCase) && ticks == cachedTicks)
                return cachedBlock;

            string text;
            try { text = File.ReadAllText(path).Trim(); }
            catch { return cachedBlock; }
            if (text.Length > MaxChars)
                text = text.Substring(0, MaxChars) + "\n… (rules truncated at " + MaxChars + " chars)";

            cachedPath = path;
            cachedTicks = ticks;
            return cachedBlock = text.Length == 0 ? "" :
                "\n\nPROJECT RULES (.carsonrules — this project's conventions; follow them in every " +
                "action and answer, they override generic defaults):\n" + text;
        }

        /// <summary>&lt;project folder&gt;\.carsonrules for the ACTIVE document (null when unsaved).</summary>
        internal static string? RulesPath()
        {
            try
            {
                Document? doc = AcadApp.DocumentManager.MdiActiveDocument;
                string? dir = doc == null ? null : ProjectModel.ProjectDir(doc.Database);
                return dir == null ? null : Path.Combine(dir, FileName);
            }
            catch { return null; }
        }

        private static long SafeTicks(string f)
        {
            try { return File.GetLastWriteTimeUtc(f).Ticks; }
            catch { return 0; }
        }

        internal const string Template =
@"# .carsonrules — project conventions the Glenley AI follows on every request.
# Plain text; keep it short and concrete. Delete what does not apply.

Units: millimetres.

Layers:
- external walls on EXT-WALLS, internal walls on INT-WALLS
- annotations on A-ANNO, dimensions on A-DIMS, hatches on A-HATCH
- structural grid on AXIS

Defaults:
- external wall width 200, internal wall width 150
- door width 900 (toilet 750), window width 1200
- floor-to-floor height 3000, stair width 1000

Naming:
- rooms get short names (Living, Bedroom, Kitchen, Toilet)
- levels are named Ground, Level 1, Level 2, Terrace

Habits:
- columns are drawn with solid poché
- grids use the real column positions, never assumed spacing
- always tag room areas after creating rooms";
    }

    /// <summary>CCRULES — show, and create when missing, the project's .carsonrules file.</summary>
    public class RulesCommands
    {
        [CommandMethod("CCRULES")]
        public void CcRules()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            string? path = ProjectRules.RulesPath();
            if (path == null)
            {
                ed.WriteMessage("\nSave the drawing first — the rules file lives next to the host DWG.");
                return;
            }
            if (!File.Exists(path))
            {
                try
                {
                    File.WriteAllText(path, ProjectRules.Template);
                    ed.WriteMessage($"\nCreated {path} with a starter template.");
                }
                catch (System.Exception ex)
                {
                    ed.WriteMessage("\nCould not create the rules file: " + ex.Message);
                    return;
                }
            }
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", $"\"{path}\"")
                { UseShellExecute = true });
                ed.WriteMessage($"\n{ProjectRules.FileName} opened — it is injected into every AI turn " +
                                "(changes apply on the next message).");
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage($"\nRules file at {path} (could not open an editor: {ex.Message})");
            }
        }
    }
}
