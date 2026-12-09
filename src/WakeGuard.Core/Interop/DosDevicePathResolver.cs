using System.Runtime.InteropServices;

namespace WakeGuard.Core.Interop;

public interface IDosDevicePathResolver
{
    string? ResolveNtPath(string ntPath);
}

/// <summary>
/// Resolves NT kernel device paths (e.g. <c>\Device\HarddiskVolume3\...</c>) to Win32 drive paths
/// using <c>QueryDosDeviceW</c> in <c>kernel32.dll</c>.
/// </summary>
public sealed partial class Win32DosDevicePathResolver : IDosDevicePathResolver
{
    public string? ResolveNtPath(string ntPath)
    {
        if (string.IsNullOrWhiteSpace(ntPath))
        {
            return null;
        }

        if (Path.IsPathRooted(ntPath) && ntPath.Length >= 2 && ntPath[1] == ':')
        {
            return ntPath;
        }

        var map = BuildDriveToDeviceMap();
        return TranslateNtPath(ntPath, map);
    }

    public static string? TranslateNtPath(string ntPath, IReadOnlyDictionary<string, string> driveToNtDeviceMap)
    {
        if (string.IsNullOrWhiteSpace(ntPath))
        {
            return null;
        }

        var trimmed = ntPath.Trim();
        if (trimmed.Length >= 2 && trimmed[1] == ':')
        {
            return trimmed;
        }

        string? bestDrive = null;
        var bestPrefixLen = -1;

        foreach (var (drive, devicePrefixRaw) in driveToNtDeviceMap)
        {
            var devicePrefix = devicePrefixRaw.TrimEnd('\\');
            if (devicePrefix.Length == 0)
            {
                continue;
            }

            if (trimmed.StartsWith(devicePrefix, StringComparison.OrdinalIgnoreCase)
                && (trimmed.Length == devicePrefix.Length || trimmed[devicePrefix.Length] == '\\')
                && devicePrefix.Length > bestPrefixLen)
            {
                bestDrive = drive.TrimEnd('\\');
                bestPrefixLen = devicePrefix.Length;
            }
        }

        if (bestDrive is null)
        {
            return null;
        }

        var remainder = trimmed[bestPrefixLen..];
        return remainder.Length == 0 ? bestDrive + "\\" : bestDrive + remainder;
    }

    private static Dictionary<string, string> BuildDriveToDeviceMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new char[1024];

        for (var c = 'A'; c <= 'Z'; c++)
        {
            var drive = $"{c}:";
            var count = QueryDosDeviceW(drive, buffer, (uint)buffer.Length);
            if (count == 0)
            {
                continue;
            }

            var nullIndex = Array.IndexOf(buffer, '\0', 0, (int)Math.Min(count, buffer.Length));
            var targetLen = nullIndex >= 0 ? nullIndex : (int)count;
            if (targetLen > 0)
            {
                map[drive] = new string(buffer, 0, targetLen);
            }
        }

        return map;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint QueryDosDeviceW(
        string lpDeviceName,
        [Out] char[] lpTargetPath,
        uint ucchMax);
}
