using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace WakeGuard.App.Services;

/// <summary>
/// High-contrast, Okabe-Ito colorblind-safe palette paired with distinct geometric
/// stripe/hatch patterns and borders so every 24-hour timeline state remains
/// distinguishable across deuteranopia, protanopia, tritanopia, and monochrome views.
/// </summary>
public static class TimelineBarPalette
{
    public static IBrush AsleepFill { get; }
    public static IBrush AsleepBorder { get; }

    public static IBrush PoweredOffFill { get; }
    public static IBrush PoweredOffBorder { get; }

    public static IBrush DisplayOffFill { get; }
    public static IBrush DisplayOffBorder { get; }

    public static IBrush DisplayBlockedFill { get; }
    public static IBrush DisplayBlockedBorder { get; }

    public static IBrush SleepBlockedFill { get; }
    public static IBrush SleepBlockedBorder { get; }

    public static IBrush MarkerPlanFill { get; }
    public static IBrush MarkerBootFill { get; }
    public static IBrush MarkerWakeFill { get; }
    public static IBrush MarkerDefaultFill { get; }
    public static IBrush MarkerOutlineStroke { get; }

    static TimelineBarPalette()
    {
        AsleepFill = Solid(Color.FromRgb(0x00, 0x72, 0xB2));
        AsleepBorder = Solid(Color.FromRgb(0x38, 0xA3, 0xE0));

        PoweredOffFill = BuildDiagonalStripeBrush(
            Color.FromRgb(0x25, 0x2B, 0x36),
            Color.FromRgb(0x5C, 0x68, 0x7D),
            tileSize: 8,
            thickness: 1.8,
            reverseDiagonal: false);
        PoweredOffBorder = Solid(Color.FromRgb(0x64, 0x74, 0x8B));

        DisplayOffFill = BuildHorizontalStripeBrush(
            Color.FromRgb(0x56, 0xB4, 0xE9),
            Color.FromRgb(0x1B, 0x5E, 0x8A),
            tileHeight: 6,
            thickness: 1.6);
        DisplayOffBorder = Solid(Color.FromRgb(0x8E, 0xD0, 0xF5));

        DisplayBlockedFill = BuildDiagonalStripeBrush(
            Color.FromRgb(0xF0, 0xE4, 0x42),
            Color.FromRgb(0x7A, 0x68, 0x00),
            tileSize: 8,
            thickness: 2.0,
            reverseDiagonal: false);
        DisplayBlockedBorder = Solid(Color.FromRgb(0xFF, 0xF2, 0x75));

        SleepBlockedFill = BuildDiagonalStripeBrush(
            Color.FromRgb(0xD5, 0x5E, 0x00),
            Color.FromRgb(0x5E, 0x22, 0x00),
            tileSize: 8,
            thickness: 2.2,
            reverseDiagonal: true);
        SleepBlockedBorder = Solid(Color.FromRgb(0xFF, 0x9B, 0x54));

        MarkerPlanFill = Solid(Color.FromRgb(0xCC, 0x79, 0xA7));
        MarkerBootFill = Solid(Color.FromRgb(0xF8, 0xFA, 0xFC));
        MarkerWakeFill = Solid(Color.FromRgb(0x7C, 0xE8, 0xFF));
        MarkerDefaultFill = Solid(Color.FromRgb(0xCB, 0xD5, 0xE1));
        MarkerOutlineStroke = Solid(Color.FromRgb(0x0D, 0x10, 0x16));
    }

    private static ImmutableSolidColorBrush Solid(Color color) => new(color);

    private static DrawingBrush BuildDiagonalStripeBrush(
        Color bgColor,
        Color stripeColor,
        double tileSize,
        double thickness,
        bool reverseDiagonal)
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing
        {
            Brush = Solid(bgColor),
            Geometry = new RectangleGeometry(new Rect(0, 0, tileSize, tileSize))
        });

        var pen = new Pen(Solid(stripeColor), thickness);
        if (reverseDiagonal)
        {
            group.Children.Add(new GeometryDrawing { Pen = pen, Geometry = new LineGeometry(new Point(0, 0), new Point(tileSize, tileSize)) });
            group.Children.Add(new GeometryDrawing { Pen = pen, Geometry = new LineGeometry(new Point(-tileSize, 0), new Point(tileSize, tileSize * 2)) });
            group.Children.Add(new GeometryDrawing { Pen = pen, Geometry = new LineGeometry(new Point(0, -tileSize), new Point(tileSize * 2, tileSize)) });
        }
        else
        {
            group.Children.Add(new GeometryDrawing { Pen = pen, Geometry = new LineGeometry(new Point(0, tileSize), new Point(tileSize, 0)) });
            group.Children.Add(new GeometryDrawing { Pen = pen, Geometry = new LineGeometry(new Point(-tileSize, tileSize), new Point(tileSize, -tileSize)) });
            group.Children.Add(new GeometryDrawing { Pen = pen, Geometry = new LineGeometry(new Point(0, tileSize * 2), new Point(tileSize * 2, 0)) });
        }

        return new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            SourceRect = new RelativeRect(0, 0, tileSize, tileSize, RelativeUnit.Absolute),
            DestinationRect = new RelativeRect(0, 0, tileSize, tileSize, RelativeUnit.Absolute)
        };
    }

    private static DrawingBrush BuildHorizontalStripeBrush(
        Color bgColor,
        Color stripeColor,
        double tileHeight,
        double thickness)
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing
        {
            Brush = Solid(bgColor),
            Geometry = new RectangleGeometry(new Rect(0, 0, 8, tileHeight))
        });

        var pen = new Pen(Solid(stripeColor), thickness);
        group.Children.Add(new GeometryDrawing
        {
            Pen = pen,
            Geometry = new LineGeometry(new Point(0, tileHeight * 0.5), new Point(8, tileHeight * 0.5))
        });

        return new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            SourceRect = new RelativeRect(0, 0, 8, tileHeight, RelativeUnit.Absolute),
            DestinationRect = new RelativeRect(0, 0, 8, tileHeight, RelativeUnit.Absolute)
        };
    }
}
