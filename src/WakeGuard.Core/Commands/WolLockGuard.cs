using WakeGuard.Core.Models;

namespace WakeGuard.Core.Commands;

public sealed class WolLockedException : InvalidOperationException
{
    public WolLockedException(string targetName, string reason)
        : base($"Operation blocked by Wake-on-LAN hard lock on '{targetName}': {reason}")
    {
        TargetName = targetName;
        Reason = reason;
    }

    public string TargetName { get; }
    public string Reason { get; }
}

/// <summary>
/// Generic hardware-agnostic guard that hard-locks Ethernet Wake-on-LAN settings
/// (<c>*WakeOnMagicPacket</c> on any Ethernet adapter and <c>S5WakeOnLan</c>)
/// so WakeGuard can never disable or alter them, while leaving Wi-Fi WoL and Ethernet
/// <c>*WakeOnPattern</c> modifiable.
/// </summary>
public static partial class WolLockGuard
{
    public const string DefaultLockReason =
        "Ethernet Wake-on-LAN (*WakeOnMagicPacket / S5WakeOnLan) is hard-locked and cannot be modified.";

    private static readonly string[] WirelessMarkers =
    [
        "Wi-Fi",
        "WiFi",
        "Wireless",
        "WLAN",
        "802.11",
        "Bluetooth",
        "Mobile Broadband",
        "WWAN"
    ];

    private static readonly string[] VirtualMarkers =
    [
        "Hyper-V",
        "vEthernet",
        "Loopback",
        "TAP-Windows",
        "Wintun",
        "VirtualBox",
        "VMware"
    ];

    private static readonly string[] EthernetMarkers =
    [
        "Ethernet",
        "GbE",
        "Gigabit",
        "10Gbit",
        "2.5G",
        "5GBASE",
        "10GBASE",
        "Local Area Connection",
        "802.3",
        "Fast Ethernet",
        "NetXtreme",
        "I219",
        "I225",
        "I226",
        "RTL8125",
        "RTL8168"
    ];

    public static bool IsEthernetAdapter(
        string adapterName,
        string? interfaceDescription = null,
        string? mediaType = null)
    {
        var combined = $"{adapterName} {interfaceDescription}".Trim();
        if (string.IsNullOrWhiteSpace(combined) && string.IsNullOrWhiteSpace(mediaType))
        {
            return false;
        }

        if (ContainsAnyMarker(mediaType, ["802.11", "Wireless", "Bluetooth", "Tunnel", "Loopback"])
            || ContainsAnyMarker(combined, WirelessMarkers)
            || ContainsAnyMarker(combined, VirtualMarkers))
        {
            return false;
        }

        if (ContainsAnyMarker(mediaType, ["802.3", "Ethernet"]))
        {
            return true;
        }

        return ContainsAnyMarker(combined, EthernetMarkers)
               || LanWordRegex().IsMatch(combined);
    }

    public static bool IsLockedNicProperty(
        string adapterName,
        string registryKeyword,
        string? interfaceDescription = null,
        string? mediaType = null)
    {
        if (string.IsNullOrWhiteSpace(registryKeyword))
        {
            return false;
        }

        var keyword = registryKeyword.Trim();
        if (string.Equals(keyword, "S5WakeOnLan", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(keyword, "*WakeOnMagicPacket", StringComparison.OrdinalIgnoreCase)
            && IsEthernetAdapter(adapterName, interfaceDescription, mediaType))
        {
            return true;
        }

        return false;
    }

    public static void EnsureNotLocked(
        string adapterName,
        string registryKeyword,
        string? interfaceDescription = null,
        string? mediaType = null)
    {
        if (IsLockedNicProperty(adapterName, registryKeyword, interfaceDescription, mediaType))
        {
            throw new WolLockedException($"{adapterName}|{registryKeyword}", DefaultLockReason);
        }
    }

    public static void EnsureNotLocked(ManagedSetting setting)
    {
        ArgumentNullException.ThrowIfNull(setting);

        if (setting.IsLocked)
        {
            throw new WolLockedException(setting.SettingKey, setting.LockReason ?? DefaultLockReason);
        }

        if (setting.Category == ManagedSettingCategory.NicAdvancedProperty)
        {
            var parts = setting.ScopeId.Split('|', 2);
            if (parts.Length == 2 && IsLockedNicProperty(parts[0], parts[1]))
            {
                throw new WolLockedException(setting.SettingKey, setting.LockReason ?? DefaultLockReason);
            }
        }
    }

    private static bool ContainsAnyMarker(string? text, string[] markers)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var marker in markers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\bLAN\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex LanWordRegex();
}
