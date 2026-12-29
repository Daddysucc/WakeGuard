using WakeGuard.App.ViewModels;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using Xunit.Abstractions;

namespace WakeGuard.App.Tests;

public sealed class WakelockRowTextTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 4, 14, 0, 0, TimeSpan.Zero);

    private static readonly ExternalRequestInfo Spotify =
        new("Spotify.exe", PowerRequestTypeFlags.System, false, CallerType.Process, "process:spotify.exe");
    private static readonly ExternalRequestInfo KernelAudio =
        new("Legacy Kernel Caller", PowerRequestTypeFlags.System, false, CallerType.Driver, "driver:legacy kernel caller",
            Reason: "An audio stream is currently in use.");
    private static readonly ExternalRequestInfo UsbAudio =
        new("USB Audio Device", PowerRequestTypeFlags.System, false, CallerType.Driver, "driver:usb audio device",
            Reason: "An audio stream is currently in use.", IsSilentAudioDriverRequest: true);
    private static readonly ExternalRequestInfo Backup =
        new("C:\\Program Files\\Backup\\backup.exe", PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode, false,
            CallerType.Process, "process:backup.exe");

    private static SystemTelemetrySnapshot Snap(TimeSpan idle, IReadOnlyList<ExternalRequestInfo> reqs, IReadOnlyList<string> audio,
        IReadOnlyDictionary<string, RequestOwnerActivity>? owners = null) => new(
        SampledUtc: T0, CpuUsagePercent: 1.5, TotalNetworkKBps: 8, AdapterNetworkKBps: new Dictionary<string, double>(),
        HasBattery: false, IsOnBattery: false, BatteryPercent: 80, RunningProcessNames: new HashSet<string>(),
        RawLastInputIdle: idle, KeyboardIdle: idle, MouseIdle: idle, ControllerIdle: TimeSpan.MaxValue,
        HasConnectedController: false, CursorX: 0, CursorY: 0, LastCursorDeltaPx: 0, LastMouseMoveIgnoredAsJitter: false,
        ActiveAudioPlaybackApps: audio, MaxAudioPeakLevel: audio.Count > 0 ? 0.3 : 0, IsFullscreenAppActive: false, FullscreenAppName: null,
        UserNotificationStateText: "AcceptsNotifications", HasActiveExternalBlockingRequests: reqs.Count > 0,
        ActiveExternalRequestCallers: reqs.Select(r => r.CallerName).ToList(), ActivePowerPlanGuid: null, ActivePowerPlanName: "Balanced",
        GpuUsagePercent: 1.0, IsGpuTelemetryAvailable: true, DiskIoMBps: 0.2, IsDiskTelemetryAvailable: true,
        ExternalRequests: reqs, RequestOwnerActivity: owners);

    private HeuristicSignalRowViewModel Row(HeuristicEvaluationResult r, string title)
    {
        var row = new HeuristicSignalRowViewModel { Score = r.Signals.Single(s => s.SignalKey == "ExternalSystemReq") };
        output.WriteLine($"===== {title} =====");
        output.WriteLine($"Row:  {row.DisplayName} | {row.CurrentReadingText} | {row.FloorEdgeText} | {row.ShortStatusText} | {row.ReasonText}");
        output.WriteLine("Tooltip:");
        output.WriteLine(row.RowToolTipText);
        output.WriteLine("");
        return row;
    }

    [Fact]
    public void AtThePc_WithSpotifyPlaying_TheRowSaysWhoHoldsWhatAndWhy()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        var r = eval.Evaluate(new HeuristicConfig(), Snap(TimeSpan.FromSeconds(3), [Spotify, KernelAudio], ["Spotify.exe"]), T0.AddSeconds(5));
        var row = Row(r, "At the PC, Spotify playing");

        Assert.Equal("Wakelocks", row.DisplayName);
        Assert.Equal("2 active", row.CurrentReadingText);
        Assert.Contains("Spotify", row.ReasonText);
        Assert.Contains("Spotify: app (Spotify.exe), asking Windows to keep the PC awake", row.RowToolTipText);
        Assert.Contains("Windows lists it as \"Legacy Kernel Caller\"", row.RowToolTipText);
        Assert.Contains("sound is playing from Spotify.exe", row.RowToolTipText);
        Assert.Contains("not judged while you're using the PC", row.RowToolTipText);
        Assert.DoesNotContain("Quiet Baseline", row.RowToolTipText);
        Assert.DoesNotContain("Active Work Highs", row.RowToolTipText);
    }

    [Fact]
    public void WhileYouAreAway_EachWakelockSaysWhatIsHappeningToIt()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig();
        var owners = new Dictionary<string, RequestOwnerActivity>
        {
            ["process:backup.exe"] = new(4.2, 850, 1),
            ["process:spotify.exe"] = new(0.0, 0, 1),
        };
        var away = T0.AddMinutes(10);
        eval.Reset(away);
        HeuristicEvaluationResult r = null!;
        for (var s = 0; s <= 12 * 6; s++)
        {
            var now = away.AddSeconds(10 * s);
            r = eval.Evaluate(cfg, Snap(TimeSpan.FromMinutes(10) + (now - away), [Backup, Spotify, UsbAudio], [], owners), now);
        }
        var row = Row(r, "Away 22 min, Spotify paused, backup running");

        Assert.Equal("3 active", row.CurrentReadingText);
        Assert.Contains("backup", row.ReasonText);
        Assert.Contains("backup: app (backup.exe), asking Windows to keep the PC awake and the PC running in away mode", row.RowToolTipText);
        Assert.Contains("working (4.2% CPU", row.RowToolTipText);
        Assert.Contains("Spotify: app (Spotify.exe)", row.RowToolTipText);
        Assert.Contains("idle for 12 of 30 min", row.RowToolTipText);
        Assert.Contains("USB Audio Device: device driver", row.RowToolTipText);
        Assert.Contains("its audio stream is silent", row.RowToolTipText);
        Assert.DoesNotContain("Quiet Baseline", row.RowToolTipText);
    }

    [Fact]
    public void TheLearnedLoadSignals_StillShowTheirBaselines()
    {
        Assert.True(HeuristicSignalRowViewModel.IsLearnedLoadSignal(HeuristicBaselineTracker.KeyCpu));
        Assert.True(HeuristicSignalRowViewModel.IsLearnedLoadSignal(HeuristicBaselineTracker.KeyDiskIo));
        Assert.False(HeuristicSignalRowViewModel.IsLearnedLoadSignal("ExternalSystemReq"));
        Assert.False(HeuristicSignalRowViewModel.IsLearnedLoadSignal("SomethingAddedLater"));
    }
}
