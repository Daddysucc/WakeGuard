using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Normalizes raw powercfg caller names into canonical keys so each caller
/// has exactly one canonical entity regardless of NT path vs bare exe or
/// driver hardware instance ID changes.
/// </summary>
public sealed class CallerNormalizer
{
    private readonly IDosDevicePathResolver? _pathResolver;

    public CallerNormalizer(IDosDevicePathResolver? pathResolver = null)
    {
        _pathResolver = pathResolver;
    }

    public NormalizedCallerIdentity Normalize(CallerType callerType, string rawCallerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawCallerName);
        var trimmed = rawCallerName.Trim();

        return callerType switch
        {
            CallerType.Process => NormalizeProcess(trimmed),
            CallerType.Service => NormalizeService(trimmed),
            CallerType.Driver => NormalizeDriver(trimmed),
            _ => throw new ArgumentOutOfRangeException(nameof(callerType), callerType, null)
        };
    }

    private NormalizedCallerIdentity NormalizeProcess(string rawCallerName)
    {
        var resolvedPath = _pathResolver?.ResolveNtPath(rawCallerName);
        var lastSep = rawCallerName.LastIndexOfAny(['\\', '/']);
        var bareExe = lastSep >= 0 && lastSep + 1 < rawCallerName.Length
            ? rawCallerName[(lastSep + 1)..]
            : rawCallerName;

        return new NormalizedCallerIdentity(
            CallerType.Process,
            bareExe,
            BuildCanonicalKey(CallerType.Process, bareExe),
            rawCallerName,
            HardwareInstanceId: null,
            ResolvedWin32Path: resolvedPath);
    }

    private static NormalizedCallerIdentity NormalizeService(string rawCallerName)
    {
        return new NormalizedCallerIdentity(
            CallerType.Service,
            rawCallerName,
            BuildCanonicalKey(CallerType.Service, rawCallerName),
            rawCallerName,
            HardwareInstanceId: null,
            ResolvedWin32Path: null);
    }

    private static NormalizedCallerIdentity NormalizeDriver(string rawCallerName)
    {
        var (friendlyName, instanceId) = SplitDriverFriendlyName(rawCallerName);
        return new NormalizedCallerIdentity(
            CallerType.Driver,
            friendlyName,
            BuildCanonicalKey(CallerType.Driver, friendlyName),
            rawCallerName,
            HardwareInstanceId: instanceId,
            ResolvedWin32Path: null);
    }

    /// <summary>
    /// Splits a driver string such as <c>NVIDIA High Definition Audio (HDAUDIO\...)</c>
    /// or <c>Vendor (R) Audio (USB\VID_1234(REV_1))</c> by matching the trailing balanced
    /// parentheses from the right.
    /// </summary>
    public static (string FriendlyName, string? HardwareInstanceId) SplitDriverFriendlyName(string rawDriverName)
    {
        var trimmed = rawDriverName.Trim();
        if (!trimmed.EndsWith(')'))
        {
            return (trimmed, null);
        }

        var depth = 0;
        var openParenIndex = -1;
        for (var i = trimmed.Length - 1; i >= 0; i--)
        {
            var ch = trimmed[i];
            if (ch == ')')
            {
                depth++;
            }
            else if (ch == '(')
            {
                depth--;
                if (depth == 0)
                {
                    openParenIndex = i;
                    break;
                }
            }
        }

        if (openParenIndex <= 0)
        {
            return (trimmed, null);
        }

        var friendly = trimmed[..openParenIndex].Trim();
        var instanceId = trimmed[(openParenIndex + 1)..^1].Trim();
        if (friendly.Length == 0)
        {
            return (trimmed, null);
        }

        return (friendly, instanceId.Length == 0 ? null : instanceId);
    }

    public static string BuildCanonicalKey(CallerType callerType, string canonicalName) =>
        $"{callerType.ToPowerCfgToken()}:{canonicalName.Trim().ToLowerInvariant()}";
}
