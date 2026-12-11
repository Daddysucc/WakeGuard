using System.Diagnostics;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Measures the I/O rate of known remote streaming hosts (read-only process queries) and feeds it to
/// <see cref="StreamingHostDetector"/>. Called from one background refresher at a time.
/// </summary>
internal sealed class StreamingHostSampler
{
    private readonly StreamingHostDetector _detector = new();
    private Dictionary<int, (string Name, ulong IoBytes)> _previous = [];
    private DateTimeOffset _previousUtc = DateTimeOffset.MinValue;
    private volatile string? _activeHost;

    public string? ActiveHost => _activeHost;

    /// <summary>Whether the last sample found any known streaming host running, streaming or not.</summary>
    public bool AnyHostRunning => _anyHostRunning;

    private volatile bool _anyHostRunning;

    public void Sample(DateTimeOffset nowUtc)
    {
        var elapsedSec = _previousUtc == DateTimeOffset.MinValue ? 0 : (nowUtc - _previousUtc).TotalSeconds;
        var rates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var current = new Dictionary<int, (string Name, ulong IoBytes)>();

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var name = p.ProcessName;
                if (!StreamingHostDetector.KnownHosts.TryGetValue(name, out var display))
                {
                    continue;
                }

                rates.TryAdd(display, 0.0);
                // A streaming host's traffic is network: count reads, writes and "other" (where socket traffic lands)
                if (!RequestOwnerActivitySampler.TryReadCounters(p.Id, out _, out _, out var readWriteBytes, out var otherBytes))
                {
                    continue;
                }
                var ioBytes = readWriteBytes + otherBytes;

                current[p.Id] = (name, ioBytes);
                if (elapsedSec is > 0 and < 60
                    && _previous.TryGetValue(p.Id, out var prev)
                    && string.Equals(prev.Name, name, StringComparison.OrdinalIgnoreCase)
                    && ioBytes >= prev.IoBytes)
                {
                    rates[display] += (ioBytes - prev.IoBytes) / 1024.0 / elapsedSec;
                }
            }
            catch
            {
                // Exited or protected
            }
            finally
            {
                p.Dispose();
            }
        }

        _anyHostRunning = rates.Count > 0;
        _previous = current;
        _previousUtc = nowUtc;
        _activeHost = _detector.Update(rates, nowUtc);
    }
}
