using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using GestureFlow.App;
using GestureFlow.App.Ring;
using Microsoft.Data.Sqlite;
using QingDesk;
using QingDesk.Dialogs;
using QingDesk.Models;
using QingDesk.Native;
using QingDesk.Services;

int passed = 0;

void Check(bool condition, string name)
{
    if (!condition) throw new Exception($"FAILED: {name}");
    passed++;
    Console.WriteLine($"  [PASS] {name}");
}

Console.WriteLine("Running QingDesk self-checks...");
Check(CodexQuotaChecks.Run(), "Local rate limits and reset windows");
Check(CodexTurnChecks.Run(), "Codex parent tasks, terminal states and stale sessions");
SystemUsageChecks.Run(Check);
TemperatureChecks.Run(Check);

// 1. AppConfig snap, clamp, and round-trip
Check(AppConfig.SnapToGrid(25) == 24 && AppConfig.SnapToGrid(31) == 36, "AppConfig.SnapToGrid");
var (cl, ct) = AppConfig.ClampToWorkArea(-50, 9999, 200, 180, new Rect(0, 0, 1707, 1019));
Check(cl == 12 && ct == 1019 - 180 - 12, "AppConfig.ClampToWorkArea");

var tmpRoot = Path.Combine(Path.GetTempPath(), "QingDesk_Tests_" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(tmpRoot);
try
{
    var cfgPath = Path.Combine(tmpRoot, "config.json");
    IslandChecks.Run(tmpRoot, Check);
    DesktopChecks.Run(tmpRoot, Check);
    WidgetChecks.Run(tmpRoot, Check);
    var attempts = 0;
    Check(ShellActions.CopyTextAsync("test", _ =>
    {
        if (++attempts == 1) throw new COMException();
    }).GetAwaiter().GetResult() && attempts == 2, "Clipboard retries once after temporary contention");
    attempts = 0;
    Check(!ShellActions.CopyTextAsync("test", _ =>
    {
        attempts++;
        throw new COMException();
    }).GetAwaiter().GetResult() && attempts == 2, "Clipboard failure does not escape the menu handler");
    var cfg = new AppConfig { WeatherCity = "上海", WeatherLat = 31.23, WeatherLon = 121.47, LockWidgets = true };
    cfg.GetOrCreatePlacement("weather", 48, 36).Visible = false;
    cfg.Save(cfgPath);
    var loaded = AppConfig.Load(cfgPath);
    Check(loaded.WeatherCity == "上海" && loaded.LockWidgets && !loaded.Widgets["weather"].Visible && loaded.Widgets["weather"].Left == 48, "AppConfig save/load round-trip");

    var legacy = Directory.CreateDirectory(Path.Combine(tmpRoot, "GestureFlow")).FullName;
    File.WriteAllText(Path.Combine(legacy, "settings.json"), "original");
    var legacyRing = new RingConfigService(Path.Combine(legacy, "RingLauncher"));
    var slot = legacyRing.Config.Slots[0];
    slot.IconFileName = $"slot_0_{Guid.NewGuid():N}.png";
    slot.LaunchTarget = $"slot_0_{Guid.NewGuid():N}.lnk";
    File.WriteAllText(legacyRing.GetIconFullPath(slot), "original icon");
    File.WriteAllText(legacyRing.ResolveLaunchPath(slot), "original link");
    Check(legacyRing.Save(), "Save legacy ring fixture");
    var migrated = GestureHost.PrepareProfile(tmpRoot);
    var currentRing = new RingConfigService(Path.Combine(migrated, "RingLauncher"));
    var currentSlot = currentRing.Config.Slots[0];
    Check(currentRing.Config.Slots.Count == 8 && File.Exists(currentRing.GetIconFullPath(currentSlot))
        && File.Exists(currentRing.ResolveLaunchPath(currentSlot)) && currentSlot.LaunchTarget == slot.LaunchTarget
        && File.ReadAllText(Path.Combine(migrated, "settings.json")) == "original", "Import gestures, ring slots, icons and links");
    File.WriteAllText(Path.Combine(migrated, "settings.json"), "edited");
    Check(File.ReadAllText(Path.Combine(GestureHost.PrepareProfile(tmpRoot), "settings.json")) == "edited"
        && File.ReadAllText(Path.Combine(legacy, "settings.json")) == "original", "Restart preserves both edited and standalone profiles");
    using (File.Open(currentRing.ConfigFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        var staged = Path.Combine(currentRing.IconsDirectory, "pending.png");
        File.WriteAllText(staged, "draft");
        currentRing.TrackStagedFiles(staged);
        currentRing.ClearSlotFiles(currentSlot);
        Check(!currentRing.Save() && !File.Exists(staged) && currentRing.Config.Slots[0].LaunchTarget == slot.LaunchTarget
            && File.Exists(currentRing.ResolveLaunchPath(slot)) && File.Exists(currentRing.GetIconFullPath(slot)),
            "Locked ring config rolls back without deleting existing slot assets");
    }
    currentRing.ClearSlotFiles(currentRing.Config.Slots[0]);
    Check(currentRing.Save() && File.Exists(currentRing.ResolveLaunchPath(slot)) && currentRing.Save()
        && !File.Exists(currentRing.ResolveLaunchPath(slot)) && File.Exists(legacyRing.ResolveLaunchPath(slot)),
        "Old ring link survives until backup rotates and the original remains intact");

    // 2. DesktopScanner classification, naming, filtering, and dedup
    Check(DesktopScanner.Classify("Chrome.lnk", false) == DesktopItemCategory.App, "Classify .lnk as App");
    Check(DesktopScanner.Classify("Docs", true) == DesktopItemCategory.Folder, "Classify directory as Folder");
    Check(DesktopScanner.Classify("Spec.pdf", false) == DesktopItemCategory.File, "Classify .pdf as File");
    Check(DesktopScanner.FormatDisplayName("TIA Portal.lnk", false) == "TIA Portal", "Strip .lnk extension");
    Check(DesktopScanner.FormatDisplayName("Spec.pdf", false) == "Spec.pdf", "Preserve .pdf extension");

    var userDesk = Path.Combine(tmpRoot, "UserDesk");
    var pubDesk = Path.Combine(tmpRoot, "PubDesk");
    Directory.CreateDirectory(userDesk);
    Directory.CreateDirectory(pubDesk);
    File.WriteAllText(Path.Combine(userDesk, "desktop.ini"), "ignored");
    File.WriteAllText(Path.Combine(userDesk, "~$temp.docx"), "ignored");
    File.WriteAllText(Path.Combine(userDesk, "AppA.lnk"), "a");
    File.WriteAllText(Path.Combine(pubDesk, "AppA.lnk"), "dup");
    File.WriteAllText(Path.Combine(pubDesk, "AppB.lnk"), "b");
    Directory.CreateDirectory(Path.Combine(userDesk, "MyFolder"));
    File.WriteAllText(Path.Combine(userDesk, "Notes.txt"), "note");

    var scanned = DesktopScanner.ScanDirectories(userDesk, pubDesk);
    Check(scanned.Count == 4, $"DesktopScanner dedup & filter count (got {scanned.Count})");
    Check(scanned[0].Category == DesktopItemCategory.App && scanned[2].Category == DesktopItemCategory.Folder && scanned[3].Category == DesktopItemCategory.File, "DesktopScanner category ordering");
    var filtered = DesktopScanner.Filter(scanned, "app", DesktopItemCategory.App);
    Check(filtered.Count == 2, "DesktopScanner search + category filter");

    // Conversation widgets use detected clients without changing saved visibility or positions.
    var dbs = new HashSet<string> { ConversationService.DefaultAntigravityDbPath, ConversationService.DefaultCodexDbPath };
    Check(ConversationClientDetector.Detect(_ => false, dbs.Contains, [tmpRoot]) == (false, false),
        "Stale databases alone do not enable either widget");
    Check(ConversationClientDetector.Detect(s => s == "codex", _ => false, []) == (false, true),
        "New Codex install detected before its database exists");
    Check(ConversationClientDetector.Detect(s => s == "antigravity", _ => false, []) == (true, false),
        "Antigravity-only desktop detected");
    dbs.Add(Path.Combine(tmpRoot, "agy.exe"));
    dbs.Add(Path.Combine(tmpRoot, "codex.cmd"));
    Check(ConversationClientDetector.Detect(_ => false, dbs.Contains, [tmpRoot]) == (true, true),
        "CLI runtimes with local databases are usable");
    Check(ConversationClientDetector.Detect(_ => false, p => p.EndsWith("codex.cmd"), [tmpRoot]) == (false, false),
        "A command without local history does not leave a blank CLI widget");
    var agPlacement = new WidgetPlacement { Left = 28, Top = 226 };
    var codexPlacement = new WidgetPlacement { Left = 28, Top = 464 };
    Check(App.ResolveConversationLayout((false, false), agPlacement, codexPlacement) is (false, false, _),
        "Both clients missing hides both widgets");
    Check(App.ResolveConversationLayout((true, false), agPlacement, codexPlacement) is (true, false, _),
        "Antigravity alone keeps the first slot");
    Check(App.ResolveConversationLayout((false, true), agPlacement, codexPlacement) == (false, true, 226)
        && App.ResolveConversationLayout((true, true), agPlacement, codexPlacement) == (true, true, 464)
        && codexPlacement.Top == 464 && agPlacement.Visible,
        "Codex compacts and returns to its original slot after installation without saving the temporary position");
    agPlacement.Visible = false;
    codexPlacement.Top = 360;
    Check(App.ResolveConversationLayout((true, true), agPlacement, codexPlacement) == (false, true, 360),
        "Manual hiding and custom coordinates take precedence");
    codexPlacement.Visible = false;
    Check(App.ResolveConversationLayout((false, true), agPlacement, codexPlacement) is (false, false, _),
        "Installing a client does not re-enable manually hidden widgets");

    // 3. ConversationService synthetic SQLite tests (Antigravity + Codex)
    var agyDb = Path.Combine(tmpRoot, "agy.db");
    using (var con = new SqliteConnection($"Data Source={agyDb};Pooling=False"))
    {
        con.Open();
        Check(Version.Parse(con.ServerVersion) >= new Version(3, 50, 2), $"Native SQLite version {con.ServerVersion}");
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE conversation_summaries (
                conversation_id TEXT PRIMARY KEY,
                title TEXT,
                workspace_uris TEXT,
                last_modified_time TEXT,
                status TEXT,
                source TEXT,
                parent_conversation_id TEXT,
                killed INTEGER,
                not_fully_idle INTEGER
            );
            INSERT INTO conversation_summaries VALUES ('c1', 'Mac 桌面美化', '["file:///d%3A/%E7%A4%BA%E4%BE%8B%E9%A1%B9%E7%9B%AE"]', '2026-12-28 03:18:00+00:00', 'CASCADE_RUN_STATUS_RUNNING', '', '', 0, 1);
            INSERT INTO conversation_summaries VALUES ('c2', 'Subagent task', '[]', '2026-12-28 03:19:00+00:00', 'CASCADE_RUN_STATUS_IDLE', '', 'c1', 0, 0);
            INSERT INTO conversation_summaries VALUES ('c3', 'CLI cron', '[]', '2026-12-28 03:20:00+00:00', 'CASCADE_RUN_STATUS_IDLE', 'CORTEX_TRAJECTORY_SOURCE_CLI', '', 0, 0);
            """;
        cmd.ExecuteNonQuery();
    }
    var agyItems = ConversationService.GetAntigravityRecent(5, agyDb);
    Check(agyItems.Count == 1 && agyItems[0].Title == "Mac 桌面美化" && agyItems[0].WorkspaceName == "示例项目" && agyItems[0].IsRunning, "Antigravity SQLite query & URI decode");

    var codexDb = Path.Combine(tmpRoot, "codex.db");
    using (var con = new SqliteConnection($"Data Source={codexDb};Pooling=False"))
    {
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE threads (
                id TEXT PRIMARY KEY,
                name TEXT,
                title TEXT,
                first_user_message TEXT,
                preview TEXT,
                cwd TEXT,
                updated_at INTEGER,
                recency_at INTEGER,
                archived INTEGER,
                source TEXT
            );
            INSERT INTO threads VALUES ('t1', '', 'PID 阀门调节', 'PID', '', '\\?\D:\Sample_Project', 1798400000, 1798400000, 0, 'vscode');
            INSERT INTO threads VALUES ('t2', '', '', '', '', '\\?\D:\Tmp', 1798400100, 1798400100, 0, '{"subagent":{"depth":1}}');
            INSERT INTO threads VALUES ('t3', '已归档', 'old', '', '', '\\?\D:\Old', 1798400200, 1798400200, 1, 'vscode');
            """;
        cmd.ExecuteNonQuery();
    }
    var codexItems = ConversationService.GetCodexRecent(5, codexDb);
    File.Delete(agyDb);
    File.Delete(codexDb);
    Check(!File.Exists(agyDb) && !File.Exists(codexDb), "Conversation reads release both SQLite files immediately");
    Check(codexItems.Count == 1 && codexItems[0].Title == "PID 阀门调节" && codexItems[0].WorkspaceName == "Sample_Project" && codexItems[0].WorkspacePath == @"D:\Sample_Project", "Codex SQLite query & path normalization");
    Check(ConversationService.ExtractLeafName(@"C:\Users\Example\Documents\Codex\2026-01-01\11111111-2222-4333-8444-555555555555") == "", "Hide GUID leaf workspace names");

    // 4. Relative time formatting
    var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.FromHours(8));
    Check(ConversationService.FormatRelativeTime(now.AddSeconds(-20), now) == "刚刚", "RelativeTime: 刚刚");
    Check(ConversationService.FormatRelativeTime(now.AddMinutes(-15), now) == "15分钟前", "RelativeTime: 分钟前");
    Check(ConversationService.FormatRelativeTime(now.AddHours(-3), now) == "3小时前", "RelativeTime: 小时前");
    Check(ConversationService.FormatRelativeTime(now.AddDays(-1).AddMinutes(-30), now).StartsWith("昨天 "), "RelativeTime: 昨天");

    // 5. RecentFoldersService dedup & directory validation
    var recentDir = Path.Combine(tmpRoot, "Recent");
    var targetDir = Path.Combine(tmpRoot, "TargetProject");
    Directory.CreateDirectory(recentDir);
    Directory.CreateDirectory(targetDir);
    var lnk1 = Path.Combine(recentDir, "a.lnk");
    var lnk2 = Path.Combine(recentDir, "b.lnk");
    var lnkMissing = Path.Combine(recentDir, "c.lnk");
    File.WriteAllText(lnk1, "");
    File.WriteAllText(lnk2, "");
    File.WriteAllText(lnkMissing, "");
    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [lnk1] = targetDir + "\\",
        [lnk2] = targetDir,
        [lnkMissing] = Path.Combine(tmpRoot, "DoesNotExist")
    };
    var foldersExcludedTemp = RecentFoldersService.GetRecentFolders(6, recentDir, p => map.GetValueOrDefault(p), excludeTemp: true);
    Check(foldersExcludedTemp.Count == 0, "RecentFolders excludes Temp directories");
    var folders = RecentFoldersService.GetRecentFolders(6, recentDir, p => map.GetValueOrDefault(p), excludeTemp: false);
    Check(folders.Count == 1 && folders[0].Name == "TargetProject", "RecentFolders dedup & existing-dir filter");

    // 6. WeatherService WMO mapping
    var (wText, wGlyph) = WeatherService.DescribeWmoCode(0, isDay: true);
    Check(wText == "晴朗" && wGlyph == "☀", "WeatherService WMO mapping");

    // 7. Config corruption & sanitization checks (H03, H05, M05)
    var corruptCfgPath = Path.Combine(tmpRoot, "corrupt_config.json");
    File.WriteAllText(corruptCfgPath, "{ invalid json !!!");
    var corruptLoaded = AppConfig.Load(corruptCfgPath);
    Check(corruptLoaded.LoadFailed, "Corrupted config sets LoadFailed flag");
    Check(!corruptLoaded.Save(corruptCfgPath) && File.ReadAllText(corruptCfgPath) == "{ invalid json !!!",
        "Auto-save refuses to overwrite corrupted config file");
    Check(corruptLoaded.Save(corruptCfgPath, forceOverwriteAfterLoadFailure: true)
        && File.Exists(corruptCfgPath + ".corrupt")
        && File.ReadAllText(corruptCfgPath + ".corrupt") == "{ invalid json !!!",
        "Explicit save after LoadFailed preserves .corrupt backup before overwriting");

    var dirtyCfgPath = Path.Combine(tmpRoot, "dirty_config.json");
    var dupA = Path.Combine(tmpRoot, "DupA.lnk");
    var dupB = Path.Combine(tmpRoot, "DupB.lnk");
    File.WriteAllText(dupA, "");
    File.WriteAllText(dupB, "");
    File.WriteAllText(dirtyCfgPath, $$"""
        {
          "Widgets": { "bad": null, "weather": { "Left": 12, "Top": 24, "Visible": true } },
          "PinnedApps": [
            null,
            { "DisplayName": "A", "Path": {{System.Text.Json.JsonSerializer.Serialize(dupA)}} },
            { "DisplayName": "A-dup", "Path": {{System.Text.Json.JsonSerializer.Serialize(dupA)}} },
            { "DisplayName": "B", "Path": {{System.Text.Json.JsonSerializer.Serialize(dupB)}} }
          ]
        }
        """);
    var sanitizedCfg = AppConfig.Load(dirtyCfgPath);
    Check(!sanitizedCfg.LoadFailed && !sanitizedCfg.Widgets.ContainsKey("bad") && sanitizedCfg.Widgets.ContainsKey("weather"),
        "AppConfig.Load strips null widget entries");
    Check(sanitizedCfg.PinnedApps != null && sanitizedCfg.PinnedApps.Count == 2,
        "AppConfig.Load strips null and duplicate PinnedApps entries");
    Check(PinnedAppService.Move(sanitizedCfg, dupA, +1)
        && sanitizedCfg.PinnedApps![0].Path == dupB
        && sanitizedCfg.PinnedApps[1].Path == dupA,
        "Move works cleanly after deduplication of [A, A, B]");

    // 8. PinnedAppService deterministic discovery, strict TIA V21.1 boundary, broken .lnk, self-healing & null/empty semantics
    var fakeTia = Path.Combine(tmpRoot, "TIA Portal V21.1.lnk");
    var fakeTiaHelp = Path.Combine(tmpRoot, "TIA Portal V21.1 Help.url");
    var fakeTiaV21 = Path.Combine(tmpRoot, "TIA Portal V21.lnk");
    var fakeTiaV2110 = Path.Combine(tmpRoot, "TIA Portal V21.10.lnk");
    var fakeTiaCnHelp = Path.Combine(tmpRoot, "TIA Portal V21.1 帮助.lnk");
    var fakeWincc = Path.Combine(tmpRoot, "SIMATIC WinCC Explorer.lnk");
    var fakeOrca = Path.Combine(tmpRoot, "Orca.lnk");
    var fakeChrome = Path.Combine(tmpRoot, "Google Chrome.lnk");
    var fakeChromeUrl = Path.Combine(tmpRoot, "Google Chrome.url");
    var fakeExtra = Path.Combine(tmpRoot, "Extra.lnk");
    var fakeTargetExe = Path.Combine(tmpRoot, "RealApp.exe");
    foreach (var f in new[] { fakeTia, fakeTiaHelp, fakeTiaV21, fakeTiaV2110, fakeTiaCnHelp, fakeWincc, fakeOrca, fakeChrome, fakeChromeUrl, fakeExtra, fakeTargetExe })
        File.WriteAllText(f, "");

    bool OnlyTmpRootExists(string p) => p.StartsWith(tmpRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(p);
    string? ValidFakeTarget(string _) => fakeTargetExe;

    // T01: Negative-only TIA candidates (no real V21.1 present, host fallbacks blocked) must NOT match
    var negativeOnlyDesktop = new List<DesktopItem>
    {
        new() { FullPath = fakeTiaHelp, DisplayName = "TIA Portal V21.1 Help", Category = DesktopItemCategory.App },
        new() { FullPath = fakeTiaV21, DisplayName = "TIA Portal V21", Category = DesktopItemCategory.App },
        new() { FullPath = fakeTiaV2110, DisplayName = "TIA Portal V21.10", Category = DesktopItemCategory.App },
        new() { FullPath = fakeTiaCnHelp, DisplayName = "TIA Portal V21.1 帮助", Category = DesktopItemCategory.App },
        new() { FullPath = fakeChromeUrl, DisplayName = "Google Chrome", Category = DesktopItemCategory.App },
    };
    var negCfg = new AppConfig();
    Check(!PinnedAppService.EnsureInitialized(negCfg, negativeOnlyDesktop, OnlyTmpRootExists, ValidFakeTarget)
        && negCfg.PinnedApps == null,
        "Strict TIA boundary & .url exclusion reject false matches and keep PinnedApps null when 0 found");

    // M02: Broken .lnk pointing to deleted EXE must be skipped cleanly in both default discovery and pinned Dock rendering
    var brokenDesktop = new List<DesktopItem>
    {
        new() { FullPath = fakeTia, DisplayName = "TIA Portal V21.1", Category = DesktopItemCategory.App }
    };
    string? BrokenShortcutTarget(string _) => Path.Combine(tmpRoot, "Uninstalled.exe");
    var brokenResolved = PinnedAppService.ResolveDefaultPinnedApps(brokenDesktop, OnlyTmpRootExists, BrokenShortcutTarget);
    Check(brokenResolved.Count == 0, "Broken .lnk pointing to missing EXE is skipped in default discovery");
    var brokenPinned = new List<PinnedAppEntry> { new() { DisplayName = "DeadApp", Path = fakeExtra } };
    var brokenBuilt = PinnedAppService.BuildDockItems(brokenPinned, [], loadMissingIcons: false, OnlyTmpRootExists, BrokenShortcutTarget);
    Check(brokenBuilt.Count == 0, "Broken pinned .lnk pointing to missing EXE is excluded from Dock");

    // Full positive discovery order
    var fakeDesktop = new List<DesktopItem>
    {
        new() { FullPath = fakeTiaHelp, DisplayName = "TIA Portal V21.1 Help", Category = DesktopItemCategory.App },
        new() { FullPath = fakeTia, DisplayName = "TIA Portal V21.1", Category = DesktopItemCategory.App },
        new() { FullPath = fakeWincc, DisplayName = "SIMATIC WinCC Explorer", Category = DesktopItemCategory.App },
        new() { FullPath = fakeOrca, DisplayName = "Orca", Category = DesktopItemCategory.App },
        new() { FullPath = fakeChromeUrl, DisplayName = "Google Chrome", Category = DesktopItemCategory.App },
        new() { FullPath = fakeChrome, DisplayName = "Google Chrome", Category = DesktopItemCategory.App },
    };

    var pinCfg = new AppConfig();
    Check(pinCfg.PinnedApps == null, "New AppConfig has null PinnedApps for initial seeding");
    Check(PinnedAppService.EnsureInitialized(pinCfg, fakeDesktop, OnlyTmpRootExists, ValidFakeTarget), "PinnedAppService seeds defaults when null");
    Check(pinCfg.PinnedApps!.Count == 4
        && pinCfg.PinnedApps[0].Path == fakeTia && pinCfg.PinnedApps[0].BuiltInId == "tia-v21.1"
        && pinCfg.PinnedApps[1].Path == fakeWincc && pinCfg.PinnedApps[1].BuiltInId == "wincc"
        && pinCfg.PinnedApps[2].Path == fakeOrca && pinCfg.PinnedApps[2].BuiltInId == "orca"
        && pinCfg.PinnedApps[3].Path == fakeChrome && pinCfg.PinnedApps[3].BuiltInId == "chrome",
        "Default pinned apps resolve TIA V21.1, WinCC, Orca, Chrome (.lnk not .url) in order with BuiltInIds");

    // M04: Built-in app self-healing across machines / renamed path while keeping exact order
    pinCfg.PinnedApps[2].Path = @"C:\Users\OtherUser\Desktop\Orca.lnk";
    var healedDock = PinnedAppService.BuildDockItems(pinCfg.PinnedApps, fakeDesktop, loadMissingIcons: false, out var healedMap, OnlyTmpRootExists, ValidFakeTarget);
    Check(healedMap.TryGetValue("orca", out var healedOrcaPath) && healedOrcaPath == fakeOrca
        && healedDock.Count == 4 && healedDock[2].FullPath == fakeOrca
        && PinnedAppService.ApplyHealedPaths(pinCfg, healedMap) && pinCfg.PinnedApps[2].Path == fakeOrca,
        "Built-in pinned app self-heals broken cross-machine path while preserving Dock order");

    Check(PinnedAppService.IsPinned(pinCfg, fakeTia), "IsPinned detects pinned app");
    Check(!PinnedAppService.Pin(pinCfg, "Dup", fakeTia), "Pin deduplicates existing app");
    Check(PinnedAppService.Pin(pinCfg, "Extra", fakeExtra) && pinCfg.PinnedApps.Count == 5, "Pin adds new app");

    // Insert a missing path and a broken .lnk between TIA and WinCC, verify Move skips both
    var fakeBrokenMid = Path.Combine(tmpRoot, "BrokenMid.lnk");
    File.WriteAllText(fakeBrokenMid, "");
    pinCfg.PinnedApps.Insert(1, new PinnedAppEntry { DisplayName = "Gone", Path = Path.Combine(tmpRoot, "Missing.lnk") });
    pinCfg.PinnedApps.Insert(2, new PinnedAppEntry { DisplayName = "BrokenMid", Path = fakeBrokenMid });
    string? ResolveWithBrokenMid(string p) => p.Equals(fakeBrokenMid, StringComparison.OrdinalIgnoreCase)
        ? Path.Combine(tmpRoot, "MissingTarget.exe")
        : fakeTargetExe;
    Check(PinnedAppService.Move(pinCfg, fakeTia, +1, OnlyTmpRootExists, ResolveWithBrokenMid),
        "Move right skips both missing files and broken .lnk targets");
    var builtDock = PinnedAppService.BuildDockItems(pinCfg.PinnedApps, fakeDesktop, loadMissingIcons: false, OnlyTmpRootExists, ResolveWithBrokenMid);
    Check(builtDock.Count == 5
        && builtDock[0].FullPath == fakeWincc
        && builtDock[1].FullPath == fakeTia
        && !builtDock[0].CanMoveLeft && builtDock[0].CanMoveRight
        && builtDock[4].CanMoveLeft && !builtDock[4].CanMoveRight,
        "BuildDockItems filters missing/broken paths and sets move flags");

    // R03: RestoreDefaults with zero matches must preserve existing pinned list
    var beforeRestoreCount = pinCfg.PinnedApps.Count;
    Check(!PinnedAppService.RestoreDefaults(pinCfg, [], OnlyTmpRootExists, ValidFakeTarget)
        && pinCfg.PinnedApps.Count == beforeRestoreCount,
        "RestoreDefaults preserves existing Dock when zero default apps are found");

    Check(PinnedAppService.Unpin(pinCfg, fakeTia) && !PinnedAppService.IsPinned(pinCfg, fakeTia), "Unpin removes target app");
    pinCfg.PinnedApps.Clear();
    Check(!PinnedAppService.EnsureInitialized(pinCfg, fakeDesktop, OnlyTmpRootExists, ValidFakeTarget) && pinCfg.PinnedApps.Count == 0,
        "Explicitly emptied PinnedApps is respected and not re-seeded");

    var pinCfgPath = Path.Combine(tmpRoot, "pin_config.json");
    Check(pinCfg.Save(pinCfgPath), "Atomic AppConfig.Save succeeds on new file");
    var firstJson = File.ReadAllText(pinCfgPath);
    pinCfg.WeatherCity = "无锡";
    Check(pinCfg.Save(pinCfgPath) && File.Exists(pinCfgPath + ".bak") && File.ReadAllText(pinCfgPath + ".bak") == firstJson,
        "Atomic AppConfig.Save replaces existing file and writes previous content to .bak");
    var reloadedPinCfg = AppConfig.Load(pinCfgPath);
    Check(reloadedPinCfg.WeatherCity == "无锡" && reloadedPinCfg.PinnedApps != null && reloadedPinCfg.PinnedApps.Count == 0,
        "Updated config and empty PinnedApps survive JSON save/load round-trip");

    var picture = Path.Combine(tmpRoot, "icon.png");
    var namedApp = new PinnedAppEntry { BuiltInId = "chrome", Path = fakeChrome, DisplayName = "工作浏览器", IconPath = picture };
    var customCfg = new AppConfig();
    Check(customCfg.TrySavePinnedApps([namedApp], pinCfgPath), "Save customized Dock");
    customCfg = AppConfig.Load(pinCfgPath);
    var copied = customCfg.PinnedApps!.Single().Copy();
    Check(copied.IconPath == picture && copied.DisplayName == namedApp.DisplayName && copied.BuiltInId == "chrome",
        "Custom icon, display name and built-in identity survive save, sanitize and snapshot");
    Check(!customCfg.TrySavePinnedApps([], tmpRoot) && customCfg.PinnedApps is { Count: 1 },
        "Invalid destination rolls back Dock changes");

    // 9. WPF STA regression checks without showing any windows or writing to the user's profile.
    Exception? animEx = null;
    bool animVerified = false;
    var animSta = new System.Threading.Thread(() =>
    {
        try
        {
            // Load the real resources, but never run the queued application startup on the test desktop.
            using var noStartup = System.Windows.Threading.Dispatcher.CurrentDispatcher.DisableProcessing();
            var app = new App();
            app.InitializeComponent();
            IslandChecks.View(Check);
            DesktopChecks.View(Check);
            WidgetChecks.View(Check);
            HardwareWidgetChecks.View(Check);
            Check(QQMusicSessionChecks.Run(), "QQ Music identity, playback controls and frozen thumbnail");
            var ico = PinnedAppService.LoadCustomIcon(Path.Combine(AppContext.BaseDirectory, "QingDesk.ico"));
            Check(ico is BitmapSource { IsFrozen: true, PixelWidth: >= 64 }, "Multi-size ICO selects a high resolution frame");
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96,
                System.Windows.Media.PixelFormats.Bgra32, null, new byte[] { 0, 0, 255, 255 }, 4)));
            using (var file = File.Create(picture)) png.Save(file);
            var candidate = PinnedAppService.BuildDockItems([copied], fakeDesktop, true, OnlyTmpRootExists, ValidFakeTarget).Single();
            Check(candidate.HasCustomIcon && candidate.Icon is { IsFrozen: true } && candidate.DisplayName == "工作浏览器",
                "Dock uses a frozen image independent of the desktop icon");
            File.Delete(picture);
            Check(!PinnedAppService.BuildDockItems([copied], fakeDesktop, false, OnlyTmpRootExists, ValidFakeTarget).Single().HasCustomIcon,
                "Missing picture releases its file and keeps the launch target");
            File.WriteAllText(picture, "damaged");
            Check(PinnedAppService.LoadCustomIcon(picture) == null, "Invalid image falls back without crashing");
            var editor = new DockSettingsDialog([copied]);
            editor.AddPaths([targetDir, fakeTargetExe, targetDir, Path.Combine(tmpRoot, "Missing")]);
            var content = (FrameworkElement)editor.Content;
            content.Measure(new Size(620, 510));
            content.Arrange(new Rect(0, 0, 620, 510));
            content.UpdateLayout();
            Check(editor.IconList.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem { ActualHeight: > 0 },
                "Dock editor renders its item template");
            editor.NameBox.Text = "更名预览";
            Check(editor.Entries[2].DisplayName == "更名预览", "The edited name follows its selected Dock entry");
            Check(editor.Entries.Count == 3 && editor.Entries[1].Path == targetDir && editor.Entries[2].Path == fakeTargetExe,
                "Dock editor adds folders and apps while ignoring duplicates and missing paths");
            editor.MoveUp.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(editor.Entries[1].Path == fakeTargetExe, "Dock editor reorders entries");
            editor.IconList.SelectedIndex = 0;
            editor.ResetIcon.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(editor.Entries[0].IconPath == null && copied.IconPath == picture, "Icon reset leaves original settings untouched until save");
            for (var i = 0; i < 3; i++) editor.Remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(editor.Entries.Count == 0 && !editor.Editor.IsEnabled && customCfg.PinnedApps is { Count: 1 },
                "Clearing the draft list leaves existing configuration intact");
            editor.Close();

            var frozenGroup = new System.Windows.Media.TransformGroup();
            frozenGroup.Children.Add(new System.Windows.Media.ScaleTransform(1, 1));
            frozenGroup.Children.Add(new System.Windows.Media.TranslateTransform(0, 0));
            frozenGroup.Freeze();

            var btn = new System.Windows.Controls.Button { RenderTransform = frozenGroup };
            QingDesk.Windows.DockCapsuleWindow.AnimateDockIcon(btn, 1.14, -3.0);
            QingDesk.Windows.DockCapsuleWindow.AnimateDockIcon(btn, 1.0, 0.0);
            animVerified = btn.RenderTransform is System.Windows.Media.TransformGroup tg && !tg.IsFrozen;
            app.Shutdown();
        }
        catch (Exception ex)
        {
            animEx = ex;
        }
    });
    animSta.SetApartmentState(System.Threading.ApartmentState.STA);
    animSta.Start();
    Check(animSta.Join(TimeSpan.FromSeconds(20)), "Dock editor and hover STA tests finish within timeout");
    if (animEx != null) throw new Exception("Dock STA checks failed", animEx);
    Check(animVerified, "Dock hover animation unfreezes frozen DataTemplate transform");

    // 10. Optional host-environment smoke checks (T03/T04: safe on any machine, bounded STA timeouts)
    if (Environment.GetEnvironmentVariable("QINGDESK_TEST_OFFLINE") != "1") CheckLocalClientsAndDesktop();
}
finally
{
    Directory.Delete(tmpRoot, true);
}

Console.WriteLine($"All {passed} checks passed!");

void CheckLocalClientsAndDesktop()
{
    var realDesktop = DesktopScanner.ScanDirectories(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
    var liveDefaults = PinnedAppService.ResolveDefaultPinnedApps(realDesktop);
    if (liveDefaults.Count > 0)
    {
        List<DockAppItem>? liveDockItems = null;
        var dockSta = new System.Threading.Thread(() =>
        {
            liveDockItems = PinnedAppService.BuildDockItems(liveDefaults, [], loadMissingIcons: true);
        });
        dockSta.SetApartmentState(System.Threading.ApartmentState.STA);
        dockSta.Start();
        Check(dockSta.Join(TimeSpan.FromSeconds(15)), "Live Dock STA icon extraction finishes within timeout");
        Check(liveDockItems != null && liveDockItems.Count == liveDefaults.Count && liveDockItems.All(d => d.Icon != null && d.Icon.Width > 0),
            $"Live Dock pinned icons extracted ({string.Join(", ", liveDockItems!.Select(d => $"{d.DisplayName}:{d.Icon?.Width}x{d.Icon?.Height}"))})");
    }

    var deskSample = Directory.EnumerateFileSystemEntries(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)).FirstOrDefault();
    if (deskSample != null)
    {
        System.Windows.Media.ImageSource? extracted = null;
        var sta = new System.Threading.Thread(() =>
        {
            extracted = QingDesk.Native.DesktopInterop.GetShellIcon(deskSample, Directory.Exists(deskSample));
        });
        sta.SetApartmentState(System.Threading.ApartmentState.STA);
        sta.Start();
        Check(sta.Join(TimeSpan.FromSeconds(15)), "Shell icon STA extraction finishes within timeout");
        Check(extracted != null && extracted.Width > 0, $"Shell icon STA extraction ({Path.GetFileName(deskSample)} -> {extracted?.Width}x{extracted?.Height})");
    }

    var clients = ConversationClientDetector.Detect();
    Console.WriteLine($"  Local clients: Antigravity={clients.Antigravity}, Codex={clients.Codex}");
    if (clients.Antigravity && File.Exists(ConversationService.DefaultAntigravityDbPath))
    {
        var liveAgy = ConversationService.GetAntigravityRecent(5);
        Check(liveAgy.Count <= 5, $"Live Antigravity DB read ({liveAgy.Count} rows)");
    }
    if (clients.Codex && File.Exists(ConversationService.DefaultCodexDbPath))
    {
        var liveCodex = ConversationService.GetCodexRecent(5);
        Check(liveCodex.Count <= 5, $"Live Codex DB read ({liveCodex.Count} rows)");
    }
}
