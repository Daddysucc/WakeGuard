using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Core.Interop;

public interface INativeHardwareInspector
{
    IReadOnlyList<NicWakePropertyInfo>? TryQueryNicWakeProperties();
    Dictionary<string, WakeDeviceHardwareMetadata>? TryQueryWakeDeviceHardwareNames(IReadOnlyCollection<string> powerCfgDeviceNames);
}

public sealed record NativeNicRegistryRecord(
    string AdapterName,
    string InterfaceDescription,
    string MediaType,
    string AdapterStatus,
    IReadOnlyList<NativeNicPropertyValue> Properties);

public sealed record NativeNicPropertyValue(
    string RegistryKeyword,
    string DisplayName,
    string RegistryValue,
    string? DisplayValue);

/// <summary>
/// In-process Windows hardware inspector using direct Registry reads for NIC wake properties
/// and <c>CfgMgr32.dll</c> for PnP device tree parent resolution, avoiding cold <c>powershell.exe</c> spawns.
/// Every method is strictly defensive and returns <see langword="null"/> when unavailable or empty so callers
/// fall back cleanly to the existing PowerShell/<c>powercfg</c> path without weakening <see cref="WolLockGuard"/>.
/// </summary>
public sealed class WindowsNativeHardwareInspector : INativeHardwareInspector
{
    private const string NetClassKeyPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
    private const string NetConnectionsKeyPath = @"SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}";

    private static readonly string[] WakeKeywords =
    [
        "*WakeOnPattern",
        "*WakeOnMagicPacket",
        "S5WakeOnLan"
    ];

    private const uint CmLocateDevNodeNormal = 0x00000000;
    private const uint CmGetIdListFilterPresent = 0x00000100;
    private const uint CrSuccess = 0x00000000;
    private const uint CrBufferSmall = 0x0000001A;
    private const uint DevPropTypeString = 0x00000012;
    private const int NcfHidden = 0x00000008;

    private static readonly DevPropKey DevPkeyDeviceDesc = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2);
    private static readonly DevPropKey DevPkeyDeviceClass = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 9);
    private static readonly DevPropKey DevPkeyDeviceClassGuid = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 10);
    private static readonly DevPropKey DevPkeyDeviceManufacturer = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 13);
    private static readonly DevPropKey DevPkeyDeviceFriendlyName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
    private static readonly DevPropKey DevPkeyDeviceBusReportedDeviceDesc = new(new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), 4);

    public IReadOnlyList<NicWakePropertyInfo>? TryQueryNicWakeProperties()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var liveByGuid = BuildLiveNetworkInterfaceMap();
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var classKey = hklm.OpenSubKey(NetClassKeyPath, writable: false);
            if (classKey is null)
            {
                return null;
            }

            var records = new List<NativeNicRegistryRecord>();
            foreach (var subKeyName in classKey.GetSubKeyNames())
            {
                if (!IsFourDigitIndex(subKeyName))
                {
                    continue;
                }

                try
                {
                    using var nicKey = classKey.OpenSubKey(subKeyName, writable: false);
                    if (nicKey is null)
                    {
                        continue;
                    }

                    var characteristics = ReadOptionalInt(nicKey, "Characteristics");
                    if ((characteristics & NcfHidden) != 0)
                    {
                        continue;
                    }

                    var netCfgId = NormalizeGuidString(nicKey.GetValue("NetCfgInstanceId")?.ToString());
                    var driverDesc = nicKey.GetValue("DriverDesc")?.ToString()?.Trim() ?? string.Empty;
                    var deviceInstanceId = nicKey.GetValue("DeviceInstanceID")?.ToString()?.Trim();

                    if (string.IsNullOrWhiteSpace(driverDesc) && string.IsNullOrWhiteSpace(netCfgId))
                    {
                        continue;
                    }

                    LiveNicInfo? liveInfo = null;
                    if (netCfgId is not null && liveByGuid.TryGetValue(netCfgId, out var matched))
                    {
                        liveInfo = matched;
                    }

                    // Skip ghost / "Not Present" adapters unless matched as live or confirmed present via CfgMgr32
                    if (liveInfo is null)
                    {
                        if (string.IsNullOrWhiteSpace(deviceInstanceId) || !IsDevNodePresent(deviceInstanceId))
                        {
                            continue;
                        }
                    }

                    var props = ReadWakePropertiesFromKey(nicKey);
                    if (props.Count == 0)
                    {
                        continue;
                    }

                    var adapterName = liveInfo?.Name
                        ?? TryReadConnectionName(hklm, netCfgId)
                        ?? driverDesc;
                    var ifaceDesc = !string.IsNullOrWhiteSpace(driverDesc)
                        ? driverDesc
                        : (liveInfo?.Description ?? adapterName);
                    var physicalMediaType = ReadOptionalInt(nicKey, "*PhysicalMediaType");
                    var ifType = ReadOptionalInt(nicKey, "*IfType");
                    var mediaType = InferMediaType(liveInfo?.MediaType, physicalMediaType, ifType, characteristics, adapterName, ifaceDesc);
                    var status = liveInfo?.Status ?? "Disconnected";

                    records.Add(new NativeNicRegistryRecord(adapterName, ifaceDesc, mediaType, status, props));
                }
                catch
                {
                    // Exotic OEM / virtual / restricted adapter subkey: skip defensively and keep scanning
                }
            }

            var converted = BuildNicWakePropertyInfos(records);
            return converted.Count > 0 ? converted : null;
        }
        catch
        {
            return null;
        }
    }

    public static IReadOnlyList<NicWakePropertyInfo> BuildNicWakePropertyInfos(IEnumerable<NativeNicRegistryRecord> records)
    {
        var list = new List<NicWakePropertyInfo>();
        foreach (var rec in records)
        {
            if (rec is null || string.IsNullOrWhiteSpace(rec.AdapterName) || rec.Properties is null)
            {
                continue;
            }

            var isEthernet = WolLockGuard.IsEthernetAdapter(rec.AdapterName, rec.InterfaceDescription, rec.MediaType);
            foreach (var p in rec.Properties)
            {
                if (p is null || string.IsNullOrWhiteSpace(p.RegistryKeyword))
                {
                    continue;
                }

                var keyword = p.RegistryKeyword.Trim();
                var isLocked = WolLockGuard.IsLockedNicProperty(rec.AdapterName, keyword, rec.InterfaceDescription, rec.MediaType);
                list.Add(new NicWakePropertyInfo(
                    AdapterName: rec.AdapterName.Trim(),
                    InterfaceDescription: rec.InterfaceDescription?.Trim() ?? string.Empty,
                    MediaType: rec.MediaType?.Trim() ?? string.Empty,
                    AdapterStatus: rec.AdapterStatus?.Trim() ?? string.Empty,
                    IsEthernet: isEthernet,
                    RegistryKeyword: keyword,
                    PropertyDisplayName: string.IsNullOrWhiteSpace(p.DisplayName) ? DefaultKeywordDisplayName(keyword) : p.DisplayName.Trim(),
                    CurrentValue: p.RegistryValue?.Trim() ?? string.Empty,
                    DisplayValue: p.DisplayValue,
                    IsLocked: isLocked,
                    LockReason: isLocked ? WolLockGuard.DefaultLockReason : null,
                    SettingKey: WindowsPowerSettingsInspector.BuildNicSettingKey(rec.AdapterName.Trim(), keyword),
                    StoredOriginalValue: null,
                    IsManaged: false));
            }
        }

        return list;
    }

    public Dictionary<string, WakeDeviceHardwareMetadata>? TryQueryWakeDeviceHardwareNames(IReadOnlyCollection<string> powerCfgDeviceNames)
    {
        if (!OperatingSystem.IsWindows() || powerCfgDeviceNames is null || powerCfgDeviceNames.Count == 0)
        {
            return null;
        }

        try
        {
            var targets = new HashSet<string>(
                powerCfgDeviceNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()),
                StringComparer.OrdinalIgnoreCase);
            if (targets.Count == 0)
            {
                return null;
            }

            var baseNames = new HashSet<string>(
                targets.Select(WakeDeviceFriendlyNameResolver.ExtractBaseDeviceName).Where(n => !string.IsNullOrWhiteSpace(n)),
                StringComparer.OrdinalIgnoreCase);
            if (baseNames.Count == 0)
            {
                return null;
            }

            var deviceIds = TryGetPresentDeviceIds();
            if (deviceIds is null || deviceIds.Count == 0)
            {
                return null;
            }

            var matchedByName = new Dictionary<string, List<(uint DevInst, string InstanceId)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var instanceId in deviceIds)
            {
                if (CM_Locate_DevNodeW(out var devInst, instanceId, CmLocateDevNodeNormal) != CrSuccess)
                {
                    continue;
                }

                var friendly = TryGetDevNodeStringProperty(devInst, in DevPkeyDeviceFriendlyName)
                    ?? TryGetDevNodeStringProperty(devInst, in DevPkeyDeviceDesc);
                if (string.IsNullOrWhiteSpace(friendly) || !baseNames.Contains(friendly.Trim()))
                {
                    continue;
                }

                var key = friendly.Trim();
                if (!matchedByName.TryGetValue(key, out var group))
                {
                    group = [];
                    matchedByName[key] = group;
                }
                group.Add((devInst, instanceId));
            }

            var map = new Dictionary<string, WakeDeviceHardwareMetadata>(StringComparer.OrdinalIgnoreCase);
            foreach (var (baseName, group) in matchedByName)
            {
                for (var idx = 0; idx < group.Count; idx++)
                {
                    var pcfgName = idx == 0 ? baseName : $"{baseName} ({idx:000})";
                    if (!targets.Contains(pcfgName))
                    {
                        continue;
                    }

                    var (startInst, startId) = group[idx];
                    var ancestorIds = new List<string>(5);
                    var ancestorNames = new List<string>(15);
                    var curInst = startInst;
                    var curId = startId;

                    for (var hop = 0; hop < 5; hop++)
                    {
                        if (!string.IsNullOrWhiteSpace(curId))
                        {
                            ancestorIds.Add(curId);
                        }

                        var f = TryGetDevNodeStringProperty(curInst, in DevPkeyDeviceFriendlyName);
                        if (!string.IsNullOrWhiteSpace(f)) ancestorNames.Add(f);
                        var b = TryGetDevNodeStringProperty(curInst, in DevPkeyDeviceBusReportedDeviceDesc);
                        if (!string.IsNullOrWhiteSpace(b)) ancestorNames.Add(b);
                        var d = TryGetDevNodeStringProperty(curInst, in DevPkeyDeviceDesc);
                        if (!string.IsNullOrWhiteSpace(d)) ancestorNames.Add(d);

                        if (CM_Get_Parent(out var parentInst, curInst, 0) != CrSuccess || parentInst == 0 || parentInst == curInst)
                        {
                            break;
                        }

                        curInst = parentInst;
                        curId = TryGetDevNodeId(parentInst) ?? string.Empty;
                    }

                    var manufacturer = TryGetDevNodeStringProperty(startInst, in DevPkeyDeviceManufacturer);
                    var deviceClass = TryGetDevNodeStringProperty(startInst, in DevPkeyDeviceClass);
                    var classGuid = TryGetDevNodeStringProperty(startInst, in DevPkeyDeviceClassGuid);
                    var friendlyHw = WakeDeviceFriendlyNameResolver.ResolveBestHardwareName(pcfgName, ancestorNames, manufacturer);
                    var transport = WakeDeviceFriendlyNameResolver.InferTransport(startId, ancestorIds);

                    map[pcfgName] = new WakeDeviceHardwareMetadata(
                        PowerCfgName: pcfgName,
                        FriendlyHardwareName: friendlyHw,
                        Transport: transport,
                        PnpInstanceId: startId,
                        Manufacturer: IsGenericManufacturer(manufacturer) ? null : manufacturer!.Trim(),
                        DeviceClass: string.IsNullOrWhiteSpace(deviceClass) ? null : deviceClass.Trim(),
                        ClassGuid: string.IsNullOrWhiteSpace(classGuid) ? null : classGuid.Trim());
                }
            }

            return map.Count > 0 ? map : null;
        }
        catch
        {
            return null;
        }
    }

    private static List<NativeNicPropertyValue> ReadWakePropertiesFromKey(RegistryKey nicKey)
    {
        var results = new List<NativeNicPropertyValue>(WakeKeywords.Length);
        using var paramsRoot = nicKey.OpenSubKey(@"Ndi\params", writable: false);

        foreach (var keyword in WakeKeywords)
        {
            var rawVal = nicKey.GetValue(keyword);
            using var paramKey = paramsRoot?.OpenSubKey(keyword, writable: false);
            if (rawVal is null && paramKey is null)
            {
                continue;
            }

            var regValueStr = FormatRegistryValue(rawVal)
                ?? paramKey?.GetValue("default")?.ToString()?.Trim()
                ?? string.Empty;
            var displayName = paramKey?.GetValue("ParamDesc")?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = DefaultKeywordDisplayName(keyword);
            }

            string? displayValue = null;
            if (!string.IsNullOrWhiteSpace(regValueStr))
            {
                using var enumKey = paramKey?.OpenSubKey("enum", writable: false);
                displayValue = enumKey?.GetValue(regValueStr)?.ToString()?.Trim();
                displayValue ??= regValueStr switch
                {
                    "1" => "Enabled",
                    "0" => "Disabled",
                    _ => null
                };
            }

            results.Add(new NativeNicPropertyValue(keyword, displayName, regValueStr, displayValue));
        }

        return results;
    }

    private static string? FormatRegistryValue(object? raw) => raw switch
    {
        null => null,
        string s => s.Trim(),
        string[] arr => string.Join(',', arr),
        int i => i.ToString(),
        uint u => u.ToString(),
        long l => l.ToString(),
        byte[] b => BitConverter.ToString(b).Replace("-", string.Empty),
        _ => raw.ToString()?.Trim()
    };

    private static string DefaultKeywordDisplayName(string keyword) => keyword switch
    {
        "*WakeOnPattern" => "Wake on Pattern Match",
        "*WakeOnMagicPacket" => "Wake on Magic Packet",
        "S5WakeOnLan" => "S5 Wake on LAN",
        _ => keyword
    };

    private static Dictionary<string, LiveNicInfo> BuildLiveNetworkInterfaceMap()
    {
        var map = new Dictionary<string, LiveNicInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    {
                        continue;
                    }

                    var id = NormalizeGuidString(ni.Id);
                    if (id is null)
                    {
                        continue;
                    }

                    var mediaType = ni.NetworkInterfaceType switch
                    {
                        NetworkInterfaceType.Ethernet
                        or NetworkInterfaceType.GigabitEthernet
                        or NetworkInterfaceType.FastEthernetT
                        or NetworkInterfaceType.FastEthernetFx
                        or NetworkInterfaceType.Ethernet3Megabit => "802.3",
                        NetworkInterfaceType.Wireless80211 => "Native 802.11",
                        _ => string.Empty
                    };

                    var status = ni.OperationalStatus == OperationalStatus.Up ? "Up" : "Disconnected";
                    map[id] = new LiveNicInfo(ni.Name, ni.Description, mediaType, status);
                }
                catch
                {
                    // Skip unusual OEM / virtual adapters defensively
                }
            }
        }
        catch
        {
            // Fall back to empty live map; CfgMgr32 check will still screen present devnodes
        }

        return map;
    }

    private static string? TryReadConnectionName(RegistryKey hklm, string? normalizedGuid)
    {
        if (string.IsNullOrWhiteSpace(normalizedGuid))
        {
            return null;
        }

        try
        {
            var connPath = $@"{NetConnectionsKeyPath}\{{{normalizedGuid}}}\Connection";
            using var connKey = hklm.OpenSubKey(connPath, writable: false);
            var name = connKey?.GetValue("Name")?.ToString()?.Trim();
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch
        {
            return null;
        }
    }

    private static int? ReadOptionalInt(RegistryKey key, string valueName) =>
        key.GetValue(valueName) switch
        {
            int i => i,
            uint u => unchecked((int)u),
            long l => unchecked((int)l),
            string s when int.TryParse(s.Trim(), out var parsed) => parsed,
            _ => null
        };

    public static string InferMediaType(
        string? liveMediaType,
        int? physicalMediaType,
        int? ifType,
        int? characteristics,
        string adapterName,
        string ifaceDesc)
    {
        if (!string.IsNullOrWhiteSpace(liveMediaType))
        {
            return liveMediaType.Trim();
        }

        // NDIS *PhysicalMediaType: 14 = NdisPhysicalMedium802_3, 9 = Native802_11, 10 = Bluetooth
        if (physicalMediaType == 14) return "802.3";
        if (physicalMediaType == 9) return "Native 802.11";
        if (physicalMediaType == 10) return "Bluetooth";

        // NDIS *IfType: 6 = IF_TYPE_ETHERNET_CSMACD, 71 = IF_TYPE_IEEE80211
        if (ifType == 6) return "802.3";
        if (ifType == 71) return "Native 802.11";

        var combined = $"{adapterName} {ifaceDesc}";
        if (combined.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("WiFi", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Wireless", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("WLAN", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("802.11", StringComparison.OrdinalIgnoreCase))
        {
            return "Native 802.11";
        }

        if (WolLockGuard.IsEthernetAdapter(adapterName, ifaceDesc, null))
        {
            return "802.3";
        }

        return string.Empty;
    }

    private static bool IsFourDigitIndex(string name) =>
        name.Length == 4
        && char.IsAsciiDigit(name[0])
        && char.IsAsciiDigit(name[1])
        && char.IsAsciiDigit(name[2])
        && char.IsAsciiDigit(name[3]);

    private static string? NormalizeGuidString(string? raw) =>
        Guid.TryParse(raw?.Trim(), out var g) ? g.ToString("D") : null;

    private static bool IsGenericManufacturer(string? manufacturer)
    {
        if (string.IsNullOrWhiteSpace(manufacturer))
        {
            return true;
        }

        var m = manufacturer.Trim();
        return m.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
               || m.Contains("(Standard", StringComparison.OrdinalIgnoreCase)
               || m.Equals("Generic", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDevNodePresent(string deviceInstanceId)
    {
        try
        {
            return CM_Locate_DevNodeW(out _, deviceInstanceId, CmLocateDevNodeNormal) == CrSuccess;
        }
        catch
        {
            return false;
        }
    }

    private static List<string>? TryGetPresentDeviceIds()
    {
        char[]? buf = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (CM_Get_Device_ID_List_SizeW(out var listSize, null, CmGetIdListFilterPresent) != CrSuccess || listSize == 0)
            {
                return null;
            }

            buf = new char[listSize + 256];
            var cr = CM_Get_Device_ID_ListW(null, buf, (uint)buf.Length, CmGetIdListFilterPresent);
            if (cr == CrSuccess)
            {
                break;
            }
            if (cr != CrBufferSmall)
            {
                return null;
            }
            buf = null;
        }

        if (buf is null)
        {
            return null;
        }

        var result = new List<string>();
        var start = 0;
        for (var i = 0; i < buf.Length; i++)
        {
            if (buf[i] != '\0')
            {
                continue;
            }

            if (i == start)
            {
                break; // Double null terminator
            }

            result.Add(new string(buf, start, i - start));
            start = i + 1;
        }

        return result;
    }

    private static string? TryGetDevNodeId(uint devInst)
    {
        var buf = new char[260];
        if (CM_Get_Device_IDW(devInst, buf, (uint)buf.Length, 0) != CrSuccess)
        {
            return null;
        }

        var nullIdx = Array.IndexOf(buf, '\0');
        return nullIdx >= 0 ? new string(buf, 0, nullIdx) : new string(buf);
    }

    private static string? TryGetDevNodeStringProperty(uint devInst, in DevPropKey key)
    {
        uint size = 0;
        var cr = CM_Get_DevNode_PropertyW(devInst, in key, out var propType, null, ref size, 0);
        if (size == 0 || (cr != CrSuccess && cr != CrBufferSmall))
        {
            return null;
        }

        if (propType != DevPropTypeString || size > 65536)
        {
            return null;
        }

        var buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(devInst, in key, out propType, buf, ref size, 0) != CrSuccess || propType != DevPropTypeString)
        {
            return null;
        }

        var byteCount = (int)(Math.Min(size, (uint)buf.Length) & ~1u);
        var text = Encoding.Unicode.GetString(buf, 0, byteCount).TrimEnd('\0').Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private sealed record LiveNicInfo(string Name, string Description, string MediaType, string Status);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct DevPropKey(Guid fmtId, uint pId)
    {
        public readonly Guid FmtId = fmtId;
        public readonly uint PId = pId;
    }

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_ListW(string? pszFilter, [Out] char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceId, uint ulFlags);

    [DllImport("CfgMgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_IDW(uint dnDevInst, [Out] char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_PropertyW(
        uint dnDevInst,
        in DevPropKey propertyKey,
        out uint propertyType,
        [Out] byte[]? propertyBuffer,
        ref uint propertyBufferSize,
        uint ulFlags);
}
