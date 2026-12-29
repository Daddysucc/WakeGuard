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
    Awake,
    ScreenOff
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
    IReadOnlyList<ChartStateSpan>? ScreenOff = null,
    IReadOnlyList<ChartStateSpan>? RibbonStates = null);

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

    private const double GuideLabelHeight = 26;
    private const double AxisHeight = 18;
    private const double RibbonHeight = 9;
    private const double LeftPadding = 8;
    private const double RightPadding = 16;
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
        var runs = BuildPlottedRuns(data)
            .Where(r => r.Count > 0)
            .Select(r => ChartSmoothing.Smooth(r, bucket, sigma))
            .ToList();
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

        var left = LeftPadding;
        var right = w - RightPadding;
        var plotTop = GuideLabelHeight;
        var axisTop = h - AxisHeight;
        var ribbonTop = axisTop - 3 - RibbonHeight;
        var plotBottom = ribbonTop;
        var span = (data.EndUtc - data.StartUtc).TotalSeconds;

        double X(DateTimeOffset t) => left + (right - left) * Math.Clamp((t - data.StartUtc).TotalSeconds / span, 0, 1);
        DateTimeOffset T(double x) => data.StartUtc + TimeSpan.FromSeconds(span * Math.Clamp((x - left) / (right - left), 0, 1));

        var smoothed = SmoothedRuns(data, right - left);
        // Scale to the band's top, not the raw peak, so one spike doesn't squash the rest of the chart
        var peakScore = smoothed.Count == 0 ? 0 : smoothed.SelectMany(r => r).Max(p => p.High);
        double Y(double score) => plotBottom - (plotBottom - plotTop) * ChartScoreScale.Fraction(score, data.HoldThreshold, peakScore);

        var accent = Color("AccentColor", Avalonia.Media.Color.FromRgb(0x7A, 0x9C, 0xF0));
        var warn = BrushColor("StatusWarnBrush", Avalonia.Media.Color.FromRgb(0xE0, 0xA0, 0x50));
        var bad = BrushColor("StatusBadBrush", Avalonia.Media.Color.FromRgb(0xE0, 0x6A, 0x6A));
        var night = IsLight ? Avalonia.Media.Color.FromRgb(0x5B, 0x6C, 0xB8) : Avalonia.Media.Color.FromRgb(0x6F, 0x82, 0xD8);
        var label = Brush("ChartLabelBrush", Brushes.Gray);
        var guide = Brush("ChartGuideBrush", Brushes.DimGray);
        var tick = Brush("ChartTickBrush", Brushes.DimGray);
        var axis = Brush("ChartAxisBrush", Brushes.DimGray);
        var textPrimary = Brush("TextPrimaryBrush", Brushes.White);
        var textMuted = Brush("TextMutedBrush", Brushes.Gray);

        // Visually quiet asleep / powered-off spans (~6–8% opacity recessed band + subtle bottom hairline)
        foreach (var s in data.States.Where(s => s.Kind is ChartStateKind.Asleep or ChartStateKind.PoweredOff))
        {
            var x0 = X(s.StartUtc);
            var x1 = X(s.EndUtc);
            if (x1 - x0 < 0.5) continue;
            var (tint, topAlpha, bottomAlpha) = s.Kind == ChartStateKind.Asleep
                ? (night, (byte)14, (byte)20)
                : (Avalonia.Media.Color.FromRgb(0x80, 0x80, 0x80), (byte)14, (byte)18);
            ctx.FillRectangle(VerticalFade(tint, topAlpha, bottomAlpha, plotTop, plotBottom), new Rect(x0, plotTop, x1 - x0, plotBottom - plotTop));
            ctx.DrawLine(new Pen(new ImmutableSolidColorBrush(tint, 0.30), 1.5), new Point(x0, plotBottom - 0.75), new Point(x1, plotBottom - 0.75));
        }

        // Baseline hairline separating plot from docked ribbon
        ctx.DrawLine(new Pen(axis, 1), new Point(left, plotBottom + 0.5), new Point(right, plotBottom + 0.5));

        // Single plain-English threshold line anchored on the left (pill drawn after curve so it stays readable)
        double? keepsAwakeY = null;
        if (data.HoldThreshold > 0)
        {
            keepsAwakeY = Math.Round(Y(data.HoldThreshold)) + 0.5;
            ctx.DrawLine(new Pen(new ImmutableSolidColorBrush(warn, 0.58), 1, new DashStyle([5, 4], 0)), new Point(left, keepsAwakeY.Value), new Point(right, keepsAwakeY.Value));
        }

        // Subtle sleep / wake hairlines with non-overlapping labels above the plot
        var subtleGuidePen = new Pen(new ImmutableSolidColorBrush(BrushColor("ChartGuideBrush", Colors.Gray), 0.28), 1, new DashStyle([2, 4], 0));
        var lastLabelRight = double.NegativeInfinity;
        string? lastLabelTitle = null;
        foreach (var m in data.Markers.OrderBy(m => m.TimeUtc))
        {
            var x = Math.Round(X(m.TimeUtc)) + 0.5;
            ctx.DrawLine(subtleGuidePen, new Point(x, plotTop - 2), new Point(x, plotBottom));
            // Suppress consecutive identical titles if anything slips through
            if (string.Equals(lastLabelTitle, m.Title, StringComparison.Ordinal))
            {
                continue;
            }
            var title = Text(m.Title, 11, label);
            var time = Text(m.TimeUtc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), 10.5, textMuted);
            var bw = Math.Max(title.Width, time.Width);
            var bx = Math.Clamp(x - bw / 2, 2, Math.Max(2, w - bw - 4));
            if (bx < lastLabelRight + 8) continue;
            ctx.DrawText(title, new Point(bx + (bw - title.Width) / 2, 0));
            ctx.DrawText(time, new Point(bx + (bw - time.Width) / 2, 12));
            lastLabelRight = bx + bw;
            lastLabelTitle = m.Title;
        }

        // Single smooth area curve (no jagged double silhouette), with calm baseline across quiet/screen-off awake spans
        foreach (var run in smoothed)
        {
            var pts = run.Select(p => new Point(X(p.TimeUtc), Y(p.Score))).ToList();
            if (pts.Count == 1)
            {
                pts.Add(new Point(pts[0].X + 1, pts[0].Y));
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

            ctx.DrawGeometry(VerticalFade(accent, 68, 0, plotTop, plotBottom), null, fill);
            ctx.DrawGeometry(null, new Pen(new ImmutableSolidColorBrush(accent, 0.18), 5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), line);
            ctx.DrawGeometry(null, new Pen(new ImmutableSolidColorBrush(accent), 2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), line);
        }

        // Left-anchored "Keeps awake" label inside a subtle translucent pill drawn over the curve for legibility
        if (keepsAwakeY is { } yyLabel)
        {
            var ft = Text("Keeps awake", 10.5, new ImmutableSolidColorBrush(warn, 0.95));
            const double padX = 5;
            const double padY = 2;
            var pillW = ft.Width + padX * 2;
            var pillH = ft.Height + padY * 2;
            var pillX = left + 4;
            var pillY = Math.Max(plotTop + 1, yyLabel - pillH - 2);
            var pillBg = BrushColor("CardBgBrush", IsLight ? Colors.White : Avalonia.Media.Color.FromRgb(0x1C, 0x1E, 0x24));
            var pillRect = new Rect(pillX, pillY, pillW, pillH);
            ctx.DrawRectangle(
                new ImmutableSolidColorBrush(pillBg, IsLight ? 0.88 : 0.84),
                new Pen(new ImmutableSolidColorBrush(warn, 0.40), 1),
                pillRect, 4, 4);
            ctx.DrawText(ft, new Point(pillX + padX, pillY + padY));
        }

        // "Now" dot at the live end of the line, with soft glow and right-edge breathing room
        if (data.Points.Count > 0 && data.EndUtc - data.Points[^1].TimeUtc <= MaxGap && smoothed.Count > 0)
        {
            var last = smoothed[^1][^1];
            var c = new Point(X(last.TimeUtc), Y(last.Score));
            ctx.DrawEllipse(new ImmutableSolidColorBrush(accent, 0.18), null, c, 10, 10);
            ctx.DrawEllipse(new ImmutableSolidColorBrush(accent, 0.34), null, c, 6.5, 6.5);
            ctx.DrawEllipse(new ImmutableSolidColorBrush(IsLight ? accent : Colors.White), null, c, 3.5, 3.5);
        }
        else if (data.Points.Count == 0 && smoothed.Count == 0)
        {
            var msg = Text("No heuristic score recorded in this window. The line appears while Heuristic mode runs.", 12, textMuted);
            ctx.DrawText(msg, new Point((w - msg.Width) / 2, (plotTop + plotBottom) / 2 - msg.Height / 2));
        }

        // Sleek 9px segmented state ribbon docked flush against the bottom of the plot
        var ribbonRect = new Rect(left, ribbonTop, Math.Max(1, right - left), RibbonHeight);
        ctx.DrawRectangle(new ImmutableSolidColorBrush(night, IsLight ? 0.08 : 0.12), null, ribbonRect, 3, 3);
        var ribbonSegments = data.RibbonStates ?? data.States;
        var screenOffBrush = BuildScreenOffStripeBrush(night, IsLight);
        foreach (var s in ribbonSegments)
        {
            var x0 = X(s.StartUtc);
            var x1 = X(s.EndUtc);
            var segW = x1 - x0;
            if (segW < 0.75) continue;
            var rx = x0 + (segW > 3 ? 0.5 : 0);
            var rw = Math.Max(0.75, segW - (segW > 3 ? 1.0 : 0));
            var segRect = new Rect(rx, ribbonTop, rw, RibbonHeight);
            if (s.Kind == ChartStateKind.ScreenOff)
            {
                ctx.DrawRectangle(screenOffBrush, null, segRect, 2, 2);
            }
            else
            {
                var (col, alpha) = RibbonFill(s.Kind, accent, warn, bad, night);
                ctx.DrawRectangle(new ImmutableSolidColorBrush(col, alpha), null, segRect, segW > 4 ? 2 : 0, segW > 4 ? 2 : 0);
            }
        }

        // Time ticks and labels placed cleanly underneath the ribbon
        var (tickEvery, labelEvery) = span > 12 * 3600
            ? (TimeSpan.FromHours(1), TimeSpan.FromHours(6))
            : span > 4 * 3600 ? (TimeSpan.FromMinutes(30), TimeSpan.FromHours(1)) : (TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30));
        var localStart = data.StartUtc.ToLocalTime();
        var first = new DateTimeOffset(localStart.Year, localStart.Month, localStart.Day, localStart.Hour, 0, 0, localStart.Offset);
        var ribbonBottom = ribbonTop + RibbonHeight;
        for (var t = first; t <= data.EndUtc; t += tickEvery)
        {
            if (t < data.StartUtc) continue;
            var x = Math.Round(X(t)) + 0.5;
            var isLabel = (t.ToLocalTime().TimeOfDay.Ticks % labelEvery.Ticks) == 0;
            ctx.DrawLine(new Pen(tick, 1), new Point(x, ribbonBottom), new Point(x, ribbonBottom + (isLabel ? 4 : 2)));
            if (isLabel)
            {
                var ft = Text(t.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), 11, label);
                var lx = Math.Clamp(x - ft.Width / 2, 0, Math.Max(0, w - ft.Width));
                ctx.DrawText(ft, new Point(lx, axisTop + 2));
            }
        }

        // Hover: a crosshair and a small readout card
        if (_hoverX is { } hx && hx >= left && hx <= right)
        {
            var t = T(hx);
            ctx.DrawLine(new Pen(Brush("TextDimBrush", Brushes.Gray), 1), new Point(Math.Round(hx) + 0.5, plotTop), new Point(Math.Round(hx) + 0.5, ribbonBottom));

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

            var marker = data.Markers.FirstOrDefault(m => Math.Abs(X(m.TimeUtc) - hx) <= 5);
            if (marker is not null)
            {
                lines.Add(($"{marker.Title}: {marker.Detail}", textMuted, 11.5));
            }

            DrawReadout(ctx, lines, hx, plotTop, w);
        }
    }

    private (Color Color, double Alpha) RibbonFill(ChartStateKind kind, Color accent, Color warn, Color bad, Color night) => kind switch
    {
        ChartStateKind.YouActive => (accent, IsLight ? 0.65 : 0.72),
        ChartStateKind.Gaming => (IsLight ? Avalonia.Media.Color.FromRgb(0x8A, 0x5C, 0xD0) : Avalonia.Media.Color.FromRgb(0xB4, 0x8C, 0xF0), 0.72),
        ChartStateKind.BackgroundWork => (warn, 0.58),
        ChartStateKind.Blocked => (bad, 0.65),
        ChartStateKind.Asleep => (night, IsLight ? 0.22 : 0.24),
        ChartStateKind.PoweredOff => (Avalonia.Media.Color.FromRgb(0x6E, 0x76, 0x81), 0.30),
        _ => (Avalonia.Media.Color.FromRgb(0x8B, 0x94, 0x9E), IsLight ? 0.32 : 0.34)
    };

    private static IBrush BuildScreenOffStripeBrush(Color night, bool isLight)
    {
        var baseColor = isLight
            ? Avalonia.Media.Color.FromArgb(46, night.R, night.G, night.B)
            : Avalonia.Media.Color.FromArgb(58, night.R, night.G, night.B);
        var stripeColor = isLight
            ? Avalonia.Media.Color.FromArgb(108, night.R, night.G, night.B)
            : Avalonia.Media.Color.FromArgb(128, night.R, night.G, night.B);
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing
        {
            Brush = new ImmutableSolidColorBrush(baseColor),
            Geometry = new RectangleGeometry(new Rect(0, 0, 6, 6))
        });
        var pen = new Pen(new ImmutableSolidColorBrush(stripeColor), 1.4);
        group.Children.Add(new GeometryDrawing { Pen = pen, Geometry = new LineGeometry(new Point(0, 6), new Point(6, 0)) });
        group.Children.Add(new GeometryDrawing { Pen = pen, Geometry = new LineGeometry(new Point(-6, 6), new Point(6, -6)) });
        group.Children.Add(new GeometryDrawing { Pen = pen, Geometry = new LineGeometry(new Point(0, 12), new Point(12, 0)) });
        return new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            SourceRect = new RelativeRect(0, 0, 6, 6, RelativeUnit.Absolute),
            DestinationRect = new RelativeRect(0, 0, 6, 6, RelativeUnit.Absolute)
        };
    }

    private static List<List<ChartScorePoint>> BuildPlottedRuns(AwakeHistoryData data)
    {
        var hasHistoryOrActivity = data.Points.Count > 0 || data.States.Any(s => s.Kind is not ChartStateKind.Awake);
        if (!hasHistoryOrActivity)
        {
            return [];
        }

        // Fill unlogged awake spans (e.g. quiet/screen-off stretches) with a calm near-zero baseline so there are no blank awake voids
        var awakeSpans = data.States
            .Where(s => s.Kind is not (ChartStateKind.Asleep or ChartStateKind.PoweredOff) && s.EndUtc > s.StartUtc)
            .OrderBy(s => s.StartUtc)
            .ToList();

        if (awakeSpans.Count == 0)
        {
            return SplitRuns(data.Points);
        }

        var rawSorted = data.Points.OrderBy(p => p.TimeUtc).ToList();
        var runs = new List<List<ChartScorePoint>>();
        var pIdx = 0;
        const double BaselineScore = 0.02;

        foreach (var span in awakeSpans)
        {
            var run = new List<ChartScorePoint>();
            while (pIdx < rawSorted.Count && rawSorted[pIdx].TimeUtc < span.StartUtc)
            {
                pIdx++;
            }

            var spanPoints = new List<ChartScorePoint>();
            while (pIdx < rawSorted.Count && rawSorted[pIdx].TimeUtc <= span.EndUtc)
            {
                spanPoints.Add(rawSorted[pIdx]);
                pIdx++;
            }

            // Merge consecutive awake spans when touching so the line stays continuous across state changes
            if (runs.Count > 0 && runs[^1].Count > 0 && span.StartUtc - runs[^1][^1].TimeUtc <= TimeSpan.FromMinutes(2))
            {
                run = runs[^1];
            }
            else
            {
                runs.Add(run);
            }

            void AppendBaseline(DateTimeOffset from, DateTimeOffset to)
            {
                if (to <= from) return;
                for (var t = from; t < to; t += TimeSpan.FromMinutes(2))
                {
                    if (run.Count == 0 || t > run[^1].TimeUtc)
                        run.Add(new ChartScorePoint(t, BaselineScore, false, HeuristicPhase.DisplayDimmed, null));
                }
                if (run.Count == 0 || to > run[^1].TimeUtc)
                {
                    run.Add(new ChartScorePoint(to, BaselineScore, false, HeuristicPhase.DisplayDimmed, null));
                }
            }

            var cursor = span.StartUtc;
            foreach (var pt in spanPoints)
            {
                if (pt.TimeUtc - cursor > MaxGap)
                {
                    if (run.Count > 0 && cursor == span.StartUtc)
                        AppendBaseline(cursor, pt.TimeUtc - TimeSpan.FromMinutes(1));
                    else
                        AppendBaseline(cursor + TimeSpan.FromMinutes(1), pt.TimeUtc - TimeSpan.FromMinutes(1));
                }
                if (run.Count == 0 || pt.TimeUtc > run[^1].TimeUtc)
                {
                    run.Add(pt);
                }
                cursor = pt.TimeUtc;
            }

            if (span.EndUtc - cursor > MaxGap)
            {
                var startFill = spanPoints.Count > 0 ? cursor + TimeSpan.FromMinutes(1) : span.StartUtc;
                AppendBaseline(startFill, span.EndUtc);
            }
        }

        return runs.Where(r => r.Count > 0).ToList();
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
        ChartStateKind.ScreenOff => "Screen off",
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
