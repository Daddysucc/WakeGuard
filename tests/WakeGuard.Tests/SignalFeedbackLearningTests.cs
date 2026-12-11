using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class SignalFeedbackLearningTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 4, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Objections_RaiseTrust_QuietSleeps_LowerIt_WithinBounds()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        var neutral = t.GetEffectiveWeight(HeuristicBaselineTracker.KeyCpu);

        t.RecordSignalFeedback([HeuristicBaselineTracker.KeyCpu], cared: true, T0);
        Assert.True(t.GetEffectiveWeight(HeuristicBaselineTracker.KeyCpu) > neutral);

        for (var i = 0; i < 30; i++)
        {
            t.RecordSignalFeedback([HeuristicBaselineTracker.KeyGpu], cared: true, T0.AddMinutes(i));
            t.RecordSignalFeedback([HeuristicBaselineTracker.KeyNetwork], cared: false, T0.AddMinutes(i));
        }
        Assert.Equal(1.5, t.GetRecord(HeuristicBaselineTracker.KeyGpu).FeedbackMultiplier, 3);
        Assert.Equal(0.5, t.GetRecord(HeuristicBaselineTracker.KeyNetwork).FeedbackMultiplier, 3);
    }

    [Fact]
    public void OldLessons_DriftBackTowardNeutral()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        for (var i = 0; i < 5; i++)
        {
            t.RecordSignalFeedback([HeuristicBaselineTracker.KeyCpu], cared: true, T0.AddMinutes(i));
        }
        var strong = t.GetRecord(HeuristicBaselineTracker.KeyCpu).FeedbackMultiplier;

        t.RecordSignalFeedback([HeuristicBaselineTracker.KeyCpu], cared: false, T0.AddDays(120));
        Assert.True(t.GetRecord(HeuristicBaselineTracker.KeyCpu).FeedbackMultiplier < 1.1, $"was {strong}");
    }

    [Fact]
    public void UnknownKeys_AreIgnored_AndReportListsTrust()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        Assert.Empty(t.RecordSignalFeedback(["Bogus"], cared: true, T0));
        Assert.Contains("Signal trust learned", t.FormatLearnedHabitsReport());
    }
}
