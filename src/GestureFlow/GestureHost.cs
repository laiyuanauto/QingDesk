using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Windows.Threading;
using GestureFlow.App.Ring;
using Microsoft.Win32;

namespace GestureFlow.App;

public sealed class GestureHost(Action openDrawer, Action configureDock) : IDisposable
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private static readonly JsonSerializerOptions DiagnosticJsonOptions = new() { WriteIndented = true };
    private sealed record ListenerStatusPayload(int ProcessId, string? Version, DateTime UpdatedUtc, bool Enabled, bool ShowTrail, bool BypassFullscreen, MouseListenerStatus Listener);

    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activate;
    private RegisteredWaitHandle? _wait;
    private GlobalMouseHook? _hook;
    private TrailOverlay? _overlay;
    private RingWindow? _ringWindow;
    private volatile bool _ringHitActive;
    private CancellationTokenSource? _launchCancellation;
    private DispatcherTimer? _listenerUiTimer;
    private StrokePoint[]? _pendingPreview;
    private int _previewScheduled;
    private int _statusWriteState;
    private readonly List<string> _logs = [];
    private int _executions;

    public SettingsStore Store { get; private set; } = null!;
    public RingConfigService RingStore { get; private set; } = null!;
    public AppSettings Settings { get; private set; } = null!;
    public MainWindow? Shell { get; private set; }
    public IReadOnlyList<string> Logs => _logs;
    public string LastLogText { get; private set; } = "准备就绪 · 按住右键画一个圆即可呼出圆环面板";
    private volatile bool _exit;
    public bool IsExiting => _exit;

    public static bool IsForegroundFullscreen() =>
        WindowInspection.IsFullscreenApplication(NativeMethods.GetForegroundWindow());

    public static bool IsForegroundFullscreenOnPrimary() =>
        WindowInspection.IsFullscreenApplication(NativeMethods.GetForegroundWindow(), primaryOnly: true);

    public void Start()
    {
        _mutex = new Mutex(false, "Local\\GestureFlow.Desktop");
        try { _ownsMutex = _mutex.WaitOne(0); }
        catch (AbandonedMutexException) { _ownsMutex = true; }
        if (!_ownsMutex) throw new InvalidOperationException("独立版 GestureFlow 正在运行，请退出独立版后重试。");

        var dataRoot = PrepareProfile(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\GestureFlow.Activate");
        Store = new SettingsStore(Path.Combine(dataRoot, "settings.json"));
        Settings = Store.Load();
        if (Store.LoadWarning == null && !File.Exists(Store.FilePath)) Store.Save(Settings);
        RingStore = new RingConfigService(Path.Combine(dataRoot, "RingLauncher"));

        _overlay = new TrailOverlay();
        _hook = new GlobalMouseHook();
        _hook.TrailWindow = _overlay.Handle;
        _hook.Preview += QueuePreview;
        _hook.Completed += (points, cancelled, dpiScale) =>
        {
            Interlocked.Exchange(ref _pendingPreview, null);
            Dispatch(() => _ = HandleGestureAsync(points, cancelled, dpiScale));
        };
        _hook.RingOutsideClicked += () => Dispatch(() => _ringWindow?.OnOutsideClickDetected());
        _hook.RingEscapePressed += () => Dispatch(() => _ringWindow?.OnOutsideClickDetected());
        _hook.Error += message => Dispatch(() =>
        {
            AddLog("监听提示", message, false);
            PersistListenerStatusAsync();
        });
        _hook.Recovered += message => Dispatch(() =>
        {
            if (_exit) return;
            if (message != "鼠标监听已自动刷新")
            {
                Interlocked.Exchange(ref _pendingPreview, null);
                _overlay?.Hide();
                AddLog("监听已恢复", message, true);
            }
            RefreshListenerUi();
            PersistListenerStatusAsync();
        });

        _listenerUiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _listenerUiTimer.Tick += (_, _) => RefreshListenerUi();

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;

        UpdateRuntime();
        _wait = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) => Dispatch(ShowShell), null, Timeout.Infinite, false);
        if (Store.LoadWarning is not null) AddLog("配置恢复", Store.LoadWarning, false);
    }

    // Import settings and ring assets together only on the first launch.
    internal static string PrepareProfile(string localAppData)
    {
        var target = Path.Combine(localAppData, "QingDesk", "GestureFlow");
        var legacy = Path.Combine(localAppData, "GestureFlow");
        if (Directory.Exists(target)) return target;
        var staging = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var relative in new[] { "settings.json", "settings.json.bak", "RingLauncher/config.json", "RingLauncher/config.json.bak" })
            {
                var source = Path.Combine(legacy, relative);
                if (!File.Exists(source)) continue;
                var dest = Path.Combine(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(source, dest);
            }
            foreach (var folder in new[] { "Icons", "Shortcuts" })
            {
                var source = Path.Combine(legacy, "RingLauncher", folder);
                if (!Directory.Exists(source)) continue;
                var dest = Directory.CreateDirectory(Path.Combine(staging, "RingLauncher", folder));
                foreach (var file in Directory.EnumerateFiles(source))
                {
                    if (Path.GetExtension(file).ToLowerInvariant() is ".png" or ".lnk" or ".url")
                        File.Copy(file, Path.Combine(dest.FullName, Path.GetFileName(file)));
                }
            }
            Directory.Move(staging, target);
            return target;
        }
        catch
        {
            try { Directory.Delete(staging, recursive: true); } catch (IOException) { }
            throw;
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume && (Settings.Enabled || _ringHitActive)) _hook?.RequestRestart();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock && (Settings.Enabled || _ringHitActive)) _hook?.RequestRestart();
    }

    private void UpdateHookRingRegion(RingHitRegion region)
    {
        _ringHitActive = region.Active;
        if (_exit || _hook is null) return;
        _hook.SetRingRegion(region);
        _hook.SetListening(Settings.Enabled || region.Active);
    }

    internal RingWindow? ActiveRingWindow => _ringWindow;

    internal RingWindow EnsureRingWindow()
    {
        if (_ringWindow is null)
        {
            _ringWindow = new RingWindow(RingStore, UpdateHookRingRegion);
            _ringWindow.ConfigChanged += () => Shell?.RefreshRingPage();
            _ringWindow.SlotLaunched += name => AddLog("圆环启动", $"已打开 · {name}", true);
        }
        return _ringWindow;
    }

    public void ShowRingLauncher()
    {
        if (_exit) return;
        Interlocked.Exchange(ref _pendingPreview, null);
        _overlay?.Hide();
        EnsureRingWindow().ShowRing();
    }

    public void HideRingLauncher(bool immediate = false) => _ringWindow?.HideRing(immediate);

    private void QueuePreview(StrokePoint[] points)
    {
        if (_exit || !Settings.Enabled || !Settings.ShowTrail) return;
        Interlocked.Exchange(ref _pendingPreview, points);
        if (Interlocked.CompareExchange(ref _previewScheduled, 1, 0) == 0)
        {
            if (!_dispatcher.HasShutdownStarted)
                _dispatcher.BeginInvoke(RenderPendingPreview, DispatcherPriority.Render);
            else
                Interlocked.Exchange(ref _previewScheduled, 0);
        }
    }

    private void RenderPendingPreview()
    {
        Interlocked.Exchange(ref _previewScheduled, 0);
        var points = Interlocked.Exchange(ref _pendingPreview, null);
        if (_exit || points is null || !Settings.Enabled || !Settings.ShowTrail || _hook?.IsCapturingNow != true) return;
        _launchCancellation?.Cancel();
        _overlay?.Draw(points);
    }

    private void Dispatch(Action action)
    {
        if (!_exit && !_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(() => { if (!_exit) action(); }, DispatcherPriority.Normal);
    }

    public void RepairMouseListener()
    {
        Interlocked.Exchange(ref _pendingPreview, null);
        if (!Settings.Enabled && !_ringHitActive)
        {
            AddLog("修复监听", "当前手势识别处于暂停状态，请先恢复识别。", false);
            return;
        }
        _hook?.SetListening(true);
        _hook?.RequestRestart();
        _overlay?.Hide();
        AddLog("修复监听", "已请求重新注册，请松开鼠标右键后再试。", true);
        PersistListenerStatusAsync();
    }

    internal void SyncListenerUiTimer()
    {
        if (_listenerUiTimer is null) return;
        var shouldRun = !_exit && Shell is { IsVisible: true, IsSettingsPageActive: true };
        if (shouldRun)
        {
            RefreshListenerUi();
            if (!_listenerUiTimer.IsEnabled) _listenerUiTimer.Start();
        }
        else if (_listenerUiTimer.IsEnabled)
        {
            _listenerUiTimer.Stop();
        }
    }

    internal void RefreshListenerUi()
    {
        if (_hook is null || Shell is null) return;
        Shell.SetListenerStatus(_hook.GetStatus());
    }

    internal void PersistListenerStatusAsync()
    {
        if (_hook is null || Store is null) return;
        if (Interlocked.Exchange(ref _statusWriteState, 2) != 0) return;
        _ = Task.Run(() =>
        {
            while (Interlocked.CompareExchange(ref _statusWriteState, 1, 2) == 2)
            {
                try
                {
                    if (_hook is null || _exit) break;
                    var payload = new ListenerStatusPayload(
                        Environment.ProcessId,
                        typeof(GestureHost).Assembly.GetName().Version?.ToString(),
                        DateTime.UtcNow,
                        Settings.Enabled,
                        Settings.ShowTrail,
                        Settings.BypassFullscreen,
                        _hook.GetStatus());
                    var json = JsonSerializer.Serialize(payload, DiagnosticJsonOptions);
                    var dir = Path.GetDirectoryName(Store.FilePath)!;
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "listener-status.json"), json);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    // Diagnostics must never interrupt gestures.
                }
                finally
                {
                    Interlocked.CompareExchange(ref _statusWriteState, 0, 1);
                }
            }
        });
    }

    private async Task HandleGestureAsync(StrokePoint[] points, bool cancelled, double dpiScale)
    {
        void Finish(string label, bool success)
        {
            if (!_exit && Settings.Enabled && Settings.ShowTrail)
                _overlay?.Finish(points, label, success);
        }

        _launchCancellation?.Cancel();
        if (cancelled || !Settings.Enabled) { Finish("已取消", false); return; }
        var effectiveMinLength = Settings.MinimumLength * Math.Max(1.0, dpiScale);
        var result = GestureRecognizer.Recognize(points, Settings.Rules, Settings.Threshold, effectiveMinLength);
        if (!result.IsMatch) { Finish(result.Message, false); AddLog("未执行", result.Message, false); return; }

        if (AppSettings.GetBuiltinTarget(result.Rule!.Kind) != null)
        {
            _overlay?.Hide();
            try
            {
                switch (result.Rule.Kind)
                {
                    case ActionKind.RingLauncher: ShowRingLauncher(); break;
                    case ActionKind.DesktopDrawer: openDrawer(); break;
                    case ActionKind.DockSettings: configureDock(); break;
                }
                RecordExecution(result.Rule.Name, result.Score);
            }
            catch (Exception ex) { AddLog("打开失败", ex.Message, false); }
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _launchCancellation = cancellation;
        try
        {
            Finish("正在打开 · " + result.Rule.Name, true);
            var warning = await ActionLauncher.LaunchAsync(result.Rule, cancellation.Token);
            if (cancellation.IsCancellationRequested || _exit) return;
            Finish(warning is null ? "已打开 · " + result.Rule.Name : "已打开 · 请查看运行记录", warning is null);
            RecordExecution(result.Rule.Name, result.Score);
            if (warning is not null) AddLog("前台激活提示", warning, false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!cancellation.IsCancellationRequested && !_exit)
            {
                Finish("打开失败 · 请查看运行记录", false);
                AddLog("打开失败", ex.Message, false);
            }
        }
        finally { if (ReferenceEquals(_launchCancellation, cancellation)) _launchCancellation = null; }
    }

    public void ToggleEnabled()
    {
        Settings.Enabled = !Settings.Enabled;
        if (!SaveSettings()) Settings.Enabled = !Settings.Enabled;
        else AddLog("识别状态", Settings.Enabled ? "手势识别已开启" : "手势识别已暂停（已释放全局钩子）", true);
        Shell?.RefreshView();
    }

    public void UpdateRuntime()
    {
        if (!Settings.Enabled)
        {
            Interlocked.Exchange(ref _pendingPreview, null);
            _launchCancellation?.Cancel();
        }
        if (_hook is not null)
        {
            _hook.DesktopOnly = Settings.DesktopOnly;
            _hook.BypassFullscreen = Settings.BypassFullscreen;
            _hook.MinimumLength = Settings.MinimumLength;
            _hook.SetExcludedProcesses(Settings.ExcludedProcesses);
            _hook.Enabled = Settings.Enabled;
            _hook.SetListening(Settings.Enabled || _ringHitActive);
        }
        if (_overlay is not null && (!Settings.Enabled || !Settings.ShowTrail)) _overlay.Hide();
        RefreshListenerUi();
        PersistListenerStatusAsync();
    }

    public bool SaveSettings()
    {
        try { Store.Save(Settings); UpdateRuntime(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (Shell is { IsVisible: true })
                MessageBox.Show(Shell, "保存失败，修改未生效：\n" + ex.Message, "无法保存", MessageBoxButton.OK, MessageBoxImage.Error);
            else
                MessageBox.Show("保存失败，修改未生效：\n" + ex.Message, "无法保存", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    public void RecordExecution(string name, double score)
    {
        _executions++;
        AddLog("已执行", $"{name} · 匹配度 {score:P0} · 本次已执行 {_executions} 次", true);
    }

    public void AddLog(string title, string detail, bool success)
    {
        var text = $"{DateTime.Now:HH:mm:ss}  {(success ? "✓" : "○")}  {title} · {detail}";
        _logs.Insert(0, text);
        if (_logs.Count > 100) _logs.RemoveAt(_logs.Count - 1);
        LastLogText = text;
        Shell?.UpdateLastLog(text);
    }

    private MainWindow EnsureShell()
    {
        if (Shell is null)
        {
            Shell = new MainWindow(this);
        }
        return Shell;
    }

    public void ShowShell()
    {
        var shell = EnsureShell();
        shell.RefreshView();
        shell.Show();
        if (shell.WindowState == WindowState.Minimized) shell.WindowState = WindowState.Normal;
        shell.Activate();
        SyncListenerUiTimer();
    }

    internal void OnShellClosed(MainWindow closed)
    {
        if (ReferenceEquals(Shell, closed))
        {
            Shell = null;
        }
        SyncListenerUiTimer();
    }

    public void Dispose()
    {
        if (_exit) return;
        _exit = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _launchCancellation?.Cancel();
        _listenerUiTimer?.Stop();
        _ringWindow?.ClosePermanently();
        Shell?.Close();
        _wait?.Unregister(null);
        _hook?.Dispose();
        _overlay?.Dispose();
        _activate?.Dispose();
        if (_ownsMutex) _mutex?.ReleaseMutex();
        _mutex?.Dispose();
    }
}
