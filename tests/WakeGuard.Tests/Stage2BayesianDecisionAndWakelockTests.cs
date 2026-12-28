using System.Text.Json;
using System.Text.Json.Serialization;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class Stage2BayesianDecisionAndWakelockTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 22, 14, 0, 0, TimeSpan.FromHours(-8)); // Tuesday 2 PM local

    private static SystemTelemetrySnapshot BaseQuiet(
        IReadOnlyList<ExternalRequestInfo>? requests = null,
        TimeSpan? idle = null,
        double cpu = 1.5,
        double gpu = 1.0,
        double gpuCompute = 0.0,
        double disk = 0.05,
        double netDown = 5.0,
        double netUp = 2.0,
        IReadOnlyList<string>? audioApps = null,
        double maxAudioPeak = 0.0,
        string? fgApp = null,
        string? topCpuProc = null,
        string? topNetProc = null)
    {
        var effIdle = idle ?? TimeSpan.FromMinutes(20);
        return new SystemTelemetrySnapshot(
            SampledUtc: T0,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: netDown + netUp,
            AdapterNetworkKBps: new Dictionary<string, double> { ["Ethernet"] = netDown + netUp },
            HasBattery: false,
            IsOnBattery: false,
            BatteryPercent: null,
            RunningProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            RawLastInputIdle: effIdle,
            KeyboardIdle: effIdle,
            MouseIdle: effIdle,
            ControllerIdle: effIdle,
            HasConnectedController: false,
            CursorX: 100,
            CursorY: 100,
            LastCursorDeltaPx: 20,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: audioApps ?? [],
            MaxAudioPeakLevel: maxAudioPeak,
            IsFullscreenAppActive: false,
            FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications",
            HasActiveExternalBlockingRequests: requests is { Count: > 0 },
            ActiveExternalRequestCallers: requests?.Select(r => r.CallerName).ToList() ?? [],
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: requests ?? [],
            DisplayPowerState: DisplayState.On,
            ForegroundAppName: fgApp,
            TopCpuProcessName: topCpuProc,
            TopNetworkProcessName: topNetProc,
            NetworkDownloadKBps: netDown,
            NetworkUploadKBps: netUp,
            GpuComputePercent: gpuCompute);
    }

    [Fact]
    public void UnifiedPosterior_CleanExitSleepsSoonerThanMidTask_AndExpectedRegretDecreasesWithWait()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var mid = tracker.BuildUnifiedAwayPosterior(
            ActivityFlags.Normal, T0, DepartureTransitionKind.MidTask, isSessionLocked: false,
            HeuristicSensitivity.Balanced, 25.0, 5.0, 4.0, 25.0, 2.0, 20.0);
        var clean = tracker.BuildUnifiedAwayPosterior(
            ActivityFlags.Normal, T0, DepartureTransitionKind.CleanExit, isSessionLocked: false,
            HeuristicSensitivity.Balanced, 25.0, 5.0, 4.0, 25.0, 2.0, 20.0);

        Assert.True(clean.SleepTargetMinutes < mid.SleepTargetMinutes,
            $"Expected CleanExit ({clean.SleepTargetMinutes:0.##}m) < MidTask ({mid.SleepTargetMinutes:0.##}m)");
        var earlyRegret = HeuristicBaselineTracker.ComputeExpectedRegret(mid.Distribution, 2.0, 18.0);
        var lateRegret = HeuristicBaselineTracker.ComputeExpectedRegret(mid.Distribution, 20.0, 18.0);
        Assert.True(lateRegret <= earlyRegret);
    }

    [Fact]
    public void AmbientAppCap_DiscountsAlwaysOpenBrowser_SoItCannotOverpowerSchedule()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        // Seed mature 24h x 7d schedule: Tuesdays 2 PM = short 6m breaks
        for (var w = 0; w < 10; w++)
        {
            var dt = T0.AddDays(-7 * w);
            tracker.RecordAway(new RecordedAway(dt, TimeSpan.FromMinutes(6), AwayContext.Normal), dt.AddMinutes(6));
            tracker.RecordAway(new RecordedAway(dt.AddMinutes(30), TimeSpan.FromMinutes(6), AwayContext.Normal), dt.AddMinutes(36));
        }
        // Seed always-open browser "vivaldi" with 60 long 90m breaks (high share ambient app)
        for (var i = 0; i < 60; i++)
        {
            var dt = T0.AddHours(-i * 3);
            tracker.RecordAway(new RecordedAway(dt, TimeSpan.FromMinutes(90), AwayContext.Normal, App: "vivaldi"), dt.AddMinutes(90));
        }

        var discount = tracker.GetAmbientAppDiscount("vivaldi", T0);
        Assert.True(discount < 0.65, $"Expected ambient discount < 0.65 for vivaldi, got {discount:0.00}");

        var noApp = tracker.BuildUnifiedAwayPosterior(
            ActivityFlags.Normal, T0, DepartureTransitionKind.MidTask, false,
            HeuristicSensitivity.Balanced, 25.0, 5.0, 4.0, 25.0, 2.0, 20.0, app: null);
        var withBrowser = tracker.BuildUnifiedAwayPosterior(
            ActivityFlags.Normal, T0, DepartureTransitionKind.MidTask, false,
            HeuristicSensitivity.Balanced, 25.0, 5.0, 4.0, 25.0, 2.0, 20.0, app: "vivaldi");

        Assert.True(withBrowser.EffectiveAppWeight <= 0.28, $"Expected capped app weight <= 0.28, got {withBrowser.EffectiveAppWeight:0.00}");
        Assert.True(withBrowser.SleepTargetMinutes - noApp.SleepTargetMinutes < 6.0,
            $"Browser overrode schedule: noApp={noApp.SleepTargetMinutes:0.#}m, vivaldi={withBrowser.SleepTargetMinutes:0.#}m");
    }

    [Fact]
    public void DaypartBoundedLambda_OvernightSleepsNeverDriftDaytimeSensitivity()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var nightAt2Am = new DateTimeOffset(2026, 12, 22, 2, 0, 0, TimeSpan.FromHours(-8));
        var afternoonAt2Pm = new DateTimeOffset(2026, 12, 22, 14, 0, 0, TimeSpan.FromHours(-8));

        var dayBefore = tracker.GetEffectiveSleepLambda(HeuristicSensitivity.Balanced, afternoonAt2Pm);
        var nightBefore = tracker.GetEffectiveSleepLambda(HeuristicSensitivity.Balanced, nightAt2Am);

        for (var i = 0; i < 50; i++)
        {
            tracker.RecordSleepLambdaOutcome(nightAt2Am.AddMinutes(i), prematureOrCancelled: false);
        }

        var dayAfter = tracker.GetEffectiveSleepLambda(HeuristicSensitivity.Balanced, afternoonAt2Pm);
        var nightAfter = tracker.GetEffectiveSleepLambda(HeuristicSensitivity.Balanced, nightAt2Am);
        var (_, minLambda, maxLambda) = HeuristicBaselineTracker.GetSleepLambdaBounds(HeuristicSensitivity.Balanced);

        Assert.Equal(dayBefore, dayAfter, 6);
        Assert.True(nightAfter > nightBefore);
        Assert.InRange(nightAfter, minLambda, maxLambda);
    }

    [Fact]
    public void ActivityGatedCreating_IdleCreativeAppDoesNotTagCreating_ActiveComputeDoes()
    {
        var idleCode = BaseQuiet(idle: TimeSpan.FromMinutes(12), cpu: 1.5, gpu: 0.5, gpuCompute: 0.0, disk: 0.05, fgApp: "Code");
        var idleFlags = ActivityClassifier.ComputeRawFlags(
            idleCode, null, false, null, false, false, null, false, false, false, false, false, false);
        Assert.False(idleFlags.HasFlag(ActivityFlags.Creating));

        var activeRender = BaseQuiet(idle: TimeSpan.FromMinutes(12), cpu: 4.0, gpu: 55.0, gpuCompute: 50.0, disk: 0.2, fgApp: "blender");
        var activeFlags = ActivityClassifier.ComputeRawFlags(
            activeRender, null, false, null, false, false, null, false, false, false, false, false, false);
        Assert.True(activeFlags.HasFlag(ActivityFlags.Creating));

        var attendedTyping = BaseQuiet(idle: TimeSpan.FromSeconds(10), cpu: 1.5, gpu: 0.5, gpuCompute: 0.0, disk: 0.05, fgApp: "Code");
        var attendedFlags = ActivityClassifier.ComputeRawFlags(
            attendedTyping, null, false, null, false, false, null, false, false, false, false, false, false);
        Assert.True(attendedFlags.HasFlag(ActivityFlags.Creating));
    }

    [Fact]
    public void WakelockScoping_PerfBoostExcluded_ExecutionOnlySoft_ActiveLockScreenDisplayOnly()
    {
        var cfg = new HeuristicConfig { StuckRequestThresholdMinutes = 20, StuckDisplayRequestThresholdMinutes = 20 };

        // 1. PERFBOOST-only is completely excluded
        var evalPerf = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        evalPerf.Reset(T0);
        var perfReq = new[] { new ExternalRequestInfo("perf-driver", PowerRequestTypeFlags.PerfBoost, false, CallerType.Driver) };
        var rPerf = evalPerf.Evaluate(cfg, BaseQuiet(perfReq), T0.AddMinutes(17));
        Assert.True(rPerf.ShouldTriggerSleepWarning);
        Assert.False(rPerf.ShouldHoldSystemAwake);
        Assert.Empty(rPerf.ActiveMitigations!);

        // 2. EXECUTION-only holds system sleep while Score >= 0.20, then soft-decays without powercfg override flags
        var evalExec = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        evalExec.Reset(T0);
        var execReq = new[] { new ExternalRequestInfo("exec-worker.exe", PowerRequestTypeFlags.Execution, false, CallerType.Process) };
        var rExecHold = evalExec.Evaluate(cfg, BaseQuiet(execReq), T0.AddMinutes(10));
        Assert.False(rExecHold.ShouldTriggerSleepWarning);
        var rExecMit = evalExec.Evaluate(cfg, BaseQuiet(execReq), T0.AddMinutes(35));
        Assert.Single(rExecMit.ActiveMitigations!);
        Assert.Equal(MitigationKind.SoftStuckRequest, rExecMit.ActiveMitigations![0].Kind);
        Assert.Equal(PowerRequestTypeFlags.None, rExecMit.ActiveMitigations![0].MitigatedRequestFlags);

        // 3. ACTIVELOCKSCREEN-only holds displays only, never blocks system sleep, and soft-decays
        var evalLock = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        evalLock.Reset(T0);
        var lockReq = new[] { new ExternalRequestInfo("lock-ui.exe", PowerRequestTypeFlags.ActiveLockScreen, false, CallerType.Process) };
        var rLock = evalLock.Evaluate(cfg, BaseQuiet(lockReq), T0.AddMinutes(15));
        Assert.True(rLock.ShouldTriggerSleepWarning);
        Assert.False(rLock.ShouldHoldSystemAwake);
        var cfgLong = new HeuristicConfig { StuckDisplayRequestThresholdMinutes = 15, CustomQuietMinutesAc = 60 };
        evalLock.Reset(T0);
        evalLock.Evaluate(cfgLong, BaseQuiet(lockReq), T0.AddMinutes(5));
        var rLockMit = evalLock.Evaluate(cfgLong, BaseQuiet(lockReq), T0.AddMinutes(25));
        Assert.Single(rLockMit.ActiveMitigations!);
        Assert.Equal(MitigationKind.SoftStuckRequest, rLockMit.ActiveMitigations![0].Kind);
        Assert.Equal(WakelockRequestScope.DisplayOnly, rLockMit.ActiveMitigations![0].RequestScope);
    }

    [Fact]
    public void BayesianWakelock_SilentAudioConvergesToZeroAcrossRestarts_SrvnetSubsystemAware_LegacyDecaysFast()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var audioReq = new ExternalRequestInfo("SteelSeries Sonar", PowerRequestTypeFlags.System, false, CallerType.Driver, "drv:sonar", "SteelSeries Sonar", "An audio stream is currently in use.");

        // 6 uncorroborated clean silent overrides drive p_trust below 0.20 -> Score == 0.00 across restarts
        for (var i = 0; i < 6; i++)
        {
            tracker.RecordWakelockSilentOverrideClean(audioReq, "drv:sonar", WakelockRequestScope.SystemSleep, T0.AddHours(i));
        }

        // Persist & reload state into brand-new tracker/evaluator
        var json = JsonSerializer.Serialize(tracker.State);
        var reloaded = JsonSerializer.Deserialize<HeuristicBaselineState>(json)!;
        var eval2 = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(reloaded, T0.AddHours(8)));
        var cfg = new HeuristicConfig { StuckRequestThresholdMinutes = 45 };
        eval2.Reset(T0.AddHours(8));
        var res = eval2.Evaluate(cfg, BaseQuiet([audioReq], audioApps: [], maxAudioPeak: 0.0), T0.AddHours(8).AddSeconds(30));
        var wlScore = eval2.Tracker.EvaluateWakelockScore(audioReq, "drv:sonar", WakelockRequestScope.SystemSleep, 0.5, 10.0, 0, 0.5, T0.AddHours(8).AddSeconds(30));
        Assert.Equal(0.0, wlScore.PTrust, 3);
        Assert.Equal(0.0, wlScore.Score, 3);
        Assert.Single(res.ActiveMitigations!);

        // Regret rapidly recovers trust
        eval2.Tracker.RecordWakelockRegret(audioReq, "drv:sonar", WakelockRequestScope.SystemSleep, 1.0, T0.AddHours(9));
        var recovered = eval2.Tracker.EvaluateWakelockScore(audioReq, "drv:sonar", WakelockRequestScope.SystemSleep, 0.0, 10.0, 0, 0.0, T0.AddHours(9));
        Assert.True(recovered.PTrust > 0.20);

        // Legacy Kernel Caller decays back toward neutral much faster (3d half-life) than named driver (30d)
        var legacyReq = new ExternalRequestInfo("Legacy Kernel Caller", PowerRequestTypeFlags.System, false, CallerType.Driver, "drv:legacy");
        var namedReq = new ExternalRequestInfo("SpecificVendorDrv", PowerRequestTypeFlags.System, false, CallerType.Driver, "drv:vendor");
        for (var i = 0; i < 6; i++)
        {
            tracker.RecordWakelockSilentOverrideClean(legacyReq, "drv:legacy", WakelockRequestScope.SystemSleep, T0);
            tracker.RecordWakelockSilentOverrideClean(namedReq, "drv:vendor", WakelockRequestScope.SystemSleep, T0);
        }
        var legacyAfter7d = tracker.EvaluateWakelockScore(legacyReq, "drv:legacy", WakelockRequestScope.SystemSleep, 0.0, 10.0, 0, 0.0, T0.AddDays(7));
        var namedAfter7d = tracker.EvaluateWakelockScore(namedReq, "drv:vendor", WakelockRequestScope.SystemSleep, 0.0, 10.0, 0, 0.0, T0.AddDays(7));
        Assert.True(legacyAfter7d.PTrust > namedAfter7d.PTrust + 0.15,
            $"Expected Legacy Kernel Caller ({legacyAfter7d.PTrust:0.00}) to recover faster than named driver ({namedAfter7d.PTrust:0.00})");

        // srvnet network driver: uncorroborated at 0 KB/s, corroborated when active transfer >= 64 KB/s
        var srvReq = new ExternalRequestInfo("srvnet", PowerRequestTypeFlags.System, false, CallerType.Driver, "drv:srvnet", "srvnet", "Active network file share");
        var evalSrv = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        evalSrv.Reset(T0);
        var rSrvActive = evalSrv.Evaluate(cfg, BaseQuiet([srvReq], netDown: 200.0, netUp: 100.0), T0.AddMinutes(1));
        Assert.Equal(HeuristicPhase.BackgroundWork, rSrvActive.Phase);
        var rSrvIdle = evalSrv.Evaluate(cfg, BaseQuiet([srvReq], netDown: 0.0, netUp: 0.0), T0.AddMinutes(5));
        Assert.NotEqual(HeuristicPhase.BackgroundWork, rSrvIdle.Phase);
    }

    [Fact]
    public void WakelockAutoIgnore_UndoIsSticky_PreventsFutureAutoIgnoring()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var req = new ExternalRequestInfo("noisy-agent.exe", PowerRequestTypeFlags.System, false, CallerType.Process, "proc:noisy-agent.exe");
        for (var i = 0; i < 6; i++)
        {
            tracker.RecordWakelockSilentOverrideClean(req, "proc:noisy-agent.exe", WakelockRequestScope.SystemSleep, T0.AddMinutes(i));
        }

        var adj = tracker.GetLearnedAdjustments().FirstOrDefault(a => a.Kind == LearnedAdjustmentKind.WakelockAutoIgnore);
        Assert.NotNull(adj);

        var undone = tracker.UndoLearnedAdjustment(adj!.Id, T0.AddMinutes(10));
        Assert.NotEmpty(undone);

        // Even after 10 more silent clean overrides, sticky undo keeps trust above threshold
        for (var i = 0; i < 10; i++)
        {
            tracker.RecordWakelockSilentOverrideClean(req, "proc:noisy-agent.exe", WakelockRequestScope.SystemSleep, T0.AddMinutes(20 + i));
        }
        var postUndo = tracker.EvaluateWakelockScore(req, "proc:noisy-agent.exe", WakelockRequestScope.SystemSleep, 0.0, 30.0, 0, 0.0, T0.AddMinutes(35));
        Assert.False(postUndo.IsAutoIgnoredAtZero);
        Assert.True(postUndo.PTrust >= 0.60);
    }

    [Fact]
    public void SchemaV2ToV3Migration_SanitizesDaemons_AmbientBrowsers_GpuWorkP50_AndAudiodgMediaAway()
    {
        var v2 = new HeuristicBaselineState
        {
            SchemaVersion = 2,
            Signals = new Dictionary<string, SignalBaselineRecord>(StringComparer.OrdinalIgnoreCase)
            {
                [HeuristicBaselineTracker.KeyGpu] = new()
                {
                    SignalKey = HeuristicBaselineTracker.KeyGpu,
                    UpperP85 = 6.0,
                    WorkP50 = 30.2,
                    WorkP85 = 58.0,
                    WorkSampleMinutes = 142.0
                }
            },
            RecurringJobs = new Dictionary<string, RecurringJobRecord>(StringComparer.OrdinalIgnoreCase)
            {
                ["svchost"] = new() { StartsUtc = [T0, T0.AddHours(2), T0.AddHours(5)] },
                ["hass.agent"] = new() { StartsUtc = [T0, T0.AddHours(3)] },
                ["blitz"] = new() { StartsUtc = [T0, T0.AddHours(4)] },
                ["vivaldi"] = new() { StartsUtc = [T0, T0.AddHours(1)] },
                ["handbrake"] = new() { StartsUtc = [T0, T0.AddDays(-1)] }
            },
            LearnedAppKinds = new Dictionary<string, LearnedAppKindRecord>(StringComparer.OrdinalIgnoreCase)
            {
                ["wow"] = new() { GameMinutes = 180.0, GameDays = 3, LastSeenUtc = T0 },
                ["audiodg"] = new() { VideoMinutes = 20.0, LastSeenUtc = T0 }
            }
        };
        v2.EnsureRoutinesNormalized(force: true);
        v2.Routine.HourlyObservedMinutes[14] = 600.0;
        v2.Routine.HourlyMediaMinutes[14] = 60.0; // 10% media share
        v2.Routine.AwayCounts[14 * AwayBuckets.Count + 4] = 20.0;
        v2.Routine.MediaAwayCounts[14 * AwayBuckets.Count + 4] = 40.0;

        var migrated = LearnedProfileMigrator.MigrateToCurrent(v2, T0);

        Assert.Equal(HeuristicBaselineState.CurrentSchemaVersion, migrated.SchemaVersion);
        Assert.Equal(3, migrated.SchemaVersion);
        Assert.False(migrated.RecurringJobs.ContainsKey("svchost"));
        Assert.False(migrated.RecurringJobs.ContainsKey("hass.agent"));
        Assert.False(migrated.RecurringJobs.ContainsKey("blitz"));
        Assert.False(migrated.RecurringJobs.ContainsKey("vivaldi"));
        Assert.True(migrated.RecurringJobs.ContainsKey("handbrake"));
        Assert.False(migrated.LearnedAppKinds.ContainsKey("audiodg"));
        Assert.True(migrated.Signals[HeuristicBaselineTracker.KeyGpu].WorkP50 <= 20.0);
        Assert.True(migrated.Signals[HeuristicBaselineTracker.KeyGpu].WorkSampleMinutes <= 12.0);
        Assert.True(migrated.Routine.AwayCounts.Sum() > 40.0);
        Assert.True(migrated.Routine.MediaAwayCounts.Sum() < 20.0);
    }
}
