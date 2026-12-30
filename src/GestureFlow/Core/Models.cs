using System.Text.Json.Serialization;

namespace GestureFlow.Core;

public readonly record struct StrokePoint(double X, double Y)
{
    public double DistanceTo(StrokePoint p) => Math.Sqrt(Math.Pow(X - p.X, 2) + Math.Pow(Y - p.Y, 2));
}

public enum ActionKind { Application, Folder, Website, RingLauncher, DesktopDrawer, DockSettings }

public sealed class GestureRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "新手势";
    public bool Enabled { get; set; } = true;
    public ActionKind Kind { get; set; }
    public string Target { get; set; } = "";
    public string Arguments { get; set; } = "";
    public List<StrokePoint> Points { get; set; } = [];
    [JsonIgnore] public string KindLabel => Kind switch
    {
        ActionKind.Application => "软件",
        ActionKind.Folder => "文件夹",
        ActionKind.RingLauncher => "圆环面板",
        ActionKind.DesktopDrawer => "桌面抽屉",
        ActionKind.DockSettings => "Dock 设置",
        _ => "网站"
    };
    [JsonIgnore] public string EnabledLabel => Enabled ? "已启用" : "已停用";
    public GestureRule Copy() => new() { Id = Id, Name = Name, Enabled = Enabled, Kind = Kind, Target = Target, Arguments = Arguments, Points = [.. Points] };
}

public sealed class AppSettings
{
    public const string BuiltinRingTarget = "呼出 8 槽位圆环快捷面板";

    public static string? GetBuiltinTarget(ActionKind kind) => kind switch
    {
        ActionKind.RingLauncher => BuiltinRingTarget,
        ActionKind.DesktopDrawer => "展开桌面图标抽屉",
        ActionKind.DockSettings => "配置 Dock 图标",
        _ => null
    };

    public int Version { get; set; } = 1;
    public bool DesktopOnly { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public bool ShowTrail { get; set; } = true;
    public bool BypassFullscreen { get; set; } = true;
    public bool RingDefaultInitialized { get; set; }
    public double MinimumLength { get; set; } = 45;
    public double Threshold { get; set; } = 0.80;
    public List<string> ExcludedProcesses { get; set; } = [];
    public List<GestureRule> Rules { get; set; } = [];

    public static string? NormalizeProcessName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim().Trim('"');
        if (trimmed.Length == 0) return null;
        var name = Path.GetFileName(trimmed.Replace('/', '\\'));
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
    }

    public static AppSettings CreateDefault() => new()
    {
        RingDefaultInitialized = true,
        Rules =
        [
            new() { Name = "圆环快捷面板", Kind = ActionKind.RingLauncher, Target = BuiltinRingTarget, Points = Shapes.Preset("圆") },
            new() { Name = "文件资源管理器", Kind = ActionKind.Application, Target = "explorer.exe", Points = Shapes.Preset("←") },
            new() { Name = "打开浏览器", Kind = ActionKind.Website, Target = "https://www.bing.com", Points = Shapes.Preset("→") },
            new() { Name = "桌面文件夹", Kind = ActionKind.Folder, Target = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Points = Shapes.Preset("↑") },
            new() { Name = "打开记事本", Kind = ActionKind.Application, Target = "notepad.exe", Points = Shapes.Preset("↓") }
        ]
    };
}

public static class Shapes
{
    public static List<StrokePoint> Preset(string name) => name switch
    {
        "←" => [new(200, 100), new(20, 100)],
        "→" => [new(20, 100), new(200, 100)],
        "↑" => [new(100, 200), new(100, 20)],
        "↓" => [new(100, 20), new(100, 200)],
        "L" => [new(30, 20), new(30, 180), new(190, 180)],
        "V" => [new(20, 20), new(100, 180), new(180, 20)],
        "Z" => [new(20, 20), new(180, 20), new(20, 180), new(180, 180)],
        "圆" => Enumerable.Range(0, 65).Select(i => new StrokePoint(100 + 80 * Math.Sin(i * Math.PI / 32), 100 - 80 * Math.Cos(i * Math.PI / 32))).ToList(),
        _ => []
    };
}
