using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using WakeGuard.Core.Commands;

namespace WakeGuard.Core.Interop;

public interface IPowerPlanNameResolver
{
    string? ResolvePlanName(Guid schemeGuid);
}

/// <summary>
/// Resolves Windows power plan GUIDs (including custom third-party power schemes)
/// via <c>PowrProf.dll</c> with a cached <c>powercfg /l</c> fallback.
/// </summary>
public sealed partial class PowerPlanNameResolver : IPowerPlanNameResolver
{
    private readonly IProcessRunner _runner;
    private readonly ConcurrentDictionary<Guid, string> _cache = new();
    private bool _powerCfgListLoaded;

    public PowerPlanNameResolver(IProcessRunner runner)
    {
        _runner = runner;
        foreach (var (_, name, guid) in PowerBroadcastConstants.StandardWindowsPlans)
        {
            _cache.TryAdd(guid, name);
        }
    }

    public string? ResolvePlanName(Guid schemeGuid)
    {
        if (schemeGuid == Guid.Empty)
        {
            return null;
        }

        if (_cache.TryGetValue(schemeGuid, out var cached))
        {
            return cached;
        }

        // Try live PowrProf.dll lookup first
        var win32Name = Win32PowerSchemeReader.TryReadFriendlyName(schemeGuid);
        if (!string.IsNullOrWhiteSpace(win32Name))
        {
            _cache[schemeGuid] = win32Name;
            return win32Name;
        }

        // Fallback once to powercfg /l
        if (!_powerCfgListLoaded)
        {
            _powerCfgListLoaded = true;
            try
            {
                var res = _runner.RunAsync(new ProcessCommand("powercfg", ["/l"]))
                    .ConfigureAwait(false).GetAwaiter().GetResult();
                if (res.IsSuccess)
                {
                    foreach (var kvp in ParsePowerCfgListOutput(res.StandardOutput))
                    {
                        _cache[kvp.Key] = kvp.Value;
                    }
                }
            }
            catch
            {
                // Ignore fallback failure
            }
        }

        return _cache.TryGetValue(schemeGuid, out var resolved) ? resolved : null;
    }

    public static IReadOnlyDictionary<Guid, string> ParsePowerCfgListOutput(string? stdout)
    {
        var map = new Dictionary<Guid, string>();
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return map;
        }

        foreach (var line in stdout.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = PowerCfgListLineRegex().Match(line);
            if (match.Success && Guid.TryParse(match.Groups["guid"].Value, out var guid))
            {
                var name = match.Groups["name"].Value.Trim();
                if (name.Length > 0)
                {
                    map[guid] = name;
                }
            }
        }

        return map;
    }

    [GeneratedRegex(@"Power Scheme GUID:\s*(?<guid>[0-9a-fA-F\-]{36})\s+\((?<name>[^)]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex PowerCfgListLineRegex();
}
