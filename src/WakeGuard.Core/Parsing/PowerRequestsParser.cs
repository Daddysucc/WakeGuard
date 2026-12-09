using WakeGuard.Core.Models;

namespace WakeGuard.Core.Parsing;

/// <summary>
/// Parses output from <c>powercfg /requests</c>.
/// </summary>
public sealed class PowerRequestsParser
{
    private readonly PowerCfgLocaleStrings _locale;

    public PowerRequestsParser(PowerCfgLocaleStrings? locale = null)
    {
        _locale = locale ?? PowerCfgLocaleStrings.English;
    }

    public IReadOnlyList<ParsedPowerRequest> Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var results = new List<ParsedPowerRequest>();
        PowerRequestCategory? currentCategory = null;
        CallerType? pendingCallerType = null;
        string? pendingCallerName = null;
        List<string>? pendingReasonLines = null;

        void FlushPending()
        {
            if (currentCategory is { } category && pendingCallerType is { } callerType && pendingCallerName is not null)
            {
                var reason = pendingReasonLines is { Count: > 0 }
                    ? string.Join(Environment.NewLine, pendingReasonLines)
                    : null;
                results.Add(new ParsedPowerRequest(category, callerType, pendingCallerName, reason));
            }

            pendingCallerType = null;
            pendingCallerName = null;
            pendingReasonLines = null;
        }

        var lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);
        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                // Empty line ends a pending entry's reason block cleanly.
                FlushPending();
                continue;
            }

            if (_locale.CategoryHeaders.TryGetValue(trimmed, out var nextCategory))
            {
                FlushPending();
                currentCategory = nextCategory;
                continue;
            }

            if (currentCategory is null)
            {
                continue;
            }

            if (string.Equals(trimmed, _locale.NoneMarker, StringComparison.OrdinalIgnoreCase))
            {
                FlushPending();
                continue;
            }

            if (TryMatchCallerHeader(trimmed, out var callerType, out var callerName))
            {
                FlushPending();
                pendingCallerType = callerType;
                pendingCallerName = callerName;
                pendingReasonLines = [];
                continue;
            }

            if (pendingCallerName is not null)
            {
                pendingReasonLines ??= [];
                pendingReasonLines.Add(trimmed);
            }
        }

        FlushPending();
        return results;
    }

    private bool TryMatchCallerHeader(string trimmedLine, out CallerType callerType, out string callerName)
    {
        foreach (var kvp in _locale.CallerTypePrefixes)
        {
            if (trimmedLine.StartsWith(kvp.Key, StringComparison.OrdinalIgnoreCase))
            {
                var rest = trimmedLine[kvp.Key.Length..];
                if (rest.Length == 0 || char.IsWhiteSpace(rest[0]))
                {
                    callerType = kvp.Value;
                    callerName = rest.Trim();
                    return callerName.Length > 0;
                }
            }
        }

        callerType = default;
        callerName = string.Empty;
        return false;
    }
}
