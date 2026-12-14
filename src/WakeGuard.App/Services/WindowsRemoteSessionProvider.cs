using System.Runtime.InteropServices;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Lean, strictly read-only native Windows Terminal Services (RDP) detector.
/// Uses <c>GetSystemMetrics(SM_REMOTESESSION)</c> and <c>WTSEnumerateSessionsW</c> /
/// <c>WTSQuerySessionInformationW</c> only—no port scanning, socket sniffing, or third-party protocol probing.
/// </summary>
public sealed class WindowsRemoteSessionProvider : IRemoteSessionProvider
{
    private const int SmRemoteSession = 0x1000;
    private const int WtsActive = 0;
    private const int WtsUserName = 5;
    private const int WtsClientName = 10;
    private const int WtsClientProtocolType = 16;
    private const ushort RdpProtocolType = 2;

    private DateTimeOffset _lastPollUtc = DateTimeOffset.MinValue;
    private RemoteSessionSnapshot _cached = new(false, null, null, 0);

    public RemoteSessionSnapshot Sample()
    {
        var nowUtc = DateTimeOffset.UtcNow;
        if (nowUtc - _lastPollUtc < TimeSpan.FromSeconds(3))
        {
            return _cached;
        }

        _lastPollUtc = nowUtc;
        _cached = QueryNativeRdpStatus();
        return _cached;
    }

    private static RemoteSessionSnapshot QueryNativeRdpStatus()
    {
        try
        {
            var currentSessionIsRemote = GetSystemMetrics(SmRemoteSession) != 0;
            var currentSessionId = ProcessIdToSessionId(Environment.ProcessId, out var sid) ? sid : -1;
            var activeRdpCount = 0;
            string? clientName = null;
            var hasOtherActiveUser = false;
            string? otherActiveUserName = null;

            var pSessions = IntPtr.Zero;
            try
            {
                if (WTSEnumerateSessions(IntPtr.Zero, 0, 1, out pSessions, out var count) && count > 0)
                {
                    var stride = Marshal.SizeOf<WTS_SESSION_INFO>();
                    for (var i = 0; i < count; i++)
                    {
                        var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(IntPtr.Add(pSessions, i * stride));
                        if (info.State != WtsActive)
                        {
                            continue;
                        }

                        var sessionUser = TryGetSessionString(info.SessionID, WtsUserName);
                        if (info.SessionID != currentSessionId
                            && info.SessionID > 0
                            && !string.IsNullOrWhiteSpace(sessionUser))
                        {
                            hasOtherActiveUser = true;
                            otherActiveUserName ??= sessionUser;
                        }

                        if (!TryGetSessionProtocol(info.SessionID, out var protocol) || protocol != RdpProtocolType)
                        {
                            continue;
                        }

                        activeRdpCount++;
                        clientName ??= TryGetSessionString(info.SessionID, WtsClientName);
                    }
                }
            }
            finally
            {
                if (pSessions != IntPtr.Zero)
                {
                    WTSFreeMemory(pSessions);
                }
            }

            if (currentSessionIsRemote || activeRdpCount > 0 || hasOtherActiveUser)
            {
                var isRdp = currentSessionIsRemote || activeRdpCount > 0;
                return new RemoteSessionSnapshot(
                    IsRdpSessionActive: isRdp,
                    SessionProtocol: isRdp ? "RDP" : null,
                    ClientName: clientName,
                    ActiveRdpSessionCount: isRdp ? Math.Max(1, activeRdpCount) : 0,
                    StreamingHost: null,
                    HasOtherActiveUserSession: hasOtherActiveUser,
                    OtherActiveUserSessionName: otherActiveUserName);
            }
        }
        catch
        {
            // Keep resilient if Terminal Services is stopped or unavailable
        }

        return new RemoteSessionSnapshot(false, null, null, 0);
    }

    private static bool TryGetSessionProtocol(int sessionId, out ushort protocol)
    {
        protocol = 0;
        var pBuf = IntPtr.Zero;
        try
        {
            if (WTSQuerySessionInformation(IntPtr.Zero, sessionId, WtsClientProtocolType, out pBuf, out var bytes)
                && pBuf != IntPtr.Zero
                && bytes >= sizeof(ushort))
            {
                protocol = unchecked((ushort)Marshal.ReadInt16(pBuf));
                return true;
            }
        }
        finally
        {
            if (pBuf != IntPtr.Zero)
            {
                WTSFreeMemory(pBuf);
            }
        }

        return false;
    }

    private static string? TryGetSessionString(int sessionId, int wtsInfoClass)
    {
        var pBuf = IntPtr.Zero;
        try
        {
            if (WTSQuerySessionInformation(IntPtr.Zero, sessionId, wtsInfoClass, out pBuf, out var bytes)
                && pBuf != IntPtr.Zero
                && bytes > 0)
            {
                var text = Marshal.PtrToStringUni(pBuf)?.Trim('\0', ' ');
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
        }
        finally
        {
            if (pBuf != IntPtr.Zero)
            {
                WTSFreeMemory(pBuf);
            }
        }

        return null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(int dwProcessId, out int pSessionId);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WTS_SESSION_INFO
    {
        public int SessionID;
        public IntPtr PWinStationName;
        public int State;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "WTSEnumerateSessionsW")]
    private static extern bool WTSEnumerateSessions(
        IntPtr hServer,
        int reserved,
        int version,
        out IntPtr ppSessionInfo,
        out int pCount);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "WTSQuerySessionInformationW")]
    private static extern bool WTSQuerySessionInformation(
        IntPtr hServer,
        int sessionId,
        int wtsInfoClass,
        out IntPtr ppBuffer,
        out int pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);
}
