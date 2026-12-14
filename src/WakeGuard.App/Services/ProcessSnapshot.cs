using System.Runtime.InteropServices;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>A process's name (without ".exe"), total CPU time, and bytes moved since it started.</summary>
/// <param name="ReadWrite">Bytes read plus bytes written (files, disk and network).</param>
/// <param name="Other">Bytes moved by other I/O (device and driver calls).</param>
internal readonly record struct ProcessCounters(string Name, double CpuMs, ulong ReadWrite, ulong Other, int ParentPid = 0);

/// <summary>
/// Every process's counters from one kernel snapshot (NtQuerySystemInformation, the source Task Manager uses). Asking
/// each process instead opens a handle per process (about 400 on a typical PC) and costs around 12 ms; the snapshot is
/// one call of about 3 ms and needs no handles.
/// </summary>
internal static partial class ProcessSnapshot
{
    private const int SystemProcessInformation = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    // SYSTEM_PROCESS_INFORMATION on 64-bit Windows (x64 and Arm64)
    private const int NextEntryOffset = 0x00;
    private const int UserTimeOffset = 0x28;
    private const int KernelTimeOffset = 0x30;
    private const int ImageNameLengthOffset = 0x38;
    private const int ImageNameBufferOffset = 0x40;
    private const int UniqueProcessIdOffset = 0x50;
    private const int InheritedFromUniqueProcessIdOffset = 0x58;
    private const int ReadTransferCountOffset = 0xE8;
    private const int WriteTransferCountOffset = 0xF0;
    private const int OtherTransferCountOffset = 0xF8;

    /// <summary>
    /// Kernel pseudo-processes, which the snapshot lists but which can't be opened, so the per-process way never saw
    /// them: left out so the same apps are candidates either way.
    /// </summary>
    private static readonly HashSet<string> KernelPseudoProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Secure System", "Registry", "Memory Compression"
    };

    /// <summary>Start size of the snapshot buffer; it grows to fit and the size is remembered for next time.</summary>
    private static int _bufferBytes = 1 << 20;

    /// <summary>0 = not checked yet, 1 = the snapshot agrees with Windows' per-process calls, -1 = it doesn't.</summary>
    private static int _layoutCheck;

    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(3);
    private static readonly object CacheGate = new();
    private static DateTimeOffset _cachedAtUtc = DateTimeOffset.MinValue;
    private static IReadOnlyDictionary<int, ProcessCounters>? _cachedCounters;
    private static IReadOnlyDictionary<int, ProcessTreeNode>? _cachedTree;

    /// <summary>
    /// Shares one kernel snapshot and pre-built <see cref="ProcessTreeNode"/> map across CPU, GPU, I/O, and
    /// installer samplers within a short 3-second window so a single poll tick never allocates redundant 1 MB buffers.
    /// </summary>
    public static bool TryReadCached(
        DateTimeOffset nowUtc,
        out IReadOnlyDictionary<int, ProcessCounters> counters,
        out IReadOnlyDictionary<int, ProcessTreeNode> tree)
    {
        lock (CacheGate)
        {
            if (_cachedCounters is not null
                && _cachedTree is not null
                && nowUtc >= _cachedAtUtc
                && nowUtc - _cachedAtUtc < CacheDuration)
            {
                counters = _cachedCounters;
                tree = _cachedTree;
                return true;
            }

            var fresh = new Dictionary<int, ProcessCounters>();
            if (!TryReadChecked(fresh))
            {
                counters = new Dictionary<int, ProcessCounters>();
                tree = new Dictionary<int, ProcessTreeNode>();
                return false;
            }

            var freshTree = new Dictionary<int, ProcessTreeNode>(fresh.Count);
            foreach (var (pid, c) in fresh)
            {
                freshTree[pid] = new ProcessTreeNode(pid, c.ParentPid, c.Name);
            }

            _cachedCounters = fresh;
            _cachedTree = freshTree;
            _cachedAtUtc = nowUtc;
            counters = fresh;
            tree = freshTree;
            return true;
        }
    }

    /// <summary>
    /// <see cref="TryRead"/>, used only once the layout has been checked: the first time, WakeGuard's own entry is
    /// compared with what Windows' documented per-process calls report for it. The snapshot's layout is stable in
    /// practice but not documented, so if a future Windows changes it, this falls back for good instead of misreading.
    /// </summary>
    public static bool TryReadChecked(Dictionary<int, ProcessCounters> into)
    {
        if (Volatile.Read(ref _layoutCheck) < 0 || !TryRead(into))
        {
            return false;
        }
        if (Volatile.Read(ref _layoutCheck) > 0)
        {
            return true;
        }

        var ok = MatchesOwnProcess(into, out var detail);
        Volatile.Write(ref _layoutCheck, ok ? 1 : -1);
        if (!ok)
        {
            CrashLogger.LogMessage("ProcessSnapshot", $"Process snapshot disagrees with per-process counters ({detail}); using per-process counters.");
            into.Clear();
        }
        return ok;
    }

    private static bool MatchesOwnProcess(Dictionary<int, ProcessCounters> snapshot, out string detail)
    {
        var pid = Environment.ProcessId;
        if (!snapshot.TryGetValue(pid, out var mine))
        {
            detail = "own process missing";
            return false;
        }
        if (!RequestOwnerActivitySampler.TryReadCounters(pid, out var name, out var cpuMs, out var readWrite, out _))
        {
            // Nothing to compare against; the per-process way can't read either, so the snapshot is all there is
            detail = "per-process counters unreadable";
            return true;
        }

        // Read just after the snapshot, so they can only be a little ahead of it
        var cpuAhead = cpuMs - mine.CpuMs;
        var ioAhead = (double)readWrite - mine.ReadWrite;
        detail = $"name {mine.Name} vs {name}, parent {mine.ParentPid}, CPU {mine.CpuMs:F0} vs {cpuMs:F0} ms, I/O {mine.ReadWrite} vs {readWrite} bytes";
        return string.Equals(mine.Name, name, StringComparison.OrdinalIgnoreCase)
            && mine.ParentPid >= 0
            && cpuAhead is > -20 and < 500
            && ioAhead is >= 0 and < 64 * 1024 * 1024;
    }

    /// <summary>
    /// Fills <paramref name="into"/> with each process's counters, keyed by process id. False if the snapshot can't be
    /// taken (or on 32-bit Windows, where the layout differs), leaving the caller to fall back.
    /// </summary>
    private static bool TryRead(Dictionary<int, ProcessCounters> into)
    {
        if (IntPtr.Size != 8)
        {
            return false;
        }

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var size = _bufferBytes;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQuerySystemInformation(SystemProcessInformation, buffer, size, out var needed);
                if (status == StatusInfoLengthMismatch)
                {
                    // Processes come and go between calls, so leave room to spare
                    _bufferBytes = Math.Max(size * 2, needed + (needed / 4));
                    continue;
                }
                if (status != 0)
                {
                    return false;
                }

                var entry = buffer;
                while (true)
                {
                    var pid = (int)Marshal.ReadIntPtr(entry, UniqueProcessIdOffset);
                    var nameBytes = Marshal.ReadInt16(entry, ImageNameLengthOffset);
                    var namePtr = Marshal.ReadIntPtr(entry, ImageNameBufferOffset);
                    if (pid > 4 && nameBytes > 0 && namePtr != IntPtr.Zero)
                    {
                        var image = Marshal.PtrToStringUni(namePtr, nameBytes / 2);
                        if (!KernelPseudoProcesses.Contains(image))
                        {
                            var name = image.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? image[..^4] : image;
                            var parentPid = (int)Marshal.ReadIntPtr(entry, InheritedFromUniqueProcessIdOffset);
                            var ticks = Marshal.ReadInt64(entry, UserTimeOffset) + Marshal.ReadInt64(entry, KernelTimeOffset);
                            into[pid] = new ProcessCounters(
                                name,
                                ticks / (double)TimeSpan.TicksPerMillisecond,
                                (ulong)Marshal.ReadInt64(entry, ReadTransferCountOffset) + (ulong)Marshal.ReadInt64(entry, WriteTransferCountOffset),
                                (ulong)Marshal.ReadInt64(entry, OtherTransferCountOffset),
                                parentPid);
                        }
                    }

                    var next = Marshal.ReadInt32(entry, NextEntryOffset);
                    if (next == 0)
                    {
                        return true;
                    }
                    entry += next;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        return false;
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);
}
