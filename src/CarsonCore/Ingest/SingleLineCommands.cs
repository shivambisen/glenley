using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.SingleLineCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Stage 22 commands — single-line plan → CC on the Stage-21 pipeline:
    ///   CCTRACE / CCFROMSINGLELINE  select the centerline entities (or pick a layer), choose the
    ///                               default thicknesses, and get the candidate model + ghost
    ///                               dry-run; then CCINGESTREVIEW / CCINGESTBUILD as usual.
    ///   CCTRACETEST                 draw the built-in single-line 2BHK sample and trace it.
    /// </summary>
    public class SingleLineCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        [CommandMethod("CCTRACE")]
        public void CcTrace() => Trace();

        /// <summary>Alias — the stage's long name for the same flow.</summary>
        [CommandMethod("CCFROMSINGLELINE")]
        public void CcFromSingleLine() => Trace();

        private static void Trace()
        {
            Editor ed = Doc.Editor;

            // -- what is the plan: a selection, or everything on a layer --
            var pk = new PromptKeywordOptions("\nSingle-line plan from [Selection/Layer] <Selection>: ");
            pk.Keywords.Add("Selection");
            pk.Keywords.Add("Layer");
            pk.Keywords.Default = "Selection";
            pk.AllowNone = true;
            PromptResult kr = ed.GetKeywords(pk);
            if (kr.Status != PromptStatus.OK && kr.Status != PromptStatus.None)
                return;
            bool byLayer = kr.Status == PromptStatus.OK && kr.StringResult == "Layer";

            var picked = new List<ObjectId>();
            if (byLayer)
            {
                var peo = new PromptEntityOptions("\nPick one entity on the single-line layer: ");
                PromptEntityResult per = ed.GetEntity(peo);
                if (per.Status != PromptStatus.OK)
                    return;
                string layer = "";
                Txn.Run((tr, db) =>
                {
                    layer = ((Entity)tr.GetObject(per.ObjectId, OpenMode.ForRead)).Layer;
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                    foreach (ObjectId oid in ms)
                        if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent
                            && string.Equals(ent.Layer, layer, StringComparison.OrdinalIgnoreCase))
                            picked.Add(oid);
                });
                ed.WriteMessage($"\n{picked.Count} entities on layer {layer}.");
            }
            else
            {
                PromptSelectionResult sel = ed.GetSelection(new PromptSelectionOptions
                { MessageForAdding = "\nSelect the single-line plan (centerlines; dims/labels welcome): " });
                if (sel.Status != PromptStatus.OK)
                    return;
                picked.AddRange(sel.Value.GetObjectIds());
            }
            if (picked.Count == 0)
            {
                ed.WriteMessage("\nNothing to trace.");
                return;
            }

            // -- default thicknesses (per-wall override later in the dry-run review) --
            double extMm = AskWidth(ed, "Exterior wall thickness", Config.WallWidthPresets[0]);
            if (extMm <= 0) return;
            double intMm = AskWidth(ed, "Interior wall thickness",
                Config.WallWidthPresets.Length > 1 ? Config.WallWidthPresets[1] : Config.WallWidthPresets[0]);
            if (intMm <= 0) return;

            Calibration cal = Txn.Run((tr, db) => CalibrationStore.Load(tr, db)) ?? new Calibration();

            // -- snapshot the picked entities + sweep dims/labels/symbols around them --
            List<SourceShape> shapes = Snapshot(picked, cal);
            if (shapes.Count == 0)
            {
                ed.WriteMessage("\nNo usable source geometry (Glenley objects are not ingest source).");
                return;
            }

            CandidateModel m = IngestClassifier.Classify(shapes, cal,
                new IIngestRule[] { new SingleLineNetworkRule(extMm, intMm) });
            m.SourceDesc = $"single-line plan ({shapes.Count} source shapes, defaults " +
                           $"EXT {extMm:0}/INT {intMm:0} mm)";
            IngestSession.Current = m;
            IngestOverlay.Show(m);
            ed.WriteMessage("\n" + m.Listing());
        }

        private static double AskWidth(Editor ed, string what, double def)
        {
            var pd = new PromptDoubleOptions($"\n{what} (real mm) <{def:0}>: ")
            { DefaultValue = def, UseDefaultValue = true, AllowNegative = false, AllowZero = false };
            PromptDoubleResult r = ed.GetDouble(pd);
            return r.Status == PromptStatus.OK ? r.Value : -1;
        }

        /// <summary>Snapshot the picked entities, then sweep model space for the dimensions, text
        /// labels and door/window symbols AROUND the plan (they usually live on other layers) —
        /// bounded by the plan's extents so the rest of the drawing stays out of it.</summary>
        private static List<SourceShape> Snapshot(List<ObjectId> picked, Calibration cal)
        {
            var shapes = new List<SourceShape>();
            var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Txn.Run((tr, db) =>
            {
                foreach (ObjectId oid in picked)
                {
                    SourceShape s = SourceShape.From(tr, tr.GetObject(oid, OpenMode.ForRead) as Entity);
                    if (s != null && have.Add(s.Id))
                        shapes.Add(s);
                }

                // Extents of the centerline geometry, inflated 2.5 m (real) for the dim strings.
                var linePts = shapes.Where(s => s.Kind == "line" || s.Kind == "polyline")
                                    .SelectMany(s => s.Pts).ToList();
                if (linePts.Count == 0)
                    return;
                double pad = 2500.0 / (cal.Factor > 1e-12 ? cal.Factor : 1.0);
                double nx = linePts.Min(p => p.X) - pad, xx = linePts.Max(p => p.X) + pad;
                double ny = linePts.Min(p => p.Y) - pad, xy = linePts.Max(p => p.Y) + pad;

                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                foreach (ObjectId oid in ms)
                {
                    SourceShape s = SourceShape.From(tr, tr.GetObject(oid, OpenMode.ForRead) as Entity);
                    if (s == null || !(s.Kind == "dimension" || s.Kind == "text"
                                       || s.Kind == "arc" || s.Kind == "block"))
                        continue;
                    if (s.Anchor.X < nx || s.Anchor.X > xx || s.Anchor.Y < ny || s.Anchor.Y > xy)
                        continue;
                    if (have.Add(s.Id))
                        shapes.Add(s);
                }
            });
            return shapes;
        }

        // ---- the built-in sample (acceptance loop before real single-line plans arrive) ----

        /// <summary>Draw the synthetic single-line 2BHK (centerlines with door gaps + swings,
        /// true dimensions, room labels — plain entities only) and trace it through the pipeline.</summary>
        [CommandMethod("CCTRACETEST")]
        public void CcTraceTest()
        {
            Editor ed = Doc.Editor;

            Point3d basePt = new Point3d(30000, 15000, 0);
            if (!CarsonApp.Headless)
            {
                var po = new PromptPointOptions("\nSample base point <30000,15000>: ") { AllowNone = true };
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

            // The sample is drawn true mm — classified at factor 1 by design.
            CandidateModel m = IngestClassifier.Classify(shapes, new Calibration(),
                new IIngestRule[] { new SingleLineNetworkRule(230, 115) });
            m.SourceDesc = $"CCTRACETEST single-line 2BHK ({shapes.Count} source shapes @ " +
                           $"{basePt.X:0},{basePt.Y:0})";
            IngestSession.Current = m;
            IngestOverlay.Show(m);
            ed.WriteMessage("\n" + m.Listing());
        }

        private static List<ObjectId> DrawSample(Transaction tr, Database db, Point3d b)
        {
            var made = new List<ObjectId>();
            foreach (string layer in new[] { "P-SL", "P-DOOR", "P-TXT", "P-DIM" })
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

            foreach (double[] l in SingleLineSample.Lines)
                Add(new Line(P(l[0], l[1]), P(l[2], l[3])), "P-SL");
            foreach (double[] a in SingleLineSample.Arcs)
                Add(new Arc(P(a[0], a[1]), a[2], a[3] * Math.PI / 180, a[4] * Math.PI / 180), "P-DOOR");
            foreach ((double x, double y, string text) in SingleLineSample.Labels)
                Add(new DBText { TextString = text, Height = 250, Position = P(x, y) }, "P-TXT");
            foreach (double[] d in SingleLineSample.Dims)
                Add(new AlignedDimension(P(d[0], d[1]), P(d[2], d[3]), P(d[4], d[5]), "",
                                         db.Dimstyle), "P-DIM");
            return made;
        }
    }
}
