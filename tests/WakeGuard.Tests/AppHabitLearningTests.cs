using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class AppHabitLearningTests
{
    private static DateTimeOffset LocalAt(DateTime day, int hour, int minute = 0)
    {
        var dt = new DateTime(day.Year, day.Month, day.Day, hour, minute, 0, DateTimeKind.Local);
        return new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
    }

    private static readonly DateTime Day0 = new(2026, 9, 7);

    [Fact]
    public void TheAppInFront_IsRememberedWithTheBreak()
    {
        var t = new HeuristicBaselineTracker(null, LocalAt(Day0, 9));
        var start = LocalAt(Day0, 10);
        RecordedAway? rec = null;
        for (var m = 0.0; m <= 20; m += 0.5)
        {
            rec ??= t.ObserveAwayTick(start.AddMinutes(m), TimeSpan.FromMinutes(m), false, false, false, false, foregroundApp: @"C:\Apps\Code.exe");
        }
        rec ??= t.ObserveAwayTick(start.AddMinutes(20.5), TimeSpan.FromSeconds(5), false, false, false, false, foregroundApp: "Code.exe");
        Assert.NotNull(rec);
        Assert.Equal("code", rec!.App);
    }

    [Fact]
    public void AnAppsOwnBreakHabits_SteerTheWait()
    {
        var t = new HeuristicBaselineTracker(null, LocalAt(Day0, 9));
        for (var d = 0; d < 14; d++)
        {
            var day = Day0.AddDays(d);
            // Usually back from afternoon breaks in ~8 min...
            t.RecordAway(new RecordedAway(LocalAt(day, 14), TimeSpan.FromMinutes(8), AwayContext.Normal, "code"), LocalAt(day, 14, 10));
            // ...but a render left in front means you're gone for an hour and a half
            t.RecordAway(new RecordedAway(LocalAt(day, 15), TimeSpan.FromMinutes(90), AwayContext.Normal, "blender"), LocalAt(day, 17));
            t.RecordAway(new RecordedAway(LocalAt(day, 14, 30), TimeSpan.FromMinutes(8), AwayContext.Normal), LocalAt(day, 14, 40));
        }

        var when = LocalAt(Day0.AddDays(14), 14);
        var withCode = t.EstimateAwayTarget(when, AwayContext.Normal, 25, 0.2, 5, 60, "code")!;
        var withBlender = t.EstimateAwayTarget(when, AwayContext.Normal, 25, 0.2, 5, 60, "Blender.exe")!;

        Assert.True(withBlender.TargetMinutes < withCode.TargetMinutes, $"blender {withBlender.TargetMinutes} vs code {withCode.TargetMinutes}");
        Assert.Contains("blender", withBlender.ContextLabel, StringComparison.Ordinal);
        Assert.Contains("blender:", t.FormatLearnedHabitsReport(), StringComparison.Ordinal);
    }

    [Fact]
    public void ComingStraightBack_EarnsPatience_ThatFades()
    {
        var now = LocalAt(Day0, 12);
        var t = new HeuristicBaselineTracker(null, now);
        t.RecordAppSleepOutcome("excel.exe", cameStraightBack: true, now);
        t.RecordAppSleepOutcome("excel", cameStraightBack: true, now);
        Assert.Equal(2 * HeuristicBaselineTracker.AppPatienceStepMinutes, t.GetAppPatienceMinutes("EXCEL.EXE", now), 3);

        t.RecordAppSleepOutcome("excel", cameStraightBack: false, now);
        Assert.Equal(3.5, t.GetAppPatienceMinutes("excel", now), 3);
        Assert.True(t.GetAppPatienceMinutes("excel", now.AddDays(60)) < 1.0);
        Assert.Equal(0.0, t.GetAppPatienceMinutes("notepad", now));
    }

    [Fact]
    public void DisplayOff_LearnsFromReadingPauses_AndPerAppPrematureDisplayOffs()
    {
        var now = LocalAt(Day0, 9);
        var t = new HeuristicBaselineTracker(null, now);
        for (var d = 0; d < 14; d++)
        {
            var day = Day0.AddDays(d);
            // Often idle 3–5 min (reading) and then back with the same app in front
            foreach (var m in new[] { 3.0, 4.0, 5.0, 4.0 })
                t.RecordAway(new RecordedAway(LocalAt(day, 11), TimeSpan.FromMinutes(m), AwayContext.Normal, "acrord32"), LocalAt(day, 11, 10));
        }
        var display = t.EstimateAwayTarget(LocalAt(Day0.AddDays(14), 11), AwayContext.Normal, HeuristicAutoSleepEvaluator.DisplayLookAheadMinutes, HeuristicAutoSleepEvaluator.DisplayReturnProbability, 2.0, 30.0, "acrord32")!;
        Assert.True(display.TargetMinutes >= 5.0, $"display waits {display.TargetMinutes}m"); // past the reading pauses

        t.RecordAppDisplayOutcome("AcroRd32.exe", premature: true, now);
        t.RecordAppDisplayOutcome("acrord32", premature: true, now);
        Assert.Equal(2 * HeuristicBaselineTracker.AppDisplayPatienceStepMinutes, t.GetAppDisplayPatienceMinutes("acrord32", now), 3);
        t.RecordAppDisplayOutcome("acrord32", premature: false, now);
        Assert.Equal(1.8, t.GetAppDisplayPatienceMinutes("acrord32", now), 3);
        Assert.Contains("acrord32:", t.FormatLearnedHabitsReport(), StringComparison.Ordinal);
    }
}
