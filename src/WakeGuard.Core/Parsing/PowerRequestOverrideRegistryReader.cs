using Microsoft.Win32;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Parsing;

public interface IOverrideRegistryReader
{
    IReadOnlyList<ParsedPowerOverride> ReadOverrides();
}

public enum OverrideDiscrepancyKind
{
    OnlyInPowerCfg = 0,
    OnlyInRegistry = 1,
    FlagMismatch = 2
}

public sealed record OverrideDiscrepancy(
    CallerType CallerType,
    string RawCallerName,
    OverrideDiscrepancyKind Kind,
    PowerRequestTypeFlags PowerCfgFlags,
    PowerRequestTypeFlags RegistryFlags);

public sealed record OverrideCrossCheckResult(
    bool IsConsistent,
    IReadOnlyList<OverrideDiscrepancy> Discrepancies);

/// <summary>
/// Strictly read-only helper for inspecting
/// HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerRequestOverride\{Process,Service,Driver}.
/// Never performs registry writes.
/// </summary>
public sealed class WindowsOverrideRegistryReader : IOverrideRegistryReader
{
    public const string BaseRegistryPath = @"SYSTEM\CurrentControlSet\Control\Power\PowerRequestOverride";

    private static readonly (string SubKey, CallerType CallerType)[] SubKeys =
    [
        ("Process", CallerType.Process),
        ("Service", CallerType.Service),
        ("Driver", CallerType.Driver)
    ];

    public IReadOnlyList<ParsedPowerOverride> ReadOverrides()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var list = new List<ParsedPowerOverride>();
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

        foreach (var (subKeyName, callerType) in SubKeys)
        {
            try
            {
                using var subKey = hklm.OpenSubKey($@"{BaseRegistryPath}\{subKeyName}", writable: false);
                if (subKey is null)
                {
                    continue;
                }

                foreach (var valueName in subKey.GetValueNames())
                {
                    if (string.IsNullOrWhiteSpace(valueName))
                    {
                        continue;
                    }

                    var rawValue = subKey.GetValue(valueName);
                    int? mask = rawValue switch
                    {
                        int dword => dword,
                        long qword => unchecked((int)qword),
                        _ => null
                    };
                    if (mask is { } bits)
                    {
                        var flags = DecodeRegistryBitmask(bits);
                        if (flags != PowerRequestTypeFlags.None)
                        {
                            list.Add(new ParsedPowerOverride(callerType, valueName, flags));
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                // Restricted or corrupt subkey: degrade gracefully and keep scanning remaining categories
            }
        }

        return list;
    }

    public static PowerRequestTypeFlags DecodeRegistryBitmask(int dwordValue)
    {
        var flags = PowerRequestTypeFlags.None;
        if ((dwordValue & 0x01) != 0) flags |= PowerRequestTypeFlags.Display;
        if ((dwordValue & 0x02) != 0) flags |= PowerRequestTypeFlags.System;
        if ((dwordValue & 0x04) != 0) flags |= PowerRequestTypeFlags.AwayMode;
        if ((dwordValue & 0x08) != 0) flags |= PowerRequestTypeFlags.Execution;
        return flags;
    }
}

public static class OverrideCrossChecker
{
    public static OverrideCrossCheckResult Compare(
        IReadOnlyList<ParsedPowerOverride> powerCfgOverrides,
        IReadOnlyList<ParsedPowerOverride> registryOverrides)
    {
        var cfgMap = powerCfgOverrides
            .GroupBy(o => (o.CallerType, Name: o.RawCallerName.ToUpperInvariant()))
            .ToDictionary(
                g => g.Key,
                g => g.Aggregate(PowerRequestTypeFlags.None, (acc, x) => acc | x.RequestTypes));

        var regMap = registryOverrides
            .GroupBy(o => (o.CallerType, Name: o.RawCallerName.ToUpperInvariant()))
            .ToDictionary(
                g => g.Key,
                g => g.Aggregate(PowerRequestTypeFlags.None, (acc, x) => acc | x.RequestTypes));

        var rawNames = powerCfgOverrides.Concat(registryOverrides)
            .GroupBy(o => (o.CallerType, Name: o.RawCallerName.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.First().RawCallerName);

        var discrepancies = new List<OverrideDiscrepancy>();

        foreach (var (key, cfgFlags) in cfgMap)
        {
            if (!regMap.TryGetValue(key, out var regFlags))
            {
                discrepancies.Add(new OverrideDiscrepancy(
                    key.CallerType,
                    rawNames[key],
                    OverrideDiscrepancyKind.OnlyInPowerCfg,
                    cfgFlags,
                    PowerRequestTypeFlags.None));
            }
            else if (cfgFlags != regFlags)
            {
                discrepancies.Add(new OverrideDiscrepancy(
                    key.CallerType,
                    rawNames[key],
                    OverrideDiscrepancyKind.FlagMismatch,
                    cfgFlags,
                    regFlags));
            }
        }

        foreach (var (key, regFlags) in regMap)
        {
            if (!cfgMap.ContainsKey(key))
            {
                discrepancies.Add(new OverrideDiscrepancy(
                    key.CallerType,
                    rawNames[key],
                    OverrideDiscrepancyKind.OnlyInRegistry,
                    PowerRequestTypeFlags.None,
                    regFlags));
            }
        }

        return new OverrideCrossCheckResult(discrepancies.Count == 0, discrepancies);
    }
}
