using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;
using Color = System.Drawing.Color;
using Pen = System.Drawing.Pen;
using DrawingPixelFormat = System.Drawing.Imaging.PixelFormat;
using DrawingFontStyle = System.Drawing.FontStyle;

namespace GestureFlow.App;

internal sealed class TrailOverlay : Forms.Form
{
    private const uint UlwAlpha = 0x00000002;
    private const byte AcSrcOver = 0x00;
    private const byte AcSrcAlpha = 0x01;

    private StrokePoint[] _points = [];
    private string _label = "";
    private bool _success = true;
    private readonly Forms.Timer _hideTimer = new() { Interval = 1000 };

    private readonly Bitmap _measureBitmap = new(1, 1, DrawingPixelFormat.Format32bppPArgb);
    private readonly Graphics _measureGraphics;
    private readonly SolidBrush _badgeBackground = new(Color.FromArgb(238, 22, 30, 40));
    private readonly Pen _badgeBorder = new(Color.FromArgb(170, 54, 72, 92), 1f);
    private readonly SolidBrush _badgeForeground = new(Color.FromArgb(255, 235, 241, 246));

    private Font? _cachedFont;
    private float _cachedFontDpiScale;
    private Pen? _haloSuccessPen, _haloWarnPen, _lineSuccessPen, _lineWarnPen;
    private float _cachedPenDpiScale;

    private nint _memDc, _dibBitmap, _oldBitmap;
    private Bitmap? _surfaceBitmap;
    private Graphics? _surfaceGraphics;
    private int _surfaceWidth, _surfaceHeight;

    public TrailOverlay()
    {
        FormBorderStyle = Forms.FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        AutoScaleMode = Forms.AutoScaleMode.None;
        StartPosition = Forms.FormStartPosition.Manual;
        Bounds = new Rectangle(0, 0, 1, 1);
        _measureGraphics = Graphics.FromImage(_measureBitmap);
        _measureGraphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        _hideTimer.Tick += (_, _) => HideOverlay();
    }

    protected override bool ShowWithoutActivation => true;

    protected override Forms.CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            cp.ExStyle |= 0x00000020 | 0x00080000 | 0x08000000 | 0x00000080;
            return cp;
        }
    }

    protected override void OnPaintBackground(Forms.PaintEventArgs e) { }
    protected override void OnPaint(Forms.PaintEventArgs e) { }

    public void Draw(StrokePoint[] points) => ShowStroke(points, "松开右键执行 · Esc 取消", true);

    public void Finish(StrokePoint[] points, string label, bool success)
    {
        // A fast release may arrive before WPF dispatched the first preview.
        ShowStroke(points, label, success);
        if (!IsDisposed && Visible) _hideTimer.Start();
    }

    private void ShowStroke(StrokePoint[] points, string label, bool success)
    {
        if (points.Length < 2 || IsDisposed) return;
        _hideTimer.Stop();
        _points = points;
        _label = label;
        _success = success;
        if (!RenderLayered()) return;
        if (!Visible)
        {
            // Show() can re-apply the WinForms Bounds; push the layered content again afterwards.
            Show();
            RenderLayered();
        }
    }

    public new void Hide() => HideOverlay();

    private void HideOverlay()
    {
        _hideTimer.Stop();
        if (Visible) base.Hide();
        _points = [];
        // Keep a small reusable buffer; free large multi-monitor buffers when idle.
        if (_surfaceWidth * _surfaceHeight > 640 * 640) ReleaseSurface();
    }

    internal bool RenderLayered()
    {
        if (_points.Length < 2 || IsDisposed) return false;

        var endPt = new NativeMethods.POINT { X = (int)Math.Round(_points[^1].X), Y = (int)Math.Round(_points[^1].Y) };
        var dpiScale = (float)Math.Clamp(WindowInspection.GetDpiScale(0, endPt), 1.0, 3.5);
        EnsureDrawingResources(dpiScale);

        var textSize = _measureGraphics.MeasureString(_label, _cachedFont!);
        var padX = 12f * dpiScale;
        var padY = 8f * dpiScale;
        var badgeW = (int)Math.Ceiling(textSize.Width + padX * 2);
        var badgeH = (int)Math.Ceiling(textSize.Height + padY * 2);

        var monitor = Forms.Screen.FromPoint(new System.Drawing.Point(endPt.X, endPt.Y)).Bounds;
        var margin = (int)Math.Ceiling(8 * dpiScale);
        var badgeX = Math.Clamp((int)Math.Round(_points[^1].X + 20 * dpiScale), monitor.Left + margin, Math.Max(monitor.Left + margin, monitor.Right - badgeW - margin));
        var badgeY = Math.Clamp((int)Math.Round(_points[^1].Y + 22 * dpiScale), monitor.Top + margin, Math.Max(monitor.Top + margin, monitor.Bottom - badgeH - margin));

        double minX = _points[0].X, maxX = _points[0].X, minY = _points[0].Y, maxY = _points[0].Y;
        for (var i = 1; i < _points.Length; i++)
        {
            var p = _points[i];
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }

        var strokePad = (int)Math.Ceiling(14 * dpiScale);
        var left = Math.Min((int)Math.Floor(minX) - strokePad, badgeX - 4);
        var top = Math.Min((int)Math.Floor(minY) - strokePad, badgeY - 4);
        var right = Math.Max((int)Math.Ceiling(maxX) + strokePad, badgeX + badgeW + 4);
        var bottom = Math.Max((int)Math.Ceiling(maxY) + strokePad, badgeY + badgeH + 4);

        var virtualScreen = Forms.SystemInformation.VirtualScreen;
        left = Math.Max(left, virtualScreen.Left);
        top = Math.Max(top, virtualScreen.Top);
        right = Math.Min(right, virtualScreen.Right);
        bottom = Math.Min(bottom, virtualScreen.Bottom);

        var width = right - left;
        var height = bottom - top;
        if (width <= 0 || height <= 0) return false;

        if (!EnsureSurface(width, height)) return false;

        var g = _surfaceGraphics!;
        g.ResetTransform();
        g.SetClip(new Rectangle(0, 0, width, height));
        g.Clear(Color.Transparent);

        var mapped = new PointF[_points.Length];
        for (var i = 0; i < _points.Length; i++)
            mapped[i] = new PointF((float)(_points[i].X - left), (float)(_points[i].Y - top));

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.DrawLines(_success ? _haloSuccessPen! : _haloWarnPen!, mapped);
        g.DrawLines(_success ? _lineSuccessPen! : _lineWarnPen!, mapped);

        var bx = badgeX - left;
        var by = badgeY - top;
        g.FillRectangle(_badgeBackground, bx, by, badgeW, badgeH);
        g.DrawRectangle(_badgeBorder, bx, by, badgeW - 1, badgeH - 1);
        g.DrawString(_label, _cachedFont!, _badgeForeground, bx + padX, by + padY);
        g.Flush(FlushIntention.Flush);

        var handle = Handle;
        var screenDc = NativeMethods.GetDC(0);
        try
        {
            var dstPos = new NativeMethods.POINT { X = left, Y = top };
            var size = new NativeMethods.SIZE { Width = width, Height = height };
            var srcPos = new NativeMethods.POINT { X = 0, Y = 0 };
            var blend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AcSrcAlpha
            };
            return NativeMethods.UpdateLayeredWindow(handle, screenDc, ref dstPos, ref size, _memDc, ref srcPos, 0, ref blend, UlwAlpha);
        }
        finally
        {
            if (screenDc != 0) NativeMethods.ReleaseDC(0, screenDc);
        }
    }

    private void EnsureDrawingResources(float dpiScale)
    {
        if (_cachedFont is null || Math.Abs(_cachedFontDpiScale - dpiScale) > 0.02f)
        {
            _cachedFont?.Dispose();
            _cachedFont = new Font("Microsoft YaHei UI", 14.5f * dpiScale, DrawingFontStyle.Regular, GraphicsUnit.Pixel);
            _cachedFontDpiScale = dpiScale;
        }
        if (_haloSuccessPen is null || Math.Abs(_cachedPenDpiScale - dpiScale) > 0.02f)
        {
            _haloSuccessPen?.Dispose();
            _haloWarnPen?.Dispose();
            _lineSuccessPen?.Dispose();
            _lineWarnPen?.Dispose();
            _haloSuccessPen = new Pen(Color.FromArgb(92, 56, 186, 168), 9f * dpiScale) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            _haloWarnPen = new Pen(Color.FromArgb(92, 214, 146, 78), 9f * dpiScale) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            _lineSuccessPen = new Pen(Color.FromArgb(248, 83, 224, 195), 3f * dpiScale) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            _lineWarnPen = new Pen(Color.FromArgb(248, 245, 178, 109), 3f * dpiScale) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            _cachedPenDpiScale = dpiScale;
        }
    }

    private bool EnsureSurface(int requiredWidth, int requiredHeight)
    {
        if (_memDc != 0 && _dibBitmap != 0 && requiredWidth <= _surfaceWidth && requiredHeight <= _surfaceHeight)
            return true;

        var allocW = Math.Max(256, ((requiredWidth + 127) / 128) * 128);
        var allocH = Math.Max(256, ((requiredHeight + 127) / 128) * 128);
        ReleaseSurface();

        var dc = NativeMethods.CreateCompatibleDC(0);
        if (dc == 0) return false;

        var bmi = new NativeMethods.BITMAPINFO
        {
            Header = new NativeMethods.BITMAPINFOHEADER
            {
                Size = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                Width = allocW,
                Height = -allocH, // Top-down DIB matches System.Drawing.Bitmap positive stride.
                Planes = 1,
                BitCount = 32,
                Compression = 0
            }
        };

        var dib = NativeMethods.CreateDIBSection(dc, ref bmi, 0, out var bits, 0, 0);
        if (dib == 0 || bits == 0)
        {
            if (dib != 0) NativeMethods.DeleteObject(dib);
            NativeMethods.DeleteDC(dc);
            return false;
        }

        _memDc = dc;
        _dibBitmap = dib;
        _oldBitmap = NativeMethods.SelectObject(dc, dib);
        _surfaceBitmap = new Bitmap(allocW, allocH, allocW * 4, DrawingPixelFormat.Format32bppPArgb, bits);
        _surfaceGraphics = Graphics.FromImage(_surfaceBitmap);
        _surfaceWidth = allocW;
        _surfaceHeight = allocH;
        return true;
    }

    private void ReleaseSurface()
    {
        _surfaceGraphics?.Dispose();
        _surfaceGraphics = null;
        _surfaceBitmap?.Dispose();
        _surfaceBitmap = null;
        if (_memDc != 0 && _oldBitmap != 0) NativeMethods.SelectObject(_memDc, _oldBitmap);
        _oldBitmap = 0;
        if (_dibBitmap != 0) NativeMethods.DeleteObject(_dibBitmap);
        _dibBitmap = 0;
        if (_memDc != 0) NativeMethods.DeleteDC(_memDc);
        _memDc = 0;
        _surfaceWidth = 0;
        _surfaceHeight = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hideTimer.Dispose();
            ReleaseSurface();
            _measureGraphics.Dispose();
            _measureBitmap.Dispose();
            _badgeBackground.Dispose();
            _badgeBorder.Dispose();
            _badgeForeground.Dispose();
            _cachedFont?.Dispose();
            _haloSuccessPen?.Dispose();
            _haloWarnPen?.Dispose();
            _lineSuccessPen?.Dispose();
            _lineWarnPen?.Dispose();
        }
        base.Dispose(disposing);
    }
}
