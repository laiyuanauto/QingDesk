using System.Text.Json;
using System.Text.Json.Serialization;

namespace GestureFlow.Core;

public sealed class SettingsStore(string path)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    public string FilePath { get; } = path;
    public string? LoadWarning { get; private set; }
    private string? _replaceBackup = path + ".bak";

    public AppSettings Load()
    {
        LoadWarning = null;
        _replaceBackup = FilePath + ".bak";
        try
        {
            var loaded = Read(FilePath);
            if (EnsureDefaultRingRule(loaded))
            {
                try { Save(loaded); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            if (ex is FileNotFoundException or DirectoryNotFoundException && !File.Exists(FilePath + ".bak"))
                return AppSettings.CreateDefault();

            // Reopening the same corrupt file should not generate a new copy on every startup.
            string preservation;
            try
            {
                var recoveryPath = FilePath + ".unreadable-" + File.GetLastWriteTimeUtc(FilePath).Ticks;
                File.Copy(FilePath, recoveryPath, overwrite: false);
                _replaceBackup = null;
                preservation = "原文件保存在 " + recoveryPath;
            }
            catch (Exception copyEx) when (copyEx is IOException or UnauthorizedAccessException)
            {
                // Preserve a locked original atomically when the next save succeeds.
                _replaceBackup = FilePath + ".unreadable-" + Guid.NewGuid().ToString("N");
                preservation = "未改动原配置。";
            }
            try
            {
                var backup = Read(FilePath + ".bak");
                EnsureDefaultRingRule(backup);
                LoadWarning = "配置无法读取，已从备份恢复。" + preservation;
                return backup;
            }
            catch (Exception backupEx) when (backupEx is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            {
                LoadWarning = "配置无法读取，已载入默认配置并暂停识别。" + preservation;
                var defaults = AppSettings.CreateDefault();
                defaults.Enabled = false;
                return defaults;
            }
        }
    }

    private static bool EnsureDefaultRingRule(AppSettings settings)
    {
        if (settings.RingDefaultInitialized) return false;
        settings.RingDefaultInitialized = true;
        if (settings.Rules.Any(r => r.Kind == ActionKind.RingLauncher) || settings.Rules.Count >= 200)
            return true;

        var circlePoints = Shapes.Preset("圆");
        var hasConflictingCircle = settings.Rules.Any(r => r.Enabled && GestureRecognizer.Similarity(r.Points, circlePoints) >= 0.88);
        if (!hasConflictingCircle)
        {
            settings.Rules.Insert(0, new GestureRule
            {
                Name = "圆环快捷面板",
                Kind = ActionKind.RingLauncher,
                Target = AppSettings.BuiltinRingTarget,
                Points = circlePoints
            });
        }
        return true;
    }

    private static AppSettings Read(string path)
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? throw new InvalidDataException("配置为空");
        Validate(settings);
        return settings;
    }

    public static void Validate(AppSettings settings)
    {
        if (settings.Version != 1 || settings.Rules is null || settings.Rules.Count > 200 || !double.IsFinite(settings.Threshold) || settings.Threshold is < 0.65 or > 0.98 || !double.IsFinite(settings.MinimumLength) || settings.MinimumLength is < 20 or > 300)
            throw new InvalidDataException("配置格式或识别参数无效");
        settings.ExcludedProcesses ??= [];
        if (settings.ExcludedProcesses.Count > 500)
            throw new InvalidDataException("排除程序数量超出上限");
        settings.ExcludedProcesses = settings.ExcludedProcesses
            .Select(AppSettings.NormalizeProcessName)
            .Where(name => name is not null)
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (settings.Rules.Select(r => r?.Id).Distinct().Count() != settings.Rules.Count) throw new InvalidDataException("手势 ID 重复");
        foreach (var rule in settings.Rules)
        {
            if (rule is null || string.IsNullOrWhiteSpace(rule.Name) || !Enum.IsDefined(rule.Kind) || rule.Points is null || rule.Points.Count is < 2 or > 10000 || GestureRecognizer.Normalize(rule.Points).Length == 0)
                throw new InvalidDataException("手势规则无效");
            if (AppSettings.GetBuiltinTarget(rule.Kind) is string builtin)
            {
                rule.Target = builtin;
            }
            else if (string.IsNullOrWhiteSpace(rule.Target))
            {
                throw new InvalidDataException("手势规则无效");
            }
        }
    }

    public void Save(AppSettings settings)
    {
        Validate(settings);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, settings, Options);
                stream.Flush(true);
            }
            if (File.Exists(FilePath)) File.Replace(temporary, FilePath, _replaceBackup);
            else File.Move(temporary, FilePath);
            _replaceBackup = FilePath + ".bak";
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
