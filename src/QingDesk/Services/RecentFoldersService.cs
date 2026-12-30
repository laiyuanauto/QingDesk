using System.IO;
using QingDesk.Models;
using QingDesk.Native;

namespace QingDesk.Services;

internal static class RecentFoldersService
{
    internal static string DefaultRecentDirectory =>
        Environment.GetFolderPath(Environment.SpecialFolder.Recent);

    internal static Task<List<RecentFolderItem>> ScanAsync()
    {
        // Create and release the shell automation object on the same STA, away from the UI.
        var result = new TaskCompletionSource<List<RecentFolderItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try { result.SetResult(GetRecentFolders(limit: 5)); }
            catch (Exception ex) { result.SetException(ex); }
        }) { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return result.Task;
    }

    internal static List<RecentFolderItem> GetRecentFolders(
        int limit = 6,
        string? recentDir = null,
        Func<string, string?>? resolver = null,
        bool excludeTemp = true)
    {
        recentDir ??= DefaultRecentDirectory;
        if (string.IsNullOrWhiteSpace(recentDir) || !IsLocalPath(NormalizeDir(recentDir)) || !Directory.Exists(recentDir)) return [];

        FileInfo[] links;
        try
        {
            links = new DirectoryInfo(recentDir)
                .EnumerateFiles("*.lnk")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(120)
                .ToArray();
        }
        catch
        {
            return [];
        }

        using var shell = resolver == null ? new DesktopInterop.ShortcutResolver() : null;
        resolver ??= shell!.Resolve;
        var items = new List<RecentFolderItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tempDir = NormalizeDir(Path.GetTempPath());

        foreach (var lnk in links)
        {
            if (items.Count >= limit) break;
            var target = resolver(lnk.FullName);
            if (string.IsNullOrWhiteSpace(target)) continue;

            var normalized = NormalizeDir(target);
            if (!IsLocalPath(normalized) || (excludeTemp && IsSameOrChild(normalized, tempDir))) continue;
            if (!seen.Add(normalized) || !Directory.Exists(normalized)) continue;

            items.Add(CreateItem(normalized, lnk.LastWriteTime));
        }

        return items;
    }

    internal static bool IsLocalPath(string normalized) =>
        Path.IsPathFullyQualified(normalized) && !normalized.StartsWith(@"\\", StringComparison.Ordinal);

    internal static bool IsSameOrChild(string path, string directory) =>
        path.StartsWith(directory, StringComparison.OrdinalIgnoreCase)
        && (path.Length == directory.Length || directory.EndsWith('\\') || path[directory.Length] == '\\');

    internal static RecentFolderItem CreateItem(string dirPath, DateTime lastAccessed)
    {
        var normalized = NormalizeDir(dirPath);
        var trimmed = normalized.TrimEnd('\\');
        string name;
        string parentHint;

        if (trimmed.Length == 2 && trimmed[1] == ':')
        {
            name = trimmed + "\\";
            parentHint = "本地磁盘";
        }
        else
        {
            name = Path.GetFileName(trimmed);
            var parent = Path.GetDirectoryName(trimmed) ?? "";
            parentHint = FormatParentHint(parent);
        }

        return new RecentFolderItem
        {
            FullPath = normalized,
            Name = name,
            ParentHint = parentHint,
            LastAccessed = lastAccessed
        };
    }

    internal static string NormalizeDir(string path)
    {
        var p = path.Trim().Replace('/', '\\');
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p[4..];
        p = p.TrimEnd('\\');
        return p.Length == 2 && p[1] == ':' ? p + "\\" : p;
    }

    private static string FormatParentHint(string parent)
    {
        if (string.IsNullOrWhiteSpace(parent)) return "";
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile) && IsSameOrChild(parent, userProfile))
        {
            var rest = parent[userProfile.Length..].TrimStart('\\');
            return string.IsNullOrEmpty(rest) ? "~" : "~\\" + rest;
        }
        return parent.Length > 28 ? "…" + parent[^26..] : parent;
    }
}
