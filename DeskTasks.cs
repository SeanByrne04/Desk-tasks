// DeskTasks v2 - a transparent task list that sits on the desktop and syncs through Google Tasks
// (via the DeskTasks Apps Script web app, which only touches one dedicated list).
//
// Only the text is drawn (soft shadow for readability). Click a task to tick/untick it,
// hover and click x to delete, click "+ Add task" to type a new one (Enter = save, Esc = close).
// Double-click a task to edit its text (Enter = save, Esc = cancel).
// Ticked tasks fade out after a few seconds (right-click > Show completed tasks to keep them).
// Right-click any line for options. Position, colour, size etc. are in DeskTasks.ini.
//
// Written in C# 5 so it compiles with the csc.exe that ships with Windows (see build.bat).

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using WinTimer = System.Windows.Forms.Timer;

namespace DeskTasks
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool first;
            using (var mutex = new Mutex(true, "DeskTasks_SingleInstance", out first))
            {
                if (!first) return;
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2 for Google
                try { Native.SetProcessDPIAware(); } catch { }                     // crisp text on scaled displays
                Application.EnableVisualStyles();
                Application.Run(new TaskWidget());
            }
        }
    }

    class TaskItem
    {
        public string Id;
        public string Title;
        public bool Done;
        public bool Pending;   // changed here, not confirmed by Google yet
    }

    class Request
    {
        public int Seq;
        public string Action;
        public string Extra;
    }

    enum RowKind { Task, Add, Status }

    class Row
    {
        public RowKind Kind;
        public int TaskIndex;
        public Rectangle Rect;   // in content coordinates (before scrolling)
    }

    class TaskWidget : Form
    {
        // ---------- settings (DeskTasks.ini) ----------
        readonly string iniPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DeskTasks.ini");
        string apiUrl = "", apiKey = "";
        int pollSeconds = 45;
        string colorSetting = "accent";
        float fontSize = 11f;
        string corner = "topright";
        int marginX = 24, marginY = 24, widgetWidth = 340, maxHeight = 700, monitor = 0;
        bool shadow = true;
        bool showCompleted = false;  // completed tasks are hidden unless this is on
        const int DoneGraceSeconds = 4;  // a just-ticked task stays visible this long so a misclick can be undone
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string AppName = "DeskTasks";

        // ---------- look ----------
        Color textColor;
        Font fontMain, fontDone, fontSmall, fontBox;
        int lineH;
        float dpiScale = 1f;
        int TextX = 30;              // where task text starts (after the tick circle)
        int DeleteW = 26;            // width of the x zone on the right

        // ---------- state ----------
        List<TaskItem> tasks = new List<TaskItem>();
        readonly List<Row> rows = new List<Row>();
        int contentHeight, viewHeight, scroll;
        int hoverRow = -1;
        bool hoverDelete;
        string status;               // only shown when something needs attention
        readonly ToolTip tip = new ToolTip();
        readonly ToolStripMenuItem startupItem;
        readonly ToolStripMenuItem showDoneItem;
        readonly WinTimer pollTimer;
        readonly WinTimer graceTimer;
        readonly Dictionary<string, DateTime> justDone = new Dictionary<string, DateTime>();
        AddBox addBox;
        AddBox editBox;
        string editingId;            // task being renamed in the edit box
        string pendingToggleId;      // single click waiting to find out if it's a double-click
        readonly WinTimer clickTimer;

        // ---------- sync ----------
        readonly BlockingCollection<Request> queue = new BlockingCollection<Request>();
        int lastQueuedSeq;

        public TaskWidget()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "DeskTasks";

            LoadSettings();

            var menu = new ContextMenuStrip();
            menu.Items.Add(new ToolStripMenuItem("Add task", null, delegate { ShowAddBox(); }));
            menu.Items.Add(new ToolStripMenuItem("Refresh now", null, delegate { Enqueue("list", ""); }));
            showDoneItem = new ToolStripMenuItem("Show completed tasks", null, delegate { ToggleShowCompleted(); });
            menu.Items.Add(showDoneItem);
            menu.Items.Add(new ToolStripMenuItem("Clear completed tasks", null, delegate { ClearCompleted(); }));
            menu.Items.Add(new ToolStripMenuItem("Open Google Tasks", null, delegate { OpenUrl("https://tasks.google.com"); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Edit settings...", null, delegate { OpenSettings(); }));
            menu.Items.Add(new ToolStripMenuItem("Reload settings", null, delegate { LoadSettings(); Render(); Enqueue("list", ""); }));
            startupItem = new ToolStripMenuItem("Run at startup", null, delegate { ToggleStartup(); });
            menu.Items.Add(startupItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Exit", null, delegate { Close(); }));
            menu.Opening += delegate { startupItem.Checked = StartupEnabled(); showDoneItem.Checked = showCompleted; };
            ContextMenuStrip = menu;

            pollTimer = new WinTimer { Interval = pollSeconds * 1000 };
            pollTimer.Tick += delegate { if (queue.Count == 0) Enqueue("list", ""); };

            // hides just-completed tasks once their grace period is over
            graceTimer = new WinTimer { Interval = 500 };
            graceTimer.Tick += delegate { if (PruneJustDone()) Render(); };

            clickTimer = new WinTimer { Interval = SystemInformation.DoubleClickTime };
            clickTimer.Tick += delegate { ClickTimerTick(); };

            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
            SystemEvents.UserPreferenceChanged += OnPrefChanged;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80000; // WS_EX_LAYERED - per-pixel transparency
                cp.ExStyle |= 0x80;    // WS_EX_TOOLWINDOW - hide from Alt+Tab
                return cp;
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            var worker = new Thread(WorkerLoop) { IsBackground = true };
            worker.Start();
            pollTimer.Start();

            if (!HasConfig()) status = "not set up - right-click > Edit settings";
            Render();
            if (HasConfig()) Enqueue("list", "");
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_WINDOWPOSCHANGING = 0x0046;
            const int WM_SETTINGCHANGE = 0x001A;
            const int WM_DWMCOLORIZATIONCOLORCHANGED = 0x0320;

            if (m.Msg == WM_WINDOWPOSCHANGING)
            {
                // keep the widget at the very bottom of the window stack, i.e. "on the desktop"
                var wp = (Native.WINDOWPOS)Marshal.PtrToStructure(m.LParam, typeof(Native.WINDOWPOS));
                wp.hwndInsertAfter = Native.HWND_BOTTOM;
                wp.flags &= ~Native.SWP_NOZORDER;
                Marshal.StructureToPtr(wp, m.LParam, false);
            }
            else if ((m.Msg == WM_SETTINGCHANGE || m.Msg == WM_DWMCOLORIZATIONCOLORCHANGED) && IsHandleCreated)
            {
                // follow the Windows accent colour live
                BeginInvoke((Action)delegate { ResolveColor(); Render(); });
            }
            base.WndProc(ref m);
        }

        void OnDisplayChanged(object sender, EventArgs e)
        {
            if (IsHandleCreated) BeginInvoke((Action)Render);
        }

        void OnPrefChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            // taskbar moved/resized changes the working area
            if (IsHandleCreated && (e.Category == UserPreferenceCategory.Desktop || e.Category == UserPreferenceCategory.General))
                BeginInvoke((Action)Render);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            SystemEvents.UserPreferenceChanged -= OnPrefChanged;
            if (addBox != null) addBox.Close();
            if (editBox != null) editBox.Close();
            base.OnFormClosing(e);
        }

        // ================= layout + drawing =================

        void BuildRows()
        {
            rows.Clear();
            int y = 2;
            for (int i = 0; i < tasks.Count; i++)
            {
                if (tasks[i].Done) continue;
                rows.Add(new Row { Kind = RowKind.Task, TaskIndex = i, Rect = new Rectangle(0, y, widgetWidth, lineH) });
                y += lineH;
            }
            rows.Add(new Row { Kind = RowKind.Add, TaskIndex = -1, Rect = new Rectangle(0, y, widgetWidth, lineH) });
            y += lineH;
            for (int i = 0; i < tasks.Count; i++)
            {
                if (!tasks[i].Done || !CompletedVisible(tasks[i])) continue;
                rows.Add(new Row { Kind = RowKind.Task, TaskIndex = i, Rect = new Rectangle(0, y, widgetWidth, lineH) });
                y += lineH;
            }
            if (status != null)
            {
                int h = (int)(lineH * 0.8);
                rows.Add(new Row { Kind = RowKind.Status, TaskIndex = -1, Rect = new Rectangle(0, y, widgetWidth, h) });
                y += h;
            }
            contentHeight = y + 4;
            viewHeight = Math.Min(contentHeight, maxHeight);
            scroll = Math.Max(0, Math.Min(scroll, contentHeight - viewHeight));
        }

        Rectangle WorkArea()
        {
            var screens = Screen.AllScreens;
            if (monitor >= 1 && monitor <= screens.Length) return screens[monitor - 1].WorkingArea;
            return Screen.PrimaryScreen.WorkingArea;
        }

        Point TargetLocation()
        {
            var wa = WorkArea();
            bool right = corner.EndsWith("right");
            bool bottom = corner.StartsWith("bottom");
            int x = right ? wa.Right - widgetWidth - marginX : wa.Left + marginX;
            int y = bottom ? wa.Bottom - viewHeight - marginY : wa.Top + marginY;
            return new Point(x, y);
        }

        void Render()
        {
            if (!IsHandleCreated) return;
            BuildRows();
            var loc = TargetLocation();

            using (var bmp = new Bitmap(widgetWidth, Math.Max(1, viewHeight), PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                    for (int i = 0; i < rows.Count; i++)
                    {
                        var r = rows[i];
                        var rect = new Rectangle(r.Rect.X, r.Rect.Y - scroll, r.Rect.Width, r.Rect.Height);
                        if (rect.Bottom < 0 || rect.Top > viewHeight) continue;

                        // almost-invisible fill so the whole line catches the mouse (fully clear pixels click through)
                        using (var hit = new SolidBrush(Color.FromArgb(1, 0, 0, 0))) g.FillRectangle(hit, rect);

                        bool hover = i == hoverRow;
                        if (r.Kind == RowKind.Task) DrawTaskRow(g, tasks[r.TaskIndex], rect, hover);
                        else if (r.Kind == RowKind.Add) DrawAddRow(g, rect, hover);
                        else DrawStatusRow(g, rect);
                    }
                }
                var bounds = new Rectangle(loc, new Size(widgetWidth, Math.Max(1, viewHeight)));
                if (Bounds != bounds) Bounds = bounds;
                Native.SetLayeredBitmap(this, bmp, loc);
            }
        }

        void DrawTaskRow(Graphics g, TaskItem t, Rectangle rect, bool hover)
        {
            int alpha = t.Done ? 110 : (t.Pending ? 190 : 255);
            if (hover && !t.Done) alpha = 255;
            Color c = Color.FromArgb(alpha, textColor);

            // tick circle
            int d = Math.Max(12, (int)(fontSize * 1.25f * dpiScale));
            var circle = new Rectangle(rect.X + (int)(6 * dpiScale), rect.Y + (rect.Height - d) / 2, d, d);
            if (shadow)
                using (var sp = new Pen(Color.FromArgb(70, 0, 0, 0), 3f)) g.DrawEllipse(sp, circle);
            if (t.Done)
            {
                using (var b = new SolidBrush(c)) g.FillEllipse(b, circle);
                using (var p = new Pen(Color.FromArgb(alpha, ContrastOn(textColor)), 1.6f))
                    g.DrawLines(p, new[] {
                        new PointF(circle.X + d * 0.25f, circle.Y + d * 0.52f),
                        new PointF(circle.X + d * 0.43f, circle.Y + d * 0.70f),
                        new PointF(circle.X + d * 0.76f, circle.Y + d * 0.32f) });
            }
            else
            {
                using (var p = new Pen(c, hover ? 2f : 1.5f)) g.DrawEllipse(p, circle);
            }

            // title
            var textRect = new RectangleF(rect.X + TextX, rect.Y, rect.Width - TextX - DeleteW, rect.Height);
            DrawText(g, t.Title, t.Done ? fontDone : fontMain, textRect, c, StringAlignment.Near);

            // delete x on hover
            if (hover)
            {
                var xRect = new RectangleF(rect.Right - DeleteW, rect.Y, DeleteW, rect.Height);
                DrawText(g, "×", fontMain, xRect, Color.FromArgb(hoverDelete ? 255 : 150, textColor), StringAlignment.Center);
            }
        }

        void DrawAddRow(Graphics g, Rectangle rect, bool hover)
        {
            if (addBox != null && addBox.Visible) return;   // the input box is sitting on this line
            Color c = Color.FromArgb(hover ? 230 : 120, textColor);
            var plusRect = new RectangleF(rect.X + 4, rect.Y, TextX - 4, rect.Height);
            DrawText(g, "+", fontMain, plusRect, c, StringAlignment.Center);
            var textRect = new RectangleF(rect.X + TextX, rect.Y, rect.Width - TextX, rect.Height);
            DrawText(g, "Add task", fontMain, textRect, c, StringAlignment.Near);
        }

        void DrawStatusRow(Graphics g, Rectangle rect)
        {
            var textRect = new RectangleF(rect.X + TextX, rect.Y, rect.Width - TextX, rect.Height);
            DrawText(g, status, fontSmall, textRect, Color.FromArgb(170, textColor), StringAlignment.Near);
        }

        void DrawText(Graphics g, string text, Font font, RectangleF rect, Color color, StringAlignment align)
        {
            using (var sf = new StringFormat(StringFormatFlags.NoWrap))
            {
                sf.Alignment = align;
                sf.LineAlignment = StringAlignment.Center;
                sf.Trimming = StringTrimming.EllipsisCharacter;
                if (shadow)
                {
                    int a = (int)(color.A * 0.30);
                    using (var sb = new SolidBrush(Color.FromArgb(a, 0, 0, 0)))
                    {
                        for (int dx = -1; dx <= 1; dx++)
                            for (int dy = -1; dy <= 1; dy++)
                                if (dx != 0 || dy != 0)
                                    g.DrawString(text, font, sb, new RectangleF(rect.X + dx, rect.Y + dy, rect.Width, rect.Height), sf);
                        g.DrawString(text, font, sb, new RectangleF(rect.X + 1, rect.Y + 2, rect.Width, rect.Height), sf);
                    }
                }
                using (var b = new SolidBrush(color)) g.DrawString(text, font, b, rect, sf);
            }
        }

        // ================= mouse =================

        int RowAt(Point p)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i].Rect;
                if (p.Y >= r.Top - scroll && p.Y < r.Bottom - scroll && p.X >= 0 && p.X < widgetWidth) return i;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = RowAt(e.Location);
            bool del = idx >= 0 && rows[idx].Kind == RowKind.Task && e.X >= widgetWidth - DeleteW;
            if (idx == hoverRow && del == hoverDelete) return;
            bool rowChanged = idx != hoverRow;
            hoverRow = idx;
            hoverDelete = del;
            Cursor = idx >= 0 && rows[idx].Kind != RowKind.Status ? Cursors.Hand : Cursors.Default;
            if (rowChanged)
            {
                string t = idx >= 0 && rows[idx].Kind == RowKind.Task ? tasks[rows[idx].TaskIndex].Title : null;
                tip.SetToolTip(this, t);
            }
            Render();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverRow == -1) return;
            hoverRow = -1;
            hoverDelete = false;
            Render();
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            int idx = RowAt(e.Location);
            if (idx < 0) return;
            var r = rows[idx];
            if (r.Kind == RowKind.Add) ShowAddBox();
            else if (r.Kind == RowKind.Task)
            {
                if (e.X >= widgetWidth - DeleteW) DeleteTask(r.TaskIndex);
                else
                {
                    // wait to see if this is a double-click (edit) before ticking
                    var t = tasks[r.TaskIndex];
                    if (t.Id == null) return;
                    pendingToggleId = t.Id;
                    clickTimer.Stop();
                    clickTimer.Start();
                }
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            clickTimer.Stop();
            pendingToggleId = null;
            if (e.Button != MouseButtons.Left) return;
            int idx = RowAt(e.Location);
            if (idx < 0 || rows[idx].Kind != RowKind.Task || e.X >= widgetWidth - DeleteW) return;
            StartEdit(rows[idx].TaskIndex);
        }

        void ClickTimerTick()
        {
            clickTimer.Stop();
            string id = pendingToggleId;
            pendingToggleId = null;
            int idx = IndexOfId(id);
            if (idx >= 0) ToggleTask(idx);
        }

        int IndexOfId(string id)
        {
            if (id == null) return -1;
            for (int i = 0; i < tasks.Count; i++) if (tasks[i].Id == id) return i;
            return -1;
        }

        // ================= edit box (double-click a task) =================

        void StartEdit(int idx)
        {
            var t = tasks[idx];
            if (t.Id == null || !RequireConfig()) return;
            if (addBox != null && addBox.Visible) addBox.Hide();
            if (editBox == null || editBox.IsDisposed)
            {
                editBox = new AddBox(fontBox, textColor, false, "Edit task - Enter to save, Esc to cancel");
                editBox.Submitted += delegate (string text) { if (editingId != null) RenameTask(editingId, text); };
                editBox.Closed += delegate { editingId = null; Render(); };
            }
            editingId = t.Id;
            editBox.UpdateLook(fontBox, textColor);
            if (!PositionEditBox()) { editingId = null; return; }
            if (!editBox.Visible) editBox.Show();
            editBox.SetText(t.Title);
            editBox.Activate();
            editBox.FocusBox();
            Render();
        }

        // puts the edit box over the task being edited; returns false if that task isn't on screen any more
        bool PositionEditBox()
        {
            if (editBox == null || editBox.IsDisposed || editingId == null) return false;
            BuildRows();
            Row target = null;
            foreach (var r in rows) if (r.Kind == RowKind.Task && tasks[r.TaskIndex].Id == editingId) target = r;
            if (target == null) return false;
            if (target.Rect.Bottom - scroll > viewHeight) scroll = target.Rect.Bottom - viewHeight;
            if (target.Rect.Top - scroll < 0) scroll = target.Rect.Top;
            var loc = TargetLocation();
            editBox.Bounds = new Rectangle(loc.X + TextX - 4, loc.Y + target.Rect.Top - scroll + 2,
                                           widgetWidth - TextX - DeleteW, target.Rect.Height - 4);
            return true;
        }

        void RenameTask(string id, string text)
        {
            text = (text ?? "").Trim();
            int idx = IndexOfId(id);
            if (idx < 0 || text.Length == 0 || text == tasks[idx].Title) return;
            tasks[idx].Title = text;
            tasks[idx].Pending = true;
            Render();
            Enqueue("rename", "&id=" + Uri.EscapeDataString(id) + "&title=" + Uri.EscapeDataString(text));
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (contentHeight <= viewHeight) return;
            scroll = Math.Max(0, Math.Min(contentHeight - viewHeight, scroll - Math.Sign(e.Delta) * lineH));
            Render();
        }

        // ================= add box (appears on the "+ Add task" line) =================

        void ShowAddBox()
        {
            if (!RequireConfig()) return;
            if (editBox != null && editBox.Visible) editBox.Hide();
            if (addBox == null || addBox.IsDisposed)
            {
                addBox = new AddBox(fontBox, textColor);
                addBox.Submitted += delegate (string text) { AddTask(text); PositionAddBox(); };
                addBox.Closed += delegate { Render(); };
            }
            addBox.UpdateLook(fontBox, textColor);
            PositionAddBox();
            if (!addBox.Visible) addBox.Show();
            addBox.Activate();
            addBox.FocusBox();
            Render();
        }

        void PositionAddBox()
        {
            if (addBox == null || addBox.IsDisposed) return;
            BuildRows();
            Row add = null;
            foreach (var r in rows) if (r.Kind == RowKind.Add) add = r;
            if (add == null) return;
            // keep the add line in view
            if (add.Rect.Bottom - scroll > viewHeight) { scroll = add.Rect.Bottom - viewHeight; }
            if (add.Rect.Top - scroll < 0) { scroll = add.Rect.Top; }
            Render();
            var loc = TargetLocation();
            addBox.Bounds = new Rectangle(loc.X + TextX - 4, loc.Y + add.Rect.Top - scroll + 2,
                                          widgetWidth - TextX - 4, add.Rect.Height - 4);
        }

        // ================= actions (update the screen first, then tell Google) =================

        void AddTask(string text)
        {
            text = text.Trim();
            if (text.Length == 0) return;
            int insertAt = 0;
            string previous = null;
            for (int i = 0; i < tasks.Count; i++)
            {
                if (tasks[i].Done) continue;
                insertAt = i + 1;
                if (tasks[i].Id != null) previous = tasks[i].Id;
            }
            tasks.Insert(insertAt, new TaskItem { Title = text, Pending = true });
            Render();
            Enqueue("add", "&title=" + Uri.EscapeDataString(text) + (previous != null ? "&previous=" + Uri.EscapeDataString(previous) : ""));
        }

        void ToggleTask(int idx)
        {
            var t = tasks[idx];
            if (t.Id == null || !RequireConfig()) return;   // still being created
            t.Done = !t.Done;
            t.Pending = true;
            // move it to the right section straight away
            tasks.RemoveAt(idx);
            if (t.Done) tasks.Add(t);
            else
            {
                int firstDone = tasks.FindIndex(delegate (TaskItem x) { return x.Done; });
                tasks.Insert(firstDone < 0 ? tasks.Count : firstDone, t);
            }
            if (t.Done) { justDone[t.Id] = DateTime.UtcNow; graceTimer.Start(); }
            else justDone.Remove(t.Id);
            hoverRow = -1;
            Render();
            Enqueue(t.Done ? "complete" : "uncomplete", "&id=" + Uri.EscapeDataString(t.Id));
        }

        // completed tasks only show when "Show completed tasks" is on, or for a few seconds after ticking one
        bool CompletedVisible(TaskItem t)
        {
            return showCompleted || (t.Id != null && justDone.ContainsKey(t.Id));
        }

        // drops expired grace entries; returns true if anything changed
        bool PruneJustDone()
        {
            var expired = new List<string>();
            foreach (var kv in justDone)
                if ((DateTime.UtcNow - kv.Value).TotalSeconds >= DoneGraceSeconds) expired.Add(kv.Key);
            foreach (string id in expired) justDone.Remove(id);
            if (justDone.Count == 0) graceTimer.Stop();
            if (expired.Count > 0) hoverRow = -1;
            return expired.Count > 0;
        }

        void ToggleShowCompleted()
        {
            showCompleted = !showCompleted;
            SetIniValue("show_completed", showCompleted ? "on" : "off");
            hoverRow = -1;
            Render();
        }

        void DeleteTask(int idx)
        {
            var t = tasks[idx];
            if (t.Id == null || !RequireConfig()) return;
            tasks.RemoveAt(idx);
            hoverRow = -1;
            Render();
            Enqueue("delete", "&id=" + Uri.EscapeDataString(t.Id));
        }

        void ClearCompleted()
        {
            if (!RequireConfig()) return;
            tasks.RemoveAll(delegate (TaskItem t) { return t.Done; });
            Render();
            Enqueue("clear", "");
        }

        bool HasConfig()
        {
            return !string.IsNullOrEmpty(apiUrl) && !string.IsNullOrEmpty(apiKey);
        }

        bool RequireConfig()
        {
            if (HasConfig()) return true;
            status = "not set up - right-click > Edit settings";
            Render();
            return false;
        }

        // ================= sync with Google (via the Apps Script web app) =================

        void Enqueue(string action, string extra)
        {
            if (!HasConfig()) return;
            lastQueuedSeq++;
            queue.Add(new Request { Seq = lastQueuedSeq, Action = action, Extra = extra });
        }

        void WorkerLoop()
        {
            foreach (var req in queue.GetConsumingEnumerable())
            {
                string url = apiUrl, key = apiKey;
                string body = null, error = null;
                try
                {
                    string full = url + (url.Contains("?") ? "&" : "?") + "key=" + Uri.EscapeDataString(key)
                                + "&action=" + req.Action + req.Extra;
                    using (var wc = new WebClient())
                    {
                        wc.Encoding = Encoding.UTF8;
                        body = wc.DownloadString(full);
                    }
                }
                catch (Exception ex) { error = ex.Message; }

                var r = req;
                try { BeginInvoke((Action)delegate { OnResponse(r, body, error); }); } catch { }
            }
        }

        void OnResponse(Request req, string body, string error)
        {
            string newStatus = null;
            List<TaskItem> fresh = null;

            if (error != null) newStatus = "offline - will retry";
            else
            {
                Dictionary<string, object> json = null;
                try { json = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(body); }
                catch { newStatus = "unexpected reply - check url in settings"; }

                if (json != null)
                {
                    object okObj;
                    if (!json.TryGetValue("ok", out okObj) || !(okObj is bool) || !(bool)okObj)
                    {
                        object err;
                        json.TryGetValue("error", out err);
                        newStatus = err != null && err.ToString() == "bad key" ? "wrong key - check settings" : "Google error - will retry";
                    }
                    else
                    {
                        fresh = ParseTasks(json);
                    }
                }
            }

            // only redraw tasks from the newest answer, so quick clicks don't flicker back
            if (fresh != null && req.Seq == lastQueuedSeq)
            {
                tasks = fresh;
            }
            if (fresh != null || newStatus != null) status = newStatus;
            hoverRow = -1;
            Render();
            if (addBox != null && addBox.Visible) PositionAddBox();
            if (editBox != null && editBox.Visible && !PositionEditBox()) editBox.Hide();   // task gone (deleted elsewhere)
        }

        static List<TaskItem> ParseTasks(Dictionary<string, object> json)
        {
            var list = new List<TaskItem>();
            object raw;
            var arr = json.TryGetValue("tasks", out raw) ? raw as ArrayList : null;
            if (arr == null) return list;
            foreach (object o in arr)
            {
                var d = o as Dictionary<string, object>;
                if (d == null) continue;
                list.Add(new TaskItem
                {
                    Id = d.ContainsKey("id") ? Convert.ToString(d["id"]) : null,
                    Title = d.ContainsKey("title") ? Convert.ToString(d["title"]) : "",
                    Done = d.ContainsKey("done") && d["done"] is bool && (bool)d["done"]
                });
            }
            return list;
        }

        // ================= colours =================

        void ResolveColor()
        {
            Color c = Color.Empty;
            if (!colorSetting.Equals("accent", StringComparison.OrdinalIgnoreCase))
            {
                try { c = ColorTranslator.FromHtml(colorSetting); } catch { c = Color.Empty; }
            }
            textColor = c.IsEmpty ? ReadAccent() : Color.FromArgb(255, c);
            if (addBox != null && !addBox.IsDisposed) addBox.UpdateLook(fontBox, textColor);
        }

        static Color ReadAccent()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM"))
                {
                    object v = k == null ? null : k.GetValue("AccentColor");   // 0xAABBGGRR
                    if (v is int)
                    {
                        uint c = unchecked((uint)(int)v);
                        return Color.FromArgb((int)(c & 0xFF), (int)((c >> 8) & 0xFF), (int)((c >> 16) & 0xFF));
                    }
                }
            }
            catch { }
            return Color.FromArgb(0, 120, 215);
        }

        static Color ContrastOn(Color c)
        {
            return (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) > 150 ? Color.Black : Color.White;
        }

        // ================= settings =================

        static readonly string[][] Defaults =
        {
            new[] { "url", "", "Apps Script web app URL (ends in /exec)" },
            new[] { "key", "", "key printed by setup() in the Apps Script log" },
            new[] { "poll", "45", "seconds between checks for changes made on the other PC (min 15)" },
            new[] { "color", "accent", "text colour: accent (Windows accent colour) or a hex colour like #FFFFFF" },
            new[] { "font_size", "11", "text size in points" },
            new[] { "shadow", "on", "soft shadow behind the text: on / off" },
            new[] { "show_completed", "off", "keep completed tasks on screen (dimmed, under Add task): on / off" },
            new[] { "corner", "topright", "screen corner: topright, topleft, bottomright, bottomleft" },
            new[] { "margin_x", "24", "distance from the left/right screen edge (pixels)" },
            new[] { "margin_y", "24", "distance from the top/bottom screen edge (pixels)" },
            new[] { "width", "340", "widget width (pixels)" },
            new[] { "max_height", "700", "max height before it scrolls (mouse wheel)" },
            new[] { "monitor", "0", "0 = main screen, 1/2/... = a specific screen" },
        };

        void LoadSettings()
        {
            EnsureIni();
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in File.ReadAllLines(iniPath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(";")) continue;
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }

            apiUrl = Get(values, "url", "");
            apiKey = Get(values, "key", "");
            pollSeconds = Math.Max(15, GetInt(values, "poll", 45));
            colorSetting = Get(values, "color", "accent");
            float fs;
            fontSize = float.TryParse(Get(values, "font_size", "11"), System.Globalization.NumberStyles.Float,
                                      System.Globalization.CultureInfo.InvariantCulture, out fs) ? Math.Max(7f, Math.Min(30f, fs)) : 11f;
            shadow = !Get(values, "shadow", "on").Equals("off", StringComparison.OrdinalIgnoreCase);
            showCompleted = Get(values, "show_completed", "off").Equals("on", StringComparison.OrdinalIgnoreCase);
            corner = Get(values, "corner", "topright").ToLowerInvariant();
            if (corner != "topright" && corner != "topleft" && corner != "bottomright" && corner != "bottomleft") corner = "topright";
            marginX = GetInt(values, "margin_x", 24);
            marginY = GetInt(values, "margin_y", 24);
            widgetWidth = Math.Max(150, GetInt(values, "width", 340));
            maxHeight = Math.Max(100, GetInt(values, "max_height", 700));
            monitor = Math.Max(0, GetInt(values, "monitor", 0));

            try { using (var sg = Graphics.FromHwnd(IntPtr.Zero)) dpiScale = sg.DpiX / 96f; } catch { dpiScale = 1f; }
            if (fontMain != null) { fontMain.Dispose(); fontDone.Dispose(); fontSmall.Dispose(); fontBox.Dispose(); }
            // the widget is drawn into a 96-dpi bitmap, so scale its fonts for the screen; the input box scales itself
            fontMain = new Font("Segoe UI", fontSize * dpiScale);
            fontDone = new Font("Segoe UI", fontSize * dpiScale, FontStyle.Strikeout);
            fontSmall = new Font("Segoe UI", fontSize * dpiScale * 0.8f, FontStyle.Italic);
            fontBox = new Font("Segoe UI", fontSize);
            lineH = (int)Math.Ceiling(fontMain.GetHeight(96f) * 1.6f);
            TextX = (int)(30 * dpiScale);
            DeleteW = (int)(26 * dpiScale);
            ResolveColor();

            if (pollTimer != null) pollTimer.Interval = pollSeconds * 1000;
            if (status != null && status.StartsWith("not set up") && HasConfig()) status = null;
        }

        void EnsureIni()
        {
            var lines = new List<string>(File.Exists(iniPath) ? File.ReadAllLines(iniPath) : new string[0]);
            if (lines.Count == 0) lines.Add("; DeskTasks settings. After editing: right-click the widget > Reload settings");
            bool changed = lines.Count == 1;
            foreach (var d in Defaults)
            {
                bool found = false;
                foreach (string l in lines)
                    if (l.Trim().StartsWith(d[0] + "=", StringComparison.OrdinalIgnoreCase)) { found = true; break; }
                if (found) continue;
                lines.Add("; " + d[2]);
                lines.Add(d[0] + "=" + d[1]);
                changed = true;
            }
            if (changed) { try { File.WriteAllLines(iniPath, lines.ToArray()); } catch { } }
        }

        // rewrites one key=value line in DeskTasks.ini, keeping everything else as it was
        void SetIniValue(string key, string value)
        {
            try
            {
                EnsureIni();
                var lines = new List<string>(File.ReadAllLines(iniPath));
                bool found = false;
                for (int i = 0; i < lines.Count; i++)
                {
                    if (lines[i].Trim().StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
                    {
                        lines[i] = key + "=" + value;
                        found = true;
                        break;
                    }
                }
                if (!found) lines.Add(key + "=" + value);
                File.WriteAllLines(iniPath, lines.ToArray());
            }
            catch { }
        }

        static string Get(Dictionary<string, string> v, string k, string def)
        {
            string s;
            return v.TryGetValue(k, out s) && s.Length > 0 ? s : def;
        }

        static int GetInt(Dictionary<string, string> v, string k, int def)
        {
            int n;
            return int.TryParse(Get(v, k, ""), out n) ? n : def;
        }

        void OpenSettings()
        {
            try { Process.Start("notepad.exe", "\"" + iniPath + "\""); } catch { }
        }

        static void OpenUrl(string url)
        {
            try { Process.Start(url); } catch { }
        }

        bool StartupEnabled()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key != null && key.GetValue(AppName) != null;
        }

        void ToggleStartup()
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (key.GetValue(AppName) != null) key.DeleteValue(AppName, false);
                else key.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
            }
        }
    }

    // Small borderless text box that appears on the "+ Add task" line.
    class AddBox : Form
    {
        public event Action<string> Submitted;
        readonly TextBox box;
        readonly bool stayOpen;   // add box stays open for the next task; edit box closes after saving
        readonly string cue;

        public AddBox(Font font, Color color) : this(font, color, true, "New task - Enter to save, Esc to close") { }

        public AddBox(Font font, Color color, bool stayOpen, string cue)
        {
            this.stayOpen = stayOpen;
            this.cue = cue;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Color.FromArgb(24, 24, 26);
            Opacity = 0.9;
            Padding = new Padding(6, 0, 6, 0);
            box = new TextBox { BorderStyle = BorderStyle.None, BackColor = BackColor, Dock = DockStyle.None };
            Controls.Add(box);
            box.KeyDown += BoxKeyDown;
            UpdateLook(font, color);
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x80; return cp; } // tool window: no Alt+Tab
        }

        public void UpdateLook(Font font, Color color)
        {
            box.Font = font;
            box.ForeColor = color;
            LayoutBox();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutBox();
        }

        void LayoutBox()
        {
            if (box == null) return;
            box.Width = Math.Max(10, ClientSize.Width - 12);
            box.Location = new Point(6, Math.Max(0, (ClientSize.Height - box.Height) / 2));
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.SendMessage(box.Handle, 0x1501 /*EM_SETCUEBANNER*/, (IntPtr)1, cue);
        }

        public void FocusBox()
        {
            box.Focus();
        }

        public void SetText(string text)
        {
            box.Text = text ?? "";
            box.SelectAll();
        }

        void BoxKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                string t = box.Text.Trim();
                box.Clear();
                if (t.Length > 0 && Submitted != null) Submitted(t);   // add box stays open for the next one
                if (!stayOpen) { Hide(); OnClosed(EventArgs.Empty); }
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                box.Clear();
                Hide();
                OnClosed(EventArgs.Empty);
            }
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            // clicking away saves what you typed (like Google Tasks), then hides the box
            string t = box.Text.Trim();
            box.Clear();
            if (t.Length > 0 && Submitted != null) Submitted(t);
            Hide();
            OnClosed(EventArgs.Empty);
        }
    }

    static class Native
    {
        public static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        public const uint SWP_NOZORDER = 0x0004;

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x, y, cx, cy;
            public uint flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int x, y; public POINT(int x, int y) { this.x = x; this.y = y; } }

        [StructLayout(LayoutKind.Sequential)]
        struct SIZE { public int cx, cy; public SIZE(int cx, int cy) { this.cx = cx; this.cy = cy; } }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);
        [DllImport("user32.dll")]
        static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
                                               IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);

        // Draws a 32-bit image (with per-pixel transparency) as the whole window.
        public static void SetLayeredBitmap(Form form, Bitmap bmp, Point location)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
                old = SelectObject(memDc, hBitmap);
                var size = new SIZE(bmp.Width, bmp.Height);
                var src = new POINT(0, 0);
                var dst = new POINT(location.X, location.Y);
                var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                UpdateLayeredWindow(form.Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2 /*ULW_ALPHA*/);
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
                if (hBitmap != IntPtr.Zero) { SelectObject(memDc, old); DeleteObject(hBitmap); }
                DeleteDC(memDc);
            }
        }
    }
}
