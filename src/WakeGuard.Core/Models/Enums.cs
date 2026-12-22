namespace WakeGuard.Core.Models;

public enum PowerRequestCategory
{
    Display = 0,
    System = 1,
    AwayMode = 2,
    Execution = 3,
    PerfBoost = 4,
    ActiveLockScreen = 5
}

[Flags]
public enum PowerRequestTypeFlags
{
    None = 0,
    Display = 1 << 0,
    System = 1 << 1,
    AwayMode = 1 << 2,
    Execution = 1 << 3,
    PerfBoost = 1 << 4,
    ActiveLockScreen = 1 << 5
}

public static class PowerRequestTypeHelper
{
    public const PowerRequestTypeFlags OverridableMask =
        PowerRequestTypeFlags.Display
        | PowerRequestTypeFlags.System
        | PowerRequestTypeFlags.AwayMode
        | PowerRequestTypeFlags.Execution;

    public const PowerRequestTypeFlags SleepBlockingMask =
        PowerRequestTypeFlags.Display
        | PowerRequestTypeFlags.System
        | PowerRequestTypeFlags.AwayMode
        | PowerRequestTypeFlags.Execution;

    public const PowerRequestTypeFlags DisplayBlockingMask =
        PowerRequestTypeFlags.Display;

    private static readonly (PowerRequestTypeFlags Flag, string Token)[] OrderedTokens =
    [
        (PowerRequestTypeFlags.Display, "DISPLAY"),
        (PowerRequestTypeFlags.System, "SYSTEM"),
        (PowerRequestTypeFlags.AwayMode, "AWAYMODE"),
        (PowerRequestTypeFlags.Execution, "EXECUTION"),
        (PowerRequestTypeFlags.PerfBoost, "PERFBOOST"),
        (PowerRequestTypeFlags.ActiveLockScreen, "ACTIVELOCKSCREEN")
    ];

    public static bool IsOverridable(PowerRequestCategory category) =>
        category is PowerRequestCategory.Display
            or PowerRequestCategory.System
            or PowerRequestCategory.AwayMode
            or PowerRequestCategory.Execution;

    public static PowerRequestTypeFlags ToFlag(PowerRequestCategory category) =>
        category switch
        {
            PowerRequestCategory.Display => PowerRequestTypeFlags.Display,
            PowerRequestCategory.System => PowerRequestTypeFlags.System,
            PowerRequestCategory.AwayMode => PowerRequestTypeFlags.AwayMode,
            PowerRequestCategory.Execution => PowerRequestTypeFlags.Execution,
            PowerRequestCategory.PerfBoost => PowerRequestTypeFlags.PerfBoost,
            PowerRequestCategory.ActiveLockScreen => PowerRequestTypeFlags.ActiveLockScreen,
            _ => throw new ArgumentOutOfRangeException(nameof(category), category, null)
        };

    public static PowerRequestTypeFlags FilterOverridable(PowerRequestTypeFlags flags) =>
        flags & OverridableMask;

    public static bool ContainsNonOverridable(PowerRequestTypeFlags flags) =>
        (flags & ~OverridableMask) != PowerRequestTypeFlags.None;

    public static IReadOnlyList<string> ToPowerCfgTokens(PowerRequestTypeFlags flags)
    {
        var tokens = new List<string>(4);
        foreach (var (flag, token) in OrderedTokens)
        {
            if ((flags & flag) == flag && (OverridableMask & flag) == flag)
            {
                tokens.Add(token);
            }
        }
        return tokens;
    }

    public static string FormatFlags(PowerRequestTypeFlags flags)
    {
        if (flags == PowerRequestTypeFlags.None)
        {
            return string.Empty;
        }

        var parts = new List<string>(6);
        foreach (var (flag, token) in OrderedTokens)
        {
            if ((flags & flag) == flag)
            {
                parts.Add(token);
            }
        }
        return string.Join(",", parts);
    }

    public static PowerRequestTypeFlags ParseFlags(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return PowerRequestTypeFlags.None;
        }

        var result = PowerRequestTypeFlags.None;
        var tokens = text.Split([' ', ',', ';', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            if (TryParseToken(token, out var flag))
            {
                result |= flag;
            }
        }
        return result;
    }

    public static bool TryParseToken(string? token, out PowerRequestTypeFlags flag)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            flag = PowerRequestTypeFlags.None;
            return false;
        }

        switch (token.Trim().ToUpperInvariant())
        {
            case "DISPLAY":
                flag = PowerRequestTypeFlags.Display;
                return true;
            case "SYSTEM":
                flag = PowerRequestTypeFlags.System;
                return true;
            case "AWAYMODE":
                flag = PowerRequestTypeFlags.AwayMode;
                return true;
            case "EXECUTION":
                flag = PowerRequestTypeFlags.Execution;
                return true;
            case "PERFBOOST":
                flag = PowerRequestTypeFlags.PerfBoost;
                return true;
            case "ACTIVELOCKSCREEN":
                flag = PowerRequestTypeFlags.ActiveLockScreen;
                return true;
            default:
                flag = PowerRequestTypeFlags.None;
                return false;
        }
    }
}

public enum CallerType
{
    Process = 0,
    Service = 1,
    Driver = 2
}

public static class CallerTypeExtensions
{
    public static string ToPowerCfgToken(this CallerType callerType) =>
        callerType switch
        {
            CallerType.Process => "PROCESS",
            CallerType.Service => "SERVICE",
            CallerType.Driver => "DRIVER",
            _ => throw new ArgumentOutOfRangeException(nameof(callerType), callerType, null)
        };
}

public enum DisplayState
{
    Off = 0,
    On = 1,
    Dimmed = 2
}

public enum RequestClassification
{
    Blocking = 0,
    Ignored = 1,

    /// <summary>
    /// WakeGuard's own request while it is deliberately keeping the PC awake (Keep Awake mode or a heuristic
    /// hold). Not a culprit: never counted as blocking, flagged as a violation, or offered for override.
    /// </summary>
    WakeGuardHold = 2,

    /// <summary>
    /// Neutralized by an active reversible Heuristic mitigation (temporary OS override or soft stuck-request hold).
    /// </summary>
    TemporarilyOverridden = 3
}

public enum EntityStatus
{
    Blocked = 0,
    Unblocked = 1,
    Allowed = 2,
    External = 3
}

public enum ViolationType
{
    DisplayBlocked = 0,
    SleepBlocked = 1,
    DisplayFailedNoRequest = 2,
    SleepFailedNoRequest = 3
}

public enum ViolationEndReason
{
    UserActivity = 0,
    RequestCleared = 1,
    PlanChanged = 2,
    SystemSuspend = 3,
    AppShutdown = 4,
    SystemOffline = 5
}

public enum ManagedSettingCategory
{
    PowerPlanSetting = 0,
    DeviceWake = 1,
    NicAdvancedProperty = 2,
    ScheduledTask = 3
}

public enum ChangeActionType
{
    OverrideAdded = 0,
    OverrideUpdated = 1,
    OverrideRemoved = 2,
    PowerSettingChanged = 3,
    PowerSettingReverted = 4,
    DeviceWakeChanged = 5,
    NicPropertyChanged = 6,
    ScheduledTaskCreated = 7,
    ScheduledTaskRemoved = 8,
    DriftDetected = 9,
    BlockedByLock = 10,
    SeedImported = 11,
    EntityDeleted = 12,
    EntityStatusChanged = 13,
    KeepAwakeStarted = 14,
    KeepAwakeStopped = 15,
    KeepAwakeCompleted = 16,
    AutoSleepArmed = 17,
    AutoSleepDisarmed = 18,
    PowerActionExecuted = 19,
    PowerActionCancelled = 20,
    HeuristicArmed = 21,
    HeuristicDisarmed = 22,
    HeuristicAdapted = 23,
    HeuristicGhostWakeDetected = 24,
    HeuristicMitigationApplied = 25,
    HeuristicProbeCompleted = 26,
    HeuristicMitigationExpired = 27,
    HeuristicMitigationReverted = 28,
    SettingChanged = 29
}

public enum ChangeInitiator
{
    User = 0,
    SetupDialog = 1,
    SeedImport = 2,
    RevertAll = 3,
    DriftMonitor = 4,
    System = 5
}

public enum ReconciliationState
{
    Found = 0,
    Missing = 1,
    Drifted = 2
}
