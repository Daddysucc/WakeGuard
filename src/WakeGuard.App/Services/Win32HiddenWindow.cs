using System.Runtime.InteropServices;

namespace WakeGuard.App.Services;

/// <summary>
/// Lightweight Win32 hidden top-level or message-only native window (<c>CreateWindowExW</c>)
/// replacing WPF <c>HwndSource</c> for <c>WM_POWERBROADCAST</c>, <c>WM_QUERYENDSESSION</c>,
/// <c>WM_ENDSESSION</c>, and <c>ShutdownBlockReasonCreate</c>—always available even when
/// started minimized in tray without showing <c>MainWindow</c>.
/// </summary>
public sealed partial class Win32HiddenWindow : IDisposable
{
    public delegate IntPtr WndProcHandler(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled);

    private delegate IntPtr NativeWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsExToolWindow = 0x00000080;
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly NativeWndProc _wndProcDelegate;
    private readonly string _className;
    private readonly IntPtr _hInstance;
    private IntPtr _hwnd;
    private bool _classRegistered;
    private bool _disposed;

    public Win32HiddenWindow(string namePrefix, bool topLevelPopup, WndProcHandler handler)
    {
        _className = $"{namePrefix}_{Guid.NewGuid():N}";
        _hInstance = GetModuleHandleW(null);
        _wndProcDelegate = (hwnd, msg, wParam, lParam) =>
        {
            var handled = false;
            try
            {
                var res = handler(hwnd, unchecked((int)msg), wParam, lParam, ref handled);
                if (handled)
                {
                    return res;
                }
            }
            catch
            {
                // Keep WndProc exception-safe
            }

            return DefWindowProcW(hwnd, msg, wParam, lParam);
        };

        var wc = new WNDCLASSEXW
        {
            CbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            LpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            HInstance = _hInstance,
            LpszClassName = _className
        };

        if (RegisterClassExW(ref wc) != 0)
        {
            _classRegistered = true;
            _hwnd = CreateWindowExW(
                dwExStyle: topLevelPopup ? WsExToolWindow : 0,
                lpClassName: _className,
                lpWindowName: namePrefix,
                dwStyle: topLevelPopup ? WsPopup : 0,
                x: 0,
                y: 0,
                nWidth: 0,
                nHeight: 0,
                hWndParent: topLevelPopup ? IntPtr.Zero : HwndMessage,
                hMenu: IntPtr.Zero,
                hInstance: _hInstance,
                lpParam: IntPtr.Zero);
        }
    }

    public IntPtr Handle => _hwnd;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            try { _ = DestroyWindow(_hwnd); } catch { }
            _hwnd = IntPtr.Zero;
        }

        if (_classRegistered)
        {
            try { _ = UnregisterClassW(_className, _hInstance); } catch { }
            _classRegistered = false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint CbSize;
        public uint Style;
        public IntPtr LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public IntPtr HInstance;
        public IntPtr HIcon;
        public IntPtr HCursor;
        public IntPtr HbrBackground;
        public string? LpszMenuName;
        public string LpszClassName;
        public IntPtr HIconSm;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        int dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
