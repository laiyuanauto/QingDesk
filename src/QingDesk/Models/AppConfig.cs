using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;

namespace QingDesk.Models;

public sealed class WidgetPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public bool Visible { get; set; } = true;
}

public sealed class PinnedAppEntry
{
    public string? BuiltInId { get; set; }
    public string DisplayName { get; set; } = "";
    public string Path { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IconPath { get; set; }

    internal PinnedAppEntry Copy() => (PinnedAppEntry)MemberwiseClone();
}

public sealed class AppConfig
{
    public bool HideDesktopIconsOnStart { get; set; } = true;
    public bool LockWidgets { get; set; } = false;
    public bool ShowIsland { get; set; } = true;
    public bool IslandOnTop { get; set; }
    public bool NotifyAiFinished { get; set; } = true;
    public string WeatherCity { get; set; } = "北京";
    public double WeatherLat { get; set; } = 39.9042;
    public double WeatherLon { get; set; } = 116.4074;
    public Dictionary<string, WidgetPlacement> Widgets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Null triggers one-time seeding of default frequent apps (TIA Portal V21.1, WinCC, Orca, Chrome).
    /// An empty list means the user explicitly removed all pinned apps.
    /// </summary>
    public List<PinnedAppEntry>? PinnedApps { get; set; }

    /// <summary>
    /// True when an existing config file failed to read/parse so automatic startup writes won't clobber user data.
    /// </summary>
    [JsonIgnore]
    internal bool LoadFailed { get; private set; }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static string DefaultConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QingDesk", "config.json");

    internal static AppConfig Load(string? path = null)
    {
        path ??= DefaultConfigPath;
        if (TryLoad(path) is { } current) return current;
        var recovered = TryLoad(path + ".bak") ?? new AppConfig();
        recovered.LoadFailed = File.Exists(path);
        return recovered;
    }

    private static AppConfig? TryLoad(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), JsonOpts);
            cfg?.Sanitize();
            return cfg;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal bool Save(string? path = null, bool forceOverwriteAfterLoadFailure = false)
    {
        if (LoadFailed && !forceOverwriteAfterLoadFailure) return false;

        path ??= DefaultConfigPath;
        string? tmpPath = null;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            tmpPath = Path.Combine(dir ?? ".", $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            using (var output = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, this, JsonOpts);
                output.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
            {
                // The first explicit save after recovery must keep the last readable backup.
                var bakPath = path + (LoadFailed ? ".corrupt" : ".bak");
                if (LoadFailed && File.Exists(bakPath)) bakPath += "." + Guid.NewGuid().ToString("N");
                try
                {
                    File.Replace(tmpPath, path, bakPath, ignoreMetadataErrors: true);
                }
                catch (PlatformNotSupportedException)
                {
                    File.Copy(path, bakPath, overwrite: !LoadFailed);
                    File.Move(tmpPath, path, overwrite: true);
                }
            }
            else
            {
                File.Move(tmpPath, path);
            }

            tmpPath = null;
            LoadFailed = false;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (tmpPath != null)
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    internal bool TrySavePinnedApps(List<PinnedAppEntry> entries, string? path = null)
    {
        var previous = PinnedApps;
        PinnedApps = entries;
        if (Save(path, forceOverwriteAfterLoadFailure: true)) return true;
        PinnedApps = previous;
        return false;
    }

    internal void Sanitize()
    {
        var cleanWidgets = new Dictionary<string, WidgetPlacement>(StringComparer.OrdinalIgnoreCase);
        if (Widgets != null)
        {
            foreach (var (key, value) in Widgets)
            {
                if (!string.IsNullOrWhiteSpace(key) && value != null)
                    cleanWidgets[key] = value;
            }
        }
        Widgets = cleanWidgets;

        if (PinnedApps != null)
        {
            var cleanPinned = new List<PinnedAppEntry>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenBuiltIns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in PinnedApps)
            {
                if (entry == null) continue;
                var rawPath = entry.Path?.Trim() ?? "";
                var builtIn = string.IsNullOrWhiteSpace(entry.BuiltInId) ? null : entry.BuiltInId.Trim();
                if (string.IsNullOrEmpty(rawPath) && builtIn == null) continue;

                if (builtIn != null && seenBuiltIns.Contains(builtIn)) continue;
                string? norm = string.IsNullOrEmpty(rawPath) ? null : NormalizePathKey(rawPath);
                if (norm != null && seenPaths.Contains(norm)) continue;

                if (builtIn != null) seenBuiltIns.Add(builtIn);
                if (norm != null) seenPaths.Add(norm);

                cleanPinned.Add(new PinnedAppEntry
                {
                    BuiltInId = builtIn,
                    DisplayName = entry.DisplayName?.Trim() ?? "",
                    IconPath = string.IsNullOrWhiteSpace(entry.IconPath) ? null : entry.IconPath.Trim(),
                    Path = rawPath
                });
            }
            PinnedApps = cleanPinned;
        }
    }

    private static string NormalizePathKey(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch { return path.TrimEnd('\\', '/'); }
    }

    internal WidgetPlacement GetOrCreatePlacement(string key, double defaultLeft, double defaultTop)
    {
        if (!Widgets.TryGetValue(key, out var p) || p == null)
        {
            p = new WidgetPlacement { Left = defaultLeft, Top = defaultTop, Visible = true };
            Widgets[key] = p;
        }
        return p;
    }

    internal static double SnapToGrid(double value, double grid = 12.0) =>
        Math.Round(value / grid) * grid;

    internal static (double Left, double Top) ClampToWorkArea(double left, double top, double width, double height, Rect workArea, double margin = 12)
    {
        var maxLeft = Math.Max(workArea.Left + margin, workArea.Right - width - margin);
        var maxTop = Math.Max(workArea.Top + margin, workArea.Bottom - height - margin);
        return (
            Math.Clamp(left, workArea.Left + margin, maxLeft),
            Math.Clamp(top, workArea.Top + margin, maxTop)
        );
    }
}
