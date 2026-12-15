using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace QuotaTrayApp
{
    internal sealed partial class SettingsActions
    {
        internal QuotaInsights Insights;
        internal Action PreferencesChanged;
    }

    internal sealed partial class QuotaSettingsForm
    {
        private Label earliestReset;

        private void AddAvailability()
        {
            earliestReset = null;
            if (actions.Insights == null || snapshot.Accounts.Count < 2) return;
            earliestReset = TextLine("", true);
            earliestReset.Name = "first-available";
            content.Controls.Add(earliestReset);
            RefreshAvailability();
        }

        private bool RefreshAvailability()
        {
            if (earliestReset == null || earliestReset.IsDisposed || actions.Insights == null) return false;
            string next = actions.Insights.Earliest(snapshot.Accounts, DateTimeOffset.Now);
            bool changed = next != earliestReset.Text;
            earliestReset.Text = next;
            earliestReset.Visible = next.Length > 0;
            return changed;
        }

        private AlphaTextBox nameEditor;
        private string editingIdentity;

        private void EnableRename(UiLabel label, SettingsAccount account)
        {
            string identity = account.IdentityKey;
            label.EnableNameEditing();
            // Reserve the inset in both states so opening the editor keeps the header in place.
            label.Padding = new Padding(S(4), 0, S(4), 0);
            label.SizeChanged += delegate
            {
                if (label.NameInput != null) LayoutNameEditor(label, label.NameInput);
            };
            label.AccessibleRole = AccessibleRole.PushButton;
            label.AccessibleDescription = QuotaWindowText.Text(
                "双击或按 F2 改名，清空可恢复默认名称。", "ダブルクリックか F2 で名前を変更。空欄で元に戻します。",
                "Double-click or press F2 to rename. Clear to restore the default name.");
            UpdateNameHint(label);
            label.MouseDown += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left && label.NameInput == null && !label.Focused) label.Focus();
            };
            label.MouseDoubleClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) BeginRename(label, identity);
            };
            label.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyData != Keys.F2 && e.KeyData != Keys.Enter) return;
                e.SuppressKeyPress = true;
                BeginRename(label, identity);
            };
        }

        private void UpdateNameHint(Label label)
        {
            label.AccessibleName = label.Text;
            tips.SetToolTip(label, label.Text + Environment.NewLine + label.AccessibleDescription);
        }

        private void BeginRename(UiLabel label, string identity)
        {
            if (nameEditor != null || label.IsDisposed || page != "accounts") return;
            editingIdentity = identity;
            var box = new AlphaTextBox {
                Name = "account-name-editor", AccessibleName = label.Text, Text = label.Text,
                AccessibleDescription = label.AccessibleDescription, MaxLength = QuotaInsights.MaxAliasLength,
                BorderStyle = BorderStyle.None, AutoSize = false,
                BackColor = SystemInformation.HighContrast ? SystemColors.Window : UiTheme.Input,
                ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : UiTheme.TextColor
            };
            nameEditor = box;
            label.NameInput = box;
            box.BackColorChanged += delegate { label.Invalidate(); };
            box.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyData != Keys.Enter && e.KeyData != Keys.Escape) return;
                e.SuppressKeyPress = true;
                EndRename(e.KeyCode == Keys.Enter, true);
            };
            box.TextChanged += delegate
            {
                if (nameEditor != box) return;
                ResizeCards();
                // The native edit control scrolls a paste using its old width. Reset that offset
                // after layout only when the entire string fits. Keep the user's caret and selection.
                box.BeginInvoke((MethodInvoker)delegate
                {
                    if (nameEditor != box || box.IsDisposed || box.TextLength == 0 ||
                        box.GetPositionFromCharIndex(0).X >= 0 || NameGlyphWidth(box.Text, box.Font) > box.ClientSize.Width) return;
                    int start = box.SelectionStart, length = box.SelectionLength;
                    box.Select(0, 0);
                    box.ScrollToCaret();
                    box.Select(start, length);
                });
            };
            box.Leave += delegate { if (nameEditor == box) EndRename(true, false); };
            label.Controls.Add(box);
            ResizeCards();
            LayoutNameEditor(label, box);
            label.Invalidate();
            box.Focus();
            box.SelectAll();
        }

        private static void LayoutNameEditor(UiLabel label, TextBox box)
        {
            int height = Math.Min(box.PreferredHeight, Math.Max(1, label.Height - label.Padding.Vertical));
            box.SetBounds(label.Padding.Left, (label.Height - height) / 2,
                Math.Max(1, label.Width - label.Padding.Horizontal), height);
        }

        private static int NameTextWidth(TextBox box)
        {
            Control label = box.Parent;
            if (box.Text == label.Text) return label.GetPreferredSize(Size.Empty).Width;
            return NameGlyphWidth(box.Text, box.Font) + label.Padding.Horizontal;
        }

        private static int NameGlyphWidth(string text, Font font)
        {
            return TextRenderer.MeasureText(text, font, Size.Empty,
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;
        }

        private void EndRename(bool save, bool keyboard)
        {
            var box = nameEditor;
            if (box == null || box.IsDisposed || Disposing) return;
            var label = (UiLabel)box.Parent;
            string key = editingIdentity, error = null;
            bool changed = false;
            if (save && box.Text.Trim() != label.Text)
            {
                var current = ReadSnapshot().Accounts.FirstOrDefault(a => a.Slot == (string)label.Tag && a.IdentityKey == key);
                if (current != null)
                {
                    string name = box.Text.Trim();
                    error = actions.Insights.Rename(key, name == AccountNumber(current) ? "" : name);
                    if (error != null && keyboard)
                    {
                        tips.Show(error, box, 0, box.Height, 3500);
                        box.SelectAll();
                        return;
                    }
                    if (error == null)
                    {
                        label.Text = actions.Insights.Name(current);
                        UpdateNameHint(label);
                        changed = true;
                    }
                }
            }
            nameEditor = null;
            label.NameInput = null;
            editingIdentity = null;
            tips.Hide(box);
            if (keyboard && label.CanFocus) label.Focus();
            box.Dispose();
            label.Invalidate();
            if (error != null && label.Visible) tips.Show(error, label, 0, label.Height, 3500);
            if (changed) { UpdateAccountRefresh(); RefreshAvailability(); }
            ResizeCards();
            if (changed) Call(actions.PreferencesChanged);
        }

        // Record only the draft. Never transfer it to a replacement account in the same slot.
        private Action CaptureNameDraft(bool preserve)
        {
            if (nameEditor == null) return null;
            var box = nameEditor;
            string slot = (string)box.Parent.Tag, identity = editingIdentity;
            nameEditor = null;
            editingIdentity = null;
            if (!preserve) return null;
            string draft = box.Text;
            int start = box.SelectionStart, length = box.SelectionLength;
            return delegate
            {
                if (!snapshot.Accounts.Any(a => a.Slot == slot && a.IdentityKey == identity)) return;
                var label = content.Controls.Find("account-number", true).OfType<UiLabel>().FirstOrDefault(c => slot == (string)c.Tag);
                if (label == null) return;
                BeginRename(label, identity);
                nameEditor.Text = draft;
                nameEditor.Select(start, length);
            };
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            EndRename(true, false);
            base.OnFormClosing(e);
        }
    }

    internal sealed partial class UiLabel
    {
        internal TextBox NameInput { get; set; }

        private bool PaintAccountNameEditor(PaintEventArgs e)
        {
            if (NameInput == null) return false;
            Color edge = SystemInformation.HighContrast ? SystemColors.WindowText
                : UiTheme.Blend(UiTheme.Border, UiTheme.AccountColor(Tag as string), 160);
            DrawAccountNameEditor(e.Graphics, ClientRectangle, UiTheme.DpiScaleOf(this), NameInput.BackColor, edge);
            return true;
        }

        internal static void DrawAccountNameEditor(Graphics graphics, Rectangle bounds, float scale, Color fill, Color edge)
        {
            float inset = scale / 2f;
            RectangleF outline = RectangleF.Inflate(bounds, -inset, -inset);
            if (outline.Width < 1 || outline.Height < 1) return;
            var state = graphics.Save();
            try
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                using (var shape = UiTheme.Round(outline, 4f * scale))
                using (var brush = new SolidBrush(fill))
                using (var pen = new Pen(edge, scale))
                {
                    graphics.FillPath(brush, shape);
                    graphics.DrawPath(pen, shape);
                }
            }
            finally { graphics.Restore(state); }
        }
    }
}
