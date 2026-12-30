using Microsoft.Win32;

namespace GestureFlow.App;

public partial class GestureEditor : Window
{
    private readonly IReadOnlyList<GestureRule> _others;
    private string? _suggestedName;
    public GestureRule Result { get; private set; }
    public bool DeleteRequested { get; private set; }

    public GestureEditor(GestureRule? original, IReadOnlyList<GestureRule> others)
    {
        Result = original?.Copy() ?? new GestureRule();
        _others = others;
        InitializeComponent();
        EditorTitle.Text = original is null ? "创建一个新手势" : "编辑手势";
        Title = original is null ? "清桌 · 新建手势" : "清桌 · 编辑手势";
        DeleteButton.Visibility = original is null ? Visibility.Collapsed : Visibility.Visible;
        NameInput.Text = original is null ? "" : Result.Name;
        TargetInput.Text = AppSettings.GetBuiltinTarget(Result.Kind) == null ? Result.Target : "";
        ArgumentsInput.Text = Result.Arguments;
        EnabledInput.IsChecked = Result.Enabled;
        KindInput.SelectedIndex = (int)Result.Kind;
        Recorder.Points = Result.Points;
        Recorder.StrokeCompleted += points => { Result.Points = points; StrokeHint.Text = "轨迹已录制。可以重新画一遍来替换。"; ErrorText.Text = ""; };
    }

    private void Kind_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (TargetLabel is null || KindInput.SelectedIndex < 0) return;
        var kind = (ActionKind)KindInput.SelectedIndex;
        var builtin = AppSettings.GetBuiltinTarget(kind);
        TargetSection.Visibility = builtin != null ? Visibility.Collapsed : Visibility.Visible;
        BuiltinInfoCard.Visibility = builtin != null ? Visibility.Visible : Visibility.Collapsed;
        ArgumentsPanel.Visibility = kind == ActionKind.Application ? Visibility.Visible : Visibility.Collapsed;

        if (string.IsNullOrWhiteSpace(NameInput.Text) || NameInput.Text == _suggestedName)
        {
            _suggestedName = kind == ActionKind.RingLauncher ? "圆环快捷面板" : builtin;
            NameInput.Text = _suggestedName ?? "";
        }

        if (builtin != null)
        {
            BuiltinHint.Text = kind switch
            {
                ActionKind.DesktopDrawer => "用手势展开清桌的桌面图标抽屉，查找并打开桌面项目。",
                ActionKind.DockSettings => "用手势打开 Dock 图标设置，添加、移除或排列常用图标。",
                _ => "圆环面板有 8 个快捷槽位，可将图标直接拖入。未固定时，点击圆环外即可收起。"
            };
            return;
        }

        TargetLabel.Text = kind switch { ActionKind.Folder => "文件夹路径", ActionKind.Website => "网站地址", _ => "应用程序路径" };
        TargetHint.Text = kind switch { ActionKind.Folder => "选择要直达的文件夹", ActionKind.Website => "例如 https://www.bing.com", _ => "选择 .exe 文件" };
        BrowseButton.Visibility = kind == ActionKind.Website ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string shape }) return;
        Result.Points = Shapes.Preset(shape);
        Recorder.Points = Result.Points;
        StrokeHint.Text = shape == "圆" ? "已选择圆形预设（支持任意起点、顺时针或逆时针绘制）。" : "已选择预设。空心圆为起点，箭头为终点。";
        ErrorText.Text = "";
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (KindInput.SelectedIndex == (int)ActionKind.Folder)
        {
            var dialog = new OpenFolderDialog { Title = "选择要打开的文件夹" };
            if (dialog.ShowDialog(this) == true) TargetInput.Text = dialog.FolderName;
        }
        else if (KindInput.SelectedIndex == (int)ActionKind.Application)
        {
            var dialog = new OpenFileDialog { Title = "选择应用程序", Filter = "应用程序 (*.exe)|*.exe", CheckFileExists = true };
            if (dialog.ShowDialog(this) == true) TargetInput.Text = dialog.FileName;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Result.Name = NameInput.Text.Trim();
        Result.Kind = (ActionKind)KindInput.SelectedIndex;
        Result.Target = AppSettings.GetBuiltinTarget(Result.Kind) ?? TargetInput.Text.Trim();
        Result.Arguments = Result.Kind == ActionKind.Application ? ArgumentsInput.Text.Trim() : "";
        Result.Enabled = EnabledInput.IsChecked == true;
        var error = LaunchValidation.Validate(Result);
        if (error is not null) { ErrorText.Text = error; return; }
        if (GestureRecognizer.PathLength(Result.Points) < 45 || GestureRecognizer.Normalize(Result.Points).Length == 0)
        { ErrorText.Text = "请先录制一个足够大的手势，或选择预设形状。"; return; }
        var duplicate = Result.Enabled ? GestureRecognizer.FindConflict(Result, _others) : null;
        if (duplicate is not null) { ErrorText.Text = $"轨迹与“{duplicate.Name}”太相似，请换一个形状或先停用原手势。"; return; }
        DialogResult = true;
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, $"删除手势“{Result.Name}”？不会删除它打开的文件或程序。", "删除手势", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        DeleteRequested = true; DialogResult = true;
    }
}
