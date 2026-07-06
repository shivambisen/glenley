#nullable enable
using System;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.FinderCommands))]

namespace CarsonCore
{
    /// <summary>Stage 16 commands: read floors through the xref (16A) and resolve targets (16B).</summary>
    public class FinderCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        /// <summary>Read a floor's REAL geometry through the xref: resolves the floor (level
        /// index, "ground", "L2", a level name or file fragment; Enter = the floor whose file is
        /// the active doc), side-loads its source DWG and prints the working model — walls with
        /// centerlines, rooms, openings, stairs, columns — without the user opening the file.</summary>
        [CommandMethod("CCFLOORREAD")]
        public void CcFloorRead()
        {
            Editor ed = Doc.Editor;
            PromptResult pr = ed.GetString(new PromptStringOptions(
                "\nFloor to read (index / ground / L2 / name; Enter = active floor): ") { AllowSpaces = true });
            if (pr.Status != PromptStatus.OK && pr.Status != PromptStatus.None) return;
            string spec = pr.Status == PromptStatus.OK ? (pr.StringResult ?? "").Trim() : "";

            Txn.Run((tr, db) =>
            {
                FloorTarget? t;
                if (spec.Length == 0)
                {
                    t = FloorReader.ActiveFloor(tr, db);
                    if (t == null)
                    {
                        ed.WriteMessage("\nThe active drawing is not a project floor — name one " +
                                        "(e.g. 'ground' or 'L1').");
                        return;
                    }
                }
                else
                {
                    t = FloorReader.Resolve(tr, db, spec, out string err);
                    if (t == null) { ed.WriteMessage("\n" + err); return; }
                }

                FloorModel m = FloorReader.Read(tr, db, t);
                ed.WriteMessage("\n" + m.Summary());
                ed.WriteMessage(t.File.Length == 0
                    ? "\n(read from this drawing)"
                    : $"\n(read from {t.File} directly — the file was not opened; xref shift " +
                      $"({t.Shift.X:0},{t.Shift.Y:0}) maps it into this view)");
            });
        }
    }
}
