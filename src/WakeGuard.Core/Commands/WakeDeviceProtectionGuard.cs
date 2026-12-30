using System.Text.RegularExpressions;
using WakeGuard.Core.Services;

namespace WakeGuard.Core.Commands;

/// <summary>
/// Deterministic, hardware-agnostic guard that protects HID input peripherals (keyboards, mice, composite
/// wireless receivers), shared USB host controllers/hubs, and the last remaining wake-armed input/user device
/// from automatic ghost-wake disarming (<c>powercfg /devicedisablewake</c>). Manual user actions in
/// Power &amp; Wake Devices are never blocked by this guard.
/// </summary>
public static partial class WakeDeviceProtectionGuard
{
    public const string ProtectedInputSkipNote =
        "Fast re-sleep was used while automatic wake-disarm was skipped to keep keyboard/mouse wake working. You can still disable wake manually in Power & Wake Devices.";

    public const string LastWakeDeviceFloorSkipNote =
        "Fast re-sleep was used while automatic wake-disarm was skipped so at least one non-network wake device stays armed. You can still disable wake manually in Power & Wake Devices.";

    public const string KeyboardClassGuid = "{4d36e96b-e325-11ce-bfc1-08002be10318}";
    public const string MouseClassGuid = "{4d36e96f-e325-11ce-bfc1-08002be10318}";
    public const string HidClassGuid = "{745a17a0-74d3-11d0-b6fe-00a0c90f57da}";
    public const string UsbClassGuid = "{36fc9e60-c465-11cf-8056-444553540000}";
    public const string NetClassGuid = "{4d36e972-e325-11ce-bfc1-08002be10318}";

    private static readonly string[] HidClassGuids =
    [
        KeyboardClassGuid,
        MouseClassGuid,
        HidClassGuid
    ];

    private static readonly string[] HidDeviceClasses =
    [
        "Keyboard",
        "Mouse",
        "HIDClass"
    ];

    private static readonly string[] HidInputMarkers =
    [
        "Keyboard",
        "Mouse",
        "Mice",
        "HID-compliant",
        "HID Keyboard",
        "HID Mouse",
        "HID Input",
        "USB Input Device",
        "Pointing",
        "Touchpad",
        "Trackpad",
        "Trackball",
        "TrackPoint",
        "Digitizer",
        "Touch Screen",
        "Touchscreen",
        "Stylus",
        "LIGHTSPEED",
        "Unifying",
        "USB Receiver",
        "Wireless Receiver",
        "Nano Receiver"
    ];

    private static readonly string[] UsbControllerOrHubMarkers =
    [
        "eXtensible Host Controller",
        "Extensible Host Controller",
        "USB Root Hub",
        "Generic USB Hub",
        "SuperSpeed USB Hub",
        "USB Hub",
        "USB Host Controller",
        "USB OpenHCD",
        "USB Enhanced Host Controller",
        "USB Universal Host Controller",
        "USB4 Host Router"
    ];

    private static readonly string[] NetworkWakeMarkers =
    [
        "Wi-Fi",
        "WiFi",
        "WLAN",
        "802.11",
        "Network Adapter",
        "Network Controller",
        "WWAN",
        "Mobile Broadband",
        "Wireless LAN"
    ];

    public static bool IsHidInputDevice(
        string? deviceName,
        string? description = null,
        string? pnpInstanceId = null,
        string? deviceClass = null,
        string? classGuid = null)
    {
        if (!string.IsNullOrWhiteSpace(classGuid))
        {
            var g = classGuid.Trim();
            foreach (var hidGuid in HidClassGuids)
            {
                if (string.Equals(g, hidGuid, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(pnpInstanceId))
        {
            var id = pnpInstanceId.Trim();
            if (id.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase)
                || id.Contains(@"\HID\", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith(@"BTHLEDEVICE\", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith(@"ACPI\PNP0303", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith(@"ACPI\PNP0F", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(deviceClass))
        {
            var cls = deviceClass.Trim();
            foreach (var hidClass in HidDeviceClasses)
            {
                if (string.Equals(cls, hidClass, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        var combined = $"{deviceName} {description}".Trim();
        if (string.IsNullOrWhiteSpace(combined))
        {
            return false;
        }

        if (ContainsAnyMarker(combined, HidInputMarkers))
        {
            return true;
        }

        if (HidWordRegex().IsMatch(combined))
        {
            return true;
        }

        // Match Logitech Bolt receivers when PnP metadata is unavailable, without false-matching Thunderbolt.
        if (BoltWordRegex().IsMatch(combined)
            && !combined.Contains("Thunderbolt", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static bool IsSharedUsbControllerOrHub(
        string? deviceName,
        string? description = null,
        string? pnpInstanceId = null,
        string? deviceClass = null,
        string? classGuid = null)
    {
        if (!string.IsNullOrWhiteSpace(classGuid)
            && string.Equals(classGuid.Trim(), UsbClassGuid, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(pnpInstanceId))
        {
            var id = pnpInstanceId.Trim();
            if (id.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith(@"USB4\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(deviceClass)
            && string.Equals(deviceClass.Trim(), "USB", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var combined = $"{deviceName} {description}".Trim();
        if (string.IsNullOrWhiteSpace(combined))
        {
            return false;
        }

        return ContainsAnyMarker(combined, UsbControllerOrHubMarkers)
               || UsbControllerWordRegex().IsMatch(combined);
    }

    public static bool IsProtectedWakeDevice(
        string? deviceName,
        string? description = null,
        string? pnpInstanceId = null,
        string? deviceClass = null,
        string? classGuid = null) =>
        IsHidInputDevice(deviceName, description, pnpInstanceId, deviceClass, classGuid)
        || IsSharedUsbControllerOrHub(deviceName, description, pnpInstanceId, deviceClass, classGuid);

    public static bool IsAutoWakeDisarmProtected(
        string? deviceName,
        string? description = null,
        string? pnpInstanceId = null,
        string? deviceClass = null,
        string? classGuid = null) =>
        IsProtectedWakeDevice(deviceName, description, pnpInstanceId, deviceClass, classGuid);

    public static bool IsNetworkWakeDevice(
        string? deviceName,
        string? description = null,
        string? pnpInstanceId = null,
        string? deviceClass = null,
        string? classGuid = null)
    {
        _ = pnpInstanceId;
        if (!string.IsNullOrWhiteSpace(classGuid)
            && string.Equals(classGuid.Trim(), NetClassGuid, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (WolLockGuard.IsEthernetAdapter(deviceName ?? string.Empty, description))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(deviceClass)
            && string.Equals(deviceClass.Trim(), "Net", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var combined = $"{deviceName} {description}".Trim();
        return !string.IsNullOrWhiteSpace(combined) && ContainsAnyMarker(combined, NetworkWakeMarkers);
    }

    public static bool WouldViolateLastWakeDeviceFloor(
        string targetDevice,
        IReadOnlyCollection<string>? armedDevices,
        IReadOnlyDictionary<string, WakeDeviceHardwareMetadata>? metadataByName = null)
    {
        if (string.IsNullOrWhiteSpace(targetDevice) || armedDevices is null || armedDevices.Count == 0)
        {
            return false;
        }

        var trimmedTarget = targetDevice.Trim();
        var totalHid = 0;
        var remainingHid = 0;
        var totalNonNetwork = 0;
        var remainingNonNetwork = 0;

        foreach (var rawDevice in armedDevices)
        {
            if (string.IsNullOrWhiteSpace(rawDevice))
            {
                continue;
            }

            var dev = rawDevice.Trim();
            WakeDeviceHardwareMetadata? meta = null;
            metadataByName?.TryGetValue(dev, out meta);

            var isTarget = string.Equals(dev, trimmedTarget, StringComparison.OrdinalIgnoreCase);
            var isHid = IsHidInputDevice(dev, meta?.FriendlyHardwareName, meta?.PnpInstanceId, meta?.DeviceClass, meta?.ClassGuid);
            var isUsbHubOrCtrl = IsSharedUsbControllerOrHub(dev, meta?.FriendlyHardwareName, meta?.PnpInstanceId, meta?.DeviceClass, meta?.ClassGuid);
            var isNonNetwork = !IsNetworkWakeDevice(dev, meta?.FriendlyHardwareName, meta?.PnpInstanceId, meta?.DeviceClass, meta?.ClassGuid)
                               && (isHid || !isUsbHubOrCtrl);

            if (isHid)
            {
                totalHid++;
                if (!isTarget)
                {
                    remainingHid++;
                }
            }

            if (isNonNetwork)
            {
                totalNonNetwork++;
                if (!isTarget)
                {
                    remainingNonNetwork++;
                }
            }
        }

        return (totalHid > 0 && remainingHid == 0)
               || (totalNonNetwork > 0 && remainingNonNetwork == 0);
    }

    private static bool ContainsAnyMarker(string value, string[] markers)
    {
        foreach (var marker in markers)
        {
            if (value.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    [GeneratedRegex(@"\bHID\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HidWordRegex();

    [GeneratedRegex(@"\bBolt\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BoltWordRegex();

    [GeneratedRegex(@"\b(xHCI|EHCI|UHCI|OHCI)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsbControllerWordRegex();
}
