using System.Globalization;

namespace WakeGuard.App.Services;

/// <summary>
/// Centralized local timestamp, duration, and pluralization formatting shared across all WakeGuard views.
/// </summary>
public static class DisplayFormatHelper
{
    public static string FormatLocalTimestamp(DateTimeOffset utc, DateTimeOffset? nowOverride = null)
    {
        var local = utc.ToLocalTime();
        var nowLocal = (nowOverride ?? DateTimeOffset.Now).ToLocalTime();
        if (local.Date == nowLocal.Date)
        {
            return $"Today, {local.ToString("h:mm tt", CultureInfo.CurrentCulture)}";
        }
        if (local.Date == nowLocal.Date.AddDays(-1))
        {
            return $"Yesterday, {local.ToString("h:mm tt", CultureInfo.CurrentCulture)}";
        }
        if (local.Year == nowLocal.Year)
        {
            return local.ToString("MMM d, h:mm tt", CultureInfo.CurrentCulture);
        }
        return local.ToString("MMM d, yyyy, h:mm tt", CultureInfo.CurrentCulture);
    }

    public static string FormatLocalDate(DateOnly date) =>
        date.ToString("MMM d, yyyy", CultureInfo.CurrentCulture);

    public static string Pluralize(int count, string singular, string? plural = null) =>
        $"{count} {(count == 1 ? singular : plural ?? singular + "s")}";

    /// <summary>
    /// Formats temporary mitigation countdowns cleanly: no ticking seconds above 2 minutes.
    /// </summary>
    public static string FormatMitigationRemaining(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero)
        {
            return "expiring soon";
        }
        if (remaining < TimeSpan.FromMinutes(1))
        {
            return $"{Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds))}s";
        }
        if (remaining < TimeSpan.FromMinutes(2))
        {
            return $"{(int)remaining.TotalMinutes}m {remaining.Seconds}s";
        }
        if (remaining < TimeSpan.FromHours(1))
        {
            return $"{Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes))}m";
        }
        return $"{(int)remaining.TotalHours}h {remaining.Minutes}m";
    }
}
