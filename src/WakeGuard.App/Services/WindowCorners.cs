using System.Runtime.InteropServices;

namespace WakeGuard.App.Services;

/// <summary>
/// Rounds the corners of borderless/chrome-extended Windows 11 windows via DWMWA_WINDOW_CORNER_PREFERENCE.
/// </summary>
public static partial class WindowCorners
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    public static void Round(nint handle)
    {
        if (handle == 0)
        {
            return;
        }

        try
        {
            var preference = DwmwcpRound;
            _ = DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref preference, sizeof(int));
        }
        catch
        {
            // Ignored on older Windows versions
        }
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);
}
