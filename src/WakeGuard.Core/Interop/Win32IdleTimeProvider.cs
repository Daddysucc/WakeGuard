using System.ComponentModel;
using System.Runtime.InteropServices;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Interop;

public interface IIdleTimeProvider
{
    IdleSnapshot GetIdleSnapshot(DateTimeOffset nowUtc, DateTimeOffset? lastResumeUtc);
}

/// <summary>
/// Reads input idle time via <c>GetLastInputInfo</c> using unsigned 32-bit tick math
/// to survive 49.7-day uptime wraparound, and clamps effective idle time against the
/// most recent S3/Wake-on-LAN resume timestamp.
/// </summary>
public sealed partial class Win32IdleTimeProvider : IIdleTimeProvider
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    public IdleSnapshot GetIdleSnapshot(DateTimeOffset nowUtc, DateTimeOffset? lastResumeUtc)
    {
        var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GetLastInputInfo failed.");
        }

        var currentTicks = unchecked((uint)Environment.TickCount);
        var rawIdle = ComputeIdleDuration(currentTicks, info.dwTime);
        var (effectiveIdle, clamped) = ClampToLastResume(rawIdle, nowUtc, lastResumeUtc);

        return new IdleSnapshot(rawIdle, effectiveIdle, clamped, nowUtc, lastResumeUtc);
    }

    public static TimeSpan ComputeIdleDuration(uint currentTickCount, uint lastInputTickCount)
    {
        var elapsedMs = unchecked(currentTickCount - lastInputTickCount);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    public static (TimeSpan EffectiveIdle, bool WasClamped) ClampToLastResume(
        TimeSpan rawIdle,
        DateTimeOffset nowUtc,
        DateTimeOffset? lastResumeUtc)
    {
        if (rawIdle < TimeSpan.Zero)
        {
            rawIdle = TimeSpan.Zero;
        }

        if (lastResumeUtc is not { } resume)
        {
            return (rawIdle, false);
        }

        var sinceResume = nowUtc - resume;
        if (sinceResume < TimeSpan.Zero)
        {
            sinceResume = TimeSpan.Zero;
        }

        if (sinceResume < rawIdle)
        {
            return (sinceResume, true);
        }

        return (rawIdle, false);
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LastInputInfo plii);
}
