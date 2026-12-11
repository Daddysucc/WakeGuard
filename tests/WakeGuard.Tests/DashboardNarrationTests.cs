using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using Xunit.Abstractions;

namespace WakeGuard.Tests;

/// <summary>Real situations through the evaluator and the narrator: what the dashboard says, printed and checked.</summary>
public sealed class DashboardNarrationTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 4, 14, 0, 0, TimeSpan.Zero);

    private static SystemTelemetrySnapshot Base(TimeSpan idle) => new(
        SampledUtc: T0, CpuUsagePercent: 1.5, TotalNetworkKBps: 8, AdapterNetworkKBps: new Dictionary<string, double>(),
        HasBattery: false, IsOnBattery: false, BatteryPercent: 80, RunningProcessNames: new HashSet<string>(),
        RawLastInputIdle: idle, KeyboardIdle: idle, MouseIdle: idle, ControllerIdle: TimeSpan.MaxValue,
        HasConnectedController: false, CursorX: 0, CursorY: 0, LastCursorDeltaPx: 0, LastMouseMoveIgnoredAsJitter: false,
        ActiveAudioPlaybackApps: [], MaxAudioPeakLevel: 0, IsFullscreenAppActive: false, FullscreenAppName: null,
        UserNotificationStateText: "AcceptsNotifications", HasActiveExternalBlockingRequests: false,
        ActiveExternalRequestCallers: [], ActivePowerPlanGuid: null, ActivePowerPlanName: "Balanced",
        GpuUsagePercent: 1.0, IsGpuTelemetryAvailable: true, DiskIoMBps: 0.2, IsDiskTelemetryAvailable: true,
        ExternalRequests: []);

    private static SystemTelemetrySnapshot WithRequests(SystemTelemetrySnapshot s, params ExternalRequestInfo[] reqs) => s with
    {
        ExternalRequests = reqs,
        ActiveExternalRequestCallers = reqs.Select(r => r.CallerName).ToList(),
        HasActiveExternalBlockingRequests = reqs.Length > 0,
    };

    /// <summary>Ticks every 10 s from <paramref name="from"/> for <paramref name="minutes"/>, with idle growing from <paramref name="idleAtStart"/>.</summary>
    private static HeuristicEvaluationResult Run(
        HeuristicAutoSleepEvaluator eval, HeuristicConfig cfg, DateTimeOffset from, double minutes, TimeSpan idleAtStart,
        Func<TimeSpan, SystemTelemetrySnapshot> snap, bool idleGrows = true)
    {
        eval.Reset(from);
        HeuristicEvaluationResult r = null!;
        for (var s = 0; s <= minutes * 6; s++)
        {
            var now = from.AddSeconds(10 * s);
            var idle = idleGrows ? idleAtStart + (now - from) : idleAtStart;
            r = eval.Evaluate(cfg, snap(idle) with { SampledUtc = now }, now);
        }
        return r;
    }

    private NarratedStatus Show(string title, HeuristicEvaluationResult r, SystemTelemetrySnapshot t)
    {
        var n = HeuristicStatusNarrator.Narrate(r, t);
        output.WriteLine($"===== {title} =====");
        output.WriteLine($"Window title: {n.TitleLine}");
        output.WriteLine($"Headline:     {n.Headline}");
        output.WriteLine($"Detail:       {n.Detail}");
        foreach (var i in n.Items)
        {
            output.WriteLine($"  {(i.Holding ? "●" : "○")} {i.Title,-14} {i.Text}");
        }
        foreach (var w in r.WakelockNotes ?? new Dictionary<string, WakelockNote>())
        {
            output.WriteLine($"  [row] {w.Value.Name}: {w.Value.Summary}");
        }
        output.WriteLine(string.Empty);
        return n;
    }

    private static readonly ExternalRequestInfo KernelAudio = new("Legacy Kernel Caller", PowerRequestTypeFlags.System, false, CallerType.Driver,
        "driver:legacy kernel caller", "Legacy Kernel Caller", Reason: "An audio stream is currently in use.");
    private static readonly ExternalRequestInfo PowerShell = new("powershell.exe", PowerRequestTypeFlags.System, false, CallerType.Process, "process:powershell.exe");

    private static string Text(NarratedStatus n, string title) => n.Items.First(i => i.Title == title).Text;

    [Fact]
    public void AtThePc_WithMusic_AndWakelocksWithoutReasons()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        SystemTelemetrySnapshot S(TimeSpan idle) => WithRequests(Base(idle) with { ActiveAudioPlaybackApps = ["Spotify.exe"], MaxAudioPeakLevel = 0.3 }, KernelAudio, PowerShell);
        var r = Run(eval, new HeuristicConfig(), T0, 0.5, TimeSpan.FromSeconds(3), S, idleGrows: false);
        var n = Show("At the PC, Spotify playing", r, S(TimeSpan.FromSeconds(3)));

        Assert.StartsWith("You're using the PC. Spotify: playing sound.", n.Detail);
        Assert.Equal("In use — you're at the PC", n.TitleLine);
        Assert.Contains("Using the PC", Text(n, "You"));
        Assert.Contains("Spotify: playing sound", Text(n, "Media"));
        Assert.Equal("Sound playing from Spotify · not judged while you're using the PC", r.WakelockNotes!["driver:legacy kernel caller"].Summary);
        Assert.Equal("A script or command-line tool that's running · not judged while you're using the PC", r.WakelockNotes!["process:powershell.exe"].Summary);
        Assert.Contains("no reason given; what WakeGuard can see: a script or command-line tool", r.WakelockNotes!["process:powershell.exe"].Full);
    }

    [Fact]
    public void AMovieLeftPlaying_CountsUntilTheCutoff_ThenStops()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        SystemTelemetrySnapshot S(TimeSpan idle) => Base(idle) with
        {
            ActiveAudioPlaybackApps = ["vlc.exe"], MaxAudioPeakLevel = 0.3, IsFullscreenAppActive = true, FullscreenAppName = "vlc.exe",
            ForegroundAppName = "vlc.exe", GpuVideoDecodePercent = 25,
        };
        var cfg = new HeuristicConfig();
        var during = Run(eval, cfg, T0, 1, TimeSpan.FromMinutes(70), S);
        var n1 = Show("Movie playing, untouched 71 min", during, S(TimeSpan.FromMinutes(71)));
        Assert.Contains("VLC: video fullscreen with sound (a known video player or browser) · keeps the PC awake; untouched for 1h 11m of 4h 0m", Text(n1, "Media"));
        Assert.Contains("VLC: video fullscreen with sound (a known video player or browser), so the PC stays awake.", n1.Detail);
        Assert.StartsWith("In use — Media: VLC", n1.TitleLine);

        var after = Run(eval, cfg, T0.AddHours(5), 1, TimeSpan.FromMinutes(245), S);
        var n2 = Show("Movie left playing 4h+", after, S(TimeSpan.FromMinutes(246)));
        var media = n2.Items.First(i => i.Title == "Media");
        Assert.False(media.Holding);
        Assert.Contains("left playing with nobody touching the PC for 4h", media.Text);
    }

    [Fact]
    public void ACallWithASilentMic_StopsCountingAfterFifteenMinutes()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        SystemTelemetrySnapshot S(TimeSpan idle) => Base(idle) with { ActiveMicCaptureApps = ["Discord.exe"] };
        var cfg = new HeuristicConfig();
        var r = Run(eval, cfg, T0, 5, TimeSpan.FromMinutes(1), S);
        var n = Show("Discord mic open, silent 5 min", r, S(TimeSpan.FromMinutes(6)));
        Assert.Contains("Discord: using the microphone · no sound or network traffic for 5 min of 15 min", Text(n, "Calls"));

        var longer = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        r = Run(longer, cfg, T0, 17, TimeSpan.FromMinutes(1), S);
        n = Show("Discord mic open, silent 17 min", r, S(TimeSpan.FromMinutes(18)));
        Assert.False(n.Items.First(i => i.Title == "Calls").Holding);
    }

    [Fact]
    public void AGameLeftOnItsMenu_AndARemoteSession_AndAnAllowedApp()
    {
        var game = new GameDetectionSnapshot(true, false, GameDetectionLayer.GameFolder, "eldenring.exe", null, null, true);
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        SystemTelemetrySnapshot G(TimeSpan idle) => Base(idle) with { GameDetection = game, IsFullscreenAppActive = true, FullscreenAppName = "eldenring.exe", GpuUsagePercent = 60 };
        var r = Run(eval, new HeuristicConfig(), T0, 1, TimeSpan.FromMinutes(70), G);
        var n = Show("Game idle 71 min", r, G(TimeSpan.FromMinutes(71)));
        Assert.Contains("eldenring: recognised as a game", Text(n, "Game"));
        Assert.Contains("treated as left on a menu", Text(n, "Game"));

        var rdp = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        SystemTelemetrySnapshot R(TimeSpan idle) => Base(idle) with { RemoteSession = new RemoteSessionSnapshot(true, "RDP", "LAPTOP-7", 1) };
        r = Run(rdp, new HeuristicConfig(), T0, 1, TimeSpan.FromMinutes(20), R);
        n = Show("Remote Desktop session", r, R(TimeSpan.FromMinutes(21)));
        Assert.Contains("Remote Desktop from LAPTOP-7 · keeps the PC awake while connected", Text(n, "Remote"));

        var allowed = new ExternalRequestInfo("obs64.exe", PowerRequestTypeFlags.System | PowerRequestTypeFlags.Display, true, CallerType.Process, "process:obs64.exe");
        var al = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        SystemTelemetrySnapshot A(TimeSpan idle) => WithRequests(Base(idle), allowed);
        r = Run(al, new HeuristicConfig(), T0, 1, TimeSpan.FromMinutes(20), A);
        n = Show("An Allowed app", r, A(TimeSpan.FromMinutes(21)));
        Assert.Contains("OBS Studio: on your Allowed list", Text(n, "Allowed"));
    }

    [Fact]
    public void BackgroundWork_ThenQuiet_ThenAJobWait()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        SystemTelemetrySnapshot W(TimeSpan idle) => Base(idle) with { CpuUsagePercent = 45, TopCpuProcessName = "HandBrake.exe" };
        var r = Run(eval, new HeuristicConfig(), T0, 3, TimeSpan.FromMinutes(10), W);
        var n = Show("HandBrake encoding while away", r, W(TimeSpan.FromMinutes(13)));
        Assert.Equal("Working", n.Headline);
        Assert.Contains("HandBrake", n.Detail);
        Assert.Contains("mostly HandBrake", Text(n, "CPU"));

        var quiet = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        r = Run(quiet, new HeuristicConfig(), T0, 2, TimeSpan.FromMinutes(1), Base);
        n = Show("Nothing going on", r, Base(TimeSpan.FromMinutes(3)));
        Assert.Equal("Quiet", n.Headline);
        Assert.StartsWith("Nothing needs the PC right now.", n.Detail);
        Assert.Contains("sleep in", Text(n, "Sleep"));
        Assert.StartsWith("Quiet — sleep in", n.TitleLine);

        var day0 = new DateTime(2026, 9, 7);
        DateTimeOffset Local(DateTime d, int h, int m) => new(new DateTime(d.Year, d.Month, d.Day, h, m, 0, DateTimeKind.Local));
        var tracker = new HeuristicBaselineTracker(null, Local(day0, 1, 0));
        tracker.RecordAppFeedback(["macrium"], cared: true, Local(day0, 1, 0));
        tracker.RecordAppFeedback(["macrium"], cared: true, Local(day0, 1, 0));
        for (var d = 0; d < 5; d++) tracker.RecordJobStart("macrium", Local(day0.AddDays(d), 2, 5));
        var job = new HeuristicAutoSleepEvaluator(tracker);
        var at = Local(day0.AddDays(5), 1, 50);
        r = Run(job, new HeuristicConfig(), at, 1, TimeSpan.FromMinutes(30), Base);
        n = Show("Waiting for a nightly backup", r, Base(TimeSpan.FromMinutes(31)));
        Assert.Contains("macrium: usually starts daily", Text(n, "Scheduled job"));
        Assert.Contains("sleep waits until 02:20", Text(n, "Scheduled job"));
    }

    [Fact]
    public void PresentationMode_VideoInABrowserWindow_AndAScreenWakelock()
    {
        var pres = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        SystemTelemetrySnapshot P(TimeSpan idle) => Base(idle) with { UserNotificationStateText = "PresentationMode", IsFullscreenAppActive = true, FullscreenAppName = "POWERPNT.EXE" };
        var r = Run(pres, new HeuristicConfig(), T0, 1, TimeSpan.FromMinutes(5), P);
        var n = Show("Presenting", r, P(TimeSpan.FromMinutes(6)));
        Assert.Contains("Presentation mode is on (PowerPoint)", Text(n, "Screen"));

        var vid = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        SystemTelemetrySnapshot V(TimeSpan idle) => Base(idle) with { ForegroundAppName = "msedge", GpuVideoDecodePercent = 20 };
        r = Run(vid, new HeuristicConfig(), T0, 1, TimeSpan.FromMinutes(5), V);
        n = Show("Muted video in Edge", r, V(TimeSpan.FromMinutes(6)));
        Assert.Contains("Microsoft Edge: video playing in the window you're on", Text(n, "Media"));

        var screenLock = new ExternalRequestInfo("Teams.exe", PowerRequestTypeFlags.Display, false, CallerType.Process, "process:teams.exe");
        var disp = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        SystemTelemetrySnapshot D(TimeSpan idle) => WithRequests(Base(idle), screenLock);
        r = Run(disp, new HeuristicConfig(), T0, 4, TimeSpan.FromMinutes(1), D);
        n = Show("A screen wakelock left on", r, D(TimeSpan.FromMinutes(5)));
        Assert.Contains("Teams: app (Teams.exe), asking Windows to keep the screen on", Text(n, "Screen"));
        Assert.Contains("idle for 4 of 45 min", Text(n, "Screen"));
    }
}
