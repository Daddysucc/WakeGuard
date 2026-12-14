using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class Phase1BLearningCorrectnessTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 4, 14, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset LocalAt(DateTime day, int hour, int minute = 0)
    {
        var dt = new DateTime(day.Year, day.Month, day.Day, hour, minute, 0, DateTimeKind.Local);
        return new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
    }

    private static DateTime NextDay(DateTime from, DayOfWeek dow)
    {
        var d = from.Date;
        while (d.DayOfWeek != dow) d = d.AddDays(1);
        return d;
    }

    private static SystemTelemetrySnapshot Snap(
        DateTimeOffset at,
        TimeSpan inputIdle,
        double cpu = 1.5,
        double gpu = 1.0,
        double net = 8.0,
        double disk = 0.2,
        string? topCpu = null,
        string? topNet = null,
        string? topDisk = null,
        string? fgApp = null,
        GameDetectionSnapshot? game = null,
        IReadOnlyList<string>? audioApps = null) =>
        new(
            SampledUtc: at,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: net,
            AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: false,
            IsOnBattery: false,
            BatteryPercent: 90,
            RunningProcessNames: new HashSet<string>(),
            RawLastInputIdle: inputIdle,
            KeyboardIdle: inputIdle,
            MouseIdle: inputIdle,
            ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false,
            CursorX: 0,
            CursorY: 0,
            LastCursorDeltaPx: 0,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: audioApps ?? [],
            MaxAudioPeakLevel: audioApps is { Count: > 0 } ? 0.5 : 0.0,
            IsFullscreenAppActive: false,
            FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications",
            HasActiveExternalBlockingRequests: false,
            ActiveExternalRequestCallers: [],
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: [],
            TopCpuProcessName: topCpu,
            TopNetworkProcessName: topNet,
            TopNetworkKBps: topNet is null ? 0.0 : net,
            TopDiskProcessName: topDisk,
            TopDiskKBps: topDisk is null ? 0.0 : disk * 1024.0,
            ForegroundAppName: fgApp,
            GameDetection: game);

    [Fact]
    public void AbsenceOnlyCredit_PreDepartureUsageDoesNotLeakIntoSleepFeedback()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);

        // User was actively running HandBrake with heavy CPU/GPU before leaving (input idle 2s < AwayStartIdle).
        for (var s = 0; s < 30; s++)
        {
            eval.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromSeconds(2), cpu: 65.0, gpu: 50.0, topCpu: "HandBrake"), T0.AddSeconds(s));
        }

        // Now user leaves for 20 minutes; PC is completely quiet during the absence.
        var away = T0.AddMinutes(5);
        for (var s = 0; s < 15; s++)
        {
            eval.Evaluate(cfg, Snap(away.AddSeconds(s), TimeSpan.FromMinutes(20), cpu: 1.0, gpu: 1.0), away.AddSeconds(s));
        }

        eval.NoteSleepExecuted(away.AddSeconds(15));
        var resumed = away.AddMinutes(2);
        eval.Reset(resumed);
        eval.BeginPostWakeObservation(new LastWakeInfo(resumed, "HID Keyboard Device", "", "EventLog"), resumed, cfg);
        eval.Evaluate(cfg, Snap(resumed.AddSeconds(30), TimeSpan.FromSeconds(1)), resumed.AddSeconds(30));

        // Pre-departure HandBrake & CPU/GPU must receive zero credit from the objection because nothing was busy during absence.
        Assert.DoesNotContain("handbrake", eval.Tracker.State.AppCare.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(1.0, eval.Tracker.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyCpu, resumed.AddSeconds(30)), 4);
        Assert.Equal(1.0, eval.Tracker.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyGpu, resumed.AddSeconds(30)), 4);
    }

    [Fact]
    public void ProportionalBlameSplitting_ConcurrentSignalsAndAppsSplitSingleObjectionBudget()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);

        // Absence tick duration ratio 3:1 between blender (90s) and ffmpeg (30s)
        var t = T0;
        for (var s = 0; s < 90; s += 10)
        {
            t = t.AddSeconds(10);
            eval.Evaluate(cfg, Snap(t, TimeSpan.FromMinutes(10), cpu: 50.0, topCpu: "blender"), t);
        }
        for (var s = 0; s < 30; s += 10)
        {
            t = t.AddSeconds(10);
            eval.Evaluate(cfg, Snap(t, TimeSpan.FromMinutes(12), cpu: 50.0, topCpu: "ffmpeg"), t);
        }

        eval.NoteSleepExecuted(t);
        var resumed = t.AddMinutes(1);
        eval.Reset(resumed);
        eval.BeginPostWakeObservation(new LastWakeInfo(resumed, "HID Keyboard Device", "", "EventLog"), resumed, cfg);
        eval.Evaluate(cfg, Snap(resumed.AddSeconds(30), TimeSpan.FromSeconds(1)), resumed.AddSeconds(30));

        var blenderCare = eval.Tracker.State.AppCare["blender"].Care;
        var ffmpegCare = eval.Tracker.State.AppCare["ffmpeg"].Care;
        Assert.Equal(1.0, blenderCare + ffmpegCare, 3);
        Assert.True(blenderCare > ffmpegCare * 2.5 && blenderCare < ffmpegCare * 3.5, $"blender={blenderCare:F3}, ffmpeg={ffmpegCare:F3}");

        // Direct signal splitting check: sum of boosts equals one full +0.10 objection step
        var tracker = new HeuristicBaselineTracker(null, T0);
        tracker.RecordSignalFeedback(new Dictionary<string, double>
        {
            [HeuristicBaselineTracker.KeyCpu] = 75.0,
            [HeuristicBaselineTracker.KeyDiskIo] = 25.0
        }, cared: true, T0);
        var cpuDelta = tracker.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyCpu, T0) - 1.0;
        var diskDelta = tracker.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyDiskIo, T0) - 1.0;
        Assert.Equal(0.10, cpuDelta + diskDelta, 4);
        Assert.Equal(0.075, cpuDelta, 4);
        Assert.Equal(0.025, diskDelta, 4);
    }

    [Theory]
    [InlineData("svchost")]
    [InlineData("msmpeng")]
    [InlineData("phoneexperiencehost")]
    [InlineData("dxdiag")]
    [InlineData("System")]
    [InlineData("WmiPrvSE")]
    [InlineData("SearchIndexer")]
    [InlineData("RuntimeBroker")]
    [InlineData("backgroundTaskHost")]
    public void OsHostNonPromotion_NeverPromotedToProtected_EvenWithRepeatedObjections(string processName)
    {
        var t = new HeuristicBaselineTracker(null, T0);
        for (var i = 0; i < 6; i++)
        {
            t.RecordAppFeedback([processName, "blender"], cared: true, T0.AddMinutes(i));
        }

        Assert.NotEqual(AppCareVerdict.Protected, t.GetAppCare(processName));
        // Real app running alongside must not have its share diluted by non-promotable OS host
        Assert.Equal(AppCareVerdict.Protected, t.GetAppCare("blender"));

        // Even stale persisted Care must never resolve as Protected
        t.State.AppCare[HeuristicBaselineTracker.AppKey(processName)] = new AppCareRecord { Care = 10.0, LastUpdatedUtc = T0 };
        Assert.Equal(AppCareVerdict.Unknown, t.GetAppCare(processName));
    }

    [Fact]
    public void OsHost_MsMpEngCanStillLearnBackgroundOnUnchallengedSleeps()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        for (var i = 0; i < 8; i++)
        {
            t.RecordAppFeedback(["MsMpEng"], cared: false, T0.AddMinutes(i));
        }
        Assert.Equal(AppCareVerdict.Background, t.GetAppCare("MsMpEng"));
    }

    [Theory]
    [InlineData("WakeGuard.exe")]
    [InlineData("wakeguard")]
    [InlineData("WakeGuard.App.exe")]
    public void SelfExclusion_WakeGuardNeverPollutesAppHabitsOrAppCare(string selfName)
    {
        var t = new HeuristicBaselineTracker(null, T0);
        var start = LocalAt(NextDay(new DateTime(2026, 3, 2), DayOfWeek.Monday), 14);
        for (var m = 0.0; m < 10.0; m += 0.5)
        {
            t.ObserveAwayTick(start.AddMinutes(m), TimeSpan.FromMinutes(m), false, false, false, false, foregroundApp: selfName);
        }
        Assert.NotNull(t.State.PendingAway);
        Assert.Null(t.State.PendingAway!.ForegroundApp);

        var rec = t.ObserveAwayTick(start.AddMinutes(10.5), TimeSpan.FromSeconds(5), false, false, false, false, foregroundApp: selfName);
        Assert.NotNull(rec);
        Assert.Null(rec!.App);

        t.RecordAway(new RecordedAway(start, TimeSpan.FromMinutes(10), AwayContext.Normal, selfName), start.AddMinutes(11));
        t.RecordAppFeedback([selfName], cared: true, start.AddMinutes(12));
        t.RecordAppSleepOutcome(selfName, cameStraightBack: true, start.AddMinutes(13));
        t.RecordAppDisplayOutcome(selfName, premature: true, start.AddMinutes(14));
        t.RecordJobStart(selfName, start.AddMinutes(15));

        Assert.Empty(t.State.AppHabits);
        Assert.Empty(t.State.AppCare);
        Assert.Empty(t.State.RecurringJobs);
        Assert.Equal(AppCareVerdict.Unknown, t.GetAppCare(selfName));
        Assert.Equal(0.0, t.GetAppPatienceMinutes(selfName, start.AddMinutes(20)));
        Assert.Equal(0.0, t.GetAppDisplayPatienceMinutes(selfName, start.AddMinutes(20)));
    }

    [Theory]
    [InlineData("vmmem")]
    [InlineData("vmmemWSL")]
    [InlineData("vmwp")]
    [InlineData("dockerd")]
    [InlineData("com.docker.backend")]
    [InlineData("VirtualBoxVM")]
    [InlineData("vmware-vmx")]
    public void VmWorkHostWhitelist_HoldsAwakeWhenActive_AndIsNeverDemotedToBackground(string vmHost)
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var tracker = new HeuristicBaselineTracker(null, T0);
        for (var i = 0; i < 10; i++)
        {
            tracker.RecordAppFeedback([vmHost], cared: false, T0.AddMinutes(i));
        }
        Assert.NotEqual(AppCareVerdict.Background, tracker.GetAppCare(vmHost));

        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        HeuristicEvaluationResult? last = null;
        for (var s = 0; s <= 90; s += 5)
        {
            last = eval.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromMinutes(10), cpu: 15.0, topCpu: vmHost), T0.AddSeconds(s));
        }

        Assert.True(last!.ShouldHoldSystemAwake, $"{vmHost} should hold sleep when actively consuming resources");
        Assert.True(last.CompositeWorkScore >= last.HoldThreshold);
    }

    [Fact]
    public void WorkP50_ExcludesAttendedUseAndGaming_AcceptsUnattendedNonGamingWork()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);

        // 1. Attended active desktop load (5s idle) must NOT inflate WorkP50
        for (var m = 1; m <= 20; m++)
        {
            eval.Evaluate(cfg, Snap(T0.AddMinutes(m), TimeSpan.FromSeconds(5), cpu: 70.0, gpu: 85.0, topCpu: "blender"), T0.AddMinutes(m));
        }
        Assert.Equal(0.0, eval.Tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).WorkSampleMinutes);
        Assert.Equal(0.0, eval.Tracker.GetRecord(HeuristicBaselineTracker.KeyGpu).WorkSampleMinutes);
        Assert.True(eval.Tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).AttendedWorkSampleMinutes > 0.0);

        // 2. Active gaming while idle under fallback window (e.g. controller/game hold) must NOT inflate WorkP50
        var game = new GameDetectionSnapshot(true, false, GameDetectionLayer.KnownGame, "cyberpunk2077", "Cyberpunk 2077", "Known game", true);
        for (var m = 21; m <= 40; m++)
        {
            eval.Evaluate(cfg, Snap(T0.AddMinutes(m), TimeSpan.FromMinutes(3), cpu: 80.0, gpu: 95.0, game: game), T0.AddMinutes(m));
        }
        Assert.Equal(0.0, eval.Tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).WorkSampleMinutes);
        Assert.Equal(0.0, eval.Tracker.GetRecord(HeuristicBaselineTracker.KeyGpu).WorkSampleMinutes);

        // 3. Unattended non-gaming compute/encode load cleanly populates WorkP50
        for (var m = 41; m <= 65; m++)
        {
            eval.Evaluate(cfg, Snap(T0.AddMinutes(m), TimeSpan.FromMinutes(10), cpu: 55.0, gpu: 60.0, topCpu: "ffmpeg"), T0.AddMinutes(m));
        }
        var cpuRec = eval.Tracker.GetRecord(HeuristicBaselineTracker.KeyCpu);
        Assert.True(cpuRec.WorkSampleMinutes >= 15.0);
        Assert.InRange(cpuRec.WorkP50, 35.0, 65.0);
    }

    [Fact]
    public void UnifiedPrematureWindowAndPlateauedGradedRegret_MatchReplayAndScaleFeedback()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), HeuristicAutoSleepEvaluator.PrematureSleepWindow);
        Assert.Equal(HeuristicAutoSleepEvaluator.PrematureSleepWindow, DecisionReplay.DefaultPrematureWindow);

        Assert.Equal(1.0, HeuristicAutoSleepEvaluator.ComputeSleepRegret(0.5), 6);
        Assert.Equal(1.0, HeuristicAutoSleepEvaluator.ComputeSleepRegret(2.0), 6);
        var at4 = HeuristicAutoSleepEvaluator.ComputeSleepRegret(4.0);
        var at6 = HeuristicAutoSleepEvaluator.ComputeSleepRegret(6.0);
        var at8 = HeuristicAutoSleepEvaluator.ComputeSleepRegret(8.0);
        Assert.True(at4 < 1.0 && at4 > at6 && at6 > at8 && at8 > 0.0, $"at4={at4}, at6={at6}, at8={at8}");
        Assert.Equal(0.0, HeuristicAutoSleepEvaluator.ComputeSleepRegret(10.0), 6);
        Assert.Equal(0.0, HeuristicAutoSleepEvaluator.ComputeSleepRegret(15.0), 6);

        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, EnableAdaptiveRoutineLearning = false };
        double RunReturn(double minutesAsleep, out double handbrakeCare, out double appPatience)
        {
            var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
            eval.Reset(T0);
            eval.Evaluate(cfg, Snap(T0, TimeSpan.FromMinutes(10), cpu: 40.0, topCpu: "HandBrake", fgApp: "HandBrake"), T0);
            eval.NoteSleepExecuted(T0);
            var resumed = T0.AddMinutes(minutesAsleep);
            eval.Reset(resumed);
            eval.BeginPostWakeObservation(new LastWakeInfo(resumed, "HID Keyboard Device", "", "EventLog"), resumed, cfg);
            var res = eval.Evaluate(cfg, Snap(resumed.AddSeconds(30), TimeSpan.FromSeconds(1)), resumed.AddSeconds(30));
            handbrakeCare = eval.Tracker.State.AppCare.TryGetValue("handbrake", out var ac) ? ac.Care : 0.0;
            appPatience = eval.Tracker.GetAppPatienceMinutes("handbrake", resumed.AddSeconds(30));
            return res.SessionExtraPatienceMinutes;
        }

        var fullPatience = RunReturn(1.5, out var fullCare, out var fullAppPatience);
        var midPatience = RunReturn(6.0, out var midCare, out var midAppPatience);
        var zeroPatience = RunReturn(10.0, out var zeroCare, out var zeroAppPatience);

        Assert.Equal(5.0, fullPatience, 3);
        Assert.Equal(1.0, fullCare, 3);
        Assert.Equal(2.0, fullAppPatience, 3);

        var regret6 = HeuristicAutoSleepEvaluator.ComputeSleepRegret(6.0);
        Assert.Equal(5.0 * regret6, midPatience, 3);
        Assert.Equal(1.0 * regret6, midCare, 3);
        Assert.Equal(2.0 * regret6, midAppPatience, 3);

        Assert.Equal(0.0, zeroPatience, 3);
        Assert.Equal(0.0, zeroCare, 3);
        Assert.Equal(0.0, zeroAppPatience, 3);
    }

    [Fact]
    public void AwayDistribution_IsolatesTrueLocalCountsFromPooledWeekendWeights()
    {
        var monday = NextDay(new DateTime(2026, 3, 2), DayOfWeek.Monday);
        var saturday = monday.AddDays(5);
        var t = new HeuristicBaselineTracker(null, LocalAt(monday, 8));

        for (var i = 0; i < 6; i++)
        {
            var at = LocalAt(saturday.AddDays(i % 2), 15, i * 5);
            t.RecordAway(new RecordedAway(at, TimeSpan.FromMinutes(18), AwayContext.Normal), at.AddMinutes(20));
        }

        var wedSnap = t.GetAwayDistribution(DayOfWeek.Wednesday, 15, AwayContext.Normal);
        var satSnap = t.GetAwayDistribution(DayOfWeek.Saturday, 15, AwayContext.Normal);

        Assert.Equal(0.0, wedSnap.LocalEpisodes, 3);
        Assert.Equal(0.0, wedSnap.DayOfWeekLocalEpisodes, 3);
        Assert.True(satSnap.LocalEpisodes >= 5.0, $"Saturday local n={satSnap.LocalEpisodes}");
        Assert.True(satSnap.DayOfWeekLocalEpisodes >= 2.5);

        var report = t.FormatLearnedHabitsReport();
        Assert.Contains("Weekends afternoon", report, StringComparison.Ordinal);
        Assert.DoesNotContain("Weekdays", report, StringComparison.Ordinal);
    }

    [Fact]
    public void BoundedAppPatience_ClampsLearnedBreakPlusAppPatienceToBreakMaxMinutes()
    {
        var monday = NextDay(new DateTime(2026, 3, 2), DayOfWeek.Monday);
        var now = LocalAt(monday, 14);
        var t = new HeuristicBaselineTracker(null, now);
        // Simulate long ~25m breaks and heavy app patience with "blender" in front
        for (var d = 0; d < 14; d++)
        {
            var at = LocalAt(monday.AddDays(d), 14);
            t.RecordAway(new RecordedAway(at, TimeSpan.FromMinutes(25), AwayContext.Normal, "blender"), at.AddMinutes(30));
        }
        for (var i = 0; i < 10; i++)
        {
            t.RecordAppSleepOutcome("blender", cameStraightBack: true, now);
        }
        Assert.Equal(HeuristicBaselineTracker.MaxAppPatienceMinutes, t.GetAppPatienceMinutes("blender", now), 2);

        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced }; // baseQuiet=15, breakMax=37.5
        var eval = new HeuristicAutoSleepEvaluator(t);
        eval.Reset(now);
        var res = eval.Evaluate(cfg, Snap(now.AddMinutes(1), TimeSpan.FromMinutes(5), fgApp: "blender"), now.AddMinutes(1));
        Assert.True(res.QuietTarget.TotalMinutes <= 15.0 * 2.5 + 0.01, $"QuietTarget {res.QuietTarget.TotalMinutes} exceeded breakMaxMinutes 37.5");
    }

    [Fact]
    public void ObserveAwayTick_RightCensorsBreaksBeyondMaxRecordedMinutesIntoTopBucket()
    {
        var start = LocalAt(NextDay(new DateTime(2026, 3, 2), DayOfWeek.Monday), 20);
        var t = new HeuristicBaselineTracker(null, start);

        t.ObserveAwayTick(start.AddMinutes(3), TimeSpan.FromMinutes(3), false, false, false, false);
        var returnedAt = start.AddHours(30); // > MaxRecordedMinutes (24h = 1440m)
        var recorded = t.ObserveAwayTick(returnedAt, TimeSpan.FromSeconds(10), false, false, false, false);

        Assert.NotNull(recorded);
        Assert.True(recorded!.IsRightCensored);
        Assert.InRange(recorded.Duration.TotalHours, 29.9, 30.1);

        var topBucket = AwayBuckets.Count - 1;
        var hour = start.ToLocalTime().Hour;
        Assert.Equal(1.0, t.State.Routine.AwayCounts[hour * AwayBuckets.Count + topBucket], 3);
    }

    [Fact]
    public void PatienceCounterSignal_CleanLongAbsencesAndSleepsDecayPatience()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        t.RecordAppSleepOutcome("code", cameStraightBack: true, T0);
        t.AddMediaPatience(T0);
        var initialApp = t.GetAppPatienceMinutes("code", T0);
        var initialMedia = t.GetMediaPatienceMinutes(T0);
        Assert.True(initialApp > 0 && initialMedia > 0);

        t.DecayPatienceOnCleanAbsence("code", TimeSpan.FromHours(3), T0.AddMinutes(5));
        t.DecayMediaPatienceOnCleanSleep(T0.AddMinutes(5));
        Assert.True(t.GetAppPatienceMinutes("code", T0.AddMinutes(5)) < initialApp);
        Assert.True(t.GetMediaPatienceMinutes(T0.AddMinutes(5)) < initialMedia);
    }

    [Fact]
    public void TwoSidedHibernateCaution_RaisesOnShortResume_ReducesOnCleanHibernate_AndIsUndoable()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(t);
        eval.Reset(T0);

        // Quick wake < 1h raises caution & emits undoable lesson
        eval.NoteSleepExecuted(T0, hibernated: true);
        eval.BeginPostWakeObservation(null, T0.AddMinutes(20));
        Assert.Equal(1.0, t.GetHibernateCaution(T0.AddMinutes(20)), 3);

        // Long clean hibernate >= 1h reduces caution directly & emits undoable lesson
        var h2 = T0.AddHours(2);
        eval.Reset(h2);
        eval.NoteSleepExecuted(h2, hibernated: true);
        eval.BeginPostWakeObservation(null, h2.AddHours(4));
        Assert.InRange(t.GetHibernateCaution(h2.AddHours(4)), 0.48, 0.50);

        var lessons = t.GetLearnedAdjustments().Where(a => a.Kind == LearnedAdjustmentKind.HibernateCaution).ToList();
        Assert.Equal(2, lessons.Count);

        // Undoing the reduction restores 1.0; undoing the oldest cascades and restores 0.0
        t.UndoLearnedAdjustment(lessons[0].Id, h2.AddHours(5));
        Assert.InRange(t.GetHibernateCaution(h2.AddHours(5)), 0.98, 1.00);

        t.UndoLearnedAdjustment(lessons[1].Id, h2.AddHours(6));
        Assert.Equal(0.0, t.GetHibernateCaution(h2.AddHours(6)), 3);
    }

    [Fact]
    public void SilentDriftGuard_TimezoneShiftAndOffRoutineDayPauseRoutineWritesSilently()
    {
        var start = new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Unspecified); // Monday
        var tzHome = TimeSpan.Zero;
        var tzTravel = TimeSpan.FromHours(9);
        var t = new HeuristicBaselineTracker(null, new DateTimeOffset(start, tzHome));

        // Seed 3 weeks of consistent daytime schedule (09:00..16:59 active) in home timezone
        for (var d = 0; d < 21; d++)
        {
            for (var h = 0; h < 24; h++)
            {
                for (var m = 0; m < 60; m += 10)
                {
                    var utc = new DateTimeOffset(start.AddDays(d).AddHours(h).AddMinutes(m), tzHome).ToUniversalTime();
                    t.ObserveRoutineMinute(utc, isUserActive: h is >= 9 and <= 16, 10.0, localOffsetOverride: tzHome);
                }
            }
        }
        var obsBeforeShift = t.State.Routine.HourlyObservedMinutes[2];

        // 1. Timezone offset shifts +9h -> guard silently activates, pauses routine-hour writes, and returns agnostic prior
        var travelAt = new DateTimeOffset(start.AddDays(21).AddHours(2), tzTravel);
        Assert.True(t.IsRoutineDriftGuardActive(travelAt.ToUniversalTime(), tzTravel));
        t.ObserveRoutineMinute(travelAt.ToUniversalTime(), isUserActive: true, 5.0, localOffsetOverride: tzTravel);
        Assert.Equal(obsBeforeShift, t.State.Routine.HourlyObservedMinutes[2], 3);
        var agnostic = t.EvaluateRoutine(travelAt.ToUniversalTime(), tzTravel);
        Assert.Equal(LearnedRoutineBand.Neutral, agnostic.Band);

        // After stabilization window (2 days), guard lifts in new timezone
        var settledAt = travelAt.AddDays(3);
        Assert.False(t.IsRoutineDriftGuardActive(settledAt.ToUniversalTime(), tzTravel));

        // 2. Strongly off-routine single day (active overnight 00..07, away 09..16) triggers silent off-routine guard
        var offDayStart = new DateTime(2026, 3, 30, 0, 0, 0, DateTimeKind.Unspecified);
        var tOff = new HeuristicBaselineTracker(null, new DateTimeOffset(start, tzHome));
        for (var d = 0; d < 21; d++)
        {
            for (var h = 0; h < 24; h++)
            {
                for (var m = 0; m < 60; m += 10)
                {
                    var utc = new DateTimeOffset(start.AddDays(d).AddHours(h).AddMinutes(m), tzHome).ToUniversalTime();
                    tOff.ObserveRoutineMinute(utc, isUserActive: h is >= 9 and <= 16, 10.0, localOffsetOverride: tzHome);
                }
            }
        }
        var obsHomeBeforeOffDay = tOff.State.Routine.HourlyObservedMinutes.ToArray();
        for (var h = 4; h < 20; h++)
        {
            var usualActive = h is >= 9 and <= 16;
            for (var m = 0; m < 60; m += 10)
            {
                var utc = new DateTimeOffset(offDayStart.AddHours(h).AddMinutes(m), tzHome).ToUniversalTime();
                tOff.ObserveRoutineMinute(utc, isUserActive: !usualActive, 10.0, localOffsetOverride: tzHome);
            }
        }
        Assert.True(tOff.State.IsOffRoutineToday);
        var afterHoursAt = new DateTimeOffset(offDayStart.AddHours(19), tzHome).ToUniversalTime();
        Assert.Equal(LearnedRoutineBand.Neutral, tOff.EvaluateRoutine(afterHoursAt, tzHome).Band);
        // Once off-routine guard engaged, further updates that day do not overwrite learned hours
        var obsHour19Before = tOff.State.Routine.HourlyObservedMinutes[19];
        tOff.ObserveRoutineMinute(new DateTimeOffset(offDayStart.AddHours(19).AddMinutes(50), tzHome).ToUniversalTime(), isUserActive: true, 5.0, localOffsetOverride: tzHome);
        Assert.Equal(obsHour19Before, tOff.State.Routine.HourlyObservedMinutes[19], 4);
    }

    [Fact]
    public void AddHibernateCaution_AfterDecay_StillRecordsUndoableLearnedAdjustment()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        tracker.AddHibernateCaution(T0); // 1.0
        tracker.AddHibernateCaution(T0.AddMinutes(10)); // 2.0 (stored = 2.0)

        // Advance 40 days so caution decays substantially (~0.53)
        var tLater = T0.AddDays(40);
        var decayed = tracker.GetHibernateCaution(tLater);
        Assert.True(decayed < 1.0);

        // Next AddHibernateCaution brings caution to ~1.53 (< un-decayed 2.0, > decayed ~0.53): must still log undoable entry
        var next = tracker.AddHibernateCaution(tLater);
        Assert.True(next > decayed + 0.5);

        var latest = tracker.GetLearnedAdjustments().First();
        Assert.Equal(LearnedAdjustmentKind.HibernateCaution, latest.Kind);
        Assert.Contains("more careful", latest.Description, StringComparison.OrdinalIgnoreCase);

        var undone = tracker.UndoLearnedAdjustment(latest.Id, tLater.AddMinutes(1));
        Assert.Single(undone);
        Assert.Equal(2.0, tracker.State.HibernateCaution, 3);
    }

    [Fact]
    public void DriftGuard_PausesRecordAwayRoutineWrites_AndSuppressesEstimateAwayTarget()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        // Record baseline break within +/-1h of query hour so EstimateAwayTarget has local evidence
        tracker.RecordAway(new RecordedAway(T0.AddMinutes(-20), TimeSpan.FromMinutes(15), AwayContext.Normal, "code"), T0);
        Assert.NotNull(tracker.EstimateAwayTarget(T0.AddMinutes(5), AwayContext.Normal, 25.0, 0.20, 4.0, 25.0));

        // Trigger active drift guard directly
        tracker.State.TimezoneShiftGuardUntilUtc = T0.AddHours(24);
        var beforeCombined = tracker.State.Routine.AwayCounts.ToArray();

        // RecordAway while drift guard is active must not write hourly routine away buckets
        tracker.RecordAway(new RecordedAway(T0.AddMinutes(10), TimeSpan.FromMinutes(30), AwayContext.Normal, "code"), T0.AddMinutes(40));
        Assert.Equal(beforeCombined, tracker.State.Routine.AwayCounts);

        // EstimateAwayTarget and EstimateStayAway must suppress shifted-hour lookup while guard is active
        Assert.Null(tracker.EstimateAwayTarget(T0.AddMinutes(45), AwayContext.Normal, 25.0, 0.20, 4.0, 25.0));
        Assert.Null(tracker.EstimateStayAway(T0.AddMinutes(45), AwayContext.Normal, 5.0, 60.0));
    }
}
