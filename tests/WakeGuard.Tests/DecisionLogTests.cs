using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using Xunit.Abstractions;

namespace WakeGuard.Tests;

public sealed class DecisionLogTests(ITestOutputHelper output) : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 4, 20, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"wakeguard_declog_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static SystemTelemetrySnapshot Snap(TimeSpan idle, double cpu = 1.5) => new(
        SampledUtc: T0, CpuUsagePercent: cpu, TotalNetworkKBps: 8, AdapterNetworkKBps: new Dictionary<string, double>(),
        HasBattery: false, IsOnBattery: false, BatteryPercent: 80, RunningProcessNames: new HashSet<string> { "explorer" },
        RawLastInputIdle: idle, KeyboardIdle: idle, MouseIdle: idle, ControllerIdle: TimeSpan.MaxValue,
        HasConnectedController: false, CursorX: 0, CursorY: 0, LastCursorDeltaPx: 0, LastMouseMoveIgnoredAsJitter: false,
        ActiveAudioPlaybackApps: [], MaxAudioPeakLevel: 0, IsFullscreenAppActive: false, FullscreenAppName: null,
        UserNotificationStateText: "AcceptsNotifications", HasActiveExternalBlockingRequests: false,
        ActiveExternalRequestCallers: [], ActivePowerPlanGuid: null, ActivePowerPlanName: "Balanced",
        GpuUsagePercent: 1.0, IsGpuTelemetryAvailable: true, DiskIoMBps: 0.2, IsDiskTelemetryAvailable: true,
        ExternalRequests: []);

    private static HeuristicEvaluationResult Eval(HeuristicPhase phase = HeuristicPhase.QuietObservation) => new(
        phase, false, false, false, 0.12, 0.65, 0.4, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(20), null,
        TimeSpan.FromMinutes(17), false, 50, "quiet", "Quiet", null, null, [], []);

    [Fact]
    public void ATick_RoundTrips_IncludingValuesThatDifferFromTheirDefaults()
    {
        var log = new DecisionLog(_dir);
        var snap = Snap(TimeSpan.FromMinutes(12), cpu: 37.5) with
        {
            DisplayPowerState = DisplayState.Off,
            ExternalRequests = [new ExternalRequestInfo("backup.exe", PowerRequestTypeFlags.System, false, CanonicalKey: "process:backup.exe")],
            ActiveExternalRequestCallers = ["backup.exe"],
            HasActiveExternalBlockingRequests = true,
            RemoteSession = new RemoteSessionSnapshot(false, null, null, StreamingHost: "sunshine"),
            GameDetection = new GameDetectionSnapshot(true, false, GameDetectionLayer.Learned, "game", null, null, true),
            ActiveAudioPlaybackApps = ["vlc"],
            TopNetworkProcessName = "qbittorrent",
            TopNetworkKBps = 900,
            TopDiskProcessName = "MsMpEng",
            TopDiskKBps = 4096,
            NetworkUploadKBps = 50,
            NetworkDownloadKBps = 850,
        };
        Assert.True(log.ObserveTick(snap, Eval(), T0));

        var entry = Assert.Single(DecisionLog.Read(_dir));
        Assert.Equal(DecisionLogEntry.Tick, entry.Kind);
        Assert.Equal(T0, entry.AtUtc);
        var back = entry.Snapshot!;
        Assert.Equal(DisplayState.Off, back.DisplayPowerState);
        Assert.Equal(TimeSpan.MaxValue, back.ControllerIdle);
        Assert.Equal(TimeSpan.FromMinutes(12), back.RawLastInputIdle);
        Assert.Equal(37.5, back.CpuUsagePercent);
        Assert.Empty(back.RunningProcessNames);
        Assert.Equal("process:backup.exe", Assert.Single(back.ExternalRequests!).CanonicalKey);
        Assert.Equal(PowerRequestTypeFlags.System, back.ExternalRequests![0].RequestFlags);
        Assert.Equal("sunshine", back.RemoteSession!.StreamingHost);
        Assert.Equal(GameDetectionLayer.Learned, back.GameDetection!.MatchedLayer);
        Assert.Equal(["vlc"], back.ActiveAudioPlaybackApps);
        Assert.Equal("qbittorrent", back.TopNetworkProcessName);
        Assert.Equal("MsMpEng", back.TopDiskProcessName);
        Assert.Equal(4096, back.TopDiskKBps);
        Assert.Equal(850, back.NetworkDownloadKBps);
        Assert.Equal(HeuristicPhase.QuietObservation, entry.Decision!.Phase);
        Assert.Equal(17, entry.Decision.SleepRemainingMinutes);

        // An untouched snapshot keeps the defaults it was written with
        log.ObserveTick(Snap(TimeSpan.FromMinutes(12)), Eval(HeuristicPhase.DisplayDimmed), T0.AddSeconds(1));
        Assert.Equal(DisplayState.On, DecisionLog.Read(_dir).Last().Snapshot!.DisplayPowerState);
    }

    [Fact]
    public void TicksAreThinned_MoreWhileYouAreAtThePc_ButPhaseChangesAlwaysLog()
    {
        var log = new DecisionLog(_dir);
        var written = 0;
        for (var s = 0; s < 300; s++) written += log.ObserveTick(Snap(TimeSpan.FromSeconds(3)), Eval(HeuristicPhase.ActiveUse), T0.AddSeconds(s)) ? 1 : 0;
        Assert.Equal(5, written);

        written = 0;
        for (var s = 300; s < 600; s++) written += log.ObserveTick(Snap(TimeSpan.FromMinutes(5)), Eval(HeuristicPhase.ActiveUse), T0.AddSeconds(s)) ? 1 : 0;
        Assert.Equal(30, written);

        Assert.True(log.ObserveTick(Snap(TimeSpan.FromMinutes(5)), Eval(HeuristicPhase.PreSleepCountdown), T0.AddSeconds(600)));
        log.Event(DecisionLogEntry.Sleep, T0.AddSeconds(601), "Sleep");
        Assert.Equal(DecisionLogEntry.Sleep, DecisionLog.Read(_dir).Last().Kind);
    }

    [Fact]
    public void OldDays_AreDeleted_AndACutOffLineIsSkipped()
    {
        Directory.CreateDirectory(_dir);
        var old = Path.Combine(_dir, "decisions-20251201.jsonl");
        var recent = Path.Combine(_dir, $"decisions-{T0.AddDays(-3):yyyyMMdd}.jsonl");
        File.WriteAllText(old, "");
        File.WriteAllText(recent, "{\"AtUtc\":\"2026-03-01T00:00:00+00:00\",\"Kind\":\"wake\"}\n{\"AtUtc\":\"2026-03-01T00:0");

        var log = new DecisionLog(_dir);
        log.Event(DecisionLogEntry.Wake, T0);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.Equal(2, DecisionLog.Read(_dir).Count());
    }

    [Fact]
    public void Replay_SleepsOnceOvernight_AndCountsWhatTheRecordShows()
    {
        var entries = new List<DecisionLogEntry>();
        void Tick(DateTimeOffset at, TimeSpan idle) =>
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(idle) with { SampledUtc = at }));

        // At the PC for an hour, then away for 8 hours with nothing running, then back
        var leave = T0.AddHours(1);
        for (var t = T0; t < leave; t = t.AddMinutes(1)) Tick(t, TimeSpan.FromSeconds(5));
        for (var t = leave; t < leave.AddHours(8); t = t.AddSeconds(10)) Tick(t, t - leave);
        var back = leave.AddHours(8);
        for (var t = back.AddSeconds(5); t < back.AddMinutes(10); t = t.AddMinutes(1)) Tick(t, TimeSpan.FromSeconds(2));

        // What really happened: a sleep you came straight back from, and a cancelled countdown
        entries.Add(new DecisionLogEntry(T0.AddMinutes(10), DecisionLogEntry.Sleep));
        entries.Add(new DecisionLogEntry(T0.AddMinutes(13), DecisionLogEntry.Wake));
        entries.Add(new DecisionLogEntry(T0.AddMinutes(30), DecisionLogEntry.Cancel));

        var report = DecisionReplay.Run(entries, new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced });

        Assert.Equal(1, report.Sleeps);
        Assert.Equal(0, report.PrematureSleeps);
        var sleptAfter = (report.SleepTimesUtc[0] - leave).TotalMinutes;
        Assert.InRange(sleptAfter, 5, 120);
        Assert.InRange(report.AwakeWhileAwayMinutes, 0, sleptAfter);
        Assert.InRange(report.AsleepMinutes, 8 * 60 - sleptAfter - 1, 8 * 60 - sleptAfter + 1);
        Assert.Equal(1, report.LoggedSleeps);
        Assert.Equal(1, report.LoggedPrematureSleeps);
        Assert.Equal(1, report.LoggedCancels);
        Assert.Contains("1 sleeps, 0 premature", report.Format(), StringComparison.Ordinal);
    }

    [Fact]
    public void Replay_CountsASleepYouCameBackFromWithinMinutes_AsPremature()
    {
        var entries = new List<DecisionLogEntry>();
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Responsive };
        // Find out when this config sleeps on a long break, then come back 3 minutes after that
        var probe = new List<DecisionLogEntry>();
        for (var t = T0; t < T0.AddHours(2); t = t.AddSeconds(10))
            probe.Add(new DecisionLogEntry(t, DecisionLogEntry.Tick, Snap(t - T0 + TimeSpan.FromMinutes(1)) with { SampledUtc = t }));
        var sleepsAt = DecisionReplay.Run(probe, cfg).SleepTimesUtc[0];

        var back = sleepsAt.AddMinutes(3);
        foreach (var e in probe.Where(e => e.AtUtc < back)) entries.Add(e);
        for (var t = back.AddSeconds(5); t < back.AddMinutes(20); t = t.AddSeconds(10))
            entries.Add(new DecisionLogEntry(t, DecisionLogEntry.Tick, Snap(TimeSpan.FromSeconds(1)) with { SampledUtc = t }));

        var report = DecisionReplay.Run(entries, cfg);
        Assert.Equal(1, report.Sleeps);
        Assert.Equal(1, report.PrematureSleeps);
        Assert.InRange(report.AsleepMinutes, 2.9, 3.2);
    }

    /// <summary>
    /// Sampling is dense only while you're away and the PC is being judged: input is read from Windows' last-input
    /// time, so a sparse tick misses nothing you do, only short bursts of work, which matter only then.
    /// </summary>
    [Fact]
    public void TickCadence_IsDenseOnlyWhileTheAwayPcIsBeingJudged()
    {
        var present = Snap(TimeSpan.FromSeconds(20));
        var away = Snap(TimeSpan.FromMinutes(3));
        var displayOff = away with { DisplayPowerState = DisplayState.Off };

        // A window showing live readouts refreshes every second, whatever the mode
        Assert.Equal(TickCadence.LiveUi, TickCadence.Next(SleepControlMode.MonitorOnly, present, liveUi: true));

        foreach (var mode in new[] { SleepControlMode.Heuristic, SleepControlMode.AutoSleep })
        {
            Assert.Equal(TickCadence.Away, TickCadence.Next(mode, present, liveUi: false));
            Assert.Equal(TickCadence.Away, TickCadence.Next(mode, away, liveUi: false));
            Assert.Equal(TickCadence.DisplayOff, TickCadence.Next(mode, displayOff, liveUi: false));
        }

        // Modes that decide nothing from moment to moment
        Assert.Equal(TickCadence.Present, TickCadence.Next(SleepControlMode.KeepAwake, away, liveUi: false));
        Assert.Equal(TickCadence.Present, TickCadence.Next(SleepControlMode.MonitorOnly, away, liveUi: false));

        // Before the first tick: assume it matters
        Assert.Equal(TickCadence.Away, TickCadence.Next(null, null, liveUi: false));
        Assert.Equal(TimeSpan.FromSeconds(1), TickCadence.LiveUi);
        Assert.Equal(TimeSpan.FromSeconds(3), TickCadence.Away);
        Assert.Equal(TimeSpan.FromSeconds(5), TickCadence.DisplayOff);
        Assert.Equal(TimeSpan.FromSeconds(10), TickCadence.Present);
        Assert.True(TickCadence.LiveUi < TickCadence.Away && TickCadence.Away < TickCadence.DisplayOff && TickCadence.DisplayOff < TickCadence.Present);
    }

    [Fact]
    public void WakelockScan_RunsEveryIntervalWhileAway_AndEveryTwoMinutesWhileYoureHere()
    {
        var here = TimeSpan.FromSeconds(10);
        var away = TimeSpan.FromMinutes(5);
        var justScanned = TimeSpan.FromSeconds(30);
        var scannedLongAgo = TickCadence.WakelockScanWhilePresent;

        Assert.True(TickCadence.ShouldScanWakelocks(away, liveUi: false, justScanned));
        Assert.False(TickCadence.ShouldScanWakelocks(here, liveUi: false, justScanned));
        Assert.True(TickCadence.ShouldScanWakelocks(here, liveUi: false, scannedLongAgo));
        // A window showing wakelocks keeps them current
        Assert.True(TickCadence.ShouldScanWakelocks(here, liveUi: true, justScanned));
        // Just walked away: the next timed scan runs
        Assert.True(TickCadence.ShouldScanWakelocks(TickCadence.PresentWithin, liveUi: false, justScanned));
        // Active violations poll at 15s (not 5s)
        Assert.Equal(TimeSpan.FromSeconds(15), TickCadence.WakelockScanInterval(here, liveUi: false, hasActiveViolation: true));
    }

    /// <summary>
    /// The replay tool, for a real log: set WAKEGUARD_REPLAY_DIR to a decision-log folder (or one file), e.g.
    /// C:\ProgramData\WakeGuard\decision-log, then run
    /// <c>dotnet test --filter ReplayARealLog --logger "console;verbosity=detailed"</c>. Does nothing when unset.
    /// </summary>
    [Fact]
    public void ReplayARealLog_WhenOneIsGiven()
    {
        var path = Environment.GetEnvironmentVariable("WAKEGUARD_REPLAY_DIR");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }
        var entries = DecisionLog.Read(path).ToList();
        foreach (var sensitivity in Enum.GetValues<HeuristicSensitivity>())
        {
            var report = DecisionReplay.Run(entries, new HeuristicConfig { Sensitivity = sensitivity });
            output.WriteLine($"== {sensitivity} ==");
            output.WriteLine(report.Format());
        }
    }
}
