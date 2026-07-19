using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using AcCoreAp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace CarsonCore
{
    /// <summary>
    /// Seamless in-place editing of a floor xref FROM the host — AutoCAD's REFEDIT machinery with
    /// every interactive step automated away, so a floor "feels like a normal drawing":
    ///
    ///   DOUBLE-CLICK on a floor's plan  → the reference is checked out in place, silently: the
    ///     command-line -REFEDIT is driven (no Reference Edit dialog), the floor's open tab is
    ///     saved+closed first (its file lock is what makes raw REFEDIT fail), and default settings
    ///     (top nesting level, all objects) are applied. Normal tools + UNDO then work directly on
    ///     the floor's geometry.
    ///   ESC (with nothing selected / no command) or DOUBLE-CLICK on empty space → the session is
    ///     closed and SAVED back into the floor's DWG (REFCLOSE Save, its confirm alert auto-OK'd);
    ///     the ProjectWatcher then reloads the xref and rebuilds stale sections.
    ///
    /// XDBLCLKEDIT is forced to 0 while the plugin is loaded (restored on unload) so AutoCAD's own
    /// double-click action — the Reference Edit DIALOG — never competes with this flow. CCXEDIT and
    /// CCDONE drive the same entry/exit paths from the command line.
    /// </summary>
    public static class RefEditFlow
    {
        private static bool hooked;
        private static bool sessionOurs;            // the current REFEDIT session was started here
        private static string sessionFile = "";     // file name for messages
        private static string pendingPath;          // deferred entry (idle: needs app context)
        private static Point3d pendingPick;
        private static volatile bool pendingClose;  // deferred REFCLOSE Save
        private static object prevXdblclkedit;
        private static int xdcRetries = 5;          // keep forcing XDBLCLKEDIT=0 until it sticks

        // ---- lifecycle ----

        public static void Start()
        {
            if (hooked)
                return;
            hooked = true;
            try { prevXdblclkedit = Application.GetSystemVariable("XDBLCLKEDIT"); } catch { prevXdblclkedit = null; }
            ForceXdblclkeditOff();   // our double-click replaces the dialog; retried on idle if it didn't stick
            AcCoreAp.BeginDoubleClick += OnBeginDoubleClick;
            Application.PreTranslateMessage += OnPreTranslateMessage;
            Application.Idle += OnIdle;
            // Belt & braces against the Reference Edit DIALOG: whatever launches the native REFEDIT
            // while our own checkout is queued (the CUI double-click action ignores XDBLCLKEDIT on
            // some setups) gets vetoed — our command-line session takes over on the next idle.
            Application.DocumentManager.DocumentLockModeChanged += OnLockModeChanged;
        }

        public static void Stop()
        {
            if (!hooked)
                return;
            hooked = false;
            try { AcCoreAp.BeginDoubleClick -= OnBeginDoubleClick; } catch { }
            try { Application.PreTranslateMessage -= OnPreTranslateMessage; } catch { }
            try { Application.Idle -= OnIdle; } catch { }
            try { Application.DocumentManager.DocumentLockModeChanged -= OnLockModeChanged; } catch { }
            AutoDismiss.Disarm();
            if (prevXdblclkedit != null)
                try { Application.SetSystemVariable("XDBLCLKEDIT", Convert.ToInt16(prevXdblclkedit)); } catch { }
        }

        private static void ForceXdblclkeditOff()
        {
            try { Application.SetSystemVariable("XDBLCLKEDIT", (short)0); return; } catch { }
            try { Application.SetSystemVariable("XDBLCLKEDIT", 0); } catch { }
        }

        /// <summary>Kill the native REFEDIT (the Reference Edit dialog) when OUR checkout of the same
        /// double-click is queued — the command-line session replaces it. Our own -REFEDIT is sent
        /// only after <see cref="pendingPath"/> is cleared, so it never self-vetoes.</summary>
        private static void OnLockModeChanged(object sender, DocumentLockModeChangedEventArgs e)
        {
            try
            {
                if (pendingPath == null)
                    return;
                string n = (e.GlobalCommandName ?? "").TrimStart('_', '.').ToUpperInvariant();
                if (n == "REFEDIT")
                    e.Veto();
            }
            catch { }
        }

        // ---- entry / exit API (double-click and CCXEDIT/CCDONE both land here) ----

        /// <summary>Queue the in-place checkout of <paramref name="absPath"/>; <paramref name="pick"/>
        /// must lie ON the xref's geometry (it answers -REFEDIT's "Select reference" pick).</summary>
        public static void Begin(string absPath, Point3d pick)
        {
            pendingPath = absPath;
            pendingPick = pick;
        }

        /// <summary>Queue "save the session back into the floor file" (REFCLOSE Save).</summary>
        public static void QueueClose() { pendingClose = true; }

        /// <summary>The abs path of the xref DWG a block reference points to, else null.</summary>
        public static string ResolveXref(Transaction tr, Database db, ObjectId id)
        {
            if (!(tr.GetObject(id, OpenMode.ForRead) is BlockReference br)) return null;
            if (!(tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) is BlockTableRecord btr)
                || !btr.IsFromExternalReference) return null;
            string p = btr.PathName ?? "";
            if (!Path.IsPathRooted(p))
            {
                string dir = ProjectModel.ProjectDir(db);
                if (dir == null) return null;
                p = Path.Combine(dir, p);
            }
            try { return Path.GetFullPath(p); } catch { return null; }
        }

        // ---- event handlers ----

        /// <summary>Double-click IN a floor plan checks it out; double-click on EMPTY space while a
        /// session is open saves+closes it. Glenley entities keep their own double-click editor
        /// (SwapUi) — they never appear here because an xref pick selects the xref's BlockReference.</summary>
        private static void OnBeginDoubleClick(object sender, BeginDoubleClickEventArgs e)
        {
            try
            {
                Document doc = Application.DocumentManager.MdiActiveDocument;
                if (doc == null)
                    return;
                Editor ed = doc.Editor;
                PromptSelectionResult sel = ed.SelectImplied();
                bool none = sel.Status != PromptStatus.OK || sel.Value == null || sel.Value.Count == 0;

                if (ProjectEdit.InRefEdit())
                {
                    if (none)
                        pendingClose = true;   // "click out" of the session — however it was started
                    return;
                }
                if (none || sel.Value.Count != 1)
                    return;

                string abs = null;
                ObjectId id = sel.Value[0].ObjectId;
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    abs = ResolveXref(tr, doc.Database, id);
                    tr.Commit();
                }
                if (abs == null)
                    return;   // not an xref — native double-click behaviour applies

                ed.SetImpliedSelection(new ObjectId[0]);   // drop the grips; the session takes over
                Begin(abs, e.Location);
            }
            catch { /* never throw out of an event handler */ }
        }

        /// <summary>ESC pressed while a reference edit session is open (started by us OR any other
        /// way), with no command running and nothing selected (so it isn't cancelling anything) →
        /// save the session back. The message is not swallowed — ESC still does its native nothing.</summary>
        private static void OnPreTranslateMessage(object sender, PreTranslateMessageEventArgs e)
        {
            try
            {
                if (e.Message.message != 0x0100 /* WM_KEYDOWN */ || e.Message.wParam.ToInt64() != 0x1B /* VK_ESCAPE */)
                    return;
                if (!ProjectEdit.InRefEdit()) { sessionOurs = false; return; }
                Document doc = Application.DocumentManager.MdiActiveDocument;
                if (doc == null || !string.IsNullOrEmpty(doc.CommandInProgress))
                    return;   // ESC is cancelling a command — let it
                PromptSelectionResult sel = doc.Editor.SelectImplied();
                if (sel.Status == PromptStatus.OK && sel.Value != null && sel.Value.Count > 0)
                    return;   // ESC is clearing a selection — let it
                pendingClose = true;
            }
            catch { }
        }

        private static void OnIdle(object sender, EventArgs e)
        {
            try
            {
                AutoDismiss.Sweep();
                if (xdcRetries > 0)
                {
                    try
                    {
                        if (Convert.ToInt32(Application.GetSystemVariable("XDBLCLKEDIT")) != 0)
                            ForceXdblclkeditOff();
                        else
                            xdcRetries = 0;   // stuck at 0 — stop checking
                    }
                    catch { }
                    if (xdcRetries > 0) xdcRetries--;
                }
                Document doc = Application.DocumentManager.MdiActiveDocument;
                if (doc == null)
                    return;

                if (sessionOurs && !ProjectEdit.InRefEdit())
                {
                    sessionOurs = false;   // closed via menu/REFCLOSE — the watcher takes it from here
                    sessionFile = "";
                }

                if (pendingClose)
                {
                    pendingClose = false;
                    if (ProjectEdit.InRefEdit() && string.IsNullOrEmpty(doc.CommandInProgress))
                        CloseNow(doc);
                    return;
                }

                if (pendingPath != null && !ProjectEdit.InRefEdit()
                    && string.IsNullOrEmpty(doc.CommandInProgress))
                {
                    string path = pendingPath;
                    pendingPath = null;
                    EnterNow(doc, path, pendingPick);
                }
            }
            catch { /* idle must never throw */ }
        }

        // ---- the actual enter/exit (idle = application context) ----

        private static void EnterNow(Document host, string path, Point3d pick)
        {
            try
            {
                // REFEDIT cannot check out a reference whose source DWG is open in a tab — that tab
                // holds the file lock. Save+close it; the in-place session replaces it.
                foreach (Document d in Application.DocumentManager.Cast<Document>().ToList())
                {
                    if (d == host) continue;
                    string dPath = null;
                    try { dPath = Path.GetFullPath(d.Database.Filename); } catch { }
                    if (!string.Equals(dPath, path, StringComparison.OrdinalIgnoreCase)) continue;
                    d.CloseAndSave(dPath);
                }

                string pt = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                          "{0:0.####},{1:0.####}", pick.X, pick.Y);
                // -REFEDIT (command line — no dialog): pick the reference at the double-clicked
                // point, top nesting level (Ok), All objects into the working set, no attdefs.
                host.SendStringToExecute("_.-REFEDIT " + pt + "\n_O _A _N ", true, false, false);
                sessionOurs = true;
                sessionFile = Path.GetFileName(path);
                host.Editor.WriteMessage($"\n[project] editing {sessionFile} in place — normal tools and UNDO " +
                                         "work; ESC or double-click on empty space saves it back into the file.");
            }
            catch (System.Exception ex)
            {
                try { host.Editor.WriteMessage($"\n[project] in-place edit failed: {ex.Message}"); } catch { }
            }
        }

        private static void CloseNow(Document host)
        {
            try
            {
                AutoDismiss.Arm();   // auto-OK the "All reference edits will be saved" alert
                host.SendStringToExecute("_.REFCLOSE _S ", true, false, false);
                if (!string.IsNullOrEmpty(sessionFile))
                    host.Editor.WriteMessage($"\n[project] saving edits back into {sessionFile}…");
            }
            catch (System.Exception ex)
            {
                try { host.Editor.WriteMessage($"\n[project] save-back failed: {ex.Message}"); } catch { }
            }
        }

        /// <summary>One-shot CBT hook that clicks OK on the AutoCAD alert REFCLOSE raises, so the
        /// save-back needs no user input. Armed for a few seconds around the REFCLOSE only; a plain
        /// message box gets WM_COMMAND(IDOK), a task dialog gets TDM_CLICK_BUTTON(IDOK).</summary>
        private static class AutoDismiss
        {
            private const int WH_CBT = 5, HCBT_ACTIVATE = 5;
            private const uint WM_COMMAND = 0x0111, TDM_CLICK_BUTTON = 0x0400 + 102;
            private const int TimeoutMs = 8000;

            private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
            [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
            [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
            [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
            [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int n);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int n);
            [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

            private static IntPtr hook = IntPtr.Zero;
            private static HookProc keepAlive;   // pinned so the GC can't collect the delegate
            private static int armedAt;
            private static bool fired;

            public static void Arm()
            {
                if (hook != IntPtr.Zero) { armedAt = Environment.TickCount; fired = false; return; }
                keepAlive = Proc;
                hook = SetWindowsHookEx(WH_CBT, keepAlive, IntPtr.Zero, GetCurrentThreadId());
                armedAt = Environment.TickCount;
                fired = false;
            }

            public static void Disarm()
            {
                if (hook == IntPtr.Zero) return;
                try { UnhookWindowsHookEx(hook); } catch { }
                hook = IntPtr.Zero;
                keepAlive = null;
            }

            /// <summary>Called from idle: drop the hook once it fired or timed out.</summary>
            public static void Sweep()
            {
                if (hook != IntPtr.Zero && (fired || Environment.TickCount - armedAt > TimeoutMs))
                    Disarm();
            }

            private static IntPtr Proc(int nCode, IntPtr wParam, IntPtr lParam)
            {
                if (nCode == HCBT_ACTIVATE && !fired)
                {
                    try
                    {
                        var cls = new StringBuilder(64);
                        GetClassName(wParam, cls, 64);
                        if (cls.ToString() == "#32770")   // dialog box class (alerts + task dialogs)
                        {
                            var cap = new StringBuilder(128);
                            GetWindowText(wParam, cap, 128);
                            if (cap.ToString().StartsWith("AutoCAD", StringComparison.OrdinalIgnoreCase))
                            {
                                fired = true;
                                PostMessage(wParam, WM_COMMAND, (IntPtr)1 /*IDOK*/, IntPtr.Zero);
                                PostMessage(wParam, TDM_CLICK_BUTTON, (IntPtr)1, IntPtr.Zero);
                            }
                        }
                    }
                    catch { }
                }
                return CallNextHookEx(hook, nCode, wParam, lParam);
            }
        }
    }
}
