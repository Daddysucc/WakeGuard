using System.Diagnostics;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Finds the app behind the network traffic and the app behind the disk traffic, so downloads, uploads, cloud sync
/// and backups can be attributed to an app even when they use little CPU. Measures each process's I/O counters over
/// the window between samples and leaves the judging to <see cref="IoAttribution"/> (only apps with a network
/// connection can be the network app; apps moving more than the disk could have can't be the disk app). Read-only
/// process queries; <see cref="Sample"/> runs from one background refresher at a time, while
/// <see cref="ObserveDiskRate"/> is fed from the resource refresher.
/// </summary>
internal sealed class TopIoProcessSampler(IoAttribution attribution)
{
    private Dictionary<int, (string Name, ulong ReadWrite, ulong Other)> _previous = [];
    private DateTimeOffset _previousUtc = DateTimeOffset.MinValue;
    private volatile IoAttributionResult _result = Empty;

    // Whole-PC disk throughput integrated over the window between samples (MB/s × seconds = MB)
    private readonly object _diskGate = new();
    private double _diskMB;
    private double _diskSeconds;
    private double _lastDiskMBps;
    private DateTimeOffset _lastDiskUtc = DateTimeOffset.MinValue;

    private static readonly IoAttributionResult Empty = new(null, 0, null, 0);

    public IoAttributionResult Result => _result;

    public void Clear() => _result = Empty;

    /// <summary>Feeds the PC's physical disk throughput as it's measured, so a sample can compare apps against it.</summary>
    public void ObserveDiskRate(double diskMBps, DateTimeOffset nowUtc)
    {
        lock (_diskGate)
        {
            if (_lastDiskUtc != DateTimeOffset.MinValue && nowUtc > _lastDiskUtc)
            {
                var seconds = Math.Min((nowUtc - _lastDiskUtc).TotalSeconds, MaxWindowSeconds);
                // Trapezoid between the two readings
                _diskMB += (_lastDiskMBps + diskMBps) / 2.0 * seconds;
                _diskSeconds += seconds;
            }
            _lastDiskMBps = Math.Max(0.0, diskMBps);
            _lastDiskUtc = nowUtc;
        }
    }

    public void Sample(DateTimeOffset nowUtc)
    {
        var elapsedSec = _previousUtc == DateTimeOffset.MinValue ? 0 : (nowUtc - _previousUtc).TotalSeconds;
        var connected = NetworkConnectionOwners.Snapshot(nowUtc);
        var current = new Dictionary<int, (string Name, ulong ReadWrite, ulong Other)>();
        IReadOnlyDictionary<int, ProcessTreeNode>? tree = null;
        var samples = new List<ProcessIoSample>();

        // One shared kernel snapshot of every process; asking each one in turn is the fallback
        if (ProcessSnapshot.TryReadCached(nowUtc, out var snapshot, out var cachedTree))
        {
            tree = cachedTree;
            foreach (var (pid, counters) in snapshot)
            {
                current[pid] = (counters.Name, counters.ReadWrite, counters.Other);
            }
        }
        else
        {
            ReadEachProcess(current);
        }

        foreach (var (pid, (name, readWrite, other)) in current)
        {
            if (elapsedSec is > 0 and < MaxWindowSeconds
                && _previous.TryGetValue(pid, out var prev)
                && string.Equals(prev.Name, name, StringComparison.OrdinalIgnoreCase)
                && readWrite >= prev.ReadWrite
                && other >= prev.Other)
            {
                samples.Add(new ProcessIoSample(
                    pid,
                    name,
                    (readWrite - prev.ReadWrite) / 1024.0 / elapsedSec,
                    (other - prev.Other) / 1024.0 / elapsedSec,
                    connected.Contains(pid)));
            }
        }

        double diskKBps;
        lock (_diskGate)
        {
            // Average over the readings since the last sample; with none yet, the latest reading
            diskKBps = (_diskSeconds > 0 ? _diskMB / _diskSeconds : _lastDiskMBps) * 1024.0;
            _diskMB = 0;
            _diskSeconds = 0;
        }

        _previous = current;
        _previousUtc = nowUtc;
        var rolledSamples = tree is { Count: > 0 } ? ParentProcessAttribution.RollupIoSamples(samples, tree) : samples;
        _result = rolledSamples.Count > 0 ? attribution.Attribute(rolledSamples, diskKBps) : Empty;
    }

    /// <summary>Readings further apart than this (the PC was quiet or asleep in between) start afresh.</summary>
    private const double MaxWindowSeconds = 90;

    private static void ReadEachProcess(Dictionary<int, (string Name, ulong ReadWrite, ulong Other)> into)
    {
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id > 4 && RequestOwnerActivitySampler.TryReadCounters(p.Id, out _, out _, out var readWrite, out var other))
                {
                    into[p.Id] = (p.ProcessName, readWrite, other);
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
    }
}
