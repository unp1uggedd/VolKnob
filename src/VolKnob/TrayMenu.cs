using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace VolKnob;

/// <summary>Dark, rounded tray menu in the colours of the VolKnob window.</summary>
internal static class TrayMenu
{
    public static readonly Font NormalFont = new("Segoe UI", 9.75f);
    public static readonly Font BoldFont = new("Segoe UI Semibold", 9.75f);
    public static readonly Image Logo = MakeLogo();

    private static readonly Renderer DarkRenderer = new();

    public static void Style(ToolStrip strip)
    {
        strip.Renderer = DarkRenderer;
        strip.Font = NormalFont;
        strip.BackColor = Theme.Surface;
        strip.ForeColor = Theme.Text;
        strip.Padding = new Padding(4, 6, 4, 6);
        if (strip is ToolStripDropDown dropDown && !dropDown.IsHandleCreated)
            dropDown.HandleCreated += (_, _) => RoundCorners(dropDown.Handle);
        else if (strip.IsHandleCreated) RoundCorners(strip.Handle);

        foreach (ToolStripItem item in strip.Items)
        {
            item.ForeColor = Theme.Text;
            item.Padding = new Padding(4, 5, 4, 5);
            if (item is ToolStripMenuItem { HasDropDownItems: true } parent) Style(parent.DropDown);
        }
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Windows 11 rounded corners and shadow for the menu window (ignored on Windows 10).</summary>
    private static void RoundCorners(IntPtr hwnd)
    {
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, 33, ref round, 4); // DWMWA_WINDOW_CORNER_PREFERENCE
        int border = Theme.Border.R | Theme.Border.G << 8 | Theme.Border.B << 16;
        DwmSetWindowAttribute(hwnd, 34, ref border, 4); // DWMWA_BORDER_COLOR
    }

    private static Image MakeLogo()
    {
        using var icon = new Icon(AppIcon.Large, 32, 32);
        return icon.ToBitmap();
    }

    private sealed class Colors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.Surface;
        public override Color ImageMarginGradientBegin => Theme.Surface;
        public override Color ImageMarginGradientMiddle => Theme.Surface;
        public override Color ImageMarginGradientEnd => Theme.Surface;
        public override Color MenuBorder => Theme.Border;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => Theme.SurfaceHover;
        public override Color SeparatorDark => Theme.Border;
        public override Color SeparatorLight => Theme.Border;
    }

    private sealed class Renderer : ToolStripProfessionalRenderer
    {
        public Renderer() : base(new Colors()) { RoundedEdges = false; }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) =>
            e.Graphics.Clear(Theme.Surface);

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            using var path = Theme.Rounded(r, 6);
            using var brush = new SolidBrush(Theme.Selected);
            g.FillPath(brush, path);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? Theme.Sub : e.Item.Selected ? Color.White : Theme.Text;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item?.Selected == true ? Color.White : Theme.Sub;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, 12, y, e.Item.Width - 12, y);
        }

        /// <summary>Ticked item: small accent box with a white check mark.</summary>
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var box = e.ImageRectangle;
            float size = Math.Min(box.Width, box.Height) - 2;
            var r = new RectangleF(box.X + (box.Width - size) / 2, box.Y + (box.Height - size) / 2, size, size);
            using (var path = Theme.Rounded(r, size * 0.28f))
            using (var brush = new LinearGradientBrush(r, Theme.Accent, Theme.Accent2, 45f))
                g.FillPath(brush, path);
            using var pen = new Pen(Color.White, Math.Max(1.6f, size * 0.12f))
            {
                StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round,
            };
            g.DrawLines(pen, new[]
            {
                new PointF(r.X + size * 0.26f, r.Y + size * 0.52f),
                new PointF(r.X + size * 0.43f, r.Y + size * 0.69f),
                new PointF(r.X + size * 0.75f, r.Y + size * 0.33f),
            });
        }
    }
}
