using Avalonia.Media;

namespace WakeGuard.App.Services;

/// <summary>
/// Windows 11 Mica tint recipe ported 1:1 from Afterglow: preserves the tinted luminosity
/// while blending the desktop wallpaper color faintly underneath.
/// </summary>
public static class MicaRecipe
{
    public static Color DarkTint { get; } = Color.FromRgb(32, 32, 32);
    public const double DarkTintOpacity = 0.8;

    public static Color LightTint { get; } = Color.FromRgb(243, 243, 243);
    public const double LightTintOpacity = 0.5;

    public static Color Apply(Color wallpaper, Color tint, double tintOpacity)
    {
        var backdrop = ToUnit(wallpaper);
        var tintColor = ToUnit(tint);

        var luminosityLayer = SetLuminosity(backdrop, Luminosity(tintColor));
        var tintLayer = SetLuminosity(tintColor, Luminosity(luminosityLayer));
        var r = Lerp(luminosityLayer.R, tintLayer.R, tintOpacity);
        var g = Lerp(luminosityLayer.G, tintLayer.G, tintOpacity);
        var b = Lerp(luminosityLayer.B, tintLayer.B, tintOpacity);

        return Color.FromRgb(ToByte(r), ToByte(g), ToByte(b));
    }

    private static double Luminosity((double R, double G, double B) c) =>
        0.3 * c.R + 0.59 * c.G + 0.11 * c.B;

    private static (double R, double G, double B) SetLuminosity((double R, double G, double B) c, double luminosity)
    {
        var d = luminosity - Luminosity(c);
        return Clip((c.R + d, c.G + d, c.B + d));
    }

    private static (double R, double G, double B) Clip((double R, double G, double B) c)
    {
        var l = Luminosity(c);
        var n = Math.Min(c.R, Math.Min(c.G, c.B));
        var x = Math.Max(c.R, Math.Max(c.G, c.B));

        if (n < 0)
        {
            c = (
                l + (c.R - l) * l / (l - n),
                l + (c.G - l) * l / (l - n),
                l + (c.B - l) * l / (l - n)
            );
        }

        if (x > 1)
        {
            c = (
                l + (c.R - l) * (1 - l) / (x - l),
                l + (c.G - l) * (1 - l) / (x - l),
                l + (c.B - l) * (1 - l) / (x - l)
            );
        }

        return c;
    }

    private static (double R, double G, double B) ToUnit(Color c) =>
        (c.R / 255.0, c.G / 255.0, c.B / 255.0);

    private static double Lerp(double from, double to, double amount) =>
        from + (to - from) * amount;

    private static byte ToByte(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);
}
