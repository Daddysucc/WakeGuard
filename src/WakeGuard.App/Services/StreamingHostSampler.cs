using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Measures the I/O rate of known remote streaming hosts (read-only process queries) and feeds it to
/// <see cref="StreamingHostDetector"/>, with whether a client is connected for hosts that log it
/// (<see cref="StreamingHostLogMonitor"/>). Built to cost next to nothing, as streaming is a small part of what the PC
/// does: a host process, once found, is kept open (which also stops its process id being reused), so a sample reads only
/// those few processes and their logs. The full process list is read only to find hosts starting: at the first sample,
/// every <see cref="ScanEvery"/>, and for a little while after a host exits (a restart). Called from one background
/// refresher at a time, every <see cref="SampleEvery"/>.
/// </summary>
internal sealed partial class StreamingHostSampler
{
    /// <summary>
    /// How often to sample. Starts and ends are seen within a minute or two, which is plenty: a stream's own input keeps
    /// the PC awake while it runs, and what's left on screen after it ends waits minutes (the stream-ended grace) anyway.
    /// </summary>
    public static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ScanEvery = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RescanAfterExitFor = TimeSpan.FromMinutes(2);
    // A rate over a longer window than this (a missed sample, the PC asleep) isn't used
    private static readonly TimeSpan MaxRateWindow = TimeSpan.FromSeconds(150);

    private sealed class HostProcess(int pid, string display, SafeProcessHandle handle)
    {
        public int Pid { get; } = pid;
        public string Display { get; } = display;
        public SafeProcessHandle Handle { get; } = handle;
        public string? ExePath { get; init; }
        public DateTime? StartedUtc { get; init; }
        public StreamingHostLogMonitor? Log { get; init; }
        public ulong? PreviousIoBytes { get; set; }
    }

    private readonly StreamingHostDetector _detector = new();
    private readonly Dictionary<int, HostProcess> _hosts = [];
    private DateTimeOffset _previousUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _nextScanUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _rescanUntilUtc = DateTimeOffset.MinValue;
    private volatile string? _activeHost;

    public string? ActiveHost => _activeHost;

    public void Sample(DateTimeOffset nowUtc)
    {
        var elapsed = _previousUtc == DateTimeOffset.MinValue ? TimeSpan.Zero : nowUtc - _previousUtc;
        var rateValid = elapsed > TimeSpan.Zero && elapsed <= MaxRateWindow;
        _previousUtc = nowUtc;

        // A host that exited ends its session; look again for a while, in case it's restarting
        foreach (var gone in _hosts.Values.Where(h => !IsRunning(h.Handle)).ToList())
        {
            gone.Handle.Dispose();
            _hosts.Remove(gone.Pid);
            _rescanUntilUtc = nowUtc + RescanAfterExitFor;
        }
        if (nowUtc >= _nextScanUtc || nowUtc <= _rescanUntilUtc)
        {
            ScanForHosts(nowUtc);
            _nextScanUtc = nowUtc + ScanEvery;
        }

        var rates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var connected = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in _hosts.Values)
        {
            rates.TryAdd(host.Display, 0.0);
            if (host.Log is not null
                && host.ExePath is not null
                && host.Log.IsClientConnected(host.ExePath, host.StartedUtc, nowUtc) is { } isConnected)
            {
                // Several processes of one host: any of them with a client connected counts
                connected[host.Display] = isConnected || connected.GetValueOrDefault(host.Display);
            }
            if (StreamingHostDetector.LogOnlyHosts.Contains(host.Display))
            {
                // Its traffic is never a stream by itself
                continue;
            }

            // A streaming host's traffic is network: count reads, writes and "other" (where socket traffic lands)
            if (!GetProcessIoCounters(host.Handle, out var io))
            {
                host.PreviousIoBytes = null;
                continue;
            }
            var ioBytes = io.ReadTransferCount + io.WriteTransferCount + io.OtherTransferCount;
            if (rateValid && host.PreviousIoBytes is { } prev && ioBytes >= prev)
            {
                rates[host.Display] += (ioBytes - prev) / 1024.0 / elapsed.TotalSeconds;
            }
            host.PreviousIoBytes = ioBytes;
        }

        _activeHost = _detector.Update(rates, nowUtc, connected);
    }

    private void ScanForHosts(DateTimeOffset nowUtc)
    {
        IEnumerable<(int Pid, string Name)> candidates;
        List<Process>? ownedProcesses = null;
        if (ProcessSnapshot.TryReadCached(nowUtc, out var cached, out _))
        {
            candidates = cached
                .Where(kv => kv.Key > 4 && !string.IsNullOrWhiteSpace(kv.Value.Name))
                .Select(kv => (kv.Key, kv.Value.Name));
        }
        else
        {
            ownedProcesses = Process.GetProcesses().ToList();
            var list = new List<(int Pid, string Name)>(ownedProcesses.Count);
            foreach (var p in ownedProcesses)
            {
                try { list.Add((p.Id, p.ProcessName)); } catch { }
            }
            candidates = list;
        }

        try
        {
            foreach (var (pid, name) in candidates)
            {
                try
                {
                    if (_hosts.ContainsKey(pid) || !StreamingHostDetector.KnownHosts.TryGetValue(name, out var display))
                    {
                        continue;
                    }
                    var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
                    if (handle.IsInvalid)
                    {
                        handle.Dispose();
                        continue;
                    }
                    // Holding the handle pins the process id; make sure it's still the host found by name
                    var exePath = ImagePathOf(handle);
                    if (exePath is null || !string.Equals(Path.GetFileNameWithoutExtension(exePath), name, StringComparison.OrdinalIgnoreCase))
                    {
                        handle.Dispose();
                        continue;
                    }
                    var format = StreamingHostLogMonitor.LogFormatOf(display);
                    _hosts[pid] = new HostProcess(pid, display, handle)
                    {
                        ExePath = exePath,
                        StartedUtc = StartTimeOf(handle),
                        Log = format is { } f ? new StreamingHostLogMonitor(f) : null
                    };
                }
                catch
                {
                    // Exited or protected
                }
            }
        }
        finally
        {
            if (ownedProcesses is not null)
            {
                foreach (var p in ownedProcesses)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }
    }

    private static bool IsRunning(SafeProcessHandle handle) =>
        GetExitCodeProcess(handle, out var code) && code == StillActive;

    private static DateTime? StartTimeOf(SafeProcessHandle handle) =>
        GetProcessTimes(handle, out var creation, out _, out _, out _) ? DateTime.FromFileTimeUtc(creation) : null;

    private static string? ImagePathOf(SafeProcessHandle handle)
    {
        var buffer = new char[1024];
        var size = (uint)buffer.Length;
        return QueryFullProcessImageNameW(handle, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint StillActive = 259;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessIoCounters(SafeProcessHandle process, out IoCounters counters);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, [Out] char[] buffer, ref uint size);
}
