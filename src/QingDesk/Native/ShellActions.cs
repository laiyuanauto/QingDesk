using System.Runtime.InteropServices;
using System.Windows;

namespace QingDesk.Native;

internal static class ShellActions
{
    internal static async Task CopyTextAsync(string text)
    {
        if (!await CopyTextAsync(text, Clipboard.SetText))
            MessageBox.Show("无法写入剪贴板，请稍后重试。", "清桌", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    internal static async Task<bool> CopyTextAsync(string text, Action<string> write)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                write(text);
                return true;
            }
            catch (ExternalException) when (attempt == 0)
            {
                // Let the clipboard owner finish without blocking the WPF dispatcher.
                await Task.Delay(40);
            }
            catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException)
            {
                return false;
            }
        }
    }
}
