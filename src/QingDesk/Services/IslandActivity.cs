using System.IO;
using Microsoft.Data.Sqlite;
using QingDesk.Models;

namespace QingDesk.Services;

internal sealed record AiTurn(string Source, string Id, string Title, string Status, DateTimeOffset Time)
{
    internal string? ThreadId { get; init; }
    // Only the native history supplies a turn ID. Its display source can change during a merge.
    internal bool HasTurnId { get; } = Source == "Codex";
    internal (string Provider, string Id) ConversationKey => Source switch
    {
        "反重力" or "Orca · 反重力" => ("Antigravity", Id),
        _ => ("Codex", ThreadId ?? Id)
    };
    public string? OrcaSession { get; init; }
    internal string? WorkspacePath { get; init; }
    public string Label => Status switch
    {
        "running" => "运行中",
        "completed" => "已完成",
        "failed" => "失败",
        "interrupted" => "已中断",
        _ => "已结束"
    };
    public string LocalTime => Time.ToLocalTime().ToString("HH:mm");
}

internal static class IslandActivity
{
    internal static readonly TimeSpan SourceSkew = TimeSpan.FromSeconds(5);
    internal static string OrcaDb => Path.Combine(IslandQuota.OrcaFolder, "agent-session-domain.db");
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(12);
    private sealed record OrcaSnapshot(string Path, (DateTime, long) Db, (DateTime, long) Wal,
        DateTimeOffset ReadAt, IReadOnlyList<AiTurn> Turns);
    private static volatile OrcaSnapshot? _snapshot;

    private static (DateTime, long) Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? (file.LastWriteTimeUtc, file.Length) : default;
    }

    internal static List<ConversationItem> OrcaRecent()
    {
        var now = DateTimeOffset.Now;
        return ReadOrca(OrcaDb, now, recentOnly: false).Take(5).Select(t => new ConversationItem
        {
            Id = t.OrcaSession!, Title = t.Title, IsRunning = t.Status == "running",
            WorkspaceName = t.Source == "Orca · Codex" ? "Codex" : "反重力",
            WorkspacePath = t.WorkspacePath,
            UpdatedAt = t.Time, RelativeTime = ConversationService.FormatRelativeTime(t.Time, now)
        }).ToList();
    }

    internal static IReadOnlyList<AiTurn> Read(DateTimeOffset now)
    {
        var turns = MergeTurns(CodexTurns.Read(now), ReadOrca(OrcaDb, now));
        var standalone = ConversationService.DefaultAntigravityDbPath;
        if (File.Exists(standalone))
        {
            foreach (var item in ConversationService.GetAntigravityRecent(32, includeUntitled: true))
            {
                if ((!item.IsRunning && !item.IsIdle) || item.UpdatedAt < now.AddDays(-1)
                    || item.UpdatedAt > now || turns.Any(t => t.ConversationKey == ("Antigravity", item.Id))) continue;
                turns.Add(new("反重力", item.Id, item.Title, item.IsRunning ? "running" : "idle", item.UpdatedAt));
            }
        }
        return turns.OrderByDescending(t => t.Status == "running").ThenByDescending(t => t.Time).ToList();
    }

    internal static List<AiTurn> MergeTurns(IReadOnlyList<AiTurn> native, IReadOnlyList<AiTurn> orca)
    {
        var byThread = orca.Where(o => o.ThreadId != null).GroupBy(o => o.ThreadId!)
            .ToDictionary(g => g.Key, g => g.MaxBy(o => o.Time)!);
        if (byThread.Count == 0) return [.. native, .. orca];
        var turns = new List<AiTurn>(native.Count + orca.Count);
        var latest = native.Where(t => t.ThreadId != null && byThread.ContainsKey(t.ThreadId)).GroupBy(t => t.ThreadId!)
            .ToDictionary(g => g.Key, g => g.MaxBy(t => t.Time)!);
        foreach (var turn in native)
        {
            if (turn.ThreadId == null || !byThread.TryGetValue(turn.ThreadId, out var match))
            {
                turns.Add(turn);
                continue;
            }
            var row = turn with { Source = match.Source, Title = match.Title, OrcaSession = match.OrcaSession };
            if (ReferenceEquals(turn, latest[turn.ThreadId]))
            {
                var delta = match.Time - turn.Time;
                // An open row is timed at the start, not the end. It may have run for hours.
                if (turn.Status == "running")
                {
                    if (match.Status != "running" && delta >= TimeSpan.Zero)
                        row = row with { Status = match.Status, Time = match.Time };
                }
                else if (delta > SourceSkew || (match.Status == "running"
                    && match.Time.ToUnixTimeSeconds() > turn.Time.ToUnixTimeSeconds()))
                {
                    // Orca already sees the next turn. Retain the previous native end for notifications.
                    turns.Add(match);
                }
                else if (match.Status is "failed" or "interrupted" && delta.Duration() <= SourceSkew)
                    row = row with { Status = match.Status };
            }
            turns.Add(row);
        }
        turns.AddRange(orca.Where(o => o.ThreadId == null));
        turns.AddRange(byThread.Values.Where(o => !latest.ContainsKey(o.ThreadId!)));
        return turns;
    }

    internal static IReadOnlyList<AiTurn> ReadOrca(string path, DateTimeOffset now, bool recentOnly = true)
    {
        if (!File.Exists(path)) return [];
        var since = recentOnly ? now.AddDays(-1) : DateTimeOffset.MinValue;
        AiTurn[] InRange(IReadOnlyList<AiTurn> rows) =>
            rows.Where(t => t.Time >= since && t.Time <= now).ToArray();
        try
        {
            // Share parsed rows, never an open connection. Some WAL writes delay file timestamp changes.
            var main = Stamp(path);
            var wal = Stamp(path + "-wal");
            var cached = _snapshot;
            if (cached != null && cached.Path == path && cached.Db == main && cached.Wal == wal
                && now >= cached.ReadAt && now - cached.ReadAt < CacheLifetime)
                return InRange(cached.Turns);

            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 1, Pooling = false
            }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT json_extract(record_json,'$.provider') AS provider,
                       coalesce(nullif(json_extract(record_json,'$.providerHandleChain[#-1].handle.nativeId'), ''), session_id),
                       substr(coalesce(nullif(json_extract(record_json,'$.conversationName'),''),
                           json_extract(record_json,'$.providerConversationTitle.title'), ''), 1, 100),
                       coalesce(json_extract(record_json,'$.lastTurn.state'), ''),
                       coalesce(json_extract(record_json,'$.lastTurn.outcome'), ''),
                       json_extract(record_json,'$.lastTurn.at') AS stamp,
                       nullif(json_extract(record_json,'$.providerHandleChain[#-1].handle.threadId'), ''), session_id,
                       coalesce(json_extract(record_json,'$.location.workspaceId'),'')
                FROM agent_session_records
                WHERE json_valid(record_json) AND stamp BETWEEN 1 AND $until
                    AND provider IN ('antigravity','codex')
                ORDER BY stamp DESC LIMIT 64
                """;
            cmd.Parameters.AddWithValue("$until", (now + CacheLifetime).ToUnixTimeMilliseconds());
            using var reader = cmd.ExecuteReader();
            List<AiTurn> turns = [];
            while (reader.Read())
            {
                var status = (reader.GetString(3), reader.GetString(4)) switch
                {
                    ("open", _) => "running",
                    ("settled", "success") => "completed",
                    ("settled", "failure") => "failed",
                    ("settled", "interruption" or "cancellation") => "interrupted",
                    _ => null
                };
                if (status == null) continue;
                var source = reader.GetString(0) == "codex" ? "Orca · Codex" : "Orca · 反重力";
                var title = ConversationService.CleanTitle(reader.GetString(2));
                var folder = reader.GetString(8).Split("::").ElementAtOrDefault(1);
                if (folder == null || !Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\"))
                    folder = null;
                turns.Add(new(source, reader.GetString(1), title.Length > 0 ? title : $"{source} 任务", status,
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)).ToLocalTime())
                    { ThreadId = source == "Orca · Codex" && !reader.IsDBNull(6) ? reader.GetString(6) : null,
                        OrcaSession = reader.GetString(7), WorkspacePath = folder });
            }
            if (main == Stamp(path) && wal == Stamp(path + "-wal"))
                _snapshot = new(path, main, wal, now, turns);
            return InRange(turns);
        }
        catch { return []; }
    }
}

// A disappearing DB row is never completion. Only explicit ends or observed running → idle qualify.
internal sealed class TurnNotifications(DateTimeOffset enabledAt)
{
    private readonly Dictionary<(string, string), AiTurn> _running = [];
    private readonly List<AiTurn> _notified = [];

    internal List<AiTurn> Observe(IEnumerable<AiTurn> turns, DateTimeOffset now)
    {
        List<AiTurn> ended = [];
        var cutoff = now.AddMinutes(-2);
        _notified.RemoveAll(t => t.Time < cutoff);
        foreach (var turn in turns)
        {
            if (turn.Time > now) continue;
            var key = turn.ConversationKey;
            if (turn.Status == "running")
            {
                _running[key] = turn;
                continue;
            }
            bool observed = _running.TryGetValue(key, out var start) && turn.Time >= start.Time
                && (!start.HasTurnId || !turn.HasTurnId || start.Id == turn.Id);
            if (observed) _running.Remove(key);
            if (turn.Status == "idle" && !observed) continue;
            if (turn.Time < enabledAt && !(observed && turn.Time.ToUnixTimeSeconds() == enabledAt.ToUnixTimeSeconds())) continue;
            if (turn.Time < cutoff) continue;
            var previous = _notified.FindIndex(t => t.ConversationKey == key && SameEnd(t, turn, observed ? start : null));
            if (previous >= 0)
            {
                if (turn.HasTurnId) _notified[previous] = turn;
                continue;
            }
            _notified.Add(turn);
            ended.Add(turn);
        }
        foreach (var key in _running.Where(p => p.Value.Time < now.AddDays(-1)).Select(p => p.Key).ToArray())
            _running.Remove(key);
        return ended;
    }

    private static bool SameEnd(AiTurn a, AiTurn b, AiTurn? observedStart)
    {
        if (a.HasTurnId && b.HasTurnId) return a.Id == b.Id;
        if (a.HasTurnId == b.HasTurnId && a.Source == b.Source) return a.Time == b.Time;
        if (observedStart != null && observedStart.Time > a.Time) return false;
        return (a.Time - b.Time).Duration() <= IslandActivity.SourceSkew;
    }
}
