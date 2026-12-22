using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using Xunit;

namespace WakeGuard.Tests;

public sealed class Phase2BTelemetryAndVetoesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 6, 15, 14, 0, 0, TimeSpan.Zero);

    private static HeuristicBaselineTracker CreateWarmTracker(DateTimeOffset now)
    {
        var tracker = new HeuristicBaselineTracker(null, now);
        foreach (var power in new[] { BaselinePowerContext.Ac, BaselinePowerContext.Battery })
        {
            foreach (var display in new[] { PhysicalDisplayContext.ExternalMonitorConnected, PhysicalDisplayContext.InternalPanelOnly })
            {
                tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, 3.0, 2.5, 25.0, false, now, [], power, display);
                tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyGpu, 3.0, 2.5, 25.0, false, now, [], power, display);
                tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkDown, 20.0, 2.5, 25.0, false, now, [], power, display);
                tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkUp, 8.0, 2.5, 25.0, false, now, [], power, display);
                tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyDiskIo, 1.0, 2.5, 25.0, false, now, [], power, display);
            }
        }
        return tracker;
    }

    private static SystemTelemetrySnapshot IdleSnap(
        TimeSpan? inputIdle = null,
        double cpu = 3.0,
        double gpu = 3.0,
        double gpu3D = 0.0,
        double gpuCompute = 0.0,
        double gpuVideoDecode = 0.0,
        double gpuVideoEncode = 0.0,
        string? topCpuProc = null,
        string? topGpuProc = null,
        string[]? audio = null,
        bool isBluetoothAudio = false,
        MediaTransportSnapshot? mediaTransport = null,
        bool isFullscreen = false,
        string? fullscreenApp = null,
        string? foregroundApp = null,
        string notificationState = "AcceptsNotifications",
        bool isSessionLocked = false,
        DisplayState displayPowerState = DisplayState.On,
        bool onBattery = false,
        int batteryPercent = 100,
        bool hasOtherUser = false,
        string? otherUserName = null,
        SafeIoHoldSnapshot? safeIoHold = null)
    {
        var idle = inputIdle ?? TimeSpan.FromMinutes(10);
        return new SystemTelemetrySnapshot(
            SampledUtc: T0,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: 15.0,
            AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: onBattery || batteryPercent < 100,
            IsOnBattery: onBattery,
            BatteryPercent: batteryPercent,
            RunningProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            RawLastInputIdle: idle,
            KeyboardIdle: idle,
            MouseIdle: idle,
            ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false,
            CursorX: 100,
            CursorY: 100,
            LastCursorDeltaPx: 0,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: audio ?? [],
            MaxAudioPeakLevel: (audio?.Length ?? 0) > 0 ? 0.5 : 0.0,
            IsFullscreenAppActive: isFullscreen,
            FullscreenAppName: fullscreenApp,
            UserNotificationStateText: notificationState,
            HasActiveExternalBlockingRequests: false,
            ActiveExternalRequestCallers: [],
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: 1.0,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: [],
            TopCpuProcessName: topCpuProc,
            IsSessionLocked: isSessionLocked,
            GpuVideoDecodePercent: gpuVideoDecode,
            ForegroundAppName: foregroundApp,
            DisplayPowerState: displayPowerState,
            NetworkUploadKBps: 6.0,
            NetworkDownloadKBps: 15.0,
            Gpu3DPercent: gpu3D,
            GpuComputePercent: gpuCompute,
            GpuVideoEncodePercent: gpuVideoEncode,
            TopGpuProcessName: topGpuProc,
            MediaTransport: mediaTransport,
            HasOtherActiveUserSession: hasOtherUser,
            OtherActiveUserSessionName: otherUserName,
            IsBluetoothAudioOutputActive: isBluetoothAudio,
            SafeIoHold: safeIoHold);
    }

    [Fact]
    public void GpuComputeAndVideoEncode_HoldUnattendedWorkWhenCpuAnd3DAreLow_AndFeedBurstBridgeAndSnap()
    {
        var tracker = CreateWarmTracker(T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };

        var t = T0;
        HeuristicEvaluationResult? last = null;
        // 6 minutes of headless GPU Compute (local LLM / CUDA inference) with low CPU and 0% 3D
        for (var i = 0; i < 36; i++)
        {
            t = t.AddSeconds(10);
            last = eval.Evaluate(cfg, IdleSnap(
                inputIdle: TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds((i + 1) * 10),
                cpu: 4.0,
                gpu: 2.0,
                gpu3D: 0.0,
                gpuCompute: 65.0,
                topGpuProc: "llama-server") with { SampledUtc = t }, t);
        }

        Assert.NotNull(last);
        Assert.Equal(HeuristicPhase.BackgroundWork, last!.Phase);
        Assert.True(last.ShouldHoldSystemAwake);
        Assert.Equal("llama-server", last.TopWorkProcessHint);

        // Brief 10s pause -> GPU Compute EMA is still >= 15% (or in burst bridge) so BackgroundWork stays alive;
        // brief 30s pause still holds BackgroundWork reliably.
        for (var i = 0; i < 3; i++)
        {
            t = t.AddSeconds(10);
            last = eval.Evaluate(cfg, IdleSnap(
                inputIdle: TimeSpan.FromMinutes(16.5),
                cpu: 3.0,
                gpu: 2.0,
                gpuCompute: 0.0) with { SampledUtc = t }, t);
        }
        Assert.Equal(HeuristicPhase.BackgroundWork, last!.Phase);
        Assert.True(last.ShouldHoldSystemAwake);

        // Stay quiet past EMA settle + 75s quiet confirm -> snaps to 2.5m post-job cooldown instead of full 10m timer
        for (var i = 0; i < 12; i++)
        {
            t = t.AddSeconds(10);
            last = eval.Evaluate(cfg, IdleSnap(
                inputIdle: TimeSpan.FromMinutes(20),
                cpu: 3.0,
                gpu: 2.0,
                gpuCompute: 0.0) with { SampledUtc = t }, t);
        }
        Assert.True(last!.IsPostJobCooldownActive);
        Assert.True(last.QuietTarget <= TimeSpan.FromMinutes(HeuristicAutoSleepEvaluator.PostJobSnapCooldownMinutesAc + 0.1));

        // Separately verify VideoEncode (headless NVENC encode with 0% CPU/3D) also holds BackgroundWork
        var evalEnc = new HeuristicAutoSleepEvaluator(CreateWarmTracker(T0));
        evalEnc.Reset(T0);
        HeuristicEvaluationResult? encRes = null;
        for (var i = 0; i < 12; i++)
        {
            encRes = evalEnc.Evaluate(cfg, IdleSnap(
                inputIdle: TimeSpan.FromMinutes(10),
                cpu: 3.0,
                gpu: 2.0,
                gpuVideoEncode: 55.0,
                topGpuProc: "HandBrake") with { SampledUtc = T0.AddSeconds((i + 1) * 10) }, T0.AddSeconds((i + 1) * 10));
        }
        Assert.Equal(HeuristicPhase.BackgroundWork, encRes!.Phase);
        Assert.True(encRes.ShouldHoldSystemAwake);
    }

    [Fact]
    public void GsmtcPausedMedia_NeverActsAsMediaHold_WhilePlayingFiniteVideoProvidesBoundedTimelineHint()
    {
        var tracker = CreateWarmTracker(T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);
        var cfg = new HeuristicConfig { EndMediaLeftPlaying = true, MediaLeftPlayingMinutes = 30 };

        // Paused YouTube tab in Chrome still holding a silent/stray WASAPI render session and video decode frame:
        // GSMTC reports Paused -> MUST NOT count as an active media hold!
        var pausedMedia = new MediaTransportSnapshot(
            HasSession: true,
            PlaybackStatus: MediaTransportPlaybackStatus.Paused,
            MediaType: MediaTransportType.Video,
            SourceAppId: "Chrome",
            Title: "Paused Video",
            TotalDuration: TimeSpan.FromMinutes(20),
            Position: TimeSpan.FromMinutes(5),
            TimelineLastUpdatedUtc: T0);

        var rPaused = eval.Evaluate(cfg, IdleSnap(
            inputIdle: TimeSpan.FromMinutes(6),
            audio: ["chrome"],
            foregroundApp: "chrome",
            gpuVideoDecode: 20.0,
            mediaTransport: pausedMedia), T0.AddSeconds(10));

        Assert.NotEqual(HeuristicPhase.ActiveUse, rPaused.Phase);
        Assert.DoesNotContain("audible audio", rPaused.HoldOrQuietReason, StringComparison.OrdinalIgnoreCase);

        // Playing finite video with 45 minutes left and fresh timeline: exposes bounded remaining + 5m grace hint
        // and extends cutoff cleanly beyond 30m default while video finishes.
        var evalPlay = new HeuristicAutoSleepEvaluator(CreateWarmTracker(T0));
        evalPlay.Reset(T0);
        var playTime = T0.AddMinutes(35);
        var playingFinite = new MediaTransportSnapshot(
            HasSession: true,
            PlaybackStatus: MediaTransportPlaybackStatus.Playing,
            MediaType: MediaTransportType.Video,
            SourceAppId: "vlc.exe",
            Title: "Feature Film",
            TotalDuration: TimeSpan.FromMinutes(100),
            Position: TimeSpan.FromMinutes(55),
            TimelineLastUpdatedUtc: playTime.AddSeconds(-10));

        var rFinite = evalPlay.Evaluate(cfg, IdleSnap(
            inputIdle: TimeSpan.FromMinutes(35),
            audio: ["vlc"],
            foregroundApp: "vlc",
            gpuVideoDecode: 25.0,
            mediaTransport: playingFinite) with { SampledUtc = playTime }, playTime);

        Assert.Equal(HeuristicPhase.ActiveUse, rFinite.Phase);
        Assert.True(rFinite.ShouldHoldSystemAwake);
        Assert.NotNull(rFinite.MediaTimelineHintRemaining);
        Assert.InRange(rFinite.MediaTimelineHintRemaining!.Value.TotalMinutes, 49.5, 50.5);

        // Stale or omitted browser duration falls back cleanly without breaking cutoff
        var staleBrowser = playingFinite with
        {
            SourceAppId = "MSEdge",
            TotalDuration = null,
            Position = null,
            TimelineLastUpdatedUtc = playTime.AddMinutes(-15)
        };
        var rStale = evalPlay.Evaluate(cfg, IdleSnap(
            inputIdle: TimeSpan.FromMinutes(35),
            audio: ["msedge"],
            foregroundApp: "msedge",
            mediaTransport: staleBrowser) with { SampledUtc = playTime.AddSeconds(10) }, playTime.AddSeconds(10));

        Assert.Null(rStale.MediaTimelineHintRemaining);
        Assert.Equal(HeuristicPhase.QuietObservation, rStale.Phase);
    }

    [Fact]
    public void ParentProcessAttribution_RollsUpWebViewAgentCompilersAndFfmpegToOwningApp()
    {
        var tree = new Dictionary<int, ProcessTreeNode>
        {
            [400] = new(400, 4, "explorer"),
            [1000] = new(1000, 400, "Teams"),
            [1001] = new(1001, 1000, "msedgewebview2.exe"),
            [2000] = new(2000, 400, "Battle.net"),
            [2001] = new(2001, 400, "agent.exe"), // Detached Battle.net Update Agent running alongside Battle.net
            [3000] = new(3000, 400, "devenv"),
            [3001] = new(3001, 3000, "MSBuild"),
            [3002] = new(3002, 3001, "conhost"),
            [3003] = new(3003, 3002, "cl.exe"),
            [4000] = new(4000, 400, "HandBrake"),
            [4001] = new(4001, 4000, "ffmpeg"),
            [5000] = new(5000, 400, "ffmpeg"), // Standalone ffmpeg CLI user ran directly
            [6000] = new(6000, 6001, "node"), // Cycle resilience check
            [6001] = new(6001, 6000, "pwsh"),
        };

        Assert.Equal("Teams", ParentProcessAttribution.ResolveOwnerProcessName(1001, tree), ignoreCase: true);
        Assert.Equal("battle.net", ParentProcessAttribution.ResolveOwnerProcessName(2001, tree), ignoreCase: true);
        Assert.Equal("devenv", ParentProcessAttribution.ResolveOwnerProcessName(3003, tree), ignoreCase: true);
        Assert.Equal("HandBrake", ParentProcessAttribution.ResolveOwnerProcessName(4001, tree), ignoreCase: true);
        Assert.Equal("ffmpeg", ParentProcessAttribution.ResolveOwnerProcessName(5000, tree), ignoreCase: true);
        Assert.Equal("node", ParentProcessAttribution.ResolveOwnerProcessName(6000, tree), ignoreCase: true);

        // Rollup aggregates split helper I/O so total Battle.net network download beats an unrelated app
        var rolled = ParentProcessAttribution.RollupIoSamples(
        [
            new ProcessIoSample(2000, "Battle.net", 100, 50, true),
            new ProcessIoSample(2001, "agent", 8_000, 400, true),
            new ProcessIoSample(1001, "msedgewebview2", 300, 20, true)
        ], tree);

        var ioResult = new IoAttribution().Attribute(rolled, diskKBps: 9_000);
        Assert.Equal("battle.net", ioResult.TopNetworkName, ignoreCase: true);
        Assert.True(ioResult.TopNetworkKBps >= 8_500);
    }

    [Fact]
    public void PresentationModeAndMultiUserSession_AreHardNonBypassableVetoes()
    {
        var eval = new HeuristicAutoSleepEvaluator(CreateWarmTracker(T0));
        eval.Reset(T0);
        var cfg = new HeuristicConfig { LowBatteryForceSleepPercent = 15, StuckDisplayRequestThresholdMinutes = 15 };

        // PresentationMode must still hold even when DisplayPowerState == Off AND battery is critically low!
        var rPres = eval.Evaluate(cfg, IdleSnap(
            inputIdle: TimeSpan.FromHours(2),
            notificationState: "PresentationMode",
            fullscreenApp: "POWERPNT",
            displayPowerState: DisplayState.Off,
            onBattery: true,
            batteryPercent: 7), T0.AddMinutes(90));

        Assert.Equal(HeuristicPhase.ActiveUse, rPres.Phase);
        Assert.True(rPres.ShouldHoldSystemAwake);
        Assert.False(rPres.IsLowBatterySafetyOverrideActive);
        Assert.StartsWith("presentation mode active", rPres.HoldOrQuietReason, StringComparison.Ordinal);

        // Multi-user WTSEnumerateSessions guard must veto sleep even when this user's session is locked and battery is low
        var evalWts = new HeuristicAutoSleepEvaluator(CreateWarmTracker(T0));
        evalWts.Reset(T0);
        var rWts = evalWts.Evaluate(cfg, IdleSnap(
            inputIdle: TimeSpan.FromMinutes(45),
            isSessionLocked: true,
            onBattery: true,
            batteryPercent: 8,
            hasOtherUser: true,
            otherUserName: "Alice"), T0.AddMinutes(45));

        Assert.Equal(HeuristicPhase.ActiveUse, rWts.Phase);
        Assert.True(rWts.ShouldHoldSystemAwake);
        Assert.False(rWts.IsLowBatterySafetyOverrideActive);
        Assert.Contains("Alice", rWts.HoldOrQuietReason, StringComparison.Ordinal);
    }

    [Fact]
    public void BluetoothAudioOutput_TurnsOffDisplayPromptlyWhileAddingSleepPatience()
    {
        Assert.False(WasapiAudioSessionProvider.IsBluetoothEndpoint(@"SWD\MMDEVAPI\{0.0.0.00000000}.{abc}", "Speakers (Realtek)"));
        Assert.False(WasapiAudioSessionProvider.IsBluetoothEndpoint(@"SWD\MMDEVAPI\HDAUDIO\FUNC_01&VEN_10EC", "Speakers (Realtek)"));
        Assert.True(WasapiAudioSessionProvider.IsBluetoothEndpoint(@"BTHENUM\{0000110b-0000-1000-8000-00805f9b34fb}", "Headphones"));
        Assert.True(WasapiAudioSessionProvider.IsBluetoothEndpoint(null, "WH-1000XM5 (Bluetooth)"));

        var eval = new HeuristicAutoSleepEvaluator(CreateWarmTracker(T0));
        eval.Reset(T0);
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Balanced, // DisplayOffMinutes = 5.0
            AllowDisplayOffDuringBackgroundWork = true,
            TurnOffDisplaysBeforeSleep = true,
            FollowWindowsTimers = false,
            EndMediaLeftPlaying = true,
            MediaLeftPlayingMinutes = 30
        };

        // At 6 min idle while listening via Bluetooth headphones (no video): display should turn off, system stays awake
        var rDisplayOff = eval.Evaluate(cfg, IdleSnap(
            inputIdle: TimeSpan.FromMinutes(6),
            audio: ["spotify"],
            isBluetoothAudio: true,
            displayPowerState: DisplayState.On), T0.AddSeconds(10));

        Assert.Equal(HeuristicPhase.ActiveUse, rDisplayOff.Phase);
        Assert.True(rDisplayOff.ShouldHoldSystemAwake);
        Assert.True(rDisplayOff.ShouldTurnOffDisplays);
        eval.MarkDisplayTurnedOff(T0.AddSeconds(10));

        // Still holds system awake at 35 min (> 30m default MediaLeftPlayingMinutes) because Bluetooth adds +15m patience (to 45m)
        var rStillHeld = eval.Evaluate(cfg, IdleSnap(
            inputIdle: TimeSpan.FromMinutes(35),
            audio: ["spotify"],
            isBluetoothAudio: true,
            displayPowerState: DisplayState.Off), T0.AddSeconds(20));

        Assert.Equal(HeuristicPhase.ActiveUse, rStillHeld.Phase);
        Assert.True(rStillHeld.ShouldHoldSystemAwake);
        Assert.False(rStillHeld.ShouldTurnOffDisplays);

        // When audio stops briefly, post-Bluetooth patience extends the quiet wait (+5m) while display remains off
        var rPostAudio = eval.Evaluate(cfg, IdleSnap(
            inputIdle: TimeSpan.FromMinutes(36),
            audio: [],
            isBluetoothAudio: false,
            displayPowerState: DisplayState.Off), T0.AddSeconds(35));

        Assert.Equal(HeuristicPhase.DisplayDimmed, rPostAudio.Phase);
        Assert.True(rPostAudio.QuietTarget >= TimeSpan.FromMinutes(14.5));
    }

    [Fact]
    public void SafeIoHoldsProtectWork_AndInstallerHoldHas50MinHardCap()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };

        // Uncapped Safe I/O signals: removable drive write, inbound SMB/media server, print spooler, Explorer file copy
        SafeIoHoldSnapshot[] uncappedHolds =
        [
            new(HasRemovableDriveWrite: true, RemovableDriveLabel: "E:"),
            new(HasInboundSmbOrMediaServerSession: true, InboundSessionLabel: "SMB client session"),
            new(HasActivePrintSpoolerJobs: true, PrintSpoolerJobCount: 2),
            new(HasActiveExplorerFileCopy: true)
        ];

        foreach (var hold in uncappedHolds)
        {
            var e = new HeuristicAutoSleepEvaluator(CreateWarmTracker(T0));
            e.Reset(T0);
            var r = e.Evaluate(cfg, IdleSnap(inputIdle: TimeSpan.FromMinutes(20), cpu: 3.0, safeIoHold: hold), T0.AddSeconds(10));
            Assert.Equal(HeuristicPhase.BackgroundWork, r.Phase);
            Assert.True(r.ShouldHoldSystemAwake);
        }

        // Installer hold (e.g. wedged TiWorker / Windows Update) holds up to 50m cap, then releases cleanly
        var evalInst = new HeuristicAutoSleepEvaluator(CreateWarmTracker(T0));
        evalInst.Reset(T0);
        var instHold = new SafeIoHoldSnapshot(HasActiveInstallerOrUpdate: true, ActiveInstallerProcessName: "TiWorker");

        var t = T0;
        HeuristicEvaluationResult? last = null;
        // 45 minutes -> still holding
        for (var i = 0; i < 45; i++)
        {
            t = t.AddMinutes(1);
            last = evalInst.Evaluate(cfg, IdleSnap(
                inputIdle: TimeSpan.FromMinutes(5 + i),
                cpu: 25.0,
                topCpuProc: "TiWorker",
                safeIoHold: instHold) with { SampledUtc = t }, t);
        }
        Assert.Equal(HeuristicPhase.BackgroundWork, last!.Phase);
        Assert.True(last.ShouldHoldSystemAwake);

        // Cross 50m cap -> installer hold releases and TiWorker CPU is dampened so sleep observation begins
        for (var i = 0; i < 6; i++)
        {
            t = t.AddMinutes(1);
            last = evalInst.Evaluate(cfg, IdleSnap(
                inputIdle: TimeSpan.FromMinutes(51 + i),
                cpu: 25.0,
                topCpuProc: "TiWorker",
                safeIoHold: instHold) with { SampledUtc = t }, t);
        }
        Assert.NotEqual(HeuristicPhase.BackgroundWork, last!.Phase);
        Assert.False(last.ShouldHoldSystemAwake);
    }

    [Fact]
    public async Task Coordinator_PresentationModeBlocksDisplay_WhileBluetoothAudioAllowsDisplayOff()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var settings = configStore.Load();
        settings.Mode = SleepControlMode.Heuristic;
        settings.Heuristic.Sensitivity = HeuristicSensitivity.Balanced;
        settings.Heuristic.AllowDisplayOffDuringBackgroundWork = true;
        settings.Heuristic.TurnOffDisplaysBeforeSleep = true;
        settings.Heuristic.FollowWindowsTimers = false;
        configStore.Save(settings, T0);

        var telemetry = new ScriptedTelemetryProvider(IdleSnap(
            inputIdle: TimeSpan.FromMinutes(10),
            notificationState: "PresentationMode",
            fullscreenApp: "POWERPNT",
            displayPowerState: DisplayState.Off));
        var power = new RecordingPowerController();
        var plan = new ActivePowerPlanInfo(Guid.NewGuid(), "Balanced", 1200, 600);
        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan, initialNowUtc: T0);

        await coord.TickAsync(T0.AddSeconds(5));
        Assert.Contains(power.Holds, h => h.BlockSleep && h.BlockDisplay);

        power.Holds.Clear();
        power.DisplayOffCount = 0;
        telemetry.Next = IdleSnap(
            inputIdle: TimeSpan.FromMinutes(6),
            audio: ["spotify"],
            isBluetoothAudio: true,
            displayPowerState: DisplayState.On);

        await coord.TickAsync(T0.AddSeconds(10));
        Assert.Contains(power.Holds, h => h.BlockSleep && !h.BlockDisplay);
        Assert.True(power.DisplayOffCount > 0);
    }

    [Fact]
    public void GsmtcFiniteVideo_WithConfiguredCutoffAbove240Min_DoesNotThrowClampException()
    {
        var eval = new HeuristicAutoSleepEvaluator(CreateWarmTracker(T0));
        eval.Reset(T0);
        var cfg = new HeuristicConfig
        {
            EndMediaLeftPlaying = true,
            MediaLeftPlayingMinutes = 300 // > 240m MediaTimelineMaxHintMinutes
        };
        var playTime = T0.AddMinutes(10);
        var finitePlaying = new MediaTransportSnapshot(
            HasSession: true,
            PlaybackStatus: MediaTransportPlaybackStatus.Playing,
            MediaType: MediaTransportType.Video,
            SourceAppId: "vlc.exe",
            Title: "Long Movie",
            TotalDuration: TimeSpan.FromMinutes(180),
            Position: TimeSpan.FromMinutes(20),
            TimelineLastUpdatedUtc: playTime.AddSeconds(-5));

        var ex = Record.Exception(() => eval.Evaluate(cfg, IdleSnap(
            inputIdle: TimeSpan.FromMinutes(10),
            audio: ["vlc"],
            foregroundApp: "vlc",
            gpuVideoDecode: 25.0,
            mediaTransport: finitePlaying) with { SampledUtc = playTime }, playTime));

        Assert.Null(ex);
    }

    [Fact]
    public void PostBluetoothAudioPatience_DoesNotTriggerWhenAudioStoppedWhileUserWasActive()
    {
        var eval = new HeuristicAutoSleepEvaluator(CreateWarmTracker(T0));
        eval.Reset(T0);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };

        // User is actively typing/moving mouse while listening to Bluetooth audio -> must NOT bank idle post-BT patience
        eval.Evaluate(cfg, IdleSnap(
            inputIdle: TimeSpan.FromSeconds(2),
            audio: ["spotify"],
            isBluetoothAudio: true), T0.AddSeconds(5));

        // Audio pauses and user later goes idle -> standard 10m Balanced quietTarget (not 15m post-BT patience)
        var rIdle = eval.Evaluate(cfg, IdleSnap(
            inputIdle: TimeSpan.FromMinutes(3),
            audio: [],
            isBluetoothAudio: false), T0.AddMinutes(3));

        Assert.Equal(HeuristicPhase.QuietObservation, rIdle.Phase);
        Assert.True(rIdle.QuietTarget < TimeSpan.FromMinutes(11.0), $"Expected < 11m, got {rIdle.QuietTarget.TotalMinutes:F1}m");
    }

    [Fact]
    public void SqliteBaselineReload_PreservesCaseInsensitiveComparersForBatteryAndContextSignals()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var tracker = CreateWarmTracker(T0);
        tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, 11.0, 2.5, 10.0, false, T0, [], BaselinePowerContext.Battery, PhysicalDisplayContext.ExternalMonitorConnected);
        tracker.State.ContextSignals["battery:internal:cpu"] = new SignalBaselineRecord
        {
            SignalKey = HeuristicBaselineTracker.KeyCpu,
            MedianP50 = 9.0,
            UpperP85 = 12.0,
            MadSpread = 1.5,
            QuietSampleMinutes = 10.0
        };
        tracker.RecordAppFeedback(["MyApp.exe"], cared: true, T0);
        tracker.RecordAppSleepOutcome("MyApp.exe", cameStraightBack: true, T0);
        configStore.SaveHeuristicBaseline(tracker.State, T0);

        var reloaded = configStore.LoadHeuristicBaseline();
        Assert.NotNull(reloaded);
        Assert.Equal(StringComparer.OrdinalIgnoreCase, reloaded!.Signals.Comparer);
        Assert.Equal(StringComparer.OrdinalIgnoreCase, reloaded.BatterySignals.Comparer);
        Assert.Equal(StringComparer.OrdinalIgnoreCase, reloaded.ContextSignals.Comparer);
        Assert.Equal(StringComparer.OrdinalIgnoreCase, reloaded.AppCare.Comparer);
        Assert.Equal(StringComparer.OrdinalIgnoreCase, reloaded.AppHabits.Comparer);

        Assert.True(reloaded.BatterySignals.ContainsKey("cpu"));
        Assert.True(reloaded.BatterySignals.ContainsKey("CPU"));
        Assert.True(reloaded.ContextSignals.ContainsKey("battery:internal:cpu"));
        Assert.True(reloaded.ContextSignals.ContainsKey("BATTERY:INTERNAL:CPU"));
        Assert.True(reloaded.AppCare.ContainsKey("MYAPP"));
        Assert.True(reloaded.AppHabits.ContainsKey("MYAPP"));
    }

    [Fact]
    public void SqliteBaselineReload_WithCaseCollidingKeys_MergesCleanlyWithoutWipingBaseline()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        const string legacyCollidingJson = """
            {
              "Signals": {
                "Cpu": { "SignalKey": "Cpu", "MedianP50": 3.5, "UpperP85": 7.0, "MadSpread": 1.5, "QuietSampleMinutes": 25.0 },
                "cpu": { "SignalKey": "Cpu", "MedianP50": 4.0, "UpperP85": 8.0, "MadSpread": 1.5, "QuietSampleMinutes": 30.0 }
              },
              "ContextSignals": {
                "battery:internal:cpu": { "SignalKey": "Cpu", "MedianP50": 2.5, "UpperP85": 6.0, "MadSpread": 1.2, "QuietSampleMinutes": 15.0 },
                "Battery:Internal:Cpu": { "SignalKey": "Cpu", "MedianP50": 3.0, "UpperP85": 6.5, "MadSpread": 1.2, "QuietSampleMinutes": 20.0 }
              },
              "AppCare": {
                "vivaldi": { "Care": 1.0, "Ignore": 0.0 },
                "Vivaldi": { "Care": 2.5, "Ignore": 0.0 }
              },
              "AppHabits": {
                "vivaldi": { "PatienceMinutes": 4.0 },
                "Vivaldi": { "PatienceMinutes": 8.0 }
              }
            }
            """;
        db.Store.SetAppSetting(SleepControlConfigStore.HeuristicBaselineKey, legacyCollidingJson, T0);

        var reloaded = configStore.LoadHeuristicBaseline();
        Assert.NotNull(reloaded);
        Assert.Equal(StringComparer.OrdinalIgnoreCase, reloaded!.Signals.Comparer);
        Assert.Equal(StringComparer.OrdinalIgnoreCase, reloaded.ContextSignals.Comparer);
        Assert.Equal(StringComparer.OrdinalIgnoreCase, reloaded.AppCare.Comparer);
        Assert.Equal(StringComparer.OrdinalIgnoreCase, reloaded.AppHabits.Comparer);
        Assert.Single(reloaded.Signals);
        Assert.Equal(4.0, reloaded.Signals["CPU"].MedianP50, 3);
        Assert.Equal(3.0, reloaded.ContextSignals["BATTERY:INTERNAL:CPU"].MedianP50, 3);
        Assert.Equal(2.5, reloaded.AppCare["vivaldi"].Care, 3);
        Assert.Equal(8.0, reloaded.AppHabits["VIVALDI"].PatienceMinutes, 3);
    }

    private sealed class ScriptedTelemetryProvider(SystemTelemetrySnapshot initial) : ISystemTelemetryProvider
    {
        public SystemTelemetrySnapshot Next { get; set; } = initial;

        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx, bool pollXInput, bool includeProcesses, bool pollAudioPlayback,
            bool pollFullscreen, bool pollSystemResources, IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan, bool pollGameDetection = false, GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75, bool pollRemoteSession = false) => Next;

        public IReadOnlyList<string> GetNetworkAdapterNames() => [];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class RecordingPowerController : ISystemPowerController
    {
        public List<(bool BlockSleep, bool BlockDisplay)> Holds { get; } = [];
        public int DisplayOffCount { get; set; }
        public string CurrentExecutionStateSummary => "None";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;

        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason)
        {
            Holds.Add((blockSleep, blockDisplay));
            return new PowerCommandResult(true, "SetThreadExecutionState");
        }

        public PowerCommandResult ClearKeepAwakeHold() => new(true, "Clear");

        public PowerCommandResult TurnOffDisplays()
        {
            DisplayOffCount++;
            return new PowerCommandResult(true, "TurnOffDisplays");
        }

        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action) => new(true, action.ToString());
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) => Task.FromResult(new PowerCommandResult(true, "Plan"));
        public void Dispose() { }
    }
}
