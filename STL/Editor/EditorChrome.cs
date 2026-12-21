using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace STL.Editor
{
    internal static class EditorChrome
    {
        internal static int Scale(Control control, int logical)
        { return Math.Max(1, (int)Math.Round(logical * control.DeviceDpi / 96.0)); }

        internal static Color Mix(Color a, Color b, float amount)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * amount),
                (int)(a.G + (b.G - a.G) * amount), (int)(a.B + (b.B - a.B) * amount));
        }

        internal static void FillRounded(Graphics graphics, Rectangle rect, int radius, Color color)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            int d = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
            using (var brush = new SolidBrush(color))
            {
                if (d <= 1) { graphics.FillRectangle(brush, rect); return; }
                using (var path = new GraphicsPath())
                {
                    path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
                    path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
                    path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
                    path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
                    path.CloseFigure();
                    SmoothingMode previous = graphics.SmoothingMode;
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.FillPath(brush, path);
                    graphics.SmoothingMode = previous;
                }
            }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        private static int ColorRef(Color color)
        { return color.R | (color.G << 8) | (color.B << 16); }

        // Preserve Windows caption buttons, resizing, snap and system menus.
        // Windows 11 supports exact caption/border colors; older builds may ignore them.
        internal static void ApplyCaption(Form form, EditorTheme theme)
        {
            if (!form.IsHandleCreated || theme == null) return;
            try
            {
                int dark = theme.IsDark ? 1 : 0;
                if (DwmSetWindowAttribute(form.Handle, 20, ref dark, sizeof(int)) != 0)
                    DwmSetWindowAttribute(form.Handle, 19, ref dark, sizeof(int));
                int caption = ColorRef(theme[ThemeColor.Panel]);
                int text = ColorRef(theme[ThemeColor.Foreground]);
                int noBorder = unchecked((int)0xFFFFFFFE);
                int rounded = 2;
                DwmSetWindowAttribute(form.Handle, 35, ref caption, sizeof(int));
                DwmSetWindowAttribute(form.Handle, 36, ref text, sizeof(int));
                DwmSetWindowAttribute(form.Handle, 34, ref noBorder, sizeof(int));
                DwmSetWindowAttribute(form.Handle, 33, ref rounded, sizeof(int));
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }
    }

    // Paint our own button surface, retaining WinForms keyboard and click behavior.
    internal sealed class SmoothButton : Button
    {
        private EditorTheme theme;
        private bool hovered, pressed;

        public SmoothButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void SetTheme(EditorTheme value)
        {
            theme = value;
            BackColor = value[ThemeColor.Panel];
            ForeColor = value[ThemeColor.Foreground];
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hovered = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { pressed = e.Button == MouseButtons.Left; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { pressed = false; Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (theme == null) { base.OnPaint(e); return; }
            Color panel = theme[ThemeColor.Panel], fg = theme[ThemeColor.Foreground];
            e.Graphics.Clear(Parent == null ? panel : Parent.BackColor);
            Color fill = !Enabled ? panel : pressed ? theme[ThemeColor.Selection] :
                hovered || Focused ? theme[ThemeColor.Hover] : theme[ThemeColor.InactiveTab];
            var bounds = Rectangle.Inflate(ClientRectangle, -EditorChrome.Scale(this, 1), -EditorChrome.Scale(this, 1));
            EditorChrome.FillRounded(e.Graphics, bounds, EditorChrome.Scale(this, 6), fill);
            TextRenderer.DrawText(e.Graphics, Text, Font, bounds, Enabled ? fg : EditorChrome.Mix(panel, fg, .48f),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    internal sealed class SmoothStripRenderer : ToolStripProfessionalRenderer
    {
        private readonly EditorTheme theme;
        public SmoothStripRenderer(EditorTheme theme)
        {
            this.theme = theme;
            RoundedEdges = false;
        }

        private Color Panel { get { return theme[ThemeColor.Panel]; } }
        private Color Foreground { get { return theme[ThemeColor.Foreground]; } }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (var brush = new SolidBrush(Panel)) e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        // No native bevel or status-strip outline.
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            using (var brush = new SolidBrush(Panel)) e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        private void RenderItem(ToolStripItemRenderEventArgs e, bool checkedItem = false)
        {
            if (!e.Item.Enabled || (!e.Item.Selected && !e.Item.Pressed && !checkedItem)) return;
            var bounds = new Rectangle(Point.Empty, e.Item.Size);
            bounds.Inflate(-2, -1);
            Color fill = e.Item.Pressed || checkedItem ? theme[ThemeColor.Selection] : theme[ThemeColor.Hover];
            EditorChrome.FillRounded(e.Graphics, bounds, EditorChrome.Scale(e.ToolStrip, 5), fill);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e) { RenderItem(e); }
        protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
        {
            var button = e.Item as ToolStripButton;
            RenderItem(e, button != null && button.Checked);
        }

        protected override void OnRenderOverflowButtonBackground(ToolStripItemRenderEventArgs e)
        {
            var bounds = new Rectangle(Point.Empty, e.Item.Size);
            if (e.Item.Selected || e.Item.Pressed)
                EditorChrome.FillRounded(e.Graphics, Rectangle.Inflate(bounds, -1, -1),
                    EditorChrome.Scale(e.ToolStrip, 5), theme[ThemeColor.Hover]);
            float x = bounds.Width / 2f, y = bounds.Height / 2f;
            int radius = EditorChrome.Scale(e.ToolStrip, 4);
            SmoothingMode previous = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Foreground, 1.5f))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                e.Graphics.DrawLines(pen, new[] { new PointF(x - radius, y - 2), new PointF(x, y + 2), new PointF(x + radius, y - 2) });
            }
            e.Graphics.SmoothingMode = previous;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? e.Item.ForeColor : EditorChrome.Mix(Panel, Foreground, .48f);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item == null || e.Item.Enabled ? Foreground : EditorChrome.Mix(Panel, Foreground, .48f);
            base.OnRenderArrow(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            // Keep menu groups recognizable with a very subtle divider; omit toolbar lines.
            if (!(e.ToolStrip is ToolStripDropDown) || e.Vertical) return;
            using (var pen = new Pen(EditorChrome.Mix(Panel, theme[ThemeColor.Border], .45f)))
                e.Graphics.DrawLine(pen, 8, e.Item.Height / 2, Math.Max(8, e.Item.Width - 8), e.Item.Height / 2);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Rectangle rect = e.ImageRectangle;
            if (rect.Width <= 0 || rect.Height <= 0) return;
            SmoothingMode previous = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Foreground, 1.8f))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                e.Graphics.DrawLines(pen, new[] {
                    new PointF(rect.Left + rect.Width * .22f, rect.Top + rect.Height * .52f),
                    new PointF(rect.Left + rect.Width * .43f, rect.Top + rect.Height * .72f),
                    new PointF(rect.Left + rect.Width * .80f, rect.Top + rect.Height * .30f) });
            }
            e.Graphics.SmoothingMode = previous;
        }
    }
}
