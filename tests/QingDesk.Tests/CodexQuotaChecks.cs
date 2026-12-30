using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QingDesk.Services;

internal static class CodexQuotaChecks
{
    internal static bool Run()
    {
        var home = Directory.CreateTempSubdirectory("QingDesk_CodexQuota_");
        try
        {
            var now = new DateTimeOffset(2030, 12, 31, 21, 0, 0, TimeSpan.FromHours(-8));
            var today = home.CreateSubdirectory($"sessions/{now:yyyy-MM-dd}".Replace('-', '/'));
            var file = Path.Combine(today.FullName, "recent.jsonl");
            object Window(int minutes, double used, int until) =>
                new { window_minutes = minutes, used_percent = used, resets_at = now.AddMinutes(until).ToUnixTimeSeconds() };
            string Event(int age, object primary, object? secondary = null, string id = "codex") => JsonSerializer.Serialize(new
            {
                timestamp = now.AddMinutes(-age),
                type = "event_msg",
                payload = new { type = "token_count", info = new { total_tokens = 1000000 }, rate_limits = new { limit_id = id, primary, secondary } }
            }) + "\n";

            for (var i = 0; i < 260; i++)
            {
                var old = Path.Combine(today.FullName, $"{i:D3}.jsonl");
                File.WriteAllText(old, "");
                File.SetLastWriteTimeUtc(old, DateTime.UnixEpoch);
            }
            File.WriteAllText(file, new string('x', 72000) + "\n" + Event(10, Window(300, 12.5, 60), Window(10080, 37, 1000))
                + Event(5, Window(300, 97, 10), id: "other") + "{\"type\":\"token_count\"");
            var readings = CodexQuota.Read(now, home.FullName);
            if (readings.Count != 2 || readings.Any(q => q.Provider != "Codex" || q.SampledAt != now.AddMinutes(-10)) ||
                readings.Single(q => q.Minutes == 300).Used != 12.5 || readings.Single(q => q.Minutes == 10080).Used != 37) return false;

            var utc = Path.Combine(home.CreateSubdirectory("sessions/2031/01/01").FullName, "utc.jsonl");
            File.WriteAllText(utc, Event(2, Window(300, 18, 50)));
            if (CodexQuota.Read(now, home.FullName) is not [{ Minutes: 300, Used: 18 }]) return false;
            File.Delete(utc);

            var resumed = Path.Combine(home.CreateSubdirectory("sessions/2024/04/01").FullName, "resumed.jsonl");
            File.WriteAllText(resumed, Event(3, Window(10080, 8, 50)));
            var outside = Path.Combine(home.FullName, "outside.jsonl");
            File.WriteAllText(outside, Event(1, Window(300, 99, 50)));
            var database = new SqliteConnectionStringBuilder { DataSource = Path.Combine(home.FullName, "state_5.sqlite"), Pooling = false };
            using (var connection = new SqliteConnection(database.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE threads(rollout_path TEXT, updated_at INTEGER); INSERT INTO threads VALUES ($resumed,1), ($outside,2)";
                command.Parameters.AddWithValue("$resumed", @"\\?\" + resumed);
                command.Parameters.AddWithValue("$outside", outside);
                command.ExecuteNonQuery();
            }
            readings = CodexQuota.Read(now, home.FullName);
            if (readings is not [{ Minutes: 10080, Used: 8 }] || readings[0].ResetAt?.ToUnixTimeSeconds() != now.AddMinutes(50).ToUnixTimeSeconds()) return false;
            File.AppendAllText(resumed, Event(1, Window(300, 1, -1), Window(10080, 101, 30)));
            if (CodexQuota.Read(now, home.FullName).Count != 0) return false;

            File.Delete(file);
            File.WriteAllText(resumed, Event(1441, Window(10080, 20, 1000)));
            return CodexQuota.Read(now, home.FullName).Count == 0;
        }
        finally
        {
            home.Delete(true);
        }
    }
}
