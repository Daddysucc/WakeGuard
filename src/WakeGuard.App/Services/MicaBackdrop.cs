using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Win32;

namespace WakeGuard.App.Services;

/// <summary>
/// Windows 11 Mica backdrop ported from Afterglow: applies Windows' Mica recipe over the
/// blurred desktop wallpaper when transparency effects are enabled and the window is active,
/// falling back cleanly to solid theme-appropriate Mica tint otherwise.
/// </summary>
internal static partial class MicaBackdrop
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string ControlPanelDesktopKey = @"Control Panel\Desktop";
    private const uint SpiGetDeskWallpaper = 0x0073;
    private const int SampleWidth = 160;

    private static readonly object SampleLock = new();
    private static string? _cachedSourceKey;
    private static int _cachedW;
    private static int _cachedH;
    private static byte[]? _cachedBasePixels;
    private static DateTimeOffset _lastSampleUtc = DateTimeOffset.MinValue;

    public static void Apply(Window window) => _ = new BackdropHost(window);

    private sealed class BackdropHost
    {
        private readonly Window _window;
        private readonly DispatcherTimer _refreshTimer;
        private WriteableBitmap? _drawnBitmap;
        private string? _drawnKey;
        private bool _drawnIsLight;
        private bool _isBackdropShown;
        private bool _closed;

        public BackdropHost(Window window)
        {
            _window = window;
            window.Classes.Set("mica", true);

            _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMinutes(1)
            };
            _refreshTimer.Tick += (_, _) => Refresh();

            window.Opened += (_, _) => Refresh();
            window.Closed += (_, _) =>
            {
                _closed = true;
                _refreshTimer.Stop();
            };
            window.ActualThemeVariantChanged += (_, _) => Refresh();
            window.PositionChanged += (_, _) => Place();
            window.Activated += (_, _) => Dispatcher.UIThread.Post(Refresh);
            window.Deactivated += (_, _) => Dispatcher.UIThread.Post(Refresh);

            Refresh();
        }

        private bool IsLight => _window.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light;

        private void Refresh()
        {
            if (_closed)
            {
                return;
            }
            var canShow = _window.IsActive
                && AreTransparencyEffectsEnabled()
                && !IsEnergySaverOn();

            if (canShow && EnsureBackdropBitmap())
            {
                _isBackdropShown = true;
                Place();
                _refreshTimer.Start();
            }
            else
            {
                _isBackdropShown = false;
                _window.Background = new SolidColorBrush(IsLight ? MicaRecipe.LightTint : MicaRecipe.DarkTint);
                _refreshTimer.Stop();
            }
        }

        private bool EnsureBackdropBitmap()
        {
            if (!TryGetBlurredWallpaperPixels(out var key, out var w, out var h, out var basePixels))
            {
                return false;
            }

            var isLight = IsLight;
            if (_drawnBitmap is not null && string.Equals(_drawnKey, key, StringComparison.Ordinal) && _drawnIsLight == isLight)
            {
                return true;
            }

            var (tint, opacity) = isLight
                ? (MicaRecipe.LightTint, MicaRecipe.LightTintOpacity)
                : (MicaRecipe.DarkTint, MicaRecipe.DarkTintOpacity);

            var tinted = new byte[basePixels.Length];
            for (var i = 0; i < basePixels.Length; i += 4)
            {
                var c = MicaRecipe.Apply(
                    Color.FromRgb(basePixels[i + 2], basePixels[i + 1], basePixels[i]),
                    tint,
                    opacity);
                tinted[i] = c.B;
                tinted[i + 1] = c.G;
                tinted[i + 2] = c.R;
                tinted[i + 3] = 255;
            }

            var wb = new WriteableBitmap(
                new PixelSize(w, h),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Opaque);

            using (var fb = wb.Lock())
            {
                var rowBytes = w * 4;
                for (var y = 0; y < h; y++)
                {
                    Marshal.Copy(tinted, y * rowBytes, fb.Address + y * fb.RowBytes, rowBytes);
                }
            }

            _drawnBitmap = wb;
            _drawnKey = key;
            _drawnIsLight = isLight;
            return true;
        }

        private void Place()
        {
            if (_closed || !_isBackdropShown || _drawnBitmap is null)
            {
                return;
            }

            var brush = new ImageBrush(_drawnBitmap) { Stretch = Stretch.Fill };
            if (_window.Screens.ScreenFromWindow(_window) is { } screen)
            {
                var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
                var bounds = screen.Bounds;
                brush.DestinationRect = new RelativeRect(
                    (bounds.X - _window.Position.X) / scaling,
                    (bounds.Y - _window.Position.Y) / scaling,
                    bounds.Width / scaling,
                    bounds.Height / scaling,
                    RelativeUnit.Absolute);
            }

            _window.Background = brush;
        }
    }

    private static bool TryGetBlurredWallpaperPixels(out string key, out int w, out int h, out byte[] pixels)
    {
        lock (SampleLock)
        {
            var now = DateTimeOffset.UtcNow;
            if (_cachedBasePixels is not null && now - _lastSampleUtc < TimeSpan.FromMinutes(1))
            {
                key = _cachedSourceKey!;
                w = _cachedW;
                h = _cachedH;
                pixels = _cachedBasePixels;
                return true;
            }

            _lastSampleUtc = now;
            var path = TryGetWallpaperPath();
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                try
                {
                    var stamp = File.GetLastWriteTimeUtc(path).Ticks;
                    var sourceKey = $"{path}|{stamp}";
                    if (_cachedBasePixels is not null && string.Equals(_cachedSourceKey, sourceKey, StringComparison.Ordinal))
                    {
                        key = _cachedSourceKey!;
                        w = _cachedW;
                        h = _cachedH;
                        pixels = _cachedBasePixels;
                        return true;
                    }

                    using var fs = File.OpenRead(path);
                    using var bmp = new Bitmap(fs);
                    var aspect = bmp.PixelSize.Width > 0 ? (double)bmp.PixelSize.Height / bmp.PixelSize.Width : 9.0 / 16.0;
                    var targetH = Math.Max(48, (int)Math.Round(SampleWidth * aspect));
                    using var scaled = bmp.CreateScaledBitmap(new PixelSize(SampleWidth, targetH), BitmapInterpolationMode.LowQuality);

                    var raw = new byte[SampleWidth * targetH * 4];
                    var handle = GCHandle.Alloc(raw, GCHandleType.Pinned);
                    try
                    {
                        scaled.CopyPixels(new PixelRect(0, 0, SampleWidth, targetH), handle.AddrOfPinnedObject(), raw.Length, SampleWidth * 4);
                    }
                    finally
                    {
                        handle.Free();
                    }

                    BoxBlurBgra(raw, SampleWidth, targetH, radius: 4, passes: 2);
                    _cachedSourceKey = sourceKey;
                    _cachedW = SampleWidth;
                    _cachedH = targetH;
                    _cachedBasePixels = raw;

                    key = _cachedSourceKey;
                    w = _cachedW;
                    h = _cachedH;
                    pixels = _cachedBasePixels;
                    return true;
                }
                catch
                {
                    // Fall back to solid tint cleanly
                }
            }
        }

        key = string.Empty;
        w = 0;
        h = 0;
        pixels = [];
        return false;
    }

    private static string? TryGetWallpaperPath()
    {
        try
        {
            var buf = new char[1024];
            if (SystemParametersInfoW(SpiGetDeskWallpaper, (uint)buf.Length, buf, 0))
            {
                var len = Array.IndexOf(buf, '\0');
                var p = len >= 0 ? new string(buf, 0, len) : new string(buf);
                if (!string.IsNullOrWhiteSpace(p))
                {
                    return p.Trim();
                }
            }

            using var key = Registry.CurrentUser.OpenSubKey(ControlPanelDesktopKey);
            return key?.GetValue("WallPaper") as string;
        }
        catch
        {
            return null;
        }
    }

    private static void BoxBlurBgra(byte[] pixels, int width, int height, int radius, int passes)
    {
        var temp = new byte[pixels.Length];
        for (var p = 0; p < passes; p++)
        {
            // Horizontal pass
            for (var y = 0; y < height; y++)
            {
                var rowStart = y * width * 4;
                for (var x = 0; x < width; x++)
                {
                    int b = 0, g = 0, r = 0, cnt = 0;
                    var x0 = Math.Max(0, x - radius);
                    var x1 = Math.Min(width - 1, x + radius);
                    for (var kx = x0; kx <= x1; kx++)
                    {
                        var idx = rowStart + kx * 4;
                        b += pixels[idx];
                        g += pixels[idx + 1];
                        r += pixels[idx + 2];
                        cnt++;
                    }

                    var outIdx = rowStart + x * 4;
                    temp[outIdx] = (byte)(b / cnt);
                    temp[outIdx + 1] = (byte)(g / cnt);
                    temp[outIdx + 2] = (byte)(r / cnt);
                    temp[outIdx + 3] = 255;
                }
            }

            // Vertical pass
            for (var y = 0; y < height; y++)
            {
                var y0 = Math.Max(0, y - radius);
                var y1 = Math.Min(height - 1, y + radius);
                for (var x = 0; x < width; x++)
                {
                    int b = 0, g = 0, r = 0, cnt = 0;
                    for (var ky = y0; ky <= y1; ky++)
                    {
                        var idx = (ky * width + x) * 4;
                        b += temp[idx];
                        g += temp[idx + 1];
                        r += temp[idx + 2];
                        cnt++;
                    }

                    var outIdx = (y * width + x) * 4;
                    pixels[outIdx] = (byte)(b / cnt);
                    pixels[outIdx + 1] = (byte)(g / cnt);
                    pixels[outIdx + 2] = (byte)(r / cnt);
                    pixels[outIdx + 3] = 255;
                }
            }
        }
    }

    private static bool AreTransparencyEffectsEnabled()
    {
        try
        {
            using var personalize = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return personalize?.GetValue("EnableTransparency") is not int val || val != 0;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsEnergySaverOn()
    {
        try
        {
            return GetSystemPowerStatus(out var status) && (status.SystemStatusFlag & 1) != 0;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, [Out] char[] pvParam, uint fWinIni);
}
