using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class SignalFeedbackLearningTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 4, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Objections_RaiseTrust_QuietSleeps_LowerIt_WithinBounds()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        var neutral = t.GetEffectiveWeight(HeuristicBaselineTracker.KeyCpu, T0);

        t.RecordSignalFeedback([HeuristicBaselineTracker.KeyCpu], cared: true, T0);
        Assert.True(t.GetEffectiveWeight(HeuristicBaselineTracker.KeyCpu, T0) > neutral);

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
    public void OldLessons_DriftBackOnRead_WithoutAnyNewFeedback()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        for (var i = 0; i < 5; i++)
        {
            t.RecordSignalFeedback([HeuristicBaselineTracker.KeyCpu], cared: true, T0.AddMinutes(i));
        }
        var last = T0.AddMinutes(4);
        var fresh = t.GetEffectiveWeight(HeuristicBaselineTracker.KeyCpu, last);
        var aged = t.GetEffectiveWeight(HeuristicBaselineTracker.KeyCpu, last.AddDays(60));
        var old = t.GetEffectiveWeight(HeuristicBaselineTracker.KeyCpu, last.AddDays(240));

        Assert.Equal(1.5, t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyCpu, last), 3);
        // One time constant (60 days) keeps e^-1 of the lesson: 1 + 0.5 / e
        Assert.Equal(1.0 + 0.5 * Math.Exp(-1), t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyCpu, last.AddDays(60)), 3);
        Assert.True(fresh > aged && aged > old, $"fresh {fresh}, aged {aged}, old {old}");
        Assert.True(t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyCpu, last.AddDays(240)) < 1.02);
        // Reading never rewrites the stored lesson
        Assert.Equal(1.5, t.GetRecord(HeuristicBaselineTracker.KeyCpu).FeedbackMultiplier, 3);
    }

    [Fact]
    public void NewFeedback_StartsFromTheDriftedValue()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        for (var i = 0; i < 5; i++)
        {
            t.RecordSignalFeedback([HeuristicBaselineTracker.KeyCpu], cared: true, T0.AddMinutes(i));
        }
        var later = T0.AddMinutes(4).AddDays(60);
        var drifted = t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyCpu, later);

        t.RecordSignalFeedback([HeuristicBaselineTracker.KeyCpu], cared: false, later);

        Assert.Equal(drifted - 0.05, t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyCpu, later), 3);
    }

    [Fact]
    public void Credit_IsProportionalToEachSignalsActivity()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        var activity = new Dictionary<string, double>
        {
            [HeuristicBaselineTracker.KeyGpu] = 2.0,      // busiest: full step
            [HeuristicBaselineTracker.KeyCpu] = 1.0,      // half as busy: half a step
            [HeuristicBaselineTracker.KeyNetwork] = 0.2,  // barely busy: the minimum quarter step
        };

        t.RecordSignalFeedback(activity, cared: true, T0);

        // Sum-normalized blame splitting: total activity = 2.0 + 1.0 + 0.2 = 3.2 (shares sum to 1.0)
        Assert.Equal(1.0 + 0.10 * (2.0 / 3.2), t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyGpu, T0), 3);
        Assert.Equal(1.0 + 0.10 * (1.0 / 3.2), t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyCpu, T0), 3);
        Assert.Equal(1.0 + 0.10 * (0.2 / 3.2), t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyNetwork, T0), 3);
        Assert.Equal(1.0, t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyDiskIo, T0), 3);

        t.RecordSignalFeedback(activity, cared: false, T0);

        Assert.Equal(1.0 + 0.05 * (2.0 / 3.2), t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyGpu, T0), 3);
        Assert.Equal(1.0 + 0.05 * (1.0 / 3.2), t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyCpu, T0), 3);
        Assert.Equal(1.0 + 0.05 * (0.2 / 3.2), t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyNetwork, T0), 3);
    }

    [Fact]
    public void UnknownKeys_AreIgnored_AndReportListsTrust()
    {
        var t = new HeuristicBaselineTracker(null, T0);
        Assert.Empty(t.RecordSignalFeedback(["Bogus"], cared: true, T0));
        // An unknown key doesn't count as the busiest signal and shrink the real ones' share
        t.RecordSignalFeedback(new Dictionary<string, double> { ["Bogus"] = 2.5, [HeuristicBaselineTracker.KeyCpu] = 0.5 }, cared: true, T0);
        Assert.Equal(1.10, t.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyCpu, T0), 3);
        Assert.Contains("Signal trust learned", t.FormatLearnedHabitsReport());
    }
}
