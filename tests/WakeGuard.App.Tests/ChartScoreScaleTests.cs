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
}
