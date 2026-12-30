using System.IO;
using System.Windows.Media;
using QingDesk.Models;
using QingDesk.Native;

namespace QingDesk.Services;

internal sealed class DesktopScanner : IDisposable
{
    private static readonly HashSet<string> AppExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lnk", ".url", ".exe", ".appref-ms", ".bat", ".cmd", ".msc"
    };

    private static readonly HashSet<string> HiddenExtensionDisplay = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lnk", ".url", ".appref-ms"
    };

    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly string[] _directories;
    private readonly Timer _debounceTimer;
    private readonly Dictionary<string, (DateTime Timestamp, ImageSource? Icon)> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _disposed;
    private bool _refreshPending, _restartWatchers;

    public event Action? Changed;

    public DesktopScanner() : this(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolderOption.DoNotVerify),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolderOption.DoNotVerify)) { }

    internal DesktopScanner(params string[] directories)
    {
        _directories = directories.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _debounceTimer = new Timer(_ => Refresh(), null, Timeout.Infinite, Timeout.Infinite);
        lock (_watchers) AttachMissingWatchers();
    }

    private void AttachMissingWatchers()
    {
        foreach (var directory in _directories)
            if (!_watchers.Any(w => string.Equals(w.Path, directory, StringComparison.OrdinalIgnoreCase)))
                StartWatcher(directory);
        if (_watchers.Count < _directories.Length) _debounceTimer.Change(5000, Timeout.Infinite);
    }

    private void Refresh()
    {
        bool changed;
        lock (_watchers)
        {
            if (_disposed) return;
            if (_restartWatchers)
            {
                StopWatchers();
                _restartWatchers = false;
            }
            var previousCount = _watchers.Count;
            AttachMissingWatchers();
            changed = _refreshPending || previousCount != _watchers.Count;
            _refreshPending = false;
        }
        if (changed && !_disposed) Changed?.Invoke();
    }

    private void StartWatcher(string dir)
    {
        if (!Directory.Exists(dir)) return;
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(dir)
            {
                IncludeSubdirectories = false,
                InternalBufferSize = 32 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
            };
            FileSystemEventHandler onChange = (_, _) => TriggerDebounce();
            RenamedEventHandler onRename = (_, _) => TriggerDebounce();
            watcher.Created += onChange;
            watcher.Deleted += onChange;
            watcher.Changed += onChange;
            watcher.Renamed += onRename;
            watcher.Error += (_, _) => OnWatcherError();
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch
        {
            watcher?.Dispose();
        }
    }

    internal void OnWatcherError() => TriggerDebounce(restart: true);

    private void TriggerDebounce(bool restart = false)
    {
        lock (_watchers)
        {
            if (_disposed) return;
            _refreshPending = true;
            _restartWatchers |= restart;
            _debounceTimer.Change(350, Timeout.Infinite);
        }
    }

    internal List<DesktopItem> Scan(bool loadIcons = true, Func<bool>? shouldAbort = null)
    {
        var userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var publicDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        var items = ScanDirectories(userDesktop, publicDesktop);

        if (loadIcons) PopulateIcons(items, shouldAbort);
        return items;
    }

    internal void SeedIconCache(string fullPath, DateTime timestamp, ImageSource? icon)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || icon == null) return;
        lock (_iconCache)
        {
            _iconCache[fullPath] = (timestamp, icon);
        }
    }

    internal void PopulateIcons(IReadOnlyList<DesktopItem> items, Func<bool>? shouldAbort = null)
    {
        var activePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            if (shouldAbort?.Invoke() == true) return;
            activePaths.Add(item.FullPath);

            (DateTime Timestamp, ImageSource? Icon) cached;
            bool hit;
            lock (_iconCache)
            {
                hit = _iconCache.TryGetValue(item.FullPath, out cached) && cached.Timestamp == item.LastWriteTime;
            }

            if (hit)
            {
                item.Icon = cached.Icon;
            }
            else
            {
                var icon = DesktopInterop.GetShellIcon(item.FullPath, item.Category == DesktopItemCategory.Folder);
                item.Icon = icon;
                if (icon != null)
                {
                    lock (_iconCache)
                    {
                        _iconCache[item.FullPath] = (item.LastWriteTime, icon);
                    }
                }
            }
        }

        if (shouldAbort?.Invoke() == true) return;

        // Prune removed desktop items so long-running sessions don't retain stale icons.
        lock (_iconCache)
        {
            foreach (var key in _iconCache.Keys.Where(k => !activePaths.Contains(k)).ToList())
                _iconCache.Remove(key);
        }
    }

    internal static List<DesktopItem> ScanDirectories(string? userDesktop, string? publicDesktop)
    {
        var result = new List<DesktopItem>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenShortcutNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Collect(string? dir, bool isPublic)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

            try
            {
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    try
                    {
                        if (ShouldIgnore(entry)) continue;
                        if (!seenPaths.Add(entry.FullName)) continue;

                        var isDir = entry is DirectoryInfo;
                        var category = Classify(entry.Name, isDir);
                        var displayName = FormatDisplayName(entry.Name, isDir);

                        // Avoid showing identical executable shortcut twice when present on both User and Public desktop,
                        // while never letting a .url web shortcut shadow a real .lnk/.exe app shortcut.
                        var isRealAppShortcut = category == DesktopItemCategory.App &&
                            !Path.GetExtension(entry.Name).Equals(".url", StringComparison.OrdinalIgnoreCase);
                        if (isRealAppShortcut && isPublic && seenShortcutNames.Contains(displayName))
                            continue;
                        if (isRealAppShortcut && !isPublic)
                            seenShortcutNames.Add(displayName);

                        result.Add(new DesktopItem
                        {
                            FullPath = entry.FullName,
                            DisplayName = displayName,
                            Category = category,
                            IsPublicDesktop = isPublic,
                            LastWriteTime = entry.LastWriteTimeUtc
                        });
                    }
                    catch
                    {
                        // Skip individual inaccessible/transient entries (e.g. OneDrive placeholder/locked file).
                    }
                }
            }
            catch
            {
                // Directory temporarily unavailable (e.g. redirected desktop offline); keep remaining results.
            }
        }

        Collect(userDesktop, isPublic: false);
        Collect(publicDesktop, isPublic: true);

        result.Sort((a, b) =>
        {
            int cat = a.Category.CompareTo(b.Category);
            return cat != 0 ? cat : StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName);
        });
        return result;
    }

    internal static IReadOnlyList<DesktopItem> Filter(
        IReadOnlyList<DesktopItem> source,
        string? query,
        DesktopItemCategory? category)
    {
        var q = query?.Trim() ?? "";
        return source.Where(item =>
            (!category.HasValue || item.Category == category.Value) &&
            (q.Length == 0 || item.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    internal static DesktopItemCategory Classify(string fileName, bool isDirectory)
    {
        if (isDirectory) return DesktopItemCategory.Folder;
        var ext = Path.GetExtension(fileName);
        return AppExtensions.Contains(ext) ? DesktopItemCategory.App : DesktopItemCategory.File;
    }

    internal static string FormatDisplayName(string fileName, bool isDirectory)
    {
        if (isDirectory) return fileName;
        var ext = Path.GetExtension(fileName);
        return HiddenExtensionDisplay.Contains(ext) ? Path.GetFileNameWithoutExtension(fileName) : fileName;
    }

    private static bool ShouldIgnore(FileSystemInfo entry)
    {
        if (entry.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) return true;
        if (entry.Name.StartsWith("~$", StringComparison.Ordinal)) return true;
        var attrs = entry.Attributes;
        return (attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0;
    }

    private void StopWatchers()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
    }

    public void Dispose()
    {
        lock (_watchers)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer.Dispose();
            StopWatchers();
        }
    }
}
