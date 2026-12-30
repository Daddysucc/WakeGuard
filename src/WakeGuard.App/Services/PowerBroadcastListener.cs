using System.Runtime.InteropServices;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;

namespace WakeGuard.App.Services;

/// <summary>
/// Listens for <c>WM_POWERBROADCAST</c> (<c>GUID_ACTIVE_POWERSCHEME</c>,
/// <c>GUID_CONSOLE_DISPLAY_STATE</c>, S3/WoL suspend/resume) and Windows session-ending
/// events (<c>WM_QUERYENDSESSION</c> / <c>WM_ENDSESSION</c>) cleanly even when started minimized in tray.
/// </summary>
public sealed partial class PowerBroadcastListener : IDisposable
{
    private const uint DeviceNotifyWindowHandle = 0x00000000;
    private const int WmQueryEndSession = 0x0011;
    private const int WmEndSession = 0x0016;

    private Win32HiddenWindow? _window;
    private IntPtr _displayNotifyHandle;
    private IntPtr _schemeNotifyHandle;
    private IntPtr _lidNotifyHandle;
    private IntPtr _suspendResumeNotifyHandle;
    private bool _disposed;
    private int _lidClosedState = -1; // -1 = unknown (null), 0 = open (false), 1 = closed (true)

    public DisplayState CurrentDisplayState { get; private set; } = DisplayState.On;
    public bool? IsLidClosed => Volatile.Read(ref _lidClosedState) switch
    {
        0 => false,
        1 => true,
        _ => null
    };
    public DateTimeOffset? LastResumeUtc { get; private set; }

    public event EventHandler<DisplayState>? DisplayStateChanged;
    public event EventHandler<bool>? LidStateChanged;
    public event EventHandler<Guid>? ActivePowerSchemeChanged;
    public event EventHandler<DateTimeOffset>? SystemResumed;
    public event EventHandler? SystemSuspending;
    public event EventHandler? QueryEndSession;
    public event EventHandler? SessionEnding;

    public void Start()
    {
        if (_window is not null || _disposed)
        {
            return;
        }

        // Top-level popup sink receives both WM_POWERBROADCAST and WM_QUERYENDSESSION/WM_ENDSESSION cleanly even when tray-hidden.
        _window = new Win32HiddenWindow("WakeGuardPowerBroadcastSink", topLevelPopup: true, WndProc);

        if (_window.Handle != IntPtr.Zero)
        {
            var displayGuid = PowerBroadcastConstants.GuidConsoleDisplayState;
            _displayNotifyHandle = RegisterPowerSettingNotification(_window.Handle, in displayGuid, DeviceNotifyWindowHandle);

            var schemeGuid = PowerBroadcastConstants.GuidActivePowerScheme;
            _schemeNotifyHandle = RegisterPowerSettingNotification(_window.Handle, in schemeGuid, DeviceNotifyWindowHandle);

            var lidGuid = PowerBroadcastConstants.GuidLidSwitchStateChange;
            _lidNotifyHandle = RegisterPowerSettingNotification(_window.Handle, in lidGuid, DeviceNotifyWindowHandle);

            _suspendResumeNotifyHandle = RegisterSuspendResumeNotification(_window.Handle, DeviceNotifyWindowHandle);
        }
    }

    internal IntPtr ProcessMessageForTest(int msg, IntPtr wParam, IntPtr lParam)
    {
        var handled = false;
        return WndProc(IntPtr.Zero, msg, wParam, lParam, ref handled);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmQueryEndSession)
        {
            // Shutdown may still be cancelled (or Restart Manager may just be probing).
            // Never trigger app exit here; wait for confirmed WM_ENDSESSION (wParam != 0).
            QueryEndSession?.Invoke(this, EventArgs.Empty);
            return IntPtr.Zero;
        }

        if (msg == WmEndSession && wParam != IntPtr.Zero)
        {
            SessionEnding?.Invoke(this, EventArgs.Empty);
            return IntPtr.Zero;
        }

        if (msg != PowerBroadcastConstants.WmPowerBroadcast)
        {
            return IntPtr.Zero;
        }

        try
        {
            var eventType = wParam.ToInt32();
            switch (eventType)
            {
                case PowerBroadcastConstants.PbtApmSuspend:
                    SystemSuspending?.Invoke(this, EventArgs.Empty);
                    break;

                case PowerBroadcastConstants.PbtApmResumeAutomatic:
                case PowerBroadcastConstants.PbtApmResumeSuspend:
                {
                    var now = DateTimeOffset.UtcNow;
                    if (!LastResumeUtc.HasValue || now - LastResumeUtc.Value >= TimeSpan.FromSeconds(2))
                    {
                        LastResumeUtc = now;
                        SystemResumed?.Invoke(this, now);
                    }
                    break;
                }

                case PowerBroadcastConstants.PbtPowerSettingChange when lParam != IntPtr.Zero:
                    HandlePowerSettingChange(lParam);
                    break;
            }
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("PowerBroadcastListener.WndProc", ex);
        }

        return IntPtr.Zero;
    }

    private void HandlePowerSettingChange(IntPtr lParam)
    {
        var header = Marshal.PtrToStructure<PowerBroadcastSettingHeader>(lParam);
        var dataPtr = IntPtr.Add(lParam, Marshal.SizeOf<PowerBroadcastSettingHeader>());

        if (header.PowerSetting == PowerBroadcastConstants.GuidConsoleDisplayState && header.DataLength >= 4)
        {
            var rawVal = Marshal.ReadInt32(dataPtr);
            var state = rawVal switch
            {
                0 => DisplayState.Off,
                1 => DisplayState.On,
                2 => DisplayState.Dimmed,
                _ => DisplayState.On
            };
            if (CurrentDisplayState != state)
            {
                CurrentDisplayState = state;
                DisplayStateChanged?.Invoke(this, state);
            }
        }
        else if (header.PowerSetting == PowerBroadcastConstants.GuidActivePowerScheme && header.DataLength >= 16)
        {
            var schemeGuid = Marshal.PtrToStructure<Guid>(dataPtr);
            ActivePowerSchemeChanged?.Invoke(this, schemeGuid);
        }
        else if (header.PowerSetting == PowerBroadcastConstants.GuidLidSwitchStateChange && header.DataLength >= 4)
        {
            var lidOpen = Marshal.ReadInt32(dataPtr) != 0;
            var closed = !lidOpen;
            var next = closed ? 1 : 0;
            if (Interlocked.Exchange(ref _lidClosedState, next) != next)
            {
                LidStateChanged?.Invoke(this, closed);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_displayNotifyHandle != IntPtr.Zero)
        {
            UnregisterPowerSettingNotification(_displayNotifyHandle);
            _displayNotifyHandle = IntPtr.Zero;
        }

        if (_schemeNotifyHandle != IntPtr.Zero)
        {
            UnregisterPowerSettingNotification(_schemeNotifyHandle);
            _schemeNotifyHandle = IntPtr.Zero;
        }

        if (_lidNotifyHandle != IntPtr.Zero)
        {
            UnregisterPowerSettingNotification(_lidNotifyHandle);
            _lidNotifyHandle = IntPtr.Zero;
        }

        if (_suspendResumeNotifyHandle != IntPtr.Zero)
        {
            UnregisterSuspendResumeNotification(_suspendResumeNotifyHandle);
            _suspendResumeNotifyHandle = IntPtr.Zero;
        }

        _window?.Dispose();
        _window = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerBroadcastSettingHeader
    {
        public Guid PowerSetting;
        public uint DataLength;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr RegisterPowerSettingNotification(
        IntPtr hRecipient,
        in Guid powerSettingGuid,
        uint flags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterPowerSettingNotification(IntPtr handle);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr RegisterSuspendResumeNotification(
        IntPtr hRecipient,
        uint flags);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterSuspendResumeNotification(IntPtr handle);
}
