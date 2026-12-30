using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QingDesk.Models;
using QingDesk.Native;

namespace QingDesk.Services;

internal static class PinnedAppService
{
    private static readonly HashSet<string> DefaultCandidateExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lnk", ".exe"
    };

    private static readonly string[] TiaExcludedKeywords =
    [
        "Help", "帮助", "Doc", "Manual", "Readme", "Update", "Updater", "License", "Admin"
    ];

    private sealed record DefaultAppSpec(
        string BuiltInId,
        string DisplayName,
        string[] ExactDesktopNames,
        Func<DesktopItem, bool> FuzzyDesktopMatch,
        Func<IEnumerable<string>> FallbackPaths);

    private static string ProgramFilesDir =>
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

    private static string ProgramFilesX86Dir =>
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

    private static readonly DefaultAppSpec[] DefaultSpecs =
    [
        new(
            BuiltInId: "tia-v21.1",
            DisplayName: "博图 V21.1",
            ExactDesktopNames: ["TIA Portal V21.1"],
            FuzzyDesktopMatch: IsStrictTiaV211Name,
            FallbackPaths: () =>
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs", "Siemens Automation", "TIA Portal V21.1.lnk"),
                Path.Combine(ProgramFilesDir, "Siemens", "Automation", "Portal V21.1", "Bin", "Siemens.Automation.Portal.exe")
            ]),
        new(
            BuiltInId: "wincc",
            DisplayName: "西门子 WinCC",
            ExactDesktopNames: ["SIMATIC WinCC Explorer", "WinCC Explorer"],
            FuzzyDesktopMatch: item =>
                item.DisplayName.Contains("WinCC Explorer", StringComparison.OrdinalIgnoreCase) &&
                !item.DisplayName.Contains("Help", StringComparison.OrdinalIgnoreCase),
            FallbackPaths: () =>
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs", "Siemens Automation", "SIMATIC", "WINCC", "WinCC Explorer.lnk"),
                Path.Combine(ProgramFilesX86Dir, "Siemens", "WinCC", "bin", "WinCCExplorer.exe"),
                Path.Combine(ProgramFilesDir, "Siemens", "WinCC", "bin", "WinCCExplorer.exe")
            ]),
        new(
            BuiltInId: "orca",
            DisplayName: "Orca",
            ExactDesktopNames: ["Orca"],
            FuzzyDesktopMatch: item => item.DisplayName.Equals("Orca", StringComparison.OrdinalIgnoreCase),
            FallbackPaths: () =>
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "Orca.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "orca", "Orca.exe")
            ]),
        new(
            BuiltInId: "chrome",
            DisplayName: "Chrome",
            ExactDesktopNames: ["Google Chrome", "Chrome"],
            FuzzyDesktopMatch: item =>
                item.DisplayName.Contains("Google Chrome", StringComparison.OrdinalIgnoreCase) &&
                !item.DisplayName.Contains("Remote Desktop", StringComparison.OrdinalIgnoreCase),
            FallbackPaths: () =>
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs", "Google Chrome.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "Google Chrome.lnk"),
                Path.Combine(ProgramFilesDir, "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(ProgramFilesX86Dir, "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe")
            ])
    ];

    internal static bool IsStrictTiaV211Name(DesktopItem item)
    {
        const string prefix = "TIA Portal V21.1";
        if (!item.DisplayName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;

        // Enforce strict version boundary so "V21.10" or "V21.1a" does not match "V21.1".
        if (item.DisplayName.Length > prefix.Length)
        {
            char next = item.DisplayName[prefix.Length];
            if (char.IsLetterOrDigit(next) || next == '.') return false;
        }

        foreach (var excluded in TiaExcludedKeywords)
        {
            if (item.DisplayName.Contains(excluded, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    internal static bool EnsureInitialized(
        AppConfig config,
        IReadOnlyList<DesktopItem> desktopItems,
        Func<string, bool>? pathExists = null,
        Func<string, string?>? shortcutResolver = null)
    {
        if (config.PinnedApps != null) return false;

        var defaults = ResolveDefaultPinnedApps(desktopItems, pathExists, shortcutResolver);
        // If zero defaults were found (e.g. desktop temporarily unavailable on first boot), keep null so next launch retries.
        if (defaults.Count == 0) return false;

        config.PinnedApps = defaults;
        return true;
    }

    internal static List<PinnedAppEntry> ResolveDefaultPinnedApps(
        IReadOnlyList<DesktopItem> desktopItems,
        Func<string, bool>? pathExists = null,
        Func<string, string?>? shortcutResolver = null)
    {
        pathExists ??= PathExistsOnDisk;
        shortcutResolver ??= DesktopInterop.ResolveShortcutTarget;

        var results = new List<PinnedAppEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var spec in DefaultSpecs)
        {
            var resolved = ResolveSingleSpec(spec, desktopItems, pathExists, shortcutResolver);
            if (resolved != null && seen.Add(NormalizePath(resolved)))
            {
                results.Add(new PinnedAppEntry
                {
                    BuiltInId = spec.BuiltInId,
                    DisplayName = spec.DisplayName,
                    Path = resolved
                });
            }
        }

        return results;
    }

    private static string? ResolveSingleSpec(
        DefaultAppSpec spec,
        IReadOnlyList<DesktopItem> desktopItems,
        Func<string, bool> pathExists,
        Func<string, string?> shortcutResolver)
    {
        bool IsValidDesktopCandidate(DesktopItem item) =>
            item.Category == DesktopItemCategory.App &&
            DefaultCandidateExtensions.Contains(Path.GetExtension(item.FullPath)) &&
            IsLaunchablePath(item.FullPath, pathExists, shortcutResolver);

        foreach (var exact in spec.ExactDesktopNames)
        {
            var hit = desktopItems.FirstOrDefault(i =>
                i.DisplayName.Equals(exact, StringComparison.OrdinalIgnoreCase) &&
                IsValidDesktopCandidate(i));
            if (hit != null) return hit.FullPath;
        }

        var fuzzy = desktopItems.FirstOrDefault(i =>
            spec.FuzzyDesktopMatch(i) &&
            IsValidDesktopCandidate(i));
        if (fuzzy != null) return fuzzy.FullPath;

        foreach (var fallback in spec.FallbackPaths())
        {
            if (!string.IsNullOrWhiteSpace(fallback) && IsLaunchablePath(fallback, pathExists, shortcutResolver))
                return fallback;
        }

        return null;
    }

    internal static bool IsLaunchablePath(string path) =>
        IsLaunchablePath(path, PathExistsOnDisk, DesktopInterop.ResolveShortcutTarget);

    private static bool IsLaunchablePath(
        string path,
        Func<string, bool> pathExists,
        Func<string, string?> shortcutResolver)
    {
        if (!pathExists(path)) return false;
        if (!Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return true;

        var target = shortcutResolver(path);
        // Empty target can occur for MSI advertised shortcuts or non-standard shell links; allow them rather than rejecting valid links.
        if (string.IsNullOrWhiteSpace(target)) return true;
        return pathExists(target);
    }

    internal static ImageSource? LoadCustomIcon(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            if (Path.GetExtension(path).Equals(".ico", StringComparison.OrdinalIgnoreCase))
            {
                var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var frame = decoder.Frames.MaxBy(f => f.PixelWidth);
                frame?.Freeze();
                return frame;
            }

            var icon = new BitmapImage();
            icon.BeginInit();
            icon.CacheOption = BitmapCacheOption.OnLoad;
            icon.StreamSource = stream;
            icon.DecodePixelWidth = 96;
            icon.EndInit();
            icon.Freeze();
            return icon;
        }
        catch
        {
            // A deleted, unreadable or damaged picture must never hide its launch target.
            return null;
        }
    }

    internal static List<DockAppItem> BuildDockItems(
        IReadOnlyList<PinnedAppEntry> entries,
        IReadOnlyList<DesktopItem> desktopItems,
        bool loadMissingIcons,
        out Dictionary<string, string> healedPaths,
        Func<string, bool>? pathExists = null,
        Func<string, string?>? shortcutResolver = null)
    {
        pathExists ??= PathExistsOnDisk;
        shortcutResolver ??= DesktopInterop.ResolveShortcutTarget;
        healedPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var desktopIconMap = new Dictionary<string, ImageSource?>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in desktopItems)
            desktopIconMap[NormalizePath(item.FullPath)] = item.Icon;

        var validEntries = new List<(string DisplayName, string FullPath, ImageSource? Icon, bool HasCustomIcon)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (entry == null) continue;
            var effectivePath = entry.Path?.Trim() ?? "";

            // Self-heal built-in frequent apps across machines or shortcut renames while preserving Dock order.
            if (!string.IsNullOrWhiteSpace(entry.BuiltInId) &&
                (string.IsNullOrEmpty(effectivePath) || !IsLaunchablePath(effectivePath, pathExists, shortcutResolver)))
            {
                var spec = DefaultSpecs.FirstOrDefault(s => s.BuiltInId.Equals(entry.BuiltInId, StringComparison.OrdinalIgnoreCase));
                if (spec != null)
                {
                    var recovered = ResolveSingleSpec(spec, desktopItems, pathExists, shortcutResolver);
                    if (!string.IsNullOrWhiteSpace(recovered))
                    {
                        effectivePath = recovered;
                        healedPaths[entry.BuiltInId] = recovered;
                    }
                }
            }

            if (string.IsNullOrEmpty(effectivePath)) continue;
            var normalized = NormalizePath(effectivePath);
            if (!seen.Add(normalized)) continue;
            if (!IsLaunchablePath(effectivePath, pathExists, shortcutResolver)) continue;

            var isDir = Directory.Exists(effectivePath);
            var displayName = string.IsNullOrWhiteSpace(entry.DisplayName)
                ? DesktopScanner.FormatDisplayName(Path.GetFileName(effectivePath.TrimEnd('\\', '/')), isDir)
                : entry.DisplayName.Trim();

            var icon = LoadCustomIcon(entry.IconPath);
            var hasCustomIcon = icon != null;
            if (icon == null) desktopIconMap.TryGetValue(normalized, out icon);
            if (icon == null && loadMissingIcons)
            {
                icon = DesktopInterop.GetShellIcon(effectivePath, isDir);
            }

            validEntries.Add((displayName, effectivePath, icon, hasCustomIcon));
        }

        var result = new List<DockAppItem>(validEntries.Count);
        for (int i = 0; i < validEntries.Count; i++)
        {
            var e = validEntries[i];
            result.Add(new DockAppItem
            {
                DisplayName = e.DisplayName,
                FullPath = e.FullPath,
                Icon = e.Icon,
                HasCustomIcon = e.HasCustomIcon,
                CanMoveLeft = i > 0,
                CanMoveRight = i < validEntries.Count - 1
            });
        }
        return result;
    }

    internal static List<DockAppItem> BuildDockItems(
        IReadOnlyList<PinnedAppEntry> entries,
        IReadOnlyList<DesktopItem> desktopItems,
        bool loadMissingIcons,
        Func<string, bool>? pathExists = null,
        Func<string, string?>? shortcutResolver = null) =>
        BuildDockItems(entries, desktopItems, loadMissingIcons, out _, pathExists, shortcutResolver);

    internal static bool ApplyHealedPaths(AppConfig config, IReadOnlyDictionary<string, string> healedPaths)
    {
        if (config.PinnedApps == null || healedPaths.Count == 0) return false;
        bool changed = false;
        foreach (var entry in config.PinnedApps)
        {
            if (entry != null &&
                !string.IsNullOrWhiteSpace(entry.BuiltInId) &&
                healedPaths.TryGetValue(entry.BuiltInId, out var newPath) &&
                !string.Equals(entry.Path, newPath, StringComparison.OrdinalIgnoreCase))
            {
                entry.Path = newPath;
                changed = true;
            }
        }
        return changed;
    }

    internal static bool IsPinned(AppConfig config, string fullPath)
    {
        if (config.PinnedApps == null || string.IsNullOrWhiteSpace(fullPath)) return false;
        var key = NormalizePath(fullPath);
        return config.PinnedApps.Any(p =>
            p != null && !string.IsNullOrWhiteSpace(p.Path) &&
            NormalizePath(p.Path).Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool Pin(AppConfig config, string displayName, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        config.PinnedApps ??= [];
        if (IsPinned(config, fullPath)) return false;

        config.PinnedApps.Add(new PinnedAppEntry
        {
            DisplayName = string.IsNullOrWhiteSpace(displayName)
                ? DesktopScanner.FormatDisplayName(Path.GetFileName(fullPath.TrimEnd('\\', '/')), Directory.Exists(fullPath))
                : displayName.Trim(),
            Path = fullPath
        });
        return true;
    }

    internal static bool Unpin(AppConfig config, string fullPath)
    {
        if (config.PinnedApps == null || string.IsNullOrWhiteSpace(fullPath)) return false;
        var key = NormalizePath(fullPath);
        var removed = config.PinnedApps.RemoveAll(p =>
            p == null || (!string.IsNullOrWhiteSpace(p.Path) && NormalizePath(p.Path).Equals(key, StringComparison.OrdinalIgnoreCase)));
        return removed > 0;
    }

    internal static bool Move(
        AppConfig config,
        string fullPath,
        int delta,
        Func<string, bool>? pathExists = null,
        Func<string, string?>? shortcutResolver = null)
    {
        if (config.PinnedApps == null || delta == 0 || string.IsNullOrWhiteSpace(fullPath)) return false;
        config.Sanitize();
        pathExists ??= PathExistsOnDisk;
        shortcutResolver ??= DesktopInterop.ResolveShortcutTarget;

        var key = NormalizePath(fullPath);
        var idx = config.PinnedApps.FindIndex(p =>
            !string.IsNullOrWhiteSpace(p.Path) && NormalizePath(p.Path).Equals(key, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return false;

        int step = delta > 0 ? 1 : -1;
        int target = idx + step;
        while (target >= 0 && target < config.PinnedApps.Count)
        {
            var candidate = config.PinnedApps[target];
            if (!string.IsNullOrWhiteSpace(candidate.Path) && IsLaunchablePath(candidate.Path, pathExists, shortcutResolver))
                break;
            target += step;
        }
        if (target < 0 || target >= config.PinnedApps.Count) return false;

        (config.PinnedApps[idx], config.PinnedApps[target]) = (config.PinnedApps[target], config.PinnedApps[idx]);
        return true;
    }

    internal static bool RestoreDefaults(
        AppConfig config,
        IReadOnlyList<DesktopItem> desktopItems,
        Func<string, bool>? pathExists = null,
        Func<string, string?>? shortcutResolver = null)
    {
        var defaults = ResolveDefaultPinnedApps(desktopItems, pathExists, shortcutResolver);
        if (defaults.Count == 0) return false;
        config.PinnedApps = defaults;
        return true;
    }

    internal static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim()).TrimEnd('\\', '/');
        }
        catch
        {
            return path.Trim().TrimEnd('\\', '/');
        }
    }

    private static bool PathExistsOnDisk(string path) =>
        File.Exists(path) || Directory.Exists(path);
}
