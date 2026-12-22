using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using WakeGuard.Core.Models;

namespace WakeGuard.App.Controls;

/// <summary>One minute of the heuristic's judgement, as plotted.</summary>
public sealed record ChartScorePoint(DateTimeOffset TimeUtc, double Score, bool IsHolding, HeuristicPhase Phase, string? Label);

/// <summary>What the PC was doing over a span of time, for the strip under the chart.</summary>
public enum ChartStateKind
{
    Asleep,
    PoweredOff,
    YouActive,
    Gaming,
    BackgroundWork,
    Idle,
    Blocked,
    Awake
}

public sealed record ChartStateSpan(DateTimeOffset StartUtc, DateTimeOffset EndUtc, ChartStateKind Kind, string Description);

/// <summary>A moment worth pointing at: the PC slept or woke, or WakeGuard stepped in.</summary>
public sealed record ChartMarker(DateTimeOffset TimeUtc, string Title, string Detail);

public sealed record AwakeHistoryData(
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    IReadOnlyList<ChartScorePoint> Points,
    double HoldThreshold,
    double ReleaseThreshold,
    IReadOnlyList<ChartStateSpan> States,
    IReadOnlyList<ChartMarker> Markers,
    IReadOnlyList<ChartStateSpan>? ScreenOff = null);

/// <summary>
/// The dashboard's "last hours" chart, drawn in Afterglow's style: a glowing line with a soft fill for the
/// heuristic's work score, dashed lines for the hold and release thresholds, guides for sleeps and wakes, and a
/// strip of states along the bottom. Hovering shows what was going on at that minute, drawn inside the chart
/// (no tooltip, so nothing closes while the data refreshes).
/// </summary>
public sealed class AwakeHistoryChart : Control
{
    public static readonly StyledProperty<AwakeHistoryData?> DataProperty =
        AvaloniaProperty.Register<AwakeHistoryChart, AwakeHistoryData?>(nameof(Data));

    private const double GuideLabelHeight = 30;
    private const double AxisHeight = 22;
    private const double StripHeight = 22;
    private const double StripGap = 6;
    private const double ScreenLaneHeight = 12;
    private const double ScreenLaneGap = 4;
    private const double SidePadding = 8;
    private static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(3);

    private double? _hoverX;

    // The smoothed runs for the current data and width (hovering redraws often; the data changes about once a minute)
    private (AwakeHistoryData Data, double Width, List<IReadOnlyList<SmoothedPoint>> Runs)? _smoothed;

    private List<IReadOnlyList<SmoothedPoint>> SmoothedRuns(AwakeHistoryData data, double plotWidth)
    {
        if (_smoothed is { } c && ReferenceEquals(c.Data, data) && Math.Abs(c.Width - plotWidth) < 0.5)
        {
            return c.Runs;
        }
        var span = data.EndUtc - data.StartUtc;
        var bucket = TimeSpan.FromSeconds(span.TotalSeconds / Math.Max(40, plotWidth / 2));
        var sigma = ChartSmoothing.SigmaFor(span);
        var runs = SplitRuns(data.Points).Where(r => r.Count > 0).Select(r => ChartSmoothing.Smooth(r, bucket, sigma)).ToList();
        _smoothed = (data, plotWidth, runs);
        return runs;
    }

    static AwakeHistoryChart()
    {
        AffectsRender<AwakeHistoryChart>(DataProperty);
    }

    public AwakeHistoryChart()
    {
        ClipToBounds = false;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public AwakeHistoryData? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _hoverX = e.GetPosition(this).X;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hoverX = null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext ctx)
    {
        var data = Data;
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (data is null || w < 80 || h < 120 || data.EndUtc <= data.StartUtc)
        {
            return;
        }

        // Hit-testing needs a background
        ctx.FillRectangle(Brushes.Transparent, new Rect(0, 0, w, h));

        var left = SidePadding;
        var right = w - SidePadding;
        var plotTop = GuideLabelHeight;
        var stripTop = h - StripHeight;
        var laneTop = stripTop - ScreenLaneGap - ScreenLaneHeight;
        var axisTop = laneTop - StripGap - AxisHeight;
        var plotBottom = axisTop - 4;
        var span = (data.EndUtc - data.StartUtc).TotalSeconds;

        double X(DateTimeOffset t) => left + (right - left) * Math.Clamp((t - data.StartUtc).TotalSeconds / span, 0, 1);
        DateTimeOffset T(double x) => data.StartUtc + TimeSpan.FromSeconds(span * Math.Clamp((x - left) / (right - left), 0, 1));

        var smoothed = SmoothedRuns(data, right - left);
        // Scale to the band's top, not the raw peak, so one spike doesn't squash the rest of the chart
        var peakScore = smoothed.Count == 0 ? 0 : smoothed.SelectMany(r => r).Max(p => p.High);
        double Y(double score) => plotBottom - (plotBottom - plotTop) * ChartScoreScale.Fraction(score, data.HoldThreshold, peakScore);

        var accent = Color("AccentColor", Avalonia.Media.Color.FromRgb(0x7A, 0x9C, 0xF0));
        var warn = BrushColor("StatusWarnBrush", Avalonia.Media.Color.FromRgb(0xE0, 0xA0, 0x50));
        var ok = BrushColor("StatusOkBrush", Avalonia.Media.Color.FromRgb(0x6C, 0xC0, 0x8C));
        var bad = BrushColor("StatusBadBrush", Avalonia.Media.Color.FromRgb(0xE0, 0x6A, 0x6A));
        var night = IsLight ? Avalonia.Media.Color.FromRgb(0x5B, 0x6C, 0xB8) : Avalonia.Media.Color.FromRgb(0x6F, 0x82, 0xD8);
        var label = Brush("ChartLabelBrush", Brushes.Gray);
        var guide = Brush("ChartGuideBrush", Brushes.DimGray);
        var tick = Brush("ChartTickBrush", Brushes.DimGray);
        var axis = Brush("ChartAxisBrush", Brushes.DimGray);
        var textPrimary = Brush("TextPrimaryBrush", Brushes.White);
        var textMuted = Brush("TextMutedBrush", Brushes.Gray);

        // Asleep / powered-off spans tint the plot behind everything, like Afterglow's night shading
        foreach (var s in data.States.Where(s => s.Kind is ChartStateKind.Asleep or ChartStateKind.PoweredOff))
        {
            var x0 = X(s.StartUtc);
            var x1 = X(s.EndUtc);
            if (x1 - x0 < 0.5) continue;
            var (tint, top, bottom) = s.Kind == ChartStateKind.Asleep
                ? (night, (byte)70, (byte)18)
                : (Avalonia.Media.Color.FromRgb(0x80, 0x80, 0x80), (byte)34, (byte)8);
            ctx.FillRectangle(VerticalFade(tint, top, bottom, plotTop, plotBottom), new Rect(x0, plotTop, x1 - x0, plotBottom - plotTop));
        }

        // Axis and ticks
        ctx.DrawLine(new Pen(axis, 1), new Point(left, plotBottom + 0.5), new Point(right, plotBottom + 0.5));
        var (tickEvery, labelEvery) = span > 12 * 3600
            ? (TimeSpan.FromHours(1), TimeSpan.FromHours(6))
            : span > 4 * 3600 ? (TimeSpan.FromMinutes(30), TimeSpan.FromHours(1)) : (TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30));
        var localStart = data.StartUtc.ToLocalTime();
        var first = new DateTimeOffset(localStart.Year, localStart.Month, localStart.Day, localStart.Hour, 0, 0, localStart.Offset);
        for (var t = first; t <= data.EndUtc; t += tickEvery)
        {
            if (t < data.StartUtc) continue;
            var x = Math.Round(X(t)) + 0.5;
            var isLabel = (t.ToLocalTime().TimeOfDay.Ticks % labelEvery.Ticks) == 0;
            ctx.DrawLine(new Pen(tick, 1), new Point(x, plotBottom), new Point(x, plotBottom + (isLabel ? 6 : 3)));
            if (isLabel)
            {
                var ft = Text(t.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), 11.5, label);
                var lx = Math.Clamp(x - ft.Width / 2, 0, w - ft.Width);
                ctx.DrawText(ft, new Point(lx, axisTop + 6));
            }
        }

        // Horizontal reference lines: clean [0.00, 1.00] linear scale for normalized scores, or compressed log band for legacy > 1.0 scores.
        var isNormalized = ChartScoreScale.IsNormalizedScale(data.HoldThreshold, peakScore);
        var faint = new Pen(new ImmutableSolidColorBrush(BrushColor("ChartGuideBrush", Colors.Gray), 0.35), 1, new DashStyle([1, 4], 0));
        if (isNormalized)
        {
            foreach (var gridScore in ChartScoreScale.NormalizedGridLines)
            {
                if (Math.Abs(gridScore - data.HoldThreshold) < 0.06 || Math.Abs(gridScore - data.ReleaseThreshold) < 0.06)
                {
                    continue;
                }
                var gy = Math.Round(Y(gridScore)) + 0.5;
                ctx.DrawLine(faint, new Point(left, gy), new Point(right, gy));
                var gl = Text(gridScore.ToString("0.00", CultureInfo.InvariantCulture), 10, textMuted);
                ctx.DrawText(gl, new Point(left + 2, gy - gl.Height));
            }
        }
        else
        {
            var knee = ChartScoreScale.Knee(data.HoldThreshold);
            foreach (var gridScore in ChartScoreScale.GridLines)
            {
                if (gridScore <= knee * 1.15) continue;
                var gy = Math.Round(Y(gridScore)) + 0.5;
                ctx.DrawLine(faint, new Point(left, gy), new Point(right, gy));
                var gl = Text(gridScore.ToString("0.0", CultureInfo.InvariantCulture), 10, textMuted);
                ctx.DrawText(gl, new Point(left + 2, gy - gl.Height));
            }
        }

        // Thresholds
        DrawThreshold(ctx, data.HoldThreshold, "Holds awake above", warn, Y, left, right);
        DrawThreshold(ctx, data.ReleaseThreshold, "Sleep allowed below", ok, Y, left, right);

        // Sleep / wake guides with labels above the plot (skipping labels that would collide)
        var lastLabelRight = double.NegativeInfinity;
        foreach (var m in data.Markers.OrderBy(m => m.TimeUtc))
        {
            var x = Math.Round(X(m.TimeUtc)) + 0.5;
            ctx.DrawLine(new Pen(guide, 1, new DashStyle([3, 3], 0)), new Point(x, plotTop - 2), new Point(x, plotBottom));
            var title = Text(m.Title, 11.5, label);
            var time = Text(m.TimeUtc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), 11, textMuted);
            var bw = Math.Max(title.Width, time.Width);
            var bx = Math.Clamp(x - bw / 2, 0, w - bw);
            if (bx < lastLabelRight + 6) continue;
            ctx.DrawText(title, new Point(bx + (bw - title.Width) / 2, 0));
            ctx.DrawText(time, new Point(bx + (bw - time.Width) / 2, 14));
            lastLabelRight = bx + bw;
        }

        // Score: a faint band for the range the raw score covered, then the smoothed trend as a soft fill, glow and
        // line; gaps where there is no data, and never smoothed across a sleep
        foreach (var run in smoothed)
        {
            var pts = run.Select(p => new Point(X(p.TimeUtc), Y(p.Score))).ToList();
            var highs = run.Select(p => new Point(X(p.TimeUtc), Y(p.High))).ToList();
            var lows = run.Select(p => new Point(X(p.TimeUtc), Y(p.Low))).ToList();
            if (pts.Count == 1)
            {
                pts.Add(new Point(pts[0].X + 1, pts[0].Y));
                highs.Add(new Point(highs[0].X + 1, highs[0].Y));
                lows.Add(new Point(lows[0].X + 1, lows[0].Y));
            }

            var band = new StreamGeometry();
            using (var g = band.Open())
            {
                g.BeginFigure(highs[0], true);
                Curve(g, highs);
                g.LineTo(lows[^1]);
                lows.Reverse();
                Curve(g, lows);
                g.EndFigure(true);
            }

            var line = new StreamGeometry();
            using (var g = line.Open())
            {
                g.BeginFigure(pts[0], false);
                Curve(g, pts);
                g.EndFigure(false);
            }

            var fill = new StreamGeometry();
            using (var g = fill.Open())
            {
                g.BeginFigure(new Point(pts[0].X, plotBottom), true);
                g.LineTo(pts[0]);
                Curve(g, pts);
                g.LineTo(new Point(pts[^1].X, plotBottom));
                g.EndFigure(true);
            }

            ctx.DrawGeometry(new ImmutableSolidColorBrush(accent, IsLight ? 0.10 : 0.13), null, band);
            ctx.DrawGeometry(VerticalFade(accent, 80, 0, plotTop, plotBottom), null, fill);
            ctx.DrawGeometry(null, new Pen(new ImmutableSolidColorBrush(accent, 0.22), 6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), line);
            ctx.DrawGeometry(null, new Pen(new ImmutableSolidColorBrush(accent), 2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), line);
        }

        // "Now" dot at the live end of the line, with a glow (as Afterglow marks the current time)
        if (data.Points.Count > 0 && data.EndUtc - data.Points[^1].TimeUtc <= MaxGap && smoothed.Count > 0)
        {
            var last = smoothed[^1][^1];
            var c = new Point(X(last.TimeUtc), Y(last.Score));
            ctx.DrawEllipse(new ImmutableSolidColorBrush(accent, 0.18), null, c, 11, 11);
            ctx.DrawEllipse(new ImmutableSolidColorBrush(accent, 0.35), null, c, 7, 7);
            ctx.DrawEllipse(new ImmutableSolidColorBrush(IsLight ? accent : Colors.White), null, c, 4, 4);
        }
        else if (data.Points.Count == 0)
        {
            var msg = Text("No heuristic score recorded in this window. The line appears while Heuristic mode runs.", 12, textMuted);
            ctx.DrawText(msg, new Point((w - msg.Width) / 2, (plotTop + plotBottom) / 2 - msg.Height / 2));
        }

        // Screen lane: a slim row above the strip marking when the display was off (sleep implies it)
        foreach (var s in data.ScreenOff ?? [])
        {
            var x0 = X(s.StartUtc);
            var x1 = X(s.EndUtc);
            if (x1 - x0 < 1) continue;
            var rect = new Rect(x0 + 1, laneTop, Math.Max(1, x1 - x0 - 2), ScreenLaneHeight);
            ctx.DrawRectangle(new ImmutableSolidColorBrush(night, IsLight ? 0.22 : 0.30), null, rect, 3, 3);
            var caption = Text("Screen off", 10, new ImmutableSolidColorBrush(night));
            if (caption.Width + 10 < rect.Width)
            {
                ctx.DrawText(caption, new Point(rect.X + (rect.Width - caption.Width) / 2, rect.Y + (rect.Height - caption.Height) / 2));
            }
        }

        // State strip
        foreach (var s in data.States)
        {
            var x0 = X(s.StartUtc);
            var x1 = X(s.EndUtc);
            if (x1 - x0 < 1) continue;
            var col = StateColor(s.Kind, accent, warn, bad, night);
            var rect = new Rect(x0 + 1, stripTop, Math.Max(1, x1 - x0 - 2), StripHeight);
            ctx.DrawRectangle(new ImmutableSolidColorBrush(col, IsLight ? 0.16 : 0.22), new Pen(new ImmutableSolidColorBrush(col, 0.55), 1), rect, 5, 5);
            var name = Text(StateName(s.Kind), 11.5, new ImmutableSolidColorBrush(col));
            if (name.Width + 12 < rect.Width)
            {
                ctx.DrawText(name, new Point(rect.X + (rect.Width - name.Width) / 2, rect.Y + (rect.Height - name.Height) / 2));
            }
        }

        // Hover: a crosshair and a small readout card
        if (_hoverX is { } hx && hx >= left && hx <= right)
        {
            var t = T(hx);
            ctx.DrawLine(new Pen(Brush("TextDimBrush", Brushes.Gray), 1), new Point(Math.Round(hx) + 0.5, plotTop), new Point(Math.Round(hx) + 0.5, stripTop + StripHeight));

            var lines = new List<(string Text, IBrush Brush, double Size)>
            {
                (t.ToLocalTime().ToString("ddd HH:mm", CultureInfo.CurrentCulture), textPrimary, 12)
            };
            var point = NearestPoint(data.Points, t);
            if (point is not null)
            {
                // The exact score at that minute (what the decision used), and the trend the line shows
                var verdict = point.Score >= data.HoldThreshold ? "holding awake" : point.Score <= data.ReleaseThreshold ? "quiet enough to sleep" : "in between";
                lines.Add(($"Work score {point.Score:0.00} ({verdict})", textPrimary, 11.5));
                var trend = NearestSmoothed(smoothed, point.TimeUtc);
                if (trend is { } tr)
                {
                    var reach = (int)Math.Round(ChartSmoothing.SigmaFor(data.EndUtc - data.StartUtc).TotalMinutes * 2);
                    lines.Add(($"Around then: {tr.Score:0.00} on average (ranged {tr.Low:0.00}–{tr.High:0.00} over ~{reach} min)", textMuted, 11.5));
                    var dot = new Point(X(tr.TimeUtc), Y(tr.Score));
                    ctx.DrawEllipse(new ImmutableSolidColorBrush(accent), new Pen(Brush("CardBrush", Brushes.Black), 2), dot, 4.5, 4.5);
                }
                if (!string.IsNullOrWhiteSpace(point.Label)) lines.Add((point.Label!, textMuted, 11.5));
            }

            var state = data.States.FirstOrDefault(s => s.StartUtc <= t && t < s.EndUtc);
            if (state is not null && (point is null || state.Kind is not (ChartStateKind.YouActive or ChartStateKind.Gaming or ChartStateKind.BackgroundWork or ChartStateKind.Idle)))
            {
                lines.Add((state.Description, textMuted, 11.5));
            }

            if ((data.ScreenOff ?? []).Any(s => s.StartUtc <= t && t < s.EndUtc) && state?.Kind is not (ChartStateKind.Asleep or ChartStateKind.PoweredOff))
            {
                lines.Add(("Screen was off", textMuted, 11.5));
            }

            var marker = data.Markers.FirstOrDefault(m => Math.Abs(X(m.TimeUtc) - hx) <= 4);
            if (marker is not null)
            {
                lines.Add(($"{marker.Title}: {marker.Detail}", textMuted, 11.5));
            }

            DrawReadout(ctx, lines, hx, plotTop, w);
        }
    }

    private void DrawThreshold(DrawingContext ctx, double value, string caption, Color color, Func<double, double> y, double left, double right)
    {
        if (value <= 0) return;
        var yy = Math.Round(y(value)) + 0.5;
        ctx.DrawLine(new Pen(new ImmutableSolidColorBrush(color, 0.75), 1, new DashStyle([5, 4], 0)), new Point(left, yy), new Point(right, yy));
        var ft = Text($"{caption} {value:0.00}", 11, new ImmutableSolidColorBrush(color));
        ctx.DrawText(ft, new Point(right - ft.Width - 2, yy - ft.Height - 1));
    }

    private void DrawReadout(DrawingContext ctx, List<(string Text, IBrush Brush, double Size)> lines, double x, double top, double width)
    {
        var texts = lines.Select(l => Text(l.Text, l.Size, l.Brush, maxWidth: 320)).ToList();
        var cw = texts.Max(t => t.Width) + 20;
        var ch = texts.Sum(t => t.Height) + 14 + (texts.Count - 1) * 2;
        var cx = x + 12 + cw > width ? x - 12 - cw : x + 12;
        var rect = new Rect(Math.Max(0, cx), top, cw, ch);
        ctx.DrawRectangle(Brush("CardBrush", Brushes.Black), new Pen(Brush("CardBorderBrush", Brushes.Gray), 1), rect, 7, 7);
        var yy = rect.Y + 7;
        foreach (var t in texts)
        {
            ctx.DrawText(t, new Point(rect.X + 10, yy));
            yy += t.Height + 2;
        }
    }

    private static List<List<ChartScorePoint>> SplitRuns(IReadOnlyList<ChartScorePoint> points)
    {
        var runs = new List<List<ChartScorePoint>>();
        List<ChartScorePoint>? current = null;
        ChartScorePoint? prev = null;
        foreach (var p in points)
        {
            if (current is null || prev is null || p.TimeUtc - prev.TimeUtc > MaxGap)
            {
                current = [];
                runs.Add(current);
            }

            current.Add(p);
            prev = p;
        }

        return runs;
    }

    /// <summary>Continues a figure through <paramref name="pts"/> (already at pts[0]) as a smooth, non-overshooting curve.</summary>
    private static void Curve(StreamGeometryContext g, IReadOnlyList<Point> pts)
    {
        var controls = ChartSmoothing.MonotoneControls(pts);
        for (var i = 0; i < controls.Count; i++)
        {
            g.CubicBezierTo(controls[i].C1, controls[i].C2, pts[i + 1]);
        }
    }

    private static SmoothedPoint? NearestSmoothed(List<IReadOnlyList<SmoothedPoint>> runs, DateTimeOffset t)
    {
        SmoothedPoint? best = null;
        var bestDelta = MaxGap;
        foreach (var run in runs)
        {
            if (run.Count == 0 || run[0].TimeUtc - t > MaxGap || t - run[^1].TimeUtc > MaxGap) continue;
            foreach (var p in run)
            {
                var d = (p.TimeUtc - t).Duration();
                if (d <= bestDelta)
                {
                    best = p;
                    bestDelta = d;
                }
            }
        }
        return best;
    }

    private static ChartScorePoint? NearestPoint(IReadOnlyList<ChartScorePoint> points, DateTimeOffset t)
    {
        ChartScorePoint? best = null;
        var bestDelta = MaxGap;
        foreach (var p in points)
        {
            var d = (p.TimeUtc - t).Duration();
            if (d <= bestDelta)
            {
                best = p;
                bestDelta = d;
            }
        }

        return best;
    }

    public static string StateName(ChartStateKind kind) => kind switch
    {
        ChartStateKind.Asleep => "Asleep",
        ChartStateKind.PoweredOff => "Off",
        ChartStateKind.YouActive => "You",
        ChartStateKind.Gaming => "Gaming",
        ChartStateKind.BackgroundWork => "Working",
        ChartStateKind.Blocked => "Blocked",
        ChartStateKind.Awake => "Awake",
        _ => "Idle"
    };

    private Color StateColor(ChartStateKind kind, Color accent, Color warn, Color bad, Color night) => kind switch
    {
        ChartStateKind.Asleep => night,
        ChartStateKind.PoweredOff => Avalonia.Media.Color.FromRgb(0x88, 0x88, 0x88),
        ChartStateKind.YouActive => accent,
        ChartStateKind.Gaming => IsLight ? Avalonia.Media.Color.FromRgb(0x8A, 0x5C, 0xD0) : Avalonia.Media.Color.FromRgb(0xB4, 0x8C, 0xF0),
        ChartStateKind.BackgroundWork => warn,
        ChartStateKind.Blocked => bad,
        _ => IsLight ? Avalonia.Media.Color.FromRgb(0x90, 0x90, 0x90) : Avalonia.Media.Color.FromRgb(0x9A, 0x9A, 0x9A)
    };

    private bool IsLight => ActualThemeVariant == ThemeVariant.Light;

    private FormattedText Text(string s, double size, IBrush brush, double maxWidth = double.PositiveInfinity)
    {
        var ft = new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(TextElement.GetFontFamily(this)), size, brush);
        if (!double.IsInfinity(maxWidth))
        {
            ft.MaxTextWidth = maxWidth;
        }

        return ft;
    }

    private IBrush Brush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var v) && v is IBrush b ? b : fallback;

    private Color BrushColor(string key, Color fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var v) && v is ISolidColorBrush b ? b.Color : fallback;

    private Color Color(string key, Color fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var v) switch
        {
            true when v is Color c => c,
            true when v is ISolidColorBrush b => b.Color,
            _ => BrushColor("AccentBrush", fallback)
        };

    private static IBrush VerticalFade(Color c, byte topAlpha, byte bottomAlpha, double top, double bottom) =>
        new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, top, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(0, bottom, RelativeUnit.Absolute),
            GradientStops =
            {
                new GradientStop(Avalonia.Media.Color.FromArgb(topAlpha, c.R, c.G, c.B), 0),
                new GradientStop(Avalonia.Media.Color.FromArgb(bottomAlpha, c.R, c.G, c.B), 1)
            }
        };
}

/// <summary>
/// Vertical scale for the work score: linear from 0 up to a knee just above the hold threshold (the bottom
/// <see cref="LinearShare"/> of the plot), then logarithmic up to a ceiling. The hold and release lines stay put
/// and prominent however high the score spikes, while excursions above them remain visible, just compressed.
/// </summary>
public static class ChartScoreScale
{
    public const double LinearShare = 0.65;

    /// <summary>Lowest top-of-chart score; the composite score's natural range tops out a little below it.</summary>
    public const double MinCeiling = 5.0;

    public static IReadOnlyList<double> GridLines { get; } = [1.0, 2.0, 4.0];

    public static IReadOnlyList<double> NormalizedGridLines { get; } = [0.25, 0.50, 0.75, 1.00];

    public static bool IsNormalizedScale(double holdThreshold, double peakScore) =>
        holdThreshold <= 0.525 && peakScore <= 1.05;

    public static double Knee(double holdThreshold) => Math.Max(0.5, holdThreshold * 1.15);

    /// <summary>Height fraction (0 = bottom, 1 = top) for <paramref name="score"/>.</summary>
    public static double Fraction(double score, double holdThreshold, double peakScore = 0)
    {
        if (!(score > 0))
        {
            return 0; // also catches NaN
        }

        if (IsNormalizedScale(holdThreshold, peakScore))
        {
            return Math.Clamp(score, 0.0, 1.0);
        }

        var knee = Knee(holdThreshold);
        if (score <= knee)
        {
            return LinearShare * score / knee;
        }

        var ceiling = Math.Max(Math.Max(MinCeiling, knee * 2), double.IsFinite(peakScore) ? peakScore : 0);
        var logPart = Math.Log(score / knee) / Math.Log(ceiling / knee);
        return Math.Min(1.0, LinearShare + (1 - LinearShare) * logPart);
    }
}
