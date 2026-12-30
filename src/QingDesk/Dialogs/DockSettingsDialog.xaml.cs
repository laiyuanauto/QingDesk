using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using QingDesk.Models;
using QingDesk.Native;
using QingDesk.Services;

namespace QingDesk.Dialogs;

public partial class DockSettingsDialog : Window
{
    private volatile bool _closed;

    internal List<PinnedAppEntry> Entries => IconList.Items.Cast<Row>().Select(r => r.Entry).ToList();

    internal DockSettingsDialog(IEnumerable<PinnedAppEntry> entries)
    {
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Closed += (_, _) => _closed = true;
        foreach (var entry in entries) IconList.Items.Add(new Row(entry.Copy()));
        Loaded += (_, _) => LoadPreviews(IconList.Items.Cast<Row>().ToArray());
        IconList.SelectedIndex = IconList.HasItems ? 0 : -1;
        UpdateControls();
    }

    private sealed class Row(PinnedAppEntry entry) : INotifyPropertyChanged
    {
        public PinnedAppEntry Entry { get; } = entry;
        public string Name
        {
            get => Entry.DisplayName;
            set
            {
                Entry.DisplayName = value;
                PropertyChanged?.Invoke(this, new(nameof(Name)));
            }
        }

        private ImageSource? _original;
        private ImageSource? _custom;
        private bool _missing;
        public ImageSource? Icon => _custom ?? _original;
        public string Warning => _missing ? "目标不可用" :
            Entry.IconPath != null && _custom == null ? "图片不可用" : "";
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetPreview(bool available, ImageSource? original, string? path, ImageSource? custom)
        {
            _missing = !available;
            _original = original;
            // Keep an icon the user picked while the shell was reading the original.
            if (path == Entry.IconPath) _custom = custom;
            PropertyChanged?.Invoke(this, new(nameof(Icon)));
            PropertyChanged?.Invoke(this, new(nameof(Warning)));
        }

        public void SetIcon(string? path, ImageSource? custom)
        {
            Entry.IconPath = path;
            SetPreview(!_missing, _original, path, custom);
        }
    }

    private void LoadPreviews(Row[] rows)
    {
        if (rows.Length == 0) return;
        var worker = new Thread(() =>
        {
            foreach (var row in rows)
            {
                if (_closed) return;
                var path = row.Entry.Path;
                var iconPath = row.Entry.IconPath;
                var available = PinnedAppService.IsLaunchablePath(path);
                var original = available ? DesktopInterop.GetShellIcon(path, Directory.Exists(path)) : null;
                var custom = PinnedAppService.LoadCustomIcon(iconPath);
                if (_closed) return;
                Dispatcher.BeginInvoke(() => row.SetPreview(available, original, iconPath, custom));
            }
        }) { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    private static string FileLabel(string path)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        return name.Length == 0 ? path : DesktopScanner.FormatDisplayName(name, Directory.Exists(path));
    }

    internal void AddPaths(IEnumerable<string> paths)
    {
        var seen = Entries.Where(e => e.Path.Length > 0)
            .Select(e => PinnedAppService.NormalizePath(e.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<Row>();
        int duplicate = 0, invalid = 0;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !PinnedAppService.IsLaunchablePath(path))
            {
                invalid++;
                continue;
            }
            if (!seen.Add(PinnedAppService.NormalizePath(path)))
            {
                duplicate++;
                continue;
            }
            var row = new Row(new PinnedAppEntry { Path = path, DisplayName = FileLabel(path) });
            added.Add(row);
            IconList.Items.Add(row);
        }
        if (added.Count > 0)
        {
            SelectRow(added[^1]);
            if (IsLoaded) LoadPreviews(added.ToArray());
        }
        var notices = new List<string>();
        if (added.Count > 0) notices.Add($"已添加 {added.Count} 项");
        if (duplicate > 0) notices.Add($"跳过 {duplicate} 个重复项");
        if (invalid > 0) notices.Add($"跳过 {invalid} 个无效目标");
        Status.Text = string.Join("，", notices);
    }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "添加应用、快捷方式或文件", Multiselect = true, DereferenceLinks = false,
            Filter = "所有文件 (*.*)|*.*|应用和快捷方式|*.exe;*.lnk;*.url;*.appref-ms;*.msc;*.bat;*.cmd"
        };
        if (picker.ShowDialog(this) == true) AddPaths(picker.FileNames);
    }

    private void AddFolders_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "添加文件夹", Multiselect = true };
        if (picker.ShowDialog(this) == true) AddPaths(picker.FolderNames);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = e.AllowedEffects & DragDropEffects.Copy;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = e.AllowedEffects & DragDropEffects.Copy;
        e.Handled = true;
        if (e.Effects != DragDropEffects.None && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            AddPaths(paths);
    }

    private void ChooseIcon_Click(object sender, RoutedEventArgs e)
    {
        if (IconList.SelectedItem is not Row row) return;
        var picker = new OpenFileDialog { Title = "更换 Dock 图标", Filter = "图标与图片|*.ico;*.png;*.jpg;*.jpeg;*.bmp" };
        if (picker.ShowDialog(this) != true) return;
        var icon = PinnedAppService.LoadCustomIcon(picker.FileName);
        if (icon == null)
        {
            Status.Text = "无法读取这张图片，已保留当前图标。";
            return;
        }
        row.SetIcon(picker.FileName, icon);
        UpdateControls();
        Status.Text = "请保留图片文件，移动或删除后将显示原图标。";
    }

    private void ResetIcon_Click(object sender, RoutedEventArgs e)
    {
        if (IconList.SelectedItem is not Row row) return;
        row.SetIcon(null, null);
        UpdateControls();
    }

    private void IconList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateControls();

    private void UpdateControls()
    {
        var i = IconList.SelectedIndex;
        EmptyHint.Visibility = IconList.HasItems ? Visibility.Collapsed : Visibility.Visible;
        MoveUp.IsEnabled = i > 0;
        MoveDown.IsEnabled = i >= 0 && i + 1 < IconList.Items.Count;
        Remove.IsEnabled = Editor.IsEnabled = i >= 0;
        ResetIcon.IsEnabled = IconList.SelectedItem is Row { Entry.IconPath: not null };
        Status.Text = IconList.HasItems ? "移除图标会保留原文件。" : "保存后 Dock 仅保留桌面抽屉。";
    }

    private void SelectRow(Row row)
    {
        IconList.SelectedItem = row;
        IconList.ScrollIntoView(row);
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);
    private void MoveDown_Click(object sender, RoutedEventArgs e) => MoveSelected(1);

    private void MoveSelected(int delta)
    {
        int target = IconList.SelectedIndex + delta;
        if (IconList.SelectedItem is not Row row || target < 0 || target >= IconList.Items.Count) return;
        IconList.Items.Remove(row);
        IconList.Items.Insert(target, row);
        SelectRow(row);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        var index = IconList.SelectedIndex;
        if (index < 0) return;
        IconList.Items.RemoveAt(index);
        if (IconList.HasItems) SelectRow((Row)IconList.Items[Math.Min(index, IconList.Items.Count - 1)]);
    }

    private void IconList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete) Remove_Click(sender, e);
        else if (e.Key == Key.F2 && Editor.IsEnabled)
        {
            NameBox.Focus();
            NameBox.SelectAll();
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Up or Key.Down)
            MoveSelected(e.Key == Key.Up ? -1 : 1);
        else return;
        e.Handled = true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in Entries)
            item.DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? FileLabel(item.Path) : item.DisplayName.Trim();
        DialogResult = true;
    }
}
