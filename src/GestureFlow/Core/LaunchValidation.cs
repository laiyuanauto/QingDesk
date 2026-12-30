namespace GestureFlow.Core;

public static class LaunchValidation
{
    public static string? Validate(GestureRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Name)) return "请填写手势名称";
        if (AppSettings.GetBuiltinTarget(rule.Kind) != null) return null;
        if (string.IsNullOrWhiteSpace(rule.Target)) return "请选择操作目标";
        var target = Environment.ExpandEnvironmentVariables(rule.Target.Trim());
        if (rule.Kind == ActionKind.Website)
            return Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && !string.IsNullOrWhiteSpace(uri.Host) ? null : "网站地址需以 https:// 或 http:// 开头";
        if (rule.Kind == ActionKind.Folder) return Directory.Exists(target) ? null : "文件夹不存在，请重新选择";
        if (rule.Kind != ActionKind.Application) return "不支持的操作类型";
        if (!string.Equals(Path.GetExtension(target), ".exe", StringComparison.OrdinalIgnoreCase)) return "请选择 .exe 应用程序";
        if (Path.IsPathFullyQualified(target)) return File.Exists(target) ? null : "应用程序不存在，请重新选择";
        if (target.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "应用程序需使用绝对路径或 PATH 中的 exe 名称";
        return null;
    }
}
