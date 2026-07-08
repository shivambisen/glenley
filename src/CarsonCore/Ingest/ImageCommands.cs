using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.ImageCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Stage 23 commands — raster plan → CC via the Phase-4 vision LLM:
    ///   CCFROMIMAGE   attach the image as an underlay, MANDATORY scale calibration (two picked
    ///                 points + a real distance, or an AI-read printed dimension), vision
    ///                 vectorizes the plan, candidates ghost ON the image for review, and the
    ///                 usual CCINGESTREVIEW / CCINGESTBUILD materializes at REAL mm.
    ///   CCIMAGETEST   run the identical pipeline on a canned vision response — no key, no photo.
    /// Nothing is built until the user accepts; the underlay is never modified beyond its scale.
    /// </summary>
    public class ImageCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        private const double ExtDefaultMm = 230, IntDefaultMm = 115;

        [CommandMethod("CCFROMIMAGE")]
        public void CcFromImage()
        {
            Editor ed = Doc.Editor;
            if (CarsonApp.Headless)
            {
                ed.WriteMessage("\nCCFROMIMAGE needs the interactive editor (file dialog, picks, AI).");
                return;
            }
            if (!LlmAuth.CredentialsAvailable(out string credErr))
            {
                ed.WriteMessage($"\nAI vision is not available: {credErr}");
                return;
            }

            // -- the image --
            var pfo = new PromptOpenFileOptions("Select the floor-plan image")
            {
                Filter = "Plan images (*.png, *.jpg, *.jpeg, *.webp, *.gif)|" +
                         "*.png;*.jpg;*.jpeg;*.webp;*.gif",
            };
            PromptFileNameResult pf = ed.GetFileNameForOpen(pfo);
            if (pf.Status != PromptStatus.OK || !File.Exists(pf.StringResult))
                return;
            string path = pf.StringResult;

            var po = new PromptPointOptions("\nUnderlay base point (its bottom-left corner) <0,0>: ")
            { AllowNone = true };
            PromptPointResult pp = ed.GetPoint(po);
            if (pp.Status != PromptStatus.OK && pp.Status != PromptStatus.None)
                return;
            Point3d basePt = pp.Status == PromptStatus.OK ? pp.Value : Point3d.Origin;

            // Attach at a NOMINAL scale first (longest side = 10 m) so the user can see and pick
            // on it; the mandatory calibration below rescales it to true millimetres.
            ObjectId imgId = AttachImage(path, basePt, out double wPx, out double hPx);
            if (imgId.IsNull)
            {
                ed.WriteMessage("\nCould not attach the image (unsupported or unreadable file).");
                return;
            }
            double s0 = 10000.0 / Math.Max(wPx, hPx);
            SetImageScale(imgId, basePt, wPx, hPx, s0);
            ed.WriteMessage($"\nUnderlay attached ({wPx:0}x{hPx:0} px, shown at a nominal scale).");

            // -- AI vision --
            ed.WriteMessage($"\nReading the plan with AI vision ({LlmClient.Model}) — this can take " +
                            "a minute…");
            ImagePlan.PlanData data;
            try
            {
                string raw = CallVision(path);
                data = ImagePlan.Parse(raw);
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage($"\nVision read failed (nothing was built): {ex.Message}" +
                                "\nThe underlay stays attached — fix the image/credentials and rerun.");
                return;
            }
            ed.WriteMessage($"\nVision read: {data.Walls.Count} wall run(s), {data.Openings.Count} " +
                            $"opening(s), {data.Labels.Count} label(s), {data.Dims.Count} printed " +
                            $"dimension(s), {data.Columns.Count} column(s), {data.Furniture.Count} " +
                            "furniture symbol(s).");

            // -- MANDATORY calibration: everything must land in real-world millimetres --
            double mmPerPx = Calibrate(ed, data, basePt, s0);
            if (mmPerPx <= 0)
            {
                ed.WriteMessage("\nCalibration is mandatory for image ingestion — nothing was " +
                                "interpreted. Rerun CCFROMIMAGE when ready.");
                return;
            }
            SetImageScale(imgId, basePt, wPx, hPx, mmPerPx);   // the underlay is now true-size mm
            Txn.Run((tr, db) => CalibrationStore.Save(tr, db,
                new Calibration { Factor = 1.0, Method = $"image underlay ({mmPerPx:0.###} mm/px)",
                                  At = DateTime.Now }));
            ed.WriteMessage($"\nCALIBRATED: {mmPerPx:0.###} mm per pixel — the underlay was rescaled " +
                            "to true size; 1 drawing unit = 1 mm.");

            // -- pixels → candidates on the Stage-21/22 pipeline --
            var map = new ImagePlan.PxMap(basePt, mmPerPx, hPx);
            CandidateModel m = IngestClassifier.Classify(ImagePlan.ToShapes(data, map),
                new Calibration { Factor = 1.0, Method = "image" },
                new IIngestRule[] { new SingleLineNetworkRule(ExtDefaultMm, IntDefaultMm),
                                    new ImagePointsRule(data, map) });
            m.SourceDesc = $"image plan '{Path.GetFileName(path)}' ({wPx:0}x{hPx:0} px @ " +
                           $"{mmPerPx:0.###} mm/px)";
            if (data.Dims.Count == 0)
                m.Notes.Add("SCALE WARNING: no printed dimensions were read — the scale rests on " +
                            "your calibration alone; measure a known span before building");
            IngestSession.Current = m;
            IngestOverlay.Show(m);
            ed.WriteMessage("\n" + m.Listing());
            ed.WriteMessage("\nThe ghosts overlay the image — check the fit, then CCINGESTREVIEW " +
                            "(fix widths/types per element) and CCINGESTBUILD. Nothing is built " +
                            "until you accept.");
        }

        /// <summary>The whole image pipeline, non-interactive — the executor's ingest_image_plan
        /// tool runs this on the image the user attached in chat. Scale is MANDATORY: an explicit
        /// mm-per-pixel wins; else the longest printed dimension the vision pass read; else the
        /// call fails with instructions (never guess a scale). Returns the candidate listing.</summary>
        internal static string RunPipeline(string path, Point3d basePt, double? mmPerPxOverride)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return "error: no image to ingest — the user must attach one in the chat (+IMAGE " +
                       "or paste), or pass path to an image file";

            ObjectId imgId = AttachImage(path, basePt, out double wPx, out double hPx);
            if (imgId.IsNull)
                return "error: the image could not be attached as an underlay (unsupported or " +
                       "unreadable file)";
            double s0 = 10000.0 / Math.Max(wPx, hPx);
            SetImageScale(imgId, basePt, wPx, hPx, s0);

            ImagePlan.PlanData data;
            try { data = ImagePlan.Parse(CallVision(path)); }
            catch (System.Exception ex)
            {
                return "error: vision read failed — nothing was interpreted; the underlay stays " +
                       "attached. " + ex.Message;
            }

            double mmPerPx;
            if (mmPerPxOverride is double given && given > 0)
            {
                mmPerPx = given;
            }
            else
            {
                ImagePlan.AiDim best = data.Dims
                    .OrderByDescending(d => Math.Sqrt((d.X2 - d.X1) * (d.X2 - d.X1)
                                                      + (d.Y2 - d.Y1) * (d.Y2 - d.Y1)))
                    .FirstOrDefault(d => d.ValueMm > 0);
                double span = best == null ? 0
                    : Math.Sqrt((best.X2 - best.X1) * (best.X2 - best.X1)
                                + (best.Y2 - best.Y1) * (best.Y2 - best.Y1));
                if (best == null || span < 1)
                    return "error: scale is mandatory and unknown — no printed dimension was " +
                           "readable in the image. Ask the user for a known real distance and " +
                           "pass mm_per_px (real mm of a span ÷ its pixel length), or have them " +
                           "run CCFROMIMAGE and calibrate by picking two points.";
                mmPerPx = best.ValueMm / span;
            }

            SetImageScale(imgId, basePt, wPx, hPx, mmPerPx);
            Txn.Run((tr, db) => CalibrationStore.Save(tr, db,
                new Calibration { Factor = 1.0, Method = $"image underlay ({mmPerPx:0.###} mm/px)",
                                  At = DateTime.Now }));

            var map = new ImagePlan.PxMap(basePt, mmPerPx, hPx);
            CandidateModel m = IngestClassifier.Classify(ImagePlan.ToShapes(data, map),
                new Calibration { Factor = 1.0, Method = "image" },
                new IIngestRule[] { new SingleLineNetworkRule(ExtDefaultMm, IntDefaultMm),
                                    new ImagePointsRule(data, map) });
            m.SourceDesc = $"chat image '{Path.GetFileName(path)}' ({wPx:0}x{hPx:0} px @ " +
                           $"{mmPerPx:0.###} mm/px)";
            if (data.Dims.Count == 0)
                m.Notes.Add("SCALE WARNING: no printed dimensions were read — the scale rests on " +
                            "the given mm_per_px alone; measure a known span before building");
            IngestSession.Current = m;
            IngestOverlay.Show(m);
            return m.Listing() + "\nGhosts overlay the underlay at true mm. NOTHING was built — " +
                   "the user reviews with CCINGESTREVIEW and builds with CCINGESTBUILD.";
        }

        // ---- calibration (mandatory) ----

        /// <summary>mm-per-pixel from two picked points + a typed real distance, or from the
        /// longest AI-read printed dimension. Returns ≤0 when the user backs out.</summary>
        private static double Calibrate(Editor ed, ImagePlan.PlanData data, Point3d basePt, double s0)
        {
            ImagePlan.AiDim best = data.Dims
                .OrderByDescending(d => Math.Sqrt((d.X2 - d.X1) * (d.X2 - d.X1)
                                                  + (d.Y2 - d.Y1) * (d.Y2 - d.Y1)))
                .FirstOrDefault(d => d.ValueMm > 0);

            var pk = new PromptKeywordOptions(best != null
                ? "\nCalibrate the scale [Points/AIdimension] <AIdimension>: "
                : "\nCalibrate the scale [Points] <Points>: ");
            pk.Keywords.Add("Points");
            if (best != null)
                pk.Keywords.Add("AIdimension");
            pk.Keywords.Default = best != null ? "AIdimension" : "Points";
            pk.AllowNone = true;
            PromptResult kr = ed.GetKeywords(pk);
            if (kr.Status != PromptStatus.OK && kr.Status != PromptStatus.None)
                return -1;
            string mode = kr.Status == PromptStatus.OK ? kr.StringResult : pk.Keywords.Default;

            if (mode == "AIdimension" && best != null)
            {
                double span = Math.Sqrt((best.X2 - best.X1) * (best.X2 - best.X1)
                                        + (best.Y2 - best.Y1) * (best.Y2 - best.Y1));
                if (span < 1)
                    return -1;
                ed.WriteMessage($"\nUsing the longest printed dimension the AI read: {best.ValueMm:0} " +
                                $"mm across {span:0} px.");
                return best.ValueMm / span;
            }

            PromptPointResult p1 = ed.GetPoint(new PromptPointOptions(
                "\nFirst point of a KNOWN span on the image: "));
            if (p1.Status != PromptStatus.OK)
                return -1;
            PromptPointResult p2 = ed.GetPoint(new PromptPointOptions("\nSecond point: ")
            { UseBasePoint = true, BasePoint = p1.Value });
            if (p2.Status != PromptStatus.OK)
                return -1;
            double worldDist = p1.Value.DistanceTo(p2.Value);
            if (worldDist < 1e-9)
                return -1;
            PromptResult sr = ed.GetString(new PromptStringOptions(
                "\nReal distance for that span (e.g. 3000, 3.5m, 12ft): ") { AllowSpaces = false });
            if (sr.Status != PromptStatus.OK || !Calibration.TryParseDistance(sr.StringResult, out double mm))
                return -1;
            double pxDist = worldDist / s0;   // the underlay is still at the nominal scale here
            return mm / pxDist;
        }

        // ---- raster underlay plumbing ----

        private static ObjectId AttachImage(string path, Point3d basePt, out double wPx, out double hPx)
        {
            double w = 0, h = 0;
            ObjectId imgId = ObjectId.Null;
            try
            {
                Txn.Run((tr, db) =>
                {
                    LayerStandards.EnsureLayer(tr, db, "P-IMAGE");
                    ObjectId dictId = RasterImageDef.GetImageDictionary(db);
                    if (dictId.IsNull)
                        dictId = RasterImageDef.CreateImageDictionary(db);
                    var dict = (DBDictionary)tr.GetObject(dictId, OpenMode.ForWrite);

                    string stem = Path.GetFileNameWithoutExtension(path);
                    string key = stem;
                    int n = 1;
                    while (dict.Contains(key))
                        key = $"{stem}-{++n}";

                    var def = new RasterImageDef { SourceFileName = path };
                    def.Load();
                    ObjectId defId = dict.SetAt(key, def);
                    tr.AddNewlyCreatedDBObject(def, true);
                    w = def.Size.X;
                    h = def.Size.Y;

                    var img = new RasterImage { ImageDefId = defId, ShowImage = true };
                    img.SetDatabaseDefaults();
                    img.Layer = "P-IMAGE";
                    img.Orientation = new CoordinateSystem3d(basePt,
                        Vector3d.XAxis * w, Vector3d.YAxis * h);   // placeholder; scaled just below
                    imgId = Txn.AppendToModelSpace(tr, db, img);
                    img.AssociateRasterDef(def);
                });
            }
            catch
            {
                imgId = ObjectId.Null;
            }
            wPx = w;
            hPx = h;
            return imgId;
        }

        private static void SetImageScale(ObjectId imgId, Point3d basePt, double wPx, double hPx,
                                          double unitsPerPx)
        {
            Txn.Run((tr, db) =>
            {
                var img = (RasterImage)tr.GetObject(imgId, OpenMode.ForWrite);
                img.Orientation = new CoordinateSystem3d(basePt,
                    Vector3d.XAxis * (wPx * unitsPerPx), Vector3d.YAxis * (hPx * unitsPerPx));
            });
        }

        // ---- the vision call (the ONLY non-deterministic piece of the modality) ----

        private static string CallVision(string imagePath)
        {
            var messages = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "image",
                            ["source"] = new JsonObject
                            {
                                ["type"] = "base64",
                                ["media_type"] = MediaType(imagePath),
                                ["data"] = Convert.ToBase64String(File.ReadAllBytes(imagePath)),
                            },
                        },
                        new JsonObject { ["type"] = "text", ["text"] = ImagePlan.VisionPrompt },
                    },
                },
            };

            // Task.Run keeps the awaits off AutoCAD's context so blocking here cannot deadlock.
            (JsonArray content, string _) = System.Threading.Tasks.Task.Run(() =>
                LlmClient.ChatTurnAsync(messages,
                    "You extract structured floor-plan data from images. Output JSON only.",
                    null, _ => { })).GetAwaiter().GetResult();

            var sb = new StringBuilder();
            foreach (JsonObject block in content.OfType<JsonObject>())
                if (block["type"]?.ToString() == "text")
                    sb.Append(block["text"]?.ToString());
            return sb.ToString();
        }

        private static string MediaType(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".png": return "image/png";
                case ".webp": return "image/webp";
                case ".gif": return "image/gif";
                default: return "image/jpeg";
            }
        }

        // ---- the canned acceptance loop (no key, no photo, works headless) ----

        /// <summary>Run the full image pipeline on the built-in canned vision response — parse →
        /// pixel map → network + point rules → session. What CCFROMIMAGE does after the LLM
        /// answers, byte for byte.</summary>
        [CommandMethod("CCIMAGETEST")]
        public void CcImageTest()
        {
            Editor ed = Doc.Editor;

            Point3d basePt = new Point3d(30000, 30000, 0);
            if (!CarsonApp.Headless)
            {
                var po = new PromptPointOptions("\nSample base point <30000,30000>: ") { AllowNone = true };
                PromptPointResult pr = ed.GetPoint(po);
                if (pr.Status == PromptStatus.OK)
                    basePt = pr.Value;
                else if (pr.Status != PromptStatus.None)
                    return;
            }

            ImagePlan.PlanData data = ImagePlan.Parse(ImageSample.Json);
            var map = new ImagePlan.PxMap(basePt, ImageSample.MmPerPx, ImageSample.ImageHpx);
            CandidateModel m = IngestClassifier.Classify(ImagePlan.ToShapes(data, map),
                new Calibration { Factor = 1.0, Method = "image (canned)" },
                new IIngestRule[] { new SingleLineNetworkRule(ExtDefaultMm, IntDefaultMm),
                                    new ImagePointsRule(data, map) });
            m.SourceDesc = $"CCIMAGETEST canned vision response (1200x1000 px @ " +
                           $"{ImageSample.MmPerPx:0.#} mm/px, base {basePt.X:0},{basePt.Y:0})";
            IngestSession.Current = m;
            IngestOverlay.Show(m);
            ed.WriteMessage("\n" + m.Listing());
        }
    }
}
