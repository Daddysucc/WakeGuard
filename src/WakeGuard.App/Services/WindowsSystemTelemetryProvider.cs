using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Read-only Windows telemetry sampler providing CPU load, per-adapter network KB/s,
/// battery status, hook-free keyboard/mouse idle with jitter filtering, XInput controller activity,
/// WASAPI audible media detection, and fullscreen / presentation state.
/// </summary>
public sealed partial class WindowsSystemTelemetryProvider : ISystemTelemetryProvider, IDisposable
{
    private const int VkLButton = 0x01;
    private const int VkRButton = 0x02;
    private const int VkMButton = 0x04;
    private const int ErrorSuccess = 0;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int DwmwaCloaked = 14;

    private static readonly HashSet<string> ShellWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "ImmersiveLauncher",
        "ImmersiveSwitchList",
        "MultitaskingViewFrame",
        "ForegroundStaging",
        "ApplicationManager_DesktopShellWindow",
        "XamlExplorerHostIslandWindow",
        "Windows.UI.Core.CoreWindow"
    };

    private readonly IAudioSessionProvider _audioProvider;
    private readonly IGameDetectionProvider _gameDetectionProvider;
    private readonly IRemoteSessionProvider _remoteSessionProvider;
    private readonly IWebcamUsageProvider _webcamProvider;
    private readonly IMediaTransportProvider _mediaTransportProvider;
    private readonly ISystemHoldProvider _systemHoldProvider;
    private readonly IHumanPresenceProvider _humanPresenceProvider;
    private readonly Func<DisplayState>? _displayStateProvider;
    private readonly Func<bool?>? _lidClosedProvider;
    private int _resetBaselinesRequested;

    private ulong _prevIdleTime;
    private ulong _prevKernelTime;
    private ulong _prevUserTime;
    private bool _hasCpuBaseline;

    private DateTimeOffset _prevNetSampleUtc;
    private Dictionary<string, long> _prevAdapterBytes = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasNetBaseline;

    private bool _hasCursorBaseline;
    private int _anchorCursorX;
    private int _anchorCursorY;
    private int _prevRawCursorX;
    private int _prevRawCursorY;
    private uint _prevRawTickCount;
    private DateTimeOffset _lastMouseActivityUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastKeyboardActivityUtc = DateTimeOffset.UtcNow;
    private readonly InputIdleFilter.XInputActivityTracker _xInputTracker = new();
    private bool _useFallbackXInputDll;
    private bool _xInputUnavailable;
    // Asking an empty controller slot is far slower than reading a connected one, so empty slots are re-checked less often
    private static readonly TimeSpan EmptyXInputSlotRecheck = TimeSpan.FromSeconds(3);
    private readonly DateTimeOffset[] _xInputSlotNextProbeUtc = new DateTimeOffset[4];

    // Slow sources (WASAPI/COM audio, webcam registry scan, PDH counters, process enumeration) are refreshed
    // off the 1-second tick. If one of those OS calls stalls, the tick keeps using its last values instead of
    // blocking with it, so live readouts and sleep decisions never freeze behind a wedged Windows component.
    private sealed record AudioCache(
        IReadOnlyList<string> PlayingApps,
        double MaxPeak,
        IReadOnlyList<string> MicApps,
        IReadOnlyList<string> WebcamApps,
        bool IsBluetoothAudioActive,
        bool IsBluetoothHeadsetConnected,
        MediaTransportSnapshot MediaTransport,
        HumanPresenceSnapshot HumanPresence);

    private readonly BackgroundRefresher _audioRefresher = new("Audio/mic/webcam");
    private readonly BackgroundRefresher _resourceRefresher = new("GPU/disk counters");
    private readonly BackgroundRefresher _topCpuRefresher = new("Top CPU process");
    private readonly BackgroundRefresher _streamingRefresher = new("Streaming hosts");
    private readonly BackgroundRefresher _topIoRefresher = new("Top I/O process");
    // Shared by the top-app and wakelock-owner samplers: which apps' reads and writes can't be disk
    private readonly IoAttribution _ioAttribution = new();
    private readonly TopIoProcessSampler _topIoSampler;
    private DateTimeOffset _lastTopIoSampleUtc = DateTimeOffset.MinValue;
    private Dictionary<string, (long Sent, long Received)> _prevAdapterSplit = new(StringComparer.OrdinalIgnoreCase);
    private double _lastUploadKBps;
    private double _lastDownloadKBps;
    private readonly StreamingHostSampler _streamingSampler = new();
    private DateTimeOffset _lastStreamingSampleUtc = DateTimeOffset.MinValue;

    private DateTimeOffset _lastAudioSampleUtc = DateTimeOffset.MinValue;
    private volatile AudioCache _audioCache = new([], 0, [], [], false, false, MediaTransportSnapshot.Empty, HumanPresenceSnapshot.Unavailable);

    private static readonly TimeSpan ResourceInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TopCpuInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LiveTopCpuInterval = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan TopIoInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LiveTopIoInterval = TimeSpan.FromSeconds(10);
    // Readings further apart than this (the PC was quiet or asleep in between) start afresh
    private static readonly TimeSpan TopCpuStaleAfter = TimeSpan.FromSeconds(90);
    // 4% of one core: the old 250 ms over a 6 s window
    private const double TopCpuMinMsPerSecond = 40.0;
    private static readonly TimeSpan LiveResourceInterval = TimeSpan.FromSeconds(3);
    private volatile bool _liveUiActive;
    private volatile bool _preSleepStepUpActive;
    private DateTimeOffset _lastResourceSampleUtc = DateTimeOffset.MinValue;
    private long _lastResourceCompletedUtcTicks = DateTimeOffset.MinValue.Ticks;
    private double _cachedGpuPercent;
    private double _cachedGpu3DPercent;
    private double _cachedGpuComputePercent;
    private double _cachedGpuVideoDecodePercent;
    private double _cachedGpuVideoEncodePercent;
    private string? _cachedTopGpuProcessName;
    private volatile bool _cachedGpuAvailable;
    private double _cachedDiskMBps;
    private volatile bool _cachedDiskAvailable;
    private volatile SafeIoHoldSnapshot _cachedSafeIoHold = SafeIoHoldSnapshot.Empty;
    private int _cachedHasExternalMonitorState = -1;
    private int _hasSampledDisplayTopology;
    private int _lastObservedDisplayState = (int)DisplayState.On;
    private long _lastDisplayWakeUtcTicks = DateTimeOffset.MinValue.Ticks;
    private static readonly TimeSpan DisplayWakeTopologySettle = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PdhFailureBackoff = TimeSpan.FromMinutes(5);
    private const int PdhMaxConsecutiveFailures = 3;
    private int _pdhDiskFailureCount;
    private DateTimeOffset _pdhDiskRetryAfterUtc = DateTimeOffset.MinValue;
    private int _pdhGpuFailureCount;
    private DateTimeOffset _pdhGpuRetryAfterUtc = DateTimeOffset.MinValue;
    private int _pdhThermalFailureCount;
    private DateTimeOffset _pdhThermalRetryAfterUtc = DateTimeOffset.MinValue;
    private long _pdhThermalRetryAfterUtcTicks = DateTimeOffset.MinValue.Ticks;
    private volatile IReadOnlyList<string> _lastGoodRunningProcessNames = [];
    private DateTimeOffset _lastTopCpuSampleUtc = DateTimeOffset.MinValue;
    private IReadOnlyDictionary<int, ProcessCounters> _prevProcCpuMs = new Dictionary<int, ProcessCounters>();
    private string? _cachedTopCpuProcessName;
    private readonly RequestOwnerActivitySampler _requestOwnerSampler;
    private readonly InputIdleFilter.PhysicalKeyTransitionTracker _physicalKeyTracker = new();

    private IntPtr _pdhDiskQuery = IntPtr.Zero;
    private IntPtr _pdhDiskCounter = IntPtr.Zero;
    private bool _pdhDiskInitialized;
    private bool _pdhDiskHasBaseline;

    private IntPtr _pdhGpuQuery = IntPtr.Zero;
    private IntPtr _pdhGpuCounter = IntPtr.Zero;
    private IntPtr _pdhGpuStagingQuery = IntPtr.Zero;
    private IntPtr _pdhGpuStagingCounter = IntPtr.Zero;
    private DateTimeOffset _lastGpuQueryRefreshUtc = DateTimeOffset.MinValue;
    private bool _pdhGpuHasBaseline;
    private IntPtr _pdhThermalQuery = IntPtr.Zero;
    private IntPtr _pdhThermalCounter = IntPtr.Zero;
    private bool _pdhThermalInitialized;
    private int _shouldProbeThermal;
    private long _lastThermalSampleUtcTicks = DateTimeOffset.MinValue.Ticks;
    private long _cachedThermalBits = BitConverter.DoubleToInt64Bits(double.NaN);
    private bool _disposed;

    public WindowsSystemTelemetryProvider(
        IAudioSessionProvider audioProvider,
        IGameDetectionProvider? gameDetectionProvider = null,
        IRemoteSessionProvider? remoteSessionProvider = null,
        IWebcamUsageProvider? webcamProvider = null,
        Func<DisplayState>? displayStateProvider = null,
        IMediaTransportProvider? mediaTransportProvider = null,
        ISystemHoldProvider? systemHoldProvider = null,
        IHumanPresenceProvider? humanPresenceProvider = null,
        Func<bool?>? lidClosedProvider = null)
    {
        _topIoSampler = new TopIoProcessSampler(_ioAttribution);
        _requestOwnerSampler = new RequestOwnerActivitySampler(_ioAttribution);
        _audioProvider = audioProvider;
        _gameDetectionProvider = gameDetectionProvider ?? new WindowsGameDetectionProvider();
        _remoteSessionProvider = remoteSessionProvider ?? new WindowsRemoteSessionProvider();
        _webcamProvider = webcamProvider ?? new WindowsWebcamUsageProvider();
        _displayStateProvider = displayStateProvider;
        _mediaTransportProvider = mediaTransportProvider ?? new WindowsGsmtcMediaProvider();
        _systemHoldProvider = systemHoldProvider ?? new WindowsSystemHoldProvider();
        _humanPresenceProvider = humanPresenceProvider ?? new WindowsHumanPresenceSensorProvider();
        _lidClosedProvider = lidClosedProvider;
    }

    /// <summary>Whether a WakeGuard window is showing live readouts, which want the GPU and disk read more often.</summary>
    public bool LiveUiActive
    {
        get => _liveUiActive;
        set => _liveUiActive = value;
    }

    /// <summary>Whether WakeGuard is inside the pre-sleep step-up window and wants faster resource refresh even in tray.</summary>
    public bool PreSleepStepUpActive
    {
        get => _preSleepStepUpActive;
        set => _preSleepStepUpActive = value;
    }

    public void NotifySystemResumed()
    {
        Interlocked.Exchange(ref _resetBaselinesRequested, 1);
    }

    public SystemTelemetrySnapshot Sample(
        int mouseJitterTolerancePx,
        bool pollXInput,
        bool includeProcesses,
        bool pollAudioPlayback,
        bool pollFullscreen,
        bool pollSystemResources,
        IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
        ActivePowerPlanInfo? activePlan,
        bool pollGameDetection = false,
        GameFilterLists? gameFilters = null,
        int gameAltTabGraceSeconds = 75,
        bool pollRemoteSession = false)
    {
        if (Interlocked.Exchange(ref _resetBaselinesRequested, 0) == 1)
        {
            _hasCpuBaseline = false;
            _hasNetBaseline = false;
            _hasCursorBaseline = false;
            _prevAdapterBytes.Clear();
            _prevAdapterSplit = new(StringComparer.OrdinalIgnoreCase);
            _prevProcCpuMs = new Dictionary<int, ProcessCounters>(); // replaced, not cleared: a background top-CPU sample may be reading it
            _cachedTopCpuProcessName = null;
            _lastTopCpuSampleUtc = DateTimeOffset.MinValue;
            _pdhDiskHasBaseline = false;
            _pdhGpuHasBaseline = false;
            _cachedDiskMBps = 0;
            _cachedGpuPercent = 0;
            _cachedGpu3DPercent = 0;
            _cachedGpuComputePercent = 0;
            _cachedGpuVideoDecodePercent = 0;
            _cachedGpuVideoEncodePercent = 0;
            _cachedTopGpuProcessName = null;
            _cachedSafeIoHold = SafeIoHoldSnapshot.Empty;
            _lastUploadKBps = 0;
            _lastDownloadKBps = 0;
            Volatile.Write(ref _lastResourceCompletedUtcTicks, DateTimeOffset.MinValue.Ticks);
            Volatile.Write(ref _hasSampledDisplayTopology, 0);
            WriteCachedHasExternalMonitor(null);
            _lastResourceSampleUtc = DateTimeOffset.MinValue;
            _xInputTracker.Reset();
            Array.Clear(_xInputSlotNextProbeUtc);
        }

        var nowUtc = DateTimeOffset.UtcNow;
        var cpu = SampleCpuPercent();
        var (totalNetKBps, perAdapterKBps) = SampleNetworkKBps(nowUtc);
        var (hasBattery, isOnBattery, batteryPct) = SampleBattery();

        var (rawIdle, keyboardIdle, mouseIdle, cx, cy, deltaPx, ignoredJitter) =
            SampleInputAndJitter(nowUtc, Math.Clamp(mouseJitterTolerancePx, 0, 50));

        var (hasController, controllerIdle) = pollXInput
            ? SampleXInput(nowUtc)
            : (false, TimeSpan.MaxValue);

        IReadOnlySet<string> runningProcs = includeProcesses
            ? new HashSet<string>(GetRunningProcessNames(), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<string> audioApps = [];
        double maxPeak = 0;
        IReadOnlyList<string> micApps = [];
        IReadOnlyList<string> webcamApps = [];
        var isBluetoothAudio = false;
        var isBluetoothHeadsetConnected = false;
        MediaTransportSnapshot? mediaTransport = null;
        HumanPresenceSnapshot? humanPresence = null;
        if (pollAudioPlayback)
        {
            if (nowUtc - _lastAudioSampleUtc >= TimeSpan.FromSeconds(2)
                && _audioRefresher.TryStart(() =>
                {
                    var (playing, peak, mics, btActive) = SampleAudibleAudioAndMicApps();
                    var btConnected = btActive || _audioProvider.HasConnectedBluetoothAudioEndpoint();
                    var media = _mediaTransportProvider.Sample(nowUtc);
                    var hpd = _humanPresenceProvider.Sample(nowUtc);
                    _audioCache = new AudioCache(playing, peak, mics, _webcamProvider.GetActiveWebcamApps(), btActive, btConnected, media, hpd);
                }))
            {
                _lastAudioSampleUtc = nowUtc;
            }

            var audio = _audioCache;
            audioApps = audio.PlayingApps;
            maxPeak = audio.MaxPeak;
            micApps = audio.MicApps;
            webcamApps = audio.WebcamApps;
            isBluetoothAudio = audio.IsBluetoothAudioActive;
            isBluetoothHeadsetConnected = audio.IsBluetoothHeadsetConnected;
            mediaTransport = audio.MediaTransport;
            humanPresence = audio.HumanPresence;
        }

        var (isFullscreen, fullscreenApp, foregroundApp, qunsText, isSessionLocked) = pollFullscreen
            ? SampleFullscreenState()
            : (false, null, null, "Not Polled", false);

        var displayPowerState = _displayStateProvider?.Invoke() ?? DisplayState.On;
        var prevDisplayState = (DisplayState)Interlocked.Exchange(ref _lastObservedDisplayState, (int)displayPowerState);
        if (prevDisplayState != DisplayState.On && displayPowerState == DisplayState.On)
        {
            Volatile.Write(ref _lastDisplayWakeUtcTicks, nowUtc.Ticks);
        }

        double gpuPct = _cachedGpuPercent;
        double gpu3DPct = _cachedGpu3DPercent;
        double gpuComputePct = _cachedGpuComputePercent;
        double gpuVideoDecodePct = _cachedGpuVideoDecodePercent;
        double gpuVideoEncodePct = _cachedGpuVideoEncodePercent;
        string? topGpuProc = _cachedTopGpuProcessName;
        bool gpuAvail = _cachedGpuAvailable;
        double diskMBps = _cachedDiskMBps;
        bool diskAvail = _cachedDiskAvailable;
        string? topCpuProc = _cachedTopCpuProcessName;
        SafeIoHoldSnapshot safeIoHold = _cachedSafeIoHold;

        if (pollSystemResources)
        {
            // Both counters are averages over the time since they were last read, so reading them less often loses only
            // promptness: every 30 s, or every 3 s while a window shows them live or sleep is imminent
            var fastPoll = _liveUiActive || _preSleepStepUpActive;
            var resourceInterval = fastPoll ? LiveResourceInterval : ResourceInterval;
            if (nowUtc - _lastResourceSampleUtc >= resourceInterval
                && _resourceRefresher.TryStart(() => SampleSystemResources(nowUtc)))
            {
                _lastResourceSampleUtc = nowUtc;
            }
            // CPU time used since the last reading, so a longer interval still covers all of it
            if (cpu >= 8.0 && nowUtc - _lastTopCpuSampleUtc >= (fastPoll ? LiveTopCpuInterval : TopCpuInterval))
            {
                var previousSampleUtc = _lastTopCpuSampleUtc;
                if (_topCpuRefresher.TryStart(() =>
                        _cachedTopCpuProcessName = SampleTopCpuProcessName(nowUtc, previousSampleUtc)))
                {
                    _lastTopCpuSampleUtc = nowUtc;
                }
            }
            else if (cpu < 5.0)
            {
                _cachedTopCpuProcessName = null;
            }
            gpuPct = _cachedGpuPercent;
            gpu3DPct = _cachedGpu3DPercent;
            gpuComputePct = _cachedGpuComputePercent;
            gpuVideoDecodePct = _cachedGpuVideoDecodePercent;
            gpuVideoEncodePct = _cachedGpuVideoEncodePercent;
            topGpuProc = _cachedTopGpuProcessName;
            gpuAvail = _cachedGpuAvailable;
            diskMBps = _cachedDiskMBps;
            diskAvail = _cachedDiskAvailable;
            topCpuProc = _cachedTopCpuProcessName;
            safeIoHold = _cachedSafeIoHold;

            // Which app is moving the data, while disk or network is busy (downloads, uploads, sync, backups)
            if (totalNetKBps >= 100.0 || diskMBps >= 1.0)
            {
                // Bytes moved since the last reading, so a longer interval still covers all of it
                if (nowUtc - _lastTopIoSampleUtc >= (fastPoll ? LiveTopIoInterval : TopIoInterval)
                    && _topIoRefresher.TryStart(() => _topIoSampler.Sample(nowUtc)))
                {
                    _lastTopIoSampleUtc = nowUtc;
                }
            }
            else if (totalNetKBps < 50.0 && diskMBps < 0.5)
            {
                _topIoSampler.Clear();
            }
        }

        var extList = activeExternalRequests ?? [];
        var callerNames = extList
            .Select(r => r.CallerName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        IReadOnlyDictionary<string, RequestOwnerActivity>? requestOwnerActivity = null;
        if (pollSystemResources)
        {
            try
            {
                requestOwnerActivity = _requestOwnerSampler.Sample(extList, nowUtc);
            }
            catch
            {
                // Per-process attribution is best effort; the evaluator falls back to whole-system signals
            }
        }

        var minInputIdle = keyboardIdle < mouseIdle ? keyboardIdle : mouseIdle;
        if (hasController && controllerIdle < minInputIdle)
        {
            minInputIdle = controllerIdle;
        }

        GameDetectionSnapshot? gameDetection = pollGameDetection
            ? _gameDetectionProvider.Sample(gameFilters ?? new GameFilterLists(), minInputIdle, gameAltTabGraceSeconds, nowUtc)
            : null;
        RemoteSessionSnapshot? remoteSession = null;
        if (pollRemoteSession)
        {
            // Remote streaming hosts run all the time; a background sample measures whether one is actually streaming
            // Once a minute, reading only the hosts already found (see StreamingHostSampler)
            if (nowUtc - _lastStreamingSampleUtc >= StreamingHostSampler.SampleEvery
                && _streamingRefresher.TryStart(() => _streamingSampler.Sample(nowUtc)))
            {
                _lastStreamingSampleUtc = nowUtc;
            }
            remoteSession = _remoteSessionProvider.Sample() with { StreamingHost = _streamingSampler.ActiveHost };
        }

        var lidClosed = _lidClosedProvider?.Invoke();
        var shouldProbeThermal = hasBattery && isOnBattery && lidClosed == true;
        Volatile.Write(ref _shouldProbeThermal, shouldProbeThermal ? 1 : 0);
        double? thermalCelsius;
        if (!shouldProbeThermal)
        {
            WriteCachedThermalCelsius(null);
            thermalCelsius = null;
        }
        else
        {
            var lastThermalTicks = Volatile.Read(ref _lastThermalSampleUtcTicks);
            var retryAfterTicks = Volatile.Read(ref _pdhThermalRetryAfterUtcTicks);
            if (ShouldTriggerThermalResourceRefresh(lastThermalTicks, retryAfterTicks, nowUtc, ResourceInterval)
                && _resourceRefresher.TryStart(() => SampleSystemResources(nowUtc)))
            {
                _lastResourceSampleUtc = nowUtc;
            }
            thermalCelsius = ReadCachedThermalCelsius();
        }

        var topIo = _topIoSampler.Result;
        return new SystemTelemetrySnapshot(
            SampledUtc: nowUtc,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: totalNetKBps,
            AdapterNetworkKBps: perAdapterKBps,
            HasBattery: hasBattery,
            IsOnBattery: isOnBattery,
            BatteryPercent: batteryPct,
            RunningProcessNames: runningProcs,
            RawLastInputIdle: rawIdle,
            KeyboardIdle: keyboardIdle,
            MouseIdle: mouseIdle,
            ControllerIdle: controllerIdle,
            HasConnectedController: hasController,
            CursorX: cx,
            CursorY: cy,
            LastCursorDeltaPx: deltaPx,
            LastMouseMoveIgnoredAsJitter: ignoredJitter,
            ActiveAudioPlaybackApps: audioApps,
            MaxAudioPeakLevel: maxPeak,
            IsFullscreenAppActive: isFullscreen,
            FullscreenAppName: fullscreenApp,
            UserNotificationStateText: qunsText,
            HasActiveExternalBlockingRequests: callerNames.Count > 0,
            ActiveExternalRequestCallers: callerNames,
            ActivePowerPlanGuid: activePlan?.SchemeGuid,
            ActivePowerPlanName: activePlan?.SchemeName ?? "Unknown",
            GpuUsagePercent: gpuPct,
            IsGpuTelemetryAvailable: gpuAvail,
            DiskIoMBps: diskMBps,
            IsDiskTelemetryAvailable: diskAvail,
            ExternalRequests: extList,
            GameDetection: gameDetection,
            RemoteSession: remoteSession,
            ActiveMicCaptureApps: micApps,
            ActivePowerPlanSleepTimeoutSeconds: activePlan is { } p ? (int)p.SleepTimeoutSeconds : null,
            ActivePowerPlanDisplayTimeoutSeconds: activePlan is { } pd ? (int)pd.DisplayTimeoutSeconds : null,
            TopCpuProcessName: topCpuProc,
            ActiveWebcamApps: webcamApps,
            IsSessionLocked: isSessionLocked,
            GpuVideoDecodePercent: gpuVideoDecodePct,
            ForegroundAppName: foregroundApp,
            DisplayPowerState: displayPowerState,
            RequestOwnerActivity: requestOwnerActivity,
            TopNetworkProcessName: pollSystemResources ? topIo.TopNetworkName : null,
            TopNetworkKBps: pollSystemResources ? topIo.TopNetworkKBps : 0,
            TopDiskProcessName: pollSystemResources ? topIo.TopDiskName : null,
            TopDiskKBps: pollSystemResources ? topIo.TopDiskKBps : 0,
            NetworkUploadKBps: _lastUploadKBps,
            NetworkDownloadKBps: _lastDownloadKBps,
            HasExternalMonitor: pollSystemResources || pollFullscreen ? EnsureDisplayTopologyInitialized() : ReadCachedHasExternalMonitor(),
            Gpu3DPercent: gpu3DPct,
            GpuComputePercent: gpuComputePct,
            GpuVideoEncodePercent: gpuVideoEncodePct,
            TopGpuProcessName: topGpuProc,
            MediaTransport: mediaTransport,
            HasOtherActiveUserSession: remoteSession?.HasOtherActiveUserSession ?? false,
            OtherActiveUserSessionName: remoteSession?.OtherActiveUserSessionName,
            IsBluetoothAudioOutputActive: isBluetoothAudio,
            SafeIoHold: safeIoHold,
            HumanPresence: humanPresence,
            IsLidClosed: lidClosed,
            IsBluetoothHeadsetConnected: isBluetoothHeadsetConnected,
            ThermalCelsius: thermalCelsius,
            ResourceSampledUtc: ReadResourceSampledUtc());
    }

    public IReadOnlyList<string> GetNetworkAdapterNames()
    {
        try
        {
            return (ReadAdapterCounters() ?? [])
                .Select(a => a.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public IReadOnlyList<string> GetRunningProcessNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var enumerationFailed = false;
        try
        {
            if (ProcessSnapshot.TryReadCached(DateTimeOffset.UtcNow, out var cached, out _))
            {
                foreach (var c in cached.Values)
                {
                    if (!string.IsNullOrWhiteSpace(c.Name))
                    {
                        names.Add(c.Name);
                    }
                }
                if (names.Count > 0)
                {
                    var sortedCached = names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                    _lastGoodRunningProcessNames = sortedCached;
                    return sortedCached;
                }
                return ResolveRunningProcessNamesFallback([], _lastGoodRunningProcessNames);
            }

            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(p.ProcessName))
                    {
                        names.Add(p.ProcessName);
                    }
                }
                catch
                {
                    // Access denied or process exited
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
            enumerationFailed = true;
        }

        var sorted = enumerationFailed
            ? []
            : names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var resolved = ResolveRunningProcessNamesFallback(sorted, _lastGoodRunningProcessNames);
        if (sorted.Count > 0)
        {
            _lastGoodRunningProcessNames = sorted;
        }
        return resolved;
    }

    internal static IReadOnlyList<string> ResolveRunningProcessNamesFallback(
        IReadOnlyList<string>? currentSnapshot,
        IReadOnlyList<string> lastGoodSnapshot) =>
        currentSnapshot is { Count: > 0 } ? currentSnapshot : lastGoodSnapshot;

    private double SampleCpuPercent()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
        {
            return 0;
        }

        var idle = ToUInt64(idleFt);
        var kernel = ToUInt64(kernelFt);
        var user = ToUInt64(userFt);

        if (!_hasCpuBaseline)
        {
            _prevIdleTime = idle;
            _prevKernelTime = kernel;
            _prevUserTime = user;
            _hasCpuBaseline = true;
            return 0;
        }

        var idleDelta = idle >= _prevIdleTime ? idle - _prevIdleTime : 0;
        var kernelDelta = kernel >= _prevKernelTime ? kernel - _prevKernelTime : 0;
        var userDelta = user >= _prevUserTime ? user - _prevUserTime : 0;

        _prevIdleTime = idle;
        _prevKernelTime = kernel;
        _prevUserTime = user;

        var total = kernelDelta + userDelta;
        if (total == 0)
        {
            return 0;
        }

        var busy = total >= idleDelta ? total - idleDelta : 0;
        return Math.Clamp(busy * 100.0 / total, 0.0, 100.0);
    }

    private (double TotalKBps, IReadOnlyDictionary<string, double> PerAdapterKBps) SampleNetworkKBps(DateTimeOffset nowUtc)
    {
        var physicalOrVirtualNics = new List<(string Name, long Bytes, bool IsVirtual)>();
        var splitBytes = new Dictionary<string, (long Sent, long Received, bool IsVirtual)>(StringComparer.OrdinalIgnoreCase);
        var currentBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var adapters = ReadCountedAdapters();
        if (adapters is null)
        {
            _lastUploadKBps = 0;
            _lastDownloadKBps = 0;
            return (0.0, new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase));
        }
        foreach (var (name, sent, received, isVirtual) in adapters)
        {
            splitBytes[name] = (sent, received, isVirtual);
            currentBytes[name] = sent + received;
            physicalOrVirtualNics.Add((name, sent + received, isVirtual));
        }

        if (!_hasNetBaseline)
        {
            _prevAdapterBytes = currentBytes;
            _prevAdapterSplit = splitBytes.ToDictionary(kv => kv.Key, kv => (kv.Value.Sent, kv.Value.Received), StringComparer.OrdinalIgnoreCase);
            _prevNetSampleUtc = nowUtc;
            _hasNetBaseline = true;
            _lastUploadKBps = 0;
            _lastDownloadKBps = 0;
            return (0.0, new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase));
        }

        var elapsedSec = (nowUtc - _prevNetSampleUtc).TotalSeconds;
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        double physicalKBps = 0;
        double allKBps = 0;
        var hasAnyPhysical = physicalOrVirtualNics.Any(n => !n.IsVirtual);

        if (elapsedSec > 0.05)
        {
            foreach (var (name, curVal, isVirtual) in physicalOrVirtualNics)
            {
                var prev = _prevAdapterBytes.TryGetValue(name, out var p) ? p : curVal;
                var delta = curVal >= prev ? curVal - prev : 0;
                var kbps = (delta / elapsedSec) / 1024.0;
                result[name] = kbps;
                allKBps += kbps;
                if (!isVirtual)
                {
                    physicalKBps += kbps;
                }
            }
        }

        // Upload vs download, from the same adapters the total counts
        if (elapsedSec > 0.05)
        {
            double up = 0, down = 0;
            foreach (var (name, (sent, received, isVirtual)) in splitBytes)
            {
                if (hasAnyPhysical && isVirtual) continue;
                if (_prevAdapterSplit.TryGetValue(name, out var prev))
                {
                    up += Math.Max(0, sent - prev.Sent) / elapsedSec / 1024.0;
                    down += Math.Max(0, received - prev.Received) / elapsedSec / 1024.0;
                }
            }
            _lastUploadKBps = Math.Round(up, 1);
            _lastDownloadKBps = Math.Round(down, 1);
        }
        else
        {
            _lastUploadKBps = 0;
            _lastDownloadKBps = 0;
        }
        _prevAdapterSplit = splitBytes.ToDictionary(kv => kv.Key, kv => (kv.Value.Sent, kv.Value.Received), StringComparer.OrdinalIgnoreCase);

        _prevAdapterBytes = currentBytes;
        _prevNetSampleUtc = nowUtc;
        return (hasAnyPhysical ? physicalKBps : allKBps, result);
    }

    // MIB_IF_ROW2 (netioapi.h): field offsets, and the row size; rows start 8 bytes into MIB_IF_TABLE2
    private const int IfRowSize = 1352;
    private const int IfTableRowsOffset = 8;
    private const int IfRowLuidOffset = 0;
    private const int IfRowAliasOffset = 28;
    private const int IfRowDescriptionOffset = 542;
    private const int IfRowTypeOffset = 1128;
    private const int IfRowFlagsOffset = 1152;
    private const int IfRowOperStatusOffset = 1156;
    private const int IfRowInOctetsOffset = 1208;
    private const int IfRowOutOctetsOffset = 1280;
    private const byte IfFlagHardwareInterface = 0x01;
    private const byte IfFlagFilterInterface = 0x02;
    private const int IfOperStatusUp = 1;
    private const int IfTypeSoftwareLoopback = 24;
    private const int IfTypeTunnel = 131;

    /// <summary>How often every adapter is listed, which is what notices one that has just come up.</summary>
    private const long AdapterListEveryMs = 60_000;

    private long[] _countedAdapterLuids = [];
    private long _nextAdapterListMs;
    private readonly byte[] _ifRow = GC.AllocateArray<byte>(IfRowSize, pinned: true);

    /// <summary>
    /// The adapters' counters for a sample: every adapter is listed once a minute (about 1.3 ms, as the table holds every
    /// filter layer too, 54 rows on a typical PC), and in between only the few that were counted are read (about 30 µs
    /// each). One that's gone or down has everything listed again on the next sample. Null if nothing can be read.
    /// </summary>
    private List<(string Name, long Sent, long Received, bool IsVirtual)>? ReadCountedAdapters()
    {
        var nowMs = Environment.TickCount64;
        if (nowMs >= _nextAdapterListMs)
        {
            var luids = new List<long>();
            var listed = ReadAdapterCounters(luids);
            _countedAdapterLuids = [.. luids];
            _nextAdapterListMs = nowMs + AdapterListEveryMs;
            return listed;
        }

        var result = new List<(string, long, long, bool)>(_countedAdapterLuids.Length);
        var row = Marshal.UnsafeAddrOfPinnedArrayElement(_ifRow, 0);
        foreach (var luid in _countedAdapterLuids)
        {
            Array.Clear(_ifRow);
            Marshal.WriteInt64(row, 0, luid);
            if (GetIfEntry2(row) != 0 || !TryReadAdapterRow(row, out var adapter))
            {
                // Gone or no longer up: list every adapter again next time
                _nextAdapterListMs = 0;
                continue;
            }
            result.Add(adapter);
        }
        return result;
    }

    /// <summary>
    /// Bytes sent and received by each adapter that's up, from one GetIfTable2 call (far cheaper than querying each
    /// adapter through NetworkInterface, which also lists every filter driver bound to an adapter, such as the WFP and QoS
    /// layers, as an adapter of its own with the same traffic, counting it several times over). Filter layers, loopback
    /// and tunnels are left out. Adds the LUID of each adapter counted to <paramref name="countedLuids"/>. Null if the
    /// table can't be read.
    /// </summary>
    private static List<(string Name, long Sent, long Received, bool IsVirtual)>? ReadAdapterCounters(List<long>? countedLuids = null)
    {
        if (GetIfTable2(out var table) != 0 || table == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            var count = Marshal.ReadInt32(table);
            var result = new List<(string, long, long, bool)>();
            for (var i = 0; i < count; i++)
            {
                var row = table + IfTableRowsOffset + i * IfRowSize;
                if (TryReadAdapterRow(row, out var adapter))
                {
                    result.Add(adapter);
                    countedLuids?.Add(Marshal.ReadInt64(row, IfRowLuidOffset));
                }
            }
            return result;
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    /// <summary>One MIB_IF_ROW2, if it's an adapter that's up and counted (not a filter layer, loopback or tunnel).</summary>
    private static bool TryReadAdapterRow(IntPtr row, out (string Name, long Sent, long Received, bool IsVirtual) adapter)
    {
        adapter = default;
        var flags = Marshal.ReadByte(row, IfRowFlagsOffset);
        var type = Marshal.ReadInt32(row, IfRowTypeOffset);
        if (Marshal.ReadInt32(row, IfRowOperStatusOffset) != IfOperStatusUp
            || (flags & IfFlagFilterInterface) != 0
            || type is IfTypeSoftwareLoopback or IfTypeTunnel)
        {
            return false;
        }
        var name = Marshal.PtrToStringUni(row + IfRowAliasOffset) ?? string.Empty;
        var description = Marshal.PtrToStringUni(row + IfRowDescriptionOffset) ?? string.Empty;
        // Not a hardware adapter (a Hyper-V switch, a VPN, a WAN miniport): its traffic is carried by a real one too
        var isVirtual = (flags & IfFlagHardwareInterface) == 0 || IsVirtualAdapter(name, description);
        adapter = (name, Math.Max(0, Marshal.ReadInt64(row, IfRowOutOctetsOffset)), Math.Max(0, Marshal.ReadInt64(row, IfRowInOctetsOffset)), isVirtual);
        return true;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetIfEntry2(IntPtr row);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetIfTable2(out IntPtr table);

    [LibraryImport("iphlpapi.dll")]
    private static partial void FreeMibTable(IntPtr memory);

    private static bool IsVirtualAdapter(string name, string description)
    {
        var label = $"{name} {description}";
        return label.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
            || label.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
            || label.Contains("WSL", StringComparison.OrdinalIgnoreCase)
            || label.Contains("VMware", StringComparison.OrdinalIgnoreCase)
            || label.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
            || label.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)
            || label.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase)
            || label.Contains("Npcap", StringComparison.OrdinalIgnoreCase)
            || label.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)
            || label.Contains("Wintun", StringComparison.OrdinalIgnoreCase)
            || label.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase)
            || label.Contains("PANGP", StringComparison.OrdinalIgnoreCase);
    }

    internal static int? NormalizeWin32BatteryPercent(byte rawPercent) =>
        rawPercent <= 100 ? rawPercent : null;

    internal static (bool HasBattery, bool IsOnBattery, int? BatteryPercent) NormalizeBatteryStatus(
        bool systemHasNonUpsBattery,
        byte acLineStatus,
        byte batteryFlag,
        byte rawPercent)
    {
        if (!systemHasNonUpsBattery)
        {
            return (false, false, null);
        }

        // 128 = no system battery; 255 = unknown
        var hasBattery = (batteryFlag & 128) == 0 && batteryFlag != 255;
        if (!hasBattery)
        {
            return (false, false, null);
        }

        var onBattery = acLineStatus == 0;
        var pct = NormalizeWin32BatteryPercent(rawPercent);
        return (true, onBattery, pct);
    }

    private static (bool HasBattery, bool IsOnBattery, int? BatteryPercent) SampleBattery()
    {
        if (!GetSystemPowerStatus(out var status))
        {
            return (false, false, null);
        }

        return NormalizeBatteryStatus(
            Win32PowerSchemeReader.HasRealSystemBattery(),
            status.ACLineStatus,
            status.BatteryFlag,
            status.BatteryLifePercent);
    }

    private (TimeSpan RawIdle, TimeSpan KeyboardIdle, TimeSpan MouseIdle, int CursorX, int CursorY, double DeltaPx, bool IgnoredJitter)
        SampleInputAndJitter(DateTimeOffset nowUtc, int tolerancePx)
    {
        var lii = new LASTINPUTINFO { CbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        var tickNow = unchecked((uint)Environment.TickCount);
        var rawIdle = TimeSpan.Zero;
        uint lastInputTick = tickNow;

        if (GetLastInputInfo(ref lii))
        {
            lastInputTick = lii.DwTime;
            var elapsedMs = unchecked(tickNow - lii.DwTime);
            rawIdle = TimeSpan.FromMilliseconds(elapsedMs);
        }

        var cx = 0;
        var cy = 0;
        if (GetCursorPos(out var pt))
        {
            cx = pt.X;
            cy = pt.Y;
        }

        if (!_hasCursorBaseline)
        {
            _hasCursorBaseline = true;
            _anchorCursorX = cx;
            _anchorCursorY = cy;
            _prevRawCursorX = cx;
            _prevRawCursorY = cy;
            _prevRawTickCount = lastInputTick;
            var inferredLast = nowUtc - rawIdle;
            _lastMouseActivityUtc = inferredLast;
            _lastKeyboardActivityUtc = inferredLast;
            return (rawIdle, rawIdle, rawIdle, cx, cy, 0, false);
        }

        // Primary idle truth comes from GetLastInputInfo + XInput. Supplemental GetAsyncKeyState strictly inspects
        // genuine active key-down (0x8000) transitions on standard physical VKs, ignoring lock/IME/unassigned keys
        // and volatile 0x0001 background bits so phantom background chatter never pins Effective Idle at 00:00.
        var mouseButtonsDown = InputIdleFilter.PhysicalKeyTransitionTracker.DetectActiveMouseButton(GetAsyncKeyState);
        var keyboardDown = _physicalKeyTracker.DetectNewKeyDownTransition(GetAsyncKeyState);
        var inputTickAdvanced = lastInputTick != _prevRawTickCount;
        _prevRawTickCount = lastInputTick;

        var eval = InputIdleFilter.EvaluateCursorAndInput(
            cx, cy, tolerancePx, mouseButtonsDown, keyboardDown, inputTickAdvanced,
            ref _anchorCursorX, ref _anchorCursorY, ref _prevRawCursorX, ref _prevRawCursorY);

        if (eval.IsMouseActivity)
        {
            _lastMouseActivityUtc = nowUtc;
        }

        if (eval.IsKeyboardOrWheelActivity)
        {
            _lastKeyboardActivityUtc = nowUtc;
        }

        var kbIdle = nowUtc >= _lastKeyboardActivityUtc ? nowUtc - _lastKeyboardActivityUtc : TimeSpan.Zero;
        var msIdle = nowUtc >= _lastMouseActivityUtc ? nowUtc - _lastMouseActivityUtc : TimeSpan.Zero;
        return (rawIdle, kbIdle, msIdle, cx, cy, eval.AnchorDistancePx, eval.IgnoredAsJitter);
    }

    private (bool HasConnectedController, TimeSpan ControllerIdle) SampleXInput(DateTimeOffset nowUtc)
    {
        if (_xInputUnavailable)
        {
            return (false, TimeSpan.MaxValue);
        }

        Span<InputIdleFilter.XInputActivityTracker.PadState?> slots = stackalloc InputIdleFilter.XInputActivityTracker.PadState?[4];
        for (uint idx = 0; idx < 4; idx++)
        {
            if (nowUtc < _xInputSlotNextProbeUtc[idx])
            {
                continue; // Empty last time; reads as disconnected until the next re-check
            }
            if (!TryGetXInputState(idx, out var state))
            {
                _xInputSlotNextProbeUtc[idx] = nowUtc + EmptyXInputSlotRecheck;
            }
            else
            {
                _xInputSlotNextProbeUtc[idx] = DateTimeOffset.MinValue;
                slots[(int)idx] = new InputIdleFilter.XInputActivityTracker.PadState(
                    state.DwPacketNumber,
                    state.Gamepad.WButtons,
                    state.Gamepad.BLeftTrigger,
                    state.Gamepad.BRightTrigger,
                    state.Gamepad.SThumbLX,
                    state.Gamepad.SThumbLY,
                    state.Gamepad.SThumbRX,
                    state.Gamepad.SThumbRY);
            }
        }

        var idle = _xInputTracker.Update(slots, nowUtc, out var anyConnected);
        return (anyConnected, idle);
    }

    private (IReadOnlyList<string> PlayingApps, double MaxPeak, IReadOnlyList<string> MicApps, bool IsBluetoothAudioActive) SampleAudibleAudioAndMicApps()
    {
        IReadOnlyList<string> playNames = [];
        double maxPeak = 0;
        IReadOnlyList<string> micNames = [];
        var isBluetoothAudio = false;

        try
        {
            var sessions = _audioProvider.GetActiveRenderSessions();
            // Exclude brief OS "System Sounds" chimes (PID 0) so notification dings don't reset the quiet window
            var playing = sessions
                .Where(s => s.Activity == AudioSessionActivity.Playing
                            && !s.IsSystemSounds
                            && s.ProcessId != 0
                            && !string.Equals(s.ProcessName, "System Sounds", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var hasRealClientAudio = playing.Any(s =>
                !string.Equals(s.ProcessName, "audiodg", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(s.ProcessName, "audiodg.exe", StringComparison.OrdinalIgnoreCase));
            playing = playing
                .Where(s =>
                {
                    var isAudiodg = string.Equals(s.ProcessName, "audiodg", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(s.ProcessName, "audiodg.exe", StringComparison.OrdinalIgnoreCase);
                    return !isAudiodg || (!hasRealClientAudio && s.PeakLevel >= 0.01f);
                })
                .ToList();

            if (playing.Count > 0)
            {
                maxPeak = playing.Max(s => NormalizeAudioPeakLevel(s.PeakLevel));
                isBluetoothAudio = playing.Any(s => s.IsBluetoothDevice);
                playNames = playing
                    .Select(s => s.ProcessName.Trim())
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
        catch
        {
            // Keep resilient if WASAPI render enumeration fails
        }

        try
        {
            var captureSessions = _audioProvider.GetActiveCaptureSessions();
            var activeMics = captureSessions
                .Where(s => !s.IsSystemSounds
                            && s.ProcessId != 0
                            && !s.IsMuted
                            && s.SessionVolume > 0.001f
                            && !string.IsNullOrWhiteSpace(s.ProcessName)
                            && !string.Equals(s.ProcessName, "System Sounds", StringComparison.OrdinalIgnoreCase))
                .Select(s => s.ProcessName.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
            micNames = activeMics;
        }
        catch
        {
            // Keep resilient if WASAPI capture enumeration fails
        }

        return (playNames, maxPeak, micNames, isBluetoothAudio);
    }

    private static (bool IsFullscreen, string? FullscreenAppName, string? ForegroundAppName, string StateText, bool IsSessionLocked) SampleFullscreenState()
    {
        var quns = QueryUserNotificationState.AcceptsNotifications;
        try
        {
            _ = SHQueryUserNotificationState(out quns);
        }
        catch
        {
            // Continue with foreground bounds check
        }

        var stateText = quns switch
        {
            QueryUserNotificationState.NotPresent => "NotPresent",
            QueryUserNotificationState.Busy => "Busy",
            QueryUserNotificationState.RunningD3DFullScreen => "RunningD3DFullScreen",
            QueryUserNotificationState.PresentationMode => "PresentationMode",
            QueryUserNotificationState.AcceptsNotifications => "AcceptsNotifications",
            QueryUserNotificationState.QuietTime => "QuietTime",
            QueryUserNotificationState.App => "App",
            _ => quns.ToString()
        };

        var foregroundApp = TryGetForegroundFullscreenOrActiveApp(out var foregroundCoversMonitor, out var hasCaptionBar);
        var isSessionLocked = quns == QueryUserNotificationState.NotPresent
            || string.Equals(foregroundApp, "LockApp", StringComparison.OrdinalIgnoreCase);

        if (quns is QueryUserNotificationState.RunningD3DFullScreen or QueryUserNotificationState.PresentationMode)
        {
            return (!isSessionLocked, isSessionLocked ? null : (foregroundApp ?? stateText), foregroundApp, stateText, isSessionLocked);
        }

        if (foregroundCoversMonitor && (!hasCaptionBar || quns == QueryUserNotificationState.Busy))
        {
            return (!isSessionLocked, isSessionLocked ? null : (foregroundApp ?? "Fullscreen window"), foregroundApp, stateText, isSessionLocked);
        }

        return (false, null, foregroundApp, stateText, isSessionLocked);
    }

    // The last foreground window and its process's name; only the sampling thread touches these
    private static IntPtr _foregroundHwnd;
    private static uint _foregroundPid;
    private static string? _foregroundProcessName;

    private static string? TryGetForegroundFullscreenOrActiveApp(out bool coversEntireMonitor, out bool hasCaptionBar)
    {
        coversEntireMonitor = false;
        hasCaptionBar = false;
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd))
        {
            return null;
        }

        if (DwmGetWindowAttribute(hwnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
        {
            return null;
        }

        var cls = new StringBuilder(128);
        if (GetClassName(hwnd, cls, cls.Capacity) > 0 && ShellWindowClasses.Contains(cls.ToString()))
        {
            return null;
        }

        const int gwlStyle = -16;
        const int wsCaption = 0x00C00000;
        hasCaptionBar = (GetWindowLong(hwnd, gwlStyle) & wsCaption) != 0;

        string? procName = null;
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid != 0 && hwnd == _foregroundHwnd && pid == _foregroundPid)
        {
            // Same window of the same process as last time (a window dies with its process): looking the name up takes
            // a snapshot of every process, so it's done only when the foreground window changes
            procName = _foregroundProcessName;
        }
        else if (pid != 0)
        {
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
            catch
            {
                // Ignored
            }
            _foregroundHwnd = hwnd;
            _foregroundPid = pid;
            _foregroundProcessName = procName;
        }

        if (GetWindowRect(hwnd, out var winRect))
        {
            var hMon = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (hMon != IntPtr.Zero)
            {
                var mi = new MONITORINFO { CbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMon, ref mi))
                {
                    var mr = mi.RcMonitor;
                    const int tol = 2;
                    coversEntireMonitor =
                        winRect.Left <= mr.Left + tol
                        && winRect.Top <= mr.Top + tol
                        && winRect.Right >= mr.Right - tol
                        && winRect.Bottom >= mr.Bottom - tol
                        && (winRect.Right - winRect.Left) >= (mr.Right - mr.Left) - 4
                        && (winRect.Bottom - winRect.Top) >= (mr.Bottom - mr.Top) - 4;
                }
            }
        }

        return procName;
    }

    private bool TryGetXInputState(uint userIndex, out XINPUT_STATE state)
    {
        state = default;
        try
        {
            var rc = _useFallbackXInputDll
                ? XInputGetState9_1_0(userIndex, out state)
                : XInputGetState1_4(userIndex, out state);
            return rc == ErrorSuccess;
        }
        catch (DllNotFoundException) when (!_useFallbackXInputDll)
        {
            _useFallbackXInputDll = true;
            try
            {
                return XInputGetState9_1_0(userIndex, out state) == ErrorSuccess;
            }
            catch (DllNotFoundException)
            {
                _xInputUnavailable = true;
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private static ulong ToUInt64(FILETIME ft) =>
        ((ulong)ft.DwHighDateTime << 32) | ft.DwLowDateTime;

    private enum QueryUserNotificationState
    {
        NotPresent = 1,
        Busy = 2,
        RunningD3DFullScreen = 3,
        PresentationMode = 4,
        AcceptsNotifications = 5,
        QuietTime = 6,
        App = 7
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint DwLowDateTime;
        public uint DwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint CbSize;
        public uint DwTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint CbSize;
        public RECT RcMonitor;
        public RECT RcWork;
        public uint DwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_GAMEPAD
    {
        public ushort WButtons;
        public byte BLeftTrigger;
        public byte BRightTrigger;
        public short SThumbLX;
        public short SThumbLY;
        public short SThumbRX;
        public short SThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_STATE
    {
        public uint DwPacketNumber;
        public XINPUT_GAMEPAD Gamepad;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LASTINPUTINFO info);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out POINT point);

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int vKey);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromWindow(IntPtr hWnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out QueryUserNotificationState state);

    [LibraryImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static partial int XInputGetState1_4(uint dwUserIndex, out XINPUT_STATE pState);

    [LibraryImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    private static partial int XInputGetState9_1_0(uint dwUserIndex, out XINPUT_STATE pState);

    private void SampleSystemResources(DateTimeOffset nowUtc)
    {
        try
        {
            _cachedSafeIoHold = _systemHoldProvider.Sample(nowUtc);
        }
        catch
        {
            _cachedSafeIoHold = SafeIoHoldSnapshot.Empty;
        }

        try
        {
            var currentDisplay = _displayStateProvider?.Invoke() ?? DisplayState.On;
            var lastWakeTicks = Volatile.Read(ref _lastDisplayWakeUtcTicks);
            var inWakeSettle = lastWakeTicks != DateTimeOffset.MinValue.Ticks
                && (nowUtc.Ticks - lastWakeTicks) < DisplayWakeTopologySettle.Ticks;
            var alreadySampled = Volatile.Read(ref _hasSampledDisplayTopology) != 0;

            // Freeze cached monitor topology while the display is off or settling after wake so
            // DisplayPort HPD drops during monitor sleep never flicker HasExternalMonitor.
            if (!alreadySampled || (currentDisplay == DisplayState.On && !inWakeSettle))
            {
                WriteCachedHasExternalMonitor(SampleHasExternalMonitor());
                Volatile.Write(ref _hasSampledDisplayTopology, 1);
            }
        }
        catch
        {
            if (Volatile.Read(ref _hasSampledDisplayTopology) == 0)
            {
                WriteCachedHasExternalMonitor(null);
            }
        }

        // PDH Disk I/O and double-buffered GPU Engine wildcard counters (safe fallback on unsupported systems)
        try
        {
            SamplePdhDiskCounter(nowUtc);
            SamplePdhGpuWildcardCounters(nowUtc);
        }
        catch
        {
            // Keep telemetry resilient if PDH counters are disabled or resetting
        }

        try
        {
            if (Volatile.Read(ref _shouldProbeThermal) != 0)
            {
                SampleThermalCelsius(nowUtc);
            }
            else
            {
                WriteCachedThermalCelsius(null);
            }
        }
        catch
        {
            // Keep telemetry resilient if thermal PDH counters are unavailable
        }
        Volatile.Write(ref _lastResourceCompletedUtcTicks, nowUtc.Ticks);
    }

    private DateTimeOffset? ReadResourceSampledUtc()
    {
        var ticks = Volatile.Read(ref _lastResourceCompletedUtcTicks);
        return ticks > DateTimeOffset.MinValue.Ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
    }

    private bool? ReadCachedHasExternalMonitor() =>
        Volatile.Read(ref _cachedHasExternalMonitorState) switch
        {
            0 => false,
            1 => true,
            _ => null
        };

    private void WriteCachedHasExternalMonitor(bool? value) =>
        Volatile.Write(ref _cachedHasExternalMonitorState, value is null ? -1 : value.Value ? 1 : 0);

    private bool? EnsureDisplayTopologyInitialized()
    {
        if (Interlocked.Exchange(ref _hasSampledDisplayTopology, 1) == 0)
        {
            WriteCachedHasExternalMonitor(SampleHasExternalMonitor());
        }
        return ReadCachedHasExternalMonitor();
    }

    /// <summary>
    /// Queries Windows active display paths via <c>QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS)</c> to distinguish
    /// docked/external-monitor topologies (<c>true</c>) from internal-panel-only laptops (<c>false</c>). Returns
    /// <see langword="null"/> when zero active physical display paths exist (e.g., RDP or headless sessions).
    /// </summary>
    internal static bool? SampleHasExternalMonitor()
    {
        var topo = SampleDisplayTopology();
        return topo.ActiveDisplayCount == 0 ? null : topo.HasExternalMonitor;
    }

    internal static double NormalizeAudioPeakLevel(float rawPeak) =>
        float.IsFinite(rawPeak) ? Math.Clamp((double)rawPeak, 0.0, 1.0) : 0.0;

    internal static bool IsValidGpuUtilizationSample(double value) =>
        double.IsFinite(value) && value > 0.0;

    internal static bool ShouldTriggerThermalResourceRefresh(
        long lastThermalTicks,
        long retryAfterUtcTicks,
        DateTimeOffset nowUtc,
        TimeSpan resourceInterval) =>
        nowUtc.Ticks >= retryAfterUtcTicks
        && (lastThermalTicks == DateTimeOffset.MinValue.Ticks
            || nowUtc.Ticks - lastThermalTicks >= resourceInterval.Ticks);

    internal const int DisplayConfigPathStride = 72;
    internal const int DisplayConfigOutputTechOffset = 36;
    internal const int DisplayConfigTargetAvailableOffset = 60;
    internal const int DisplayConfigFlagsOffset = 68;
    internal const int DisplayConfigPathActiveFlag = 0x00000001;

    internal static bool TryReadActiveDisplayPathTech(ReadOnlySpan<byte> pathEntry, out int outputTech)
    {
        outputTech = 0;
        if (pathEntry.Length < DisplayConfigPathStride)
        {
            return false;
        }

        var flags = BitConverter.ToInt32(pathEntry.Slice(DisplayConfigFlagsOffset, sizeof(int)));
        var targetAvailable = BitConverter.ToInt32(pathEntry.Slice(DisplayConfigTargetAvailableOffset, sizeof(int)));
        if ((flags & DisplayConfigPathActiveFlag) == 0 || targetAvailable == 0)
        {
            return false;
        }

        outputTech = BitConverter.ToInt32(pathEntry.Slice(DisplayConfigOutputTechOffset, sizeof(int)));
        return true;
    }

    internal static (int ActiveDisplayCount, bool HasExternalMonitor, bool HasInternalPanel, bool HasTvOrAvrDisplay) SampleDisplayTopology()
    {
        const uint qdcOnlyActivePaths = 0x00000002;
        const int errorInsufficientBuffer = 122;
        const int pathStride = DisplayConfigPathStride;
        const int modeStride = 64;
        const int techOther = -1;
        const int techLvds = 6;
        const int techComposite = 2;
        const int techSvideo = 1;
        const int techComponent = 3;
        const int techDisplayPortEmbedded = 11;
        const int techUdiEmbedded = 13;
        const int techIndirectVirtual = 17;
        const int techInternal = unchecked((int)0x80000000);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var pathsBuf = IntPtr.Zero;
            var modesBuf = IntPtr.Zero;
            try
            {
                if (GetDisplayConfigBufferSizes(qdcOnlyActivePaths, out var numPaths, out var numModes) != 0 || numPaths == 0)
                {
                    return (0, false, false, false);
                }

                pathsBuf = Marshal.AllocHGlobal(checked((int)numPaths * pathStride));
                modesBuf = Marshal.AllocHGlobal(checked((int)Math.Max(1u, numModes) * modeStride));

                var rc = QueryDisplayConfig(qdcOnlyActivePaths, ref numPaths, pathsBuf, ref numModes, modesBuf, IntPtr.Zero);
                if (rc == errorInsufficientBuffer)
                {
                    continue;
                }
                if (rc != 0)
                {
                    return (0, false, false, false);
                }

                var physicalCount = 0;
                var hasExternal = false;
                var hasInternal = false;
                var hasTvOrAvr = false;
                unsafe
                {
                    for (var i = 0; i < (int)numPaths; i++)
                    {
                        var entry = new ReadOnlySpan<byte>((byte*)pathsBuf + i * pathStride, pathStride);
                        if (!TryReadActiveDisplayPathTech(entry, out var tech))
                        {
                            continue;
                        }

                        if (tech == techOther || tech == techIndirectVirtual)
                        {
                            continue;
                        }

                        physicalCount++;
                        var isInternal = tech is techLvds or techDisplayPortEmbedded or techUdiEmbedded or techInternal;
                        if (isInternal)
                        {
                            hasInternal = true;
                        }
                        else
                        {
                            hasExternal = true;
                            if (tech is techComposite or techSvideo or techComponent)
                            {
                                hasTvOrAvr = true;
                            }
                        }
                    }
                }

                return (physicalCount, hasExternal, hasInternal, hasTvOrAvr && !hasInternal);
            }
            catch
            {
                return (0, false, false, false);
            }
            finally
            {
                if (pathsBuf != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(pathsBuf);
                }
                if (modesBuf != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(modesBuf);
                }
            }
        }

        return (0, false, false, false);
    }

    private string? SampleTopCpuProcessName(DateTimeOffset nowUtc, DateTimeOffset previousSampleUtc)
    {
        var elapsedSec = (nowUtc - previousSampleUtc).TotalSeconds;
        var isStaleBaseline = previousSampleUtc == DateTimeOffset.MinValue
            || elapsedSec > TopCpuStaleAfter.TotalSeconds
            || elapsedSec <= 0;
        var prevProcCpuMs = _prevProcCpuMs;

        if (ProcessSnapshot.TryReadCached(nowUtc, out var cachedCounters, out var cachedTree))
        {
            _prevProcCpuMs = cachedCounters;
            return isStaleBaseline ? null : BusiestProcess(cachedCounters, prevProcCpuMs, elapsedSec, cachedTree);
        }

        var current = new Dictionary<int, ProcessCounters>();
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id <= 4)
                    {
                        continue;
                    }

                    var name = p.ProcessName;
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    current[p.Id] = new ProcessCounters(name, p.TotalProcessorTime.TotalMilliseconds, 0, 0);
                }
                catch
                {
                    // Protected or exited process
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
            return _cachedTopCpuProcessName;
        }

        _prevProcCpuMs = current;
        return isStaleBaseline ? null : BusiestProcess(current, prevProcCpuMs, elapsedSec, tree: null);
    }

    /// <summary>
    /// The process that used the most CPU since the previous reading, if it used at least
    /// <see cref="TopCpuMinMsPerSecond"/> (a rate, so it means the same at any sampling interval).
    /// </summary>
    private static string? BusiestProcess(
        IReadOnlyDictionary<int, ProcessCounters> current,
        IReadOnlyDictionary<int, ProcessCounters> previous,
        double elapsedSec,
        IReadOnlyDictionary<int, ProcessTreeNode>? tree)
    {
        Dictionary<int, ProcessTreeNode>? ownedTree = null;
        if (tree is null)
        {
            ownedTree = new Dictionary<int, ProcessTreeNode>(current.Count);
            foreach (var (pid, c) in current)
            {
                ownedTree[pid] = new ProcessTreeNode(pid, c.ParentPid, c.Name);
            }
        }

        var rateByPid = new Dictionary<int, double>();
        foreach (var (pid, counters) in current)
        {
            if (pid <= 4
                || string.IsNullOrWhiteSpace(counters.Name)
                || !previous.TryGetValue(pid, out var prev)
                || !string.Equals(prev.Name, counters.Name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var rate = (counters.CpuMs - prev.CpuMs) / elapsedSec;
            if (rate > 0)
            {
                rateByPid[pid] = rate;
            }
        }

        return ParentProcessAttribution.ResolveTopWeightedProcess(rateByPid, tree ?? ownedTree!, TopCpuMinMsPerSecond);
    }

    private void SamplePdhDiskCounter(DateTimeOffset nowUtc)
    {
        if (_disposed || nowUtc < _pdhDiskRetryAfterUtc)
        {
            return;
        }

        if (!_pdhDiskInitialized)
        {
            _pdhDiskInitialized = true;
            if (PdhOpenQuery(null, IntPtr.Zero, out _pdhDiskQuery) == 0)
            {
                _ = PdhAddEnglishCounter(_pdhDiskQuery, @"\PhysicalDisk(_Total)\Disk Bytes/sec", IntPtr.Zero, out _pdhDiskCounter);
            }
        }

        if (_disposed)
        {
            CloseQuery(ref _pdhDiskQuery, ref _pdhDiskCounter);
            return;
        }

        if (_pdhDiskQuery == IntPtr.Zero || PdhCollectQueryData(_pdhDiskQuery) != 0)
        {
            _cachedDiskAvailable = false;
            RecordPdhFailure(ref _pdhDiskFailureCount, ref _pdhDiskRetryAfterUtc, ref _pdhDiskQuery, ref _pdhDiskCounter, nowUtc, resetInitFlag: () => { _pdhDiskInitialized = false; _pdhDiskHasBaseline = false; });
            return;
        }

        _pdhDiskFailureCount = 0;

        if (!_pdhDiskHasBaseline)
        {
            _pdhDiskHasBaseline = true;
            return;
        }

        if (_pdhDiskCounter == IntPtr.Zero)
        {
            _cachedDiskAvailable = false;
            RecordPdhFailure(ref _pdhDiskFailureCount, ref _pdhDiskRetryAfterUtc, ref _pdhDiskQuery, ref _pdhDiskCounter, nowUtc, resetInitFlag: () => { _pdhDiskInitialized = false; _pdhDiskHasBaseline = false; });
            return;
        }

        var fmtRc = PdhGetFormattedCounterValue(_pdhDiskCounter, PdhFmtDouble, out _, out var diskVal);
        var (avail, mbps) = InterpretDiskCounterSample(true, fmtRc, diskVal.CStatus, diskVal.DoubleValue, _cachedDiskMBps);
        _cachedDiskAvailable = avail;
        if (avail)
        {
            _cachedDiskMBps = mbps;
            _topIoSampler.ObserveDiskRate(mbps, nowUtc);
        }
    }

    private static void RecordPdhFailure(
        ref int failureCount,
        ref DateTimeOffset retryAfterUtc,
        ref IntPtr queryHandle,
        ref IntPtr counterHandle,
        DateTimeOffset nowUtc,
        Action? resetInitFlag = null)
    {
        if (++failureCount >= PdhMaxConsecutiveFailures)
        {
            failureCount = 0;
            retryAfterUtc = nowUtc + PdhFailureBackoff;
            CloseQuery(ref queryHandle, ref counterHandle);
            resetInitFlag?.Invoke();
        }
    }

    internal static (bool Available, double MBps) InterpretDiskCounterSample(
        bool collectOk,
        int formatStatus,
        uint cStatus,
        double bytesPerSec,
        double previousMBps)
    {
        if (!collectOk || formatStatus != 0 || cStatus != 0 || !double.IsFinite(bytesPerSec))
        {
            return (false, previousMBps);
        }
        return (true, Math.Max(0.0, bytesPerSec / 1048576.0));
    }

    private void SamplePdhGpuWildcardCounters(DateTimeOffset nowUtc)
    {
        if (_disposed || nowUtc < _pdhGpuRetryAfterUtc)
        {
            return;
        }

        // Initial GPU wildcard query
        if (_pdhGpuQuery == IntPtr.Zero)
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out _pdhGpuQuery) == 0
                && PdhAddEnglishCounter(_pdhGpuQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _pdhGpuCounter) == 0
                && PdhCollectQueryData(_pdhGpuQuery) == 0)
            {
                _lastGpuQueryRefreshUtc = nowUtc;
                _pdhGpuHasBaseline = false;
                _pdhGpuFailureCount = 0;
            }
            else
            {
                _cachedGpuAvailable = false;
                RecordPdhFailure(ref _pdhGpuFailureCount, ref _pdhGpuRetryAfterUtc, ref _pdhGpuQuery, ref _pdhGpuCounter, nowUtc);
                CloseQuery(ref _pdhGpuQuery, ref _pdhGpuCounter);
            }
            return;
        }

        // Periodically stage a fresh wildcard query so newly launched GPU processes/games are enumerated cleanly
        if (_pdhGpuStagingQuery == IntPtr.Zero && nowUtc - _lastGpuQueryRefreshUtc >= TimeSpan.FromSeconds(27))
        {
            var sc = IntPtr.Zero;
            if (PdhOpenQuery(null, IntPtr.Zero, out var sq) == 0
                && PdhAddEnglishCounter(sq, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out sc) == 0
                && PdhCollectQueryData(sq) == 0
                && !_disposed)
            {
                _pdhGpuStagingQuery = sq;
                _pdhGpuStagingCounter = sc;
            }
            else
            {
                CloseQuery(ref sq, ref sc);
            }
        }
        else if (_pdhGpuStagingQuery != IntPtr.Zero)
        {
            // Promote freshly baselined staging query to active and safely dispose old query handle
            if (PdhCollectQueryData(_pdhGpuStagingQuery) == 0)
            {
                CloseQuery(ref _pdhGpuQuery, ref _pdhGpuCounter);
                _pdhGpuQuery = _pdhGpuStagingQuery;
                _pdhGpuCounter = _pdhGpuStagingCounter;
                _pdhGpuStagingQuery = IntPtr.Zero;
                _pdhGpuStagingCounter = IntPtr.Zero;
                _pdhGpuHasBaseline = true;
                _lastGpuQueryRefreshUtc = nowUtc;

                var gpu = ReadGpuUtilizationArray(_pdhGpuCounter, out var okGpu);
                if (okGpu)
                {
                    _cachedGpuAvailable = true;
                    _cachedGpuPercent = Math.Clamp(gpu.TotalPercent, 0.0, 100.0);
                    _cachedGpu3DPercent = gpu.ThreeDPercent;
                    _cachedGpuComputePercent = gpu.ComputePercent;
                    _cachedGpuVideoDecodePercent = gpu.VideoDecodePercent;
                    _cachedGpuVideoEncodePercent = gpu.VideoEncodePercent;
                    _cachedTopGpuProcessName = ResolveGpuTopOwnerName(gpu.PidUsage, nowUtc);
                }
                return;
            }
            else
            {
                CloseQuery(ref _pdhGpuStagingQuery, ref _pdhGpuStagingCounter);
            }
        }

        if (PdhCollectQueryData(_pdhGpuQuery) != 0)
        {
            _cachedGpuAvailable = false;
            RecordPdhFailure(ref _pdhGpuFailureCount, ref _pdhGpuRetryAfterUtc, ref _pdhGpuQuery, ref _pdhGpuCounter, nowUtc, resetInitFlag: () => _pdhGpuHasBaseline = false);
            return;
        }

        _pdhGpuFailureCount = 0;

        if (!_pdhGpuHasBaseline)
        {
            _pdhGpuHasBaseline = true;
            return;
        }

        if (_pdhGpuCounter != IntPtr.Zero)
        {
            var gpu = ReadGpuUtilizationArray(_pdhGpuCounter, out var okGpu);
            if (okGpu)
            {
                _cachedGpuAvailable = true;
                _cachedGpuPercent = Math.Clamp(gpu.TotalPercent, 0.0, 100.0);
                _cachedGpu3DPercent = gpu.ThreeDPercent;
                _cachedGpuComputePercent = gpu.ComputePercent;
                _cachedGpuVideoDecodePercent = gpu.VideoDecodePercent;
                _cachedGpuVideoEncodePercent = gpu.VideoEncodePercent;
                _cachedTopGpuProcessName = ResolveGpuTopOwnerName(gpu.PidUsage, nowUtc);
            }
        }
    }

    private readonly record struct GpuEngineMetrics(
        double TotalPercent,
        double ThreeDPercent,
        double ComputePercent,
        double VideoDecodePercent,
        double VideoEncodePercent,
        IReadOnlyDictionary<int, double>? PidUsage);

    private static void CloseQuery(ref IntPtr queryHandle, ref IntPtr counterHandle)
    {
        if (queryHandle != IntPtr.Zero)
        {
            try { _ = PdhCloseQuery(queryHandle); } catch { }
            queryHandle = IntPtr.Zero;
            counterHandle = IntPtr.Zero;
        }
    }

    private static string? ResolveGpuTopOwnerName(IReadOnlyDictionary<int, double>? pidUsage, DateTimeOffset nowUtc)
    {
        if (pidUsage is null || pidUsage.Count == 0)
        {
            return null;
        }

        if (!ProcessSnapshot.TryReadCached(nowUtc, out _, out var tree) || tree.Count == 0)
        {
            return null;
        }

        return ParentProcessAttribution.ResolveTopWeightedProcess(pidUsage, tree, minWeight: 5.0);
    }

    private static GpuEngineMetrics ReadGpuUtilizationArray(IntPtr counter, out bool succeeded)
    {
        succeeded = false;
        uint bufSize = 0;
        uint itemCount = 0;
        var rc = PdhGetFormattedCounterArray(counter, PdhFmtDouble, ref bufSize, ref itemCount, IntPtr.Zero);
        if (rc != unchecked((int)0x800007D2) || bufSize == 0) // PDH_MORE_DATA
        {
            return default;
        }

        var buffer = Marshal.AllocHGlobal((int)bufSize);
        try
        {
            rc = PdhGetFormattedCounterArray(counter, PdhFmtDouble, ref bufSize, ref itemCount, buffer);
            if (rc != 0)
            {
                return default;
            }

            succeeded = true;
            var engineBuckets = new Dictionary<(string Luid, string Engine), double>();
            var pidUsage = new Dictionary<int, double>();
            var stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();

            for (uint i = 0; i < itemCount; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(IntPtr.Add(buffer, (int)(i * stride)));
                if (item.FmtValue.CStatus != 0 || item.SzName == IntPtr.Zero)
                {
                    continue;
                }

                var val = item.FmtValue.DoubleValue;
                if (!IsValidGpuUtilizationSample(val))
                {
                    continue;
                }

                var name = Marshal.PtrToStringUni(item.SzName) ?? string.Empty;
                var bucketKey = ExtractGpuEngineBucket(name);
                engineBuckets[bucketKey] = engineBuckets.TryGetValue(bucketKey, out var existing)
                    ? existing + val
                    : val;

                var pid = ExtractGpuPid(name);
                if (pid > 4)
                {
                    pidUsage[pid] = pidUsage.TryGetValue(pid, out var prevPidVal) ? prevPidVal + val : val;
                }
            }

            // Sum processes within each (adapter LUID, engine type) bucket, then take the max bucket
            // just like Windows Task Manager so concurrent 3D + Copy or iGPU + dGPU doesn't double-count.
            double MaxBucketWhere(Func<string, bool> pred) =>
                Math.Clamp(
                    engineBuckets
                        .Where(kv => pred(kv.Key.Engine))
                        .Select(kv => kv.Value)
                        .DefaultIfEmpty(0.0)
                        .Max(),
                    0.0,
                    100.0);

            return new GpuEngineMetrics(
                TotalPercent: engineBuckets.Count > 0 ? Math.Min(100.0, engineBuckets.Values.Max()) : 0.0,
                ThreeDPercent: MaxBucketWhere(IsThreeDEngine),
                ComputePercent: MaxBucketWhere(IsComputeEngine),
                VideoDecodePercent: MaxBucketWhere(IsVideoDecodeEngine),
                VideoEncodePercent: MaxBucketWhere(IsVideoEncodeEngine),
                PidUsage: pidUsage);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int ExtractGpuPid(string instanceName)
    {
        var idx = instanceName.IndexOf("pid_", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return 0;
        }
        var start = idx + 4;
        var end = instanceName.IndexOf('_', start);
        if (end <= start)
        {
            return 0;
        }
        return int.TryParse(instanceName.AsSpan(start, end - start), out var pid) ? pid : 0;
    }

    private static (string Luid, string Engine) ExtractGpuEngineBucket(string instanceName)
    {
        var luid = "default";
        var luidIdx = instanceName.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
        if (luidIdx >= 0)
        {
            var endIdx = instanceName.IndexOf("_phys", luidIdx, StringComparison.OrdinalIgnoreCase);
            if (endIdx < 0)
            {
                endIdx = instanceName.IndexOf("_eng", luidIdx, StringComparison.OrdinalIgnoreCase);
            }
            if (endIdx > luidIdx)
            {
                luid = instanceName[luidIdx..endIdx];
            }
        }

        var eng = "other";
        var engIdx = instanceName.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
        if (engIdx >= 0)
        {
            eng = instanceName[(engIdx + "engtype_".Length)..];
        }

        return (luid, eng);
    }

    public static bool IsThreeDEngine(string? engineName) =>
        !string.IsNullOrWhiteSpace(engineName)
        && (string.Equals(engineName, "3D", StringComparison.OrdinalIgnoreCase)
            || engineName.StartsWith("3D_", StringComparison.OrdinalIgnoreCase)
            || engineName.StartsWith("HighPriority3D", StringComparison.OrdinalIgnoreCase));

    public static bool IsComputeEngine(string? engineName) =>
        !string.IsNullOrWhiteSpace(engineName)
        && (engineName.StartsWith("Compute", StringComparison.OrdinalIgnoreCase)
            || engineName.StartsWith("HighPriorityCompute", StringComparison.OrdinalIgnoreCase)
            || engineName.StartsWith("Cuda", StringComparison.OrdinalIgnoreCase));

    public static bool IsVideoDecodeEngine(string? engineName) =>
        !string.IsNullOrWhiteSpace(engineName)
        && (engineName.StartsWith("VideoDecode", StringComparison.OrdinalIgnoreCase)
            || engineName.StartsWith("Video Decode", StringComparison.OrdinalIgnoreCase));

    public static bool IsVideoEncodeEngine(string? engineName) =>
        !string.IsNullOrWhiteSpace(engineName)
        && (engineName.StartsWith("VideoEncode", StringComparison.OrdinalIgnoreCase)
            || engineName.StartsWith("Video Encode", StringComparison.OrdinalIgnoreCase)
            || engineName.StartsWith("VideoCodec", StringComparison.OrdinalIgnoreCase)
            || engineName.StartsWith("Video Codec", StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_mediaTransportProvider is IDisposable disposableMedia)
        {
            disposableMedia.Dispose();
        }
        if (_humanPresenceProvider is IDisposable disposableHpd)
        {
            disposableHpd.Dispose();
        }

        if (_resourceRefresher.IsBusy)
        {
            // A PDH collect is still running on these handles; closing them under it is unsafe, and the
            // process is shutting down anyway.
            return;
        }

        CloseQuery(ref _pdhDiskQuery, ref _pdhDiskCounter);
        CloseQuery(ref _pdhGpuQuery, ref _pdhGpuCounter);
        CloseQuery(ref _pdhGpuStagingQuery, ref _pdhGpuStagingCounter);
        CloseQuery(ref _pdhThermalQuery, ref _pdhThermalCounter);
    }

    private double? ReadCachedThermalCelsius()
    {
        var v = BitConverter.Int64BitsToDouble(Volatile.Read(ref _cachedThermalBits));
        return double.IsNaN(v) ? null : v;
    }

    private void WriteCachedThermalCelsius(double? value)
    {
        Volatile.Write(ref _cachedThermalBits, BitConverter.DoubleToInt64Bits(value ?? double.NaN));
    }

    private void SampleThermalCelsius(DateTimeOffset nowUtc)
    {
        if (_disposed || Volatile.Read(ref _shouldProbeThermal) == 0 || nowUtc < _pdhThermalRetryAfterUtc)
        {
            if (Volatile.Read(ref _shouldProbeThermal) == 0)
            {
                WriteCachedThermalCelsius(null);
            }
            return;
        }

        var lastTicks = Volatile.Read(ref _lastThermalSampleUtcTicks);
        if (lastTicks != DateTimeOffset.MinValue.Ticks
            && nowUtc.Ticks - lastTicks < ResourceInterval.Ticks)
        {
            return;
        }
        Volatile.Write(ref _lastThermalSampleUtcTicks, nowUtc.Ticks);

        try
        {
            if (!_pdhThermalInitialized)
            {
                _pdhThermalInitialized = true;
                if (PdhOpenQuery(null, IntPtr.Zero, out _pdhThermalQuery) == 0)
                {
                    _ = PdhAddEnglishCounter(_pdhThermalQuery, @"\Thermal Zone Information(*)\Temperature", IntPtr.Zero, out _pdhThermalCounter);
                }
            }

            if (_pdhThermalQuery == IntPtr.Zero || _pdhThermalCounter == IntPtr.Zero || PdhCollectQueryData(_pdhThermalQuery) != 0)
            {
                RecordPdhFailure(ref _pdhThermalFailureCount, ref _pdhThermalRetryAfterUtc, ref _pdhThermalQuery, ref _pdhThermalCounter, nowUtc, resetInitFlag: () => _pdhThermalInitialized = false);
                Volatile.Write(ref _pdhThermalRetryAfterUtcTicks, _pdhThermalRetryAfterUtc.Ticks);
                return;
            }

            _pdhThermalFailureCount = 0;
            Volatile.Write(ref _pdhThermalRetryAfterUtcTicks, DateTimeOffset.MinValue.Ticks);

            uint bufSize = 0;
            uint itemCount = 0;
            var rc = PdhGetFormattedCounterArray(_pdhThermalCounter, PdhFmtDouble, ref bufSize, ref itemCount, IntPtr.Zero);
            if (rc != unchecked((int)0x800007D2) || bufSize == 0)
            {
                return;
            }

            var buffer = Marshal.AllocHGlobal((int)bufSize);
            try
            {
                if (PdhGetFormattedCounterArray(_pdhThermalCounter, PdhFmtDouble, ref bufSize, ref itemCount, buffer) != 0)
                {
                    return;
                }

                var stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                double? maxCelsius = null;
                for (uint i = 0; i < itemCount; i++)
                {
                    var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(IntPtr.Add(buffer, (int)(i * stride)));
                    if (item.FmtValue.CStatus != 0)
                    {
                        continue;
                    }
                    var rawK = item.FmtValue.DoubleValue;
                    if (!double.IsFinite(rawK) || rawK < 250.0 || rawK > 420.0)
                    {
                        continue;
                    }
                    var celsius = Math.Round(rawK - 273.15, 1);
                    if (!maxCelsius.HasValue || celsius > maxCelsius.Value)
                    {
                        maxCelsius = celsius;
                    }
                }
                WriteCachedThermalCelsius(Volatile.Read(ref _shouldProbeThermal) != 0 ? maxCelsius : null);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            // Keep previous thermal cache cleanly unless probing was disabled
        }
    }

    /// <summary>
    /// Runs one slow sample at a time on the thread pool without ever blocking the caller. While a run is
    /// still in flight no new one starts, so a wedged OS call costs one stuck worker rather than a frozen
    /// tick or a pile-up of threads; a stall past 30 s is logged once, naming the source.
    /// </summary>
    private sealed class BackgroundRefresher(string name)
    {
        private static readonly TimeSpan StallThreshold = TimeSpan.FromSeconds(30);

        private Task? _inflight;
        private long _startedMs;
        private bool _stallReported;
        private bool _errorReported;

        public bool IsBusy => _inflight is { IsCompleted: false };

        public bool TryStart(Action work)
        {
            if (IsBusy)
            {
                ReportIfStalled();
                return false;
            }

            if (_stallReported)
            {
                _stallReported = false;
                CrashLogger.LogMessage("Telemetry.Watchdog", $"{name} sampling recovered after a stall.");
            }

            _startedMs = Environment.TickCount64;
            _inflight = Task.Run(() =>
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    if (!_errorReported)
                    {
                        _errorReported = true;
                        CrashLogger.LogException($"Telemetry.{name}", ex);
                    }
                }
            });
            return true;
        }

        private void ReportIfStalled()
        {
            var runningFor = TimeSpan.FromMilliseconds(Environment.TickCount64 - _startedMs);
            if (_stallReported || runningFor < StallThreshold)
            {
                return;
            }

            _stallReported = true;
            CrashLogger.LogMessage(
                "Telemetry.Watchdog",
                $"{name} sampling has not returned for {runningFor.TotalSeconds:0}s; using its last values until it does.");
        }
    }

    private const uint PdhFmtDouble = 0x00000200;

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE
    {
        public uint CStatus;
        public uint Padding;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public IntPtr SzName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhOpenQuery(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhAddEnglishCounter(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern int PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll")]
    private static extern int PdhGetFormattedCounterValue(IntPtr hCounter, uint dwFormat, out uint lpdwType, out PDH_FMT_COUNTERVALUE pValue);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhGetFormattedCounterArray(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern int PdhCloseQuery(IntPtr hQuery);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        IntPtr pathArray,
        ref uint numModeInfoArrayElements,
        IntPtr modeInfoArray,
        IntPtr currentTopologyId);
}
