using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Storage;

namespace WakeGuard.Core.Services;

public sealed record OverrideOperationResult(
    bool Succeeded,
    RequestEntity? Entity,
    string? ErrorMessage = null);

public sealed record DeleteEntityResult(
    bool Deleted,
    string? ErrorMessage = null);

/// <summary>
/// Manages persistent <c>powercfg /requestsoverride</c> state with read-back verification,
/// driver hardware-ID drift handling, and append-only audit logging.
/// </summary>
public sealed class OverrideManagementService
{
    private readonly WakeGuardStore _store;
    private readonly IProcessRunner _runner;
    private readonly PowerOverridesParser _overridesParser;
    private readonly CallerNormalizer _normalizer;
    private readonly IOverrideRegistryReader? _overrideRegistryReader;

    public event EventHandler<(string CanonicalKey, string CanonicalName)>? EntityLeftAllowed;

    public OverrideManagementService(
        WakeGuardStore store,
        IProcessRunner runner,
        PowerOverridesParser overridesParser,
        CallerNormalizer normalizer,
        IOverrideRegistryReader? overrideRegistryReader = null)
    {
        _store = store;
        _runner = runner;
        _overridesParser = overridesParser;
        _normalizer = normalizer;
        _overrideRegistryReader = overrideRegistryReader;
    }

    public async Task<OverrideOperationResult> BlockAsync(
        long entityId,
        PowerRequestTypeFlags types,
        ChangeInitiator initiator,
        DateTimeOffset nowUtc,
        string? specificDriverRawName = null,
        CancellationToken cancellationToken = default)
    {
        var entity = _store.GetEntityById(entityId, includeInstances: true)
                     ?? throw new KeyNotFoundException($"Entity {entityId} was not found.");

        if (PowerRequestTypeHelper.ContainsNonOverridable(types))
        {
            throw new ArgumentException(
                "PERFBOOST and ACTIVELOCKSCREEN are not accepted by powercfg /requestsoverride.",
                nameof(types));
        }

        var filtered = PowerRequestTypeHelper.FilterOverridable(types);
        if (filtered == PowerRequestTypeFlags.None)
        {
            throw new ArgumentException("At least one overridable request type must be selected.", nameof(types));
        }

        var targetRawName = ResolveTargetRawName(entity, specificDriverRawName);
        var command = CommandBuilder.BuildSetOverride(entity.CallerType, targetRawName, filtered);
        var cmdLog = CommandBuilder.FormatForLog(command);

        var prevValue = PowerRequestTypeHelper.FormatFlags(entity.LastObservedOverrideTypes);
        var runResult = await _runner.RunAsync(command, cancellationToken).ConfigureAwait(false);
        if (!runResult.IsSuccess)
        {
            var err = string.IsNullOrWhiteSpace(runResult.StandardError)
                ? $"powercfg exited with code {runResult.ExitCode}."
                : runResult.StandardError.Trim();
            _store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = nowUtc,
                ActionType = entity.LastObservedOverrideTypes == PowerRequestTypeFlags.None
                    ? ChangeActionType.OverrideAdded
                    : ChangeActionType.OverrideUpdated,
                EntityId = entity.Id,
                TargetDescription = $"{entity.CallerType}: {targetRawName}",
                PreviousValue = prevValue,
                NewValue = PowerRequestTypeHelper.FormatFlags(filtered),
                CommandExecuted = cmdLog,
                ExitCode = runResult.ExitCode,
                Succeeded = false,
                ErrorMessage = err,
                Initiator = initiator
            });
            return new OverrideOperationResult(false, entity, err);
        }

        var (liveOk, liveOverrides, liveErr) = await TryQueryLiveOverridesAsync(cancellationToken).ConfigureAwait(false);
        if (!liveOk)
        {
            var verifyErr = $"Read-back verification failed: {liveErr}";
            _store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = nowUtc,
                ActionType = entity.LastObservedOverrideTypes == PowerRequestTypeFlags.None
                    ? ChangeActionType.OverrideAdded
                    : ChangeActionType.OverrideUpdated,
                EntityId = entity.Id,
                TargetDescription = $"{entity.CallerType}: {targetRawName}",
                PreviousValue = prevValue,
                NewValue = PowerRequestTypeHelper.FormatFlags(filtered),
                CommandExecuted = cmdLog,
                ExitCode = runResult.ExitCode,
                Succeeded = false,
                ErrorMessage = verifyErr,
                Initiator = initiator
            });
            return new OverrideOperationResult(false, entity, verifyErr);
        }

        var verified = liveOverrides.FirstOrDefault(o =>
            o.CallerType == entity.CallerType
            && string.Equals(o.RawCallerName.Trim(), targetRawName.Trim(), StringComparison.OrdinalIgnoreCase));

        if (verified is null || (verified.RequestTypes & filtered) != filtered)
        {
            const string verifyErr = "Read-back verification failed: override did not appear in powercfg /requestsoverride.";
            _store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = nowUtc,
                ActionType = entity.LastObservedOverrideTypes == PowerRequestTypeFlags.None
                    ? ChangeActionType.OverrideAdded
                    : ChangeActionType.OverrideUpdated,
                EntityId = entity.Id,
                TargetDescription = $"{entity.CallerType}: {targetRawName}",
                PreviousValue = prevValue,
                NewValue = PowerRequestTypeHelper.FormatFlags(filtered),
                CommandExecuted = cmdLog,
                ExitCode = runResult.ExitCode,
                Succeeded = false,
                ErrorMessage = verifyErr,
                Initiator = initiator
            });
            return new OverrideOperationResult(false, entity, verifyErr);
        }

        var prevStatus = entity.Status;
        var actionType = entity.LastObservedOverrideTypes == PowerRequestTypeFlags.None
            ? ChangeActionType.OverrideAdded
            : ChangeActionType.OverrideUpdated;

        entity.Status = EntityStatus.Blocked;
        entity.IsManaged = true;
        entity.IsDrifted = false;
        entity.DesiredOverrideTypes = filtered;
        entity.LastObservedOverrideTypes = verified.RequestTypes;
        entity.LastSeenUtc = nowUtc;

        var saved = _store.UpsertEntity(entity);
        if (prevStatus == EntityStatus.Allowed)
        {
            SyncRemovedAlwaysAllowed(saved.CanonicalKey, saved.CanonicalName, nowUtc);
        }
        var identity = _normalizer.Normalize(entity.CallerType, targetRawName);
        _store.UpsertEntityInstance(
            saved.Id,
            targetRawName,
            identity.HardwareInstanceId,
            identity.ResolvedWin32Path,
            isOverrideActive: true,
            observedUtc: nowUtc,
            incrementSeenCount: false);

        _store.AppendChangeLog(new ChangeLogEntry
        {
            TimestampUtc = nowUtc,
            ActionType = actionType,
            EntityId = saved.Id,
            TargetDescription = $"{saved.CallerType}: {targetRawName}",
            PreviousValue = prevValue,
            NewValue = PowerRequestTypeHelper.FormatFlags(verified.RequestTypes),
            CommandExecuted = cmdLog,
            ExitCode = runResult.ExitCode,
            Succeeded = true,
            Initiator = initiator
        });

        return new OverrideOperationResult(true, _store.GetEntityById(saved.Id));
    }

    public async Task<OverrideOperationResult> UnblockAsync(
        long entityId,
        ChangeInitiator initiator,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var entity = _store.GetEntityById(entityId, includeInstances: true)
                     ?? throw new KeyNotFoundException($"Entity {entityId} was not found.");

        var (liveBeforeOk, liveBefore, liveBeforeErr) = await TryQueryLiveOverridesAsync(cancellationToken).ConfigureAwait(false);
        if (!liveBeforeOk)
        {
            return new OverrideOperationResult(false, entity, $"Could not read current Windows overrides before unblocking: {liveBeforeErr}");
        }

        var targets = FindMatchingLiveOverrides(entity, liveBefore).Select(o => o.RawCallerName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (targets.Count == 0)
        {
            targets.Add(ResolveTargetRawNameOrFallback(entity));
        }

        var prevFlags = entity.LastObservedOverrideTypes;
        var commandsRun = new List<string>();
        var lastExitCode = 0;

        foreach (var target in targets)
        {
            var cmd = CommandBuilder.BuildRemoveOverride(entity.CallerType, target);
            commandsRun.Add(CommandBuilder.FormatForLog(cmd));
            var res = await _runner.RunAsync(cmd, cancellationToken).ConfigureAwait(false);
            lastExitCode = res.ExitCode;
            if (!res.IsSuccess)
            {
                var err = string.IsNullOrWhiteSpace(res.StandardError)
                    ? $"powercfg exited with code {res.ExitCode}."
                    : res.StandardError.Trim();
                _store.AppendChangeLog(new ChangeLogEntry
                {
                    TimestampUtc = nowUtc,
                    ActionType = ChangeActionType.OverrideRemoved,
                    EntityId = entity.Id,
                    TargetDescription = $"{entity.CallerType}: {target}",
                    PreviousValue = PowerRequestTypeHelper.FormatFlags(prevFlags),
                    NewValue = string.Empty,
                    CommandExecuted = string.Join("; ", commandsRun),
                    ExitCode = res.ExitCode,
                    Succeeded = false,
                    ErrorMessage = err,
                    Initiator = initiator
                });
                return new OverrideOperationResult(false, entity, err);
            }
        }

        var (liveAfterOk, liveAfter, liveAfterErr) = await TryQueryLiveOverridesAsync(cancellationToken).ConfigureAwait(false);
        if (!liveAfterOk)
        {
            var verifyErr = $"Read-back verification failed: {liveAfterErr}";
            _store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = nowUtc,
                ActionType = ChangeActionType.OverrideRemoved,
                EntityId = entity.Id,
                TargetDescription = $"{entity.CallerType}: {entity.CanonicalName}",
                PreviousValue = PowerRequestTypeHelper.FormatFlags(prevFlags),
                NewValue = string.Empty,
                CommandExecuted = string.Join("; ", commandsRun),
                ExitCode = lastExitCode,
                Succeeded = false,
                ErrorMessage = verifyErr,
                Initiator = initiator
            });
            return new OverrideOperationResult(false, entity, verifyErr);
        }

        var stillPresent = FindMatchingLiveOverrides(entity, liveAfter);
        if (stillPresent.Count > 0)
        {
            const string verifyErr = "Read-back verification failed: override is still present in powercfg /requestsoverride.";
            _store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = nowUtc,
                ActionType = ChangeActionType.OverrideRemoved,
                EntityId = entity.Id,
                TargetDescription = $"{entity.CallerType}: {entity.CanonicalName}",
                PreviousValue = PowerRequestTypeHelper.FormatFlags(prevFlags),
                NewValue = string.Empty,
                CommandExecuted = string.Join("; ", commandsRun),
                ExitCode = lastExitCode,
                Succeeded = false,
                ErrorMessage = verifyErr,
                Initiator = initiator
            });
            return new OverrideOperationResult(false, entity, verifyErr);
        }

        // Unblock keeps the entity row and all historical telemetry/violations intact.
        var prevStatus = entity.Status;
        entity.Status = EntityStatus.Unblocked;
        entity.IsManaged = true;
        entity.IsDrifted = false;
        entity.LastObservedOverrideTypes = PowerRequestTypeFlags.None;
        entity.LastSeenUtc = nowUtc;

        var saved = _store.UpsertEntity(entity);
        _store.ClearAllInstanceOverridesForEntity(saved.Id);
        if (prevStatus == EntityStatus.Allowed)
        {
            SyncRemovedAlwaysAllowed(saved.CanonicalKey, saved.CanonicalName, nowUtc);
        }

        _store.AppendChangeLog(new ChangeLogEntry
        {
            TimestampUtc = nowUtc,
            ActionType = ChangeActionType.OverrideRemoved,
            EntityId = saved.Id,
            TargetDescription = $"{saved.CallerType}: {string.Join(", ", targets)}",
            PreviousValue = PowerRequestTypeHelper.FormatFlags(prevFlags),
            NewValue = string.Empty,
            CommandExecuted = string.Join("; ", commandsRun),
            ExitCode = lastExitCode,
            Succeeded = true,
            Initiator = initiator
        });

        return new OverrideOperationResult(true, _store.GetEntityById(saved.Id));
    }

    public async Task<OverrideOperationResult> AllowAsync(
        long entityId,
        ChangeInitiator initiator,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var entity = _store.GetEntityById(entityId, includeInstances: true)
                     ?? throw new KeyNotFoundException($"Entity {entityId} was not found.");

        var prevStatus = entity.Status;
        var (liveBeforeOk, liveBefore, liveBeforeErr) = await TryQueryLiveOverridesAsync(cancellationToken).ConfigureAwait(false);
        if (!liveBeforeOk)
        {
            return new OverrideOperationResult(false, entity, $"Could not read current Windows overrides before allowing: {liveBeforeErr}");
        }

        if (FindMatchingLiveOverrides(entity, liveBefore).Count > 0)
        {
            var unblockRes = await UnblockAsync(entityId, initiator, nowUtc, cancellationToken).ConfigureAwait(false);
            if (!unblockRes.Succeeded)
            {
                return unblockRes;
            }
            entity = _store.GetEntityById(entityId, includeInstances: true)!;
        }

        entity.Status = EntityStatus.Allowed;
        entity.IsManaged = true;
        entity.IsDrifted = false;
        entity.DesiredOverrideTypes = PowerRequestTypeFlags.None;
        entity.LastObservedOverrideTypes = PowerRequestTypeFlags.None;
        entity.LastSeenUtc = nowUtc;

        var saved = _store.UpsertEntity(entity);
        _store.AppendChangeLog(new ChangeLogEntry
        {
            TimestampUtc = nowUtc,
            ActionType = ChangeActionType.EntityStatusChanged,
            EntityId = saved.Id,
            TargetDescription = $"{saved.CallerType}: {saved.CanonicalName}",
            PreviousValue = prevStatus.ToString(),
            NewValue = EntityStatus.Allowed.ToString(),
            Succeeded = true,
            Initiator = initiator
        });

        return new OverrideOperationResult(true, _store.GetEntityById(saved.Id));
    }

    public async Task<OverrideOperationResult> AddManualOverrideAsync(
        CallerType callerType,
        string exactRawName,
        PowerRequestTypeFlags types,
        string? userNote,
        ChangeInitiator initiator,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exactRawName);

        var identity = _normalizer.Normalize(callerType, exactRawName);
        var existing = _store.GetEntityByCanonicalKey(identity.CanonicalKey, includeInstances: true);
        var entity = existing is null
            ? _store.UpsertEntity(new RequestEntity
            {
                CallerType = identity.CallerType,
                CanonicalName = identity.CanonicalName,
                CanonicalKey = identity.CanonicalKey,
                ResolvedPath = identity.ResolvedWin32Path,
                Status = EntityStatus.Unblocked,
                IsManaged = true,
                UserNote = string.IsNullOrWhiteSpace(userNote) ? null : userNote.Trim(),
                DateAddedUtc = nowUtc,
                FirstSeenUtc = nowUtc,
                LastSeenUtc = nowUtc
            })
            : existing;

        if (!string.IsNullOrWhiteSpace(userNote) && string.IsNullOrWhiteSpace(entity.UserNote))
        {
            _store.UpdateEntityNote(entity.Id, userNote, nowUtc);
        }

        _store.UpsertEntityInstance(
            entity.Id,
            exactRawName.Trim(),
            identity.HardwareInstanceId,
            identity.ResolvedWin32Path,
            isOverrideActive: null,
            observedUtc: nowUtc,
            incrementSeenCount: false);

        return await BlockAsync(
            entity.Id,
            types,
            initiator,
            nowUtc,
            callerType == CallerType.Driver ? exactRawName.Trim() : null,
            cancellationToken).ConfigureAwait(false);
    }

    public OverrideOperationResult AdoptExternalAsManaged(
        long entityId,
        ChangeInitiator initiator,
        DateTimeOffset nowUtc)
    {
        var entity = _store.GetEntityById(entityId, includeInstances: true)
                     ?? throw new KeyNotFoundException($"Entity {entityId} was not found.");

        if (entity.Status != EntityStatus.External)
        {
            throw new InvalidOperationException($"Entity '{entity.CanonicalName}' is {entity.Status}, not External.");
        }

        var prevValue = $"{entity.Status} ({PowerRequestTypeHelper.FormatFlags(entity.LastObservedOverrideTypes)})";
        var desired = PowerRequestTypeHelper.FilterOverridable(entity.LastObservedOverrideTypes);

        entity.Status = EntityStatus.Blocked;
        entity.IsManaged = true;
        entity.IsDrifted = false;
        entity.DesiredOverrideTypes = desired;
        entity.LastSeenUtc = nowUtc;

        var saved = _store.UpsertEntity(entity);
        _store.AppendChangeLog(new ChangeLogEntry
        {
            TimestampUtc = nowUtc,
            ActionType = ChangeActionType.EntityStatusChanged,
            EntityId = saved.Id,
            TargetDescription = $"{saved.CallerType}: {saved.CanonicalName}",
            PreviousValue = prevValue,
            NewValue = $"Blocked (Managed: {PowerRequestTypeHelper.FormatFlags(desired)})",
            Succeeded = true,
            Initiator = initiator
        });

        return new OverrideOperationResult(true, _store.GetEntityById(saved.Id));
    }

    public async Task<OverrideOperationResult> UpdateDriverBlockAsync(
        long entityId,
        string newRawDriverName,
        bool removeStaleIds,
        ChangeInitiator initiator,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var entity = _store.GetEntityById(entityId, includeInstances: true)
                     ?? throw new KeyNotFoundException($"Entity {entityId} was not found.");

        if (entity.CallerType != CallerType.Driver)
        {
            throw new InvalidOperationException("UpdateDriverBlockAsync is only valid for DRIVER entities.");
        }

        var flags = entity.DesiredOverrideTypes != PowerRequestTypeFlags.None
            ? entity.DesiredOverrideTypes
            : entity.LastObservedOverrideTypes;
        if (flags == PowerRequestTypeFlags.None)
        {
            throw new InvalidOperationException("Driver entity has no desired override types configured.");
        }

        var blockRes = await BlockAsync(entityId, flags, initiator, nowUtc, newRawDriverName, cancellationToken).ConfigureAwait(false);
        if (!blockRes.Succeeded)
        {
            return blockRes;
        }

        if (removeStaleIds)
        {
            var (liveOk, live, liveErr) = await TryQueryLiveOverridesAsync(cancellationToken).ConfigureAwait(false);
            if (!liveOk)
            {
                return new OverrideOperationResult(false, _store.GetEntityById(entityId),
                    $"Applied override to new ID, but could not query live overrides to remove stale IDs: {liveErr}");
            }

            var stale = FindMatchingLiveOverrides(entity, live)
                .Where(o => !string.Equals(o.RawCallerName.Trim(), newRawDriverName.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var s in stale)
            {
                var removeCmd = CommandBuilder.BuildRemoveOverride(CallerType.Driver, s.RawCallerName);
                var res = await _runner.RunAsync(removeCmd, cancellationToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return new OverrideOperationResult(false, _store.GetEntityById(entityId),
                        $"Applied override to new ID, but failed to remove stale ID '{s.RawCallerName}': {res.StandardError}");
                }

                var matchingInst = entity.Instances.FirstOrDefault(i =>
                    string.Equals(i.RawCallerName.Trim(), s.RawCallerName.Trim(), StringComparison.OrdinalIgnoreCase));
                if (matchingInst is not null)
                {
                    _store.SetInstanceOverrideActive(matchingInst.Id, false);
                }

                _store.AppendChangeLog(new ChangeLogEntry
                {
                    TimestampUtc = nowUtc,
                    ActionType = ChangeActionType.OverrideRemoved,
                    EntityId = entity.Id,
                    TargetDescription = $"DRIVER (stale ID): {s.RawCallerName}",
                    PreviousValue = PowerRequestTypeHelper.FormatFlags(s.RequestTypes),
                    NewValue = string.Empty,
                    CommandExecuted = CommandBuilder.FormatForLog(removeCmd),
                    ExitCode = res.ExitCode,
                    Succeeded = true,
                    Initiator = initiator
                });
            }
        }

        return new OverrideOperationResult(true, _store.GetEntityById(entityId));
    }

    public async Task<DeleteEntityResult> DeleteEntityAsync(
        long entityId,
        ChangeInitiator initiator,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var entity = _store.GetEntityById(entityId, includeInstances: true);
        if (entity is null)
        {
            return new DeleteEntityResult(false, $"Entity {entityId} does not exist.");
        }

        var (liveOk, live, liveErr) = await TryQueryLiveOverridesAsync(cancellationToken).ConfigureAwait(false);
        if (!liveOk)
        {
            return new DeleteEntityResult(
                false,
                $"Cannot safely delete '{entity.CanonicalName}' because live Windows overrides could not be read: {liveErr}");
        }

        var active = FindMatchingLiveOverrides(entity, live);
        if (active.Count > 0)
        {
            return new DeleteEntityResult(
                false,
                $"Cannot delete '{entity.CanonicalName}' while an active Windows override exists ({string.Join(", ", active.Select(a => a.RawCallerName))}). Unblock it first.");
        }

        var summary = $"{entity.CallerType}: {entity.CanonicalName}";
        var prev = $"{entity.Status} ({PowerRequestTypeHelper.FormatFlags(entity.DesiredOverrideTypes)})";

        var deleted = _store.DeleteEntity(entityId);
        if (deleted)
        {
            if (entity.Status == EntityStatus.Allowed)
            {
                SyncRemovedAlwaysAllowed(entity.CanonicalKey, entity.CanonicalName, nowUtc);
            }

            _store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = nowUtc,
                ActionType = ChangeActionType.EntityDeleted,
                EntityId = null,
                TargetDescription = summary,
                PreviousValue = prev,
                NewValue = "DELETED",
                Succeeded = true,
                Initiator = initiator
            });
        }

        return new DeleteEntityResult(deleted);
    }

    public DriverHardwareIdDrift? DetectDriverHardwareIdDrift(
        RequestEntity entity,
        IReadOnlyList<EvaluatedPowerRequest> evaluatedRequests,
        IReadOnlyList<ParsedPowerOverride> liveOverrides)
    {
        if (entity.CallerType != CallerType.Driver || entity.Status != EntityStatus.Blocked)
        {
            return null;
        }

        var newBlockingRawNames = evaluatedRequests
            .Where(r => r.Classification == RequestClassification.Blocking
                        && string.Equals(r.Identity.CanonicalKey, entity.CanonicalKey, StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Request.RawCallerName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (newBlockingRawNames.Count == 0)
        {
            return null;
        }

        var staleOverridden = FindMatchingLiveOverrides(entity, liveOverrides)
            .Select(o => o.RawCallerName)
            .Where(raw => !newBlockingRawNames.Contains(raw, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new DriverHardwareIdDrift(entity.Id, entity.CanonicalName, newBlockingRawNames, staleOverridden);
    }

    public async Task<IReadOnlyList<ParsedPowerOverride>> QueryLiveOverridesAsync(CancellationToken cancellationToken = default)
    {
        var (ok, overrides, error) = await TryQueryLiveOverridesAsync(cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            throw new InvalidOperationException(error ?? "Failed to read live Windows power request overrides.");
        }
        return overrides;
    }

    private async Task<(bool Ok, IReadOnlyList<ParsedPowerOverride> Overrides, string? ErrorMessage)> TryQueryLiveOverridesAsync(
        CancellationToken cancellationToken)
    {
        string? powerCfgFailure = null;
        try
        {
            var result = await _runner.RunAsync(CommandBuilder.BuildQueryOverrides(), cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess && !_overridesParser.HasUnrecognizedHeader(result.StandardOutput))
            {
                return (true, _overridesParser.Parse(result.StandardOutput), null);
            }

            powerCfgFailure = !result.IsSuccess
                ? (string.IsNullOrWhiteSpace(result.StandardError)
                    ? $"powercfg /requestsoverride exited with code {result.ExitCode}."
                    : result.StandardError.Trim())
                : "powercfg /requestsoverride returned an unrecognized localized header.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            powerCfgFailure = ex.Message;
        }

        if (_overrideRegistryReader is not null)
        {
            try
            {
                return (true, _overrideRegistryReader.ReadOverrides(), null);
            }
            catch (Exception ex)
            {
                return (false, [], $"{powerCfgFailure} Registry fallback failed: {ex.Message}");
            }
        }

        return (false, [], powerCfgFailure);
    }

    public IReadOnlyList<ParsedPowerOverride> FindMatchingLiveOverrides(
        RequestEntity entity,
        IReadOnlyList<ParsedPowerOverride> liveOverrides)
    {
        return liveOverrides
            .Where(o => o.CallerType == entity.CallerType
                        && string.Equals(_normalizer.Normalize(o.CallerType, o.RawCallerName).CanonicalKey,
                            entity.CanonicalKey,
                            StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static string ResolveTargetRawName(CallerType callerType, string canonicalName, string? rawCallerName)
    {
        if (callerType == CallerType.Driver)
        {
            return !string.IsNullOrWhiteSpace(rawCallerName)
                ? rawCallerName.Trim()
                : (canonicalName ?? string.Empty).Trim();
        }

        if (callerType == CallerType.Process)
        {
            var candidate = !string.IsNullOrWhiteSpace(canonicalName) ? canonicalName.Trim() : (rawCallerName?.Trim() ?? string.Empty);
            var fileName = Path.GetFileName(candidate);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                return fileName;
            }
            return !string.IsNullOrWhiteSpace(rawCallerName) ? Path.GetFileName(rawCallerName.Trim()) : string.Empty;
        }

        return !string.IsNullOrWhiteSpace(canonicalName)
            ? canonicalName.Trim()
            : (rawCallerName?.Trim() ?? string.Empty);
    }

    private static string ResolveTargetRawName(RequestEntity entity, string? specificDriverRawName)
    {
        if (entity.CallerType != CallerType.Driver)
        {
            return entity.CanonicalName;
        }

        if (!string.IsNullOrWhiteSpace(specificDriverRawName))
        {
            return specificDriverRawName.Trim();
        }

        var latestInstance = entity.Instances.FirstOrDefault();
        if (latestInstance is not null && !string.IsNullOrWhiteSpace(latestInstance.RawCallerName))
        {
            return latestInstance.RawCallerName;
        }

        throw new InvalidOperationException(
            $"Driver entity '{entity.CanonicalName}' has no recorded hardware instance ID to target.");
    }

    private static string ResolveTargetRawNameOrFallback(RequestEntity entity)
    {
        if (entity.CallerType != CallerType.Driver)
        {
            return entity.CanonicalName;
        }

        return entity.Instances.FirstOrDefault()?.RawCallerName ?? entity.CanonicalName;
    }

    private void SyncRemovedAlwaysAllowed(string canonicalKey, string canonicalName, DateTimeOffset nowUtc)
    {
        SleepControlConfigStore.RemoveAlwaysAllowedKeys(_store, canonicalKey, canonicalName, nowUtc);
        EntityLeftAllowed?.Invoke(this, (canonicalKey, canonicalName));
    }
}
