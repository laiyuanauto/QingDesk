using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QingDesk.Native;

internal static class DesktopInterop
{
    private const int GwlExStyle = -20;
    private const int GwlHwndParent = -8;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExNoActivate = 0x08000000;
    private const uint WmCommand = 0x0111;
    private const nint CmdToggleDesktopIcons = 0x7402;
    private const uint SmtoAbortIfHung = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const nint HwndBottom = 1;

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpRound = 2;

    private const int WcaAccentPolicy = 19;
    private const int AccentEnableAcrylicBlurBehind = 4;

    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiLargeIcon = 0x000000000;
    private const uint ShgfiUseFileAttributes = 0x000000010;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint SiigbfBiggerSizeOk = 0x00000001;
    private const uint SiigbfIconOnly = 0x00000004;

    internal static readonly int WmTaskbarCreated = (int)RegisterWindowMessageW("TaskbarCreated");
    internal static readonly DesktopIconState Icons = new(GetDesktopIconsVisible, SetDesktopIconsVisible);

    /// <summary>
    /// Locates Explorer's SHELLDLL_DefView and its SysListView32 icon host without modifying Progman/WorkerW structure.
    /// </summary>
    internal static (nint Owner, nint DefView, nint ListView) FindDesktopIconHost()
    {
        var shell = GetShellWindow();
        if (shell == 0) return default;

        var defView = FindWindowExW(shell, 0, "SHELLDLL_DefView", null);
        nint owner = shell;
        if (defView == 0)
        {
            nint worker = 0;
            while ((worker = FindWindowExW(0, worker, "WorkerW", null)) != 0)
            {
                var candidate = FindWindowExW(worker, 0, "SHELLDLL_DefView", null);
                if (candidate != 0)
                {
                    defView = candidate;
                    owner = worker;
                    break;
                }
            }
        }

        if (defView == 0) return (owner, 0, 0);
        var listView = FindWindowExW(defView, 0, "SysListView32", null);
        return (owner, defView, listView);
    }

    internal static bool? GetDesktopIconsVisible()
    {
        var (_, _, listView) = FindDesktopIconHost();
        return listView == 0 ? null : IsWindowVisible(listView);
    }

    /// <summary>
    /// Idempotently shows or hides native Windows desktop icons by sending Explorer's built-in toggle command.
    /// Leaves SHELLDLL_DefView intact so live wallpaper hosts (e.g. Fuguang) and desktop context menu keep working.
    /// </summary>
    private static bool SetDesktopIconsVisible(bool visible)
    {
        var (_, defView, listView) = FindDesktopIconHost();
        if (defView == 0 || listView == 0) return false;
        if (IsWindowVisible(listView) == visible) return true;

        SendMessageTimeoutW(defView, WmCommand, CmdToggleDesktopIcons, 0, SmtoAbortIfHung, 1000, out _);
        return IsWindow(listView) && IsWindowVisible(listView) == visible;
    }

    /// <summary>
    /// Pins a top-level WPF window to the desktop Z-layer: stays behind normal app windows,
    /// remains visible on Win+D (owned by Progman/WorkerW), hides from Alt+Tab, and preserves DWM Acrylic.
    /// </summary>
    internal static void AttachToDesktopLayer(Window window, bool noActivate = true)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;

        var exStyle = (uint)GetWindowLongPtrW(hwnd, GwlExStyle);
        exStyle |= WsExToolWindow;
        if (noActivate) exStyle |= WsExNoActivate;
        SetWindowLongPtrW(hwnd, GwlExStyle, (nint)exStyle);

        // Clear a defunct owner while Explorer is restarting. The app retries when the shell is ready.
        var (owner, _, _) = FindDesktopIconHost();
        SetWindowLongPtrW(hwnd, GwlHwndParent, owner);

        SendToDesktopBottom(hwnd);
    }

    internal static void SendToDesktopBottom(nint hwnd)
    {
        if (hwnd == 0) return;
        SetWindowPos(hwnd, HwndBottom, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    /// <summary>
    /// Applies true persistent Win11 light frosted glass (stays blurred even when unfocused) + hardware rounded corners.
    /// </summary>
    internal static void ApplyLightAcrylicGlass(Window window, uint abgrTint = 0x9EF8FAFC, bool rounded = true, bool subtleBorder = true)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;

        var source = HwndSource.FromHwnd(hwnd);
        if (source?.CompositionTarget != null)
            source.CompositionTarget.BackgroundColor = Colors.Transparent;

        int darkMode = 0;
        DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkMode, sizeof(int));

        if (rounded)
        {
            int corner = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));
        }

        if (subtleBorder)
        {
            // Light silver-white 1px DWM border matching macOS glass rim (COLORREF: 0x00BBGGRR)
            int borderColor = 0x00F2EFEA;
            DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));
        }

        var accent = new AccentPolicy
        {
            AccentState = AccentEnableAcrylicBlurBehind,
            AccentFlags = 2,
            GradientColor = abgrTint,
            AnimationId = 0
        };

        int size = Marshal.SizeOf<AccentPolicy>();
        nint ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WcaAccentPolicy,
                SizeOfData = size,
                Data = ptr
            };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    internal static void MarkToolWindow(Window window, bool noActivate = false)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;
        var exStyle = (uint)GetWindowLongPtrW(hwnd, GwlExStyle);
        if (noActivate) exStyle |= WsExNoActivate;
        SetWindowLongPtrW(hwnd, GwlExStyle, (nint)(exStyle | WsExToolWindow));
        if (noActivate) SetWindowLongPtrW(hwnd, GwlHwndParent, 0);
    }

    /// <summary>
    /// Extracts a sharp 64x64 native Windows shell icon with preserved alpha channel.
    /// Must be called from an STA thread for IShellItemImageFactory COM calls.
    /// </summary>
    internal static ImageSource? GetShellIcon(string path, bool isDirectory, int size = 64)
    {
        try
        {
            var iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
            if (SHCreateItemFromParsingName(path, 0, ref iid, out var factory) == 0 && factory != null)
            {
                try
                {
                    if (factory.GetImage(new NativeSize { cx = size, cy = size }, SiigbfIconOnly | SiigbfBiggerSizeOk, out nint hbm) == 0 && hbm != 0)
                    {
                        try
                        {
                            var bmp = HBitmapToBgraSource(hbm);
                            if (bmp != null) return bmp;
                        }
                        finally
                        {
                            DeleteObject(hbm);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(factory);
                }
            }

            // Fallback to SHGetFileInfo HICON (handles legacy non-alpha icons cleanly via mask).
            uint attrs = isDirectory ? FileAttributeDirectory : FileAttributeNormal;
            uint flags = ShgfiIcon | ShgfiLargeIcon;
            if (!File.Exists(path) && !Directory.Exists(path)) flags |= ShgfiUseFileAttributes;
            var fallback = new ShFileInfo();
            if (SHGetFileInfoW(path, attrs, ref fallback, (uint)Marshal.SizeOf<ShFileInfo>(), flags) != 0 && fallback.hIcon != 0)
            {
                try
                {
                    var src = Imaging.CreateBitmapSourceFromHIcon(
                        fallback.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    return src;
                }
                finally
                {
                    DestroyIcon(fallback.hIcon);
                }
            }
        }
        catch
        {
            // Malformed shortcuts fall back gracefully without crashing scan.
        }
        return null;
    }

    private static BitmapSource? HBitmapToBgraSource(nint hbm)
    {
        if (GetObjectW(hbm, Marshal.SizeOf<BitmapInfoStub>(), out BitmapInfoStub bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight <= 0)
            return null;

        int w = bm.bmWidth, h = bm.bmHeight;
        int stride = w * 4;
        var pixels = new byte[stride * h];
        var bmi = new BitmapInfoHeader
        {
            biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            biWidth = w,
            biHeight = -h, // top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0
        };

        nint hdc = GetDC(0);
        try
        {
            if (GetDIBits(hdc, hbm, 0, (uint)h, pixels, ref bmi, 0) == 0)
                return null;
        }
        finally
        {
            ReleaseDC(0, hdc);
        }

        bool hasAlpha = false;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0) { hasAlpha = true; break; }
        }
        if (!hasAlpha) return null; // Let HICON fallback preserve transparency mask for legacy icons.

        var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        src.Freeze();
        return src;
    }

    internal static bool ShowFileProperties(Window owner, string path)
    {
        var info = new ShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<ShellExecuteInfo>(),
            hwnd = new WindowInteropHelper(owner).Handle,
            lpVerb = "properties",
            lpFile = path,
            nShow = 5,
            fMask = 0x0000000C // SEE_MASK_INVOKEIDLIST
        };
        return ShellExecuteExW(ref info);
    }

    /// <summary>
    /// Resolves a Windows .lnk shortcut target path via WScript.Shell COM without adding external dependencies.
    /// </summary>
    internal static string? ResolveShortcutTarget(string lnkPath)
    {
        using var resolver = new ShortcutResolver();
        return resolver.Resolve(lnkPath);
    }

    internal sealed class ShortcutResolver : IDisposable
    {
        private readonly object? _shell;

        internal ShortcutResolver()
        {
            try
            {
                if (Type.GetTypeFromProgID("WScript.Shell") is { } type)
                    _shell = Activator.CreateInstance(type);
            }
            catch { } // WScript can be disabled by policy.
        }

        internal string? Resolve(string lnkPath)
        {
            if (_shell == null) return null;
            try
            {
                dynamic shortcut = ((dynamic)_shell).CreateShortcut(lnkPath);
                try
                {
                    return shortcut.TargetPath as string;
                }
                finally
                {
                    Marshal.FinalReleaseComObject(shortcut);
                }
            }
            catch { return null; }
        }

        public void Dispose()
        {
            if (_shell == null) return;
            try { Marshal.FinalReleaseComObject(_shell); }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException or ArgumentException) { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public nint Data;
        public int SizeOfData;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int cbSize;
        public uint fMask;
        public nint hwnd;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpDirectory;
        public int nShow;
        public nint hInstApp;
        public nint lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpClass;
        public nint hkeyClass;
        public uint dwHotKey;
        public nint hIcon;
        public nint hProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoStub
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public nint bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, uint flags, out nint phbm);
    }

    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string lpString);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowExW(nint parent, nint after, string className, string? title);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr64(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong32(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr64(nint hwnd, int index, nint value);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong32(nint hwnd, int index, int value);
    private static nint GetWindowLongPtrW(nint hwnd, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, index) : GetWindowLong32(hwnd, index);
    private static nint SetWindowLongPtrW(nint hwnd, int index, nint value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hwnd, index, value) : SetWindowLong32(hwnd, index, (int)value);
    [DllImport("user32.dll")] private static extern int SetWindowCompositionAttribute(nint hwnd, ref WindowCompositionAttributeData data);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint hIcon);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint hObject);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern int GetObjectW(nint hObject, int cbBuffer, out BitmapInfoStub lpvObject);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint hdc, nint hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref BitmapInfoHeader lpbmi, uint usage);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref ShFileInfo psfi, uint cbSizeFileInfo, uint uFlags);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, nint pbc, ref Guid riid, out IShellItemImageFactory? ppv);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool ShellExecuteExW(ref ShellExecuteInfo lpExecInfo);
}

// Explorer exposes a toggle. Serialize the read, command and ownership change even during a crash.
internal sealed class DesktopIconState(Func<bool?> readVisible, Func<bool, bool> setVisible)
{
    private readonly object _gate = new();
    private bool? _initiallyVisible;
    private bool _hiddenByApp;
    private bool _exiting;

    internal bool Synchronize(bool hideOnStart)
    {
        lock (_gate)
        {
            if (_exiting) return true;
            if (readVisible() is not bool visible) return false;
            _initiallyVisible ??= visible;
            if (!hideOnStart || !visible) return true;
            if (!setVisible(false)) return false;
            _hiddenByApp |= _initiallyVisible.Value;
            return true;
        }
    }

    internal bool? Toggle()
    {
        lock (_gate)
        {
            if (_exiting || readVisible() is not bool visible || !setVisible(!visible)) return null;
            _hiddenByApp = visible;
            return !visible;
        }
    }

    internal void Restore()
    {
        lock (_gate)
        {
            _exiting = true;
            if (_hiddenByApp && setVisible(true)) _hiddenByApp = false;
        }
    }
}
