using System.Globalization;
using System.Text;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

public static class CsvExporter
{
    public static string ExportEntities(IEnumerable<RequestEntity> entities)
    {
        var sb = new StringBuilder();
        sb.AppendLine("CallerType,CanonicalName,Status,IsDrifted,IsManaged,LastOccurrenceUtc,TotalViolations,ObservedRequestTypes,DesiredOverrideTypes,ObservedOverrideTypes,ResolvedPath,UserNote");

        foreach (var e in entities)
        {
            var lastOcc = e.LastViolationUtc ?? e.DateAddedUtc;
            sb.Append(Escape(e.CallerType.ToString())).Append(',')
              .Append(Escape(e.CanonicalName)).Append(',')
              .Append(Escape(e.Status.ToString())).Append(',')
              .Append(e.IsDrifted ? "true" : "false").Append(',')
              .Append(e.IsManaged ? "true" : "false").Append(',')
              .Append(Escape(lastOcc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))).Append(',')
              .Append(e.TotalViolationCount.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(Escape(PowerRequestTypeHelper.FormatFlags(e.ObservedRequestTypes))).Append(',')
              .Append(Escape(PowerRequestTypeHelper.FormatFlags(e.DesiredOverrideTypes))).Append(',')
              .Append(Escape(PowerRequestTypeHelper.FormatFlags(e.LastObservedOverrideTypes))).Append(',')
              .Append(Escape(e.ResolvedPath ?? string.Empty)).Append(',')
              .AppendLine(Escape(e.UserNote ?? string.Empty));
        }

        return sb.ToString();
    }

    public static string ExportTimeline(IEnumerable<TimelineEntry> entries, TimeZoneInfo? timeZone = null)
    {
        var tz = timeZone ?? TimeZoneInfo.Local;
        var sb = new StringBuilder();
        sb.AppendLine("StartLocal,EndLocal,Category,DurationSeconds,Title,Headline,Culprit,RequestTypes,AudioAttribution,Source,EventId,Details");

        foreach (var e in entries)
        {
            var startLocal = TimeZoneInfo.ConvertTime(e.StartUtc, tz).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var endLocal = e.EndUtc is { } end
                ? TimeZoneInfo.ConvertTime(end, tz).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : string.Empty;
            var durSec = e.Duration is { } d
                ? ((int)Math.Round(d.TotalSeconds)).ToString(CultureInfo.InvariantCulture)
                : string.Empty;

            sb.Append(Escape(startLocal)).Append(',')
              .Append(Escape(endLocal)).Append(',')
              .Append(Escape(e.Category.ToString())).Append(',')
              .Append(durSec).Append(',')
              .Append(Escape(e.Title)).Append(',')
              .Append(Escape(e.Headline)).Append(',')
              .Append(Escape(e.CulpritName ?? string.Empty)).Append(',')
              .Append(Escape(e.RequestTypes ?? string.Empty)).Append(',')
              .Append(Escape(e.AudioSessionsSummary ?? string.Empty)).Append(',')
              .Append(Escape(e.SourceKind)).Append(',')
              .Append(e.EventId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
              .AppendLine(Escape(e.Details));
        }

        return sb.ToString();
    }

    private static string Escape(string value)
    {
        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"")}\"";
    }
}
