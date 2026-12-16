using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;
using System.Windows.Media.Imaging;
using BiliIndexTranslate.Core.Geometry;
using BiliIndexTranslate.Core.Vision;
using BiliIndexTranslate.App.Localization;
using BiliIndexTranslate.App.Themes;

namespace BiliIndexTranslate.App.Popup;

internal readonly record struct ScreenSnipCapture(string DataUrl, PxRect ScreenRect)
{
    public BitmapSource? DecodeThumbnail()
    {
        const string prefix = "data:image/png;base64,";
        if (!DataUrl.StartsWith(prefix, StringComparison.Ordinal)) return null;
        try
        {
            using var stream = new MemoryStream(Convert.FromBase64String(DataUrl[prefix.Length..]), writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            if (ScreenRect.Width > 880) image.DecodePixelWidth = 880;
            else if (ScreenRect.Height > 360) image.DecodePixelHeight = 360;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is FormatException or IOException or NotSupportedException or ArgumentException)
        {
            // A preview failure should not prevent OCR or translation.
            return null;
        }
    }
}

internal sealed record ScreenSnipSelection(IReadOnlyList<ScreenSnipCapture> Captures, bool Spatial);

/// <summary>
/// Full-virtual-screen Per-Monitor-V2 physical-pixel region selector.
/// Freezes the current screen into a RAM bitmap on trigger, lets the user drag a crisp spotlight
/// rectangle across any monitor, encodes the cropped region directly to <c>data:image/png;base64,...</c>
/// in a <see cref="MemoryStream"/>, and immediately disposes all bitmaps (zero disk trace).
/// </summary>
internal static class ScreenSnipOverlay
{
    private const int MaxImageEdgePx = 1440;
    private static bool _active;

    public static bool IsActive => _active;

    /// <param name="log">Diagnostics sink; gets one line when the overlay is shown, naming the palette.</param>
    public static ScreenSnipSelection? CaptureInteractive(Action<string>? log = null, bool allowMultiple = false)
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

            using var dialog = new SnipForm(frozenScreen, vs, ThemeManager.SystemHighContrast(), log, allowMultiple);
            if (dialog.ShowDialog() != DialogResult.OK || dialog.Batch.Regions.Count == 0) return null;

            // The background never changes. Defer PNG encoding until commit so undo and Esc discard only rectangles.
            var captures = new List<ScreenSnipCapture>(dialog.Batch.Regions.Count);
            foreach (var local in dialog.Batch.Regions)
            {
                var crop = new Rectangle(local.Left, local.Top, local.Width, local.Height);
                captures.Add(new ScreenSnipCapture(EncodeCroppedPngDataUrl(frozenScreen, crop), local.Offset(vs.Left, vs.Top)));
            }
            return new ScreenSnipSelection(captures, dialog.Spatial);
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

        private readonly bool _allowMultiple;
        public SnipPinBatch Batch { get; } = new();
        public bool Spatial { get; private set; }
        private bool Adding => _allowMultiple && (ModifierKeys & Keys.Control) != 0;

        /// <param name="highContrast">Decided once when the overlay is created: system colors instead of the fixed palette.</param>
        public SnipForm(Bitmap frozen, Rectangle virtualScreen, bool highContrast, Action<string>? log, bool allowMultiple)
        {
            _frozen = frozen;
            _allowMultiple = allowMultiple;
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

        protected override void WndProc(ref Message m)
        {
            const int WmActivateApp = 0x001C;
            base.WndProc(ref m);
            if (m.Msg == WmActivateApp && m.WParam == IntPtr.Zero && Visible && DialogResult == DialogResult.None)
                Finish(false);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            _log?.Invoke("snip overlay closed");
        }

        private void Finish(bool commit)
        {
            _dragging = false;
            DialogResult = commit ? DialogResult.OK : DialogResult.Cancel;
            Close();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            var key = keyData & Keys.KeyCode;
            if (key == Keys.Escape) { Finish(false); return true; }
            if (Batch.Regions.Count > 0)
            {
                if (key == Keys.Enter) { Finish(true); return true; }
                if (key == Keys.Back || keyData == (Keys.Control | Keys.Z))
                {
                    Batch.Undo();
                    Spatial = Batch.Regions.Count > 0;
                    Invalidate();
                    return true;
                }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (_dragging && e.KeyCode == Keys.ControlKey) Invalidate();
            base.OnKeyDown(e);
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            if (_dragging && e.KeyCode == Keys.ControlKey) Invalidate();
            base.OnKeyUp(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left)
            {
                Finish(e.Button == MouseButtons.Right && Batch.Regions.Count > 0);
                return;
            }
            if (Batch.Regions.Count >= SpatialSnipLayout.MaxRegions) return;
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
            if (!_dragging || e.Button != MouseButtons.Left) return;
            _dragging = false;
            var rect = Rectangle.Intersect(ClientRectangle, BuildRect(_start, e.Location));
            if (!Batch.TryAdd(new PxRect(rect.Left, rect.Top, rect.Right, rect.Bottom)))
            {
                if (!Spatial && !Adding) Finish(false);
                else Invalidate();
                return;
            }
            if (!Adding) { Finish(true); return; }
            Spatial = true;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.DrawImageUnscaled(_frozen, 0, 0);
            var sel = _dragging ? Rectangle.Intersect(ClientRectangle, BuildRect(_start, _current)) : Rectangle.Empty;
            using var dimBrush = new SolidBrush(Color.FromArgb(92, _highContrast ? SystemColors.Window : Charcoal));
            using var dim = new Region(ClientRectangle);
            if (_dragging) dim.Exclude(sel);
            foreach (var r in Batch.Regions) dim.Exclude(new Rectangle(r.Left, r.Top, r.Width, r.Height));
            g.FillRegion(dimBrush, dim);

            using var pen = _highContrast ? new Pen(SystemColors.Highlight, 3f) : new Pen(Terracotta, 2f);
            using var tagBrush = new SolidBrush(pen.Color);
            for (var i = 0; i < Batch.Regions.Count; i++)
            {
                var r = Batch.Regions[i];
                g.DrawRectangle(pen, r.Left, r.Top, r.Width - 1, r.Height - 1);
                var label = $"#{i + 1}";
                var size = TextRenderer.MeasureText(g, label, Font);
                var tag = new Rectangle(r.Left, r.Top, size.Width + 6, size.Height + 4);
                tag.Offset(Math.Min(0, ClientRectangle.Right - tag.Right), Math.Min(0, ClientRectangle.Bottom - tag.Bottom));
                g.FillRectangle(tagBrush, tag);
                TextRenderer.DrawText(g, label, Font, tag, _highContrast ? SystemColors.HighlightText : Charcoal,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            if (sel.Width > 1 && sel.Height > 1)
            {
                g.DrawRectangle(pen, sel.X, sel.Y, sel.Width - 1, sel.Height - 1);
                var label = Loc.T(Adding ? "Snip_Add" : "Snip_Release", sel.Width, sel.Height);
                DrawPill(g, label, ClientRectangle, sel.Location);
            }
            if (!_dragging || Spatial)
            {
                var primary = RectangleToClient(Screen.PrimaryScreen?.Bounds ?? Bounds);
                var hint = Batch.Regions.Count switch
                {
                    0 when !_allowMultiple => Loc.T("Snip_OcrHint"),
                    0 => Loc.T("Snip_Hint", SpatialSnipLayout.MaxRegions),
                    SpatialSnipLayout.MaxRegions => Loc.T("Snip_FullHint", SpatialSnipLayout.MaxRegions),
                    var count => Loc.T("Snip_MultiHint", count, SpatialSnipLayout.MaxRegions),
                };
                DrawPill(g, hint, primary);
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
