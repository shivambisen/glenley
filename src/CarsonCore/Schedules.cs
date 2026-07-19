using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.Schedules))]

namespace CarsonCore
{
    /// <summary>
    /// CCSCHED — deterministic door / window / stair schedules built by SCANNING the model's CC
    /// objects and tallying their stored data. No AI, no guessing: identical types are grouped and
    /// counted, and an AutoCAD table is drawn for each. Re-running erases the old tables and redraws
    /// with current counts.
    /// </summary>
    public class Schedules
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        public const string AnchorDict = "CARSON_SCHED";

        [CommandMethod("CCSCHED")]
        public void CcSched()
        {
            Editor ed = Doc.Editor;
            PromptPointResult pr = ed.GetPoint("\nSchedule insertion point (top-left): ");
            if (pr.Status != PromptStatus.OK)
                return;

            Txn.Run((tr, db) => Place(tr, db, pr.Value));
            ed.WriteMessage("\nSchedules generated. They auto-update when you add/edit/delete doors, windows or stairs; erase the tables (or delete_objects kind:\"schedule\") to remove them for good.");
        }

        /// <summary>Place (or re-place) the schedule stack at <paramref name="anchor"/> — the one
        /// entry point CCSCHED and tools share.</summary>
        internal static void Place(Transaction tr, Database db, Point3d anchor)
        {
            EraseOldSchedules(tr, db);
            SetAnchor(tr, db, anchor);
            BuildAll(tr, db, anchor);
        }

        /// <summary>Re-tally and redraw the schedules in place. Called after model changes; no-op if
        /// no schedule has been placed yet. Two field rules live here: (1) if the user ERASED the
        /// tables, that was a deletion order, not a sync problem — forget the anchor so no later
        /// heal resurrects them (CCSCHED re-places at will); (2) if the user MOVED the stack, the
        /// topmost surviving table is the anchor now — redrawing at the stored point would snap the
        /// schedule back under their cursor.</summary>
        public static void Refresh(Transaction tr, Database db)
        {
            if (!TryGetAnchor(tr, db, out Point3d anchor))
                return;
            List<Entity> existing = FindSchedules(tr, db);
            if (existing.Count == 0)
            {
                ClearAnchor(tr, db);
                return;
            }
            Point3d top = anchor;
            double bestY = double.MinValue;
            foreach (Entity ent in existing)
            {
                Point3d p;
                if (ent is Table tb)
                    p = tb.Position;
                else
                {
                    try { Extents3d ex = ent.GeometricExtents; p = new Point3d(ex.MinPoint.X, ex.MaxPoint.Y, 0); }
                    catch { continue; }
                }
                if (p.Y > bestY) { bestY = p.Y; top = p; }
            }
            if (!top.IsEqualTo(anchor))
                SetAnchor(tr, db, top);
            EraseOldSchedules(tr, db);
            BuildAll(tr, db, top);
        }

        /// <summary>Remove the schedule stack for good: erase every table AND clear the anchor, so
        /// nothing re-creates them until the user places schedules again. Returns the table count
        /// erased (0 = there was nothing to delete).</summary>
        internal static int Delete(Transaction tr, Database db)
        {
            List<Entity> tabs = FindSchedules(tr, db);
            foreach (Entity ent in tabs)
            {
                ent.UpgradeOpen();
                ent.Erase();
            }
            ClearAnchor(tr, db);
            return tabs.Count;
        }

        private static void BuildAll(Transaction tr, Database db, Point3d anchor)
        {
            double h = Math.Max(2.5 * Config.AnnotationScale, 100.0);
            double rowH = h * 2.0;
            List<OpeningRecord> openings = OpeningStore.LoadAll(tr, db);
            List<StairRecord> stairRecs = StairStore.LoadAll(tr, db);

            Point3d at = anchor;
            at = DrawDoorWindow(tr, db, at, openings, "door", "DOOR SCHEDULE", h, rowH, out _);
            at = DrawDoorWindow(tr, db, at, openings, "window", "WINDOW SCHEDULE", h, rowH, out _);
            DrawStairs(tr, db, at, stairRecs, h, rowH, out _);
        }

        // ---- anchor storage (NOD) ----

        private static void SetAnchor(Transaction tr, Database db, Point3d p)
        {
            var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
            DBDictionary dict;
            if (nod.Contains(AnchorDict))
                dict = (DBDictionary)tr.GetObject(nod.GetAt(AnchorDict), OpenMode.ForWrite);
            else
            {
                dict = new DBDictionary();
                nod.SetAt(AnchorDict, dict);
                tr.AddNewlyCreatedDBObject(dict, true);
            }
            var xrec = new Xrecord { Data = new ResultBuffer(new TypedValue((int)DxfCode.XCoordinate, p)) };
            dict.SetAt("A", xrec);
            tr.AddNewlyCreatedDBObject(xrec, true);
        }

        private static bool TryGetAnchor(Transaction tr, Database db, out Point3d p)
        {
            p = Point3d.Origin;
            var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            if (!nod.Contains(AnchorDict))
                return false;
            var dict = (DBDictionary)tr.GetObject(nod.GetAt(AnchorDict), OpenMode.ForRead);
            if (!dict.Contains("A"))
                return false;
            var xrec = (Xrecord)tr.GetObject(dict.GetAt("A"), OpenMode.ForRead);
            TypedValue[] v = xrec.Data?.AsArray();
            if (v == null || v.Length < 1 || !(v[0].Value is Point3d pt))
                return false;
            p = pt;
            return true;
        }

        /// <summary>Forget the placement: with no anchor, Refresh is a no-op — deleted schedules
        /// STAY deleted through every later heal.</summary>
        private static void ClearAnchor(Transaction tr, Database db)
        {
            var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            if (!nod.Contains(AnchorDict))
                return;
            var dict = (DBDictionary)tr.GetObject(nod.GetAt(AnchorDict), OpenMode.ForWrite);
            dict.Erase();
        }

        // ---- door / window ----

        private static Point3d DrawDoorWindow(Transaction tr, Database db, Point3d at,
            List<OpeningRecord> openings, string family, string title, double h, double rowH, out int groups)
        {
            List<string[]> rows = OpeningRows(openings, family, out groups);
            BuildTable(tr, db, at, title, OpeningHeaders, rows, h, rowH);
            return new Point3d(at.X, at.Y - (rows.Count + 2) * rowH - rowH, 0); // gap below
        }

        // ---- shared tally primitives (the SHEET SET engine renders these same schedules into a
        // sheet file's paper space, so the tallies must stay pure over the records) ----

        internal static readonly string[] OpeningHeaders = { "Mark", "Type", "Width", "Qty" };
        internal static readonly string[] StairHeaders = { "Mark", "Risers", "R", "T", "Width", "FtF", "Qty" };
        internal static readonly string[] RoomHeaders = { "Mark", "Name", "Type", "Area m²" };

        /// <summary>Tally identical (type, width) within the family into schedule rows —
        /// D1/W1-style marks, one row per distinct group, "(none)" placeholder when empty.</summary>
        internal static List<string[]> OpeningRows(List<OpeningRecord> openings, string family, out int groups)
        {
            var order = new List<string>();
            var tally = new Dictionary<string, (string type, double width, int count)>();
            foreach (OpeningRecord o in openings)
            {
                if (!string.Equals(o.Family, family, StringComparison.OrdinalIgnoreCase))
                    continue;
                string key = o.TypeKey + "|" + o.Width.ToString("0.#", CultureInfo.InvariantCulture);
                if (!tally.TryGetValue(key, out var g))
                {
                    order.Add(key);
                    g = (o.TypeKey, o.Width, 0);
                }
                tally[key] = (g.type, g.width, g.count + 1);
            }

            var rows = new List<string[]>();
            int n = 0;
            string mark = family == "window" ? "W" : "D";
            foreach (string key in order)
            {
                var g = tally[key];
                rows.Add(new[] { mark + (++n), g.type, g.width.ToString("0", CultureInfo.InvariantCulture), g.count.ToString() });
            }
            groups = order.Count;
            if (rows.Count == 0)
                rows.Add(new[] { "—", "(none)", "", "0" });
            return rows;
        }

        /// <summary>One row per room (rooms are individuals, never grouped): mark, stored name and
        /// type, boundary area in m². Ordered by name so the schedule reads alphabetically.</summary>
        internal static List<string[]> RoomRows(List<RoomRecord> rooms)
        {
            var sorted = new List<RoomRecord>(rooms);
            sorted.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            var rows = new List<string[]>();
            int n = 0;
            foreach (RoomRecord rm in sorted)
                rows.Add(new[]
                {
                    "R" + (++n),
                    string.IsNullOrEmpty(rm.Name) ? "(unnamed)" : rm.Name,
                    rm.Type ?? "",
                    (rm.Area / 1e6).ToString("0.0", CultureInfo.InvariantCulture),
                });
            if (rows.Count == 0)
                rows.Add(new[] { "—", "(none)", "", "" });
            return rows;
        }

        // ---- stairs ----

        private static Point3d DrawStairs(Transaction tr, Database db, Point3d at,
            List<StairRecord> stairRecs, double h, double rowH, out int groups)
        {
            List<string[]> rows = StairRows(stairRecs, out groups);
            BuildTable(tr, db, at, "STAIR SCHEDULE", StairHeaders, rows, h, rowH);
            return at;
        }

        /// <summary>Tally identical (risers, width, height) stairs into schedule rows with the
        /// riser/going geometry of each group.</summary>
        internal static List<string[]> StairRows(List<StairRecord> stairRecs, out int groups)
        {
            var order = new List<string>();
            var tally = new Dictionary<string, (int n, double r, double t, double w, double ht, int count)>();
            foreach (StairRecord s in stairRecs)
            {
                string key = $"{s.Risers}|{s.Width:0}|{s.Height:0}";
                if (!tally.TryGetValue(key, out var g))
                {
                    order.Add(key);
                    g = (s.Risers, s.Riser, s.Going, s.Width, s.Height, 0);
                }
                tally[key] = (g.n, g.r, g.t, g.w, g.ht, g.count + 1);
            }

            var rows = new List<string[]>();
            int idx = 0;
            foreach (string key in order)
            {
                var g = tally[key];
                rows.Add(new[]
                {
                    "ST" + (++idx),
                    g.n.ToString(),
                    g.r.ToString("0", CultureInfo.InvariantCulture),
                    g.t.ToString("0", CultureInfo.InvariantCulture),
                    g.w.ToString("0", CultureInfo.InvariantCulture),
                    g.ht.ToString("0", CultureInfo.InvariantCulture),
                    g.count.ToString(),
                });
            }
            groups = order.Count;
            if (rows.Count == 0)
                rows.Add(new[] { "—", "0", "", "", "", "", "0" });
            return rows;
        }

        // ---- table ----

        private static void BuildTable(Transaction tr, Database db, Point3d pos, string title,
            string[] headers, List<string[]> rows, double h, double rowH)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
            Table tb = BuildTableInto(tr, db, ms, pos, title, headers, rows, h, rowH, h * 7.0);
            // Model-space schedules carry the marker so Refresh() can erase-and-redraw them.
            WallXData.EnsureRegApp(tr, db);
            tb.XData = WallXData.IdXData(WallXData.SchedMarker, Guid.NewGuid());
        }

        /// <summary>Render one schedule table into <paramref name="owner"/> (model space here,
        /// a sheet layout's paper space in the SHEET SET engine — heights/widths are in the
        /// owner block's units: model mm vs paper mm).</summary>
        internal static Table BuildTableInto(Transaction tr, Database db, BlockTableRecord owner,
            Point3d pos, string title, string[] headers, List<string[]> rows, double h, double rowH,
            double colW)
        {
            int cols = headers.Length;
            int numRows = 2 + rows.Count; // title + header + data

            var tb = new Table();
            tb.TableStyle = db.Tablestyle;
            tb.SetSize(numRows, cols);
            tb.Position = pos;
            tb.SetRowHeight(rowH);
            tb.SetColumnWidth(colW);

            tb.Cells[0, 0].TextString = title;
            tb.Cells[0, 0].TextHeight = h * 1.25;
            for (int c = 0; c < cols; c++)
            {
                tb.Cells[1, c].TextString = headers[c];
                tb.Cells[1, c].TextHeight = h;
            }
            for (int r = 0; r < rows.Count; r++)
            {
                for (int c = 0; c < cols && c < rows[r].Length; c++)
                {
                    tb.Cells[2 + r, c].TextString = rows[r][c];
                    tb.Cells[2 + r, c].TextHeight = h;
                }
            }

            try { tb.GenerateLayout(); } catch { }

            owner.AppendEntity(tb);
            tr.AddNewlyCreatedDBObject(tb, true);
            return tb;
        }

        /// <summary>Every live schedule table (SCHED marker) in model space, opened ForRead.</summary>
        private static List<Entity> FindSchedules(Transaction tr, Database db)
        {
            var found = new List<Entity>();
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
                if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent && !ent.IsErased
                    && WallXData.TryReadId(ent, WallXData.SchedMarker, out _))
                    found.Add(ent);
            return found;
        }

        private static void EraseOldSchedules(Transaction tr, Database db)
        {
            foreach (Entity ent in FindSchedules(tr, db))
            {
                ent.UpgradeOpen();
                ent.Erase();
            }
        }
    }
}
