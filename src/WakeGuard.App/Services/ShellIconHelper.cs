using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace WakeGuard.App.Services;

/// <summary>
/// Extracts small 16×16 Avalonia bitmaps from Win32 exe paths using pure GDI32 DIB conversion
/// (no System.Drawing or WPF InteropBitmap), with bounded cache eviction and guaranteed HICON/GDI cleanup.
/// </summary>
public static partial class ShellIconHelper
{
    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiSmallIcon = 0x000000001;
    private const uint DibRgbColors = 0;
    private const uint DiNormal = 0x0003;
    private const int MaxCacheEntries = 256;

    private static readonly ConcurrentDictionary<string, Bitmap?> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static Bitmap? GetSmallExeIcon(string? win32Path)
    {
        if (string.IsNullOrWhiteSpace(win32Path))
        {
            return null;
        }

        if (Cache.Count > MaxCacheEntries)
        {
            Cache.Clear();
        }

        return Cache.GetOrAdd(win32Path, static path =>
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var info = new ShFileInfo();
            var res = SHGetFileInfoW(path, 0, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiIcon | ShgfiSmallIcon);
            if (res == IntPtr.Zero || info.hIcon == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return ConvertHIconToAvaloniaBitmap(info.hIcon, 16, 16);
            }
            catch
            {
                return null;
            }
            finally
            {
                _ = DestroyIcon(info.hIcon);
            }
        });
    }

    private static Bitmap? ConvertHIconToAvaloniaBitmap(IntPtr hIcon, int width, int height)
    {
        var memDc = IntPtr.Zero;
        var hBitmap = IntPtr.Zero;
        var prevObj = IntPtr.Zero;

        try
        {
            memDc = CreateCompatibleDC(IntPtr.Zero);
            if (memDc == IntPtr.Zero)
            {
                return null;
            }

            var bmi = new BitmapInfo
            {
                BmiHeader = new BitmapInfoHeader
                {
                    BiSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    BiWidth = width,
                    BiHeight = -height, // Top-down DIB
                    BiPlanes = 1,
                    BiBitCount = 32,
                    BiCompression = 0 // BI_RGB
                }
            };

            hBitmap = CreateDIBSection(memDc, ref bmi, DibRgbColors, out var pBits, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero || pBits == IntPtr.Zero)
            {
                return null;
            }

            prevObj = SelectObject(memDc, hBitmap);
            var pixelCount = width * height * 4;
            Marshal.Copy(new byte[pixelCount], 0, pBits, pixelCount);

            if (!DrawIconEx(memDc, 0, 0, hIcon, width, height, 0, IntPtr.Zero, DiNormal))
            {
                return null;
            }

            var bytes = new byte[pixelCount];
            Marshal.Copy(pBits, bytes, 0, pixelCount);

            // Detect icons whose alpha channel was left 0 by legacy non-alpha GDI draw paths
            var anyNonZeroAlpha = false;
            var anyColor = false;
            for (var i = 0; i < pixelCount; i += 4)
            {
                if (bytes[i + 3] != 0)
                {
                    anyNonZeroAlpha = true;
                    break;
                }
                if (bytes[i] != 0 || bytes[i + 1] != 0 || bytes[i + 2] != 0)
                {
                    anyColor = true;
                }
            }

            if (!anyNonZeroAlpha && anyColor)
            {
                for (var i = 0; i < pixelCount; i += 4)
                {
                    if (bytes[i] != 0 || bytes[i + 1] != 0 || bytes[i + 2] != 0)
                    {
                        bytes[i + 3] = 255;
                    }
                }
            }

            var wb = new WriteableBitmap(
                new PixelSize(width, height),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Unpremul);

            using (var fb = wb.Lock())
            {
                var rowBytes = width * 4;
                for (var y = 0; y < height; y++)
                {
                    Marshal.Copy(bytes, y * rowBytes, fb.Address + y * fb.RowBytes, rowBytes);
                }
            }

            return wb;
        }
        finally
        {
            if (prevObj != IntPtr.Zero && memDc != IntPtr.Zero)
            {
                _ = SelectObject(memDc, prevObj);
            }
            if (hBitmap != IntPtr.Zero)
            {
                _ = DeleteObject(hBitmap);
            }
            if (memDc != IntPtr.Zero)
            {
                _ = DeleteDC(memDc);
            }
        }
    }

    public static bool OpenFileLocation(string? win32Path)
    {
        if (string.IsNullOrWhiteSpace(win32Path))
        {
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = false
            };

            if (File.Exists(win32Path))
            {
                startInfo.ArgumentList.Add($"/select,{win32Path}");
            }
            else
            {
                var dir = Path.GetDirectoryName(win32Path);
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                {
                    return false;
                }
                startInfo.ArgumentList.Add(dir);
            }

            Process.Start(startInfo);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader BmiHeader;
        public uint BmiColors;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoW(
        string pszPath,
        uint dwFileAttributes,
        ref ShFileInfo psfi,
        uint cbFileInfo,
        uint uFlags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr hIcon);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DrawIconEx(
        IntPtr hdc,
        int xLeft,
        int yTop,
        IntPtr hIcon,
        int cxWidth,
        int cyWidth,
        uint istepIfAniCur,
        IntPtr hbrFlickerFreeDraw,
        uint diFlags);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial IntPtr CreateCompatibleDC(IntPtr hdc);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(IntPtr hdc);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BitmapInfo pbmi,
        uint usage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint offset);
}
