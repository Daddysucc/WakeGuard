using System.Text.RegularExpressions;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>What owns a power request: the executable's name (without extension) and, for services, the service.</summary>
public sealed record RequestOwner(string? ImageName, string? ServiceName);

/// <summary>
/// Works out which process owns a <c>powercfg /requests</c> caller, so its own CPU and I/O can be measured.
/// <c>[PROCESS]</c> callers are an executable path (<c>\Device\HarddiskVolume3\...\app.exe</c>); <c>[SERVICE]</c>
/// callers are the host executable followed by the service name in parentheses; <c>[DRIVER]</c> callers have no
/// process of their own.
/// </summary>
public static partial class RequestOwnerResolver
{
    public static RequestOwner? Resolve(CallerType callerType, string? rawCallerName)
    {
        if (string.IsNullOrWhiteSpace(rawCallerName))
        {
            return null;
        }

        var raw = rawCallerName.Trim();
        switch (callerType)
        {
            case CallerType.Process:
            {
                var image = GetImageName(raw);
                return image is null ? null : new RequestOwner(image, null);
            }

            case CallerType.Service:
            {
                var match = TrailingParenthesized().Match(raw);
                var service = match.Success ? match.Groups["name"].Value.Trim() : null;
                var pathPart = match.Success ? raw[..match.Index].Trim() : raw;
                var image = GetImageName(pathPart);
                if (string.IsNullOrWhiteSpace(service))
                {
                    // Bare service name (no path, no parentheses)
                    service = pathPart.Contains('\\') ? null : pathPart;
                    image = pathPart.Contains('\\') ? image : null;
                }

                return service is null && image is null ? null : new RequestOwner(image, service);
            }

            default:
                return null;
        }
    }

    private static string? GetImageName(string path)
    {
        var lastSep = path.LastIndexOfAny(['\\', '/']);
        var file = lastSep >= 0 ? path[(lastSep + 1)..] : path;
        if (!file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var name = file[..^4].Trim();
        return name.Length == 0 ? null : name;
    }

    [GeneratedRegex(@"\((?<name>[^()]+)\)\s*$")]
    private static partial Regex TrailingParenthesized();
}
