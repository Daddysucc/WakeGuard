using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Strictly read-only Windows webcam usage detector using the Windows CapabilityAccessManager
/// ConsentStore in HKCU (checks <c>LastUsedTimeStart &gt; 0</c> and <c>LastUsedTimeStop == 0</c>,
/// bounded to the current OS boot and active processes for non-packaged apps)
/// without touching camera hardware or triggering the webcam indicator LED.
/// </summary>
public sealed class WindowsWebcamUsageProvider : IWebcamUsageProvider
{
    private const string WebcamConsentSubKey = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";

    public IReadOnlyList<string> GetActiveWebcamApps()
    {
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bootFileTimeUtc = DateTime.UtcNow.AddMilliseconds(-Environment.TickCount64).AddMinutes(-1).ToFileTimeUtc();
        HashSet<string>? runningProcesses = null;
        bool IsRunning(string processName)
        {
            runningProcesses ??= SnapshotRunningProcesses();
            return runningProcesses.Contains(processName);
        }

        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(WebcamConsentSubKey, writable: false);
            if (root is null)
            {
                return [];
            }

            ScanSubKeys(root, isNonPackaged: false, bootFileTimeUtc, IsRunning, active);

            using var nonPackaged = root.OpenSubKey("NonPackaged", writable: false);
            if (nonPackaged is not null)
            {
                ScanSubKeys(nonPackaged, isNonPackaged: true, bootFileTimeUtc, IsRunning, active);
            }
        }
        catch
        {
            // Keep telemetry resilient if registry store is restricted
        }

        return active.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool IsActiveWebcamEntry(
        long startFileTimeUtc,
        long stopFileTimeUtc,
        long bootFileTimeUtc,
        bool isNonPackaged,
        string? processName,
        Func<string, bool> isProcessRunning)
    {
        if (startFileTimeUtc <= 0 || stopFileTimeUtc != 0)
        {
            return false;
        }

        // Ignore orphaned pre-boot ConsentStore rows (e.g. from OS crash/power loss)
        if (startFileTimeUtc < bootFileTimeUtc)
        {
            return false;
        }

        // Non-packaged desktop apps that crash/kill often leave LastUsedTimeStop == 0 indefinitely
        if (isNonPackaged && !string.IsNullOrWhiteSpace(processName) && !isProcessRunning(processName))
        {
            return false;
        }

        return true;
    }

    private static void ScanSubKeys(
        RegistryKey parent,
        bool isNonPackaged,
        long bootFileTimeUtc,
        Func<string, bool> isProcessRunning,
        HashSet<string> active)
    {
        foreach (var name in parent.GetSubKeyNames())
        {
            if (!isNonPackaged && string.Equals(name, "NonPackaged", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                using var appKey = parent.OpenSubKey(name, writable: false);
                if (appKey is null)
                {
                    continue;
                }

                var start = ReadInt64(appKey, "LastUsedTimeStart");
                var stop = ReadInt64(appKey, "LastUsedTimeStop");
                var label = FormatAppLabel(name, isNonPackaged);
                if (IsActiveWebcamEntry(start, stop, bootFileTimeUtc, isNonPackaged, label, isProcessRunning)
                    && !string.IsNullOrWhiteSpace(label))
                {
                    active.Add(label);
                }
            }
            catch
            {
                // Ignore transient or permission-restricted subkey
            }
        }
    }

    private static HashSet<string> SnapshotRunningProcesses()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                using (proc)
                {
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(proc.ProcessName))
                        {
                            names.Add(proc.ProcessName);
                        }
                    }
                    catch
                    {
                        // Ignore inaccessible exited process
                    }
                }
            }
        }
        catch
        {
            // Ignore enumeration failure
        }

        return names;
    }

    private static long ReadInt64(RegistryKey key, string valueName)
    {
        var raw = key.GetValue(valueName);
        return raw switch
        {
            long l => l,
            int i => i,
            ulong ul when ul <= long.MaxValue => (long)ul,
            _ => 0L
        };
    }

    private static string FormatAppLabel(string subKeyName, bool isNonPackaged)
    {
        if (isNonPackaged)
        {
            var normalized = subKeyName.Replace('#', Path.DirectorySeparatorChar);
            var fileName = Path.GetFileNameWithoutExtension(normalized);
            return string.IsNullOrWhiteSpace(fileName) ? subKeyName : fileName.Trim();
        }

        // Packaged UWP/Store app IDs typically look like "Microsoft.WindowsCamera_8wekyb3d8bbwe"
        var underscoreIdx = subKeyName.IndexOf('_');
        var rawName = underscoreIdx > 0 ? subKeyName[..underscoreIdx] : subKeyName;
        var lastDot = rawName.LastIndexOf('.');
        return lastDot > 0 && lastDot + 1 < rawName.Length
            ? rawName[(lastDot + 1)..]
            : rawName;
    }
}
