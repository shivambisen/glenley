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

            Txn.Run((tr, db) =>
            {
                EraseOldSchedules(tr, db);
                SetAnchor(tr, db, pr.Value);
                BuildAll(tr, db, pr.Value);
            });
            ed.WriteMessage("\nSchedules generated. They auto-update when you add/edit/delete doors, windows or stairs.");
        }

        /// <summary>Re-tally and redraw the schedules in place. Called after model changes; no-op if
        /// no schedule has been placed yet.</summary>
        public static void Refresh(Transaction tr, Database db)
        {
            if (!TryGetAnchor(tr, db, out Point3d anchor))
                return;
            EraseOldSchedules(tr, db);
            BuildAll(tr, db, anchor);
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

        // ---- door / window ----

        private static Point3d DrawDoorWindow(Transaction tr, Database db, Point3d at,
            List<OpeningRecord> openings, string family, string title, double h, double rowH, out int groups)
        {
            // Tally identical (type, width) within the family.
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
            if (rows.Count == 0)
                rows.Add(new[] { "—", "(none)", "", "0" });

            groups = order.Count;
            BuildTable(tr, db, at, title, new[] { "Mark", "Type", "Width", "Qty" }, rows, h, rowH);
            return new Point3d(at.X, at.Y - (rows.Count + 2) * rowH - rowH, 0); // gap below
        }

        // ---- stairs ----

        private static Point3d DrawStairs(Transaction tr, Database db, Point3d at,
            List<StairRecord> stairRecs, double h, double rowH, out int groups)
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
            if (rows.Count == 0)
                rows.Add(new[] { "—", "0", "", "", "", "", "0" });

            groups = order.Count;
            BuildTable(tr, db, at, "STAIR SCHEDULE",
                new[] { "Mark", "Risers", "R", "T", "Width", "FtF", "Qty" }, rows, h, rowH);
            return at;
        }

        // ---- table ----

        private static void BuildTable(Transaction tr, Database db, Point3d pos, string title,
            string[] headers, List<string[]> rows, double h, double rowH)
        {
            int cols = headers.Length;
            int numRows = 2 + rows.Count; // title + header + data

            var tb = new Table();
            tb.TableStyle = db.Tablestyle;
            tb.SetSize(numRows, cols);
            tb.Position = pos;
            tb.SetRowHeight(rowH);
            tb.SetColumnWidth(h * 7.0);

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

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
            ms.AppendEntity(tb);
            tr.AddNewlyCreatedDBObject(tb, true);
            WallXData.EnsureRegApp(tr, db);
            tb.XData = WallXData.IdXData(WallXData.SchedMarker, Guid.NewGuid());
        }

        private static void EraseOldSchedules(Transaction tr, Database db)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            var toErase = new List<ObjectId>();
            foreach (ObjectId oid in ms)
                if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent
                    && WallXData.TryReadId(ent, WallXData.SchedMarker, out _))
                    toErase.Add(oid);
            foreach (ObjectId oid in toErase)
                ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();
        }
    }
}
