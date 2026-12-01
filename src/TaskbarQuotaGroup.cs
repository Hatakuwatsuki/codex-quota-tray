using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace QuotaTrayApp
{
    internal sealed class TaskbarQuotaItem
    {
        internal string Slot, Label, Tooltip;
        internal Icon Icon;
        internal Func<int, Bitmap> Render;
    }

    // The worker never holds the gate while calling UI Automation and never accesses a Form.
    internal sealed class TaskbarSpaceProbe : IDisposable
    {
        private readonly object gate = new object();
        private readonly System.Threading.AutoResetEvent wake = new System.Threading.AutoResetEvent(false);
        private readonly Func<IntPtr, List<Rectangle>> scan;
        private IntPtr requestedHost;
        private Rectangle requestedTarget, requestedBar, requestedNotification;
        private int generation, completedAt;
        private bool hasRequest, pending, running, disposed, valid;
        private List<Rectangle> rectangles;
        internal TaskbarSpaceProbe(Func<IntPtr, List<Rectangle>> scan)
        {
            this.scan = scan;
            var worker = new System.Threading.Thread(Work);
            worker.IsBackground = true; worker.Name = "Quota taskbar space";
            worker.SetApartmentState(System.Threading.ApartmentState.MTA); worker.Start();
        }
        internal bool IsClear(IntPtr host, Rectangle bar, Rectangle notification, Rectangle target, out bool waiting, out int checkedAt)
        {
            lock (gate)
            {
                waiting = true; checkedAt = 0;
                if (disposed) return false;
                if (!hasRequest || host != requestedHost || bar != requestedBar || notification != requestedNotification || target != requestedTarget)
                {
                    hasRequest = true; requestedHost = host; requestedBar = bar; requestedNotification = notification; requestedTarget = target;
                    generation++; valid = false; pending = true; wake.Set();
                }
                uint age = unchecked((uint)(Environment.TickCount - completedAt));
                if ((!valid || age >= 3000) && !pending && !running) { pending = true; wake.Set(); }
                if (!valid || age > 5000 || rectangles == null) return false;
                waiting = false; checkedAt = completedAt;
                foreach (Rectangle box in rectangles) if (box.IntersectsWith(target)) return false;
                return true;
            }
        }
        private void Work()
        {
            while (true)
            {
                wake.WaitOne();
                while (true)
                {
                    IntPtr host; int request;
                    lock (gate)
                    {
                        if (disposed) return;
                        if (!pending) break;
                        pending = false; running = true; host = requestedHost; request = generation;
                    }
                    List<Rectangle> result = null;
                    try { result = scan(host); } catch { }
                    lock (gate)
                    {
                        running = false;
                        if (disposed) return;
                        if (request == generation) { rectangles = result; completedAt = Environment.TickCount; valid = result != null; }
                    }
                }
            }
        }
        public void Dispose() { lock (gate) { disposed = true; pending = false; wake.Set(); } }
    }

    internal sealed class TaskbarQuotaGroup : Form
    {
        private sealed class Entry
        {
            internal string Slot, Label, Tooltip, Fingerprint;
            internal Icon Icon;
            internal Func<int, Bitmap> Render;
        }
        [StructLayout(LayoutKind.Sequential)] private struct POINT { internal int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct SIZE { internal int Width, Height; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct BLENDFUNCTION { internal byte Operation, Flags, Alpha, Format; }
        [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, IntPtr dstPoint, ref SIZE size, IntPtr src, ref POINT srcPoint, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [StructLayout(LayoutKind.Sequential)] private struct RECT { internal int Left, Top, Right, Bottom; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint process);
        [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr h, IntPtr parent);
        [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int index, int value);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr h);
        private const int GWL_STYLE = -16, GWL_EXSTYLE = -20, WS_CHILD = 0x40000000, WS_POPUP = unchecked((int)0x80000000), WS_EX_LAYERED = 0x00080000;
        private readonly List<Entry> entries = new List<Entry>();
        private readonly Action<string> selectAccount, refreshAccount;
        private readonly Action showDetails;
        private readonly ContextMenuStrip menu;
        private readonly ToolTip tip = new ToolTip();
        private readonly ToolTip messageTip = new ToolTip();
        private readonly Timer clickTimer = new Timer();
        private readonly Timer recoveryTimer = new Timer();
        private readonly bool attachEnabled;
        private readonly TaskbarSpaceProbe spaceProbe;
        private IntPtr testHost;
        private Rectangle testBar, testTarget, testNotification;
        private int lastVerifiedAt;
        private float scale = 1;
        private int hover = -1;
        private bool groupHover;
        private string pendingClick;
        private IntPtr host;
        private bool attached;
        private string placementError = "";
        private Rectangle screenBounds;
        private Rectangle hostBounds;
        private bool menuOpen;
        private bool suppressNextLeftUp;
        private bool darkTheme = IsTaskbarDarkMode();
        internal static bool TaskbarThemeIsDark(object value, bool fallback)
        {
            if (value is int && ((int)value == 0 || (int)value == 1)) return (int)value == 0;
            return fallback;
        }
        private static bool IsTaskbarDarkMode()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object value = key == null ? null : key.GetValue("SystemUsesLightTheme");
                    if (value is int && ((int)value == 0 || (int)value == 1)) return TaskbarThemeIsDark(value, false);
                }
            }
            catch { }
            return TrayContext.IsDarkMode();
        }
        private int paintCount;

        internal TaskbarQuotaGroup(Action<string> selectAccount, Action<string> refreshAccount, Action showDetails, ContextMenuStrip menu)
            : this(selectAccount, refreshAccount, showDetails, menu, true) { }
        internal TaskbarQuotaGroup(Action<string> selectAccount, Action<string> refreshAccount, Action showDetails, ContextMenuStrip menu, bool attachEnabled)
            : this(selectAccount, refreshAccount, showDetails, menu, attachEnabled, null) { }
        internal TaskbarQuotaGroup(Action<string> selectAccount, Action<string> refreshAccount, Action showDetails, ContextMenuStrip menu, bool attachEnabled, Func<IntPtr, List<Rectangle>> scan)
        {
            this.selectAccount = selectAccount; this.refreshAccount = refreshAccount; this.showDetails = showDetails; this.menu = menu; this.attachEnabled = attachEnabled;
            spaceProbe = new TaskbarSpaceProbe(scan ?? ScanTaskbar);
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true; SetStyle(ControlStyles.Selectable, false); SetStyle(ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, true); TabStop = false;
            tip.ShowAlways = true; tip.AutoPopDelay = 30000; messageTip.ShowAlways = true;
            tip.OwnerDraw = true; messageTip.OwnerDraw = true;
            tip.Draw += DrawTip; messageTip.Draw += DrawTip;
            clickTimer.Interval = SystemInformation.DoubleClickTime; clickTimer.Tick += ClickTimerTick;
            recoveryTimer.Interval = 250; recoveryTimer.Tick += RecoveryTick;
            if (attachEnabled) recoveryTimer.Start();
            if (menu != null) { menu.Opened += MenuOpened; menu.Closed += MenuClosed; }
        }
        internal static bool NeedsSurfaceRecovery(ref bool wasCovered, bool covered)
        {
            bool recover = wasCovered && !covered;
            wasCovered = covered;
            return recover;
        }
        private bool wasCovered;
        private void RecoveryTick(object sender, EventArgs e)
        {
            if (!attached || !Visible || IsDisposed || menuOpen) return;
            POINT point = new POINT { X = screenBounds.Left + screenBounds.Width / 2, Y = screenBounds.Top + screenBounds.Height / 2 };
            IntPtr above = WindowFromPoint(point);
            if (above == IntPtr.Zero) return;
            uint process;
            GetWindowThreadProcessId(above, out process);
            bool covered = above != Handle && GetAncestor(above, 2) != host && process != (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            if (!NeedsSurfaceRecovery(ref wasCovered, covered)) return;
            // Capture overlays can invalidate the cross-process layered surface
            // while all native visibility checks still succeed. Rebuild only
            // after the covering window leaves, never on every refresh.
            RestoreSurface();
        }
        internal void RestoreSurface()
        {
            IntPtr previousHost = host;
            Rectangle previousBar = hostBounds, previousBounds = screenBounds;
            try
            {
                RECT currentBar, currentTray;
                IntPtr tray = FindWindowEx(previousHost, IntPtr.Zero, "TrayNotifyWnd", null);
                bool sameLayout = previousHost != IntPtr.Zero && IsWindowVisible(previousHost)
                    && GetWindowRect(previousHost, out currentBar) && Rect(currentBar) == previousBar
                    && tray != IntPtr.Zero && GetWindowRect(tray, out currentTray)
                    && previousBar.Contains(previousBounds) && previousBounds.Right <= currentTray.Left;
                HideTip(); messageTip.Hide(this); Hide();
                attached = false; host = IntPtr.Zero;
                RecreateHandle();
                if (sameLayout) ApplyHost(previousHost, previousBar, previousBounds);
                else Attach();
            }
            catch { Detach("无法恢复任务栏显示"); }
            if (!attached)
            {
                Action notify = PresentationFailed;
                if (notify != null) notify();
            }
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams { get { CreateParams p = base.CreateParams; p.ExStyle |= 0x08000080 | WS_EX_LAYERED; return p; } }
        internal bool Attached { get { return attached; } }
        internal bool ManagedVisible { get { return Visible; } }
        internal int PaintCount { get { return paintCount; } }
        internal string PlacementError { get { return placementError; } }
        internal Rectangle GroupScreenBounds { get { return screenBounds; } }
        internal void SetTestScale(float value) { scale = value; UpdateSize(); }
        internal void SetTestHost(IntPtr h, Rectangle bar, Rectangle notification, Rectangle target) { testHost = h; testBar = bar; testNotification = notification; testTarget = target; }
        private int CellWidth { get { return Math.Max(1, (int)Math.Round(24 * scale)); } }
        private int Pad { get { return Math.Max(1, (int)Math.Round(4 * scale)); } }
        private int GroupHeight { get { return Math.Max(1, (int)Math.Round(40 * scale)); } }
        private void UpdateSize()
        {
            Size wanted = new Size(Pad * 2 + CellWidth * entries.Count, GroupHeight);
            if (attached && Size != wanted) Detach("组合区域尺寸正在更新");
            Size = wanted;
        }
        internal Rectangle ItemBounds(int index) { return index < 0 || index >= entries.Count ? Rectangle.Empty : new Rectangle(Pad + index * CellWidth, 0, CellWidth, GroupHeight); }
        internal int HitTest(Point point)
        {
            for (int i = 0; i < entries.Count; i++) if (ItemBounds(i).Contains(point)) return i;
            return -1;
        }
        internal string TooltipForSlot(string slot)
        {
            foreach (Entry e in entries) if (e.Slot == slot) return FullTooltip(e);
            return null;
        }
        private static string FullTooltip(Entry e)
        {
            string label = e.Label ?? "", text = e.Tooltip ?? "";
            if (label.Length == 0 || text.IndexOf(label, StringComparison.Ordinal) >= 0) return text;
            return text.Length == 0 ? label : label + "\n" + text;
        }
        private static string Fingerprint(Icon icon)
        {
            if (icon == null) return "";
            using (Bitmap b = icon.ToBitmap())
            {
                unchecked { uint hash = 2166136261; for (int y = 0; y < b.Height; y++) for (int x = 0; x < b.Width; x++) hash = (hash ^ (uint)b.GetPixel(x, y).ToArgb()) * 16777619; return b.Width + ":" + b.Height + ":" + hash; }
            }
        }
        internal bool SyncItems(IList<TaskbarQuotaItem> items)
        {
            if (items == null || items.Count == 0 || items.Count > 5) { ClearEntries(); Detach("账号数量必须为 1 至 5"); return false; }
            var slots = new HashSet<string>();
            foreach (TaskbarQuotaItem item in items)
                if (item == null || String.IsNullOrEmpty(item.Slot) || !slots.Add(item.Slot)) { ClearEntries(); Detach("账号标识无效"); return false; }
            bool layoutChanged = entries.Count != items.Count;
            bool changed = layoutChanged;
            var next = new List<Entry>();
            try
            {
                for (int i = 0; i < items.Count; i++)
                {
                    TaskbarQuotaItem item = items[i]; string fp = Fingerprint(item.Icon);
                    Entry old = i < entries.Count ? entries[i] : null;
                    if (old != null && old.Slot == item.Slot && old.Label == item.Label && old.Tooltip == item.Tooltip && old.Fingerprint == fp)
                    { old.Render = item.Render; next.Add(old); }
                    else
                    {
                        changed = true;
                        next.Add(new Entry { Slot = item.Slot, Label = item.Label, Tooltip = item.Tooltip, Fingerprint = fp, Render = item.Render, Icon = item.Icon == null ? null : (Icon)item.Icon.Clone() });
                    }
                }
            }
            catch { foreach (Entry e in next) if (!entries.Contains(e) && e.Icon != null) e.Icon.Dispose(); Detach("图标不可用"); return false; }
            foreach (Entry e in entries) if (!next.Contains(e) && e.Icon != null) e.Icon.Dispose();
            entries.Clear(); entries.AddRange(next);
            if (changed)
            {
                if (layoutChanged) { HideTip(); UpdateSize(); }
                Invalidate(); PresentSurface();
                if (!layoutChanged && hover >= 0 && hover < entries.Count && !menuOpen && Visible)
                {
                    string text = FullTooltip(entries[hover]); Rectangle cell = ItemBounds(hover);
                    Point p = TipLocation(text, cell.Left + cell.Width / 2); ApplyTipTheme(tip); tip.Show(text, this, p.X, p.Y, 30000);
                }
            }
            bool currentTheme = IsTaskbarDarkMode();
            if (currentTheme != darkTheme) { darkTheme = currentTheme; Invalidate(); PresentSurface(); }
            if (!attachEnabled) { placementError = "任务栏附加已禁用"; return false; }
            try { return Attach(); } catch { Detach("任务栏不可用"); return false; }
        }
        private void ClearEntries() { HideTip(); foreach (Entry e in entries) if (e.Icon != null) e.Icon.Dispose(); entries.Clear(); UpdateSize(); Invalidate(); }
        private void Detach(string reason)
        {
            attached = false; groupHover = false; placementError = reason; screenBounds = Rectangle.Empty; hostBounds = Rectangle.Empty; HideTip(); messageTip.Hide(this);
            if (IsHandleCreated) { Hide(); SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0083); SetParent(Handle, IntPtr.Zero); }
            host = IntPtr.Zero;
        }
        private static Rectangle Rect(RECT r) { return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom); }
        private bool Attach()
        {
            if (testHost != IntPtr.Zero) return AttachChecked(testHost, testBar, testNotification, testTarget);
            IntPtr taskbar = FindWindow("Shell_TrayWnd", null), tray = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
            RECT tr, nr;
            if (taskbar == IntPtr.Zero || tray == IntPtr.Zero || !IsWindowVisible(taskbar) || !GetWindowRect(taskbar, out tr) || !GetWindowRect(tray, out nr)) { Detach("找不到任务栏"); return false; }
            Rectangle bar = Rect(tr), notification = Rect(nr), screen = Screen.FromHandle(taskbar).Bounds;
            if (bar.Width <= bar.Height || bar.Height < 24 || bar.Top < screen.Top || bar.Bottom > screen.Bottom || bar.Left < screen.Left || bar.Right > screen.Right || notification.Left <= bar.Left) { Detach("任务栏位置不可用"); return false; }
            float newScale = 1; try { uint dpi = GetDpiForWindow(taskbar); if (dpi > 0) newScale = dpi / 96f; } catch (EntryPointNotFoundException) { }
            if (Math.Abs(scale - newScale) > 0.01f) { scale = newScale; UpdateSize(); Invalidate(); }
            int height = Math.Min(GroupHeight, bar.Height), width = Pad * 2 + CellWidth * entries.Count;
            Rectangle target = new Rectangle(notification.Left - width - Math.Max(2, (int)(4 * scale)), bar.Top + (bar.Height - height) / 2, width, height);
            if (target.Left < bar.Left) { Detach("任务栏空间不足或无法确认"); return false; }
            return AttachChecked(taskbar, bar, notification, target);
        }
        private bool AttachChecked(IntPtr taskbar, Rectangle bar, Rectangle notification, Rectangle target)
        {
            bool waiting; int checkedAt;
            if (!spaceProbe.IsClear(taskbar, bar, notification, target, out waiting, out checkedAt))
            {
                // Keep the last verified position briefly while a changed layout is inspected.
                // This prevents our own hidden notification icons from making the layout oscillate.
                if (waiting && attached && host == taskbar && bar == hostBounds && bar.Contains(screenBounds) && screenBounds.Right <= notification.Left && unchecked((uint)(Environment.TickCount - lastVerifiedAt)) <= 5000) return true;
                Detach("任务栏空间不足或等待检查"); return false;
            }
            if (!ApplyHost(taskbar, bar, target)) return false;
            lastVerifiedAt = checkedAt;
            return true;
        }
        private bool ApplyHost(IntPtr taskbar, Rectangle bar, Rectangle target)
        {
            if (taskbar == IntPtr.Zero) { Detach("找不到任务栏"); return false; }
            if (!IsHandleCreated) { IntPtr unused = Handle; }
            bool needsPosition = !attached || !Visible || host != taskbar || target != screenBounds || bar != hostBounds || GetAncestor(Handle, 1) != taskbar || !IsWindowVisible(Handle);
            if (host != taskbar || GetAncestor(Handle, 1) != taskbar)
            {
                SetWindowLong(Handle, GWL_STYLE, (GetWindowLong(Handle, GWL_STYLE) & ~WS_CHILD) | WS_POPUP);
                SetParent(Handle, taskbar);
                if (GetAncestor(Handle, 1) != taskbar) { Detach("无法附加到任务栏"); return false; }
                host = taskbar;
            }
            if (!EnsureLayered()) { Detach("无法启用任务栏窗口合成"); return false; }
            if (!Visible) Show();
            if (GetAncestor(Handle, 1) != taskbar) { Detach("无法保持任务栏附加"); return false; }
            if (!EnsureLayered()) { Detach("无法启用任务栏窗口合成"); return false; }
            if (needsPosition && !SetWindowPos(Handle, IntPtr.Zero, target.Left - bar.Left, target.Top - bar.Top, target.Width, target.Height, 0x0050)) { Detach("无法定位任务栏窗口"); return false; }
            attached = true; placementError = ""; screenBounds = target; hostBounds = bar;
            if (!PresentSurface()) { Detach("无法绘制任务栏窗口"); return false; }
            return true;
        }
        private bool EnsureLayered()
        {
            int style = GetWindowLong(Handle, GWL_EXSTYLE);
            if ((style & WS_EX_LAYERED) == 0)
            {
                SetWindowLong(Handle, GWL_EXSTYLE, style | WS_EX_LAYERED);
                if ((GetWindowLong(Handle, GWL_EXSTYLE) & WS_EX_LAYERED) == 0) return false;
            }
            return true;
        }
        // UI Automation sees task buttons beyond the sometimes inaccurate MSTaskSwWClass rectangle.
        // If inspection fails, never cover another taskbar control.
        private static List<Rectangle> ScanTaskbar(IntPtr taskbar)
        {
            try
            {
                var boxes = new List<Rectangle>();
                int ownProcess = System.Diagnostics.Process.GetCurrentProcess().Id;
                Assembly a = Assembly.Load("UIAutomationClient, Version=3.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35");
                Type element = a.GetType("System.Windows.Automation.AutomationElement", true);
                Type condition = a.GetType("System.Windows.Automation.Condition", true);
                MethodInfo findAll = element.GetMethod("FindAll");
                Type scope = findAll.GetParameters()[0].ParameterType;
                object root = element.GetMethod("FromHandle").Invoke(null, new object[] { taskbar });
                object all = findAll.Invoke(root, new object[] { Enum.Parse(scope, "Descendants"), condition.GetField("TrueCondition").GetValue(null) });
                Type collection = all.GetType(); int count = (int)collection.GetProperty("Count").GetValue(all, null);
                for (int i = 0; i < count; i++)
                {
                    object child = collection.GetProperty("Item").GetValue(all, new object[] { i });
                    object current = element.GetProperty("Current").GetValue(child, null); Type info = current.GetType();
                    if ((int)info.GetProperty("ProcessId").GetValue(current, null) == ownProcess) continue;
                    object ct = info.GetProperty("ControlType").GetValue(current, null);
                    string name = (string)ct.GetType().GetProperty("ProgrammaticName").GetValue(ct, null);
                    if (name != "ControlType.Button" && name != "ControlType.SplitButton" && name != "ControlType.MenuItem") continue;
                    object r = info.GetProperty("BoundingRectangle").GetValue(current, null); Type rt = r.GetType();
                    double x = (double)rt.GetProperty("X").GetValue(r, null), y = (double)rt.GetProperty("Y").GetValue(r, null), w = (double)rt.GetProperty("Width").GetValue(r, null), h = (double)rt.GetProperty("Height").GetValue(r, null);
                    if (Double.IsInfinity(x) || Double.IsNaN(x) || w <= 0 || h <= 0) continue;
                    Rectangle box = Rectangle.FromLTRB((int)Math.Floor(x), (int)Math.Floor(y), (int)Math.Ceiling(x + w), (int)Math.Ceiling(y + h));
                    boxes.Add(box);
                }
                return boxes;
            }
            catch { return null; }
        }
        private static bool IsWindows11()
        {
            try { using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")) { int build; return key != null && Int32.TryParse(Convert.ToString(key.GetValue("CurrentBuildNumber")), out build) && build >= 22000; } }
            catch { return false; }
        }
        internal Bitmap RenderSurface(bool highlighted)
        {
            Bitmap surface = new Bitmap(Math.Max(1, Width), Math.Max(1, Height), System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(surface))
            {
                g.Clear(Color.FromArgb(1, 0, 0, 0));
                if (highlighted)
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (Brush b = new SolidBrush(darkTheme ? Color.FromArgb(15, 255, 255, 255) : Color.FromArgb(15, 0, 0, 0)))
                    {
                        Rectangle r = new Rectangle(0, 0, surface.Width, surface.Height);
                        if (!IsWindows11()) g.FillRectangle(b, r);
                        else using (GraphicsPath p = new GraphicsPath())
                        {
                            int d = Math.Min(Math.Min(r.Width, r.Height), Math.Max(2, (int)Math.Round(8 * scale)));
                            p.AddArc(0, 0, d, d, 180, 90); p.AddArc(r.Width - d, 0, d, d, 270, 90); p.AddArc(r.Width - d, r.Height - d, d, d, 0, 90); p.AddArc(0, r.Height - d, d, d, 90, 90); p.CloseFigure(); g.FillPath(b, p);
                        }
                    }
                }
                int side = Math.Max(1, (int)Math.Round(16 * scale));
                for (int i = 0; i < entries.Count; i++)
                {
                    Entry entry = entries[i]; Rectangle cell = ItemBounds(i); int x = cell.Left + (cell.Width - side) / 2, y = (surface.Height - side) / 2;
                    if (entry.Render != null) using (Bitmap icon = entry.Render(side)) { if (icon != null && icon.Width == side && icon.Height == side) g.DrawImageUnscaled(icon, x, y); }
                    else if (entry.Icon != null) g.DrawIcon(entry.Icon, new Rectangle(x, y, side, side));
                }
            }
            return surface;
        }
        internal event Action PresentationFailed;
        private bool PresentInteractionSurface()
        {
            if (PresentSurface()) return true;
            Detach("无法更新任务栏窗口合成");
            Action notify = PresentationFailed;
            if (notify != null) notify();
            return false;
        }
        private bool PresentSurface()
        {
            if (!attached || !IsHandleCreated || !Visible) return true;
            using (Bitmap bitmap = RenderSurface(groupHover))
            {
                IntPtr screen = GetDC(IntPtr.Zero), memory = IntPtr.Zero, image = IntPtr.Zero, old = IntPtr.Zero;
                try
                {
                    if (screen == IntPtr.Zero) return false;
                    memory = CreateCompatibleDC(screen); if (memory == IntPtr.Zero) return false;
                    image = bitmap.GetHbitmap(Color.FromArgb(0)); if (image == IntPtr.Zero) return false;
                    old = SelectObject(memory, image);
                    SIZE size = new SIZE { Width = bitmap.Width, Height = bitmap.Height }; POINT source = new POINT();
                    BLENDFUNCTION blend = new BLENDFUNCTION { Alpha = 255, Format = 1 };
                    return UpdateLayeredWindow(Handle, screen, IntPtr.Zero, ref size, memory, ref source, 0, ref blend, 2);
                }
                finally { if (old != IntPtr.Zero) SelectObject(memory, old); if (image != IntPtr.Zero) DeleteObject(image); if (memory != IntPtr.Zero) DeleteDC(memory); if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen); }
            }
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            paintCount++; base.OnPaint(e);
            using (Bitmap surface = RenderSurface(groupHover)) e.Graphics.DrawImageUnscaled(surface, 0, 0);
        }
        private static void DrawTip(object sender, DrawToolTipEventArgs e)
        {
            e.DrawBackground(); e.DrawBorder(); e.DrawText(TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        }
        private void ApplyTipTheme(ToolTip tooltip)
        {
            tooltip.BackColor = darkTheme ? Color.FromArgb(43, 43, 43) : SystemColors.Info;
            tooltip.ForeColor = darkTheme ? Color.White : SystemColors.InfoText;
        }
        private void HideTip() { tip.Hide(this); hover = -1; }
        private Point? PreviewPoint(string slot)
        {
            for (int i = 0; i < entries.Count; i++)
                if (entries[i].Slot == slot)
                {
                    Rectangle r = ItemBounds(i);
                    return new Point(r.Left + r.Width / 2, r.Top + r.Height / 2);
                }
            return null;
        }
        internal void PreviewHover(string slot)
        {
            Point? p = PreviewPoint(slot);
            if (p.HasValue) OnMouseMove(new MouseEventArgs(MouseButtons.None, 0, p.Value.X, p.Value.Y, 0));
        }
        internal void PreviewContextMenu(string slot)
        {
            Point? p = PreviewPoint(slot);
            if (p.HasValue) OnMouseUp(new MouseEventArgs(MouseButtons.Right, 1, p.Value.X, p.Value.Y, 0));
        }
        internal void ClosePopups()
        {
            HideTip(); messageTip.Hide(this); if (menu != null) menu.Close();
        }
        private Point TipLocation(string text, int x)
        {
            Point origin = PointToScreen(Point.Empty);
            Rectangle area = Screen.FromPoint(new Point(origin.X + x, origin.Y)).WorkingArea;
            int maxWidth = Math.Max(80, Math.Min(area.Width - 24, (int)(600 * scale)));
            Size measured = TextRenderer.MeasureText(text, SystemFonts.StatusFont, new Size(maxWidth, Int32.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            int width = Math.Min(area.Width, measured.Width + 24), height = Math.Min(area.Height, measured.Height + 24);
            int left = Math.Max(area.Left, Math.Min(origin.X + x, area.Right - width));
            int top = origin.Y - height - 4;
            if (top < area.Top) top = Math.Min(area.Bottom - height, origin.Y + ClientSize.Height + 4);
            top = Math.Max(area.Top, top);
            return new Point(left - origin.X, top - origin.Y);
        }
        internal void ShowMessage(string title, string text)
        {
            if (!attached || menuOpen || IsDisposed) return;
            string message = String.IsNullOrEmpty(title) ? (text ?? "") : (String.IsNullOrEmpty(text) ? title : title + "\n" + text);
            if (message.Length == 0) return;
            HideTip(); messageTip.Hide(this);
            Point p = TipLocation(message, 0);
            ApplyTipTheme(messageTip); messageTip.Show(message, this, p.X, p.Y, 3000);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e); if (!groupHover) { groupHover = true; if (!PresentInteractionSurface()) return; }
            int index = HitTest(e.Location); if (index == hover || menuOpen) return;
            HideTip(); hover = index;
            if (index >= 0) { string text = FullTooltip(entries[index]); Point p = TipLocation(text, e.X); ApplyTipTheme(tip); tip.Show(text, this, p.X, p.Y, 30000); }
        }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); HideTip(); if (groupHover) { groupHover = false; PresentInteractionSurface(); } }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && suppressNextLeftUp) { suppressNextLeftUp = false; return; }
            int index = HitTest(e.Location); if (index < 0) return;
            if (e.Button == MouseButtons.Right && menu != null) { clickTimer.Stop(); pendingClick = null; HideTip(); messageTip.Hide(this); if (selectAccount != null) selectAccount(entries[index].Slot); menu.Show(this, e.Location); }
            else if (e.Button == MouseButtons.Left) { pendingClick = entries[index].Slot; clickTimer.Stop(); clickTimer.Start(); }
        }
        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left) return;
            clickTimer.Stop(); pendingClick = null; suppressNextLeftUp = true;
            int index = HitTest(e.Location);
            if (index >= 0 && refreshAccount != null) refreshAccount(entries[index].Slot);
        }
        private void ClickTimerTick(object sender, EventArgs e) { clickTimer.Stop(); if (pendingClick != null && showDetails != null) showDetails(); pendingClick = null; }
        private void MenuOpened(object sender, EventArgs e) { menuOpen = true; HideTip(); messageTip.Hide(this); }
        private void MenuClosed(object sender, ToolStripDropDownClosedEventArgs e) { menuOpen = false; }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { if (menu != null) { menu.Opened -= MenuOpened; menu.Closed -= MenuClosed; } recoveryTimer.Stop(); recoveryTimer.Dispose(); clickTimer.Stop(); clickTimer.Dispose(); tip.Dispose(); messageTip.Dispose(); spaceProbe.Dispose(); foreach (Entry e in entries) if (e.Icon != null) e.Icon.Dispose(); entries.Clear(); }
            base.Dispose(disposing);
        }
    }
}
