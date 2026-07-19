#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(CarsonCore.PickCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Stage 19 UX — attach DRAWING COORDINATES to the chat without typing them: the palette's
    /// +POINT / +RECT / +SELECTION buttons run these commands (via SendStringToExecute, so the
    /// pick happens in a real command context), and the picked point / window corners / selected
    /// entities are formatted and inserted into the chat input box. This closes the "I selected
    /// it, why can't you see it" gap: what the user points at becomes text the agent can act on.
    /// </summary>
    public class PickCommands
    {
        private static Document Doc => AcadApp.DocumentManager.MdiActiveDocument;

        [CommandMethod("CCPICKPT")]
        public void CcPickPoint()
        {
            Editor ed = Doc.Editor;
            PromptPointResult pr = ed.GetPoint("\nPick a point to attach to the AI chat: ");
            if (pr.Status != PromptStatus.OK)
                return;
            AgentPalette.PushPick($"({pr.Value.X:0},{pr.Value.Y:0})");
            ed.WriteMessage($"\n({pr.Value.X:0},{pr.Value.Y:0}) added to the chat input.");
        }

        [CommandMethod("CCPICKRECT")]
        public void CcPickRect()
        {
            Editor ed = Doc.Editor;
            PromptPointResult p1 = ed.GetPoint("\nFirst corner of the area to attach: ");
            if (p1.Status != PromptStatus.OK)
                return;
            var pco = new PromptCornerOptions("\nOpposite corner: ", p1.Value);
            PromptPointResult p2 = ed.GetCorner(pco);
            if (p2.Status != PromptStatus.OK)
                return;
            Point3d a = p1.Value, b = p2.Value;
            string text = $"rectangle ({Math.Min(a.X, b.X):0},{Math.Min(a.Y, b.Y):0}) to " +
                          $"({Math.Max(a.X, b.X):0},{Math.Max(a.Y, b.Y):0})";
            AgentPalette.PushPick(text);
            ed.WriteMessage("\n" + text + " added to the chat input.");
        }

        /// <summary>Attach the CURRENT selection (or prompt for one): each entity's Glenley kind
        /// (from its marker XData), handle and centre — exactly what the tools need to target it.</summary>
        [CommandMethod("CCPICKSEL", CommandFlags.UsePickSet)]
        public void CcPickSelection()
        {
            Editor ed = Doc.Editor;
            PromptSelectionResult sr = ed.SelectImplied();
            if (sr.Status != PromptStatus.OK || sr.Value == null || sr.Value.Count == 0)
                sr = ed.GetSelection(new PromptSelectionOptions
                { MessageForAdding = "\nSelect entities to attach to the AI chat: " });
            if (sr.Status != PromptStatus.OK || sr.Value == null || sr.Value.Count == 0)
                return;

            var parts = new List<string>();
            Txn.Run((tr, db) =>
            {
                int shown = 0;
                foreach (SelectedObject so in sr.Value)
                {
                    if (so == null || !(tr.GetObject(so.ObjectId, OpenMode.ForRead) is Entity ent))
                        continue;
                    if (++shown > 8) break;

                    string kind = ent.GetType().Name.ToLowerInvariant();
                    try
                    {
                        string? marker = WallXData.Marker(ent);
                        if (marker != null) kind = marker.ToLowerInvariant();
                    }
                    catch { }

                    string at = "";
                    try
                    {
                        Extents3d ex = ent.GeometricExtents;
                        at = $" @({(ex.MinPoint.X + ex.MaxPoint.X) / 2:0},{(ex.MinPoint.Y + ex.MaxPoint.Y) / 2:0})";
                    }
                    catch { }
                    parts.Add($"{kind} handle {ent.Handle}{at}");
                }
            });
            if (parts.Count == 0)
                return;

            var sb = new StringBuilder("selected ").Append(sr.Value.Count).Append(" entity(ies): ")
                .Append(string.Join("; ", parts));
            if (sr.Value.Count > parts.Count)
                sb.Append("; …");
            AgentPalette.PushPick(sb.ToString());
            ed.WriteMessage("\nSelection details added to the chat input.");
        }
    }
}
