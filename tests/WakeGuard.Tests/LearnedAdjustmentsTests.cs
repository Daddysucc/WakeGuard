using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class LearnedAdjustmentsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 4, 14, 0, 0, TimeSpan.Zero);
    private const string Cpu = HeuristicBaselineTracker.KeyCpu;

    [Fact]
    public void ASignalTrustLesson_IsListed_AndUndoPutsTheOldTrustBack()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        t.RecordSignalFeedback([Cpu], cared: true, T0);

        var lesson = Assert.Single(t.GetLearnedAdjustments());
        Assert.Equal(LearnedAdjustmentKind.SignalTrust, lesson.Kind);
        Assert.Equal(Cpu, lesson.Subject);
        Assert.Contains("more", lesson.Description);
        Assert.True(t.GetFeedbackMultiplier(Cpu, T0) > 1.05);

        var undone = t.UndoLearnedAdjustment(lesson.Id, T0.AddMinutes(1));

        Assert.Single(undone);
        Assert.Empty(t.GetLearnedAdjustments());
        Assert.Equal(1.0, t.GetFeedbackMultiplier(Cpu, T0.AddMinutes(1)), 3);
    }

    [Fact]
    public void UndoingAnOlderLesson_AlsoUndoesLaterOnesAboutTheSameThing_ButNotOthers()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        t.RecordSignalFeedback([Cpu], cared: true, T0);
        t.RecordSignalFeedback([HeuristicBaselineTracker.KeyGpu], cared: true, T0.AddMinutes(1));
        t.RecordSignalFeedback([Cpu], cared: true, T0.AddMinutes(2));

        var listed = t.GetLearnedAdjustments();
        Assert.Equal(3, listed.Count);
        Assert.Equal(T0.AddMinutes(2), listed[0].AtUtc); // newest first
        var firstCpu = listed[^1];

        var undone = t.UndoLearnedAdjustment(firstCpu.Id, T0.AddMinutes(3));

        Assert.Equal(2, undone.Count);
        Assert.Equal(firstCpu.Id, undone[0].Id);
        var left = Assert.Single(t.GetLearnedAdjustments());
        Assert.Equal(HeuristicBaselineTracker.KeyGpu, left.Subject);
        Assert.Equal(1.0, t.GetFeedbackMultiplier(Cpu, T0.AddMinutes(3)), 3);
        Assert.True(t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyGpu, T0.AddMinutes(3)) > 1.05);
    }

    [Fact]
    public void AnAppYouCaredAbout_CanBeUndone_BackToUnknown()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        t.RecordAppFeedback(["Steam.exe"], cared: true, T0);
        t.RecordAppFeedback(["Steam.exe"], cared: true, T0.AddHours(1));
        Assert.Equal(AppCareVerdict.Protected, t.GetAppCare("steam"));

        var lesson = Assert.Single(t.GetLearnedAdjustments());
        Assert.Equal(LearnedAdjustmentKind.AppCare, lesson.Kind);
        Assert.Equal("steam", lesson.Subject);

        t.UndoLearnedAdjustment(lesson.Id, T0.AddHours(2));

        Assert.Equal(AppCareVerdict.Unknown, t.GetAppCare("steam"));
        // The evidence before the lesson (one objection) is kept: one more objection protects it again
        t.RecordAppFeedback(["steam"], cared: true, T0.AddHours(3));
        Assert.Equal(AppCareVerdict.Protected, t.GetAppCare("steam"));
    }

    [Fact]
    public void PatienceLessons_AreListedAndUndoable_ButGivingPatienceBackIsNotALesson()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        t.RecordAppSleepOutcome("vlc", cameStraightBack: true, T0);
        t.RecordAppSleepOutcome("vlc", cameStraightBack: false, T0.AddHours(1));
        t.RecordAppDisplayOutcome("vlc", premature: true, T0.AddHours(2));
        t.AddMediaPatience(T0.AddHours(3));

        var listed = t.GetLearnedAdjustments();
        Assert.Equal(
            [LearnedAdjustmentKind.MediaPatience, LearnedAdjustmentKind.AppDisplayPatience, LearnedAdjustmentKind.AppSleepPatience],
            listed.Select(a => a.Kind));

        foreach (var lesson in listed)
        {
            t.UndoLearnedAdjustment(lesson.Id, T0.AddHours(4));
        }

        Assert.Empty(t.GetLearnedAdjustments());
        Assert.Equal(0.0, t.GetAppPatienceMinutes("vlc", T0.AddHours(4)));
        Assert.Equal(0.0, t.GetAppDisplayPatienceMinutes("vlc", T0.AddHours(4)));
        Assert.Equal(0.0, t.GetMediaPatienceMinutes(T0.AddHours(4)));
    }

    [Fact]
    public void UndoingAnUnknownLesson_ChangesNothing()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        t.RecordSignalFeedback([Cpu], cared: true, T0);
        var before = t.GetFeedbackMultiplier(Cpu, T0);

        Assert.Empty(t.UndoLearnedAdjustment("no-such-id", T0));
        Assert.Single(t.GetLearnedAdjustments());
        Assert.Equal(before, t.GetFeedbackMultiplier(Cpu, T0), 6);
    }

    [Fact]
    public void TheListIsCapped_OldestDropOff()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        for (var i = 0; i < HeuristicBaselineTracker.MaxLearnedAdjustments + 10; i++)
        {
            t.AddMediaPatience(T0.AddDays(i * 60)); // far apart, so patience fades and each step counts
        }
        Assert.Equal(HeuristicBaselineTracker.MaxLearnedAdjustments, t.GetLearnedAdjustments().Count);
    }

    [Fact]
    public void Lessons_SurviveARestart_AndCanStillBeUndone()
    {
        using var db = new TempDatabaseFixture();
        var store = new SleepControlConfigStore(db.Store);
        var t = new HeuristicBaselineTracker(null, T0);
        t.RecordAppFeedback(["steam"], cared: true, T0);
        t.RecordAppFeedback(["steam"], cared: true, T0.AddHours(1));
        store.SaveHeuristicBaseline(t.State, T0.AddHours(1));

        var reloaded = new HeuristicBaselineTracker(store.LoadHeuristicBaseline(), T0.AddHours(2));
        var lesson = Assert.Single(reloaded.GetLearnedAdjustments());
        Assert.NotNull(lesson.BeforeAppCare);

        reloaded.UndoLearnedAdjustment(lesson.Id, T0.AddHours(2));
        Assert.Equal(AppCareVerdict.Unknown, reloaded.GetAppCare("steam"));
    }
}
