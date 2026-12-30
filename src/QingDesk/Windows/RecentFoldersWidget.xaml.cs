using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using QingDesk.Models;
using QingDesk.Native;
using QingDesk.Services;

namespace QingDesk.Windows;

public partial class RecentFoldersWidget : WidgetWindowBase
{
    private readonly DispatcherTimer _timer;
    private bool _refreshing;

    public RecentFoldersWidget(AppConfig config, double defaultLeft, double defaultTop)
        : base("recentFolders", config, defaultLeft, defaultTop)
    {
        InitializeComponent();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _timer.Tick += (_, _) => RefreshData();
        IsVisibleChanged += (_, _) =>
        {
            _timer.IsEnabled = IsVisible;
            if (IsVisible) RefreshData();
        };
        Closed += (_, _) => _timer.Stop();
    }

    internal override void RefreshData()
    {
        if (IsVisible) _ = RefreshAsync(RecentFoldersService.ScanAsync);
    }

    internal async Task RefreshAsync(Func<Task<List<RecentFolderItem>>> scan)
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var items = await scan();
            if (!IsVisible) return;
            FolderList.ItemsSource = items;
            EmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { Debug.WriteLine(ex.GetType().Name); }
        finally { _refreshing = false; }
    }

    private static void OpenFolder(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void FolderItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RecentFolderItem item }) OpenFolder(item.FullPath);
    }

    private void MenuOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: RecentFolderItem item }) OpenFolder(item.FullPath);
    }

    private async void MenuCopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: RecentFolderItem item }) await ShellActions.CopyTextAsync(item.FullPath);
    }
}
