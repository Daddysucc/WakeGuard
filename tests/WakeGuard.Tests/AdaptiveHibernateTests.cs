using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class AdaptiveHibernateTests
{
    private static DateTimeOffset LocalAt(DateTime day, int hour, int minute = 0)
    {
        var dt = new DateTime(day.Year, day.Month, day.Day, hour, minute, 0, DateTimeKind.Local);
        return new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
    }

    private static readonly DateTime Day0 = new(2026, 9, 7);

    private static SystemTelemetrySnapshot Snap(DateTimeOffset now, double idleMinutes, bool battery, bool onBattery)
    {
        var idle = TimeSpan.FromMinutes(idleMinutes);
        return new SystemTelemetrySnapshot(
            SampledUtc: now, CpuUsagePercent: 1.5, TotalNetworkKBps: 8.0, AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: battery, IsOnBattery: onBattery, BatteryPercent: 80, RunningProcessNames: new HashSet<string>(),
            RawLastInputIdle: idle, KeyboardIdle: idle, MouseIdle: idle, ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false, CursorX: 0, CursorY: 0, LastCursorDeltaPx: 0, LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: [], MaxAudioPeakLevel: 0, IsFullscreenAppActive: false, FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications", HasActiveExternalBlockingRequests: false,
            ActiveExternalRequestCallers: [], ActivePowerPlanGuid: null, ActivePowerPlanName: "Balanced",
            GpuUsagePercent: 1.0, IsGpuTelemetryAvailable: true, DiskIoMBps: 0.2, IsDiskTelemetryAvailable: true,
            ExternalRequests: []);
    }

    /// <summary>Evenings: you step away for ~10 min; at 23:00 you leave for the night (~9h).</summary>
    private static HeuristicBaselineTracker Learned()
    {
        var t = new HeuristicBaselineTracker(null, LocalAt(Day0, 0));
        for (var d = 0; d < 21; d++)
        {
            var day = Day0.AddDays(d);
            t.RecordAway(new RecordedAway(LocalAt(day, 20), TimeSpan.FromMinutes(10), AwayContext.Normal), LocalAt(day, 20, 15));
            t.RecordAway(new RecordedAway(LocalAt(day, 23), TimeSpan.FromHours(9), AwayContext.Normal), LocalAt(day.AddDays(1), 8));
        }
        return t;
    }

    [Fact]
    public void StayAwayEstimate_KnowsANightFromAQuickBreak()
    {
        var t = Learned();
        var night = t.EstimateStayAway(LocalAt(Day0.AddDays(21), 23), AwayContext.Normal, 20, 3 * 60)!;
        var evening = t.EstimateStayAway(LocalAt(Day0.AddDays(21), 20), AwayContext.Normal, 5, 3 * 60)!;

        Assert.True(night.Probability >= 0.9, $"night {night.Probability:0.00}");
        Assert.True(night.MedianRemainingMinutes >= 6 * 60, $"night median {night.MedianRemainingMinutes:0}");
        Assert.True(evening.Probability < 0.3, $"evening {evening.Probability:0.00}");
    }

    [Fact]
    public void OnBattery_PrefersHibernate_ForTheNight_ButNotAQuickBreak_PluggedIn_OrOnADesktop()
    {
        var cfg = new HeuristicConfig();
        var night = LocalAt(Day0.AddDays(21), 23, 25);

        var laptop = new HeuristicAutoSleepEvaluator(Learned());
        laptop.Reset(night.AddMinutes(-25));
        laptop.Evaluate(cfg, Snap(night, 25, battery: true, onBattery: true), night);
        Assert.True(laptop.PreferHibernateNow, laptop.HibernateReason);
        Assert.True(laptop.ExpectedMinutesUntilBack >= 6 * 60);

        var desktop = new HeuristicAutoSleepEvaluator(Learned());
        desktop.Reset(night.AddMinutes(-25));
        desktop.Evaluate(cfg, Snap(night, 25, battery: false, onBattery: false), night);
        Assert.False(desktop.PreferHibernateNow);

        var pluggedIn = new HeuristicAutoSleepEvaluator(Learned());
        pluggedIn.Reset(night.AddMinutes(-25));
        pluggedIn.Evaluate(cfg, Snap(night, 25, battery: true, onBattery: false), night);
        Assert.False(pluggedIn.PreferHibernateNow);

        var evening = LocalAt(Day0.AddDays(21), 20, 6);
        var laptop2 = new HeuristicAutoSleepEvaluator(Learned());
        laptop2.Reset(evening.AddMinutes(-6));
        laptop2.Evaluate(cfg, Snap(evening, 6, battery: true, onBattery: true), evening);
        Assert.False(laptop2.PreferHibernateNow);
    }

    [Fact]
    public void ComingBackSoonAfterAHibernate_MakesItMoreCareful()
    {
        var t = Learned();
        var eval = new HeuristicAutoSleepEvaluator(t);
        var at = LocalAt(Day0.AddDays(21), 23, 30);
        eval.NoteSleepExecuted(at, hibernated: true);
        eval.BeginPostWakeObservation(null, at.AddMinutes(20));
        Assert.Equal(1.0, t.GetHibernateCaution(at.AddMinutes(20)), 3);
    }

    [Fact]
    public void AdaptiveHibernateOnAc_DefaultsFalse_EscalatesWhenOptedIn_AndFallsBackIfUnavailable()
    {
        var defaultCfg = new HeuristicConfig();
        Assert.False(defaultCfg.AdaptiveHibernateOnAc);

        var optInCfg = new HeuristicConfig { AdaptiveHibernate = true, AdaptiveHibernateOnAc = true };
        var night = LocalAt(Day0.AddDays(21), 23, 25);

        // AC desktop with opt-in and Hibernate available -> escalates to Hibernate with plain-English AC explainability
        var desktop = new HeuristicAutoSleepEvaluator(Learned());
        desktop.Reset(night.AddMinutes(-25));
        var res = desktop.Evaluate(optInCfg, Snap(night, 25, battery: false, onBattery: false), night, isModernStandbyS0ix: false, isHibernateAvailable: true);
        Assert.True(desktop.PreferHibernateNow, desktop.HibernateReason);
        Assert.Contains("AC power", desktop.HibernateReason, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(res.WaitReceipt);
        Assert.Contains(res.WaitReceipt!.Factors, f => f.Label.Contains("Adaptive Hibernate (AC)", StringComparison.Ordinal));
        Assert.Contains("hibernate instead of sleep on AC power", res.Narrative!.YourRoutine, StringComparison.OrdinalIgnoreCase);

        // AC desktop with opt-in but Hibernate unavailable -> falls back cleanly to Sleep
        var noHib = new HeuristicAutoSleepEvaluator(Learned());
        noHib.Reset(night.AddMinutes(-25));
        noHib.Evaluate(optInCfg, Snap(night, 25, battery: false, onBattery: false), night, isModernStandbyS0ix: false, isHibernateAvailable: false);
        Assert.False(noHib.PreferHibernateNow);

        // Laptop plugged in with opt-in -> also escalates to Hibernate
        var pluggedIn = new HeuristicAutoSleepEvaluator(Learned());
        pluggedIn.Reset(night.AddMinutes(-25));
        pluggedIn.Evaluate(optInCfg, Snap(night, 25, battery: true, onBattery: false), night, isModernStandbyS0ix: false, isHibernateAvailable: true);
        Assert.True(pluggedIn.PreferHibernateNow, pluggedIn.HibernateReason);
    }
}
