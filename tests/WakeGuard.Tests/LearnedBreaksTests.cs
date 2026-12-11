using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class LearnedBreaksTests
{
    private static DateTimeOffset LocalAt(DateTime day, int hour, int minute = 0)
    {
        var dt = new DateTime(day.Year, day.Month, day.Day, hour, minute, 0, DateTimeKind.Local);
        return new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
    }

    private static DateTime NextDay(DateTime from, DayOfWeek dow)
    {
        var d = from.Date;
        while (d.DayOfWeek != dow) d = d.AddDays(1);
        return d;
    }

    private static readonly DateTime Monday = NextDay(new DateTime(2026, 11, 2), DayOfWeek.Monday);

    /// <summary>Drives the tick-level tracker through one break: idle from <paramref name="start"/>, back after <paramref name="minutes"/>.</summary>
    private static RecordedAway? Break(HeuristicBaselineTracker t, DateTimeOffset start, double minutes, bool locked = false, bool game = false, bool media = false, bool call = false)
    {
        RecordedAway? result = null;
        for (var m = 0.0; m < minutes; m += 0.5)
        {
            var now = start.AddMinutes(m);
            result ??= t.ObserveAwayTick(now, TimeSpan.FromMinutes(m), locked, game, media, call);
        }
        var back = start.AddMinutes(minutes);
        return t.ObserveAwayTick(back.AddSeconds(2), TimeSpan.FromSeconds(2), false, game, false, false) ?? result;
    }

    [Fact]
    public void ABreak_IsMeasuredFromLastInputToReturn_AndFiledByContext()
    {
        var t = new HeuristicBaselineTracker(null, LocalAt(Monday, 8));
        var start = LocalAt(Monday, 10);

        var normal = Break(t, start, 12);
        Assert.NotNull(normal);
        Assert.Equal(AwayContext.Normal, normal!.Context);
        Assert.InRange(normal.Duration.TotalMinutes, 11.9, 12.1);

        Assert.Equal(AwayContext.Locked, Break(t, LocalAt(Monday, 11), 8, locked: true)!.Context);
        Assert.Equal(AwayContext.GameOpen, Break(t, LocalAt(Monday, 12), 8, game: true)!.Context);
        Assert.Equal(AwayContext.Media, Break(t, LocalAt(Monday, 13), 8, media: true)!.Context);
        Assert.Null(Break(t, LocalAt(Monday, 14), 8, call: true)); // on a call: you may have been there
        Assert.Null(t.State.PendingAway);
    }

    [Fact]
    public void ABreakSpanningASleep_CountsFullyOnceYouAreBack_ButNotTheWakeItself()
    {
        var t = new HeuristicBaselineTracker(null, LocalAt(Monday, 8));
        var start = LocalAt(Monday, 18);
        t.ObserveAwayTick(start.AddMinutes(3), TimeSpan.FromMinutes(3), false, false, false, false);
        t.ObserveAwayTick(start.AddMinutes(10), TimeSpan.FromMinutes(10), false, false, false, false);

        // PC sleeps; resumes 3h later. The resume resets idle, but input before the grace point is not a return.
        var resumed = start.AddHours(3);
        Assert.Null(t.ObserveAwayTick(resumed.AddSeconds(1), TimeSpan.FromSeconds(1), false, false, false, false, ignoreInputBeforeUtc: resumed.AddSeconds(5)));
        Assert.NotNull(t.State.PendingAway);

        var back = t.ObserveAwayTick(resumed.AddSeconds(30), TimeSpan.FromSeconds(1), false, false, false, false, ignoreInputBeforeUtc: resumed.AddSeconds(5));
        Assert.NotNull(back);
        Assert.InRange(back!.Duration.TotalMinutes, 180, 181);
    }

    [Fact]
    public void ABreak_IsDropped_WhenEvaluationPausedWhileYouUsedThePc()
    {
        var t = new HeuristicBaselineTracker(null, LocalAt(Monday, 8));
        var start = LocalAt(Monday, 9);
        t.ObserveAwayTick(start.AddMinutes(3), TimeSpan.FromMinutes(3), false, false, false, false);

        // Another mode ran for an hour; you were using the PC 20 minutes before Heuristic came back.
        var resumedEval = start.AddHours(1);
        Assert.Null(t.ObserveAwayTick(resumedEval, TimeSpan.FromMinutes(20), false, false, false, false));
        Assert.True(t.State.PendingAway is null || t.State.PendingAway.StartUtc > start);
    }

    [Fact]
    public void MixedBreaks_WaitPastTheShortOnes_ThenSleepPromptly()
    {
        var t = new HeuristicBaselineTracker(null, LocalAt(Monday, 8));
        // Weekday afternoons for two weeks: usually back in 6–9 min; sometimes gone for the rest of the day.
        for (var d = 0; d < 14; d++)
        {
            var day = Monday.AddDays(d);
            if (HeuristicBaselineTracker.IsWeekend(LocalAt(day, 12))) continue;
            foreach (var (h, minutes) in new[] { (13, 6.0), (14, 8.0), (15, 9.0), (16, 240.0) })
            {
                t.RecordAway(new RecordedAway(LocalAt(day, h), TimeSpan.FromMinutes(minutes), AwayContext.Normal), LocalAt(day, h));
            }
        }

        var target = t.EstimateAwayTarget(LocalAt(Monday.AddDays(14), 14), AwayContext.Normal, 25, 0.2, 5, 25);
        Assert.NotNull(target);
        Assert.True(target!.Confidence >= 0.9, $"confidence {target.Confidence}");
        Assert.InRange(target.TargetMinutes, 9.0, 13.0); // past the 6–9 min breaks, well short of the 25 min cap
    }

    [Fact]
    public void LongerUsualBreaks_GetMorePatience_AndNoDataMeansNoOpinion()
    {
        var t = new HeuristicBaselineTracker(null, LocalAt(Monday, 8));
        Assert.Null(t.EstimateAwayTarget(LocalAt(Monday, 12), AwayContext.Normal, 25, 0.2, 5, 25));

        for (var d = 0; d < 10; d++)
        {
            var day = Monday.AddDays(d);
            t.RecordAway(new RecordedAway(LocalAt(day, 12), TimeSpan.FromMinutes(18 + d % 3), AwayContext.Normal), LocalAt(day, 12, 30));
        }

        var lunch = t.EstimateAwayTarget(LocalAt(Monday.AddDays(10), 12), AwayContext.Normal, 25, 0.2, 5, 25);
        Assert.NotNull(lunch);
        Assert.True(lunch!.TargetMinutes >= 20, $"target {lunch.TargetMinutes}");
    }

    [Fact]
    public void GameLeftOpen_LearnsItsOwnPattern_PerDay()
    {
        var t = new HeuristicBaselineTracker(null, LocalAt(Monday, 8));
        // Fridays at 21:00 you leave a game paused ~25 min (a long break between matches); other weeknights you're done.
        for (var w = 0; w < 4; w++)
        {
            foreach (var d in Enumerable.Range(0, 7).Select(i => Monday.AddDays(w * 7 + i)))
            {
                var minutes = d.DayOfWeek == DayOfWeek.Friday ? 25.0 : 300.0;
                t.RecordAway(new RecordedAway(LocalAt(d, 21), TimeSpan.FromMinutes(minutes), AwayContext.GameOpen), LocalAt(d, 21));
            }
        }

        var friday = t.EstimateAwayTarget(LocalAt(NextDay(Monday.AddDays(28), DayOfWeek.Friday), 21), AwayContext.GameOpen, 25, 0.2, 7.5, 30);
        var tuesday = t.EstimateAwayTarget(LocalAt(NextDay(Monday.AddDays(28), DayOfWeek.Tuesday), 21), AwayContext.GameOpen, 25, 0.2, 7.5, 30);

        Assert.NotNull(friday);
        Assert.NotNull(tuesday);
        Assert.True(friday!.TargetMinutes > tuesday!.TargetMinutes + 10, $"friday {friday.TargetMinutes}, tuesday {tuesday.TargetMinutes}");
        Assert.Contains("Friday", friday.ContextLabel, StringComparison.Ordinal);
    }

    [Fact]
    public void HabitsReport_IsReadable()
    {
        var t = new HeuristicBaselineTracker(null, LocalAt(Monday, 0));
        for (var d = 0; d < 3; d++)
        {
            for (var h = 0; h < 24; h++)
            {
                for (var m = 0; m < 60; m += 5)
                {
                    var at = LocalAt(Monday.AddDays(d), h, m);
                    t.ObserveRoutineMinute(at, isUserActive: h is >= 9 and <= 17, 5.0, isGaming: h is 20 or 21, isMediaPlaying: h == 22);
                }
            }
            t.RecordAway(new RecordedAway(LocalAt(Monday.AddDays(d), 15), TimeSpan.FromMinutes(10), AwayContext.Normal), LocalAt(Monday.AddDays(d), 16));
        }

        var report = t.FormatLearnedHabitsReport();
        Assert.Contains("Usually at the PC", report, StringComparison.Ordinal);
        Assert.Contains("Mon  09–18", report, StringComparison.Ordinal);
        Assert.Contains("Usually gaming", report, StringComparison.Ordinal);
        Assert.Contains("Mon  20–22", report, StringComparison.Ordinal);
        Assert.Contains("Weekdays afternoon", report, StringComparison.Ordinal);
    }
}
