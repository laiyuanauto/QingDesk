using System.Diagnostics;
using GestureFlow.App.Ring;
using Microsoft.Win32;

namespace GestureFlow.App;

public partial class MainWindow : Window
{
    private static readonly SolidColorBrush ActiveNavBrush = CreateFrozenBrush(31, 54, 57);
    private GestureHost Host { get; }
    public bool IsSettingsPageActive { get; private set; }

    internal MainWindow(GestureHost host)
    {
        Host = host;
        InitializeComponent();
        PracticeCanvas.StrokeCompleted += PracticeStroke;
        ThresholdSlider.ValueChanged += (_, _) => UpdateParameterText();
        LengthSlider.ValueChanged += (_, _) => UpdateParameterText();
        IsVisibleChanged += (_, _) => Host.SyncListenerUiTimer();
        RefreshView();
        UpdateLastLog(Host.LastLogText);
        Navigate("library");
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public void RefreshView()
    {
        RulesList.ItemsSource = null; RulesList.ItemsSource = Host.Settings.Rules;
        CountText.Text = $"{Host.Settings.Rules.Count(r => r.Enabled)} 个已启用 / {Host.Settings.Rules.Count} 个手势";
        EmptyText.Visibility = Host.Settings.Rules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = !Host.Settings.Enabled ? "○  手势识别已暂停" :
            Host.Settings.DesktopOnly ? "●  仅在桌面识别" : "●  全局识别已开启";
        StatusText.Foreground = Host.Settings.Enabled ? (Brush)FindResource("AccentBrush") : (Brush)FindResource("MutedBrush");
        ToggleButton.Content = Host.Settings.Enabled ? "暂停识别" : "恢复识别";
        DesktopOnlyCheck.IsChecked = Host.Settings.DesktopOnly;
        TrailCheck.IsChecked = Host.Settings.ShowTrail;
        BypassFullscreenCheck.IsChecked = Host.Settings.BypassFullscreen;
        ThresholdSlider.Value = Host.Settings.Threshold;
        LengthSlider.Value = Host.Settings.MinimumLength;
        UpdateParameterText();
        ExcludedProcessesInput.Text = string.Join(", ", Host.Settings.ExcludedProcesses);
        ConfigPathText.Text = Host.Store.FilePath;
        RefreshRingPage();
    }

    public void RefreshRingPage()
    {
        var cfg = Host.RingStore.Config;
        RingPopupAtCursorCheck.IsChecked = cfg.PopupAtCursor;
        RingPinCheck.IsChecked = cfg.PinRing;
        RingCountText.Text = $"已配置 {cfg.Slots.Count(s => !s.IsEmpty)} / 8 个快捷槽位";
        RingSlotsList.ItemsSource = null;
        RingSlotsList.ItemsSource = cfg.Slots;
    }

    private void Navigate(string page)
    {
        LibraryPage.Visibility = page == "library" ? Visibility.Visible : Visibility.Collapsed;
        RingPage.Visibility = page == "ring" ? Visibility.Visible : Visibility.Collapsed;
        PracticePage.Visibility = page == "practice" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;
        IsSettingsPageActive = page == "settings";
        PageTitle.Text = page switch { "ring" => "圆环面板", "practice" => "练习画板", "settings" => "偏好设置", _ => "手势库" };
        foreach (var button in new[] { LibraryNav, RingNav, PracticeNav, SettingsNav })
        {
            button.Background = Brushes.Transparent;
            button.Foreground = (Brush)FindResource("MutedBrush");
        }
        var active = page switch { "ring" => RingNav, "practice" => PracticeNav, "settings" => SettingsNav, _ => LibraryNav };
        active.Background = ActiveNavBrush;
        active.Foreground = (Brush)FindResource("AccentBrush");
        if (page == "ring") RefreshRingPage();
        Host.SyncListenerUiTimer();
    }

    private void Library_Click(object sender, RoutedEventArgs e) => Navigate("library");
    private void Ring_Click(object sender, RoutedEventArgs e) => Navigate("ring");
    private void Practice_Click(object sender, RoutedEventArgs e) => Navigate("practice");
    private void Settings_Click(object sender, RoutedEventArgs e) => Navigate("settings");
    private void RepairListener_Click(object sender, RoutedEventArgs e) => Host.RepairMouseListener();
    private void ShowRing_Click(object sender, RoutedEventArgs e) => Host.ShowRingLauncher();

    private void SaveRingSettings()
    {
        if (!Host.RingStore.Save())
            MessageBox.Show(this, "未能保存圆环设置，已恢复上次配置。请检查配置目录的写入权限和可用空间。", "清桌 · 圆环面板", MessageBoxButton.OK, MessageBoxImage.Warning);
        RefreshRingPage();
    }

    private void RingOption_Click(object sender, RoutedEventArgs e)
    {
        var cfg = Host.RingStore.Config;
        cfg.PopupAtCursor = RingPopupAtCursorCheck.IsChecked == true;
        cfg.PinRing = RingPinCheck.IsChecked == true;
        SaveRingSettings();
        Host.ActiveRingWindow?.UpdatePinBadge();
    }

    private void RingSlotPickFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index } || index is < 0 or >= 8) return;
        var dlg = new OpenFileDialog
        {
            Title = $"选择放入槽位 #{index + 1} 的应用或文件",
            Filter = "所有文件 (*.*)|*.*|应用程序 (*.exe;*.lnk)|*.exe;*.lnk",
            DereferenceLinks = false
        };
        if (dlg.ShowDialog(this) != true) return;
        PopulateRingSlotFromUi(index, dlg.FileName);
    }

    private void RingSlotPickFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index } || index is < 0 or >= 8) return;
        var dlg = new OpenFolderDialog { Title = $"选择放入槽位 #{index + 1} 的文件夹" };
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName)) return;
        PopulateRingSlotFromUi(index, dlg.FolderName);
    }

    private void PopulateRingSlotFromUi(int index, string path)
    {
        try
        {
            var slot = Host.RingStore.Config.Slots[index];
            if (!ShellIconExtractor.PopulateSlotFromPath(path, slot, Host.RingStore)) return;
            SaveRingSettings();
            Host.ActiveRingWindow?.RefreshSlot(index);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "添加失败：\n" + ex.Message, "圆环快捷面板", MessageBoxButton.OK, MessageBoxImage.Warning);
            RefreshRingPage();
        }
    }

    private void RingSlotClear_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int index } || index is < 0 or >= 8) return;
        var slot = Host.RingStore.Config.Slots[index];
        if (slot.IsEmpty) return;
        Host.RingStore.ClearSlotFiles(slot);
        SaveRingSettings();
        Host.ActiveRingWindow?.RefreshSlot(index);
    }

    private void ClearAllRingSlots_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "确定要清空圆环上的全部 8 个图标槽位吗？", "确认清空", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        foreach (var slot in Host.RingStore.Config.Slots) Host.RingStore.ClearSlotFiles(slot);
        SaveRingSettings();
        Host.ActiveRingWindow?.RefreshAllSlots();
    }

    internal void SetListenerStatus(MouseListenerStatus status)
    {
        if (status.LastError is not null)
        {
            ListenerStatusText.Text = "监听提示：" + status.LastError;
            return;
        }
        if (!Host.Settings.Enabled && !status.Registered)
        {
            ListenerStatusText.Text = $"已暂停识别（全局监听已释放，零后台拦截） · 累计完成手势 {status.CompletedGestures:N0}";
            return;
        }
        ListenerStatusText.Text = $"鼠标事件 {status.MouseEvents:N0} · 右键按下 {status.RightButtonDowns:N0} · 完成手势 {status.CompletedGestures:N0} · 监听重建 {status.Restarts:N0}";
    }

    private void CloseSettings_Click(object sender, RoutedEventArgs e) => Close();
    private void Toggle_Click(object sender, RoutedEventArgs e) => Host.ToggleEnabled();

    private void RuleEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: GestureRule rule } check) return;
        var enabled = check.IsChecked == true;
        if (enabled && GestureRecognizer.FindConflict(rule, Host.Settings.Rules) is { } conflict)
        {
            check.IsChecked = rule.Enabled;
            MessageBox.Show(this, $"轨迹与“{conflict.Name}”太相似，请换一个形状或先停用原手势。", "无法启用手势", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var old = rule.Enabled;
        rule.Enabled = enabled;
        if (!Host.SaveSettings()) rule.Enabled = old;
        RefreshView();
    }

    private void Add_Click(object sender, RoutedEventArgs e) => EditRule(null);
    private void Edit_Click(object sender, RoutedEventArgs e) { if (sender is Button { Tag: GestureRule rule }) EditRule(rule); }

    private void EditRule(GestureRule? original)
    {
        var editor = new GestureEditor(original, Host.Settings.Rules) { Owner = this };
        if (editor.ShowDialog() != true) return;
        var before = Host.Settings.Rules.Select(r => r.Copy()).ToList();
        if (editor.DeleteRequested && original is not null) Host.Settings.Rules.Remove(original);
        else if (original is not null) Host.Settings.Rules[Host.Settings.Rules.IndexOf(original)] = editor.Result;
        else Host.Settings.Rules.Add(editor.Result);
        if (!Host.SaveSettings()) Host.Settings.Rules = before;
        else Host.AddLog("配置已保存", editor.DeleteRequested ? "已删除手势" : "已保存手势 · " + editor.Result.Name, true);
        RefreshView();
    }

    private void PracticeStroke(List<StrokePoint> points)
    {
        var result = GestureRecognizer.Recognize(points, Host.Settings.Rules, Host.Settings.Threshold, Host.Settings.MinimumLength);
        PracticeResult.Text = result.IsMatch ? "识别成功 · " + result.Rule!.Name : result.Message;
        PracticeDetail.Text = result.IsMatch ? $"匹配度 {result.Score:P0}  ·  {result.Rule!.KindLabel}  ·  {result.Rule.Target}\n这是练习，不会打开目标。" : $"最佳匹配度 {result.Score:P0} · 请保持与录制时相同的绘制方向。";
        Host.AddLog("练习", PracticeResult.Text, result.IsMatch);
    }

    private void ClearPractice_Click(object sender, RoutedEventArgs e)
    {
        PracticeCanvas.Points = null;
        PracticeResult.Text = "等待你的第一笔";
        PracticeDetail.Text = "在画板里按住左键或右键绘制，松开后立即识别。";
    }

    private void UpdateParameterText()
    {
        if (ParameterText is not null)
            ParameterText.Text = $"当前：严格度 {ThresholdSlider.Value:P0} · 最短轨迹 {LengthSlider.Value:0} 逻辑像素";
    }

    private void AddExcludedProcess_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择需要排除的程序", Filter = "应用程序 (*.exe)|*.exe", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        var exeName = AppSettings.NormalizeProcessName(dialog.FileName);
        if (exeName is null) return;
        var list = ParseExcludedProcesses(ExcludedProcessesInput.Text);
        if (!list.Contains(exeName, StringComparer.OrdinalIgnoreCase)) list.Add(exeName);
        ExcludedProcessesInput.Text = string.Join(", ", list);
    }

    private static List<string> ParseExcludedProcesses(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        return raw.Split([',', '，', ';', '；', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(AppSettings.NormalizeProcessName)
            .Where(name => name is not null)
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void SavePreferences_Click(object sender, RoutedEventArgs e)
    {
        var old = (Host.Settings.DesktopOnly, Host.Settings.ShowTrail, Host.Settings.BypassFullscreen, Host.Settings.Threshold, Host.Settings.MinimumLength, Excluded: Host.Settings.ExcludedProcesses.ToList());
        Host.Settings.DesktopOnly = DesktopOnlyCheck.IsChecked == true;
        Host.Settings.ShowTrail = TrailCheck.IsChecked == true;
        Host.Settings.BypassFullscreen = BypassFullscreenCheck.IsChecked == true;
        Host.Settings.Threshold = ThresholdSlider.Value;
        Host.Settings.MinimumLength = LengthSlider.Value;
        Host.Settings.ExcludedProcesses = ParseExcludedProcesses(ExcludedProcessesInput.Text);

        if (!Host.SaveSettings())
        {
            Host.Settings.DesktopOnly = old.DesktopOnly;
            Host.Settings.ShowTrail = old.ShowTrail;
            Host.Settings.BypassFullscreen = old.BypassFullscreen;
            Host.Settings.Threshold = old.Threshold;
            Host.Settings.MinimumLength = old.MinimumLength;
            Host.Settings.ExcludedProcesses = old.Excluded;
        }
        else
        {
            Host.AddLog("设置已保存", Host.Settings.DesktopOnly ? "仅在桌面识别手势" : "允许在其他窗口识别手势", true);
        }
        RefreshView();
    }

    private void OpenConfig_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(Path.GetDirectoryName(Host.Store.FilePath)!) { UseShellExecute = true }); }
        catch (Exception ex) { Host.AddLog("打开失败", ex.Message, false); }
    }

    internal void UpdateLastLog(string text)
    {
        LastEventText.Text = text;
        LastEventText.ToolTip = text;
    }

    private void Logs_Click(object sender, RoutedEventArgs e)
    {
        var logs = Host.Logs;
        var text = new TextBox
        {
            Style = (Style)FindResource(typeof(TextBox)),
            Text = logs.Count == 0 ? "暂无运行记录。画一个手势后，这里会显示识别与执行结果。" : string.Join("\n\n", logs),
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(20),
            FontSize = 12
        };
        new Window { Owner = this, Style = Style, Title = "清桌 · 鼠标手势运行记录", Width = 720, Height = 470, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = text }.ShowDialog();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (!Host.IsExiting) Host.OnShellClosed(this);
    }
}
