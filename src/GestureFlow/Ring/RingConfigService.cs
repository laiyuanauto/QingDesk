using System.Text.Json;

namespace GestureFlow.App.Ring;

public sealed class RingConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private RingConfig _saved = new();
    private readonly List<string> _stagedFiles = [];
    private string? _replaceBackup;

    public string DataDirectory { get; }
    public string IconsDirectory { get; }
    public string ShortcutsDirectory { get; }
    public string ConfigFilePath { get; }
    public RingConfig Config { get; private set; } = new();

    public RingConfigService(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        IconsDirectory = Path.Combine(DataDirectory, "Icons");
        ShortcutsDirectory = Path.Combine(DataDirectory, "Shortcuts");
        ConfigFilePath = Path.Combine(DataDirectory, "config.json");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(IconsDirectory);
        Directory.CreateDirectory(ShortcutsDirectory);

        Load();
    }

    public void Load()
    {
        _replaceBackup = ConfigFilePath + ".bak";
        _stagedFiles.Clear();
        try
        {
            Config = Read(ConfigFilePath);
        }
        catch (FileNotFoundException)
        {
            Config = TryReadBackup() ?? new RingConfig();
            _saved = Config.Copy();
            Save();
            return;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            _replaceBackup = ConfigFilePath + ".unreadable-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
            try
            {
                File.Copy(ConfigFilePath, _replaceBackup, false);
                _replaceBackup = null;
            }
            catch { /* File.Replace will retry preservation if the original was locked. */ }
            Config = TryReadBackup() ?? new RingConfig();
        }
        _saved = Config.Copy();
    }

    private static RingConfig Read(string path)
    {
        var loaded = JsonSerializer.Deserialize<RingConfig>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidDataException("圆环配置为空");
        NormalizeSlots(loaded);
        return loaded;
    }

    private RingConfig? TryReadBackup()
    {
        try { return Read(ConfigFilePath + ".bak"); }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        { return null; }
    }

    internal void TrackStagedFiles(string iconPath, string? shortcutPath = null)
    {
        _stagedFiles.Add(iconPath);
        if (shortcutPath != null) _stagedFiles.Add(shortcutPath);
    }

    internal void DiscardChanges()
    {
        Config = _saved.Copy();
        // These paths come only from freshly generated files, never from loaded slot data.
        foreach (var path in _stagedFiles)
        {
            try { File.Delete(path); } catch { }
        }
        _stagedFiles.Clear();
    }

    public bool Save()
    {
        var tempPath = ConfigFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        RingConfig? retired = null;
        RingConfig snapshot;
        try
        {
            NormalizeSlots(Config);
            snapshot = Config.Copy();
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, Config, JsonOptions);
                stream.Flush(true);
            }
            if (File.Exists(ConfigFilePath))
            {
                // A damaged primary must never displace the backup we recovered from.
                if (_replaceBackup == ConfigFilePath + ".bak") retired = TryReadBackup();
                File.Replace(tempPath, ConfigFilePath, _replaceBackup);
            }
            else File.Move(tempPath, ConfigFilePath);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { }
            DiscardChanges();
            return false;
        }

        _stagedFiles.Clear();
        _replaceBackup = ConfigFilePath + ".bak";
        if (retired != null) RemoveRetiredAssets(retired);
        _saved = snapshot;
        return true;
    }

    private static bool IsFileName(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path is not "." and not ".." &&
        path.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    public string GetIconFullPath(RingSlotConfig slot) =>
        IsFileName(slot.IconFileName) ? Path.Combine(IconsDirectory, slot.IconFileName) : string.Empty;

    public string ResolveLaunchPath(RingSlotConfig slot)
    {
        if (string.IsNullOrWhiteSpace(slot.LaunchTarget)) return string.Empty;
        if (slot.IsUrl)
            return Uri.TryCreate(slot.LaunchTarget, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
                ? slot.LaunchTarget : string.Empty;
        if (Path.IsPathFullyQualified(slot.LaunchTarget)) return slot.LaunchTarget;
        return IsFileName(slot.LaunchTarget) ? Path.Combine(ShortcutsDirectory, slot.LaunchTarget) : string.Empty;
    }

    private void RemoveRetiredAssets(RingConfig retired)
    {
        // Only release generated files that have aged out of both the primary and its backup.
        try
        {
            if (File.GetAttributes(DataDirectory).HasFlag(FileAttributes.ReparsePoint)) return;
            var kept = Config.Slots.Concat(_saved.Slots)
                .SelectMany(slot => new[] { GetIconFullPath(slot), ResolveLaunchPath(slot) })
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var slot in retired.Slots)
            {
                DeleteGenerated(IconsDirectory, slot.IconFileName, ".png");
                if (!slot.IsUrl) DeleteGenerated(ShortcutsDirectory, slot.LaunchTarget, ".lnk", ".url");
            }

            void DeleteGenerated(string directory, string name, params string[] extensions)
            {
                if (!IsFileName(name) || !extensions.Contains(Path.GetExtension(name))) return;
                var stem = Path.GetFileNameWithoutExtension(name);
                if (stem.Length != 39 || !stem.StartsWith("slot_", StringComparison.Ordinal) ||
                    stem[5] is < '0' or > '7' || stem[6] != '_' || !Guid.TryParseExact(stem[7..], "N", out _)) return;
                var path = Path.Combine(directory, name);
                if (!kept.Contains(path) && !File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                    File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void ClearSlotFiles(RingSlotConfig slot) => slot.Clear();

    private static void NormalizeSlots(RingConfig cfg)
    {
        var map = new Dictionary<int, RingSlotConfig>();
        if (cfg.Slots is not null)
        {
            foreach (var s in cfg.Slots)
            {
                if (s is not null && s.Index is >= 0 and < 8 && !map.ContainsKey(s.Index))
                    map[s.Index] = s;
            }
        }

        var normalized = new List<RingSlotConfig>(8);
        for (var i = 0; i < 8; i++)
        {
            if (map.TryGetValue(i, out var existing))
            {
                existing.Index = i;
                normalized.Add(existing);
            }
            else
            {
                normalized.Add(new RingSlotConfig { Index = i });
            }
        }
        cfg.Slots = normalized;
    }
}
