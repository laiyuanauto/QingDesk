using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QingDesk.Models;
using QingDesk.Services;

namespace QingDesk.Windows;

public partial class HardwareWidget : WidgetWindowBase
{
    private const int Samples = 30;
    private readonly Queue<double> _cpu = new(Samples);
    private readonly SystemUsage _usage = new();
    private readonly TemperatureSensor _sensor = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private long _nextTemperature;
    private Task<TemperatureReading?>? _temperatureRead;
    private int _generation;

    internal HardwareWidget(AppConfig config) : base("hardware", config, 0, 0, transparent: true)
    {
        InitializeComponent();
        RestorePlacement();
        _timer.Tick += (_, _) => Sample();
        IsVisibleChanged += (_, _) =>
        {
            _timer.IsEnabled = IsVisible;
            _generation++;
            _usage.Reset();
            _cpu.Clear();
            if (!IsVisible) return;
            SensorName.Text = "温度";
            TemperatureText.Text = _temperatureRead is { IsCompleted: false } ? "暂不可用" : "检测中";
            Temperature.ToolTip = null;
            RefreshData();
        };
        Closed += (_, _) => _timer.Stop();
    }

    internal override void RestorePlacement()
    {
        var p = Config.Widgets[WidgetKey];
        // A dragged position is always inset from the edges. Keep (0, 0) for automatic layout.
        if (p.Left != 0 || p.Top != 0)
        {
            base.RestorePlacement();
            return;
        }
        var work = SystemParameters.WorkArea;
        SetPosition(work.Right - Width - 28, work.Top + 28);
    }

    internal override void RefreshData()
    {
        _nextTemperature = 0;
        Sample();
    }

    private void Sample()
    {
        if (!IsVisible) return;
        UpdateUsage(_usage.Read());
        // A timeout stops waiting on the UI side. Do not queue a second call behind a blocked provider.
        if (_temperatureRead is not { IsCompleted: false } && Environment.TickCount64 >= _nextTemperature)
            _ = ReadTemperatureAsync();
    }

    private async Task ReadTemperatureAsync()
    {
        var generation = _generation;
        var started = Environment.TickCount64;
        var pending = _temperatureRead = Task.Run(_sensor.Read);
        var reading = await ReadWithinAsync(pending, TimeSpan.FromSeconds(8));
        if (generation != _generation || pending != _temperatureRead || !IsVisible) return;
        _nextTemperature = reading == null ? Environment.TickCount64 + 30000 : started + 5000;
        UpdateTemperature(reading);
    }

    internal static async Task<TemperatureReading?> ReadWithinAsync(Task<TemperatureReading?> pending, TimeSpan timeout)
    {
        try { return await pending.WaitAsync(timeout).ConfigureAwait(false); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex.GetType().Name);
            return null;
        }
    }

    internal void UpdateTemperature(TemperatureReading? reading)
    {
        SensorName.Text = reading?.Label ?? "温度";
        TemperatureText.Text = reading == null ? "暂不可用" : $"{reading.Celsius:0}°C";
        Temperature.ToolTip = reading?.Source ?? "当前没有可读取的温度传感器";
    }

    internal void UpdateUsage(UsageSnapshot usage)
    {
        CpuText.Text = usage.CpuPercent.HasValue ? $"{usage.CpuPercent:0}%" : "—";
        if (usage.CpuPercent is double load)
        {
            if (_cpu.Count == Samples) _cpu.Dequeue();
            _cpu.Enqueue(load);
        }
        else _cpu.Clear();
        DrawCpuHistory();

        const double gib = 1024 * 1024 * 1024;
        var memory = usage.MemoryPercent;
        MemoryText.Text = memory.HasValue ? $"{memory:0}%" : "—";
        MemorySize.Text = memory.HasValue ? $"{usage.UsedBytes / gib:0.0} / {usage.TotalBytes / gib:0.0} GB" : "暂不可用";
        MemoryFill.Width = MemoryTrack.Width * (memory ?? 0) / 100;
    }

    private void DrawCpuHistory()
    {
        CpuMarker.Visibility = _cpu.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_cpu.Count == 0)
        {
            CpuLine.Points = [];
            CpuArea.Points = [];
            return;
        }

        // Populate from the right so no synthetic samples are shown during warm-up.
        var points = new PointCollection(_cpu.Count);
        var index = Samples - _cpu.Count;
        foreach (var value in _cpu)
            points.Add(new Point(3 + index++ * 180.0 / (Samples - 1), 43 - value * .4));
        CpuLine.Points = points;
        Canvas.SetTop(CpuMarker, points[^1].Y - 3);
        CpuArea.Points = new PointCollection(points) { new(183, 43), new(points[0].X, 43) };
    }
}
