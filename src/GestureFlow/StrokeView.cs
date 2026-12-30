using System.Globalization;

namespace GestureFlow.App;

public sealed class StrokeView : FrameworkElement
{
    private static readonly SolidColorBrush DotBrush = CreateFrozenBrush(44, 59, 76);
    private static readonly SolidColorBrush HintBrush = CreateFrozenBrush(136, 157, 179);
    private static readonly SolidColorBrush StrokeBrush = CreateFrozenBrush(102, 226, 195);
    private static readonly SolidColorBrush OriginFillBrush = CreateFrozenBrush(17, 30, 39);
    private static readonly Pen InteractivePen = CreateFrozenPen(StrokeBrush, 3.5);
    private static readonly Pen StaticPen = CreateFrozenPen(StrokeBrush, 2.6);
    private static readonly Typeface HintTypeface = new("Microsoft YaHei UI");

    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(nameof(Points), typeof(IReadOnlyList<StrokePoint>), typeof(StrokeView), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public IReadOnlyList<StrokePoint>? Points { get => (IReadOnlyList<StrokePoint>?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
    public bool Interactive { get; set; }
    public event Action<List<StrokePoint>>? StrokeCompleted;
    private List<StrokePoint> _drawing = [];
    private bool _captured;
    private MouseButton _button;
    public StrokeView() { Focusable = true; ClipToBounds = true; }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Pen CreateFrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        return pen;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (Interactive)
        {
            for (double x = 18; x < ActualWidth; x += 24)
                for (double y = 18; y < ActualHeight; y += 24) dc.DrawEllipse(DotBrush, null, new Point(x, y), 0.8, 0.8);
        }
        var source = _captured ? _drawing : Points;
        if (source is null || source.Count < 2)
        {
            if (Interactive)
            {
                var text = new FormattedText("按住鼠标，画一个手势", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, HintTypeface, 14, HintBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(text, new Point(Math.Max(8, (ActualWidth - text.Width) / 2), ActualHeight / 2 - 10));
            }
            return;
        }
        Point[] mapped;
        if (_captured) mapped = source.Select(p => new Point(p.X, p.Y)).ToArray();
        else
        {
            var minX = source.Min(p => p.X); var minY = source.Min(p => p.Y);
            var w = source.Max(p => p.X) - minX; var h = source.Max(p => p.Y) - minY;
            var scale = Math.Min(Math.Max(1, ActualWidth - 48) / Math.Max(1, w), Math.Max(1, ActualHeight - 48) / Math.Max(1, h));
            mapped = source.Select(p => new Point((p.X - minX) * scale + (ActualWidth - w * scale) / 2, (p.Y - minY) * scale + (ActualHeight - h * scale) / 2)).ToArray();
        }
        var pen = Interactive ? InteractivePen : StaticPen;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open()) { ctx.BeginFigure(mapped[0], false, false); ctx.PolyLineTo(mapped.Skip(1).ToArray(), true, false); }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
        dc.DrawEllipse(OriginFillBrush, pen, mapped[0], 4, 4);

        var prior = mapped[0];
        for (var i = mapped.Length - 2; i >= 0; i--)
        {
            if ((mapped[i] - mapped[^1]).Length > 8)
            {
                prior = mapped[i];
                break;
            }
        }
        var direction = mapped[^1] - prior;
        if (direction.Length > 0.1)
        {
            direction.Normalize();
            var side = new Vector(-direction.Y, direction.X);
            dc.DrawLine(pen, mapped[^1], mapped[^1] - direction * 10 + side * 5);
            dc.DrawLine(pen, mapped[^1], mapped[^1] - direction * 10 - side * 5);
        }
    }
    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (!Interactive || e.ChangedButton is not (MouseButton.Left or MouseButton.Right)) return;
        Focus(); _button = e.ChangedButton; _captured = true;
        var p = e.GetPosition(this); _drawing = [new(p.X, p.Y)];
        CaptureMouse(); InvalidateVisual(); e.Handled = true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_captured) return;
        var p = e.GetPosition(this);
        var point = new StrokePoint(Math.Clamp(p.X, 0, ActualWidth), Math.Clamp(p.Y, 0, ActualHeight));
        if (_drawing.Count < 10000 && _drawing[^1].DistanceTo(point) >= 2) { _drawing.Add(point); InvalidateVisual(); }
    }
    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (!_captured || e.ChangedButton != _button) return;
        _captured = false;
        var p = e.GetPosition(this); _drawing.Add(new(Math.Clamp(p.X, 0, ActualWidth), Math.Clamp(p.Y, 0, ActualHeight)));
        Points = _drawing.ToArray(); ReleaseMouseCapture(); InvalidateVisual();
        StrokeCompleted?.Invoke([.. _drawing]); e.Handled = true;
    }
    protected override void OnLostMouseCapture(MouseEventArgs e) { _captured = false; InvalidateVisual(); base.OnLostMouseCapture(e); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.Key == Key.Escape) { _captured = false; ReleaseMouseCapture(); InvalidateVisual(); e.Handled = true; } }
}
