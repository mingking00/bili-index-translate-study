using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;
using BiliIndexTranslate.Core.Geometry;
using BiliIndexTranslate.App.Localization;
using BiliIndexTranslate.App.Themes;

namespace BiliIndexTranslate.App.Popup;

internal readonly record struct ScreenSnipCapture(string DataUrl, PxRect ScreenRect);

/// <summary>
/// Full-virtual-screen Per-Monitor-V2 physical-pixel region selector.
/// Freezes the current screen into a RAM bitmap on trigger, lets the user drag a crisp spotlight
/// rectangle across any monitor, encodes the cropped region directly to <c>data:image/png;base64,...</c>
/// in a <see cref="MemoryStream"/>, and immediately disposes all bitmaps (zero disk trace).
/// </summary>
internal static class ScreenSnipOverlay
{
    private const int MinSelectionPx = 14;
    private const int MaxImageEdgePx = 1440;
    private static bool _active;

    public static bool IsActive => _active;

    /// <param name="log">Diagnostics sink; gets one line when the overlay is shown, naming the palette.</param>
    public static ScreenSnipCapture? CaptureInteractive(Action<string>? log = null)
    {
        if (_active) return null;
        _active = true;

        var vs = SystemInformation.VirtualScreen;
        if (vs.Width <= 0 || vs.Height <= 0)
        {
            _active = false;
            return null;
        }

        Bitmap? frozenScreen = null;
        try
        {
            frozenScreen = new Bitmap(vs.Width, vs.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(frozenScreen))
            {
                g.CopyFromScreen(vs.Left, vs.Top, 0, 0, vs.Size, CopyPixelOperation.SourceCopy);
            }

            using var dialog = new SnipForm(frozenScreen, vs, ThemeManager.SystemHighContrast(), log);
            var dr = dialog.ShowDialog();
            if (dr != DialogResult.OK || dialog.SelectedLocalRect is not { } localRect)
                return null;

            var dataUrl = EncodeCroppedPngDataUrl(frozenScreen, localRect);
            var screenRect = new PxRect(
                vs.Left + localRect.Left,
                vs.Top + localRect.Top,
                vs.Left + localRect.Right,
                vs.Top + localRect.Bottom);

            return new ScreenSnipCapture(dataUrl, screenRect);
        }
        finally
        {
            frozenScreen?.Dispose();
            _active = false;
        }
    }

    public static bool TryReadClipboardImageDataUrl(out string dataUrl)
    {
        dataUrl = string.Empty;
        try
        {
            if (!Clipboard.ContainsImage()) return false;
            using var img = Clipboard.GetImage();
            if (img is null || img.Width < 8 || img.Height < 8) return false;
            using var bmp = new Bitmap(img);
            dataUrl = EncodeCroppedPngDataUrl(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
            return dataUrl.Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string EncodeCroppedPngDataUrl(Bitmap source, Rectangle crop)
    {
        var safeCrop = Rectangle.Intersect(crop, new Rectangle(0, 0, source.Width, source.Height));
        if (safeCrop.Width <= 0 || safeCrop.Height <= 0)
            return string.Empty;

        var targetW = safeCrop.Width;
        var targetH = safeCrop.Height;
        var maxEdge = Math.Max(targetW, targetH);
        if (maxEdge > MaxImageEdgePx)
        {
            var scale = (double)MaxImageEdgePx / maxEdge;
            targetW = Math.Max(1, (int)Math.Round(targetW * scale));
            targetH = Math.Max(1, (int)Math.Round(targetH * scale));
        }

        using var cropped = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(cropped))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.DrawImage(source, new Rectangle(0, 0, targetW, targetH), safeCrop, GraphicsUnit.Pixel);
        }

        using var ms = new MemoryStream();
        cropped.Save(ms, ImageFormat.Png);
        return "data:image/png;base64," + Convert.ToBase64String(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private sealed class SnipForm : Form
    {
        private static readonly Color Charcoal = Color.FromArgb(0x23, 0x21, 0x20);
        private static readonly Color Terracotta = Color.FromArgb(0xE0, 0x9A, 0x75);
        private static readonly Color Linen = Color.FromArgb(0xEA, 0xE5, 0xDE);
        private static readonly Color PillBorder = Color.FromArgb(0x5A, 0x53, 0x4C);
        private readonly Bitmap _frozen;
        private Point _start;
        private Point _current;
        private bool _dragging;
        private readonly bool _highContrast;
        private readonly Action<string>? _log;

        public Rectangle? SelectedLocalRect { get; private set; }

        /// <param name="highContrast">Decided once when the overlay is created: system colors instead of the fixed palette.</param>
        public SnipForm(Bitmap frozen, Rectangle virtualScreen, bool highContrast, Action<string>? log)
        {
            _frozen = frozen;
            _highContrast = highContrast;
            _log = log;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = virtualScreen;
            TopMost = true;
            ShowInTaskbar = false;
            KeyPreview = true;
            Cursor = Cursors.Cross;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
            _log?.Invoke(_highContrast ? "snip overlay shown (high contrast)" : "snip overlay shown");
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            _log?.Invoke("snip overlay closed");
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left)
            {
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            _dragging = true;
            _start = e.Location;
            _current = e.Location;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!_dragging) return;
            _current = e.Location;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            _current = e.Location;

            var rect = BuildRect(_start, _current);
            if (rect.Width < MinSelectionPx || rect.Height < MinSelectionPx)
            {
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }

            SelectedLocalRect = rect;
            DialogResult = DialogResult.OK;
            Close();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.DrawImageUnscaled(_frozen, 0, 0);

            using var dimBrush = new SolidBrush(Color.FromArgb(92, _highContrast ? SystemColors.Window : Charcoal));
            if (_dragging)
            {
                var sel = BuildRect(_start, _current);
                using (var region = new Region(new Rectangle(0, 0, Width, Height)))
                {
                    region.Exclude(sel);
                    g.FillRegion(dimBrush, region);
                }

                if (sel.Width > 1 && sel.Height > 1)
                {
                    using var borderPen = _highContrast ? new Pen(SystemColors.Highlight, 3f) : new Pen(Terracotta, 2f);
                    g.DrawRectangle(borderPen, sel.X, sel.Y, sel.Width - 1, sel.Height - 1);

                    var label = Loc.T("Snip_Release", sel.Width, sel.Height);
                    DrawPill(g, label, ClientRectangle, sel.Location);
                }
            }
            else
            {
                g.FillRectangle(dimBrush, 0, 0, Width, Height);
                var primary = RectangleToClient(Screen.PrimaryScreen?.Bounds ?? Bounds);
                DrawPill(g, Loc.T("Snip_Hint"), primary);
            }
        }

        // The idle hint belongs to the primary monitor. While dragging, anchor above the selection instead.
        private void DrawPill(Graphics g, string text, Rectangle area, Point? selection = null)
        {
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak
                | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;
            using var font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            var scale = g.DpiX / 96f;
            var inset = (int)Math.Round(8 * scale);
            var padding = (int)Math.Round(12 * scale);
            var maxWidth = Math.Max(1, area.Width - 2 * (padding + inset));
            var size = TextRenderer.MeasureText(g, text, font, new Size(maxWidth, int.MaxValue), flags);
            var width = size.Width + 2 * padding;
            var height = size.Height + padding;
            var x = selection?.X ?? area.Left + (area.Width - width) / 2;
            var y = selection is Point anchor ? anchor.Y - height - inset : area.Top + (int)Math.Round(28 * scale);
            var box = new Rectangle(
                Math.Max(area.Left + inset, Math.Min(x, area.Right - width - inset)),
                Math.Max(area.Top + inset, Math.Min(y, area.Bottom - height - inset)), width, height);

            if (_highContrast)
            {
                g.FillRectangle(SystemBrushes.Window, box);
                g.DrawRectangle(SystemPens.WindowText, box);
            }
            else
            {
                using var path = new GraphicsPath();
                var radius = height / 2;
                path.AddRoundedRectangle(box, new Size(radius, radius));
                using var background = new SolidBrush(Color.FromArgb(235, Charcoal));
                using var border = new Pen(PillBorder);
                var previous = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillPath(background, path);
                g.DrawPath(border, path);
                g.SmoothingMode = previous;
            }
            TextRenderer.DrawText(g, text, font, box, _highContrast ? SystemColors.WindowText : Linen, flags);
        }

        private static Rectangle BuildRect(Point a, Point b)
        {
            var x = Math.Min(a.X, b.X);
            var y = Math.Min(a.Y, b.Y);
            return new Rectangle(x, y, Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
        }
    }
}
