using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class MediaLeftPlayingTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 4, 14, 0, 0, TimeSpan.Zero);

    private static SystemTelemetrySnapshot Snap(double idleMinutes, IReadOnlyList<string>? audio = null, IReadOnlyList<string>? mic = null, double netKBps = 8.0)
    {
        var idle = TimeSpan.FromMinutes(idleMinutes);
        return new SystemTelemetrySnapshot(
            SampledUtc: T0, CpuUsagePercent: 1.5, TotalNetworkKBps: netKBps, AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: false, IsOnBattery: false, BatteryPercent: 80, RunningProcessNames: new HashSet<string>(),
            RawLastInputIdle: idle, KeyboardIdle: idle, MouseIdle: idle, ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false, CursorX: 0, CursorY: 0, LastCursorDeltaPx: 0, LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: audio ?? ["vlc"], MaxAudioPeakLevel: 0.3, IsFullscreenAppActive: false, FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications", HasActiveExternalBlockingRequests: false,
            ActiveExternalRequestCallers: [], ActivePowerPlanGuid: null, ActivePowerPlanName: "Balanced",
            GpuUsagePercent: 1.0, IsGpuTelemetryAvailable: true, DiskIoMBps: 0.2, IsDiskTelemetryAvailable: true,
            ExternalRequests: [], ActiveMicCaptureApps: mic ?? []);
    }

    private static (HeuristicAutoSleepEvaluator Eval, HeuristicBaselineTracker Tracker) New()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);
        return (eval, tracker);
    }

    [Fact]
    public void On_ByDefault_ButOnlyAfterFourHours_AndOffHoldsIndefinitely()
    {
        var cfg = new HeuristicConfig();
        Assert.True(cfg.EndMediaLeftPlaying);
        Assert.Equal(240, cfg.MediaLeftPlayingMinutes);

        var (eval, _) = New();
        Assert.Equal(HeuristicPhase.ActiveUse, eval.Evaluate(cfg, Snap(200), T0.AddMinutes(200)).Phase); // a long film
        var cut = eval.Evaluate(cfg, Snap(245, netKBps: 1500), T0.AddMinutes(245));
        Assert.NotEqual(HeuristicPhase.ActiveUse, cut.Phase);
        Assert.Contains("Media left playing", cut.GameStatusNote);

        var (offEval, _) = New();
        var off = new HeuristicConfig { EndMediaLeftPlaying = false };
        Assert.Equal(HeuristicPhase.ActiveUse, offEval.Evaluate(off, Snap(400), T0.AddMinutes(400)).Phase);
    }

    [Fact]
    public void OptIn_StopsHolding_AfterTheCutoff_ButNotBefore()
    {
        var (eval, _) = New();
        var cfg = new HeuristicConfig { EndMediaLeftPlaying = true, MediaLeftPlayingMinutes = 120 };

        Assert.Equal(HeuristicPhase.ActiveUse, eval.Evaluate(cfg, Snap(100), T0.AddMinutes(100)).Phase);

        var cut = eval.Evaluate(cfg, Snap(125, netKBps: 1500), T0.AddMinutes(125)); // streaming-sized traffic is the media itself
        Assert.NotEqual(HeuristicPhase.ActiveUse, cut.Phase);
        Assert.NotEqual(HeuristicPhase.BackgroundWork, cut.Phase);
        Assert.Contains("Media left playing", cut.GameStatusNote);
        Assert.Contains(cut.AdaptationEvents, e => e.Contains("Media left playing", StringComparison.Ordinal));
    }

    [Fact]
    public void ACall_StillHolds_PastTheCutoff()
    {
        var (eval, _) = New();
        var cfg = new HeuristicConfig { EndMediaLeftPlaying = true, MediaLeftPlayingMinutes = 60 };
        Assert.Equal(HeuristicPhase.ActiveUse, eval.Evaluate(cfg, Snap(90, mic: ["teams"]), T0.AddMinutes(90)).Phase);
    }

    [Fact]
    public void ObjectingToACutoff_ALongMovie_MakesItWaitLonger()
    {
        var (eval, tracker) = New();
        var cfg = new HeuristicConfig { EndMediaLeftPlaying = true, MediaLeftPlayingMinutes = 120 };
        Assert.NotEqual(HeuristicPhase.ActiveUse, eval.Evaluate(cfg, Snap(125), T0.AddMinutes(125)).Phase);

        // Still watching: cancel the countdown
        eval.RecordUserCancelOrDelay(TimeSpan.Zero, T0.AddMinutes(126));
        Assert.Equal(HeuristicBaselineTracker.MediaPatienceStepMinutes, tracker.GetMediaPatienceMinutes(T0.AddMinutes(126)), 3);

        // The next movie runs to 2h20 without being cut off; past 2h30 it is
        var next = T0.AddHours(5);
        Assert.Equal(HeuristicPhase.ActiveUse, eval.Evaluate(cfg, Snap(140), next).Phase);
        Assert.NotEqual(HeuristicPhase.ActiveUse, eval.Evaluate(cfg, Snap(155), next.AddMinutes(15)).Phase);

        // Patience caps, and fades back over time
        for (var i = 0; i < 10; i++) tracker.AddMediaPatience(next);
        Assert.Equal(HeuristicBaselineTracker.MaxMediaPatienceMinutes, tracker.GetMediaPatienceMinutes(next), 3);
        Assert.True(tracker.GetMediaPatienceMinutes(next.AddDays(60)) < 30);
    }
}
