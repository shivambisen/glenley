#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(CarsonCore.AdvisorCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Stage 28 — the placement PROPOSAL session (architect-brain.md §4 step 5): the ranked
    /// candidates the brain last offered, ghost-highlighted, waiting for the user's pick. Session
    /// state only (like the ingest candidate session): nothing exists in the drawing until
    /// <see cref="Advisor.Place"/> runs with the user's explicit pick + confirm. A new proposal
    /// replaces the old one; placing (or CCPROPOSECLEAR) ends it.
    /// </summary>
    internal sealed class ProposalSession
    {
        public string Element = "";
        public double W, D;
        public FloorTarget Target = new FloorTarget();       // placements land here (file coords)
        public List<ScoredPlacement> Options = new List<ScoredPlacement>();

        public static ProposalSession? Current;
    }

    /// <summary>
    /// Stage 28 — the advisory loop's deterministic half. The LLM runs the loop (read → engines →
    /// KB → verdict, per the persona); this class supplies the two steps the LLM must never
    /// improvise: rendering the ranked proposal as a VERDICT + why + pros/cons + alternatives
    /// (every line a measured value with its rule citation), and the confirm-gated handoff that
    /// places the user's pick through the SAME deterministic engines the executor tools wrap —
    /// exact stored coordinates, never re-derived geometry.
    /// </summary>
    internal static class Advisor
    {
        private const int MaxOptions = 3;
        private const int GhostLifeMs = 120000;   // like the 19d pending preview — lives while the user decides

        // ---- the pure brief (headless-testable rendering of a proposal) ----

        /// <summary>Render scored options as the advisory brief: recommendation with the full
        /// per-aspect why, pros (strong aspects) / cons (weak ones), then the alternatives —
        /// and the confirm-gate contract spelled out, so the model can only ever relay it.</summary>
        internal static string Brief(string element, double w, double d, List<ScoredPlacement> options)
        {
            if (options.Count == 0)
                return "no feasible placement found for the " + element + " — no public room fits the " +
                       $"{w:0}x{d:0} footprint; pass explicit points to score a specific spot, or " +
                       "reconsider the footprint";
            var sb = new StringBuilder();
            sb.AppendLine($"PLACEMENT PROPOSAL — {element} {w:0}x{d:0} mm, {options.Count} ranked option(s), " +
                          "ghost-highlighted in the drawing. ANALYSIS ONLY — NOTHING IS BUILT until the user " +
                          "picks an option and approves; then place_proposal option=N confirm=true places it " +
                          "deterministically (checkpointed).");
            ScoredPlacement top = options[0];
            sb.AppendLine($"RECOMMENDATION — option 1 @({top.At.X:0},{top.At.Y:0}) in '{top.Room}': " +
                          $"score {top.Percent:0}/100");
            foreach (ScoreItem it in top.Breakdown)
                sb.AppendLine($"  {it.Aspect} {it.Pts:0}/{it.Max:0} — {it.Note}");
            List<string> pros = top.Breakdown.Where(x => x.Max > 0 && x.Pts >= 0.7 * x.Max)
                                             .Select(x => x.Note).ToList();
            List<string> cons = top.Breakdown.Where(x => x.Max > 0 && x.Pts < 0.4 * x.Max)
                                             .Select(x => x.Note).ToList();
            if (pros.Count > 0) sb.AppendLine("  pros: " + string.Join("; ", pros));
            if (cons.Count > 0) sb.AppendLine("  cons: " + string.Join("; ", cons));

            if (options.Count > 1)
            {
                sb.AppendLine("ALTERNATIVES:");
                for (int i = 1; i < options.Count; i++)
                {
                    ScoredPlacement o = options[i];
                    ScoreItem? weakest = o.Breakdown.Where(x => x.Max > 0)
                        .OrderBy(x => x.Pts / x.Max).FirstOrDefault();
                    sb.AppendLine($"  option {i + 1} @({o.At.X:0},{o.At.Y:0}) in '{o.Room}': " +
                                  $"score {o.Percent:0}/100" +
                                  (weakest != null ? $" — weakest: {weakest.Note}" : ""));
                }
            }
            return sb.ToString().TrimEnd();
        }

        // ---- propose (db shim): score/generate -> session -> ghosts -> brief ----

        /// <summary>Propose ranked placements: explicit candidate points when given, else the
        /// Stage-27 generator. Feasible options only (a proposal is an offer to BUILD) — dropped
        /// infeasible explicit points are reported, not hidden. Ghosts the footprints and stores
        /// the session the pick will consume.</summary>
        internal static string Propose(string floorSpec, string element, double w, double d,
            List<Point3d>? explicitPts)
        {
            List<KbRule> kb;
            try { kb = RulesKb.LoadFrom(RulesKb.KbPath(), out _); }
            catch { kb = new List<KbRule>(); }

            string result = "";
            Txn.Run((tr, db) =>
            {
                List<FloorTarget> all = FloorReader.All(tr, db);
                FloorTarget? target;
                if (!string.IsNullOrWhiteSpace(floorSpec))
                {
                    target = FloorReader.Resolve(tr, db, floorSpec, out string err);
                    if (target == null) { result = "error: " + err; return; }
                }
                else
                    target = all.Count > 0 ? all[0] : new FloorTarget();

                FloorModel m = FloorReader.Read(tr, db, target);
                var otherStairs = new List<Point3d>();
                foreach (FloorTarget t in all.Where(t => t.Level != target.Level))
                    try { otherStairs.AddRange(FloorReader.Read(tr, db, t).Stairs.Select(x => x.Centroid)); }
                    catch { }
                IList<Point3d>? others = otherStairs.Count > 0 ? otherStairs : null;

                int dropped = 0;
                List<ScoredPlacement> options;
                if (explicitPts != null && explicitPts.Count > 0)
                {
                    List<ScoredPlacement> scored = PlacementEngine.Score(m, kb, element, w, d, explicitPts, others);
                    options = scored.Where(s => s.Feasible).Take(MaxOptions).ToList();
                    dropped = scored.Count - options.Count;
                }
                else
                    options = PlacementEngine.Candidates(m, kb, element, w, d, others, MaxOptions);

                ProposalSession.Current = options.Count == 0 ? null : new ProposalSession
                {
                    Element = element, W = w, D = d, Target = target, Options = options,
                };

                result = Brief(element, w, d, options)
                    + (dropped > 0 ? $"\n({dropped} candidate point(s) dropped — footprint does not " +
                                     "fit there; see score_placement for the full breakdown)" : "");

                // Ghost every option's footprint + centre while the user decides.
                try
                {
                    foreach (ScoredPlacement o in options)
                    {
                        Point3d[] rect = PlacementGeometry.RectCorners(o.At + target.Shift, o.W, o.D, 0);
                        DryRunHighlight.ShowPath(rect.Concat(new[] { rect[0] }).ToList(), GhostLifeMs);
                    }
                    DryRunHighlight.Show(options.Select(o => o.At + target.Shift).ToList(), GhostLifeMs);
                }
                catch { /* headless: the brief is the product */ }
            });
            return result;
        }

        // ---- confirm -> act: the executor handoff ----

        /// <summary>Deterministic stair footprint: the caller's width is kept, but the run DEPTH
        /// is raised to what the solved flight actually needs — the field AI proposed 1000x3000
        /// at H3000, the engine placed 11/16 treads, and the "successful" stair reached nowhere.
        /// Non-stair elements pass through untouched. Returns the corrected size + a note when
        /// the depth changed (prepend it to the brief so the model learns the real number).</summary>
        internal static (double W, double D, string Note) StairFootprint(string element, double w, double d)
        {
            if (!string.Equals(element, "stair", StringComparison.OrdinalIgnoreCase))
                return (w, d, "");
            if (w <= 0) w = 1000;
            StairSolution sol = StairSolver.Solve(Config.FloorToFloorHeight, 0, w, "straight");
            if (!sol.Ok)
                return (w, d, "");
            // Straight-run length for every tread to land: the treads plus one going of slack
            // (StairPath drops treads within 0.4·going of either end).
            double need = (sol.Treads + 1) * sol.Going;
            if (d >= need)
                return (w, d, "");
            return (w, need, $"NOTE: stair depth raised {d:0} -> {need:0} mm — a straight flight " +
                             $"for H {Config.FloorToFloorHeight:0} needs {sol.Treads} treads of " +
                             $"{sol.Going:0} mm; a shorter footprint places only part of the stair.\n");
        }

        /// <summary>Place the picked option through the deterministic engine (stair/column today).
        /// Gated three ways: a session must exist, the option must be one of its numbers, and
        /// confirm must be true — the model is told to set it only after the user's explicit pick.
        /// Success ends the session; the engines' own messages are returned verbatim (honest
        /// reporting — a refusal or failure is passed through, never rephrased into success).</summary>
        internal static string Place(int option, bool confirm)
        {
            ProposalSession? s = ProposalSession.Current;
            if (s == null)
                return "error: no placement proposal session — call propose_placements first, show the " +
                       "user the ranked options, and let THEM pick one. Nothing was built.";
            if (option < 1 || option > s.Options.Count)
                return $"error: option {option} does not exist — this proposal has option(s) 1..{s.Options.Count}. " +
                       "Nothing was built.";
            if (!confirm)
                return "error: refused — place_proposal is confirm-gated: only after the user explicitly " +
                       $"picked option {option} and approved building it, call again with confirm=true. " +
                       "Nothing was built.";

            ScoredPlacement pick = s.Options[option - 1];
            string msg;
            switch (s.Element.ToLowerInvariant())
            {
                case "stair":
                {
                    // The built body must FILL the approved ghost rect exactly: the corner path
                    // is the rect's long EDGE and the side is chosen so the walk centerline lands
                    // on the rect's centre axis. (Running the path through the centre — the old
                    // way — offset the body half a width past the ghost, so a wall-hugging pick
                    // either spilled into the wall or was refused as free-standing.) No shape is
                    // passed: the U-default belongs to draw_stair, where "the user named no
                    // shape" is knowable; here the user confirmed THIS footprint. The engine's
                    // site rules (wall-cross / containment / entry / free-standing) still gate it.
                    double len = Math.Max(pick.W, pick.D), width = Math.Min(pick.W, pick.D);
                    Vector3d u = pick.W >= pick.D ? Vector3d.XAxis : Vector3d.YAxis;
                    var perp = new Vector3d(-u.Y, u.X, 0);
                    var path = new List<Point3d>
                    {
                        pick.At - u * (len / 2) - perp * (width / 2),
                        pick.At + u * (len / 2) - perp * (width / 2),
                    };
                    List<Point3d> clPlus = StairPath.Centerline(path, width, 1);
                    Point3d midPlus = clPlus[0] + (clPlus[clPlus.Count - 1] - clPlus[0]) * 0.5;
                    List<Point3d> clMinus = StairPath.Centerline(path, width, -1);
                    Point3d midMinus = clMinus[0] + (clMinus[clMinus.Count - 1] - clMinus[0]) * 0.5;
                    int side = midPlus.DistanceTo(pick.At) <= midMinus.DistanceTo(pick.At) ? 1 : -1;
                    msg = InFloor(s.Target, (t, d) =>
                        StairCommands.CreateStair(t, d, path, Config.FloorToFloorHeight, width, side));
                    break;
                }
                case "column":
                    msg = InFloor(s.Target, (t, d) =>
                    {
                        ColumnCommands.PlaceColumn(t, d, pick.At, pick.W, pick.D, false, true);
                        return $"column {pick.W:0}x{pick.D:0} placed at ({pick.At.X:0},{pick.At.Y:0})";
                    });
                    break;
                default:
                    return $"error: place_proposal can place a stair or a column — for a '{s.Element}' " +
                           "use its dedicated tool with the proposal's coordinates (e.g. create_room " +
                           "with corners, furnish_room, place_component). The session is kept.";
            }

            if (msg.TrimStart().StartsWith("error", StringComparison.OrdinalIgnoreCase))
                return msg + " — the proposal session is kept; try another option or adjust the footprint.";

            ProposalSession.Current = null;
            try { DryRunHighlight.Clear(); } catch { }
            return $"placed option {option} ({s.Element} @({pick.At.X:0},{pick.At.Y:0}) in '{pick.Room}'): " +
                   msg + " — proposal session closed; the change is checkpointed (RESTORE undoes it).";
        }

        /// <summary>Run a placement in the session's floor: its FILE when file-bound (Stage-13
        /// routing, xref reloads), else the host drawing.</summary>
        private static string InFloor(FloorTarget target, Func<Autodesk.AutoCAD.DatabaseServices.Transaction,
            Autodesk.AutoCAD.DatabaseServices.Database, string> act)
        {
            if (target.File.Length > 0)
            {
                string msg = "";
                bool ok = ProjectEdit.EditFloor(target.AbsPath, (t, d) => msg = act(t, d));
                return ok ? msg + $" — in {target.File}" : $"error: edit of {target.File} failed";
            }
            return Txn.Run(act);
        }
    }

    /// <summary>CCPROPOSE — ghost + print ranked stair placements for the plan (defaults
    /// 1000x2000); CCPROPOSEPICK — place one of them (interactive confirm; the chat flow uses
    /// the propose_placements / place_proposal tools instead); CCPROPOSECLEAR — discard.</summary>
    public class AdvisorCommands
    {
        [CommandMethod("CCPROPOSE")]
        public void CcPropose()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            ed.WriteMessage("\n" + Advisor.Propose("", "stair", 1000, 2000, null) + "\n");
        }

        [CommandMethod("CCPROPOSEPICK")]
        public void CcProposePick()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            if (CarsonApp.Headless)
            {
                ed.WriteMessage("\nCCPROPOSEPICK is interactive — headless flows use the place_proposal tool.");
                return;
            }
            ProposalSession? s = ProposalSession.Current;
            if (s == null)
            {
                ed.WriteMessage("\nNo proposal session — run CCPROPOSE first.");
                return;
            }
            var opt = new PromptIntegerOptions($"\nPlace which option (1..{s.Options.Count})?")
            { LowerLimit = 1, UpperLimit = s.Options.Count };
            PromptIntegerResult res = ed.GetInteger(opt);
            if (res.Status != PromptStatus.OK)
                return;
            var kw = new PromptKeywordOptions($"\nBuild option {res.Value} now?");
            kw.Keywords.Add("Yes");
            kw.Keywords.Add("No");
            kw.Keywords.Default = "No";
            PromptResult conf = ed.GetKeywords(kw);
            if (conf.Status != PromptStatus.OK || conf.StringResult != "Yes")
            {
                ed.WriteMessage("\nNothing built.");
                return;
            }
            try { ed.WriteMessage("\n" + Checkpoints.Take("place_proposal")); } catch { }
            ed.WriteMessage("\n" + Advisor.Place(res.Value, confirm: true) + "\n");
        }

        [CommandMethod("CCPROPOSECLEAR")]
        public void CcProposeClear()
        {
            ProposalSession.Current = null;
            try { DryRunHighlight.Clear(); } catch { }
            AcadApp.DocumentManager.MdiActiveDocument.Editor.WriteMessage(
                "\nProposal discarded — nothing was built.");
        }
    }
}
