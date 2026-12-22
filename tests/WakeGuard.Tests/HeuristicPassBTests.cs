using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class HeuristicPassBTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset LocalAt(int year, int month, int day, int hour, int minute = 0)
    {
        var dt = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Local);
        return new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
    }

    private sealed class PassBTelemetryProvider : ISystemTelemetryProvider
    {
        public double CpuPercent { get; set; } = 2.0;
        public double GpuPercent { get; set; } = 1.0;
        public double GpuVideoDecodePercent { get; set; }
        public bool IsGpuAvailable { get; set; } = true;
        public double TotalNetworkKBps { get; set; } = 8.0;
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
        public List<string> MicApps { get; set; } = [];
        public List<string> WebcamApps { get; set; } = [];
        public bool IsFullscreenAppActive { get; set; }
        public string? FullscreenAppName { get; set; }
        public string? ForegroundAppName { get; set; }
        public GameDetectionSnapshot? GameDetection { get; set; }
        public bool IsSessionLocked { get; set; }
        public DisplayState DisplayPowerState { get; set; } = DisplayState.On;
        public string? TopCpuProcessName { get; set; }
        public int ResumeResetCount { get; private set; }

        public void NotifySystemResumed() => ResumeResetCount++;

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
                IsFullscreenAppActive: pollFullscreen && !IsSessionLocked && IsFullscreenAppActive,
                FullscreenAppName: pollFullscreen && !IsSessionLocked ? FullscreenAppName : null,
                UserNotificationStateText: IsSessionLocked ? "NotPresent" : (IsFullscreenAppActive ? "RunningD3DFullScreen" : "AcceptsNotifications"),
                HasActiveExternalBlockingRequests: callers.Count > 0,
                ActiveExternalRequestCallers: callers,
                ActivePowerPlanGuid: activePlan?.SchemeGuid,
                ActivePowerPlanName: activePlan?.SchemeName ?? "Balanced",
                GpuUsagePercent: pollSystemResources ? GpuPercent : 0,
                IsGpuTelemetryAvailable: pollSystemResources && IsGpuAvailable,
                DiskIoMBps: pollSystemResources ? DiskIoMBps : 0,
                IsDiskTelemetryAvailable: pollSystemResources && IsDiskAvailable,
                ExternalRequests: activeExternalRequests,
                GameDetection: pollGameDetection ? GameDetection : null,
                ActiveMicCaptureApps: pollAudioPlayback ? MicApps.ToList() : [],
                ActivePowerPlanSleepTimeoutSeconds: activePlan is { } p ? (int)p.SleepTimeoutSeconds : null,
                ActivePowerPlanDisplayTimeoutSeconds: activePlan is { } pd ? (int)pd.DisplayTimeoutSeconds : null,
                TopCpuProcessName: TopCpuProcessName,
                ActiveWebcamApps: pollAudioPlayback ? WebcamApps.ToList() : [],
                IsSessionLocked: IsSessionLocked,
                GpuVideoDecodePercent: pollSystemResources ? GpuVideoDecodePercent : 0,
                ForegroundAppName: ForegroundAppName,
                DisplayPowerState: DisplayPowerState);
        }

        public IReadOnlyList<string> GetNetworkAdapterNames() => [];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class PassBPowerController : ISystemPowerController
    {
        public List<(bool Sleep, bool Display, bool Shutdown)> AppliedHolds { get; } = [];
        public int ClearHoldCount { get; private set; }
        public List<PowerCompletionAction> ExecutedActions { get; } = [];

        public string CurrentExecutionStateSummary { get; private set; } = "ES_CONTINUOUS (None)";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;

        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason)
        {
            AppliedHolds.Add((blockSleep, blockDisplay, blockInteractiveShutdown));
            CurrentExecutionStateSummary = $"ES_CONTINUOUS | {(blockSleep ? "ES_SYSTEM_REQUIRED" : "")}{(blockDisplay ? " | ES_DISPLAY_REQUIRED" : "")}";
            return new PowerCommandResult(true, "SetThreadExecutionState");
        }

        public PowerCommandResult ClearKeepAwakeHold()
        {
            ClearHoldCount++;
            CurrentExecutionStateSummary = "ES_CONTINUOUS (None)";
            return new PowerCommandResult(true, "SetThreadExecutionState(ES_CONTINUOUS)");
        }

        public PowerCommandResult TurnOffDisplays() => new(true, "TurnOffDisplays");

        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action)
        {
            ExecutedActions.Add(action);
            return new PowerCommandResult(true, $"Execute({action})");
        }

        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, $"powercfg /setactive {schemeGuid}"));

        public bool IsHibernateAvailable() => true;
        public bool IsModernStandbyS0ix() => false;
        public void Dispose() { }
    }

    [Fact]
    public void BimodalWorkBaseline_UsesWorkHighsWithoutZeroWorkRegression()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        const double marginMult = 1.6;
        var zeroWorkThreshold = tracker.ComputeEffectiveThreshold(HeuristicBaselineTracker.KeyCpu, marginMult);

        // Zero-work state must return exact quietThreshold (default UpperP85=6.0 * 1.6 = 9.6)
        Assert.Equal(9.6, zeroWorkThreshold, 2);

        // Feed 30 minutes of real active work CPU (~55%)
        for (var m = 1; m <= 30; m++)
        {
            tracker.ObserveWorkSample(HeuristicBaselineTracker.KeyCpu, 55.0, 1.0, T0.AddMinutes(m));
        }

        var cpuRecord = tracker.State.Signals[HeuristicBaselineTracker.KeyCpu];
        Assert.True(cpuRecord.WorkSampleMinutes >= 15.0);
        Assert.True(cpuRecord.WorkP50 > 20.0);

        var guided = tracker.ComputeEffectiveThreshold(HeuristicBaselineTracker.KeyCpu, marginMult);
        Assert.True(guided > zeroWorkThreshold, $"Expected guided threshold > {zeroWorkThreshold:F2}, got {guided:F2}");
        Assert.True(guided <= 28.0, $"Expected guided threshold capped at MaxWorkGuidedFloor=28, got {guided:F2}");
    }

    [Fact]
    public void AdaptiveRoutineLearner_AdaptsToNightShiftWithoutHardcoding()
    {
        var tracker = new HeuristicBaselineTracker(null, LocalAt(2026, 12, 5, 0));

        // Simulate 3 days of a night-shift schedule: active 02:00..05:59, quiet 11:00..18:59
        for (var day = 5; day <= 7; day++)
        {
            for (var h = 2; h <= 5; h++)
            {
                for (var m = 0; m < 60; m += 5)
                {
                    tracker.ObserveRoutineMinute(LocalAt(2026, 12, day, h, m), isUserActive: true, elapsedMinutes: 5.0);
                }
            }

            for (var h = 11; h <= 18; h++)
            {
                for (var m = 0; m < 60; m += 5)
                {
                    tracker.ObserveRoutineMinute(LocalAt(2026, 12, day, h, m), isUserActive: false, elapsedMinutes: 5.0);
                }
            }
        }

        var nightShiftPeak = tracker.EvaluateRoutineForHour(3);
        var daytimeOffHours = tracker.EvaluateRoutineForHour(13);

        Assert.Equal(LearnedRoutineBand.PeakActive, nightShiftPeak.Band);
        Assert.Equal(1.25, nightShiftPeak.QuietTargetMultiplier, 2);

        Assert.Equal(LearnedRoutineBand.QuietOffHours, daytimeOffHours.Band);
        Assert.Equal(0.65, daytimeOffHours.QuietTargetMultiplier, 2);
    }

    [Fact]
    public void SleepOfflineGapLearning_RecordsMidnightToSixGapIntoRoutineAndCoordinatorLogs()
    {
        var tracker = new HeuristicBaselineTracker(null, LocalAt(2026, 12, 8, 0));

        // Too short (< 15m) and too long (> 18h) must return 0
        Assert.Equal(0.0, tracker.ObserveOfflineOrSleepGap(LocalAt(2026, 12, 8, 1, 0), LocalAt(2026, 12, 8, 1, 10)));
        Assert.Equal(0.0, tracker.ObserveOfflineOrSleepGap(LocalAt(2026, 12, 7, 0, 0), LocalAt(2026, 12, 8, 0, 0)));

        // Valid 6h gap across local hours 00..05
        var gapStart = LocalAt(2026, 12, 8, 0, 0);
        var gapEnd = LocalAt(2026, 12, 8, 6, 0);
        var credited = tracker.ObserveOfflineOrSleepGap(gapStart, gapEnd);

        Assert.Equal(360.0, credited, 1);
        for (var h = 0; h < 6; h++)
        {
            Assert.Equal(60.0, tracker.State.Routine.HourlyObservedMinutes[h], 1);
            Assert.Equal(60.0, tracker.State.Routine.HourlyOfflineSleepMinutes[h], 1);
            Assert.Equal(0.0, tracker.State.Routine.HourlyActiveMinutes[h], 1);
        }

        // Coordinator NotifySystemSuspending + NotifySystemResumed wires telemetry reset & log entry
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var settings = configStore.Load();
        settings.Mode = SleepControlMode.Heuristic;
        configStore.Save(settings, gapStart);

        var telemetry = new PassBTelemetryProvider();
        var power = new PassBPowerController();
        var plan = new ActivePowerPlanInfo(Guid.NewGuid(), "Balanced", 1200, 600);
        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan, initialNowUtc: gapStart);

        coord.NotifySystemSuspending(gapStart);
        coord.NotifySystemResumed(gapStart.AddHours(3));

        Assert.Equal(1, telemetry.ResumeResetCount);
        var reloaded = configStore.LoadHeuristicBaseline()!;
        Assert.True(reloaded.Routine.HourlyOfflineSleepMinutes.Sum() > 0, "Expected sleep gap to be learned into offline routine.");
        var logs = db.Store.GetChangeLog(20);
        Assert.DoesNotContain(logs, l => l.ActionType == ChangeActionType.HeuristicAdapted && l.Initiator == ChangeInitiator.System);
    }

    [Fact]
    public async Task UserCancelDuringHour_IncreasesPatienceAndPromotesHourToPeakActive()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var now = LocalAt(2026, 12, 8, 22, 0);

        // Pre-seed >= 24h neutral observations across 12 hours so adaptive routine evaluation is active
        var baseline = new HeuristicBaselineState { CreatedUtc = now.AddDays(-2), LastSavedUtc = now };
        for (var h = 10; h < 22; h++)
        {
            baseline.Routine.HourlyObservedMinutes[h] = 150.0;
            baseline.Routine.HourlyActiveMinutes[h] = 30.0;
        }
        configStore.SaveHeuristicBaseline(baseline, now);

        var settings = configStore.Load();
        settings.Mode = SleepControlMode.Heuristic;
        settings.Heuristic.Sensitivity = HeuristicSensitivity.Responsive; // 5m AC base
        configStore.Save(settings, now);

        var telemetry = new PassBTelemetryProvider();
        var power = new PassBPowerController();
        var plan = new ActivePowerPlanInfo(Guid.NewGuid(), "Balanced", 1800, 600);
        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan,
            _ => Task.FromResult(CountdownOutcome.Cancelled),
            initialNowUtc: now);

        // First countdown triggers at +5m -> cancelled (+3m patience, delay 5m, cancel weight = 1.0)
        await coord.TickAsync(now.AddMinutes(5));
        await coord.TickAsync(now.AddMinutes(10));
        // Past 5m delay and 8m quiet target (+4m step, +4m step -> triggers second countdown within hour 22)
        await coord.TickAsync(now.AddMinutes(14));
        await coord.TickAsync(now.AddMinutes(19));

        // Let user return briefly then leave again -> next evaluation still within hour 22
        telemetry.KeyboardIdle = TimeSpan.FromSeconds(5);
        await coord.TickAsync(now.AddMinutes(20));
        telemetry.KeyboardIdle = TimeSpan.FromMinutes(10);
        var afterCancelState = await coord.TickAsync(now.AddMinutes(21));

        var reloaded = configStore.LoadHeuristicBaseline()!;
        Assert.True(reloaded.Routine.HourlyCancelWeight[22] >= 2.0, $"Expected cancel weight >= 2.0, got {reloaded.Routine.HourlyCancelWeight[22]}");
        Assert.True(afterCancelState.HeuristicEval!.QuietTarget > TimeSpan.FromMinutes(5));
        Assert.Equal(LearnedRoutineBand.PeakActive, new HeuristicBaselineTracker(reloaded, now).EvaluateRoutineForHour(22).Band);
    }

    [Fact]
    public void WorkstationLocked_AcceleratesQuietSleepAndStillHoldsForRealBackgroundWork()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative }; // 15m AC normal
        eval.Reset(T0);

        var baseSnap = new PassBTelemetryProvider
        {
            IsSessionLocked = true,
            IsFullscreenAppActive = true,
            FullscreenAppName = "chrome",
            ForegroundAppName = "msedge",
            GpuVideoDecodePercent = 35.0,
            KeyboardIdle = TimeSpan.FromMinutes(2),
            MouseIdle = TimeSpan.FromMinutes(2),
            CpuPercent = 2.0
        };

        // Part A: Locked + quiet -> shortens the quiet target to half the sensitivity's (Conservative 15m -> 7.5m)
        // even if fullscreen/video flags remain set
        var resQuiet1 = eval.Evaluate(cfg, baseSnap.Sample(12, false, false, true, true, true, [], null), T0.AddSeconds(30));
        Assert.Equal(HeuristicPhase.QuietObservation, resQuiet1.Phase);
        Assert.Equal(TimeSpan.FromMinutes(7.5), resQuiet1.QuietTarget);
        Assert.Equal("Away (Locked)", resQuiet1.ActivityContextLabel);

        var resQuiet2 = eval.Evaluate(cfg, baseSnap.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(4));
        Assert.False(resQuiet2.ShouldTriggerSleepWarning);

        var resQuiet3 = eval.Evaluate(cfg, baseSnap.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(8));
        Assert.True(resQuiet3.ShouldTriggerSleepWarning);
        Assert.Equal(HeuristicPhase.PreSleepCountdown, resQuiet3.Phase);

        // Part B: Locked + active CPU/network work -> still holds BackgroundWork
        eval.Reset(T0.AddMinutes(10));
        var workSnap = new PassBTelemetryProvider
        {
            IsSessionLocked = true,
            CpuPercent = 70.0,
            TotalNetworkKBps = 3000.0,
            KeyboardIdle = TimeSpan.FromMinutes(5),
            MouseIdle = TimeSpan.FromMinutes(5)
        };
        var resWork = eval.Evaluate(cfg, workSnap.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(11));
        Assert.Equal(HeuristicPhase.BackgroundWork, resWork.Phase);
        Assert.True(resWork.ShouldHoldSystemAwake);
        Assert.Equal("Locked (Background Work)", resWork.ActivityContextLabel);
    }

    [Fact]
    public async Task WindowedVideoDecode_HoldsAwakeAndBlocksDisplay_SkippedWhenLockedOrDisplayOff()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var settings = configStore.Load();
        settings.Mode = SleepControlMode.Heuristic;
        settings.Heuristic.Sensitivity = HeuristicSensitivity.Responsive;
        configStore.Save(settings, T0);

        var telemetry = new PassBTelemetryProvider
        {
            IsFullscreenAppActive = false,
            ForegroundAppName = "msedge",
            GpuVideoDecodePercent = 28.0,
            CpuPercent = 4.0,
            KeyboardIdle = TimeSpan.FromMinutes(5),
            MouseIdle = TimeSpan.FromMinutes(5)
        };
        var power = new PassBPowerController();
        var plan = new ActivePowerPlanInfo(Guid.NewGuid(), "Balanced", 1800, 600);
        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan, initialNowUtc: T0);

        var sVideo = await coord.TickAsync(T0.AddMinutes(1));
        Assert.Equal(HeuristicPhase.ActiveUse, sVideo.HeuristicEval!.Phase);
        Assert.StartsWith("video playback (GPU decode, msedge)", sVideo.HeuristicEval.HoldOrQuietReason, StringComparison.Ordinal);
        Assert.Equal("Media / Video", sVideo.HeuristicEval.ActivityContextLabel);
        Assert.Contains((true, true, false), power.AppliedHolds);

        // Locked skips video decode veto
        telemetry.IsSessionLocked = true;
        var sLocked = await coord.TickAsync(T0.AddMinutes(2));
        Assert.Equal(HeuristicPhase.QuietObservation, sLocked.HeuristicEval!.Phase);

        // Display Off skips video decode veto even when unlocked
        telemetry.IsSessionLocked = false;
        telemetry.DisplayPowerState = DisplayState.Off;
        var sDisplayOff = await coord.TickAsync(T0.AddMinutes(3));
        Assert.Equal(HeuristicPhase.QuietObservation, sDisplayOff.HeuristicEval!.Phase);
        Assert.False(sDisplayOff.HeuristicEval.ShouldTurnOffDisplays);
    }

    [Fact]
    public void PostLongJobCooldown_ShortensQuietTargetAfter20MinJobFinishesWhileAway()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative }; // 15m AC base -> 7.5m post-job cap
        eval.Reset(T0);

        var workProvider = new PassBTelemetryProvider
        {
            CpuPercent = 65.0,
            DiskIoMBps = 40.0,
            KeyboardIdle = TimeSpan.FromMinutes(30),
            MouseIdle = TimeSpan.FromMinutes(30)
        };

        for (var m = 1; m <= 21; m++)
        {
            var r = eval.Evaluate(cfg, workProvider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(m));
            Assert.Equal(HeuristicPhase.BackgroundWork, r.Phase);
        }

        // Job finishes cleanly -> EMA decays, 50s burst bridge completes, 75s quiet confirm snaps cooldown to 2.5m
        workProvider.CpuPercent = 1.5;
        workProvider.DiskIoMBps = 0.1;
        HeuristicEvaluationResult? postJob = null;
        for (var m = 22; m <= 26; m++)
        {
            postJob = eval.Evaluate(cfg, workProvider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(m));
            if (postJob.IsPostJobCooldownActive)
            {
                break;
            }
        }

        Assert.NotNull(postJob);
        Assert.Equal(HeuristicPhase.QuietObservation, postJob!.Phase);
        Assert.True(postJob.IsPostJobCooldownActive);
        Assert.Equal(TimeSpan.FromMinutes(HeuristicAutoSleepEvaluator.PostJobSnapCooldownMinutesAc), postJob.QuietTarget);
        Assert.Equal("Post-Job Cooldown", postJob.ActivityContextLabel);
    }

    [Fact]
    public void OsMaintenanceProcess_DampensAfterTenMinutes()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Responsive };
        eval.Reset(T0);

        var provider = new PassBTelemetryProvider
        {
            CpuPercent = 35.0,
            TopCpuProcessName = "MsMpEng",
            GpuPercent = 1.0,
            DiskIoMBps = 0.3,
            TotalNetworkKBps = 8.0,
            KeyboardIdle = TimeSpan.FromMinutes(20),
            MouseIdle = TimeSpan.FromMinutes(20)
        };

        var early = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(2));
        Assert.Equal(HeuristicPhase.BackgroundWork, early.Phase);
        Assert.False(early.IsOsMaintenanceDampened);

        HeuristicEvaluationResult? later = null;
        for (var m = 4; m <= 12; m += 2)
        {
            later = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(m));
        }

        Assert.NotNull(later);
        Assert.True(later!.IsOsMaintenanceDampened);
        Assert.Equal(HeuristicPhase.QuietObservation, later.Phase);
    }

    [Fact]
    public void SilentAudioDriverRequest_SoftensAfterTenMinutes()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Responsive,
            StuckRequestThresholdMinutes = 45,
            DownWeightStuckNonAllowedRequests = true
        };
        eval.Reset(T0);

        var silentAudioReq = new ExternalRequestInfo(
            CallerName: "High Definition Audio Device",
            RequestFlags: PowerRequestTypeFlags.System,
            IsExplicitlyAllowed: false,
            Reason: "Audio Stream in use",
            IsSilentAudioDriverRequest: true);

        var provider = new PassBTelemetryProvider
        {
            CpuPercent = 1.5,
            TotalNetworkKBps = 5.0,
            DiskIoMBps = 0.1,
            AudibleAudioApps = [], // silent
            KeyboardIdle = TimeSpan.FromMinutes(15),
            MouseIdle = TimeSpan.FromMinutes(15)
        };

        // Before 10m the silent audio stream is honored (sleep waits on it); after 10m it's judged stuck
        var atFiveMin = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [silentAudioReq], null), T0.AddMinutes(5));
        Assert.Contains("Waiting on wakelock", atFiveMin.HoldOrQuietReason);
        Assert.Empty(atFiveMin.ActiveMitigations!);

        var atElevenMin = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [silentAudioReq], null), T0.AddMinutes(11));
        Assert.Single(atElevenMin.ActiveMitigations!);
        Assert.DoesNotContain("Waiting on wakelock", atElevenMin.HoldOrQuietReason);
    }

    [Fact]
    public void SilentAudioDriverRequest_HeldSilentWhileYouWereHere_IsJudgedAfterAShortAwayWindow()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Responsive,
            StuckRequestThresholdMinutes = 45,
            DownWeightStuckNonAllowedRequests = true
        };
        eval.Reset(T0);

        var silentAudioReq = new ExternalRequestInfo(
            CallerName: "Realtek High Definition Audio",
            RequestFlags: PowerRequestTypeFlags.System,
            IsExplicitlyAllowed: false,
            Reason: "Audio Stream in use",
            IsSilentAudioDriverRequest: true);

        var provider = new PassBTelemetryProvider
        {
            CpuPercent = 1.5,
            TotalNetworkKBps = 5.0,
            DiskIoMBps = 0.1,
            AudibleAudioApps = [],
            KeyboardIdle = TimeSpan.FromSeconds(2),
            MouseIdle = TimeSpan.FromSeconds(2)
        };

        // 20 minutes at the PC with the stream held and nothing playing
        for (var m = 1; m <= 20; m++)
        {
            eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [silentAudioReq], null), T0.AddMinutes(m));
        }

        provider.KeyboardIdle = provider.MouseIdle = TimeSpan.FromMinutes(2);
        var twoMinAway = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [silentAudioReq], null), T0.AddMinutes(22));
        Assert.Contains("Waiting on wakelock", twoMinAway.HoldOrQuietReason);
        Assert.Empty(twoMinAway.ActiveMitigations!);

        provider.KeyboardIdle = provider.MouseIdle = TimeSpan.FromMinutes(4);
        var fourMinAway = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [silentAudioReq], null), T0.AddMinutes(24));
        Assert.Single(fourMinAway.ActiveMitigations!);
    }

    [Fact]
    public void SilentAudioDriverRequest_SoundWhileYouWereHere_KeepsTheFullTenMinutes()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Responsive,
            StuckRequestThresholdMinutes = 45,
            DownWeightStuckNonAllowedRequests = true
        };
        eval.Reset(T0);

        var silentAudioReq = new ExternalRequestInfo(
            CallerName: "Realtek High Definition Audio",
            RequestFlags: PowerRequestTypeFlags.System,
            IsExplicitlyAllowed: false,
            Reason: "Audio Stream in use",
            IsSilentAudioDriverRequest: true);

        var provider = new PassBTelemetryProvider
        {
            CpuPercent = 1.5,
            TotalNetworkKBps = 5.0,
            DiskIoMBps = 0.1,
            AudibleAudioApps = ["Spotify"],
            KeyboardIdle = TimeSpan.FromSeconds(2),
            MouseIdle = TimeSpan.FromSeconds(2)
        };

        // Music played until you left, so the stream wasn't idle
        for (var m = 1; m <= 20; m++)
        {
            eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [silentAudioReq], null), T0.AddMinutes(m));
        }

        provider.AudibleAudioApps = [];
        provider.KeyboardIdle = provider.MouseIdle = TimeSpan.FromMinutes(5);
        var fiveMinAway = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [silentAudioReq], null), T0.AddMinutes(25));
        Assert.Contains("Waiting on wakelock", fiveMinAway.HoldOrQuietReason);
        Assert.Empty(fiveMinAway.ActiveMitigations!);
    }

    [Fact]
    public async Task PreCountdownFreshWakelockCheck_DefersWhenLiveRequestAppearsAtCountdownMoment()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var settings = configStore.Load();
        settings.Mode = SleepControlMode.Heuristic;
        settings.Heuristic.Sensitivity = HeuristicSensitivity.Responsive; // 5m quiet target
        configStore.Save(settings, T0);

        var telemetry = new PassBTelemetryProvider();
        var power = new PassBPowerController();
        var plan = new ActivePowerPlanInfo(Guid.NewGuid(), "Balanced", 1800, 600);
        var promptCalls = 0;
        var freshCalls = 0;

        using var coord = new SleepControlCoordinator(
            configStore,
            db.Store,
            telemetry,
            power,
            () => [],
            () => plan,
            _ =>
            {
                promptCalls++;
                return Task.FromResult(CountdownOutcome.Confirmed);
            },
            initialNowUtc: T0,
            freshExternalRequestsRefresher: _ =>
            {
                freshCalls++;
                return Task.FromResult<IReadOnlyList<ExternalRequestInfo>>([
                    new ExternalRequestInfo("robocopy.exe", PowerRequestTypeFlags.System, IsExplicitlyAllowed: false, Reason: "Copying files")
                ]);
            });

        // Tick past 5m quiet target -> pre-countdown fresh check spots robocopy.exe and defers countdown
        await coord.TickAsync(T0.AddMinutes(6));

        Assert.Equal(1, freshCalls);
        Assert.Equal(0, promptCalls);
        Assert.Empty(power.ExecutedActions);
        var logs = db.Store.GetChangeLog(20);
        Assert.DoesNotContain(logs, l => l.ActionType == ChangeActionType.HeuristicAdapted && l.Initiator == ChangeInitiator.System);
    }

    [Fact]
    public async Task WebcamTier1Veto_HoldsAwakeAndBlocksDisplay_AndAutoSleepRespectsWebcam()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var settings = configStore.Load();
        settings.Mode = SleepControlMode.Heuristic;
        configStore.Save(settings, T0);

        var telemetry = new PassBTelemetryProvider
        {
            WebcamApps = ["zoom.exe"],
            KeyboardIdle = TimeSpan.FromMinutes(15),
            MouseIdle = TimeSpan.FromMinutes(15)
        };
        var power = new PassBPowerController();
        var plan = new ActivePowerPlanInfo(Guid.NewGuid(), "Balanced", 1800, 600);
        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan, initialNowUtc: T0);

        var live = await coord.TickAsync(T0.AddMinutes(1));
        Assert.Equal(HeuristicPhase.ActiveUse, live.HeuristicEval!.Phase);
        Assert.StartsWith("active webcam / video call (zoom.exe)", live.HeuristicEval.HoldOrQuietReason, StringComparison.Ordinal);
        Assert.Equal("Call / Camera", live.HeuristicEval.ActivityContextLabel);
        Assert.Contains((true, true, false), power.AppliedHolds);

        // AutoSleepEvaluator also pauses when webcam is active
        var autoSleep = new AutoSleepEvaluator();
        autoSleep.Reset(T0);
        var asCfg = new AutoSleepConfig { SleepIdleMinutes = 5 };
        var asSnap = new PassBTelemetryProvider
        {
            WebcamApps = ["teams.exe"],
            KeyboardIdle = TimeSpan.FromMinutes(20),
            MouseIdle = TimeSpan.FromMinutes(20)
        }.Sample(12, false, false, true, true, true, [], plan);
        var asEval = autoSleep.Evaluate(asCfg, asSnap, T0.AddMinutes(10));
        Assert.False(asEval.ShouldTriggerSleepWarning);
        Assert.Contains("webcam", asEval.SuppressedByReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DisplayAlreadyOff_SuppressesDuplicateDisplayOffTrigger()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Conservative,
            TurnOffDisplaysBeforeSleep = true
        };
        eval.Reset(T0);

        var snapProvider = new PassBTelemetryProvider
        {
            DisplayPowerState = DisplayState.Off,
            KeyboardIdle = TimeSpan.FromMinutes(12),
            MouseIdle = TimeSpan.FromMinutes(12)
        };

        // Pass displayOff threshold (9m) but before sleep target (15m)
        var res = eval.Evaluate(cfg, snapProvider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(10));
        Assert.False(res.ShouldTurnOffDisplays);
        Assert.Equal("Away (Display Off)", res.ActivityContextLabel);
    }

    [Fact]
    public void ConfigStore_RoundTripsEnableAdaptiveRoutineLearningAndHourlyOfflineProfile()
    {
        using var db = new TempDatabaseFixture();
        var store1 = new SleepControlConfigStore(db.Store);

        var s = store1.Load();
        s.Heuristic.EnableAdaptiveRoutineLearning = false;
        store1.Save(s, T0);

        var baseline = new HeuristicBaselineState { CreatedUtc = T0, LastSavedUtc = T0 };
        baseline.Routine.HourlyOfflineSleepMinutes[2] = 120.5;
        baseline.Routine.HourlyObservedMinutes[2] = 120.5;
        baseline.Signals[HeuristicBaselineTracker.KeyCpu] = new SignalBaselineRecord
        {
            SignalKey = HeuristicBaselineTracker.KeyCpu,
            MedianP50 = 2.5,
            UpperP85 = 6.5,
            MadSpread = 1.5,
            QuietSampleMinutes = 30,
            WorkP50 = 33.5,
            WorkP85 = 48.0,
            WorkSampleMinutes = 25,
            ReliabilityWeight = 1.0,
            LastUpdatedUtc = T0
        };
        store1.SaveHeuristicBaseline(baseline, T0);

        var store2 = new SleepControlConfigStore(db.Store);
        var loadedSettings = store2.Load();
        var loadedBaseline = store2.LoadHeuristicBaseline()!;

        Assert.False(loadedSettings.Heuristic.EnableAdaptiveRoutineLearning);
        Assert.Equal(120.5, loadedBaseline.Routine.HourlyOfflineSleepMinutes[2], 2);
        Assert.Equal(33.5, loadedBaseline.Signals[HeuristicBaselineTracker.KeyCpu].WorkP50, 2);
        Assert.Equal(48.0, loadedBaseline.Signals[HeuristicBaselineTracker.KeyCpu].WorkP85, 2);
        Assert.Equal(25.0, loadedBaseline.Signals[HeuristicBaselineTracker.KeyCpu].WorkSampleMinutes, 2);
    }

    [Fact]
    public void FormatLearnedOffHoursSummary_MergesMidnightWraparound()
    {
        var now = LocalAt(2026, 12, 8, 12, 0);
        var state = new HeuristicBaselineState { CreatedUtc = now.AddDays(-2), LastSavedUtc = now };
        // Active daytime 09..20; quiet off-hours 23, 00..05 -> must merge into "23:00–06:00"
        for (var h = 9; h <= 20; h++)
        {
            state.Routine.HourlyObservedMinutes[h] = 180.0;
            state.Routine.HourlyActiveMinutes[h] = 160.0;
        }
        foreach (var h in new[] { 23, 0, 1, 2, 3, 4, 5 })
        {
            state.Routine.HourlyObservedMinutes[h] = 180.0;
            state.Routine.HourlyActiveMinutes[h] = 0.0;
        }

        var tracker = new HeuristicBaselineTracker(state, now);
        Assert.Equal("23:00–06:00", tracker.FormatLearnedOffHoursSummary());
    }

    [Fact]
    public void SilentAudioDriverRequest_ReportsTenMinuteThresholdInNote()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Conservative,
            StuckRequestThresholdMinutes = 45,
            DownWeightStuckNonAllowedRequests = true
        };
        eval.Reset(T0);

        var silentAudioReq = new ExternalRequestInfo(
            CallerName: "High Definition Audio Device",
            RequestFlags: PowerRequestTypeFlags.System,
            IsExplicitlyAllowed: false,
            Reason: "Audio Stream in use",
            IsSilentAudioDriverRequest: true);

        var provider = new PassBTelemetryProvider
        {
            AudibleAudioApps = [],
            KeyboardIdle = TimeSpan.FromMinutes(10),
            MouseIdle = TimeSpan.FromMinutes(10)
        };

        var res = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [silentAudioReq], null), T0.AddMinutes(3));
        Assert.Contains("10m silent-audio threshold", res.StuckExternalRequestNote ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WorkstationLocked_PopulatesRoutineWindowNote()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative }; // 15m AC base
        eval.Reset(T0);

        var provider = new PassBTelemetryProvider
        {
            IsSessionLocked = true,
            KeyboardIdle = TimeSpan.FromMinutes(2),
            MouseIdle = TimeSpan.FromMinutes(2)
        };

        var res = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(1));
        Assert.Contains("Workstation locked", res.RoutineWindowNote ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("7.5m", res.RoutineWindowNote ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WakeDetectedThenResumed_DoesNotDoubleCountGapAndUpdatesWakeSource_AndResetsAutoSleep()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var gapStart = LocalAt(2026, 12, 8, 1, 0);
        var wakeTime = gapStart.AddHours(2);

        var settings = configStore.Load();
        settings.Mode = SleepControlMode.Heuristic;
        configStore.Save(settings, gapStart);

        var telemetry = new PassBTelemetryProvider();
        var power = new PassBPowerController();
        var plan = new ActivePowerPlanInfo(Guid.NewGuid(), "Balanced", 1800, 600);
        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan, initialNowUtc: gapStart);

        coord.NotifySystemSuspending(gapStart);
        coord.NotifySystemWakeDetected(wakeTime);
        coord.NotifySystemResumed(wakeTime.AddMilliseconds(400), new LastWakeInfo(wakeTime, "USB Root Hub", "PCI device wake", "Device"));

        // Must reset telemetry once (not twice), learn the 2h gap once (not 4h), and write zero internal HeuristicAdapted rows
        Assert.Equal(1, telemetry.ResumeResetCount);
        var learnedSleepMinutes = configStore.LoadHeuristicBaseline()!.Routine.HourlyOfflineSleepMinutes.Sum();
        Assert.InRange(learnedSleepMinutes, 115.0, 125.0);
        Assert.DoesNotContain(db.Store.GetChangeLog(20), l => l.ActionType == ChangeActionType.HeuristicAdapted && l.Initiator == ChangeInitiator.System);

        // Next tick must keep the resolved wake source in PostWakeObservationNote
        var tick = await coord.TickAsync(wakeTime.AddSeconds(5));
        Assert.Contains("USB Root Hub", tick.HeuristicEval!.PostWakeObservationNote ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Switching to AutoSleep mode also resets idle timer on wake
        coord.SetMode(SleepControlMode.AutoSleep, ChangeInitiator.User, nowOverrideUtc: wakeTime.AddMinutes(1));
        var beforeWake = await coord.TickAsync(wakeTime.AddMinutes(14));
        Assert.True(beforeWake.AutoSleepEval!.SleepIdleElapsed >= TimeSpan.FromMinutes(10));

        var afterWakeAt = wakeTime.AddMinutes(20);
        coord.NotifySystemWakeDetected(afterWakeAt);
        var afterWake = await coord.TickAsync(afterWakeAt.AddSeconds(1));
        Assert.True(afterWake.AutoSleepEval!.SleepIdleElapsed <= TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void AutoSleepEvaluator_DisplayAlreadyOff_SuppressesDisplayTurnOff()
    {
        var autoSleep = new AutoSleepEvaluator();
        autoSleep.Reset(T0);
        var cfg = new AutoSleepConfig
        {
            DisplayIdleFilter = IdleInputFilter.KeyboardOrMouse,
            DisplayIdleMinutes = 5,
            SleepIdleFilter = IdleInputFilter.Off
        };
        var snap = new PassBTelemetryProvider
        {
            DisplayPowerState = DisplayState.Off,
            KeyboardIdle = TimeSpan.FromMinutes(10),
            MouseIdle = TimeSpan.FromMinutes(10)
        }.Sample(12, false, false, true, true, true, [], null);

        var eval = autoSleep.Evaluate(cfg, snap, T0.AddMinutes(6));
        Assert.False(eval.ShouldTurnOffDisplays);
    }

    [Fact]
    public void NoisyDiskIoAlone_WarmsUpCpuGpuNetAndPrunesDiskWithoutDeadlock()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative }; // 15m AC quiet target
        eval.Reset(T0);

        // Mirrors live trace: user away, CPU/GPU/Net calm, Disk I/O alone ~14 MB/s
        var provider = new PassBTelemetryProvider
        {
            CpuPercent = 4.0,
            GpuPercent = 1.5,
            TotalNetworkKBps = 30.0,
            DiskIoMBps = 14.0,
            KeyboardIdle = TimeSpan.FromMinutes(20),
            MouseIdle = TimeSpan.FromMinutes(20)
        };

        HeuristicEvaluationResult? last = null;
        for (var m = 1; m <= 32; m++)
        {
            last = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(m));
        }

        Assert.True(tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).QuietSampleMinutes >= 20.0);
        Assert.True(tracker.GetRecord(HeuristicBaselineTracker.KeyGpu).QuietSampleMinutes >= 20.0);
        Assert.True(tracker.GetRecord(HeuristicBaselineTracker.KeyNetworkDown).QuietSampleMinutes >= 20.0);
        Assert.True(tracker.GetRecord(HeuristicBaselineTracker.KeyNetworkUp).QuietSampleMinutes >= 20.0);
        Assert.True(tracker.GetRecord(HeuristicBaselineTracker.KeyDiskIo).IsPruned);
        Assert.NotNull(last);
        Assert.Equal(100, last!.BaselineMaturityPercent);
        Assert.False(last.ShouldHoldSystemAwake);
        Assert.True(last.Phase is HeuristicPhase.QuietObservation or HeuristicPhase.DisplayDimmed or HeuristicPhase.PreSleepCountdown);
    }

    [Fact]
    public void UnlearnedBaselineRecord_AutoUpgradesLowDiskDefaultOnLoad()
    {
        var legacy = new HeuristicBaselineState { CreatedUtc = T0, LastSavedUtc = T0 };
        legacy.Signals[HeuristicBaselineTracker.KeyDiskIo] = new SignalBaselineRecord
        {
            SignalKey = HeuristicBaselineTracker.KeyDiskIo,
            MedianP50 = 0.2,
            UpperP85 = 0.8,
            MadSpread = 0.25,
            QuietSampleMinutes = 0,
            ReliabilityWeight = 1.0,
            LastUpdatedUtc = T0
        };

        var tracker = new HeuristicBaselineTracker(legacy, T0);
        var upgraded = tracker.GetRecord(HeuristicBaselineTracker.KeyDiskIo);
        Assert.Equal(1.0, upgraded.MedianP50, 2);
        Assert.Equal(3.5, upgraded.UpperP85, 2);
        Assert.Equal(1.0, upgraded.MadSpread, 2);
        Assert.Equal(0.75, upgraded.ReliabilityWeight, 2);
    }

    [Fact]
    public void ChronicHighDiskIo_PrunesWithoutSelfTriggeringRelativeSurge_WhileTrueSurgeStillHolds()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative }; // 15m AC quiet target
        eval.Reset(T0);

        // Chronic ~22 MB/s idle Disk I/O chatter (> old 3.5x naive threshold) must prune AND stop holding awake,
        // rather than endlessly self-triggering IsRelativeSurge at 22 MB/s!
        var provider = new PassBTelemetryProvider
        {
            CpuPercent = 3.0,
            GpuPercent = 1.0,
            TotalNetworkKBps = 20.0,
            DiskIoMBps = 22.0,
            KeyboardIdle = TimeSpan.FromMinutes(20),
            MouseIdle = TimeSpan.FromMinutes(20)
        };

        HeuristicEvaluationResult? last = null;
        for (var m = 1; m <= 35; m++)
        {
            last = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(m));
        }

        var diskRec = tracker.GetRecord(HeuristicBaselineTracker.KeyDiskIo);
        Assert.True(diskRec.IsPruned);
        Assert.True(diskRec.PrunedNoiseReference >= 15.0);
        Assert.NotNull(last);
        Assert.False(last!.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyDiskIo).IsRelativeSurge);
        Assert.False(last.ShouldHoldSystemAwake);
        Assert.True(last.ShouldTriggerSleepWarning);

        // A genuine major Disk surge (e.g. 100 MB/s file copy, well above 2.5x PrunedNoiseReference) still holds awake
        provider.DiskIoMBps = 100.0;
        HeuristicEvaluationResult? surge = null;
        for (var i = 1; i <= 5; i++)
        {
            surge = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(35).AddSeconds(i * 30));
        }

        Assert.NotNull(surge);
        Assert.True(surge!.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyDiskIo).IsRelativeSurge);
        Assert.True(surge.ShouldHoldSystemAwake);
        Assert.Equal(HeuristicPhase.BackgroundWork, surge.Phase);
    }

    [Fact]
    public void IntermittentNoisyDiskBursts_StillPruneViaLeakyNoiseCounter()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative };
        eval.Reset(T0);

        // Alternating 2m of 18 MB/s Disk chatter and 1m of 0.3 MB/s calm -> leaky decay preserves pruning progress
        var provider = new PassBTelemetryProvider
        {
            CpuPercent = 2.5,
            GpuPercent = 1.0,
            TotalNetworkKBps = 15.0,
            KeyboardIdle = TimeSpan.FromMinutes(30),
            MouseIdle = TimeSpan.FromMinutes(30)
        };

        for (var m = 1; m <= 40; m++)
        {
            provider.DiskIoMBps = (m % 3 == 0) ? 0.3 : 18.0;
            eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(m));
        }

        Assert.True(tracker.GetRecord(HeuristicBaselineTracker.KeyDiskIo).IsPruned);
    }

    [Fact]
    public async Task CoordinatorPreSleepCheck_DoesNotDeferSleep_WhenRequestBelongsToUnattendedFallbackGame()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var settings = configStore.Load();
        settings.Mode = SleepControlMode.Heuristic;
        settings.Heuristic.Sensitivity = HeuristicSensitivity.Responsive; // 5m AC
        settings.Heuristic.PreSleepWarningSeconds = 0;
        settings.Heuristic.EnableGameDetection = true;
        settings.Heuristic.UnattendedGameFallbackMinutes = 60;
        configStore.Save(settings, T0);

        var telemetry = new PassBTelemetryProvider
        {
            KeyboardIdle = TimeSpan.FromMinutes(90),
            MouseIdle = TimeSpan.FromMinutes(90),
            GameDetection = new GameDetectionSnapshot(
                IsGameDetected: true,
                IsInAltTabGrace: false,
                MatchedLayer: GameDetectionLayer.KnownGame,
                ProcessName: "paused-game",
                WindowTitle: "Paused Game",
                MatchedRuleReason: "Known to Game Bar",
                IsExclusiveOrBorderless: true,
                ProcessId: 4242)
        };

        var power = new PassBPowerController();
        var plan = new ActivePowerPlanInfo(Guid.NewGuid(), "Balanced", 3600, 600);
        var gameReqs = new[] { new ExternalRequestInfo("paused-game.exe", PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System, false) };

        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power,
            () => gameReqs,
            () => plan,
            initialNowUtc: T0,
            freshExternalRequestsRefresher: _ => Task.FromResult<IReadOnlyList<ExternalRequestInfo>>(gameReqs));

        await coord.TickAsync(T0.AddMinutes(3));
        await coord.TickAsync(T0.AddMinutes(6));

        Assert.Contains(PowerCompletionAction.Sleep, power.ExecutedActions);
    }

    [Fact]
    public void SilentAlwaysOnMicCapture_HoldsDuringCall_AndReleasesAfterFlatQuietCutoff()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Balanced, // 10m AC
            StuckDisplayRequestThresholdMinutes = 30
        };
        eval.Reset(T0);

        var provider = new PassBTelemetryProvider
        {
            KeyboardIdle = TimeSpan.FromMinutes(10),
            MouseIdle = TimeSpan.FromMinutes(10),
            CpuPercent = 3.0,
            GpuPercent = 1.0,
            TotalNetworkKBps = 250.0, // Active VoIP call traffic resets silent-mic timer
            MicApps = ["voice-daemon"]
        };

        // 1. Active call (network work + mic capture) holds ActiveUse indefinitely without incrementing silent cutoff
        var call1 = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(2));
        var call2 = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(35));
        Assert.Equal(HeuristicPhase.ActiveUse, call1.Phase);
        Assert.Equal(HeuristicPhase.ActiveUse, call2.Phase);

        // 2. Call ends (zero network, zero CPU/GPU/Disk, zero speaker audio, zero input), virtual mic left open -> holds within the 15m silent-capture cutoff
        provider.TotalNetworkKBps = 10.0;
        var stillHeld = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(45));
        Assert.Equal(HeuristicPhase.ActiveUse, stillHeld.Phase);

        // 3. Past 15m of completely flat quiet -> stops pinning idle PC awake
        var released = eval.Evaluate(cfg, provider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(55));
        Assert.Equal(HeuristicPhase.QuietObservation, released.Phase);
        Assert.False(released.ShouldHoldSystemAwake);
    }

    [Fact]
    public void HeuristicEvaluator_ExposesLiveLearningMetadata_TogglesOnActiveVsIdle()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        eval.Reset(T0);

        // Attended active PC use (keyboard idle 5s, CPU 22%): IsLearningQuietBaselineNow is false, and attended load must NOT inflate unattended WorkP50
        var activeProvider = new PassBTelemetryProvider
        {
            KeyboardIdle = TimeSpan.FromSeconds(5),
            MouseIdle = TimeSpan.FromSeconds(5),
            CpuPercent = 22.0,
            GpuPercent = 30.0
        };
        var activeRes1 = eval.Evaluate(cfg, activeProvider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(1));
        var activeRes2 = eval.Evaluate(cfg, activeProvider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(3));
        Assert.False(activeRes2.IsLearningQuietBaselineNow);
        var activeCpu = activeRes2.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyCpu);
        Assert.Equal(0, activeCpu.QuietSampleMinutes, 2);
        Assert.Equal(0, activeCpu.WorkSampleMinutes, 2);

        // Unattended background work (>= 5m idle, CPU 22%, GPU 30%): IsLearningQuietBaselineNow stays false and unattended WorkSamples grow
        var unattendedWorkProvider = new PassBTelemetryProvider
        {
            KeyboardIdle = TimeSpan.FromMinutes(10),
            MouseIdle = TimeSpan.FromMinutes(10),
            CpuPercent = 22.0,
            GpuPercent = 30.0
        };
        eval.Evaluate(cfg, unattendedWorkProvider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(4));
        var workRes = eval.Evaluate(cfg, unattendedWorkProvider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(6));
        Assert.True(workRes.ShouldHoldSystemAwake);
        var workCpu = workRes.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyCpu);
        Assert.Equal(0, workCpu.QuietSampleMinutes, 2);
        Assert.True(workCpu.WorkSampleMinutes >= 1.0);
        Assert.False(string.IsNullOrWhiteSpace(workCpu.WorkAverageText));
        Assert.False(string.IsNullOrWhiteSpace(workCpu.EffectiveThresholdText));
        Assert.Contains("when busy", workCpu.ReasonText, StringComparison.Ordinal);

        // Transition to >= 5m idle with quiet signals -> IsLearningQuietBaselineNow becomes true & quiet samples grow
        var idleProvider = new PassBTelemetryProvider
        {
            KeyboardIdle = TimeSpan.FromMinutes(10),
            MouseIdle = TimeSpan.FromMinutes(10),
            CpuPercent = 2.0,
            GpuPercent = 1.0
        };
        var idleRes1 = eval.Evaluate(cfg, idleProvider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(7));
        var idleRes2 = eval.Evaluate(cfg, idleProvider.Sample(12, false, false, true, true, true, [], null), T0.AddMinutes(8));
        Assert.True(idleRes1.IsLearningQuietBaselineNow);
        Assert.True(idleRes2.IsLearningQuietBaselineNow);
        Assert.True(idleRes2.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyCpu).QuietSampleMinutes > 0);
    }
}
