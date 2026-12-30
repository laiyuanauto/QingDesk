using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace QingDesk.Services;

internal static class CodexQuota
{
    internal static IReadOnlyList<QuotaReading> Read(DateTimeOffset now) =>
        Read(now, Path.GetDirectoryName(ConversationService.DefaultCodexDbPath)!);

    internal static IReadOnlyList<QuotaReading> Read(DateTimeOffset now, string home)
    {
        var root = Path.Combine(home, "sessions") + Path.DirectorySeparatorChar;
        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\") || !Directory.Exists(root)) return [];

        var latest = now.AddHours(-24);
        var readings = new List<QuotaReading>(2);
        var tail = new byte[64 * 1024];
        foreach (var path in RecentRollouts(home, root, now))
        {
            try
            {
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                var file = new FileInfo(path);
                if (!file.Extension.Equals(".jsonl", StringComparison.OrdinalIgnoreCase) ||
                    !WithinSessions(file, root)) continue;

                using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                stream.Position = Math.Max(0, stream.Length - tail.Length);
                var bytes = tail.AsMemory(0, stream.ReadAtLeast(tail, tail.Length, throwOnEndOfStream: false));
                while (!bytes.IsEmpty)
                {
                    int end = bytes.Span.IndexOf((byte)'\n');
                    var line = end < 0 ? bytes : bytes[..end];
                    bytes = end < 0 ? default : bytes[(end + 1)..];
                    if (line.Span[..Math.Min(256, line.Length)].IndexOf("\"token_count\""u8) >= 0)
                        ReadEvent(line, now, ref latest, readings);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return readings;
    }

    private static bool WithinSessions(FileSystemInfo item, string root)
    {
        if (!item.FullName.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
        for (var path = item; path != null && path.FullName.Length >= root.Length - 1;
             path = path is FileInfo file ? file.Directory : ((DirectoryInfo)path).Parent)
            if (!path.Exists || (path.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    private static HashSet<string> RecentRollouts(string home, string root, DateTimeOffset now)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var db = Path.Combine(home, "state_5.sqlite");
        if (File.Exists(db))
        {
            // A resumed thread keeps its original rollout date, possibly months ago.
            try
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = db, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
                }.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT rollout_path FROM threads ORDER BY updated_at DESC LIMIT 8";
                using var rows = command.ExecuteReader();
                while (rows.Read())
                    if (!rows.IsDBNull(0)) paths.Add(ConversationService.NormalizeWindowsPath(rows.GetString(0)));
            }
            catch (Exception) { /* The index is optional and may be locked or from a different version. */ }
        }

        var dates = new[] { now.Date, now.Date.AddDays(-1), now.UtcDateTime.Date, now.UtcDateTime.Date.AddDays(-1) };
        foreach (var day in dates.Distinct())
        {
            var date = day.ToString("yyyy'/'MM'/'dd", CultureInfo.InvariantCulture);
            var directory = new DirectoryInfo(Path.Combine(root, date));
            try
            {
                if (!WithinSessions(directory, root)) continue;
                var newest = new PriorityQueue<string, DateTime>(4);
                foreach (var file in directory.EnumerateFiles("*.jsonl"))
                {
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (newest.Count < 4) newest.Enqueue(file.FullName, file.LastWriteTimeUtc);
                    else newest.EnqueueDequeue(file.FullName, file.LastWriteTimeUtc);
                }
                foreach (var file in newest.UnorderedItems) paths.Add(file.Element);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return paths;
    }

    private static void ReadEvent(ReadOnlyMemory<byte> line, DateTimeOffset now, ref DateTimeOffset latest, List<QuotaReading> readings)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var item = doc.RootElement;
            if (item.GetProperty("type").GetString() != "event_msg" ||
                !item.GetProperty("timestamp").TryGetDateTimeOffset(out var at) || at <= latest || at > now.AddMinutes(1)) return;
            var payload = item.GetProperty("payload");
            if (payload.GetProperty("type").GetString() != "token_count" ||
                !payload.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object ||
                limits.GetProperty("limit_id").GetString() != "codex") return;

            // Keep both windows from one event. A new account may have a weekly window only.
            latest = at;
            readings.Clear();
            AddWindow(limits, "primary", readings, at, now);
            AddWindow(limits, "secondary", readings, at, now);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { }
    }

    private static void AddWindow(JsonElement limits, string key, List<QuotaReading> result, DateTimeOffset at, DateTimeOffset now)
    {
        if (!limits.TryGetProperty(key, out var window) || window.ValueKind != JsonValueKind.Object ||
            !window.TryGetProperty("window_minutes", out var duration) || duration.ValueKind != JsonValueKind.Number ||
            !duration.TryGetInt32(out int minutes) || minutes is not (300 or 10080) || result.Any(x => x.Minutes == minutes) ||
            !window.TryGetProperty("used_percent", out var usage) || usage.ValueKind != JsonValueKind.Number ||
            !usage.TryGetDouble(out double used) || used is < 0 or > 100 ||
            !window.TryGetProperty("resets_at", out var reset) || reset.ValueKind != JsonValueKind.Number ||
            !reset.TryGetInt64(out long seconds) || seconds <= now.ToUnixTimeSeconds() ||
            seconds <= at.ToUnixTimeSeconds() || seconds > at.ToUnixTimeSeconds() + 8 * 86400) return;

        var reading = new QuotaReading("Codex", minutes, used, at, DateTimeOffset.FromUnixTimeSeconds(seconds));
        if (reading.IsCurrent(now)) result.Add(reading);
    }
}
