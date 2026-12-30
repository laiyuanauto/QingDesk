using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QingDesk.Models;
using QingDesk.Native;
using QingDesk.Services;

namespace QingDesk.Windows;

public partial class ConversationsWidget : WidgetWindowBase
{
    private readonly Func<List<ConversationItem>> _loader;
    private readonly string _launchUri;
    private readonly DispatcherTimer _timer;
    private bool _refreshing;

    public ConversationsWidget(
        string widgetKey,
        string title,
        Color accentColor,
        string launchUri,
        Func<List<ConversationItem>> loader,
        AppConfig config,
        double defaultLeft,
        double defaultTop)
        : base(widgetKey, config, defaultLeft, defaultTop)
    {
        _loader = loader;
        _launchUri = launchUri;

        InitializeComponent();
        HeaderTitle.Text = title;
        AccentDot.Fill = new SolidColorBrush(accentColor);
        if (widgetKey == "orca") LaunchAppButton.Content = "打开 Orca";

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _timer.Tick += (_, _) => RefreshData();
        IsVisibleChanged += (_, _) =>
        {
            _timer.IsEnabled = IsVisible;
            if (IsVisible) RefreshData();
        };
        Closed += (_, _) => _timer.Stop();
    }

    internal override async void RefreshData()
    {
        if (!IsVisible || _refreshing) return;
        _refreshing = true;
        try
        {
            var items = await Task.Run(_loader);
            if (!IsVisible) return;
            ItemsList.ItemsSource = items;
            EmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { Debug.WriteLine(ex.GetType().Name); }
        finally { _refreshing = false; }
    }

    private void LaunchClient()
    {
        if (WidgetKey == "orca")
        {
            OpenOrca();
            return;
        }
        if (!ConversationClientDetector.HasProtocolHandler(WidgetKey))
        {
            MessageBox.Show("可查看本地对话记录。要从这里打开客户端，请先安装并注册对应的桌面版。",
                HeaderTitle.Text, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(_launchUri) { UseShellExecute = true });
        }
        catch
        {
            // Ignore if URI handler isn't registered on another machine.
        }
    }

    internal static void OpenOrca()
    {
        var exe = ConversationClientDetector.OrcaExe;
        try
        {
            foreach (var process in Process.GetProcessesByName("Orca"))
            {
                using (process)
                {
                    try
                    {
                        var handle = process.MainWindowHandle;
                        if (handle == 0 || !string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) continue;
                        if (IsIconic(handle)) ShowWindowAsync(handle, 9);
                        if (SetForegroundWindow(handle)) return;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
            }
            if (File.Exists(exe))
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) });
            else if (ConversationClientDetector.HasProtocolHandler("orca"))
                Process.Start(new ProcessStartInfo("orca://") { UseShellExecute = true });
            else throw new FileNotFoundException();
        }
        catch
        {
            MessageBox.Show("未能打开 Orca，请检查客户端是否安装。", "清桌", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);

    private void LaunchAppButton_Click(object sender, RoutedEventArgs e) => LaunchClient();

    private void ConversationItem_Click(object sender, RoutedEventArgs e) => LaunchClient();

    private void MenuOpenApp_Click(object sender, RoutedEventArgs e) => LaunchClient();

    private void MenuOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: ConversationItem item } || string.IsNullOrWhiteSpace(item.WorkspacePath)) return;
        try
        {
            if (!Directory.Exists(item.WorkspacePath)) throw new DirectoryNotFoundException("工作目录不存在或不可访问。");
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.WorkspacePath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开工作目录：\n{ex.Message}", "清桌", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void MenuCopyTitle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: ConversationItem item })
            await ShellActions.CopyTextAsync(item.Title);
    }
}
