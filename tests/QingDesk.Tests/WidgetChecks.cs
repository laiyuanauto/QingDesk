using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using QingDesk.Dialogs;
using QingDesk.Models;
using QingDesk.Services;
using QingDesk.Windows;

internal static class WidgetChecks
{
    internal static void Run(string root, Action<bool, string> check)
    {
        var temp = Path.Combine(root, "Temp");
        check(RecentFoldersService.IsSameOrChild(temp, temp)
            && RecentFoldersService.IsSameOrChild(Path.Combine(temp, "logs"), temp)
            && !RecentFoldersService.IsSameOrChild(temp + "Backup", temp),
            "Recent folder exclusions respect directory boundaries");
        bool Local(string path) => RecentFoldersService.IsLocalPath(RecentFoldersService.NormalizeDir(path));
        check(Local(@"\\?\C:\Projects") && !Local(@"\\server\share")
            && !Local("//server/share") && !Local(@"\\?\UNC\server\share") && !Local(@"C:relative"),
            "Recent folders reject network and relative paths before checking existence");
    }

    internal static void View(Action<bool, string> check)
    {
        var config = new AppConfig { WeatherCity = "北京" };
        var recent = new RecentFoldersWidget(config, 0, 0) { AllowClose = true };
        int scans = 0;
        Task<List<RecentFolderItem>> Scan()
        {
            if (++scans == 1) recent.RefreshAsync(Scan).GetAwaiter().GetResult();
            return Task.FromResult<List<RecentFolderItem>>([]);
        }
        recent.RefreshAsync(Scan).GetAwaiter().GetResult();
        check(scans == 1 && recent.FolderList.ItemsSource == null, "Recent scans do not overlap or publish while hidden");
        recent.RefreshAsync(Scan).GetAwaiter().GetResult();
        check(scans == 2, "A completed recent scan releases its guard");
        recent.Close();

        // Complete the newer query inside the older callback, without a dispatcher pump or network.
        var weather = new WeatherWidget(config, 0, 0) { AllowClose = true };
        static WeatherData? NoCache(string city, double lat, double lon) => null;
        bool cancelled = false;
        weather.LoadWeatherAsync((city, _, _, token) =>
        {
            config.WeatherCity = "无锡";
            weather.LoadWeatherAsync((name, _, _, _) => Task.FromResult<WeatherData?>(
                new WeatherData { City = name, TemperatureC = 23, ConditionText = "晴朗" }), NoCache).GetAwaiter().GetResult();
            cancelled = token.IsCancellationRequested;
            return Task.FromResult<WeatherData?>(new WeatherData { City = city, TemperatureC = 11 });
        }, NoCache).GetAwaiter().GetResult();
        check(cancelled && weather.CityText.Text == "无锡" && weather.TempText.Text == "23°",
            "Late weather results cannot replace the selected city");
        config.WeatherLat += 1;
        weather.LoadWeatherAsync((_, _, _, _) => Task.FromResult<WeatherData?>(null), NoCache).GetAwaiter().GetResult();
        check(weather.TempText.Text == "--°" && weather.ConditionText.Text == "离线"
            && weather.GlyphText.Text == "" && weather.RangeText.Text.Contains("--°"),
            "Offline changes clear previous weather even for places sharing a name");
        config.WeatherCity = "苏州";
        weather.LoadWeatherAsync((_, _, _, _) => Task.FromResult<WeatherData?>(null),
            (city, _, _) => new WeatherData { City = city, TemperatureC = 18 }).GetAwaiter().GetResult();
        check(weather.CityText.Text == "苏州" && weather.TempText.Text == "18°",
            "A matching cached reading is retained on network failure");
        config.WeatherCity = "上海";
        weather.LoadWeatherAsync((_, _, _, _) => Task.FromResult<WeatherData?>(null), NoCache).GetAwaiter().GetResult();
        check(weather.CityText.Text == "上海" && weather.TempText.Text == "--°" && weather.ConditionText.Text == "离线",
            "Offline switches never pair a new city with the previous temperature");
        weather.Close();

        var dialog = new CityDialog("北京");
        cancelled = false;
        dialog.DoSearchAsync((query, token) =>
        {
            dialog.QueryBox.Text = "上海";
            dialog.DoSearchAsync((name, _) => Task.FromResult<List<CityCandidate>>([new() { Name = name }]))
                .GetAwaiter().GetResult();
            cancelled = token.IsCancellationRequested;
            return Task.FromResult<List<CityCandidate>>([new() { Name = query }]);
        }).GetAwaiter().GetResult();
        check(cancelled && dialog.ResultList.SelectedItem is CityCandidate { Name: "上海" },
            "Late city search results cannot overwrite a newer selection");
        dialog.QueryBox.Text = "";
        check(!dialog.ConfirmBtn.IsEnabled && dialog.ResultList.Items.Count == 0, "Editing a city clears stale selections");
        dialog.Close();
    }
}
