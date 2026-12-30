using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using QingDesk.Models;

namespace QingDesk.Services;

internal static class WeatherService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    private static string CachePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QingDesk", "weather_cache.json");

    internal static WeatherData? LoadCache(string city, double lat, double lon)
    {
        try
        {
            if (!File.Exists(CachePath)) return null;
            var cached = JsonSerializer.Deserialize<WeatherData>(File.ReadAllText(CachePath));
            return cached != null && string.Equals(cached.City, city, StringComparison.OrdinalIgnoreCase)
                && cached.Latitude == lat && cached.Longitude == lon
                ? cached
                : null;
        }
        catch
        {
            return null;
        }
    }

    internal static async Task<WeatherData?> FetchAsync(string city, double lat, double lon, CancellationToken ct = default)
    {
        try
        {
            var url = string.Create(CultureInfo.InvariantCulture,
                $"https://api.open-meteo.com/v1/forecast?latitude={lat:F4}&longitude={lon:F4}&current=temperature_2m,apparent_temperature,is_day,weather_code&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1");
            using var stream = await Http.GetStreamAsync(url, ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

            var current = doc.RootElement.GetProperty("current");
            var daily = doc.RootElement.GetProperty("daily");

            var temp = current.GetProperty("temperature_2m").GetDouble();
            var apparent = current.GetProperty("apparent_temperature").GetDouble();
            var isDay = current.GetProperty("is_day").GetInt32() != 0;
            var code = current.GetProperty("weather_code").GetInt32();
            var high = daily.GetProperty("temperature_2m_max")[0].GetDouble();
            var low = daily.GetProperty("temperature_2m_min")[0].GetDouble();
            var (text, glyph) = DescribeWmoCode(code, isDay);

            var data = new WeatherData
            {
                City = city,
                Latitude = lat,
                Longitude = lon,
                TemperatureC = temp,
                ApparentTempC = apparent,
                HighTempC = high,
                LowTempC = low,
                WeatherCode = code,
                IsDay = isDay,
                ConditionText = text,
                Glyph = glyph,
                UpdatedAt = DateTime.Now
            };

            if (ct.IsCancellationRequested) return null;
            SaveCache(data);
            return data;
        }
        catch
        {
            return null;
        }
    }

    internal static async Task<List<CityCandidate>> SearchCitiesAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        try
        {
            var url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(query.Trim())}&count=6&language=zh&format=json";
            using var stream = await Http.GetStreamAsync(url, ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("results", out var results)) return [];

            var list = new List<CityCandidate>();
            foreach (var item in results.EnumerateArray())
            {
                list.Add(new CityCandidate
                {
                    Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    Admin = item.TryGetProperty("admin1", out var a) ? a.GetString() ?? "" : "",
                    Country = item.TryGetProperty("country", out var c) ? c.GetString() ?? "" : "",
                    Latitude = item.GetProperty("latitude").GetDouble(),
                    Longitude = item.GetProperty("longitude").GetDouble()
                });
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    internal static (string Text, string Glyph) DescribeWmoCode(int code, bool isDay) => code switch
    {
        0 => ("晴朗", isDay ? "☀" : "☾"),
        1 => ("大部晴朗", isDay ? "🌤" : "☾"),
        2 => ("多云", isDay ? "⛅" : "☁"),
        3 => ("阴", "☁"),
        45 or 48 => ("雾", "🌫"),
        51 or 53 or 55 => ("毛毛雨", "🌦"),
        56 or 57 => ("冻雨", "🌧"),
        61 => ("小雨", "🌦"),
        63 => ("中雨", "🌧"),
        65 => ("大雨", "🌧"),
        66 or 67 => ("冻雨", "🌧"),
        71 or 73 or 75 or 77 => ("降雪", "❄"),
        80 or 81 or 82 => ("阵雨", "🌦"),
        85 or 86 => ("阵雪", "❄"),
        95 or 96 or 99 => ("雷阵雨", "⛈"),
        _ => ("多云", "☁")
    };

    private static void SaveCache(WeatherData data)
    {
        try
        {
            var dir = Path.GetDirectoryName(CachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(data));
        }
        catch
        {
            // Cache write failures are non-fatal.
        }
    }
}
