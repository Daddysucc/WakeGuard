using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using Xunit;

namespace WakeGuard.Tests;

public sealed class HeuristicHistoryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

    private static HeuristicEvaluationResult Eval(double score, HeuristicPhase phase = HeuristicPhase.BackgroundWork, string reason = "network download") =>
        new(phase, false, false, false, score, 0.65, 0.35,
            TimeSpan.Zero, TimeSpan.FromMinutes(15), null, null, false, 100,
            "summary", reason, null, null, [], []);

    [Fact]
    public void Store_KeepsHighestScoreOfEachMinute_WithThatSamplesLabel()
    {
        using var db = new TempDatabaseFixture();
        db.Store.RecordHeuristicSample(new HeuristicHistoryPoint(T0, 0.40, 0.65, 0.35, HeuristicPhase.BackgroundWork, false, "first"));
        db.Store.RecordHeuristicSample(new HeuristicHistoryPoint(T0, 0.90, 0.65, 0.35, HeuristicPhase.ActiveUse, true, "peak"));
        db.Store.RecordHeuristicSample(new HeuristicHistoryPoint(T0, 0.20, 0.60, 0.30, HeuristicPhase.QuietObservation, false, "later"));

        var point = Assert.Single(db.Store.GetHeuristicHistory(T0.AddMinutes(-1), T0.AddMinutes(1)));
        Assert.Equal(0.90, point.Score, 3);
        Assert.Equal("peak", point.Label);
        Assert.Equal(HeuristicPhase.ActiveUse, point.Phase);
        Assert.True(point.IsHolding);
        Assert.Equal(0.60, point.HoldThreshold, 3); // thresholds follow the latest sample
    }

    [Fact]
    public void Store_PrunesOldMinutes()
    {
        using var db = new TempDatabaseFixture();
        db.Store.RecordHeuristicSample(new HeuristicHistoryPoint(T0.AddDays(-8), 0.5, 0.65, 0.35, HeuristicPhase.Disarmed, false, null));
        db.Store.RecordHeuristicSample(new HeuristicHistoryPoint(T0, 0.5, 0.65, 0.35, HeuristicPhase.Disarmed, false, null));

        Assert.Equal(1, db.Store.PruneHeuristicHistoryOlderThan(T0.AddDays(-7)));
        Assert.Single(db.Store.GetHeuristicHistory(T0.AddDays(-30), T0.AddDays(1)));
    }

    [Fact]
    public void Recorder_WritesOnePointPerMinute_WithItsPeak()
    {
        using var db = new TempDatabaseFixture();
        var recorder = new HeuristicHistoryRecorder(db.Store);

        // Samples every 5 s across three minutes, with a spike in the middle minute
        for (var s = 0; s < 180; s += 5)
        {
            var score = s == 95 ? 1.2 : 0.3;
            recorder.Observe(Eval(score), isHolding: false, T0.AddSeconds(s));
        }

        recorder.Observe(Eval(0.1), isHolding: false, T0.AddMinutes(3)); // rolls the third minute over

        var history = db.Store.GetHeuristicHistory(T0, T0.AddMinutes(5));
        Assert.Equal(4, history.Count);
        Assert.Equal(0.3, history[0].Score, 3);
        Assert.Equal(1.2, history[1].Score, 3);
        Assert.Equal(0.3, history[2].Score, 3);
    }

    [Fact]
    public void DescribeDriver_NamesTheWorkAndTheProcess()
    {
        var eval = Eval(0.8) with { TopWorkProcessHint = "steam.exe" };
        Assert.Equal("Background work: network download (steam.exe)", HeuristicHistoryRecorder.DescribeDriver(eval));
        Assert.Equal("Keyboard input", HeuristicHistoryRecorder.DescribeDriver(Eval(0.9, HeuristicPhase.ActiveUse, "keyboard input")));
    }
}
