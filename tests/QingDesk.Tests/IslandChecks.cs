using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Data.Sqlite;
using QingDesk;
using QingDesk.Models;
using QingDesk.Services;
using QingDesk.Windows;

internal static class IslandChecks
{
    internal static void Run(string root, Action<bool, string> check)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1900000000);
        var cfg = Path.Combine(root, "island.json");
        File.WriteAllText(cfg, """{"PinnedApps":[]}""");
        var legacy = AppConfig.Load(cfg);
        check(legacy.ShowIsland && legacy.NotifyAiFinished && !legacy.IslandOnTop, "Legacy configs enable island on desktop");
        legacy.IslandOnTop = true;
        legacy.ShowIsland = legacy.NotifyAiFinished = false;
        check(legacy.Save(cfg) && AppConfig.Load(cfg) is { ShowIsland: false, IslandOnTop: true, NotifyAiFinished: false, PinnedApps.Count: 0 },
            "Island switches persist without overwriting Dock");

        using var doc = JsonDocument.Parse("""
            {"series":{
              "local|codex|default|weekly":{"windowMinutes":10080,"points":[[1899999970,40,1900050000],[1899999990,48,1900050000]]},
              "local|antigravity|default|gemini-5h":{"windowMinutes":300,"points":[[1899999940,87,1900009000]]},
              "local|antigravity|default|gemini-weekly":{"windowMinutes":10080,"points":[[1899990000,8,1899999999]]},
              "local|antigravity|default|3p-5h":{"windowMinutes":300,"points":[[1899999999,0,null]]},
              "local|codex|another|5h":{"windowMinutes":300,"points":[[1899999999,5,1900001000]]},
              "local|codex|default|5h":{"windowMinutes":300,"points":[[1899999999,-5,1900001000]]}}}
            """);
        var quota = IslandQuota.ParseOrca(doc.RootElement, now);
        check(quota.Count == 3 && quota[0].Remaining == 52 && quota[1].Remaining == 13 && !quota[2].IsCurrent(now),
            "Orca usage snapshots preserve provider, percent and expiry");
        var native = new QuotaReading("Codex", 10080, 55, now, now.AddDays(2));
        check(IslandQuota.Merge(quota, [native], now).First() == native
            && IslandQuota.Merge(quota, [native with { SampledAt = now.AddHours(-1) }], now).First() == quota[0],
            "Use the latest complete quota snapshot");
        var expired = native with { SampledAt = now.AddSeconds(-10), ResetAt = now.AddSeconds(-1) };
        var usable = native with { SampledAt = now.AddMinutes(-1) };
        check(IslandQuota.Merge([expired with { Minutes = 300 }], [usable], now).Single() == usable
            && IslandQuota.Merge([expired, usable], [], now).Single() == usable,
            "Expired samples never displace valid Codex readings across or within sources");
        var place = new WidgetPlacement { Left = 28, Top = 702 };
        check(App.OrcaPosition(place, true, false, new Rect(0,0,1600,980)) == (28,464)
            && App.OrcaPosition(place, true, true, new Rect(0,0,1320,760)).Left > 500
            && App.OrcaPosition(new WidgetPlacement { Left=60,Top=300 },true,true,new Rect(0,0,1300,800)) == (60,300),
            "Orca layout fits missing clients and custom positions");

        var file = Path.Combine(root,"orca-test.db");
        using var db = new SqliteConnection($"Data Source={file};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA wal_autocheckpoint = 0;
            CREATE TABLE agent_session_records(session_id,record_json);
            INSERT INTO agent_session_records VALUES
            ('o1','{"provider":"codex","conversationName":"Demo","location":{"workspaceId":"id::D:\\Example::branch"},"providerHandleChain":[{"handle":{"threadId":"T"}}],"lastTurn":{"state":"open","at":1899999998000}}'),
            ('o2','{"provider":"antigravity","lastTurn":{"state":"settled","at":1899999999000,"outcome":"failure"}}'),
            ('o3','{"provider":"codex","lastTurn":{"state":"settled","at":1899999994000,"outcome":"cancellation"}}'),
            ('o4','{"provider":"codex","lastTurn":{"state":"settled","at":1899000030000,"outcome":"success"}}'),
            ('o5','broken');
            """;
        cmd.ExecuteNonQuery();
        var orca = IslandActivity.ReadOrca(file, now);
        check(orca.Count == 3 && orca[0].Status == "failed" && orca[1] is { Status: "running", WorkspacePath: @"D:\Example", Title: "Demo" }
            && orca[2].Status == "interrupted" && IslandActivity.ReadOrca(file, now, false).Count == 4,
            "Orca loads conversations and distinguishes cancellation, failure and open turns");
        var turn = new AiTurn("Codex", "A", "Hidden", "running", now) { ThreadId = "T" };
        var merged = IslandActivity.MergeTurns([turn], orca);
        check(merged.Count == 3 && merged[0].Source == "Orca · Codex" && merged[0].Title == "Demo",
            "Orca Codex activity appears only once");
        var old = turn with { Status = "completed", Time = now.AddMinutes(-10) };
        foreach (var status in new[] { "running", "failed", "interrupted", "completed" })
        {
            var newer = orca[1] with { Status = status, Time = now };
            var late = IslandActivity.MergeTurns([old], [newer]);
            check(late.Any(t => t.Status == status && t.Time == now) && late.Any(t => t.Time == old.Time),
                $"A previous native end does not hide the next Orca {status} turn");
            if (status == "running") continue;
            var finished = IslandActivity.MergeTurns([turn with { Time = now.AddSeconds(-30) }], [newer]).Single();
            check(finished.Status == status && finished.Time == now && finished.Id == turn.Id,
                $"Orca {status} ends a long-running native turn without a duplicate");
        }
        check(IslandActivity.MergeTurns([turn], [orca[1] with { Status = "failed" }]).Single().Status == "running",
            "An earlier Orca failure cannot terminate a newer native start");
        var tracker = new TurnNotifications(now);
        check(tracker.Observe(merged, now).Count == 0 && tracker.Observe([], now).Count == 0,
            "Never alert on startup history or missing rows");
        var plus = now.AddSeconds(4);
        var done = turn with { Status = "completed", Time = plus };
        check(tracker.Observe([done], plus).Count == 1
            && tracker.Observe([orca[1] with { Status = "completed", Time = plus.AddMilliseconds(600) }], plus.AddSeconds(1)).Count == 0,
            "One finish notification across native and Orca sources");
        var ag = new AiTurn("反重力", "A", "Demo", "idle", plus);
        check(tracker.Observe([ag], plus).Count == 0 && tracker.Observe([ag with { Status = "running" }], plus).Count == 0
            && tracker.Observe([ag with { Time = plus.AddSeconds(1) }], plus).Count == 0
            && tracker.Observe([ag with { Time = plus.AddSeconds(1) }], plus.AddSeconds(2)).Single().Label == "已结束",
            "Standalone idle is only terminal after a matching run");
        check(tracker.Observe([new("Orca · 反重力","B","Demo","failed",plus)],plus).Single().Label == "失败",
            "Short tasks and explicit failures do not require observing start");
        var clock = new TurnNotifications(now);
        var boundary = orca[1] with { Status = "completed", Time = plus.AddMilliseconds(900) };
        var later = done with { Time = plus.AddSeconds(1) };
        check(clock.Observe([boundary], plus.AddSeconds(1)).Count == 1
            && clock.Observe([later], plus.AddSeconds(2)).Count == 0
            && clock.Observe([later with { Id = "second" }], plus.AddSeconds(2)).Count == 1,
            "Cross-second duplicate ends collapse, distinct native turn IDs in one second survive");
        check(clock.Observe([ag with { Status = "running", Time = now }], now).Count == 0
            && clock.Observe([ag with { Source = "Orca · 反重力", Status = "completed" }], plus).Count == 1
            && clock.Observe([ag with { Time = plus.AddSeconds(1) }], plus.AddSeconds(1)).Count == 0,
            "Orca's explicit end consumes the standalone Antigravity run");
        check(clock.Observe([ag with { Status = "running", Time = plus.AddSeconds(2) }], plus.AddSeconds(2)).Count == 0
            && clock.Observe([ag with { Time = plus.AddSeconds(3) }], plus.AddSeconds(3)).Count == 1,
            "A freshly observed run is not hidden by the cross-source time tolerance");
        cmd.CommandText = """
            DELETE FROM agent_session_records WHERE session_id='o2';
            INSERT INTO agent_session_records VALUES
            ('edge','{"provider":"codex","lastTurn":{"state":"open","at":1899913601000}}');
            """;
        cmd.ExecuteNonQuery();
        check(IslandActivity.ReadOrca(file, now).Any(t => t.Id == "edge"), "Orca WAL writes invalidate parsed records");
        check(IslandActivity.ReadOrca(file, now.AddSeconds(2)).Count == 2,
            "Orca cached records still expire at the 24-hour boundary");
    }

    internal static void View(Action<bool, string> check)
    {
        var now = DateTimeOffset.Now.AddSeconds(1);
        var window = new IslandWindow(new AppConfig());
        var visual = (FrameworkElement)window.Content;
        static string[] Names(ItemsControl list) => list.Items.Cast<IslandWindow.QuotaRow>().Select(row => row.Name).ToArray();
        Size Layout(string name)
        {
            // The window is deliberately never shown. Flush pending child sizes before measuring the Viewbox.
            visual.UpdateLayout();
            visual.InvalidateMeasure();
            window.Surface.InvalidateMeasure();
            visual.Measure(new Size(1200, 850));
            var size = visual.DesiredSize;
            visual.Arrange(new Rect(size));
            visual.UpdateLayout();
            size = visual.DesiredSize;
            visual.Arrange(new Rect(size));
            if (Environment.GetEnvironmentVariable("QINGDESK_TEST_RENDER") is string output && Directory.Exists(output))
            {
                var image = new RenderTargetBitmap((int)Math.Ceiling(size.Width*2),(int)Math.Ceiling(size.Height*2),192,192,PixelFormats.Pbgra32);
                image.Render(visual);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(image));
                using var stream = File.Create(Path.Combine(output, name + ".png"));
                png.Save(stream);
            }
            return size;
        }
        var task = new AiTurn("Orca · Codex","turn","整理项目笔记和配置文件","running",now) { OrcaSession = "o" };
        window.UpdateTasks([task, new("Orca · 反重力","t2","检查界面布局","completed",now.AddHours(-1)),
            new("Codex","t3","测试自动化脚本","failed",now.AddHours(-2))],now);
        window.UpdateQuota([new("Codex",300,3,now,now.AddHours(2)),new("Gemini",300,7,now,now.AddHours(2)),
            new("Gemini",10080,9,now.AddHours(-2),now.AddMinutes(-1)),new("第三方",10080,10,now,now.AddDays(6))],now);
        check(window.Summary.Items.Count == 0 && window.QuotaRows.Items.Count == 4,
            "Compact mode never substitutes 5h, expired or third-party data for missing weekly quotas");
        window.UpdateQuota([new("Codex",300,5,now,now.AddHours(3)),new("Codex",10080,18,now,now.AddDays(4)),
            new("Gemini",300,38,now,now.AddHours(2)),new("Gemini",10080,13,now,now.AddDays(3)),
            new("第三方",10080,91,now,now.AddDays(6))],now);
        var compact = Layout("compact");
        check(Names(window.Summary).SequenceEqual(["Codex 周","Gemini 周"]),
            "Compact island selects both weekly quotas even if 5h sorts first");
        check(compact.Height < 75 && window.Music.Visibility == Visibility.Collapsed && window.Summary.Items.Count == 2,
            "Compact island shows two quotas without a music placeholder");
        window.Compact.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Surface.BeginAnimation(UIElement.OpacityProperty, null);
        window.Surface.RenderTransform = Transform.Identity;
        var expanded = Layout("expanded");
        check(Names(window.QuotaRows).SequenceEqual(["Codex 5h","Codex 周","Gemini 5h","Gemini 周","第三方 周"]),
            "Expanded island retains both 5h windows and all weekly rows");
        check(expanded.Height > compact.Height && window.Details.Visibility == Visibility.Visible && window.Tasks.Items.Count == 3,
            "Island expands with recent activity");
        window.UpdateTasks([task with { Status = "completed", Time = now.AddSeconds(1) }],now.AddSeconds(2));
        window.Surface.BeginAnimation(UIElement.OpacityProperty, null);
        check(Layout("finished").Height == compact.Height && window.ShouldBeTopmost && window.SummaryHint.Text.Contains("已完成")
            && !window.SummaryHint.Text.Contains(task.Title), "Finished alert collapses island without exposing titles");
        window.Compact.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(window.ShouldBeTopmost, "Expanded alert stays above the foreground application");
        window.Compact.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(!window.ShouldBeTopmost, "Collapsed island returns to the desktop");
        QQMusicSessionChecks.View(window, now, check);
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        check(!closed, "An external close cannot destroy the reusable island");
        window.AllowClose = true;
        window.Close();
        check(closed, "Controlled shutdown releases the island");
    }
}
