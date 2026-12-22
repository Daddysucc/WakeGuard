using WakeGuard.App.Controls;

namespace WakeGuard.App.Tests;

public sealed class ChartScoreScaleTests
{
    [Fact]
    public void Thresholds_SitInTheLinearBand_RegardlessOfPeak()
    {
        const double hold = 0.55, release = 0.28;
        var holdAtLowPeak = ChartScoreScale.Fraction(hold, hold, peakScore: 0.6);
        var holdAtHighPeak = ChartScoreScale.Fraction(hold, hold, peakScore: 40);

        Assert.Equal(holdAtLowPeak, holdAtHighPeak, 6);
        Assert.True(holdAtLowPeak < ChartScoreScale.LinearShare);
        Assert.True(ChartScoreScale.Fraction(release, hold) < holdAtLowPeak);
    }

    [Fact]
    public void AboveTheKnee_IsCompressedButStillRising_AndNeverExceedsTop()
    {
        const double hold = 0.55;
        var f1 = ChartScoreScale.Fraction(1.0, hold);
        var f2 = ChartScoreScale.Fraction(2.0, hold);
        var f4 = ChartScoreScale.Fraction(4.0, hold);

        Assert.True(f1 > ChartScoreScale.LinearShare);
        Assert.True(f2 > f1 && f4 > f2);
        Assert.True(f2 - f1 < f1, "doubling above the knee should move the line far less than the linear band");
        Assert.InRange(ChartScoreScale.Fraction(50, hold, peakScore: 50), 0.999, 1.0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    public void NonPositiveOrNaN_MapsToBottom(double score) =>
        Assert.Equal(0, ChartScoreScale.Fraction(score, 0.55));

    [Fact]
    public void NormalizedScale_MapsLinearlyOnZeroToOne_AndNormalizesLegacyScores()
    {
        const double hold = 0.45, release = 0.27;
        Assert.True(ChartScoreScale.IsNormalizedScale(hold, peakScore: 0.92));
        Assert.Equal(0.0, ChartScoreScale.Fraction(0.0, hold, 0.92), 6);
        Assert.Equal(release, ChartScoreScale.Fraction(release, hold, 0.92), 6);
        Assert.Equal(hold, ChartScoreScale.Fraction(hold, hold, 0.92), 6);
        Assert.Equal(1.0, ChartScoreScale.Fraction(1.0, hold, 0.92), 6);

        // Legacy spike (2.19 against old 0.65 hold) maps cleanly into (0.45, 1.00)
        var normalizedLegacy = WakeGuard.App.Services.AwakeHistoryBuilder.NormalizeScoreForChart(2.19, 0.65, hold);
        Assert.InRange(normalizedLegacy, hold + 0.01, 0.999);
        Assert.Equal(0.32, WakeGuard.App.Services.AwakeHistoryBuilder.NormalizeScoreForChart(0.32, 0.45, hold), 6);
    }

    [Fact]
    public void AwakeHistoryBuilder_DstSpringForward23HourDay_ReconstructsExactSleepSpanUtc()
    {
        var springTransition = TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), month: 3, day: 8);
        var fallTransition = TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 2, 0, 0), month: 11, day: 1);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2020, 1, 1),
            new DateTime(2030, 12, 31),
            TimeSpan.FromHours(1),
            springTransition,
            fallTransition);
        var eastern = TimeZoneInfo.CreateCustomTimeZone(
            "TestEastern",
            TimeSpan.FromHours(-5),
            "Test Eastern",
            "Test EST",
            "Test EDT",
            [rule]);

        var dstDay = new DateOnly(2026, 3, 8);
        var (dayStartUtc, dayEndUtc) = WakeGuard.Core.Services.DayTimelineService.GetLocalDayUtcBounds(dstDay, eastern);
        Assert.Equal(TimeSpan.FromHours(23), dayEndUtc - dayStartUtc);

        // Sleep from 01:00 EST (06:00Z) to 08:00 EDT (12:00Z)
        var sleepStartUtc = new DateTimeOffset(2026, 3, 8, 6, 0, 0, TimeSpan.Zero);
        var sleepEndUtc = new DateTimeOffset(2026, 3, 8, 12, 0, 0, TimeSpan.Zero);
        var ev = new WakeGuard.Core.Models.NormalizedSystemEvent(
            sleepEndUtc,
            WakeGuard.Core.Events.SystemEventParser.ProviderPowerTroubleshooter,
            1,
            WakeGuard.Core.Models.TimelineCategory.SleepResume,
            "Woke from sleep",
            string.Empty,
            SleepStartUtc: sleepStartUtc,
            WakeEndUtc: sleepEndUtc);

        var timeline = WakeGuard.Core.Services.DayTimelineService.BuildTimeline(
            dstDay, eastern, [], [], [ev], sleepEndUtc.AddHours(2));

        var built = WakeGuard.App.Services.AwakeHistoryBuilder.Build(
            dayStartUtc,
            dayEndUtc,
            [],
            [(dstDay, timeline.BarSegments)],
            eastern,
            fallbackHoldThreshold: 0.45,
            fallbackReleaseThreshold: 0.27);

        var asleep = Assert.Single(built.States, s => s.Kind == WakeGuard.App.Controls.ChartStateKind.Asleep);
        Assert.True((asleep.StartUtc - sleepStartUtc).Duration() <= TimeSpan.FromMinutes(1),
            $"Expected sleep start ~{sleepStartUtc:O}, got {asleep.StartUtc:O}");
        Assert.True((asleep.EndUtc - sleepEndUtc).Duration() <= TimeSpan.FromMinutes(1),
            $"Expected sleep end ~{sleepEndUtc:O}, got {asleep.EndUtc:O}");
    }
}
