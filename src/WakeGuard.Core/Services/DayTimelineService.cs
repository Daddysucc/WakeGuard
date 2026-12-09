using System.Text;
using WakeGuard.Core.Events;
using WakeGuard.Core.Models;
using WakeGuard.Core.Storage;

namespace WakeGuard.Core.Services;

/// <summary>
/// Merges persisted <c>poll_snapshots</c>, <c>sleep_violations</c> + <c>violation_culprits</c>,
/// and on-demand Windows <c>System</c> Event Log records into Plain View (<c>Entries</c>)
/// and Technical View (<c>RawEntries</c>) timelines plus a 24-hour overview bar.
/// </summary>
public sealed class DayTimelineService
{
    private static readonly TimeSpan ContiguousGapTolerance = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PlanFlapGapTolerance = TimeSpan.FromMinutes(2);

    private readonly WakeGuardStore _store;
    private readonly IEventLogReader _eventLogReader;

    public DayTimelineService(WakeGuardStore store, IEventLogReader eventLogReader)
    {
        _store = store;
        _eventLogReader = eventLogReader;
    }

    public async Task<DayTimelineResult> LoadDayTimelineAsync(
        DateOnly localDate,
        TimeZoneInfo? timeZone = null,
        CancellationToken cancellationToken = default)
    {
        var tz = timeZone ?? TimeZoneInfo.Local;
        var (startUtc, endUtc) = GetLocalDayUtcBounds(localDate, tz);

        var snapshots = _store.GetPollSnapshotsInRange(startUtc, endUtc);
        var violations = _store.GetViolationsInRange(startUtc, endUtc);

        IReadOnlyList<NormalizedSystemEvent> events = [];
        string? eventLogWarning = null;
        try
        {
            events = await _eventLogReader.ReadSystemEventsAsync(startUtc, endUtc, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            eventLogWarning = $"Windows Event Log query failed (showing SQLite history only): {ex.Message}";
        }

        return BuildTimeline(localDate, tz, snapshots, violations, events, DateTimeOffset.UtcNow, eventLogWarning);
    }

    public static (DateTimeOffset StartUtc, DateTimeOffset EndUtc) GetLocalDayUtcBounds(DateOnly localDate, TimeZoneInfo tz)
    {
        var localStart = localDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var localEnd = localDate.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

        var startUtc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localStart, tz), TimeSpan.Zero);
        var endUtc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localEnd, tz), TimeSpan.Zero);
        return (startUtc, endUtc);
    }

    public static DayTimelineResult BuildTimeline(
        DateOnly localDate,
        TimeZoneInfo tz,
        IReadOnlyList<PollSnapshot> snapshots,
        IReadOnlyList<SleepViolation> violations,
        IReadOnlyList<NormalizedSystemEvent> events,
        DateTimeOffset nowUtc,
        string? eventLogWarning = null)
    {
        var (dayStartUtc, dayEndUtc) = GetLocalDayUtcBounds(localDate, tz);
        var plainEntries = new List<TimelineEntry>();
        var rawEntries = new List<TimelineEntry>();
        var barSegments = new List<TimelineBarSegment>();

        // 1. Violations (shared by Plain View and Technical View)
        var collapsedViolations = CollapseContiguousViolations(violations, nowUtc);
        var violIdx = 0;
        foreach (var span in collapsedViolations)
        {
            violIdx++;
            var key = $"viol:{violIdx}:{span.StartedUtc.UtcTicks}";
            var category = span.ViolationType is ViolationType.DisplayBlocked or ViolationType.DisplayFailedNoRequest
                ? TimelineCategory.DisplayBlocked
                : TimelineCategory.SleepBlocked;

            var effectiveEnd = span.EndedUtc ?? (nowUtc < dayEndUtc ? nowUtc : dayEndUtc);
            var clampedStart = span.StartedUtc < dayStartUtc ? dayStartUtc : span.StartedUtc;
            var clampedEnd = effectiveEnd > dayEndUtc ? dayEndUtc : effectiveEnd;
            var duration = clampedEnd > clampedStart ? clampedEnd - clampedStart : span.Duration;

            var startLocal = TimeZoneInfo.ConvertTime(clampedStart, tz);
            var endLocal = TimeZoneInfo.ConvertTime(clampedEnd, tz);
            var durLabel = FormatCompactDuration(duration);

            var primaryCulprit = span.Culprits.FirstOrDefault();
            var culpritNames = string.Join(", ", span.Culprits
                .Select(c => c.CanonicalName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase));
            var requestTypes = primaryCulprit is not null
                ? PowerRequestTypeHelper.FormatFlags(span.Culprits
                    .Aggregate(PowerRequestTypeFlags.None, (acc, c) => acc | c.RequestTypes))
                    .Replace(",", ", ")
                : null;
            var audioSummary = span.Culprits
                .Select(c => c.AudioSessionsSummary)
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            var reasonText = span.Culprits
                .Select(c => c.Reason)
                .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));

            var (title, headline) = BuildViolationHeadline(
                span.ViolationType,
                startLocal,
                endLocal,
                durLabel,
                culpritNames,
                requestTypes,
                audioSummary,
                span.EndedUtc is null);

            var detailsParts = new List<string>
            {
                $"Plan: {span.ActivePlanName} (timeout {span.ConfiguredTimeoutSec / 60}m)",
                $"Max idle: {FormatCompactDuration(TimeSpan.FromSeconds(span.MaxIdleSec))}"
            };
            if (!string.IsNullOrWhiteSpace(reasonText))
            {
                detailsParts.Add($"Reason: {reasonText}");
            }
            if (span.EndReason is { } endReason)
            {
                detailsParts.Add($"Ended: {endReason}");
            }

            var techDetails = BuildViolationTechnicalDetails(span, clampedStart, clampedEnd, tz);
            var entry = new TimelineEntry(
                clampedStart,
                clampedEnd,
                category,
                title,
                headline,
                string.Join(" · ", detailsParts),
                duration,
                primaryCulprit?.EntityId,
                string.IsNullOrWhiteSpace(culpritNames) ? null : culpritNames,
                requestTypes,
                audioSummary,
                "WakeGuard Violation",
                EventId: null,
                TechnicalDetails: techDetails,
                EntryKey: key);

            plainEntries.Add(entry);
            rawEntries.Add(entry);

            if (clampedEnd > clampedStart)
            {
                barSegments.Add(new TimelineBarSegment(
                    ToDayHour(clampedStart, dayStartUtc, dayEndUtc),
                    ToDayHour(clampedEnd, dayStartUtc, dayEndUtc),
                    IsMarker: false,
                    category,
                    category == TimelineCategory.DisplayBlocked ? "DisplayBlocked" : "SleepBlocked",
                    headline,
                    LinkedEntryKey: key));
            }
        }

        // 2. Display-off spans and state transitions from poll_snapshots
        BuildSnapshotTransitions(snapshots, dayStartUtc, dayEndUtc, tz, plainEntries, rawEntries, barSegments);

        // 3. Raw Event Log entries for Technical View + authoritative S3 / Powered-Off / Plan-Flap processing
        var orderedEvents = events.OrderBy(e => e.TimestampUtc).ToList();
        for (var i = 0; i < orderedEvents.Count; i++)
        {
            var ev = orderedEvents[i];
            var rawKey = $"ev:{i}:{ev.TimestampUtc.UtcTicks}";
            rawEntries.Add(new TimelineEntry(
                ev.TimestampUtc,
                EndUtc: null,
                ev.Category,
                $"{ShortProvider(ev.ProviderName)} {ev.EventId}",
                ev.Summary,
                ev.Details,
                Duration: ev.SleepStartUtc is { } ss && ev.WakeEndUtc is { } we && we > ss ? we - ss : null,
                CulpritEntityId: null,
                CulpritName: ev.ActorProcess,
                RequestTypes: null,
                AudioSessionsSummary: null,
                ShortProvider(ev.ProviderName),
                ev.EventId,
                TechnicalDetails: FormatSingleEventTechnicalDetails(ev, tz),
                EntryKey: rawKey));
        }

        BuildPlainEventEntriesAndBar(orderedEvents, dayStartUtc, dayEndUtc, nowUtc, tz, plainEntries, barSegments);

        var sortedPlain = plainEntries.OrderBy(e => e.StartUtc).ThenBy(e => e.Category).ToList();
        var sortedRaw = rawEntries.OrderBy(e => e.StartUtc).ThenBy(e => e.Category).ToList();

        return new DayTimelineResult(localDate, sortedPlain, barSegments, eventLogWarning, sortedRaw);
    }

    private static void BuildPlainEventEntriesAndBar(
        IReadOnlyList<NormalizedSystemEvent> orderedEvents,
        DateTimeOffset dayStartUtc,
        DateTimeOffset dayEndUtc,
        DateTimeOffset nowUtc,
        TimeZoneInfo tz,
        List<TimelineEntry> plainEntries,
        List<TimelineBarSegment> barSegments)
    {
        var consumedIndices = new HashSet<int>();

        // A. Match Power-Troubleshooter 1 (authoritative S3 SleepTime -> WakeTime) with KP 42 and KP 107
        var sleepMergeIdx = 0;
        for (var i = 0; i < orderedEvents.Count; i++)
        {
            var ev = orderedEvents[i];
            if (ev.ProviderName != SystemEventParser.ProviderPowerTroubleshooter || ev.EventId != 1)
            {
                continue;
            }

            if (ev.SleepStartUtc is not { } sleepStart || ev.WakeEndUtc is not { } wakeEnd || wakeEnd <= sleepStart)
            {
                continue;
            }

            // Find matching preceding KP 42 (within +/- 5 min of SleepStartUtc)
            var kp42Idx = FindBestSleepEnterIndex(orderedEvents, i, sleepStart, consumedIndices);
            // Find matching KP 107 (either shortly after KP 42 on S3 clock resync or near WakeEndUtc)
            var kp107Idx = FindBestSleepResumeIndex(orderedEvents, i, sleepStart, wakeEnd, kp42Idx, consumedIndices);

            consumedIndices.Add(i);
            if (kp42Idx >= 0) consumedIndices.Add(kp42Idx);
            if (kp107Idx >= 0) consumedIndices.Add(kp107Idx);

            var clampedStart = sleepStart < dayStartUtc ? dayStartUtc : sleepStart;
            var clampedEnd = wakeEnd > dayEndUtc ? dayEndUtc : wakeEnd;
            if (clampedEnd <= clampedStart)
            {
                continue;
            }

            sleepMergeIdx++;
            var key = $"sleep:{sleepMergeIdx}:{clampedStart.UtcTicks}";
            var dur = wakeEnd - sleepStart;
            var durLabel = FormatCompactDuration(dur);
            var enterReason = kp42Idx >= 0 ? orderedEvents[kp42Idx].ReasonText : null;
            var wakeSource = ev.WakeSource ?? "Unknown wake source";

            var detailParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(enterReason))
            {
                detailParts.Add($"Entered sleep ({enterReason})");
            }
            detailParts.Add($"Woken by {wakeSource}");

            var trio = new List<NormalizedSystemEvent>();
            if (kp42Idx >= 0) trio.Add(orderedEvents[kp42Idx]);
            if (kp107Idx >= 0) trio.Add(orderedEvents[kp107Idx]);
            trio.Add(ev);

            var startLocal = TimeZoneInfo.ConvertTime(clampedStart, tz);
            var endLocal = TimeZoneInfo.ConvertTime(clampedEnd, tz);
            var tooltip = $"Asleep {startLocal:HH:mm} → {endLocal:HH:mm} ({durLabel}) · Woken by {wakeSource}";

            plainEntries.Add(new TimelineEntry(
                clampedStart,
                clampedEnd,
                TimelineCategory.SleepResume,
                $"Slept {durLabel}",
                $"Slept {durLabel}",
                string.Join(" · ", detailParts),
                dur,
                CulpritEntityId: null,
                CulpritName: null,
                RequestTypes: null,
                AudioSessionsSummary: null,
                "Sleep / Wake",
                EventId: 1,
                TechnicalDetails: FormatGroupedEventsTechnicalDetails($"Authoritative S3 Sleep Span ({startLocal:HH:mm:ss} → {endLocal:HH:mm:ss})", trio, tz),
                EntryKey: key));

            barSegments.Add(new TimelineBarSegment(
                ToDayHour(clampedStart, dayStartUtc, dayEndUtc),
                ToDayHour(clampedEnd, dayStartUtc, dayEndUtc),
                IsMarker: false,
                TimelineCategory.SleepResume,
                "Sleep",
                tooltip,
                LinkedEntryKey: key));
        }

        // Fallback: unpaired KP 42 -> KP 107 where PT 1 was absent and KP 107 is genuinely later (> 10s)
        for (var i = 0; i < orderedEvents.Count; i++)
        {
            if (consumedIndices.Contains(i)) continue;
            var ev = orderedEvents[i];
            if (ev.ProviderName != SystemEventParser.ProviderKernelPower || ev.EventId != 42) continue;

            for (var j = i + 1; j < orderedEvents.Count; j++)
            {
                if (consumedIndices.Contains(j)) continue;
                var next = orderedEvents[j];
                if (next.ProviderName == SystemEventParser.ProviderKernelPower
                    && next.EventId == 107
                    && (next.TimestampUtc - ev.TimestampUtc) > TimeSpan.FromSeconds(10))
                {
                    consumedIndices.Add(i);
                    consumedIndices.Add(j);

                    sleepMergeIdx++;
                    var key = $"sleep-fb:{sleepMergeIdx}:{ev.TimestampUtc.UtcTicks}";
                    var dur = next.TimestampUtc - ev.TimestampUtc;
                    var durLabel = FormatCompactDuration(dur);

                    plainEntries.Add(new TimelineEntry(
                        ev.TimestampUtc,
                        next.TimestampUtc,
                        TimelineCategory.SleepResume,
                        $"Slept {durLabel}",
                        $"Slept {durLabel}",
                        $"Entered sleep ({ev.ReasonText ?? "Unknown"}) · Resumed",
                        dur,
                        null, null, null, null,
                        "Kernel-Power",
                        42,
                        TechnicalDetails: FormatGroupedEventsTechnicalDetails("Sleep Span (KP 42 → KP 107)", [ev, next], tz),
                        EntryKey: key));

                    barSegments.Add(new TimelineBarSegment(
                        ToDayHour(ev.TimestampUtc, dayStartUtc, dayEndUtc),
                        ToDayHour(next.TimestampUtc, dayStartUtc, dayEndUtc),
                        IsMarker: false,
                        TimelineCategory.SleepResume,
                        "Sleep",
                        $"Asleep {TimeZoneInfo.ConvertTime(ev.TimestampUtc, tz):HH:mm} → {TimeZoneInfo.ConvertTime(next.TimestampUtc, tz):HH:mm} ({durLabel})",
                        LinkedEntryKey: key));
                    break;
                }
            }
        }

        // B. Powered Off spans: Kernel-General 13 (shutdown) -> Kernel-General 12 (boot)
        BuildPoweredOffBarSegments(orderedEvents, dayStartUtc, dayEndUtc, nowUtc, tz, barSegments);

        // C. Group rapid UserModePowerService 12 plan switches (3+ switches within <= 2m gaps)
        var planFlapGroups = DetectPlanFlappingGroups(orderedEvents, consumedIndices);
        foreach (var group in planFlapGroups)
        {
            foreach (var idx in group.Indices)
            {
                consumedIndices.Add(idx);
            }

            var first = orderedEvents[group.Indices[0]];
            var last = orderedEvents[group.Indices[^1]];
            var dur = last.TimestampUtc - first.TimestampUtc;
            var actor = first.ActorProcess ?? "Process";
            var distinctPlans = group.Indices
                .Select(idx => orderedEvents[idx].TargetPlanName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Cast<string>()
                .ToList();
            var plansSummary = distinctPlans.Count switch
            {
                0 => string.Empty,
                1 => $" ({distinctPlans[0]})",
                2 => $" ({distinctPlans[0]} ↔ {distinctPlans[1]})",
                _ => $" ({distinctPlans[0]} ↔ {distinctPlans[1]} +{distinctPlans.Count - 2} more)"
            };

            var key = $"planflap:{first.TimestampUtc.UtcTicks}";
            var headline = $"{actor} switched power plans {group.Indices.Count} times{plansSummary}";
            var startLocal = TimeZoneInfo.ConvertTime(first.TimestampUtc, tz);
            var endLocal = TimeZoneInfo.ConvertTime(last.TimestampUtc, tz);
            var details = $"{startLocal:HH:mm} → {endLocal:HH:mm} ({FormatCompactDuration(dur)})";

            var groupEvents = group.Indices.Select(idx => orderedEvents[idx]).ToList();
            plainEntries.Add(new TimelineEntry(
                first.TimestampUtc,
                last.TimestampUtc,
                TimelineCategory.PlanChanged,
                "Power Plan Burst",
                headline,
                details,
                dur,
                null,
                actor,
                null, null,
                "UserModePowerService",
                12,
                TechnicalDetails: BuildPlanFlappingTechnicalDetails(actor, groupEvents, tz),
                EntryKey: key));

            var markerHour = ToDayHour(first.TimestampUtc, dayStartUtc, dayEndUtc);
            barSegments.Add(new TimelineBarSegment(
                markerHour,
                ToDayHour(last.TimestampUtc, dayStartUtc, dayEndUtc),
                IsMarker: dur < TimeSpan.FromMinutes(2),
                TimelineCategory.PlanChanged,
                "Marker",
                $"{startLocal:HH:mm} — {headline}",
                LinkedEntryKey: key));
        }

        // D. Remaining unconsumed individual events (Boot/Shutdown, Display transitions, single plan changes, etc.)
        for (var i = 0; i < orderedEvents.Count; i++)
        {
            if (consumedIndices.Contains(i))
            {
                continue;
            }

            var ev = orderedEvents[i];
            var key = $"plain-ev:{i}:{ev.TimestampUtc.UtcTicks}";

            plainEntries.Add(new TimelineEntry(
                ev.TimestampUtc,
                EndUtc: null,
                ev.Category,
                $"{ShortProvider(ev.ProviderName)} {ev.EventId}",
                ev.Summary,
                ev.Details,
                Duration: null,
                CulpritEntityId: null,
                CulpritName: ev.ActorProcess,
                RequestTypes: null,
                AudioSessionsSummary: null,
                ShortProvider(ev.ProviderName),
                ev.EventId,
                TechnicalDetails: FormatSingleEventTechnicalDetails(ev, tz),
                EntryKey: key));

            if (ev.Category is TimelineCategory.PlanChanged or TimelineCategory.BootShutdown or TimelineCategory.SleepResume)
            {
                var hour = ToDayHour(ev.TimestampUtc, dayStartUtc, dayEndUtc);
                barSegments.Add(new TimelineBarSegment(
                    hour, hour,
                    IsMarker: true,
                    ev.Category,
                    "Marker",
                    $"{TimeZoneInfo.ConvertTime(ev.TimestampUtc, tz):HH:mm} — {ev.Summary}",
                    LinkedEntryKey: key));
            }
        }
    }

    private static void BuildPoweredOffBarSegments(
        IReadOnlyList<NormalizedSystemEvent> orderedEvents,
        DateTimeOffset dayStartUtc,
        DateTimeOffset dayEndUtc,
        DateTimeOffset nowUtc,
        TimeZoneInfo tz,
        List<TimelineBarSegment> barSegments)
    {
        var bootShutdownEvents = orderedEvents
            .Select((ev, idx) => (ev, idx))
            .Where(x => x.ev.ProviderName == SystemEventParser.ProviderKernelGeneral && x.ev.EventId is 12 or 13)
            .ToList();

        if (bootShutdownEvents.Count == 0)
        {
            return;
        }

        DateTimeOffset? offStart = null;
        string? offStartKey = null;

        // If the very first KG 12/13 event of the day is a boot (KG 12) and no earlier events preceded it,
        // the PC was powered off from 00:00 until boot.
        var first = bootShutdownEvents[0];
        if (first.ev.EventId == 12 && !orderedEvents.Any(e => e.TimestampUtc < first.ev.TimestampUtc))
        {
            var dur = first.ev.TimestampUtc - dayStartUtc;
            if (dur > TimeSpan.FromMinutes(1))
            {
                var sLocal = TimeZoneInfo.ConvertTime(dayStartUtc, tz);
                var eLocal = TimeZoneInfo.ConvertTime(first.ev.TimestampUtc, tz);
                barSegments.Add(new TimelineBarSegment(
                    0.0,
                    ToDayHour(first.ev.TimestampUtc, dayStartUtc, dayEndUtc),
                    IsMarker: false,
                    TimelineCategory.BootShutdown,
                    "PoweredOff",
                    $"Powered off {sLocal:HH:mm} → {eLocal:HH:mm} ({FormatCompactDuration(dur)})",
                    LinkedEntryKey: $"plain-ev:{first.idx}:{first.ev.TimestampUtc.UtcTicks}"));
            }
        }

        foreach (var (ev, idx) in bootShutdownEvents)
        {
            if (ev.EventId == 13)
            {
                offStart ??= ev.TimestampUtc;
                offStartKey ??= $"plain-ev:{idx}:{ev.TimestampUtc.UtcTicks}";
            }
            else if (ev.EventId == 12 && offStart is { } start)
            {
                if (ev.TimestampUtc > start)
                {
                    var dur = ev.TimestampUtc - start;
                    var sLocal = TimeZoneInfo.ConvertTime(start, tz);
                    var eLocal = TimeZoneInfo.ConvertTime(ev.TimestampUtc, tz);
                    barSegments.Add(new TimelineBarSegment(
                        ToDayHour(start, dayStartUtc, dayEndUtc),
                        ToDayHour(ev.TimestampUtc, dayStartUtc, dayEndUtc),
                        IsMarker: false,
                        TimelineCategory.BootShutdown,
                        "PoweredOff",
                        $"Powered off {sLocal:HH:mm} → {eLocal:HH:mm} ({FormatCompactDuration(dur)})",
                        LinkedEntryKey: offStartKey));
                }
                offStart = null;
                offStartKey = null;
            }
        }

        if (offStart is { } trailingOff)
        {
            var end = nowUtc < dayEndUtc ? nowUtc : dayEndUtc;
            if (end > trailingOff && !orderedEvents.Any(e => e.TimestampUtc > trailingOff))
            {
                var dur = end - trailingOff;
                var sLocal = TimeZoneInfo.ConvertTime(trailingOff, tz);
                var eLocal = TimeZoneInfo.ConvertTime(end, tz);
                barSegments.Add(new TimelineBarSegment(
                    ToDayHour(trailingOff, dayStartUtc, dayEndUtc),
                    ToDayHour(end, dayStartUtc, dayEndUtc),
                    IsMarker: false,
                    TimelineCategory.BootShutdown,
                    "PoweredOff",
                    $"Powered off {sLocal:HH:mm} → {eLocal:HH:mm} ({FormatCompactDuration(dur)})",
                    LinkedEntryKey: offStartKey));
            }
        }
    }

    private static int FindBestSleepEnterIndex(
        IReadOnlyList<NormalizedSystemEvent> events,
        int ptIndex,
        DateTimeOffset sleepStartUtc,
        HashSet<int> consumed)
    {
        var bestIdx = -1;
        var bestDelta = TimeSpan.FromMinutes(5);

        for (var j = 0; j < events.Count; j++)
        {
            if (consumed.Contains(j) || j == ptIndex) continue;
            var cand = events[j];
            if (cand.ProviderName != SystemEventParser.ProviderKernelPower || cand.EventId != 42) continue;

            var delta = (cand.TimestampUtc - sleepStartUtc).Duration();
            if (delta <= bestDelta)
            {
                bestDelta = delta;
                bestIdx = j;
            }
        }

        return bestIdx;
    }

    private static int FindBestSleepResumeIndex(
        IReadOnlyList<NormalizedSystemEvent> events,
        int ptIndex,
        DateTimeOffset sleepStartUtc,
        DateTimeOffset wakeEndUtc,
        int kp42Idx,
        HashSet<int> consumed)
    {
        var bestIdx = -1;
        var bestScore = TimeSpan.MaxValue;

        for (var j = 0; j < events.Count; j++)
        {
            if (consumed.Contains(j) || j == ptIndex || j == kp42Idx) continue;
            var cand = events[j];
            if (cand.ProviderName != SystemEventParser.ProviderKernelPower || cand.EventId != 107) continue;

            // S3 often logs KP 107 either 1-5s after KP 42 (before clock resync) or within ~2m of PT 1 WakeTime.
            var deltaWake = (cand.TimestampUtc - wakeEndUtc).Duration();
            var deltaEnter = (cand.TimestampUtc - sleepStartUtc).Duration();
            var isEarlyS3Log = kp42Idx >= 0
                               && cand.TimestampUtc >= events[kp42Idx].TimestampUtc
                               && (cand.TimestampUtc - events[kp42Idx].TimestampUtc) <= TimeSpan.FromSeconds(15);

            if (deltaWake <= TimeSpan.FromMinutes(3) || isEarlyS3Log)
            {
                var score = Math.Min(deltaWake.Ticks, deltaEnter.Ticks);
                if (score < bestScore.Ticks)
                {
                    bestScore = TimeSpan.FromTicks(score);
                    bestIdx = j;
                }
            }
        }

        return bestIdx;
    }

    private sealed record PlanFlapGroup(List<int> Indices);

    private static List<PlanFlapGroup> DetectPlanFlappingGroups(
        IReadOnlyList<NormalizedSystemEvent> events,
        HashSet<int> consumed)
    {
        var groups = new List<PlanFlapGroup>();
        var current = new List<int>();
        string? currentActor = null;
        DateTimeOffset lastTs = default;

        void Flush()
        {
            if (current.Count >= 3)
            {
                groups.Add(new PlanFlapGroup([.. current]));
            }
            current.Clear();
            currentActor = null;
        }

        for (var i = 0; i < events.Count; i++)
        {
            if (consumed.Contains(i)) continue;
            var ev = events[i];
            if (ev.ProviderName != SystemEventParser.ProviderUserModePowerService || ev.EventId != 12)
            {
                // Non-plan events in the middle don't break a short flapping burst if gap is still <= 2 min,
                // unless the gap from lastTs exceeds tolerance.
                if (current.Count > 0 && (ev.TimestampUtc - lastTs) > PlanFlapGapTolerance)
                {
                    Flush();
                }
                continue;
            }

            var actor = ev.ActorProcess ?? "Unknown";
            if (current.Count > 0
                && string.Equals(currentActor, actor, StringComparison.OrdinalIgnoreCase)
                && (ev.TimestampUtc - lastTs) <= PlanFlapGapTolerance)
            {
                current.Add(i);
                lastTs = ev.TimestampUtc;
            }
            else
            {
                Flush();
                current.Add(i);
                currentActor = actor;
                lastTs = ev.TimestampUtc;
            }
        }

        Flush();
        return groups;
    }

    private static void BuildSnapshotTransitions(
        IReadOnlyList<PollSnapshot> snapshots,
        DateTimeOffset dayStartUtc,
        DateTimeOffset dayEndUtc,
        TimeZoneInfo tz,
        List<TimelineEntry> plainEntries,
        List<TimelineEntry> rawEntries,
        List<TimelineBarSegment> barSegments)
    {
        if (snapshots.Count == 0)
        {
            return;
        }

        DateTimeOffset? displayOffStart = null;
        DisplayState? prevState = null;

        foreach (var snap in snapshots.OrderBy(s => s.CapturedUtc))
        {
            if (prevState != snap.DisplayState)
            {
                if (snap.DisplayState == DisplayState.Off)
                {
                    displayOffStart = snap.CapturedUtc;
                }
                else if (prevState == DisplayState.Off && displayOffStart is { } offStart)
                {
                    AddDisplayOffSpan(offStart, snap.CapturedUtc, dayStartUtc, dayEndUtc, tz, plainEntries, rawEntries, barSegments);
                    displayOffStart = null;
                }

                if (snap.TriggerReason is "DisplayStateChanged" or "Resume")
                {
                    var key = $"snap:{snap.Id}:{snap.CapturedUtc.UtcTicks}";
                    var localTime = TimeZoneInfo.ConvertTime(snap.CapturedUtc, tz);
                    var tech = $"Source: WakeGuard Poll Snapshot #{snap.Id}\n" +
                               $"Time (Local): {localTime:yyyy-MM-dd HH:mm:ss}\n" +
                               $"Time (UTC): {snap.CapturedUtc.ToUniversalTime():O}\n" +
                               $"Display State: {snap.DisplayState}\n" +
                               $"Plan: {snap.ActivePlanName} ({snap.ActivePlanGuid})\n" +
                               $"Effective Idle: {snap.EffectiveIdleSec}s\n" +
                               $"Trigger: {snap.TriggerReason}";
                    var entry = new TimelineEntry(
                        snap.CapturedUtc,
                        EndUtc: null,
                        TimelineCategory.DisplayTransition,
                        $"Display {snap.DisplayState}",
                        $"Monitor state → {snap.DisplayState}",
                        $"Plan: {snap.ActivePlanName} · Idle: {FormatCompactDuration(TimeSpan.FromSeconds(snap.EffectiveIdleSec))}",
                        Duration: null,
                        CulpritEntityId: null,
                        CulpritName: null,
                        RequestTypes: null,
                        AudioSessionsSummary: null,
                        "Poll Snapshot",
                        EventId: null,
                        TechnicalDetails: tech,
                        EntryKey: key);
                    plainEntries.Add(entry);
                    rawEntries.Add(entry);
                }

                prevState = snap.DisplayState;
            }
        }

        if (displayOffStart is { } openOff)
        {
            var lastSnapTs = snapshots.Max(s => s.CapturedUtc);
            if (lastSnapTs > openOff)
            {
                AddDisplayOffSpan(openOff, lastSnapTs, dayStartUtc, dayEndUtc, tz, plainEntries, rawEntries, barSegments);
            }
        }
    }

    private static void AddDisplayOffSpan(
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        DateTimeOffset dayStartUtc,
        DateTimeOffset dayEndUtc,
        TimeZoneInfo tz,
        List<TimelineEntry> plainEntries,
        List<TimelineEntry> rawEntries,
        List<TimelineBarSegment> barSegments)
    {
        var s = startUtc < dayStartUtc ? dayStartUtc : startUtc;
        var e = endUtc > dayEndUtc ? dayEndUtc : endUtc;
        if (e <= s)
        {
            return;
        }

        var key = $"dispoff:{s.UtcTicks}";
        var dur = e - s;
        var sLocal = TimeZoneInfo.ConvertTime(s, tz);
        var eLocal = TimeZoneInfo.ConvertTime(e, tz);
        var headline = $"Display off {sLocal:HH:mm} → {eLocal:HH:mm} ({FormatCompactDuration(dur)})";
        var tech = $"Source: WakeGuard Display-State Snapshots\nStart (Local): {sLocal:yyyy-MM-dd HH:mm:ss}\nEnd (Local): {eLocal:yyyy-MM-dd HH:mm:ss}\nDuration: {FormatCompactDuration(dur)}";

        var entry = new TimelineEntry(
            s, e, TimelineCategory.DisplayTransition, "Display Off", headline,
            "Monitors stayed powered off during idle period.",
            dur, null, null, null, null, "Poll Snapshot", null, tech, key);

        plainEntries.Add(entry);
        rawEntries.Add(entry);

        barSegments.Add(new TimelineBarSegment(
            ToDayHour(s, dayStartUtc, dayEndUtc),
            ToDayHour(e, dayStartUtc, dayEndUtc),
            IsMarker: false,
            TimelineCategory.DisplayTransition,
            "DisplayOff",
            headline,
            LinkedEntryKey: key));
    }

    private sealed class CollapsedViolationSpan
    {
        public ViolationType ViolationType { get; init; }
        public DateTimeOffset StartedUtc { get; init; }
        public DateTimeOffset? EndedUtc { get; set; }
        public TimeSpan Duration { get; set; }
        public int MaxIdleSec { get; set; }
        public string ActivePlanName { get; init; } = string.Empty;
        public Guid ActivePlanGuid { get; init; }
        public uint ConfiguredTimeoutSec { get; init; }
        public ViolationEndReason? EndReason { get; set; }
        public List<ViolationCulprit> Culprits { get; } = [];
    }

    private static List<CollapsedViolationSpan> CollapseContiguousViolations(
        IReadOnlyList<SleepViolation> violations,
        DateTimeOffset nowUtc)
    {
        var collapsed = new List<CollapsedViolationSpan>();
        foreach (var v in violations.OrderBy(x => x.StartedUtc))
        {
            var effectiveEnd = v.EndedUtc ?? nowUtc;
            var last = collapsed.LastOrDefault();

            if (last is not null
                && last.ViolationType == v.ViolationType
                && HaveSameCulprits(last.Culprits, v.Culprits)
                && (v.StartedUtc - (last.EndedUtc ?? nowUtc)) <= ContiguousGapTolerance)
            {
                last.EndedUtc = v.EndedUtc;
                last.EndReason = v.EndReason;
                last.MaxIdleSec = Math.Max(last.MaxIdleSec, v.MaxIdleSec);
                var nextEnd = v.EndedUtc ?? nowUtc;
                if (nextEnd > last.StartedUtc)
                {
                    last.Duration = nextEnd - last.StartedUtc;
                }

                foreach (var c in v.Culprits)
                {
                    var existing = last.Culprits.FirstOrDefault(x => x.EntityId == c.EntityId);
                    if (existing is null)
                    {
                        last.Culprits.Add(c);
                    }
                    else
                    {
                        existing.RequestTypes |= c.RequestTypes;
                        existing.Reason ??= c.Reason;
                        existing.AudioSessionsSummary ??= c.AudioSessionsSummary;
                    }
                }
            }
            else
            {
                var span = new CollapsedViolationSpan
                {
                    ViolationType = v.ViolationType,
                    StartedUtc = v.StartedUtc,
                    EndedUtc = v.EndedUtc,
                    Duration = effectiveEnd > v.StartedUtc
                        ? effectiveEnd - v.StartedUtc
                        : TimeSpan.FromSeconds(Math.Max(0, v.DurationOverTimeoutSec)),
                    MaxIdleSec = v.MaxIdleSec,
                    ActivePlanName = v.ActivePlanName,
                    ActivePlanGuid = v.ActivePlanGuid,
                    ConfiguredTimeoutSec = v.ConfiguredTimeoutSec,
                    EndReason = v.EndReason
                };
                span.Culprits.AddRange(v.Culprits.Select(c => new ViolationCulprit
                {
                    Id = c.Id,
                    ViolationId = c.ViolationId,
                    EntityId = c.EntityId,
                    RequestTypes = c.RequestTypes,
                    Reason = c.Reason,
                    AudioSessionsSummary = c.AudioSessionsSummary,
                    CanonicalName = c.CanonicalName,
                    CallerType = c.CallerType
                }));
                collapsed.Add(span);
            }
        }

        return collapsed;
    }

    private static bool HaveSameCulprits(IReadOnlyList<ViolationCulprit> a, IReadOnlyList<ViolationCulprit> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        var setA = a.Select(x => x.EntityId).ToHashSet();
        return b.All(x => setA.Contains(x.EntityId));
    }

    private static (string Title, string Headline) BuildViolationHeadline(
        ViolationType type,
        DateTimeOffset startLocal,
        DateTimeOffset endLocal,
        string durLabel,
        string culprits,
        string? requestTypes,
        string? audioSummary,
        bool isOngoing)
    {
        var endText = isOngoing ? $"{endLocal:HH:mm} (ongoing)" : $"{endLocal:HH:mm}";
        var prefix = $"Idle {startLocal:HH:mm} → {endText} ({durLabel})";
        var typePart = string.IsNullOrWhiteSpace(requestTypes) ? string.Empty : $" ({requestTypes})";
        var audioPart = FormatInlineAudio(audioSummary);

        return type switch
        {
            ViolationType.SleepBlocked => (
                "System Sleep Blocked",
                $"{prefix} — System sleep blocked by {culprits}{typePart}{audioPart}"),
            ViolationType.DisplayBlocked => (
                "Display Off Blocked",
                $"{prefix} — Display failed to turn off — blocked by {culprits}{typePart}{audioPart}"),
            ViolationType.DisplayFailedNoRequest => (
                "Display Off Failed",
                $"{prefix} — Display failed to turn off (no active DISPLAY request)"),
            ViolationType.SleepFailedNoRequest => (
                "System Sleep Failed",
                $"{prefix} — System sleep failed (no active blocking request)"),
            _ => ("Violation", prefix)
        };
    }

    private static string BuildViolationTechnicalDetails(
        CollapsedViolationSpan span,
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        TimeZoneInfo tz)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Type: {span.ViolationType}");
        sb.AppendLine($"Start (Local): {TimeZoneInfo.ConvertTime(startUtc, tz):yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Start (UTC):   {startUtc.ToUniversalTime():O}");
        sb.AppendLine($"End (Local):   {TimeZoneInfo.ConvertTime(endUtc, tz):yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"End (UTC):     {endUtc.ToUniversalTime():O}");
        sb.AppendLine($"Active Plan:   {span.ActivePlanName} ({span.ActivePlanGuid:D})");
        sb.AppendLine($"Timeout:       {span.ConfiguredTimeoutSec}s · Max Idle: {span.MaxIdleSec}s");
        if (span.EndReason is { } er) sb.AppendLine($"End Reason:    {er}");
        foreach (var c in span.Culprits)
        {
            sb.AppendLine($"Culprit:       {c.CallerType}: {c.CanonicalName} (Entity #{c.EntityId}, {PowerRequestTypeHelper.FormatFlags(c.RequestTypes)})");
            if (!string.IsNullOrWhiteSpace(c.Reason)) sb.AppendLine($"  Reason:      {c.Reason}");
            if (!string.IsNullOrWhiteSpace(c.AudioSessionsSummary)) sb.AppendLine($"  WASAPI:      {c.AudioSessionsSummary}");
        }
        return sb.ToString().TrimEnd();
    }

    private static string FormatSingleEventTechnicalDetails(NormalizedSystemEvent ev, TimeZoneInfo tz)
    {
        var sb = new StringBuilder();
        var local = TimeZoneInfo.ConvertTime(ev.TimestampUtc, tz);
        sb.AppendLine($"Provider:      {ev.ProviderName}");
        sb.AppendLine($"Event ID:      {ev.EventId}");
        sb.AppendLine($"Time (Local):  {local:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Time (UTC):    {ev.TimestampUtc.ToUniversalTime():O}");
        if (ev.SleepStartUtc is { } ss && ev.WakeEndUtc is { } we)
        {
            sb.AppendLine($"Sleep (Local): {TimeZoneInfo.ConvertTime(ss, tz):yyyy-MM-dd HH:mm:ss} → {TimeZoneInfo.ConvertTime(we, tz):yyyy-MM-dd HH:mm:ss} ({FormatCompactDuration(we - ss)})");
        }
        if (!string.IsNullOrWhiteSpace(ev.FullActorPath)) sb.AppendLine($"Process Path:  {ev.FullActorPath}");
        else if (!string.IsNullOrWhiteSpace(ev.ActorProcess)) sb.AppendLine($"Process:       {ev.ActorProcess}");
        if (ev.TargetPowerPlanGuid is { } g) sb.AppendLine($"Plan GUID:     {g:D} ({ev.TargetPlanName ?? "Unknown"})");
        if (ev.ReasonCode.HasValue || !string.IsNullOrWhiteSpace(ev.ReasonText))
        {
            sb.AppendLine($"Reason:        {ev.ReasonText ?? ""} {(ev.ReasonCode.HasValue ? $"(Code {ev.ReasonCode})" : "")}".TrimEnd());
        }
        if (!string.IsNullOrWhiteSpace(ev.BootId)) sb.AppendLine($"BootId:        {ev.BootId}");
        if (!string.IsNullOrWhiteSpace(ev.RawDescription))
        {
            sb.AppendLine();
            sb.AppendLine("Raw Windows Event Message:");
            sb.AppendLine(ev.RawDescription);
        }
        return sb.ToString().TrimEnd();
    }

    private static string FormatGroupedEventsTechnicalDetails(
        string heading,
        IReadOnlyList<NormalizedSystemEvent> events,
        TimeZoneInfo tz)
    {
        var sb = new StringBuilder();
        sb.AppendLine(heading);
        sb.AppendLine(new string('=', 48));
        foreach (var ev in events)
        {
            sb.AppendLine(FormatSingleEventTechnicalDetails(ev, tz));
            sb.AppendLine(new string('-', 40));
        }
        return sb.ToString().TrimEnd();
    }

    private static string BuildPlanFlappingTechnicalDetails(
        string actor,
        IReadOnlyList<NormalizedSystemEvent> events,
        TimeZoneInfo tz)
    {
        var sb = new StringBuilder();
        var first = events[0];
        var last = events[^1];
        sb.AppendLine($"Provider:      {first.ProviderName} (Event ID 12)");
        sb.AppendLine($"Actor:         {actor}");
        if (!string.IsNullOrWhiteSpace(first.FullActorPath)) sb.AppendLine($"Process Path:  {first.FullActorPath}");
        sb.AppendLine($"Switch Count:  {events.Count}");
        sb.AppendLine($"Span (Local):  {TimeZoneInfo.ConvertTime(first.TimestampUtc, tz):HH:mm:ss} → {TimeZoneInfo.ConvertTime(last.TimestampUtc, tz):HH:mm:ss}");
        sb.AppendLine();
        sb.AppendLine("Transitions (up to first 25):");
        foreach (var ev in events.Take(25))
        {
            var t = TimeZoneInfo.ConvertTime(ev.TimestampUtc, tz);
            sb.AppendLine($"  {t:HH:mm:ss}  {ev.TargetPlanName ?? "Plan"} ({ev.TargetPowerPlanGuid:D})");
        }
        if (events.Count > 25)
        {
            sb.AppendLine($"  ... and {events.Count - 25} more switch events.");
        }
        return sb.ToString().TrimEnd();
    }

    private static string FormatInlineAudio(string? audioSummary)
    {
        if (string.IsNullOrWhiteSpace(audioSummary))
        {
            return string.Empty;
        }

        var cleaned = audioSummary
            .Replace("Active audio apps (routed/other endpoint): ", "Active audio: ", StringComparison.OrdinalIgnoreCase)
            .Replace("Active audio apps: ", "Active audio: ", StringComparison.OrdinalIgnoreCase);
        return $" · {cleaned}";
    }

    public static string FormatCompactDuration(TimeSpan dur)
    {
        if (dur < TimeSpan.Zero)
        {
            dur = TimeSpan.Zero;
        }

        if (dur.TotalHours >= 1)
        {
            return $"{(int)dur.TotalHours}h {dur.Minutes}m";
        }
        if (dur.TotalMinutes >= 1)
        {
            return $"{(int)dur.TotalMinutes}m";
        }
        return $"{dur.Seconds}s";
    }

    private static double ToDayHour(DateTimeOffset utc, DateTimeOffset dayStartUtc, DateTimeOffset dayEndUtc)
    {
        var totalHours = (dayEndUtc - dayStartUtc).TotalHours;
        if (totalHours <= 0)
        {
            totalHours = 24.0;
        }
        var fraction = (utc - dayStartUtc).TotalHours / totalHours;
        return Math.Clamp(fraction * 24.0, 0.0, 24.0);
    }

    private static string ShortProvider(string provider) =>
        provider switch
        {
            SystemEventParser.ProviderKernelPower => "Kernel-Power",
            SystemEventParser.ProviderPowerTroubleshooter => "Power-Troubleshooter",
            SystemEventParser.ProviderUserModePowerService => "UserModePowerService",
            SystemEventParser.ProviderKernelGeneral => "Kernel-General",
            _ => provider
        };
}
