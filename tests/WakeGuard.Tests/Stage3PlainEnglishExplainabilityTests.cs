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
}
