using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class RecurringJobTests
{
    private static DateTimeOffset LocalAt(DateTime day, int hour, int minute = 0)
    {
        var dt = new DateTime(day.Year, day.Month, day.Day, hour, minute, 0, DateTimeKind.Local);
        return new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
    }

    private static HeuristicBaselineTracker CaringAbout(string app, DateTimeOffset now)
    {
        var t = new HeuristicBaselineTracker(null, now);
        t.RecordAppFeedback([app], cared: true, now);
        t.RecordAppFeedback([app], cared: true, now);
        return t;
    }

    [Fact]
    public void ANightlyBackup_IsWaitedFor_JustBeforeItsTime()
    {
        var day0 = new DateTime(2026, 9, 7);
        var t = CaringAbout("macrium", LocalAt(day0, 1));
        for (var d = 0; d < 5; d++) t.RecordJobStart("Macrium", LocalAt(day0.AddDays(d), 2, 5));

        var job = t.PredictCaredJob(LocalAt(day0.AddDays(5), 1, 50), TimeSpan.FromMinutes(20));
        Assert.NotNull(job);
        Assert.Equal("macrium", job!.App);
        Assert.StartsWith("daily", job.Pattern, StringComparison.Ordinal);
        Assert.Equal(LocalAt(day0.AddDays(5), 2, 5), job.ExpectedUtc);
        Assert.Null(t.PredictCaredJob(LocalAt(day0.AddDays(5), 12), TimeSpan.FromMinutes(20)));
        Assert.Contains("macrium: daily", t.FormatLearnedHabitsReport(), StringComparison.Ordinal);
    }

    [Fact]
    public void WeeklyAndMonthlyJobs_AreRecognised()
    {
        var sunday = new DateTime(2026, 9, 6);
        var weekly = CaringAbout("veeam", LocalAt(sunday, 1));
        for (var w = 0; w < 3; w++) weekly.RecordJobStart("veeam", LocalAt(sunday.AddDays(7 * w), 3));
        Assert.StartsWith("weekly", weekly.PredictCaredJob(LocalAt(sunday.AddDays(21), 2, 50), TimeSpan.FromMinutes(20))!.Pattern, StringComparison.Ordinal);
        Assert.Null(weekly.PredictCaredJob(LocalAt(sunday.AddDays(22), 2, 50), TimeSpan.FromMinutes(20))); // a Monday

        var first = new DateTime(2026, 7, 1);
        var monthly = CaringAbout("archiver", LocalAt(first, 1));
        monthly.RecordJobStart("archiver", LocalAt(first, 4));
        monthly.RecordJobStart("archiver", LocalAt(first.AddMonths(1), 4));
        Assert.StartsWith("monthly", monthly.PredictCaredJob(LocalAt(first.AddMonths(2), 3, 50), TimeSpan.FromMinutes(20))!.Pattern, StringComparison.Ordinal);
        Assert.Null(monthly.PredictCaredJob(LocalAt(first.AddMonths(2).AddDays(10), 3, 50), TimeSpan.FromMinutes(20)));
    }

    [Fact]
    public void JobsYouDontCareAbout_AreNotWaitedFor()
    {
        var day0 = new DateTime(2026, 9, 7);
        var t = new HeuristicBaselineTracker(null, LocalAt(day0, 1));
        for (var d = 0; d < 5; d++) t.RecordJobStart("onedrive", LocalAt(day0.AddDays(d), 2));
        Assert.Null(t.PredictCaredJob(LocalAt(day0.AddDays(5), 1, 50), TimeSpan.FromMinutes(20)));
    }

    [Fact]
    public void WhileYouAreAway_ADueJobYouCareAbout_HoldsOffSleepUntilItHasHadItsChance()
    {
        var day0 = new DateTime(2026, 9, 7);
        var start = LocalAt(day0.AddDays(5), 1, 50);
        var withJob = CaringAbout("macrium", LocalAt(day0, 1));
        for (var d = 0; d < 5; d++) withJob.RecordJobStart("macrium", LocalAt(day0.AddDays(d), 2, 5));

        static (DateTimeOffset? SleptAt, HeuristicEvaluationResult First) Run(HeuristicBaselineTracker tracker, DateTimeOffset from)
        {
            var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
            var eval = new HeuristicAutoSleepEvaluator(tracker);
            eval.Reset(from);
            HeuristicEvaluationResult? first = null;
            for (var s = 0; s < 45 * 6; s++)
            {
                var now = from.AddSeconds(10 * s);
                var r = eval.Evaluate(cfg, Snap(TimeSpan.FromMinutes(30) + (now - from)), now);
                first ??= r;
                if (r.Phase == HeuristicPhase.PreSleepCountdown) return (now, first);
            }
            return (null, first!);
        }

        var (jobSlept, jobFirst) = Run(withJob, start);
        var (plainSlept, _) = Run(new HeuristicBaselineTracker(null, LocalAt(day0, 1)), start);

        Assert.Contains(jobFirst.AdaptationEvents, e => e.Contains("Waiting for macrium", StringComparison.Ordinal));
        Assert.NotNull(plainSlept);
        Assert.True(plainSlept < LocalAt(day0.AddDays(5), 2, 15), $"control slept at {plainSlept:HH:mm}");
        Assert.True(jobSlept is null || jobSlept >= LocalAt(day0.AddDays(5), 2, 15), $"job case slept at {jobSlept:HH:mm}");
    }

    private static SystemTelemetrySnapshot Snap(TimeSpan inputIdle) => new(
        SampledUtc: DateTimeOffset.UtcNow, CpuUsagePercent: 1.5, TotalNetworkKBps: 8, AdapterNetworkKBps: new Dictionary<string, double>(),
        HasBattery: false, IsOnBattery: false, BatteryPercent: 80, RunningProcessNames: new HashSet<string>(),
        RawLastInputIdle: inputIdle, KeyboardIdle: inputIdle, MouseIdle: inputIdle, ControllerIdle: TimeSpan.MaxValue,
        HasConnectedController: false, CursorX: 0, CursorY: 0, LastCursorDeltaPx: 0, LastMouseMoveIgnoredAsJitter: false,
        ActiveAudioPlaybackApps: [], MaxAudioPeakLevel: 0, IsFullscreenAppActive: false, FullscreenAppName: null,
        UserNotificationStateText: "AcceptsNotifications", HasActiveExternalBlockingRequests: false,
        ActiveExternalRequestCallers: [], ActivePowerPlanGuid: null, ActivePowerPlanName: "Balanced",
        GpuUsagePercent: 1.0, IsGpuTelemetryAvailable: true, DiskIoMBps: 0.2, IsDiskTelemetryAvailable: true,
        ExternalRequests: [], TopCpuProcessName: null);
}
