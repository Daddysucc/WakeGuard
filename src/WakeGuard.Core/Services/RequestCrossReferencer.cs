using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Cross-references active <c>powercfg /requests</c> items against active
/// <c>powercfg /requestsoverride</c> entries to classify each active request as
/// <see cref="RequestClassification.Blocking"/> or <see cref="RequestClassification.Ignored"/>.
/// </summary>
public sealed class RequestCrossReferencer
{
    private readonly CallerNormalizer _normalizer;

    public RequestCrossReferencer(CallerNormalizer normalizer)
    {
        _normalizer = normalizer;
    }

    public IReadOnlyList<EvaluatedPowerRequest> Evaluate(
        IReadOnlyList<ParsedPowerRequest> activeRequests,
        IReadOnlyList<ParsedPowerOverride> activeOverrides)
    {
        if (activeRequests.Count == 0)
        {
            return [];
        }

        var processOverrides = new Dictionary<string, PowerRequestTypeFlags>(StringComparer.OrdinalIgnoreCase);
        var serviceOverrides = new Dictionary<string, PowerRequestTypeFlags>(StringComparer.OrdinalIgnoreCase);
        var driverOverrides = new Dictionary<string, PowerRequestTypeFlags>(StringComparer.OrdinalIgnoreCase);

        foreach (var ov in activeOverrides)
        {
            switch (ov.CallerType)
            {
                case CallerType.Process:
                {
                    var norm = _normalizer.Normalize(CallerType.Process, ov.RawCallerName);
                    MergeFlags(processOverrides, norm.CanonicalName, ov.RequestTypes);
                    MergeFlags(processOverrides, ov.RawCallerName.Trim(), ov.RequestTypes);
                    break;
                }
                case CallerType.Service:
                {
                    MergeFlags(serviceOverrides, ov.RawCallerName.Trim(), ov.RequestTypes);
                    break;
                }
                case CallerType.Driver:
                {
                    // Drivers MUST match exact full raw string (including hardware instance ID)
                    // so a new hardware ID is still detected as Blocking.
                    MergeFlags(driverOverrides, ov.RawCallerName.Trim(), ov.RequestTypes);
                    break;
                }
            }
        }

        var results = new List<EvaluatedPowerRequest>(activeRequests.Count);
        foreach (var req in activeRequests)
        {
            var identity = _normalizer.Normalize(req.CallerType, req.RawCallerName);
            var matchedFlags = req.CallerType switch
            {
                CallerType.Process => LookupFlags(processOverrides, identity.CanonicalName, identity.RawCallerName),
                CallerType.Service => LookupFlags(serviceOverrides, identity.CanonicalName),
                CallerType.Driver => LookupFlags(driverOverrides, identity.RawCallerName),
                _ => PowerRequestTypeFlags.None
            };

            var reqFlag = PowerRequestTypeHelper.ToFlag(req.Category);
            var isOverridable = PowerRequestTypeHelper.IsOverridable(req.Category);
            var isIgnored = isOverridable && (matchedFlags & reqFlag) == reqFlag;

            results.Add(new EvaluatedPowerRequest(
                req,
                identity,
                isIgnored ? RequestClassification.Ignored : RequestClassification.Blocking,
                matchedFlags));
        }

        return results;
    }

    private static void MergeFlags(
        Dictionary<string, PowerRequestTypeFlags> map,
        string key,
        PowerRequestTypeFlags flags)
    {
        if (map.TryGetValue(key, out var existing))
        {
            map[key] = existing | flags;
        }
        else
        {
            map[key] = flags;
        }
    }

    private static PowerRequestTypeFlags LookupFlags(
        Dictionary<string, PowerRequestTypeFlags> map,
        params string[] keys)
    {
        var combined = PowerRequestTypeFlags.None;
        foreach (var key in keys)
        {
            if (!string.IsNullOrWhiteSpace(key) && map.TryGetValue(key.Trim(), out var flags))
            {
                combined |= flags;
            }
        }
        return combined;
    }
}
