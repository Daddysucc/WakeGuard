using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class LearnedAppKindsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 7, 18, 0, 0, TimeSpan.Zero);

    private static SystemTelemetrySnapshot Snap(
        DateTimeOffset now, double idleMinutes, string? fullscreen = null, string? foreground = null, double gpu = 1.0,
        double decode = 0, string? topIo = null, double topIoKBps = 0, double up = 0, double down = 0)
    {
        var idle = TimeSpan.FromMinutes(idleMinutes);
        return new SystemTelemetrySnapshot(
            SampledUtc: now, CpuUsagePercent: 1.5, TotalNetworkKBps: up + down + 5, AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: false, IsOnBattery: false, BatteryPercent: 100, RunningProcessNames: new HashSet<string>(),
            RawLastInputIdle: idle, KeyboardIdle: idle, MouseIdle: idle, ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false, CursorX: 0, CursorY: 0, LastCursorDeltaPx: 0, LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: [], MaxAudioPeakLevel: 0, IsFullscreenAppActive: fullscreen is not null, FullscreenAppName: fullscreen,
            UserNotificationStateText: "AcceptsNotifications", HasActiveExternalBlockingRequests: false,
            ActiveExternalRequestCallers: [], ActivePowerPlanGuid: null, ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu, IsGpuTelemetryAvailable: true, DiskIoMBps: 0.2, IsDiskTelemetryAvailable: true,
            ExternalRequests: [], GpuVideoDecodePercent: decode, ForegroundAppName: foreground ?? fullscreen,
            TopNetworkProcessName: topIo, TopNetworkKBps: topIoKBps, NetworkUploadKBps: up, NetworkDownloadKBps: down);
    }

    private static DateTimeOffset Run(HeuristicAutoSleepEvaluator eval, HeuristicConfig cfg, DateTimeOffset from, double minutes, Func<DateTimeOffset, SystemTelemetrySnapshot> snap)
    {
        var t = from;
        for (var s = 0.0; s <= minutes * 60; s += 30)
        {
            t = from.AddSeconds(s);
            eval.Evaluate(cfg, snap(t), t);
        }
        return t;
    }

    [Fact]
    public void AnUnlistedGame_IsRecognisedAfterBeingPlayedOnTwoDays_ThenHoldsLikeAGame()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig();
        eval.Reset(T0);

        Run(eval, cfg, T0, 10, t => Snap(t, 0.1, fullscreen: "IndieGame", gpu: 70));
        Assert.False(tracker.IsLearnedGame("IndieGame"));
        var day2 = T0.AddDays(1);
        eval.Reset(day2);
        Run(eval, cfg, day2, 10, t => Snap(t, 0.1, fullscreen: "IndieGame", gpu: 70));
        Assert.True(tracker.IsLearnedGame("indiegame.exe"));

        // Paused in its menu for 20 minutes: held like any detected game
        var day3 = T0.AddDays(2);
        eval.Reset(day3);
        var res = eval.Evaluate(cfg, Snap(day3, 20, fullscreen: "IndieGame", gpu: 50), day3);
        Assert.Equal(HeuristicPhase.ActiveUse, res.Phase);
        Assert.Contains("IndieGame", res.GameStatusNote);

        // A browser in fullscreen never becomes a "game"
        Run(eval, cfg, day3.AddHours(1), 20, t => Snap(t, 0.1, fullscreen: "chrome", gpu: 70));
        Assert.False(tracker.IsLearnedGame("chrome"));
    }

    [Fact]
    public void AnUnlistedVideoPlayer_IsRecognisedFromVideoDecoding()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig();
        eval.Reset(T0);
        Run(eval, cfg, T0, 11, t => Snap(t, 0.1, foreground: "JellyfinMediaPlayer", decode: 25));
        Assert.True(tracker.IsLearnedVideoApp("jellyfinmediaplayer"));
        Assert.Contains("jellyfinmediaplayer", tracker.FormatLearnedHabitsReport());
    }

    [Fact]
    public void AnUnlistedStreamingHost_IsRecognisedAndHoldsLikeRdp()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig();
        eval.Reset(T0);

        SystemTelemetrySnapshot Streaming(DateTimeOffset t, double idle) =>
            Snap(t, idle, topIo: "NewStreamHost", topIoKBps: 900, up: 1000, down: 40);

        Run(eval, cfg, T0, 3, t => Streaming(t, 0.1));
        Run(eval, cfg, T0.AddHours(2), 3, t => Streaming(t, 0.1));
        Assert.True(tracker.IsLearnedStreamingHost("newstreamhost"));

        // A big download is not a stream: mostly download
        Run(eval, cfg, T0.AddHours(4), 10, t => Snap(t, 0.1, topIo: "SteamService", topIoKBps: 20000, up: 50, down: 20000));
        Assert.False(tracker.IsLearnedStreamingHost("steamservice"));

        var later = T0.AddHours(6);
        eval.Reset(later);
        var res = eval.Evaluate(cfg, Streaming(later, 30), later);
        Assert.Equal(HeuristicPhase.ActiveUse, res.Phase);
        Assert.Contains("newstreamhost", res.PlainEnglishSummary, StringComparison.OrdinalIgnoreCase);
    }
}
