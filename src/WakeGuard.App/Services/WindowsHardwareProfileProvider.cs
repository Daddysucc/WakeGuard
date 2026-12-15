using Microsoft.Win32;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Probes CPU, GPU, S0ix/S3 standby capabilities, display topology, and inbound server profile
/// silently at startup without blocking WMI calls or UI prompts.
/// </summary>
public sealed class WindowsHardwareProfileProvider : IHardwareProfileProvider
{
    private static readonly string[] MediaOrHomeServerProcesses =
    [
        "plex", "plexmediaserver", "jellyfin", "embyserver", "kodi", "sunshine", "apollo"
    ];

    private readonly ISystemPowerController _powerController;

    public WindowsHardwareProfileProvider(ISystemPowerController powerController)
    {
        _powerController = powerController;
    }

    public HardwareProfileSnapshot Probe()
    {
        var caps = _powerController.GetPowerCapabilities();
        var cpuName = ReadCpuName();
        var (gpuName, hasDiscreteGpu) = ReadGpuInfo();
        var (displayCount, hasExternal, hasInternal, hasTvOrAvr) = WindowsSystemTelemetryProvider.SampleDisplayTopology();
        var hasInboundServer = DetectInboundServerOrMediaHost();

        return new HardwareProfileSnapshot(
            CpuName: cpuName,
            PrimaryGpuName: gpuName,
            HasDiscreteGpu: hasDiscreteGpu,
            HasBattery: caps.HasBattery,
            IsModernStandbyS0ix: caps.IsModernStandbyS0ix,
            SupportsS3: caps.SupportsS3,
            IsHibernateAvailable: caps.IsHibernateAvailable,
            HasLid: caps.HasLid,
            ActiveDisplayCount: displayCount,
            HasExternalMonitor: hasExternal,
            HasInternalPanel: hasInternal,
            HasInboundServerActivityOrShares: hasInboundServer,
            HasTvOrAvrDisplay: hasTvOrAvr);
    }

    internal static (string PrimaryGpuName, bool HasDiscreteGpu) ReadGpuInfo()
    {
        try
        {
            const string classPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using var classKey = Registry.LocalMachine.OpenSubKey(classPath);
            if (classKey is null)
            {
                return ("Unknown GPU", false);
            }

            string? fallbackGpu = null;
            string? discreteGpu = null;

            foreach (var subName in classKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !char.IsDigit(subName[0]))
                {
                    continue;
                }

                using var subKey = classKey.OpenSubKey(subName);
                var desc = subKey?.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(desc))
                {
                    continue;
                }

                if (desc.Contains("Microsoft Basic Display", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("Indirect Display", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
                {
                    fallbackGpu ??= desc.Trim();
                    continue;
                }

                fallbackGpu ??= desc.Trim();
                if (IsDiscreteGpuDescription(desc))
                {
                    discreteGpu ??= desc.Trim();
                }
            }

            if (!string.IsNullOrWhiteSpace(discreteGpu))
            {
                return (discreteGpu, true);
            }

            return (string.IsNullOrWhiteSpace(fallbackGpu) ? "Unknown GPU" : fallbackGpu, false);
        }
        catch
        {
            return ("Unknown GPU", false);
        }
    }

    internal static bool IsDiscreteGpuDescription(string description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return false;
        }

        if (description.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
        {
            return description.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
                || description.Contains("RTX", StringComparison.OrdinalIgnoreCase)
                || description.Contains("GTX", StringComparison.OrdinalIgnoreCase)
                || description.Contains("Quadro", StringComparison.OrdinalIgnoreCase)
                || description.Contains("Titan", StringComparison.OrdinalIgnoreCase);
        }

        if (description.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
        {
            return description.Contains("RX ", StringComparison.OrdinalIgnoreCase)
                || description.Contains("Pro ", StringComparison.OrdinalIgnoreCase)
                || description.Contains("FirePro", StringComparison.OrdinalIgnoreCase)
                || description.Contains("Vega", StringComparison.OrdinalIgnoreCase)
                || description.Contains("XT", StringComparison.OrdinalIgnoreCase);
        }

        return description.Contains("Intel(R) Arc", StringComparison.OrdinalIgnoreCase)
            || description.Contains("Intel Arc", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var raw = key?.GetValue("ProcessorNameString") as string;
            return string.IsNullOrWhiteSpace(raw) ? "Unknown CPU" : raw.Trim();
        }
        catch
        {
            return "Unknown CPU";
        }
    }

    private static bool DetectInboundServerOrMediaHost()
    {
        try
        {
            if (NetworkConnectionOwners.GetInboundServerSession(DateTimeOffset.UtcNow).Active)
            {
                return true;
            }
        }
        catch
        {
            // Ignore transient TCP table read issues
        }

        try
        {
            if (ProcessSnapshot.TryReadCached(DateTimeOffset.UtcNow, out var procs, out _))
            {
                foreach (var p in procs.Values)
                {
                    if (string.IsNullOrWhiteSpace(p.Name))
                    {
                        continue;
                    }
                    foreach (var target in MediaOrHomeServerProcesses)
                    {
                        if (p.Name.Contains(target, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore snapshot failures
        }

        return false;
    }
}
