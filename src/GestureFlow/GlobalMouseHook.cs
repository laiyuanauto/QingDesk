using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

namespace GestureFlow.App;

internal sealed record MouseListenerStatus(bool Registered, long MouseEvents, long RightButtonDowns, long CompletedGestures,
    int Restarts, DateTime? LastMouseEventUtc, string? LastError);

internal sealed record RingHitRegion(bool Active, double CenterX, double CenterY, double InnerRadiusSq, double OuterRadiusSq, long ArmedAfterTick, bool SuppressDismiss, bool EscapeDismiss = false)
{
    public static readonly RingHitRegion Inactive = new(false, 0, 0, 0, 0, 0, false);

    public bool Contains(int physicalX, int physicalY)
    {
        var dx = physicalX - CenterX;
        var dy = physicalY - CenterY;
        var distSq = dx * dx + dy * dy;
        return distSq >= InnerRadiusSq && distSq <= OuterRadiusSq;
    }
}

internal sealed class GlobalMouseHook : IDisposable
{
    private const uint RestartMessage = 0x8001;
    private const uint LostHookTestMessage = 0x8002;
    private const uint ListeningStateMessage = 0x8003;
    private const uint RingStateMessage = 0x8004;
    private static readonly int ExtraInfoOffset = (int)Marshal.OffsetOf<NativeMethods.MouseData>(nameof(NativeMethods.MouseData.Extra));
    private const long IdleRenewalIntervalMs = 1_800_000; // 30 minutes
    private const long IdleQuietWindowMs = 30_000;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private readonly NativeMethods.HookProc _callback;
    private readonly NativeMethods.HookProc _keyboardCallback;
    private readonly GestureCapture _capture = new();
    private readonly ConcurrentQueue<Action> _notifications = new();
    private int _draining;
    private nint _hook, _keyboardHook, _trailWindow;
    private uint _threadId;
    private nuint _timerId;
    private Timer? _timerRetry;
    private Exception? _startError;
    private volatile bool _enabled, _disposed, _registered, _listening = true, _bypassFullscreen = true;
    private volatile bool _desktopOnly = true;
    private volatile string[] _excludedProcesses = [];
    private volatile RingHitRegion _ringRegion = RingHitRegion.Inactive;
    private bool _ringLeftDownOutside;
    private double _minimumLength = 45;
    private double _activeDpiScale = 1.0;
    private double _activeActivationDistance = 18.0;
    private bool _restartPending, _suspendPending, _discardNextRightUp;
    private string _restartReason = "";
    private long _lastMouseTick, _lastInstalledTick, _lastInstallAttempt, _unobservedMotionAt;
    private long _mouseEvents, _rightDowns, _completedGestures;
    private int _restarts;
    private string? _lastError;
    private NativeMethods.POINT? _lastCursor;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public bool BypassFullscreen
    {
        get => _bypassFullscreen;
        set => _bypassFullscreen = value;
    }

    public bool DesktopOnly
    {
        get => _desktopOnly;
        set => _desktopOnly = value;
    }

    public double MinimumLength
    {
        get => Volatile.Read(ref _minimumLength);
        set => Volatile.Write(ref _minimumLength, value);
    }

    public bool IsCapturingNow => _capture.IsCapturing;
    internal bool KeyboardHookInstalled => Interlocked.CompareExchange(ref _keyboardHook, 0, 0) != 0;
    public double LastDpiScale => Volatile.Read(ref _activeDpiScale);
    public nint TrailWindow { set => Interlocked.Exchange(ref _trailWindow, value); }

    public event Action<StrokePoint[]>? Preview;
    public event Action<StrokePoint[], bool, double>? Completed;
    public event Action<string>? Error;
    public event Action<string>? Recovered;
    public event Action? RingOutsideClicked;
    public event Action? RingEscapePressed;

    /// <summary>Called on the UI thread; the hook thread re-evaluates whether a temporary Esc keyboard hook is needed.</summary>
    public void SetRingRegion(RingHitRegion region)
    {
        _ringRegion = region;
        if (!_disposed && _threadId != 0) NativeMethods.PostThreadMessage(_threadId, RingStateMessage, 0, 0);
    }

    public GlobalMouseHook()
    {
        _callback = Callback;
        _keyboardCallback = KeyboardCallback;
        _thread = new Thread(Pump)
        {
            Name = "GestureFlow mouse hook",
            IsBackground = true,
            Priority = ThreadPriority.Highest
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        if (!_ready.Wait(TimeSpan.FromSeconds(5)))
        {
            _disposed = true;
            var tid = Volatile.Read(ref _threadId);
            if (tid != 0) NativeMethods.PostThreadMessage(tid, 0x0012, 0, 0);
            throw new TimeoutException("注册全局鼠标监听超时");
        }
        if (_startError is not null) throw new InvalidOperationException("无法注册全局鼠标监听", _startError);
    }

    public void SetExcludedProcesses(IEnumerable<string>? processes)
    {
        if (processes is null) { _excludedProcesses = []; return; }
        _excludedProcesses = processes
            .Select(AppSettings.NormalizeProcessName)
            .Where(name => name is not null)
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Truly unhooks global input and stops health timers while recognition is paused.</summary>
    public void SetListening(bool listening)
    {
        _listening = listening;
        if (!_disposed && _threadId != 0)
            NativeMethods.PostThreadMessage(_threadId, ListeningStateMessage, listening ? (nuint)1 : 0, 0);
    }

    public MouseListenerStatus GetStatus()
    {
        var last = Interlocked.Read(ref _lastMouseTick);
        var lastUtc = last == 0 ? (DateTime?)null : DateTime.UtcNow - TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - last));
        return new(_registered, Interlocked.Read(ref _mouseEvents), Interlocked.Read(ref _rightDowns),
            Interlocked.Read(ref _completedGestures), Volatile.Read(ref _restarts), lastUtc, _lastError);
    }

    public void RequestRestart()
    {
        if (!_disposed && _threadId != 0) NativeMethods.PostThreadMessage(_threadId, RestartMessage, 0, 0);
    }

    // Integration tests emulate silent hook removal without injecting any input.
    internal void SimulateHookLossForTest()
    {
        if (!_disposed && _threadId != 0) NativeMethods.PostThreadMessage(_threadId, LostHookTestMessage, 0, 0);
    }

    private void Pump()
    {
        _threadId = NativeMethods.GetCurrentThreadId();
        NativeMethods.PeekMessage(out _, 0, 0, 0, 0);
        try
        {
            if (_disposed) return;
            InstallMouseHook();
            EnsureTimer();
        }
        catch (Exception ex) { _startError = ex; RemoveHooks(); }
        finally { _ready.Set(); }
        if (_startError is not null) return;
        try
        {
            while (NativeMethods.GetMessage(out var message, 0, 0, 0) > 0)
            {
                if (message.Message == ListeningStateMessage)
                {
                    if (message.WParam != 0)
                    {
                        _suspendPending = false;
                        if (!TryResumeTimer()) continue;
                        if (!_registered)
                        {
                            if (!RightButtonHeld())
                            {
                                try { InstallMouseHook(); }
                                catch (Exception ex)
                                {
                                    _lastError = ex.Message;
                                    _restartPending = true;
                                    _restartReason = "鼠标监听已自动刷新";
                                }
                            }
                            else
                            {
                                _restartPending = true;
                                _restartReason = "鼠标监听已自动刷新";
                            }
                        }
                    }
                    else
                    {
                        if (_registered && (_capture.IsCapturing || RightButtonHeld()))
                        {
                            _suspendPending = true;
                            _capture.Cancel();
                        }
                        else
                        {
                            SuspendHooksAndTimer();
                        }
                    }
                    continue;
                }
                if (message.Message == RingStateMessage)
                {
                    SyncKeyboardHook();
                    continue;
                }
                if (message.Message == RestartMessage)
                {
                    if (!_listening) continue;
                    _suspendPending = false;
                    if (!TryResumeTimer()) continue;
                    _restartPending = true;
                    _restartReason = "已重新注册鼠标监听";
                    CheckHealth();
                    continue;
                }
                if (message.Message == LostHookTestMessage)
                {
                    // Keep stale handles, just as the OS does after a silent timeout.
                    if (_hook != 0) NativeMethods.UnhookWindowsHookEx(_hook);
                    RemoveKeyboardHook();
                    Interlocked.Exchange(ref _lastMouseTick, 0);
                    _lastInstalledTick = Environment.TickCount64 - (IdleRenewalIntervalMs + 1000);
                    continue;
                }
                if (message.Message == 0x0113 && message.WParam == _timerId)
                {
                    CheckHealth();
                    continue;
                }
                NativeMethods.TranslateMessage(ref message);
                NativeMethods.DispatchMessage(ref message);
            }
        }
        finally
        {
            StopTimer();
            RemoveHooks();
            if (_capture.IsCapturing && RightButtonHeld()) NativeMethods.SendRightClick(true);
        }
    }

    private void EnsureTimer()
    {
        if (_timerId != 0) return;
        _timerId = NativeMethods.SetTimer(0, 0, 500, 0);
        if (_timerId == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法启动鼠标监听恢复计时器");
    }

    private bool TryResumeTimer()
    {
        try
        {
            EnsureTimer();
            _timerRetry?.Dispose();
            _timerRetry = null;
            return true;
        }
        catch (Win32Exception ex)
        {
            _lastError = ex.Message;
            _restartPending = true;
            _restartReason = "鼠标监听已自动刷新";
            if (_timerRetry is null)
            {
                // Without WM_TIMER the hook thread needs an independent wakeup to retry.
                _timerRetry = new Timer(_ => { if (_listening) RequestRestart(); }, null, 1000, 1000);
                Notify(() => Error?.Invoke(ex.Message + "，将自动重试。"));
            }
            return false;
        }
    }

    private void StopTimer()
    {
        _timerRetry?.Dispose();
        _timerRetry = null;
        if (_timerId != 0)
        {
            NativeMethods.KillTimer(0, _timerId);
            _timerId = 0;
        }
    }

    private void SuspendHooksAndTimer()
    {
        _suspendPending = false;
        _restartPending = false;
        _restartReason = "";
        _capture.Reset();
        StopTimer();
        RemoveHooks();
    }

    private void InstallMouseHook()
    {
        _lastInstallAttempt = Environment.TickCount64;
        var mouse = NativeMethods.SetWindowsHookEx(14, _callback, NativeMethods.GetModuleHandle(null), 0);
        if (mouse == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (_hook != 0 && _hook != mouse) NativeMethods.UnhookWindowsHookEx(_hook);
        RemoveKeyboardHook();
        _hook = mouse;
        _registered = true;
        _lastError = null;
        _lastInstalledTick = Environment.TickCount64;
        _unobservedMotionAt = 0;
        _lastCursor = null;
        SyncKeyboardHook();
    }

    /// <summary>The keyboard hook only exists while a stroke is captured or an unpinned ring needs Esc dismissal.</summary>
    private void SyncKeyboardHook()
    {
        if (_registered && !_disposed && (_capture.IsCapturing || _ringRegion is { Active: true, EscapeDismiss: true }))
            EnsureKeyboardHook();
        else
            RemoveKeyboardHook();
    }

    private void EnsureKeyboardHook()
    {
        if (_keyboardHook != 0 || _disposed) return;
        _keyboardHook = NativeMethods.SetWindowsHookEx(13, _keyboardCallback, NativeMethods.GetModuleHandle(null), 0);
    }

    private void RemoveKeyboardHook()
    {
        if (_keyboardHook != 0)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = 0;
        }
    }

    private void RemoveHooks()
    {
        if (_hook != 0) NativeMethods.UnhookWindowsHookEx(_hook);
        RemoveKeyboardHook();
        _hook = 0;
        _registered = false;
    }

    private void CheckHealth()
    {
        if (_disposed) return;
        if (!_listening || _suspendPending)
        {
            if (!_capture.IsCapturing && !RightButtonHeld()) SuspendHooksAndTimer();
            return;
        }

        var now = Environment.TickCount64;
        var lastEvent = Interlocked.Read(ref _lastMouseTick);
        var callbacksLost = false;

        // An inaccessible desktop can make GetCursorPos fail; skip motion heuristics while still honoring explicit/idle restarts.
        if (NativeMethods.GetCursorPos(out var cursor))
        {
            var moved = _lastCursor.HasValue && (_lastCursor.Value.X != cursor.X || _lastCursor.Value.Y != cursor.Y);
            _lastCursor = cursor;
            // Allow a pending callback to arrive before treating cursor movement as hook loss.
            if (lastEvent >= _unobservedMotionAt) _unobservedMotionAt = 0;

            if (moved && now - lastEvent > 1200)
            {
                // UIPI intentionally suppresses WH_MOUSE_LL when an elevated/protected window is active.
                if (WindowInspection.IsWindowBlockedByUipi(cursor))
                    _unobservedMotionAt = 0;
                else if (_unobservedMotionAt == 0)
                    _unobservedMotionAt = now;
            }

            callbacksLost = _unobservedMotionAt != 0 && now - _unobservedMotionAt >= 1000 && !WindowInspection.IsWindowBlockedByUipi(cursor);
            if (_unobservedMotionAt != 0 && !callbacksLost && WindowInspection.IsWindowBlockedByUipi(cursor))
                _unobservedMotionAt = 0;

            if (callbacksLost)
            {
                _restartPending = true;
                _restartReason = "检测到鼠标监听中断，已自动恢复";
            }
        }
        else
        {
            _lastCursor = null;
            _unobservedMotionAt = 0;
        }

        // Only perform background renewal after prolonged total inactivity, never while actively receiving callbacks.
        if (!_restartPending && ( !_registered || (now - _lastInstalledTick >= IdleRenewalIntervalMs && (lastEvent == 0 || now - lastEvent >= IdleQuietWindowMs)) ))
        {
            _restartPending = true;
            if (string.IsNullOrEmpty(_restartReason)) _restartReason = "鼠标监听已自动刷新";
        }

        if (_capture.IsCapturing)
        {
            // Our hook suppresses the press, so async button state cannot establish release.
            // A normal stroke may pause anywhere; defer maintenance until it finishes.
            if (!callbacksLost && !_capture.HasExpired(now)) return;
            var abandoned = _capture.Snapshot();
            var dpiScale = Volatile.Read(ref _activeDpiScale);
            _capture.Reset();
            SyncKeyboardHook();
            _discardNextRightUp = true;
            Notify(() => Completed?.Invoke(abandoned, true, dpiScale));
        }

        if (RightButtonHeld()) return;
        if (!_restartPending || (_registered && now - _lastInstallAttempt < 1000)) return;
        try
        {
            _capture.Reset();
            InstallMouseHook();
            _restartPending = false;
            Interlocked.Increment(ref _restarts);
            var reason = _restartReason;
            _restartReason = "";
            Notify(() => Recovered?.Invoke(reason));
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            var message = "重新注册鼠标监听失败，将自动重试：" + ex.Message;
            Notify(() => Error?.Invoke(message));
        }
    }

    private nint Callback(int code, nint wParam, nint lParam)
    {
        if (code < 0) return Next();
        var now = Environment.TickCount64;
        Interlocked.Exchange(ref _lastMouseTick, now);
        Interlocked.Increment(ref _mouseEvents);

        var message = (int)wParam;
        var ring = _ringRegion;
        if (ring.Active)
        {
            if (now < ring.ArmedAfterTick || ring.SuppressDismiss)
            {
                _ringLeftDownOutside = false;
            }
            else if (message is 0x0201 or 0x0202 or 0x0204 or 0x0207)
            {
                // Read the POINT directly; Marshal.PtrToStructure<T> boxes and allocates on every call.
                var insideRing = ring.Contains(Marshal.ReadInt32(lParam), Marshal.ReadInt32(lParam, 4));
                if (message == 0x0201)
                {
                    _ringLeftDownOutside = !insideRing;
                }
                else if (message == 0x0202)
                {
                    if (_ringLeftDownOutside)
                    {
                        _ringLeftDownOutside = false;
                        if (!insideRing) Notify(() => RingOutsideClicked?.Invoke());
                    }
                }
                else if (!insideRing)
                {
                    _ringLeftDownOutside = false;
                    Notify(() => RingOutsideClicked?.Invoke());
                }
            }
        }
        else
        {
            _ringLeftDownOutside = false;
        }

        // Zero-overhead fast path for 99.9%+ of system mouse traffic (high-polling-rate moves, wheel, left clicks).
        if (!_capture.IsCapturing)
        {
            if (_discardNextRightUp && message == 0x0205)
            {
                _discardNextRightUp = false;
                if (_suspendPending) SuspendHooksAndTimer();
                return 1;
            }
            if (!_enabled || !_listening || message != 0x0204)
            {
                // A fresh press always pairs with its own release; never let a stale discard flag eat it.
                if (message == 0x0204) _discardNextRightUp = false;
                return Next();
            }
        }

        if ((nuint)(nint)Marshal.ReadIntPtr(lParam, ExtraInfoOffset) == NativeMethods.ReplayMarker) return Next();
        var point = new NativeMethods.POINT { X = Marshal.ReadInt32(lParam), Y = Marshal.ReadInt32(lParam, 4) };
        try
        {
            PointerMessage? input = message switch
            {
                0x0200 => PointerMessage.Move,
                0x0204 => PointerMessage.RightDown,
                0x0205 => PointerMessage.RightUp,
                0x0201 or 0x0207 or 0x020B => PointerMessage.OtherDown,
                _ => null
            };
            if (input is null) return Next();

            var eligible = true;
            if (input == PointerMessage.RightDown)
            {
                _discardNextRightUp = false;
                Interlocked.Increment(ref _rightDowns);
                eligible = EvaluateRightDownEligibility(point);
            }

            // Keyboard hook handles Esc while installed; only fall back to GetAsyncKeyState if keyboard hook failed or on button release.
            var escapeHeld = (_keyboardHook == 0 || input == PointerMessage.RightUp) && (NativeMethods.GetAsyncKeyState(0x1B) & 0x8000) != 0;
            var decision = _capture.Process(input.Value, new(point.X, point.Y), now, _enabled && !_suspendPending, eligible, escapeHeld, _activeActivationDistance);

            SyncKeyboardHook();

            if (decision.Preview)
            {
                var points = _capture.Snapshot();
                Notify(() => Preview?.Invoke(points));
            }
            if (decision.ReplayClick && !NativeMethods.SendRightClick())
                Notify(() => Error?.Invoke("右键菜单未能恢复；目标窗口可能以管理员权限运行。"));
            if (decision.Complete)
            {
                Interlocked.Increment(ref _completedGestures);
                var points = _capture.Snapshot();
                var dpiScale = Volatile.Read(ref _activeDpiScale);
                Notify(() => Completed?.Invoke(points, decision.Cancelled, dpiScale));
            }
            if (!_capture.IsCapturing && _suspendPending)
                SuspendHooksAndTimer();

            return decision.Suppress ? 1 : Next();
        }
        catch (Exception ex)
        {
            _capture.Cancel();
            SyncKeyboardHook();
            var error = "鼠标监听异常：" + ex.Message;
            Notify(() => Error?.Invoke(error));
            if (message is 0x0204 or 0x0205) return 1;
        }
        return Next();
        nint Next() => NativeMethods.CallNextHookEx(_hook, code, wParam, lParam);
    }

    private bool EvaluateRightDownEligibility(NativeMethods.POINT point)
    {
        if (ModifierHeld()) return false;
        var targetWindow = NativeMethods.WindowFromPoint(point);
        NativeMethods.GetWindowThreadProcessId(targetWindow, out var processId);
        var root = NativeMethods.GetAncestor(targetWindow, 2 /* GA_ROOT */);
        var trail = Interlocked.CompareExchange(ref _trailWindow, 0, 0);
        var isTrailOverlay = trail != 0 && root == trail;

        if (processId == (uint)Environment.ProcessId && !isTrailOverlay) return false;
        if (_desktopOnly && !WindowInspection.IsDesktopTarget(targetWindow, root, processId)) return false;

        // Pass native right-clicks directly to elevated/protected apps where UIPI would block SendInput replay.
        if (!isTrailOverlay && WindowInspection.IsProcessHigherIntegrityOrProtected(processId)) return false;

        if (!isTrailOverlay && _bypassFullscreen && WindowInspection.IsFullscreenApplication(root)) return false;

        var excluded = _excludedProcesses;
        if (!isTrailOverlay && excluded.Length > 0 && WindowInspection.IsProcessExcluded(processId, excluded)) return false;

        var dpiScale = WindowInspection.GetDpiScale(targetWindow, point);
        Volatile.Write(ref _activeDpiScale, dpiScale);
        var minLen = Volatile.Read(ref _minimumLength);
        _activeActivationDistance = Math.Max(18.0, Math.Min(minLen, 22.0) * dpiScale);
        return true;
    }

    // Subscriber code and WPF dispatch never run in the time-limited native callback.
    private void Notify(Action notification)
    {
        _notifications.Enqueue(notification);
        if (Interlocked.CompareExchange(ref _draining, 1, 0) == 0) ThreadPool.QueueUserWorkItem(_ => DrainNotifications());
    }

    private void DrainNotifications()
    {
        do
        {
            while (_notifications.TryDequeue(out var notification))
            {
                if (_disposed) continue;
                try { notification(); } catch (Exception ex) { _lastError = ex.Message; }
            }
            Interlocked.Exchange(ref _draining, 0);
        } while (!_notifications.IsEmpty && Interlocked.CompareExchange(ref _draining, 1, 0) == 0);
    }

    private nint KeyboardCallback(int code, nint wParam, nint lParam)
    {
        if (code >= 0 && (int)wParam is 0x0100 or 0x0104 && Marshal.ReadInt32(lParam) == 0x1B)
        {
            if (_capture.IsCapturing)
            {
                _capture.Cancel();
                return 1;
            }
            // The ring is usually not the foreground window (background processes cannot always take focus), so Esc is handled here.
            var ring = _ringRegion;
            if (ring.Active && ring.EscapeDismiss)
            {
                Notify(() => RingEscapePressed?.Invoke());
                return 1;
            }
        }
        return NativeMethods.CallNextHookEx(_keyboardHook, code, wParam, lParam);
    }

    private static bool RightButtonHeld() => (NativeMethods.GetAsyncKeyState(NativeMethods.GetSystemMetrics(23 /* SM_SWAPBUTTON */) != 0 ? 1 : 2) & 0x8000) != 0;
    private static bool ModifierHeld() => (NativeMethods.GetAsyncKeyState(0x10) & 0x8000) != 0 || (NativeMethods.GetAsyncKeyState(0x11) & 0x8000) != 0 || (NativeMethods.GetAsyncKeyState(0x12) & 0x8000) != 0;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _enabled = false;
        _listening = false;
        var tid = Volatile.Read(ref _threadId);
        if (tid != 0) NativeMethods.PostThreadMessage(tid, 0x0012, 0, 0);
        if (_thread.Join(2000)) _ready.Dispose();
    }
}
