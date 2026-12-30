using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using QingDesk.Models;
using QingDesk.Native;

namespace QingDesk.Windows;

public abstract class WidgetWindowBase : Window
{
    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;
    private const int WmWindowPosChanging = 0x0046;
    private const uint SwpNoZOrder = 0x0004;
    private const nint HwndBottom = 1;

    private bool _dragging;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;

    protected readonly AppConfig Config;
    internal string WidgetKey { get; }
    internal bool AllowClose { get; set; }
    protected virtual uint AcrylicTint => 0xAAF7F9FC; // Bright macOS light frosted glass (ABGR)

    public event Action? PlacementCommitted;
    public event Action<string>? HideRequested;
    public event Action? LockToggled;

    protected WidgetWindowBase(string widgetKey, AppConfig config, double defaultLeft, double defaultTop, bool transparent = false)
    {
        WidgetKey = widgetKey;
        Config = config;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Background = Brushes.Transparent;
        FontFamily = (FontFamily)Application.Current.Resources["MacFont"];
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        if (!transparent) WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(-1),
            UseAeroCaptionButtons = false
        });

        var placement = config.GetOrCreatePlacement(widgetKey, defaultLeft, defaultTop);
        Left = placement.Left;
        Top = placement.Top;

        PreviewMouseLeftButtonDown += OnWidgetMouseDown;
        PreviewMouseMove += OnWidgetMouseMove;
        PreviewMouseLeftButtonUp += OnWidgetMouseUp;
        LostMouseCapture += (_, _) => FinishDrag();
        ContextMenu = BuildWidgetContextMenu();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!AllowClose) e.Cancel = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (!AllowsTransparency)
            DesktopInterop.ApplyLightAcrylicGlass(this, AcrylicTint, rounded: true, subtleBorder: true);
        DesktopInterop.AttachToDesktopLayer(this, noActivate: true);

        var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        source?.AddHook(WndProc);

        ClampPosition();
    }

    internal void SetPosition(double left, double top)
    {
        Left = left;
        Top = top;
        ClampPosition();
    }

    internal virtual void RestorePlacement()
    {
        var p = Config.Widgets[WidgetKey];
        SetPosition(p.Left, p.Top);
    }

    internal void EnsureDesktopZOrder()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        DesktopInterop.SendToDesktopBottom(hwnd);
    }

    internal virtual void RefreshData() { }

    protected virtual void AddCustomContextMenuItems(ContextMenu menu) { }

    private ContextMenu BuildWidgetContextMenu()
    {
        var menu = new ContextMenu();
        var refreshItem = new MenuItem { Header = "刷新" };
        refreshItem.Click += (_, _) => RefreshData();
        menu.Items.Add(refreshItem);

        AddCustomContextMenuItems(menu);

        var lockItem = new MenuItem { Header = "锁定组件位置", IsCheckable = true };
        lockItem.Click += (_, _) =>
        {
            Config.LockWidgets = !Config.LockWidgets;
            LockToggled?.Invoke();
        };
        menu.Opened += (_, _) => lockItem.IsChecked = Config.LockWidgets;
        menu.Items.Add(lockItem);

        menu.Items.Add(new Separator());

        var hideItem = new MenuItem { Header = "隐藏此组件" };
        hideItem.Click += (_, _) => HideRequested?.Invoke(WidgetKey);
        menu.Items.Add(hideItem);

        return menu;
    }

    private void OnWidgetMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Config.LockWidgets) return;
        if (IsInsideInteractiveControl(e.OriginalSource as DependencyObject)) return;

        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _dragStartLeft = Left;
        _dragStartTop = Top;
        _dragging = CaptureMouse();
    }

    private void OnWidgetMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        if (e.LeftButton != MouseButtonState.Pressed || !IsMouseCaptured)
        {
            FinishDrag();
            return;
        }
        var currentScreen = PointToScreen(e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        var dx = (currentScreen.X - _dragStartScreen.X) / dpi.DpiScaleX;
        var dy = (currentScreen.Y - _dragStartScreen.Y) / dpi.DpiScaleY;

        Left = _dragStartLeft + dx;
        Top = _dragStartTop + dy;
    }

    private void OnWidgetMouseUp(object sender, MouseButtonEventArgs e) => FinishDrag();

    private void FinishDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();

        Left = AppConfig.SnapToGrid(Left);
        Top = AppConfig.SnapToGrid(Top);
        ClampPosition();
        SavePlacement();
    }

    internal void ClampPosition()
    {
        var (clampedLeft, clampedTop) = AppConfig.ClampToWorkArea(Left, Top, Width, Height, SystemParameters.WorkArea);
        Left = clampedLeft;
        Top = clampedTop;
    }

    private void SavePlacement()
    {
        var p = Config.GetOrCreatePlacement(WidgetKey, Left, Top);
        p.Left = Left;
        p.Top = Top;
        PlacementCommitted?.Invoke();
    }

    private static bool IsInsideInteractiveControl(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is Button or System.Windows.Controls.Primitives.TextBoxBase or System.Windows.Controls.Primitives.ScrollBar)
                return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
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
