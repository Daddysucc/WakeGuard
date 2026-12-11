using Avalonia;
using WakeGuard.App.Controls;
using WakeGuard.Core.Models;

namespace WakeGuard.App.Tests;

public sealed class ChartSmoothingTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 4, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    private static List<ChartScorePoint> Minutes(Func<int, double> score, int count) =>
        Enumerable.Range(0, count).Select(i => new ChartScorePoint(T0.AddMinutes(i), score(i), false, HeuristicPhase.QuietObservation, null)).ToList();

    private static IReadOnlyList<SmoothedPoint> Smooth(List<ChartScorePoint> run) =>
        ChartSmoothing.Smooth(run, TimeSpan.FromSeconds(150), ChartSmoothing.SigmaFor(Day));

    [Fact]
    public void ASteadyScore_StaysExactlyWhereItIs()
    {
        var s = Smooth(Minutes(_ => 0.7, 120));
        Assert.All(s, p => Assert.Equal(0.7, p.Score, 6));
        Assert.All(s, p => Assert.Equal(0.7, p.High, 6));
    }

    [Fact]
    public void FlickeringUse_BecomesItsAverage_WhileTheBandKeepsTheRange()
    {
        // On and off every other minute, as in the chart's busy stretches
        var s = Smooth(Minutes(i => i % 2 == 0 ? 1.0 : 0.0, 240));
        var middle = s.Where(p => p.TimeUtc > T0.AddMinutes(60) && p.TimeUtc < T0.AddMinutes(180)).ToList();
        Assert.All(middle, p => Assert.InRange(p.Score, 0.4, 0.6));
        Assert.All(middle, p => Assert.True(p.High >= 0.95 && p.Low <= 0.05));
    }

    [Fact]
    public void AShortSpike_IsSoftenedInTheLine_ButKeptInTheBand()
    {
        var s = Smooth(Minutes(i => i == 60 ? 2.0 : 0.1, 120));
        Assert.True(s.Max(p => p.Score) < 0.6);
        Assert.True(s.Max(p => p.High) >= 1.8);
    }

    [Fact]
    public void ASustainedChange_StillReachesItsLevel()
    {
        // Idle for an hour, then an hour of steady work: the line gets there, not a blur halfway
        var s = Smooth(Minutes(i => i < 60 ? 0.0 : 1.2, 120));
        Assert.Equal(1.2, s.Last().Score, 2);
        Assert.Equal(0.0, s.First().Score, 2);
    }

    [Fact]
    public void TheCurve_NeverOvershootsThePointsItPassesThrough()
    {
        var pts = new List<Point> { new(0, 100), new(10, 100), new(20, 10), new(30, 10), new(40, 60), new(50, 55) };
        var controls = ChartSmoothing.MonotoneControls(pts);
        Assert.Equal(pts.Count - 1, controls.Count);
        for (var i = 0; i < controls.Count; i++)
        {
            var lo = Math.Min(pts[i].Y, pts[i + 1].Y);
            var hi = Math.Max(pts[i].Y, pts[i + 1].Y);
            Assert.InRange(controls[i].C1.Y, lo - 1e-9, hi + 1e-9);
            Assert.InRange(controls[i].C2.Y, lo - 1e-9, hi + 1e-9);
        }
    }

    [Theory]
    [InlineData(24, 540)]
    [InlineData(6, 135)]
    [InlineData(1, 120)]
    public void Reach_ScalesWithTheWindow(int hours, int expectedSeconds)
    {
        Assert.Equal(expectedSeconds, ChartSmoothing.SigmaFor(TimeSpan.FromHours(hours)).TotalSeconds, 0);
    }
}
