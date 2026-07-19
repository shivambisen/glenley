using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.IngestCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Stage 21 — the ingest pipeline's command surface:
    ///   CCCALIBRATE      set scale/units (two points + real distance, or read a dimension)
    ///   CCINGEST         show the current candidate listing + refresh the ghost overlay
    ///   CCINGESTREVIEW   walk the candidates: accept / reject / fix (width, type) / bulk accept
    ///   CCINGESTBUILD    checkpoint, then materialize the accepted candidates as CC objects
    ///   CCINGESTCANCEL   discard the session — nothing was built, nothing changes
    ///   CCINGESTTEST     draw a small PLAIN sample plan and classify it (the pipeline demo/test)
    /// The modality readers (Stages 22–24) feed real sources into the same session.
    /// </summary>
    public class IngestCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        // ---- calibration ----

        [CommandMethod("CCCALIBRATE")]
        public void CcCalibrate()
        {
            Editor ed = Doc.Editor;

            var pk = new PromptKeywordOptions("\nCalibrate scale [Points/Dimension/Show/Clear] <Points>: ");
            pk.Keywords.Add("Points");
            pk.Keywords.Add("Dimension");
            pk.Keywords.Add("Show");
            pk.Keywords.Add("Clear");
            pk.Keywords.Default = "Points";
            pk.AllowNone = true;
            PromptResult kr = ed.GetKeywords(pk);
            if (kr.Status != PromptStatus.OK && kr.Status != PromptStatus.None)
                return;
            string mode = kr.Status == PromptStatus.OK ? kr.StringResult : "Points";

            switch (mode)
            {
                case "Show":
                    Calibration cur = Txn.Run((tr, db) => CalibrationStore.Load(tr, db));
                    ed.WriteMessage("\n" + (cur ?? new Calibration()).Describe());
                    return;

                case "Clear":
                    Txn.Run((tr, db) => CalibrationStore.Clear(tr, db));
                    ed.WriteMessage("\nCalibration cleared — 1 source unit = 1 mm (default).");
                    return;

                case "Dimension":
                    CalibrateFromDimension(ed);
                    return;

                default:
                    CalibrateFromPoints(ed);
                    return;
            }
        }

        private static void CalibrateFromPoints(Editor ed)
        {
            PromptPointResult p1 = ed.GetPoint(new PromptPointOptions(
                "\nFirst point of a span you know the real length of: "));
            if (p1.Status != PromptStatus.OK)
                return;
            var po2 = new PromptPointOptions("\nSecond point: ")
            { UseBasePoint = true, BasePoint = p1.Value };
            PromptPointResult p2 = ed.GetPoint(po2);
            if (p2.Status != PromptStatus.OK)
                return;

            double drawn = p1.Value.DistanceTo(p2.Value);
            if (drawn < 1e-9)
            {
                ed.WriteMessage("\nThe points coincide — nothing to calibrate from.");
                return;
            }

            PromptResult sr = ed.GetString(new PromptStringOptions(
                $"\nThat span measures {drawn:0.###} source units. Real distance " +
                "(e.g. 3000, 3.5m, 350cm, 12ft): ") { AllowSpaces = false });
            if (sr.Status != PromptStatus.OK || !Calibration.TryParseDistance(sr.StringResult, out double mm))
            {
                ed.WriteMessage("\nCould not read a distance — accepted forms: 3000, 3000mm, 3.5m, 12ft, 10in.");
                return;
            }

            Apply(ed, Calibration.FromDistance(drawn, mm, "points"));
        }

        private static void CalibrateFromDimension(Editor ed)
        {
            var peo = new PromptEntityOptions("\nSelect a dimension entity: ");
            peo.SetRejectMessage("\nThat is not a dimension.");
            peo.AddAllowedClass(typeof(Dimension), false);
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK)
                return;

            double measured = 0;
            string overrideText = "";
            Txn.Run((tr, db) =>
            {
                var dim = (Dimension)tr.GetObject(per.ObjectId, OpenMode.ForRead);
                try { measured = dim.Measurement; } catch { }
                overrideText = dim.DimensionText ?? "";
            });
            if (measured < 1e-9)
            {
                ed.WriteMessage("\nThat dimension has no measurable span.");
                return;
            }

            // The dimension TEXT is what the drafter says the span really is; the MEASUREMENT is
            // what it spans in source units. Text override (when numeric) is the best default.
            string def = Calibration.TryParseDistance(overrideText.Replace("<>", "").Trim(), out double ovMm)
                ? $"{ovMm:0.###}" : $"{measured:0.###}";
            PromptResult sr = ed.GetString(new PromptStringOptions(
                $"\nDimension measures {measured:0.###} source units. Real distance <{def} mm>: ")
            { AllowSpaces = false });
            if (sr.Status != PromptStatus.OK && sr.Status != PromptStatus.None)
                return;
            string text = sr.Status == PromptStatus.OK && !string.IsNullOrWhiteSpace(sr.StringResult)
                ? sr.StringResult : def;
            if (!Calibration.TryParseDistance(text, out double mm))
            {
                ed.WriteMessage("\nCould not read a distance.");
                return;
            }

            Apply(ed, Calibration.FromDistance(measured, mm, "dimension"));
        }

        private static void Apply(Editor ed, Calibration cal)
        {
            Txn.Run((tr, db) => CalibrationStore.Save(tr, db, cal));
            if (IngestSession.Current != null)
                IngestSession.Current.Cal = cal;
            ed.WriteMessage($"\nCALIBRATED: {cal.Describe()} — persisted for this drawing's ingest " +
                            $"session. A 1000-unit source line now reads as {cal.ToMm(1000):0.#} mm.");
        }

        // ---- session status / review / build / cancel ----

        [CommandMethod("CCINGEST")]
        public void CcIngest()
        {
            Editor ed = Doc.Editor;
            CandidateModel m = IngestSession.Current;
            if (m == null)
            {
                Calibration cal = Txn.Run((tr, db) => CalibrationStore.Load(tr, db)) ?? new Calibration();
                ed.WriteMessage("\nNo ingest session. " + cal.Describe() +
                                "\nCCINGESTTEST classifies a built-in sample; the plan readers " +
                                "(single-line / image / DWG) arrive in Stages 22-24.");
                return;
            }
            IngestOverlay.Show(m);
            ed.WriteMessage("\n" + m.Listing());
        }

        [CommandMethod("CCINGESTREVIEW")]
        public void CcIngestReview()
        {
            Editor ed = Doc.Editor;
            CandidateModel m = IngestSession.Current;
            if (m == null)
            {
                ed.WriteMessage("\nNo ingest session to review — CCINGESTTEST builds a sample one.");
                return;
            }

            foreach (Candidate c in m.Items.Where(c => c.Status == CandidateStatus.Pending)
                                           .OrderBy(c => c.Seq).ToList())
            {
                bool next = false;
                while (!next)
                {
                    IngestOverlay.Show(m, c.Seq);
                    ed.WriteMessage($"\n— {c.Describe(m.Cal.Factor)}");

                    var pk = new PromptKeywordOptions(
                        $"\n{c.Label} [Accept/Reject/Fix/All/Skip/Quit] <Accept>: ");
                    foreach (string k in new[] { "Accept", "Reject", "Fix", "All", "Skip", "Quit" })
                        pk.Keywords.Add(k);
                    pk.Keywords.Default = "Accept";
                    pk.AllowNone = true;
                    PromptResult kr = ed.GetKeywords(pk);
                    if (kr.Status != PromptStatus.OK && kr.Status != PromptStatus.None)
                        goto done;
                    string choice = kr.Status == PromptStatus.OK ? kr.StringResult : "Accept";

                    switch (choice)
                    {
                        case "Accept":
                            c.Status = CandidateStatus.Accepted;
                            next = true;
                            break;
                        case "Reject":
                            c.Status = CandidateStatus.Rejected;   // its ghost disappears; nothing else existed
                            next = true;
                            break;
                        case "Skip":
                            next = true;
                            break;
                        case "All":
                            foreach (Candidate p in m.Items.Where(x => x.Status == CandidateStatus.Pending))
                                p.Status = CandidateStatus.Accepted;
                            goto done;
                        case "Quit":
                            goto done;
                        default:   // Fix — edit in place, then re-offer the same candidate
                            Fix(ed, m, c);
                            break;
                    }
                }
            }

        done:
            IngestOverlay.Show(m);
            ed.WriteMessage($"\nReview state: {m.CountOf(CandidateStatus.Accepted)} accepted · " +
                            $"{m.CountOf(CandidateStatus.Pending)} pending · " +
                            $"{m.CountOf(CandidateStatus.Rejected)} rejected. CCINGESTBUILD when ready.");
        }

        /// <summary>Per-element FIX: thickness/width, or retype (role, family, room type). A fixed
        /// candidate stays pending so the user confirms the fixed version explicitly.</summary>
        private static void Fix(Editor ed, CandidateModel m, Candidate c)
        {
            var pk = new PromptKeywordOptions("\nFix what [Width/Type/Back] <Back>: ");
            pk.Keywords.Add("Width");
            pk.Keywords.Add("Type");
            pk.Keywords.Add("Back");
            pk.Keywords.Default = "Back";
            pk.AllowNone = true;
            PromptResult kr = ed.GetKeywords(pk);
            string what = kr.Status == PromptStatus.OK ? kr.StringResult : "Back";

            if (what == "Width")
            {
                if (c.Kind == CandidateKind.Room || c.Kind == CandidateKind.Furniture)
                {
                    ed.WriteMessage("\nThis candidate has no width to edit.");
                    return;
                }
                var pd = new PromptDoubleOptions("\nNew width/thickness (real mm): ")
                { AllowNegative = false, AllowZero = false };
                PromptDoubleResult dr = ed.GetDouble(pd);
                if (dr.Status != PromptStatus.OK)
                    return;
                double src = m.Cal.FromMm(dr.Value);
                if (c.Kind == CandidateKind.Column)
                    c.SizeA = c.SizeB = src;
                else
                    c.Width = src;
                c.Note = (c.Note + " · width fixed by user").TrimStart(' ', '·');
                return;
            }
            if (what != "Type")
                return;

            switch (c.Kind)
            {
                case CandidateKind.Wall:
                    c.Role = c.Role == "EXT-WALLS" ? "INT-WALLS" : "EXT-WALLS";
                    ed.WriteMessage($"\n{c.Label} retyped to {c.Role}.");
                    break;
                case CandidateKind.Opening:
                    c.Family = c.Family == "door" ? "window" : "door";
                    ed.WriteMessage($"\n{c.Label} retyped to {c.Family}.");
                    break;
                case CandidateKind.Column:
                    c.Round = !c.Round;
                    ed.WriteMessage($"\n{c.Label} retyped to {(c.Round ? "round" : "rectangular")}.");
                    break;
                case CandidateKind.Room:
                    PromptResult rr = ed.GetString(new PromptStringOptions(
                        $"\nRoom type key <{(c.RoomType.Length > 0 ? c.RoomType : "other")}>: "));
                    if (rr.Status == PromptStatus.OK && !string.IsNullOrWhiteSpace(rr.StringResult))
                        c.RoomType = rr.StringResult.Trim().ToLowerInvariant();
                    break;
                default:
                    PromptResult fr = ed.GetString(new PromptStringOptions(
                        $"\nCatalog role <{c.Role}> (known: {string.Join(", ", PresetRouting.AllRoles().Take(12))}…): "));
                    if (fr.Status == PromptStatus.OK && !string.IsNullOrWhiteSpace(fr.StringResult))
                        c.Role = fr.StringResult.Trim().ToLowerInvariant();
                    break;
            }
            c.Note = (c.Note + " · retyped by user").TrimStart(' ', '·');
        }

        [CommandMethod("CCINGESTBUILD")]
        public void CcIngestBuild()
        {
            Editor ed = Doc.Editor;
            CandidateModel m = IngestSession.Current;
            if (m == null)
            {
                ed.WriteMessage("\nNo ingest session — nothing to build.");
                return;
            }
            int n = IngestBuilder.Plan(m).Count;
            if (n == 0)
            {
                ed.WriteMessage("\nNo ACCEPTED candidates — CCINGESTREVIEW first (option All bulk-accepts).");
                return;
            }

            var pk = new PromptKeywordOptions(
                $"\nBuild {n} accepted candidate(s) as CC objects? A checkpoint is taken first [Yes/No] <Yes>: ");
            pk.Keywords.Add("Yes");
            pk.Keywords.Add("No");
            pk.Keywords.Default = "Yes";
            pk.AllowNone = true;
            PromptResult kr = ed.GetKeywords(pk);
            if (kr.Status == PromptStatus.OK && kr.StringResult == "No")
            {
                ed.WriteMessage("\nBuild cancelled — the session is untouched.");
                return;
            }

            ed.WriteMessage("\n" + IngestBuilder.Build(m));
        }

        [CommandMethod("CCINGESTCANCEL")]
        public void CcIngestCancel()
        {
            IngestSession.Clear();
            Doc.Editor.WriteMessage("\nIngest session discarded — nothing was built; the source " +
                                    "geometry is untouched.");
        }

        // ---- the built-in sample feed (pipeline demo / acceptance test) ----

        /// <summary>Draw a small PLAIN sample plan (double-line walls, a column square, a door
        /// swing, a room label, a sofa block, a stray squiggle — none of it Glenley objects), then
        /// snapshot + classify it into an ingest session. This is the Stage-21 acceptance loop:
        /// overlay → review → build → verify, before the real readers exist.</summary>
        [CommandMethod("CCINGESTTEST")]
        public void CcIngestTest()
        {
            Editor ed = Doc.Editor;

            Point3d basePt = new Point3d(30000, 0, 0);
            if (!CarsonApp.Headless)
            {
                var po = new PromptPointOptions("\nSample base point <30000,0>: ") { AllowNone = true };
                PromptPointResult pr = ed.GetPoint(po);
                if (pr.Status == PromptStatus.OK)
                    basePt = pr.Value;
                else if (pr.Status != PromptStatus.None)
                    return;
            }

            List<ObjectId> made = Txn.Run((tr, db) => DrawSample(tr, db, basePt));

            var shapes = new List<SourceShape>();
            Txn.Run((tr, db) =>
            {
                foreach (ObjectId oid in made)
                {
                    SourceShape s = SourceShape.From(tr, tr.GetObject(oid, OpenMode.ForRead) as Entity);
                    if (s != null)
                        shapes.Add(s);
                }
            });

            // The sample is drawn in real mm, so it is classified at factor 1 regardless of any
            // stored calibration — the sample must stay self-consistent.
            CandidateModel m = IngestClassifier.Classify(shapes, new Calibration());
            m.SourceDesc = $"CCINGESTTEST sample ({shapes.Count} plain source shapes @ " +
                           $"{basePt.X:0},{basePt.Y:0}, drawn in mm)";
            IngestSession.Current = m;
            IngestOverlay.Show(m);
            ed.WriteMessage("\n" + m.Listing());
        }

        /// <summary>The sample source: a 4.2×3.2 m room in 230 double-line walls, a 115 internal
        /// wall, a 300 column square, a 900 door swing, a KITCHEN label, a sofa block, a squiggle.
        /// All PLAIN entities on generic P-* layers — nothing Glenley-tagged.</summary>
        private static List<ObjectId> DrawSample(Transaction tr, Database db, Point3d b)
        {
            var made = new List<ObjectId>();
            foreach (string layer in new[] { "P-WALL", "P-COL", "P-DOOR", "P-TXT", "P-FURN", "P-MISC" })
                LayerStandards.EnsureLayer(tr, db, layer);

            ObjectId Add(Entity e, string layer)
            {
                e.SetDatabaseDefaults();
                e.Layer = layer;
                ObjectId id = Txn.AppendToModelSpace(tr, db, e);
                made.Add(id);
                return id;
            }
            Point3d P(double x, double y) => new Point3d(b.X + x, b.Y + y, 0);
            void Lines(string layer, params double[][] xy)
            {
                foreach (double[] s in xy)
                    Add(new Line(P(s[0], s[1]), P(s[2], s[3])), layer);
            }

            // Exterior 230 walls as face-line pairs; interior 115 pair at x=2100.
            Lines("P-WALL",
                new[] { 0.0, 0, 4200, 0 }, new[] { 0.0, 230, 4200, 230 },          // bottom
                new[] { 0.0, 2970, 4200, 2970 }, new[] { 0.0, 3200, 4200, 3200 },  // top
                new[] { 0.0, 0, 0, 3200 }, new[] { 230.0, 0, 230, 3200 },          // left
                new[] { 4200.0, 0, 4200, 3200 }, new[] { 3970.0, 0, 3970, 3200 },  // right
                new[] { 2042.5, 230, 2042.5, 2970 }, new[] { 2157.5, 230, 2157.5, 2970 }); // internal

            // Column: 300 square at the internal wall's top junction.
            var col = new Polyline();
            double[][] sq = { new[] { 1950.0, 2650 }, new[] { 2250.0, 2650 },
                              new[] { 2250.0, 2950 }, new[] { 1950.0, 2950 } };
            for (int i = 0; i < sq.Length; i++)
                col.AddVertexAt(i, new Point2d(b.X + sq[i][0], b.Y + sq[i][1]), 0, 0, 0);
            col.Closed = true;
            Add(col, "P-COL");

            // Door swing: hinge on the internal wall's right face, 900 leaf, 90° sweep.
            Add(new Arc(P(2157.5, 1000), 900, 0, Math.PI / 2), "P-DOOR");

            // Room label in the left half.
            Add(new DBText { TextString = "KITCHEN", Height = 200, Position = P(1000, 1600) }, "P-TXT");

            // A sofa block (created on demand) in the right half.
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            ObjectId defId;
            if (bt.Has("CC_SRC_SOFA"))
            {
                defId = bt["CC_SRC_SOFA"];
            }
            else
            {
                bt.UpgradeOpen();
                var def = new BlockTableRecord { Name = "CC_SRC_SOFA" };
                defId = bt.Add(def);
                tr.AddNewlyCreatedDBObject(def, true);
                var rect = new Polyline();
                rect.AddVertexAt(0, new Point2d(-900, -375), 0, 0, 0);
                rect.AddVertexAt(1, new Point2d(900, -375), 0, 0, 0);
                rect.AddVertexAt(2, new Point2d(900, 375), 0, 0, 0);
                rect.AddVertexAt(3, new Point2d(-900, 375), 0, 0, 0);
                rect.Closed = true;
                def.AppendEntity(rect);
                tr.AddNewlyCreatedDBObject(rect, true);
            }
            Add(new BlockReference(P(3050, 1600), defId), "P-FURN");

            // A stray squiggle nothing should claim — must surface as "unclassified — review".
            var squig = new Polyline();
            double[][] zz = { new[] { 500.0, 3500 }, new[] { 700.0, 3700 },
                              new[] { 900.0, 3500 }, new[] { 1100.0, 3800 } };
            for (int i = 0; i < zz.Length; i++)
                squig.AddVertexAt(i, new Point2d(b.X + zz[i][0], b.Y + zz[i][1]), 0, 0, 0);
            Add(squig, "P-MISC");

            return made;
        }
    }
}
