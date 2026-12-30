using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using QingDesk.Services;

internal static class CodexTurnChecks
{
    internal static bool Run()
    {
        var root = Directory.CreateTempSubdirectory("清桌 Codex #");
        try
        {
            var state = Path.Combine(root.FullName, "state_5.sqlite");
            var history = Path.Combine(root.FullName, "thread_history_1.sqlite");
            var now = DateTimeOffset.FromUnixTimeSeconds(2000000000);
            if (CodexTurns.Read(now, state).Count != 0 || File.Exists(state)) return false;
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = state, Pooling = false
            }.ToString());
            db.Open();
            if (CodexTurns.Read(now, state).Count != 0 || File.Exists(history)) return false;
            using var fixture = db.CreateCommand();
            fixture.CommandText = """
                ATTACH DATABASE $history AS history;
                CREATE TABLE threads(id, name, title, archived, source, agent_path, attached_thread_parent_id, updated_at);
                INSERT INTO threads VALUES
                    ('p', '', 'Task', 0, 'vscode', NULL, NULL, $now),
                    ('q', 'CLI', '', 0, 'cli', NULL, NULL, $now),
                    ('s', NULL, '', 0, '{"subagent":{}}', NULL, NULL, $now),
                    ('a', NULL, '', 1, 'vscode', NULL, NULL, $now);
                CREATE TABLE history.thread_turns(thread_id, turn_id, status, started_at, completed_at, rollout_ordinal, root_turn_id);
                INSERT INTO history.thread_turns VALUES
                    ('p','old','completed',$now-95000,$now-90000,1,NULL),
                    ('p','stale','inProgress',$now-100,NULL,2,NULL),
                    ('p','stopped','interrupted',$now-50,$now-20,3,NULL),
                    ('p','error','failed',$now-19,$now-10,4,NULL),
                    ('p','short','completed',$now-2,$now-2,5,'short'),
                    ('p','active','inProgress',$now-1,NULL,6,'active'),
                    ('p','nested','inProgress',$now-1,NULL,7,'active'),
                    ('q','done','completed',$now-90000,$now-5,1,NULL),
                    ('s','child','completed',$now-60,$now-2,1,NULL),
                    ('a','archived','completed',$now-60,$now-2,1,NULL);
                """;
            fixture.Parameters.AddWithValue("$history", history);
            fixture.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
            fixture.ExecuteNonQuery();

            var rows = CodexTurns.Read(now, state);
            var valid = rows.Select(t => t.Id).SequenceEqual(["active", "short", "done", "error", "stopped"])
                && rows.Select(t => t.Status).SequenceEqual(["running", "completed", "completed", "failed", "interrupted"])
                && rows[0].Time == now.AddSeconds(-1) && rows[2].Time == now.AddSeconds(-5)
                && rows[0].Title == "Task" && rows[2].Title == "CLI" && rows.All(t => t.Source == "Codex");
            fixture.CommandText = "ALTER TABLE history.thread_turns RENAME TO other_schema";
            fixture.ExecuteNonQuery();
            return valid && CodexTurns.Read(now, state).Count == 0;
        }
        finally { root.Delete(recursive: true); }
    }
}
