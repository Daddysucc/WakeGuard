namespace WakeGuard.Core.Models;

public enum TimelineCategory
{
    DisplayBlocked = 0,
    SleepBlocked = 1,
    DisplayTransition = 2,
    SleepResume = 3,
    PlanChanged = 4,
    BootShutdown = 5
}

public sealed record RawSystemEvent(
    string ProviderName,
    int EventId,
    DateTimeOffset TimeCreatedUtc,
    string? Description,
    string? EventXml);

public sealed record NormalizedSystemEvent(
    DateTimeOffset TimestampUtc,
    string ProviderName,
    int EventId,
    TimelineCategory Category,
    string Summary,
    string Details,
    int? ReasonCode = null,
    string? ReasonText = null,
    string? ActorProcess = null,
    string? WakeSource = null,
    Guid? TargetPowerPlanGuid = null,
    DateTimeOffset? SleepStartUtc = null,
    DateTimeOffset? WakeEndUtc = null,
    string? RawDescription = null,
    string? FullActorPath = null,
    string? BootId = null,
    string? TargetPlanName = null);

public sealed record TimelineEntry(
    DateTimeOffset StartUtc,
    DateTimeOffset? EndUtc,
    TimelineCategory Category,
    string Title,
    string Headline,
    string Details,
    TimeSpan? Duration,
    long? CulpritEntityId,
    string? CulpritName,
    string? RequestTypes,
    string? AudioSessionsSummary,
    string SourceKind,
    int? EventId,
    string? TechnicalDetails = null,
    string? EntryKey = null);

public sealed record TimelineBarSegment(
    double StartHour,
    double EndHour,
    bool IsMarker,
    TimelineCategory Category,
    string SegmentKind,
    string TooltipText,
    string? LinkedEntryKey = null);

public sealed record DayTimelineResult(
    DateOnly LocalDate,
    IReadOnlyList<TimelineEntry> Entries,
    IReadOnlyList<TimelineBarSegment> BarSegments,
    string? EventLogWarning,
    IReadOnlyList<TimelineEntry>? RawEntries = null)
{
    public IReadOnlyList<TimelineEntry> RawEntriesList => RawEntries ?? Entries;
}
