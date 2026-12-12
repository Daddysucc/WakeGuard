using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class HeuristicAutoSleepTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);

    private sealed class FakeTelemetryProvider : ISystemTelemetryProvider
    {
        public double CpuPercent { get; set; } = 2.0;
        public double GpuPercent { get; set; } = 1.5;
        public bool IsGpuAvailable { get; set; } = true;
        public double TotalNetworkKBps { get; set; } = 10.0;
        public double DiskIoMBps { get; set; } = 0.2;
        public bool IsDiskAvailable { get; set; } = true;
        public bool HasBattery { get; set; }
        public bool IsOnBattery { get; set; }
        public int BatteryPercent { get; set; } = 100;
        public TimeSpan KeyboardIdle { get; set; } = TimeSpan.FromMinutes(10);
        public TimeSpan MouseIdle { get; set; } = TimeSpan.FromMinutes(10);
        public TimeSpan ControllerIdle { get; set; } = TimeSpan.MaxValue;
        public bool HasConnectedController { get; set; }
        public List<string> AudibleAudioApps { get; set; } = [];
        public bool IsFullscreenAppActive { get; set; }
        public string? FullscreenAppName { get; set; }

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
            var rawIdle = KeyboardIdle < MouseIdle ? KeyboardIdle : MouseIdle;
            var callers = activeExternalRequests.Select(r => r.CallerName).ToList();
            return new SystemTelemetrySnapshot(
                SampledUtc: DateTimeOffset.UtcNow,
                CpuUsagePercent: CpuPercent,
                TotalNetworkKBps: TotalNetworkKBps,
                AdapterNetworkKBps: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                HasBattery: HasBattery,
                IsOnBattery: IsOnBattery,
                BatteryPercent: BatteryPercent,
                RunningProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                RawLastInputIdle: rawIdle,
                KeyboardIdle: KeyboardIdle,
                MouseIdle: MouseIdle,
                ControllerIdle: pollXInput ? ControllerIdle : TimeSpan.MaxValue,
                HasConnectedController: pollXInput && HasConnectedController,
                CursorX: 300,
                CursorY: 200,
                LastCursorDeltaPx: 0,
                LastMouseMoveIgnoredAsJitter: false,
                ActiveAudioPlaybackApps: pollAudioPlayback ? AudibleAudioApps.ToList() : [],
                MaxAudioPeakLevel: pollAudioPlayback && AudibleAudioApps.Count > 0 ? 0.25 : 0,
                IsFullscreenAppActive: pollFullscreen && IsFullscreenAppActive,
                FullscreenAppName: pollFullscreen ? FullscreenAppName : null,
                UserNotificationStateText: IsFullscreenAppActive ? "RunningD3DFullScreen" : "AcceptsNotifications",
                HasActiveExternalBlockingRequests: callers.Count > 0,
                ActiveExternalRequestCallers: callers,
                ActivePowerPlanGuid: activePlan?.SchemeGuid,
                ActivePowerPlanName: activePlan?.SchemeName ?? "Balanced",
                GpuUsagePercent: pollSystemResources ? GpuPercent : 0,
                IsGpuTelemetryAvailable: pollSystemResources && IsGpuAvailable,
                DiskIoMBps: pollSystemResources ? DiskIoMBps : 0,
                IsDiskTelemetryAvailable: pollSystemResources && IsDiskAvailable,
                ExternalRequests: activeExternalRequests);
        }

        public IReadOnlyList<string> GetNetworkAdapterNames() => [];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class FakePowerController : ISystemPowerController
    {
        public List<(bool Sleep, bool Display, bool Shutdown)> AppliedHolds { get; } = [];
        public int ClearHoldCount { get; private set; }
        public int DisplayOffCount { get; private set; }
        public List<PowerCompletionAction> ExecutedActions { get; } = [];

        public string CurrentExecutionStateSummary { get; private set; } = "ES_CONTINUOUS (None)";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;

        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason)
        {
            AppliedHolds.Add((blockSleep, blockDisplay, blockInteractiveShutdown));
            CurrentExecutionStateSummary = blockSleep ? "ES_CONTINUOUS | ES_SYSTEM_REQUIRED" : "ES_CONTINUOUS";
            return new PowerCommandResult(true, $"FAKE_SetThreadExecutionState({CurrentExecutionStateSummary})");
        }

        public PowerCommandResult ClearKeepAwakeHold()
        {
            ClearHoldCount++;
            CurrentExecutionStateSummary = "ES_CONTINUOUS (None)";
            return new PowerCommandResult(true, "FAKE_SetThreadExecutionState(ES_CONTINUOUS)");
        }

        public PowerCommandResult TurnOffDisplays()
        {
            DisplayOffCount++;
            return new PowerCommandResult(true, "FAKE_TurnOffDisplays");
        }

        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action)
        {
            ExecutedActions.Add(action);
            return new PowerCommandResult(true, $"FAKE_Execute({action})");
        }

        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, $"FAKE_powercfg /setactive {schemeGuid:D}"));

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
        IEnumerable<string>? audioApps = null,
        bool isFullscreen = false,
        IEnumerable<ExternalRequestInfo>? externalReqs = null,
        bool isOnBattery = false)
    {
        var kb = kbIdle ?? TimeSpan.FromMinutes(10);
        var ms = mouseIdle ?? TimeSpan.FromMinutes(10);
        var reqList = externalReqs?.ToList() ?? [];
        var audio = audioApps?.ToList() ?? [];
        return new SystemTelemetrySnapshot(
            SampledUtc: T0,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: net,
            AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: isOnBattery,
            IsOnBattery: isOnBattery,
            BatteryPercent: isOnBattery ? 75 : 100,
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
            ActiveAudioPlaybackApps: audio,
            MaxAudioPeakLevel: audio.Count > 0 ? 0.2 : 0,
            IsFullscreenAppActive: isFullscreen,
            FullscreenAppName: isFullscreen ? "player" : null,
            UserNotificationStateText: isFullscreen ? "RunningD3DFullScreen" : "AcceptsNotifications",
            HasActiveExternalBlockingRequests: reqList.Count > 0,
            ActiveExternalRequestCallers: reqList.Select(r => r.CallerName).ToList(),
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: reqList);
    }

    [Fact]
    public async Task SaveLearningNow_WritesTheBaselineAtOnce_ForAWindowsShutdown()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var cfg = configStore.Load();
        cfg.Mode = SleepControlMode.Heuristic;
        configStore.Save(cfg, T0);
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        using var coord = new SleepControlCoordinator(
            configStore, db.Store, new FakeTelemetryProvider(), new FakePowerController(), () => [], () => plan,
            _ => Task.FromResult(CountdownOutcome.Cancelled), initialNowUtc: T0);
        await coord.TickAsync(T0.AddSeconds(5));

        // Nothing saved since (the periodic save is hourly)
        db.Store.SetAppSetting(SleepControlConfigStore.HeuristicBaselineKey, "", T0);
        Assert.Null(configStore.LoadHeuristicBaseline());

        coord.SaveLearningNow();

        var saved = configStore.LoadHeuristicBaseline();
        Assert.NotNull(saved);
        Assert.True(DateTimeOffset.UtcNow - saved.LastSavedUtc < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void BaselineTracker_WarmupGatingWinsorizationBoundsAndSqliteRoundTrip()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var tracker = new HeuristicBaselineTracker(null, T0);
        Assert.True(tracker.IsWarmingUp);
        Assert.Equal(0, tracker.GetBaselineMaturityPercent());

        var events = new List<string>();
        // Corroborated heavy work must NOT pollute the quiet baseline
        for (var i = 1; i <= 15; i++)
        {
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, 19.0, 2.5, 2.0, isCorroboratedByOtherWork: true, T0.AddMinutes(i), events);
        }
        Assert.Equal(2.0, tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).MedianP50);

        // Uncorroborated quiet samples around 4% mature the baseline and respect physical bounds
        for (var i = 1; i <= 15; i++)
        {
            var t = T0.AddMinutes(20 + i * 2);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, 4.0, 2.5, 2.0, false, t, events);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetwork, 30.0, 2.5, 2.0, false, t, events);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyDiskIo, 0.3, 2.5, 2.0, false, t, events);
        }

        Assert.False(tracker.IsWarmingUp);
        Assert.Equal(100, tracker.GetBaselineMaturityPercent());

        // Single huge outlier must be winsorized without jumping above physical cap
        var beforeMedian = tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).MedianP50;
        tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, 99.0, 2.5, 1.0, false, T0.AddMinutes(60), events);
        Assert.InRange(tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).MedianP50, beforeMedian, 20.0);

        // SQLite persistence round-trip
        configStore.SaveHeuristicBaseline(tracker.State, T0.AddMinutes(61));
        var reloaded = configStore.LoadHeuristicBaseline();
        Assert.NotNull(reloaded);
        var tracker2 = new HeuristicBaselineTracker(reloaded, T0.AddMinutes(61));
        Assert.Equal(100, tracker2.GetBaselineMaturityPercent());

        // Reset clears learned baselines
        tracker2.Reset(T0.AddMinutes(62));
        Assert.True(tracker2.IsWarmingUp);
        Assert.Equal(0, tracker2.GetBaselineMaturityPercent());
    }

    [Fact]
    public void BaselineTracker_DynamicSignalPruningShadowRecoveryAndRelativeSurge()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var events = new List<string>();

        // 1. Chronic uncorroborated noisy Gpu chatter while everything else is idle -> pruned
        for (var i = 1; i <= 15; i++)
        {
            tracker.ObserveQuietSample(
                HeuristicBaselineTracker.KeyGpu,
                rawValue: 40.0,
                quietFloorMarginMultiplier: 2.2,
                elapsedMinutes: 2.0,
                isCorroboratedByOtherWork: false,
                T0.AddMinutes(i * 2),
                events);
        }

        var gpuRec = tracker.GetRecord(HeuristicBaselineTracker.KeyGpu);
        Assert.True(gpuRec.IsPruned);
        Assert.True(gpuRec.ReliabilityWeight < 0.25);
        Assert.Contains(events, e => e.Contains("Pruned noisy Gpu", StringComparison.Ordinal));

        // 2. Shadow recovery: once Gpu stays calm over subsequent quiet periods, it automatically recovers!
        for (var i = 1; i <= 25; i++)
        {
            tracker.ObserveQuietSample(
                HeuristicBaselineTracker.KeyGpu,
                rawValue: 2.0,
                quietFloorMarginMultiplier: 2.2,
                elapsedMinutes: 2.0,
                isCorroboratedByOtherWork: false,
                T0.AddMinutes(40 + i * 2),
                events);
        }

        gpuRec = tracker.GetRecord(HeuristicBaselineTracker.KeyGpu);
        Assert.False(gpuRec.IsPruned);
        Assert.True(gpuRec.ReliabilityWeight >= 0.45);
        Assert.Contains(events, e => e.Contains("Restored Gpu", StringComparison.Ordinal));

        // 3. Even if CPU is marked Pruned for moderate chatter, a sustained relative surge far above its noisy baseline still holds awake
        tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).IsPruned = true;
        tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).ReliabilityWeight = 0.1;
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        // Moderate chatter stays ignored while pruned
        var resMod = eval.Evaluate(new HeuristicConfig(), MakeTelemetry(cpu: 18.0), T0.AddSeconds(10));
        Assert.False(resMod.ShouldHoldSystemAwake);

        // Sustained relative surge far above baseline holds awake purely heuristically
        HeuristicEvaluationResult? resSurge = null;
        for (var i = 1; i <= 4; i++)
        {
            resSurge = eval.Evaluate(new HeuristicConfig(), MakeTelemetry(cpu: 65.0), T0.AddSeconds(10 + i * 30));
        }

        Assert.NotNull(resSurge);
        Assert.True(resSurge!.ShouldHoldSystemAwake);
        Assert.Equal(HeuristicPhase.BackgroundWork, resSurge.Phase);
        Assert.True(resSurge.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyCpu).IsRelativeSurge);
    }

    [Fact]
    public void Evaluator_HysteresisAntiFlapping_StaticHighRamIgnored_BriefBlipDoesNotResetQuiet()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, TurnOffDisplaysBeforeSleep = true };
        eval.Reset(T0);

        // Idle baseline settles cleanly without false busy holds
        var rIdle = eval.Evaluate(cfg, MakeTelemetry(), T0.AddMinutes(1));
        Assert.False(rIdle.ShouldHoldSystemAwake);
        Assert.Equal(HeuristicPhase.QuietObservation, rIdle.Phase);

        // Accumulate 4 minutes of quiet observation
        rIdle = eval.Evaluate(cfg, MakeTelemetry(), T0.AddMinutes(5));
        Assert.Equal(TimeSpan.FromMinutes(5), rIdle.QuietElapsed);

        // A brief 5-second burst (under 15s grace) pauses or continues quiet observation without resetting to 0
        var rBlip = eval.Evaluate(cfg, MakeTelemetry(cpu: 85.0, gpu: 85.0, net: 3000, disk: 25.0), T0.AddMinutes(5).AddSeconds(5));
        Assert.Equal(HeuristicPhase.QuietObservation, rBlip.Phase);
        Assert.InRange(rBlip.QuietElapsed, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(5)));

        // Sustained quiet settles back down and reaches DisplayOff then Sleep without resetting progress
        eval.Evaluate(cfg, MakeTelemetry(), T0.AddMinutes(6));
        var rSleep = eval.Evaluate(cfg, MakeTelemetry(), T0.AddMinutes(10).AddSeconds(10));
        Assert.True(rSleep.ShouldTriggerSleepWarning);
    }

    [Fact]
    public void Evaluator_StuckNonAllowedRequestDownWeightsAfter45Min_WhileAllowedRemainsHonored()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Responsive, // 5m quiet target once unblocked
            StuckRequestThresholdMinutes = 45,
            DownWeightStuckNonAllowedRequests = true,
            EnableTemporarySystemMitigations = false // soft mitigation path (its own event text)
        };
        eval.Reset(T0);

        // 1. Explicit Allowed caller stays honored past 60+ minutes
        var allowedReqs = new[] { new ExternalRequestInfo("critical-render.exe", PowerRequestTypeFlags.System, IsExplicitlyAllowed: true) };
        var rAllowed = eval.Evaluate(cfg, MakeTelemetry(externalReqs: allowedReqs), T0.AddMinutes(60));
        Assert.Equal(HeuristicPhase.ActiveUse, rAllowed.Phase);
        Assert.Contains("Explicitly Allowed", rAllowed.AllowedExternalRequestNote);

        // 2. An idle non-Allowed SYSTEM request blocks sleep BEFORE 45 minutes of zero activity, while the quiet
        //    window runs alongside it (the request itself keeps Windows awake; WakeGuard needn't add a hold)
        eval.Reset(T0);
        var stuckReqs = new[] { new ExternalRequestInfo("leaky-agent.exe", PowerRequestTypeFlags.System, IsExplicitlyAllowed: false) };
        var rHold10 = eval.Evaluate(cfg, MakeTelemetry(externalReqs: stuckReqs), T0.AddMinutes(10));
        Assert.False(rHold10.ShouldTriggerSleepWarning);
        Assert.Equal(HeuristicPhase.QuietObservation, rHold10.Phase);
        Assert.Contains("Waiting on wakelock", rHold10.StuckExternalRequestNote);
        Assert.Contains("leaky-agent.exe", rHold10.HoldOrQuietReason);
        Assert.Equal("Waiting on Wakelock", rHold10.ActivityContextLabel);

        var rHold40 = eval.Evaluate(cfg, MakeTelemetry(externalReqs: stuckReqs), T0.AddMinutes(40));
        Assert.False(rHold40.ShouldTriggerSleepWarning);
        Assert.True(rHold40.QuietElapsed >= TimeSpan.FromMinutes(5));
        Assert.InRange(rHold40.SleepRemaining!.Value, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(6));

        // 3. Past 45 minutes with zero CPU/GPU/Disk/Net/Audio -> down-weighted with explanation & event, and because
        //    the quiet window already ran, sleep follows straight away instead of after another full quiet window
        var rStuck46 = eval.Evaluate(cfg, MakeTelemetry(externalReqs: stuckReqs), T0.AddMinutes(46));
        Assert.False(rStuck46.ShouldHoldSystemAwake);
        Assert.Contains("Chronically stuck request down-weighted", rStuck46.StuckExternalRequestNote);
        Assert.Contains(rStuck46.AdaptationEvents, e => e.Contains("Down-weighted chronically stuck external request", StringComparison.Ordinal));
        Assert.True(rStuck46.ShouldTriggerSleepWarning);
    }

    [Fact]
    public void Evaluator_WakelockWhoseOwnerIsWorking_StillHoldsAsBackgroundWork()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Responsive };
        eval.Reset(T0);

        var req = new ExternalRequestInfo("renderer.exe", PowerRequestTypeFlags.System, IsExplicitlyAllowed: false, CanonicalKey: "renderer.exe");
        var busy = new Dictionary<string, RequestOwnerActivity> { ["renderer.exe"] = new RequestOwnerActivity(6.0, 0, 1) };
        var r = eval.Evaluate(cfg, MakeTelemetry(externalReqs: [req]) with { RequestOwnerActivity = busy }, T0.AddMinutes(30));

        Assert.Equal(HeuristicPhase.BackgroundWork, r.Phase);
        Assert.True(r.ShouldHoldSystemAwake);
        Assert.Contains("still working", r.StuckExternalRequestNote);
    }

    [Fact]
    public async Task Coordinator_RecordsTicksCancelsAndSleeps_InTheDecisionLog_UnlessTurnedOff()
    {
        using var db = new TempDatabaseFixture();
        var dir = Path.Combine(Path.GetTempPath(), $"wakeguard_declog_{Guid.NewGuid():N}");
        try
        {
            var configStore = new SleepControlConfigStore(db.Store);
            var telemetry = new FakeTelemetryProvider();
            var power = new FakePowerController();
            var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
            var outcome = CountdownOutcome.Cancelled;
            var cfg = configStore.Load();
            cfg.Mode = SleepControlMode.Heuristic;
            cfg.Heuristic.Sensitivity = HeuristicSensitivity.Responsive;
            Assert.False(cfg.Heuristic.KeepDecisionLog); // off unless asked for
            cfg.Heuristic.KeepDecisionLog = true;
            configStore.Save(cfg, T0);

            using var coord = new SleepControlCoordinator(
                configStore, db.Store, telemetry, power, () => [], () => plan,
                _ => Task.FromResult(outcome), initialNowUtc: T0, decisionLog: new DecisionLog(dir));

            for (var m = 1; m <= 10; m++) await coord.TickAsync(T0.AddMinutes(m));
            outcome = CountdownOutcome.Confirmed;
            for (var m = 11; m <= 30 && power.ExecutedActions.Count == 0; m++) await coord.TickAsync(T0.AddMinutes(m));
            Assert.Contains(PowerCompletionAction.Sleep, power.ExecutedActions);

            var entries = DecisionLog.Read(dir).ToList();
            Assert.True(entries.Count(e => e.Kind == DecisionLogEntry.Tick) >= 5);
            Assert.Contains(entries, e => e.Kind == DecisionLogEntry.Cancel);
            Assert.Equal("Sleep", Assert.Single(entries, e => e.Kind == DecisionLogEntry.Sleep).Note);
            var avgBytes = Directory.GetFiles(dir).Sum(f => new FileInfo(f).Length) / (double)entries.Count;
            Assert.InRange(avgBytes, 50, 1200);

            coord.UpdateSettings(s => s.Heuristic.KeepDecisionLog = false, nowOverrideUtc: T0.AddMinutes(31));
            await coord.TickAsync(T0.AddMinutes(40));
            Assert.Equal(entries.Count, DecisionLog.Read(dir).Count());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Coordinator_HeuristicMutualExclusivityStartupHoldsAndChangeLog()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var telemetry = new FakeTelemetryProvider();
        var power = new FakePowerController();
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        var promptOutcome = CountdownOutcome.Cancelled;

        // Pre-save KeepAwake + RestoreHeuristic startup preference -> launch must restore Heuristic cleanly
        var initCfg = configStore.Load();
        initCfg.KeepAwake.StartupMode = StartupKeepAwakeMode.RestoreHeuristic;
        initCfg.Heuristic.Sensitivity = HeuristicSensitivity.Responsive; // 5m sleep, 3m display
        initCfg.Heuristic.AllowDisplayOffDuringBackgroundWork = true;
        configStore.Save(initCfg, T0);

        using var coord = new SleepControlCoordinator(
            configStore,
            db.Store,
            telemetry,
            power,
            () => [],
            () => plan,
            _ => Task.FromResult(promptOutcome),
            initialNowUtc: T0);

        Assert.Equal(SleepControlMode.Heuristic, coord.Settings.Mode);

        // Switching to KeepAwake immediately disarms Heuristic; switching back disarms KeepAwake
        coord.SetMode(SleepControlMode.KeepAwake, ChangeInitiator.User, nowOverrideUtc: T0.AddSeconds(1));
        Assert.Equal(SleepControlMode.KeepAwake, coord.Settings.Mode);
        coord.SetMode(SleepControlMode.Heuristic, ChangeInitiator.User, nowOverrideUtc: T0.AddSeconds(2));
        Assert.Equal(SleepControlMode.Heuristic, coord.Settings.Mode);

        // Heavy unattended GPU work asserts ES_SYSTEM_REQUIRED (sleep=true, display=false)
        telemetry.CpuPercent = 2.0;
        telemetry.GpuPercent = 72.0;
        await coord.TickAsync(T0.AddSeconds(30));
        await coord.TickAsync(T0.AddMinutes(1));
        Assert.True(coord.IsHoldingWakeLock);
        Assert.Contains((true, false, false), power.AppliedHolds);

        // Work ends -> EMA decays and clears wake lock cleanly, entering QuietObservation
        telemetry.GpuPercent = 1.0;
        await coord.TickAsync(T0.AddMinutes(4));
        Assert.False(coord.IsHoldingWakeLock);
        Assert.True(power.ClearHoldCount > 0);

        // Reach display-off (3m) and pre-sleep countdown (5m) -> Cancelled adds patience without sleeping!
        await coord.TickAsync(T0.AddMinutes(7));
        Assert.Equal(1, power.DisplayOffCount);
        promptOutcome = CountdownOutcome.Cancelled;
        await coord.TickAsync(T0.AddMinutes(10));
        Assert.Empty(power.ExecutedActions);

        // Confirm on next countdown (5m responsive + 3m cancel patience = 8m after T0+10m -> T0+18m+)
        promptOutcome = CountdownOutcome.Confirmed;
        await coord.TickAsync(T0.AddMinutes(19));
        Assert.Contains(PowerCompletionAction.Sleep, power.ExecutedActions);

        var logActions = db.Store.GetChangeLog(100).Select(e => e.ActionType).ToHashSet();
        Assert.Contains(ChangeActionType.HeuristicArmed, logActions);
        Assert.Contains(ChangeActionType.HeuristicDisarmed, logActions);
        Assert.Contains(ChangeActionType.PowerActionCancelled, logActions);
        Assert.Contains(ChangeActionType.PowerActionExecuted, logActions);
    }

    [Fact]
    public void Evaluator_BriefHighDiskIoBurst_AbsorbedByRollingEma_WhileSustainedCopyHoldsAwake()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, EnableDiskIoSignal = true };
        eval.Reset(T0);

        // Establish quiet Disk I/O floor for 2 minutes
        for (var i = 1; i <= 4; i++)
        {
            var quiet = eval.Evaluate(cfg, MakeTelemetry(disk: 0.3), T0.AddSeconds(i * 30));
            Assert.Equal(HeuristicPhase.QuietObservation, quiet.Phase);
        }

        // Sudden 2-second 60 MB/s NVMe burst -> absorbed cleanly by 45s rolling EMA (stays in QuietObservation)
        var burst = eval.Evaluate(cfg, MakeTelemetry(disk: 60.0), T0.AddMinutes(2).AddSeconds(2));
        Assert.Equal(HeuristicPhase.QuietObservation, burst.Phase);
        Assert.False(burst.ShouldHoldSystemAwake);

        // Returns to quiet -> no false BackgroundWork transition
        var afterBurst = eval.Evaluate(cfg, MakeTelemetry(disk: 0.3), T0.AddMinutes(2).AddSeconds(12));
        Assert.Equal(HeuristicPhase.QuietObservation, afterBurst.Phase);

        // Sustained 60 MB/s file copy / backup over ~90s rises smoothly and holds system awake
        HeuristicEvaluationResult? sustained = null;
        for (var sec = 30; sec <= 90; sec += 30)
        {
            sustained = eval.Evaluate(cfg, MakeTelemetry(disk: 60.0), T0.AddMinutes(2).AddSeconds(12 + sec));
        }

        Assert.NotNull(sustained);
        Assert.True(sustained!.ShouldHoldSystemAwake);
        Assert.Equal(HeuristicPhase.BackgroundWork, sustained.Phase);
    }
}
