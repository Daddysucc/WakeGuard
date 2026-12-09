using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using WakeGuard.Core.Services;
using Path = Avalonia.Controls.Shapes.Path;

namespace WakeGuard.App.Controls;

/// <summary>
/// Dashboard 24-hour Sleep/Wake &amp; Activity cycle control styled directly after Afterglow's CycleChart:
/// smooth glowing curve across sleep/quiet/active/blocked intervals, dashed transition guides,
/// amber/coral ghost-wake markers, haloed Now indicator, 6-hour axis labels, and contiguous phase bar.
/// Redraws strictly on projection change, theme change, or pointer click (zero continuous timer).
/// </summary>
public sealed class SleepCycleChart : UserControl
{
    private const double CanvasWidth = 680;
    private const double CanvasHeight = 221;
    private const double PlotLeft = 20;
    private const double PlotWidth = 640;
    private const double PlotTop = 28;
    private const double Baseline = 145;
    private const double BarTop = 197;
    private const double BarHeight = 20;

    public static readonly StyledProperty<DayCycleProjectionResult?> ProjectionProperty =
        AvaloniaProperty.Register<SleepCycleChart, DayCycleProjectionResult?>(nameof(Projection));

    public static readonly StyledProperty<ICommand?> ClickCommandProperty =
        AvaloniaProperty.Register<SleepCycleChart, ICommand?>(nameof(ClickCommand));

    public DayCycleProjectionResult? Projection
    {
        get => GetValue(ProjectionProperty);
        set => SetValue(ProjectionProperty, value);
    }

    public ICommand? ClickCommand
    {
        get => GetValue(ClickCommandProperty);
        set => SetValue(ClickCommandProperty, value);
    }

    private readonly Canvas _guidesLayer = new();
    private readonly Path _areaPath;
    private readonly Path _bloomPath;
    private readonly Path _strokePath;
    private readonly Path _futureStrokePath;
    private readonly Canvas _markersLayer = new();
    private readonly Canvas _nowMarker = new();
    private readonly Ellipse _nowOuter;
    private readonly Ellipse _nowMiddle;
    private readonly Ellipse _nowCore;
    private readonly Grid _phaseBar;

    public SleepCycleChart()
    {
        var canvas = new Canvas { Width = CanvasWidth, Height = CanvasHeight };

        canvas.Children.Add(_guidesLayer);

        _areaPath = new Path
        {
            OpacityMask = CreateVerticalMask(PlotTop, Baseline, (0, 0.85), (0.6, 0.35), (1, 0.03))
        };
        canvas.Children.Add(_areaPath);

        _bloomPath = new Path
        {
            StrokeThickness = 5.0,
            Opacity = 0.42,
            Effect = new BlurEffect { Radius = 7 }
        };
        canvas.Children.Add(_bloomPath);

        _strokePath = new Path
        {
            StrokeThickness = 2.4,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };
        canvas.Children.Add(_strokePath);

        _futureStrokePath = new Path
        {
            StrokeThickness = 1.6,
            StrokeDashArray = [4, 4],
            Opacity = 0.45
        };
        canvas.Children.Add(_futureStrokePath);

        canvas.Children.Add(WithDynamicBrush(
            new Line
            {
                StartPoint = new Point(PlotLeft, Baseline),
                EndPoint = new Point(PlotLeft + PlotWidth, Baseline),
                StrokeThickness = 1
            },
            Shape.StrokeProperty,
            "ChartAxisBrush"));

        for (var hour = 0; hour <= 24; hour += 2)
        {
            var x = Math.Round(PlotLeft + hour / 24.0 * PlotWidth);
            canvas.Children.Add(WithDynamicBrush(
                new Line
                {
                    StartPoint = new Point(x, Baseline),
                    EndPoint = new Point(x, Baseline + (hour % 6 == 0 ? 7 : 4)),
                    StrokeThickness = 1
                },
                Shape.StrokeProperty,
                "ChartTickBrush"));

            if (hour % 6 == 0)
            {
                var labelText = hour == 24 ? "24:00" : $"{hour:00}:00";
                var tb = new TextBlock
                {
                    Text = labelText,
                    FontSize = 11,
                    FontFeatures = FontFeatureCollection.Parse("tnum")
                };
                tb.Bind(TextBlock.ForegroundProperty, tb.GetResourceObservable("ChartLabelBrush"));
                Canvas.SetLeft(tb, hour == 24 ? x - 32 : hour == 0 ? x : x - 16);
                Canvas.SetTop(tb, 157);
                canvas.Children.Add(tb);
            }
        }

        canvas.Children.Add(_markersLayer);

        _nowOuter = new Ellipse
        {
            Width = 28,
            Height = 28,
            Effect = new BlurEffect { Radius = 8 }
        };
        Canvas.SetLeft(_nowOuter, -14);
        Canvas.SetTop(_nowOuter, -14);

        _nowMiddle = new Ellipse { Width = 14, Height = 14 };
        Canvas.SetLeft(_nowMiddle, -7);
        Canvas.SetTop(_nowMiddle, -7);

        _nowCore = new Ellipse { Width = 8, Height = 8 };
        Canvas.SetLeft(_nowCore, -4);
        Canvas.SetTop(_nowCore, -4);

        _nowMarker.Children.Add(_nowOuter);
        _nowMarker.Children.Add(_nowMiddle);
        _nowMarker.Children.Add(_nowCore);
        canvas.Children.Add(_nowMarker);

        _phaseBar = new Grid
        {
            Width = PlotWidth,
            Height = BarHeight,
            ColumnSpacing = 2
        };
        var phaseContainer = new Border
        {
            Width = PlotWidth,
            Height = BarHeight,
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Child = _phaseBar
        };
        Canvas.SetLeft(phaseContainer, PlotLeft);
        Canvas.SetTop(phaseContainer, BarTop);
        canvas.Children.Add(phaseContainer);

        Content = new Viewbox { Stretch = Stretch.Uniform, Child = canvas };
        Cursor = new Cursor(StandardCursorType.Hand);

        PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
                && ClickCommand?.CanExecute(null) == true)
            {
                ClickCommand.Execute(null);
            }
        };

        ActualThemeVariantChanged += (_, _) => Redraw();
        Redraw();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ProjectionProperty)
        {
            Redraw();
        }
    }

    private bool IsLight => ActualThemeVariant == ThemeVariant.Light;

    private static double ToX(double fraction) => PlotLeft + Math.Clamp(fraction, 0.0, 1.0) * PlotWidth;

    private static double ToY(double level) => 130.0 - Math.Clamp(level, 0.0, 1.0) * 90.0;

    private void Redraw()
    {
        _guidesLayer.Children.Clear();
        _markersLayer.Children.Clear();
        _phaseBar.Children.Clear();
        _phaseBar.ColumnDefinitions.Clear();

        var proj = Projection;
        var accentColor = IsLight ? Color.FromRgb(0x4E, 0x6F, 0xBF) : Color.FromRgb(0x7E, 0xA6, 0xF0);
        var sleepColor = IsLight ? Color.FromRgb(0x4E, 0x6F, 0xBF) : Color.FromRgb(0x6C, 0x8C, 0xD5);
        var quietColor = IsLight ? Color.FromRgb(0x2E, 0x7D, 0x47) : Color.FromRgb(0x8F, 0xC7, 0x9A);
        var blockedColor = IsLight ? Color.FromRgb(0xB3, 0x26, 0x1E) : Color.FromRgb(0xE8, 0x8A, 0x8A);
        var warnColor = IsLight ? Color.FromRgb(0x9A, 0x5F, 0x0A) : Color.FromRgb(0xE8, 0xB3, 0x6A);
        var mutedBrush = new ImmutableSolidColorBrush(IsLight ? Color.FromRgb(0x91, 0x91, 0x91) : Color.FromRgb(0x70, 0x70, 0x70));

        if (proj is null || proj.Samples.Count < 2)
        {
            DrawPlaceholderBaseline(accentColor, mutedBrush);
            return;
        }

        // Split past/current samples from future samples
        var pastSamples = proj.Samples.Where(s => !s.IsFuture).ToList();
        if (pastSamples.Count == 0)
        {
            pastSamples.Add(proj.Samples[0]);
        }

        var lineGeom = new StreamGeometry();
        var areaGeom = new StreamGeometry();

        using (var lc = lineGeom.Open())
        using (var ac = areaGeom.Open())
        {
            for (var i = 0; i < pastSamples.Count; i++)
            {
                var pt = new Point(ToX(pastSamples[i].HourFraction), ToY(pastSamples[i].Level));
                if (i == 0)
                {
                    lc.BeginFigure(pt, false);
                    ac.BeginFigure(new Point(pt.X, Baseline), true);
                    ac.LineTo(pt);
                }
                else
                {
                    var prev = new Point(ToX(pastSamples[i - 1].HourFraction), ToY(pastSamples[i - 1].Level));
                    var midX = (prev.X + pt.X) * 0.5;
                    lc.CubicBezierTo(new Point(midX, prev.Y), new Point(midX, pt.Y), pt);
                    ac.CubicBezierTo(new Point(midX, prev.Y), new Point(midX, pt.Y), pt);
                }
            }

            ac.LineTo(new Point(ToX(pastSamples[^1].HourFraction), Baseline));
            ac.EndFigure(true);
        }

        _strokePath.Data = lineGeom;
        _bloomPath.Data = lineGeom;
        _areaPath.Data = areaGeom;

        var strokeGrad = BuildHorizontalStateGradient(pastSamples, sleepColor, quietColor, accentColor, blockedColor);
        _strokePath.Stroke = strokeGrad;
        _bloomPath.Stroke = strokeGrad;
        _areaPath.Fill = strokeGrad;

        // Subtle dashed continuation to 24:00
        var lastPast = pastSamples[^1];
        if (lastPast.HourFraction < 0.99)
        {
            var futureGeom = new StreamGeometry();
            using (var fc = futureGeom.Open())
            {
                fc.BeginFigure(new Point(ToX(lastPast.HourFraction), ToY(lastPast.Level)), false);
                fc.LineTo(new Point(ToX(1.0), ToY(0.50)));
            }
            _futureStrokePath.Data = futureGeom;
            _futureStrokePath.Stroke = mutedBrush;
            _futureStrokePath.IsVisible = true;
        }
        else
        {
            _futureStrokePath.IsVisible = false;
        }

        // Dashed vertical transition guides
        foreach (var tr in proj.Transitions)
        {
            var x = Math.Round(ToX(tr.HourFraction));
            _guidesLayer.Children.Add(WithDynamicBrush(
                new Line
                {
                    StartPoint = new Point(x, 34),
                    EndPoint = new Point(x, Baseline),
                    StrokeThickness = 1,
                    StrokeDashArray = [3, 3]
                },
                Shape.StrokeProperty,
                "ChartGuideBrush"));

            var tipText = string.IsNullOrWhiteSpace(tr.TooltipText)
                ? $"{tr.Label} · {tr.TimeText}"
                : tr.TooltipText;

            var nameTb = new TextBlock { Text = tr.Label, FontSize = 10.5, FontWeight = FontWeight.Medium };
            nameTb.Bind(TextBlock.ForegroundProperty, nameTb.GetResourceObservable("ChartGuideNameBrush"));
            ToolTip.SetTip(nameTb, tipText);
            Canvas.SetLeft(nameTb, Math.Clamp(x - 16, PlotLeft, PlotLeft + PlotWidth - 74));
            Canvas.SetTop(nameTb, 4);
            _guidesLayer.Children.Add(nameTb);

            var timeTb = new TextBlock { Text = tr.TimeText, FontSize = 10, FontFeatures = FontFeatureCollection.Parse("tnum") };
            timeTb.Bind(TextBlock.ForegroundProperty, timeTb.GetResourceObservable("ChartGuideTimeBrush"));
            ToolTip.SetTip(timeTb, tipText);
            Canvas.SetLeft(timeTb, Math.Clamp(x - 16, PlotLeft, PlotLeft + PlotWidth - 44));
            Canvas.SetTop(timeTb, 17);
            _guidesLayer.Children.Add(timeTb);
        }

        // Ghost wake markers (amber/coral dots)
        foreach (var gw in proj.GhostWakes)
        {
            var gx = ToX(gw.HourFraction);
            var gy = ToY(0.76);
            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = new ImmutableSolidColorBrush(warnColor),
                Stroke = new ImmutableSolidColorBrush(IsLight ? Colors.White : Color.FromRgb(0x20, 0x20, 0x20)),
                StrokeThickness = 1.5
            };
            ToolTip.SetTip(dot, $"Ghost wake ({gw.TimeText}): {gw.SourceName}");
            Canvas.SetLeft(dot, gx - 4);
            Canvas.SetTop(dot, gy - 4);
            _markersLayer.Children.Add(dot);
        }

        // Now marker
        var nowSample = pastSamples[^1];
        Canvas.SetLeft(_nowMarker, ToX(proj.NowFraction));
        Canvas.SetTop(_nowMarker, ToY(nowSample.Level));
        var nowColor = StateColor(nowSample.State, sleepColor, quietColor, accentColor, blockedColor);
        _nowOuter.Fill = new ImmutableSolidColorBrush(Color.FromArgb(110, nowColor.R, nowColor.G, nowColor.B));
        _nowMiddle.Fill = new ImmutableSolidColorBrush(Color.FromArgb(64, nowColor.R, nowColor.G, nowColor.B));
        _nowCore.Fill = new ImmutableSolidColorBrush(IsLight ? nowColor : Colors.White);

        // Phase summary bar underneath X-axis
        var phaseList = proj.PhaseSegments.Where(p => p.EndFraction - p.StartFraction >= 0.015).ToList();
        if (phaseList.Count == 0)
        {
            phaseList.Add(new DayCyclePhaseSegment(0, 1, DayCycleState.Active, "Awake"));
        }

        for (var i = 0; i < phaseList.Count; i++)
        {
            var seg = phaseList[i];
            var span = Math.Max(0.02, seg.EndFraction - seg.StartFraction);
            _phaseBar.ColumnDefinitions.Add(new ColumnDefinition(span, GridUnitType.Star));

            var c = StateColor(seg.State, sleepColor, quietColor, accentColor, blockedColor);
            var bgOpacity = seg.State == DayCycleState.Future ? (byte)18 : (byte)36;

            var pill = new Border
            {
                Background = new ImmutableSolidColorBrush(Color.FromArgb(bgOpacity, c.R, c.G, c.B)),
                CornerRadius = new CornerRadius(4),
                Child = span >= 0.12
                    ? new TextBlock
                    {
                        Text = seg.Label,
                        FontSize = 10.5,
                        FontWeight = FontWeight.Medium,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                        Foreground = new ImmutableSolidColorBrush(c),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                    : null
            };
            ToolTip.SetTip(pill, seg.Label);
            Grid.SetColumn(pill, i);
            _phaseBar.Children.Add(pill);
        }
    }

    private void DrawPlaceholderBaseline(Color accentColor, IBrush mutedBrush)
    {
        var geom = new StreamGeometry();
        using (var gc = geom.Open())
        {
            gc.BeginFigure(new Point(PlotLeft, ToY(0.72)), false);
            gc.LineTo(new Point(PlotLeft + PlotWidth, ToY(0.72)));
        }
        _strokePath.Data = geom;
        _bloomPath.Data = geom;
        _areaPath.Data = null;
        _strokePath.Stroke = mutedBrush;
        _bloomPath.Stroke = mutedBrush;
        _futureStrokePath.IsVisible = false;

        Canvas.SetLeft(_nowMarker, ToX(DateTime.Now.TimeOfDay.TotalHours / 24.0));
        Canvas.SetTop(_nowMarker, ToY(0.72));
        _nowOuter.Fill = new ImmutableSolidColorBrush(Color.FromArgb(80, accentColor.R, accentColor.G, accentColor.B));
        _nowMiddle.Fill = new ImmutableSolidColorBrush(Color.FromArgb(40, accentColor.R, accentColor.G, accentColor.B));
        _nowCore.Fill = new ImmutableSolidColorBrush(accentColor);
    }

    private static IBrush BuildHorizontalStateGradient(
        IReadOnlyList<DayCycleSample> samples,
        Color sleep,
        Color quiet,
        Color active,
        Color blocked)
    {
        var firstX = samples[0].HourFraction;
        var lastX = Math.Max(firstX + 0.001, samples[^1].HourFraction);
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative)
        };

        var step = Math.Max(1, samples.Count / 16);
        for (var i = 0; i < samples.Count; i += step)
        {
            var offset = (samples[i].HourFraction - firstX) / (lastX - firstX);
            brush.GradientStops.Add(new GradientStop(StateColor(samples[i].State, sleep, quiet, active, blocked), Math.Clamp(offset, 0, 1)));
        }
        brush.GradientStops.Add(new GradientStop(StateColor(samples[^1].State, sleep, quiet, active, blocked), 1.0));
        return brush;
    }

    private static Color StateColor(DayCycleState s, Color sleep, Color quiet, Color active, Color blocked) =>
        s switch
        {
            DayCycleState.Sleeping => sleep,
            DayCycleState.QuietOrDisplayOff => quiet,
            DayCycleState.Blocked => blocked,
            _ => active
        };

    private static T WithDynamicBrush<T>(T control, AvaloniaProperty property, string key) where T : Control
    {
        control.Bind(property, control.GetResourceObservable(key));
        return control;
    }

    private static IBrush CreateVerticalMask(double top, double bottom, params (double Offset, double Alpha)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, top, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(0, bottom, RelativeUnit.Absolute)
        };
        foreach (var (offset, alpha) in stops)
        {
            brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(alpha * 255), 255, 255, 255), offset));
        }
        return brush;
    }
}
