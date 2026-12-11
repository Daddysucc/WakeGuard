using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class HabitChangeAdaptationTests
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

    private static bool Weekday(DateTime day) => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    [Fact]
    public void NewEveningHabit_StopsEarlySleepWithinDays()
    {
        var start = NextDay(new DateTime(2026, 9, 7), DayOfWeek.Monday);
        var tracker = new HeuristicBaselineTracker(null, LocalAt(start, 0));

        // Three weeks: weekdays at the PC 09:00–16:59 only; evenings always away
        Simulate(tracker, start, 21, (day, h) => Weekday(day) && h is >= 9 and <= 16);
        var before = tracker.EvaluateRoutine(LocalAt(start.AddDays(21), 22));
        Assert.Equal(LearnedRoutineBand.QuietOffHours, before.Band);

        // Then a new habit: weekday evenings at the PC as well (Mon–Thu)
        Simulate(tracker, start.AddDays(21), 4, (day, h) => h is >= 9 and <= 16 or >= 20 and <= 23);
        var after = tracker.EvaluateRoutine(LocalAt(start.AddDays(25), 22)); // Friday 22:00

        Assert.NotEqual(LearnedRoutineBand.QuietOffHours, after.Band);
        Assert.True(after.ActiveRatio > before.ActiveRatio + 0.1, $"{before.ActiveRatio:0.00} -> {after.ActiveRatio:0.00}");
        Assert.Contains("Lately (last few days override", tracker.FormatLearnedHabitsReport());
    }

    [Fact]
    public void StableHabits_AreNotShiftedByTheRecentLayer()
    {
        var start = NextDay(new DateTime(2026, 9, 7), DayOfWeek.Monday);
        var tracker = new HeuristicBaselineTracker(null, LocalAt(start, 0));
        Simulate(tracker, start, 28, (day, h) => Weekday(day) && h is >= 9 and <= 16);

        Assert.Equal(LearnedRoutineBand.QuietOffHours, tracker.EvaluateRoutine(LocalAt(start.AddDays(28), 22)).Band);
        Assert.Contains("Lately: your last few days match", tracker.FormatLearnedHabitsReport());
    }

    [Fact]
    public void BreaksThatKeepRunningLonger_TriggerRelearning()
    {
        // Used to come back from afternoon breaks after ~20 min; now leaves for an hour or more
        var monday = NextDay(new DateTime(2026, 9, 7), DayOfWeek.Monday);
        var t = new HeuristicBaselineTracker(null, LocalAt(monday, 0));
        for (var d = 0; d < 14; d++)
        {
            var day = monday.AddDays(d);
            t.RecordAway(new RecordedAway(LocalAt(day, 14), TimeSpan.FromMinutes(20), AwayContext.Normal), LocalAt(day, 14, 30));
            t.RecordAway(new RecordedAway(LocalAt(day, 14, 40), TimeSpan.FromMinutes(20), AwayContext.Normal), LocalAt(day, 15));
        }
        Assert.Empty(t.DrainAdaptationNotes());
        var before = t.EstimateAwayTarget(LocalAt(monday.AddDays(14), 14), AwayContext.Normal, 25, 0.6, 5, 60)!;

        for (var d = 14; d < 22; d++)
        {
            var day = monday.AddDays(d);
            t.RecordAway(new RecordedAway(LocalAt(day, 14), TimeSpan.FromMinutes(90), AwayContext.Normal), LocalAt(day, 16));
        }

        var notes = t.DrainAdaptationNotes();
        Assert.Contains(notes, n => n.Contains("longer", StringComparison.Ordinal));
        // Against 28 old short breaks, waiting ~20 min would still look right without re-learning
        var after = t.EstimateAwayTarget(LocalAt(monday.AddDays(22), 14), AwayContext.Normal, 25, 0.6, 5, 60)!;
        // Without re-learning the old ~20 min breaks would still hold the wait near 19 min
        Assert.True(before.TargetMinutes >= 20 && after.TargetMinutes <= 8, $"{before.TargetMinutes} -> {after.TargetMinutes}");
        Assert.Contains("Breaks re-learned", t.FormatLearnedHabitsReport());
    }
}
