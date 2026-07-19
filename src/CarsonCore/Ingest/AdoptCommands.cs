using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.AdoptCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Stage 24 commands — adopt a pre-existing non-Glenley DWG into CC smart objects:
    ///   CCADOPT      scan the active drawing (All / a Selection) or a side-loaded File; the core
    ///                classifier recovers walls (parallel-line pairs + single-line fallback),
    ///                columns, openings, furniture and labels; AdoptPlanRule derives the
    ///                structure (merged walls, EXT/INT by loop adjacency, rooms, gap openings,
    ///                dimension verification, layer map); already-built objects are skipped
    ///                (idempotent). Review + build via the usual CCINGESTREVIEW / CCINGESTBUILD.
    ///   CCADOPTTEST  draw the built-in vanilla 2BHK (double-line walls, swings, labels, dims,
    ///                a column, a mystery block) and adopt it — the acceptance loop.
    /// Faithful reconstruction: unrecognized geometry is FLAGGED, never deleted or reinterpreted.
    /// </summary>
    public class AdoptCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        [CommandMethod("CCADOPT")]
        public void CcAdopt()
        {
            Editor ed = Doc.Editor;

            string mode = "All";
            if (!CarsonApp.Headless)
            {
                var pk = new PromptKeywordOptions("\nAdopt what [All/Selection/File] <All>: ");
                pk.Keywords.Add("All");
                pk.Keywords.Add("Selection");
                pk.Keywords.Add("File");
                pk.Keywords.Default = "All";
                pk.AllowNone = true;
                PromptResult kr = ed.GetKeywords(pk);
                if (kr.Status != PromptStatus.OK && kr.Status != PromptStatus.None)
                    return;
                mode = kr.Status == PromptStatus.OK ? kr.StringResult : "All";
            }

            var shapes = new List<SourceShape>();
            string sourceDesc;
            if (mode == "File")
            {
                var pfo = new PromptOpenFileOptions("Select the DWG to adopt")
                { Filter = "Drawings (*.dwg)|*.dwg" };
                PromptFileNameResult pf = ed.GetFileNameForOpen(pfo);
                if (pf.Status != PromptStatus.OK || !File.Exists(pf.StringResult))
                    return;
                try
                {
                    using (var src = new Database(false, true))
                    {
                        src.ReadDwgFile(pf.StringResult, FileShare.Read, true, "");
                        using (Transaction tr = src.TransactionManager.StartTransaction())
                        {
                            Collect(tr, src, null, shapes);
                            tr.Commit();
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    ed.WriteMessage($"\nCould not read {Path.GetFileName(pf.StringResult)}: {ex.Message}");
                    return;
                }
                sourceDesc = $"adopted from {Path.GetFileName(pf.StringResult)} (candidates build " +
                             "into THIS drawing at the file's coordinates)";
            }
            else if (mode == "Selection")
            {
                PromptSelectionResult sel = ed.GetSelection(new PromptSelectionOptions
                { MessageForAdding = "\nSelect the geometry to adopt: " });
                if (sel.Status != PromptStatus.OK)
                    return;
                ObjectId[] picked = sel.Value.GetObjectIds();
                Txn.Run((tr, db) => Collect(tr, db, picked, shapes));
                sourceDesc = $"adopted from a selection ({shapes.Count} plain source shapes)";
            }
            else
            {
                Txn.Run((tr, db) => Collect(tr, db, null, shapes));
                sourceDesc = $"adopted from the active drawing ({shapes.Count} plain source shapes)";
            }

            if (shapes.Count == 0)
            {
                ed.WriteMessage("\nNothing to adopt — no plain (non-Glenley) geometry found.");
                return;
            }

            Calibration cal = Txn.Run((tr, db) => CalibrationStore.Load(tr, db)) ?? new Calibration();
            CandidateModel m = Adopt(shapes, cal);
            m.SourceDesc = sourceDesc;
            if (cal.Method == "default")
                m.Notes.Add("units assumed to be millimetres — CCCALIBRATE first if the source " +
                            "uses other units (metres, feet, …)");

            Txn.Run((tr, db) => AdoptDedupe.Run(tr, db, m));
            IngestSession.Current = m;
            IngestOverlay.Show(m);
            ed.WriteMessage("\n" + m.Listing());
        }

        /// <summary>The adopt classification: core rules recover the pieces, the post rule
        /// derives the structure. Shared with the eval so behaviour can never drift.</summary>
        internal static CandidateModel Adopt(List<SourceShape> shapes, Calibration cal)
            => IngestClassifier.Classify(shapes, cal,
                modalityRules: null, postRules: new IIngestRule[] { new AdoptPlanRule() });

        private static void Collect(Transaction tr, Database db, ObjectId[] onlyIds,
                                    List<SourceShape> shapes)
        {
            IEnumerable<ObjectId> ids;
            if (onlyIds != null)
            {
                ids = onlyIds;
            }
            else
            {
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                ids = ms.Cast<ObjectId>();
            }
            foreach (ObjectId oid in ids)
            {
                SourceShape s = SourceShape.From(tr, tr.GetObject(oid, OpenMode.ForRead) as Entity);
                if (s != null)
                    shapes.Add(s);   // Glenley objects come back null — never adoption source
            }
        }

        /// <summary>Draw the vanilla 2BHK sample (plain double-line geometry, zero Glenley
        /// objects) and adopt it — the Stage-24 acceptance loop in one command.</summary>
        [CommandMethod("CCADOPTTEST")]
        public void CcAdoptTest()
        {
            Editor ed = Doc.Editor;

            Point3d basePt = new Point3d(30000, -15000, 0);
            if (!CarsonApp.Headless)
            {
                var po = new PromptPointOptions("\nSample base point <30000,-15000>: ") { AllowNone = true };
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

            CandidateModel m = Adopt(shapes, new Calibration());
            m.SourceDesc = $"CCADOPTTEST vanilla 2BHK ({shapes.Count} plain source shapes @ " +
                           $"{basePt.X:0},{basePt.Y:0})";
            Txn.Run((tr, db) => AdoptDedupe.Run(tr, db, m));
            IngestSession.Current = m;
            IngestOverlay.Show(m);
            ed.WriteMessage("\n" + m.Listing());
        }

        /// <summary>Real entities for the sample — same coordinate table the eval's pure shapes
        /// come from (AdoptSample), so the two can never drift apart.</summary>
        private static List<ObjectId> DrawSample(Transaction tr, Database db, Point3d b)
        {
            var made = new List<ObjectId>();
            foreach (string layer in new[] { "A-WALL", "DOOR", "TEXT", "DIM", "S-COL", "MISC" })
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

            for (int i = 0; i < SingleLineSample.Lines.Length; i++)
            {
                double[] l = SingleLineSample.Lines[i];
                double half = (i < SingleLineSample.OuterLineCount ? 230.0 : 115.0) / 2;
                Point3d a = P(l[0], l[1]), c = P(l[2], l[3]);
                Vector3d d = (c - a).GetNormal();
                var nrm = new Vector3d(-d.Y, d.X, 0);
                Add(new Line(a + nrm * half, c + nrm * half), "A-WALL");
                Add(new Line(a - nrm * half, c - nrm * half), "A-WALL");
            }
            foreach (double[] a in SingleLineSample.Arcs)
                Add(new Arc(P(a[0], a[1]), a[2], a[3] * Math.PI / 180, a[4] * Math.PI / 180), "DOOR");
            foreach ((double x, double y, string text) in SingleLineSample.Labels)
                Add(new DBText { TextString = text, Height = 250, Position = P(x, y) }, "TEXT");
            foreach (double[] d in SingleLineSample.Dims)
                Add(new AlignedDimension(P(d[0], d[1]), P(d[2], d[3]), P(d[4], d[5]), "",
                                         db.Dimstyle), "DIM");

            var col = new Polyline();
            double[][] sq = { new[] { 3850.0, 3850 }, new[] { 4150.0, 3850 },
                              new[] { 4150.0, 4150 }, new[] { 3850.0, 4150 } };
            for (int i = 0; i < sq.Length; i++)
                col.AddVertexAt(i, new Point2d(b.X + sq[i][0], b.Y + sq[i][1]), 0, 0, 0);
            col.Closed = true;
            Add(col, "S-COL");

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            ObjectId defId;
            if (bt.Has("MYSTERY-01"))
            {
                defId = bt["MYSTERY-01"];
            }
            else
            {
                bt.UpgradeOpen();
                var def = new BlockTableRecord { Name = "MYSTERY-01" };
                defId = bt.Add(def);
                tr.AddNewlyCreatedDBObject(def, true);
                var zig = new Polyline();
                zig.AddVertexAt(0, new Point2d(-200, -200), 0, 0, 0);
                zig.AddVertexAt(1, new Point2d(0, 200), 0, 0, 0);
                zig.AddVertexAt(2, new Point2d(200, -200), 0, 0, 0);
                def.AppendEntity(zig);
                tr.AddNewlyCreatedDBObject(zig, true);
            }
            Add(new BlockReference(P(8000, 6500), defId), "MISC");
            return made;
        }
    }
}
