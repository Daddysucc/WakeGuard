using System.Diagnostics;

namespace WakeGuard.App.Services;

/// <summary>
/// Finds the process moving the most data (disk and network I/O: reads, writes and socket transfers), so downloads,
/// uploads, cloud sync and backups can be attributed to an app even when they use little CPU. Read-only process
/// queries; called from one background refresher at a time.
/// </summary>
internal sealed class TopIoProcessSampler
{
    private Dictionary<int, (string Name, ulong IoBytes)> _previous = [];
    private DateTimeOffset _previousUtc = DateTimeOffset.MinValue;
    private volatile string? _topName;
    private double _topKBps;

    public string? TopName => _topName;
    public double TopKBps => Volatile.Read(ref _topKBps);

    public void Clear()
    {
        _topName = null;
        Volatile.Write(ref _topKBps, 0.0);
    }

    public void Sample(DateTimeOffset nowUtc)
    {
        var elapsedSec = _previousUtc == DateTimeOffset.MinValue ? 0 : (nowUtc - _previousUtc).TotalSeconds;
        var current = new Dictionary<int, (string Name, ulong IoBytes)>();
        string? topName = null;
        double topKBps = 0;

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id <= 4 || !RequestOwnerActivitySampler.TryReadCounters(p.Id, out _, out _, out var ioBytes))
                {
                    continue;
                }

                var name = p.ProcessName;
                current[p.Id] = (name, ioBytes);
                if (elapsedSec is > 0 and < 60
                    && _previous.TryGetValue(p.Id, out var prev)
                    && string.Equals(prev.Name, name, StringComparison.OrdinalIgnoreCase)
                    && ioBytes >= prev.IoBytes)
                {
                    var kbps = (ioBytes - prev.IoBytes) / 1024.0 / elapsedSec;
                    if (kbps > topKBps)
                    {
                        topKBps = kbps;
                        topName = name;
                    }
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

        _previous = current;
        _previousUtc = nowUtc;
        // Under ~100 KB/s nothing is really moving data
        _topName = topKBps >= 100.0 ? topName : null;
        Volatile.Write(ref _topKBps, topKBps >= 100.0 ? Math.Round(topKBps, 1) : 0.0);
    }
}
