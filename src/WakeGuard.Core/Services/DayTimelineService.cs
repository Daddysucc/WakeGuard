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
        var powerActions = _store.GetChangeLogInRange(startUtc.AddHours(-24), endUtc, ChangeActionType.PowerActionExecuted);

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

        return BuildTimeline(localDate, tz, snapshots, violations, events, DateTimeOffset.UtcNow, eventLogWarning, powerActions);
    }

    public static (DateTimeOffset StartUtc, DateTimeOffset EndUtc) GetLocalDayUtcBounds(DateOnly localDate, TimeZoneInfo tz)
    {
        var localStart = localDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var localEnd = localDate.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

        return (ConvertLocalWallTimeToUtc(localStart, tz), ConvertLocalWallTimeToUtc(localEnd, tz));
    }

    private static DateTimeOffset ConvertLocalWallTimeToUtc(DateTime localUnspecified, TimeZoneInfo tz)
    {
        var unspecified = DateTime.SpecifyKind(localUnspecified, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(unspecified))
        {
            var probe = unspecified;
            for (var step = 0; step < 16 && tz.IsInvalidTime(probe); step++)
            {
                probe = probe.AddMinutes(15);
            }
            if (!tz.IsInvalidTime(probe))
            {
                return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(probe, tz), TimeSpan.Zero);
            }
            return new DateTimeOffset(unspecified, tz.GetUtcOffset(unspecified)).ToUniversalTime();
        }

        if (tz.IsAmbiguousTime(unspecified))
        {
            var earlierOffset = tz.GetAmbiguousTimeOffsets(unspecified).Max();
            return new DateTimeOffset(unspecified, earlierOffset).ToUniversalTime();
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(unspecified, tz), TimeSpan.Zero);
    }

    public static DayTimelineResult BuildTimeline(
        DateOnly localDate,
        TimeZoneInfo tz,
        IReadOnlyList<PollSnapshot> snapshots,
        IReadOnlyList<SleepViolation> violations,
        IReadOnlyList<NormalizedSystemEvent> events,
        DateTimeOffset nowUtc,
        string? eventLogWarning = null,
        IReadOnlyList<ChangeLogEntry>? powerActions = null)
    {
        var (dayStartUtc, dayEndUtc) = GetLocalDayUtcBounds(localDate, tz);
        var plainEntries = new List<TimelineEntry>();
        var rawEntries = new List<TimelineEntry>();
        var barSegments = new List<TimelineBarSegment>();

        // 1. Raw Event Log entries for Technical View + authoritative S3 / S0ix / PowerAction / Powered-Off spans first
        //    so violations and DisplayOff spans can be cleanly clipped against sleep and powered-off boundaries.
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

        var offlineOrSleepSpans = BuildPlainEventEntriesAndBar(
            orderedEvents,
            powerActions ?? [],
            dayStartUtc,
            dayEndUtc,
            nowUtc,
            tz,
            plainEntries,
            barSegments);

        // 2. Violations (shared by Plain View and Technical View), clipped against sleep / powered-off spans
        var collapsedViolations = CollapseContiguousViolations(violations, nowUtc);
        var violIdx = 0;
        foreach (var span in collapsedViolations)
        {
            var category = span.ViolationType is ViolationType.DisplayBlocked or ViolationType.DisplayFailedNoRequest
                ? TimelineCategory.DisplayBlocked
                : TimelineCategory.SleepBlocked;

            var effectiveEnd = span.EndedUtc ?? (nowUtc < dayEndUtc ? nowUtc : dayEndUtc);
            var outerStart = span.StartedUtc < dayStartUtc ? dayStartUtc : span.StartedUtc;
            var outerEnd = effectiveEnd > dayEndUtc ? dayEndUtc : effectiveEnd;
            var clippedSpans = outerEnd > outerStart
                ? SubtractIntervals(outerStart, outerEnd, offlineOrSleepSpans)
                : [];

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

            foreach (var (clampedStart, clampedEnd) in clippedSpans)
            {
                violIdx++;
                var key = $"viol:{violIdx}:{clampedStart.UtcTicks}";
                var duration = clampedEnd - clampedStart;

                var startLocal = TimeZoneInfo.ConvertTime(clampedStart, tz);
                var endLocal = TimeZoneInfo.ConvertTime(clampedEnd, tz);
                var durLabel = FormatCompactDuration(duration);

                var isStillOngoing = span.EndedUtc is null && clampedEnd == outerEnd;
                var (title, headline) = BuildViolationHeadline(
                    span.ViolationType,
                    startLocal,
                    endLocal,
                    durLabel,
                    culpritNames,
                    requestTypes,
                    audioSummary,
                    isStillOngoing);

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
                    detailsParts.Add($"Ended: {FormatEndReason(endReason)}");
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

        // 3. Display-off spans and state transitions from poll_snapshots, clipped against sleep / powered-off spans
        BuildSnapshotTransitions(snapshots, dayStartUtc, dayEndUtc, tz, offlineOrSleepSpans, plainEntries, rawEntries, barSegments);

        var sortedPlain = plainEntries.OrderBy(e => e.StartUtc).ThenBy(e => e.Category).ToList();
        var sortedRaw = rawEntries.OrderBy(e => e.StartUtc).ThenBy(e => e.Category).ToList();

        return new DayTimelineResult(localDate, sortedPlain, barSegments, eventLogWarning, sortedRaw);
    }

    private static List<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)> BuildPlainEventEntriesAndBar(
        IReadOnlyList<NormalizedSystemEvent> orderedEvents,
        IReadOnlyList<ChangeLogEntry> powerActions,
        DateTimeOffset dayStartUtc,
        DateTimeOffset dayEndUtc,
        DateTimeOffset nowUtc,
        TimeZoneInfo tz,
        List<TimelineEntry> plainEntries,
        List<TimelineBarSegment> barSegments)
    {
        var consumedIndices = new HashSet<int>();
        var offlineOrSleepSpans = new List<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)>();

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
            offlineOrSleepSpans.Add((clampedStart, clampedEnd));
        }

        // A2. Modern Standby (S0ix): KP 506 -> KP 507
        for (var i = 0; i < orderedEvents.Count; i++)
        {
            if (consumedIndices.Contains(i)) continue;
            var ev = orderedEvents[i];
            if (ev.ProviderName != SystemEventParser.ProviderKernelPower || ev.EventId != 506) continue;

            for (var j = i + 1; j < orderedEvents.Count; j++)
            {
                if (consumedIndices.Contains(j)) continue;
                var next = orderedEvents[j];
                if (next.ProviderName == SystemEventParser.ProviderKernelGeneral && next.EventId is 12 or 13)
                {
                    break;
                }
                if (next.ProviderName == SystemEventParser.ProviderKernelPower && next.EventId == 506)
                {
                    break;
                }
                if (next.ProviderName == SystemEventParser.ProviderKernelPower
                    && next.EventId == 507
                    && (next.TimestampUtc - ev.TimestampUtc) > TimeSpan.FromSeconds(5))
                {
                    consumedIndices.Add(i);
                    consumedIndices.Add(j);

                    var clampedStart = ev.TimestampUtc < dayStartUtc ? dayStartUtc : ev.TimestampUtc;
                    var clampedEnd = next.TimestampUtc > dayEndUtc ? dayEndUtc : next.TimestampUtc;
                    if (clampedEnd <= clampedStart)
                    {
                        break;
                    }

                    sleepMergeIdx++;
                    var key = $"s0ix:{sleepMergeIdx}:{clampedStart.UtcTicks}";
                    var dur = next.TimestampUtc - ev.TimestampUtc;
                    var durLabel = FormatCompactDuration(dur);
                    var wakeReason = next.WakeSource ?? "Modern Standby wake";
                    var startLocal = TimeZoneInfo.ConvertTime(clampedStart, tz);
                    var endLocal = TimeZoneInfo.ConvertTime(clampedEnd, tz);
                    var tooltip = $"Modern Standby {startLocal:HH:mm} → {endLocal:HH:mm} ({durLabel}) · {wakeReason}";

                    plainEntries.Add(new TimelineEntry(
                        clampedStart,
                        clampedEnd,
                        TimelineCategory.SleepResume,
                        $"Slept {durLabel}",
                        $"Slept {durLabel}",
                        $"Modern Standby (S0ix) · Woken by {wakeReason}",
                        dur,
                        null, null, null, null,
                        "Modern Standby",
                        506,
                        TechnicalDetails: FormatGroupedEventsTechnicalDetails("Modern Standby (S0ix) Span (KP 506 → KP 507)", [ev, next], tz),
                        EntryKey: key));

                    barSegments.Add(new TimelineBarSegment(
                        ToDayHour(clampedStart, dayStartUtc, dayEndUtc),
                        ToDayHour(clampedEnd, dayStartUtc, dayEndUtc),
                        IsMarker: false,
                        TimelineCategory.SleepResume,
                        "Sleep",
                        tooltip,
                        LinkedEntryKey: key));
                    offlineOrSleepSpans.Add((clampedStart, clampedEnd));
                    break;
                }
            }
        }

        // A3. Fallback: unpaired KP 42 -> KP 107 where PT 1 was absent and KP 107 is genuinely later (> 10s)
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
                    var cs = ev.TimestampUtc < dayStartUtc ? dayStartUtc : ev.TimestampUtc;
                    var ce = next.TimestampUtc > dayEndUtc ? dayEndUtc : next.TimestampUtc;
                    if (ce > cs) offlineOrSleepSpans.Add((cs, ce));
                    break;
                }
            }
        }

        // A4. Pair WakeGuard PowerActionExecuted (Sleep/Hibernate) and unconsumed KP 42/506 with cold boot (KG 12) or wake.
        var sleepPowerActions = powerActions
            .Where(IsSleepOrHibernateAction)
            .OrderBy(a => a.TimestampUtc)
            .ToList();

        foreach (var act in sleepPowerActions)
        {
            if (IsCoveredBySpan(offlineOrSleepSpans, act.TimestampUtc, TimeSpan.FromMinutes(2)))
            {
                continue;
            }

            var wakeIdx = FindNextWakeOrBootIndex(orderedEvents, act.TimestampUtc);
            if (wakeIdx < 0)
            {
                continue;
            }

            var wakeEv = orderedEvents[wakeIdx];
            var clampedStart = act.TimestampUtc < dayStartUtc ? dayStartUtc : act.TimestampUtc;
            var clampedEnd = wakeEv.TimestampUtc > dayEndUtc ? dayEndUtc : wakeEv.TimestampUtc;
            if (clampedEnd <= clampedStart)
            {
                continue;
            }

            sleepMergeIdx++;
            var key = $"sleep-act:{sleepMergeIdx}:{clampedStart.UtcTicks}";
            var dur = wakeEv.TimestampUtc - act.TimestampUtc;
            var durLabel = FormatCompactDuration(dur);
            var isColdBoot = wakeEv.ProviderName == SystemEventParser.ProviderKernelGeneral && wakeEv.EventId == 12;
            var endDesc = isColdBoot ? "Cold boot" : "Resumed";
            var startLocal = TimeZoneInfo.ConvertTime(clampedStart, tz);
            var endLocal = TimeZoneInfo.ConvertTime(clampedEnd, tz);
            var tooltip = $"Asleep/Off {startLocal:HH:mm} → {endLocal:HH:mm} ({durLabel}) · {act.TargetDescription} → {endDesc}";

            plainEntries.Add(new TimelineEntry(
                clampedStart,
                clampedEnd,
                TimelineCategory.SleepResume,
                $"Slept {durLabel}",
                $"Slept {durLabel}",
                $"{act.TargetDescription} · {endDesc}",
                dur,
                null, null, null, null,
                "WakeGuard Action",
                EventId: null,
                TechnicalDetails: $"Action: {act.TargetDescription} ({act.NewValue})\nStart (UTC): {act.TimestampUtc.ToUniversalTime():O}\nEnd Event: {ShortProvider(wakeEv.ProviderName)} {wakeEv.EventId}\nEnd (UTC): {wakeEv.TimestampUtc.ToUniversalTime():O}",
                EntryKey: key));

            barSegments.Add(new TimelineBarSegment(
                ToDayHour(clampedStart, dayStartUtc, dayEndUtc),
                ToDayHour(clampedEnd, dayStartUtc, dayEndUtc),
                IsMarker: false,
                TimelineCategory.SleepResume,
                "Sleep",
                tooltip,
                LinkedEntryKey: key));
            offlineOrSleepSpans.Add((clampedStart, clampedEnd));
        }

        for (var i = 0; i < orderedEvents.Count; i++)
        {
            if (consumedIndices.Contains(i)) continue;
            var ev = orderedEvents[i];
            if (ev.ProviderName != SystemEventParser.ProviderKernelPower || ev.EventId is not (42 or 506)) continue;
            if (IsCoveredBySpan(offlineOrSleepSpans, ev.TimestampUtc, TimeSpan.FromMinutes(2))) continue;

            var wakeIdx = FindNextWakeOrBootIndex(orderedEvents, ev.TimestampUtc);
            if (wakeIdx < 0) continue;
            var wakeEv = orderedEvents[wakeIdx];
            if ((wakeEv.TimestampUtc - ev.TimestampUtc) <= TimeSpan.FromSeconds(10)) continue;

            consumedIndices.Add(i);
            var clampedStart = ev.TimestampUtc < dayStartUtc ? dayStartUtc : ev.TimestampUtc;
            var clampedEnd = wakeEv.TimestampUtc > dayEndUtc ? dayEndUtc : wakeEv.TimestampUtc;
            if (clampedEnd <= clampedStart) continue;

            sleepMergeIdx++;
            var key = $"sleep-boot:{sleepMergeIdx}:{clampedStart.UtcTicks}";
            var dur = wakeEv.TimestampUtc - ev.TimestampUtc;
            var durLabel = FormatCompactDuration(dur);
            var isColdBoot = wakeEv.ProviderName == SystemEventParser.ProviderKernelGeneral && wakeEv.EventId == 12;
            var endDesc = isColdBoot ? "Cold boot" : "Resumed";
            var startLocal = TimeZoneInfo.ConvertTime(clampedStart, tz);
            var endLocal = TimeZoneInfo.ConvertTime(clampedEnd, tz);

            plainEntries.Add(new TimelineEntry(
                clampedStart,
                clampedEnd,
                TimelineCategory.SleepResume,
                $"Slept {durLabel}",
                $"Slept {durLabel}",
                $"{ev.Summary} · {endDesc}",
                dur,
                null, null, null, null,
                ShortProvider(ev.ProviderName),
                ev.EventId,
                TechnicalDetails: FormatGroupedEventsTechnicalDetails($"Sleep/Standby to {endDesc}", [ev, wakeEv], tz),
                EntryKey: key));

            barSegments.Add(new TimelineBarSegment(
                ToDayHour(clampedStart, dayStartUtc, dayEndUtc),
                ToDayHour(clampedEnd, dayStartUtc, dayEndUtc),
                IsMarker: false,
                TimelineCategory.SleepResume,
                "Sleep",
                $"Asleep {startLocal:HH:mm} → {endLocal:HH:mm} ({durLabel}) · {endDesc}",
                LinkedEntryKey: key));
            offlineOrSleepSpans.Add((clampedStart, clampedEnd));
        }

        // B. Powered Off spans: Kernel-General 13 (shutdown) -> Kernel-General 12 (boot)
        BuildPoweredOffBarSegments(orderedEvents, dayStartUtc, dayEndUtc, nowUtc, tz, barSegments, offlineOrSleepSpans);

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
        return offlineOrSleepSpans;
    }

    private static bool IsSleepOrHibernateAction(ChangeLogEntry entry)
    {
        if (!entry.Succeeded || entry.ActionType != ChangeActionType.PowerActionExecuted)
        {
            return false;
        }

        var val = entry.NewValue ?? string.Empty;
        return string.Equals(val, nameof(PowerCompletionAction.Sleep), StringComparison.OrdinalIgnoreCase)
               || string.Equals(val, nameof(PowerCompletionAction.Hibernate), StringComparison.OrdinalIgnoreCase);
    }

    private static int FindNextWakeOrBootIndex(IReadOnlyList<NormalizedSystemEvent> orderedEvents, DateTimeOffset afterUtc)
    {
        for (var i = 0; i < orderedEvents.Count; i++)
        {
            var ev = orderedEvents[i];
            if (ev.TimestampUtc <= afterUtc)
            {
                continue;
            }
            if (ev.ProviderName == SystemEventParser.ProviderKernelGeneral && ev.EventId == 13)
            {
                return -1;
            }
            if ((ev.ProviderName == SystemEventParser.ProviderKernelGeneral && ev.EventId == 12)
                || (ev.ProviderName == SystemEventParser.ProviderKernelPower && ev.EventId is 107 or 507)
                || (ev.ProviderName == SystemEventParser.ProviderPowerTroubleshooter && ev.EventId == 1))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsCoveredBySpan(
        IReadOnlyList<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)> spans,
        DateTimeOffset ts,
        TimeSpan tolerance)
    {
        foreach (var (s, e) in spans)
        {
            if (ts >= s - tolerance && ts <= e + tolerance)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasOverlap(
        IReadOnlyList<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)> spans,
        DateTimeOffset startUtc,
        DateTimeOffset endUtc)
    {
        foreach (var (s, e) in spans)
        {
            if (s < endUtc && e > startUtc)
            {
                return true;
            }
        }
        return false;
    }

    private static List<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)> SubtractIntervals(
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        IReadOnlyList<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)> exclusions)
    {
        if (endUtc <= startUtc)
        {
            return [];
        }

        var relevant = exclusions
            .Where(x => x.EndUtc > startUtc && x.StartUtc < endUtc)
            .OrderBy(x => x.StartUtc)
            .ToList();
        if (relevant.Count == 0)
        {
            return [(startUtc, endUtc)];
        }

        var result = new List<(DateTimeOffset, DateTimeOffset)>();
        var cursor = startUtc;
        foreach (var (exStart, exEnd) in relevant)
        {
            if (exStart > cursor)
            {
                var pieceEnd = exStart < endUtc ? exStart : endUtc;
                if ((pieceEnd - cursor) >= TimeSpan.FromSeconds(5))
                {
                    result.Add((cursor, pieceEnd));
                }
            }
            if (exEnd > cursor)
            {
                cursor = exEnd;
            }
            if (cursor >= endUtc)
            {
                break;
            }
        }

        if (cursor < endUtc && (endUtc - cursor) >= TimeSpan.FromSeconds(5))
        {
            result.Add((cursor, endUtc));
        }

        return result;
    }

    private static void BuildPoweredOffBarSegments(
        IReadOnlyList<NormalizedSystemEvent> orderedEvents,
        DateTimeOffset dayStartUtc,
        DateTimeOffset dayEndUtc,
        DateTimeOffset nowUtc,
        TimeZoneInfo tz,
        List<TimelineBarSegment> barSegments,
        List<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)> offlineOrSleepSpans)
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

        // If the very first KG 12/13 event of the day is a boot (KG 12) and no substantive events preceded it
        // (ignoring early-boot bursts logged within 60s before KG 12), the PC was powered off from 00:00 until boot.
        var first = bootShutdownEvents[0];
        var earlyBootFloor = first.ev.TimestampUtc - TimeSpan.FromSeconds(60);
        if (first.ev.EventId == 12
            && !orderedEvents.Any(e => e.TimestampUtc < earlyBootFloor)
            && !HasOverlap(offlineOrSleepSpans, dayStartUtc, first.ev.TimestampUtc))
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
                offlineOrSleepSpans.Add((dayStartUtc, first.ev.TimestampUtc));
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
                    offlineOrSleepSpans.Add((start, ev.TimestampUtc));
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
                offlineOrSleepSpans.Add((trailingOff, end));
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
        IReadOnlyList<(DateTimeOffset StartUtc, DateTimeOffset EndUtc)> offlineOrSleepSpans,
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
                    foreach (var (cs, ce) in SubtractIntervals(offStart, snap.CapturedUtc, offlineOrSleepSpans))
                    {
                        AddDisplayOffSpan(cs, ce, dayStartUtc, dayEndUtc, tz, plainEntries, rawEntries, barSegments);
                    }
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
                foreach (var (cs, ce) in SubtractIntervals(openOff, lastSnapTs, offlineOrSleepSpans))
                {
                    AddDisplayOffSpan(cs, ce, dayStartUtc, dayEndUtc, tz, plainEntries, rawEntries, barSegments);
                }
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
        if (span.EndReason is { } er) sb.AppendLine($"End Reason:    {FormatEndReason(er)}");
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

    private static string FormatEndReason(ViolationEndReason reason) =>
        reason switch
        {
            ViolationEndReason.SystemOffline => "System offline / rebooted",
            _ => reason.ToString()
        };

    private static string ShortProvider(string provider) =>
        provider switch
        {
            SystemEventParser.ProviderKernelPower => "Kernel-Power",
            SystemEventParser.ProviderPowerTroubleshooter => "Power-Troubleshooter",
            SystemEventParser.ProviderUserModePowerService => "UserModePowerService",
            SystemEventParser.ProviderKernelGeneral => "Kernel-General",
            SystemEventParser.ProviderEventLog => "EventLog",
            _ => provider
        };
}
