using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using QingDesk.Models;
using QingDesk.Native;

namespace QingDesk.Windows;

public partial class DockCapsuleWindow : Window
{
    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;
    private const int WmWindowPosChanging = 0x0046;
    private const uint SwpNoZOrder = 0x0004;
    private const nint HwndBottom = 1;

    internal bool AllowClose { get; set; }
    internal event Action? ExplorerRestarted;
    public event Action? CapsuleClicked;
    public event Action? ToggleSystemIconsRequested;
    public event Action? OpenDesktopFolderRequested;
    public event Action<string[]>? ConfigureDockRequested;
    public event Action? ToggleIslandRequested;
    public event Action? ShowRingRequested;
    public event Action? GestureSettingsRequested;
    public event Action? RestoreDefaultPinnedAppsRequested;
    public event Action<DockAppItem>? PinnedAppLaunchRequested;
    public event Action<DockAppItem>? PinnedAppRevealRequested;
    public event Action<DockAppItem>? PinnedAppUnpinRequested;
    public event Action<DockAppItem, int>? PinnedAppMoveRequested;

    public DockCapsuleWindow()
    {
        InitializeComponent();
        ContextMenu = BuildContextMenu();
        Loaded += (_, _) => PositionBottomCenter();
        SizeChanged += (_, _) => PositionBottomCenter();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!AllowClose) e.Cancel = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DesktopInterop.AttachToDesktopLayer(this, noActivate: true);
        var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        source?.AddHook(WndProc);
        PositionBottomCenter();
    }

    internal void PositionBottomCenter()
    {
        var work = SystemParameters.WorkArea;
        MaxWidth = Math.Max(140, work.Width - 36);
        var w = ActualWidth > 0 ? ActualWidth : Width;
        var h = ActualHeight > 0 ? ActualHeight : Height;
        if (double.IsNaN(w) || w <= 0) w = 104;
        if (double.IsNaN(h) || h <= 0) h = 94;

        Left = Math.Round(work.Left + (work.Width - w) / 2.0);
        Top = Math.Round(work.Bottom - h + 2);
    }

    internal void UpdatePinnedApps(IReadOnlyList<DockAppItem> pinnedApps)
    {
        PinnedAppsList.ItemsSource = pinnedApps;
        DockDivider.Visibility = pinnedApps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Dispatcher.BeginInvoke(PositionBottomCenter);
    }

    internal void UpdatePreview(IReadOnlyList<DesktopItem> items)
    {
        var icons = items.Where(i => i.Icon != null).Take(4).Select(i => i.Icon!).ToList();
        var targets = new[] { Preview0, Preview1, Preview2, Preview3 };

        if (icons.Count == 0)
        {
            MiniIconsGrid.Visibility = Visibility.Collapsed;
            FallbackDotsGrid.Visibility = Visibility.Visible;
        }
        else
        {
            MiniIconsGrid.Visibility = Visibility.Visible;
            FallbackDotsGrid.Visibility = Visibility.Collapsed;
            for (int i = 0; i < targets.Length; i++)
                targets[i].Source = i < icons.Count ? icons[i] : null;
        }

        DrawerToolTip.Content = $"桌面图标 · 共 {items.Count} 项（左键展开 · 右键管理）";
    }

    internal void EnsureDesktopZOrder()
    {
        DesktopInterop.SendToDesktopBottom(new WindowInteropHelper(this).Handle);
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        var openDrawer = new MenuItem { Header = "展开全部桌面图标" };
        openDrawer.Click += (_, _) => CapsuleClicked?.Invoke();
        menu.Items.Add(openDrawer);

        var openFolder = new MenuItem { Header = "打开桌面文件夹" };
        openFolder.Click += (_, _) => OpenDesktopFolderRequested?.Invoke();
        menu.Items.Add(openFolder);

        menu.Items.Add(new Separator());

        var configure = new MenuItem { Header = "配置 Dock 图标…" };
        configure.Click += ConfigureDock_Click;
        menu.Items.Add(configure);

        var island = new MenuItem { Header = "显示 / 隐藏灵动岛" };
        island.Click += (_, _) => ToggleIslandRequested?.Invoke();
        menu.Items.Add(island);

        var ring = new MenuItem { Header = "显示圆环面板" };
        ring.Click += ShowRing_Click;
        menu.Items.Add(ring);

        var gestures = new MenuItem { Header = "手势与圆环设置…" };
        gestures.Click += GestureSettings_Click;
        menu.Items.Add(gestures);
        menu.Items.Add(new Separator());

        var restoreDefaults = new MenuItem { Header = "恢复默认常用图标（博图 / WinCC / Orca / Chrome）" };
        restoreDefaults.Click += (_, _) => RestoreDefaultPinnedAppsRequested?.Invoke();
        menu.Items.Add(restoreDefaults);

        var toggleIcons = new MenuItem { Header = "切换显示/隐藏系统桌面图标" };
        toggleIcons.Click += (_, _) => ToggleSystemIconsRequested?.Invoke();
        menu.Items.Add(toggleIcons);
        return menu;
    }

    private void DrawerButton_Click(object sender, RoutedEventArgs e) => CapsuleClicked?.Invoke();

    private void ConfigureDock_Click(object sender, RoutedEventArgs e) => ConfigureDockRequested?.Invoke([]);

    private void ShowRing_Click(object sender, RoutedEventArgs e) => ShowRingRequested?.Invoke();

    private void GestureSettings_Click(object sender, RoutedEventArgs e) => GestureSettingsRequested?.Invoke();

    private void Dock_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? e.AllowedEffects & (DragDropEffects.Link | DragDropEffects.Copy) : DragDropEffects.None;
        if (e.Effects.HasFlag(DragDropEffects.Link)) e.Effects = DragDropEffects.Link;
        e.Handled = true;
    }

    private void Dock_Drop(object sender, DragEventArgs e)
    {
        Dock_DragOver(sender, e);
        if (e.Effects != DragDropEffects.None && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
            Dispatcher.BeginInvoke(() => ConfigureDockRequested?.Invoke(paths));
    }

    private void PinnedApp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DockAppItem item })
            PinnedAppLaunchRequested?.Invoke(item);
    }

    private void PinnedMenuOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DockAppItem item })
            PinnedAppLaunchRequested?.Invoke(item);
    }

    private void PinnedMenuReveal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DockAppItem item })
            PinnedAppRevealRequested?.Invoke(item);
    }

    private void PinnedMenuMoveLeft_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DockAppItem item })
            PinnedAppMoveRequested?.Invoke(item, -1);
    }

    private void PinnedMenuMoveRight_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DockAppItem item })
            PinnedAppMoveRequested?.Invoke(item, 1);
    }

    private void PinnedMenuUnpin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: DockAppItem item })
            PinnedAppUnpinRequested?.Invoke(item);
    }

    private void PinnedScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (PinnedScroll.ScrollableWidth <= 0) return;
        PinnedScroll.ScrollToHorizontalOffset(PinnedScroll.HorizontalOffset - e.Delta * 0.5);
        e.Handled = true;
    }

    private void DockIcon_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Button btn) AnimateDockIcon(btn, scale: 1.14, liftY: -3.0);
    }

    private void DockIcon_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Button btn) AnimateDockIcon(btn, scale: 1.0, liftY: 0.0);
    }

    internal static void AnimateDockIcon(Button btn, double scale, double liftY)
    {
        var (st, tt) = EnsureMutableDockTransforms(btn);
        var duration = TimeSpan.FromMilliseconds(140);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, duration) { EasingFunction = ease });
        st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, duration) { EasingFunction = ease });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(liftY, duration) { EasingFunction = ease });
    }

    private static (ScaleTransform Scale, TranslateTransform Translate) EnsureMutableDockTransforms(Button btn)
    {
        // Freezables declared inside WPF DataTemplates are frozen and shared across items; replace with mutable per-button instances.
        if (btn.RenderTransform is TransformGroup existing && !existing.IsFrozen)
        {
            ScaleTransform? st = null;
            TranslateTransform? tt = null;
            foreach (var child in existing.Children)
            {
                if (child is ScaleTransform s && !s.IsFrozen) st = s;
                else if (child is TranslateTransform t && !t.IsFrozen) tt = t;
            }
            if (st != null && tt != null) return (st, tt);
        }

        var scaleTransform = new ScaleTransform(1, 1);
        var translateTransform = new TranslateTransform(0, 0);
        var group = new TransformGroup();
        group.Children.Add(scaleTransform);
        group.Children.Add(translateTransform);
        btn.RenderTransform = group;
        return (scaleTransform, translateTransform);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == DesktopInterop.WmTaskbarCreated && DesktopInterop.WmTaskbarCreated != 0)
        {
            Dispatcher.BeginInvoke(() => ExplorerRestarted?.Invoke());
            return 0;
        }

        if (msg == WmMouseActivate)
        {
            handled = true;
            return MaNoActivate;
        }

        if (msg == WmWindowPosChanging)
        {
            var wp = Marshal.PtrToStructure<WindowPos>(lParam);
            if ((wp.flags & SwpNoZOrder) == 0 && wp.hwndInsertAfter != HwndBottom)
            {
                wp.hwndInsertAfter = HwndBottom;
                Marshal.StructureToPtr(wp, lParam, false);
            }
        }

        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public nint hwnd;
        public nint hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }
}
