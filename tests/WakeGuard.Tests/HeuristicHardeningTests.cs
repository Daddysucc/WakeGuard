using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class HeuristicHardeningTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    private sealed class ConfigurableTelemetryProvider : ISystemTelemetryProvider
    {
        public double CpuPercent { get; set; } = 2.0;
        public double GpuPercent { get; set; } = 1.5;
        public double TotalNetworkKBps { get; set; } = 10.0;
        public double DiskIoMBps { get; set; } = 0.2;
        public bool HasBattery { get; set; }
        public bool IsOnBattery { get; set; }
        public int BatteryPercent { get; set; } = 100;
        public TimeSpan KeyboardIdle { get; set; } = TimeSpan.FromMinutes(10);
        public TimeSpan MouseIdle { get; set; } = TimeSpan.FromMinutes(10);
        public TimeSpan ControllerIdle { get; set; } = TimeSpan.MaxValue;
        public bool HasConnectedController { get; set; }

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
            var raw = KeyboardIdle < MouseIdle ? KeyboardIdle : MouseIdle;
            var callers = activeExternalRequests.Select(r => r.CallerName).ToList();
            return new SystemTelemetrySnapshot(
                SampledUtc: DateTimeOffset.UtcNow,
                CpuUsagePercent: CpuPercent,
                TotalNetworkKBps: TotalNetworkKBps,
                AdapterNetworkKBps: new Dictionary<string, double>(),
                HasBattery: HasBattery,
                IsOnBattery: IsOnBattery,
                BatteryPercent: BatteryPercent,
                RunningProcessNames: new HashSet<string>(),
                RawLastInputIdle: raw,
                KeyboardIdle: KeyboardIdle,
                MouseIdle: MouseIdle,
                ControllerIdle: pollXInput ? ControllerIdle : TimeSpan.MaxValue,
                HasConnectedController: pollXInput && HasConnectedController,
                CursorX: 100,
                CursorY: 100,
                LastCursorDeltaPx: 0,
                LastMouseMoveIgnoredAsJitter: false,
                ActiveAudioPlaybackApps: [],
                MaxAudioPeakLevel: 0,
                IsFullscreenAppActive: false,
                FullscreenAppName: null,
                UserNotificationStateText: "AcceptsNotifications",
                HasActiveExternalBlockingRequests: callers.Count > 0,
                ActiveExternalRequestCallers: callers,
                ActivePowerPlanGuid: activePlan?.SchemeGuid,
                ActivePowerPlanName: activePlan?.SchemeName ?? "Balanced",
                GpuUsagePercent: pollSystemResources ? GpuPercent : 0,
                IsGpuTelemetryAvailable: pollSystemResources,
                DiskIoMBps: pollSystemResources ? DiskIoMBps : 0,
                IsDiskTelemetryAvailable: pollSystemResources,
                ExternalRequests: activeExternalRequests,
                ActivePowerPlanSleepTimeoutSeconds: activePlan is { } p ? (int)p.SleepTimeoutSeconds : null,
                ActivePowerPlanDisplayTimeoutSeconds: activePlan is { } pd ? (int)pd.DisplayTimeoutSeconds : null);
        }

        public IReadOnlyList<string> GetNetworkAdapterNames() => [];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class StubPowerController : ISystemPowerController
    {
        public bool HibernateSupported { get; set; } = true;
        public bool ModernStandbySupported { get; set; }
        public List<PowerCompletionAction> ExecutedActions { get; } = [];
        public List<(bool Sleep, bool Display, bool Shutdown)> AppliedHolds { get; } = [];
        public string CurrentExecutionStateSummary { get; private set; } = "ES_CONTINUOUS (None)";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;

        public bool IsHibernateAvailable() => HibernateSupported;
        public bool IsModernStandbyS0ix() => ModernStandbySupported;

        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason)
        {
            AppliedHolds.Add((blockSleep, blockDisplay, blockInteractiveShutdown));
            CurrentExecutionStateSummary = blockSleep ? "ES_CONTINUOUS | ES_SYSTEM_REQUIRED" : "ES_CONTINUOUS";
            return new PowerCommandResult(true, CurrentExecutionStateSummary);
        }

        public PowerCommandResult ClearKeepAwakeHold()
        {
            CurrentExecutionStateSummary = "ES_CONTINUOUS (None)";
            return new PowerCommandResult(true, CurrentExecutionStateSummary);
        }

        public PowerCommandResult TurnOffDisplays() => new(true, "FAKE_TurnOffDisplays");

        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action)
        {
            ExecutedActions.Add(action);
            return new PowerCommandResult(true, $"FAKE_{action}");
        }

        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, $"FAKE_Plan({schemeGuid:D})"));

        public void Dispose() { }
    }

    private static SystemTelemetrySnapshot MakeTelemetry(
        double cpu = 2.0,
        double gpu = 1.5,
        double net = 10.0,
        double disk = 0.2,
        TimeSpan? kbIdle = null,
        TimeSpan? mouseIdle = null,
        bool hasController = false,
        TimeSpan? controllerIdle = null,
        bool hasBattery = false,
        bool isOnBattery = false,
        int batteryPercent = 100,
        int? osSleepTimeoutSec = null,
        IReadOnlyList<string>? micApps = null,
        IEnumerable<ExternalRequestInfo>? externalReqs = null)
    {
        var kb = kbIdle ?? TimeSpan.FromMinutes(10);
        var ms = mouseIdle ?? TimeSpan.FromMinutes(10);
        var reqList = externalReqs?.ToList() ?? [];
        return new SystemTelemetrySnapshot(
            SampledUtc: T0,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: net,
            AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: hasBattery,
            IsOnBattery: isOnBattery,
            BatteryPercent: batteryPercent,
            RunningProcessNames: new HashSet<string>(),
            RawLastInputIdle: kb < ms ? kb : ms,
            KeyboardIdle: kb,
            MouseIdle: ms,
            ControllerIdle: controllerIdle ?? TimeSpan.MaxValue,
            HasConnectedController: hasController,
            CursorX: 100,
            CursorY: 100,
            LastCursorDeltaPx: 0,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: [],
            MaxAudioPeakLevel: 0,
            IsFullscreenAppActive: false,
            FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications",
            HasActiveExternalBlockingRequests: reqList.Count > 0,
            ActiveExternalRequestCallers: reqList.Select(r => r.CallerName).ToList(),
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: reqList,
            ActiveMicCaptureApps: micApps,
            ActivePowerPlanSleepTimeoutSeconds: osSleepTimeoutSec);
    }

    [Fact]
    public void BaselineTracker_DisabledSignalDoesNotBlockWarmupMaturity_AndElevatedIdleAdapts()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Conservative,
            EnableDiskIoSignal = false,
            EnableGpuSignal = false
        };
        eval.Reset(T0);

        // PC idles slightly above default P85*2.2 (13.2%), e.g., 14.5% CPU; should adapt upward during warm-up rather than self-pruning!
        HeuristicEvaluationResult? last = null;
        for (var i = 1; i <= 24; i++)
        {
            last = eval.Evaluate(cfg, MakeTelemetry(cpu: 14.5, net: 20.0), T0.AddMinutes(i));
        }

        Assert.NotNull(last);
        Assert.False(last!.IsWarmingUp);
        Assert.Equal(100, last.BaselineMaturityPercent);
        var cpuRec = tracker.GetRecord(HeuristicBaselineTracker.KeyCpu);
        Assert.False(cpuRec.IsPruned);
        Assert.True(cpuRec.MedianP50 > 5.0);
        Assert.True(cpuRec.UpperP85 > 10.0);
    }

    [Fact]
    public void ExternalRequest_DoesNotFreezeBaselineLearningOrPruning()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative };
        eval.Reset(T0);

        // One active external request + one noisy signal (Disk I/O = 20 MB/s) -> should still prune Disk I/O and learn CPU!
        var req = new[] { new ExternalRequestInfo("sync-svc", PowerRequestTypeFlags.System, false) };
        for (var i = 1; i <= 15; i++)
        {
            eval.Evaluate(cfg, MakeTelemetry(cpu: 3.0, net: 15.0, disk: 20.0, gpu: 1.5, externalReqs: req), T0.AddMinutes(i * 2));
        }

        Assert.True(tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).QuietSampleMinutes >= 20.0);
        Assert.True(tracker.GetRecord(HeuristicBaselineTracker.KeyDiskIo).IsPruned);
    }

    [Fact]
    public void PrunedSignalDuringWarmup_ReportsPrunedStatus_NotWarmingUp()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        tracker.GetRecord(HeuristicBaselineTracker.KeyDiskIo).IsPruned = true;
        tracker.GetRecord(HeuristicBaselineTracker.KeyDiskIo).ReliabilityWeight = 0.1;

        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);
        var res = eval.Evaluate(new HeuristicConfig(), MakeTelemetry(), T0.AddSeconds(5));

        Assert.True(res.IsWarmingUp);
        var diskRow = res.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyDiskIo);
        Assert.Equal(SignalReliabilityStatus.Pruned, diskRow.Status);
    }

    [Fact]
    public void CompositeScore_SingleWorkloadHoldsInResponsiveMode_AndPruningDoesNotDoubleSensitivity()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Responsive };
        eval.Reset(T0);

        // Single sustained Network transfer at ~250 KB/s (above Responsive threshold 60*2.8 = 168 KB/s) with all else quiet
        HeuristicEvaluationResult? res = null;
        for (var i = 1; i <= 4; i++)
        {
            res = eval.Evaluate(cfg, MakeTelemetry(net: 250.0), T0.AddMinutes(i));
        }
        Assert.Equal(HeuristicPhase.BackgroundWork, res!.Phase);
        Assert.True(res.ShouldHoldSystemAwake);

        // Prune 2 signals and test mild sub-threshold CPU chatter (e.g. 10% vs Balanced 15% threshold) -> must NOT become 2x oversensitive
        tracker.GetRecord(HeuristicBaselineTracker.KeyGpu).IsPruned = true;
        tracker.GetRecord(HeuristicBaselineTracker.KeyDiskIo).IsPruned = true;
        var evalPruned = new HeuristicAutoSleepEvaluator(tracker);
        evalPruned.Reset(T0);

        var mild = evalPruned.Evaluate(new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced }, MakeTelemetry(cpu: 10.0), T0.AddMinutes(5));
        Assert.Equal(HeuristicPhase.QuietObservation, mild.Phase);
    }

    [Fact]
    public void LeakyBucketQuietDecay_PeriodicShortBurstsDoNotStarveSleep_WhileSustainedWorkResets()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative }; // 15m target
        eval.Reset(T0);

        // Accumulate 10 minutes of quiet
        var q10 = eval.Evaluate(cfg, MakeTelemetry(), T0.AddMinutes(10));
        Assert.Equal(TimeSpan.FromMinutes(10), q10.QuietElapsed);

        // Periodic 30-second Defender/indexer CPU+Disk burst -> decays quiet slowly (by 2x = 1m, not wiped to 0!)
        for (var sec = 10; sec <= 30; sec += 10)
        {
            eval.Evaluate(cfg, MakeTelemetry(cpu: 70.0, disk: 30.0), T0.AddMinutes(10).AddSeconds(sec));
        }

        // Return to quiet and let EMA settle
        var postBurst = eval.Evaluate(cfg, MakeTelemetry(), T0.AddMinutes(13));
        Assert.Equal(HeuristicPhase.QuietObservation, postBurst.Phase);
        Assert.True(postBurst.QuietElapsed >= TimeSpan.FromMinutes(8));

        // Finish remaining ~7 minutes -> reaches sleep!
        var sleepRes = eval.Evaluate(cfg, MakeTelemetry(), T0.AddMinutes(21));
        Assert.True(sleepRes.ShouldTriggerSleepWarning);
    }

    [Fact]
    public async Task TurnOffDisplaysSleepAction_DoesNotInflateSessionPatience()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var telemetry = new ConfigurableTelemetryProvider();
        var power = new StubPowerController();
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);

        var cfg = configStore.Load();
        cfg.Mode = SleepControlMode.Heuristic;
        cfg.Heuristic.Sensitivity = HeuristicSensitivity.Responsive; // 5m
        cfg.Heuristic.SleepAction = PowerCompletionAction.TurnOffDisplays;
        configStore.Save(cfg, T0);

        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan,
            _ => Task.FromResult(CountdownOutcome.Confirmed), initialNowUtc: T0);

        await coord.TickAsync(T0.AddMinutes(6));
        var next = await coord.TickAsync(T0.AddMinutes(7));
        Assert.Equal(TimeSpan.FromMinutes(5), next.HeuristicEval!.QuietTarget);
        Assert.Equal(0.0, next.HeuristicEval!.SessionExtraPatienceMinutes);
    }

    [Fact]
    public void RepeatedIdleRenewals_ResetWhenUserReturns_PreventingCrossSessionFalseStrikes()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { StuckRequestThresholdMinutes = 45 };
        eval.Reset(T0);

        var req = new[] { new ExternalRequestInfo("transient-backup.exe", PowerRequestTypeFlags.System, false) };

        // Session 1: 8m idle hold
        eval.Evaluate(cfg, MakeTelemetry(externalReqs: req), T0.AddMinutes(8));
        // User returns briefly
        eval.Evaluate(cfg, MakeTelemetry(kbIdle: TimeSpan.FromSeconds(1), externalReqs: req), T0.AddMinutes(9));

        // Session 2: 8m idle hold
        eval.Evaluate(cfg, MakeTelemetry(externalReqs: req), T0.AddMinutes(18));
        // User returns briefly
        eval.Evaluate(cfg, MakeTelemetry(kbIdle: TimeSpan.FromSeconds(1), externalReqs: req), T0.AddMinutes(19));

        // Session 3: 8m idle hold -> MUST still be honored normally (not treated as 3x cumulative across user sessions)
        var s3 = eval.Evaluate(cfg, MakeTelemetry(externalReqs: req), T0.AddMinutes(28));
        Assert.Empty(s3.ActiveMitigations!);
        Assert.False(s3.ShouldTriggerSleepWarning);
        Assert.Contains("Waiting on wakelock", s3.HoldOrQuietReason);
    }

    [Fact]
    public void MatchesGameProcess_DoesNotFalseMatchShortSubstrings()
    {
        Assert.True(HeuristicAutoSleepEvaluator.MatchesGameProcess("Cyberpunk2077.exe", "cyberpunk2077"));
        Assert.True(HeuristicAutoSleepEvaluator.MatchesGameProcess("Paused Game (rust)", "rust"));
        Assert.False(HeuristicAutoSleepEvaluator.MatchesGameProcess("rust-analyzer.exe", "rust"));
        Assert.False(HeuristicAutoSleepEvaluator.MatchesGameProcess("code.exe", "cod"));
        Assert.False(HeuristicAutoSleepEvaluator.MatchesGameProcess("benchmark.exe", "ark"));
        Assert.False(HeuristicAutoSleepEvaluator.MatchesGameProcess("everything.exe", "eve"));
    }

    [Fact]
    public void XInputActivityTracker_IgnoresDriftingStaticStickAfterGrace_DetectsRealMovement()
    {
        var tracker = new InputIdleFilter.XInputActivityTracker();
        Span<InputIdleFilter.XInputActivityTracker.PadState?> slots = stackalloc InputIdleFilter.XInputActivityTracker.PadState?[4];

        // Controller rests face-down with static 8000 thumbstick displacement (packet frozen)
        slots[0] = new InputIdleFilter.XInputActivityTracker.PadState(100, 0, 0, 0, 8000, 0, 0, 0);
        var idle0 = tracker.Update(slots, T0, out var connected0);
        Assert.True(connected0);
        Assert.Equal(TimeSpan.Zero, idle0);

        // Within 20s bounded hold, static stick still counts; once past 20s with ZERO change, idle advances!
        tracker.Update(slots, T0.AddSeconds(15), out _);
        var idleAfterDrift = tracker.Update(slots, T0.AddSeconds(30), out _);
        Assert.True(idleAfterDrift >= TimeSpan.FromSeconds(9));

        // Real thumbstick movement resets controller idle immediately to Zero
        slots[0] = new InputIdleFilter.XInputActivityTracker.PadState(101, 0, 0, 0, 22000, 0, 0, 0);
        var idleMove = tracker.Update(slots, T0.AddSeconds(31), out _);
        Assert.Equal(TimeSpan.Zero, idleMove);
    }

    [Fact]
    public void AudioSessionInfo_MutedOrZeroVolumeOrSubThreshold_IsSilent()
    {
        Assert.Equal(AudioSessionActivity.Silent, new AudioSessionInfo(1, "app", null, "ep", "Spk", null, 0.001f).Activity);
        Assert.Equal(AudioSessionActivity.Silent, new AudioSessionInfo(1, "app", null, "ep", "Spk", null, 0.5f, IsMuted: true).Activity);
        Assert.Equal(AudioSessionActivity.Silent, new AudioSessionInfo(1, "app", null, "ep", "Spk", null, 0.5f, IsMuted: false, SessionVolume: 0.0f).Activity);
        Assert.Equal(AudioSessionActivity.Playing, new AudioSessionInfo(1, "app", null, "ep", "Spk", null, 0.05f, IsMuted: false, SessionVolume: 0.8f).Activity);
    }

    [Fact]
    public void Heuristic_HoldsSystemAwake_WhenOsSleepTimeoutShorterThanQuietTarget_OrControllerOrMicActive()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative }; // 15m quiet
        eval.Reset(T0);

        // 1. OS power plan has 3m sleep timeout -> QuietObservation must hold ES_SYSTEM_REQUIRED and emit conflict note!
        var shortOs = eval.Evaluate(cfg, MakeTelemetry(osSleepTimeoutSec: 180), T0.AddMinutes(5));
        Assert.Equal(HeuristicPhase.QuietObservation, shortOs.Phase);
        Assert.True(shortOs.ShouldHoldSystemAwake);
        Assert.NotNull(shortOs.PowerPlanConflictNote);

        // 2. Active game controller input holds ActiveUse + ShouldHoldSystemAwake (so Windows doesn't sleep during gamepad play)
        var ctrl = eval.Evaluate(cfg, MakeTelemetry(hasController: true, controllerIdle: TimeSpan.FromSeconds(5), osSleepTimeoutSec: 1800), T0.AddMinutes(6));
        Assert.Equal(HeuristicPhase.ActiveUse, ctrl.Phase);
        Assert.True(ctrl.ShouldHoldSystemAwake);

        // 3. Active microphone call triggers ActiveUse Tier-1 veto + ShouldHoldSystemAwake
        var mic = eval.Evaluate(cfg, MakeTelemetry(micApps: ["Teams.exe"], osSleepTimeoutSec: 1800), T0.AddMinutes(7));
        Assert.Equal(HeuristicPhase.ActiveUse, mic.Phase);
        Assert.True(mic.ShouldHoldSystemAwake);
        Assert.Contains("microphone", mic.PlainEnglishSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PostGhostWakeFastSleep_LowBatteryOverride_AndPatienceDecay()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Conservative, // 15m normal
            PostGhostWakeFastSleepMinutes = 2,
            GhostWakeObservationMinutes = 3,
            LowBatteryForceSleepPercent = 15
        };
        eval.Reset(T0);

        // 1. Ghost wake confirmed after 3m obs -> fast re-sleep triggers cleanly without waiting full 15m
        eval.BeginPostWakeObservation(new LastWakeInfo(T0, "USB Hub", "", "EventLog"), T0, cfg);
        eval.Evaluate(cfg, MakeTelemetry(), T0.AddMinutes(2));
        var afterObs = eval.Evaluate(cfg, MakeTelemetry(), T0.AddMinutes(4));
        Assert.True(afterObs.IsGhostWakeFastSleepActive);
        Assert.True(afterObs.ShouldTriggerSleepWarning);

        // 2. Session patience decays during active use
        eval.Reset(T0);
        eval.RecordUserCancelOrDelay(TimeSpan.FromMinutes(1), T0);
        var afterActiveHour = eval.Evaluate(cfg, MakeTelemetry(kbIdle: TimeSpan.FromSeconds(1)), T0.AddMinutes(60));
        Assert.InRange(afterActiveHour.SessionExtraPatienceMinutes, 0.0, 0.1);

        // 3. Low battery safety override bypasses BackgroundWork hold and caps target to 2m
        eval.Reset(T0);
        var lowBatt1 = eval.Evaluate(cfg, MakeTelemetry(cpu: 85.0, hasBattery: true, isOnBattery: true, batteryPercent: 10, kbIdle: TimeSpan.FromMinutes(5)), T0.AddMinutes(1));
        Assert.True(lowBatt1.IsLowBatterySafetyOverrideActive);
        Assert.NotEqual(HeuristicPhase.BackgroundWork, lowBatt1.Phase);
        var lowBattSleep = eval.Evaluate(cfg, MakeTelemetry(cpu: 85.0, hasBattery: true, isOnBattery: true, batteryPercent: 10, kbIdle: TimeSpan.FromMinutes(7)), T0.AddMinutes(3));
        Assert.True(lowBattSleep.ShouldTriggerSleepWarning);
    }

    [Fact]
    public async Task Coordinator_HibernateUnavailable_FallsBackToSleepSafely()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var telemetry = new ConfigurableTelemetryProvider();
        var power = new StubPowerController { HibernateSupported = false };
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);

        var cfg = configStore.Load();
        cfg.Mode = SleepControlMode.Heuristic;
        cfg.Heuristic.Sensitivity = HeuristicSensitivity.Responsive; // 5m
        cfg.Heuristic.SleepAction = PowerCompletionAction.Hibernate;
        configStore.Save(cfg, T0);

        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan,
            _ => Task.FromResult(CountdownOutcome.Confirmed), initialNowUtc: T0);

        await coord.TickAsync(T0.AddMinutes(6));
        Assert.Contains(PowerCompletionAction.Sleep, power.ExecutedActions);
        Assert.DoesNotContain(PowerCompletionAction.Hibernate, power.ExecutedActions);
    }

    [Fact]
    public void GameClassifier_ExcludesLiveWallpaperAndCreativeViewers()
    {
        var classifier = new GameDetectionClassifier();
        var rules = GameRules.Create(
            knownGames: [new GameLocation(@"C:\Program Files (x86)\Steam\steamapps\common\wallpaper_engine\bin\wallpaper64.exe", "Game Bar")],
            gameFolders: [new GameLocation(@"C:\Program Files (x86)\Steam\steamapps\common", "Steam")],
            nonGames: null);
        var candidates = new[]
        {
            new WindowCandidate(201, "wallpaper64", @"C:\Program Files (x86)\Steam\steamapps\common\wallpaper_engine\bin\wallpaper64.exe", "explorer", "Wallpaper Engine", "WPWnd", true, true, false, false, true, true, true),
            new WindowCandidate(202, "blender", @"C:\Program Files\Blender Foundation\Blender\blender.exe", "steam", "Blender Viewport", "GHOST_WindowClass", true, true, false, false, true, true, false)
        };

        var snap = classifier.Evaluate(
            candidates,
            new HashSet<int> { 201, 202 },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "wallpaper64", "blender" },
            new GameFilterLists(),
            TimeSpan.FromSeconds(5),
            75,
            T0,
            rules);

        Assert.False(snap.IsGameDetected);
    }

    [Fact]
    public void MouseJitterFilter_StationaryCursorOffAnchor_StillDetectsKeyboardOrWheel_WhileActiveJitterIgnored()
    {
        int anchorX = 500, anchorY = 500, prevX = 500, prevY = 500;

        // 1. Small cursor bump (+4px) -> ignored as jitter, suppresses spurious mouse/tick advance
        var jitterTick = InputIdleFilter.EvaluateCursorAndInput(
            504, 500, tolerancePx: 12,
            mouseButtonsDown: false, keyboardDown: false, inputTickAdvanced: true,
            ref anchorX, ref anchorY, ref prevX, ref prevY);
        Assert.False(jitterTick.IsMouseActivity);
        Assert.True(jitterTick.IgnoredAsJitter);
        Assert.False(jitterTick.IsKeyboardOrWheelActivity);

        // 2. Subsequent stationary tick (+4px still off anchor, prev == 504) with key/scroll advance -> MUST detect keyboard/wheel!
        var keyWhileResting = InputIdleFilter.EvaluateCursorAndInput(
            504, 500, tolerancePx: 12,
            mouseButtonsDown: false, keyboardDown: false, inputTickAdvanced: true,
            ref anchorX, ref anchorY, ref prevX, ref prevY);
        Assert.False(keyWhileResting.IsMouseActivity);
        Assert.False(keyWhileResting.IgnoredAsJitter);
        Assert.True(keyWhileResting.IsKeyboardOrWheelActivity);
    }

    [Fact]
    public async Task Coordinator_AudioOnlyActiveUse_HoldsSystemWithoutBlockingDisplay_WhileControllerBlocksDisplay()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var telemetry = new ConfigurableTelemetryProvider();
        var power = new StubPowerController();
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);

        var cfg = configStore.Load();
        cfg.Mode = SleepControlMode.Heuristic;
        configStore.Save(cfg, T0);

        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan,
            initialNowUtc: T0);

        // 1. Mic / audio-only ActiveUse holds ES_SYSTEM_REQUIRED (Sleep=true, Display=false) so music doesn't burn-in monitors!
        // Simulated via Allowed SYSTEM request vs Controller visual input:
        // Controller ActiveUse -> Sleep=true, Display=true
        telemetry.HasConnectedController = true;
        telemetry.ControllerIdle = TimeSpan.FromSeconds(5);
        await coord.TickAsync(T0.AddMinutes(1));
        Assert.Contains((true, true, false), power.AppliedHolds);

        // Allowed non-visual request -> Sleep=true, Display=false
        telemetry.HasConnectedController = false;
        telemetry.ControllerIdle = TimeSpan.MaxValue;
        using var db2 = new TempDatabaseFixture();
        var cfgStore2 = new SleepControlConfigStore(db2.Store);
        var cfg2 = cfgStore2.Load();
        cfg2.Mode = SleepControlMode.Heuristic;
        cfgStore2.Save(cfg2, T0);
        var power2 = new StubPowerController();
        using var coord2 = new SleepControlCoordinator(
            cfgStore2, db2.Store, new ConfigurableTelemetryProvider(), power2,
            () => [new ExternalRequestInfo("spotify.exe", PowerRequestTypeFlags.System, IsExplicitlyAllowed: true)],
            () => plan, initialNowUtc: T0);
        await coord2.TickAsync(T0.AddMinutes(1));
        Assert.Contains((true, false, false), power2.AppliedHolds);
    }

    [Fact]
    public void LowBatterySafetyOverride_OverridesUnattendedAudioAndReleasesHold()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { LowBatteryForceSleepPercent = 15, Sensitivity = HeuristicSensitivity.Conservative };
        eval.Reset(T0);

        // Active Allowed/media/short-OS scenario at 10% battery & idle 3m -> MUST bypass Tier-1 & OS conflict holds!
        var req = new[] { new ExternalRequestInfo("player.exe", PowerRequestTypeFlags.System, IsExplicitlyAllowed: true) };
        var r1 = eval.Evaluate(cfg, MakeTelemetry(hasBattery: true, isOnBattery: true, batteryPercent: 10, osSleepTimeoutSec: 300, kbIdle: TimeSpan.FromMinutes(3), externalReqs: req), T0.AddMinutes(1));
        Assert.True(r1.IsLowBatterySafetyOverrideActive);
        Assert.Equal(HeuristicPhase.QuietObservation, r1.Phase);
        Assert.False(r1.ShouldHoldSystemAwake);
        Assert.Null(r1.PowerPlanConflictNote);
    }

    [Fact]
    public void GhostWakeFastSleep_DoesNotTriggerStaleOsSleepTimeoutConflict()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Conservative, // 15m normal
            PostGhostWakeFastSleepMinutes = 2,
            GhostWakeObservationMinutes = 3
        };
        eval.Reset(T0);

        // OS timeout is 5m (shorter than 15m Conservative, LONGER than 2m fast re-sleep!).
        eval.BeginPostWakeObservation(new LastWakeInfo(T0, "USB Hub", "", "EventLog"), T0, cfg);
        eval.Evaluate(cfg, MakeTelemetry(osSleepTimeoutSec: 300), T0.AddMinutes(2));
        var afterObs = eval.Evaluate(cfg, MakeTelemetry(osSleepTimeoutSec: 300), T0.AddMinutes(4));

        Assert.True(afterObs.IsGhostWakeFastSleepActive);
        Assert.True(afterObs.ShouldTriggerSleepWarning);
        Assert.Null(afterObs.PowerPlanConflictNote);
        Assert.False(afterObs.ShouldHoldSystemAwake);
    }

    [Fact]
    public async Task Coordinator_ModernStandbyS0ix_SkipsPreSleepDisplayOffDuringQuietObservation()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var telemetry = new ConfigurableTelemetryProvider();
        var power = new StubPowerController { ModernStandbySupported = true };
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);

        var cfg = configStore.Load();
        cfg.Mode = SleepControlMode.Heuristic;
        cfg.Heuristic.Sensitivity = HeuristicSensitivity.Responsive; // 5m sleep, 3m display-off
        cfg.Heuristic.TurnOffDisplaysBeforeSleep = true;
        configStore.Save(cfg, T0);

        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan,
            _ => Task.FromResult(CountdownOutcome.Confirmed), initialNowUtc: T0);

        // At 3.5m in QuietObservation on S0ix, TurnOffDisplays must be skipped so SC_MONITORPOWER=2 doesn't trigger early Connected Standby
        var qTick = await coord.TickAsync(T0.AddMinutes(3).AddSeconds(30));
        Assert.Equal(HeuristicPhase.QuietObservation, qTick.HeuristicEval!.Phase);
        Assert.DoesNotContain(PowerCompletionAction.TurnOffDisplays, power.ExecutedActions);
        Assert.Equal(0, db.Store.GetChangeLog(50).Count(e => e.TargetDescription == "Heuristic Display Turn-Off"));
    }
}
