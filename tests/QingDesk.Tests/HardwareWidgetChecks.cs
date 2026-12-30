using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using QingDesk.Models;
using QingDesk.Services;
using QingDesk.Windows;

internal static class HardwareWidgetChecks
{
    internal static void View(Action<bool, string> check)
    {
        var config = new AppConfig();
        var card = new HardwareWidget(config) { AllowClose = true };
        check(card.AllowsTransparency && card.Background is SolidColorBrush { Color.A: 0 }
            && WindowChrome.GetWindowChrome(card) == null, "Hardware overlay uses per-pixel transparency without glass chrome");
        var work = SystemParameters.WorkArea;
        var expected = AppConfig.ClampToWorkArea(work.Right - card.Width - 28, work.Top + 28, card.Width, card.Height, work);
        var placement = config.Widgets["hardware"];
        check(placement.Visible && (card.Left, card.Top) == expected,
            "A new hardware widget sits at the upper right of the work area");
        placement.Left = work.Left + 72;
        placement.Top = work.Top + 96;
        card.RestorePlacement();
        check((card.Left, card.Top) == AppConfig.ClampToWorkArea(placement.Left, placement.Top, card.Width, card.Height, work),
            "The hardware card honors a manually saved position");
        placement.Left = placement.Top = 0;
        card.RestorePlacement();
        check((card.Left, card.Top) == expected, "Reset layout restores upper-right anchoring");

        const ulong gib = 1UL << 30;
        card.UpdateUsage(new(null, 24 * gib, 32 * gib));
        check(card.CpuText.Text == "—" && card.CpuLine.Points.Count == 0 && card.MemoryText.Text == "75%"
            && card.MemoryFill.Width == card.MemoryTrack.Width * .75 && card.MemorySize.Text.Contains("32"),
            "Memory shows immediately without inventing a CPU baseline");
        var pending = new TaskCompletionSource<TemperatureReading?>();
        var timeout = HardwareWidget.ReadWithinAsync(pending.Task, TimeSpan.Zero).GetAwaiter().GetResult();
        check(timeout == null && !pending.Task.IsCompleted, "A blocked sensor times out without starting another read");
        pending.SetResult(new("CPU 温度", 56, "CPU Package"));
        card.UpdateTemperature(timeout);
        check(card.TemperatureText.Text == "暂不可用" && card.MemoryText.Text == "75%",
            "Missing sensors do not obscure usage readings");
        card.UpdateTemperature(new("系统热区", 28, "Windows · TZ00"));
        check(card.SensorName.Text == "系统热区" && card.TemperatureText.Text == "28°C"
            && (string)card.Temperature.ToolTip == "Windows · TZ00", "Thermal zones never appear as CPU core temperatures");
        card.UpdateUsage(new(100, 32 * gib, 32 * gib));
        check(card.CpuLine.Points.Count == 1 && card.CpuLine.Points[0].Y == 3 && card.MemoryFill.Width == card.MemoryTrack.Width,
            "A single CPU reading draws only the current sample and full memory fits the track");
        foreach (var percent in new[] { 8, 12, 9, 17, 26, 21, 28, 62, 32, 23, 16, 18, 10, 15, 16,
                     13, 27, 34, 21, 18, 31, 30, 55, 78, 40, 27, 14, 18, 13, 24 })
            card.UpdateUsage(new(percent, 19 * gib, 32 * gib));
        card.RefreshData();
        check(card.CpuLine.Points.Count == 30 && card.CpuLine.Points[0].X == 3 && card.CpuLine.Points[^1].X == 183
            && card.CpuText.Text == "24%" && card.TemperatureText.Text == "28°C",
            "The CPU graph keeps 30 readings and hidden refresh does not start sampling");

        var view = (FrameworkElement)card.Content;
        var size = new Size(card.Width, card.Height);
        view.Measure(size);
        view.Arrange(new Rect(size));
        view.UpdateLayout();
        check(view.DesiredSize.Width <= size.Width && view.DesiredSize.Height <= size.Height
            && card.Temperature.ActualWidth > 0 && card.MemorySize.ActualHeight > 0,
            "Hardware labels and readings fit the desktop card");
        var image = new RenderTargetBitmap((int)size.Width * 2, (int)size.Height * 2, 192, 192, PixelFormats.Pbgra32);
        image.Render(view);
        var pixel = new byte[4];
        byte AlphaAt(int x, int y)
        {
            image.CopyPixels(new Int32Rect(x * 2, y * 2, 1, 1), pixel, 4, 0);
            return pixel[3];
        }
        check(AlphaAt(0, 0) == 0 && AlphaAt(156, 6) == 0 && AlphaAt(96, 110) == 0 && AlphaAt(140, 155) > 200,
            "Hardware card leaves the wallpaper fully visible around its text and meters");
        if (Environment.GetEnvironmentVariable("QINGDESK_TEST_RENDER") is string dir && Directory.Exists(dir))
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var stream = File.Create(Path.Combine(dir, "hardware.png"))) encoder.Save(stream);

            var backgrounds = new DrawingVisual();
            using (var dc = backgrounds.RenderOpen())
            {
                foreach (var (left, color) in new[] { (0d, Color.FromRgb(40, 59, 86)), (size.Width, Color.FromRgb(231, 237, 245)) })
                {
                    var bounds = new Rect(new Point(left, 0), size);
                    dc.DrawRectangle(new SolidColorBrush(color), null, bounds);
                    dc.DrawImage(image, bounds);
                }
            }
            var preview = new RenderTargetBitmap(image.PixelWidth * 2, image.PixelHeight, 192, 192, PixelFormats.Pbgra32);
            preview.Render(backgrounds);
            var comparison = new PngBitmapEncoder();
            comparison.Frames.Add(BitmapFrame.Create(preview));
            using var output = File.Create(Path.Combine(dir, "hardware-comparison.png"));
            comparison.Save(output);
        }
        card.UpdateUsage(default);
        check(card.CpuLine.Points.Count == 0 && card.MemoryFill.Width == 0 && card.MemoryText.Text == "—",
            "Unavailable usage counters clear the previous sample");
        card.Close();
    }
}
