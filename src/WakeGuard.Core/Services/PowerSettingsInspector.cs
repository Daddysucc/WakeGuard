using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Seed;
using WakeGuard.Core.Storage;

namespace WakeGuard.Core.Services;

public interface IRegistryValueReader
{
    int? ReadLocalMachineDword(string subKeyPath, string valueName);
}

public sealed class WindowsRegistryValueReader : IRegistryValueReader
{
    public int? ReadLocalMachineDword(string subKeyPath, string valueName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKeyPath, writable: false);
            var raw = key?.GetValue(valueName);
            return raw switch
            {
                int i => i,
                uint u => unchecked((int)u),
                long l => unchecked((int)l),
                string s when int.TryParse(s, out var parsed) => parsed,
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }
}

public interface IPowerPlanValueReader
{
    uint? ReadAcValue(Guid planGuid, Guid subgroupGuid, Guid settingGuid);
    uint? ReadDcValue(Guid planGuid, Guid subgroupGuid, Guid settingGuid);
}

public sealed class Win32PowerPlanValueReader : IPowerPlanValueReader
{
    public uint? ReadAcValue(Guid planGuid, Guid subgroupGuid, Guid settingGuid) =>
        Win32PowerSchemeReader.TryReadAcValueIndex(planGuid, subgroupGuid, settingGuid);

    public uint? ReadDcValue(Guid planGuid, Guid subgroupGuid, Guid settingGuid) =>
        Win32PowerSchemeReader.TryReadDcValueIndex(planGuid, subgroupGuid, settingGuid);
}

public interface IPowerSettingsInspector
{
    Task<PowerSettingsSnapshot> InspectAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// On-demand, read-only inspector for all Windows power plans, wake-armed devices,
/// network adapter wake properties, and Fast Startup / Hibernate Wake-on-LAN health.
/// </summary>
public sealed partial class WindowsPowerSettingsInspector : IPowerSettingsInspector
{
    private readonly WakeGuardStore _store;
    private readonly IProcessRunner _runner;
    private readonly IPowerPlanValueReader _planValues;
    private readonly IRegistryValueReader _registry;
    private readonly INativeHardwareInspector? _nativeInspector;

    public WindowsPowerSettingsInspector(
        WakeGuardStore store,
        IProcessRunner runner,
        IPowerPlanValueReader? planValues = null,
        IRegistryValueReader? registry = null,
        INativeHardwareInspector? nativeInspector = null)
    {
        _store = store;
        _runner = runner;
        _planValues = planValues ?? new Win32PowerPlanValueReader();
        _registry = registry ?? new WindowsRegistryValueReader();
        _nativeInspector = nativeInspector ?? (registry is null or WindowsRegistryValueReader ? new WindowsNativeHardwareInspector() : null);
    }

    public async Task<PowerSettingsSnapshot> InspectAsync(CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        var managedSettings = _store.GetAllManagedSettings();

        // 1. Power plans
        var plans = new List<PowerPlanSnapshot>();
        try
        {
            IReadOnlyList<(Guid PlanGuid, string Name, bool IsActive)> rawPlans = [];
            ProcessResult? plansRes = null;
            if (_nativeInspector is WindowsNativeHardwareInspector)
            {
                rawPlans = Win32PowerSchemeReader.TryEnumeratePowerSchemes();
            }
            if (rawPlans.Count == 0)
            {
                plansRes = await _runner.RunAsync(CommandBuilder.BuildListPowerPlans(), cancellationToken)
                    .ConfigureAwait(false);
                if (plansRes.IsSuccess)
                {
                    rawPlans = ParsePowerPlanList(plansRes.StandardOutput);
                }
            }
            if (rawPlans.Count == 0 && _nativeInspector is not WindowsNativeHardwareInspector)
            {
                rawPlans = Win32PowerSchemeReader.TryEnumeratePowerSchemes();
            }

            if (rawPlans.Count > 0)
            {
                foreach (var (guid, name, isActive) in rawPlans)
                {
                    var displayAc = _planValues.ReadAcValue(guid, PowerBroadcastConstants.GuidVideoSubgroup, PowerBroadcastConstants.GuidVideoIdle);
                    var sleepAc = _planValues.ReadAcValue(guid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidStandbyIdle);
                    var hibAc = _planValues.ReadAcValue(guid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidHibernateIdle);
                    var awayAc = _planValues.ReadAcValue(guid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidAwayModePolicy);
                    var awayDc = _planValues.ReadDcValue(guid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidAwayModePolicy);
                    var rtcAc = _planValues.ReadAcValue(guid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidRtcWake);

                    plans.Add(new PowerPlanSnapshot(guid, name, isActive, displayAc, sleepAc, hibAc, awayAc, awayDc, rtcAc));
                }
            }
            else if (plansRes is { IsSuccess: false })
            {
                warnings.Add($"Failed to query power plans (powercfg /l exited with {plansRes.ExitCode}).");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add($"Power plan query error: {ex.Message}");
        }

        // 2. Wake-armed devices + managed DeviceWake settings (so disabled devices stay visible/revertible)
        var wakeDevices = new List<WakeDeviceInfo>();
        try
        {
            var wakeRes = await _runner.RunAsync(CommandBuilder.BuildQueryWakeArmedDevices(), cancellationToken)
                .ConfigureAwait(false);
            var armedNames = wakeRes.IsSuccess
                ? ParseWakeArmedDevices(wakeRes.StandardOutput)
                : [];

            if (!wakeRes.IsSuccess)
            {
                warnings.Add($"Failed to query wake-armed devices (powercfg /devicequery wake_armed exited with {wakeRes.ExitCode}).");
            }

            var managedWakeByName = managedSettings
                .Where(s => s.Category == ManagedSettingCategory.DeviceWake)
                .ToDictionary(s => s.ScopeId.Trim(), StringComparer.OrdinalIgnoreCase);

            var seenDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in armedNames)
            {
                seenDevices.Add(name);
                managedWakeByName.TryGetValue(name, out var managed);
                wakeDevices.Add(new WakeDeviceInfo(
                    DeviceName: name,
                    IsWakeArmed: true,
                    IsManaged: managed is not null,
                    StoredOriginalValue: managed?.OriginalValue,
                    SettingKey: managed?.SettingKey ?? BuildDeviceSettingKey(name)));
            }

            foreach (var (scopeName, managed) in managedWakeByName)
            {
                if (seenDevices.Add(scopeName))
                {
                    wakeDevices.Add(new WakeDeviceInfo(
                        DeviceName: scopeName,
                        IsWakeArmed: false,
                        IsManaged: true,
                        StoredOriginalValue: managed.OriginalValue,
                        SettingKey: managed.SettingKey));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add($"Wake device query error: {ex.Message}");
        }

        // 3. Network adapter Wake properties (in-process Registry first, PowerShell fallback)
        var nicProps = new List<NicWakePropertyInfo>();
        try
        {
            IReadOnlyList<NicWakePropertyInfo>? parsedNics = null;
            if (_nativeInspector is not null)
            {
                try
                {
                    parsedNics = _nativeInspector.TryQueryNicWakeProperties();
                }
                catch
                {
                    parsedNics = null;
                }
            }

            if (parsedNics is null || parsedNics.Count == 0)
            {
                var nicRes = await _runner.RunAsync(CommandBuilder.BuildQueryNicWakeProperties(), cancellationToken)
                    .ConfigureAwait(false);
                if (nicRes.IsSuccess)
                {
                    parsedNics = ParseNicWakePropertiesJson(nicRes.StandardOutput);
                }
                else
                {
                    warnings.Add($"Failed to query network adapter wake properties (exit {nicRes.ExitCode}).");
                }
            }

            if (parsedNics is { Count: > 0 })
            {
                var managedNics = managedSettings
                    .Where(s => s.Category == ManagedSettingCategory.NicAdvancedProperty)
                    .ToList();

                foreach (var item in parsedNics)
                {
                    var isEthernet = WolLockGuard.IsEthernetAdapter(item.AdapterName, item.InterfaceDescription, item.MediaType);
                    var isLocked = WolLockGuard.IsLockedNicProperty(item.AdapterName, item.RegistryKeyword, item.InterfaceDescription, item.MediaType);
                    var matchedManaged = FindMatchingManagedNic(managedNics, item.AdapterName, item.InterfaceDescription, item.RegistryKeyword);

                    nicProps.Add(item with
                    {
                        IsEthernet = isEthernet,
                        IsLocked = isLocked,
                        LockReason = isLocked ? WolLockGuard.DefaultLockReason : null,
                        IsManaged = matchedManaged is not null,
                        StoredOriginalValue = matchedManaged?.OriginalValue,
                        SettingKey = matchedManaged?.SettingKey ?? BuildNicSettingKey(item.AdapterName, item.RegistryKeyword)
                    });
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add($"Network adapter query error: {ex.Message}");
        }

        // 4. WoL Health check (Fast Startup / Hibernate)
        var hiberboot = _registry.ReadLocalMachineDword(
            @"SYSTEM\CurrentControlSet\Control\Session Manager\Power",
            "HiberbootEnabled");
        var hibernate = _registry.ReadLocalMachineDword(
            @"SYSTEM\CurrentControlSet\Control\Power",
            "HibernateEnabled")
            ?? _registry.ReadLocalMachineDword(
                @"SYSTEM\CurrentControlSet\Control\Power",
                "HibernateEnabledDefault");
        var wolHealth = EvaluateWolHealth(hiberboot, hibernate);

        // 5. Enrich wake-armed devices with parent PnP hardware names (CfgMgr32 first, PowerShell fallback)
        if (wakeDevices.Count > 0)
        {
            try
            {
                var targetDeviceNames = wakeDevices.Select(d => d.DeviceName).ToList();
                Dictionary<string, WakeDeviceHardwareMetadata>? metadataMap = null;
                if (_nativeInspector is not null)
                {
                    try
                    {
                        metadataMap = _nativeInspector.TryQueryWakeDeviceHardwareNames(targetDeviceNames);
                    }
                    catch
                    {
                        metadataMap = null;
                    }
                }

                if (metadataMap is null || metadataMap.Count == 0)
                {
                    var nameCmd = CommandBuilder.BuildQueryWakeDeviceHardwareNames(targetDeviceNames);
                    var nameRes = await _runner.RunAsync(nameCmd, cancellationToken).ConfigureAwait(false);
                    if (nameRes.IsSuccess && !string.IsNullOrWhiteSpace(nameRes.StandardOutput))
                    {
                        metadataMap = WakeDeviceFriendlyNameResolver.ParseEnrichmentJson(nameRes.StandardOutput);
                    }
                }

                if (metadataMap is { Count: > 0 })
                {
                    for (var i = 0; i < wakeDevices.Count; i++)
                    {
                        var dev = wakeDevices[i];
                        if (metadataMap.TryGetValue(dev.DeviceName, out var meta))
                        {
                            wakeDevices[i] = dev with
                            {
                                FriendlyHardwareName = meta.FriendlyHardwareName,
                                Transport = meta.Transport,
                                PnpInstanceId = meta.PnpInstanceId,
                                Manufacturer = meta.Manufacturer
                            };
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Best-effort enrichment; fall back cleanly to raw powercfg device names
            }
        }

        return new PowerSettingsSnapshot(
            DateTimeOffset.UtcNow,
            plans,
            wakeDevices,
            nicProps,
            wolHealth,
            warnings);
    }

    public static IReadOnlyList<(Guid PlanGuid, string Name, bool IsActive)> ParsePowerPlanList(string? stdout)
    {
        var results = new List<(Guid, string, bool)>();
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return results;
        }

        foreach (var line in stdout.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = PowerCfgPlanLineRegex().Match(line);
            if (match.Success && Guid.TryParse(match.Groups["guid"].Value, out var guid))
            {
                var name = match.Groups["name"].Value.Trim();
                var isActive = match.Groups["active"].Success;
                results.Add((guid, name, isActive));
            }
        }

        return results;
    }

    private static readonly HashSet<string> LocalizedNoneDevices = new(StringComparer.OrdinalIgnoreCase)
    {
        "NONE", "NONE.",
        "KEINE", "KEINE.", "KEIN", "KEIN.",
        "AUCUN", "AUCUN.", "AUCUNE", "AUCUNE.",
        "NINGUNO", "NINGUNO.", "NINGUNA", "NINGUNA.",
        "NESSUNO", "NESSUNO.", "NESSUNA", "NESSUNA.",
        "NENHUM", "NENHUM.", "NENHUMA", "NENHUMA.",
        "GEEN", "GEEN.",
        "BRAK", "BRAK.",
        "INGA", "INGA.", "INGEN", "INGEN.",
        "EI MITÄÄN", "EI MITÄÄN.",
        "НЕТ", "НЕТ.",
        "なし", "なし。",
        "无", "无。", "無", "無。",
        "없음", "없음."
    };

    public static IReadOnlyList<string> ParseWakeArmedDevices(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return [];
        }

        var devices = new List<string>();
        foreach (var line in stdout.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (LocalizedNoneDevices.Contains(line))
            {
                continue;
            }

            devices.Add(line);
        }

        return devices;
    }

    public static async Task<IReadOnlyList<NicWakePropertyInfo>?> QueryNicWakePropertiesWithFallbackAsync(
        IProcessRunner runner,
        CancellationToken cancellationToken = default,
        INativeHardwareInspector? nativeInspector = null)
    {
        try
        {
            var inspector = nativeInspector ?? new WindowsNativeHardwareInspector();
            var native = inspector.TryQueryNicWakeProperties();
            if (native is { Count: > 0 })
            {
                return native;
            }
        }
        catch
        {
            // Fall through to PowerShell fallback
        }

        var res = await runner.RunAsync(CommandBuilder.BuildQueryNicWakeProperties(), cancellationToken)
            .ConfigureAwait(false);
        return res.IsSuccess ? ParseNicWakePropertiesJson(res.StandardOutput) : null;
    }

    public static IReadOnlyList<NicWakePropertyInfo> ParseNicWakePropertiesJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        var list = new List<NicWakePropertyInfo>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var adapterElem in root.EnumerateArray())
            {
                ExtractAdapterProperties(adapterElem, list);
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            ExtractAdapterProperties(root, list);
        }

        return list;
    }

    public static WolHealthStatus EvaluateWolHealth(int? hiberbootEnabled, int? hibernateEnabled)
    {
        var fastStartupOn = hiberbootEnabled == 1;
        var hibernateOn = hibernateEnabled == 1;
        var hasWarning = fastStartupOn || hibernateOn;

        string headline;
        string explanation;
        if (fastStartupOn && hibernateOn)
        {
            headline = "Warning — Fast Startup and Hibernate are both enabled";
            explanation =
                "Windows Fast Startup uses a hybrid shutdown that can stop network adapters from listening for Wake-on-LAN (Magic Packet) after shutting down, and Hibernate saves state to disk instead of using standard sleep.";
        }
        else if (fastStartupOn)
        {
            headline = "Warning — Fast Startup is enabled";
            explanation =
                "Windows Fast Startup performs a hybrid shutdown instead of a full power-off, which often prevents Wake-on-LAN (Magic Packet) from waking a shut-down PC.";
        }
        else if (hibernateOn)
        {
            headline = "Notice — Hibernate is enabled";
            explanation =
                "Hibernate saves memory to disk and powers off deeper than standard sleep, which can affect Wake-on-LAN behavior depending on your motherboard and network adapter.";
        }
        else
        {
            headline = "Healthy — Fast Startup & Hibernate are disabled";
            explanation =
                "Fast Startup and Hibernate are both off, giving Wake-on-LAN and standard sleep clean, predictable behavior.";
        }

        var tech =
            $"Fast Startup (HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\Power\\HiberbootEnabled) = {hiberbootEnabled?.ToString() ?? "not set"}\r\n" +
            $"Hibernate (HKLM\\SYSTEM\\CurrentControlSet\\Control\\Power\\HibernateEnabled) = {hibernateEnabled?.ToString() ?? "not set"}";

        return new WolHealthStatus(hiberbootEnabled.HasValue ? fastStartupOn : null, hibernateEnabled.HasValue ? hibernateOn : null, hasWarning, headline, explanation, tech);
    }

    public static Dictionary<string, string?> BuildLiveSettingLookup(
        PowerSettingsSnapshot snapshot,
        IReadOnlyList<SeedManagedPowerSetting> seedSettings)
    {
        var lookup = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var seed in seedSettings)
        {
            string? observed = null;
            switch (seed.Category)
            {
                case ManagedSettingCategory.PowerPlanSetting:
                {
                    var parts = seed.ScopeId.Split('|');
                    if (parts.Length >= 3 && Guid.TryParse(parts[0], out var planGuid) && Guid.TryParse(parts[^1], out var settingGuid))
                    {
                        var isAc = string.Equals(parts[1], "AC", StringComparison.OrdinalIgnoreCase);
                        var plan = snapshot.Plans.FirstOrDefault(p => p.PlanGuid == planGuid);
                        if (plan is not null)
                        {
                            if (settingGuid == PowerBroadcastConstants.GuidAwayModePolicy)
                            {
                                var val = isAc ? plan.AwayModeAc : plan.AwayModeDc;
                                observed = val?.ToString();
                            }
                            else if (settingGuid == PowerBroadcastConstants.GuidRtcWake && isAc)
                            {
                                observed = plan.RtcWakeAc?.ToString();
                            }
                        }
                    }
                    break;
                }

                case ManagedSettingCategory.DeviceWake:
                {
                    var dev = snapshot.WakeDevices.FirstOrDefault(d =>
                        string.Equals(d.DeviceName.Trim(), seed.ScopeId.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (dev is not null)
                    {
                        observed = dev.IsWakeArmed ? "armed" : "disabled";
                    }
                    else if (!snapshot.Warnings.Any(w => w.Contains("wake-armed", StringComparison.OrdinalIgnoreCase)))
                    {
                        observed = "disabled";
                    }
                    break;
                }

                case ManagedSettingCategory.NicAdvancedProperty:
                {
                    var parts = seed.ScopeId.Split('|', 2);
                    if (parts.Length == 2)
                    {
                        var nic = FindMatchingLiveNic(snapshot.NicProperties, parts[0], parts[1]);
                        observed = nic?.CurrentValue;
                    }
                    break;
                }
            }

            lookup[seed.SettingKey] = observed;
        }

        return lookup;
    }

    public static string BuildDeviceSettingKey(string deviceName) =>
        $"device.wake.{SanitizeSettingKeyToken(deviceName)}";

    public static string BuildNicSettingKey(string adapterName, string keyword) =>
        $"nic.{SanitizeSettingKeyToken(adapterName)}.{SanitizeSettingKeyToken(keyword)}";

    private static string SanitizeSettingKeyToken(string raw)
    {
        var normalized = raw.Trim().ToLowerInvariant();
        var sanitized = SanitizeKeyRegex().Replace(normalized, "_").Trim('_');
        var hasNonAscii = false;
        foreach (var ch in normalized)
        {
            if (ch > 127)
            {
                hasNonAscii = true;
                break;
            }
        }

        if (!hasNonAscii && sanitized.Length > 0)
        {
            return sanitized;
        }

        var hashBytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized));
        var hash8 = Convert.ToHexString(hashBytes.AsSpan(0, 4)).ToLowerInvariant();
        return sanitized.Length > 0 ? $"{sanitized}_{hash8}" : hash8;
    }

    private static ManagedSetting? FindMatchingManagedNic(
        IReadOnlyList<ManagedSetting> managedNics,
        string adapterName,
        string interfaceDescription,
        string registryKeyword)
    {
        return managedNics.FirstOrDefault(m =>
        {
            var parts = m.ScopeId.Split('|', 2);
            if (parts.Length != 2 || !string.Equals(parts[1].Trim(), registryKeyword.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var hint = parts[0].Trim();
            return string.Equals(hint, adapterName, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(hint, interfaceDescription, StringComparison.OrdinalIgnoreCase)
                   || adapterName.Contains(hint, StringComparison.OrdinalIgnoreCase)
                   || interfaceDescription.Contains(hint, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static NicWakePropertyInfo? FindMatchingLiveNic(
        IReadOnlyList<NicWakePropertyInfo> liveNics,
        string adapterHint,
        string registryKeyword)
    {
        var hint = adapterHint.Trim();
        var kw = registryKeyword.Trim();
        return liveNics.FirstOrDefault(n =>
            string.Equals(n.RegistryKeyword.Trim(), kw, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(n.AdapterName, hint, StringComparison.OrdinalIgnoreCase)
                || string.Equals(n.InterfaceDescription, hint, StringComparison.OrdinalIgnoreCase)
                || n.AdapterName.Contains(hint, StringComparison.OrdinalIgnoreCase)
                || n.InterfaceDescription.Contains(hint, StringComparison.OrdinalIgnoreCase)));
    }

    private static void ExtractAdapterProperties(JsonElement adapterElem, List<NicWakePropertyInfo> list)
    {
        if (adapterElem.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var adapterName = GetStringProp(adapterElem, "Name") ?? string.Empty;
        var ifaceDesc = GetStringProp(adapterElem, "InterfaceDescription") ?? string.Empty;
        var mediaType = GetStringProp(adapterElem, "MediaType") ?? string.Empty;
        var status = GetStringProp(adapterElem, "Status") ?? string.Empty;

        if (!adapterElem.TryGetProperty("Properties", out var propsElem))
        {
            return;
        }

        if (propsElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in propsElem.EnumerateArray())
            {
                AddNicProperty(p, adapterName, ifaceDesc, mediaType, status, list);
            }
        }
        else if (propsElem.ValueKind == JsonValueKind.Object)
        {
            AddNicProperty(propsElem, adapterName, ifaceDesc, mediaType, status, list);
        }
    }

    private static void AddNicProperty(
        JsonElement propElem,
        string adapterName,
        string ifaceDesc,
        string mediaType,
        string status,
        List<NicWakePropertyInfo> list)
    {
        var keyword = GetStringProp(propElem, "RegistryKeyword");
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return;
        }

        var displayName = GetStringProp(propElem, "DisplayName") ?? keyword;
        var regVal = GetStringProp(propElem, "RegistryValue") ?? string.Empty;
        var dispVal = GetStringProp(propElem, "DisplayValue");
        var isEthernet = WolLockGuard.IsEthernetAdapter(adapterName, ifaceDesc, mediaType);
        var isLocked = WolLockGuard.IsLockedNicProperty(adapterName, keyword, ifaceDesc, mediaType);

        list.Add(new NicWakePropertyInfo(
            AdapterName: adapterName,
            InterfaceDescription: ifaceDesc,
            MediaType: mediaType,
            AdapterStatus: status,
            IsEthernet: isEthernet,
            RegistryKeyword: keyword,
            PropertyDisplayName: displayName,
            CurrentValue: regVal,
            DisplayValue: dispVal,
            IsLocked: isLocked,
            LockReason: isLocked ? WolLockGuard.DefaultLockReason : null,
            SettingKey: BuildNicSettingKey(adapterName, keyword),
            StoredOriginalValue: null,
            IsManaged: false));
    }

    private static string? GetStringProp(JsonElement elem, string propName)
    {
        if (!elem.TryGetProperty(propName, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    [GeneratedRegex(@":\s*(?<guid>[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12})\s+\((?<name>.+?)\)\s*(?<active>\*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex PowerCfgPlanLineRegex();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex SanitizeKeyRegex();
}
