using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QingDesk.Models;

namespace QingDesk.Services;

internal static class ConversationService
{
    internal static string DefaultAntigravityDbPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity", "conversation_summaries.db");

    internal static string DefaultCodexDbPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "state_5.sqlite");

    internal static List<ConversationItem> GetAntigravityRecent(int limit = 5, string? dbPath = null, bool includeUntitled = false)
    {
        dbPath ??= DefaultAntigravityDbPath;
        if (!File.Exists(dbPath)) return [];

        try
        {
            using var conn = OpenReadOnly(dbPath);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT conversation_id, title, workspace_uris, last_modified_time, status, not_fully_idle
                FROM conversation_summaries
                WHERE COALESCE(parent_conversation_id, '') = ''
                  AND COALESCE(killed, 0) = 0
                  AND COALESCE(source, '') <> 'CORTEX_TRAJECTORY_SOURCE_CLI'
                  AND ($includeUntitled OR TRIM(COALESCE(title, '')) <> '')
                ORDER BY CASE WHEN $includeUntitled AND (not_fully_idle = 1 OR status = 'CASCADE_RUN_STATUS_RUNNING') THEN 0 ELSE 1 END,
                         last_modified_time DESC
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$limit", limit);
            cmd.Parameters.AddWithValue("$includeUntitled", includeUntitled);

            var list = new List<ConversationItem>();
            var now = DateTimeOffset.Now;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetString(0);
                var title = CleanTitle(reader.IsDBNull(1) ? "" : reader.GetString(1));
                var wsJson = reader.IsDBNull(2) ? "" : reader.GetString(2);
                var modifiedRaw = reader.IsDBNull(3) ? "" : reader.GetValue(3)?.ToString() ?? "";
                var status = reader.IsDBNull(4) ? "" : reader.GetString(4);
                var notIdle = !reader.IsDBNull(5) && IsTruthy(reader.GetValue(5));

                var (wsName, wsPath) = ParseWorkspaceUriJson(wsJson);
                var updatedAt = ParseIsoTimestamp(modifiedRaw);

                list.Add(new ConversationItem
                {
                    Id = id,
                    Title = title.Length == 0 ? "反重力任务" : title,
                    WorkspaceName = wsName,
                    WorkspacePath = wsPath,
                    UpdatedAt = updatedAt,
                    IsRunning = notIdle || status.Equals("CASCADE_RUN_STATUS_RUNNING", StringComparison.OrdinalIgnoreCase),
                    IsIdle = !notIdle && status.Equals("CASCADE_RUN_STATUS_IDLE", StringComparison.OrdinalIgnoreCase),
                    RelativeTime = FormatRelativeTime(updatedAt, now)
                });
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    internal static List<ConversationItem> GetCodexRecent(int limit = 5, string? dbPath = null)
    {
        dbPath ??= DefaultCodexDbPath;
        if (!File.Exists(dbPath)) return [];

        try
        {
            using var conn = OpenReadOnly(dbPath);
            var columns = ReadTableColumns(conn, "threads");
            if (columns.Count == 0) return [];

            // Schema-adaptive SQL so Codex desktop upgrades adding/removing optional columns won't break reads.
            var titleExprParts = new List<string>();
            if (columns.Contains("name")) titleExprParts.Add("NULLIF(TRIM(name), '')");
            if (columns.Contains("title")) titleExprParts.Add("NULLIF(TRIM(title), '')");
            if (columns.Contains("first_user_message")) titleExprParts.Add("NULLIF(TRIM(first_user_message), '')");
            if (columns.Contains("preview")) titleExprParts.Add("NULLIF(TRIM(preview), '')");
            if (titleExprParts.Count == 0) return [];

            var titleExpr = $"COALESCE({string.Join(", ", titleExprParts)}, '')";
            var tsExpr = columns.Contains("recency_at") ? "COALESCE(recency_at, updated_at)" : "updated_at";
            var archivedCond = columns.Contains("archived") ? "COALESCE(archived, 0) = 0" : "1=1";
            var sourceCond = columns.Contains("source") ? "COALESCE(source, '') NOT LIKE '{\"subagent\":%'" : "1=1";

            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT id, {titleExpr} AS display_title, cwd, {tsExpr} AS ts
                FROM threads
                WHERE {archivedCond}
                  AND {sourceCond}
                  AND TRIM({titleExpr}) <> ''
                ORDER BY {tsExpr} DESC
                LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$limit", limit);

            var list = new List<ConversationItem>();
            var now = DateTimeOffset.Now;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetString(0);
                var title = CleanTitle(reader.IsDBNull(1) ? "" : reader.GetString(1));
                var cwdRaw = reader.IsDBNull(2) ? "" : reader.GetString(2);
                var tsVal = reader.IsDBNull(3) ? 0L : Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture);

                var wsPath = NormalizeWindowsPath(cwdRaw);
                var wsName = ExtractLeafName(wsPath);
                var updatedAt = ParseUnixTimestamp(tsVal);

                list.Add(new ConversationItem
                {
                    Id = id,
                    Title = title,
                    WorkspaceName = wsName,
                    WorkspacePath = wsPath,
                    UpdatedAt = updatedAt,
                    IsRunning = false,
                    RelativeTime = FormatRelativeTime(updatedAt, now)
                });
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    private static SqliteConnection OpenReadOnly(string path)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 2
        }.ToString();
        var conn = new SqliteConnection(cs);
        conn.Open();
        return conn;
    }

    private static HashSet<string> ReadTableColumns(SqliteConnection conn, string tableName)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName})";
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetString(1));
        return set;
    }

    internal static (string Name, string? Path) ParseWorkspaceUriJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return ("", null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return ("", null);

            var first = doc.RootElement[0].GetString();
            if (string.IsNullOrWhiteSpace(first)) return ("", null);

            var unescaped = Uri.UnescapeDataString(first);
            if (unescaped.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                unescaped = unescaped[8..];
            var winPath = NormalizeWindowsPath(unescaped);
            return (ExtractLeafName(winPath), winPath);
        }
        catch
        {
            return ("", null);
        }
    }

    internal static string NormalizeWindowsPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var p = raw.Trim();
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p[4..];
        p = p.Replace('/', '\\').TrimEnd('\\');
        return p.Length == 2 && p[1] == ':' ? p + "\\" : p;
    }

    internal static string ExtractLeafName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var trimmed = path.TrimEnd('\\', '/');
        if (trimmed.Length == 2 && trimmed[1] == ':') return trimmed;
        var leaf = Path.GetFileName(trimmed);
        // Hide raw UUID temp folders created by scheduled/ephemeral Codex sessions.
        return Guid.TryParse(leaf, out _) ? "" : leaf;
    }

    internal static string CleanTitle(string raw)
    {
        var cleaned = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (cleaned.Contains("  ", StringComparison.Ordinal))
            cleaned = cleaned.Replace("  ", " ", StringComparison.Ordinal);
        return cleaned;
    }

    internal static DateTimeOffset ParseIsoTimestamp(string raw)
    {
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return dto.ToLocalTime();
        return DateTimeOffset.MinValue;
    }

    internal static DateTimeOffset ParseUnixTimestamp(long unix)
    {
        if (unix <= 0) return DateTimeOffset.MinValue;
        // Handle both seconds and milliseconds defensively.
        return unix > 1_000_000_000_000L
            ? DateTimeOffset.FromUnixTimeMilliseconds(unix).ToLocalTime()
            : DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime();
    }

    internal static string FormatRelativeTime(DateTimeOffset time, DateTimeOffset now)
    {
        if (time == DateTimeOffset.MinValue) return "";
        var diff = now - time;
        if (diff.TotalMinutes < 1) return "刚刚";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}分钟前";
        if (diff.TotalHours < 24 && time.Date == now.Date) return $"{(int)diff.TotalHours}小时前";
        if (time.Date == now.Date.AddDays(-1)) return $"昨天 {time:HH:mm}";
        return time.Year == now.Year ? time.ToString("M/d", CultureInfo.InvariantCulture) : time.ToString("yyyy/M/d", CultureInfo.InvariantCulture);
    }

    private static bool IsTruthy(object val) => val switch
    {
        bool b => b,
        long l => l != 0,
        int i => i != 0,
        string s => s.Equals("1", StringComparison.Ordinal) || s.Equals("true", StringComparison.OrdinalIgnoreCase),
        _ => false
    };
}
