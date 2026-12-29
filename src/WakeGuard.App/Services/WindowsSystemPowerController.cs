using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Executes Win32 Keep Awake holds (<c>SetThreadExecutionState</c>), interactive shutdown block requests
/// via a top-level <see cref="Win32HiddenWindow"/> (<c>ShutdownBlockReasonCreate</c> / <c>WM_QUERYENDSESSION</c>),
/// monitor power-off, and user-approved power actions without WPF dependencies.
/// </summary>
public sealed partial class WindowsSystemPowerController : ISystemPowerController
{
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;
    private const uint EsContinuous = 0x80000000;

    private const int WmQueryEndSession = 0x0011;
    private const int WmSysCommand = 0x0112;
    private const int ScMonitorPower = 0xF170;

    private static readonly IntPtr HwndBroadcast = new(0xFFFF);

    private readonly IProcessRunner _runner;
    private readonly Func<(bool Ok, bool SystemS4, bool HiberFilePresent)>? _hibernateProbe;
    private readonly SystemPowerCapabilities _startupCapabilities;
    private Win32HiddenWindow? _topLevelSink;
    private bool _hasActiveKeepAwakeHold;
    private bool _disposed;

    public WindowsSystemPowerController(IProcessRunner runner)
        : this(runner, hibernateProbe: null)
    {
    }

    internal WindowsSystemPowerController(
        IProcessRunner runner,
        Func<(bool Ok, bool SystemS4, bool HiberFilePresent)>? hibernateProbe)
    {
        _runner = runner;
        _hibernateProbe = hibernateProbe;
        _startupCapabilities = ProbePowerCapabilities(_hibernateProbe);
    }

    public string CurrentExecutionStateSummary { get; private set; } = "ES_CONTINUOUS (None)";
    public bool IsShutdownBlockActive { get; private set; }
    public string? ShutdownBlockReason { get; private set; }

    /// <summary>
    /// Creates the top-level Win32 sink on the Avalonia UI thread at startup so later hold
    /// toggles never need synchronous cross-thread marshaling inside a lock.
    /// </summary>
    public void InitializeOnUiThread()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            EnsureTopLevelSink();
        }
        else
        {
            Dispatcher.UIThread.Post(EnsureTopLevelSink);
        }
    }

    public PowerCommandResult ApplyKeepAwakeHold(
        bool blockSleep,
        bool blockDisplay,
        bool blockInteractiveShutdown,
        string reason)
    {
        uint flags = EsContinuous;
        var names = new List<string> { "ES_CONTINUOUS" };

        if (blockSleep)
        {
            flags |= EsSystemRequired;
            names.Add("ES_SYSTEM_REQUIRED");
        }
        if (blockDisplay)
        {
            flags |= EsDisplayRequired;
            names.Add("ES_DISPLAY_REQUIRED");
        }

        var (prev, lastErr) = InvokeExecutionStateOnConsistentThread(flags);
        var execSucceeded = prev != 0;
        var flagText = string.Join(" | ", names);
        CurrentExecutionStateSummary = flagText;
        _hasActiveKeepAwakeHold = blockSleep || blockDisplay;

        var shutdownCmd = string.Empty;
        if (blockInteractiveShutdown)
        {
            var effectiveReason = string.IsNullOrWhiteSpace(reason)
                ? "WakeGuard Keep Awake is active"
                : reason.Trim();
            var ok = SetShutdownBlock(true, effectiveReason);
            shutdownCmd = ok
                ? $" + ShutdownBlockReasonCreate(\"{effectiveReason}\")"
                : " + ShutdownBlockReasonCreate(pending)";
            IsShutdownBlockActive = ok;
            ShutdownBlockReason = ok ? effectiveReason : null;
        }
        else if (IsShutdownBlockActive)
        {
            _ = SetShutdownBlock(false, null);
            IsShutdownBlockActive = false;
            ShutdownBlockReason = null;
            shutdownCmd = " + ShutdownBlockReasonDestroy()";
        }

        return new PowerCommandResult(
            Succeeded: execSucceeded,
            CommandText: $"SetThreadExecutionState({flagText}){shutdownCmd}",
            ErrorMessage: execSucceeded ? null : $"Win32 error {lastErr}");
    }

    public PowerCommandResult ClearKeepAwakeHold()
    {
        var (prev, _) = InvokeExecutionStateOnConsistentThread(EsContinuous);
        var execSucceeded = prev != 0;
        CurrentExecutionStateSummary = "ES_CONTINUOUS (None)";
        _hasActiveKeepAwakeHold = false;

        var hadShutdownBlock = IsShutdownBlockActive;
        if (hadShutdownBlock)
        {
            _ = SetShutdownBlock(false, null);
            IsShutdownBlockActive = false;
            ShutdownBlockReason = null;
        }

        return new PowerCommandResult(
            Succeeded: execSucceeded,
            CommandText: hadShutdownBlock
                ? "SetThreadExecutionState(ES_CONTINUOUS) + ShutdownBlockReasonDestroy()"
                : "SetThreadExecutionState(ES_CONTINUOUS)");
    }

    public SystemPowerCapabilities GetPowerCapabilities() =>
        _startupCapabilities with { IsHibernateAvailable = IsHibernateAvailable() };

    public bool IsHibernateAvailable()
    {
        if (_hibernateProbe is not null)
        {
            var probe = _hibernateProbe();
            return probe.Ok ? (probe.SystemS4 && probe.HiberFilePresent) : _startupCapabilities.IsHibernateAvailable;
        }

        return TryReadPowerCapabilities(out var caps)
            ? (caps.SystemS4 != 0 && caps.HiberFilePresent != 0)
            : _startupCapabilities.IsHibernateAvailable;
    }

    public bool IsModernStandbyS0ix() => _startupCapabilities.IsModernStandbyS0ix;

    private static SystemPowerCapabilities ProbePowerCapabilities(
        Func<(bool Ok, bool SystemS4, bool HiberFilePresent)>? hibernateProbe = null)
    {
        if (hibernateProbe is not null)
        {
            var probe = hibernateProbe();
            return new SystemPowerCapabilities(
                StandbyMode: StandbyMode.ClassicS3,
                IsModernStandbyS0ix: false,
                SupportsS3: true,
                IsHibernateAvailable: probe.Ok ? (probe.SystemS4 && probe.HiberFilePresent) : true,
                HasLid: false,
                HasBattery: false);
        }

        if (!TryReadPowerCapabilities(out var caps))
        {
            return new SystemPowerCapabilities(
                StandbyMode: StandbyMode.ClassicS3,
                IsModernStandbyS0ix: false,
                SupportsS3: true,
                IsHibernateAvailable: true,
                HasLid: false,
                HasBattery: false);
        }

        var isS0ix = caps.AoAc != 0;
        var supportsS3 = caps.SystemS3 != 0;
        var hibernateAvail = caps.SystemS4 != 0 && caps.HiberFilePresent != 0;
        var hasLid = caps.LidPresent != 0;
        var hasBattery = caps.SystemBatteriesPresent != 0 && caps.BatteriesAreShortTerm == 0;
        var mode = isS0ix
            ? StandbyMode.ModernStandbyS0ix
            : (supportsS3 ? StandbyMode.ClassicS3 : StandbyMode.Unknown);

        return new SystemPowerCapabilities(
            StandbyMode: mode,
            IsModernStandbyS0ix: isS0ix,
            SupportsS3: supportsS3,
            IsHibernateAvailable: hibernateAvail,
            HasLid: hasLid,
            HasBattery: hasBattery,
            AoAcConnectivitySupported: caps.AoAcConnectivitySupported != 0);
    }

    private static (uint PrevState, int Win32Error) InvokeExecutionStateOnConsistentThread(uint flags)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            var prev = SetThreadExecutionState(flags);
            return (prev, prev == 0 ? Marshal.GetLastWin32Error() : 0);
        }

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime)
        {
            try
            {
                var op = Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var prev = SetThreadExecutionState(flags);
                    return (prev, prev == 0 ? Marshal.GetLastWin32Error() : 0);
                });
                if (op.GetTask().Wait(TimeSpan.FromSeconds(2)))
                {
                    return op.GetTask().Result;
                }
            }
            catch
            {
                // Fall through to calling SetThreadExecutionState directly if UI loop is stopping/unavailable
            }
        }

        var directPrev = SetThreadExecutionState(flags);
        return (directPrev, directPrev == 0 ? Marshal.GetLastWin32Error() : 0);
    }

    private static bool TryReadPowerCapabilities(out SYSTEM_POWER_CAPABILITIES caps)
    {
        caps = default;
        try
        {
            return GetPwrCapabilities(out caps);
        }
        catch
        {
            return false;
        }
    }

    public PowerCommandResult TurnOffDisplays()
    {
        var ok = PostMessage(HwndBroadcast, WmSysCommand, new IntPtr(ScMonitorPower), new IntPtr(2));
        return new PowerCommandResult(
            Succeeded: ok,
            CommandText: "PostMessage(HWND_BROADCAST, WM_SYSCOMMAND, SC_MONITORPOWER, 2)",
            ErrorMessage: ok ? null : $"Win32 error {Marshal.GetLastWin32Error()}");
    }

    public PowerCommandResult ExecutePowerAction(PowerCompletionAction action)
    {
        switch (action)
        {
            case PowerCompletionAction.MonitorOnly:
            case PowerCompletionAction.SwitchToAutoSleep:
            case PowerCompletionAction.SwitchToHeuristic:
                return new PowerCommandResult(true, $"Mode switch ({action})");

            case PowerCompletionAction.TurnOffDisplays:
                return TurnOffDisplays();

            case PowerCompletionAction.Sleep:
            {
                var ok = SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false);
                return new PowerCommandResult(
                    ok,
                    "PowrProf!SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false)",
                    ErrorMessage: ok ? null : $"Win32 error {Marshal.GetLastWin32Error()}");
            }

            case PowerCompletionAction.Hibernate:
            {
                if (!IsHibernateAvailable())
                {
                    return new PowerCommandResult(
                        false,
                        "PowrProf!GetPwrCapabilities(HiberFilePresent == false)",
                        ErrorMessage: "Hibernate is disabled in Windows (hiberfil.sys is unavailable). Enable via 'powercfg /h on' or use Sleep.");
                }
                var ok = SetSuspendState(hibernate: true, forceCritical: false, disableWakeEvent: false);
                return new PowerCommandResult(
                    ok,
                    "PowrProf!SetSuspendState(hibernate: true, forceCritical: false, disableWakeEvent: false)",
                    ErrorMessage: ok ? null : $"Win32 error {Marshal.GetLastWin32Error()}");
            }

            case PowerCompletionAction.LockPc:
            {
                var ok = LockWorkStation();
                return new PowerCommandResult(
                    ok,
                    "user32!LockWorkStation()",
                    ErrorMessage: ok ? null : $"Win32 error {Marshal.GetLastWin32Error()}");
            }

            case PowerCompletionAction.LogOff:
            {
                var ok = ExitWindowsEx(0, 0);
                return new PowerCommandResult(
                    ok,
                    "user32!ExitWindowsEx(EWX_LOGOFF, 0)",
                    ErrorMessage: ok ? null : $"Win32 error {Marshal.GetLastWin32Error()}");
            }

            case PowerCompletionAction.ShutDown:
            {
                var res = _runner.RunAsync(new ProcessCommand("shutdown.exe", ["/s", "/t", "0"])).GetAwaiter().GetResult();
                return new PowerCommandResult(
                    res.IsSuccess,
                    "shutdown.exe /s /t 0",
                    res.ExitCode,
                    res.IsSuccess ? null : res.StandardError.Trim());
            }

            case PowerCompletionAction.Restart:
            {
                var res = _runner.RunAsync(new ProcessCommand("shutdown.exe", ["/r", "/t", "0"])).GetAwaiter().GetResult();
                return new PowerCommandResult(
                    res.IsSuccess,
                    "shutdown.exe /r /t 0",
                    res.ExitCode,
                    res.IsSuccess ? null : res.StandardError.Trim());
            }

            default:
                return new PowerCommandResult(false, action.ToString(), ErrorMessage: "Unsupported power action.");
        }
    }

    public async Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default)
    {
        var cmd = new ProcessCommand("powercfg", ["/setactive", schemeGuid.ToString("D")]);
        var res = await _runner.RunAsync(cmd, ct).ConfigureAwait(false);
        return new PowerCommandResult(
            res.IsSuccess,
            $"powercfg /setactive {schemeGuid:D}",
            res.ExitCode,
            res.IsSuccess ? null : res.StandardError.Trim());
    }

    private bool SetShutdownBlock(bool enable, string? reason)
    {
        var sink = _topLevelSink;
        if (sink is not null && sink.Handle != IntPtr.Zero)
        {
            return enable
                ? ShutdownBlockReasonCreate(sink.Handle, reason ?? "WakeGuard Keep Awake is active")
                : ShutdownBlockReasonDestroy(sink.Handle);
        }

        // Async post onto UI thread rather than blocking Dispatch.Invoke inside coordinator lock
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            EnsureTopLevelSink();
            if (_topLevelSink is { Handle: var h } && h != IntPtr.Zero)
            {
                _ = enable
                    ? ShutdownBlockReasonCreate(h, reason ?? "WakeGuard Keep Awake is active")
                    : ShutdownBlockReasonDestroy(h);
            }
        });
        return enable;
    }

    private void EnsureTopLevelSink()
    {
        if (_topLevelSink is not null || _disposed)
        {
            return;
        }

        _topLevelSink = new Win32HiddenWindow("WakeGuardShutdownGuardWindow", topLevelPopup: true, WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmQueryEndSession && IsShutdownBlockActive)
        {
            handled = true;
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hasActiveKeepAwakeHold || IsShutdownBlockActive)
        {
            try { ClearKeepAwakeHold(); } catch { }
        }

        var sink = _topLevelSink;
        _topLevelSink = null;
        if (sink is not null)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                try { sink.Dispose(); } catch { }
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    try { sink.Dispose(); } catch { }
                });
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_CAPABILITIES
    {
        public byte PowerButtonPresent;
        public byte SleepButtonPresent;
        public byte LidPresent;
        public byte SystemS1;
        public byte SystemS2;
        public byte SystemS3;
        public byte SystemS4;
        public byte SystemS5;
        public byte HiberFilePresent;
        public byte FullWake;
        public byte VideoDimPresent;
        public byte ApmPresent;
        public byte UpsPresent;
        public byte ThermalControl;
        public byte ProcessorThrottle;
        public byte ProcessorMinThrottle;
        public byte ProcessorMaxThrottle;
        public byte FastSystemS4;
        public byte Hiberboot;
        public byte WakeAlarmPresent;
        public byte AoAc;
        public byte DiskSpinDown;
        public byte HiberFileType;
        public byte AoAcConnectivitySupported;
        public byte Spare3_0;
        public byte Spare3_1;
        public byte Spare3_2;
        public byte Spare3_3;
        public byte Spare3_4;
        public byte Spare3_5;
        public byte SystemBatteriesPresent;
        public byte BatteriesAreShortTerm;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 24)]
        public byte[]? BatteryScale;
        public int AcOnLineWake;
        public int SoftLidWake;
        public int RtcWake;
        public int MinDeviceWakeState;
        public int DefaultLowLatencyWake;
    }

    [DllImport("PowrProf.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPwrCapabilities(out SYSTEM_POWER_CAPABILITIES lpSystemPowerCapabilities);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint SetThreadExecutionState(uint esFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr hWnd, string pwszReason);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShutdownBlockReasonDestroy(IntPtr hWnd);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [LibraryImport("PowrProf.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetSuspendState(
        [MarshalAs(UnmanagedType.Bool)] bool hibernate,
        [MarshalAs(UnmanagedType.Bool)] bool forceCritical,
        [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LockWorkStation();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ExitWindowsEx(uint uFlags, uint dwReason);
}
