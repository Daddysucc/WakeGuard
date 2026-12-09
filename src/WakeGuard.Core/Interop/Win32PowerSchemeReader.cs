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
/// Reads the currently active Windows power scheme and its live AC display/sleep timeouts
/// directly from <c>PowrProf.dll</c> on every call.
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
            var displayTimeout = ReadAcValueIndex(
                schemeGuid,
                PowerBroadcastConstants.GuidVideoSubgroup,
                PowerBroadcastConstants.GuidVideoIdle);
            var sleepTimeout = ReadAcValueIndex(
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

    private static uint ReadAcValueIndex(Guid schemeGuid, Guid subgroupGuid, Guid settingGuid)
    {
        var err = PowerReadACValueIndex(IntPtr.Zero, in schemeGuid, in subgroupGuid, in settingGuid, out var value);
        if (err != ErrorSuccess)
        {
            throw new Win32Exception((int)err, $"PowerReadACValueIndex failed for setting {settingGuid} with code {err}.");
        }

        return value;
    }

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
