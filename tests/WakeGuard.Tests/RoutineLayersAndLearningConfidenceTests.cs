using System.Text.Json;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class RoutineLayersAndLearningConfidenceTests
{
    private static DateTimeOffset LocalAt(DateTime day, int hour, int minute = 0)
    {
        var dt = new DateTime(day.Year, day.Month, day.Day, hour, minute, 0, DateTimeKind.Local);
        return new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
    }

    /// <summary>Feeds every hour of every day in [start, start+days) with activity decided by <paramref name="isActive"/>.</summary>
    private static void Simulate(HeuristicBaselineTracker tracker, DateTime start, int days, Func<DateTime, int, bool> isActive)
    {
        for (var d = 0; d < days; d++)
        {
            var day = start.AddDays(d);
            for (var h = 0; h < 24; h++)
            {
                for (var m = 0; m < 60; m += 5)
                {
                    tracker.ObserveRoutineMinute(LocalAt(day, h, m), isActive(day, h), elapsedMinutes: 5.0);
                }
            }
        }
    }

    private static DateTime NextDay(DateTime from, DayOfWeek dow)
    {
        var d = from.Date;
        while (d.DayOfWeek != dow) d = d.AddDays(1);
        return d;
    }

    [Fact]
    public void WeekendMornings_LearnSeparatelyFromWeekdayMornings()
    {
        var start = NextDay(new DateTime(2026, 11, 2), DayOfWeek.Monday);
        var tracker = new HeuristicBaselineTracker(null, LocalAt(start, 0));

        // Weekdays: at the PC 09:00–12:59. Weekends: away all morning.
        Simulate(tracker, start, 14, (day, h) =>
            !HeuristicBaselineTracker.IsWeekend(LocalAt(day, 12)) && h is >= 9 and <= 12);

        var weekdayMorning = tracker.EvaluateRoutine(LocalAt(start.AddDays(14), 10));            // a Monday
        var weekendMorning = tracker.EvaluateRoutine(LocalAt(NextDay(start.AddDays(14), DayOfWeek.Saturday), 10));

        Assert.Equal(LearnedRoutineBand.PeakActive, weekdayMorning.Band);
        Assert.Equal(LearnedRoutineBand.QuietOffHours, weekendMorning.Band);
    }

    [Fact]
    public void ASingleDayOfWeek_CanLearnItsOwnHabit()
    {
        var start = NextDay(new DateTime(2026, 10, 5), DayOfWeek.Monday);
        var tracker = new HeuristicBaselineTracker(null, LocalAt(start, 0));

        // Friday evenings 19:00–22:59 at the PC; every other evening away.
        Simulate(tracker, start, 28, (day, h) => day.DayOfWeek == DayOfWeek.Friday && h is >= 19 and <= 22);

        var friday = tracker.EvaluateRoutine(LocalAt(NextDay(start.AddDays(28), DayOfWeek.Friday), 20));
        var thursday = tracker.EvaluateRoutine(LocalAt(NextDay(start.AddDays(28), DayOfWeek.Thursday), 20));

        Assert.Equal(LearnedRoutineBand.PeakActive, friday.Band);
        Assert.Contains("Friday", friday.Summary, StringComparison.Ordinal);
        Assert.NotEqual(LearnedRoutineBand.PeakActive, thursday.Band);
    }

    [Fact]
    public void OldSavedState_WithoutDayLayers_LoadsAndBehavesLikeTheCombinedRoutine()
    {
        var start = NextDay(new DateTime(2026, 11, 2), DayOfWeek.Monday);
        var legacy = new HeuristicBaselineTracker(null, LocalAt(start, 0));
        Simulate(legacy, start, 3, (_, h) => h is >= 9 and <= 17);

        // Simulate a file saved before day layers existed.
        var json = JsonSerializer.Serialize(new { legacy.State.Signals, legacy.State.Routine, legacy.State.CreatedUtc, legacy.State.LastSavedUtc });
        var loaded = JsonSerializer.Deserialize<HeuristicBaselineState>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var tracker = new HeuristicBaselineTracker(loaded, LocalAt(start.AddDays(3), 0));

        Assert.Equal(7, tracker.State.DayOfWeekRoutines.Count);
        for (var h = 0; h < 24; h++)
        {
            var at = LocalAt(start.AddDays(5), h); // a Saturday: no weekend data at all yet
            Assert.Equal(tracker.EvaluateRoutineForHour(h).Band, tracker.EvaluateRoutine(at).Band);
        }
    }

    [Fact]
    public void LearningConfidence_RisesSmoothly_WithNoCliff()
    {
        Assert.Equal(0.0, HeuristicBaselineTracker.LearningConfidence(0));
        Assert.InRange(HeuristicBaselineTracker.LearningConfidence(5), 0.45, 0.6);
        Assert.True(HeuristicBaselineTracker.LearningConfidence(20) >= 0.95);

        // The quiet floor's response to the same reading changes gradually around the old 20-minute mark.
        double StepAt(double priorQuietMinutes)
        {
            var tracker = new HeuristicBaselineTracker(null, DateTimeOffset.UnixEpoch);
            var rec = tracker.GetRecord(HeuristicBaselineTracker.KeyCpu);
            rec.QuietSampleMinutes = priorQuietMinutes;
            var before = rec.MedianP50;
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, before + 1.0, 2.5, 1.0, false, DateTimeOffset.UnixEpoch, []);
            return rec.MedianP50 - before;
        }

        var at19 = StepAt(19);
        var at21 = StepAt(21);
        Assert.True(at19 > 0 && at21 > 0);
        Assert.InRange(at21 / at19, 0.85, 1.0); // old behaviour: a ~70x drop at minute 20
        Assert.True(StepAt(600) < at21 / 10, "learning keeps slowing as evidence accumulates");
    }
}
