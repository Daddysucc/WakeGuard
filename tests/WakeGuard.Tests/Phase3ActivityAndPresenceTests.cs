using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class Phase3ActivityAndPresenceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 14, 0, 0, TimeSpan.Zero); // Monday

    private static SystemTelemetrySnapshot Snap(
        DateTimeOffset now,
        double idleSeconds = 5,
        double cpu = 2.0,
        double gpu = 1.0,
        double gpu3D = 0.0,
        double gpuCompute = 0.0,
        double gpuVideoDecode = 0.0,
        double gpuVideoEncode = 0.0,
        double disk = 0.2,
        double netDown = 5.0,
        double netUp = 2.0,
        string? foreground = null,
        string? fullscreen = null,
        string? topCpu = null,
        string? topGpu = null,
        string? topNet = null,
        double topNetKBps = 0,
        GameDetectionSnapshot? game = null,
        RemoteSessionSnapshot? remote = null,
        IReadOnlyList<string>? audio = null,
        IReadOnlyList<string>? mics = null,
        IReadOnlyList<string>? webcams = null,
        MediaTransportSnapshot? gsmtc = null,
        HumanPresenceSnapshot? humanPresence = null,
        bool hasBattery = false,
        bool isOnBattery = false,
        bool? hasExternalMonitor = true,
        bool? isLidClosed = null,
        bool isBluetoothConnected = false,
        bool isBluetoothAudioActive = false,
        bool isSessionLocked = false,
        bool hasController = false,
        double controllerIdleSeconds = 600)
    {
        var idle = TimeSpan.FromSeconds(idleSeconds);
        return new SystemTelemetrySnapshot(
            SampledUtc: now,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: netDown + netUp,
            AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: hasBattery,
            IsOnBattery: isOnBattery,
            BatteryPercent: 100,
            RunningProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            RawLastInputIdle: idle,
            KeyboardIdle: idle,
            MouseIdle: idle,
            ControllerIdle: TimeSpan.FromSeconds(controllerIdleSeconds),
            HasConnectedController: hasController,
            CursorX: 0,
            CursorY: 0,
            LastCursorDeltaPx: 0,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: audio ?? [],
            MaxAudioPeakLevel: (audio?.Count ?? 0) > 0 ? 0.2 : 0.0,
            IsFullscreenAppActive: fullscreen is not null,
            FullscreenAppName: fullscreen,
            UserNotificationStateText: isSessionLocked ? "NotPresent" : (fullscreen is not null ? "RunningD3DFullScreen" : "AcceptsNotifications"),
            HasActiveExternalBlockingRequests: false,
            ActiveExternalRequestCallers: [],
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: [],
            GameDetection: game,
            RemoteSession: remote,
            ActiveMicCaptureApps: mics,
            TopCpuProcessName: topCpu,
            ActiveWebcamApps: webcams,
            IsSessionLocked: isSessionLocked,
            GpuVideoDecodePercent: gpuVideoDecode,
            ForegroundAppName: foreground ?? fullscreen,
            DisplayPowerState: DisplayState.On,
            TopNetworkProcessName: topNet,
            TopNetworkKBps: topNetKBps,
            NetworkUploadKBps: netUp,
            NetworkDownloadKBps: netDown,
            HasExternalMonitor: hasExternalMonitor,
            Gpu3DPercent: gpu3D,
            GpuComputePercent: gpuCompute,
            GpuVideoEncodePercent: gpuVideoEncode,
            TopGpuProcessName: topGpu,
            MediaTransport: gsmtc,
            IsBluetoothAudioOutputActive: isBluetoothAudioActive,
            HumanPresence: humanPresence,
            IsLidClosed: isLidClosed,
            IsBluetoothHeadsetConnected: isBluetoothConnected);
    }

    private static DateTimeOffset Step(
        HeuristicAutoSleepEvaluator eval,
        HeuristicConfig cfg,
        DateTimeOffset from,
        double totalSeconds,
        double stepSeconds,
        Func<DateTimeOffset, SystemTelemetrySnapshot> snapFactory)
    {
        var t = from;
        for (var s = stepSeconds; s <= totalSeconds + 1e-6; s += stepSeconds)
        {
            t = from.AddSeconds(s);
            eval.Evaluate(cfg, snapFactory(t), t);
        }
        return t;
    }

    [Fact]
    public void BehavioralAppRecognition_PopulatesGamesBrowsersStreamingAndCreative_AndIsUndoable()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig();
        eval.Reset(T0);

        // 1) Listed Steam/Afterglow game (previously excluded by `!listedGame` bug!)
        var detectedGame = new GameDetectionSnapshot(true, false, GameDetectionLayer.KnownGame, "eldenring", "Elden Ring", "Steam", true);
        Step(eval, cfg, T0, 16 * 60, 30, t => Snap(t, idleSeconds: 5, gpu: 65, gpu3D: 65, fullscreen: "eldenring", game: detectedGame));
        var day2 = T0.AddDays(1);
        eval.Reset(day2);
        Step(eval, cfg, day2, 16 * 60, 30, t => Snap(t, idleSeconds: 5, gpu: 65, gpu3D: 65, fullscreen: "eldenring", game: detectedGame));
        Assert.True(tracker.IsLearnedGame("eldenring"));

        // 2) Browser playing video at 9% decode (previously excluded by VideoPlayerOrBrowserProcesses + 12% threshold!)
        var day3 = T0.AddDays(2);
        eval.Reset(day3);
        Step(eval, cfg, day3, 11 * 60, 30, t => Snap(t, idleSeconds: 10, foreground: "chrome", gpuVideoDecode: 9.0, audio: ["chrome"]));
        Assert.True(tracker.IsLearnedVideoApp("chrome"));

        // 3) Streaming host from RemoteSession.StreamingHost ("Apollo" was also missing from StreamingNameHints)
        var remoteApollo = new RemoteSessionSnapshot(false, null, null, 0, StreamingHost: "Apollo");
        Step(eval, cfg, day3.AddHours(1), 3 * 60, 30, t => Snap(t, idleSeconds: 5, remote: remoteApollo));
        Step(eval, cfg, day3.AddHours(2), 3 * 60, 30, t => Snap(t, idleSeconds: 5, remote: remoteApollo));
        Assert.True(tracker.IsLearnedStreamingHost("apollo"));

        // 4) Creative app via GPU Compute
        Step(eval, cfg, day3.AddHours(3), 16 * 60, 30, t => Snap(t, idleSeconds: 5, foreground: "blender", topGpu: "blender", gpu: 55, gpuCompute: 55));
        Assert.True(tracker.IsLearnedCreativeApp("blender"));

        var report = tracker.FormatLearnedHabitsReport(day3.AddHours(4));
        Assert.Contains("Recognised from how you use them:", report);
        Assert.Contains("eldenring", report);
        Assert.Contains("chrome", report);
        Assert.Contains("apollo", report);
        Assert.Contains("blender", report);

        // Newly learned app activity recognitions flow through Learned From You undo ledger
        var lessons = tracker.GetLearnedAdjustments().Where(a => a.Kind == LearnedAdjustmentKind.AppActivity).ToList();
        Assert.Contains(lessons, l => l.Subject == "blender");
        var blenderLesson = lessons.First(l => l.Subject == "blender");
        tracker.UndoLearnedAdjustment(blenderLesson.Id, day3.AddHours(4));
        Assert.False(tracker.IsLearnedCreativeApp("blender"));
    }

    [Fact]
    public void ActivityClassifier_PerFlag30sHysteresis_SmoothsConcurrentFlagsIndependently()
    {
        var classifier = new ActivityClassifier();

        // 20s flicker of Gaming | Call (< 30s) must NOT activate either flag
        classifier.Update(ActivityFlags.Gaming | ActivityFlags.Call, TimeSpan.FromSeconds(10));
        var active = classifier.Update(ActivityFlags.Gaming | ActivityFlags.Call, TimeSpan.FromSeconds(10));
        Assert.Equal(ActivityFlags.Normal, active);

        // Drop Call, keep Gaming for +10s (total Gaming=30s -> Gaming ON, Call still OFF)
        active = classifier.Update(ActivityFlags.Gaming, TimeSpan.FromSeconds(10));
        Assert.Equal(ActivityFlags.Gaming, active);

        // Bring Call on for 30s alongside Gaming -> Gaming | Call
        classifier.Update(ActivityFlags.Gaming | ActivityFlags.Call, TimeSpan.FromSeconds(15));
        active = classifier.Update(ActivityFlags.Gaming | ActivityFlags.Call, TimeSpan.FromSeconds(15));
        Assert.Equal(ActivityFlags.Gaming | ActivityFlags.Call, active);

        // Brief 20s drop of Gaming while Call stays ON -> Gaming must stay ON due to 30s falling hysteresis
        active = classifier.Update(ActivityFlags.Call, TimeSpan.FromSeconds(20));
        Assert.Equal(ActivityFlags.Gaming | ActivityFlags.Call, active);

        // +10s without Gaming (total 30s off) -> Gaming clears, Call remains ON
        active = classifier.Update(ActivityFlags.Call, TimeSpan.FromSeconds(10));
        Assert.Equal(ActivityFlags.Call, active);
    }

    [Fact]
    public void EmpiricalBayes_ZeroObservationsReturnsExactPrior_AndN0EqualsFiftyFiftyBlendUsingTrueLocalN()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var gamingPrior = ActivityPriors.Get(ActivityFlags.Gaming);
        var n0 = gamingPrior.PriorStrengthN0; // 8.0

        // Seed Saturday (weekend) with unrelated breaks to prove empty Monday weekday time slice does NOT leak weekend counts!
        var saturday = T0.AddDays(5); // Saturday
        for (var i = 0; i < 12; i++)
        {
            tracker.RecordAway(new RecordedAway(saturday.AddMinutes(i * 15), TimeSpan.FromMinutes(90), AwayContext.GameOpen), saturday.AddMinutes(i * 15));
        }

        // With n_act = 0 on Gaming (and empty Monday local time slice), n = 0 returns 100% pre-seeded Gaming prior
        var zeroEst = tracker.EstimateSingleActivityPolicy(
            ActivityFlags.Gaming,
            T0,
            lookAheadMinutes: 30,
            returnProbability: 0.15,
            sleepMinMinutes: 5,
            sleepMaxMinutes: 60,
            displayMinMinutes: 2,
            displayMaxMinutes: 45);

        Assert.Equal(0.0, zeroEst.LocalActivityObservations);
        Assert.Equal(0.0, zeroEst.LocalTimeObservations);
        Assert.Equal(0.0, zeroEst.ActivityObservationWeight);
        Assert.Equal(gamingPrior.DefaultSleepWaitMinutes, zeroEst.SleepWaitMinutes, 6);
        Assert.Equal(gamingPrior.DefaultDisplayPatienceMinutes, zeroEst.DisplayPatienceMinutes, 6);
        for (var i = 0; i < AwayBuckets.Count; i++)
        {
            Assert.Equal(gamingPrior.PriorAwayDistribution[i], zeroEst.BlendedAwayDistribution[i], 6);
        }

        // Record exactly n0 = 8 local Gaming breaks (~60m long) on a fresh tracker
        var tracker2 = new HeuristicBaselineTracker(null, T0);
        var evalTime = T0.AddHours(6); // empty time slice at 20:00 so Time layer has local n_time == 0
        for (var i = 0; i < (int)n0; i++)
        {
            tracker2.RecordAway(
                new RecordedAway(T0.AddMinutes(i * 0.01), TimeSpan.FromMinutes(60), AwayContext.GameOpen, Activities: ActivityFlags.Gaming),
                evalTime);
        }

        var n0Est = tracker2.EstimateSingleActivityPolicy(
            ActivityFlags.Gaming,
            evalTime,
            lookAheadMinutes: 30,
            returnProbability: 0.15,
            sleepMinMinutes: 5,
            sleepMaxMinutes: 60,
            displayMinMinutes: 2,
            displayMaxMinutes: 45);

        Assert.Equal(n0, n0Est.LocalActivityObservations, 4);
        Assert.Equal(0.5, n0Est.ActivityObservationWeight, 6);
        // 50/50 blend between prior (median ~10m, bucket 60m has 0 obs) and observed 60m bucket
        var bucket60 = AwayBuckets.IndexOf(60);
        var expectedBucket60 = 0.5 * 1.0 + 0.5 * gamingPrior.PriorAwayDistribution[bucket60];
        Assert.Equal(expectedBucket60, n0Est.BlendedAwayDistribution[bucket60], 6);
    }

    [Fact]
    public void UnseenApp_GeneralizesFromParentActivityOnDayOne_ThenShrinksOverParentAsLocalNIncreases()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);

        // Unseen app "brandnewrender" under Creating (n_app = 0): inherits 100% of Creating parent prior on day one
        var parentOnly = tracker.EstimateSingleActivityPolicy(
            ActivityFlags.Creating, T0, 25, 0.20, 5, 60, 2, 45, app: null);
        var unseenApp = tracker.EstimateSingleActivityPolicy(
            ActivityFlags.Creating, T0, 25, 0.20, 5, 60, 2, 45, app: "brandnewrender");

        Assert.Equal(0.0, unseenApp.LocalAppObservations);
        Assert.Equal(0.0, unseenApp.AppObservationWeight);
        Assert.Equal(parentOnly.SleepWaitMinutes, unseenApp.SleepWaitMinutes, 6);
        Assert.Equal(parentOnly.DisplayPatienceMinutes, unseenApp.DisplayPatienceMinutes, 6);

        // Record AppResidualPriorN0 (6) ~25m breaks specifically for "brandnewrender"
        // (breaks of ~25m have high return probability in [5,30]m, so survival target waits ~25-30m vs Creating's 15m prior)
        var targetTime = T0.AddHours(8);
        for (var i = 0; i < (int)ActivityPriors.AppResidualPriorN0; i++)
        {
            tracker.RecordAway(
                new RecordedAway(T0.AddDays(-1), TimeSpan.FromMinutes(25), AwayContext.Normal, App: "brandnewrender", Activities: ActivityFlags.Creating),
                targetTime);
        }

        var experiencedApp = tracker.EstimateSingleActivityPolicy(
            ActivityFlags.Creating, targetTime, 25, 0.20, 5, 60, 2, 45, app: "brandnewrender");
        Assert.Equal(ActivityPriors.AppResidualPriorN0, experiencedApp.LocalAppObservations, 3);
        Assert.Equal(0.5, experiencedApp.AppObservationWeight, 4);
        Assert.True(experiencedApp.SleepWaitMinutes > unseenApp.SleepWaitMinutes + 5.0);
    }

    [Fact]
    public void MultitaskingComposition_TakesMaxPatienceAndSignalTrust_AndSplitsBreakWeightFractionally()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);

        var gamingAlone = tracker.EvaluateMultitaskPolicy(ActivityFlags.Gaming, T0, 25, 0.20, 5, 60, 2, 45);
        var callAlone = tracker.EvaluateMultitaskPolicy(ActivityFlags.Call, T0, 25, 0.20, 5, 60, 2, 45);
        var gamingAndCall = tracker.EvaluateMultitaskPolicy(ActivityFlags.Gaming | ActivityFlags.Call, T0, 25, 0.20, 5, 60, 2, 45);

        // Gaming | Call takes max sleep wait, max display patience, and max per-signal trust
        Assert.Equal(Math.Max(gamingAlone.SleepWaitMinutes, callAlone.SleepWaitMinutes), gamingAndCall.SleepWaitMinutes, 6);
        Assert.Equal(Math.Max(gamingAlone.DisplayPatienceMinutes, callAlone.DisplayPatienceMinutes), gamingAndCall.DisplayPatienceMinutes, 6);
        Assert.Equal(Math.Max(gamingAlone.GetSignalTrust(HeuristicBaselineTracker.KeyCpu), callAlone.GetSignalTrust(HeuristicBaselineTracker.KeyCpu)),
            gamingAndCall.GetSignalTrust(HeuristicBaselineTracker.KeyCpu), 6);
        Assert.Equal(Math.Max(gamingAlone.GetSignalTrust(HeuristicBaselineTracker.KeyGpu), callAlone.GetSignalTrust(HeuristicBaselineTracker.KeyGpu)),
            gamingAndCall.GetSignalTrust(HeuristicBaselineTracker.KeyGpu), 6);

        // Creating | WatchingVideo preserves Creating's high CPU/GPU-Compute trust AND WatchingVideo's display/sleep protection
        var creatingAlone = tracker.EvaluateMultitaskPolicy(ActivityFlags.Creating, T0, 25, 0.20, 5, 60, 2, 45);
        var videoAlone = tracker.EvaluateMultitaskPolicy(ActivityFlags.WatchingVideo, T0, 25, 0.20, 5, 60, 2, 45);
        var creatingAndVideo = tracker.EvaluateMultitaskPolicy(ActivityFlags.Creating | ActivityFlags.WatchingVideo, T0, 25, 0.20, 5, 60, 2, 45);

        Assert.Equal(creatingAlone.GetSignalTrust(HeuristicBaselineTracker.KeyCpu), creatingAndVideo.GetSignalTrust(HeuristicBaselineTracker.KeyCpu), 6);
        Assert.Equal(creatingAlone.GetSignalTrust(HeuristicAutoSleepEvaluator.KeyGpuComputeEncode), creatingAndVideo.GetSignalTrust(HeuristicAutoSleepEvaluator.KeyGpuComputeEncode), 6);
        Assert.Equal(videoAlone.DisplayPatienceMinutes, creatingAndVideo.DisplayPatienceMinutes, 6);
        Assert.Equal(videoAlone.SleepWaitMinutes, creatingAndVideo.SleepWaitMinutes, 6);

        // Fractional 1/k break attribution: recording a break with k=2 concurrent flags splits 0.5 into each 1D bucket (zero pair buckets)
        tracker.RecordAway(
            new RecordedAway(T0, TimeSpan.FromMinutes(15), AwayContext.Normal, Activities: ActivityFlags.Creating | ActivityFlags.WatchingVideo),
            T0.AddMinutes(15));

        Assert.Equal(2, tracker.State.ActivityAwayHabits.Count);
        Assert.True(tracker.State.ActivityAwayHabits.ContainsKey("Creating"));
        Assert.True(tracker.State.ActivityAwayHabits.ContainsKey("WatchingVideo"));
        Assert.Equal(0.5, tracker.State.ActivityAwayHabits["Creating"].AwayCounts.Sum(), 6);
        Assert.Equal(0.5, tracker.State.ActivityAwayHabits["WatchingVideo"].AwayCounts.Sum(), 6);

        // Gaming alone distrusts GPU 3D menu load (0.15) and excludes gaming 3D load from unattended WorkP50
        Assert.Equal(0.15, gamingAlone.GetSignalTrust(HeuristicBaselineTracker.KeyGpu), 6);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);
        Step(eval, new HeuristicConfig(), T0, 90, 30, t => Snap(t, idleSeconds: 200, gpu: 85, gpu3D: 85, fullscreen: "somegame",
            game: new GameDetectionSnapshot(true, false, GameDetectionLayer.KnownGame, "somegame", "SomeGame", "Steam", true)));
        Assert.Equal(0.0, tracker.GetRecord(HeuristicBaselineTracker.KeyGpu).WorkSampleMinutes);
    }

    [Fact]
    public void DepartureTransition_CleanExitSuppressedDuringActiveCall_AndPhysicalExitsShortenWait()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative };

        // Scenario A: Closing a game while still in an active Discord Call -> stays MidTask (CleanExit suppressed!)
        var trackerA = new HeuristicBaselineTracker(null, T0);
        var evalA = new HeuristicAutoSleepEvaluator(trackerA);
        evalA.Reset(T0);
        var game = new GameDetectionSnapshot(true, false, GameDetectionLayer.KnownGame, "apex", "Apex", "EA", true);

        // Gaming | Call active while user was recently active
        var t = Step(evalA, cfg, T0, 40, 20, t => Snap(t, idleSeconds: 5, fullscreen: "apex", game: game, mics: ["Discord"]));
        Assert.Equal(ActivityFlags.Gaming | ActivityFlags.Call, evalA.ActiveActivities);

        // User closes the game and goes idle, but Discord Call remains active!
        t = Step(evalA, cfg, t, 180, 30, tNow => Snap(tNow, idleSeconds: (tNow - t).TotalSeconds + 20, fullscreen: null, game: null, mics: ["Discord"]));
        Assert.Equal(DepartureTransitionKind.MidTask, evalA.ActiveDepartureTransition);

        // Scenario B: Closing a game with NO other interactive flag -> tags CleanExit and predicts shorter wait than MidTask
        var trackerB = new HeuristicBaselineTracker(null, T0);
        var evalB = new HeuristicAutoSleepEvaluator(trackerB);
        evalB.Reset(T0);
        t = Step(evalB, cfg, T0, 40, 20, tNow => Snap(tNow, idleSeconds: 5, fullscreen: "apex", game: game));
        var tIdleStart = t;
        var resClean = evalB.Evaluate(cfg, Snap(tIdleStart.AddSeconds(130), idleSeconds: 130, fullscreen: null, game: null), tIdleStart.AddSeconds(130));
        Assert.Equal(DepartureTransitionKind.CleanExit, resClean.DepartureTransition);

        // Compare CleanExit vs MidTask predicted wait for identical away state
        var trackerMid = new HeuristicBaselineTracker(null, T0);
        var evalMid = new HeuristicAutoSleepEvaluator(trackerMid);
        evalMid.Reset(T0);
        var resMid = evalMid.Evaluate(cfg, Snap(T0.AddSeconds(130), idleSeconds: 130), T0.AddSeconds(130));
        Assert.Equal(DepartureTransitionKind.MidTask, resMid.DepartureTransition);
        Assert.True(resClean.QuietTarget < resMid.QuietTarget, $"Expected CleanExit ({resClean.QuietTarget}) < MidTask ({resMid.QuietTarget})");

        // Scenario C: Unconditional AC unplug while idle + Bluetooth headset disconnect while idle -> CleanExit
        var trackerC = new HeuristicBaselineTracker(null, T0);
        var evalC = new HeuristicAutoSleepEvaluator(trackerC);
        evalC.Reset(T0);
        evalC.Evaluate(cfg, Snap(T0.AddSeconds(10), idleSeconds: 10, hasBattery: true, isOnBattery: false, isBluetoothConnected: true), T0.AddSeconds(10));
        var resUnplug = evalC.Evaluate(cfg, Snap(T0.AddSeconds(130), idleSeconds: 130, hasBattery: true, isOnBattery: true, isBluetoothConnected: false), T0.AddSeconds(130));
        Assert.Equal(DepartureTransitionKind.CleanExit, resUnplug.DepartureTransition);
    }

    [Fact]
    public void HumanPresenceSensor_PresentOrEngagedVetoesDisplayOff_AndSustainedNotPresentTagsCleanExit()
    {
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Responsive, // 5m sleep / 3m display off
            TurnOffDisplaysBeforeSleep = true
        };

        // 1) Present/Engaged acts as a hard display-off veto even well past displayTarget (hands-free reading)
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        var present = new HumanPresenceSnapshot(true, HumanPresenceState.Engaged, T0);
        var resReading = eval.Evaluate(cfg, Snap(T0.AddMinutes(10), idleSeconds: 600, humanPresence: present), T0.AddMinutes(10));
        Assert.Equal(HeuristicPhase.ActiveUse, resReading.Phase);
        Assert.False(resReading.ShouldTurnOffDisplays);
        Assert.Contains("human presence sensor", resReading.HoldOrQuietReason, StringComparison.OrdinalIgnoreCase);

        // 2) Brief NotPresent (< 45s) does NOT trigger CleanExit
        var evalAbsent = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        evalAbsent.Reset(T0);
        var notPresentAt = T0.AddSeconds(90);
        var resBrief = evalAbsent.Evaluate(
            cfg,
            Snap(notPresentAt.AddSeconds(30), idleSeconds: 120, humanPresence: new HumanPresenceSnapshot(true, HumanPresenceState.NotPresent, notPresentAt)),
            notPresentAt.AddSeconds(30));
        Assert.Equal(DepartureTransitionKind.MidTask, resBrief.DepartureTransition);

        // 3) Sustained NotPresent (>= 50s) triggers CleanExit departure cue
        var resSustained = evalAbsent.Evaluate(
            cfg,
            Snap(notPresentAt.AddSeconds(55), idleSeconds: 145, humanPresence: new HumanPresenceSnapshot(true, HumanPresenceState.NotPresent, notPresentAt)),
            notPresentAt.AddSeconds(55));
        Assert.Equal(DepartureTransitionKind.CleanExit, resSustained.DepartureTransition);

        // 4) Unavailable HPD hardware no-ops cleanly with zero impact
        var evalUnavail = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        evalUnavail.Reset(T0);
        var resUnavail = evalUnavail.Evaluate(
            cfg,
            Snap(T0.AddMinutes(3.5), idleSeconds: 210, humanPresence: HumanPresenceSnapshot.Unavailable),
            T0.AddMinutes(3.5));
        Assert.Equal(HeuristicPhase.QuietObservation, resUnavail.Phase);
        Assert.Equal(DepartureTransitionKind.MidTask, resUnavail.DepartureTransition);
    }

    [Fact]
    public void DepartureTransitionModifier_LongCleanExitPullsDownTowardHalf_ShortCleanExitPullsTowardOne()
    {
        // Long CleanExit breaks (120m) vs short MidTask breaks (15m) -> smaller multiplier toward 0.50 (sleep sooner)
        var longCleanTracker = new HeuristicBaselineTracker(null, T0);
        for (var i = 0; i < 12; i++)
        {
            longCleanTracker.RecordAway(
                new RecordedAway(T0.AddMinutes(i), TimeSpan.FromMinutes(120), AwayContext.Normal, DepartureTransition: DepartureTransitionKind.CleanExit),
                T0.AddHours(3));
            longCleanTracker.RecordAway(
                new RecordedAway(T0.AddMinutes(i), TimeSpan.FromMinutes(15), AwayContext.Normal, DepartureTransition: DepartureTransitionKind.MidTask),
                T0.AddHours(3));
        }
        var longCleanMod = longCleanTracker.GetDepartureTransitionModifier(DepartureTransitionKind.CleanExit, T0.AddHours(3));

        // Short CleanExit breaks (5m) vs long MidTask breaks (30m) -> multiplier moves up toward 1.00 (do not rush sleep)
        var shortCleanTracker = new HeuristicBaselineTracker(null, T0);
        for (var i = 0; i < 12; i++)
        {
            shortCleanTracker.RecordAway(
                new RecordedAway(T0.AddMinutes(i), TimeSpan.FromMinutes(5), AwayContext.Normal, DepartureTransition: DepartureTransitionKind.CleanExit),
                T0.AddHours(3));
            shortCleanTracker.RecordAway(
                new RecordedAway(T0.AddMinutes(i), TimeSpan.FromMinutes(30), AwayContext.Normal, DepartureTransition: DepartureTransitionKind.MidTask),
                T0.AddHours(3));
        }
        var shortCleanMod = shortCleanTracker.GetDepartureTransitionModifier(DepartureTransitionKind.CleanExit, T0.AddHours(3));

        Assert.True(longCleanMod < 0.65, $"Expected long CleanExit modifier < 0.65, got {longCleanMod}");
        Assert.True(shortCleanMod > 0.80, $"Expected short CleanExit modifier > 0.80, got {shortCleanMod}");
        Assert.True(longCleanMod < shortCleanMod);
    }

    [Fact]
    public void CleanExit_NeverDoubleDiscountsActivityFloor_ByDepMultSquared()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative }; // 15m base, breakMax = 37.5m
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        // Ramp WatchingVideo active via 30s ticks while recently active, then trigger CleanExit via AC unplug while idle
        var gsmtcVideo = new MediaTransportSnapshot(true, MediaTransportPlaybackStatus.Playing, MediaTransportType.Video, "vlc");
        var t = Step(eval, cfg, T0, 40, 20, now => Snap(now, idleSeconds: 5, foreground: "vlc", gpuVideoDecode: 15, audio: ["vlc"], gsmtc: gsmtcVideo, hasBattery: true, isOnBattery: false));
        Assert.True((eval.ActiveActivities & ActivityFlags.WatchingVideo) != 0);

        // Unplug AC while idle and keep WatchingVideo active (note: display/sleep still bounded by 1x depMult = 0.65 * 25 = 16.25m, NOT 25 * 0.65^2 = 10.56m)
        var res = eval.Evaluate(
            cfg,
            Snap(t.AddSeconds(20), idleSeconds: 20, foreground: "vlc", gpuVideoDecode: 15, audio: ["vlc"], gsmtc: gsmtcVideo, hasBattery: true, isOnBattery: true),
            t.AddSeconds(20));

        Assert.Equal(DepartureTransitionKind.CleanExit, res.DepartureTransition);
        var expectedSingleDiscount = ActivityPriors.Get(ActivityFlags.WatchingVideo).DefaultSleepWaitMinutes * ActivityPriors.CleanExitPriorWaitMultiplier; // 16.25m
        Assert.InRange(res.QuietTarget.TotalMinutes, expectedSingleDiscount - 0.1, expectedSingleDiscount + 0.1);
    }

    [Fact]
    public void ReadOnlyEmpiricalBayesQueries_NeverMutateStateOrTimestamps()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var recordedAt = T0.AddHours(2);
        tracker.RecordAway(
            new RecordedAway(T0, TimeSpan.FromMinutes(25), AwayContext.Normal, App: "blender", Activities: ActivityFlags.Creating, DepartureTransition: DepartureTransitionKind.CleanExit),
            recordedAt);

        var actRec = tracker.State.ActivityAwayHabits["Creating"];
        var depRec = tracker.State.DepartureTransitionAwayHabits["CleanExit"];
        var appRec = tracker.State.AppHabits["blender"];
        var actCountsBefore = actRec.AwayCounts.ToArray();
        var depCountsBefore = depRec.AwayCounts.ToArray();
        var appCountsBefore = appRec.AwayCounts.ToArray();

        // Query at BOTH an earlier timestamp (ongoing absence start) and a much later timestamp
        _ = tracker.EvaluateMultitaskPolicy(ActivityFlags.Creating, T0, 25, 0.2, 5, 60, 2, 45, app: "blender", departureTransition: DepartureTransitionKind.CleanExit);
        _ = tracker.EvaluateMultitaskPolicy(ActivityFlags.Creating, recordedAt.AddDays(10), 25, 0.2, 5, 60, 2, 45, app: "blender", departureTransition: DepartureTransitionKind.CleanExit);
        _ = tracker.GetDepartureTransitionModifier(DepartureTransitionKind.CleanExit, T0);
        _ = tracker.GetDepartureTransitionModifier(DepartureTransitionKind.CleanExit, recordedAt.AddDays(10));

        Assert.Equal(recordedAt, actRec.LastUpdatedUtc);
        Assert.Equal(recordedAt, depRec.LastUpdatedUtc);
        Assert.Equal(recordedAt, appRec.LastUpdatedUtc);
        Assert.Equal(actCountsBefore, actRec.AwayCounts);
        Assert.Equal(depCountsBefore, depRec.AwayCounts);
        Assert.Equal(appCountsBefore, appRec.AwayCounts);
    }

    [Fact]
    public void HumanPresenceSensor_HandsFreeReading_NeverLogsFakeAbsence()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        var present = new HumanPresenceSnapshot(true, HumanPresenceState.Engaged, T0);
        // Sit reading hands-free for 12 minutes without touching mouse/keyboard
        var t = Step(eval, cfg, T0, 12 * 60, 30, now => Snap(now, idleSeconds: (now - T0).TotalSeconds, humanPresence: present));
        Assert.Null(tracker.State.PendingAway);

        // User moves mouse after reading: no fake absence was recorded!
        eval.Evaluate(cfg, Snap(t.AddSeconds(10), idleSeconds: 1, humanPresence: present), t.AddSeconds(10));
        Assert.Null(tracker.State.PendingAway);
        Assert.Empty(tracker.State.ActivityAwayHabits);
    }

    [Fact]
    public void AppActivityUndo_IsStickyAcrossTicksAndSqliteReload()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig();
        eval.Reset(T0);

        var t = Step(eval, cfg, T0, 16 * 60, 30, now => Snap(now, idleSeconds: 5, foreground: "blender", topGpu: "blender", gpu: 55, gpuCompute: 55));
        Assert.True(tracker.IsLearnedCreativeApp("blender"));

        var lesson = Assert.Single(tracker.GetLearnedAdjustments(), a => a.Kind == LearnedAdjustmentKind.AppActivity && a.Subject == "blender");
        tracker.UndoLearnedAdjustment(lesson.Id, t);
        Assert.False(tracker.IsLearnedCreativeApp("blender"));

        // Persist and reload from SQLite
        configStore.SaveHeuristicBaseline(tracker.State, t);
        var reloaded = new HeuristicBaselineTracker(configStore.LoadHeuristicBaseline(), t.AddMinutes(1));
        var evalReloaded = new HeuristicAutoSleepEvaluator(reloaded);
        evalReloaded.Reset(t.AddMinutes(1));

        // 20 more minutes of blender must NOT re-recognize or re-emit a LearnedAdjustment
        Step(evalReloaded, cfg, t.AddMinutes(1), 20 * 60, 30, now => Snap(now, idleSeconds: 5, foreground: "blender", topGpu: "blender", gpu: 55, gpuCompute: 55));
        Assert.False(reloaded.IsLearnedCreativeApp("blender"));
        Assert.DoesNotContain(reloaded.GetLearnedAdjustments(), a => a.Kind == LearnedAdjustmentKind.AppActivity && a.Subject == "blender");
    }

    [Fact]
    public void ClockJump_DoesNotSnap30sHysteresisOrHumanNotPresentTimer()
    {
        var cfg = new HeuristicConfig();
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        // Single huge 3600s clock jump while Gaming + NotPresent (without StateChangedUtc) must NOT snap 30s/50s timers immediately
        var res = eval.Evaluate(
            cfg,
            Snap(T0.AddHours(1), idleSeconds: 180, fullscreen: "game",
                game: new GameDetectionSnapshot(true, false, GameDetectionLayer.KnownGame, "game", "Game", "Known", true),
                humanPresence: new HumanPresenceSnapshot(true, HumanPresenceState.NotPresent, StateChangedUtc: null)),
            T0.AddHours(1));

        Assert.Equal(ActivityFlags.Normal, res.ActiveActivities);
        Assert.Equal(DepartureTransitionKind.MidTask, res.DepartureTransition);
    }

    [Fact]
    public void CleanExit_DoesNotBleedAfterSustainedActiveInputOrDuringCallDrop()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative };
        var game = new GameDetectionSnapshot(true, false, GameDetectionLayer.KnownGame, "apex", "Apex", "EA", true);

        // A) Close game -> actively work in editor (idle < 15s for 15s) -> step away mid-task => stays MidTask
        var evalA = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        evalA.Reset(T0);
        var t = Step(evalA, cfg, T0, 40, 20, now => Snap(now, idleSeconds: 5, fullscreen: "apex", game: game));
        // Close game and work actively for 15s (two 8s ticks)
        t = Step(evalA, cfg, t, 16, 8, now => Snap(now, idleSeconds: 2, foreground: "notepad"));
        var resMid = evalA.Evaluate(cfg, Snap(t.AddSeconds(130), idleSeconds: 130, foreground: "notepad"), t.AddSeconds(130));
        Assert.Equal(DepartureTransitionKind.MidTask, resMid.DepartureTransition);

        // B) Close game while Discord Call is active -> 90s later Call drops briefly -> must NOT retroactively flip to CleanExit
        var evalB = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        evalB.Reset(T0);
        t = Step(evalB, cfg, T0, 40, 20, now => Snap(now, idleSeconds: 5, fullscreen: "apex", game: game, mics: ["Discord"]));
        t = Step(evalB, cfg, t, 90, 30, now => Snap(now, idleSeconds: (now - t).TotalSeconds + 20, fullscreen: null, game: null, mics: ["Discord"]));
        var resAfterCallDrop = evalB.Evaluate(cfg, Snap(t.AddSeconds(30), idleSeconds: 140, fullscreen: null, game: null, mics: []), t.AddSeconds(30));
        Assert.Equal(DepartureTransitionKind.MidTask, resAfterCallDrop.DepartureTransition);
    }

    [Fact]
    public void EnsureRoutinesNormalized_HandlesNullDictionaryEntries_AndNormalizesAumidAndStreamingHosts()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        tracker.State.ActivityAwayHabits["Gaming"] = null!;
        tracker.State.DepartureTransitionAwayHabits["CleanExit"] = null!;
        tracker.State.EnsureRoutinesNormalized(force: true);

        Assert.False(tracker.State.ActivityAwayHabits.ContainsKey("Gaming"));
        Assert.False(tracker.State.DepartureTransitionAwayHabits.ContainsKey("CleanExit"));

        // Queries after null stripping must succeed cleanly
        var mod = tracker.GetDepartureTransitionModifier(DepartureTransitionKind.CleanExit, T0);
        Assert.Equal(ActivityPriors.CleanExitPriorWaitMultiplier, mod, 6);
        var est = tracker.EstimateSingleActivityPolicy(ActivityFlags.Gaming, T0, 25, 0.2, 5, 60, 2, 45);
        Assert.Equal(0.0, est.LocalActivityObservations);

        // AUMID and streaming-host display name normalization
        Assert.Equal("microsoft.zunevideo", HeuristicBaselineTracker.NormalizeGsmtcAppKey("Microsoft.ZuneVideo_8wekyb3d8bbwe!Microsoft.ZuneVideo"));
        Assert.Equal("remoting_host", StreamingHostDetector.ResolveProcessNameOrInput("Chrome Remote Desktop"));

        // Stale low-minute entries are pruned cleanly
        tracker.State.LearnedAppKinds["transient_tool"] = new LearnedAppKindRecord
        {
            CreativeMinutes = 1.0,
            LastSeenUtc = T0.AddDays(-20)
        };
        var pruned = tracker.PruneStaleAppKinds(T0);
        Assert.Equal(1, pruned);
        Assert.False(tracker.State.LearnedAppKinds.ContainsKey("transient_tool"));
    }

    [Fact]
    public void ChangeLog_WithUnknownFutureEnumValue_LoadsWithoutCrashing()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wakeguard-enum-test-{Guid.NewGuid():N}.db");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();

            using (var conn = db.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO change_log (
                        timestamp_utc, action_type, target_description, succeeded, initiator
                    ) VALUES (
                        @ts, 'FutureActionNotYetKnown', 'Forward-compat test entry', 1, 'FutureInitiator'
                    );
                    """;
                cmd.Parameters.AddWithValue("@ts", T0.ToString("O"));
                cmd.ExecuteNonQuery();
            }

            var store = new WakeGuardStore(db);
            var entries = store.GetChangeLog(10);

            var entry = Assert.Single(entries);
            Assert.Equal(ChangeActionType.SettingChanged, entry.ActionType);
            Assert.Equal(ChangeInitiator.System, entry.Initiator);
            Assert.Equal("Forward-compat test entry", entry.TargetDescription);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(dbPath + suffix); } catch { }
            }
        }
    }
}
