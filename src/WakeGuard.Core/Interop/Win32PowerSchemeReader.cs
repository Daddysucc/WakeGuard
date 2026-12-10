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

            var name = Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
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

    /// <summary>True only when Windows reports the AC line as offline (desktops and unknown states count as AC).</summary>
    private static bool IsRunningOnBattery()
    {
        try
        {
            return GetSystemPowerStatus(out var status) && status.ACLineStatus == 0;
        }
        catch
        {
            return false;
        }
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
