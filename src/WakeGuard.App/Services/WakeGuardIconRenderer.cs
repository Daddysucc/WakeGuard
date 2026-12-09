using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace WakeGuard.App.Services;

/// <summary>
/// Renders the WakeGuard Shield + Optically Centered Crescent Moon &amp; Star emblem
/// at any resolution using exact Euclidean signed-distance anti-aliasing (4x4 supersampled)
/// for both the application brand icon and the 4 dynamic tray status icons—zero System.Drawing.
/// </summary>
public static class WakeGuardIconRenderer
{
    private readonly record struct RgbaColor(byte R, byte G, byte B, byte A = 255);

    private readonly record struct IconPalette(
        RgbaColor OuterEdge,
        RgbaColor BevelTop,
        RgbaColor BevelBottom,
        RgbaColor FillTop,
        RgbaColor FillBottom,
        RgbaColor EmblemFill,
        RgbaColor EmblemGlow);

    private static readonly IconPalette BrandPalette = new(
        OuterEdge: new(10, 18, 32),       // Deep dark edge for light/dark taskbar contrast
        BevelTop: new(116, 188, 255),     // Bright cerulean bevel top
        BevelBottom: new(43, 108, 176),   // Rich sapphire bevel bottom
        FillTop: new(34, 62, 104),        // Sapphire top fill
        FillBottom: new(14, 26, 48),      // Midnight navy base
        EmblemFill: new(244, 249, 255),   // Luminous moonlit white
        EmblemGlow: new(96, 176, 255, 70));

    private static readonly (float X, float Y)[] ShieldPolygon = BuildShieldPolygon();
    private static readonly (float X, float Y)[] StarPolygon = BuildSparkleStarPolygon(
        centerX: 0.22f,
        centerY: -0.17f,
        outerRadius: 0.165f,
        innerRadius: 0.055f);

    public static WindowIcon CreateTrayWindowIcon(TrayStatusColor statusColor)
    {
        var palette = GetTrayPalette(statusColor);
        var icoBytes = BuildMultiSizeIcoBytes([16, 32], palette);
        using var ms = new MemoryStream(icoBytes);
        return new WindowIcon(ms);
    }

    public static WindowIcon CreateBrandWindowIcon()
    {
        var icoBytes = BuildBrandIcoBytes();
        using var ms = new MemoryStream(icoBytes);
        return new WindowIcon(ms);
    }

    public static Bitmap CreateBrandHeaderBitmap(int size = 32)
    {
        var pixels = RenderBgraPixels(size, BrandPalette);
        var wb = new WriteableBitmap(
            new PixelSize(size, size),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Unpremul);
        using var fb = wb.Lock();
        var rowBytes = size * 4;
        for (var y = 0; y < size; y++)
        {
            Marshal.Copy(pixels, y * rowBytes, fb.Address + y * fb.RowBytes, rowBytes);
        }
        return wb;
    }

    public static byte[] BuildBrandIcoBytes() =>
        BuildMultiSizeIcoBytes([16, 24, 32, 48, 64, 256], BrandPalette);

    public static byte[] RenderBgraPixels(int size, TrayStatusColor? trayStatus = null) =>
        RenderBgraPixels(size, trayStatus is { } status ? GetTrayPalette(status) : BrandPalette);

    private static IconPalette GetTrayPalette(TrayStatusColor statusColor) =>
        statusColor switch
        {
            TrayStatusColor.Green => new IconPalette(
                OuterEdge: new(6, 43, 30),
                BevelTop: new(110, 242, 175),
                BevelBottom: new(16, 156, 94),
                FillTop: new(46, 208, 128),
                FillBottom: new(14, 148, 86),
                EmblemFill: new(255, 255, 255),
                EmblemGlow: new(167, 243, 208, 55)),

            TrayStatusColor.Amber => new IconPalette(
                OuterEdge: new(43, 25, 4),
                BevelTop: new(254, 215, 102),
                BevelBottom: new(202, 122, 12),
                FillTop: new(251, 191, 36),
                FillBottom: new(217, 119, 6),
                EmblemFill: new(22, 26, 34),
                EmblemGlow: new(255, 243, 196, 65)),

            TrayStatusColor.Red => new IconPalette(
                OuterEdge: new(45, 10, 14),
                BevelTop: new(254, 165, 165),
                BevelBottom: new(185, 28, 28),
                FillTop: new(248, 113, 113),
                FillBottom: new(204, 42, 46),
                EmblemFill: new(255, 255, 255),
                EmblemGlow: new(254, 202, 202, 55)),

            _ => new IconPalette(
                OuterEdge: new(20, 25, 35),
                BevelTop: new(192, 206, 224),
                BevelBottom: new(88, 102, 122),
                FillTop: new(148, 163, 184),
                FillBottom: new(94, 108, 130),
                EmblemFill: new(248, 250, 252),
                EmblemGlow: new(226, 232, 240, 45))
        };

    private static byte[] BuildMultiSizeIcoBytes(int[] sizes, IconPalette palette)
    {
        var frames = new List<(int Size, byte[] DibBytes)>(sizes.Length);
        foreach (var size in sizes)
        {
            frames.Add((size, RenderSingleDibFrame(size, palette)));
        }

        const int iconDirSize = 6;
        var entriesSize = frames.Count * 16;
        var totalSize = iconDirSize + entriesSize + frames.Sum(f => f.DibBytes.Length);

        using var ms = new MemoryStream(totalSize);
        using var bw = new BinaryWriter(ms);

        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)frames.Count);

        var offset = iconDirSize + entriesSize;
        foreach (var (size, dib) in frames)
        {
            bw.Write((byte)(size >= 256 ? 0 : size));
            bw.Write((byte)(size >= 256 ? 0 : size));
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write((uint)dib.Length);
            bw.Write((uint)offset);
            offset += dib.Length;
        }

        foreach (var (_, dib) in frames)
        {
            bw.Write(dib);
        }

        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] RenderSingleDibFrame(int size, IconPalette palette)
    {
        const int headerSize = 40;
        var pixels = RenderBgraPixels(size, palette);
        var xorSize = pixels.Length;
        var andStride = ((size + 31) / 32) * 4;
        var andSize = size * andStride;

        using var ms = new MemoryStream(headerSize + xorSize + andSize);
        using var bw = new BinaryWriter(ms);

        bw.Write((uint)headerSize);
        bw.Write(size);
        bw.Write(size * 2);
        bw.Write((ushort)1);
        bw.Write((ushort)32);
        bw.Write((uint)0);
        bw.Write((uint)(xorSize + andSize));
        bw.Write(0);
        bw.Write(0);
        bw.Write((uint)0);
        bw.Write((uint)0);

        // ICO XOR mask stores bottom-up BGRA rows
        var rowBytes = size * 4;
        for (var y = size - 1; y >= 0; y--)
        {
            bw.Write(pixels, y * rowBytes, rowBytes);
        }

        bw.Write(new byte[andSize]);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] RenderBgraPixels(int size, IconPalette palette)
    {
        var pixels = new byte[size * size * 4];
        const int sub = 4;
        const float invSubSq = 1f / (sub * sub);
        var aaWidth = MathF.Max(0.025f, 1.35f / size);
        var isSmall = size <= 32;
        var outerEdgeWidth = isSmall ? 0.055f : 0.040f;
        var bevelWidth = isSmall ? 0.075f : 0.072f;
        var borderTotal = outerEdgeWidth + bevelWidth;
        var coordScale = isSmall ? 0.94f : 1.0f;

        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                float accR = 0, accG = 0, accB = 0, accA = 0;

                for (var sy = 0; sy < sub; sy++)
                {
                    var py = ((((y + (sy + 0.5f) / sub) / size) * 2f) - 1f) * coordScale;
                    var gradT = Math.Clamp((py + 0.85f) / 1.72f, 0f, 1f);

                    for (var sx = 0; sx < sub; sx++)
                    {
                        var px = ((((x + (sx + 0.5f) / sub) / size) * 2f) - 1f) * coordScale;

                        var shieldSdf = SignedDistanceToPolygon(ShieldPolygon, px, py);
                        var outerCov = Math.Clamp(0.5f - (shieldSdf / aaWidth), 0f, 1f);
                        if (outerCov <= 0.001f)
                        {
                            continue;
                        }

                        var r = Lerp(palette.FillTop.R, palette.FillBottom.R, gradT);
                        var g = Lerp(palette.FillTop.G, palette.FillBottom.G, gradT);
                        var b = Lerp(palette.FillTop.B, palette.FillBottom.B, gradT);

                        // Inner bevel border + thin outer contrast edge
                        var innerDist = -shieldSdf;
                        if (innerDist < borderTotal + aaWidth)
                        {
                            var bevelR = Lerp(palette.BevelTop.R, palette.BevelBottom.R, gradT);
                            var bevelG = Lerp(palette.BevelTop.G, palette.BevelBottom.G, gradT);
                            var bevelB = Lerp(palette.BevelTop.B, palette.BevelBottom.B, gradT);

                            var bevelCov = Math.Clamp(0.5f - ((innerDist - borderTotal) / aaWidth), 0f, 1f);
                            r = Lerp(r, bevelR, bevelCov);
                            g = Lerp(g, bevelG, bevelCov);
                            b = Lerp(b, bevelB, bevelCov);

                            var edgeCov = Math.Clamp(0.5f - ((innerDist - outerEdgeWidth) / aaWidth), 0f, 1f);
                            r = Lerp(r, palette.OuterEdge.R, edgeCov);
                            g = Lerp(g, palette.OuterEdge.G, edgeCov);
                            b = Lerp(b, palette.OuterEdge.B, edgeCov);
                        }

                        // Optically centered Crescent Moon + Nested 4-point Sparkle Star
                        var dMoonOuter = MathF.Sqrt((px + 0.01f) * (px + 0.01f) + (py + 0.05f) * (py + 0.05f)) - 0.36f;
                        var dMoonCut = MathF.Sqrt((px - 0.17f) * (px - 0.17f) + (py + 0.13f) * (py + 0.13f)) - 0.29f;
                        var dCrescent = MathF.Max(dMoonOuter, -dMoonCut);
                        var dStar = SignedDistanceToPolygon(StarPolygon, px, py);
                        var emblemSdf = MathF.Min(dCrescent, dStar);

                        // Subtle ambient halo on larger renders
                        if (!isSmall && emblemSdf > 0f && emblemSdf < 0.18f && innerDist > borderTotal)
                        {
                            var glowT = (1f - (emblemSdf / 0.18f));
                            var glowAlpha = glowT * glowT * (palette.EmblemGlow.A / 255f);
                            r = Lerp(r, palette.EmblemGlow.R, glowAlpha);
                            g = Lerp(g, palette.EmblemGlow.G, glowAlpha);
                            b = Lerp(b, palette.EmblemGlow.B, glowAlpha);
                        }

                        var emblemCov = Math.Clamp(0.5f - (emblemSdf / aaWidth), 0f, 1f);
                        if (emblemCov > 0f)
                        {
                            r = Lerp(r, palette.EmblemFill.R, emblemCov);
                            g = Lerp(g, palette.EmblemFill.G, emblemCov);
                            b = Lerp(b, palette.EmblemFill.B, emblemCov);
                        }

                        accR += r * outerCov;
                        accG += g * outerCov;
                        accB += b * outerCov;
                        accA += outerCov;
                    }
                }

                var idx = ((y * size) + x) * 4;
                if (accA > 0.001f)
                {
                    pixels[idx] = (byte)Math.Clamp(accB / accA, 0f, 255f);
                    pixels[idx + 1] = (byte)Math.Clamp(accG / accA, 0f, 255f);
                    pixels[idx + 2] = (byte)Math.Clamp(accR / accA, 0f, 255f);
                    pixels[idx + 3] = (byte)Math.Clamp(accA * invSubSq * 255f, 0f, 255f);
                }
            }
        }

        return pixels;
    }

    private static float Lerp(float a, float b, float t) => a + ((b - a) * t);

    private static (float X, float Y)[] BuildShieldPolygon()
    {
        var pts = new List<(float X, float Y)>(96);

        // Top arch: gently curved Fluent shield crest from (-0.64, -0.66) through (0, -0.84) to (+0.64, -0.66)
        for (var i = 0; i <= 16; i++)
        {
            var t = i / 16f;
            var x = -0.64f + (1.28f * t);
            var y = -0.66f - (0.18f * MathF.Cos(x * (MathF.PI / 1.28f)));
            pts.Add((x, y));
        }

        // Smooth top-right shoulder arc -> (0.72, -0.52)
        AddQuadraticBezier(pts, (0.64f, -0.66f), (0.72f, -0.64f), (0.72f, -0.52f), 8);

        // Right side + sleek curved lower taper -> smooth bottom point (0, 0.86)
        AddCubicBezier(pts, (0.72f, -0.52f), (0.72f, 0.16f), (0.50f, 0.58f), (0.06f, 0.84f), 20);
        AddQuadraticBezier(pts, (0.06f, 0.84f), (0f, 0.875f), (-0.06f, 0.84f), 6);

        // Left side ascending mirror -> (-0.72, -0.52) -> top-left shoulder -> (-0.64, -0.66)
        AddCubicBezier(pts, (-0.06f, 0.84f), (-0.50f, 0.58f), (-0.72f, 0.16f), (-0.72f, -0.52f), 20);
        AddQuadraticBezier(pts, (-0.72f, -0.52f), (-0.72f, -0.64f), (-0.64f, -0.66f), 7);

        return [.. pts];
    }

    private static (float X, float Y)[] BuildSparkleStarPolygon(
        float centerX,
        float centerY,
        float outerRadius,
        float innerRadius)
    {
        var pts = new (float X, float Y)[8];
        for (var i = 0; i < 8; i++)
        {
            var angle = (i * MathF.PI / 4f) - (MathF.PI / 2f);
            var r = (i % 2 == 0) ? outerRadius : innerRadius;
            pts[i] = (
                centerX + (r * MathF.Cos(angle)),
                centerY + (r * MathF.Sin(angle)));
        }
        return pts;
    }

    private static void AddQuadraticBezier(
        List<(float X, float Y)> pts,
        (float X, float Y) p0,
        (float X, float Y) p1,
        (float X, float Y) p2,
        int steps)
    {
        for (var i = 1; i <= steps; i++)
        {
            var t = i / (float)steps;
            var u = 1f - t;
            var x = (u * u * p0.X) + (2f * u * t * p1.X) + (t * t * p2.X);
            var y = (u * u * p0.Y) + (2f * u * t * p1.Y) + (t * t * p2.Y);
            pts.Add((x, y));
        }
    }

    private static void AddCubicBezier(
        List<(float X, float Y)> pts,
        (float X, float Y) p0,
        (float X, float Y) p1,
        (float X, float Y) p2,
        (float X, float Y) p3,
        int steps)
    {
        for (var i = 1; i <= steps; i++)
        {
            var t = i / (float)steps;
            var u = 1f - t;
            var uu = u * u;
            var tt = t * t;
            var x = (uu * u * p0.X) + (3f * uu * t * p1.X) + (3f * u * tt * p2.X) + (tt * t * p3.X);
            var y = (uu * u * p0.Y) + (3f * uu * t * p1.Y) + (3f * u * tt * p2.Y) + (tt * t * p3.Y);
            pts.Add((x, y));
        }
    }

    private static float SignedDistanceToPolygon((float X, float Y)[] poly, float px, float py)
    {
        var n = poly.Length;
        var minDistSq = float.MaxValue;
        var inside = false;

        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            var (ax, ay) = poly[j];
            var (bx, by) = poly[i];

            if (((ay > py) != (by > py))
                && (px < ((bx - ax) * (py - ay) / ((by - ay) + 1e-12f)) + ax))
            {
                inside = !inside;
            }

            var dx = bx - ax;
            var dy = by - ay;
            var lenSq = dx * dx + dy * dy;
            var t = lenSq > 1e-12f ? Math.Clamp(((px - ax) * dx + (py - ay) * dy) / lenSq, 0f, 1f) : 0f;
            var projX = ax + (t * dx);
            var projY = ay + (t * dy);
            var dSq = ((px - projX) * (px - projX)) + ((py - projY) * (py - projY));
            if (dSq < minDistSq)
            {
                minDistSq = dSq;
            }
        }

        var dist = MathF.Sqrt(minDistSq);
        return inside ? -dist : dist;
    }
}
