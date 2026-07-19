using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using AcAp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcCoreAp = Autodesk.AutoCAD.ApplicationServices.Core.Application;
using AcWin = Autodesk.AutoCAD.Windows;

namespace CarsonCore
{
    /// <summary>
    /// Mouse-driven editing UI for openings: a properties panel (change type + width + hand)
    /// opened by double-clicking an opening or via its right-click menu. OpeningCommands has the
    /// command-line equivalents as a fallback.
    /// </summary>
    public static class SwapUi
    {
        /// <summary>
        /// Modal properties panel. Lists the family's types (current preselected) plus width and
        /// hand. Returns true with the chosen values on OK.
        /// </summary>
        public static bool EditOpening(string family, string curType, double curWidth, int curHand,
                                       out string typeKey, out double width, out int hand)
        {
            typeKey = curType; width = curWidth; hand = curHand;

            var types = new List<IObjectType>(TypeCatalog.ForFamily(family));
            if (types.Count == 0)
                return false;

            using (var form = new Form())
            using (var list = new ListBox())
            using (var preview = new Panel())
            using (var lblW = new Label())
            using (var txtW = new TextBox())
            using (var lblH = new Label())
            using (var cboH = new ComboBox())
            using (var ok = new Button())
            using (var cancel = new Button())
            {
                form.Text = "Edit " + family;
                form.Width = 330; form.Height = 540;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.StartPosition = FormStartPosition.CenterScreen;
                form.MinimizeBox = false; form.MaximizeBox = false;

                list.Left = 12; list.Top = 12; list.Width = 294; list.Height = 180;
                foreach (IObjectType t in types)
                    list.Items.Add(t.Display);
                int cur = types.FindIndex(t => string.Equals(t.Key, curType, StringComparison.OrdinalIgnoreCase));
                list.SelectedIndex = cur >= 0 ? cur : 0;

                preview.Left = 12; preview.Top = 200; preview.Width = 294; preview.Height = 170;
                preview.BorderStyle = BorderStyle.FixedSingle;
                preview.BackColor = Color.White;
                preview.Paint += (s, e) =>
                {
                    if (list.SelectedIndex < 0) return;
                    PreviewRenderer.Draw(e.Graphics, preview.ClientSize.Width, preview.ClientSize.Height,
                        family, types[list.SelectedIndex].Key, cboH.SelectedIndex);
                };
                list.SelectedIndexChanged += (s, e) => preview.Invalidate();

                lblW.Left = 12; lblW.Top = 384; lblW.Width = 60; lblW.Text = "Width";
                txtW.Left = 80; txtW.Top = 381; txtW.Width = 226;
                txtW.Text = curWidth.ToString("0.###", CultureInfo.InvariantCulture);

                lblH.Left = 12; lblH.Top = 416; lblH.Width = 60; lblH.Text = "Hand";
                cboH.Left = 80; cboH.Top = 413; cboH.Width = 226;
                cboH.DropDownStyle = ComboBoxStyle.DropDownList;
                cboH.Items.AddRange(new object[] { "0 — A / near", "1 — B / near", "2 — A / far", "3 — B / far" });
                cboH.SelectedIndex = Math.Max(0, Math.Min(3, curHand));
                cboH.SelectedIndexChanged += (s, e) => preview.Invalidate();

                ok.Text = "OK"; ok.DialogResult = DialogResult.OK; ok.Left = 146; ok.Top = 466; ok.Width = 75;
                cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.Left = 231; cancel.Top = 466; cancel.Width = 75;

                form.Controls.AddRange(new Control[] { list, preview, lblW, txtW, lblH, cboH, ok, cancel });
                form.AcceptButton = ok; form.CancelButton = cancel;

                if (AcAp.ShowModalDialog(form) != DialogResult.OK || list.SelectedIndex < 0)
                    return false;

                typeKey = types[list.SelectedIndex].Key;
                if (double.TryParse(txtW.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out double w) && w > 0)
                    width = w;
                hand = cboH.SelectedIndex;
                return true;
            }
        }

        /// <summary>Simple modal type picker (used by stair swap). Returns the chosen key or null.</summary>
        public static string ChooseType(string family, string current)
        {
            var types = new List<IObjectType>(TypeCatalog.ForFamily(family));
            if (types.Count == 0)
                return null;

            using (var form = new Form())
            using (var list = new ListBox())
            using (var ok = new Button())
            using (var cancel = new Button())
            {
                form.Text = "Swap " + family + " type";
                form.Width = 300; form.Height = 320;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.StartPosition = FormStartPosition.CenterScreen;
                form.MinimizeBox = false; form.MaximizeBox = false;

                list.Left = 12; list.Top = 12; list.Width = 264; list.Height = 210;
                foreach (IObjectType t in types)
                    list.Items.Add(t.Display);
                int cur = types.FindIndex(t => string.Equals(t.Key, current, StringComparison.OrdinalIgnoreCase));
                list.SelectedIndex = cur >= 0 ? cur : 0;

                ok.Text = "OK"; ok.DialogResult = DialogResult.OK; ok.Left = 116; ok.Top = 240; ok.Width = 75;
                cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.Left = 201; cancel.Top = 240; cancel.Width = 75;

                form.Controls.AddRange(new Control[] { list, ok, cancel });
                form.AcceptButton = ok; form.CancelButton = cancel;

                if (AcAp.ShowModalDialog(form) != DialogResult.OK || list.SelectedIndex < 0)
                    return null;
                return types[list.SelectedIndex].Key;
            }
        }

        /// <summary>
        /// Component property editor: variant list (procedural ↔ learned presets) with a live PLAN
        /// PREVIEW of the selected variant, plus rotation (degrees) and size (%). Returns the new
        /// values on OK. <paramref name="previews"/> is keyed by type key (precomputed by the caller).
        /// </summary>
        public static bool EditComponent(string family, string curKey, double curRotDeg, double curScalePct,
            List<IComponentType> types, Dictionary<string, ComponentPreview> previews,
            out string key, out double rotDeg, out double scaleFactor)
        {
            key = curKey; rotDeg = curRotDeg; scaleFactor = curScalePct / 100.0;
            if (types == null || types.Count == 0)
                return false;

            using (var form = new Form())
            using (var list = new ListBox())
            using (var preview = new Panel())
            using (var lblR = new Label())
            using (var txtR = new TextBox())
            using (var lblS = new Label())
            using (var txtS = new TextBox())
            using (var info = new Label())
            using (var ok = new Button())
            using (var cancel = new Button())
            {
                form.Text = "Edit component — " + family;
                form.Width = 344; form.Height = 540;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.StartPosition = FormStartPosition.CenterScreen;
                form.MinimizeBox = false; form.MaximizeBox = false;

                list.SetBounds(12, 12, 312, 150);
                foreach (IComponentType t in types)
                    list.Items.Add(t.Display + (t.IsPreset ? "  [preset]" : ""));
                int cur = types.FindIndex(t => string.Equals(t.Key, curKey, StringComparison.OrdinalIgnoreCase));
                list.SelectedIndex = cur >= 0 ? cur : 0;

                preview.SetBounds(12, 170, 312, 250);
                preview.BorderStyle = BorderStyle.FixedSingle;
                preview.BackColor = Color.White;
                preview.Paint += (s, e) =>
                {
                    if (list.SelectedIndex < 0) return;
                    IComponentType t = types[list.SelectedIndex];
                    if (previews != null && previews.TryGetValue(t.Key, out ComponentPreview pv) && pv != null)
                        pv.Draw(e.Graphics, preview.ClientSize.Width, preview.ClientSize.Height);
                };

                info.SetBounds(12, 424, 312, 18);
                void ShowInfo()
                {
                    IComponentType t = types[list.SelectedIndex];
                    info.Text = $"{t.Footprint.Width:0}×{t.Footprint.Depth:0} mm  ·  {t.Hint}  ·  {t.FurnitureLayer}";
                }
                list.SelectedIndexChanged += (s, e) => { preview.Invalidate(); ShowInfo(); };
                ShowInfo();

                lblR.SetBounds(12, 450, 70, 20); lblR.Text = "Rotation°";
                txtR.SetBounds(84, 447, 70, 22);
                txtR.Text = curRotDeg.ToString("0.#", CultureInfo.InvariantCulture);

                lblS.SetBounds(170, 450, 50, 20); lblS.Text = "Size %";
                txtS.SetBounds(222, 447, 70, 22);
                txtS.Text = curScalePct.ToString("0.#", CultureInfo.InvariantCulture);

                ok.Text = "OK"; ok.DialogResult = DialogResult.OK; ok.SetBounds(166, 478, 75, 26);
                cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(249, 478, 75, 26);

                form.Controls.AddRange(new Control[] { list, preview, info, lblR, txtR, lblS, txtS, ok, cancel });
                form.AcceptButton = ok; form.CancelButton = cancel;

                if (AcAp.ShowModalDialog(form) != DialogResult.OK || list.SelectedIndex < 0)
                    return false;

                key = types[list.SelectedIndex].Key;
                if (double.TryParse(txtR.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out double rd))
                    rotDeg = rd;
                if (double.TryParse(txtS.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out double sp) && sp > 0)
                    scaleFactor = sp / 100.0;
                return true;
            }
        }

        /// <summary>
        /// Stair property editor: floor-to-floor height, width, railing mode and width side, with a
        /// live N/R/T readout and a section preview. Returns the new values on OK.
        /// </summary>
        public static bool EditStair(double h, double w, int rail, int side,
            out double nh, out double nw, out int nrail, out int nside)
        {
            nh = h; nw = w; nrail = rail; nside = side;
            int sideIn = side;

            using (var form = new Form())
            using (var lblH = new Label())
            using (var txtH = new TextBox())
            using (var lblW = new Label())
            using (var txtW = new TextBox())
            using (var lblR = new Label())
            using (var cboR = new ComboBox())
            using (var chkF = new CheckBox())
            using (var info = new Label())
            using (var preview = new Panel())
            using (var ok = new Button())
            using (var cancel = new Button())
            {
                form.Text = "Edit stair";
                form.Width = 340; form.Height = 470;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.StartPosition = FormStartPosition.CenterScreen;
                form.MinimizeBox = false; form.MaximizeBox = false;

                lblH.SetBounds(12, 15, 130, 20); lblH.Text = "Floor-to-floor H";
                txtH.SetBounds(150, 12, 160, 22);
                txtH.Text = h.ToString("0.###", CultureInfo.InvariantCulture);

                lblW.SetBounds(12, 47, 130, 20); lblW.Text = "Width W";
                txtW.SetBounds(150, 44, 160, 22);
                txtW.Text = w.ToString("0.###", CultureInfo.InvariantCulture);

                lblR.SetBounds(12, 79, 130, 20); lblR.Text = "Railing";
                cboR.SetBounds(150, 76, 160, 22);
                cboR.DropDownStyle = ComboBoxStyle.DropDownList;
                cboR.Items.AddRange(new object[] { "None", "Left", "Right", "Both", "Auto (non-wall)" });
                cboR.SelectedIndex = Math.Max(0, Math.Min(4, rail));

                chkF.SetBounds(150, 104, 160, 22); chkF.Text = "Flip width side";

                info.SetBounds(12, 132, 300, 20); info.Text = "";

                preview.SetBounds(12, 158, 300, 230);
                preview.BorderStyle = BorderStyle.FixedSingle;
                preview.BackColor = Color.White;

                void Recompute()
                {
                    StairSolution s = StairSolver.Solve(ParseOr(txtH, h), 0, ParseOr(txtW, w), "straight");
                    info.Text = $"N={s.Risers}  R={s.Riser:0.#}  T={s.Going:0.#}  " +
                                $"2R+T={2 * s.Riser + s.Going:0.#}  pitch={s.PitchDeg:0.#}°";
                    preview.Invalidate();
                }
                txtH.TextChanged += (s, e) => Recompute();
                txtW.TextChanged += (s, e) => Recompute();
                preview.Paint += (s, e) =>
                    DrawSectionPreview(e.Graphics, preview.ClientSize.Width, preview.ClientSize.Height,
                        ParseOr(txtH, h), ParseOr(txtW, w));
                Recompute();

                ok.Text = "OK"; ok.DialogResult = DialogResult.OK; ok.SetBounds(150, 398, 75, 26);
                cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(235, 398, 75, 26);

                form.Controls.AddRange(new Control[] { lblH, txtH, lblW, txtW, lblR, cboR, chkF, info, preview, ok, cancel });
                form.AcceptButton = ok; form.CancelButton = cancel;

                if (AcAp.ShowModalDialog(form) != DialogResult.OK)
                    return false;

                nh = ParseOr(txtH, h);
                nw = ParseOr(txtW, w);
                nrail = cboR.SelectedIndex;
                nside = chkF.Checked ? -sideIn : sideIn;
                return true;
            }
        }

        private static double ParseOr(TextBox t, double def)
            => double.TryParse(t.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out double v) && v > 0 ? v : def;

        private static void DrawSectionPreview(Graphics g, int W, int H, double h, double w)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.White);
            StairSolution s = StairSolver.Solve(h, 0, w, "straight");
            int n = Math.Max(1, s.Risers);
            double R = s.Riser, T = s.Going, totalW = (n - 1) * T, totalH = n * R;
            if (totalW <= 0 || totalH <= 0) return;

            double m = 14;
            double sc = Math.Min((W - 2 * m) / totalW, (H - 2 * m) / totalH);
            PointF P(double x, double y) => new PointF((float)(m + x * sc), (float)(H - m - y * sc));

            using (var pen = new Pen(Color.Black, 1.5f))
            {
                double x = 0;
                PointF prev = P(0, 0);
                for (int i = 1; i <= n; i++)
                {
                    PointF rt = P(x, i * R);
                    g.DrawLine(pen, prev, rt);
                    prev = rt;
                    if (i < n)
                    {
                        x += T;
                        PointF te = P(x, i * R);
                        g.DrawLine(pen, prev, te);
                        prev = te;
                    }
                }
            }
        }

        // ---- right-click context menu ----

        private static AcWin.ContextMenuExtension menu;
        private static AcWin.MenuItem editItem;
        private static readonly Type[] HostClasses = { typeof(BlockReference) };

        public static void Register()
        {
            if (menu == null)
            {
                editItem = new AcWin.MenuItem("Glenley: Edit (type & size)…");
                editItem.Click += OnEditClicked;
                menu = new AcWin.ContextMenuExtension();
                menu.MenuItems.Add(editItem);
                menu.Popup += OnPopup;
                foreach (Type t in HostClasses)
                    AcAp.AddObjectContextMenuExtension(RXObject.GetClass(t), menu);
            }
            RegisterDoubleClick();
        }

        public static void Unregister()
        {
            UnregisterDoubleClick();
            if (menu == null)
                return;
            try
            {
                foreach (Type t in HostClasses)
                    AcAp.RemoveObjectContextMenuExtension(RXObject.GetClass(t), menu);
            }
            catch { }
            menu = null;
            editItem = null;
        }

        private static void OnPopup(object sender, EventArgs e)
        {
            FirstSelectedCarson(out _, out string kind);
            menu.MenuItems.Clear();
            if (kind != null)
                menu.MenuItems.Add(editItem);
        }

        private static void OnEditClicked(object sender, EventArgs e)
        {
            FirstSelectedCarson(out ObjectId oid, out string kind);
            EditByKind(oid, kind);
        }

        /// <summary>Route an edit to the right property editor by object kind.</summary>
        private static void EditByKind(ObjectId oid, string kind)
        {
            if (oid.IsNull || kind == null)
                return;
            if (kind == "stair")
                StairCommands.EditStair(oid);
            else if (kind == "component")
                ComponentCommands.Swap(oid);
            else
                OpeningCommands.EditObject(oid);
        }

        // ---- double-click ----

        private static bool dblHooked;
        private static bool editIdleHooked;
        private static ObjectId pendingEdit = ObjectId.Null;
        private static string pendingKind;

        private static void RegisterDoubleClick()
        {
            if (dblHooked)
                return;
            dblHooked = true;
            AcCoreAp.BeginDoubleClick += OnBeginDoubleClick;
        }

        private static void UnregisterDoubleClick()
        {
            if (!dblHooked)
                return;
            dblHooked = false;
            try { AcCoreAp.BeginDoubleClick -= OnBeginDoubleClick; } catch { }
        }

        private static void OnBeginDoubleClick(object sender, Autodesk.AutoCAD.ApplicationServices.BeginDoubleClickEventArgs e)
        {
            // The double-clicked object is in the implied selection. Defer the modal panel to the
            // next idle so we don't open a dialog from inside the event.
            try
            {
                FirstSelectedCarson(out ObjectId oid, out string kind);
                if (kind == null)
                    return;
                pendingEdit = oid;
                pendingKind = kind;
                if (!editIdleHooked)
                {
                    editIdleHooked = true;
                    AcAp.Idle += OnEditIdle;
                }
            }
            catch { }
        }

        private static void OnEditIdle(object sender, EventArgs e)
        {
            try { AcAp.Idle -= OnEditIdle; } catch { }
            editIdleHooked = false;
            ObjectId oid = pendingEdit;
            string kind = pendingKind;
            pendingEdit = ObjectId.Null;
            pendingKind = null;
            EditByKind(oid, kind);
        }

        /// <summary>First selected Glenley object: kind = "opening" | "stair" | null.</summary>
        private static void FirstSelectedCarson(out ObjectId oid, out string kind)
        {
            oid = ObjectId.Null;
            kind = null;
            var doc = AcAp.DocumentManager.MdiActiveDocument;
            if (doc == null)
                return;

            PromptSelectionResult psr = doc.Editor.SelectImplied();
            if (psr.Status != PromptStatus.OK || psr.Value == null)
                return;

            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                foreach (SelectedObject so in psr.Value)
                {
                    if (so == null || !(tr.GetObject(so.ObjectId, OpenMode.ForRead) is Entity ent))
                        continue;
                    if (WallXData.TryReadSymbolId(ent, out _)) { oid = so.ObjectId; kind = "opening"; break; }
                    if (WallXData.TryReadId(ent, WallXData.StairMarker, out _)) { oid = so.ObjectId; kind = "stair"; break; }
                    if (WallXData.TryReadId(ent, WallXData.CompMarker, out _)) { oid = so.ObjectId; kind = "component"; break; }
                }
                tr.Commit();
            }
        }
    }
}
