using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class HeuristicsV131AuditTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private sealed class StubPower : ISystemPowerController
    {
        public int ClearHoldCalls { get; private set; }
        public bool HibernateAvailable { get; set; } = true;
        public string CurrentExecutionStateSummary => "ES_CONTINUOUS";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;
        public bool IsHibernateAvailable() => HibernateAvailable;
        public PowerCommandResult ApplyKeepAwakeHold(bool s, bool d, bool sh, string r) => new(true, "hold");
        public PowerCommandResult ClearKeepAwakeHold()
        {
            ClearHoldCalls++;
            return new(true, "clear");
        }
        public PowerCommandResult TurnOffDisplays() => new(true, "disp");
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction a) => new(true, a.ToString());
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid g, CancellationToken ct = default) => Task.FromResult(new PowerCommandResult(true, "plan"));
        public void Dispose() { }
    }

    private sealed class FailingMitigationController : ISystemMitigationController
    {
        public Task<PowerCommandResult> ApplyTemporaryRequestOverrideAsync(CallerType ct, string raw, PowerRequestTypeFlags flags, CancellationToken token = default) =>
            Task.FromResult(new PowerCommandResult(false, "apply", ErrorMessage: "denied"));
        public Task<PowerCommandResult> RemoveTemporaryRequestOverrideAsync(CallerType ct, string raw, PowerRequestTypeFlags prev, CancellationToken token = default) =>
            Task.FromResult(new PowerCommandResult(false, "remove", ErrorMessage: "denied"));
        public Task<PowerCommandResult> ApplyTemporaryDisableDeviceWakeAsync(string dev, CancellationToken token = default) =>
            Task.FromResult(new PowerCommandResult(false, "dev-off", ErrorMessage: "denied"));
        public Task<PowerCommandResult> RestoreDeviceWakeAsync(string dev, CancellationToken token = default) =>
            Task.FromResult(new PowerCommandResult(false, "dev-on", ErrorMessage: "denied"));
    }

    private sealed class StubTelemetry : ISystemTelemetryProvider
    {
        public SystemTelemetrySnapshot Next { get; set; } = MakeSnap(T0, TimeSpan.FromMinutes(20));

        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx, bool pollXInput, bool includeProcesses, bool pollAudioPlayback,
            bool pollFullscreen, bool pollSystemResources, IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan, bool pollGameDetection = false, GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75, bool pollRemoteSession = false) => Next;

        public IReadOnlyList<string> GetNetworkAdapterNames() => ["Ethernet"];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private static SystemTelemetrySnapshot MakeSnap(
        DateTimeOffset now,
        TimeSpan idle,
        double cpu = 1.0,
        double gpu = 1.0,
        double disk = 0.2,
        double netDown = 2.0,
        string? topCpu = null,
        string? topDisk = null,
        IReadOnlyList<string>? audio = null,
        double audioPeak = 0.0,
        IReadOnlyList<ExternalRequestInfo>? requests = null,
        GameDetectionSnapshot? game = null,
        RemoteSessionSnapshot? remote = null,
        bool isLocked = false,
        bool hasBattery = false,
        bool onBattery = false,
        int? batteryPct = null,
        bool? isLidClosed = null,
        double? thermalC = null) =>
        new(
            SampledUtc: now,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: netDown,
            AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: hasBattery,
            IsOnBattery: onBattery,
            BatteryPercent: batteryPct,
            RunningProcessNames: new HashSet<string>(),
            RawLastInputIdle: idle,
            KeyboardIdle: idle,
            MouseIdle: idle,
            ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false,
            CursorX: 0,
            CursorY: 0,
            LastCursorDeltaPx: 0,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: audio ?? [],
            MaxAudioPeakLevel: audioPeak,
            IsFullscreenAppActive: false,
            FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications",
            HasActiveExternalBlockingRequests: (requests?.Count ?? 0) > 0,
            ActiveExternalRequestCallers: requests?.Select(r => r.CallerName).ToList() ?? [],
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: requests ?? [],
            TopCpuProcessName: topCpu,
            TopDiskProcessName: topDisk,
            IsSessionLocked: isLocked,
            GameDetection: game,
            RemoteSession: remote,
            IsLidClosed: isLidClosed,
            ThermalCelsius: thermalC,
            NetworkDownloadKBps: netDown);

    [Fact]
    public void GetEffectiveSleepLambda_DoesNotCompoundDecayAcrossRepeatedReads()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        tracker.RecordSleepLambdaOutcome(T0, prematureOrCancelled: true, regretWeight: 1.0);
        var checkAt = T0.AddDays(1);
        var first = tracker.GetEffectiveSleepLambda(HeuristicSensitivity.Balanced, checkAt);
        var last = first;
        for (var i = 0; i < 200; i++)
        {
            last = tracker.GetEffectiveSleepLambda(HeuristicSensitivity.Balanced, checkAt);
        }
        Assert.Equal(first, last, 10);
        Assert.True(last < 0.23, $"expected decayed offset to stay intact, got {last}");
    }

    [Fact]
    public void RecordWakelockSilentOverrideClean_CapsBeta_SoRegretCanRecoverTrust()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var req = new ExternalRequestInfo("noisy.exe", PowerRequestTypeFlags.System, false, CallerType: CallerType.Process);
        for (var i = 0; i < 40; i++)
        {
            tracker.RecordWakelockSilentOverrideClean(req, "PROCESS:noisy.exe", WakelockRequestScope.SystemSleep, T0.AddHours(i * 4));
        }
        var post = tracker.GetWakelockPosterior(CallerType.Process, "PROCESS:noisy.exe", WakelockRequestScope.SystemSleep)!;
        Assert.True(post.Beta <= 20.0, $"Beta should be capped at 20.0, got {post.Beta}");

        tracker.RecordWakelockRegret(req, "PROCESS:noisy.exe", WakelockRequestScope.SystemSleep, 1.0, T0.AddHours(200));
        var eval = tracker.EvaluateWakelockScore(req, "PROCESS:noisy.exe", WakelockRequestScope.SystemSleep, 0.0, 30.0, 0, 0.0, T0.AddHours(200));
        Assert.True(eval.PTrust > 0.0, $"Expected trust recovery after regret, got {eval.PTrust}");
    }

    [Fact]
    public void CorruptPartialProfile_NullSignalsAndNaNValues_ConstructAndEvaluateCleanly()
    {
        var corrupt = new HeuristicBaselineState
        {
            Signals = null!,
            BatterySignals = null!,
            ContextSignals = null!,
            HibernateCaution = double.NaN,
            MediaPatienceMinutes = double.PositiveInfinity,
            Routine = new HourlyUsageProfile
            {
                HourlyObservedMinutes = [double.NaN, double.NegativeInfinity, -5.0, 60.0],
                HourlyActiveMinutes = [double.NaN, double.PositiveInfinity, -1.0, 30.0]
            },
            PendingAway = new PendingAwayEpisode { StartUtc = T0, StartedActivities = (ActivityFlags)1024 }
        };

        var tracker = new HeuristicBaselineTracker(corrupt, T0);
        var policy = tracker.EvaluateMultitaskPolicy((ActivityFlags)1024, T0, 10, 0.3, 4, 30, 2, 15);
        Assert.True(double.IsFinite(policy.SleepWaitMinutes) && policy.SleepWaitMinutes >= 4.0);
        Assert.True(double.IsFinite(policy.DisplayPatienceMinutes) && policy.DisplayPatienceMinutes >= 2.0);
        Assert.Equal(0.0, tracker.State.HibernateCaution);
        Assert.Equal(0.0, tracker.State.MediaPatienceMinutes);
        Assert.Equal(ActivityFlags.Normal, tracker.State.PendingAway!.StartedActivities);

        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);
        var res = eval.Evaluate(new HeuristicConfig(), MakeSnap(T0.AddSeconds(5), TimeSpan.FromMinutes(20)), T0.AddSeconds(5));
        Assert.True(double.IsFinite(res.CompositeWorkScore));
    }

    [Fact]
    public void ObserveOfflineOrSleepGap_RespectsDriftGuardAndDoesNotCrashAcrossLongGap()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        // Trigger timezone-shift guard with an explicit offset jump
        tracker.ObserveRoutineMinute(T0, true, 1.0, localOffsetOverride: TimeSpan.FromHours(-8));
        tracker.ObserveRoutineMinute(T0.AddMinutes(1), true, 1.0, localOffsetOverride: TimeSpan.FromHours(1));
        Assert.True(tracker.IsRoutineDriftGuardActive(T0.AddMinutes(2)));
        Assert.Equal(0.0, tracker.ObserveOfflineOrSleepGap(T0.AddMinutes(2), T0.AddHours(6), isKnownSystemSuspend: true));

        // Normal multi-hour gap without drift guard credits exact minutes
        var clean = new HeuristicBaselineTracker(null, T0);
        var credited = clean.ObserveOfflineOrSleepGap(T0, T0.AddHours(5), isKnownSystemSuspend: true);
        Assert.Equal(300.0, credited, 3);
    }

    [Fact]
    public void PatienceNoteLearned_UsesDecayedCurrent_SoStaleRecordStillEmitsUndoableLesson()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        tracker.RecordAppSleepOutcome("code", cameStraightBack: true, T0, regretScale: 1.0);
        tracker.RecordAppSleepOutcome("code", cameStraightBack: true, T0.AddMinutes(5), regretScale: 1.0);
        var beforeCount = tracker.GetLearnedAdjustments().Count;

        // 45 days later, stored patience decayed well below original peak
        var later = T0.AddDays(45);
        tracker.RecordAppSleepOutcome("code", cameStraightBack: true, later, regretScale: 1.0);
        Assert.True(tracker.GetLearnedAdjustments().Count > beforeCount);
    }

    [Fact]
    public void PruneUnusedAppEntries_PreservesSuppressedKinds_AndRestoreIsIdempotent()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        tracker.SuppressGameLearning("ignoredgame.exe", T0);
        tracker.State.LearnedAppKinds["ignoredgame"].SuppressedKinds |= ActivityFlags.WatchingVideo;
        tracker.State.LearnedAppKinds["ignoredgame"].LastSeenUtc = T0;

        tracker.PruneUnusedAppEntries(T0.AddDays(120));
        Assert.True(tracker.State.LearnedAppKinds.ContainsKey("ignoredgame"));

        var (firstRestore, _, _) = tracker.RestoreLockedItemInBaseline("app-activity:ignoredgame:WatchingVideo", T0.AddDays(121));
        var (secondRestore, _, _) = tracker.RestoreLockedItemInBaseline("app-activity:ignoredgame:WatchingVideo", T0.AddDays(122));
        Assert.True(firstRestore);
        Assert.False(secondRestore);

        // Restoring a wakelock decays stale Beta before stamping LastUpdatedUtc
        var req = new ExternalRequestInfo("old.exe", PowerRequestTypeFlags.System, false, CallerType: CallerType.Process);
        for (var i = 0; i < 6; i++)
        {
            tracker.RecordWakelockStuckVerdict(req, "PROCESS:old.exe", WakelockRequestScope.SystemSleep, T0);
        }
        var postKey = HeuristicBaselineTracker.BuildWakelockPosteriorKey(CallerType.Process, "PROCESS:old.exe", WakelockRequestScope.SystemSleep);
        tracker.State.WakelockPosteriors[postKey].AutoIgnoreSuppressedByUndo = true;
        var betaBefore = tracker.State.WakelockPosteriors[postKey].Beta;
        var (wlRestored, _, _) = tracker.RestoreLockedItemInBaseline($"wakelock:{postKey}", T0.AddDays(60));
        Assert.True(wlRestored);
        Assert.True(tracker.State.WakelockPosteriors[postKey].Beta < betaBefore);
    }

    [Fact]
    public void EstimateStayAway_Past24Hours_ReturnsNonNegativeMedian()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        for (var d = 0; d < 10; d++)
        {
            tracker.RecordAway(new RecordedAway(T0.AddDays(d), TimeSpan.FromHours(30), AwayContext.Normal), T0.AddDays(d).AddHours(30));
        }
        var est = tracker.EstimateStayAway(T0.AddDays(10), AwayContext.Normal, awaySoFarMinutes: 1500, moreMinutes: 60);
        Assert.NotNull(est);
        Assert.True(est!.MedianRemainingMinutes >= 0.0, $"Median should be >= 0, got {est.MedianRemainingMinutes}");
    }

    [Fact]
    public void PredictCaredJob_DoesNotReturnMissedJob45MinutesInThePast()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        tracker.RecordAppFeedback(["backup"], cared: true, T0);
        tracker.RecordAppFeedback(["backup"], cared: true, T0.AddMinutes(1));
        tracker.RecordAppFeedback(["backup"], cared: true, T0.AddMinutes(2));
        Assert.Equal(AppCareVerdict.Protected, tracker.GetAppCare("backup"));

        var jobLocal = new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeZoneInfo.Local.GetUtcOffset(T0.DateTime));
        tracker.State.RecurringJobs["backup"] = new RecurringJobRecord
        {
            StartsUtc =
            [
                jobLocal.AddDays(-5).ToUniversalTime(),
                jobLocal.AddDays(-4).ToUniversalTime(),
                jobLocal.AddDays(-3).ToUniversalTime(),
                jobLocal.AddDays(-2).ToUniversalTime(),
                jobLocal.AddDays(-1).ToUniversalTime()
            ]
        };

        var checkAt = jobLocal.AddMinutes(45).ToUniversalTime();
        Assert.Null(tracker.PredictCaredJob(checkAt, TimeSpan.FromMinutes(30)));
    }

    [Fact]
    public void BuildActiveUseDecisionReason_ClassifiesActiveGame_AndRemoteStreaming()
    {
        var cfg = new HeuristicConfig();
        var gameEval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        gameEval.Reset(T0);
        var gameSnap = MakeSnap(
            T0.AddSeconds(5),
            TimeSpan.FromMinutes(5),
            game: new GameDetectionSnapshot(true, false, GameDetectionLayer.KnownGame, "wow.exe", "World of Warcraft", "Known game", true));
        var gameRes = gameEval.Evaluate(cfg, gameSnap, T0.AddSeconds(5));
        Assert.StartsWith("Veto: Gaming", gameRes.DecisionReason, StringComparison.Ordinal);

        var remoteEval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        remoteEval.Reset(T0);
        var remoteSnap = MakeSnap(
            T0.AddSeconds(5),
            TimeSpan.FromMinutes(5),
            remote: new RemoteSessionSnapshot(false, null, null, StreamingHost: "Sunshine"));
        var remoteRes = remoteEval.Evaluate(cfg, remoteSnap, T0.AddSeconds(5));
        Assert.Equal("Remote Session", remoteRes.ActivityContextLabel);
    }

    [Fact]
    public void BeginPostWakeObservation_BackwardClockJumpDoesNotCreditApps_AndCleanSleepUpdatesLambda()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);
        eval.RecordUserCancelOrDelay(TimeSpan.FromMinutes(5), T0.AddSeconds(1));
        var lambdaAfterCancel = tracker.State.AdaptiveLambdaOffsetByDaypart[HeuristicBaselineTracker.GetDaypartIndex(T0)];

        eval.Evaluate(new HeuristicConfig(), MakeSnap(T0.AddSeconds(10), TimeSpan.FromMinutes(20), cpu: 40, topCpu: "render"), T0.AddSeconds(10));
        eval.NoteSleepExecuted(T0.AddSeconds(15));
        // Backward clock jump
        eval.BeginPostWakeObservation(null, T0.AddMinutes(-30));
        Assert.Equal(AppCareVerdict.Unknown, tracker.GetAppCare("render"));

        // Clean sleep (>10m) updates lambda upward
        eval.Reset(T0.AddMinutes(30));
        eval.NoteSleepExecuted(T0.AddMinutes(30));
        eval.BeginPostWakeObservation(null, T0.AddMinutes(60));
        var lambdaAfterClean = tracker.State.AdaptiveLambdaOffsetByDaypart[HeuristicBaselineTracker.GetDaypartIndex(T0.AddMinutes(30))];
        Assert.True(lambdaAfterClean > lambdaAfterCancel, $"expected {lambdaAfterClean} > {lambdaAfterCancel}");
    }

    [Fact]
    public void DisplayOnlyMitigation_DoesNotMaskUnmitigatedSystemSleepRequest()
    {
        var cfg = new HeuristicConfig();
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        var req = new ExternalRequestInfo("app.exe", PowerRequestTypeFlags.System | PowerRequestTypeFlags.Display, false, CallerType: CallerType.Process, CanonicalKey: "PROCESS:app.exe");
        eval.Mitigations.ActiveMitigations.Add(new TemporaryMitigationRecord
        {
            MitigationId = "disp-only-1",
            Kind = MitigationKind.SoftStuckRequest,
            State = MitigationState.Active,
            TargetName = "app.exe",
            CanonicalKey = "PROCESS:app.exe",
            RawTargetName = "app.exe",
            CallerType = CallerType.Process,
            RequestScope = WakelockRequestScope.DisplayOnly,
            CreatedUtc = T0,
            ExpiresUtc = T0.AddHours(24),
            EvidenceSummary = "display only"
        });

        var res = eval.Evaluate(cfg, MakeSnap(T0.AddSeconds(5), TimeSpan.FromSeconds(5), requests: [req]), T0.AddSeconds(5));
        Assert.NotNull(res.WakelockNotes);
        Assert.True(res.WakelockNotes!.TryGetValue("PROCESS:app.exe", out var note));
        Assert.DoesNotContain("Overridden (TTL)", note.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BackgroundCpuProcess_DoesNotZeroUnrelatedVmDiskScore()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var tracker = new HeuristicBaselineTracker(null, T0);
        for (var i = 0; i < 20; i++)
        {
            tracker.RecordAppFeedback(["noisycpu"], cared: false, T0.AddMinutes(i));
        }
        Assert.Equal(AppCareVerdict.Background, tracker.GetAppCare("noisycpu"));

        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);
        HeuristicEvaluationResult? last = null;
        var cpuBusy = Math.Max(20.0, HeuristicAutoSleepEvaluator.GetOwnerBusyCpuThreshold() + 10.0);
        for (var s = 0; s <= 7 * 60; s += 5)
        {
            last = eval.Evaluate(cfg, MakeSnap(T0.AddSeconds(s), TimeSpan.FromMinutes(20), cpu: cpuBusy, topCpu: "noisycpu", disk: 40.0, topDisk: "vmmem"), T0.AddSeconds(s));
        }
        var disk = last!.Signals.Single(x => x.SignalKey == HeuristicBaselineTracker.KeyDiskIo);
        Assert.True(disk.EffectiveContribution > 0.0, "unrelated VM disk score must not be zeroed by background CPU process");
    }

    [Fact]
    public void DisplayTarget_ClampsBelowShortenedQuietTarget_AndScreenRowDeduplicatesCount()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative };
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        var reqs = new[]
        {
            new ExternalRequestInfo("chrome.exe", PowerRequestTypeFlags.Display, false, CallerType: CallerType.Process),
            new ExternalRequestInfo("chrome.exe", PowerRequestTypeFlags.Display, false, CallerType: CallerType.Process),
            new ExternalRequestInfo("chrome.exe", PowerRequestTypeFlags.Display, false, CallerType: CallerType.Process)
        };
        // Low battery shortens quietTarget to 2m
        var res = eval.Evaluate(cfg, MakeSnap(T0.AddSeconds(5), TimeSpan.FromMinutes(5), hasBattery: true, onBattery: true, batteryPct: 8, requests: reqs), T0.AddSeconds(5));
        Assert.True(res.QuietTarget <= TimeSpan.FromMinutes(2.1));
        Assert.DoesNotContain("+1", res.Signals.Single(s => s.SignalKey == HeuristicAutoSleepEvaluator.ContextRowPrefix + "Screen").CurrentReadingText, StringComparison.Ordinal);

        // Locked PC caps quietTarget below 8m display-off default -> WaitReceipt must not show display-off >= sleep
        var locked = eval.Evaluate(cfg, MakeSnap(T0.AddSeconds(10), TimeSpan.FromMinutes(5), isLocked: true), T0.AddSeconds(10));
        Assert.DoesNotContain("Turn off displays at 8m", locked.WaitReceipt!.ResultingPlanText, StringComparison.Ordinal);
    }

    [Fact]
    public void NaNTelemetryAndBackwardClockJump_DoNotPoisonEmaOrStallAudioGrace()
    {
        var cfg = new HeuristicConfig();
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        eval.Evaluate(cfg, MakeSnap(T0.AddSeconds(5), TimeSpan.FromMinutes(20), cpu: 2.0), T0.AddSeconds(5));
        var nanRes = eval.Evaluate(cfg, MakeSnap(T0.AddSeconds(10), TimeSpan.FromMinutes(20), cpu: double.NaN, gpu: double.PositiveInfinity), T0.AddSeconds(10));
        Assert.True(double.IsFinite(nanRes.CompositeWorkScore));

        // Audio played then stopped -> backward clock jump by 1 hour must not trigger permanent post-audio grace veto
        eval.Evaluate(cfg, MakeSnap(T0.AddSeconds(15), TimeSpan.FromMinutes(20), audio: ["Spotify"], audioPeak: 0.3), T0.AddSeconds(15));
        eval.Evaluate(cfg, MakeSnap(T0.AddSeconds(20), TimeSpan.FromMinutes(20), audio: [], audioPeak: 0.0), T0.AddSeconds(20));
        var afterBackJump = eval.Evaluate(cfg, MakeSnap(T0.AddHours(-1), TimeSpan.FromMinutes(20), audio: [], audioPeak: 0.0), T0.AddHours(-1));
        Assert.DoesNotContain("post-audio grace", afterBackJump.HoldOrQuietReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HotBagThermalGuard_RequiresContinuousCeilingDuration_NotSparseGap()
    {
        var guard = new HotBagThermalGuard();
        var a1 = MakeSnap(T0, TimeSpan.FromMinutes(5), hasBattery: true, onBattery: true, batteryPct: 80, isLidClosed: true, thermalC: 79.0);
        Assert.False(guard.Evaluate(a1, TimeSpan.FromMinutes(5), T0, enabled: true).IsTriggered);
        // Single 80.5°C sample 90 seconds later must NOT trigger sustained ceiling (it's only been at >=80°C for 0s)
        var a2 = MakeSnap(T0.AddSeconds(90), TimeSpan.FromMinutes(6), hasBattery: true, onBattery: true, batteryPct: 80, isLidClosed: true, thermalC: 80.5);
        Assert.False(guard.Evaluate(a2, TimeSpan.FromMinutes(6), T0.AddSeconds(90), enabled: true).IsTriggered);
        // Sustained at 80.5°C for 60s triggers
        var a3 = MakeSnap(T0.AddSeconds(150), TimeSpan.FromMinutes(7), hasBattery: true, onBattery: true, batteryPct: 80, isLidClosed: true, thermalC: 80.5);
        Assert.True(guard.Evaluate(a3, TimeSpan.FromMinutes(7), T0.AddSeconds(150), enabled: true).IsTriggered);
    }

    [Fact]
    public async Task Coordinator_AlwaysAllowGuid_DedupWake_ProbeRollback_DisarmLog_AndFactoryResetHoldClear()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg-v131-coord-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "wg.db");
        var profPath = Path.Combine(dir, "learned-profile.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var profileStore = new UserLearnedProfileStore(profPath);
            var configStore = new SleepControlConfigStore(store, profileStore);
            var power = new StubPower();
            var tel = new StubTelemetry();
            using var coord = new SleepControlCoordinator(
                configStore, store, tel, power, () => [], () => null,
                mitigationController: new FailingMitigationController(),
                initialNowUtc: T0);

            // 1. AlwaysAllow with mitigation GUID must store CanonicalKey, never raw GUID
            var mitId = "guid-12345-abcde";
            coord.GetActiveTemporaryMitigations(); // smoke
            var mitState = configStore.LoadHeuristicMitigations();
            mitState.ActiveMitigations.Add(new TemporaryMitigationRecord
            {
                MitigationId = mitId,
                Kind = MitigationKind.SoftStuckRequest,
                State = MitigationState.Active,
                TargetName = "leaky.exe",
                CanonicalKey = "PROCESS:leaky.exe",
                RawTargetName = "leaky.exe",
                CallerType = CallerType.Process,
                CreatedUtc = T0,
                ExpiresUtc = T0.AddHours(24),
                EvidenceSummary = "test"
            });
            configStore.SaveHeuristicMitigations(mitState, T0);
            await coord.ReloadFromStoreAsync(T0);

            Assert.True(await coord.AlwaysAllowHeuristicTargetAsync(mitId, T0.AddMinutes(1)));
            var allowedKeys = coord.GetAlwaysAllowedCallerKeys();
            Assert.Contains("PROCESS:leaky.exe", allowedKeys, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(mitId, allowedKeys, StringComparer.OrdinalIgnoreCase);

            // 2. Failed OS revert in ProbeHeuristicMitigationNowAsync rolls back to Active
            var mitState2 = configStore.LoadHeuristicMitigations();
            mitState2.ActiveMitigations.Add(new TemporaryMitigationRecord
            {
                MitigationId = "probe-fail-1",
                Kind = MitigationKind.TemporaryRequestOverride,
                State = MitigationState.Active,
                TargetName = "drv",
                CanonicalKey = "DRIVER:drv",
                RawTargetName = "drv",
                CallerType = CallerType.Driver,
                MitigatedRequestFlags = PowerRequestTypeFlags.System,
                CreatedUtc = T0,
                ExpiresUtc = T0.AddHours(24),
                EvidenceSummary = "test"
            });
            configStore.SaveHeuristicMitigations(mitState2, T0.AddMinutes(2));
            await coord.ReloadFromStoreAsync(T0.AddMinutes(2));

            Assert.False(await coord.ProbeHeuristicMitigationNowAsync("probe-fail-1", T0.AddMinutes(3)));
            var stillActive = Assert.Single(coord.GetActiveTemporaryMitigations(), m => m.MitigationId == "probe-fail-1");
            Assert.Equal(MitigationState.Active, stillActive.State);

            // 3. DisarmHeuristicLog records actual next mode (KeepAwake, not Heuristic)
            coord.SetMode(SleepControlMode.Heuristic, ChangeInitiator.User, nowOverrideUtc: T0.AddMinutes(4));
            coord.SetMode(SleepControlMode.KeepAwake, ChangeInitiator.User, nowOverrideUtc: T0.AddMinutes(5));
            var disarm = store.GetChangeLog(50).First(e => e.ActionType == ChangeActionType.HeuristicDisarmed);
            Assert.Equal("KeepAwake", disarm.NewValue);

            // 4. Duplicate NotifySystemWakeDetected within 45s is deduplicated
            coord.SetMode(SleepControlMode.Heuristic, ChangeInitiator.User, nowOverrideUtc: T0.AddMinutes(6));
            var wakeLogsBefore = store.GetChangeLog(100).Count;
            coord.NotifySystemResumed(T0.AddMinutes(10), new LastWakeInfo(T0.AddMinutes(10), "HID", "", "Test"));
            coord.NotifySystemWakeDetected(T0.AddMinutes(10).AddSeconds(15));
            Assert.Equal(wakeLogsBefore, store.GetChangeLog(100).Count);

            // 5. ResetToFactoryDefaultsAsync clears KeepAwake hold
            coord.StartKeepAwake(30, ChangeInitiator.User, nowOverrideUtc: T0.AddMinutes(12));
            var clearsBefore = power.ClearHoldCalls;
            await coord.ResetToFactoryDefaultsAsync(T0.AddMinutes(13));
            Assert.True(power.ClearHoldCalls > clearsBefore);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void UserLearnedProfileStore_BackupRecovery_PreservesBakAndLastSavedUtc()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg-prof-rec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var profPath = Path.Combine(dir, "learned-profile.json");
        try
        {
            var store = new UserLearnedProfileStore(profPath);
            var originalSaved = new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);
            var baseline = new HeuristicBaselineTracker(null, originalSaved).State;
            store.Save(baseline, originalSaved);
            // Save a second time so .bak holds valid previous JSON
            store.Save(baseline, originalSaved.AddHours(1));
            // Corrupt primary file
            File.WriteAllText(profPath, "{ corrupt-json!!!");

            var recovered = store.Load(originalSaved.AddHours(5));
            Assert.NotNull(recovered);
            // .bak must STILL be valid JSON (not overwritten by corrupt primary)
            var bakText = File.ReadAllText(store.BackupFilePath);
            Assert.DoesNotContain("corrupt-json", bakText, StringComparison.Ordinal);
            // LastSavedUtc must preserve original backup timestamp instead of clobbering with now
            Assert.Equal(originalSaved, recovered!.LastSavedUtc);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
