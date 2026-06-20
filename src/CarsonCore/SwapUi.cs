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

        // ---- right-click context menu ----

        private static AcWin.ContextMenuExtension menu;
        private static AcWin.MenuItem editItem;
        private static readonly Type[] HostClasses = { typeof(BlockReference) };

        public static void Register()
        {
            if (menu == null)
            {
                editItem = new AcWin.MenuItem("Carson: Edit (type & size)…");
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
            bool show = !FirstSelectedOpening().IsNull;
            menu.MenuItems.Clear();
            if (show)
                menu.MenuItems.Add(editItem);
        }

        private static void OnEditClicked(object sender, EventArgs e)
        {
            ObjectId oid = FirstSelectedOpening();
            if (!oid.IsNull)
                OpeningCommands.EditObject(oid);
        }

        // ---- double-click ----

        private static bool dblHooked;
        private static bool editIdleHooked;
        private static ObjectId pendingEdit = ObjectId.Null;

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
                ObjectId oid = FirstSelectedOpening();
                if (oid.IsNull)
                    return;
                pendingEdit = oid;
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
            pendingEdit = ObjectId.Null;
            if (!oid.IsNull)
                OpeningCommands.EditObject(oid);
        }

        private static ObjectId FirstSelectedOpening()
        {
            var doc = AcAp.DocumentManager.MdiActiveDocument;
            if (doc == null)
                return ObjectId.Null;

            PromptSelectionResult psr = doc.Editor.SelectImplied();
            if (psr.Status != PromptStatus.OK || psr.Value == null)
                return ObjectId.Null;

            ObjectId result = ObjectId.Null;
            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                foreach (SelectedObject so in psr.Value)
                {
                    if (so == null)
                        continue;
                    if (tr.GetObject(so.ObjectId, OpenMode.ForRead) is Entity ent
                        && WallXData.TryReadSymbolId(ent, out _))
                    {
                        result = so.ObjectId;
                        break;
                    }
                }
                tr.Commit();
            }
            return result;
        }
    }
}
