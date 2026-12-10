namespace WakeGuard.Core.Models;

public sealed class RequestEntity
{
    public long Id { get; set; }
    public CallerType CallerType { get; set; }
    public string CanonicalName { get; set; } = string.Empty;
    public string CanonicalKey { get; set; } = string.Empty;
    public string? ResolvedPath { get; set; }
    public EntityStatus Status { get; set; }
    public bool IsManaged { get; set; }
    public bool IsDrifted { get; set; }
    public PowerRequestTypeFlags DesiredOverrideTypes { get; set; }
    public PowerRequestTypeFlags LastObservedOverrideTypes { get; set; }
    public PowerRequestTypeFlags ObservedRequestTypes { get; set; }
    public string? LastReason { get; set; }
    public string? UserNote { get; set; }
    public DateTimeOffset DateAddedUtc { get; set; }
    public DateTimeOffset FirstSeenUtc { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; }
    public DateTimeOffset? LastViolationUtc { get; set; }
    public int TotalViolationCount { get; set; }
    public List<RequestEntityInstance> Instances { get; set; } = [];
}

public sealed class RequestEntityInstance
{
    public long Id { get; set; }
    public long EntityId { get; set; }
    public string RawCallerName { get; set; } = string.Empty;
    public string HardwareInstanceId { get; set; } = string.Empty;
    public string? ResolvedPath { get; set; }
    public bool IsOverrideActive { get; set; }
    public DateTimeOffset FirstSeenUtc { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; }
    public int SeenCount { get; set; }
}

/// <summary>
/// The heuristic's judgement during one minute: the highest score seen in it, the thresholds it was held
/// against, and a short label for what drove it (shown when hovering the dashboard chart).
/// </summary>
public sealed record HeuristicHistoryPoint(
    DateTimeOffset MinuteUtc,
    double Score,
    double HoldThreshold,
    double ReleaseThreshold,
    HeuristicPhase Phase,
    bool IsHolding,
    string? Label);

public sealed class PollSnapshot
{
    public long Id { get; set; }
    public DateTimeOffset CapturedUtc { get; set; }
    public Guid ActivePlanGuid { get; set; }
    public string ActivePlanName { get; set; } = string.Empty;
    public uint DisplayTimeoutSec { get; set; }
    public uint SleepTimeoutSec { get; set; }
    public int EffectiveIdleSec { get; set; }
    public DisplayState DisplayState { get; set; }
    public int ActiveRequestCount { get; set; }
    public int BlockingRequestCount { get; set; }
    public string ActiveEntitiesJson { get; set; } = "[]";
    public bool IsDisplayViolating { get; set; }
    public bool IsSleepViolating { get; set; }
    public string TriggerReason { get; set; } = string.Empty;
}

public sealed class SleepViolation
{
    public long Id { get; set; }
    public ViolationType ViolationType { get; set; }
    public DateTimeOffset StartedUtc { get; set; }
    public DateTimeOffset? EndedUtc { get; set; }
    public int DurationOverTimeoutSec { get; set; }
    public int MaxIdleSec { get; set; }
    public Guid ActivePlanGuid { get; set; }
    public string ActivePlanName { get; set; } = string.Empty;
    public uint ConfiguredTimeoutSec { get; set; }
    public ViolationEndReason? EndReason { get; set; }
    public List<ViolationCulprit> Culprits { get; set; } = [];
}

public sealed class ViolationCulprit
{
    public long Id { get; set; }
    public long ViolationId { get; set; }
    public long EntityId { get; set; }
    public PowerRequestTypeFlags RequestTypes { get; set; }
    public string? Reason { get; set; }
    public string? AudioSessionsSummary { get; set; }
    public string? CanonicalName { get; set; }
    public CallerType? CallerType { get; set; }
}

public sealed class ManagedSetting
{
    public long Id { get; set; }
    public string SettingKey { get; set; } = string.Empty;
    public ManagedSettingCategory Category { get; set; }
    public string ScopeId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string OriginalValue { get; set; } = string.Empty;
    public string DesiredValue { get; set; } = string.Empty;
    public string? LastObservedValue { get; set; }
    public bool IsLocked { get; set; }
    public string? LockReason { get; set; }
    public bool IsManaged { get; set; }
    public DateTimeOffset? LastCheckedUtc { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}

public sealed class ChangeLogEntry
{
    public long Id { get; set; }
    public DateTimeOffset TimestampUtc { get; set; }
    public ChangeActionType ActionType { get; set; }
    public long? EntityId { get; set; }
    public string? SettingKey { get; set; }
    public string TargetDescription { get; set; } = string.Empty;
    public string? PreviousValue { get; set; }
    public string? NewValue { get; set; }
    public string? CommandExecuted { get; set; }
    public int? ExitCode { get; set; }
    public bool Succeeded { get; set; }
    public string? ErrorMessage { get; set; }
    public ChangeInitiator Initiator { get; set; }
}

public sealed class ExternalNote
{
    public long Id { get; set; }
    public string NoteKey { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public bool IsSeed { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}
