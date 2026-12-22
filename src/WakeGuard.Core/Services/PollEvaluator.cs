using System.Text.Json;
using WakeGuard.Core.Models;
using WakeGuard.Core.Storage;

namespace WakeGuard.Core.Services;

public sealed record PollEvaluatorOptions
{
    public int GraceBufferSeconds { get; init; } = 60;
    public int SnapshotIdleThresholdSeconds { get; init; } = 300;
    public int SnapshotRetentionDays { get; init; } = 14;
    public int PollIntervalSeconds { get; init; } = 30;
}

public sealed record PollEvaluationResult(
    IReadOnlyList<EvaluatedPowerRequest> EvaluatedRequests,
    bool IsDisplayViolating,
    bool IsSleepViolating,
    long? ActiveDisplayViolationId,
    long? ActiveSleepViolationId,
    bool WroteSnapshot,
    string? SnapshotTriggerReason,
    IReadOnlyList<DriverHardwareIdDrift> DriverHardwareDrifts,
    IReadOnlyDictionary<string, AudioDriverAttribution> AudioAttributions);

/// <summary>
/// Evaluates a single 30 s poll tick: cross-references active power requests against overrides,
/// tracks display/sleep timeout violations with grace buffer, promotes ONLY violating offenders
/// to <c>request_entities</c>, syncs drift/external overrides, and writes lean <c>poll_snapshots</c>.
/// </summary>
public sealed class PollEvaluator
{
    private readonly WakeGuardStore _store;
    private readonly RequestCrossReferencer _crossReferencer;
    private readonly CallerNormalizer _normalizer;
    private volatile PollEvaluatorOptions _options;
    private readonly AudioAttributionService? _audioAttribution;

    public void UpdateOptions(PollEvaluatorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    public (IReadOnlyList<EvaluatedPowerRequest> Evaluated, IReadOnlyDictionary<string, AudioDriverAttribution> AudioAttributions)
        EvaluateRawRequests(
            IReadOnlyList<ParsedPowerRequest> activeRequests,
            IReadOnlyList<ParsedPowerOverride> liveOverrides)
    {
        var evaluated = _crossReferencer.Evaluate(activeRequests, liveOverrides);
        var audioAttributions = _audioAttribution?.AttributeAudioDrivers(evaluated)
                                ?? new Dictionary<string, AudioDriverAttribution>(StringComparer.OrdinalIgnoreCase);
        return (evaluated, audioAttributions);
    }

    private bool _hasPreviousState;
    private DisplayState _previousDisplayState;
    private Guid _previousPlanGuid;
    private DateTimeOffset _firstTickUtc = DateTimeOffset.MinValue;
    private DateTimeOffset? _lastTickUtc;
    private DateTimeOffset _lastWrittenSnapshotUtc = DateTimeOffset.MinValue;
    private string? _lastWrittenSnapshotSignature;
    private readonly Dictionary<string, DateTimeOffset> _lastSeenWrittenUtc = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan LastSeenThrottleInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SnapshotHeartbeatInterval = TimeSpan.FromMinutes(15);

    public PollEvaluator(
        WakeGuardStore store,
        RequestCrossReferencer crossReferencer,
        CallerNormalizer normalizer,
        PollEvaluatorOptions? options = null,
        AudioAttributionService? audioAttribution = null)
    {
        _store = store;
        _crossReferencer = crossReferencer;
        _normalizer = normalizer;
        _options = options ?? new PollEvaluatorOptions();
        _audioAttribution = audioAttribution;
    }

    public PollEvaluationResult EvaluateTick(
        ActivePowerPlanInfo activePlan,
        IdleSnapshot idle,
        DisplayState displayState,
        IReadOnlyList<ParsedPowerRequest> activeRequests,
        IReadOnlyList<ParsedPowerOverride> liveOverrides,
        DateTimeOffset nowUtc,
        bool justResumed = false,
        bool isSelfKeepAwakeActive = false,
        DateTimeOffset? systemBootUtc = null,
        IReadOnlySet<string>? activeMitigatedKeys = null)
    {
        var evaluated = _crossReferencer.Evaluate(activeRequests, liveOverrides);
        if (isSelfKeepAwakeActive)
        {
            evaluated = evaluated
                .Select(r => r.Classification == RequestClassification.Blocking && IsWakeGuardSelfIdentity(r.Identity)
                    ? r with { Classification = RequestClassification.WakeGuardHold }
                    : r)
                .ToList();
        }
        if (activeMitigatedKeys is { Count: > 0 })
        {
            evaluated = evaluated
                .Select(r => r.Classification == RequestClassification.Blocking && IsMitigated(r, activeMitigatedKeys)
                    ? r with { Classification = RequestClassification.TemporarilyOverridden }
                    : r)
                .ToList();
        }
        var audioAttributions = _audioAttribution?.AttributeAudioDrivers(evaluated)
                                ?? new Dictionary<string, AudioDriverAttribution>(StringComparer.OrdinalIgnoreCase);

        // 1. Sync existing managed/blocked entities against live overrides (drift detection),
        //    register unmanaged external overrides, and throttle live LastSeenUtc updates.
        var driverDrifts = SyncOverridesAndDrift(evaluated, liveOverrides, nowUtc);

        // 1b. Close any stale open violations left behind across a reboot, power loss, or offline poll gap.
        var offlineGapThreshold = TimeSpan.FromSeconds(Math.Max(90, _options.PollIntervalSeconds * 3));
        var openViolations = _store.GetOpenViolations();
        var closedStaleAny = false;
        PollSnapshot? cachedLatestSnap = null;
        var loadedLatestSnap = false;
        foreach (var v in openViolations)
        {
            var crossedBoot = systemBootUtc is { } boot && v.StartedUtc < boot;
            var crossedOfflineGap = _lastTickUtc is { } prev
                                    && (nowUtc - prev) > offlineGapThreshold
                                    && v.StartedUtc <= prev;
            if (!crossedBoot && !crossedOfflineGap && _lastTickUtc is null)
            {
                if (!loadedLatestSnap)
                {
                    cachedLatestSnap = _store.GetLatestPollSnapshotBefore(nowUtc);
                    loadedLatestSnap = true;
                }
                if (cachedLatestSnap is not null
                    && (nowUtc - cachedLatestSnap.CapturedUtc) > offlineGapThreshold
                    && v.StartedUtc <= cachedLatestSnap.CapturedUtc)
                {
                    crossedOfflineGap = true;
                }
            }

            if (crossedBoot || crossedOfflineGap)
            {
                var anchorSnap = systemBootUtc is { } b
                    ? _store.GetLatestPollSnapshotBefore(b)
                    : (loadedLatestSnap ? cachedLatestSnap : _store.GetLatestPollSnapshotBefore(nowUtc));
                var clampedEnd = anchorSnap?.CapturedUtc
                                 ?? _lastTickUtc
                                 ?? v.StartedUtc.AddSeconds(Math.Max(0, v.DurationOverTimeoutSec));
                if (systemBootUtc is { } bootBound && clampedEnd > bootBound)
                {
                    clampedEnd = bootBound;
                }
                if (clampedEnd < v.StartedUtc)
                {
                    clampedEnd = v.StartedUtc;
                }
                if (clampedEnd > nowUtc)
                {
                    clampedEnd = nowUtc;
                }

                _store.CloseViolation(v.Id, clampedEnd, ViolationEndReason.SystemOffline);
                closedStaleAny = true;
            }
        }

        if (closedStaleAny)
        {
            openViolations = _store.GetOpenViolations();
        }

        // 2. Check display-off and sleep violation conditions
        var effectiveIdleSec = (int)Math.Floor(idle.EffectiveIdleTime.TotalSeconds);
        var isDisplayViolating = !activePlan.IsDisplayTimeoutNever
                                 && displayState == DisplayState.On
                                 && effectiveIdleSec > activePlan.DisplayTimeoutSeconds + _options.GraceBufferSeconds;

        var isSleepViolating = !activePlan.IsSleepTimeoutNever
                               && effectiveIdleSec > activePlan.SleepTimeoutSeconds + _options.GraceBufferSeconds;

        var planChanged = _hasPreviousState && _previousPlanGuid != activePlan.SchemeGuid;
        var displayStateChanged = _hasPreviousState && _previousDisplayState != displayState;

        var openDisplay = openViolations.FirstOrDefault(v =>
            v.ViolationType is ViolationType.DisplayBlocked or ViolationType.DisplayFailedNoRequest);
        var openSleep = openViolations.FirstOrDefault(v =>
            v.ViolationType is ViolationType.SleepBlocked or ViolationType.SleepFailedNoRequest);

        var displayCulprits = evaluated
            .Where(r => r.Classification == RequestClassification.Blocking
                        && r.Request.Category == PowerRequestCategory.Display)
            .ToList();

        var sleepCulprits = evaluated
            .Where(r => r.Classification == RequestClassification.Blocking
                        && (PowerRequestTypeHelper.ToFlag(r.Request.Category) & PowerRequestTypeHelper.SleepBlockingMask) != 0)
            .ToList();

        if (isSelfKeepAwakeActive)
        {
            if (displayCulprits.Count == 0)
            {
                isDisplayViolating = false;
            }
            if (sleepCulprits.Count == 0)
            {
                isSleepViolating = false;
            }
        }

        long? activeDisplayViolationId = null;
        if (isDisplayViolating)
        {
            var expectedType = displayCulprits.Count > 0
                ? ViolationType.DisplayBlocked
                : ViolationType.DisplayFailedNoRequest;

            activeDisplayViolationId = UpsertViolationEpisode(
                openDisplay,
                expectedType,
                activePlan,
                activePlan.DisplayTimeoutSeconds,
                effectiveIdleSec,
                displayCulprits,
                audioAttributions,
                nowUtc);
        }
        else if (openDisplay is not null)
        {
            var endReason = ResolveEndReason(planChanged, displayState != DisplayState.On, effectiveIdleSec, activePlan.DisplayTimeoutSeconds);
            _store.CloseViolation(openDisplay.Id, nowUtc, endReason);
        }

        long? activeSleepViolationId = null;
        if (isSleepViolating)
        {
            var expectedType = sleepCulprits.Count > 0
                ? ViolationType.SleepBlocked
                : ViolationType.SleepFailedNoRequest;

            activeSleepViolationId = UpsertViolationEpisode(
                openSleep,
                expectedType,
                activePlan,
                activePlan.SleepTimeoutSeconds,
                effectiveIdleSec,
                sleepCulprits,
                audioAttributions,
                nowUtc);
        }
        else if (openSleep is not null)
        {
            var endReason = ResolveEndReason(planChanged, justResumed, effectiveIdleSec, activePlan.SleepTimeoutSeconds);
            _store.CloseViolation(openSleep.Id, nowUtc, endReason);
        }

        // 3. Lean poll_snapshots: coalesce unchanged state writes + 15-minute offline-boundary heartbeat
        var triggerReason = DetermineSnapshotTrigger(
            effectiveIdleSec,
            isDisplayViolating,
            isSleepViolating,
            justResumed,
            displayStateChanged,
            planChanged);

        var currentSignature = BuildSnapshotSignature(displayState, activePlan.SchemeGuid, isDisplayViolating, isSleepViolating, evaluated);
        var shouldWriteSnapshot = false;
        if (triggerReason is not null)
        {
            var isMandatoryTransition = _lastWrittenSnapshotUtc == DateTimeOffset.MinValue
                                        || triggerReason is "Resume" or "PlanChanged" or "DisplayStateChanged";
            var heartbeatDue = (nowUtc - _lastWrittenSnapshotUtc) >= SnapshotHeartbeatInterval;
            var signatureChanged = !string.Equals(currentSignature, _lastWrittenSnapshotSignature, StringComparison.Ordinal);

            if (isMandatoryTransition || signatureChanged || heartbeatDue)
            {
                shouldWriteSnapshot = true;
            }
            else
            {
                triggerReason = null;
            }
        }
        else if (_hasPreviousState)
        {
            var anchor = _lastWrittenSnapshotUtc != DateTimeOffset.MinValue
                ? _lastWrittenSnapshotUtc
                : _firstTickUtc;
            if (anchor != DateTimeOffset.MinValue && (nowUtc - anchor) >= SnapshotHeartbeatInterval)
            {
                triggerReason = "Heartbeat";
                shouldWriteSnapshot = true;
            }
        }

        var wroteSnapshot = false;
        if (shouldWriteSnapshot && triggerReason is not null)
        {
            var activeJson = JsonSerializer.Serialize(evaluated.Select(e => new
            {
                callerType = e.Identity.CallerType.ToString(),
                canonicalKey = e.Identity.CanonicalKey,
                canonicalName = e.Identity.CanonicalName,
                category = e.Request.Category.ToString(),
                classification = e.Classification.ToString()
            }));

            _store.InsertPollSnapshot(new PollSnapshot
            {
                CapturedUtc = nowUtc,
                ActivePlanGuid = activePlan.SchemeGuid,
                ActivePlanName = activePlan.SchemeName,
                DisplayTimeoutSec = activePlan.DisplayTimeoutSeconds,
                SleepTimeoutSec = activePlan.SleepTimeoutSeconds,
                EffectiveIdleSec = effectiveIdleSec,
                DisplayState = displayState,
                ActiveRequestCount = evaluated.Count,
                BlockingRequestCount = evaluated.Count(e => e.Classification == RequestClassification.Blocking),
                ActiveEntitiesJson = activeJson,
                IsDisplayViolating = isDisplayViolating,
                IsSleepViolating = isSleepViolating,
                TriggerReason = triggerReason
            });
            wroteSnapshot = true;
            _lastWrittenSnapshotUtc = nowUtc;
            _lastWrittenSnapshotSignature = currentSignature;
        }

        if (_firstTickUtc == DateTimeOffset.MinValue)
        {
            _firstTickUtc = nowUtc;
        }
        _lastTickUtc = nowUtc;
        _hasPreviousState = true;
        _previousDisplayState = displayState;
        _previousPlanGuid = activePlan.SchemeGuid;

        return new PollEvaluationResult(
            evaluated,
            isDisplayViolating,
            isSleepViolating,
            activeDisplayViolationId,
            activeSleepViolationId,
            wroteSnapshot,
            triggerReason,
            driverDrifts,
            audioAttributions);
    }

    public int PruneOldSnapshots(DateTimeOffset nowUtc)
    {
        var cutoff = nowUtc.AddDays(-_options.SnapshotRetentionDays);
        return _store.PrunePollSnapshotsOlderThan(cutoff);
    }

    private long UpsertViolationEpisode(
        SleepViolation? existingOpen,
        ViolationType expectedType,
        ActivePowerPlanInfo plan,
        uint configuredTimeoutSec,
        int effectiveIdleSec,
        IReadOnlyList<EvaluatedPowerRequest> culprits,
        IReadOnlyDictionary<string, AudioDriverAttribution> audioAttributions,
        DateTimeOffset nowUtc)
    {
        var overTimeout = Math.Max(0, effectiveIdleSec - (int)configuredTimeoutSec);

        long violationId;
        if (existingOpen is not null && existingOpen.ViolationType == expectedType && existingOpen.ActivePlanGuid == plan.SchemeGuid)
        {
            violationId = existingOpen.Id;
            _store.UpdateViolationProgress(violationId, overTimeout, effectiveIdleSec);
        }
        else
        {
            if (existingOpen is not null)
            {
                var closeReason = existingOpen.ActivePlanGuid != plan.SchemeGuid
                    ? ViolationEndReason.PlanChanged
                    : ViolationEndReason.RequestCleared;
                _store.CloseViolation(existingOpen.Id, nowUtc, closeReason);
            }

            violationId = _store.CreateViolation(new SleepViolation
            {
                ViolationType = expectedType,
                StartedUtc = nowUtc,
                DurationOverTimeoutSec = overTimeout,
                MaxIdleSec = effectiveIdleSec,
                ActivePlanGuid = plan.SchemeGuid,
                ActivePlanName = plan.SchemeName,
                ConfiguredTimeoutSec = configuredTimeoutSec
            });
        }

        // Offenders-only promotion: only entities actively blocking past timeout + grace enter request_entities.
        foreach (var group in culprits.GroupBy(c => c.Identity.CanonicalKey, StringComparer.OrdinalIgnoreCase))
        {
            var first = group.First();
            var combinedFlags = group.Aggregate(
                PowerRequestTypeFlags.None,
                (acc, x) => acc | PowerRequestTypeHelper.ToFlag(x.Request.Category));
            var reason = group.Select(g => g.Request.Reason).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));
            var audioSummary = group
                .Select(g => audioAttributions.TryGetValue(g.Request.RawCallerName, out var attr) ? attr.Summary : null)
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

            var entity = PromoteOrUpdateOffender(first.Identity, combinedFlags, reason, nowUtc);
            var isNewCulpritForEpisode = _store.UpsertViolationCulprit(violationId, entity.Id, combinedFlags, reason, audioSummary);

            if (isNewCulpritForEpisode)
            {
                entity.TotalViolationCount += 1;
                entity.LastViolationUtc = nowUtc;
                _store.UpsertEntity(entity);
            }
        }

        return violationId;
    }

    private RequestEntity PromoteOrUpdateOffender(
        NormalizedCallerIdentity identity,
        PowerRequestTypeFlags blockingFlags,
        string? reason,
        DateTimeOffset nowUtc)
    {
        var existing = _store.GetEntityByCanonicalKey(identity.CanonicalKey, includeInstances: false);
        RequestEntity entity;

        if (existing is null)
        {
            entity = _store.UpsertEntity(new RequestEntity
            {
                CallerType = identity.CallerType,
                CanonicalName = identity.CanonicalName,
                CanonicalKey = identity.CanonicalKey,
                ResolvedPath = identity.ResolvedWin32Path,
                Status = EntityStatus.Unblocked,
                IsManaged = false,
                IsDrifted = false,
                DesiredOverrideTypes = PowerRequestTypeFlags.None,
                LastObservedOverrideTypes = PowerRequestTypeFlags.None,
                ObservedRequestTypes = blockingFlags,
                LastReason = reason,
                DateAddedUtc = nowUtc,
                FirstSeenUtc = nowUtc,
                LastSeenUtc = nowUtc,
                LastViolationUtc = nowUtc,
                TotalViolationCount = 0
            });
        }
        else
        {
            existing.ResolvedPath ??= identity.ResolvedWin32Path;
            existing.ObservedRequestTypes |= blockingFlags;
            if (!string.IsNullOrWhiteSpace(reason))
            {
                existing.LastReason = reason;
            }
            existing.LastSeenUtc = nowUtc;
            existing.LastViolationUtc = nowUtc;
            entity = _store.UpsertEntity(existing);
        }

        _store.UpsertEntityInstance(
            entity.Id,
            identity.RawCallerName,
            identity.HardwareInstanceId,
            identity.ResolvedWin32Path,
            isOverrideActive: null,
            observedUtc: nowUtc,
            incrementSeenCount: true);

        return entity;
    }

    private List<DriverHardwareIdDrift> SyncOverridesAndDrift(
        IReadOnlyList<EvaluatedPowerRequest> evaluated,
        IReadOnlyList<ParsedPowerOverride> liveOverrides,
        DateTimeOffset nowUtc)
    {
        var drifts = new List<DriverHardwareIdDrift>();
        var entities = _store.GetEntitiesOrdered(includeInstances: true);
        var byCanonicalKey = entities.ToDictionary(e => e.CanonicalKey, StringComparer.OrdinalIgnoreCase);

        var overridesByKey = liveOverrides
            .GroupBy(o => _normalizer.Normalize(o.CallerType, o.RawCallerName).CanonicalKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        // Register external unmanaged Windows overrides if not yet tracked
        foreach (var (canonicalKey, ovList) in overridesByKey)
        {
            if (byCanonicalKey.ContainsKey(canonicalKey))
            {
                continue;
            }

            var first = ovList[0];
            var identity = _normalizer.Normalize(first.CallerType, first.RawCallerName);
            var combinedFlags = ovList.Aggregate(PowerRequestTypeFlags.None, (acc, o) => acc | o.RequestTypes);

            var created = _store.UpsertEntity(new RequestEntity
            {
                CallerType = identity.CallerType,
                CanonicalName = identity.CanonicalName,
                CanonicalKey = identity.CanonicalKey,
                ResolvedPath = identity.ResolvedWin32Path,
                Status = EntityStatus.External,
                IsManaged = false,
                IsDrifted = false,
                DesiredOverrideTypes = PowerRequestTypeFlags.None,
                LastObservedOverrideTypes = combinedFlags,
                ObservedRequestTypes = PowerRequestTypeFlags.None,
                DateAddedUtc = nowUtc,
                FirstSeenUtc = nowUtc,
                LastSeenUtc = nowUtc
            });

            foreach (var ov in ovList)
            {
                var instNorm = _normalizer.Normalize(ov.CallerType, ov.RawCallerName);
                _store.UpsertEntityInstance(
                    created.Id,
                    ov.RawCallerName,
                    instNorm.HardwareInstanceId,
                    instNorm.ResolvedWin32Path,
                    isOverrideActive: true,
                    observedUtc: nowUtc,
                    incrementSeenCount: false);
            }

            byCanonicalKey[canonicalKey] = created;
        }

        // Check existing entities for override drift or driver hardware-ID drift
        foreach (var entity in entities)
        {
            overridesByKey.TryGetValue(entity.CanonicalKey, out var matchingOverrides);
            var observedFlags = matchingOverrides is { Count: > 0 }
                ? matchingOverrides.Aggregate(PowerRequestTypeFlags.None, (acc, o) => acc | o.RequestTypes)
                : PowerRequestTypeFlags.None;

            if (entity.Status == EntityStatus.Blocked)
            {
                var newBlockingDriverNames = entity.CallerType == CallerType.Driver
                    ? evaluated
                        .Where(r => r.Classification == RequestClassification.Blocking
                                    && string.Equals(r.Identity.CanonicalKey, entity.CanonicalKey, StringComparison.OrdinalIgnoreCase))
                        .Select(r => r.Request.RawCallerName)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList()
                    : [];

                var hasMissingDesiredFlags = entity.DesiredOverrideTypes != PowerRequestTypeFlags.None
                                             && (observedFlags & entity.DesiredOverrideTypes) != entity.DesiredOverrideTypes;
                var nowDrifted = hasMissingDesiredFlags || newBlockingDriverNames.Count > 0;

                if (newBlockingDriverNames.Count > 0)
                {
                    var staleIds = (matchingOverrides ?? [])
                        .Select(o => o.RawCallerName)
                        .Where(raw => !newBlockingDriverNames.Contains(raw, StringComparer.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    drifts.Add(new DriverHardwareIdDrift(entity.Id, entity.CanonicalName, newBlockingDriverNames, staleIds));
                }

                if (nowDrifted != entity.IsDrifted || observedFlags != entity.LastObservedOverrideTypes)
                {
                    var becameDrifted = !entity.IsDrifted && nowDrifted;
                    entity.IsDrifted = nowDrifted;
                    entity.LastObservedOverrideTypes = observedFlags;
                    _store.UpsertEntity(entity);

                    if (becameDrifted)
                    {
                        _store.AppendChangeLog(new ChangeLogEntry
                        {
                            TimestampUtc = nowUtc,
                            ActionType = ChangeActionType.DriftDetected,
                            EntityId = entity.Id,
                            TargetDescription = $"{entity.CallerType}: {entity.CanonicalName}",
                            PreviousValue = PowerRequestTypeHelper.FormatFlags(entity.DesiredOverrideTypes),
                            NewValue = newBlockingDriverNames.Count > 0
                                ? $"New hardware ID blocking: {string.Join(", ", newBlockingDriverNames)}"
                                : PowerRequestTypeHelper.FormatFlags(observedFlags),
                            Succeeded = true,
                            Initiator = ChangeInitiator.DriftMonitor
                        });
                    }
                }
            }
            else if (observedFlags != entity.LastObservedOverrideTypes)
            {
                entity.LastObservedOverrideTypes = observedFlags;
                _store.UpsertEntity(entity);
            }
        }

        // Throttled live LastSeenUtc updates for already-tracked entities currently present in activeRequests.
        foreach (var canonicalKey in evaluated
                     .Select(e => e.Identity.CanonicalKey)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!byCanonicalKey.TryGetValue(canonicalKey, out var tracked) || nowUtc <= tracked.LastSeenUtc)
            {
                continue;
            }

            if (_lastSeenWrittenUtc.TryGetValue(canonicalKey, out var lastWritten)
                && (nowUtc - lastWritten) < LastSeenThrottleInterval)
            {
                continue;
            }

            _store.UpdateEntityLastSeen(tracked.Id, nowUtc);
            tracked.LastSeenUtc = nowUtc;
            _lastSeenWrittenUtc[canonicalKey] = nowUtc;
        }

        return drifts;
    }

    private static string BuildSnapshotSignature(
        DisplayState displayState,
        Guid schemeGuid,
        bool isDisplayViolating,
        bool isSleepViolating,
        IReadOnlyList<EvaluatedPowerRequest> evaluated)
    {
        var reqPart = evaluated.Count == 0
            ? string.Empty
            : string.Join(
                ";",
                evaluated
                    .Select(e => $"{e.Identity.CanonicalKey}|{e.Request.Category}|{e.Classification}")
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
        return $"{displayState}|{schemeGuid:D}|{isDisplayViolating}|{isSleepViolating}|{reqPart}";
    }

    private static bool IsMitigated(EvaluatedPowerRequest request, IReadOnlySet<string> activeMitigatedKeys) =>
        activeMitigatedKeys.Contains(request.Identity.CanonicalKey)
        || activeMitigatedKeys.Contains(request.Identity.CanonicalName)
        || activeMitigatedKeys.Contains(request.Request.RawCallerName);

    private static ViolationEndReason ResolveEndReason(
        bool planChanged,
        bool stateOrSleepTrigger,
        int effectiveIdleSec,
        uint timeoutSec)
    {
        if (planChanged)
        {
            return ViolationEndReason.PlanChanged;
        }

        if (stateOrSleepTrigger)
        {
            return ViolationEndReason.UserActivity;
        }

        if (timeoutSec > 0 && effectiveIdleSec < timeoutSec)
        {
            return ViolationEndReason.UserActivity;
        }

        return ViolationEndReason.RequestCleared;
    }

    private string? DetermineSnapshotTrigger(
        int effectiveIdleSec,
        bool isDisplayViolating,
        bool isSleepViolating,
        bool justResumed,
        bool displayStateChanged,
        bool planChanged)
    {
        if (isDisplayViolating || isSleepViolating)
        {
            return "Violation";
        }

        if (justResumed)
        {
            return "Resume";
        }

        if (planChanged)
        {
            return "PlanChanged";
        }

        if (displayStateChanged)
        {
            return "DisplayStateChanged";
        }

        if (effectiveIdleSec > _options.SnapshotIdleThresholdSeconds)
        {
            return "IdleOver5Min";
        }

        return null;
    }

    public static bool IsWakeGuardSelfIdentity(NormalizedCallerIdentity identity)
    {
        var name = identity.CanonicalName ?? string.Empty;
        var raw = identity.RawCallerName ?? string.Empty;
        var path = identity.ResolvedWin32Path ?? string.Empty;
        return name.Contains("WakeGuard", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("WakeGuard", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("\\WakeGuard.App.exe", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("\\WakeGuard.exe", StringComparison.OrdinalIgnoreCase);
    }
}
