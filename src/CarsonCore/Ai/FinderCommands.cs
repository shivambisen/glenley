#nullable enable
using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.FinderCommands))]

namespace CarsonCore
{
    /// <summary>Transient (never database-resident) markers for the finder's dry-run: a small red
    /// star at every identified target point. Auto-clears after 5 seconds, on the next dry-run,
    /// or via CCFINDCLEAR. Drawing NOTHING into the DWG is the point.</summary>
    public static class DryRunHighlight
    {
        private const double R = 90.0;      // star outer radius, mm
        private const int LifeMs = 5000;    // auto-clear after this
        private static readonly List<Drawable> live = new List<Drawable>();
        private static System.Windows.Forms.Timer? timer;   // ticks on the UI thread — safe for transients

        public static void Show(IList<Point3d> points)
        {
            Clear();
            TransientManager tm = TransientManager.CurrentTransientManager;
            var vp = new Autodesk.AutoCAD.Geometry.IntegerCollection();
            foreach (Point3d p in points)
            {
                var star = new Autodesk.AutoCAD.DatabaseServices.Polyline();
                for (int i = 0; i < 10; i++)   // 5-pointed star: outer/inner vertices alternate
                {
                    double a = Math.PI / 2 + i * Math.PI / 5;
                    double r = i % 2 == 0 ? R : R * 0.4;
                    star.AddVertexAt(i, new Point2d(p.X + r * Math.Cos(a), p.Y + r * Math.Sin(a)), 0, 0, 0);
                }
                star.Closed = true;
                star.ColorIndex = 1;   // red
                tm.AddTransient(star, TransientDrawingMode.Main, 128, vp);
                live.Add(star);
            }
            if (live.Count > 0)
            {
                if (timer == null)
                {
                    timer = new System.Windows.Forms.Timer { Interval = LifeMs };
                    timer.Tick += (s, e) => Clear();
                }
                timer.Stop();
                timer.Start();
            }
        }

        public static void Clear()
        {
            timer?.Stop();
            TransientManager tm = TransientManager.CurrentTransientManager;
            var vp = new Autodesk.AutoCAD.Geometry.IntegerCollection();
            foreach (Drawable d in live)
            {
                try { tm.EraseTransient(d, vp); } catch { }
                try { d.Dispose(); } catch { }
            }
            live.Clear();
        }
    }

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

        /// <summary>Stage 16B — resolve a natural-language request to a DRY-RUN ResolvedIntent:
        /// "add a column at every junction and corner of the ground floor" → loads L0 through the
        /// xref, runs the wall-graph analysis (corners / T / X from the same centerline masters
        /// the healer cleans), and reports counts + points — targets highlighted transiently,
        /// NOTHING drawn or changed. Ambiguous ("the staircase" ×3) → asks which; nonexistent →
        /// not-found. The printed JSON is the exact contract the executor stage will consume.</summary>
        [CommandMethod("CCFIND")]
        public void CcFind()
        {
            Editor ed = Doc.Editor;
            PromptResult pr = ed.GetString(new PromptStringOptions(
                "\nRequest (e.g. 'add a column at every junction and corner of the ground floor'): ")
            { AllowSpaces = true });
            if (pr.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(pr.StringResult)) return;

            ResolvedIntent intent = Txn.Run((tr, db) => TargetFinder.Resolve(tr, db, pr.StringResult));

            ed.WriteMessage("\n" + intent.Report.TrimEnd());
            ed.WriteMessage($"\nResolvedIntent: {intent.ToJson()}");

            if (intent.TargetPoints.Count > 0)
            {
                DryRunHighlight.Show(intent.TargetPoints);
                ed.WriteMessage($"\n{intent.TargetPoints.Count} target(s) highlighted (transient only — " +
                                "fades in 5 s; CCFINDCLEAR clears sooner).");
            }
        }

        /// <summary>Remove the dry-run highlight markers (they are transients — never in the DWG).</summary>
        [CommandMethod("CCFINDCLEAR")]
        public void CcFindClear()
        {
            DryRunHighlight.Clear();
            Doc.Editor.WriteMessage("\nDry-run highlight cleared.");
        }
    }
}
