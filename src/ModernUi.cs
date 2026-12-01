using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Microsoft.Win32;

namespace QuotaTrayApp
{
    internal static class ModernTheme
    {
        internal static bool Dark
        {
            get
            {
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                        return key != null && Convert.ToInt32(key.GetValue("AppsUseLightTheme", 1)) == 0;
                }
                catch { return false; }
            }
        }
        internal static Color Background { get { return Dark ? Color.FromArgb(32, 32, 32) : Color.FromArgb(248, 248, 248); } }
        internal static Color Surface { get { return Dark ? Color.FromArgb(43, 43, 43) : Color.White; } }
        internal static Color Foreground { get { return Dark ? Color.WhiteSmoke : Color.FromArgb(26, 26, 26); } }
        internal static Color Muted { get { return Dark ? Color.Silver : Color.DimGray; } }
        internal static Color Border { get { return Dark ? Color.FromArgb(74, 74, 74) : Color.FromArgb(210, 210, 210); } }
        internal static Color Accent { get { return Dark ? Color.FromArgb(96, 205, 255) : Color.FromArgb(0, 95, 184); } }

        internal static GraphicsPath Round(Rectangle r, int radius)
        {
            GraphicsPath path = new GraphicsPath();
            if (r.Width <= 0 || r.Height <= 0) return path;
            int d = Math.Min(Math.Min(r.Width, r.Height), Math.Max(0, radius) * 2);
            if (d < 2) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        internal static bool IsDark(Control c)
        {
            for (Control current = c; current != null; current = current.Parent)
            {
                ModernForm form = current as ModernForm;
                if (form != null) return form.Dark;
            }
            return Dark;
        }
        internal static int Scale(Control c, int value)
        {
            using (Graphics g = c.CreateGraphics()) return Math.Max(1, (int)Math.Round(value * g.DpiX / 96f));
        }
        internal static void SetRoundedRegion(Control c, int radius)
        {
            if (c.Width <= 0 || c.Height <= 0) return;
            using (GraphicsPath path = Round(new Rectangle(0, 0, c.Width, c.Height), Scale(c, radius)))
            {
                Region old = c.Region;
                c.Region = new Region(path);
                if (old != null) old.Dispose();
            }
        }
        internal static void Style(Control root)
        {
            if (root == null) return;
            bool dark = Dark;
            StyleTree(root, dark);
            Form form = root as Form;
            if (form != null && !(form is ModernForm))
            {
                SetRoundedRegion(form, 8);
                form.Resize -= RoundedResize;
                form.Resize += RoundedResize;
            }
        }
        private static void RoundedResize(object sender, EventArgs e)
        {
            Form form = sender as Form;
            if (form == null) return;
            if (form.WindowState == FormWindowState.Maximized) { Region old = form.Region; form.Region = null; if (old != null) old.Dispose(); }
            else SetRoundedRegion(form, 8);
        }
        private static void StyleTree(Control c, bool dark)
        {
            if (c is ModernForm || c is AcrylicButton || c is RoundedCard || c is PillToggle) { }
            else if (c is Form || c is Panel || c is GroupBox || c is Label || c is CheckBox || c is RadioButton)
            {
                c.BackColor = c is Panel ? (dark ? Color.FromArgb(43, 43, 43) : Color.White) : (dark ? Color.FromArgb(32, 32, 32) : Color.FromArgb(248, 248, 248));
                c.ForeColor = dark ? Color.WhiteSmoke : Color.FromArgb(26, 26, 26);
            }
            else if (c is Button)
            {
                Button b = (Button)c;
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderSize = 0;
                b.UseVisualStyleBackColor = false;
                b.ForeColor = dark ? Color.WhiteSmoke : Color.FromArgb(26, 26, 26);
                b.BackColor = dark ? Color.FromArgb(43, 43, 43) : Color.FromArgb(248, 248, 248);
                b.Paint -= PaintButton;
                b.Paint += PaintButton;
            }
            else if (c is ComboBox || c is TextBoxBase || c is ListBox)
            {
                c.BackColor = dark ? Color.FromArgb(43, 43, 43) : Color.White;
                c.ForeColor = dark ? Color.WhiteSmoke : Color.FromArgb(26, 26, 26);
            }
            foreach (Control child in c.Controls) StyleTree(child, dark);
        }
        private static void PaintButton(object sender, PaintEventArgs e)
        {
            Button b = (Button)sender;
            DrawButton(b, e.Graphics, false, false, false, Dark);
        }
        internal static void DrawButton(Button b, Graphics g, bool accent, bool hover, bool pressed, bool dark)
        {
            Rectangle r = new Rectangle(0, 0, Math.Max(1, b.Width - 1), Math.Max(1, b.Height - 1));
            if (r.Width < 2 || r.Height < 2) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color background = b.Parent == null ? (dark ? Color.FromArgb(32, 32, 32) : Color.FromArgb(248, 248, 248)) : b.Parent.BackColor;
            if (background.A != 255) background = dark ? Color.FromArgb(32, 32, 32) : Color.White;
            g.Clear(background);
            Color top, mid, bottom;
            if (accent)
            {
                top = dark ? Color.FromArgb(240, 122, 203, 241) : Color.FromArgb(240, 31, 128, 198);
                mid = dark ? Color.FromArgb(240, 78, 175, 226) : Color.FromArgb(240, 11, 104, 179);
                bottom = dark ? Color.FromArgb(240, 44, 145, 202) : Color.FromArgb(240, 0, 87, 159);
                if (hover) { top = ControlPaint.Light(top, .15f); mid = ControlPaint.Light(mid, .12f); }
                if (pressed) { top = ControlPaint.Dark(top, .12f); mid = ControlPaint.Dark(mid, .12f); bottom = ControlPaint.Dark(bottom, .12f); }
            }
            else
            {
                int a = dark ? (hover ? 56 : 38) : (hover ? 30 : 18);
                int z = dark ? (hover ? 28 : 16) : (hover ? 18 : 7);
                if (pressed) { a = dark ? 22 : 10; z = dark ? 12 : 5; }
                top = Color.FromArgb(a, dark ? Color.White : Color.Black);
                bottom = Color.FromArgb(z, dark ? Color.White : Color.Black);
                mid = Color.FromArgb((a + z) / 2, dark ? Color.White : Color.Black);
            }
            if (!b.Enabled) { top = Color.FromArgb(top.A / 2, top); mid = Color.FromArgb(mid.A / 2, mid); bottom = Color.FromArgb(bottom.A / 2, bottom); }
            using (GraphicsPath path = Round(r, Scale(b, 6)))
            using (LinearGradientBrush brush = new LinearGradientBrush(r, top, bottom, 90f))
            using (Pen pen = new Pen(dark ? Color.FromArgb(74, 74, 74) : Color.FromArgb(210, 210, 210)))
            {
                ColorBlend blend = new ColorBlend(); blend.Colors = new Color[] { top, mid, bottom }; blend.Positions = new float[] { 0f, .5f, 1f }; brush.InterpolationColors = blend;
                g.FillPath(brush, path); g.DrawPath(pen, path);
            }
            Color text = !b.Enabled ? (dark ? Color.Gray : Color.DarkGray) : accent ? (dark ? Color.Black : Color.White) : b.ForeColor;
            TextRenderer.DrawText(g, b.Text, b.Font, b.ClientRectangle, text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | (b.UseMnemonic ? 0 : TextFormatFlags.NoPrefix));
            if (b.Focused && b.ShowFocusCuesPublic()) { Rectangle focus = Rectangle.Inflate(r, -4, -4); if (focus.Width > 0 && focus.Height > 0) ControlPaint.DrawFocusRectangle(g, focus, text, background); }
        }
        private static bool ShowFocusCuesPublic(this Button b) { AcrylicButton a = b as AcrylicButton; return a == null || a.KeyboardFocusVisible; }
    }

    internal class ModernForm : Form
    {
        private bool dark;
        private bool themeOverridden;
        private readonly Button close;
        private readonly Font defaultFont;
        private bool dragging;
        private bool positioningClose;
        private Point dragAt;
        internal bool Dark { get { return dark; } set { dark = value; themeOverridden = true; ApplyTheme(); } }
        internal ModernForm()
        {
            dark = ModernTheme.Dark;
            defaultFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            Font = defaultFont;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            DoubleBuffered = true;
            close = new Button();
            close.Text = "×"; close.FlatStyle = FlatStyle.Flat; close.FlatAppearance.BorderSize = 0;
            close.TabStop = false; close.AccessibleName = "关闭";
            close.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            close.Click += delegate { Close(); };
            Controls.Add(close);
            ApplyTheme();
        }
        internal void RefreshTheme() { if (!themeOverridden) dark = ModernTheme.Dark; ApplyTheme(); }
        private void ApplyTheme()
        {
            BackColor = dark ? Color.FromArgb(32, 32, 32) : Color.FromArgb(248, 248, 248);
            ForeColor = dark ? Color.WhiteSmoke : Color.FromArgb(26, 26, 26);
            if (close != null) { close.BackColor = BackColor; close.ForeColor = ForeColor; }
            Invalidate();
        }
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Maximized) { Region old = Region; Region = null; if (old != null) old.Dispose(); }
            else ModernTheme.SetRoundedRegion(this, 8);
            PositionClose();
        }
        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            PositionClose();
        }
        private void PositionClose()
        {
            if (close == null || positioningClose || close.IsDisposed || !Controls.Contains(close)) return;
            positioningClose = true;
            try
            {
                int h = ModernTheme.Scale(this, 48);
                Rectangle bounds = new Rectangle(Math.Max(0, ClientSize.Width - h), 0, h, h);
                if (close.Bounds != bounds) close.Bounds = bounds;
                if (Controls.GetChildIndex(close) != 0) close.BringToFront();
            }
            finally { positioningClose = false; }
        }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && defaultFont != null) defaultFont.Dispose();
        }
        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            int h = ModernTheme.Scale(this, 48);
            Rectangle title = new Rectangle(ModernTheme.Scale(this, 16), 0, Math.Max(0, Width - h - ModernTheme.Scale(this, 24)), h);
            TextRenderer.DrawText(e.Graphics, Text, Font, title, ForeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && e.Y < ModernTheme.Scale(this, 48)) { dragging = true; dragAt = e.Location; Capture = true; }
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging) { Point p = PointToScreen(e.Location); Location = new Point(p.X - dragAt.X, p.Y - dragAt.Y); }
        }
        protected override void OnMouseUp(MouseEventArgs e) { dragging = false; Capture = false; base.OnMouseUp(e); }
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape && CancelButton == null) { Close(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }

    internal class AcrylicButton : Button
    {
        private bool hover, pressed, accent;
        internal bool Accent { get { return accent; } set { accent = value; Invalidate(); } }
        internal bool KeyboardFocusVisible { get { return ShowFocusCues; } }
        internal AcrylicButton() { SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0; }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) pressed = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space) { pressed = true; Invalidate(); } base.OnKeyDown(e); }
        protected override void OnKeyUp(KeyEventArgs e) { pressed = false; Invalidate(); base.OnKeyUp(e); }
        protected override void OnPaint(PaintEventArgs e) { ModernTheme.DrawButton(this, e.Graphics, accent, hover, pressed, ModernTheme.IsDark(this)); }
    }

    internal class AcrylicComboBox : ComboBox
    {
        internal AcrylicComboBox()
        {
            DropDownStyle = ComboBoxStyle.DropDownList;
            DrawMode = DrawMode.OwnerDrawFixed;
            FlatStyle = FlatStyle.Flat;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            UpdateColors();
        }
        private void UpdateColors()
        {
            bool dark = ModernTheme.IsDark(this);
            BackColor = dark ? Color.FromArgb(48, 48, 48) : Color.FromArgb(246, 246, 246);
            ForeColor = dark ? Color.WhiteSmoke : Color.FromArgb(26, 26, 26);
        }
        protected override void OnParentChanged(EventArgs e) { base.OnParentChanged(e); UpdateColors(); }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct NativeRect { internal int Left, Top, Right, Bottom; }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct ComboInfo { internal int Size; internal NativeRect Item, Button; internal int State; internal IntPtr Combo, Edit, List; }
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetComboBoxInfo(IntPtr hwnd, ref ComboInfo info);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
        protected override void OnDropDown(EventArgs e)
        {
            UpdateColors(); base.OnDropDown(e);
            if (IsHandleCreated) BeginInvoke((Action)RoundList);
        }
        private void RoundList()
        {
            if (IsDisposed || !IsHandleCreated || !DroppedDown) return;
            var info = new ComboInfo(); info.Size = System.Runtime.InteropServices.Marshal.SizeOf(typeof(ComboInfo));
            NativeRect rect;
            if (!GetComboBoxInfo(Handle, ref info) || info.List == IntPtr.Zero || !GetWindowRect(info.List, out rect)) return;
            int radius = ModernTheme.Scale(this, 8) * 2;
            IntPtr region = CreateRoundRectRgn(0, 0, rect.Right - rect.Left + 1, rect.Bottom - rect.Top + 1, radius, radius);
            // Windows owns a successfully assigned region; only release it on failure.
            if (region != IntPtr.Zero && SetWindowRgn(info.List, region, true) == 0) DeleteObject(region);
        }
        protected override void OnSelectedIndexChanged(EventArgs e) { base.OnSelectedIndexChanged(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= Items.Count) return;
            bool dark = ModernTheme.IsDark(this);
            bool selected = (e.State & DrawItemState.Selected) != 0;
            Color background = selected ? (dark ? Color.FromArgb(60, 77, 90) : Color.FromArgb(220, 233, 243)) : (dark ? Color.FromArgb(48, 48, 48) : Color.FromArgb(246, 246, 246));
            Color foreground = dark ? Color.WhiteSmoke : Color.FromArgb(26, 26, 26);
            using (Brush b = new SolidBrush(background)) e.Graphics.FillRectangle(b, e.Bounds);
            Rectangle text = e.Bounds; text.Inflate(-4, 0);
            TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, text, foreground, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            e.DrawFocusRectangle();
            base.OnDrawItem(e);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 2 || Height < 2) return;
            bool dark = ModernTheme.IsDark(this);
            Color background = Parent == null ? (dark ? Color.FromArgb(32, 32, 32) : Color.White) : Parent.BackColor;
            if (background.A != 255) background = dark ? Color.FromArgb(32, 32, 32) : Color.White;
            e.Graphics.Clear(background);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle  (0, 0, Width - 1, Height - 1);
            int topShade = dark ? (Enabled ? 65 : 48) : (Enabled ? 239 : 230);
            int bottomShade = dark ? (Enabled ? 47 : 42) : (Enabled ? 229 : 224);
            Color top = Color.FromArgb(topShade, topShade, topShade);
            Color bottom = Color.FromArgb(bottomShade, bottomShade, bottomShade);
            using (GraphicsPath p = ModernTheme.Round(r, ModernTheme.Scale(this, 6)))
            using (LinearGradientBrush b = new LinearGradientBrush(r, top, bottom, 90f))
            using (Pen pen = new Pen(dark ? Color.FromArgb(90, 90, 90) : Color.FromArgb(195, 195, 195))) { e.Graphics.FillPath(b, p); e.Graphics.DrawPath(pen, p); }
            Color textColor = Enabled ? (dark ? Color.WhiteSmoke : Color.FromArgb(26, 26, 26)) : (dark ? Color.Gray : Color.DimGray);
            int pad = ModernTheme.Scale(this, 9), arrow = ModernTheme.Scale(this, 8);
            Rectangle text = new Rectangle(pad, 0, Math.Max(0, Width - pad * 3 - arrow), Height);
            TextRenderer.DrawText(e.Graphics, Text, Font, text, textColor, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            int x = Width - pad - arrow, y = Height / 2 - arrow / 4;
            using (Pen pen = new Pen(textColor, Math.Max(1, ModernTheme.Scale(this, 1))))
                e.Graphics.DrawLines(pen, new Point[] { new Point(x, y), new Point(x + arrow / 2, y + arrow / 2), new Point(x + arrow, y) });
            if (Focused && ShowFocusCues) { Rectangle focus = Rectangle.Inflate(r, -3, -3); if (focus.Width > 0 && focus.Height > 0) ControlPaint.DrawFocusRectangle(e.Graphics, focus, textColor, background); }
            base.OnPaint(e);
        }
    }

    internal class RoundedCard : Panel
    {
        internal RoundedCard() { DoubleBuffered = true; Padding = new Padding(12); BackColor = ModernTheme.Surface; ForeColor = ModernTheme.Foreground; }
        protected override void OnResize(EventArgs e) { base.OnResize(e); ModernTheme.SetRoundedRegion(this, 8); Invalidate(); }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width < 2 || Height < 2) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = ModernTheme.Round(new Rectangle(0, 0, Width - 1, Height - 1), ModernTheme.Scale(this, 8)))
            using (Pen pen = new Pen(ModernTheme.Border)) e.Graphics.DrawPath(pen, p);
        }
    }

    internal class PillToggle : CheckBox
    {
        internal PillToggle() { Appearance = Appearance.Normal; AutoSize = true; SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); }
        public override Size GetPreferredSize(Size proposedSize)
        {
            Size text = TextRenderer.MeasureText(Text.Length == 0 ? " " : Text, Font);
            return new Size(ModernTheme.Scale(this, 42) + (Text.Length == 0 ? 0 : ModernTheme.Scale(this, 8) + text.Width), Math.Max(ModernTheme.Scale(this, 22), text.Height));
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Control background = Parent;
            while (background != null && background.BackColor.A != 255) background = background.Parent;
            g.Clear(background == null ? ModernTheme.Surface : background.BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = ModernTheme.Scale(this, 42), h = ModernTheme.Scale(this, 22), margin = ModernTheme.Scale(this, 3);
            Rectangle track = new Rectangle(0, Math.Max(0, (Height - h) / 2), w - 1, h - 1);
            bool dark = ModernTheme.IsDark(this);
            Color top = Checked ? (dark ? Color.FromArgb(230, 96, 205, 255) : Color.FromArgb(230, 0, 95, 184)) : Color.FromArgb(dark ? 71 : 89, dark ? Color.White : Color.Black);
            Color bottom = Checked ? (dark ? Color.FromArgb(184, 96, 205, 255) : Color.FromArgb(179, 0, 95, 184)) : Color.FromArgb(dark ? 38 : 51, dark ? Color.White : Color.Black);
            if (!Enabled) { top = Color.FromArgb(top.A * 3 / 5, top); bottom = Color.FromArgb(bottom.A * 3 / 5, bottom); }
            using (GraphicsPath p = ModernTheme.Round(track, h / 2))
            using (LinearGradientBrush b = new LinearGradientBrush(track, top, bottom, 90f))
            using (Pen pen = new Pen(ModernTheme.Border)) { g.FillPath(b, p); g.DrawPath(pen, p); }
            int size = ModernTheme.Scale(this, 16);
            int x = Checked ? track.Right - margin - size : margin;
            using (Brush b = new SolidBrush(Enabled ? Color.WhiteSmoke : Color.Gray)) g.FillEllipse(b, x, track.Y + (h - size) / 2, size, size);
            Rectangle text = new Rectangle(w + ModernTheme.Scale(this, 8), 0, Math.Max(0, Width - w - ModernTheme.Scale(this, 8)), Height);
            TextRenderer.DrawText(g, Text, Font, text, Enabled ? ForeColor : SystemColors.GrayText, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, ClientRectangle);
        }
    }

    internal class RoundedContextMenu : ContextMenuStrip
    {
        private readonly Font defaultFont;
        internal RoundedContextMenu()
        {
            defaultFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            Font = defaultFont;
            Renderer = new RoundedMenuRenderer();
            ShowImageMargin = false;
            Padding = new Padding(8);
            Opening += delegate { StyleItems(Items); };
        }
        private void StyleItems(ToolStripItemCollection items)
        {
            foreach (ToolStripItem item in items)
            {
                if (!(item is ToolStripSeparator)) { item.Padding = new Padding(8, 4, 8, 4); Size preferred = item.GetPreferredSize(Size.Empty); item.AutoSize = false; item.Size = new Size(preferred.Width, Math.Max(preferred.Height, ModernTheme.Scale(this, 36))); }
                ToolStripMenuItem menu = item as ToolStripMenuItem;
                if (menu != null)
                {
                    menu.DropDown.Renderer = Renderer;
                    menu.DropDown.Padding = new Padding(8);
                    menu.DropDown.Opening -= SubmenuOpening;
                    menu.DropDown.Opening += SubmenuOpening;
                    StyleItems(menu.DropDownItems);
                }
            }
        }
        private void SubmenuOpening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            ToolStripDropDown drop = sender as ToolStripDropDown;
            if (drop != null) { StyleItems(drop.Items); drop.Resize -= DropResize; drop.Resize += DropResize; ModernTheme.SetRoundedRegion(drop, 8); }
        }
        private static void DropResize(object sender, EventArgs e) { Control c = sender as Control; if (c != null) ModernTheme.SetRoundedRegion(c, 8); }
        protected override void OnResize(EventArgs e) { base.OnResize(e); ModernTheme.SetRoundedRegion(this, 8); }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && defaultFont != null) defaultFont.Dispose();
        }
    }
    internal sealed class RoundedMenuRenderer : ToolStripProfessionalRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) { e.Graphics.Clear(ModernTheme.Surface); }
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            Rectangle r = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            if (r.Width <= 0 || r.Height <= 0) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = ModernTheme.Round(r, ModernTheme.Scale(e.ToolStrip, 8))) using (Pen pen = new Pen(ModernTheme.Border)) e.Graphics.DrawPath(pen, p);
        }
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected && !e.Item.Pressed) return;
            Rectangle r = new Rectangle(1, 1, Math.Max(1, e.Item.Width - 2), Math.Max(1, e.Item.Height - 2));
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = ModernTheme.Round(r, 6)) using (Brush b = new SolidBrush(ModernTheme.Dark ? Color.FromArgb(60, 77, 90) : Color.FromArgb(220, 233, 243))) e.Graphics.FillPath(b, p);
        }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) { e.TextColor = e.Item.Enabled ? ModernTheme.Foreground : ModernTheme.Muted; base.OnRenderItemText(e); }
    }
}
