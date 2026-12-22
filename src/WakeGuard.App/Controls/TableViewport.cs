using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace WakeGuard.App.Controls;

/// <summary>
/// A table-hosting ScrollViewer that locks its child Grid to an exact finite width
/// so long cell text wraps or truncates instead of stretching columns or introducing
/// unintended horizontal scrolling. Falls back to horizontal scrolling only when the
/// available width drops below <see cref="MinTableWidth"/>, still using a finite width.
/// </summary>
public sealed class TableViewport : ScrollViewer
{
    public static readonly StyledProperty<double> MinTableWidthProperty =
        AvaloniaProperty.Register<TableViewport, double>(nameof(MinTableWidth), 0.0);

    static TableViewport()
    {
        AffectsMeasure<TableViewport>(MinTableWidthProperty);
    }

    public TableViewport()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
    }

    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    public double MinTableWidth
    {
        get => GetValue(MinTableWidthProperty);
        set => SetValue(MinTableWidthProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var minW = MinTableWidth;
        if (Content is Control child)
        {
            if (!double.IsInfinity(availableSize.Width) && availableSize.Width > 0)
            {
                var needsHScroll = minW > 0 && availableSize.Width + 0.5 < minW;
                HorizontalScrollBarVisibility = needsHScroll
                    ? ScrollBarVisibility.Auto
                    : ScrollBarVisibility.Disabled;
                child.Width = needsHScroll ? minW : availableSize.Width;
                if (!needsHScroll && Offset.X != 0)
                {
                    Offset = new Vector(0, Offset.Y);
                }
            }
            else if (minW > 0)
            {
                child.Width = minW;
            }
        }

        var measured = base.MeasureOverride(availableSize);
        return !double.IsInfinity(availableSize.Width)
            ? new Size(Math.Min(measured.Width, availableSize.Width), measured.Height)
            : measured;
    }
}
