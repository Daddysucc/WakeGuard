using Avalonia;

namespace WakeGuard.App.Controls;

/// <summary>One plotted moment of the smoothed line: the averaged score, and the range the raw score spanned near it.</summary>
public readonly record struct SmoothedPoint(DateTimeOffset TimeUtc, double Score, double Low, double High);

/// <summary>
/// Turns the minute-by-minute work score into a line that shows the trend rather than every twitch: points are
/// grouped into buckets a couple of pixels wide, then averaged with a Gaussian weighting over time. The raw range
/// near each moment is kept as a band, so short spikes still show. Works on one unbroken run at a time, so it never
/// blurs across a sleep or a gap in the data.
/// </summary>
public static class ChartSmoothing
{
    /// <summary>How far the averaging reaches for a window of <paramref name="span"/>: ~9 min over 24h, ~2 min over 6h.</summary>
    public static TimeSpan SigmaFor(TimeSpan span) =>
        TimeSpan.FromSeconds(Math.Clamp(span.TotalSeconds / 160.0, 120.0, 600.0));

    public static IReadOnlyList<SmoothedPoint> Smooth(IReadOnlyList<ChartScorePoint> run, TimeSpan bucket, TimeSpan sigma)
    {
        if (run.Count == 0)
        {
            return [];
        }

        // Buckets: mean time and score, and the raw low and high, of the points in each
        var origin = run[0].TimeUtc;
        var bucketSeconds = Math.Max(1.0, bucket.TotalSeconds);
        var times = new List<double>();
        var sums = new List<double>();
        var counts = new List<int>();
        var lows = new List<double>();
        var highs = new List<double>();
        var timeSums = new List<double>();
        var currentIndex = long.MinValue;
        foreach (var p in run)
        {
            var t = (p.TimeUtc - origin).TotalSeconds;
            var index = (long)Math.Floor(t / bucketSeconds);
            if (index != currentIndex)
            {
                currentIndex = index;
                timeSums.Add(0);
                sums.Add(0);
                counts.Add(0);
                lows.Add(double.PositiveInfinity);
                highs.Add(double.NegativeInfinity);
            }
            var i = sums.Count - 1;
            timeSums[i] += t;
            sums[i] += p.Score;
            counts[i]++;
            lows[i] = Math.Min(lows[i], p.Score);
            highs[i] = Math.Max(highs[i], p.Score);
        }
        for (var i = 0; i < sums.Count; i++)
        {
            times.Add(timeSums[i] / counts[i]);
        }

        var n = times.Count;
        var sigmaSeconds = sigma.TotalSeconds;

        // The band keeps peaks: the highest and lowest raw score within half the reach, so a spike widens instead of
        // being averaged away; only its edges are then eased
        var envHigh = new double[n];
        var envLow = new double[n];
        for (var i = 0; i < n; i++)
        {
            envHigh[i] = highs[i];
            envLow[i] = lows[i];
            for (var j = i - 1; j >= 0 && times[i] - times[j] <= sigmaSeconds / 2; j--)
            {
                envHigh[i] = Math.Max(envHigh[i], highs[j]);
                envLow[i] = Math.Min(envLow[i], lows[j]);
            }
            for (var j = i + 1; j < n && times[j] - times[i] <= sigmaSeconds / 2; j++)
            {
                envHigh[i] = Math.Max(envHigh[i], highs[j]);
                envLow[i] = Math.Min(envLow[i], lows[j]);
            }
        }

        var result = new SmoothedPoint[n];
        for (var i = 0; i < n; i++)
        {
            double score, low, high;
            if (sigmaSeconds <= 0 || n == 1)
            {
                score = sums[i] / counts[i];
                low = lows[i];
                high = highs[i];
            }
            else
            {
                // The line: every point weighted by how near it is in time. The band: the widened extremes, eased lightly
                double ws = 0, wsum = 0, bl = 0, bh = 0, bw = 0;
                for (var j = i; j >= 0 && times[i] - times[j] <= 3 * sigmaSeconds; j--) Add(j);
                for (var j = i + 1; j < n && times[j] - times[i] <= 3 * sigmaSeconds; j++) Add(j);
                score = ws / wsum;
                low = bl / bw;
                high = bh / bw;

                void Add(int j)
                {
                    var d = times[j] - times[i];
                    var g = Math.Exp(-d * d / (2 * sigmaSeconds * sigmaSeconds));
                    ws += g * sums[j];
                    wsum += g * counts[j];
                    var edge = sigmaSeconds / 4;
                    var gb = Math.Exp(-d * d / (2 * edge * edge));
                    bl += gb * envLow[j];
                    bh += gb * envHigh[j];
                    bw += gb;
                }
            }
            result[i] = new SmoothedPoint(origin.AddSeconds(times[i]), score, Math.Min(low, score), Math.Max(high, score));
        }
        return result;
    }

    /// <summary>
    /// Control points for a smooth curve through <paramref name="points"/> that never overshoots them (monotone cubic,
    /// Fritsch–Carlson), so the line can't dip below zero or rise past a peak that wasn't there. One pair per segment.
    /// </summary>
    public static IReadOnlyList<(Point C1, Point C2)> MonotoneControls(IReadOnlyList<Point> points)
    {
        var n = points.Count;
        if (n < 2)
        {
            return [];
        }
        var dx = new double[n - 1];
        var slope = new double[n - 1];
        for (var i = 0; i < n - 1; i++)
        {
            dx[i] = points[i + 1].X - points[i].X;
            slope[i] = dx[i] > 0 ? (points[i + 1].Y - points[i].Y) / dx[i] : 0;
        }
        var m = new double[n];
        m[0] = slope[0];
        m[n - 1] = slope[n - 2];
        for (var i = 1; i < n - 1; i++)
        {
            m[i] = slope[i - 1] * slope[i] <= 0 ? 0 : (slope[i - 1] + slope[i]) / 2;
        }
        for (var i = 0; i < n - 1; i++)
        {
            if (slope[i] == 0)
            {
                m[i] = 0;
                m[i + 1] = 0;
                continue;
            }
            var a = m[i] / slope[i];
            var b = m[i + 1] / slope[i];
            var s = a * a + b * b;
            if (s > 9)
            {
                var tau = 3 / Math.Sqrt(s);
                m[i] = tau * a * slope[i];
                m[i + 1] = tau * b * slope[i];
            }
        }
        var controls = new (Point, Point)[n - 1];
        for (var i = 0; i < n - 1; i++)
        {
            var h = dx[i] / 3;
            controls[i] = (
                new Point(points[i].X + h, points[i].Y + m[i] * h),
                new Point(points[i + 1].X - h, points[i + 1].Y - m[i + 1] * h));
        }
        return controls;
    }
}
