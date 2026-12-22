using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Events;

public interface IEventLogReader
{
    Task<IReadOnlyList<NormalizedSystemEvent>> ReadSystemEventsAsync(
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// On-demand Windows <c>System</c> Event Log reader using time-bounded XPath queries.
/// Never invoked from the 30-second background polling loop.
/// </summary>
public sealed class WindowsEventLogReader : IEventLogReader
{
    private readonly IPowerPlanNameResolver? _planNameResolver;

    public WindowsEventLogReader(IPowerPlanNameResolver? planNameResolver = null)
    {
        _planNameResolver = planNameResolver;
    }
    public static string BuildXPathQuery(DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        var startIso = startUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var endIso = endUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        return $"*[System[" +
               $"TimeCreated[@SystemTime>='{startIso}' and @SystemTime<'{endIso}'] and (" +
               $"(Provider[@Name='{SystemEventParser.ProviderKernelPower}'] and (EventID=41 or EventID=42 or EventID=59 or EventID=107 or EventID=187 or EventID=506 or EventID=507 or EventID=566)) or " +
               $"(Provider[@Name='{SystemEventParser.ProviderPowerTroubleshooter}'] and EventID=1) or " +
               $"(Provider[@Name='{SystemEventParser.ProviderUserModePowerService}'] and EventID=12) or " +
               $"(Provider[@Name='{SystemEventParser.ProviderKernelGeneral}'] and (EventID=12 or EventID=13)) or " +
               $"(Provider[@Name='{SystemEventParser.ProviderUser32}'] and EventID=1074) or " +
               $"(Provider[@Name='{SystemEventParser.ProviderEventLog}'] and EventID=6008)" +
               $")]]";
    }

    public Task<IReadOnlyList<NormalizedSystemEvent>> ReadSystemEventsAsync(
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<NormalizedSystemEvent>>(() =>
        {
            var queryText = BuildXPathQuery(startUtc, endUtc);
            var query = new EventLogQuery("System", PathType.LogName, queryText)
            {
                ReverseDirection = false
            };

            var results = new List<NormalizedSystemEvent>();
            using var reader = new EventLogReader(query);

            while (!cancellationToken.IsCancellationRequested)
            {
                using var record = reader.ReadEvent();
                if (record is null)
                {
                    break;
                }

                var ts = record.TimeCreated is { } dt
                    ? new DateTimeOffset(dt.ToUniversalTime(), TimeSpan.Zero)
                    : startUtc;

                string? desc = null;
                try { desc = record.FormatDescription(); } catch { }

                string? xml = null;
                try { xml = record.ToXml(); } catch { }

                var parsed = SystemEventParser.Parse(new RawSystemEvent(
                    record.ProviderName ?? string.Empty,
                    record.Id,
                    ts,
                    desc,
                    xml),
                    _planNameResolver is not null ? _planNameResolver.ResolvePlanName : null);

                if (parsed is not null)
                {
                    results.Add(parsed);
                }
            }

            return results;
        }, cancellationToken);
    }
}
