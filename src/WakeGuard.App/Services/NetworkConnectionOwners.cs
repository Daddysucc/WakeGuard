using System.Runtime.InteropServices;

namespace WakeGuard.App.Services;

/// <summary>
/// Which processes own a network connection right now: an established TCP connection to another device, or a UDP
/// endpoint not bound to loopback (games, calls and game streaming often send over UDP). Only these can be behind
/// network traffic, which separates them from apps whose I/O counters are busy for other reasons (a display driver's
/// helper talking to its driver). Read-only queries of the same tables <c>netstat -o</c> shows; no admin rights
/// needed. The snapshot is cached briefly because two samplers ask for it.
/// </summary>
internal static partial class NetworkConnectionOwners
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);
    private static readonly object Gate = new();
    private static IReadOnlySet<int> _cached = new HashSet<int>();
    private static (bool Active, string? Label) _cachedInboundServer;
    private static (bool Active, string? Label) _cachedDedicatedMediaServer;
    private static DateTimeOffset _cachedAtUtc = DateTimeOffset.MinValue;

    public static IReadOnlySet<int> Snapshot(DateTimeOffset nowUtc)
    {
        lock (Gate)
        {
            EnsureFreshLocked(nowUtc);
            return _cached;
        }
    }

    public static (bool Active, string? Label) GetInboundServerSession(DateTimeOffset nowUtc)
    {
        lock (Gate)
        {
            EnsureFreshLocked(nowUtc);
            return _cachedInboundServer;
        }
    }

    public static (bool Active, string? Label) GetDedicatedMediaServerSession(DateTimeOffset nowUtc)
    {
        lock (Gate)
        {
            EnsureFreshLocked(nowUtc);
            return _cachedDedicatedMediaServer;
        }
    }

    private static void EnsureFreshLocked(DateTimeOffset nowUtc)
    {
        if (nowUtc - _cachedAtUtc < CacheFor && nowUtc >= _cachedAtUtc)
        {
            return;
        }

        var pids = new HashSet<int>();
        string? inboundLabel = null;
        string? dedicatedMediaLabel = null;
        try
        {
            AddTcp(pids, AfInet, ref inboundLabel, ref dedicatedMediaLabel);
            AddTcp(pids, AfInet6, ref inboundLabel, ref dedicatedMediaLabel);
            AddUdp(pids, AfInet);
            AddUdp(pids, AfInet6);
        }
        catch
        {
            // Tables unavailable: no process counts as connected, so nothing is attributed to the network
        }
        pids.Remove(0);
        pids.Remove(4);
        _cached = pids;
        _cachedInboundServer = (inboundLabel is not null, inboundLabel);
        _cachedDedicatedMediaServer = (dedicatedMediaLabel is not null, dedicatedMediaLabel);
        _cachedAtUtc = nowUtc;
    }

    private static void AddTcp(
        HashSet<int> pids,
        int family,
        ref string? inboundLabel,
        ref string? dedicatedMediaLabel)
    {
        string? foundInboundLabel = null;
        string? foundMediaLabel = null;
        WithTable(family, isTcp: true, (table, count) =>
        {
            for (var i = 0; i < count; i++)
            {
                if (family == AfInet)
                {
                    // MIB_TCPROW_OWNER_PID: state, local addr, local port, remote addr, remote port, pid (6 DWORDs)
                    var row = table + 4 + i * 24;
                    var state = Marshal.ReadInt32(row);
                    var remote = (uint)Marshal.ReadInt32(row + 12);
                    if (state == TcpStateEstablished && !IsLoopbackOrAnyV4(remote))
                    {
                        pids.Add(Marshal.ReadInt32(row + 20));
                        var localPort = ReadPortHostOrder(row + 8);
                        foundInboundLabel ??= ClassifyInboundServerPort(localPort);
                        foundMediaLabel ??= ClassifyDedicatedMediaPort(localPort);
                    }
                }
                else
                {
                    // MIB_TCP6ROW_OWNER_PID: local addr[16], scope, port, remote addr[16], scope, port, state, pid
                    var row = table + 4 + i * 56;
                    var state = Marshal.ReadInt32(row + 48);
                    if (state == TcpStateEstablished && !IsLoopbackOrAnyV6(row + 24))
                    {
                        pids.Add(Marshal.ReadInt32(row + 52));
                        var localPort = ReadPortHostOrder(row + 20);
                        foundInboundLabel ??= ClassifyInboundServerPort(localPort);
                        foundMediaLabel ??= ClassifyDedicatedMediaPort(localPort);
                    }
                }
            }
        });
        inboundLabel ??= foundInboundLabel;
        dedicatedMediaLabel ??= foundMediaLabel;
    }

    private static int ReadPortHostOrder(IntPtr ptr)
    {
        var raw = Marshal.ReadInt32(ptr);
        return ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
    }

    internal static string? ClassifySmbPort(int localPort) =>
        localPort == 445 ? "SMB (port 445)" : null;

    internal static string? ClassifyDedicatedMediaPort(int localPort) => localPort switch
    {
        32400 => "Plex media server (port 32400)",
        8096 => "Jellyfin/Emby media server (port 8096)",
        8920 => "Jellyfin/Emby HTTPS (port 8920)",
        _ => null
    };

    internal static string? ClassifyInboundServerPort(int localPort) =>
        ClassifySmbPort(localPort) ?? ClassifyDedicatedMediaPort(localPort);

    private static void AddUdp(HashSet<int> pids, int family)
    {
        WithTable(family, isTcp: false, (table, count) =>
        {
            for (var i = 0; i < count; i++)
            {
                if (family == AfInet)
                {
                    // MIB_UDPROW_OWNER_PID: local addr, local port, pid (3 DWORDs)
                    var row = table + 4 + i * 12;
                    var local = (uint)Marshal.ReadInt32(row);
                    if ((local & 0xFF) != 127)
                    {
                        pids.Add(Marshal.ReadInt32(row + 8));
                    }
                }
                else
                {
                    // MIB_UDP6ROW_OWNER_PID: local addr[16], scope, port, pid
                    var row = table + 4 + i * 28;
                    if (!IsLoopbackV6(row))
                    {
                        pids.Add(Marshal.ReadInt32(row + 24));
                    }
                }
            }
        });
    }

    private static void WithTable(int family, bool isTcp, Action<IntPtr, int> read)
    {
        var size = 0;
        var buffer = IntPtr.Zero;
        try
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var result = isTcp
                    ? GetExtendedTcpTable(buffer, ref size, false, family, TcpTableOwnerPidConnections, 0)
                    : GetExtendedUdpTable(buffer, ref size, false, family, UdpTableOwnerPid, 0);
                if (result == 0 && buffer != IntPtr.Zero)
                {
                    read(buffer, Marshal.ReadInt32(buffer));
                    return;
                }
                if (result != ErrorInsufficientBuffer)
                {
                    return;
                }
                // The table can grow between calls: allocate what was asked for, plus some room
                if (buffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                }
                size += 4096;
                buffer = Marshal.AllocHGlobal(size);
            }
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    // IPv4 addresses are in network byte order, so the first octet is the lowest byte
    private static bool IsLoopbackOrAnyV4(uint addr) => addr == 0 || (addr & 0xFF) == 127;

    private static bool IsLoopbackOrAnyV6(IntPtr addr)
    {
        for (var i = 0; i < 15; i++)
        {
            if (Marshal.ReadByte(addr + i) != 0)
            {
                return false;
            }
        }
        var last = Marshal.ReadByte(addr + 15);
        return last is 0 or 1;
    }

    private static bool IsLoopbackV6(IntPtr addr)
    {
        for (var i = 0; i < 15; i++)
        {
            if (Marshal.ReadByte(addr + i) != 0)
            {
                return false;
            }
        }
        return Marshal.ReadByte(addr + 15) == 1;
    }

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidConnections = 4;
    private const int UdpTableOwnerPid = 1;
    private const int TcpStateEstablished = 5;
    private const int ErrorInsufficientBuffer = 122;

    [LibraryImport("iphlpapi.dll")]
    private static partial int GetExtendedTcpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int family, int tableClass, int reserved);

    [LibraryImport("iphlpapi.dll")]
    private static partial int GetExtendedUdpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int family, int tableClass, int reserved);
}
