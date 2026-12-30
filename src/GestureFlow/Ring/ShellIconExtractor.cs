using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows.Media.Imaging;
using DrawingColor = System.Drawing.Color;
using DrawingFontStyle = System.Drawing.FontStyle;
using DrawingLinearGradientBrush = System.Drawing.Drawing2D.LinearGradientBrush;
using DrawingPixelFormat = System.Drawing.Imaging.PixelFormat;
using DrawingSize = System.Drawing.Size;

namespace GestureFlow.App.Ring;

internal static class ShellIconExtractor
{
    public static bool PopulateSlotFromPath(string rawPath, RingSlotConfig slot, RingConfigService configService)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return false;

        var path = rawPath.Trim().Trim('"');
        var isDir = Directory.Exists(path);
        var isFile = !isDir && File.Exists(path);
        if (!isDir && !isFile) return false;

        var ext = isDir ? string.Empty : Path.GetExtension(path).ToLowerInvariant();
        string newName;
        string newLaunchTarget;
        var newWorkingDirectory = string.Empty;
        string? stagedShortcutPath = null;
        string? stagedIconPath = null;
        Bitmap? iconBmp = null;

        try
        {
            if (isDir)
            {
                var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var dirName = Path.GetFileName(trimmed);
                newName = string.IsNullOrWhiteSpace(dirName) ? path : dirName;
                newLaunchTarget = path;
                newWorkingDirectory = path;
                iconBmp = ExtractShellBitmap(path);
            }
            else if (ext == ".lnk")
            {
                newName = Path.GetFileNameWithoutExtension(path);
                var savedLnkName = $"slot_{slot.Index}_{Guid.NewGuid():N}.lnk";
                stagedShortcutPath = Path.Combine(configService.ShortcutsDirectory, savedLnkName);
                File.Copy(path, stagedShortcutPath, overwrite: true);
                newLaunchTarget = savedLnkName;

                if (TryReadShortcutMetadata(path, out var targetPath, out var workDir, out var iconFile, out var iconIndex))
                {
                    if (!string.IsNullOrWhiteSpace(workDir) && Directory.Exists(workDir))
                    {
                        newWorkingDirectory = workDir;
                    }
                    else if (!string.IsNullOrWhiteSpace(targetPath))
                    {
                        var parent = Path.GetDirectoryName(targetPath);
                        if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                            newWorkingDirectory = parent;
                    }

                    if (!string.IsNullOrWhiteSpace(iconFile) && File.Exists(iconFile))
                        iconBmp = ExtractIndexedIconBitmap(iconFile, iconIndex) ?? ExtractShellBitmap(iconFile);

                    if (iconBmp is null && !string.IsNullOrWhiteSpace(targetPath) && (File.Exists(targetPath) || Directory.Exists(targetPath)))
                        iconBmp = ExtractShellBitmap(targetPath);
                }

                iconBmp ??= ExtractShellBitmap(path);
            }
            else if (ext == ".url")
            {
                newName = Path.GetFileNameWithoutExtension(path);
                var savedUrlName = $"slot_{slot.Index}_{Guid.NewGuid():N}.url";
                stagedShortcutPath = Path.Combine(configService.ShortcutsDirectory, savedUrlName);
                File.Copy(path, stagedShortcutPath, overwrite: true);
                newLaunchTarget = savedUrlName;

                if (TryReadInternetShortcutIcon(path, out var urlIconFile, out var urlIconIndex) && File.Exists(urlIconFile))
                    iconBmp = ExtractIndexedIconBitmap(urlIconFile, urlIconIndex) ?? ExtractShellBitmap(urlIconFile);

                iconBmp ??= ExtractShellBitmap(path);
            }
            else
            {
                newName = Path.GetFileNameWithoutExtension(path);
                if (string.IsNullOrWhiteSpace(newName)) newName = Path.GetFileName(path);
                newLaunchTarget = path;
                newWorkingDirectory = Path.GetDirectoryName(path) ?? string.Empty;
                iconBmp = ExtractShellBitmap(path) ?? ExtractIndexedIconBitmap(path, 0);
            }

            iconBmp ??= TryFallbackAssociatedIcon(path) ?? CreateFallbackGlyphBitmap(newName);

            var iconFileName = $"slot_{slot.Index}_{Guid.NewGuid():N}.png";
            stagedIconPath = Path.Combine(configService.IconsDirectory, iconFileName);
            iconBmp.Save(stagedIconPath, ImageFormat.Png);
            configService.TrackStagedFiles(stagedIconPath, stagedShortcutPath);

            slot.Name = newName;
            slot.OriginalPath = path;
            slot.LaunchTarget = newLaunchTarget;
            slot.WorkingDirectory = newWorkingDirectory;
            slot.IconFileName = iconFileName;
            slot.IsUrl = false;

            return true;
        }
        catch
        {
            try { if (stagedShortcutPath is not null && File.Exists(stagedShortcutPath)) File.Delete(stagedShortcutPath); } catch { }
            try { if (stagedIconPath is not null && File.Exists(stagedIconPath)) File.Delete(stagedIconPath); } catch { }
            throw;
        }
        finally
        {
            iconBmp?.Dispose();
        }
    }

    public static bool PopulateSlotFromUrl(string url, RingSlotConfig slot, RingConfigService configService)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        var newName = string.IsNullOrWhiteSpace(uri.Host) ? "网页链接" : uri.Host.Replace("www.", "");
        var iconFileName = $"slot_{slot.Index}_{Guid.NewGuid():N}.png";
        var iconFullPath = Path.Combine(configService.IconsDirectory, iconFileName);

        using (var bmp = CreateFallbackGlyphBitmap(newName, isWeb: true))
        {
            bmp.Save(iconFullPath, ImageFormat.Png);
        }
        configService.TrackStagedFiles(iconFullPath);

        slot.IsUrl = true;
        slot.OriginalPath = uri.ToString();
        slot.LaunchTarget = uri.ToString();
        slot.WorkingDirectory = string.Empty;
        slot.Name = newName;
        slot.IconFileName = iconFileName;

        return true;
    }

    public static BitmapImage? LoadBitmapImageUnlocked(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        try
        {
            var bytes = File.ReadAllBytes(filePath);
            using var ms = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 128;
            image.StreamSource = ms;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap? ExtractShellBitmap(string path)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        var hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
        if (hr != 0 || factory is null) return null;

        try
        {
            var hrImg = factory.GetImage(new ShellSize(256, 256), SIIGBF.SIIGBF_BIGGERSIZEOK | SIIGBF.SIIGBF_ICONONLY, out var hBitmap);
            if (hrImg != 0 || hBitmap == IntPtr.Zero)
                hrImg = factory.GetImage(new ShellSize(256, 256), SIIGBF.SIIGBF_RESIZETOFIT | SIIGBF.SIIGBF_ICONONLY, out hBitmap);

            if (hrImg == 0 && hBitmap != IntPtr.Zero)
            {
                try { return ConvertHBitmapWithAlpha(hBitmap); }
                finally { NativeMethods.DeleteObject(hBitmap); }
            }
        }
        catch
        {
            // Fall through.
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
        return null;
    }

    private static Bitmap? ExtractIndexedIconBitmap(string file, int iconIndex)
    {
        try
        {
            if (Path.GetExtension(file).Equals(".ico", StringComparison.OrdinalIgnoreCase))
            {
                using var ico = new Icon(file, new DrawingSize(256, 256));
                return ico.ToBitmap();
            }

            var hr = SHDefExtractIconW(file, iconIndex, 0, out var hIconLarge, out var hIconSmall, 256);
            if (hIconSmall != IntPtr.Zero) DestroyIcon(hIconSmall);

            if (hr == 0 && hIconLarge != IntPtr.Zero)
            {
                try
                {
                    using var ico = Icon.FromHandle(hIconLarge);
                    return ico.ToBitmap();
                }
                finally
                {
                    DestroyIcon(hIconLarge);
                }
            }
        }
        catch
        {
            // Fall through.
        }
        return null;
    }

    private static Bitmap? TryFallbackAssociatedIcon(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var icon = Icon.ExtractAssociatedIcon(path);
            return icon?.ToBitmap();
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap? ConvertHBitmapWithAlpha(IntPtr hBitmap)
    {
        if (GetObject(hBitmap, Marshal.SizeOf<GdiBitmap>(), out var bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight == 0)
            return null;

        var w = bm.bmWidth;
        var h = Math.Abs(bm.bmHeight);
        var bmi = new NativeMethods.BITMAPINFOHEADER
        {
            Size = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
            Width = w,
            Height = -h,
            Planes = 1,
            BitCount = 32,
            Compression = 0
        };

        var pixels = new byte[w * h * 4];
        var hdc = NativeMethods.GetDC(0);
        try
        {
            if (GetDIBits(hdc, hBitmap, 0, (uint)h, pixels, ref bmi, 0) == 0)
                return null;
        }
        finally
        {
            if (hdc != 0) NativeMethods.ReleaseDC(0, hdc);
        }

        var hasAnyAlpha = false;
        int minX = w, minY = h, maxX = -1, maxY = -1;

        for (var y = 0; y < h; y++)
        {
            var rowOffset = y * w * 4;
            for (var x = 0; x < w; x++)
            {
                var a = pixels[rowOffset + x * 4 + 3];
                if (a > 0)
                {
                    hasAnyAlpha = true;
                    if (a > 8)
                    {
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;
                    }
                }
            }
        }

        if (!hasAnyAlpha)
        {
            for (var i = 0; i < pixels.Length; i += 4) pixels[i + 3] = 255;
            minX = 0; minY = 0; maxX = w - 1; maxY = h - 1;
        }

        var fullBmp = new Bitmap(w, h, DrawingPixelFormat.Format32bppArgb);
        var bmpData = fullBmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, DrawingPixelFormat.Format32bppArgb);
        try { Marshal.Copy(pixels, 0, bmpData.Scan0, pixels.Length); }
        finally { fullBmp.UnlockBits(bmpData); }

        if (maxX < minX || maxY < minY) return fullBmp;

        // Crop SHIL_JUMBO top-left small legacy icons so they fill the slot cleanly.
        if (w >= 128 && minX < 28 && minY < 28 && maxX < (int)(w * 0.45) && maxY < (int)(h * 0.45))
        {
            var cropSize = Math.Max(32, Math.Min(w, Math.Max(maxX + minX + 1, maxY + minY + 1)));
            var cropped = new Bitmap(cropSize, cropSize, DrawingPixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(cropped))
            {
                g.Clear(DrawingColor.Transparent);
                g.DrawImage(fullBmp, new Rectangle(0, 0, cropSize, cropSize), new Rectangle(0, 0, cropSize, cropSize), GraphicsUnit.Pixel);
            }
            fullBmp.Dispose();
            return cropped;
        }

        return fullBmp;
    }

    private static Bitmap CreateFallbackGlyphBitmap(string title, bool isWeb = false)
    {
        var bmp = new Bitmap(192, 192, DrawingPixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.Clear(DrawingColor.Transparent);

        using var path = CreateRoundedRect(new RectangleF(16, 16, 160, 160), 36f);
        using var brush = new DrawingLinearGradientBrush(
            new RectangleF(16, 16, 160, 160),
            isWeb ? DrawingColor.FromArgb(255, 74, 152, 247) : DrawingColor.FromArgb(255, 118, 128, 240),
            isWeb ? DrawingColor.FromArgb(255, 52, 108, 224) : DrawingColor.FromArgb(255, 162, 108, 230),
            45f);
        g.FillPath(brush, path);

        var glyph = string.IsNullOrWhiteSpace(title) ? "App" : title[..1].ToUpperInvariant();
        using var font = new Font("Microsoft YaHei UI", 72f, DrawingFontStyle.Bold, GraphicsUnit.Pixel);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var textBrush = new SolidBrush(DrawingColor.White);
        g.DrawString(glyph, font, textBrush, new RectangleF(16, 20, 160, 160), sf);
        return bmp;
    }

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        var d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static bool TryReadShortcutMetadata(string lnkPath, out string targetPath, out string workingDir, out string iconFile, out int iconIndex)
    {
        targetPath = string.Empty;
        workingDir = string.Empty;
        iconFile = string.Empty;
        iconIndex = 0;

        object? comObj = null;
        try
        {
            var shellLinkType = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"));
            if (shellLinkType is null) return false;

            comObj = Activator.CreateInstance(shellLinkType);
            if (comObj is not IShellLinkW link || comObj is not IPersistFile persistFile) return false;

            persistFile.Load(lnkPath, 0);

            var sbTarget = new StringBuilder(1024);
            link.GetPath(sbTarget, sbTarget.Capacity, IntPtr.Zero, 0);
            targetPath = Environment.ExpandEnvironmentVariables(sbTarget.ToString().Trim());

            var sbWork = new StringBuilder(1024);
            link.GetWorkingDirectory(sbWork, sbWork.Capacity);
            workingDir = Environment.ExpandEnvironmentVariables(sbWork.ToString().Trim());

            var sbIcon = new StringBuilder(1024);
            link.GetIconLocation(sbIcon, sbIcon.Capacity, out iconIndex);
            iconFile = Environment.ExpandEnvironmentVariables(sbIcon.ToString().Trim());
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (comObj is not null && Marshal.IsComObject(comObj))
                Marshal.ReleaseComObject(comObj);
        }
    }

    private static bool TryReadInternetShortcutIcon(string urlFilePath, out string iconFile, out int iconIndex)
    {
        iconFile = string.Empty;
        iconIndex = 0;
        try
        {
            foreach (var rawLine in File.ReadAllLines(urlFilePath))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase))
                    iconFile = Environment.ExpandEnvironmentVariables(line["IconFile=".Length..].Trim().Trim('"'));
                else if (line.StartsWith("IconIndex=", StringComparison.OrdinalIgnoreCase))
                    _ = int.TryParse(line["IconIndex=".Length..].Trim(), out iconIndex);
            }
            return !string.IsNullOrWhiteSpace(iconFile);
        }
        catch
        {
            return false;
        }
    }

    [Flags]
    private enum SIIGBF
    {
        SIIGBF_RESIZETOFIT = 0x00,
        SIIGBF_BIGGERSIZEOK = 0x01,
        SIIGBF_ICONONLY = 0x04
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ShellSize(int cx, int cy)
    {
        public readonly int cx = cx;
        public readonly int cy = cy;
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage([In, MarshalAs(UnmanagedType.Struct)] ShellSize size, [In] SIIGBF flags, out IntPtr phbm);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiBitmap
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName([MarshalAs(UnmanagedType.LPWStr)] string pszPath, IntPtr pbc, ref Guid riid, out IShellItemImageFactory? ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHDefExtractIconW([MarshalAs(UnmanagedType.LPWStr)] string pszIconFile, int iIndex, uint uFlags, out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIconSize);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hgdiobj, int cbBuffer, out GdiBitmap lpvObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines, [Out] byte[] lpvBits, ref NativeMethods.BITMAPINFOHEADER lpbi, uint uUsage);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
