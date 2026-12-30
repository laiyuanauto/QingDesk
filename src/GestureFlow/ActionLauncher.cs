using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace GestureFlow.App;

internal static class ActionLauncher
{
    public static async Task<string?> LaunchAsync(GestureRule rule, CancellationToken cancellationToken = default)
    {
        var error = LaunchValidation.Validate(rule);
        if (error is not null) throw new InvalidOperationException(error);
        if (AppSettings.GetBuiltinTarget(rule.Kind) != null) return null;
        var target = Environment.ExpandEnvironmentVariables(rule.Target.Trim());
        if (rule.Kind == ActionKind.Folder)
        {
            var activated = await ExplorerFolderLauncher.OpenAsync(target, cancellationToken);
            return activated ? null : "文件夹已打开，但 Windows 未允许前台激活，或你已切换到其他窗口。";
        }
        var start = new ProcessStartInfo(target) { UseShellExecute = true };
        if (rule.Kind == ActionKind.Application) start.Arguments = rule.Arguments;
        using var process = Process.Start(start);
        return null;
    }
}
