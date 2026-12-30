using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using QingDesk.Models;
using QingDesk.Native;
using QingDesk.Services;

namespace QingDesk.Windows;

public partial class DesktopDrawerWindow : Window
{
    private IReadOnlyList<DesktopItem> _allItems = [];
    private IReadOnlyList<DesktopItem> _filteredItems = [];
    private long _propertiesGraceUntil;
    private DateTime _lastClosedUtc = DateTime.MinValue;

    internal bool WasJustClosed => (DateTime.UtcNow - _lastClosedUtc).TotalMilliseconds < 240;
    internal bool AllowClose { get; set; }

    public Func<string, bool>? IsPathPinned { get; set; }
    public event Action<DesktopItem>? TogglePinRequested;

    public DesktopDrawerWindow()
    {
        InitializeComponent();
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(-1),
            UseAeroCaptionButtons = false
        });
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DesktopInterop.ApplyLightAcrylicGlass(this, abgrTint: 0xCCF7F9FC, rounded: true, subtleBorder: true);
        DesktopInterop.MarkToolWindow(this);
    }

    internal void UpdateItems(IReadOnlyList<DesktopItem> items)
    {
        _allItems = items;
        ApplyFilter();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            // Prevent Alt+F4 from permanently destroying the reusable drawer window.
            e.Cancel = true;
            Dismiss();
            return;
        }
        base.OnClosing(e);
    }

    internal void OpenAboveDock()
    {
        _propertiesGraceUntil = 0;
        var work = SystemParameters.WorkArea;
        Width = Math.Min(780, Math.Max(360, work.Width - 36));
        Height = Math.Min(530, Math.Max(280, work.Height - 108));
        Left = Math.Round(work.Left + (work.Width - Width) / 2.0);
        Top = Math.Round(Math.Max(work.Top + 18, work.Bottom - Height - 84));

        SearchBox.Text = "";
        FilterAll.IsChecked = true;
        GridScroll.ScrollToTop();
        ApplyFilter();

        Opacity = 0;
        Show();
        Activate();
        SearchBox.Focus();

        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    internal void Dismiss()
    {
        if (!IsVisible) return;
        _lastClosedUtc = DateTime.UtcNow;
        Hide();
    }

    private void ApplyFilter()
    {
        if (!IsLoaded && IconsList == null) return;

        DesktopItemCategory? category = null;
        if (FilterApp?.IsChecked == true) category = DesktopItemCategory.App;
        else if (FilterFolder?.IsChecked == true) category = DesktopItemCategory.Folder;
        else if (FilterFile?.IsChecked == true) category = DesktopItemCategory.File;

        var query = SearchBox?.Text ?? "";
        _filteredItems = DesktopScanner.Filter(_allItems, query, category);

        IconsList.ItemsSource = _filteredItems;
        CountText.Text = string.IsNullOrWhiteSpace(query) && !category.HasValue
            ? $"{_allItems.Count} 项"
            : $"{_filteredItems.Count} / {_allItems.Count} 项";
        EmptyState.Visibility = _filteredItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LaunchItem(DesktopItem item)
    {
        try
        {
            Dismiss();
            Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开“{item.DisplayName}”：\n{ex.Message}", "清桌", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var hasText = !string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearSearchBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        ApplyFilter();
    }

    private void ClearSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

    private void IconTile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DesktopItem item })
            LaunchItem(item);
    }

    private void TileContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        foreach (var child in menu.Items)
        {
            if (child is MenuItem { Name: "PinMenuItem", Tag: DesktopItem item } pinItem)
            {
                var pinned = IsPathPinned?.Invoke(item.FullPath) == true;
                pinItem.Header = pinned ? "从桌面 Dock 移除" : "固定到桌面 Dock";
                break;
            }
        }
    }

    private void MenuOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DesktopItem item })
            LaunchItem(item);
    }

    private void MenuTogglePin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DesktopItem item })
            TogglePinRequested?.Invoke(item);
    }

    private void MenuReveal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: DesktopItem item }) return;
        try
        {
            Dismiss();
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FullPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法定位“{item.DisplayName}”：\n{ex.Message}", "清桌", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void MenuCopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: DesktopItem item }) return;
        await ShellActions.CopyTextAsync(item.FullPath);
    }

    private void MenuProperties_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: DesktopItem item }) return;
        // Shell extensions may activate the properties dialog after ShellExecuteEx returns.
        _propertiesGraceUntil = Environment.TickCount64 + 1200;
        if (!DesktopInterop.ShowFileProperties(this, item.FullPath)) _propertiesGraceUntil = 0;
    }

    private void OpenDesktopDir_Click(object sender, RoutedEventArgs e)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!Directory.Exists(desktop)) return;
        try
        {
            Dismiss();
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{desktop}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开桌面目录：\n{ex.Message}", "清桌", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (!string.IsNullOrEmpty(SearchBox.Text))
                SearchBox.Text = "";
            else
                Dismiss();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _filteredItems.Count > 0 && SearchBox.IsFocused)
        {
            LaunchItem(_filteredItems[0]);
            e.Handled = true;
        }
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (Environment.TickCount64 >= _propertiesGraceUntil) Dismiss();
        _propertiesGraceUntil = 0;
    }
}
