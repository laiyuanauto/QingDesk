using System.IO;
using Microsoft.Data.Sqlite;

namespace QingDesk.Services;

internal static class CodexTurns
{
    internal static IReadOnlyList<AiTurn> Read(DateTimeOffset now) =>
        Read(now, ConversationService.DefaultCodexDbPath);

    internal static IReadOnlyList<AiTurn> Read(DateTimeOffset now, string statePath)
    {
        try
        {
            var historyPath = Path.Combine(Path.GetDirectoryName(statePath)!, "thread_history_1.sqlite");
            if (!File.Exists(statePath) || !File.Exists(historyPath)) return [];

            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = new Uri(statePath).AbsoluteUri,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 1
            }.ToString());
            db.Open();
            using var attach = db.CreateCommand();
            attach.CommandText = "ATTACH DATABASE $history AS history";
            attach.Parameters.AddWithValue("$history", new Uri(historyPath).AbsoluteUri + "?mode=ro");
            attach.ExecuteNonQuery();

            // Start with recently updated parents, then use the turn index for each thread.
            // Incomplete rows from a prior interrupted run can survive after a newer turn starts.
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT t.turn_id, substr(coalesce(nullif(trim(s.name), ''), nullif(trim(s.title), ''), 'Codex'), 1, 120),
                       CASE t.status WHEN 'inProgress' THEN 'running' ELSE t.status END,
                       CASE t.status WHEN 'inProgress' THEN t.started_at ELSE t.completed_at END AS event_time, t.thread_id
                FROM main.threads AS s CROSS JOIN history.thread_turns AS t
                WHERE s.updated_at >= $since AND coalesce(s.archived, 0) = 0
                  AND coalesce(s.source, '') NOT LIKE '{"subagent":%'
                  AND s.agent_path IS NULL AND s.attached_thread_parent_id IS NULL
                  AND t.thread_id = s.id AND t.turn_id <> ''
                  AND (t.root_turn_id IS NULL OR t.root_turn_id = t.turn_id)
                  AND event_time BETWEEN $since AND $now
                  AND (t.status IN ('completed', 'failed', 'interrupted')
                       OR (t.status = 'inProgress' AND t.completed_at IS NULL
                           AND t.rollout_ordinal = (SELECT max(n.rollout_ordinal)
                               FROM history.thread_turns n WHERE n.thread_id = s.id AND n.turn_id <> ''
                                 AND (n.root_turn_id IS NULL OR n.root_turn_id = n.turn_id))))
                ORDER BY event_time DESC, t.rollout_ordinal DESC
                """;
            cmd.Parameters.AddWithValue("$since", now.AddHours(-24).ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
            using var rows = cmd.ExecuteReader();
            var turns = new List<AiTurn>();
            while (rows.Read())
            {
                turns.Add(new AiTurn("Codex", rows.GetString(0), ConversationService.CleanTitle(rows.GetString(1)),
                    rows.GetString(2), DateTimeOffset.FromUnixTimeSeconds(rows.GetInt64(3)).ToLocalTime())
                    { ThreadId = rows.GetString(4) });
            }
            return turns;
        }
        catch
        {
            // The client owns these files and can replace or migrate either one during a poll.
            return [];
        }
    }
}
