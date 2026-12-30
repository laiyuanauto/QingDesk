using System.Runtime.InteropServices;

namespace GestureFlow.App;

/// <summary>Zero-allocation native window, DPI, fullscreen, and UIPI integrity inspection for the hook thread.</summary>
internal static class WindowInspection
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenIntegrityLevelClass = 25;
    private const long WsCaption = 0x00C00000L;
    private const long WsThickFrame = 0x00040000L;

    private static readonly uint CurrentIntegrityRid = QueryCurrentProcessIntegrityRid();

    private static uint QueryCurrentProcessIntegrityRid()
    {
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), TokenQuery, out var token))
            return 0x2000; // SECURITY_MANDATORY_MEDIUM_RID
        try
        {
            return TryReadTokenIntegrityRid(token, out var rid) ? rid : 0x2000u;
        }
        finally { NativeMethods.CloseHandle(token); }
    }

    private static bool TryReadTokenIntegrityRid(nint token, out uint rid)
    {
        Span<byte> buffer = stackalloc byte[128];
        if (!NativeMethods.GetTokenInformation(token, TokenIntegrityLevelClass, ref MemoryMarshal.GetReference(buffer), (uint)buffer.Length, out var length) || length < IntPtr.Size)
        {
            rid = 0;
            return false;
        }
        var sid = MemoryMarshal.Read<nint>(buffer);
        if (sid == 0) { rid = 0; return false; }
        var countPtr = NativeMethods.GetSidSubAuthorityCount(sid);
        if (countPtr == 0) { rid = 0; return false; }
        var count = Marshal.ReadByte(countPtr);
        if (count == 0) { rid = 0; return false; }
        var ridPtr = NativeMethods.GetSidSubAuthority(sid, (uint)(count - 1));
        if (ridPtr == 0) { rid = 0; return false; }
        rid = (uint)Marshal.ReadInt32(ridPtr);
        return true;
    }

    /// <summary>Returns true when UIPI prevents our process from observing hooks or replaying SendInput into target process.</summary>
    internal static bool IsProcessHigherIntegrityOrProtected(uint processId)
    {
        if (processId == 0 || processId == (uint)Environment.ProcessId) return false;
        var process = NativeMethods.OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process == 0) return true; // Protected / system / anti-cheat process.
        try
        {
            if (!NativeMethods.OpenProcessToken(process, TokenQuery, out var token)) return true;
            try
            {
                return !TryReadTokenIntegrityRid(token, out var targetRid) || targetRid > CurrentIntegrityRid;
            }
            finally { NativeMethods.CloseHandle(token); }
        }
        finally { NativeMethods.CloseHandle(process); }
    }

    internal static bool IsWindowBlockedByUipi(NativeMethods.POINT cursor)
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (fg != 0)
        {
            NativeMethods.GetWindowThreadProcessId(fg, out var fgPid);
            if (IsProcessHigherIntegrityOrProtected(fgPid)) return true;
        }
        var hover = NativeMethods.WindowFromPoint(cursor);
        if (hover != 0 && hover != fg)
        {
            NativeMethods.GetWindowThreadProcessId(hover, out var hoverPid);
            if (IsProcessHigherIntegrityOrProtected(hoverPid)) return true;
        }
        return false;
    }

    internal static bool IsDesktopTarget(nint target, nint root, uint targetProcessId)
    {
        // Resolve Explorer on each press so an Explorer restart never leaves us with stale handles.
        var shell = NativeMethods.GetShellWindow();
        if (target == 0 || root == 0 || shell == 0 ||
            NativeMethods.GetWindowThreadProcessId(shell, out var shellProcessId) == 0 ||
            targetProcessId != shellProcessId) return false;

        Span<char> rootClass = stackalloc char[64];
        Span<char> targetClass = stackalloc char[64];
        int rootLength = NativeMethods.GetClassName(root, ref MemoryMarshal.GetReference(rootClass), rootClass.Length);
        int targetLength = NativeMethods.GetClassName(target, ref MemoryMarshal.GetReference(targetClass), targetClass.Length);
        return IsDesktopSurface(rootClass[..rootLength], targetClass[..targetLength], shellProcessId, targetProcessId);
    }

    // GA_ROOT deliberately ignores the Progman owner of the dock and desktop widgets.
    internal static bool IsDesktopSurface(ReadOnlySpan<char> rootClass, ReadOnlySpan<char> targetClass,
        uint shellProcessId, uint targetProcessId) =>
        shellProcessId != 0 && shellProcessId == targetProcessId &&
        rootClass is "Progman" or "WorkerW" &&
        targetClass is "Progman" or "WorkerW" or "SHELLDLL_DefView" or "SysListView32";

    internal static bool IsProcessExcluded(uint processId, string[] excludedProcesses)
    {
        if (excludedProcesses.Length == 0 || processId == 0) return false;
        var process = NativeMethods.OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process == 0) return false;
        try
        {
            Span<char> buffer = stackalloc char[512];
            var size = (uint)buffer.Length;
            if (!NativeMethods.QueryFullProcessImageName(process, 0, ref MemoryMarshal.GetReference(buffer), ref size) || size == 0)
                return false;
            var fullPath = buffer[..(int)size];
            var separator = fullPath.LastIndexOfAny('\\', '/');
            var fileName = separator >= 0 ? fullPath[(separator + 1)..] : fullPath;
            foreach (var excluded in excludedProcesses)
            {
                if (fileName.Equals(excluded.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        finally { NativeMethods.CloseHandle(process); }
    }

    /// <summary>Detects fullscreen games, borderless fullscreen apps, fullscreen video, and fullscreen RDP without matching Desktop or normal maximized windows.</summary>
    internal static bool IsFullscreenApplication(nint rootWindow, bool primaryOnly = false)
    {
        if (rootWindow == 0 || !NativeMethods.IsWindowVisible(rootWindow) || NativeMethods.IsIconic(rootWindow))
            return false;

        Span<char> classBuffer = stackalloc char[64];
        var classLen = NativeMethods.GetClassName(rootWindow, ref MemoryMarshal.GetReference(classBuffer), classBuffer.Length);
        if (classLen > 0)
        {
            var className = classBuffer[..classLen];
            if (className.Equals("Progman", StringComparison.Ordinal) ||
                className.Equals("WorkerW", StringComparison.Ordinal) ||
                className.Equals("Shell_TrayWnd", StringComparison.Ordinal) ||
                className.Equals("Shell_SecondaryTrayWnd", StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (!NativeMethods.GetWindowRect(rootWindow, out var rect)) return false;
        var monitor = NativeMethods.MonitorFromWindow(rootWindow, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (monitor == 0) return false;

        var info = new NativeMethods.MONITORINFO { Size = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info)) return false;
        if (primaryOnly && (info.Flags & 1 /* MONITORINFOF_PRIMARY */) == 0) return false;

        var mon = info.Monitor;
        if (mon.Right <= mon.Left || mon.Bottom <= mon.Top) return false;
        if (rect.Left > mon.Left || rect.Top > mon.Top || rect.Right < mon.Right || rect.Bottom < mon.Bottom)
            return false;

        var style = NativeMethods.GetWindowStyle(rootWindow);
        // Normal maximized desktop windows on an auto-hidden taskbar still carry WS_MAXIMIZE + WS_THICKFRAME/WS_CAPTION.
        if (NativeMethods.IsZoomed(rootWindow) && ((style & WsThickFrame) != 0 || (style & WsCaption) == WsCaption))
            return false;

        return true;
    }

    internal static double GetDpiScale(nint window, NativeMethods.POINT point)
    {
        // Hook coordinates are physical pixels, so the monitor's effective DPI is what matters.
        // GetDpiForWindow returns 96 for DPI-unaware apps even on a 200% monitor.
        var monitor = NativeMethods.MonitorFromPoint(point, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (monitor != 0 && NativeMethods.GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out var dpiX, out _) == 0 && dpiX is >= 72 and <= 480)
        {
            return dpiX / 96.0;
        }
        if (window != 0)
        {
            var windowDpi = NativeMethods.GetDpiForWindow(window);
            if (windowDpi is >= 72 and <= 480) return windowDpi / 96.0;
        }
        return 1.0;
    }
}
