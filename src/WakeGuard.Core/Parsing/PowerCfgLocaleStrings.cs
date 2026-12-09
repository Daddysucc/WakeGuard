using WakeGuard.Core.Models;

namespace WakeGuard.Core.Parsing;

/// <summary>
/// Isolates localized powercfg output headers and tokens so additional languages
/// can be supported without modifying parser logic.
/// </summary>
public sealed class PowerCfgLocaleStrings
{
    public static PowerCfgLocaleStrings English { get; } = new(
        noneMarker: "None.",
        categoryHeaders: new Dictionary<string, PowerRequestCategory>(StringComparer.OrdinalIgnoreCase)
        {
            ["DISPLAY:"] = PowerRequestCategory.Display,
            ["SYSTEM:"] = PowerRequestCategory.System,
            ["AWAYMODE:"] = PowerRequestCategory.AwayMode,
            ["EXECUTION:"] = PowerRequestCategory.Execution,
            ["PERFBOOST:"] = PowerRequestCategory.PerfBoost,
            ["ACTIVELOCKSCREEN:"] = PowerRequestCategory.ActiveLockScreen
        },
        callerTypePrefixes: new Dictionary<string, CallerType>(StringComparer.OrdinalIgnoreCase)
        {
            ["[PROCESS]"] = CallerType.Process,
            ["[SERVICE]"] = CallerType.Service,
            ["[DRIVER]"] = CallerType.Driver
        },
        requestTypeTokens: new Dictionary<string, PowerRequestTypeFlags>(StringComparer.OrdinalIgnoreCase)
        {
            ["DISPLAY"] = PowerRequestTypeFlags.Display,
            ["SYSTEM"] = PowerRequestTypeFlags.System,
            ["AWAYMODE"] = PowerRequestTypeFlags.AwayMode,
            ["EXECUTION"] = PowerRequestTypeFlags.Execution,
            ["PERFBOOST"] = PowerRequestTypeFlags.PerfBoost,
            ["ACTIVELOCKSCREEN"] = PowerRequestTypeFlags.ActiveLockScreen
        });

    public PowerCfgLocaleStrings(
        string noneMarker,
        IReadOnlyDictionary<string, PowerRequestCategory> categoryHeaders,
        IReadOnlyDictionary<string, CallerType> callerTypePrefixes,
        IReadOnlyDictionary<string, PowerRequestTypeFlags> requestTypeTokens)
    {
        NoneMarker = noneMarker;
        CategoryHeaders = categoryHeaders;
        CallerTypePrefixes = callerTypePrefixes;
        RequestTypeTokens = requestTypeTokens;
    }

    public string NoneMarker { get; }
    public IReadOnlyDictionary<string, PowerRequestCategory> CategoryHeaders { get; }
    public IReadOnlyDictionary<string, CallerType> CallerTypePrefixes { get; }
    public IReadOnlyDictionary<string, PowerRequestTypeFlags> RequestTypeTokens { get; }
}
