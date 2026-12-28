using System.Runtime.InteropServices;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Read-only Windows deterministic safety-hold probe detecting active writes to removable drives, inbound SMB /
/// local media-server sessions, print spooler jobs, active Explorer file copies, and installer/update bursts.
/// Invoked inside <see cref="WindowsSystemTelemetryProvider"/>'s existing resource refresh pass.
/// </summary>
internal sealed class WindowsSystemHoldProvider : ISystemHoldProvider
{
    private const uint IoctlDiskPerformance = 0x00070020;
    private const uint FileShareReadWrite = 0x00000001 | 0x00000002;
    private const uint OpenExisting = 3;
    private const uint PrinterEnumLocal = 0x00000002;
    private static readonly TimeSpan MinSampleInterval = TimeSpan.FromSeconds(10);
    private const int BytesWrittenOffsetInDiskPerformance = 8;
    private const double MinRemovableWriteKBps = 64.0;
    private const double ExplorerCopyMinIoKBps = 64.0;
    private static readonly TimeSpan ExplorerCopyIoGrace = TimeSpan.FromSeconds(45);
    private const int DwmwaCloaked = 14;
    private const double InstallerMinIoKBps = 256.0;

    private static readonly HashSet<string> InstallerProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "msiexec",
        "TiWorker",
        "TrustedInstaller",
        "MoUsoCoreWorker",
        "setuphost"
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, (long BytesWritten, DateTimeOffset TimestampUtc)> _prevRemovableWrites = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<int, ProcessCounters> _prevInstallerSnapshot = new Dictionary<int, ProcessCounters>();
    private DateTimeOffset _prevInstallerUtc = DateTimeOffset.MinValue;
    private ulong _prevExplorerReadWriteBytes;
    private DateTimeOffset _prevExplorerUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastActiveExplorerCopyIoUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSampleUtc = DateTimeOffset.MinValue;
    private SafeIoHoldSnapshot _cachedSnapshot = SafeIoHoldSnapshot.Empty;

    public SafeIoHoldSnapshot Sample(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            if (_lastSampleUtc != DateTimeOffset.MinValue
                && nowUtc >= _lastSampleUtc
                && nowUtc - _lastSampleUtc < MinSampleInterval)
            {
                return _cachedSnapshot;
            }

            var (remWrite, remLabel) = SampleRemovableDriveWrite(nowUtc);
            var (inbound, inboundLabel) = SampleInboundSmbOrMediaServer(nowUtc);
            var (printActive, printCount) = SamplePrintSpoolerJobs();
            var explorerCopy = SampleExplorerCopyDialog(nowUtc);
            var (installerActive, installerName) = SampleActiveInstallerOrUpdate(nowUtc);

            _cachedSnapshot = new SafeIoHoldSnapshot(
                HasRemovableDriveWrite: remWrite,
                RemovableDriveLabel: remLabel,
                HasInboundSmbOrMediaServerSession: inbound,
                InboundSessionLabel: inboundLabel,
                HasActivePrintSpoolerJobs: printActive,
                PrintSpoolerJobCount: printCount,
                HasActiveExplorerFileCopy: explorerCopy,
                HasActiveInstallerOrUpdate: installerActive,
                ActiveInstallerProcessName: installerName);
            _lastSampleUtc = nowUtc;
            return _cachedSnapshot;
        }
    }

    private (bool Active, string? DriveLabel) SampleRemovableDriveWrite(DateTimeOffset nowUtc)
    {
        try
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? activeLabel = null;

            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Removable || !drive.IsReady)
                {
                    continue;
                }

                var root = drive.Name.TrimEnd('\\');
                if (root.Length < 2)
                {
                    continue;
                }
                seen.Add(root);

                if (!TryReadVolumeBytesWritten(root, out var bytesWritten))
                {
                    continue;
                }

                if (_prevRemovableWrites.TryGetValue(root, out var prev)
                    && nowUtc > prev.TimestampUtc
                    && bytesWritten >= prev.BytesWritten)
                {
                    var elapsedSec = (nowUtc - prev.TimestampUtc).TotalSeconds;
                    if (elapsedSec is >= 0.5 and <= 120.0)
                    {
                        var writeKBps = (bytesWritten - prev.BytesWritten) / 1024.0 / elapsedSec;
                        if (writeKBps >= MinRemovableWriteKBps)
                        {
                            activeLabel ??= root;
                        }
                    }
                }

                _prevRemovableWrites[root] = (bytesWritten, nowUtc);
            }

            foreach (var stale in _prevRemovableWrites.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                _prevRemovableWrites.Remove(stale);
            }

            return (activeLabel is not null, activeLabel);
        }
        catch
        {
            return (false, null);
        }
    }

    private static bool TryReadVolumeBytesWritten(string driveRoot, out long bytesWritten)
    {
        bytesWritten = 0;
        var volumePath = $@"\\.\{driveRoot}";
        var handle = CreateFileW(volumePath, 0, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            return false;
        }

        const int bufSize = 128;
        var buffer = Marshal.AllocHGlobal(bufSize);
        try
        {
            if (!DeviceIoControl(handle, IoctlDiskPerformance, IntPtr.Zero, 0, buffer, bufSize, out var bytesReturned, IntPtr.Zero)
                || bytesReturned < BytesWrittenOffsetInDiskPerformance + sizeof(long))
            {
                return false;
            }

            bytesWritten = Marshal.ReadInt64(buffer, BytesWrittenOffsetInDiskPerformance);
            return bytesWritten >= 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            _ = CloseHandle(handle);
        }
    }

    private static (bool Active, string? Label) SampleInboundSmbOrMediaServer(DateTimeOffset nowUtc)
    {
        try
        {
            var buf = IntPtr.Zero;
            try
            {
                var status = NetSessionEnum(null, null, null, 10, out buf, -1, out var entriesRead, out _, IntPtr.Zero);
                if (status == 0 && entriesRead > 0 && buf != IntPtr.Zero)
                {
                    return (true, entriesRead == 1 ? "SMB client session" : $"{entriesRead} SMB client sessions");
                }
            }
            finally
            {
                if (buf != IntPtr.Zero)
                {
                    _ = NetApiBufferFree(buf);
                }
            }
        }
        catch
        {
            // NetSessionEnum can return access denied for non-admin sessions; TCP table probe below still covers inbound ports
        }

        try
        {
            return NetworkConnectionOwners.GetInboundServerSession(nowUtc);
        }
        catch
        {
            return (false, null);
        }
    }

    private static (bool Active, int JobCount) SamplePrintSpoolerJobs()
    {
        try
        {
            _ = EnumPrintersW(PrinterEnumLocal, null, 2, IntPtr.Zero, 0, out var needed, out _);
            if (needed <= 0)
            {
                return (false, 0);
            }

            var buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!EnumPrintersW(PrinterEnumLocal, null, 2, buf, needed, out _, out var returned) || returned == 0)
                {
                    return (false, 0);
                }

                var stride = Marshal.SizeOf<PRINTER_INFO_2>();
                var totalJobs = 0;
                for (var i = 0; i < returned; i++)
                {
                    var info = Marshal.PtrToStructure<PRINTER_INFO_2>(IntPtr.Add(buf, i * stride));
                    if (info.cJobs > 0)
                    {
                        totalJobs += checked((int)info.cJobs);
                    }
                }

                return (totalJobs > 0, totalJobs);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch
        {
            return (false, 0);
        }
    }

    internal static bool HasActiveExplorerCopyFromSignals(
        bool hasVisibleUncloakedDialog,
        double explorerIoKBps,
        DateTimeOffset nowUtc,
        ref DateTimeOffset lastActiveIoUtc)
    {
        if (!hasVisibleUncloakedDialog)
        {
            lastActiveIoUtc = DateTimeOffset.MinValue;
            return false;
        }

        if (explorerIoKBps >= ExplorerCopyMinIoKBps)
        {
            lastActiveIoUtc = nowUtc;
            return true;
        }

        if (lastActiveIoUtc != DateTimeOffset.MinValue
            && nowUtc >= lastActiveIoUtc
            && nowUtc - lastActiveIoUtc <= ExplorerCopyIoGrace)
        {
            return true;
        }

        return false;
    }

    private static bool HasVisibleUncloakedOperationStatusWindow()
    {
        var hwnd = IntPtr.Zero;
        while ((hwnd = FindWindowExW(IntPtr.Zero, hwnd, "OperationStatusWindow", null)) != IntPtr.Zero)
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
            {
                continue;
            }

            if (DwmGetWindowAttribute(hwnd, DwmwaCloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private bool SampleExplorerCopyDialog(DateTimeOffset nowUtc)
    {
        try
        {
            var hasDialog = HasVisibleUncloakedOperationStatusWindow();
            var explorerIoKBps = SampleExplorerReadWriteKBps(nowUtc);
            return HasActiveExplorerCopyFromSignals(hasDialog, explorerIoKBps, nowUtc, ref _lastActiveExplorerCopyIoUtc);
        }
        catch
        {
            return false;
        }
    }

    private double SampleExplorerReadWriteKBps(DateTimeOffset nowUtc)
    {
        if (!ProcessSnapshot.TryReadCached(nowUtc, out var current, out _))
        {
            return 0.0;
        }

        ulong totalBytes = 0;
        foreach (var proc in current.Values)
        {
            if (string.Equals(proc.Name, "explorer", StringComparison.OrdinalIgnoreCase))
            {
                totalBytes += proc.ReadWrite;
            }
        }

        double ioKBps = 0.0;
        var elapsedSec = _prevExplorerUtc == DateTimeOffset.MinValue ? 0.0 : (nowUtc - _prevExplorerUtc).TotalSeconds;
        if (elapsedSec is >= 0.5 and <= 120.0 && totalBytes >= _prevExplorerReadWriteBytes)
        {
            ioKBps = (totalBytes - _prevExplorerReadWriteBytes) / 1024.0 / elapsedSec;
        }

        _prevExplorerReadWriteBytes = totalBytes;
        _prevExplorerUtc = nowUtc;
        return ioKBps;
    }

    private (bool Active, string? ProcessName) SampleActiveInstallerOrUpdate(DateTimeOffset nowUtc)
    {
        try
        {
            if (!ProcessSnapshot.TryReadCached(nowUtc, out var current, out _))
            {
                return (false, null);
            }

            var elapsedSec = _prevInstallerUtc == DateTimeOffset.MinValue ? 0.0 : (nowUtc - _prevInstallerUtc).TotalSeconds;
            string? activeInstaller = null;

            if (elapsedSec is >= 0.5 and <= 120.0)
            {
                var totalCores = Math.Max(1, Environment.ProcessorCount);
                var minCpuPct = Math.Clamp(24.0 / totalCores, 0.5, 6.0);
                foreach (var (pid, cur) in current)
                {
                    if (!InstallerProcessNames.Contains(cur.Name)
                        || !_prevInstallerSnapshot.TryGetValue(pid, out var prev)
                        || !string.Equals(prev.Name, cur.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var cpuPct = cur.CpuMs >= prev.CpuMs
                        ? (cur.CpuMs - prev.CpuMs) / (elapsedSec * 1000.0 * totalCores) * 100.0
                        : 0.0;
                    var ioKBps = cur.ReadWrite >= prev.ReadWrite
                        ? (cur.ReadWrite - prev.ReadWrite) / 1024.0 / elapsedSec
                        : 0.0;

                    if (cpuPct >= minCpuPct || ioKBps >= InstallerMinIoKBps)
                    {
                        activeInstaller = cur.Name;
                        break;
                    }
                }
            }

            _prevInstallerSnapshot = current;
            _prevInstallerUtc = nowUtc;
            return (activeInstaller is not null, activeInstaller);
        }
        catch
        {
            return (false, null);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PRINTER_INFO_2
    {
        public IntPtr pServerName;
        public IntPtr pPrinterName;
        public IntPtr pShareName;
        public IntPtr pPortName;
        public IntPtr pDriverName;
        public IntPtr pComment;
        public IntPtr pLocation;
        public IntPtr pDevMode;
        public IntPtr pSepFile;
        public IntPtr pPrintProcessor;
        public IntPtr pDatatype;
        public IntPtr pParameters;
        public IntPtr pSecurityDescriptor;
        public uint Attributes;
        public uint Priority;
        public uint DefaultPriority;
        public uint StartTime;
        public uint UntilTime;
        public uint Status;
        public uint cJobs;
        public uint AveragePPM;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetSessionEnum(
        string? servername,
        string? UncClientName,
        string? username,
        int level,
        out IntPtr bufptr,
        int prefmaxlen,
        out int entriesread,
        out int totalentries,
        IntPtr resume_handle);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr Buffer);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumPrintersW(
        uint Flags,
        string? Name,
        uint Level,
        IntPtr pPrinterEnum,
        uint cbBuf,
        out uint pcbNeeded,
        out uint pcReturned);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(
        IntPtr hwndParent,
        IntPtr hwndChildAfter,
        string? lpszClass,
        string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
}
