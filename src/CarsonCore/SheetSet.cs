using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.SheetSet))]

namespace CarsonCore
{
    /// <summary>What the caller may steer about a sheet set; everything is optional — the engine
    /// derives sensible values from the drawing (project name from the manifest, scale from the
    /// plan extents, file name from the host stem).</summary>
    public sealed class SheetOptions
    {
        public string FileName = "";     // "" -> "<drawing>-sheets.dwg" beside the drawing
        public string Paper = "A1";      // A1 / A2 / A3, landscape
        public double Scale;             // 1:N denominator; 0 -> auto-fit per sheet
        public string Project = "";      // title-block overrides; "" -> derived or placeholder
        public string Client = "";
        public string DrawnBy = "";
    }

    /// <summary>One plan sheet's source: the DWG the sheet xrefs and where its content sits in the
    /// sheet file's model space (floor files keep their manifest insert so sheets and host agree).</summary>
    public sealed class SheetPlan
    {
        public string Name = "";
        public string AbsPath = "";
        public Point3d Insert;
        public Point3d ExtMin, ExtMax;   // content extents in SHEET model coords (insert applied)
        public bool HasContent;
    }

    /// <summary>Everything the sheet build needs, collected up-front from the live drawing so the
    /// build itself is pure over this data (and therefore headless-eval-testable).</summary>
    public sealed class SheetData
    {
        public string Project = "";
        public string HostStem = "";
        public string Folder = "";
        public List<SheetPlan> Plans = new List<SheetPlan>();
        public List<OpeningRecord> Openings = new List<OpeningRecord>();
        public List<StairRecord> Stairs = new List<StairRecord>();
        public List<RoomRecord> Rooms = new List<RoomRecord>();
    }

    /// <summary>
    /// CCSHEETS / export_sheets — generate a plot-ready SHEET SET as a NEW drawing beside the
    /// host: a cover sheet (project title + sheet index), one plan sheet per floor (the plan
    /// arrives by XREF — the sheets always show the saved state of the real drawing, never a
    /// diverging copy), and a schedules sheet re-using the deterministic <see cref="Schedules"/>
    /// tallies. Every title-block field is a plain, editable TEXT placeholder; nothing in the
    /// user's drawing is touched. Re-running REPLACES a file only if it carries this engine's NOD
    /// stamp — a hand-made DWG at the same path is never overwritten.
    /// </summary>
    public class SheetSet
    {
        // Landscape ISO sizes (mm) and the matching DWG-to-PDF media names. Plot config is
        // best-effort: the drawn frame is the authoritative sheet geometry either way.
        private static readonly string[] PaperNames = { "A1", "A2", "A3" };
        private static readonly double[] PaperW = { 841.0, 594.0, 420.0 };
        private static readonly double[] PaperH = { 594.0, 420.0, 297.0 };
        private static readonly string[] PaperMedia =
        {
            "ISO_full_bleed_A1_(841.00_x_594.00_MM)",
            "ISO_full_bleed_A2_(594.00_x_420.00_MM)",
            "ISO_full_bleed_A3_(420.00_x_297.00_MM)",
        };

        // Standard plan scales, tried smallest-denominator (largest drawing) first.
        private static readonly double[] ScaleDens =
            { 10, 20, 25, 50, 75, 100, 125, 150, 200, 250, 300, 400, 500, 750, 1000 };

        public const string MarkerDict = "CARSON_SHEETSET";
        private const string FrameLayer = "SHEET-FRAME";
        private const string TextLayer = "SHEET-TEXT";
        private const string ViewportLayer = "SHEET-VIEWPORT";   // non-plottable
        private const string XrefLayer = "SHEET-XREF";

        [CommandMethod("CCSHEETS")]
        public void CcSheets()
        {
            var ed = Autodesk.AutoCAD.ApplicationServices.Application
                .DocumentManager.MdiActiveDocument.Editor;
            try { ed.WriteMessage("\n" + Generate(new SheetOptions())); }
            catch (System.Exception ex) { ed.WriteMessage("\n" + ex.Message); }
        }

        /// <summary>Collect from the ACTIVE drawing, then build. Throws with a teaching message on
        /// user-fixable conditions (unsaved drawing, nothing to publish, bad paper name).</summary>
        public static string Generate(SheetOptions opts)
        {
            SheetData data = Txn.Run((tr, db) => Collect(tr, db));
            return Build(data, opts);
        }

        // ---- collect (runs in the live drawing; the only part that sees the user's db) ----

        /// <summary>Snapshot the drawing into plain data: plan sources (the manifest's floors, or
        /// the drawing itself), their content extents, and every schedule record across all
        /// sources. Fails closed: an unsaved drawing or an empty model throws — a sheet set of
        /// nothing would be fabrication.</summary>
        public static SheetData Collect(Transaction tr, Database db)
        {
            string hostAbs = null;
            try { hostAbs = string.IsNullOrEmpty(db.Filename) ? null : Path.GetFullPath(db.Filename); }
            catch { }
            if (hostAbs == null || !Path.IsPathRooted(hostAbs) || !File.Exists(hostAbs))
                throw new InvalidOperationException(
                    "error: the drawing must be SAVED first — sheets reference it as an XREF, " +
                    "which needs a .dwg on disk. Save the drawing, then re-run export_sheets");

            var data = new SheetData
            {
                Folder = Path.GetDirectoryName(hostAbs),
                HostStem = Path.GetFileNameWithoutExtension(hostAbs),
            };

            ProjectManifest man = ProjectModel.Load(tr, db);
            data.Project = man != null && !string.IsNullOrEmpty(man.Project)
                ? man.Project : data.HostStem;

            if (man != null && man.Floors.Count > 0)
            {
                foreach (FloorEntry f in man.Floors.OrderBy(x => x.Level))
                {
                    string abs = ProjectModel.Resolve(db, f.File);
                    if (abs == null || !File.Exists(abs))
                        continue;    // scaffolded-but-deleted floor: skip, the report shows what built
                    var plan = new SheetPlan
                    {
                        Name = string.IsNullOrEmpty(f.Name) ? ("L" + f.Level) : f.Name,
                        AbsPath = abs,
                        Insert = f.Insert,
                    };
                    ProjectEdit.ReadFloor(abs, (t, d) =>
                    {
                        Gather(t, d, f.Insert.GetAsVector(), plan, data);
                    });
                    data.Plans.Add(plan);
                }
                if (data.Plans.Count == 0)
                    throw new InvalidOperationException(
                        "error: the project manifest lists floors but none of their files exist " +
                        "on disk — run setup_project (or fix the manifest paths), then re-run");
            }
            else
            {
                var plan = new SheetPlan { Name = "", AbsPath = hostAbs, Insert = Point3d.Origin };
                Gather(tr, db, new Vector3d(0, 0, 0), plan, data);
                data.Plans.Add(plan);
            }

            if (!data.Plans.Any(p => p.HasContent))
                throw new InvalidOperationException(
                    "error: nothing to publish — the drawing has no walls or rooms yet. Draw the " +
                    "plan first (draw_wall, detect_rooms), then re-run export_sheets");
            return data;
        }

        /// <summary>One source db's contribution: schedule records (aggregated across floors) and
        /// the plan's content extents from wall centerlines + room boundaries, shifted into sheet
        /// model coords.</summary>
        private static void Gather(Transaction t, Database d, Vector3d shift, SheetPlan plan, SheetData data)
        {
            data.Openings.AddRange(OpeningStore.LoadAll(t, d));
            data.Stairs.AddRange(StairStore.LoadAll(t, d));
            data.Rooms.AddRange(RoomStore.LoadAll(t, d));

            double minX = double.MaxValue, minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;
            void Fold(Point3d p)
            {
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
            foreach (WallMaster m in WallBuilder.EnumerateMasters(t, d))
                foreach (Point3d p in m.Centerline)
                    Fold(p);
            foreach (RoomRecord rm in RoomStore.LoadAll(t, d))
                foreach (Point3d p in rm.Boundary)
                    Fold(p);
            if (minX > maxX)
                return;                                  // empty source; HasContent stays false
            plan.HasContent = true;
            plan.ExtMin = new Point3d(minX, minY, 0) + shift;
            plan.ExtMax = new Point3d(maxX, maxY, 0) + shift;
        }

        // ---- build (side database; never touches the user's drawing) ----

        /// <summary>Build the sheet DWG from collected data and save it. Returns an honest report:
        /// the counts come from RE-OPENING the saved file, never from intent.</summary>
        public static string Build(SheetData data, SheetOptions opts)
        {
            int pi = Array.FindIndex(PaperNames,
                p => string.Equals(p, opts.Paper, StringComparison.OrdinalIgnoreCase));
            if (pi < 0)
                throw new InvalidOperationException(
                    "error: unknown paper '" + opts.Paper + "' — pass paper:\"A1\", \"A2\" or \"A3\"");
            double W = PaperW[pi], H = PaperH[pi];

            string name = string.IsNullOrEmpty(opts.FileName)
                ? data.HostStem + "-sheets.dwg" : opts.FileName.Trim();
            if (!name.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase))
                name += ".dwg";
            string path = Path.Combine(data.Folder, name);
            bool replaced = false;
            if (File.Exists(path))
            {
                if (!IsCarsonSheetFile(path))
                    throw new InvalidOperationException(
                        "error: " + path + " already exists and was NOT generated by Glenley — it is " +
                        "never overwritten. Pass file:\"<another-name>.dwg\" to write elsewhere");
                try { File.Delete(path); }               // regenerating our own output is the normal flow
                catch (IOException)
                {
                    throw new InvalidOperationException(
                        "error: " + path + " is in use — close its drawing tab (or the viewer holding " +
                        "it), then re-run export_sheets");
                }
                replaced = true;
            }

            string project = First(opts.Project, data.Project, "PROJECT NAME").ToUpperInvariant();
            string client = First(opts.Client, "", "CLIENT NAME").ToUpperInvariant();
            string drawnBy = First(opts.DrawnBy, "", "—");
            string date = DateTime.Now.ToString("dd MMM yyyy", CultureInfo.InvariantCulture);

            // The sheet list: cover, plans, schedules — numbers AIA-style, titles from floor names.
            var numbers = new List<string> { "A-001" };
            var titles = new List<string> { "COVER" };
            var scaleTexts = new List<string> { "—" };
            for (int i = 0; i < data.Plans.Count; i++)
            {
                numbers.Add("A-" + (101 + i).ToString(CultureInfo.InvariantCulture));
                titles.Add(PlanTitle(data.Plans[i].Name));
                scaleTexts.Add("");                      // filled once the viewport scale is chosen
            }
            numbers.Add("A-601");
            titles.Add("SCHEDULES");
            scaleTexts.Add("—");
            int total = numbers.Count;

            Database prevWdb = HostApplicationServices.WorkingDatabase;
            var chosenDens = new List<double>();
            using (var sdb = new Database(true, true))
            {
                // Layouts, xref attach and text alignment all resolve against the working db —
                // the same dance as ProjectEdit.EditFloor / ProjectModel.AttachIntoFile.
                HostApplicationServices.WorkingDatabase = sdb;
                try
                {
                    using (Transaction t = sdb.TransactionManager.StartTransaction())
                    {
                        ObjectId style = EnsureTextStyle(t, sdb);
                        EnsureLayer(t, sdb, FrameLayer, 7, true);
                        EnsureLayer(t, sdb, TextLayer, 7, true);
                        EnsureLayer(t, sdb, ViewportLayer, 8, false);
                        EnsureLayer(t, sdb, XrefLayer, 7, true);

                        foreach (SheetPlan plan in data.Plans)
                            AttachPlanXref(t, sdb, plan);

                        List<ObjectId> layoutIds = MakeLayouts(t, sdb,
                            numbers.Select((n, i) => n + " " + Sanitize(titles[i])).ToList(), pi);

                        for (int i = 0; i < total; i++)
                        {
                            var lay = (Layout)t.GetObject(layoutIds[i], OpenMode.ForRead);
                            var btr = (BlockTableRecord)t.GetObject(lay.BlockTableRecordId, OpenMode.ForWrite);
                            bool isPlan = i >= 1 && i <= data.Plans.Count;
                            if (isPlan)
                            {
                                SheetPlan plan = data.Plans[i - 1];
                                double den = PlaceViewport(t, sdb, btr, W, H, plan, opts.Scale);
                                chosenDens.Add(den);
                                scaleTexts[i] = den > 0 ? "1 : " + den.ToString("0", CultureInfo.InvariantCulture) : "—";
                            }
                            DrawTitleBlock(t, sdb, btr, style, W, H, project, client, titles[i],
                                scaleTexts[i], date, drawnBy, numbers[i], i + 1, total);
                        }

                        // Cover: big project title + the sheet index table.
                        var cover = (Layout)t.GetObject(layoutIds[0], OpenMode.ForRead);
                        var coverBtr = (BlockTableRecord)t.GetObject(cover.BlockTableRecordId, OpenMode.ForWrite);
                        DrawCover(t, sdb, coverBtr, style, W, H, project, client, date, numbers, titles);

                        // Schedules sheet: the same deterministic tallies CCSCHED draws, in paper mm.
                        var sched = (Layout)t.GetObject(layoutIds[total - 1], OpenMode.ForRead);
                        var schedBtr = (BlockTableRecord)t.GetObject(sched.BlockTableRecordId, OpenMode.ForWrite);
                        DrawSchedules(t, sdb, schedBtr, W, H, data);

                        Stamp(t, sdb, data);
                        t.Commit();
                    }
                    sdb.SaveAs(path, DwgVersion.Current);
                }
                finally { HostApplicationServices.WorkingDatabase = prevWdb; }
            }

            return Report(path, replaced, numbers, titles, scaleTexts, data);
        }

        private static string First(params string[] c) => c.First(s => !string.IsNullOrEmpty(s));

        private static string PlanTitle(string floorName)
        {
            string up = (floorName ?? "").Trim().ToUpperInvariant();
            if (up.Length == 0) return "FLOOR PLAN";
            if (up.Contains("PLAN")) return up;
            return up.Contains("FLOOR") ? up + " PLAN" : up + " FLOOR PLAN";
        }

        /// <summary>Layout names allow most characters but not AutoCAD's symbol-name specials.</summary>
        private static string Sanitize(string s)
        {
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s)
                sb.Append("<>/\\\":;?*|,=`".IndexOf(c) >= 0 ? ' ' : c);
            return sb.ToString();
        }

        private static void AttachPlanXref(Transaction t, Database sdb, SheetPlan plan)
        {
            string bname = ProjectModel.XrefBlockName(plan.AbsPath);
            var bt = (BlockTable)t.GetObject(sdb.BlockTableId, OpenMode.ForRead);
            ObjectId btrId = bt.Has(bname) ? bt[bname] : sdb.AttachXref(plan.AbsPath, bname);
            var br = new BlockReference(plan.Insert, btrId) { Layer = XrefLayer };
            Txn.AppendToModelSpace(t, sdb, br);
        }

        /// <summary>Create one layout per sheet in tab order. The default layout a fresh database
        /// carries is RENAMED into the first sheet (locale-proof: whatever non-Model layout exists)
        /// so no empty "Layout1" tab survives.</summary>
        private static List<ObjectId> MakeLayouts(Transaction t, Database sdb, List<string> names, int paperIdx)
        {
            var ids = new List<ObjectId>();
            var dict = (DBDictionary)t.GetObject(sdb.LayoutDictionaryId, OpenMode.ForRead);
            ObjectId seed = ObjectId.Null;
            foreach (DBDictionaryEntry e in dict)
            {
                var lay = (Layout)t.GetObject(e.Value, OpenMode.ForRead);
                if (!string.Equals(lay.LayoutName, "Model", StringComparison.OrdinalIgnoreCase))
                    { seed = e.Value; break; }
            }
            LayoutManager lm = LayoutManager.Current;
            for (int i = 0; i < names.Count; i++)
            {
                ObjectId id;
                if (i == 0 && seed != ObjectId.Null)
                {
                    var lay = (Layout)t.GetObject(seed, OpenMode.ForWrite);
                    lay.LayoutName = names[0];
                    id = seed;
                }
                else
                    id = lm.CreateLayout(names[i]);
                ApplyPlotConfig(t, id, paperIdx);
                ids.Add(id);
            }

            // A default tab the platform materialized ALONGSIDE ours would survive as an empty
            // sheet: accoreconsole's fresh database carries no layout at all, and the manager
            // spawns "Layout1" on first access. Remove every non-Model layout we did not name.
            var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            var strays = new List<string>();
            dict = (DBDictionary)t.GetObject(sdb.LayoutDictionaryId, OpenMode.ForRead);
            foreach (DBDictionaryEntry e in dict)
            {
                var lay = (Layout)t.GetObject(e.Value, OpenMode.ForRead);
                if (!string.Equals(lay.LayoutName, "Model", StringComparison.OrdinalIgnoreCase)
                    && !wanted.Contains(lay.LayoutName))
                    strays.Add(lay.LayoutName);
            }
            foreach (string s in strays)
                try { lm.DeleteLayout(s); } catch { }
            return ids;
        }

        /// <summary>Best-effort DWG-to-PDF page setup so File &gt; Plot is one click. Failure is
        /// tolerated (accoreconsole may lack the device list); the drawn frame stays authoritative.</summary>
        private static void ApplyPlotConfig(Transaction t, ObjectId layoutId, int paperIdx)
        {
            try
            {
                var lay = (Layout)t.GetObject(layoutId, OpenMode.ForWrite);
                PlotSettingsValidator psv = PlotSettingsValidator.Current;
                psv.SetPlotConfigurationName(lay, "DWG To PDF.pc3", PaperMedia[paperIdx]);
                psv.SetPlotPaperUnits(lay, PlotPaperUnit.Millimeters);
                psv.SetPlotType(lay, Autodesk.AutoCAD.DatabaseServices.PlotType.Layout);
                psv.SetUseStandardScale(lay, true);
                psv.SetStdScaleType(lay, StdScaleType.StdScale1To1);
            }
            catch { }
        }

        // ---- paper-space drafting ----

        private static double Strip(double W) => W < 500 ? 32.0 : 40.0;
        private const double Ml = 20.0, Mr = 10.0, Mb = 10.0, Mt = 10.0;   // binding margin left

        /// <summary>The plan viewport: fills the frame above the title strip, locked, on the
        /// non-plottable viewport layer, zoomed to the plan at the largest STANDARD scale that
        /// fits (or the caller's fixed 1:N). Returns the chosen denominator.</summary>
        private static double PlaceViewport(Transaction t, Database sdb, BlockTableRecord btr,
            double W, double H, SheetPlan plan, double fixedDen)
        {
            double x0 = Ml + 5, y0 = Mb + Strip(W) + 5, x1 = W - Mr - 5, y1 = H - Mt - 5;
            double vw = x1 - x0, vh = y1 - y0;
            if (!plan.HasContent)
                return 0;

            double extW = plan.ExtMax.X - plan.ExtMin.X;
            double extH = plan.ExtMax.Y - plan.ExtMin.Y;
            double pad = Math.Max(1000.0, 0.05 * Math.Max(extW, extH));
            extW += 2 * pad;
            extH += 2 * pad;

            double den = fixedDen > 0 ? fixedDen : ScaleDens.FirstOrDefault(d => extW / d <= vw && extH / d <= vh);
            if (den <= 0)
                den = ScaleDens[ScaleDens.Length - 1];

            var vp = new Viewport
            {
                CenterPoint = new Point3d((x0 + x1) / 2, (y0 + y1) / 2, 0),
                Width = vw,
                Height = vh,
                Layer = ViewportLayer,
            };
            btr.AppendEntity(vp);
            t.AddNewlyCreatedDBObject(vp, true);
            vp.ViewCenter = new Point2d(
                (plan.ExtMin.X + plan.ExtMax.X) / 2, (plan.ExtMin.Y + plan.ExtMax.Y) / 2);
            vp.ViewHeight = vh * den;                    // paper mm × N = model mm shown
            vp.Locked = true;
            try { vp.On = true; } catch { }              // needs a graphics context on some hosts
            return den;
        }

        /// <summary>The generic title block: heavy frame, bottom strip split into PROJECT/CLIENT ·
        /// SHEET TITLE · SCALE/DATE/DRAWN/CHECKED · SHEET NO cells. Labels are grey captions;
        /// every VALUE is its own editable TEXT entity — the placeholders the user fills in.</summary>
        private static void DrawTitleBlock(Transaction t, Database sdb, BlockTableRecord btr,
            ObjectId style, double W, double H, string project, string client, string title,
            string scaleText, string date, string drawnBy, string sheetNo, int index, int total)
        {
            double strip = Strip(W);
            double fx0 = Ml, fy0 = Mb, fx1 = W - Mr, fy1 = H - Mt;

            Frame(t, btr, fx0, fy0, fx1, fy1, 0.6);
            Line(t, btr, fx0, fy0 + strip, fx1, fy0 + strip, 0.35);

            double u = fx1 - fx0;
            double xa = fx0 + 0.32 * u, xb = fx0 + 0.62 * u, xc = fx0 + 0.85 * u;
            Line(t, btr, xa, fy0, xa, fy0 + strip, 0.35);
            Line(t, btr, xb, fy0, xb, fy0 + strip, 0.35);
            Line(t, btr, xc, fy0, xc, fy0 + strip, 0.35);

            double mid = fy0 + strip / 2;

            // cell 1 — project over client
            Line(t, btr, fx0, mid, xa, mid, 0.0);
            Text(t, btr, style, "PROJECT", P(fx0 + 3, fy0 + strip - 6), 2.5, 8);
            Text(t, btr, style, project, P(fx0 + 3, mid + 4), 4.5);
            Text(t, btr, style, "CLIENT", P(fx0 + 3, mid - 6), 2.5, 8);
            Text(t, btr, style, client, P(fx0 + 3, fy0 + 4), 4.0);

            // cell 2 — sheet title
            Text(t, btr, style, "SHEET TITLE", P(xa + 3, fy0 + strip - 6), 2.5, 8);
            Text(t, btr, style, title, P(xa + 3, fy0 + strip * 0.32), 6.0);

            // cell 3 — 2×2 meta: scale/date over drawn/checked
            double xm = (xb + xc) / 2;
            Line(t, btr, xb, mid, xc, mid, 0.0);
            Line(t, btr, xm, fy0, xm, fy0 + strip, 0.0);
            Meta(t, btr, style, "SCALE", scaleText, xb, xm, mid, strip / 2);
            Meta(t, btr, style, "DATE", date, xm, xc, mid, strip / 2);
            Meta(t, btr, style, "DRAWN BY", drawnBy, xb, xm, fy0, strip / 2);
            Meta(t, btr, style, "CHECKED BY", "—", xm, xc, fy0, strip / 2);

            // cell 4 — the sheet number, big and centred
            Text(t, btr, style, "SHEET NO", P(xc + 3, fy0 + strip - 6), 2.5, 8);
            Text(t, btr, style, sheetNo, P((xc + fx1) / 2, fy0 + strip * 0.45), 11.0, 0, center: true);
            Text(t, btr, style, "SHEET " + index + " OF " + total,
                P((xc + fx1) / 2, fy0 + 4), 2.5, 8, center: true);
        }

        private static void Meta(Transaction t, BlockTableRecord btr, ObjectId style,
            string label, string value, double x0, double x1, double y0, double h)
        {
            Text(t, btr, style, label, P(x0 + 2.5, y0 + h - 5), 2.2, 8);
            Text(t, btr, style, value, P(x0 + 2.5, y0 + 3.5), 3.5);
            // x1 bounds the cell; text stays short (dates, initials) so no clipping logic needed
            _ = x1;
        }

        private static void DrawCover(Transaction t, Database sdb, BlockTableRecord btr,
            ObjectId style, double W, double H, string project, string client, string date,
            List<string> numbers, List<string> titles)
        {
            double f = W / PaperW[0];
            Text(t, btr, style, project, P(W / 2, H * 0.66), Math.Max(10.0, 20.0 * f), 0, center: true);
            Text(t, btr, style, client, P(W / 2, H * 0.58), Math.Max(5.0, 7.0 * f), 8, center: true);
            Text(t, btr, style, "GENERATED BY CARSON CORE — " + date,
                P(W / 2, Mb + Strip(W) + 6), 2.5, 8, center: true);

            var rows = new List<string[]>();
            for (int i = 0; i < numbers.Count; i++)
                rows.Add(new[] { numbers[i], titles[i] });
            Table tb = Schedules.BuildTableInto(t, sdb, btr, P(Ml + 15, H * 0.48),
                "SHEET INDEX", new[] { "No", "Sheet" }, rows, 3.5, 8.0, 60.0);
            try { tb.Columns[0].Width = 25.0; } catch { }
            tb.Layer = TextLayer;
        }

        private static void DrawSchedules(Transaction t, Database sdb, BlockTableRecord btr,
            double W, double H, SheetData data)
        {
            double h = 3.0, rowH = 7.0, gap = 12.0;
            double x = Ml + 12, y = H - Mt - 12;
            double colX = x;

            void Place(string title, string[] headers, List<string[]> rows, double colW)
            {
                double tableH = (rows.Count + 2) * rowH;
                if (y - tableH < Mb + Strip(W) + 10)     // column full: flow right
                {
                    colX += 170.0;
                    y = H - Mt - 12;
                }
                Table tb = Schedules.BuildTableInto(t, sdb, btr, P(colX, y), title, headers, rows, h, rowH, colW);
                tb.Layer = TextLayer;
                y -= tableH + gap;
            }

            Place("DOOR SCHEDULE", Schedules.OpeningHeaders, Schedules.OpeningRows(data.Openings, "door", out _), 26.0);
            Place("WINDOW SCHEDULE", Schedules.OpeningHeaders, Schedules.OpeningRows(data.Openings, "window", out _), 26.0);
            Place("STAIR SCHEDULE", Schedules.StairHeaders, Schedules.StairRows(data.Stairs, out _), 18.0);
            Place("ROOM SCHEDULE", Schedules.RoomHeaders, Schedules.RoomRows(data.Rooms), 30.0);
        }

        // ---- drafting primitives (paper space only — this is a sheet engine, not a model tool) ----

        private static Point3d P(double x, double y) => new Point3d(x, y, 0);

        private static void Frame(Transaction t, BlockTableRecord btr,
            double x0, double y0, double x1, double y1, double lw)
        {
            var pl = new Autodesk.AutoCAD.DatabaseServices.Polyline(4) { Layer = FrameLayer, Closed = true };
            pl.AddVertexAt(0, new Point2d(x0, y0), 0, lw, lw);
            pl.AddVertexAt(1, new Point2d(x1, y0), 0, lw, lw);
            pl.AddVertexAt(2, new Point2d(x1, y1), 0, lw, lw);
            pl.AddVertexAt(3, new Point2d(x0, y1), 0, lw, lw);
            btr.AppendEntity(pl);
            t.AddNewlyCreatedDBObject(pl, true);
        }

        private static void Line(Transaction t, BlockTableRecord btr,
            double x0, double y0, double x1, double y1, double lw)
        {
            var pl = new Autodesk.AutoCAD.DatabaseServices.Polyline(2) { Layer = FrameLayer };
            pl.AddVertexAt(0, new Point2d(x0, y0), 0, lw, lw);
            pl.AddVertexAt(1, new Point2d(x1, y1), 0, lw, lw);
            btr.AppendEntity(pl);
            t.AddNewlyCreatedDBObject(pl, true);
        }

        private static void Text(Transaction t, BlockTableRecord btr, ObjectId style, string s,
            Point3d pos, double h, int color = 0, bool center = false)
        {
            var tx = new DBText
            {
                TextString = s ?? "",
                Height = h,
                Position = pos,
                Layer = TextLayer,
            };
            if (style != ObjectId.Null)
                tx.TextStyleId = style;
            if (color > 0)
                tx.ColorIndex = color;
            btr.AppendEntity(tx);
            t.AddNewlyCreatedDBObject(tx, true);
            if (center)
            {
                try
                {
                    tx.HorizontalMode = TextHorizontalMode.TextCenter;
                    tx.VerticalMode = TextVerticalMode.TextVerticalMid;
                    tx.AlignmentPoint = pos;
                    tx.AdjustAlignment(btr.Database);
                }
                catch { }
            }
        }

        private static ObjectId EnsureTextStyle(Transaction t, Database db)
        {
            try
            {
                var tst = (TextStyleTable)t.GetObject(db.TextStyleTableId, OpenMode.ForRead);
                if (tst.Has("CC-SHEET"))
                    return tst["CC-SHEET"];
                tst.UpgradeOpen();
                var rec = new TextStyleTableRecord { Name = "CC-SHEET", FileName = "arial.ttf" };
                ObjectId id = tst.Add(rec);
                t.AddNewlyCreatedDBObject(rec, true);
                return id;
            }
            catch { return ObjectId.Null; }              // Standard style still renders everything
        }

        private static void EnsureLayer(Transaction t, Database db, string name, short aci, bool plottable)
        {
            var lt = (LayerTable)t.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (lt.Has(name))
                return;
            lt.UpgradeOpen();
            var rec = new LayerTableRecord
            {
                Name = name,
                Color = Color.FromColorIndex(ColorMethod.ByAci, aci),
                IsPlottable = plottable,
            };
            lt.Add(rec);
            t.AddNewlyCreatedDBObject(rec, true);
        }

        // ---- regeneration stamp + verify ----

        /// <summary>Mark the file as Glenley-generated so a re-export may replace it. A DWG without
        /// this stamp at the target path is someone's work — never overwritten.</summary>
        private static void Stamp(Transaction t, Database db, SheetData data)
        {
            var nod = (DBDictionary)t.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
            var dict = new DBDictionary();
            nod.SetAt(MarkerDict, dict);
            t.AddNewlyCreatedDBObject(dict, true);
            var xrec = new Xrecord
            {
                Data = new ResultBuffer(
                    new TypedValue((int)DxfCode.Text, data.HostStem),
                    new TypedValue((int)DxfCode.Text, DateTime.Now.ToString("O", CultureInfo.InvariantCulture))),
            };
            dict.SetAt("SRC", xrec);
            t.AddNewlyCreatedDBObject(xrec, true);
        }

        private static bool IsCarsonSheetFile(string path)
        {
            try
            {
                using (var side = new Database(false, true))
                {
                    side.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, true, null);
                    side.CloseInput(true);
                    using (Transaction t = side.TransactionManager.StartTransaction())
                    {
                        var nod = (DBDictionary)t.GetObject(side.NamedObjectsDictionaryId, OpenMode.ForRead);
                        return nod.Contains(MarkerDict);
                    }
                }
            }
            catch { return false; }
        }

        /// <summary>Re-open the SAVED file and count what actually landed — layouts, viewports,
        /// tables, texts, xrefs. The report states these verified counts, never intent.</summary>
        public static string Report(string path, bool replaced, List<string> numbers,
            List<string> titles, List<string> scaleTexts, SheetData data)
        {
            int layouts = 0, viewports = 0, tables = 0, texts = 0, xrefs = 0;
            using (var side = new Database(false, true))
            {
                side.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, true, null);
                side.CloseInput(true);
                using (Transaction t = side.TransactionManager.StartTransaction())
                {
                    var dict = (DBDictionary)t.GetObject(side.LayoutDictionaryId, OpenMode.ForRead);
                    foreach (DBDictionaryEntry e in dict)
                    {
                        var lay = (Layout)t.GetObject(e.Value, OpenMode.ForRead);
                        if (string.Equals(lay.LayoutName, "Model", StringComparison.OrdinalIgnoreCase))
                            continue;
                        layouts++;
                        var btr = (BlockTableRecord)t.GetObject(lay.BlockTableRecordId, OpenMode.ForRead);
                        foreach (ObjectId oid in btr)
                        {
                            DBObject o = t.GetObject(oid, OpenMode.ForRead);
                            if (o is Viewport) viewports++;
                            else if (o is Table) tables++;
                            else if (o is DBText) texts++;
                        }
                    }
                    var bt = (BlockTable)t.GetObject(side.BlockTableId, OpenMode.ForRead);
                    foreach (ObjectId bid in bt)
                        if (((BlockTableRecord)t.GetObject(bid, OpenMode.ForRead)).IsFromExternalReference)
                            xrefs++;
                }
            }

            var sheets = new List<string>();
            for (int i = 0; i < numbers.Count; i++)
                sheets.Add(numbers[i] + " " + titles[i]
                    + (scaleTexts[i].StartsWith("1 :") ? " (" + scaleTexts[i].Replace(" ", "") + ")" : ""));

            return "sheet set created: " + path
                + (replaced ? " (REPLACED the previous Glenley-generated sheet set)" : "")
                + " — " + sheets.Count + " sheets: " + string.Join("; ", sheets)
                + ". Verified in the saved file: " + layouts + " layouts, " + viewports
                + " viewport(s), " + tables + " table(s), " + texts + " text field(s), "
                + xrefs + " xref(s). Schedules tallied "
                + data.Openings.Count(o => string.Equals(o.Family, "door", StringComparison.OrdinalIgnoreCase)) + " door(s), "
                + data.Openings.Count(o => string.Equals(o.Family, "window", StringComparison.OrdinalIgnoreCase)) + " window(s), "
                + data.Stairs.Count + " stair(s), " + data.Rooms.Count + " room(s). "
                + "Title-block values (PROJECT, CLIENT, DRAWN BY …) are editable text placeholders — "
                + "double-click to fill them. The sheets XREF the saved drawing file(s), so SAVE the "
                + "drawing to refresh them; plot or PDF each layout to export";
        }
    }
}
