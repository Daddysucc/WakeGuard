using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Interop;

public interface IPowerSchemeReader
{
    ActivePowerPlanInfo ReadActivePlan();
}

/// <summary>
/// Reads the currently active Windows power scheme and the display/sleep timeouts Windows is applying right now
/// (the "on battery" values while a laptop runs on battery, otherwise the "plugged in" values) directly from
/// <c>PowrProf.dll</c> on every call.
/// </summary>
public sealed partial class Win32PowerSchemeReader : IPowerSchemeReader
{
    private const uint ErrorSuccess = 0;
    private const uint ErrorNoMoreItems = 259;
    private const uint AccessScheme = 16;

    private static readonly Lazy<bool> CachedHasRealSystemBattery = new(ProbeHasRealSystemBattery);

    public ActivePowerPlanInfo ReadActivePlan()
    {
        var result = PowerGetActiveScheme(IntPtr.Zero, out var schemePtr);
        if (result != ErrorSuccess || schemePtr == IntPtr.Zero)
        {
            throw new Win32Exception((int)result, $"PowerGetActiveScheme failed with code {result}.");
        }

        try
        {
            var schemeGuid = Marshal.PtrToStructure<Guid>(schemePtr);
            var friendlyName = ReadFriendlyName(schemeGuid);
            var onBattery = IsRunningOnBattery();
            var displayTimeout = ReadValueIndex(
                onBattery,
                schemeGuid,
                PowerBroadcastConstants.GuidVideoSubgroup,
                PowerBroadcastConstants.GuidVideoIdle);
            var sleepTimeout = ReadValueIndex(
                onBattery,
                schemeGuid,
                PowerBroadcastConstants.GuidSleepSubgroup,
                PowerBroadcastConstants.GuidStandbyIdle);

            return new ActivePowerPlanInfo(schemeGuid, friendlyName, displayTimeout, sleepTimeout);
        }
        finally
        {
            LocalFree(schemePtr);
        }
    }

    public static string? TryReadFriendlyName(Guid schemeGuid)
    {
        if (schemeGuid == Guid.Empty)
        {
            return null;
        }

        try
        {
            uint size = 0;
            var err = PowerReadFriendlyName(IntPtr.Zero, in schemeGuid, IntPtr.Zero, IntPtr.Zero, null, ref size);
            if (size == 0)
            {
                return null;
            }

            var buffer = new byte[size];
            err = PowerReadFriendlyName(IntPtr.Zero, in schemeGuid, IntPtr.Zero, IntPtr.Zero, buffer, ref size);
            if (err != ErrorSuccess || size == 0)
            {
                return null;
            }

            var byteCount = (int)(Math.Min(size, (uint)buffer.Length) & ~1u);
            var name = Encoding.Unicode.GetString(buffer, 0, byteCount).TrimEnd('\0');
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch
        {
            return null;
        }
    }

    private static string ReadFriendlyName(Guid schemeGuid) =>
        TryReadFriendlyName(schemeGuid) ?? schemeGuid.ToString("B");

    public static uint? TryReadAcValueIndex(Guid schemeGuid, Guid subgroupGuid, Guid settingGuid)
    {
        try
        {
            var err = PowerReadACValueIndex(IntPtr.Zero, in schemeGuid, in subgroupGuid, in settingGuid, out var value);
            return err == ErrorSuccess ? value : null;
        }
        catch
        {
            return null;
        }
    }

    public static uint? TryReadDcValueIndex(Guid schemeGuid, Guid subgroupGuid, Guid settingGuid)
    {
        try
        {
            var err = PowerReadDCValueIndex(IntPtr.Zero, in schemeGuid, in subgroupGuid, in settingGuid, out var value);
            return err == ErrorSuccess ? value : null;
        }
        catch
        {
            return null;
        }
    }

    private static uint ReadValueIndex(bool onBattery, Guid schemeGuid, Guid subgroupGuid, Guid settingGuid)
    {
        uint value;
        var err = onBattery
            ? PowerReadDCValueIndex(IntPtr.Zero, in schemeGuid, in subgroupGuid, in settingGuid, out value)
            : PowerReadACValueIndex(IntPtr.Zero, in schemeGuid, in subgroupGuid, in settingGuid, out value);
        if (err != ErrorSuccess)
        {
            var api = onBattery ? "PowerReadDCValueIndex" : "PowerReadACValueIndex";
            throw new Win32Exception((int)err, $"{api} failed for setting {settingGuid} with code {err}.");
        }

        return value;
    }

    /// <summary>
    /// Enumerates all Windows power schemes directly via <c>PowrProf!PowerEnumerate</c>, bypassing
    /// localized <c>powercfg /l</c> text parsing and child process spawns.
    /// </summary>
    public static IReadOnlyList<(Guid PlanGuid, string Name, bool IsActive)> TryEnumeratePowerSchemes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var results = new List<(Guid PlanGuid, string Name, bool IsActive)>();
        var activeGuid = Guid.Empty;
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out var activePtr) == ErrorSuccess && activePtr != IntPtr.Zero)
            {
                try
                {
                    activeGuid = Marshal.PtrToStructure<Guid>(activePtr);
                }
                finally
                {
                    LocalFree(activePtr);
                }
            }

            var buffer = new byte[16];
            for (uint index = 0; index < 256; index++)
            {
                uint size = (uint)buffer.Length;
                var err = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, index, buffer, ref size);
                if (err == ErrorNoMoreItems)
                {
                    break;
                }
                if (err != ErrorSuccess || size < 16)
                {
                    continue;
                }

                var guid = new Guid(buffer);
                var name = TryReadFriendlyName(guid) ?? guid.ToString("D");
                results.Add((guid, name, guid == activeGuid));
            }
        }
        catch
        {
            // Callers fall back to powercfg /l
        }

        return results;
    }

    /// <summary>
    /// True only when Windows reports a genuine non-UPS system battery (<c>SystemBatteriesPresent != 0</c>
    /// and <c>BatteriesAreShortTerm == 0</c>), matching <c>WindowsSystemPowerController.ProbePowerCapabilities</c>.
    /// </summary>
    public static bool HasRealSystemBattery() => CachedHasRealSystemBattery.Value;

    private static bool ProbeHasRealSystemBattery()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            if (!GetPwrCapabilities(out var caps))
            {
                return true;
            }
            return caps.SystemBatteriesPresent != 0 && caps.BatteriesAreShortTerm == 0;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>True only when Windows reports the AC line as offline on a real non-UPS battery.</summary>
    private static bool IsRunningOnBattery()
    {
        try
        {
            return HasRealSystemBattery() && GetSystemPowerStatus(out var status) && status.ACLineStatus == 0;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerCapabilities
    {
        public byte PowerButtonPresent;
        public byte SleepButtonPresent;
        public byte LidPresent;
        public byte SystemS1;
        public byte SystemS2;
        public byte SystemS3;
        public byte SystemS4;
        public byte SystemS5;
        public byte HiberFilePresent;
        public byte FullWake;
        public byte VideoDimPresent;
        public byte ApmPresent;
        public byte UpsPresent;
        public byte ThermalControl;
        public byte ProcessorThrottle;
        public byte ProcessorMinThrottle;
        public byte ProcessorMaxThrottle;
        public byte FastSystemS4;
        public byte Hiberboot;
        public byte WakeAlarmPresent;
        public byte AoAc;
        public byte DiskSpinDown;
        public byte HiberFileType;
        public byte AoAcConnectivitySupported;
        public byte Spare3_0;
        public byte Spare3_1;
        public byte Spare3_2;
        public byte Spare3_3;
        public byte Spare3_4;
        public byte Spare3_5;
        public byte SystemBatteriesPresent;
        public byte BatteriesAreShortTerm;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 24)]
        public byte[]? BatteryScale;
        public int AcOnLineWake;
        public int SoftLidWake;
        public int RtcWake;
        public int MinDeviceWakeState;
        public int DefaultLowLatencyWake;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPwrCapabilities(out SystemPowerCapabilities lpSystemPowerCapabilities);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerEnumerate(
        IntPtr rootPowerKey,
        IntPtr schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        uint accessFlags,
        uint index,
        [Out] byte[] buffer,
        ref uint bufferSize);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerReadFriendlyName(
        IntPtr rootPowerKey,
        in Guid schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        IntPtr powerSettingGuid,
        [Out] byte[]? buffer,
        ref uint bufferSize);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerReadACValueIndex(
        IntPtr rootPowerKey,
        in Guid schemeGuid,
        in Guid subGroupOfPowerSettingsGuid,
        in Guid powerSettingGuid,
        out uint acValueIndex);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerReadDCValueIndex(
        IntPtr rootPowerKey,
        in Guid schemeGuid,
        in Guid subGroupOfPowerSettingsGuid,
        in Guid powerSettingGuid,
        out uint dcValueIndex);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr LocalFree(IntPtr hMem);
}
