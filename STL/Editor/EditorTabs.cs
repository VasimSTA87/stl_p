using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace STL.Editor
{
    // Ordinary panels avoid the native TabControl's painted white page frame.
    internal sealed class EditorTabPage : Panel
    {
        public string ToolTipText { get; set; }
        public EditorTabPage() { Dock = DockStyle.Fill; Margin = Padding.Empty; }
    }

    internal sealed class EditorTabs : UserControl
    {
        private readonly List<EditorTabPage> pages = new List<EditorTabPage>();
        private readonly Panel content = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        private readonly TabHeader header;
        private EditorTabPage selected;
        private EditorTheme theme;

        public event EventHandler SelectedIndexChanged;
        public event Action<EditorTabPage> CloseRequested;
        public event Action<EditorTabPage> MouseSelected;
        public Action<ToolStrip> StyleMenu { get; set; }
        public string OverflowLabel { get; set; } = "All tabs";
        public string CloseLabel { get; set; } = "Close tab";

        public EditorTabs(bool allowClose)
        {
            Margin = Padding.Empty;
            header = new TabHeader(this, allowClose) { Dock = DockStyle.Top, Height = 38 };
            Controls.Add(content);
            Controls.Add(header);
            TabStop = false;
        }

        public EditorTabPage SelectedTab
        {
            get { return selected; }
            set
            {
                if (value != null && !pages.Contains(value)) throw new ArgumentException("Unknown editor tab.");
                if (selected == value) return;
                var old = selected;
                selected = value;
                if (old != null) old.Hide();
                if (selected != null) { selected.Show(); selected.BringToFront(); }
                header.Invalidate();
                var handler = SelectedIndexChanged;
                if (handler != null) handler(this, EventArgs.Empty);
            }
        }

        public void AddPage(EditorTabPage page)
        {
            if (page == null) throw new ArgumentNullException("page");
            if (pages.Contains(page)) return;
            page.Visible = false;
            pages.Add(page);
            content.Controls.Add(page);
            page.TextChanged += PageTextChanged;
            if (theme != null) { page.BackColor = theme[ThemeColor.Background]; page.ForeColor = theme[ThemeColor.Foreground]; }
            if (selected == null) SelectedTab = page;
            header.Invalidate();
        }

        public void RemovePage(EditorTabPage page)
        {
            int index = pages.IndexOf(page);
            if (index < 0) return;
            page.TextChanged -= PageTextChanged;
            pages.RemoveAt(index);
            if (selected == page) SelectedTab = pages.Count == 0 ? null : pages[Math.Min(index, pages.Count - 1)];
            content.Controls.Remove(page);
            header.Invalidate();
        }

        public void SelectRelative(int delta)
        {
            if (pages.Count == 0) return;
            int index = pages.IndexOf(selected);
            int next = index < 0 ? 0 : (index + delta + pages.Count) % pages.Count;
            SelectedTab = pages[next];
        }

        public void SetTheme(EditorTheme value)
        {
            theme = value;
            BackColor = header.BackColor = value[ThemeColor.Panel];
            content.BackColor = value[ThemeColor.Background];
            ForeColor = header.ForeColor = value[ThemeColor.Foreground];
            foreach (EditorTabPage page in pages)
            { page.BackColor = content.BackColor; page.ForeColor = ForeColor; }
            header.Invalidate();
        }

        private void PageTextChanged(object sender, EventArgs e) { header.Invalidate(); }

        private void ActivateWithMouse(EditorTabPage page)
        {
            if (page == null || !pages.Contains(page)) return;
            SelectedTab = page;
            var handler = MouseSelected;
            if (handler != null) handler(page);
        }

        private void RequestClose(EditorTabPage page)
        {
            var handler = CloseRequested;
            if (handler != null) handler(page);
        }

        private sealed class TabHeader : Control
        {
            private sealed class TabHit
            {
                internal EditorTabPage Page;
                internal Rectangle Bounds, CloseBounds;
            }

            private readonly EditorTabs owner;
            private readonly bool allowClose;
            private readonly ToolTip tooltip = new ToolTip();
            private readonly List<TabHit> hits = new List<TabHit>();
            private Rectangle overflow;
            private Point mouse = new Point(-1, -1);
            private string tip = "";

            public TabHeader(EditorTabs owner, bool allowClose)
            {
                this.owner = owner;
                this.allowClose = allowClose;
                AccessibleRole = AccessibleRole.PageTabList;
                AccessibleName = "Tabs";
                TabStop = true;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) tooltip.Dispose();
                base.Dispose(disposing);
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                Height = EditorChrome.Scale(this, 38);
            }

            protected override void OnDpiChangedAfterParent(EventArgs e)
            {
                base.OnDpiChangedAfterParent(e);
                Height = EditorChrome.Scale(this, 38);
                Invalidate();
            }

            private int Px(int value) { return EditorChrome.Scale(this, value); }

            private void LayoutTabs()
            {
                hits.Clear();
                overflow = Rectangle.Empty;
                if (owner.pages.Count == 0 || Width <= Px(12)) return;
                int pad = Px(6), gap = Px(4), top = Px(4), height = Math.Max(1, Height - top * 2);
                int available = Math.Max(0, Width - pad * 2);
                var widths = owner.pages.Select(page =>
                {
                    int text = TextRenderer.MeasureText(page.Text, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
                    return Math.Max(Px(allowClose ? 96 : 86), Math.Min(Px(230), text + Px(allowClose ? 50 : 28)));
                }).ToArray();
                bool clipped = widths.Sum() + gap * (widths.Length - 1) > available;
                if (clipped)
                {
                    int buttonWidth = Px(32);
                    overflow = new Rectangle(Math.Max(pad, Width - pad - buttonWidth), top, buttonWidth, height);
                    available = Math.Max(0, overflow.Left - pad - gap);
                }
                int selectedIndex = Math.Max(0, owner.pages.IndexOf(owner.selected));
                int start = 0;
                int needed = 0;
                for (int i = 0; i <= selectedIndex; i++) needed += widths[i] + (i == 0 ? 0 : gap);
                while (start < selectedIndex && needed > available)
                { needed -= widths[start] + gap; start++; }
                int x = pad, remaining = available;
                for (int i = start; i < widths.Length && remaining > 0; i++)
                {
                    if (i > start && widths[i] > remaining) break;
                    int width = Math.Min(widths[i], remaining);
                    var bounds = new Rectangle(x, top, width, height);
                    Rectangle close = allowClose && width >= Px(50)
                        ? new Rectangle(bounds.Right - Px(27), bounds.Y + (height - Px(24)) / 2, Px(24), Px(24))
                        : Rectangle.Empty;
                    hits.Add(new TabHit { Page = owner.pages[i], Bounds = bounds, CloseBounds = close });
                    x += width + gap;
                    remaining -= width + gap;
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                EditorTheme theme = owner.theme;
                if (theme == null) return;
                e.Graphics.Clear(theme[ThemeColor.Panel]);
                LayoutTabs();
                foreach (TabHit hit in hits)
                {
                    bool active = hit.Page == owner.selected, hover = hit.Bounds.Contains(mouse);
                    Color fill = active ? EditorChrome.Mix(theme[ThemeColor.Background], theme[ThemeColor.Accent], .15f) :
                        hover ? theme[ThemeColor.Hover] : theme[ThemeColor.InactiveTab];
                    EditorChrome.FillRounded(e.Graphics, hit.Bounds, Px(6), fill);
                    var textBounds = hit.Bounds;
                    textBounds.X += Px(11);
                    textBounds.Width -= Px(22) + (hit.CloseBounds.IsEmpty ? 0 : Px(21));
                    if (textBounds.Width > 0)
                        TextRenderer.DrawText(e.Graphics, hit.Page.Text, Font, textBounds,
                            theme[ThemeColor.Foreground], TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                    if (!hit.CloseBounds.IsEmpty)
                    {
                        if (hit.CloseBounds.Contains(mouse))
                            EditorChrome.FillRounded(e.Graphics, hit.CloseBounds, Px(5), theme[ThemeColor.Hover]);
                        DrawMark(e.Graphics, hit.CloseBounds, true, theme[ThemeColor.Foreground]);
                    }
                }
                if (!overflow.IsEmpty)
                {
                    if (overflow.Contains(mouse)) EditorChrome.FillRounded(e.Graphics, overflow, Px(6), theme[ThemeColor.Hover]);
                    DrawMark(e.Graphics, overflow, false, theme[ThemeColor.Foreground]);
                }
            }

            private void DrawMark(Graphics g, Rectangle bounds, bool cross, Color color)
            {
                float x = bounds.Left + bounds.Width / 2f, y = bounds.Top + bounds.Height / 2f;
                int r = Px(4);
                SmoothingMode old = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var pen = new Pen(color, Math.Max(1.4f, Px(1))))
                {
                    pen.StartCap = pen.EndCap = LineCap.Round;
                    if (cross) { g.DrawLine(pen, x - r, y - r, x + r, y + r); g.DrawLine(pen, x + r, y - r, x - r, y + r); }
                    else g.DrawLines(pen, new[] { new PointF(x - r, y - 2), new PointF(x, y + 2), new PointF(x + r, y - 2) });
                }
                g.SmoothingMode = old;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                mouse = e.Location;
                LayoutTabs();
                TabHit hit = hits.FirstOrDefault(h => h.Bounds.Contains(mouse));
                string next = overflow.Contains(mouse) ? owner.OverflowLabel : hit == null ? "" :
                    hit.CloseBounds.Contains(mouse) ? owner.CloseLabel :
                    string.IsNullOrEmpty(hit.Page.ToolTipText) ? hit.Page.Text : hit.Page.ToolTipText;
                if (next != tip) { tip = next; tooltip.SetToolTip(this, tip); }
                Cursor = hit != null || overflow.Contains(mouse) ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                mouse = new Point(-1, -1);
                tip = "";
                tooltip.SetToolTip(this, "");
                Invalidate();
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                LayoutTabs();
                if (e.Button == MouseButtons.Left && overflow.Contains(e.Location)) { ShowAllTabs(); return; }
                TabHit hit = hits.FirstOrDefault(h => h.Bounds.Contains(e.Location));
                if (hit == null) return;
                if (allowClose && (e.Button == MouseButtons.Middle ||
                    (e.Button == MouseButtons.Left && hit.CloseBounds.Contains(e.Location))))
                {
                    owner.RequestClose(hit.Page);
                }
                else if (e.Button == MouseButtons.Left) owner.ActivateWithMouse(hit.Page);
            }

            protected override bool IsInputKey(Keys keyData)
            {
                Keys key = keyData & Keys.KeyCode;
                return key == Keys.Left || key == Keys.Right || key == Keys.Home || key == Keys.End ||
                    base.IsInputKey(keyData);
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                if (owner.pages.Count > 0)
                {
                    if (e.KeyCode == Keys.Left) owner.SelectRelative(-1);
                    else if (e.KeyCode == Keys.Right) owner.SelectRelative(1);
                    else if (e.KeyCode == Keys.Home) owner.SelectedTab = owner.pages[0];
                    else if (e.KeyCode == Keys.End) owner.SelectedTab = owner.pages[owner.pages.Count - 1];
                    else if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) owner.ActivateWithMouse(owner.selected);
                    else { base.OnKeyDown(e); return; }
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                base.OnKeyDown(e);
            }

            private void ShowAllTabs()
            {
                var menu = new ContextMenuStrip { ShowImageMargin = true };
                foreach (EditorTabPage page in owner.pages)
                {
                    var item = new ToolStripMenuItem(page.Text.Replace("&", "&&"))
                    { Checked = page == owner.selected, ToolTipText = page.ToolTipText ?? "" };
                    item.Click += (sender, args) => owner.ActivateWithMouse(page);
                    menu.Items.Add(item);
                }
                if (owner.StyleMenu != null) owner.StyleMenu(menu);
                menu.Closed += (sender, args) => menu.Dispose();
                menu.Show(this, new Point(overflow.Left, Height));
            }
        }
    }
}
