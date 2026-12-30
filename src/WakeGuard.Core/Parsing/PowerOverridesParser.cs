using WakeGuard.Core.Models;

namespace WakeGuard.Core.Parsing;

/// <summary>
/// Parses output from <c>powercfg /requestsoverride</c>.
/// </summary>
public sealed class PowerOverridesParser
{
    private readonly PowerCfgLocaleStrings _locale;

    public PowerOverridesParser(PowerCfgLocaleStrings? locale = null)
    {
        _locale = locale ?? PowerCfgLocaleStrings.English;
    }

    public IReadOnlyList<ParsedPowerOverride> Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var results = new List<ParsedPowerOverride>();
        CallerType? currentGroup = null;

        var lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);
        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (_locale.CallerTypePrefixes.TryGetValue(trimmed, out var nextGroup))
            {
                currentGroup = nextGroup;
                continue;
            }

            if (currentGroup is not { } group)
            {
                continue;
            }

            if (TryParseEntryLine(trimmed, out var callerName, out var flags))
            {
                results.Add(new ParsedPowerOverride(group, callerName, flags));
            }
        }

        return results;
    }

    /// <summary>
    /// Returns true if the output contains a bracketed section header (e.g. an unmapped localized tag)
    /// that is not recognized by the active locale table.
    /// </summary>
    public bool HasUnrecognizedHeader(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        foreach (var rawLine in output.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length >= 3 && trimmed[0] == '[' && trimmed[^1] == ']'
                && !_locale.CallerTypePrefixes.ContainsKey(trimmed))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Peels known request-type tokens from the right end of the line so caller names
    /// containing spaces, ampersands, and nested parentheses remain intact.
    /// </summary>
    private bool TryParseEntryLine(string line, out string callerName, out PowerRequestTypeFlags flags)
    {
        var end = line.Length;
        flags = PowerRequestTypeFlags.None;
        var parsedAnyToken = false;

        while (end > 0)
        {
            // Skip trailing whitespace
            while (end > 0 && char.IsWhiteSpace(line[end - 1]))
            {
                end--;
            }

            if (end == 0)
            {
                break;
            }

            var tokenStart = end;
            while (tokenStart > 0 && !char.IsWhiteSpace(line[tokenStart - 1]))
            {
                tokenStart--;
            }

            var token = line[tokenStart..end];
            if (_locale.RequestTypeTokens.TryGetValue(token, out var tokenFlag) && tokenStart > 0)
            {
                flags |= tokenFlag;
                parsedAnyToken = true;
                end = tokenStart;
            }
            else
            {
                break;
            }
        }

        callerName = line[..end].Trim();
        return parsedAnyToken && callerName.Length > 0;
    }
}
