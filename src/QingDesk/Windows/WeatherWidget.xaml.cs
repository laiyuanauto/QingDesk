using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QingDesk.Models;
using QingDesk.Services;

namespace QingDesk.Windows;

public partial class WeatherWidget : WidgetWindowBase
{
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _request;
    private (string City, double Lat, double Lon)? _location;
    public event Action? ChangeCityRequested;

    public WeatherWidget(AppConfig config, double defaultLeft, double defaultTop)
        : base("weather", config, defaultLeft, defaultTop)
    {
        InitializeComponent();
        CityText.Text = config.WeatherCity;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        _timer.Tick += (_, _) => RefreshData();
        IsVisibleChanged += (_, _) =>
        {
            _timer.IsEnabled = IsVisible;
            if (IsVisible) RefreshData();
            else _request?.Cancel();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            _request?.Cancel();
        };
    }

    protected override void AddCustomContextMenuItems(ContextMenu menu)
    {
        var cityItem = new MenuItem { Header = "切换城市..." };
        cityItem.Click += (_, _) => ChangeCityRequested?.Invoke();
        menu.Items.Add(cityItem);
    }

    internal override void RefreshData()
    {
        if (IsVisible) _ = LoadWeatherAsync(WeatherService.FetchAsync, WeatherService.LoadCache);
    }

    internal async Task LoadWeatherAsync(
        Func<string, double, double, CancellationToken, Task<WeatherData?>> fetch,
        Func<string, double, double, WeatherData?> loadCache)
    {
        _request?.Cancel();
        using var request = new CancellationTokenSource();
        _request = request;
        try
        {
            var location = (City: Config.WeatherCity, Lat: Config.WeatherLat, Lon: Config.WeatherLon);
            if (_location != location)
            {
                _location = location;
                CityText.Text = location.City;
                TempText.Text = "--°";
                GlyphText.Text = "";
                RangeText.Text = "最高 --°  最低 --°";
                if (loadCache(location.City, location.Lat, location.Lon) is { } cached) ApplyWeather(cached);
            }
            if (TempText.Text == "--°") ConditionText.Text = "获取中...";

            var data = await fetch(location.City, location.Lat, location.Lon, request.Token);
            if (request.IsCancellationRequested || _request != request) return;
            if (data != null) ApplyWeather(data);
            else if (TempText.Text == "--°") ConditionText.Text = "离线";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (_request == request) _request = null; }
    }

    private void ApplyWeather(WeatherData data)
    {
        CityText.Text = data.City;
        TempText.Text = $"{Math.Round(data.TemperatureC):0}°";
        GlyphText.Text = data.Glyph;
        GlyphText.Foreground = GetGlyphBrush(data.WeatherCode, data.IsDay);
        ConditionText.Text = data.ConditionText;
        RangeText.Text = $"最高 {Math.Round(data.HighTempC):0}°  最低 {Math.Round(data.LowTempC):0}°";
    }

    private static Brush GetGlyphBrush(int code, bool isDay) => code switch
    {
        0 or 1 => isDay ? new SolidColorBrush(Color.FromRgb(235, 140, 0)) : new SolidColorBrush(Color.FromRgb(88, 86, 214)),
        2 or 3 => new SolidColorBrush(Color.FromRgb(90, 120, 155)),
        >= 51 and <= 67 or >= 80 and <= 82 => new SolidColorBrush(Color.FromRgb(0, 122, 255)),
        >= 71 and <= 77 or 85 or 86 => new SolidColorBrush(Color.FromRgb(64, 156, 255)),
        >= 95 => new SolidColorBrush(Color.FromRgb(110, 82, 210)),
        _ => new SolidColorBrush(Color.FromRgb(110, 122, 136))
    };

    private void CityButton_Click(object sender, RoutedEventArgs e) => ChangeCityRequested?.Invoke();
}
