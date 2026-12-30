using System.IO;
using System.Text.Json;

namespace QingDesk.Services;

internal sealed record QuotaReading(string Provider, int Minutes, double Used,
    DateTimeOffset SampledAt, DateTimeOffset? ResetAt)
{
    internal string Period => Minutes == 300 ? "5h" : "周";
    internal double Remaining => 100 - Used;
    internal bool IsCurrent(DateTimeOffset now) => SampledAt <= now.AddMinutes(1)
        && now - SampledAt < TimeSpan.FromMinutes(Math.Min(Minutes, 1440))
        && (ResetAt == null || ResetAt > now);
}

internal static class IslandQuota
{
    internal static readonly string OrcaFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "orca");

    internal static IReadOnlyList<QuotaReading> Read(DateTimeOffset now)
    {
        List<QuotaReading> orca = [];
        try
        {
            using var input = new FileStream(Path.Combine(OrcaFolder, "orca-usage-readings.json"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (input.Length <= 2 * 1024 * 1024)
            {
                using var doc = JsonDocument.Parse(input);
                orca = ParseOrca(doc.RootElement, now);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }

        return Merge(orca, CodexQuota.Read(now), now);
    }

    internal static List<QuotaReading> ParseOrca(JsonElement root, DateTimeOffset now)
    {
        List<QuotaReading> result = [];
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("series", out var series)
            || series.ValueKind != JsonValueKind.Object) return result;
        foreach (var entry in series.EnumerateObject())
        {
            var key = entry.Name.Split('|');
            if (key.Length != 4 || key[0] != "local" || key[2] != "default") continue;
            var provider = key[1] switch
            {
                "codex" when key[3] is "weekly" or "5h" or "primary" or "secondary" => "Codex",
                "antigravity" when key[3] is "gemini-5h" or "gemini-weekly" => "Gemini",
                "antigravity" when key[3] is "3p-5h" or "3p-weekly" => "第三方",
                _ => null
            };
            if (provider == null || entry.Value.ValueKind != JsonValueKind.Object
                || !entry.Value.TryGetProperty("windowMinutes", out var period) || period.ValueKind != JsonValueKind.Number
                || !period.TryGetInt32(out int minutes) || minutes is not (300 or 10080)
                || !entry.Value.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array
                || points.GetArrayLength() == 0) continue;

            // Orca stores [sample Unix seconds, used percentage, reset Unix seconds].
            var last = points[points.GetArrayLength() - 1];
            if (last.ValueKind != JsonValueKind.Array || last.GetArrayLength() < 3
                || last[0].ValueKind != JsonValueKind.Number || !last[0].TryGetInt64(out var at)
                || at < now.ToUnixTimeSeconds() - 7 * 86400 || at > now.ToUnixTimeSeconds() + 60
                || last[1].ValueKind != JsonValueKind.Number || !last[1].TryGetDouble(out var used)
                || used is < 0 or > 100 || last[2].ValueKind != JsonValueKind.Number
                || !last[2].TryGetInt64(out var reset) || reset <= at || reset > at + 8 * 86400) continue;
            result.Add(new(provider, minutes, used, DateTimeOffset.FromUnixTimeSeconds(at),
                DateTimeOffset.FromUnixTimeSeconds(reset)));
        }
        return result;
    }

    internal static IReadOnlyList<QuotaReading> Merge(IEnumerable<QuotaReading> orca,
        IReadOnlyList<QuotaReading> native, DateTimeOffset now)
    {
        var rows = orca.ToList();
        // Choose a whole snapshot when a different account or window could be involved.
        var codex = rows.Where(q => q.Provider == "Codex" && q.IsCurrent(now)).ToArray();
        var current = native.Where(q => q.IsCurrent(now)).ToArray();
        if (current.Length > 0 && (codex.Length == 0 ||
            current.Max(q => q.SampledAt) > codex.Max(q => q.SampledAt)))
        {
            rows.RemoveAll(q => q.Provider == "Codex");
            rows.AddRange(current);
        }

        return rows.OrderByDescending(q => q.IsCurrent(now)).ThenByDescending(q => q.SampledAt)
            .DistinctBy(q => (q.Provider, q.Minutes))
            .OrderBy(q => q.Provider switch { "Codex" => 0, "Gemini" => 1, _ => 2 })
            .ThenBy(q => q.Minutes).ToList();
    }
}
