using System.Diagnostics.Eventing.Reader;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Events;

namespace WakeGuard.Core.Services;

public sealed record LastWakeInfo(
    DateTimeOffset? WakeTimeUtc,
    string WakeSource,
    string Details,
    string SourceKind);

public interface ILastWakeSourceProvider
{
    Task<LastWakeInfo> GetLastWakeAsync(CancellationToken cancellationToken = default);

    Task<LastWakeInfo> GetLastWakeAsync(DateTimeOffset? resumedAfterUtc, CancellationToken cancellationToken = default) =>
        GetLastWakeAsync(cancellationToken);
}

public static class LastWakeParser
{
    public static LastWakeInfo ParsePowerCfgLastWake(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return new LastWakeInfo(null, "Unknown", "No wake information returned by powercfg /lastwake.", "powercfg");
        }

        var lines = output
            .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        string? friendlyName = null;
        string? description = null;
        string? type = null;
        string? wakeSourceCount = null;
        string? reason = null;

        foreach (var line in lines)
        {
            if (line.StartsWith("Wake Source Count", StringComparison.OrdinalIgnoreCase))
            {
                wakeSourceCount = ExtractColonValue(line);
            }
            else if (line.StartsWith("Type:", StringComparison.OrdinalIgnoreCase))
            {
                type = ExtractColonValue(line);
            }
            else if (line.StartsWith("Friendly Name:", StringComparison.OrdinalIgnoreCase))
            {
                friendlyName = ExtractColonValue(line);
            }
            else if (line.StartsWith("Description:", StringComparison.OrdinalIgnoreCase))
            {
                description = ExtractColonValue(line);
            }
            else if (line.StartsWith("Owner Supplied Reason:", StringComparison.OrdinalIgnoreCase)
                     || line.StartsWith("Reason:", StringComparison.OrdinalIgnoreCase))
            {
                // Wake timers: names the scheduled task that set the timer
                reason = line[(line.IndexOf(':') + 1)..].Trim();
            }
        }

        if (wakeSourceCount == "0" && friendlyName is null && type is null)
        {
            return new LastWakeInfo(null, "None recorded", "Wake History Count - 0 / Wake Source Count - 0", "powercfg");
        }

        var source = friendlyName ?? description ?? type ?? "Unknown";
        var details = string.Join(" | ", new[] { type, description, friendlyName, reason }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return new LastWakeInfo(null, source, details.Length > 0 ? details : output.Trim(), "powercfg");
    }

    private static string? ExtractColonValue(string line)
    {
        var idx = line.IndexOfAny([':', '-']);
        if (idx < 0 || idx + 1 >= line.Length)
        {
            return null;
        }
        var val = line[(idx + 1)..].Trim();
        return val.Length == 0 ? null : val;
    }
}

/// <summary>
/// Queries the most recent <c>Microsoft-Windows-Power-Troubleshooter</c> Event ID 1
/// on demand (startup and S3/WoL resume), falling back to <c>powercfg /lastwake</c>.
/// </summary>
public sealed class WindowsLastWakeSourceProvider : ILastWakeSourceProvider
{
    private readonly IProcessRunner _runner;

    public WindowsLastWakeSourceProvider(IProcessRunner runner)
    {
        _runner = runner;
    }

    public Task<LastWakeInfo> GetLastWakeAsync(CancellationToken cancellationToken = default) =>
        GetLastWakeAsync(resumedAfterUtc: null, cancellationToken);

    public async Task<LastWakeInfo> GetLastWakeAsync(DateTimeOffset? resumedAfterUtc, CancellationToken cancellationToken = default)
    {
        try
        {
            var query = new EventLogQuery(
                "System",
                PathType.LogName,
                "*[System[Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and (EventID=1)]]")
            {
                ReverseDirection = true
            };

            using var reader = new EventLogReader(query);
            using var record = reader.ReadEvent();
            if (record is not null)
            {
                var wakeTime = record.TimeCreated is { } dt
                    ? new DateTimeOffset(dt.ToUniversalTime(), TimeSpan.Zero)
                    : (DateTimeOffset?)null;

                var isStaleForCurrentResume = resumedAfterUtc.HasValue
                    && wakeTime.HasValue
                    && wakeTime.Value < resumedAfterUtc.Value.AddSeconds(-20);

                if (!isStaleForCurrentResume)
                {
                    var description = record.FormatDescription() ?? string.Empty;
                    string? xml = null;
                    try { xml = record.ToXml(); } catch { }
                    var wakeSource = SystemEventParser.ExtractPowerTroubleshooterWakeSource(xml, description);
                    return new LastWakeInfo(wakeTime, wakeSource, description.Trim(), "Power-Troubleshooter (Event ID 1)");
                }
            }
        }
        catch
        {
            // Fall through to powercfg /lastwake
        }

        try
        {
            var res = await _runner.RunAsync(new ProcessCommand("powercfg", ["/lastwake"]), cancellationToken).ConfigureAwait(false);
            if (res.IsSuccess)
            {
                return LastWakeParser.ParsePowerCfgLastWake(res.StandardOutput);
            }
        }
        catch
        {
            // Return unknown safely
        }

        return new LastWakeInfo(null, "Unknown", "Could not read wake source.", "None");
    }
}
