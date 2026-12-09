namespace WakeGuard.Core.Models;

public sealed record ParsedPowerRequest(
    PowerRequestCategory Category,
    CallerType CallerType,
    string RawCallerName,
    string? Reason);

public sealed record ParsedPowerOverride(
    CallerType CallerType,
    string RawCallerName,
    PowerRequestTypeFlags RequestTypes);

public sealed record NormalizedCallerIdentity(
    CallerType CallerType,
    string CanonicalName,
    string CanonicalKey,
    string RawCallerName,
    string? HardwareInstanceId,
    string? ResolvedWin32Path);

public sealed record EvaluatedPowerRequest(
    ParsedPowerRequest Request,
    NormalizedCallerIdentity Identity,
    RequestClassification Classification,
    PowerRequestTypeFlags MatchedOverrideTypes);

public sealed record ActivePowerPlanInfo(
    Guid SchemeGuid,
    string SchemeName,
    uint DisplayTimeoutSeconds,
    uint SleepTimeoutSeconds)
{
    public bool IsDisplayTimeoutNever => DisplayTimeoutSeconds == 0;
    public bool IsSleepTimeoutNever => SleepTimeoutSeconds == 0;
}

public sealed record IdleSnapshot(
    TimeSpan RawIdleTime,
    TimeSpan EffectiveIdleTime,
    bool WasClampedToWake,
    DateTimeOffset CapturedUtc,
    DateTimeOffset? LastResumeUtc);

public sealed record DriverHardwareIdDrift(
    long EntityId,
    string CanonicalName,
    IReadOnlyList<string> NewBlockingRawNames,
    IReadOnlyList<string> StaleOverriddenRawNames);
