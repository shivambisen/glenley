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
            ed.WriteMessage($"\nVision read: {data.Walls.Count} wall run(s), {data.Rooms.Count} " +
                            $"room box(es), {data.Openings.Count} opening(s), {data.Labels.Count} " +
                            $"label(s), {data.Dims.Count} printed dimension(s), {data.Columns.Count} " +
                            $"column(s), {data.Furniture.Count} furniture symbol(s).");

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
            List<string> rectNotes = InstallRectifier(map, data);   // printed dims drive the geometry
            CandidateModel m = IngestClassifier.Classify(ImagePlan.ToShapes(data, map),
                new Calibration { Factor = 1.0, Method = "image" },
                new IIngestRule[] { new SingleLineNetworkRule(ExtDefaultMm, IntDefaultMm),
                                    new ImagePointsRule(data, map) });
            m.SourceDesc = $"image plan '{Path.GetFileName(path)}' ({wPx:0}x{hPx:0} px @ " +
                           $"{mmPerPx:0.###} mm/px)";
            m.Notes.InsertRange(0, rectNotes);
            if (data.Dims.Count == 0 && !data.Rooms.Any(rm => rm.TrySize(out _, out _)))
                m.Notes.Add("SCALE WARNING: no printed dimensions or room sizes were read — the " +
                            "scale rests on your calibration alone; measure a known span before " +
                            "building");
            m.Notes.AddRange(ImagePlan.CoverageNotes(data, map, m));   // image↔model completeness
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
        /// call fails with instructions (never guess a scale). Returns the candidate listing.
        /// THREADING: runs on the executor's BACKGROUND thread (ToolRegistry.OffMainThread) and
        /// hops to the main thread per db phase — the vision call is minutes-long remote work
        /// that must never ride (and freeze) the AutoCAD main thread.</summary>
        internal static string RunPipeline(string path, Point3d basePt, double? mmPerPxOverride)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return "error: no image to ingest — the user must attach one in the chat (+IMAGE " +
                       "or paste), or pass path to an image file";

            ObjectId imgId = ObjectId.Null;
            double wPx = 0, hPx = 0;
            MainThread.Invoke(() =>
            {
                imgId = AttachImage(path, basePt, out double w, out double h);
                wPx = w;
                hPx = h;
                if (!imgId.IsNull)
                    SetImageScale(imgId, basePt, wPx, hPx, 10000.0 / Math.Max(wPx, hPx));
            });
            if (imgId.IsNull)
                return "error: the image could not be attached as an underlay (unsupported or " +
                       "unreadable file)";

            // Remote step — on THIS background thread, off the main thread.
            ImagePlan.PlanData data;
            try { data = ImagePlan.Parse(CallVision(path)); }
            catch (System.Exception ex)
            {
                return "error: vision read failed — nothing was interpreted; the underlay stays " +
                       "attached. " + ex.Message;
            }

            double mmPerPx;
            string scaleNote = null;
            if (mmPerPxOverride is double given && given > 0)
            {
                mmPerPx = given;
            }
            else if (ImagePlan.EstimateScale(data, out double est, out int agree, out int tot))
            {
                // Robust scale: the MEDIAN of every printed dimension's mm/px (feet-inches parsed in
                // code) — one mislabelled dimension can no longer poison the whole drawing. Then the
                // OUTER-WALL footprint arbitrates: short-traced dimension endpoints inflated the
                // median 2x in the field, and the footprint-vs-largest-dims check catches that.
                mmPerPx = est;
                scaleNote = $"scale {mmPerPx:0.###} mm/px from {tot} printed dimension(s)/room " +
                            $"size(s) ({agree} agree within 5%); feet-and-inches parsed by the tool";
                if (ImagePlan.VerifyScale(data, est, out double fp, out string fix))
                    mmPerPx = fp;
                if (fix != null)
                    scaleNote = fix + " · " + scaleNote;
            }
            else
            {
                return "error: scale is mandatory and unknown — no printed dimension was " +
                       "readable in the image. Ask the user for a known real distance and " +
                       "pass mm_per_px (real mm of a span ÷ its pixel length), or have them " +
                       "run CCFROMIMAGE and calibrate by picking two points.";
            }

            MainThread.Invoke(() =>
            {
                SetImageScale(imgId, basePt, wPx, hPx, mmPerPx);
                Txn.Run((tr, db) => CalibrationStore.Save(tr, db,
                    new Calibration { Factor = 1.0, Method = $"image underlay ({mmPerPx:0.###} mm/px)",
                                      At = DateTime.Now }));
            });

            // Pure work — classify on this thread, then one last hop for session + transients.
            var map = new ImagePlan.PxMap(basePt, mmPerPx, hPx);
            List<string> rectNotes = InstallRectifier(map, data);   // printed dims drive the geometry
            CandidateModel m = IngestClassifier.Classify(ImagePlan.ToShapes(data, map),
                new Calibration { Factor = 1.0, Method = "image" },
                new IIngestRule[] { new SingleLineNetworkRule(ExtDefaultMm, IntDefaultMm),
                                    new ImagePointsRule(data, map) });
            m.SourceDesc = $"chat image '{Path.GetFileName(path)}' ({wPx:0}x{hPx:0} px @ " +
                           $"{mmPerPx:0.###} mm/px)";
            m.Notes.InsertRange(0, rectNotes);
            if (scaleNote != null)
                m.Notes.Insert(0, scaleNote);
            if (data.Dims.Count == 0 && !data.Rooms.Any(rm => rm.TrySize(out _, out _)))
                m.Notes.Add("SCALE WARNING: no printed dimensions or room sizes were read — the " +
                            "scale rests on the given mm_per_px alone; measure a known span " +
                            "before building");
            m.Notes.AddRange(ImagePlan.CoverageNotes(data, map, m));   // image↔model completeness
            MainThread.Invoke(() =>
            {
                IngestSession.Current = m;
                IngestOverlay.Show(m);
            });
            return m.Listing() + "\nGhosts overlay the underlay at true mm. NOTHING was built — " +
                   "the user reviews with CCINGESTREVIEW and builds with CCINGESTBUILD.";
        }

        // ---- calibration (mandatory) ----

        /// <summary>mm-per-pixel from two picked points + a typed real distance, or from the
        /// longest AI-read printed dimension. Returns ≤0 when the user backs out.</summary>
        private static double Calibrate(Editor ed, ImagePlan.PlanData data, Point3d basePt, double s0)
        {
            bool haveDims = ImagePlan.EstimateScale(data, out double estMm, out int agree, out int tot);

            var pk = new PromptKeywordOptions(haveDims
                ? "\nCalibrate the scale [Points/AIdimension] <AIdimension>: "
                : "\nCalibrate the scale [Points] <Points>: ");
            pk.Keywords.Add("Points");
            if (haveDims)
                pk.Keywords.Add("AIdimension");
            pk.Keywords.Default = haveDims ? "AIdimension" : "Points";
            pk.AllowNone = true;
            PromptResult kr = ed.GetKeywords(pk);
            if (kr.Status != PromptStatus.OK && kr.Status != PromptStatus.None)
                return -1;
            string mode = kr.Status == PromptStatus.OK ? kr.StringResult : pk.Keywords.Default;

            if (mode == "AIdimension" && haveDims)
            {
                // MEDIAN of every printed dimension's mm/px (feet-inches parsed in code), not the
                // single longest — robust to one mislabelled or mis-traced dimension — then
                // arbitrated by the outer-wall footprint (short-traced endpoints inflate the median).
                if (ImagePlan.VerifyScale(data, estMm, out double fp, out string fix))
                {
                    ed.WriteMessage("\n" + fix);
                    return fp;
                }
                ed.WriteMessage($"\nUsing the median of {tot} printed dimension(s)/room size(s) " +
                                $"the AI read ({agree} agree within 5%): {estMm:0.###} mm/px." +
                                (fix != null ? " " + fix : ""));
                return estMm;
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

        /// <summary>Install the dimension-driven rectifier on the pixel→world map: the printed
        /// dimensions AND written room sizes reshape the wobbly hand-drawn geometry onto a
        /// true-size rectilinear grid, and because walls, rooms, openings, columns and labels all
        /// read the SAME map, they move onto that grid together. Also the modality's recovery
        /// pass: wall runs the vision trace missed are drafted from the room boxes first, so a
        /// busy sketch whose strokes defeat the trace still stages every room it names.
        /// Returns the dry-run notes describing what was drafted and what the dimensions did.</summary>
        internal static List<string> InstallRectifier(ImagePlan.PxMap map, ImagePlan.PlanData data)
        {
            // Pen wobble, corner undershoot and box-edge slop are REAL-WORLD distances, not pixel
            // counts — a high-resolution photo has the same 300 mm undershoot spread over more
            // pixels — so every tolerance here converts from mm at the calibrated scale.
            double PxOf(double mm) => mm / Math.Max(1e-9, map.MmPerPx);

            // Square each near-axis stroke FIRST — clustering alone can put a wobbly wall's two
            // endpoints on different grid lines and let it build as a diagonal through the room.
            ImagePlan.SquareWalls(data, out int diagonals);
            // Then close the junctions: hand-drawn corners/tees land short of or past the wall
            // they meet — an open corner never closes its room loop, an overshoot pokes a stub
            // through it. 300 mm covers normal pen wobble; a door gap is ≥500 mm, so no opening
            // can be swallowed.
            ImagePlan.ExtendToMeet(data, tolPx: PxOf(300.0));

            // Every room the sketch names must survive: its name becomes a label (so the loop
            // gets named and the coverage check counts it), and the wall runs its box implies
            // but the trace missed are DRAFTED — deduped against the traced walls, door-sized
            // holes left open for the network's bridge.
            ImagePlan.AdoptRoomLabels(data);
            int drafted = ImagePlan.SynthesizeWalls(data, tolPx: PxOf(200.0),
                minOpenPx: SingleLineNetworkRule.MinGapMm / map.MmPerPx,
                maxOpenPx: SingleLineNetworkRule.MaxGapMm / map.MmPerPx,
                boxSnapPx: PxOf(500.0),
                out int teesClosed);
            if (drafted > 0)
                ImagePlan.ExtendToMeet(data, tolPx: PxOf(300.0));   // close the new junctions too

            var walls = new List<(Point3d, Point3d)>();
            foreach (ImagePlan.AiWall w in data.Walls)
            {
                Point3d a = map.ToWorld(w.X1, w.Y1), b = map.ToWorld(w.X2, w.Y2);   // base coords — remap not yet set
                if (a.DistanceTo(b) >= 1.0)
                    walls.Add((a, b));
            }
            var dims = new List<(Point3d, Point3d, double)>();
            foreach (ImagePlan.AiDim d in data.Dims)
            {
                double mm = d.Mm();
                if (mm > 0)
                    dims.Add((map.ToWorld(d.X1, d.Y1), map.ToWorld(d.X2, d.Y2), mm));
            }
            // The sizes WRITTEN in the rooms are wall-to-wall spans by construction now (the box
            // edges snapped onto the wall grid above) — feed them to the solver so the mentioned
            // sizes win over the sketch's proportions.
            var sized = new List<(ImagePlan.AiRoom Rm, double AMm, double BMm)>();
            foreach (ImagePlan.AiRoom rm in data.Rooms)
            {
                if (!rm.TrySize(out double aMm, out double bMm))
                    continue;
                double wPx = rm.X2 - rm.X1, hPx = rm.Y2 - rm.Y1;
                if (wPx < 1 || hPx < 1)
                    continue;
                // "A x B" is usually written x-by-y; trust the box aspect when it clearly disagrees.
                double wMm = wPx * map.MmPerPx, hMm = hPx * map.MmPerPx;
                if (Math.Abs(aMm - wMm) + Math.Abs(bMm - hMm)
                    > Math.Abs(bMm - wMm) + Math.Abs(aMm - hMm))
                { double t = aMm; aMm = bMm; bMm = t; }
                double xc = (rm.X1 + rm.X2) / 2, yc = (rm.Y1 + rm.Y2) / 2;
                dims.Add((map.ToWorld(rm.X1, yc), map.ToWorld(rm.X2, yc), aMm));
                dims.Add((map.ToWorld(xc, rm.Y1), map.ToWorld(xc, rm.Y2), bMm));
                sized.Add((rm, aMm, bMm));
            }
            PlanRectify.Result r = PlanRectify.Solve(walls, dims);
            map.RemapX = r.RemapX;
            map.RemapY = r.RemapY;
            if (drafted > 0)
                r.Notes.Insert(0, $"{drafted} wall run(s) the trace missed were DRAFTED from the " +
                                  "room boxes read off the image — confirm them in review");
            if (teesClosed > 0)
                r.Notes.Add($"{teesClosed} hole(s) in a wall met a drafted wall junction and were " +
                            "closed (an opening cannot sit across a T-junction) — any door there " +
                            "survives as an AI-read opening candidate; check the openings in review");
            if (sized.Count > 0)
                r.Notes.Add($"{sized.Count} room size(s) written on the plan constrain the wall " +
                            "grid (the mentioned sizes win over the sketch's proportions)");

            // Verify each written size against the STAGED grid (through the remaps just
            // installed) — a room the solver could not bring to its written size (a dropped or
            // conflicting constraint, a mis-read box) must be flagged BY NAME in the dry run,
            // never staged silently small (field failure: a quarter-size kitchen, no warning).
            foreach ((ImagePlan.AiRoom rm, double aMm, double bMm) in sized)
            {
                double xc = (rm.X1 + rm.X2) / 2, yc = (rm.Y1 + rm.Y2) / 2;
                double w = Math.Abs(map.ToWorld(rm.X2, yc).X - map.ToWorld(rm.X1, yc).X);
                double h = Math.Abs(map.ToWorld(xc, rm.Y2).Y - map.ToWorld(xc, rm.Y1).Y);
                if (Math.Abs(w - aMm) > 0.10 * aMm || Math.Abs(h - bMm) > 0.10 * bMm)
                    r.Notes.Add($"ROOM SIZE MISMATCH: '{rm.Name}' is written {aMm:0}x{bMm:0} mm " +
                                $"but staged {w:0}x{h:0} mm — the written size could not be " +
                                "applied to the wall grid there; check that room's walls in " +
                                "review before building");
            }
            if (diagonals > 0)
                r.Notes.Add($"{diagonals} traced wall run(s) are genuinely off-axis (steeper than " +
                            "the hand-wobble threshold) and were kept DIAGONAL — check them in review");
            return r.Notes;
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

                    // Re-running the pipeline over the same photo (a failed vision pass retried,
                    // a second ingest) must NOT stack another copy over the first — reuse the
                    // existing definition and its reference; the caller rescales it.
                    ObjectId defId = ObjectId.Null;
                    foreach (DBDictionaryEntry e in dict)
                    {
                        if (tr.GetObject(e.Value, OpenMode.ForRead) is RasterImageDef rd
                            && string.Equals(rd.SourceFileName, path, StringComparison.OrdinalIgnoreCase))
                        {
                            defId = e.Value;
                            w = rd.Size.X;
                            h = rd.Size.Y;
                            break;
                        }
                    }
                    if (!defId.IsNull)
                    {
                        var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                        var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                        foreach (ObjectId oid in ms)
                            if (tr.GetObject(oid, OpenMode.ForRead) is RasterImage existing
                                && existing.ImageDefId == defId)
                            {
                                imgId = oid;
                                return;
                            }
                    }
                    else
                    {
                        string stem = Path.GetFileNameWithoutExtension(path);
                        string key = stem;
                        int n = 1;
                        while (dict.Contains(key))
                            key = $"{stem}-{++n}";

                        var def = new RasterImageDef { SourceFileName = path };
                        def.Load();
                        defId = dict.SetAt(key, def);
                        tr.AddNewlyCreatedDBObject(def, true);
                        w = def.Size.X;
                        h = def.Size.Y;
                    }

                    var img = new RasterImage { ImageDefId = defId, ShowImage = true };
                    img.SetDatabaseDefaults();
                    img.Layer = "P-IMAGE";
                    img.Orientation = new CoordinateSystem3d(basePt,
                        Vector3d.XAxis * w, Vector3d.YAxis * h);   // placeholder; scaled just below
                    imgId = Txn.AppendToModelSpace(tr, db, img);
                    img.AssociateRasterDef(tr.GetObject(defId, OpenMode.ForWrite) as RasterImageDef);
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
            // The vision pass is the modality's one remote step — a transient API hiccup must not
            // burn the whole ingest. One in-tool retry, then the LAST real cause surfaces (stream
            // error / HTTP detail / stop reason), never a bare "empty reply".
            System.Exception last = null;
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try { return CallVisionOnce(imagePath); }
                catch (System.Exception ex)
                {
                    last = ex;
                    if (attempt == 1)
                        System.Threading.Thread.Sleep(1500);
                }
            }
            throw last;
        }

        private static string CallVisionOnce(string imagePath)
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
            // A dense hand-drawn plan's JSON (dozens of walls + dims + labels + furniture) blew
            // past the default 8k output cap in the field and arrived truncated — give the
            // vision pass real headroom and DETECT the cap, never hand truncated JSON onward.
            (JsonArray content, string stop) = System.Threading.Tasks.Task.Run(() =>
                LlmClient.ChatTurnAsync(messages,
                    "You extract structured floor-plan data from images. Output JSON only.",
                    null, _ => { }, maxTokens: 32000)).GetAwaiter().GetResult();

            var sb = new StringBuilder();
            foreach (JsonObject block in content.OfType<JsonObject>())
                if (block["type"]?.ToString() == "text")
                    sb.Append(block["text"]?.ToString());
            if (string.Equals(stop, "max_tokens", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "the vision reply hit the output-token limit before the JSON closed — the " +
                    "plan is extremely dense; crop the image to just the plan area (or ingest " +
                    "one half at a time) and re-attach it");
            if (sb.Length == 0)
                throw new InvalidOperationException(
                    $"the vision model returned no text (stop reason: " +
                    $"'{(string.IsNullOrEmpty(stop) ? "none — the stream ended early" : stop)}', " +
                    $"model {LlmClient.Model}) — usually a transient overload; retry in a moment, " +
                    "and if it persists check that this model supports image input");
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
            string which = "Simple";
            if (!CarsonApp.Headless)
            {
                var po = new PromptPointOptions("\nSample base point <30000,30000>: ") { AllowNone = true };
                PromptPointResult pr = ed.GetPoint(po);
                if (pr.Status == PromptStatus.OK)
                    basePt = pr.Value;
                else if (pr.Status != PromptStatus.None)
                    return;

                var pk = new PromptKeywordOptions("\nSample [Simple/Rectify/Rooms] <Simple>: ")
                { AllowNone = true };
                pk.Keywords.Add("Simple");
                pk.Keywords.Add("Rectify");
                pk.Keywords.Add("Rooms");
                pk.Keywords.Default = "Simple";
                PromptResult kr = ed.GetKeywords(pk);
                if (kr.Status == PromptStatus.OK)
                    which = kr.StringResult;
            }

            bool rectify = string.Equals(which, "Rectify", StringComparison.OrdinalIgnoreCase);
            bool rooms = string.Equals(which, "Rooms", StringComparison.OrdinalIgnoreCase);
            string json = rectify ? ImageSample.SkewJson : rooms ? ImageSample.RoomsJson : ImageSample.Json;
            double mmpx = rectify ? ImageSample.SkewMmPerPx : rooms ? ImageSample.RoomsMmPerPx : ImageSample.MmPerPx;
            double hpx = rectify ? ImageSample.SkewHpx : rooms ? ImageSample.RoomsHpx : ImageSample.ImageHpx;

            ImagePlan.PlanData data = ImagePlan.Parse(json);
            var map = new ImagePlan.PxMap(basePt, mmpx, hpx);
            List<string> notes = rectify || rooms ? InstallRectifier(map, data) : new List<string>();
            CandidateModel m = IngestClassifier.Classify(ImagePlan.ToShapes(data, map),
                new Calibration { Factor = 1.0, Method = "image (canned)" },
                new IIngestRule[] { new SingleLineNetworkRule(ExtDefaultMm, IntDefaultMm),
                                    new ImagePointsRule(data, map) });
            m.SourceDesc = $"CCIMAGETEST {(rectify ? "SKEWED (rectified)" : rooms ? "UNDER-TRACED (room boxes)" : "canned")} " +
                           $"vision response @ {mmpx:0.#} mm/px, base {basePt.X:0},{basePt.Y:0}";
            m.Notes.InsertRange(0, notes);
            m.Notes.AddRange(ImagePlan.CoverageNotes(data, map, m));
            IngestSession.Current = m;
            IngestOverlay.Show(m);
            ed.WriteMessage("\n" + m.Listing());
        }
    }
}
