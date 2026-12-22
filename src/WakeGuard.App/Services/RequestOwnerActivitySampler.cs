using System.Diagnostics;
using System.Runtime.InteropServices;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Measures the CPU and I/O of the processes behind active power requests, so Heuristic Auto-Sleep can judge each
/// wakelock by whether its own owner is doing anything rather than by the whole machine. Read-only queries only
/// (<c>PROCESS_QUERY_LIMITED_INFORMATION</c>, Service Control Manager status). A request appears in the result
/// only once two samples of its owner exist; protected processes and drivers never appear (the evaluator then
/// falls back to whole-system signals).
/// </summary>
internal sealed partial class RequestOwnerActivitySampler(IoAttribution attribution)
{
    private static readonly TimeSpan MinSampleInterval = TimeSpan.FromSeconds(10);

    private readonly Dictionary<int, (string Name, double CpuMs, ulong ReadWrite, ulong Other)> _previous = [];
    private DateTimeOffset _previousUtc = DateTimeOffset.MinValue;
    private IReadOnlyDictionary<string, RequestOwnerActivity> _cached = new Dictionary<string, RequestOwnerActivity>();

    public IReadOnlyDictionary<string, RequestOwnerActivity> Sample(
        IReadOnlyList<ExternalRequestInfo> requests,
        DateTimeOffset nowUtc)
    {
        if (requests.Count == 0)
        {
            _previous.Clear();
            _previousUtc = DateTimeOffset.MinValue;
            _cached = new Dictionary<string, RequestOwnerActivity>();
            return _cached;
        }

        if (nowUtc - _previousUtc < MinSampleInterval)
        {
            return _cached;
        }

        // Which PIDs belong to which request
        var pidsByKey = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<int>>? pidsByImage = null;
        foreach (var req in requests)
        {
            var owner = RequestOwnerResolver.Resolve(req.CallerType, req.RawCallerName ?? req.CallerName);
            if (owner is null)
            {
                continue;
            }

            var key = string.IsNullOrWhiteSpace(req.CanonicalKey) ? req.CallerName : req.CanonicalKey;
            List<int> pids;
            if (owner.ServiceName is not null)
            {
                pids = TryGetServiceProcessId(owner.ServiceName) is { } servicePid ? [servicePid] : [];
            }
            else
            {
                pidsByImage ??= SnapshotPidsByImageName(nowUtc);
                pids = pidsByImage.TryGetValue(owner.ImageName!, out var found) ? found : [];
            }

            if (pids.Count > 0)
            {
                pidsByKey[key] = pids;
            }
        }

        var elapsedMs = _previousUtc == DateTimeOffset.MinValue ? 0 : (nowUtc - _previousUtc).TotalMilliseconds;
        var current = new Dictionary<int, (string Name, double CpuMs, ulong ReadWrite, ulong Other)>();
        var result = new Dictionary<string, RequestOwnerActivity>(StringComparer.OrdinalIgnoreCase);
        var connected = NetworkConnectionOwners.Snapshot(nowUtc);

        foreach (var (key, pids) in pidsByKey)
        {
            double cpuMsDelta = 0;
            double ioKBps = 0;
            var measured = 0;

            foreach (var pid in pids)
            {
                if (!TryReadCounters(pid, out var name, out var cpuMs, out var readWrite, out var other))
                {
                    continue;
                }

                current[pid] = (name, cpuMs, readWrite, other);
                if (elapsedMs > 0
                    && _previous.TryGetValue(pid, out var prev)
                    && string.Equals(prev.Name, name, StringComparison.OrdinalIgnoreCase)
                    && cpuMs >= prev.CpuMs
                    && readWrite >= prev.ReadWrite
                    && other >= prev.Other)
                {
                    cpuMsDelta += cpuMs - prev.CpuMs;
                    // Only the I/O that can really be disk or network counts (not driver calls)
                    var seconds = elapsedMs / 1000.0;
                    ioKBps += attribution.OwnerIoKBps(new ProcessIoSample(
                        pid,
                        name,
                        (readWrite - prev.ReadWrite) / 1024.0 / seconds,
                        (other - prev.Other) / 1024.0 / seconds,
                        connected.Contains(pid)));
                    measured++;
                }
            }

            if (measured > 0 && elapsedMs > 0)
            {
                var cpuPercent = cpuMsDelta / (elapsedMs * Environment.ProcessorCount) * 100.0;
                result[key] = new RequestOwnerActivity(Math.Round(cpuPercent, 2), Math.Round(ioKBps, 1), measured);
            }
        }

        _previous.Clear();
        foreach (var (pid, sample) in current)
        {
            _previous[pid] = sample;
        }
        _previousUtc = nowUtc;
        _cached = result;
        return result;
    }

    private static Dictionary<string, List<int>> SnapshotPidsByImageName(DateTimeOffset nowUtc)
    {
        var map = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        if (ProcessSnapshot.TryReadCached(nowUtc, out var cached, out _))
        {
            foreach (var (pid, counters) in cached)
            {
                if (pid <= 4 || string.IsNullOrWhiteSpace(counters.Name))
                {
                    continue;
                }
                if (!map.TryGetValue(counters.Name, out var list))
                {
                    map[counters.Name] = list = [];
                }
                list.Add(pid);
            }
            return map;
        }

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id <= 4)
                {
                    continue;
                }

                if (!map.TryGetValue(p.ProcessName, out var list))
                {
                    map[p.ProcessName] = list = [];
                }
                list.Add(p.Id);
            }
            catch
            {
                // Exited
            }
            finally
            {
                p.Dispose();
            }
        }

        return map;
    }

    /// <summary>
    /// Reads a process's CPU time and I/O. <paramref name="readWriteBytes"/> is read + write transfers (disk, but also
    /// pipes and writes to drivers); <paramref name="otherBytes"/> is "other" transfers (driver calls, and most socket
    /// traffic). See <see cref="IoAttribution"/> for how the two are told apart.
    /// </summary>
    internal static bool TryReadCounters(int pid, out string name, out double cpuMs, out ulong readWriteBytes, out ulong otherBytes)
    {
        name = string.Empty;
        cpuMs = 0;
        readWriteBytes = 0;
        otherBytes = 0;

        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            if (!GetProcessTimes(handle, out _, out _, out var kernel, out var user)
                || !GetProcessIoCounters(handle, out var io))
            {
                return false;
            }

            // FILETIME units are 100 ns
            cpuMs = (kernel + user) / 10_000.0;
            readWriteBytes = io.ReadTransferCount + io.WriteTransferCount;
            otherBytes = io.OtherTransferCount;

            var buffer = new char[1024];
            var size = (uint)buffer.Length;
            name = QueryFullProcessImageNameW(handle, 0, buffer, ref size)
                ? Path.GetFileNameWithoutExtension(new string(buffer, 0, (int)size))
                : pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static int? TryGetServiceProcessId(string serviceName)
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var service = OpenServiceW(scm, serviceName, ServiceQueryStatus);
            if (service == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var size = (uint)Marshal.SizeOf<ServiceStatusProcess>();
                var buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    if (!QueryServiceStatusEx(service, ScStatusProcessInfo, buffer, size, out _))
                    {
                        return null;
                    }

                    var status = Marshal.PtrToStructure<ServiceStatusProcess>(buffer);
                    return status.ProcessId > 4 ? (int)status.ProcessId : null;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ScStatusProcessInfo = 0;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] buffer, ref uint size);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr OpenServiceW(IntPtr scm, string serviceName, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatusEx(IntPtr service, int infoLevel, IntPtr buffer, uint bufferSize, out uint bytesNeeded);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(IntPtr handle);
}
