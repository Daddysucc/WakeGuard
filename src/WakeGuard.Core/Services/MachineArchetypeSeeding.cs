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

/// <summary>Silently classifies the host PC into a starting <see cref="MachineArchetype"/> from hardware capabilities.</summary>
public static class MachineArchetypeDetector
{
    public static MachineArchetype Detect(HardwareProfileSnapshot hw)
    {
        // Battery + lid / S0ix / internal laptop panel => Modern Standby / mobile laptop profile
        if (hw.HasBattery && (hw.IsModernStandbyS0ix || hw.HasLid || hw.HasInternalPanel))
        {
            return MachineArchetype.ModernStandbyLaptop;
        }

        // Only auto-seed HTPC / Home Server on explicit non-battery server/share signals;
        // uncertain AC-only systems (e.g. HDMI monitors, monitors asleep, or RDP launch with 0 displays) default to Desktop.
        if (hw.HasInboundServerActivityOrShares)
        {
            return MachineArchetype.HtpcHomeServer;
        }

        return MachineArchetype.DesktopGamingWorkstation;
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

        settings.Heuristic ??= new HeuristicConfig();
        baseline.Archetype = resolved;

        switch (resolved)
        {
            case MachineArchetype.DesktopGamingWorkstation:
                settings.Heuristic.Sensitivity = HeuristicSensitivity.Conservative;
                settings.Heuristic.TurnOffDisplaysBeforeSleep = true;
                settings.Heuristic.AllowDisplayOffDuringBackgroundWork = true;
                settings.Heuristic.EnableGameDetection = true;
                settings.Heuristic.UnattendedGameFallbackMinutes = 60;
                settings.Heuristic.EnableLidClosedHotBagGuard = false;
                settings.Heuristic.AdaptiveHibernate = false;
                break;

            case MachineArchetype.ModernStandbyLaptop:
                settings.Heuristic.Sensitivity = HeuristicSensitivity.Balanced;
                settings.Heuristic.LowBatteryForceSleepPercent = 15;
                settings.Heuristic.EnableLidClosedHotBagGuard = true;
                settings.Heuristic.AdaptiveHibernate = true;
                settings.Heuristic.TurnOffDisplaysBeforeSleep = true;
                settings.Heuristic.AllowDisplayOffDuringBackgroundWork = true;
                settings.Heuristic.EnableGameDetection = true;
                settings.Heuristic.UnattendedGameFallbackMinutes = 45;
                break;

            case MachineArchetype.HtpcHomeServer:
                settings.Heuristic.Sensitivity = HeuristicSensitivity.Conservative;
                settings.Heuristic.TurnOffDisplaysBeforeSleep = true;
                settings.Heuristic.AllowDisplayOffDuringBackgroundWork = true;
                settings.Heuristic.RespectActiveRdpSession = true;
                settings.Heuristic.RdpIdleFallbackMinutes = 0;
                settings.Heuristic.StreamIdleFallbackMinutes = 0;
                settings.Heuristic.EndMediaLeftPlaying = true;
                settings.Heuristic.MediaLeftPlayingMinutes = 240;
                settings.Heuristic.EnableLidClosedHotBagGuard = false;
                settings.Heuristic.AdaptiveHibernate = false;
                break;
        }
    }
}
