using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class Stage1OperationalAndCausalFixesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 20, 0, 0, TimeSpan.Zero);

    private static HeuristicConfig BalancedConfig() => new()
    {
        Sensitivity = HeuristicSensitivity.Balanced,
        SleepAction = PowerCompletionAction.Sleep,
        PreSleepWarningSeconds = 30,
        FollowWindowsTimers = false,
        EnableAdaptiveRoutineLearning = true,
        EnableGpuSignal = true,
        EnableDiskIoSignal = true,
        EnableGameDetection = true,
        RespectActiveRdpSession = true,
        EndMediaLeftPlaying = true,
        EnableLidClosedHotBagGuard = true,
        AllowDisplayOffDuringBackgroundWork = true,
        TurnOffDisplaysBeforeSleep = true
    };

    private static SystemTelemetrySnapshot Snap(
        DateTimeOffset at,
        TimeSpan idle,
        double cpu = 2.0,
        double gpu = 1.5,
        double gpu3D = 0.0,
        double gpuCompute = 0.0,
        double gpuEncode = 0.0,
        double gpuDecode = 0.0,
        double disk = 0.1,
        double netDown = 5.0,
        double netUp = 1.0,
        string? foregroundApp = "explorer",
        string? topCpu = null,
        string? topGpu = null,
        string? topNet = null,
        string? topDisk = null,
        GameDetectionSnapshot? game = null,
        IReadOnlyList<string>? audio = null,
        double maxAudioPeak = 0.0,
        IReadOnlyList<ExternalRequestInfo>? externalRequests = null,
        SafeIoHoldSnapshot? safeIoHold = null,
        bool hasBattery = false,
        bool isOnBattery = false,
        int? batteryPercent = 100,
        bool? isLidClosed = false,
        double? thermalCelsius = null,
        DisplayState displayState = DisplayState.On) =>
        new(
            SampledUtc: at,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: netDown + netUp,
            AdapterNetworkKBps: new Dictionary<string, double> { ["Ethernet"] = netDown + netUp },
            HasBattery: hasBattery,
            IsOnBattery: isOnBattery,
            BatteryPercent: batteryPercent,
            RunningProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            RawLastInputIdle: idle,
            KeyboardIdle: idle,
            MouseIdle: idle,
            ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false,
            CursorX: 100,
            CursorY: 100,
            LastCursorDeltaPx: 20,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: audio ?? [],
            MaxAudioPeakLevel: maxAudioPeak > 0 ? maxAudioPeak : (audio is { Count: > 0 } ? 0.35 : 0.0),
            IsFullscreenAppActive: false,
            FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications",
            HasActiveExternalBlockingRequests: externalRequests is { Count: > 0 },
            ActiveExternalRequestCallers: externalRequests?.Select(r => r.CallerName).ToList() ?? [],
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: externalRequests ?? [],
            GameDetection: game,
            ForegroundAppName: foregroundApp,
            TopCpuProcessName: topCpu,
            TopNetworkProcessName: topNet,
            TopNetworkKBps: topNet is null ? 0 : netDown + netUp,
            TopDiskProcessName: topDisk,
            TopDiskKBps: topDisk is null ? 0 : disk * 1024,
            NetworkUploadKBps: netUp,
            NetworkDownloadKBps: netDown,
            GpuVideoDecodePercent: gpuDecode,
            Gpu3DPercent: gpu3D,
            GpuComputePercent: gpuCompute,
            GpuVideoEncodePercent: gpuEncode,
            TopGpuProcessName: topGpu,
            IsLidClosed: isLidClosed,
            ThermalCelsius: thermalCelsius,
            DisplayPowerState: displayState,
            SafeIoHold: safeIoHold);

    [Fact]
    public void ExplorerCopyHold_ZeroIoStalenessCapReleasesAfterThreeMinutes()
    {
        var cfg = BalancedConfig();
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);

        var copyHold = new SafeIoHoldSnapshot(HasActiveExplorerFileCopy: true);

        // Immediately holds while < 3m even at low disk throughput
        var early = eval.Evaluate(cfg, Snap(T0.AddSeconds(10), TimeSpan.FromMinutes(15), disk: 0.0, netDown: 0.0, netUp: 0.0, safeIoHold: copyHold), T0.AddSeconds(10));
        Assert.Equal(HeuristicPhase.BackgroundWork, early.Phase);

        // Past 3 continuous minutes at zero disk/net I/O, releases the stale phantom dialog hold
        HeuristicEvaluationResult? last = null;
        for (var s = 20; s <= 300; s += 20)
        {
            last = eval.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromMinutes(15).Add(TimeSpan.FromSeconds(s)), disk: 0.0, netDown: 0.0, netUp: 0.0, safeIoHold: copyHold), T0.AddSeconds(s));
        }

        Assert.NotEqual(HeuristicPhase.BackgroundWork, last!.Phase);
    }

    [Fact]
    public void PreResumeSuspendGap_DoesNotInjectFakeQuietTimeOrTriggerBogusGhostWake()
    {
        var cfg = BalancedConfig();
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);

        eval.BeginPostWakeObservation(new LastWakeInfo(T0, "Unknown wake", "", "EventLog"), T0, cfg);
        eval.NotifySystemSuspending();

        // Simulate 16.6h S3 sleep gap where Evaluate runs before WM_POWERBROADCAST resume
        var afterSleep = T0.AddHours(16.6);
        var res = eval.Evaluate(cfg, Snap(afterSleep, TimeSpan.FromHours(16.6)), afterSleep);

        Assert.True(res.QuietElapsed < TimeSpan.FromSeconds(10), $"Expected reset quiet elapsed, got {res.QuietElapsed}");
        Assert.False(res.IsGhostWakeFastSleepActive);
        Assert.Empty(res.RecentGhostWakes ?? []);

        // Also test un-notified > 1h jump
        var eval2 = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval2.Reset(T0);
        eval2.BeginPostWakeObservation(new LastWakeInfo(T0, "Timer", "", "EventLog"), T0, cfg);
        var req = new ExternalRequestInfo("Realtek Audio", PowerRequestTypeFlags.System, false, CallerType.Driver, "DRIVER:realtek", IsSilentAudioDriverRequest: true);
        var res2 = eval2.Evaluate(cfg, Snap(afterSleep, TimeSpan.FromHours(16.6), externalRequests: [req]), afterSleep);

        Assert.True(res2.QuietElapsed < TimeSpan.FromSeconds(10));
        Assert.Empty(res2.ActiveMitigations ?? []);
        Assert.False(res2.IsGhostWakeFastSleepActive);
    }

    [Fact]
    public void AltTabbedBackgroundGame_StaysRecognizedPastGrace_EntersFallbackAndProtectsGpuWorkP50()
    {
        var cfg = BalancedConfig();
        cfg.UnattendedGameFallbackMinutes = 5;
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);

        var gameSnap = new GameDetectionSnapshot(true, false, GameDetectionLayer.GameFolder, "Wow", null, "Game library", true);

        // First active while playing WoW
        eval.Evaluate(cfg, Snap(T0.AddSeconds(10), TimeSpan.FromSeconds(2), gpu: 91, gpu3D: 91, foregroundApp: "Wow", topGpu: "Wow", game: gameSnap), T0.AddSeconds(10));

        // Alt-tabbed to Vivaldi; GameDetection drops after 75s grace while WoW keeps 91% 3D GPU
        HeuristicEvaluationResult? last = null;
        for (var s = 20; s <= 420; s += 20)
        {
            var at = T0.AddSeconds(s);
            var idle = TimeSpan.FromSeconds(s);
            last = eval.Evaluate(cfg, Snap(at, idle, gpu: 91, gpu3D: 91, foregroundApp: "vivaldi", topGpu: "Wow", game: null), at);
        }

        Assert.True(last!.IsUnattendedGameFallbackActive, $"Expected fallback, got phase={last.Phase}, reason={last.DecisionReason}");
        Assert.NotEqual(HeuristicPhase.BackgroundWork, last.Phase);
        Assert.True(eval.Tracker.GetRecord(HeuristicBaselineTracker.KeyGpu).WorkSampleMinutes <= 1.0);
    }

    [Fact]
    public void AbsenceCausalDecay_CleanFinishedJobNotPunished_AndEarlyBlipGetsMinimalBlame()
    {
        var cfg = BalancedConfig();

        // 1. Clean finished job >= 90s before sleep must NOT receive cared:false punishment
        var evalClean = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        evalClean.Reset(T0);
        for (var s = 0; s < 120; s += 10)
        {
            evalClean.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromMinutes(10), cpu: 65, topCpu: "blender"), T0.AddSeconds(s));
        }
        // 3 minutes of quiet idle after job finishes
        for (var s = 120; s < 300; s += 10)
        {
            evalClean.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromMinutes(15), cpu: 1.5), T0.AddSeconds(s));
        }
        evalClean.NoteSleepExecuted(T0.AddSeconds(300));
        evalClean.Reset(T0.AddHours(8));
        evalClean.BeginPostWakeObservation(new LastWakeInfo(T0.AddHours(8), "Keyboard", "", "Replay"), T0.AddHours(8), cfg);

        Assert.False(evalClean.Tracker.State.AppCare.ContainsKey("blender"));

        // 2. Brief 10s blip 15m (900s) before a premature sleep objection gets minimal blame (< 5% of normal 1.0 step)
        var evalBlip = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        evalBlip.Reset(T0);
        evalBlip.Evaluate(cfg, Snap(T0.AddSeconds(10), TimeSpan.FromMinutes(10), cpu: 65, topCpu: "syncblip"), T0.AddSeconds(10));
        for (var s = 20; s <= 920; s += 20)
        {
            evalBlip.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromMinutes(10 + s / 60.0), cpu: 1.5), T0.AddSeconds(s));
        }
        evalBlip.NoteSleepExecuted(T0.AddSeconds(920));
        var resumeAt = T0.AddSeconds(920).AddMinutes(1);
        evalBlip.Reset(resumeAt);
        evalBlip.BeginPostWakeObservation(new LastWakeInfo(resumeAt, "Keyboard", "", "Replay"), resumeAt, cfg);
        evalBlip.Evaluate(cfg, Snap(resumeAt.AddSeconds(30), TimeSpan.FromSeconds(1)), resumeAt.AddSeconds(30));

        var care = evalBlip.Tracker.State.AppCare.TryGetValue("syncblip", out var rec) ? rec.Care : 0.0;
        Assert.True(care < 0.05, $"Expected early 10s blip blame < 0.05, got {care:F4}");
    }

    [Fact]
    public void HillTrustScaling_EliminatesAsymptoteTrap_AndCoreNormalizesOwnerBusy()
    {
        var cfg = BalancedConfig();
        var tracker = new HeuristicBaselineTracker(null, T0);
        var netRec = tracker.GetRecord(HeuristicBaselineTracker.KeyNetworkDown);
        netRec.FeedbackMultiplier = 0.5; // Down-weighted: nominal 0.75 * 0.5 = 0.375 < HoldThreshold 0.45
        netRec.LastFeedbackUtc = T0;

        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        HeuristicEvaluationResult? last = null;
        for (var s = 0; s <= 180; s += 10)
        {
            last = eval.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromMinutes(15), netDown: 25_000.0), T0.AddSeconds(s));
        }

        var netRow = last!.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyNetworkDown);
        Assert.True(netRow.EffectiveContribution >= last.HoldThreshold, $"Down-weighted heavy download must still hold: contrib={netRow.EffectiveContribution}, hold={last.HoldThreshold}");

        Assert.True(HeuristicAutoSleepEvaluator.GetOwnerBusyCpuThreshold(32) < HeuristicAutoSleepEvaluator.GetOwnerBusyCpuThreshold(16));
        Assert.True(HeuristicAutoSleepEvaluator.GetOwnerBusyCpuThreshold(16) < HeuristicAutoSleepEvaluator.GetOwnerBusyCpuThreshold(8));
    }

    [Fact]
    public void ObserveQuietSample_TrueP85QuantileAndClosesPruningBlindSpot()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var notes = new List<string>();

        // 1. Feed skewed quiet samples (85% at 4.0, 15% at 9.0) — UpperP85 must track near 9.0, not overshoot
        for (var i = 0; i < 400; i++)
        {
            var val = i % 20 < 17 ? 4.0 : 9.0;
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, val, 2.5, 1.0, false, T0.AddMinutes(i), notes);
        }
        var cpuRec = tracker.GetRecord(HeuristicBaselineTracker.KeyCpu);
        Assert.InRange(cpuRec.UpperP85, 7.0, 11.5);

        // 2. Uncorroborated chatter above HoldThreshold after warm-up prunes cleanly instead of sitting in blind spot
        var chatterTracker = new HeuristicBaselineTracker(null, T0);
        for (var i = 0; i < 20; i++)
        {
            chatterTracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkDown, 10.0, 2.5, 1.0, false, T0.AddMinutes(i), notes);
        }
        var thresh = chatterTracker.ComputeEffectiveThreshold(HeuristicBaselineTracker.KeyNetworkDown, 2.5);
        for (var i = 20; i < 60; i++)
        {
            chatterTracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkDown, thresh * 1.15, 2.5, 1.0, false, T0.AddMinutes(i), notes);
        }
        Assert.True(chatterTracker.GetRecord(HeuristicBaselineTracker.KeyNetworkDown).IsPruned);
    }

    [Fact]
    public void CleanDisplayOff_DecaysEarnedDisplayPatience()
    {
        var cfg = BalancedConfig();
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);

        // Quick wake after 5s earns display patience
        eval.MarkDisplayTurnedOff(T0, ActivityFlags.Normal, "obsidian", wasExplicitDeparture: false);
        eval.Evaluate(cfg, Snap(T0.AddSeconds(5), TimeSpan.FromSeconds(0), foregroundApp: "obsidian"), T0.AddSeconds(5));
        var earned = eval.DisplayExtraPatienceMinutes;
        Assert.True(earned > 0.0);

        // Clean display-off lasting >= 60s decays patience on NoteSleepExecuted
        eval.MarkDisplayTurnedOff(T0.AddMinutes(1), ActivityFlags.Normal, "obsidian", wasExplicitDeparture: false);
        eval.NoteSleepExecuted(T0.AddMinutes(3));
        Assert.True(eval.DisplayExtraPatienceMinutes < earned);
    }

    [Fact]
    public void OvernightPendingAway_KnownSuspend96h_AndScopedDaypartCalibration()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);

        // PendingAway survives a 90s post-resume wake delay
        tracker.ObserveAwayTick(T0, TimeSpan.FromMinutes(15), false, false, false, false);
        var wakeTime = T0.AddHours(8);
        var recorded = tracker.ObserveAwayTick(wakeTime, TimeSpan.FromSeconds(90), false, false, false, false);
        Assert.NotNull(recorded);
        Assert.True(recorded!.Duration.TotalHours >= 7.5);

        // Unknown 30h offline gap rejected; known system suspend 30h credited
        Assert.Equal(0.0, tracker.ObserveOfflineOrSleepGap(T0, T0.AddHours(30), isKnownSystemSuspend: false));
        Assert.Equal(1800.0, tracker.ObserveOfflineOrSleepGap(T0, T0.AddHours(30), isKnownSystemSuspend: true), 1);

        // Scoped daypart calibration decays ONLY the affected 6-hour window (morning 06-11), not evening (18-23)
        var calTracker = new HeuristicBaselineTracker(null, T0);
        var localMorning = new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero).ToLocalTime();
        var morningUtc = new DateTimeOffset(localMorning.Year, localMorning.Month, localMorning.Day, 9, 0, 0, TimeSpan.Zero)
            .Add(-TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow));
        var eveningUtc = morningUtc.AddHours(11); // 20:00 local

        for (var i = 0; i < 8; i++)
        {
            calTracker.RecordAway(new RecordedAway(morningUtc.AddDays(-i), TimeSpan.FromMinutes(5), AwayContext.Normal), morningUtc);
            calTracker.RecordAway(new RecordedAway(eveningUtc.AddDays(-i), TimeSpan.FromMinutes(15), AwayContext.Normal), eveningUtc);
        }
        var eveningBefore = Enumerable.Range(18 * AwayBuckets.Count, 6 * AwayBuckets.Count)
            .Sum(idx => calTracker.State.Routine.AwayCounts[idx]);

        // 8 consecutive much-longer morning breaks trigger daypart-scoped relearn
        for (var i = 0; i < 8; i++)
        {
            calTracker.RecordAway(new RecordedAway(morningUtc.AddHours(0), TimeSpan.FromHours(4), AwayContext.Normal), morningUtc.AddHours(5));
        }

        var eveningAfter = Enumerable.Range(18 * AwayBuckets.Count, 6 * AwayBuckets.Count)
            .Sum(idx => calTracker.State.Routine.AwayCounts[idx]);
        Assert.True(eveningAfter >= eveningBefore * 0.9, $"Evening bucket must not be wiped by morning skew: before={eveningBefore:F2}, after={eveningAfter:F2}");
    }

    [Fact]
    public void HotBagThermalGuard_TriggersOnSustained80CWithZeroRise()
    {
        var guard = new HotBagThermalGuard();
        var s1 = Snap(T0, TimeSpan.FromMinutes(2), hasBattery: true, isOnBattery: true, batteryPercent: 80, isLidClosed: true, thermalCelsius: 82.0);
        var s2 = Snap(T0.AddSeconds(70), TimeSpan.FromMinutes(3), hasBattery: true, isOnBattery: true, batteryPercent: 80, isLidClosed: true, thermalCelsius: 82.0);

        Assert.False(guard.Evaluate(s1, TimeSpan.FromMinutes(2), T0, enabled: true).IsTriggered);
        var triggered = guard.Evaluate(s2, TimeSpan.FromMinutes(3), T0.AddSeconds(70), enabled: true);
        Assert.True(triggered.IsTriggered);
        Assert.Contains("sustained", triggered.Reason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IoAttribution_ScopesPerPidWithoutBlacklistingNewPid()
    {
        var io = new IoAttribution();
        var oldPython = new ProcessIoSample(3496, "python", ReadWriteKBps: 2450, OtherKBps: 0, HasNetworkConnection: false);
        var newPython = new ProcessIoSample(5001, "python", ReadWriteKBps: 2450, OtherKBps: 0, HasNetworkConnection: false);

        io.Attribute([oldPython], diskKBps: 100);
        io.Attribute([oldPython], diskKBps: 100);

        Assert.True(io.IsNotDisk(3496, "python"));
        Assert.False(io.IsNotDisk(5001, "python"));
        Assert.Equal(0.0, io.OwnerIoKBps(oldPython));
        Assert.Equal(2450.0, io.OwnerIoKBps(newPython));
    }

    [Fact]
    public void AudioAndDaemonFixes_FilterAudiodg_DominantMediaShare_ChronicSilentDriver_AndResidentDaemon()
    {
        // 1. Standalone audiodg.exe (< 0.01 peak) filtered -> does not veto sleep
        var cfg = BalancedConfig();
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        var audiodgSnap = Snap(T0.AddSeconds(10), TimeSpan.FromMinutes(15), audio: ["audiodg.exe"], maxAudioPeak: 0.002);
        var audiodgRes = eval.Evaluate(cfg, audiodgSnap, T0.AddSeconds(10));
        Assert.NotEqual(HeuristicPhase.ActiveUse, audiodgRes.Phase);

        // 2. Brief sound during long walk-away keeps AwayContext.Normal
        var mediaTracker = new HeuristicBaselineTracker(null, T0);
        mediaTracker.ObserveAwayTick(T0, TimeSpan.FromMinutes(2), false, false, true, false);
        for (var m = 1; m <= 20; m++)
        {
            mediaTracker.ObserveAwayTick(T0.AddMinutes(m), TimeSpan.FromMinutes(2 + m), false, false, isMediaPlaying: m == 1, false);
        }
        var done = mediaTracker.ObserveAwayTick(T0.AddMinutes(21), TimeSpan.FromSeconds(5), false, false, false, false);
        Assert.Equal(AwayContext.Normal, done!.Context);

        // 3. Silent audio driver quiet timer NOT reset by unrelated CPU/disk blips, and repeat offender uses 2m cutoff
        var mitigations = new HeuristicMitigationStoreState();
        mitigations.WakelockHistory["DRIVER:steelseries_sonar"] = new WakelockVerdictHistory
        {
            StuckVerdicts = 2,
            LastStuckUtc = T0.AddDays(-1)
        };
        var sonarEval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0), mitigations);
        sonarEval.Reset(T0);
        var sonarReq = new ExternalRequestInfo(
            "SteelSeries Sonar Virtual Audio Device",
            PowerRequestTypeFlags.System,
            false,
            CallerType.Driver,
            "DRIVER:steelseries_sonar",
            Reason: "Audio stream");

        for (var s = 10; s <= 150; s += 10)
        {
            // Unrelated heavy CPU blip every tick must NOT reset silent Sonar driver
            sonarEval.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromMinutes(15), cpu: 65, topCpu: "blender", externalRequests: [sonarReq]), T0.AddSeconds(s));
        }
        Assert.Single(sonarEval.Mitigations.ActiveMitigations);

        // 4. Scattered all-day tray daemon flagged IsAlwaysResidentDaemon and excluded from RecurringJobs
        var daemonTracker = new HeuristicBaselineTracker(null, T0);
        for (var h = 0; h < 8; h++)
        {
            daemonTracker.ObserveProcessDuty("HASS.Agent", T0.AddHours(h), completedShortBurst: true);
        }
        Assert.True(daemonTracker.IsAlwaysResidentDaemon("HASS.Agent", T0.AddHours(8)));
        daemonTracker.RecordJobStart("HASS.Agent", T0.AddHours(9));
        Assert.False(daemonTracker.State.RecurringJobs.ContainsKey("hass.agent"));
    }
}
