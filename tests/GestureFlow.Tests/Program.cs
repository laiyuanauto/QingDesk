using System.IO;
using GestureFlow.App;
using GestureFlow.Core;

if (args is ["--listener-self-test"]) return await ListenerSelfTest.RunAsync();
if (args.Length != 0) return 2;

var failures = new List<string>();
var passed = 0;
void Test(string name, Action test)
{
    try { test(); Console.WriteLine("PASS " + name); passed++; }
    catch (Exception ex) { failures.Add(name + ": " + ex.Message); Console.WriteLine("FAIL " + name + ": " + ex.Message); }
}
void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
GestureRule Rule(string name) => new() { Name = name, Kind = ActionKind.Application, Target = "notepad.exe", Points = Shapes.Preset(name) };
var shapes = new[] { "←", "→", "↑", "↓", "L", "V", "Z", "圆" };
var rules = shapes.Select(Rule).ToArray();
Test("desktop gestures work with visible and hidden shell icons", () =>
{
    foreach (var root in new[] { "Progman", "WorkerW" })
    foreach (var target in new[] { root, "WorkerW", "SHELLDLL_DefView", "SysListView32" })
        Assert(WindowInspection.IsDesktopSurface(root, target, 42, 42), $"desktop {root}/{target} missed");
});
Test("folder views taskbars widgets and non-shell windows keep their right clicks", () =>
{
    foreach (var (root, target, shell, owner) in new (string, string, uint, uint)[]
    {
        ("CabinetWClass", "SysListView32", 42, 42),
        ("CabinetWClass", "SHELLDLL_DefView", 42, 42),
        ("Shell_TrayWnd", "MSTaskSwWClass", 42, 42),
        ("Shell_SecondaryTrayWnd", "WorkerW", 42, 42),
        ("HwndWrapper[QingDesk]", "HwndWrapper[QingDesk]", 42, 9),
        ("Progman", "Edit", 42, 42),
        ("WorkerW", "WorkerW", 42, 9),
        ("Progman", "SHELLDLL_DefView", 0, 0),
        ("", "", 42, 42)
    })
    {
        var eligible = WindowInspection.IsDesktopSurface(root, target, shell, owner);
        var capture = new GestureCapture();
        Assert(capture.Process(PointerMessage.RightDown, new(1, 1), 0, true, eligible) == default, $"blocked {root}/{target}");
        Assert(capture.Process(PointerMessage.RightUp, new(1, 1), 20, true) == default, "release intercepted");
    }
});
Test("ordinary right click is suppressed then replayed exactly once", () =>
{
    var capture = new GestureCapture();
    Assert(capture.Process(PointerMessage.RightDown, new(10, 10), 0, true).Suppress, "down leaked");
    var up = capture.Process(PointerMessage.RightUp, new(12, 11), 100, true);
    Assert(up.Suppress && up.ReplayClick && !up.Complete && !capture.IsCapturing, "click not restored");
    Assert(!capture.Process(PointerMessage.RightUp, new(12, 11), 101, true).ReplayClick, "double replay");
});
Test("gesture suppresses menu and emits completed trajectory", () =>
{
    var capture = new GestureCapture(); capture.Process(PointerMessage.RightDown, new(0, 0), 0, true);
    var move = capture.Process(PointerMessage.Move, new(100, 0), 20, true);
    Assert(move.Preview && !move.Suppress, "cursor should keep moving");
    var up = capture.Process(PointerMessage.RightUp, new(200, 0), 30, true);
    Assert(up.Complete && up.Suppress && !up.ReplayClick && !up.Cancelled && capture.Snapshot().Last().X == 200, "bad completion");
});
Test("new press recovers a lost release without completing the abandoned stroke", () =>
{
    var capture = new GestureCapture();
    capture.Process(PointerMessage.RightDown, new(0, 0), 0, true);
    capture.Process(PointerMessage.Move, new(200, 0), 20, true);
    var down = capture.Process(PointerMessage.RightDown, new(500, 300), 100, true);
    Assert(down.Suppress && !down.Complete && !down.ReplayClick && capture.IsCapturing, "abandoned stroke produced an action");
    Assert(capture.Snapshot().SequenceEqual(new[] { new StrokePoint(500, 300) }), "old trajectory carried into new stroke");
    Assert(capture.Process(PointerMessage.Move, new(600, 300), 120, true).Preview, "new stroke preview missing");
    var up = capture.Process(PointerMessage.RightUp, new(700, 300), 140, true);
    Assert(up.Suppress && up.Complete && !up.Cancelled && !up.ReplayClick, "new stroke failed to complete");
});
Test("ordinary click after a lost release is replayed exactly once", () =>
{
    var capture = new GestureCapture();
    capture.Process(PointerMessage.RightDown, new(0, 0), 0, true);
    capture.Process(PointerMessage.Move, new(200, 0), 20, true);
    capture.Process(PointerMessage.RightDown, new(500, 300), 100, true);
    var up = capture.Process(PointerMessage.RightUp, new(502, 301), 120, true);
    Assert(up.Suppress && up.ReplayClick && !up.Complete, "abandoned gesture changed the new click");
    Assert(capture.Process(PointerMessage.RightUp, new(502, 301), 121, true) == default, "click replayed twice");
});
Test("ineligible new press abandons capture and passes both button events through", () =>
{
    foreach (var (enabled, eligible) in new[] { (false, true), (true, false), (false, false) })
    {
        var capture = new GestureCapture();
        capture.Process(PointerMessage.RightDown, new(0, 0), 0, true);
        capture.Process(PointerMessage.Move, new(100, 0), 20, true);
        var down = capture.Process(PointerMessage.RightDown, new(500, 300), 100, enabled, eligible);
        Assert(down == default && !capture.IsCapturing && capture.Snapshot().Length == 0, "ineligible press retained old capture");
        Assert(capture.Process(PointerMessage.Move, new(600, 300), 120, true) == default, "move revived discarded capture");
        Assert(capture.Process(PointerMessage.RightUp, new(600, 300), 140, true) == default, "unintercepted press lost its release");
    }
});
Test("new press clears prior cancellation and expired stroke timing", () =>
{
    var capture = new GestureCapture();
    capture.Process(PointerMessage.RightDown, new(0, 0), 0, true);
    capture.Process(PointerMessage.Move, new(100, 0), 20, true);
    capture.Cancel();
    capture.Process(PointerMessage.Move, new(200, 0), 16000, true);
    capture.Process(PointerMessage.RightDown, new(500, 300), 20000, true);
    Assert(capture.Process(PointerMessage.Move, new(600, 300), 20001, true).Preview, "cancellation or preview timing leaked into new stroke");
    var up = capture.Process(PointerMessage.RightUp, new(700, 300), 20020, true);
    Assert(up.Complete && !up.Cancelled && !up.ReplayClick, "new stroke inherited cancellation or timeout");
});
Test("manual reset discards capture and a later release cannot execute or replay", () =>
{
    var capture = new GestureCapture();
    capture.Process(PointerMessage.RightDown, new(0, 0), 0, true);
    capture.Process(PointerMessage.Move, new(100, 0), 20, true);
    capture.Cancel();
    capture.Reset();
    capture.Reset();
    Assert(!capture.IsCapturing && capture.Snapshot().Length == 0, "reset retained capture or trajectory");
    Assert(capture.Process(PointerMessage.Move, new(200, 0), 40, true) == default, "reset stroke still previewed");
    Assert(capture.Process(PointerMessage.RightUp, new(200, 0), 60, true) == default, "reset stroke still executed or replayed");
    capture.Process(PointerMessage.RightDown, new(500, 300), 80, true);
    var up = capture.Process(PointerMessage.RightUp, new(501, 301), 100, true);
    Assert(up.ReplayClick && !up.Complete && !up.Cancelled, "reset prevented the next ordinary click");
});
Test("disabled and own-window input passes through", () =>
{
    foreach (var (enabled, eligible) in new[] { (false, true), (true, false) })
    {
        var capture = new GestureCapture();
        Assert(!capture.Process(PointerMessage.RightDown, new(0, 0), 0, enabled, eligible).Suppress, "blocked down");
        Assert(!capture.Process(PointerMessage.RightUp, new(0, 0), 100, enabled, eligible).Suppress, "blocked up");
    }
});
Test("escape cancellation persists after key release", () =>
{
    var capture = new GestureCapture(); capture.Process(PointerMessage.RightDown, new(0, 0), 0, true);
    capture.Cancel();
    var result = capture.Process(PointerMessage.RightUp, new(100, 0), 50, true);
    Assert(result.Cancelled && result.Suppress && !result.ReplayClick, "Escape lost");
});
Test("pause during stroke cancels and still pairs right-up", () =>
{
    var capture = new GestureCapture(); capture.Process(PointerMessage.RightDown, new(0, 0), 0, true);
    var result = capture.Process(PointerMessage.RightUp, new(100, 0), 50, false);
    Assert(result.Cancelled && result.Suppress && !capture.IsCapturing, "pause left capture active");
});
Test("other mouse button cancels without blocking that button", () =>
{
    var capture = new GestureCapture(); capture.Process(PointerMessage.RightDown, new(0, 0), 0, true);
    Assert(!capture.Process(PointerMessage.OtherDown, new(0, 0), 30, true).Suppress, "other button blocked");
    Assert(capture.Process(PointerMessage.RightUp, new(100, 0), 50, true).Cancelled, "not cancelled");
});
Test("long hold times out", () =>
{
    var capture = new GestureCapture(); capture.Process(PointerMessage.RightDown, new(0, 0), 1000, true);
    Assert(capture.Process(PointerMessage.RightUp, new(100, 0), 17000, true).Cancelled, "timeout ignored");
});
Test("holding a paused stroke longer than 300ms preserves the full gesture", () =>
{
    var capture = new GestureCapture();
    capture.Process(PointerMessage.RightDown, new(0, 0), 1000, true);
    capture.Process(PointerMessage.Move, new(100, 0), 1020, true);
    Assert(!capture.HasExpired(1520) && !capture.HasExpired(3020) && capture.IsCapturing, "brief pause discarded the held stroke");
    Assert(capture.Process(PointerMessage.Move, new(200, 0), 3040, true).Preview, "drawing did not resume after pause");
    var up = capture.Process(PointerMessage.RightUp, new(300, 0), 3060, true);
    Assert(up.Complete && !up.Cancelled && !up.ReplayClick, "paused gesture did not complete normally");
    Assert(capture.Snapshot().SequenceEqual(new[] { new StrokePoint(0, 0), new StrokePoint(100, 0), new StrokePoint(200, 0), new StrokePoint(300, 0) }), "paused gesture lost trajectory points");
    Assert(GestureRecognizer.Recognize(capture.Snapshot(), rules).Rule?.Name == "→", "paused trajectory was not recognized");
});
Test("capture expiry preserves the exact 15 second boundary", () =>
{
    foreach (var elapsed in new[] { 14999L, 15000L, 15001L })
    {
        var capture = new GestureCapture();
        capture.Process(PointerMessage.RightDown, new(0, 0), 1000, true);
        var expired = elapsed > 15000;
        Assert(capture.HasExpired(1000 + elapsed) == expired, "incorrect expiry boundary at " + elapsed);
        var up = capture.Process(PointerMessage.RightUp, new(200, 0), 1000 + elapsed, true);
        Assert(up.Complete && up.Cancelled == expired && !up.ReplayClick, "completion disagrees with expiry boundary at " + elapsed);
        Assert(!capture.HasExpired(100000), "completed capture still reported expired");
    }
});
Test("a fresh press restarts the expiry clock after a lost release", () =>
{
    var capture = new GestureCapture();
    capture.Process(PointerMessage.RightDown, new(0, 0), 1000, true);
    Assert(capture.HasExpired(20000), "old stroke should have expired");
    capture.Process(PointerMessage.RightDown, new(500, 300), 20000, true);
    Assert(!capture.HasExpired(20000) && !capture.HasExpired(35000), "new stroke inherited its predecessor's timeout");
    Assert(capture.HasExpired(35001), "new stroke timeout did not use its new start time");
});
Test("idle and reset captures cannot expire", () =>
{
    var capture = new GestureCapture();
    Assert(!capture.HasExpired(100000), "idle capture reported expired");
    capture.Process(PointerMessage.RightDown, new(0, 0), 1000, true);
    Assert(capture.HasExpired(17000), "active capture should have expired");
    capture.Reset();
    Assert(!capture.HasExpired(17000) && !capture.HasExpired(100000), "reset capture reported expired");
});
Test("small jitter remains an ordinary click", () =>
{
    var capture = new GestureCapture(); capture.Process(PointerMessage.RightDown, new(100, 100), 0, true);
    for (var i = 1; i < 100; i++) capture.Process(PointerMessage.Move, new(100 + i % 8, 100), i, true);
    Assert(capture.Process(PointerMessage.RightUp, new(100, 100), 110, true).ReplayClick, "small jitter recognized");
});
Test("gesture returning to start still consumes context menu", () =>
{
    var capture = new GestureCapture(); capture.Process(PointerMessage.RightDown, new(0, 0), 0, true);
    capture.Process(PointerMessage.Move, new(150, 0), 40, true);
    var result = capture.Process(PointerMessage.RightUp, new(0, 0), 80, true);
    Assert(result.Complete && !result.ReplayClick, "closed path replayed click");
});
Test("preview throttled and memory bounded", () =>
{
    var capture = new GestureCapture(); capture.Process(PointerMessage.RightDown, new(0, 0), 0, true);
    Assert(capture.Process(PointerMessage.Move, new(100, 0), 20, true).Preview, "first preview missing");
    Assert(!capture.Process(PointerMessage.Move, new(110, 0), 21, true).Preview, "preview unbounded");
    for (var i = 0; i < 12000; i++) capture.Process(PointerMessage.Move, new(i * 3, 0), 22 + i, true);
    Assert(capture.Snapshot().Length <= 10000 && capture.Process(PointerMessage.RightUp, new(40000, 0), 14000, true).Cancelled, "overflow not cancelled");
});
foreach (var shape in shapes)
{
    Test("recognize " + shape + " at different scale/position", () =>
    {
        var stroke = Shapes.Preset(shape).Select(p => new StrokePoint(p.X * 2.3 - 1900, p.Y * 2.3 + 740)).ToArray();
        var result = GestureRecognizer.Recognize(stroke, rules);
        Assert(result.Rule?.Name == shape, result.Message + " " + result.Score);
    });
}
Test("jittery right line with uneven sampling", () =>
{
    var points = new List<StrokePoint> { new(0, 100) };
    for (var i = 1; i < 80; i++) points.Add(new(i * i / 20.0, 100 + Math.Sin(i) * 3));
    Assert(GestureRecognizer.Recognize(points, rules).Rule?.Name == "→", "jitter not tolerated");
});
Test("direction matters", () => Assert(GestureRecognizer.Recognize(Shapes.Preset("←"), [Rule("→")]).Rule is null, "reverse triggered"));
Test("short click does not trigger", () => Assert(!GestureRecognizer.Recognize([new(0, 0), new(8, 2)], rules).IsMatch, "click matched"));
Test("stationary repeated points", () => Assert(GestureRecognizer.Normalize(Enumerable.Repeat(new StrokePoint(1, 1), 100).ToArray()).Length == 0, "degenerate stroke"));
Test("nonfinite points rejected", () => Assert(!GestureRecognizer.Recognize([new(0, 0), new(double.NaN, 10)], rules).IsMatch, "NaN matched"));
Test("disabled rule ignored", () => { var rule = Rule("L"); rule.Enabled = false; Assert(!GestureRecognizer.Recognize(Shapes.Preset("L"), [rule]).IsMatch, "disabled matched"); });
Test("duplicate shapes refuse action", () => Assert(!GestureRecognizer.Recognize(Shapes.Preset("L"), [Rule("L"), Rule("L")]).IsMatch, "ambiguous match"));
Test("unknown diagonal rejected", () => Assert(!GestureRecognizer.Recognize([new(0, 0), new(200, 200)], rules).IsMatch, "diagonal matched"));
Test("spurious direction changes rejected", () => Assert(!GestureRecognizer.Recognize([new(0, 0), new(200, 0), new(0, 0), new(200, 0), new(0, 0)], rules).IsMatch, "scribble matched"));
Test("duplicate points resample safely", () => Assert(GestureRecognizer.Recognize([new(0, 0), new(0, 0), new(100, 0), new(100, 0)], rules).Rule?.Name == "→", "duplicates broke recognizer"));
Test("website validation rejects scripts and accepts HTTPS", () =>
{
    var rule = Rule("L"); rule.Kind = ActionKind.Website;
    rule.Target = "javascript:alert(1)"; Assert(LaunchValidation.Validate(rule) is not null, "javascript accepted");
    rule.Target = "file:///C:/Windows"; Assert(LaunchValidation.Validate(rule) is not null, "file URL accepted");
    rule.Target = "https://example.com/path?q=hello"; Assert(LaunchValidation.Validate(rule) is null, "https rejected");
});
Test("application validation rejects shell snippets", () => { var rule = Rule("L"); rule.Target = "echo hi & calc"; Assert(LaunchValidation.Validate(rule) is not null, "command accepted"); });
Test("application validation rejects drive-relative and root-relative names before file lookup", () =>
{
    var rule = Rule("L");
    Assert(LaunchValidation.Validate(rule) is null, "bare exe name rejected");
    foreach (var path in new[] { "C:notepad.exe", @"\notepad.exe", @"subfolder\notepad.exe" })
    {
        rule.Target = path;
        Assert(LaunchValidation.Validate(rule)?.Contains("绝对路径") == true, "path accepted or looked up: " + path);
    }
});
Test("missing folder reported", () => { var rule = Rule("L"); rule.Kind = ActionKind.Folder; rule.Target = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()); Assert(LaunchValidation.Validate(rule) is not null, "missing accepted"); });
Test("folder identity ignores case and ending directory separator", () =>
{
    Assert(FolderPathIdentity.Matches(@"C:\Work\Reports", @"c:\work\REPORTS\"), "same folder not matched");
    Assert(FolderPathIdentity.Matches(@"C:\Work\Reports\", "C:/Work/Reports"), "alternate separator not matched");
});
Test("folder identity preserves Chinese spaces hash and percent in filesystem paths", () =>
{
    const string path = @"C:\资料\项目 A#100%";
    Assert(FolderPathIdentity.Matches(path, path + @"\"), "valid path characters changed");
    Assert(!FolderPathIdentity.Matches(path, @"C:\资料\项目 A"), "hash treated as a URI fragment");
});
Test("folder identity decodes Explorer file URLs", () =>
{
    Assert(FolderPathIdentity.Matches(@"C:\资料\项目 A#100%", "file:///C:/%E8%B5%84%E6%96%99/%E9%A1%B9%E7%9B%AE%20A%23100%25"), "escaped file URL not matched");
});
Test("folder identity decodes file URLs once and leaves literal percent20 intact", () =>
{
    const string literal = @"C:\Work\literal%20folder";
    Assert(FolderPathIdentity.Matches(literal, "file:///C:/Work/literal%2520folder"), "literal percent20 not preserved");
    Assert(FolderPathIdentity.Matches(literal, literal), "plain path was URL decoded");
    Assert(!FolderPathIdentity.Matches(literal, "file:///C:/Work/literal%20folder"), "space confused with literal percent20");
    Assert(!FolderPathIdentity.Matches(@"C:\Work\literal folder", "file:///C:/Work/literal%2520folder"), "file URL decoded twice");
});
Test("folder identity distinguishes same folder names under different parents", () =>
{
    Assert(!FolderPathIdentity.Matches(@"C:\Client-A\Reports", @"C:\Client-B\Reports"), "matched caption instead of full path");
    Assert(!FolderPathIdentity.Matches(@"C:\Client-A\Reports", @"D:\Client-A\Reports"), "different drive matched");
});
Test("folder identity matches drive roots", () =>
{
    Assert(FolderPathIdentity.Matches(@"C:\", "c:/"), "drive root separator not normalized");
    Assert(FolderPathIdentity.Matches(@"C:\", "file:///C:/"), "drive root file URL not matched");
    Assert(!FolderPathIdentity.Matches(@"C:\", @"C:\Work"), "root matched a descendant");
});
Test("folder identity matches UNC paths and share roots", () =>
{
    Assert(FolderPathIdentity.Matches(@"\\server\share\Reports", @"\\SERVER\SHARE\reports\"), "UNC path not normalized");
    Assert(FolderPathIdentity.Matches(@"\\server\share\Reports", "file://server/share/Reports"), "UNC file URL not matched");
    Assert(FolderPathIdentity.Matches(@"\\server\share", @"\\server\share\"), "UNC share root trailing slash changed identity");
    Assert(!FolderPathIdentity.Matches(@"\\server\share\Reports", @"\\other-server\share\Reports"), "different UNC server matched");
});
Test("folder identity rejects empty non-file and relative locations", () =>
{
    foreach (var location in new string?[] { null, "", " ", "https://example.com/Reports", "shell:Downloads", "shell:::{679f85cb-0220-4080-b29b-5540cc05aab6}", "Reports", @".\Reports", @"C:Reports", @"\Reports" })
        Assert(!FolderPathIdentity.Matches(@"C:\Work\Reports", location), "invalid location matched: " + location);
    Assert(!FolderPathIdentity.Matches("", ""), "two empty paths matched");
    Assert(!FolderPathIdentity.Matches("Reports", "Reports"), "two relative paths matched");
    Assert(!FolderPathIdentity.Matches("https://example.com/Reports", "https://example.com/Reports"), "two non-file URLs matched");
});
var directory = Path.Combine(Path.GetTempPath(), "GestureFlow-tests-" + Guid.NewGuid());
Directory.CreateDirectory(directory);
try
{
    Test("configuration roundtrip and atomic backup", () =>
    {
        var store = new SettingsStore(Path.Combine(directory, "settings.json"));
        var settings = AppSettings.CreateDefault(); settings.Rules[0].Name = "中文路径测试";
        store.Save(settings); var actual = store.Load();
        Assert(actual.Rules[0].Name == "中文路径测试" && actual.Rules.Count == 5, "roundtrip failed");
        settings.Enabled = false; store.Save(settings);
        Assert(File.Exists(store.FilePath + ".bak") && !store.Load().Enabled, "backup or persisted pause missing");
        Assert(Directory.GetFiles(directory, "settings.json*.tmp").Length == 0, "temporary file leftover");
    });
    Test("corrupt configuration recovers backup preserving evidence", () =>
    {
        var store = new SettingsStore(Path.Combine(directory, "corrupt.json"));
        var original = AppSettings.CreateDefault();
        original.Rules[0].Name = "备份中的手势";
        store.Save(original);
        store.Save(original);
        var backup = File.ReadAllText(store.FilePath + ".bak");
        File.WriteAllText(store.FilePath, "broken!");
        var loaded = store.Load();
        Assert(loaded.Rules[0].Name == "备份中的手势" && store.LoadWarning is not null, "backup not restored");
        Assert(File.ReadAllText(Directory.GetFiles(directory, "corrupt.json.unreadable-*").Single()) == "broken!", "original not preserved");
        loaded.Rules[0].Name = "刚保存的手势";
        store.Save(loaded);
        Assert(File.ReadAllText(store.FilePath + ".bak") == backup, "damaged primary overwrote good backup");
        Assert(store.Load().Rules[0].Name == "刚保存的手势" && store.LoadWarning == null, "recovery not committed");
        store.Save(loaded);
        Assert(new SettingsStore(store.FilePath + ".bak").Load().Rules[0].Name == "刚保存的手势", "backup rotation did not resume");
    });
    Test("locked gesture configuration loads safely and preserves the original on first save", () =>
    {
        var store = new SettingsStore(Path.Combine(directory, "locked.json"));
        var settings = AppSettings.CreateDefault();
        settings.Threshold = 0.87;
        store.Save(settings);
        using (File.Open(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert(!store.Load().Enabled && store.LoadWarning != null, "lock without backup should pause");
        File.Copy(store.FilePath, store.FilePath + ".bak");
        File.WriteAllText(store.FilePath, "locked original");
        AppSettings restored;
        using (File.Open(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            restored = store.Load();
        Assert(restored.Threshold == 0.87 && store.LoadWarning != null, "lock did not fall back to backup");
        store.Save(restored);
        Assert(new SettingsStore(store.FilePath + ".bak").Load().Threshold == 0.87, "backup was lost");
        Assert(Directory.GetFiles(directory, "locked.json.unreadable-*").Any(p => File.ReadAllText(p) == "locked original"), "locked original was lost");
    });
    Test("corrupt configuration without backup starts paused", () =>
    {
        var store = new SettingsStore(Path.Combine(directory, "bad.json")); File.WriteAllText(store.FilePath, "{}");
        File.WriteAllText(store.FilePath, "not-json");
        Assert(!store.Load().Enabled, "unsafe fallback");
    });
    Test("null entries produce recoverable configuration error", () =>
    {
        var store = new SettingsStore(Path.Combine(directory, "null.json")); File.WriteAllText(store.FilePath, "{\"Rules\":[null]}");
        Assert(!store.Load().Enabled, "null not handled");
    });
    Test("legacy v1 configuration seeds default circle RingLauncher rule once and preserves existing rules", () =>
    {
        var store = new SettingsStore(Path.Combine(directory, "legacy-v1.json"));
        var legacyJson = """
        {
          "Version": 1,
          "Enabled": true,
          "ShowTrail": true,
          "MinimumLength": 45,
          "Threshold": 0.8,
          "Rules": [
            { "Id": "11111111-1111-1111-1111-111111111111", "Name": "自定义浏览器", "Enabled": true, "Kind": "Application", "Target": "notepad.exe", "Arguments": "", "Points": [{"X":0,"Y":0},{"X":100,"Y":0}] }
          ]
        }
        """;
        File.WriteAllText(store.FilePath, legacyJson);
        var loaded = store.Load();
        Assert(loaded.DesktopOnly, "legacy configuration enabled global gestures");
        Assert(loaded.BypassFullscreen && loaded.ExcludedProcesses.Count == 0, "legacy defaults wrong");
        Assert(loaded.Rules.Count == 2 && loaded.Rules[0].Kind == ActionKind.RingLauncher && loaded.Rules[1].Name == "自定义浏览器", "circle RingLauncher rule was not seeded cleanly");

        // Deleting the seeded RingLauncher rule later must not re-add it against user choice.
        loaded.Rules.RemoveAll(r => r.Kind == ActionKind.RingLauncher);
        store.Save(loaded);
        var reloaded = store.Load();
        Assert(reloaded.Rules.Count == 1 && reloaded.Rules.All(r => r.Kind != ActionKind.RingLauncher), "deleted RingLauncher rule re-seeded unexpectedly");
    });
    Test("desktop-only defaults can be changed to global and restored", () =>
    {
        var store = new SettingsStore(Path.Combine(directory, "scope.json"));
        var settings = store.Load();
        Assert(settings.DesktopOnly, "new configuration started in global mode");
        settings.DesktopOnly = false;
        store.Save(settings);
        Assert(!store.Load().DesktopOnly, "global setting lost");
        settings.DesktopOnly = true;
        store.Save(settings);
        Assert(store.Load().DesktopOnly, "desktop setting lost");
    });
    Test("drawer and Dock gestures validate and roundtrip as distinct built-in actions", () =>
    {
        var store = new SettingsStore(Path.Combine(directory, "builtins.json"));
        var settings = new AppSettings { RingDefaultInitialized = true };
        foreach (var (kind, shape) in new[] { (ActionKind.DesktopDrawer, "L"), (ActionKind.DockSettings, "V") })
        {
            var rule = new GestureRule { Name = shape, Kind = kind, Points = Shapes.Preset(shape) };
            Assert(LaunchValidation.Validate(rule) == null, "built-in required an external target");
            rule.Target = "notepad.exe";
            settings.Rules.Add(rule);
        }
        store.Save(settings);
        var loaded = store.Load();
        Assert(loaded.Rules.Count == 2 && store.LoadWarning == null, "built-ins failed to load");
        var drawer = GestureRecognizer.Recognize(Shapes.Preset("L"), loaded.Rules).Rule;
        var dock = GestureRecognizer.Recognize(Shapes.Preset("V"), loaded.Rules).Rule;
        Assert(drawer is { Kind: ActionKind.DesktopDrawer, Target: "展开桌面图标抽屉" }, "drawer action or target lost");
        Assert(dock is { Kind: ActionKind.DockSettings, Target: "配置 Dock 图标" }, "Dock action or target lost");
    });
    Test("excluded processes normalize paths extensions and deduplicate case-insensitively", () =>
    {
        var store = new SettingsStore(Path.Combine(directory, "excluded.json"));
        var settings = AppSettings.CreateDefault();
        settings.ExcludedProcesses = ["mstsc", "MSTSC.EXE", "\"C:\\Program Files\\Blender\\blender.exe\"", "  ", "D:/CAD/acad"];
        store.Save(settings);
        var loaded = store.Load();
        Assert(loaded.ExcludedProcesses.SequenceEqual(["mstsc.exe", "blender.exe", "acad.exe"], StringComparer.OrdinalIgnoreCase), "excluded process normalization failed");
    });
}
finally { Directory.Delete(directory, true); }

Test("desktop press, integer mouse moves and release select the ring at 150 percent DPI", () =>
{
    var settings = AppSettings.CreateDefault();
    var capture = new GestureCapture();
    var points = Enumerable.Range(0, 65).Select(i => new StrokePoint(
        (int)(1450 + 115 * Math.Sin(i * Math.PI / 32)),
        (int)(710 - 115 * Math.Cos(i * Math.PI / 32)))).ToArray();
    var desktop = WindowInspection.IsDesktopSurface("Progman", "SHELLDLL_DefView", 42, 42);
    Assert(capture.Process(PointerMessage.RightDown, points[0], 0, settings.Enabled, desktop).Suppress, "down missed");
    for (int i = 1; i < points.Length; i++)
        capture.Process(PointerMessage.Move, points[i], i * 14, true, activationDistance: 33);
    var up = capture.Process(PointerMessage.RightUp, points[^1], 930, true, activationDistance: 33);
    Assert(up.Complete && !up.Cancelled && !up.ReplayClick, "no completed gesture");
    var match = GestureRecognizer.Recognize(capture.Snapshot(), settings.Rules, settings.Threshold, settings.MinimumLength * 1.5);
    Assert(match.Rule?.Kind == ActionKind.RingLauncher, "unexpected action: " + match.Message);
});
Test("circle gesture recognizes clockwise and counter-clockwise from any starting angle", () =>
{
    var defaults = AppSettings.CreateDefault();
    foreach (var direction in new[] { 1.0, -1.0 })
    {
        foreach (var startAngle in new[] { 0.0, Math.PI / 2, Math.PI, 3 * Math.PI / 2 })
        {
            var stroke = Enumerable.Range(0, 60)
                .Select(i =>
                {
                    var theta = startAngle + direction * (i * 2 * Math.PI / 59.0);
                    return new StrokePoint(300 + 95 * Math.Sin(theta), 300 - 85 * Math.Cos(theta));
                })
                .ToArray();
            var match = GestureRecognizer.Recognize(stroke, defaults.Rules);
            Assert(match.IsMatch && match.Rule!.Kind == ActionKind.RingLauncher, $"circle failed at dir={direction}, angle={startAngle}: {match.Message} ({match.Score})");
        }
    }

    // Slightly unclosed hand-drawn circle (~330 degrees) also triggers RingLauncher.
    var almostClosed = Enumerable.Range(0, 55)
        .Select(i =>
        {
            var theta = -i * (330.0 * Math.PI / 180.0) / 54.0;
            return new StrokePoint(400 + 90 * Math.Cos(theta), 400 + 90 * Math.Sin(theta));
        })
        .ToArray();
    var almostMatch = GestureRecognizer.Recognize(almostClosed, defaults.Rules);
    Assert(almostMatch.IsMatch && almostMatch.Rule!.Kind == ActionKind.RingLauncher, "slightly unclosed circle failed: " + almostMatch.Message);
    var circle = defaults.Rules.Single(r => r.Kind == ActionKind.RingLauncher);
    var similarity = GestureRecognizer.Similarity(circle.Points, almostClosed);
    Assert(similarity >= 0.91 && similarity == GestureRecognizer.Similarity(almostClosed, circle.Points), "asymmetric circle similarity");
    var candidate = Rule("圆");
    candidate.Enabled = false;
    candidate.Points = [.. almostClosed];
    Assert(GestureRecognizer.FindConflict(candidate, defaults.Rules) == circle, "enabling a duplicate was allowed");
    Assert(GestureRecognizer.FindConflict(circle.Copy(), defaults.Rules) == null, "editing a rule conflicted with itself");
    circle.Enabled = false;
    Assert(GestureRecognizer.FindConflict(candidate, defaults.Rules) == null, "disabled rule blocked re-enabling");
});

Test("high-DPI scaled activationDistance prevents 4K micro-movement from swallowing right click", () =>
{
    var capture = new GestureCapture();
    const double highDpiActivation = 44.0; // 200% DPI
    capture.Process(PointerMessage.RightDown, new(100, 100), 0, true, activationDistance: highDpiActivation);
    Assert(!capture.Process(PointerMessage.Move, new(130, 105), 25, true, activationDistance: highDpiActivation).Preview, "30px physical move on 200% DPI prematurely started gesture");
    var up = capture.Process(PointerMessage.RightUp, new(130, 105), 60, true, activationDistance: highDpiActivation);
    Assert(up.ReplayClick && !up.Complete, "high-DPI ordinary right click was swallowed");

    capture.Process(PointerMessage.RightDown, new(100, 100), 100, true, activationDistance: highDpiActivation);
    Assert(capture.Process(PointerMessage.Move, new(160, 100), 130, true, activationDistance: highDpiActivation).Preview, "stroke exceeding scaled activation failed to preview");
    var gestureUp = capture.Process(PointerMessage.RightUp, new(220, 100), 160, true, activationDistance: highDpiActivation);
    Assert(gestureUp.Complete && !gestureUp.ReplayClick && !gestureUp.Cancelled, "high-DPI gesture failed to complete");
});

Console.WriteLine($"\n{passed} passed, {failures.Count} failed");
return failures.Count == 0 ? 0 : 1;
