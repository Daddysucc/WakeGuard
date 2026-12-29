using System.Security.Cryptography;
using System.Text;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Produces a lightweight deterministic hash of CPU, primary GPU, sleep capability (S0ix vs. S3), and battery
/// presence so hardware or sleep-mode changes can soften baseline maturity without wiping user App Care or undo history.
/// </summary>
public static class HardwareCapabilityHasher
{
    public static string ComputeHash(HardwareProfileSnapshot hw) =>
        ComputeHash(hw.CpuName, hw.PrimaryGpuName, hw.IsModernStandbyS0ix, hw.HasBattery);

    public static string ComputeHash(
        string? cpuName,
        string? primaryGpuName,
        bool isModernStandbyS0ix,
        bool hasBattery)
    {
        var cpu = NormalizeToken(cpuName);
        var gpu = NormalizeToken(primaryGpuName);
        var sleep = isModernStandbyS0ix ? "s0ix" : "s3";
        var bat = hasBattery ? "1" : "0";
        var canonical = $"v1|cpu={cpu}|gpu={gpu}|sleep={sleep}|battery={bat}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string NormalizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "unknown";
        }
        var trimmed = raw.Trim().ToLowerInvariant();
        var sb = new StringBuilder(trimmed.Length);
        var prevSpace = false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
        return sb.ToString();
    }
}

/// <summary>
/// Classifies graphics adapters strictly from DXGI/WDDM/D3D12 architectural properties rather than
/// vendor or marketing names, so future GPUs are classified accurately without app updates.
/// </summary>
public static class GpuArchitectureClassifier
{
    public const uint DxgiAdapterFlagSoftware = 0x2u;
    public const uint MicrosoftSoftwareVendorId = 0x1414u;
    public const ulong DedicatedVramFallbackThresholdBytes = 1UL << 30; // 1 GiB

    public static bool IsSoftwareOrVirtualAdapter(GpuAdapterFacts adapter) =>
        (adapter.Flags & DxgiAdapterFlagSoftware) != 0
        || adapter.VendorId == MicrosoftSoftwareVendorId
        || adapter.WddmSoftwareDevice == true
        || adapter.WddmIndirectDisplayDevice == true;

    public static bool IsDiscreteAdapter(GpuAdapterFacts adapter)
    {
        if (IsSoftwareOrVirtualAdapter(adapter))
        {
            return false;
        }

        if (adapter.WddmHybridDiscrete == true)
        {
            return true;
        }

        if (adapter.WddmHybridIntegrated == true)
        {
            return false;
        }

        if (adapter.D3d12Uma.HasValue)
        {
            return !adapter.D3d12Uma.Value;
        }

        return adapter.DedicatedVideoMemoryBytes >= DedicatedVramFallbackThresholdBytes;
    }

    public static bool HasDiscreteGpu(IEnumerable<GpuAdapterFacts>? adapters) =>
        adapters?.Any(IsDiscreteAdapter) == true;

    public static string SelectPrimaryGpuName(IEnumerable<GpuAdapterFacts>? adapters, string? fallbackName = null)
    {
        if (adapters is not null)
        {
            string? firstHardwareName = null;
            foreach (var adapter in adapters)
            {
                if (IsSoftwareOrVirtualAdapter(adapter))
                {
                    continue;
                }

                var trimmed = adapter.Description?.Trim();
                if (string.IsNullOrWhiteSpace(trimmed))
                {
                    continue;
                }

                if (IsDiscreteAdapter(adapter))
                {
                    return trimmed;
                }

                firstHardwareName ??= trimmed;
            }

            if (!string.IsNullOrWhiteSpace(firstHardwareName))
            {
                return firstHardwareName;
            }
        }

        return string.IsNullOrWhiteSpace(fallbackName) ? "Unknown GPU" : fallbackName.Trim();
    }
}

/// <summary>Silently classifies the host PC into a starting <see cref="MachineArchetype"/> from hardware capabilities.</summary>
public static class MachineArchetypeDetector
{
    private static readonly HashSet<int> MobileChassisTypes = [8, 9, 10, 11, 14, 30, 31, 32];
    private static readonly HashSet<int> DesktopChassisTypes = [3, 4, 5, 6, 7, 13, 15, 16, 24, 35, 36];
    private static readonly HashSet<int> ServerChassisTypes = [17, 23, 25, 28, 29];

    private static readonly HashSet<string> DedicatedMediaServerProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "plexmediaserver",
        "plex media server",
        "jellyfin",
        "embyserver",
        "kodi"
    };

    public static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var trimmed = name.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4].Trim();
        }

        return trimmed;
    }

    public static bool IsDedicatedMediaServerProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized.Length > 0 && DedicatedMediaServerProcessNames.Contains(normalized);
    }

    public static bool IsDedicatedMediaPort(int localPort) => localPort is 32400 or 8096 or 8920;

    public static bool IsSmbPort(int localPort) => localPort == 445;

    public static bool HasDedicatedMediaServerActivity(
        IEnumerable<string>? runningProcessNames,
        IEnumerable<int>? activeInboundLocalPorts = null)
    {
        if (activeInboundLocalPorts is not null && activeInboundLocalPorts.Any(IsDedicatedMediaPort))
        {
            return true;
        }

        return runningProcessNames is not null && runningProcessNames.Any(IsDedicatedMediaServerProcess);
    }

    public static MachineArchetype Detect(HardwareProfileSnapshot hw)
    {
        // 1. Portable / Laptop (guarded against desktop USB UPS false positives)
        if (IsPortableOrLaptop(hw))
        {
            return MachineArchetype.ModernStandbyLaptop;
        }

        // 2. Server OS, Server/Appliance ACPI platform role, or Server chassis
        if (hw.OsProductType is > 1
            || hw.PlatformRole is AcpiPlatformRole.EnterpriseServer
                or AcpiPlatformRole.SohoServer
                or AcpiPlatformRole.PerformanceServer
                or AcpiPlatformRole.AppliancePc
            || HasAnyChassis(hw.ChassisTypes, ServerChassisTypes))
        {
            return MachineArchetype.HtpcHomeServer;
        }

        // 3. Desktop / Workstation with a discrete GPU stays Desktop even if launched with monitors asleep or over RDP
        if (hw.HasDiscreteGpu)
        {
            return MachineArchetype.DesktopGamingWorkstation;
        }

        // 4. Headless non-discrete-GPU desktop (no active physical display attached)
        if (!hw.HasActiveDisplay)
        {
            return MachineArchetype.HtpcHomeServer;
        }

        // 5. Non-discrete-GPU desktop / mini-PC running a dedicated media server
        if (hw.HasInboundServerActivityOrShares)
        {
            return MachineArchetype.HtpcHomeServer;
        }

        // 6. All other desktops
        return MachineArchetype.DesktopGamingWorkstation;
    }

    private static bool IsPortableOrLaptop(HardwareProfileSnapshot hw)
    {
        if (hw.PlatformRole is AcpiPlatformRole.Mobile or AcpiPlatformRole.Slate
            || HasAnyChassis(hw.ChassisTypes, MobileChassisTypes)
            || hw.PcSystemType is 2 or 8)
        {
            return true;
        }

        if (hw.PlatformRole is AcpiPlatformRole.Desktop
                or AcpiPlatformRole.Workstation
                or AcpiPlatformRole.EnterpriseServer
                or AcpiPlatformRole.SohoServer
                or AcpiPlatformRole.AppliancePc
                or AcpiPlatformRole.PerformanceServer
            || HasAnyChassis(hw.ChassisTypes, DesktopChassisTypes)
            || HasAnyChassis(hw.ChassisTypes, ServerChassisTypes)
            || hw.PcSystemType is 1 or 3 or 4 or 5 or 6 or 7)
        {
            return false;
        }

        return hw.HasBattery;
    }

    private static bool HasAnyChassis(IReadOnlyList<int>? chassisTypes, HashSet<int> targets)
    {
        if (chassisTypes is null || chassisTypes.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < chassisTypes.Count; i++)
        {
            if (targets.Contains(chassisTypes[i]))
            {
                return true;
            }
        }

        return false;
    }

    public static string FormatLabel(MachineArchetype archetype) => archetype switch
    {
        MachineArchetype.DesktopGamingWorkstation => "Desktop / Gaming Workstation",
        MachineArchetype.ModernStandbyLaptop => "Modern Standby Laptop",
        MachineArchetype.HtpcHomeServer => "HTPC / Home Server",
        _ => "Auto (Use Detected)"
    };
}

/// <summary>
/// Seeds sane archetype-specific defaults on first launch (never triggering onboarding wizards or popups)
/// and applies quiet Settings overrides without wiping learned history.
/// </summary>
public static class MachineArchetypeSeeder
{
    public static void ApplyDefaults(
        SleepControlSettings settings,
        HeuristicBaselineState baseline,
        MachineArchetype archetype)
    {
        var resolved = archetype == MachineArchetype.Auto
            ? (settings.DetectedArchetype != MachineArchetype.Auto
                ? settings.DetectedArchetype
                : MachineArchetype.DesktopGamingWorkstation)
            : archetype;

        settings.PresenceAndMedia ??= new PresenceAndMediaPolicy();
        settings.Heuristic ??= new HeuristicConfig();
        baseline.Archetype = resolved;

        switch (resolved)
        {
            case MachineArchetype.DesktopGamingWorkstation:
                settings.Heuristic.Sensitivity = HeuristicSensitivity.Conservative;
                settings.Heuristic.TurnOffDisplaysBeforeSleep = true;
                settings.Heuristic.AllowDisplayOffDuringBackgroundWork = true;
                settings.PresenceAndMedia.EnableGameDetection = true;
                settings.PresenceAndMedia.UnattendedGameFallbackMinutes = 60;
                settings.Heuristic.EnableLidClosedHotBagGuard = false;
                settings.Heuristic.AdaptiveHibernate = false;
                settings.Heuristic.AdaptiveHibernateOnAc = false;
                break;

            case MachineArchetype.ModernStandbyLaptop:
                settings.Heuristic.Sensitivity = HeuristicSensitivity.Balanced;
                settings.Heuristic.LowBatteryForceSleepPercent = 15;
                settings.Heuristic.EnableLidClosedHotBagGuard = true;
                settings.Heuristic.AdaptiveHibernate = true;
                settings.Heuristic.AdaptiveHibernateOnAc = false;
                settings.Heuristic.TurnOffDisplaysBeforeSleep = true;
                settings.Heuristic.AllowDisplayOffDuringBackgroundWork = true;
                settings.PresenceAndMedia.EnableGameDetection = true;
                settings.PresenceAndMedia.UnattendedGameFallbackMinutes = 45;
                break;

            case MachineArchetype.HtpcHomeServer:
                settings.Heuristic.Sensitivity = HeuristicSensitivity.Conservative;
                settings.Heuristic.TurnOffDisplaysBeforeSleep = true;
                settings.Heuristic.AllowDisplayOffDuringBackgroundWork = true;
                settings.PresenceAndMedia.RespectActiveRdpSession = true;
                settings.PresenceAndMedia.RdpIdleFallbackMinutes = 0;
                settings.PresenceAndMedia.StreamIdleFallbackMinutes = 0;
                settings.Heuristic.EndMediaLeftPlaying = true;
                settings.Heuristic.MediaLeftPlayingMinutes = 240;
                settings.Heuristic.EnableLidClosedHotBagGuard = false;
                settings.Heuristic.AdaptiveHibernate = false;
                settings.Heuristic.AdaptiveHibernateOnAc = false;
                break;
        }

        settings.ClampPresenceAndMedia();
        settings.SyncSharedPolicyToModes();
    }
}
