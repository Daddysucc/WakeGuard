namespace WakeGuard.Core.Services;

/// <summary>
/// One process's I/O over a sampling window, as Windows' per-process counters report it.
/// <paramref name="ReadWriteKBps"/> is read + write transfers; <paramref name="OtherKBps"/> is "other" transfers
/// (device control calls, which is also where most socket traffic lands). <paramref name="HasNetworkConnection"/> is
/// whether the process owns a connection to another device (or a non-loopback UDP endpoint) right now.
/// </summary>
public readonly record struct ProcessIoSample(
    int Pid,
    string Name,
    double ReadWriteKBps,
    double OtherKBps,
    bool HasNetworkConnection);

/// <summary>Which app is behind the network traffic and which behind the disk traffic (null when nothing is).</summary>
public sealed record IoAttributionResult(
    string? TopNetworkName,
    double TopNetworkKBps,
    string? TopDiskName,
    double TopDiskKBps);

/// <summary>
/// Decides which app the network and disk activity belong to, from counters that can't tell them apart on their own.
/// Windows' per-process I/O counters (readable without admin rights) lump disk, network, pipes and driver calls
/// together, so a display driver's helper talking to its driver can out-"write" a real download or backup. Two facts
/// separate them:
/// <list type="bullet">
/// <item>Network traffic can only come from a process that owns a network connection, so only those are candidates
/// for the network.</item>
/// <item>No app can read or write the disk faster than the disk itself is working. An app whose reads and writes
/// beat the whole PC's disk throughput on <see cref="StrikesToExclude"/> samples in a row is moving that data
/// somewhere else (a driver, a pipe), and stops counting for the disk for the rest of the session.</item>
/// </list>
/// Thread-safe: the top-app sampler and the wakelock-owner sampler share one instance from different threads.
/// </summary>
public sealed class IoAttribution
{
    /// <summary>Below this an app isn't really moving data, and nothing is attributed.</summary>
    public const double MinAttributedKBps = 100.0;

    /// <summary>How far an app's reads and writes must beat the whole disk to be impossible as disk I/O.</summary>
    private const double ImpossibleRatio = 1.5;

    /// <summary>Slack for timing differences between the two measurements (KB/s).</summary>
    private const double ImpossibleSlackKBps = 512.0;

    /// <summary>Rates below this are never judged: too small to matter, too noisy to compare (KB/s).</summary>
    private const double ImpossibleMinKBps = 1024.0;

    /// <summary>Samples in a row an app must beat the disk before it's excluded (one could be a write-cache burst).</summary>
    public const int StrikesToExclude = 2;

    private readonly struct PidProcessKey(int pid, string name) : IEquatable<PidProcessKey>
    {
        public int Pid { get; } = pid;
        public string Name { get; } = name ?? string.Empty;

        public bool Equals(PidProcessKey other) =>
            Pid == other.Pid && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is PidProcessKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(Pid, StringComparer.OrdinalIgnoreCase.GetHashCode(Name));
    }

    private const int MaxMissedPassesBeforeEvict = 12;

    private readonly object _gate = new();
    private readonly Dictionary<PidProcessKey, int> _strikes = new();
    private readonly HashSet<PidProcessKey> _notDisk = new();
    private readonly Dictionary<PidProcessKey, int> _missedPasses = new();

    /// <summary>Apps seen moving more data than the disk could have, so their reads and writes aren't disk I/O.</summary>
    public IReadOnlyCollection<string> NotDiskApps
    {
        get
        {
            lock (_gate)
            {
                return _notDisk.Select(k => k.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
        }
    }

    public bool IsNotDisk(string name)
    {
        lock (_gate)
        {
            return _notDisk.Any(k => string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool IsNotDisk(int pid, string name)
    {
        lock (_gate)
        {
            return _notDisk.Contains(new PidProcessKey(pid, name));
        }
    }

    /// <summary>
    /// Picks the top network app and the top disk app for one sampling window, and updates which apps can't be disk.
    /// <paramref name="diskKBps"/> is the whole PC's physical disk throughput averaged over the same window.
    /// </summary>
    public IoAttributionResult Attribute(IReadOnlyList<ProcessIoSample> samples, double diskKBps)
    {
        var safeDiskKBps = double.IsFinite(diskKBps) && diskKBps > 0.0 ? diskKBps : 0.0;
        lock (_gate)
        {
            if (samples.Count > 0 && (_strikes.Count > 0 || _notDisk.Count > 0))
            {
                var seen = new HashSet<PidProcessKey>();
                foreach (var s in samples)
                {
                    var key = new PidProcessKey(s.Pid, s.Name);
                    seen.Add(key);
                    _missedPasses.Remove(key);
                }

                var tracked = new HashSet<PidProcessKey>(_strikes.Keys);
                tracked.UnionWith(_notDisk);
                foreach (var key in tracked)
                {
                    if (seen.Contains(key))
                    {
                        continue;
                    }

                    var missed = _missedPasses.GetValueOrDefault(key) + 1;
                    if (missed > MaxMissedPassesBeforeEvict)
                    {
                        _missedPasses.Remove(key);
                        _strikes.Remove(key);
                        _notDisk.Remove(key);
                    }
                    else
                    {
                        _missedPasses[key] = missed;
                    }
                }
            }

            foreach (var s in samples)
            {
                var rw = double.IsFinite(s.ReadWriteKBps) && s.ReadWriteKBps > 0.0 ? s.ReadWriteKBps : 0.0;
                var key = new PidProcessKey(s.Pid, s.Name);
                if (rw < ImpossibleMinKBps || _notDisk.Contains(key))
                {
                    continue;
                }

                if (rw > safeDiskKBps * ImpossibleRatio + ImpossibleSlackKBps)
                {
                    var strikes = _strikes.GetValueOrDefault(key) + 1;
                    if (strikes >= StrikesToExclude)
                    {
                        _strikes.Remove(key);
                        _notDisk.Add(key);
                    }
                    else
                    {
                        _strikes[key] = strikes;
                    }
                }
                else
                {
                    // A busy sample the disk could account for: any earlier strike was a burst, not a pattern
                    _strikes.Remove(key);
                }
            }

            string? netName = null, diskName = null;
            double netKBps = 0, diskTopKBps = 0;
            foreach (var s in samples)
            {
                var rw = double.IsFinite(s.ReadWriteKBps) && s.ReadWriteKBps > 0.0 ? s.ReadWriteKBps : 0.0;
                var other = double.IsFinite(s.OtherKBps) && s.OtherKBps > 0.0 ? s.OtherKBps : 0.0;
                var key = new PidProcessKey(s.Pid, s.Name);
                if (s.HasNetworkConnection)
                {
                    var total = rw + other;
                    if (total > netKBps)
                    {
                        netKBps = total;
                        netName = s.Name;
                    }
                }

                if (!_notDisk.Contains(key) && rw > diskTopKBps)
                {
                    diskTopKBps = rw;
                    diskName = s.Name;
                }
            }

            return new IoAttributionResult(
                netKBps >= MinAttributedKBps ? netName : null,
                netKBps >= MinAttributedKBps ? Math.Round(netKBps, 1) : 0.0,
                diskTopKBps >= MinAttributedKBps ? diskName : null,
                diskTopKBps >= MinAttributedKBps ? Math.Round(diskTopKBps, 1) : 0.0);
        }
    }

    /// <summary>
    /// How much data one process is really moving, for judging the app behind a wakelock: everything when it has a
    /// network connection (socket traffic lands in "other"), only reads and writes otherwise ("other" without a
    /// connection is driver calls), and nothing from reads and writes already shown not to be disk.
    /// </summary>
    public double OwnerIoKBps(ProcessIoSample s)
    {
        var rw = double.IsFinite(s.ReadWriteKBps) && s.ReadWriteKBps > 0.0 ? s.ReadWriteKBps : 0.0;
        var other = double.IsFinite(s.OtherKBps) && s.OtherKBps > 0.0 ? s.OtherKBps : 0.0;
        if (s.HasNetworkConnection)
        {
            return rw + other;
        }
        return IsNotDisk(s.Pid, s.Name) ? 0.0 : rw;
    }
}
