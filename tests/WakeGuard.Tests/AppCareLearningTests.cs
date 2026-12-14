using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class AppCareLearningTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 4, 14, 0, 0, TimeSpan.Zero);

    private static SystemTelemetrySnapshot Snap(TimeSpan inputIdle, double cpu = 1.5, string? topCpu = null, IReadOnlyList<ExternalRequestInfo>? reqs = null, double net = 8.0, string? topIo = null)
    {
        var r = reqs ?? [];
        return new SystemTelemetrySnapshot(
            SampledUtc: T0, CpuUsagePercent: cpu, TotalNetworkKBps: net, AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: false, IsOnBattery: false, BatteryPercent: 80, RunningProcessNames: new HashSet<string>(),
            RawLastInputIdle: inputIdle, KeyboardIdle: inputIdle, MouseIdle: inputIdle, ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false, CursorX: 0, CursorY: 0, LastCursorDeltaPx: 0, LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: [], MaxAudioPeakLevel: 0, IsFullscreenAppActive: false, FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications", HasActiveExternalBlockingRequests: r.Count > 0,
            ActiveExternalRequestCallers: r.Select(x => x.CallerName).ToList(), ActivePowerPlanGuid: null, ActivePowerPlanName: "Balanced",
            GpuUsagePercent: 1.0, IsGpuTelemetryAvailable: true, DiskIoMBps: 0.2, IsDiskTelemetryAvailable: true,
            ExternalRequests: r, TopCpuProcessName: topCpu, TopNetworkProcessName: topIo, TopNetworkKBps: topIo is null ? 0 : net);
    }

    [Theory]
    [InlineData(@"C:\Program Files\HandBrake\HandBrake.exe", "handbrake")]
    [InlineData("process:Steam.exe", "steam")]
    [InlineData("OneDrive", "onedrive")]
    public void AppKey_Normalizes(string raw, string expected) =>
        Assert.Equal(expected, HeuristicBaselineTracker.AppKey(raw));

    [Fact]
    public void Verdicts_NeedRepeatedEvidence_AndOneObjectionOutweighsTwoQuietSleeps()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        t.RecordAppFeedback(["handbrake"], cared: true, T0);
        Assert.Equal(AppCareVerdict.Unknown, t.GetAppCare("HandBrake.exe"));
        t.RecordAppFeedback(["handbrake"], cared: true, T0.AddHours(1));
        Assert.Equal(AppCareVerdict.Protected, t.GetAppCare("HandBrake.exe"));

        for (var i = 0; i < 5; i++) t.RecordAppFeedback(["onedrive"], cared: false, T0.AddHours(i));
        Assert.Equal(AppCareVerdict.Unknown, t.GetAppCare("onedrive"));
        t.RecordAppFeedback(["onedrive"], cared: false, T0.AddHours(6));
        Assert.Equal(AppCareVerdict.Background, t.GetAppCare("onedrive"));

        t.RecordAppFeedback(["onedrive"], cared: true, T0.AddHours(7));
        Assert.NotEqual(AppCareVerdict.Background, t.GetAppCare("onedrive"));
    }

    [Fact]
    public void ComingBackRightAfterASleepWhileAnAppWorked_TeachesThatYouCare_ThenItHoldsAwake()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var now = T0;
        eval.Reset(now);

        for (var round = 0; round < 2; round++)
        {
            // HandBrake is the top CPU process while you're away; then Heuristic sleeps and you're back within minutes
            eval.Evaluate(cfg, Snap(TimeSpan.FromMinutes(20), cpu: 30, topCpu: "HandBrake"), now);
            eval.NoteSleepExecuted(now);
            var resumed = now.AddMinutes(2);
            eval.Reset(resumed);
            eval.BeginPostWakeObservation(new LastWakeInfo(resumed, "HID Keyboard Device", "", "EventLog"), resumed, cfg);
            eval.Evaluate(cfg, Snap(TimeSpan.FromSeconds(2)), resumed.AddSeconds(40));
            now = resumed.AddHours(3);
            eval.Reset(now);
        }

        Assert.Equal(AppCareVerdict.Protected, eval.Tracker.GetAppCare("HandBrake"));

        // Now even moderate HandBrake work counts as work worth holding for
        HeuristicEvaluationResult? last = null;
        for (var s = 0; s < 90; s++) last = eval.Evaluate(cfg, Snap(TimeSpan.FromMinutes(20), cpu: 12, topCpu: "HandBrake"), now.AddSeconds(s));
        Assert.True(last!.CompositeWorkScore >= last.HoldThreshold, $"score {last.CompositeWorkScore} vs hold {last.HoldThreshold}");
    }

    [Fact]
    public void ADownloadThatUsesLittleCpu_IsAttributedToItsApp_AndLearned()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var now = T0;
        eval.Reset(now);

        for (var round = 0; round < 2; round++)
        {
            // qBittorrent moving data (low CPU) while you're away; Heuristic sleeps, you're back within minutes
            for (var s = 0; s < 20; s++) eval.Evaluate(cfg, Snap(TimeSpan.FromMinutes(20), net: 2500, topIo: "qbittorrent"), now.AddSeconds(s));
            eval.NoteSleepExecuted(now.AddSeconds(20));
            var resumed = now.AddMinutes(2);
            eval.Reset(resumed);
            eval.BeginPostWakeObservation(new LastWakeInfo(resumed, "HID Keyboard Device", "", "EventLog"), resumed, cfg);
            eval.Evaluate(cfg, Snap(TimeSpan.FromSeconds(2)), resumed.AddSeconds(40));
            now = resumed.AddHours(3);
            eval.Reset(now);
        }

        Assert.Equal(AppCareVerdict.Protected, eval.Tracker.GetAppCare("qbittorrent"));
        HeuristicEvaluationResult? last = null;
        for (var s = 0; s < 90; s++) last = eval.Evaluate(cfg, Snap(TimeSpan.FromMinutes(20), net: 100, topIo: "qbittorrent"), now.AddSeconds(s));
        Assert.True(last!.CompositeWorkScore >= last.HoldThreshold, $"score {last.CompositeWorkScore} vs hold {last.HoldThreshold}");

        // Without what was learned, the same trickle doesn't count as work
        var fresh = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        fresh.Reset(now);
        HeuristicEvaluationResult? baseline = null;
        for (var s = 0; s < 90; s++) baseline = fresh.Evaluate(cfg, Snap(TimeSpan.FromMinutes(20), net: 100, topIo: "qbittorrent"), now.AddSeconds(s));
        Assert.True(baseline!.CompositeWorkScore < baseline.HoldThreshold, $"unlearned score {baseline.CompositeWorkScore}");
    }

    [Fact]
    public void ABackgroundDiskApp_SwitchesOffOnlyTheDiskSignal_NotADownloadByAnotherApp()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var tracker = new HeuristicBaselineTracker(null, T0);
        for (var i = 0; i < 20; i++)
        {
            tracker.RecordAppFeedback(["MsMpEng"], cared: false, T0.AddMinutes(i));
        }
        Assert.Equal(AppCareVerdict.Background, tracker.GetAppCare("MsMpEng"));
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        // Away for 20 min: Defender scanning the disk (learned background noise) while qBittorrent downloads
        HeuristicEvaluationResult? last = null;
        for (var s = 0; s <= 7 * 60; s += 5)
        {
            var snap = Snap(TimeSpan.FromMinutes(20), net: 2500, topIo: "qbittorrent") with
            {
                DiskIoMBps = 40,
                TopDiskProcessName = "MsMpEng",
                TopDiskKBps = 40_000,
            };
            last = eval.Evaluate(cfg, snap, T0.AddSeconds(s));
        }

        var disk = last!.Signals.Single(x => x.SignalKey == HeuristicBaselineTracker.KeyDiskIo);
        var network = last.Signals.Single(x => x.SignalKey == HeuristicBaselineTracker.KeyNetworkDown);
        Assert.Equal(0, disk.EffectiveContribution);
        Assert.Contains("MsMpEng", disk.ReasonText);
        Assert.True(network.ActivityScore > 0, $"network was switched off: {network.ReasonText}");
        Assert.DoesNotContain("MsMpEng", network.ReasonText);
    }

    [Fact]
    public void SleepsNobodyObjectedTo_TeachThatAnAppIsBackgroundNoise()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var now = T0;
        eval.Reset(now);
        var onedrive = new ExternalRequestInfo("OneDrive.exe", PowerRequestTypeFlags.System, false);

        for (var night = 0; night < 6; night++)
        {
            eval.Evaluate(cfg, Snap(TimeSpan.FromMinutes(40), reqs: [onedrive]), now);
            eval.NoteSleepExecuted(now);
            var resumed = now.AddHours(8);
            eval.Reset(resumed);
            eval.BeginPostWakeObservation(new LastWakeInfo(resumed, "HID Keyboard Device", "", "EventLog"), resumed, cfg);
            now = resumed.AddHours(16);
            eval.Reset(now);
        }

        Assert.Equal(AppCareVerdict.Background, eval.Tracker.GetAppCare("onedrive"));
        Assert.Contains("onedrive", eval.Tracker.FormatLearnedHabitsReport(), StringComparison.Ordinal);
    }

    [Fact]
    public void AlwaysAllowed_AppsAreNeverLearnedAbout()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        eval.MarkAlwaysAllowed("handbrake");
        eval.Evaluate(cfg, Snap(TimeSpan.FromMinutes(20), cpu: 30, topCpu: "HandBrake"), T0);
        eval.RecordUserCancelOrDelay(TimeSpan.FromMinutes(5), T0.AddSeconds(1));
        eval.RecordUserCancelOrDelay(TimeSpan.FromMinutes(5), T0.AddSeconds(2));
        Assert.Equal(AppCareVerdict.Unknown, eval.Tracker.GetAppCare("handbrake"));
    }
}
