using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;
using WakeGuard.Core.Models;

namespace WakeGuard.App.Views;

public partial class TimelineView : UserControl
{
    private TimelineViewModel? _vm;

    public TimelineView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        TimelineBarCanvas.SizeChanged += (_, _) => RenderDayBar();
        ActualThemeVariantChanged += (_, _) => RenderDayBar();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.BarSegmentsUpdated -= OnBarSegmentsUpdated;
            _vm.ScrollToEntryRequested -= OnScrollToEntryRequested;
        }

        _vm = DataContext as TimelineViewModel;
        if (_vm is not null)
        {
            _vm.BarSegmentsUpdated += OnBarSegmentsUpdated;
            _vm.ScrollToEntryRequested += OnScrollToEntryRequested;
            RenderDayBar();
        }
    }

    private void OnBarSegmentsUpdated(object? sender, EventArgs e) => RenderDayBar();

    private void OnScrollToEntryRequested(object? sender, TimelineEntryRowViewModel entry) =>
        TimelineListBox.ScrollIntoView(entry);

    private void RenderDayBar()
    {
        TimelineBarCanvas.Children.Clear();
        var width = TimelineBarCanvas.Bounds.Width;
        var height = TimelineBarCanvas.Bounds.Height;
        if (width <= 10 || height <= 10 || _vm is null)
        {
            return;
        }

        var gridBrush = Application.Current?.TryFindResource("DividerBrush", ActualThemeVariant, out var res) == true && res is IBrush b
            ? b
            : new ImmutableSolidColorBrush(Color.FromArgb(80, 128, 128, 128));

        for (var h = 6; h <= 18; h += 6)
        {
            var gx = width * (h / 24.0);
            TimelineBarCanvas.Children.Add(new Line
            {
                StartPoint = new Point(gx, 0),
                EndPoint = new Point(gx, height),
                Stroke = gridBrush,
                StrokeThickness = 1
            });
        }

        var segments = _vm.BarSegments;
        foreach (var seg in segments.Where(s => !s.IsMarker))
        {
            var left = Math.Clamp(seg.StartHour / 24.0, 0.0, 1.0) * width;
            var right = Math.Clamp(seg.EndHour / 24.0, 0.0, 1.0) * width;
            var spanW = Math.Max(3.0, right - left);
            var (fill, border) = ResolveSpanBrushes(seg);

            var rect = new Rectangle
            {
                Width = spanW,
                Height = Math.Max(14.0, height - 8),
                Fill = fill,
                Stroke = border,
                StrokeThickness = 1,
                RadiusX = 3,
                RadiusY = 3,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            Canvas.SetLeft(rect, left);
            Canvas.SetTop(rect, 4);
            ToolTip.SetTip(rect, seg.TooltipText);
            rect.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                _vm.SelectByBarSegment(seg);
            };
            TimelineBarCanvas.Children.Add(rect);
        }

        foreach (var seg in segments.Where(s => s.IsMarker))
        {
            var x = Math.Clamp(seg.StartHour / 24.0, 0.0, 1.0) * width;
            var fill = seg.Category switch
            {
                TimelineCategory.PlanChanged => TimelineBarPalette.MarkerPlanFill,
                TimelineCategory.BootShutdown => TimelineBarPalette.MarkerBootFill,
                TimelineCategory.SleepResume => TimelineBarPalette.MarkerWakeFill,
                _ => TimelineBarPalette.MarkerDefaultFill
            };

            const double markerSize = 9;
            var diamond = new Rectangle
            {
                Width = markerSize,
                Height = markerSize,
                Fill = fill,
                Stroke = TimelineBarPalette.MarkerOutlineStroke,
                StrokeThickness = 1.4,
                RenderTransformOrigin = RelativePoint.Center,
                RenderTransform = new RotateTransform(45),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            Canvas.SetLeft(diamond, Math.Clamp(x - markerSize / 2.0, 0, Math.Max(0, width - markerSize)));
            Canvas.SetTop(diamond, Math.Max(0, (height - markerSize) / 2.0));
            ToolTip.SetTip(diamond, seg.TooltipText);
            diamond.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                _vm.SelectByBarSegment(seg);
            };
            TimelineBarCanvas.Children.Add(diamond);
        }
    }

    private static (IBrush Fill, IBrush Border) ResolveSpanBrushes(TimelineBarSegment seg)
    {
        if (string.Equals(seg.SegmentKind, "PoweredOff", StringComparison.OrdinalIgnoreCase))
        {
            return (TimelineBarPalette.PoweredOffFill, TimelineBarPalette.PoweredOffBorder);
        }

        return seg.Category switch
        {
            TimelineCategory.SleepBlocked => (TimelineBarPalette.SleepBlockedFill, TimelineBarPalette.SleepBlockedBorder),
            TimelineCategory.DisplayBlocked => (TimelineBarPalette.DisplayBlockedFill, TimelineBarPalette.DisplayBlockedBorder),
            TimelineCategory.DisplayTransition => (TimelineBarPalette.DisplayOffFill, TimelineBarPalette.DisplayOffBorder),
            _ => (TimelineBarPalette.AsleepFill, TimelineBarPalette.AsleepBorder)
        };
    }
}
