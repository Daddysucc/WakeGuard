using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class Stage3PlainEnglishExplainabilityTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 28, 19, 0, 0, TimeSpan.Zero);

    private static readonly string[] ForbiddenMainSurfaceJargon =
    [
        "E[R]",
        "WorkP50",
        "LocalEpisodes",
        "prior n0=",
        "p_trust",
        "ES_CONTINUOUS",
        "ES_SYSTEM_REQUIRED",
        "lambda=",
        "alpha=",
        "beta=",
        "MAD="
    ];

    private static SystemTelemetrySnapshot MakeSnap(
        DateTimeOffset nowUtc,
        TimeSpan idle,
        double cpu = 2.0,
        double gpu = 1.0,
        double gpuEncode = 0.0,
        double disk = 0.2,
        double netDown = 5.0,
        string? foreground = "vivaldi.exe",
        string? topCpu = null,
        string? topGpu = null,
        IReadOnlyList<string>? audio = null,
        IReadOnlyList<ExternalRequestInfo>? requests = null,
        GameDetectionSnapshot? game = null,
        bool isLocked = false,
        bool onBattery = false,
        int batteryPercent = 90,
        bool isLidClosed = false,
        double? thermalC = null,
        string? notificationState = "AcceptsNotifications",
        IReadOnlyDictionary<string, RequestOwnerActivity>? ownerActivity = null) =>
        new(
            SampledUtc: nowUtc,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: netDown,
            AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: onBattery || isLidClosed,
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
            MaxAudioPeakLevel: (audio?.Count ?? 0) > 0 ? 0.35 : 0.0,
            IsFullscreenAppActive: false,
            FullscreenAppName: null,
            UserNotificationStateText: notificationState ?? "AcceptsNotifications",
            HasActiveExternalBlockingRequests: (requests?.Count ?? 0) > 0,
            ActiveExternalRequestCallers: requests?.Select(r => r.CallerName).ToList() ?? [],
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: requests ?? [],
            ForegroundAppName: foreground,
            TopCpuProcessName: topCpu,
            TopGpuProcessName: topGpu,
            GpuVideoEncodePercent: gpuEncode,
            IsSessionLocked: isLocked,
            GameDetection: game,
            IsLidClosed: isLidClosed,
            ThermalCelsius: thermalC,
            RequestOwnerActivity: ownerActivity);

    private static void AssertJargonFree(HeuristicEvaluationResult res, string scenario)
    {
        Assert.NotNull(res.Narrative);
        Assert.NotNull(res.WaitReceipt);
        Assert.False(string.IsNullOrWhiteSpace(res.Narrative!.YourActivity), $"{scenario}: YourActivity empty");
        Assert.False(string.IsNullOrWhiteSpace(res.Narrative.BackgroundActivity), $"{scenario}: BackgroundActivity empty");
        Assert.False(string.IsNullOrWhiteSpace(res.Narrative.YourRoutine), $"{scenario}: YourRoutine empty");
        Assert.NotEmpty(res.WaitReceipt!.Factors);
        Assert.False(string.IsNullOrWhiteSpace(res.WaitReceipt.ResultingPlanText), $"{scenario}: ResultingPlanText empty");

        var allText = string.Join(" | ",
            res.Narrative.YourActivity,
            res.Narrative.BackgroundActivity,
            res.Narrative.YourRoutine,
            res.RoutineWindowNote ?? string.Empty,
            res.PowerPlanConflictNote ?? string.Empty,
            res.WaitReceipt.ResultingPlanText,
            string.Join(" | ", res.WaitReceipt.Factors.Select(f => $"{f.Label} {f.ValueText} {f.PlainReason}")));

        foreach (var bad in ForbiddenMainSurfaceJargon)
        {
            Assert.DoesNotContain(bad, allText, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void AllEvaluationBranches_EmitNonEmptyJargonFreeNarrativeAndReceipt()
    {
        var cfg = new HeuristicConfig();

        // 1. Active desktop use
        {
            var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
            var r = eval.Evaluate(cfg, MakeSnap(T0, TimeSpan.FromSeconds(5), foreground: "vivaldi.exe"), T0);
            Assert.Equal(HeuristicPhase.ActiveUse, r.Phase);
            AssertJargonFree(r, "ActiveUse");
        }

        // 2. Active game
        {
            var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
            var game = new GameDetectionSnapshot(true, false, GameDetectionLayer.KnownGame, "wow.exe", "World of Warcraft", "Known game", true);
            var r = eval.Evaluate(cfg, MakeSnap(T0, TimeSpan.FromSeconds(10), foreground: "wow.exe", gpu: 68, game: game), T0);
            Assert.Equal(HeuristicPhase.ActiveUse, r.Phase);
            AssertJargonFree(r, "ActiveGame");
            Assert.Contains("wow", r.Narrative!.YourActivity, StringComparison.OrdinalIgnoreCase);
        }

        // 3. Background work hold (video encode)
        {
            var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
            eval.Reset(T0);
            var snap = MakeSnap(T0.AddMinutes(5), TimeSpan.FromMinutes(10), cpu: 28, gpu: 74, gpuEncode: 65, topGpu: "HandBrake.exe", topCpu: "HandBrake.exe");
            var r = eval.Evaluate(cfg, snap, T0.AddMinutes(5));
            r = eval.Evaluate(cfg, snap with { SampledUtc = T0.AddMinutes(6), RawLastInputIdle = TimeSpan.FromMinutes(11), KeyboardIdle = TimeSpan.FromMinutes(11), MouseIdle = TimeSpan.FromMinutes(11) }, T0.AddMinutes(6));
            Assert.Equal(HeuristicPhase.BackgroundWork, r.Phase);
            AssertJargonFree(r, "BackgroundWork");
            Assert.Contains("HandBrake", r.Narrative!.BackgroundActivity, StringComparison.OrdinalIgnoreCase);
        }

        // 4. Burst bridge after work drops
        {
            var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
            eval.Reset(T0);
            var work = MakeSnap(T0, TimeSpan.FromMinutes(10), cpu: 30, gpu: 70, gpuEncode: 60, topGpu: "HandBrake.exe");
            eval.Evaluate(cfg, work, T0);
            eval.Evaluate(cfg, work with { SampledUtc = T0.AddSeconds(20) }, T0.AddSeconds(20));
            var drop = MakeSnap(T0.AddSeconds(35), TimeSpan.FromMinutes(11), cpu: 1.0, gpu: 0.5, gpuEncode: 0.0);
            var r = eval.Evaluate(cfg, drop, T0.AddSeconds(35));
            AssertJargonFree(r, "BurstBridge");
        }

        // 5. Quiet away window
        {
            var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
            eval.Reset(T0);
            var r = eval.Evaluate(cfg, MakeSnap(T0.AddMinutes(2), TimeSpan.FromMinutes(8), foreground: "vivaldi.exe"), T0.AddMinutes(2));
            Assert.Equal(HeuristicPhase.QuietObservation, r.Phase);
            AssertJargonFree(r, "QuietObservation");
            Assert.Contains("Vivaldi", r.Narrative!.YourActivity, StringComparison.OrdinalIgnoreCase);
        }

        // 6. Low battery override
        {
            var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
            eval.Reset(T0);
            var r = eval.Evaluate(cfg, MakeSnap(T0.AddMinutes(5), TimeSpan.FromMinutes(10), onBattery: true, batteryPercent: 8), T0.AddMinutes(5));
            Assert.True(r.IsLowBatterySafetyOverrideActive);
            AssertJargonFree(r, "LowBattery");
        }

        // 7. Hot-bag emergency hibernate
        {
            var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
            var hot = MakeSnap(T0, TimeSpan.FromMinutes(10), isLidClosed: true, thermalC: 88.0, onBattery: true, batteryPercent: 60);
            eval.Evaluate(cfg, hot, T0);
            var r = eval.Evaluate(cfg, hot with { SampledUtc = T0.AddSeconds(70) }, T0.AddSeconds(70));
            Assert.True(r.IsEmergencyHibernateActive);
            AssertJargonFree(r, "HotBagEmergency");
        }
    }

    [Fact]
    public void ActiveUse_MarksBothWakelocksAndScreenRowsUnjudged()
    {
        var reqs = new[]
        {
            new ExternalRequestInfo("Spotify.exe", PowerRequestTypeFlags.System, false, CallerType.Process, "process:spotify.exe"),
            new ExternalRequestInfo("mpv.exe", PowerRequestTypeFlags.Display, false, CallerType.Process, "process:mpv.exe")
        };

        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        var r = eval.Evaluate(new HeuristicConfig(), MakeSnap(T0.AddSeconds(5), TimeSpan.FromSeconds(2), requests: reqs), T0.AddSeconds(5));

        var wlRow = Assert.Single(r.Signals, s => s.SignalKey == "ExternalSystemReq");
        var screenRow = Assert.Single(r.Signals, s => s.SignalKey == HeuristicAutoSleepEvaluator.ContextRowPrefix + "Screen");

        Assert.True(wlRow.IsUnjudged);
        Assert.Equal(0.0, wlRow.ActivityScore);
        Assert.Equal(0.0, wlRow.ReliabilityWeight);
        Assert.True(screenRow.IsUnjudged);
        Assert.Equal(SignalReliabilityStatus.DownWeighted, screenRow.Status);
    }

    [Fact]
    public void PlainEnglishWakelockHelpers_CoverAllCallerClassesAndRequestTypes()
    {
        Assert.Equal("app", HeuristicBaselineTracker.DescribeWakelockCallerClassPlain(CallerType.Process, "handbrake.exe"));
        Assert.Equal("Windows service", HeuristicBaselineTracker.DescribeWakelockCallerClassPlain(CallerType.Service, "BITS"));
        Assert.Equal("audio driver", HeuristicBaselineTracker.DescribeWakelockCallerClassPlain(CallerType.Driver, "SteelSeries Sonar Virtual Audio Device"));
        Assert.Equal("network file-share driver", HeuristicBaselineTracker.DescribeWakelockCallerClassPlain(CallerType.Driver, "srvnet"));
        Assert.Equal("device driver", HeuristicBaselineTracker.DescribeWakelockCallerClassPlain(CallerType.Driver, "ACPI Bus Driver"));
        Assert.Equal("Windows kernel component", HeuristicBaselineTracker.DescribeWakelockCallerClassPlain(CallerType.Driver, "Legacy Kernel Caller"));

        Assert.Contains("running in the background", HeuristicBaselineTracker.DescribeWakelockRequestScopePlain(PowerRequestTypeFlags.AwayMode), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("background work", HeuristicBaselineTracker.DescribeWakelockRequestScopePlain(PowerRequestTypeFlags.Execution), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("screen only", HeuristicBaselineTracker.DescribeWakelockRequestScopePlain(PowerRequestTypeFlags.Display).Replace("only the screen", "screen only"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("screen", HeuristicBaselineTracker.DescribeWakelockRequestScopePlain(PowerRequestTypeFlags.ActiveLockScreen), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RecentLearningChanges_CapsAt45_UndoRemovesLinkedEvent_AndExportStripsFeed()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);

        for (var i = 0; i < 50; i++)
        {
            tracker.NoteLearningChange("Habit update", $"Change #{i}", $"Reason #{i}", T0.AddMinutes(i));
        }
        Assert.Equal(HeuristicBaselineTracker.MaxLearningChangeEvents, tracker.GetRecentLearningChanges().Count);
        Assert.Equal("Change #49", tracker.GetRecentLearningChanges()[0].Title);

        // Emit a reversible WakelockAutoIgnore event
        var req = new ExternalRequestInfo("SteelSeries Sonar", PowerRequestTypeFlags.System, false, CallerType.Driver, "driver:steelseries sonar");
        for (var i = 0; i < 5; i++)
        {
            tracker.RecordWakelockSilentOverrideClean(req, "driver:steelseries sonar", WakelockRequestScope.SystemSleep, T0.AddHours(i + 1));
        }
        var changes = tracker.GetRecentLearningChanges();
        var autoIgnore = Assert.Single(changes, c => !string.IsNullOrWhiteSpace(c.ReversibleAdjustmentId));
        Assert.Contains("ignoring", autoIgnore.Title, StringComparison.OrdinalIgnoreCase);

        // Export strips RecentLearningChanges
        var exportedJson = UserLearnedProfileStore.ExportToJson(tracker.State, T0.AddHours(6));
        Assert.DoesNotContain("Change #49", exportedJson, StringComparison.Ordinal);

        // Import preserves local RecentLearningChanges when supplied
        var imported = UserLearnedProfileStore.ImportFromJson(
            exportedJson,
            T0.AddHours(7),
            preserveLocalLearningChanges: tracker.State.RecentLearningChanges);
        Assert.Contains(imported.Baseline.RecentLearningChanges, c => c.Title == "Change #49");

        // Undo removes linked feed item and marks WakelockAutoIgnore sticky-suppressed
        var undone = tracker.UndoLearnedAdjustment(autoIgnore.ReversibleAdjustmentId!, T0.AddHours(8));
        Assert.NotEmpty(undone);
        Assert.DoesNotContain(tracker.GetRecentLearningChanges(), c => c.Id == autoIgnore.Id);
        var wp = tracker.GetWakelockPosterior(CallerType.Driver, "driver:steelseries sonar", WakelockRequestScope.SystemSleep);
        Assert.NotNull(wp);
        Assert.True(wp!.AutoIgnoreSuppressedByUndo);
    }

    [Fact]
    public void NormalizedLearnedTrust_AndActivityScalingMetadata_PreserveScoringMath()
    {
        var cfg = new HeuristicConfig();

        // 1. Healthy Disk I/O (nominal 0.75) shows LearnedTrust == 1.0 while scoring weight stays 0.75
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);
        var normalSnap = MakeSnap(T0.AddSeconds(10), TimeSpan.FromMinutes(10), cpu: 15.0, gpu: 5.0, disk: 3.0, netDown: 40.0);
        eval.Evaluate(cfg, normalSnap, T0.AddSeconds(10));
        var normalResult = eval.Evaluate(cfg, normalSnap with { SampledUtc = T0.AddSeconds(20) }, T0.AddSeconds(20));

        var normalCpu = Assert.Single(normalResult.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyCpu);
        var normalDisk = Assert.Single(normalResult.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyDiskIo);
        Assert.Equal(1.0, normalDisk.LearnedTrust!.Value, 4);
        Assert.Equal(0.75, normalDisk.NominalWeight, 4);
        Assert.Equal(0.75, normalDisk.RawReliabilityWeight, 4);
        Assert.Equal(0.75, normalDisk.ReliabilityWeight, 2);
        Assert.Equal(1.0, normalDisk.ActivityTrustMultiplier, 4);
        Assert.Equal(ActivityFlags.Normal, normalDisk.ScalingActivities);

        // 2. Negative feedback lowers normalized Disk I/O trust to 0.93 (not 0.75 * 0.93)
        var diskRec = tracker.GetRecord(HeuristicBaselineTracker.KeyDiskIo);
        diskRec.FeedbackMultiplier = 0.93;
        diskRec.LastFeedbackUtc = T0.AddSeconds(30);
        var negRes = eval.Evaluate(cfg, normalSnap with { SampledUtc = T0.AddSeconds(30) }, T0.AddSeconds(30));
        var negDisk = Assert.Single(negRes.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyDiskIo);
        Assert.Equal(0.93, negDisk.LearnedTrust!.Value, 3);
        Assert.Equal(Math.Round(0.75 * 0.93, 2), negDisk.ReliabilityWeight, 2);

        // 3. Positive feedback clamps LearnedTrust to 1.0
        diskRec.FeedbackMultiplier = 1.15;
        diskRec.LastFeedbackUtc = T0.AddSeconds(40);
        var posRes = eval.Evaluate(cfg, normalSnap with { SampledUtc = T0.AddSeconds(40) }, T0.AddSeconds(40));
        var posDisk = Assert.Single(posRes.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyDiskIo);
        Assert.Equal(1.0, posDisk.LearnedTrust!.Value, 4);

        // Reset feedback to 0.93 for activity-scaling comparison
        diskRec.FeedbackMultiplier = 0.93;
        diskRec.LastFeedbackUtc = T0.AddSeconds(40);

        // 4. ListeningAudio (past 30s hysteresis) leaves LearnedTrust unchanged while live scoring still scales down
        var tAudio = T0.AddMinutes(2);
        var baseSnap = MakeSnap(tAudio, TimeSpan.FromMinutes(10), cpu: 15.0, gpu: 5.0, disk: 3.0, netDown: 40.0);
        var audioSnap = baseSnap with { ActiveAudioPlaybackApps = ["firefox.exe"], MaxAudioPeakLevel = 0.35 };

        var normState = UserLearnedProfileStore.ExportToJson(tracker.State, tAudio);
        var normTracker = new HeuristicBaselineTracker(UserLearnedProfileStore.ImportFromJson(normState, tAudio).Baseline, tAudio);
        var normEval = new HeuristicAutoSleepEvaluator(normTracker);
        normEval.Reset(tAudio);
        normEval.Evaluate(cfg, baseSnap, tAudio);
        normEval.Evaluate(cfg, baseSnap with { SampledUtc = tAudio.AddSeconds(18) }, tAudio.AddSeconds(18));
        var normCmpRes = normEval.Evaluate(cfg, baseSnap with { SampledUtc = tAudio.AddSeconds(36) }, tAudio.AddSeconds(36));
        var normCmpCpu = Assert.Single(normCmpRes.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyCpu);

        var audioTracker = new HeuristicBaselineTracker(UserLearnedProfileStore.ImportFromJson(normState, tAudio).Baseline, tAudio);
        var audioEval = new HeuristicAutoSleepEvaluator(audioTracker);
        audioEval.Reset(tAudio);
        audioEval.Evaluate(cfg, audioSnap, tAudio);
        audioEval.Evaluate(cfg, audioSnap with { SampledUtc = tAudio.AddSeconds(18) }, tAudio.AddSeconds(18));
        var audioRes = audioEval.Evaluate(cfg, audioSnap with { SampledUtc = tAudio.AddSeconds(36) }, tAudio.AddSeconds(36));

        var audioCpu = Assert.Single(audioRes.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyCpu);
        var audioDisk = Assert.Single(audioRes.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyDiskIo);
        var audioNetDown = Assert.Single(audioRes.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyNetworkDown);

        Assert.Equal(normCmpCpu.LearnedTrust!.Value, audioCpu.LearnedTrust!.Value, 4);
        Assert.Equal(0.93, audioDisk.LearnedTrust!.Value, 3);
        Assert.Equal(0.90, audioCpu.ActivityTrustMultiplier, 4);
        Assert.Equal(0.95, audioDisk.ActivityTrustMultiplier, 4);
        Assert.Equal(0.75, audioNetDown.ActivityTrustMultiplier, 4);
        Assert.Equal(ActivityFlags.ListeningAudio, audioCpu.ScalingActivities);
        Assert.Equal(ActivityFlags.ListeningAudio, audioDisk.ScalingActivities);
        Assert.Equal(ActivityFlags.ListeningAudio, audioNetDown.ScalingActivities);
        Assert.Equal(0.90, audioCpu.ReliabilityWeight, 2);
        Assert.True(audioCpu.ActivityScore < normCmpCpu.ActivityScore);
        Assert.True(audioCpu.EffectiveContribution < normCmpCpu.EffectiveContribution);

        // 5. WatchingVideo (past 30s hysteresis) leaves LearnedTrust unchanged and sets WatchingVideo scaling flag
        var tVideo = T0.AddMinutes(5);
        var videoEval = new HeuristicAutoSleepEvaluator(tracker);
        videoEval.Reset(tVideo);
        var videoSnap = MakeSnap(tVideo, TimeSpan.FromMinutes(10), cpu: 15.0, gpu: 10.0, disk: 3.0, netDown: 40.0) with { GpuVideoDecodePercent = 25.0 };
        videoEval.Evaluate(cfg, videoSnap, tVideo);
        videoEval.Evaluate(cfg, videoSnap with { SampledUtc = tVideo.AddSeconds(18) }, tVideo.AddSeconds(18));
        var videoRes = videoEval.Evaluate(cfg, videoSnap with { SampledUtc = tVideo.AddSeconds(36) }, tVideo.AddSeconds(36));

        var videoCpu = Assert.Single(videoRes.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyCpu);
        Assert.Equal(normalCpu.LearnedTrust!.Value, videoCpu.LearnedTrust!.Value, 4);
        Assert.Equal(0.70, videoCpu.ActivityTrustMultiplier, 4);
        Assert.Equal(ActivityFlags.WatchingVideo, videoCpu.ScalingActivities);

        // 6. Technical Details includes raw decimal breakdown for learned signals
        var tech = SleepControlTechnicalDetailsFormatter.BuildHeuristicDetails(
            new SleepControlSettings { Heuristic = cfg },
            audioSnap,
            audioRes,
            tracker,
            "None",
            "None");
        Assert.Contains("Base=0.75/0.75", tech, StringComparison.Ordinal);
        Assert.Contains("Fb=×0.93", tech, StringComparison.Ordinal);
        Assert.Contains("Act=×0.95", tech, StringComparison.Ordinal);
    }
}
