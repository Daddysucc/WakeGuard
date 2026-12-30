using System.Text.Json;
using System.Text.RegularExpressions;

namespace WakeGuard.Core.Services;

public sealed record WakeDeviceHardwareMetadata(
    string PowerCfgName,
    string? FriendlyHardwareName,
    string? Transport,
    string? PnpInstanceId,
    string? Manufacturer,
    string? DeviceClass = null,
    string? ClassGuid = null);

/// <summary>
/// Resolves generic Windows <c>powercfg /devicequery wake_armed</c> names
/// (e.g., <c>HID Keyboard Device (001)</c>) to their parent PnP hardware product
/// names and transport types (Bluetooth LE, USB, PCI, Virtual) without any hardcoded devices.
/// </summary>
public static partial class WakeDeviceFriendlyNameResolver
{
    private static readonly string[] GenericExactNames =
    [
        "HID Keyboard Device",
        "HID-compliant mouse",
        "HID-compliant consumer control device",
        "HID-compliant system controller",
        "HID-compliant vendor-defined device",
        "HID-compliant game controller",
        "HID-compliant touch screen",
        "USB Input Device",
        "USB Composite Device",
        "USB Receiver",
        "Generic USB Hub",
        "Standard PS/2 Keyboard",
        "PS/2 Compatible Mouse",
        "Microsoft Input Configuration Device",
        "Microsoft Bluetooth LE Enumerator",
        "Bluetooth Low Energy GATT compliant HID device",
        "Bluetooth LE Device",
        "PCI Express Root Port",
        "ACPI Power Button",
        "ACPI Sleep Button"
    ];

    private static readonly string[] GenericPrefixes =
    [
        "USB Root Hub",
        "Bluetooth LE Service",
        "Bluetooth LE Device ",
        "Generic ",
        "Microsoft Input ",
        "(Standard "
    ];

    public static string ExtractBaseDeviceName(string powerCfgDeviceName)
    {
        if (string.IsNullOrWhiteSpace(powerCfgDeviceName))
        {
            return string.Empty;
        }

        return TrailingOrdinalSuffixRegex().Replace(powerCfgDeviceName.Trim(), string.Empty).Trim();
    }

    public static string? ResolveBestHardwareName(
        string powerCfgDeviceName,
        IReadOnlyList<string> ancestorNames,
        string? manufacturer = null)
    {
        var baseName = ExtractBaseDeviceName(powerCfgDeviceName);

        foreach (var rawCandidate in ancestorNames)
        {
            if (string.IsNullOrWhiteSpace(rawCandidate))
            {
                continue;
            }

            var candidate = rawCandidate.Trim();
            if (string.Equals(candidate, baseName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IsGenericHardwareLabel(candidate))
            {
                continue;
            }

            return candidate;
        }

        if (!string.IsNullOrWhiteSpace(manufacturer) && !IsGenericManufacturer(manufacturer))
        {
            return $"{manufacturer.Trim()} {baseName}".Trim();
        }

        return null;
    }

    public static string? InferTransport(string? instanceId, IReadOnlyList<string> ancestorIds)
    {
        var allIds = new List<string>(ancestorIds.Count + 1);
        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            allIds.Add(instanceId);
        }
        allIds.AddRange(ancestorIds);

        // Prefer virtual / receiver / wireless transport cues first, then USB, then PCI
        foreach (var id in allIds)
        {
            if (id.StartsWith("BTHLE", StringComparison.OrdinalIgnoreCase))
                return "Bluetooth LE";
            if (id.StartsWith("BTH\\", StringComparison.OrdinalIgnoreCase))
                return "Bluetooth";
            if (id.Contains("VIRHID", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith("SWD\\", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith("LGHUB", StringComparison.OrdinalIgnoreCase))
                return "Virtual";
        }

        foreach (var id in allIds)
        {
            if (id.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
                return "USB";
        }

        foreach (var id in allIds)
        {
            if (id.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase))
                return "PCI";
        }

        return null;
    }

    public static Dictionary<string, WakeDeviceHardwareMetadata> ParseEnrichmentJson(string? json)
    {
        var map = new Dictionary<string, WakeDeviceHardwareMetadata>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
        {
            return map;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var elem in root.EnumerateArray())
            {
                AddMetadataItem(elem, map);
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            AddMetadataItem(root, map);
        }

        return map;
    }

    private static void AddMetadataItem(JsonElement elem, Dictionary<string, WakeDeviceHardwareMetadata> map)
    {
        if (elem.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var powerCfgName = GetString(elem, "PowerCfgName");
        if (string.IsNullOrWhiteSpace(powerCfgName))
        {
            return;
        }

        var instanceId = GetString(elem, "InstanceId");
        var manufacturer = GetString(elem, "Manufacturer");
        var deviceClass = GetString(elem, "DeviceClass");
        var classGuid = GetString(elem, "ClassGuid");
        var ancestorNames = ReadStringArray(elem, "AncestorNames");
        var ancestorIds = ReadStringArray(elem, "AncestorIds");

        var friendly = ResolveBestHardwareName(powerCfgName, ancestorNames, manufacturer);
        var transport = InferTransport(instanceId, ancestorIds);

        map[powerCfgName.Trim()] = new WakeDeviceHardwareMetadata(
            PowerCfgName: powerCfgName.Trim(),
            FriendlyHardwareName: friendly,
            Transport: transport,
            PnpInstanceId: instanceId,
            Manufacturer: string.IsNullOrWhiteSpace(manufacturer) || IsGenericManufacturer(manufacturer)
                ? null
                : manufacturer.Trim(),
            DeviceClass: string.IsNullOrWhiteSpace(deviceClass) ? null : deviceClass.Trim(),
            ClassGuid: string.IsNullOrWhiteSpace(classGuid) ? null : classGuid.Trim());
    }

    private static bool IsGenericHardwareLabel(string label)
    {
        foreach (var exact in GenericExactNames)
        {
            if (string.Equals(label, exact, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var prefix in GenericPrefixes)
        {
            if (label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsGenericManufacturer(string manufacturer)
    {
        var m = manufacturer.Trim();
        return m.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
               || m.Contains("(Standard", StringComparison.OrdinalIgnoreCase)
               || m.Equals("Generic", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> ReadStringArray(JsonElement elem, string propName)
    {
        var list = new List<string>();
        if (!elem.TryGetProperty(propName, out var prop))
        {
            return list;
        }

        if (prop.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prop.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        list.Add(s);
                    }
                }
            }
        }
        else if (prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString();
            if (!string.IsNullOrWhiteSpace(s))
            {
                list.Add(s);
            }
        }

        return list;
    }

    private static string? GetString(JsonElement elem, string propName)
    {
        if (!elem.TryGetProperty(propName, out var prop))
        {
            return null;
        }

        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    [GeneratedRegex(@"\s*\(\d{3}\)$")]
    private static partial Regex TrailingOrdinalSuffixRegex();
}
