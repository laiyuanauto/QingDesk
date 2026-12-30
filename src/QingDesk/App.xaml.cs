using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using GestureFlow.App;
using Microsoft.Win32;
using QingDesk.Dialogs;
using QingDesk.Models;
using QingDesk.Native;
using QingDesk.Services;
using QingDesk.Windows;
using Forms = System.Windows.Forms;

namespace QingDesk;

public partial class App : Application
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRegName = "QingDesk";
    private const double ConversationLeft = 28, AntigravityTop = 226, CodexTop = 464, OrcaTop = 702;

    private Mutex? _singleInstance;
    private AppConfig _config = new();
    private DesktopScanner? _scanner;
    private Forms.NotifyIcon? _tray;
    private Icon? _trayIcon;

    private WeatherWidget? _weatherWidget;
    private RecentFoldersWidget? _recentFoldersWidget;
    private ConversationsWidget? _antigravityWidget;
    private ConversationsWidget? _codexWidget;
    private ConversationsWidget? _orcaWidget;
    private bool _hasOrca;
    private readonly DispatcherTimer _clientTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private (bool Antigravity, bool Codex) _clients;
    private bool _checkingClients;
    private DockCapsuleWindow? _dockCapsule;
    private IslandWindow? _island;
    private DockSettingsDialog? _dockSettings;
    private CityDialog? _cityDialog;
    private GestureHost? _gestures;
    private DesktopDrawerWindow? _drawer;

    private readonly Dictionary<string, (WidgetWindowBase Window, double DefaultLeft, double DefaultTop, string Label)> _widgets = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<DesktopItem> _latestDesktopItems = [];
    private readonly DispatcherTimer _desktopRetry = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private int _retriesLeft;
    private volatile bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(true, "QingDesk_SingleInstance_Mutex_v1", out var createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, _) => DesktopInterop.Icons.Restore();
        SessionEnding += (_, _) => PrepareToExit();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        _config = AppConfig.Load();
        _desktopRetry.Tick += (_, _) => SynchronizeDesktop();

        InitWidgets();
        InitDockAndDrawer();
        InitTrayIcon();
        _island = new IslandWindow(_config);
        _island.HideRequested += ToggleIsland;
        _island.Enable(_config.ShowIsland);
        OnExplorerReady();

        _scanner = new DesktopScanner();
        _scanner.Changed += () =>
        {
            if (!_exiting && !Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(ReloadDesktopItemsAsync);
        };
        ReloadDesktopItemsAsync();
        StartGestures();
    }

    private void PrepareToExit()
    {
        _exiting = true;
        _desktopRetry.Stop();
        _clientTimer.Stop();
        foreach (var entry in _widgets.Values) entry.Window.AllowClose = true;
        if (_island != null) _island.AllowClose = true;
        if (_dockCapsule != null) _dockCapsule.AllowClose = true;
        if (_drawer != null) _drawer.AllowClose = true;
        DesktopInterop.Icons.Restore();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        PrepareToExit();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _gestures?.Dispose();

        _scanner?.Dispose();
        if (_tray != null)
        {
            _tray.Visible = false;
            var menu = _tray.ContextMenuStrip;
            _tray.ContextMenuStrip = null;
            menu?.Dispose();
            _tray.Dispose();
        }
        _trayIcon?.Dispose();
        _singleInstance?.Dispose();

        base.OnExit(e);
    }

    private void InitWidgets()
    {
        // Clean macOS Sonoma left-aligned default cluster (leaves >70% of sunlit wallpaper open).
        _weatherWidget = new WeatherWidget(_config, 28, 28);
        _weatherWidget.ChangeCityRequested += OpenCityDialog;

        _recentFoldersWidget = new RecentFoldersWidget(_config, 238, 28);

        _antigravityWidget = new ConversationsWidget(
            widgetKey: "antigravity",
            title: "Antigravity · 最新对话",
            accentColor: System.Windows.Media.Color.FromRgb(79, 110, 247),
            launchUri: "antigravity://",
            loader: () => ConversationService.GetAntigravityRecent(5),
            config: _config,
            defaultLeft: ConversationLeft,
            defaultTop: AntigravityTop);

        _codexWidget = new ConversationsWidget(
            widgetKey: "codex",
            title: "Codex (GPT) · 最新对话",
            accentColor: System.Windows.Media.Color.FromRgb(16, 163, 127),
            launchUri: "codex://",
            loader: () => ConversationService.GetCodexRecent(5),
            config: _config,
            defaultLeft: ConversationLeft,
            defaultTop: CodexTop);

        _orcaWidget = new ConversationsWidget(
            "orca", "Orca · 最新对话", System.Windows.Media.Color.FromRgb(128, 86, 229),
            "orca://", IslandActivity.OrcaRecent, _config, ConversationLeft, OrcaTop);

        RegisterWidget(_weatherWidget, 28, 28, "天气");
        RegisterWidget(_recentFoldersWidget, 238, 28, "最近文件夹");
        RegisterWidget(new HardwareWidget(_config), 0, 0, "系统监控");
        RegisterWidget(_antigravityWidget, ConversationLeft, AntigravityTop, "Antigravity 最新对话");
        RegisterWidget(_codexWidget, ConversationLeft, CodexTop, "Codex (GPT) 最新对话");
        RegisterWidget(_orcaWidget, ConversationLeft, OrcaTop, "Orca 最新对话");
        _clientTimer.Tick += (_, _) => CheckClientsAsync();
        _clientTimer.Start();
        CheckClientsAsync();
    }

    private void RegisterWidget(WidgetWindowBase widget, double defaultLeft, double defaultTop, string label)
    {
        _widgets[widget.WidgetKey] = (widget, defaultLeft, defaultTop, label);
        widget.PlacementCommitted += SaveUserSettings;
        widget.LockToggled += SaveUserSettings;
        widget.HideRequested += key => SetWidgetVisible(key, false);

        var placement = _config.GetOrCreatePlacement(widget.WidgetKey, defaultLeft, defaultTop);
        if (placement.Visible && widget is not ConversationsWidget) widget.Show();
    }

    private async void CheckClientsAsync()
    {
        if (_checkingClients || _exiting) return;
        _checkingClients = true;
        try
        {
            var (detected, orca) = await Task.Run(() => (ConversationClientDetector.Detect(), ConversationClientDetector.HasOrca()));
            if (_exiting || (detected == _clients && orca == _hasOrca)) return;
            _clients = detected;
            _hasOrca = orca;
            ApplyConversationLayout();
        }
        finally { _checkingClients = false; }
    }

    internal static (bool ShowAntigravity, bool ShowCodex, double Top) ResolveConversationLayout(
        (bool Antigravity, bool Codex) clients, WidgetPlacement antigravity, WidgetPlacement codex)
    {
        bool showAntigravity = clients.Antigravity && antigravity.Visible;
        bool moveUp = !showAntigravity && codex.Left == ConversationLeft && codex.Top == CodexTop;
        return (showAntigravity, clients.Codex && codex.Visible, moveUp ? AntigravityTop : codex.Top);
    }

    private void ApplyConversationLayout()
    {
        if (_antigravityWidget == null || _codexWidget == null) return;
        var ag = _config.GetOrCreatePlacement("antigravity", ConversationLeft, AntigravityTop);
        var codex = _config.GetOrCreatePlacement("codex", ConversationLeft, CodexTop);
        var layout = ResolveConversationLayout(_clients, ag, codex);
        // Compact the default layout only on screen. Keep user positions and visibility in config.
        _codexWidget.SetPosition(codex.Left, layout.Top);
        SetWindowVisible(_antigravityWidget, layout.ShowAntigravity);
        SetWindowVisible(_codexWidget, layout.ShowCodex);
        if (_orcaWidget == null) return;
        var orca = _config.GetOrCreatePlacement("orca", ConversationLeft, OrcaTop);
        var (left, top) = OrcaPosition(orca, layout.ShowAntigravity, layout.ShowCodex, SystemParameters.WorkArea);
        _orcaWidget.SetPosition(left, top);
        SetWindowVisible(_orcaWidget, _hasOrca && orca.Visible);
    }

    internal static (double Left, double Top) OrcaPosition(WidgetPlacement orca, bool showAg, bool showCodex, Rect work)
    {
        if (orca.Left != ConversationLeft || orca.Top != OrcaTop) return (orca.Left, orca.Top);
        var top = AntigravityTop + (showAg ? 238 : 0) + (showCodex ? 238 : 0);
        return top + 236 > work.Bottom && work.Width >= 1010
            ? (516, AntigravityTop) : (ConversationLeft, top);
    }

    private static void SetWindowVisible(WidgetWindowBase window, bool visible)
    {
        if (visible == window.IsVisible) return;
        if (visible)
        {
            window.Show();
            window.EnsureDesktopZOrder();
        }
        else window.Hide();
    }

    private void InitDockAndDrawer()
    {
        _drawer = new DesktopDrawerWindow
        {
            IsPathPinned = path => PinnedAppService.IsPinned(_config, path)
        };
        _drawer.TogglePinRequested += TogglePinDesktopItem;

        _dockCapsule = new DockCapsuleWindow();
        _dockCapsule.ExplorerRestarted += OnExplorerReady;
        _dockCapsule.CapsuleClicked += ToggleDrawer;
        _dockCapsule.ToggleSystemIconsRequested += ToggleSystemDesktopIcons;
        _dockCapsule.ConfigureDockRequested += OpenDockSettings;
        _dockCapsule.ToggleIslandRequested += ToggleIsland;
        _dockCapsule.ShowRingRequested += () => RunGestureCommand(host => host.ShowRingLauncher());
        _dockCapsule.GestureSettingsRequested += () => RunGestureCommand(host => host.ShowShell());
        _dockCapsule.RestoreDefaultPinnedAppsRequested += RestoreDefaultPinnedApps;
        _dockCapsule.PinnedAppLaunchRequested += LaunchPinnedApp;
        _dockCapsule.PinnedAppRevealRequested += RevealPinnedApp;
        _dockCapsule.PinnedAppUnpinRequested += UnpinPinnedApp;
        _dockCapsule.PinnedAppMoveRequested += MovePinnedApp;
        _dockCapsule.OpenDesktopFolderRequested += () =>
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!Directory.Exists(desktop)) return;
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{desktop}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"无法打开桌面目录：\n{ex.Message}", "清桌", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        _dockCapsule.Show();
    }

    private void ToggleIsland()
    {
        _config.ShowIsland = !_config.ShowIsland;
        _island?.SaveSettings();
    }

    private void StartGestures()
    {
        if (_gestures != null || _exiting) return;
        var host = new GestureHost(
            () => { if (_drawer?.IsVisible != true) ToggleDrawer(); },
            () => OpenDockSettings([]));
        try
        {
            host.Start();
            _gestures = host;
        }
        catch (Exception ex)
        {
            host.Dispose();
            _tray?.ShowBalloonTip(5000, "清桌 · 手势未启动", ex.Message, Forms.ToolTipIcon.Warning);
        }
    }

    private void RunGestureCommand(Action<GestureHost> command)
    {
        if (_dockSettings != null)
        {
            _dockSettings.Activate();
            return;
        }
        StartGestures();
        if (_gestures == null) return;
        try { command(_gestures); }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "清桌 · 鼠标手势", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ToggleDrawer()
    {
        if (_dockSettings != null)
        {
            _dockSettings.Activate();
            return;
        }
        if (_drawer == null) return;
        if (_drawer.IsVisible)
        {
            _drawer.Dismiss();
            return;
        }
        if (_drawer.WasJustClosed) return;
        _drawer.OpenAboveDock();
    }

    private int _scanVersion;
    private int _pinnedVersion;

    private void ReloadDesktopItemsAsync()
    {
        if (_scanner == null || _exiting) return;
        var version = Interlocked.Increment(ref _scanVersion);
        var pinnedSnapshotVersion = Volatile.Read(ref _pinnedVersion);
        var needsDefaultSeed = _config.PinnedApps == null;
        var existingEntries = _config.PinnedApps?
            .Where(p => p != null)
            .Select(p => p.Copy())
            .ToList();

        // Shell COM icon extraction (IShellItemImageFactory) requires an STA thread.
        var sta = new Thread(() =>
        {
            try
            {
                bool IsStale() => version != Volatile.Read(ref _scanVersion) || _exiting;

                // Stage 1 (<100ms): list desktop paths and extract pinned Dock icons immediately.
                var stage1Items = _scanner.Scan(loadIcons: false);
                if (IsStale()) return;

                var tempConfig = new AppConfig { PinnedApps = needsDefaultSeed ? null : existingEntries };
                var seeded = PinnedAppService.EnsureInitialized(tempConfig, stage1Items);
                var entriesToBuild = tempConfig.PinnedApps ?? [];
                var dockItems = PinnedAppService.BuildDockItems(entriesToBuild, stage1Items, loadMissingIcons: true, out var healedPaths);

                // Seed scanner icon cache with Stage 1 icons to avoid extracting pinned icons twice in Stage 2.
                var itemLookup = stage1Items.ToDictionary(i => PinnedAppService.NormalizePath(i.FullPath), i => i, StringComparer.OrdinalIgnoreCase);
                foreach (var dockItem in dockItems)
                {
                    if (!dockItem.HasCustomIcon && dockItem.Icon != null &&
                        itemLookup.TryGetValue(PinnedAppService.NormalizePath(dockItem.FullPath), out var match))
                        _scanner.SeedIconCache(match.FullPath, match.LastWriteTime, dockItem.Icon);
                }

                // Publish immutable metadata snapshot for Stage 1 while Stage 2 populates icons into a separate list.
                var stage1Snapshot = stage1Items.Select(i => new DesktopItem
                {
                    FullPath = i.FullPath,
                    DisplayName = i.DisplayName,
                    Category = i.Category,
                    IsPublicDesktop = i.IsPublicDesktop,
                    LastWriteTime = i.LastWriteTime
                }).ToList();

                if (IsStale()) return;
                Dispatcher.BeginInvoke(() =>
                {
                    if (IsStale()) return;
                    if (_latestDesktopItems.Count == 0) _latestDesktopItems = stage1Snapshot;

                    if (pinnedSnapshotVersion == Volatile.Read(ref _pinnedVersion))
                    {
                        bool configChanged = false;
                        if (seeded && _config.PinnedApps == null && tempConfig.PinnedApps != null)
                        {
                            _config.PinnedApps = tempConfig.PinnedApps;
                            configChanged = true;
                        }
                        if (PinnedAppService.ApplyHealedPaths(_config, healedPaths))
                            configChanged = true;

                        if (configChanged) _config.Save();
                        _dockCapsule?.UpdatePinnedApps(dockItems);
                    }
                    else
                    {
                        RefreshPinnedAppsAsync();
                    }
                });

                // Stage 2: populate all desktop drawer icons in the background, aborting early if superseded.
                _scanner.PopulateIcons(stage1Items, IsStale);
                if (IsStale()) return;
                Dispatcher.BeginInvoke(() =>
                {
                    if (IsStale()) return;
                    _latestDesktopItems = stage1Items;
                    _drawer?.UpdateItems(stage1Items);
                    _dockCapsule?.UpdatePreview(stage1Items);
                });
            }
            catch
            {
                // Isolate background COM/filesystem failures so desktop refresh can never terminate the app.
            }
        })
        {
            IsBackground = true
        };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
    }

    private void RefreshPinnedAppsAsync()
    {
        var pinnedVersion = Interlocked.Increment(ref _pinnedVersion);
        var scanSnapshotVersion = Volatile.Read(ref _scanVersion);
        var entries = (_config.PinnedApps ?? [])
            .Where(p => p != null)
            .Select(p => p.Copy())
            .ToList();
        var desktopSnapshot = _latestDesktopItems;

        var sta = new Thread(() =>
        {
            try
            {
                bool IsStale() =>
                    pinnedVersion != Volatile.Read(ref _pinnedVersion) ||
                    scanSnapshotVersion != Volatile.Read(ref _scanVersion) ||
                    _exiting;

                var dockItems = PinnedAppService.BuildDockItems(entries, desktopSnapshot, loadMissingIcons: true, out var healedPaths);
                if (IsStale()) return;
                Dispatcher.BeginInvoke(() =>
                {
                    if (IsStale()) return;
                    if (PinnedAppService.ApplyHealedPaths(_config, healedPaths)) _config.Save();
                    _dockCapsule?.UpdatePinnedApps(dockItems);
                });
            }
            catch
            {
                // Keep existing Dock state intact if a transient shell error occurs.
            }
        })
        {
            IsBackground = true
        };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
    }

    private void EditPinnedApps(Func<AppConfig, bool> edit)
    {
        var draft = new AppConfig { PinnedApps = _config.PinnedApps?.Select(p => p.Copy()).ToList() };
        if (edit(draft) && draft.PinnedApps != null) SaveDockSettings(draft.PinnedApps);
    }

    private void TogglePinDesktopItem(DesktopItem item) =>
        EditPinnedApps(draft => PinnedAppService.IsPinned(draft, item.FullPath)
            ? PinnedAppService.Unpin(draft, item.FullPath)
            : PinnedAppService.Pin(draft, item.DisplayName, item.FullPath));

    private void UnpinPinnedApp(DockAppItem item) =>
        EditPinnedApps(draft => PinnedAppService.Unpin(draft, item.FullPath));

    private void MovePinnedApp(DockAppItem item, int delta) =>
        EditPinnedApps(draft => PinnedAppService.Move(draft, item.FullPath, delta));

    private IReadOnlyList<DesktopItem> GetDesktopItems() =>
        _latestDesktopItems.Count > 0 ? _latestDesktopItems : DesktopScanner.ScanDirectories(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));

    private void OpenDockSettings(string[] paths)
    {
        if (_dockSettings != null)
        {
            if (paths.Length > 0) _dockSettings.AddPaths(paths);
            _dockSettings.Activate();
            return;
        }
        _drawer?.Dismiss();
        var entries = _config.PinnedApps ?? PinnedAppService.ResolveDefaultPinnedApps(GetDesktopItems());
        _dockSettings = new DockSettingsDialog(entries);
        try
        {
            if (paths.Length > 0) _dockSettings.AddPaths(paths);
            if (_dockSettings.ShowDialog() == true && !_exiting)
                SaveDockSettings(_dockSettings.Entries);
        }
        finally { _dockSettings = null; }
    }

    private void SaveDockSettings(List<PinnedAppEntry> entries)
    {
        if (!_config.TrySavePinnedApps(entries))
        {
            MessageBox.Show("无法保存 Dock 配置，已保留原有图标。请检查配置目录的写入权限和可用空间。",
                "清桌", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        RefreshPinnedAppsAsync();
    }

    private void RestoreDefaultPinnedApps()
    {
        if (_dockSettings != null)
        {
            _dockSettings.Activate();
            return;
        }
        EditPinnedApps(draft =>
        {
            if (!PinnedAppService.RestoreDefaults(draft, GetDesktopItems()))
            {
                MessageBox.Show("未在当前系统找到默认常用软件（博图 V21.1 / WinCC / Orca / Chrome），已保留现有 Dock 图标。", "清桌", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }
            return _config.PinnedApps is not { Count: > 0 } || MessageBox.Show(
                "恢复默认图标会替换当前 Dock 列表，包括自定义名称、图片和排序。确定恢复吗？",
                "清桌", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        });
    }

    private void LaunchPinnedApp(DockAppItem item)
    {
        if (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath))
        {
            MessageBox.Show($"找不到“{item.DisplayName}”对应的文件或快捷方式，可能已被移动或删除。", "清桌", MessageBoxButton.OK, MessageBoxImage.Warning);
            RefreshPinnedAppsAsync();
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开“{item.DisplayName}”：\n{ex.Message}", "清桌", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RevealPinnedApp(DockAppItem item)
    {
        if (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath))
        {
            MessageBox.Show($"找不到“{item.DisplayName}”对应的文件或快捷方式，已刷新 Dock。", "清桌", MessageBoxButton.OK, MessageBoxImage.Warning);
            RefreshPinnedAppsAsync();
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FullPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法定位“{item.DisplayName}”：\n{ex.Message}", "清桌", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void InitTrayIcon()
    {
        _trayIcon = CreateMinimalistTrayIcon();
        _tray = new Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "清桌 · macOS 极简桌面",
            Visible = true
        };
        _tray.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                Dispatcher.Invoke(ToggleDrawer);
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Opening += (_, _) => RebuildTrayMenu(menu);
        _tray.ContextMenuStrip = menu;
    }

    internal static void DisposeMenuItems(Forms.ContextMenuStrip menu)
    {
        for (var i = menu.Items.Count - 1; i >= 0; i--) menu.Items[i].Dispose();
        menu.Items.Clear();
    }

    private void RebuildTrayMenu(Forms.ContextMenuStrip menu)
    {
        DisposeMenuItems(menu);

        var openDrawerItem = new Forms.ToolStripMenuItem("展开桌面图标抽屉");
        openDrawerItem.Click += (_, _) => Dispatcher.Invoke(ToggleDrawer);
        menu.Items.Add(openDrawerItem);

        var configureDock = new Forms.ToolStripMenuItem("配置 Dock 图标…");
        configureDock.Click += (_, _) => Dispatcher.BeginInvoke(() => OpenDockSettings([]));
        menu.Items.Add(configureDock);

        var island = new Forms.ToolStripMenuItem("灵动岛");
        var showIsland = new Forms.ToolStripMenuItem("显示灵动岛") { Checked = _config.ShowIsland };
        showIsland.Click += (_, _) => Dispatcher.BeginInvoke(ToggleIsland);
        island.DropDownItems.Add(showIsland);
        var pin = new Forms.ToolStripMenuItem("始终置顶（全屏时隐藏）")
            { Checked = _config.IslandOnTop, Enabled = _config.ShowIsland };
        pin.Click += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            _config.IslandOnTop = !_config.IslandOnTop;
            _island?.SaveSettings();
        });
        island.DropDownItems.Add(pin);
        var notify = new Forms.ToolStripMenuItem("AI 任务结束提醒")
            { Checked = _config.NotifyAiFinished, Enabled = _config.ShowIsland };
        notify.Click += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            _config.NotifyAiFinished = !_config.NotifyAiFinished;
            _island?.SaveSettings();
        });
        island.DropDownItems.Add(notify);
        menu.Items.Add(island);

        var ring = new Forms.ToolStripMenuItem("显示圆环面板");
        ring.Click += (_, _) => Dispatcher.BeginInvoke(() => RunGestureCommand(h => h.ShowRingLauncher()));
        menu.Items.Add(ring);

        var gestures = new Forms.ToolStripMenuItem("鼠标手势");
        void AddGestureCommand(string label, Action<GestureHost> action) =>
            gestures.DropDownItems.Add(label, null, (_, _) => Dispatcher.BeginInvoke(() => RunGestureCommand(action)));
        AddGestureCommand("手势与圆环设置…", h => h.ShowShell());
        if (_gestures != null)
        {
            AddGestureCommand(_gestures.Settings.Enabled ? "暂停手势识别" : "恢复手势识别", h => h.ToggleEnabled());
            AddGestureCommand("修复鼠标监听", h => h.RepairMouseListener());
        }
        else AddGestureCommand("重新启动手势", h => h.ShowShell());
        menu.Items.Add(gestures);

        var iconsVisible = DesktopInterop.GetDesktopIconsVisible();
        var toggleIconsItem = new Forms.ToolStripMenuItem(iconsVisible == true ? "隐藏系统桌面图标" : "恢复显示系统桌面图标")
            { Enabled = iconsVisible.HasValue };
        toggleIconsItem.Click += (_, _) => Dispatcher.Invoke(ToggleSystemDesktopIcons);
        menu.Items.Add(toggleIconsItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var widgetsMenu = new Forms.ToolStripMenuItem("小组件显示");
        foreach (var (key, entry) in _widgets)
        {
            var available = key switch
            {
                "antigravity" => _clients.Antigravity,
                "codex" => _clients.Codex,
                "orca" => _hasOrca,
                _ => true
            };
            var item = new Forms.ToolStripMenuItem(available ? entry.Label : entry.Label + "（未检测到）")
            {
                Enabled = available,
                Checked = available && _config.GetOrCreatePlacement(key, entry.DefaultLeft, entry.DefaultTop).Visible
            };
            var capturedKey = key;
            item.Click += (_, _) => Dispatcher.Invoke(() =>
            {
                var p = _config.GetOrCreatePlacement(capturedKey, entry.DefaultLeft, entry.DefaultTop);
                SetWidgetVisible(capturedKey, !p.Visible);
            });
            widgetsMenu.DropDownItems.Add(item);
        }
        menu.Items.Add(widgetsMenu);

        var cityItem = new Forms.ToolStripMenuItem($"切换天气城市（当前：{_config.WeatherCity}）");
        cityItem.Click += (_, _) => Dispatcher.BeginInvoke(OpenCityDialog);
        menu.Items.Add(cityItem);

        var lockItem = new Forms.ToolStripMenuItem("锁定小组件位置") { Checked = _config.LockWidgets };
        lockItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            _config.LockWidgets = !_config.LockWidgets;
            SaveUserSettings();
        });
        menu.Items.Add(lockItem);

        var resetItem = new Forms.ToolStripMenuItem("重置默认排布");
        resetItem.Click += (_, _) => Dispatcher.Invoke(ResetDefaultLayout);
        menu.Items.Add(resetItem);

        var restorePinnedItem = new Forms.ToolStripMenuItem("恢复默认 Dock 常用图标") { Enabled = _dockSettings == null };
        restorePinnedItem.Click += (_, _) => Dispatcher.BeginInvoke(RestoreDefaultPinnedApps);
        menu.Items.Add(restorePinnedItem);

        var refreshItem = new Forms.ToolStripMenuItem("立即刷新全部数据");
        refreshItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            CheckClientsAsync();
            _island?.Refresh();
            foreach (var entry in _widgets.Values)
                if (entry.Window.IsVisible) entry.Window.RefreshData();
            ReloadDesktopItemsAsync();
        });
        menu.Items.Add(refreshItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var autoStartItem = new Forms.ToolStripMenuItem("开机自动启动") { Checked = IsAutoStartEnabled() };
        autoStartItem.Click += (_, _) => SetAutoStart(!IsAutoStartEnabled());
        menu.Items.Add(autoStartItem);

        var exitItem = new Forms.ToolStripMenuItem("退出（并恢复系统桌面图标）");
        exitItem.Click += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            PrepareToExit();
            Shutdown();
        });
        menu.Items.Add(exitItem);
    }

    private void SetWidgetVisible(string key, bool visible)
    {
        if (!_widgets.TryGetValue(key, out var entry)) return;
        var p = _config.GetOrCreatePlacement(key, entry.DefaultLeft, entry.DefaultTop);
        p.Visible = visible;
        SaveUserSettings();

        if (entry.Window is ConversationsWidget) ApplyConversationLayout();
        else SetWindowVisible(entry.Window, visible);
    }

    private void ResetDefaultLayout()
    {
        foreach (var (key, entry) in _widgets)
        {
            var p = _config.GetOrCreatePlacement(key, entry.DefaultLeft, entry.DefaultTop);
            p.Left = entry.DefaultLeft;
            p.Top = entry.DefaultTop;
            p.Visible = true;
            entry.Window.RestorePlacement();
            if (entry.Window is not ConversationsWidget) SetWindowVisible(entry.Window, true);
        }
        ApplyConversationLayout();
        SaveUserSettings();
        _dockCapsule?.PositionBottomCenter();
    }

    private void OpenCityDialog()
    {
        if (_exiting) return;
        if (_cityDialog != null)
        {
            _cityDialog.Activate();
            return;
        }
        _cityDialog = new CityDialog(_config.WeatherCity);
        try
        {
            if (_cityDialog.ShowDialog() != true || _exiting || _cityDialog.SelectedCity is not { } city) return;
            _config.WeatherCity = city.Name;
            _config.WeatherLat = city.Latitude;
            _config.WeatherLon = city.Longitude;
            SaveUserSettings();
            _weatherWidget?.RefreshData();
        }
        finally { _cityDialog = null; }
    }

    private void SaveUserSettings()
    {
        if (!_config.Save(forceOverwriteAfterLoadFailure: true))
            _tray?.ShowBalloonTip(5000, "清桌", "设置本次生效，无法写入清桌配置文件。", Forms.ToolTipIcon.Warning);
    }

    private void ToggleSystemDesktopIcons()
    {
        if (DesktopInterop.Icons.Toggle() is bool visible)
        {
            _config.HideDesktopIconsOnStart = !visible;
            SaveUserSettings();
        }
    }

    private void OnExplorerReady()
    {
        _retriesLeft = 4;
        SynchronizeDesktop();
    }

    private void SynchronizeDesktop()
    {
        _desktopRetry.Stop();
        if (_exiting) return;
        // TaskbarCreated can arrive before Explorer creates its desktop list view.
        if (!DesktopInterop.Icons.Synchronize(_config.HideDesktopIconsOnStart) && _retriesLeft-- > 0)
            _desktopRetry.Start();
        if (_dockCapsule != null)
        {
            DesktopInterop.AttachToDesktopLayer(_dockCapsule);
            _dockCapsule.PositionBottomCenter();
        }
        foreach (var entry in _widgets.Values)
        {
            DesktopInterop.AttachToDesktopLayer(entry.Window);
            entry.Window.ClampPosition();
        }
        _island?.ApplyLayer();
        _island?.Position();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (_exiting) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_exiting) return;
            _dockCapsule?.PositionBottomCenter();
            _island?.Position();
            ApplyConversationLayout();
            foreach (var entry in _widgets.Values)
            {
                if (entry.Window is not ConversationsWidget) entry.Window.RestorePlacement();
                entry.Window.EnsureDesktopZOrder();
            }
            _dockCapsule?.EnsureDesktopZOrder();
        });
    }

    internal static bool IsAutoStartCommand(string? command, string? exe) =>
        !string.IsNullOrWhiteSpace(exe) && command?.Trim() is { } value &&
        (value.Equals(exe, StringComparison.OrdinalIgnoreCase) || value.Equals($"\"{exe}\"", StringComparison.OrdinalIgnoreCase));

    private static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            return IsAutoStartCommand(key?.GetValue(AppRegName) as string, Environment.ProcessPath);
        }
        catch
        {
            return false;
        }
    }

    private static void SetAutoStart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (key == null) return;
            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe)) key.SetValue(AppRegName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(AppRegName, false);
            }
        }
        catch { }
    }

    private static Icon CreateMinimalistTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new SolidBrush(Color.FromArgb(242, 246, 252));
        using var rimPen = new Pen(Color.FromArgb(190, 200, 214), 1.5f);
        using var path = RoundedRect(new RectangleF(2, 2, 28, 28), 7);
        g.FillPath(bgBrush, path);
        g.DrawPath(rimPen, path);

        Color[] dots =
        [
            Color.FromArgb(0, 122, 255),
            Color.FromArgb(52, 199, 89),
            Color.FromArgb(255, 149, 0),
            Color.FromArgb(90, 90, 100)
        ];
        RectangleF[] cells =
        [
            new(7, 7, 7, 7),
            new(18, 7, 7, 7),
            new(7, 18, 7, 7),
            new(18, 18, 7, 7)
        ];
        for (int i = 0; i < 4; i++)
        {
            using var b = new SolidBrush(dots[i]);
            using var p = RoundedRect(cells[i], 2.2f);
            g.FillPath(b, p);
        }

        var hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);
}
