using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using DrawingFont = System.Drawing.Font;
using DrawingFontStyle = System.Drawing.FontStyle;
using DrawingPoint = System.Drawing.Point;
using WinForms = System.Windows.Forms;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfCursors = System.Windows.Input.Cursors;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfDragEventArgs = System.Windows.DragEventArgs;
using WpfPoint = System.Windows.Point;
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace GestureFlow.App.Ring;

public partial class RingWindow : Window
{
    private const double CanvasCenter = 290.0;
    private const double OuterRadius = 250.0;
    private const double InnerRadius = 102.0;
    private const double SlotOrbitRadius = 176.0;
    private const double SlotHitSize = 78.0;
    private const string InternalSlotDragFormat = "GestureFlow.RingSlotIndex";

    private readonly RingConfigService _configService;
    private readonly Action<RingHitRegion> _publishHitRegion;
    private readonly SlotVisualHolder[] _slotVisuals = new SlotVisualHolder[8];
    private readonly DispatcherTimer _deactivatedReleasePoll;
    private static DrawingFont? _boldMenuFont;
    private WinForms.ContextMenuStrip? _activeMenu;

    private bool _allowRealClose;
    private bool _isAnimatingOut;
    private bool _isMenuOpen, _isDialogOpen;
    private int _dragSourceIndex = -1;
    private int _pressedSlotIndex = -1;
    private WpfPoint _mouseDownPos;
    private int _dragHoverSlotIndex = -1;
    private long _armedAfterTick;

    public event Action? ConfigChanged;
    public event Action<string>? SlotLaunched;

    internal RingWindow(RingConfigService configService, Action<RingHitRegion> publishHitRegion)
    {
        _configService = configService;
        _publishHitRegion = publishHitRegion;
        InitializeComponent();

        _deactivatedReleasePoll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _deactivatedReleasePoll.Tick += OnDeactivatedReleasePollTick;

        BuildSlotVisuals();
        RefreshAllSlots();
        UpdatePinBadge();

        PreviewKeyDown += RingWindow_PreviewKeyDown;
        Deactivated += RingWindow_Deactivated;
    }

    public void UpdatePinBadge()
    {
        PinBadge.Visibility = _configService.Config.PinRing ? Visibility.Visible : Visibility.Collapsed;
        PublishHitRegion();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        const long WsExToolWindow = 0x00000080L;
        NativeMethods.SetWindowExStyle(hwnd, NativeMethods.GetWindowExStyle(hwnd) | WsExToolWindow);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowRealClose)
        {
            e.Cancel = true;
            HideRing();
            return;
        }
        _deactivatedReleasePoll.Stop();
        _publishHitRegion(RingHitRegion.Inactive);
        base.OnClosing(e);
    }

    public void ClosePermanently()
    {
        _allowRealClose = true;
        _deactivatedReleasePoll.Stop();
        _publishHitRegion(RingHitRegion.Inactive);
        _activeMenu?.Dispose();
        _activeMenu = null;
        Close();
    }

    /// <summary>Keeps at most one menu alive: each WinForms menu owns USER/GDI handles that would otherwise wait for finalization.</summary>
    private WinForms.ContextMenuStrip? CreateMenu()
    {
        // A menu or file dialog is already open (its click handler may still be on the stack): never dispose it underneath.
        if (_isMenuOpen || _isDialogOpen) return null;
        _activeMenu?.Dispose();
        var menu = new WinForms.ContextMenuStrip();
        // Set before Show so a deactivation during menu creation can never dismiss the ring.
        _isMenuOpen = true;
        PublishHitRegion();
        menu.Closed += (_, _) => { _isMenuOpen = false; RefreshGraceWindow(); };
        _activeMenu = menu;
        return menu;
    }

    private static DrawingFont BoldMenuFont => _boldMenuFont ??= new DrawingFont(System.Drawing.SystemFonts.MenuFont ?? WinForms.Control.DefaultFont, DrawingFontStyle.Bold);

    public void ShowRing()
    {
        _isAnimatingOut = false;
        _deactivatedReleasePoll.Stop();

        if (!IsVisible)
        {
            RootContainer.Opacity = 0.0;
            Show();
        }

        PositionWindowOnCurrentMonitor();
        RefreshGraceWindow();
        UpdatePinBadge();

        Topmost = false;
        Topmost = true;
        Activate();
        PublishHitRegion();

        RootContainer.BeginAnimation(OpacityProperty, null);
        RingScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        RingScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        var dur = new Duration(TimeSpan.FromMilliseconds(165));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        RootContainer.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = ease });
        RingScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.86, 1.0, dur) { EasingFunction = ease });
        RingScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.86, 1.0, dur) { EasingFunction = ease });
    }

    public void HideRing(bool immediate = false)
    {
        _deactivatedReleasePoll.Stop();
        _publishHitRegion(RingHitRegion.Inactive);
        HideCenterHint();
        ResetDragHighlights();

        if (!IsVisible) return;

        if (immediate)
        {
            _isAnimatingOut = false;
            RootContainer.Opacity = 0.0;
            RootContainer.BeginAnimation(OpacityProperty, null);
            RingScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            RingScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            Hide();
            return;
        }

        if (_isAnimatingOut) return;

        _isAnimatingOut = true;
        var dur = new Duration(TimeSpan.FromMilliseconds(115));
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };

        var fadeOut = new DoubleAnimation(RootContainer.Opacity, 0.0, dur) { EasingFunction = ease };
        fadeOut.Completed += (_, _) =>
        {
            if (_isAnimatingOut)
            {
                _isAnimatingOut = false;
                RootContainer.Opacity = 0.0;
                RootContainer.BeginAnimation(OpacityProperty, null);
                RingScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                RingScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                Hide();
            }
        };

        RootContainer.BeginAnimation(OpacityProperty, fadeOut);
        RingScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(RingScaleTransform.ScaleX, 0.90, dur) { EasingFunction = ease });
        RingScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(RingScaleTransform.ScaleY, 0.90, dur) { EasingFunction = ease });
    }

    private void RefreshGraceWindow()
    {
        _armedAfterTick = Environment.TickCount64 + 180;
        PublishHitRegion();
    }

    private void PublishHitRegion()
    {
        if (!IsVisible || _isAnimatingOut)
        {
            _publishHitRegion(RingHitRegion.Inactive);
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0 || !NativeMethods.GetWindowRect(hwnd, out var rect) || rect.Right <= rect.Left)
        {
            _publishHitRegion(RingHitRegion.Inactive);
            return;
        }

        var centerX = (rect.Left + rect.Right) * 0.5;
        var centerY = (rect.Top + rect.Bottom) * 0.5;
        var scale = (rect.Right - rect.Left) / 580.0;
        var innerR = (InnerRadius - 2.0) * scale;
        var outerR = (OuterRadius + 2.0) * scale;

        _publishHitRegion(new RingHitRegion(
            Active: true,
            CenterX: centerX,
            CenterY: centerY,
            InnerRadiusSq: innerR * innerR,
            OuterRadiusSq: outerR * outerR,
            ArmedAfterTick: _armedAfterTick,
            SuppressDismiss: ShouldSuppressOutsideDismiss(),
            EscapeDismiss: !ShouldSuppressOutsideDismiss()));
    }

    private bool IsPhysicalPointInsideRing(int physX, int physY)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!IsVisible || hwnd == 0 || !NativeMethods.GetWindowRect(hwnd, out var rect) || rect.Right <= rect.Left)
            return false;

        var centerX = (rect.Left + rect.Right) * 0.5;
        var centerY = (rect.Top + rect.Bottom) * 0.5;
        var scale = (rect.Right - rect.Left) / 580.0;
        var innerR = (InnerRadius - 2.0) * scale;
        var outerR = (OuterRadius + 2.0) * scale;
        var dx = physX - centerX;
        var dy = physY - centerY;
        var distSq = dx * dx + dy * dy;
        return distSq >= innerR * innerR && distSq <= outerR * outerR;
    }

    private void PositionWindowOnCurrentMonitor()
    {
        DrawingPoint cursor = WinForms.Cursor.Position;
        var workArea = WinForms.Screen.FromPoint(cursor).WorkingArea;
        var hwnd = new WindowInteropHelper(this).Handle;
        var cursorPt = new NativeMethods.POINT { X = cursor.X, Y = cursor.Y };

        // Size with the TARGET monitor's DPI; the window's current DPI may belong to another monitor.
        var targetScale = WindowInspection.GetDpiScale(0, cursorPt);
        var physW = (int)Math.Round(Width * targetScale);
        var physH = (int)Math.Round(Height * targetScale);

        if (hwnd == 0)
        {
            Left = workArea.Left / targetScale;
            Top = workArea.Top / targetScale;
            return;
        }

        const uint SwpNoSize = 0x0001;
        const uint SwpNoZOrder = 0x0004;
        const uint SwpNoActivate = 0x0010;
        for (var pass = 0; pass < 2; pass++)
        {
            int targetX, targetY;
            if (_configService.Config.PopupAtCursor)
            {
                targetX = Math.Clamp(cursor.X - physW / 2, workArea.Left, Math.Max(workArea.Left, workArea.Right - physW));
                targetY = Math.Clamp(cursor.Y - physH / 2, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - physH));
            }
            else
            {
                targetX = workArea.Left + (workArea.Width - physW) / 2;
                targetY = workArea.Top + (workArea.Height - physH) / 2;
            }

            NativeMethods.SetWindowPos(hwnd, 0, targetX, targetY, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);

            // Crossing into a monitor with a different DPI makes WPF resize the window (WM_DPICHANGED); re-center once with the real size.
            if (!NativeMethods.GetWindowRect(hwnd, out var rect)) break;
            var actualW = rect.Right - rect.Left;
            var actualH = rect.Bottom - rect.Top;
            if (rect.Left == targetX && rect.Top == targetY && Math.Abs(actualW - physW) <= 1 && Math.Abs(actualH - physH) <= 1) break;
            physW = actualW;
            physH = actualH;
        }
    }

    private bool ShouldSuppressOutsideDismiss() =>
        _configService.Config.PinRing || _isMenuOpen || _isDialogOpen || _dragSourceIndex >= 0 || _isAnimatingOut;

    internal void OnOutsideClickDetected()
    {
        if (IsVisible && !ShouldSuppressOutsideDismiss())
            HideRing();
    }

    private void RingWindow_Deactivated(object? sender, EventArgs e)
    {
        if (!IsVisible || ShouldSuppressOutsideDismiss() || Environment.TickCount64 < _armedAfterTick)
            return;

        // If user is holding left mouse button (e.g., dragging a desktop icon into the ring), wait for release.
        if (LeftButtonHeld())
        {
            _deactivatedReleasePoll.Start();
            return;
        }

        // Handles clicking elevated windows (where UIPI suppresses WH_MOUSE_LL) or pressing Alt+Tab / Win.
        HideRing();
    }

    private void OnDeactivatedReleasePollTick(object? sender, EventArgs e)
    {
        if (!IsVisible || ShouldSuppressOutsideDismiss())
        {
            _deactivatedReleasePoll.Stop();
            return;
        }
        if (LeftButtonHeld()) return;

        _deactivatedReleasePoll.Stop();
        if (Environment.TickCount64 < _armedAfterTick) return;
        if (NativeMethods.GetCursorPos(out var pt) && IsPhysicalPointInsideRing(pt.X, pt.Y))
            return;
        HideRing();
    }

    private static bool LeftButtonHeld() =>
        (NativeMethods.GetAsyncKeyState(NativeMethods.GetSystemMetrics(23 /* SM_SWAPBUTTON */) != 0 ? 2 : 1) & 0x8000) != 0;

    private void RingWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !ShouldSuppressOutsideDismiss())
        {
            e.Handled = true;
            HideRing();
        }
    }

    private void BuildSlotVisuals()
    {
        SlotsCanvas.Children.Clear();

        for (var i = 0; i < 8; i++)
        {
            var slotIndex = i;
            var angleRad = (-112.5 + i * 45.0) * Math.PI / 180.0;
            var cx = CanvasCenter + SlotOrbitRadius * Math.Cos(angleRad);
            var cy = CanvasCenter + SlotOrbitRadius * Math.Sin(angleRad);

            var scaleTransform = new ScaleTransform(1.0, 1.0);
            var hostGrid = new Grid
            {
                Width = SlotHitSize,
                Height = SlotHitSize,
                Background = new SolidColorBrush(WpfColor.FromArgb(1, 255, 255, 255)),
                RenderTransformOrigin = new WpfPoint(0.5, 0.5),
                RenderTransform = scaleTransform,
                AllowDrop = true,
                Cursor = WpfCursors.Hand
            };

            var emptyCard = new Border
            {
                Width = 66,
                Height = 66,
                CornerRadius = new CornerRadius(17),
                Background = new SolidColorBrush(WpfColor.FromArgb(40, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(WpfColor.FromArgb(88, 255, 255, 255)),
                BorderThickness = new Thickness(1.2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var plusGrid = new Grid { Width = 20, Height = 20, Opacity = 0.65 };
            plusGrid.Children.Add(new WpfRectangle
            {
                Width = 16,
                Height = 2.2,
                RadiusX = 1.1,
                RadiusY = 1.1,
                Fill = WpfBrushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            plusGrid.Children.Add(new WpfRectangle
            {
                Width = 2.2,
                Height = 16,
                RadiusX = 1.1,
                RadiusY = 1.1,
                Fill = WpfBrushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            emptyCard.Child = plusGrid;

            var filledCard = new Border
            {
                Width = 68,
                Height = 68,
                CornerRadius = new CornerRadius(17),
                Background = new LinearGradientBrush(
                    WpfColor.FromArgb(248, 255, 255, 255),
                    WpfColor.FromArgb(236, 238, 240, 250),
                    new WpfPoint(0.2, 0.0),
                    new WpfPoint(0.8, 1.0)),
                BorderBrush = new SolidColorBrush(WpfColor.FromArgb(195, 255, 255, 255)),
                BorderThickness = new Thickness(1.0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                CacheMode = new BitmapCache { RenderAtScale = 1.25 },
                Effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 13,
                    ShadowDepth = 3,
                    Direction = 270,
                    Opacity = 0.22
                }
            };

            var iconImage = new Image
            {
                Width = 50,
                Height = 50,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Clip = new RectangleGeometry(new Rect(0, 0, 50, 50), 10, 10)
            };
            RenderOptions.SetBitmapScalingMode(iconImage, BitmapScalingMode.HighQuality);
            filledCard.Child = iconImage;

            var highlightBorder = new Border
            {
                Width = 72,
                Height = 72,
                CornerRadius = new CornerRadius(19),
                BorderBrush = new SolidColorBrush(WpfColor.FromArgb(235, 114, 134, 255)),
                BorderThickness = new Thickness(2.4),
                Background = new SolidColorBrush(WpfColor.FromArgb(45, 130, 150, 255)),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };

            hostGrid.Children.Add(emptyCard);
            hostGrid.Children.Add(filledCard);
            hostGrid.Children.Add(highlightBorder);

            hostGrid.MouseEnter += (_, _) => OnSlotMouseEnter(slotIndex);
            hostGrid.MouseLeave += (_, _) => OnSlotMouseLeave(slotIndex);
            hostGrid.MouseLeftButtonDown += (_, e) => OnSlotMouseLeftButtonDown(slotIndex, e);
            hostGrid.MouseMove += (_, e) => OnSlotMouseMove(slotIndex, e);
            hostGrid.MouseLeftButtonUp += (_, e) => OnSlotMouseLeftButtonUp(slotIndex, e);
            hostGrid.MouseRightButtonUp += (_, e) => OnSlotMouseRightButtonUp(slotIndex, e);

            hostGrid.DragEnter += (_, e) => OnSlotDragOver(slotIndex, e);
            hostGrid.DragOver += (_, e) => OnSlotDragOver(slotIndex, e);
            hostGrid.DragLeave += (_, _) => SetSlotDragHighlight(slotIndex, false);
            hostGrid.Drop += (_, e) => OnSlotDrop(slotIndex, e);

            Canvas.SetLeft(hostGrid, cx - SlotHitSize / 2.0);
            Canvas.SetTop(hostGrid, cy - SlotHitSize / 2.0);
            SlotsCanvas.Children.Add(hostGrid);

            _slotVisuals[i] = new SlotVisualHolder(hostGrid, emptyCard, filledCard, iconImage, highlightBorder, scaleTransform, new WpfPoint(cx, cy));
        }
    }

    public void RefreshAllSlots()
    {
        for (var i = 0; i < 8; i++) RefreshSlot(i);
    }

    public void RefreshSlot(int index)
    {
        if (index is < 0 or >= 8) return;

        var slot = _configService.Config.Slots[index];
        var holder = _slotVisuals[index];

        if (slot.IsEmpty)
        {
            holder.IconImage.Source = null;
            holder.FilledCard.Visibility = Visibility.Collapsed;
            holder.EmptyCard.Visibility = Visibility.Visible;
            holder.HostGrid.Cursor = WpfCursors.Arrow;
        }
        else
        {
            var iconPath = _configService.GetIconFullPath(slot);
            holder.IconImage.Source = ShellIconExtractor.LoadBitmapImageUnlocked(iconPath);
            holder.EmptyCard.Visibility = Visibility.Collapsed;
            holder.FilledCard.Visibility = Visibility.Visible;
            holder.HostGrid.Cursor = WpfCursors.Hand;
        }
    }

    private void AnimateSlotScale(int index, double targetScale)
    {
        if (index is < 0 or >= 8) return;
        var anim = new DoubleAnimation(targetScale, new Duration(TimeSpan.FromMilliseconds(125)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        _slotVisuals[index].ScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        _slotVisuals[index].ScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void PlaySlotDropBounce(int index)
    {
        if (index is < 0 or >= 8) return;
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.84, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(0))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.16, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(130)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(240)), new CubicEase { EasingMode = EasingMode.EaseInOut }));
        _slotVisuals[index].ScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        _slotVisuals[index].ScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void OnSlotMouseEnter(int index)
    {
        var slot = _configService.Config.Slots[index];
        if (!slot.IsEmpty)
        {
            AnimateSlotScale(index, 1.15);
            ShowCenterHint(slot.Name);
        }
        else
        {
            AnimateSlotScale(index, 1.06);
            ShowCenterHint($"空槽位 #{index + 1}（拖入图标或右键添加）");
        }
    }

    private void OnSlotMouseLeave(int index)
    {
        AnimateSlotScale(index, 1.0);
        HideCenterHint();
    }

    private void OnSlotMouseLeftButtonDown(int index, MouseButtonEventArgs e)
    {
        _pressedSlotIndex = index;
        _mouseDownPos = e.GetPosition(this);
        e.Handled = true;
    }

    private void OnSlotMouseMove(int index, MouseEventArgs e)
    {
        if (_pressedSlotIndex != index || e.LeftButton != MouseButtonState.Pressed || _dragSourceIndex >= 0)
            return;

        var slot = _configService.Config.Slots[index];
        if (slot.IsEmpty) return;

        var pos = e.GetPosition(this);
        if ((pos - _mouseDownPos).Length >= 8.0)
        {
            _pressedSlotIndex = -1;
            _dragSourceIndex = index;
            PublishHitRegion();
            try
            {
                var data = new DataObject(InternalSlotDragFormat, "slot");
                DragDrop.DoDragDrop(_slotVisuals[index].HostGrid, data, WpfDragDropEffects.Move);
            }
            finally
            {
                _dragSourceIndex = -1;
                RefreshGraceWindow();
                ResetDragHighlights();
            }
        }
    }

    private async void OnSlotMouseLeftButtonUp(int index, MouseButtonEventArgs e)
    {
        if (_pressedSlotIndex != index)
        {
            _pressedSlotIndex = -1;
            return;
        }

        _pressedSlotIndex = -1;
        e.Handled = true;

        var slot = _configService.Config.Slots[index];
        if (slot.IsEmpty)
        {
            ShowCenterHint("可将图标拖入此槽位，或右键选择应用");
            return;
        }

        await LaunchSlotAsync(slot);
    }

    private async Task LaunchSlotAsync(RingSlotConfig slot)
    {
        var name = slot.Name;
        var launchPath = _configService.ResolveLaunchPath(slot);
        if (string.IsNullOrWhiteSpace(launchPath))
        {
            ShowCenterHint("目标路径无效，请重新选择");
            return;
        }

        if (!slot.IsUrl && !File.Exists(launchPath) && !Directory.Exists(launchPath))
        {
            if (!File.Exists(slot.OriginalPath) && !Directory.Exists(slot.OriginalPath))
            {
                ShowCenterHint("找不到目标或无权访问，请重新选择");
                return;
            }
            launchPath = slot.OriginalPath;
        }

        try
        {
            if (!slot.IsUrl && Directory.Exists(launchPath))
            {
                // Explorer records the foreground window to detect a later user switch.
                if (!_configService.Config.PinRing) HideRing(immediate: true);
                await ExplorerFolderLauncher.OpenAsync(launchPath, CancellationToken.None);
                if (_allowRealClose) return;
            }
            else
            {
                var psi = new ProcessStartInfo { FileName = launchPath, UseShellExecute = true };
                if (!slot.IsUrl && !string.IsNullOrWhiteSpace(slot.WorkingDirectory) && Directory.Exists(slot.WorkingDirectory))
                    psi.WorkingDirectory = slot.WorkingDirectory;
                using var process = Process.Start(psi);
                if (!_configService.Config.PinRing) HideRing();
            }

            SlotLaunched?.Invoke(name);
        }
        catch (Exception ex)
        {
            if (_allowRealClose) return;
            if (IsVisible && !_isAnimatingOut) ShowCenterHint($"无法打开“{name}”　{ex.Message}");
            else MessageBox.Show($"无法打开“{name}”\n{ex.Message}", "清桌 · 圆环面板", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private bool PrepareDrop(WpfDragEventArgs e)
    {
        e.Handled = true;
        e.Effects = WpfDragDropEffects.None;
        try
        {
            if (_dragSourceIndex >= 0 && e.Data.GetDataPresent(InternalSlotDragFormat))
                e.Effects = e.AllowedEffects & WpfDragDropEffects.Move;
            else if (e.Data.GetDataPresent(WpfDataFormats.FileDrop) ||
                     (Uri.TryCreate(GetDropText(e.Data)?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
            {
                // A ring slot takes a reference or a copy, never ownership of the dragged file.
                e.Effects = (e.AllowedEffects & WpfDragDropEffects.Copy) != 0
                    ? WpfDragDropEffects.Copy : e.AllowedEffects & WpfDragDropEffects.Link;
            }
        }
        catch { return false; }
        return e.Effects != WpfDragDropEffects.None;
    }

    private static string? GetDropText(IDataObject data) =>
        (data.GetData(WpfDataFormats.UnicodeText) ?? data.GetData(WpfDataFormats.Text)) as string;

    private void OnSlotDragOver(int slotIndex, WpfDragEventArgs e)
    {
        if (!PrepareDrop(e)) return;
        HighlightSingleDragSlot(slotIndex);
        ShowCenterHint(e.Effects == WpfDragDropEffects.Move ? $"交换到槽位 #{slotIndex + 1}" : $"放入槽位 #{slotIndex + 1}");
    }

    private void OnSlotDrop(int slotIndex, WpfDragEventArgs e)
    {
        ResetDragHighlights();
        RefreshGraceWindow();
        if (PrepareDrop(e)) HandleDropAtSlot(slotIndex, e.Data);
    }

    private void Ring_DragEnter(object sender, WpfDragEventArgs e) => Ring_DragOver(sender, e);

    private void Ring_DragOver(object sender, WpfDragEventArgs e)
    {
        var nearest = FindNearestSlotIndex(e.GetPosition(SlotsCanvas));
        OnSlotDragOver(nearest, e);
    }

    private void Ring_DragLeave(object sender, WpfDragEventArgs e)
    {
        ResetDragHighlights();
        HideCenterHint();
    }

    private void Ring_Drop(object sender, WpfDragEventArgs e)
    {
        var nearest = FindNearestSlotIndex(e.GetPosition(SlotsCanvas));
        OnSlotDrop(nearest, e);
    }

    private void HandleDropAtSlot(int targetIndex, IDataObject data)
    {
        if (targetIndex is < 0 or >= 8) return;
        try
        {
            HandleDropAtSlotCore(targetIndex, data);
        }
        catch (Exception ex)
        {
            // Locked/inaccessible shortcuts, odd drag sources (COM errors) or full disks must not crash the tray app.
            _configService.DiscardChanges();
            RefreshAllSlots();
            ShowCenterHint("添加失败：" + ex.Message);
        }
    }

    private void HandleDropAtSlotCore(int targetIndex, IDataObject data)
    {
        if (_dragSourceIndex >= 0 && data.GetDataPresent(InternalSlotDragFormat))
        {
            var sourceIndex = _dragSourceIndex;
            if (sourceIndex != targetIndex && SwapSlots(sourceIndex, targetIndex))
            {
                PlaySlotDropBounce(sourceIndex);
                PlaySlotDropBounce(targetIndex);
                ShowCenterHint("已调整图标位置");
            }
            return;
        }

        if (data.GetDataPresent(WpfDataFormats.FileDrop) &&
            data.GetData(WpfDataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            if (files.Length == 1)
            {
                var slot = _configService.Config.Slots[targetIndex];
                if (ShellIconExtractor.PopulateSlotFromPath(files[0], slot, _configService))
                {
                    if (!SaveChanges()) return;
                    RefreshSlot(targetIndex);
                    PlaySlotDropBounce(targetIndex);
                    ShowCenterHint($"已添加：{slot.Name}");
                    ConfigChanged?.Invoke();
                }
            }
            else
            {
                var added = 0;
                var slots = _configService.Config.Slots;
                // Reserve each destination once, filling gaps clockwise before replacing occupied slots.
                var destinations = Enumerable.Range(1, 7).Select(step => (targetIndex + step) % 8)
                    .OrderBy(index => !slots[index].IsEmpty).Prepend(targetIndex).ToArray();
                foreach (var file in files)
                {
                    if (added >= 8) break;
                    var chosen = destinations[added];
                    var slot = slots[chosen];
                    if (ShellIconExtractor.PopulateSlotFromPath(file, slot, _configService))
                    {
                        RefreshSlot(chosen);
                        PlaySlotDropBounce(chosen);
                        added++;
                    }
                }
                if (added > 0)
                {
                    if (!SaveChanges()) return;
                    ShowCenterHint($"已批量放入 {added} 个图标");
                    ConfigChanged?.Invoke();
                }
            }
            return;
        }

        var rawText = GetDropText(data);
        if (!string.IsNullOrWhiteSpace(rawText))
        {
            var slot = _configService.Config.Slots[targetIndex];
            if (ShellIconExtractor.PopulateSlotFromUrl(rawText, slot, _configService))
            {
                if (!SaveChanges()) return;
                RefreshSlot(targetIndex);
                PlaySlotDropBounce(targetIndex);
                ShowCenterHint($"已添加链接：{slot.Name}");
                ConfigChanged?.Invoke();
            }
        }
    }

    private bool SaveChanges()
    {
        if (_configService.Save()) return true;
        RefreshAllSlots();
        UpdatePinBadge();
        ConfigChanged?.Invoke();
        ShowCenterHint("保存失败，已恢复原配置");
        return false;
    }

    private bool SwapSlots(int a, int b)
    {
        var slotA = _configService.Config.Slots[a];
        var slotB = _configService.Config.Slots[b];
        _configService.Config.Slots[a] = slotB;
        _configService.Config.Slots[b] = slotA;
        slotB.Index = a;
        slotA.Index = b;

        if (!SaveChanges()) return false;
        RefreshSlot(a);
        RefreshSlot(b);
        ConfigChanged?.Invoke();
        return true;
    }

    private int FindNearestSlotIndex(WpfPoint canvasPoint)
    {
        var bestIndex = 0;
        var bestDistSq = double.MaxValue;
        for (var i = 0; i < 8; i++)
        {
            var c = _slotVisuals[i].Center;
            var dx = canvasPoint.X - c.X;
            var dy = canvasPoint.Y - c.Y;
            var d2 = dx * dx + dy * dy;
            if (d2 < bestDistSq) { bestDistSq = d2; bestIndex = i; }
        }
        return bestIndex;
    }

    private void HighlightSingleDragSlot(int index)
    {
        if (_dragHoverSlotIndex == index) return;
        ResetDragHighlights();
        _dragHoverSlotIndex = index;
        SetSlotDragHighlight(index, true);
    }

    private void SetSlotDragHighlight(int index, bool highlighted)
    {
        if (index is < 0 or >= 8) return;
        _slotVisuals[index].HighlightBorder.Visibility = highlighted ? Visibility.Visible : Visibility.Collapsed;
        AnimateSlotScale(index, highlighted ? 1.14 : 1.0);
    }

    private void ResetDragHighlights()
    {
        for (var i = 0; i < 8; i++)
        {
            _slotVisuals[i].HighlightBorder.Visibility = Visibility.Collapsed;
            AnimateSlotScale(i, 1.0);
        }
        _dragHoverSlotIndex = -1;
    }

    private void OnSlotMouseRightButtonUp(int index, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var slot = _configService.Config.Slots[index];

        var menu = CreateMenu();
        if (menu is null) return;

        if (!slot.IsEmpty)
        {
            var openItem = new WinForms.ToolStripMenuItem($"打开「{slot.Name}」") { Font = BoldMenuFont };
            openItem.Click += async (_, _) =>
            {
                await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Normal);
                if (IsVisible && !_allowRealClose) await LaunchSlotAsync(slot);
            };
            menu.Items.Add(openItem);

            if (!slot.IsUrl && !string.IsNullOrWhiteSpace(slot.OriginalPath) &&
                (File.Exists(slot.OriginalPath) || Directory.Exists(slot.OriginalPath)))
            {
                var openLocItem = new WinForms.ToolStripMenuItem("打开所在文件夹");
                openLocItem.Click += (_, _) =>
                {
                    try
                    {
                        using var proc = Process.Start("explorer.exe", $"/select,\"{slot.OriginalPath}\"");
                        if (!_configService.Config.PinRing) HideRing();
                    }
                    catch (Exception ex) { ShowCenterHint($"无法定位“{slot.Name}”　{ex.Message}"); }
                };
                menu.Items.Add(openLocItem);
            }

            menu.Items.Add(new WinForms.ToolStripSeparator());
        }

        var pickFileItem = new WinForms.ToolStripMenuItem(slot.IsEmpty ? "选择应用或文件..." : "更换为其他文件...");
        pickFileItem.Click += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible && !_allowRealClose) BrowseFileForSlot(index);
        });
        menu.Items.Add(pickFileItem);

        var pickFolderItem = new WinForms.ToolStripMenuItem("选择文件夹...");
        pickFolderItem.Click += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible && !_allowRealClose) BrowseFolderForSlot(index);
        });
        menu.Items.Add(pickFolderItem);

        if (!slot.IsEmpty)
        {
            menu.Items.Add(new WinForms.ToolStripSeparator());
            var clearItem = new WinForms.ToolStripMenuItem("移除此图标");
            clearItem.Click += (_, _) =>
            {
                _configService.ClearSlotFiles(slot);
                if (!SaveChanges()) return;
                RefreshSlot(index);
                ConfigChanged?.Invoke();
            };
            menu.Items.Add(clearItem);
        }

        menu.Show(WinForms.Cursor.Position);
    }

    private void RingBody_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var menu = CreateMenu();
        if (menu is null) return;

        var pinItem = new WinForms.ToolStripMenuItem("固定圆环（批量拖入时不自动隐藏）")
        {
            Checked = _configService.Config.PinRing
        };
        pinItem.Click += (_, _) =>
        {
            _configService.Config.PinRing = !_configService.Config.PinRing;
            if (!SaveChanges()) return;
            UpdatePinBadge();
            ConfigChanged?.Invoke();
        };
        menu.Items.Add(pinItem);

        var cursorPopupItem = new WinForms.ToolStripMenuItem("在鼠标位置弹出（关闭则屏幕居中）")
        {
            Checked = _configService.Config.PopupAtCursor
        };
        cursorPopupItem.Click += (_, _) =>
        {
            _configService.Config.PopupAtCursor = !_configService.Config.PopupAtCursor;
            if (!SaveChanges()) return;
            ConfigChanged?.Invoke();
        };
        menu.Items.Add(cursorPopupItem);

        menu.Items.Add(new WinForms.ToolStripSeparator());

        var hideItem = new WinForms.ToolStripMenuItem("收起圆环");
        hideItem.Click += (_, _) => HideRing();
        menu.Items.Add(hideItem);

        menu.Show(WinForms.Cursor.Position);
    }

    public bool BrowseFileForSlot(int index, Window? ownerWindow = null)
    {
        if (_isDialogOpen) return false;
        _isDialogOpen = true;
        PublishHitRegion();
        var owner = ResolveDialogOwner(ownerWindow, out var restoreTopmost);
        try
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = $"选择放入槽位 #{index + 1} 的应用或文件",
                Filter = "所有文件 (*.*)|*.*|应用程序 (*.exe;*.lnk)|*.exe;*.lnk",
                DereferenceLinks = false
            };

            var ok = owner is not null ? dlg.ShowDialog(owner) == true : dlg.ShowDialog() == true;
            return ok && TryPopulateSlot(index, dlg.FileName);
        }
        finally
        {
            if (restoreTopmost && IsVisible) Topmost = true;
            _isDialogOpen = false;
            RefreshGraceWindow();
        }
    }

    private Window? ResolveDialogOwner(Window? explicitOwner, out bool restoreTopmost)
    {
        restoreTopmost = false;
        if (explicitOwner is { IsVisible: true }) return explicitOwner;
        if (IsVisible)
        {
            // Temporarily drop Topmost while the modal picker is open so the 580x580 ring never covers the dialog.
            if (Topmost)
            {
                Topmost = false;
                restoreTopmost = true;
            }
            return this;
        }
        return null;
    }

    private bool TryPopulateSlot(int index, string path)
    {
        try
        {
            var slot = _configService.Config.Slots[index];
            if (!ShellIconExtractor.PopulateSlotFromPath(path, slot, _configService)) return false;
            if (!SaveChanges()) return false;
            RefreshSlot(index);
            PlaySlotDropBounce(index);
            ConfigChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            RefreshSlot(index);
            ShowCenterHint("添加失败：" + ex.Message);
            return false;
        }
    }

    public bool BrowseFolderForSlot(int index, Window? ownerWindow = null)
    {
        if (_isDialogOpen) return false;
        _isDialogOpen = true;
        PublishHitRegion();
        var owner = ResolveDialogOwner(ownerWindow, out var restoreTopmost);
        try
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = $"选择放入槽位 #{index + 1} 的文件夹"
            };

            var ok = owner is not null ? dlg.ShowDialog(owner) == true : dlg.ShowDialog() == true;
            return ok && !string.IsNullOrWhiteSpace(dlg.FolderName) && TryPopulateSlot(index, dlg.FolderName);
        }
        finally
        {
            if (restoreTopmost && IsVisible) Topmost = true;
            _isDialogOpen = false;
            RefreshGraceWindow();
        }
    }

    private void ShowCenterHint(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) { HideCenterHint(); return; }
        CenterHintText.Text = text;
        CenterHintBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, new Duration(TimeSpan.FromMilliseconds(95))));
    }

    private void HideCenterHint()
    {
        CenterHintBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, new Duration(TimeSpan.FromMilliseconds(110))));
    }

    private sealed record SlotVisualHolder(
        Grid HostGrid,
        Border EmptyCard,
        Border FilledCard,
        Image IconImage,
        Border HighlightBorder,
        ScaleTransform ScaleTransform,
        WpfPoint Center);
}
