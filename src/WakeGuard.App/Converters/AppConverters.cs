using System.Globalization;
using Avalonia.Data.Converters;

namespace WakeGuard.App.Converters;

/// <summary>
/// Ensures <c>ToolTip.Tip</c> stays unset (<c>null</c>) whenever a tooltip string is blank
/// so blank tooltip bubbles never appear on hover.
/// </summary>
public sealed class NonEmptyToolTipConverter : IValueConverter
{
    public static readonly NonEmptyToolTipConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var text = value as string;
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value;
}
