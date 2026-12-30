using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Storage;

namespace WakeGuard.Core.Services;

public sealed record RevertStep(
    long SourceChangeLogId,
    string TargetKey,
    string Description,
    ProcessCommand Command,
    ChangeActionType ActionType,
    long? EntityId,
    string? SettingKey,
    string? PreviousValue,
    string? NewValue);

public sealed record RevertPlan(
    IReadOnlyList<RevertStep> Steps,
    IReadOnlyList<string> SkippedLockedKeys);

public sealed record RevertExecutionResult(
    int TotalPlanned,
    int SucceededCount,
    int FailedCount,
    IReadOnlyList<string> SkippedLockedKeys,
    IReadOnlyList<string> Errors);

/// <summary>
/// Builds a strict reverse-chronological revert plan from <c>change_log</c> while
/// unconditionally skipping locked Wake-on-LAN settings.
/// </summary>
public static class RevertAllPlanner
{
    public static RevertPlan BuildPlan(
        IReadOnlyList<ChangeLogEntry> changeLog,
        IReadOnlyList<RequestEntity> entities,
        IReadOnlyList<ManagedSetting> settings)
    {
        var entityById = entities.ToDictionary(e => e.Id);
        var settingByKey = settings.ToDictionary(s => s.SettingKey, StringComparer.OrdinalIgnoreCase);

        // Precompute earliest PreviousValue per settingKey in case setting isn't in managed_settings
        var earliestBySetting = changeLog
            .Where(c => c.Succeeded && c.SettingKey is not null && c.Initiator != ChangeInitiator.RevertAll)
            .OrderBy(c => c.Id)
            .GroupBy(c => c.SettingKey!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var steps = new List<RevertStep>();
        var skippedLocked = new List<string>();
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in changeLog.OrderByDescending(c => c.Id))
        {
            if (!entry.Succeeded || entry.Initiator == ChangeInitiator.RevertAll)
            {
                continue;
            }

            switch (entry.ActionType)
            {
                case ChangeActionType.OverrideAdded:
                case ChangeActionType.OverrideUpdated:
                {
                    if (entry.EntityId is not { } eid)
                    {
                        continue;
                    }

                    var targetKey = $"entity:{eid}";
                    if (!seenTargets.Add(targetKey))
                    {
                        continue;
                    }

                    if (!entityById.TryGetValue(eid, out var entity))
                    {
                        continue;
                    }

                    if (entity.Status != EntityStatus.Blocked && entity.LastObservedOverrideTypes == PowerRequestTypeFlags.None)
                    {
                        continue;
                    }

                    var rawNames = ResolveActiveRawNames(entity);
                    foreach (var rawName in rawNames)
                    {
                        steps.Add(new RevertStep(
                            entry.Id,
                            targetKey,
                            $"Remove override for {entity.CallerType}: {rawName}",
                            CommandBuilder.BuildRemoveOverride(entity.CallerType, rawName),
                            ChangeActionType.OverrideRemoved,
                            entity.Id,
                            SettingKey: null,
                            PreviousValue: PowerRequestTypeHelper.FormatFlags(entity.LastObservedOverrideTypes),
                            NewValue: string.Empty));
                    }
                    break;
                }

                case ChangeActionType.PowerSettingChanged:
                case ChangeActionType.DeviceWakeChanged:
                case ChangeActionType.NicPropertyChanged:
                {
                    if (string.IsNullOrWhiteSpace(entry.SettingKey))
                    {
                        continue;
                    }

                    var targetKey = $"setting:{entry.SettingKey}";
                    if (!seenTargets.Add(targetKey))
                    {
                        continue;
                    }

                    if (!settingByKey.TryGetValue(entry.SettingKey, out var setting))
                    {
                        continue;
                    }

                    if (IsSettingLocked(setting))
                    {
                        skippedLocked.Add(setting.SettingKey);
                        continue;
                    }

                    var restoreValue = !string.IsNullOrWhiteSpace(setting.OriginalValue)
                        ? setting.OriginalValue
                        : earliestBySetting.TryGetValue(entry.SettingKey, out var earliest)
                            ? earliest.PreviousValue
                            : null;

                    if (string.IsNullOrWhiteSpace(restoreValue))
                    {
                        continue;
                    }

                    var currentEffective = setting.LastObservedValue ?? entry.NewValue;
                    if (string.Equals(restoreValue.Trim(), currentEffective?.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var cmd = PowerSettingService.BuildCommandForSetting(setting, restoreValue);
                    var revertAction = setting.Category switch
                    {
                        ManagedSettingCategory.PowerPlanSetting => ChangeActionType.PowerSettingReverted,
                        ManagedSettingCategory.DeviceWake => ChangeActionType.DeviceWakeChanged,
                        ManagedSettingCategory.NicAdvancedProperty => ChangeActionType.NicPropertyChanged,
                        _ => ChangeActionType.PowerSettingReverted
                    };

                    steps.Add(new RevertStep(
                        entry.Id,
                        targetKey,
                        $"Revert {setting.DisplayName} to '{restoreValue}'",
                        cmd,
                        revertAction,
                        EntityId: null,
                        SettingKey: setting.SettingKey,
                        PreviousValue: currentEffective,
                        NewValue: restoreValue));
                    break;
                }
                case ChangeActionType.ScheduledTaskCreated:
                {
                    const string targetKey = "task:wakeguard";
                    if (!seenTargets.Add(targetKey))
                    {
                        continue;
                    }

                    settingByKey.TryGetValue(TaskSchedulerService.SettingKey, out var taskSetting);
                    if (taskSetting is not null && string.Equals(taskSetting.LastObservedValue, "disabled", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    steps.Add(new RevertStep(
                        entry.Id,
                        targetKey,
                        "Remove Start with Windows scheduled task (WakeGuard)",
                        CommandBuilder.BuildDeleteScheduledTask(TaskSchedulerService.TaskName),
                        ChangeActionType.ScheduledTaskRemoved,
                        EntityId: null,
                        SettingKey: TaskSchedulerService.SettingKey,
                        PreviousValue: entry.NewValue ?? "enabled",
                        NewValue: "disabled"));
                    break;
                }
            }
        }

        // Also report any locked setting encountered even if never modified
        return new RevertPlan(steps, skippedLocked);
    }

    private static bool IsSettingLocked(ManagedSetting setting)
    {
        if (setting.IsLocked)
        {
            return true;
        }

        if (setting.Category == ManagedSettingCategory.NicAdvancedProperty)
        {
            var parts = setting.ScopeId.Split('|', 2);
            if (parts.Length == 2 && WolLockGuard.IsLockedNicProperty(parts[0], parts[1]))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<string> ResolveActiveRawNames(RequestEntity entity)
    {
        if (entity.CallerType != CallerType.Driver)
        {
            return [entity.CanonicalName];
        }

        var active = entity.Instances
            .Where(i => i.IsOverrideActive)
            .Select(i => i.RawCallerName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (active.Count > 0)
        {
            return active;
        }

        var fallback = entity.Instances.FirstOrDefault()?.RawCallerName ?? entity.CanonicalName;
        return [fallback];
    }
}

public sealed class RevertAllService
{
    private readonly WakeGuardStore _store;
    private readonly IProcessRunner _runner;

    public RevertAllService(WakeGuardStore store, IProcessRunner runner)
    {
        _store = store;
        _runner = runner;
    }

    public RevertPlan PreviewRevertAll()
    {
        var log = _store.GetChangeLog(limit: 5000);
        var entities = _store.GetEntitiesOrdered(includeInstances: true);
        var settings = _store.GetAllManagedSettings();
        return RevertAllPlanner.BuildPlan(log, entities, settings);
    }

    public async Task<RevertExecutionResult> ExecuteRevertAllAsync(
        DateTimeOffset nowUtc,
        Func<RevertStep, CancellationToken, Task<(bool Verified, string? ObservedValue)>>? readBackVerifier = null,
        CancellationToken cancellationToken = default)
    {
        var plan = PreviewRevertAll();
        var succeeded = 0;
        var failed = 0;
        var errors = new List<string>();
        var touchedPowerPlan = false;
        var remainingEntitySteps = plan.Steps
            .Where(s => s.EntityId.HasValue)
            .GroupBy(s => s.EntityId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());
        var failedEntityIds = new HashSet<long>();

        foreach (var step in plan.Steps)
        {
            var cmdText = CommandBuilder.FormatForLog(step.Command);
            ProcessResult res;
            try
            {
                res = await _runner.RunAsync(step.Command, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                if (step.EntityId is { } failedEid)
                {
                    failedEntityIds.Add(failedEid);
                }
                var err = ex.Message;
                errors.Add($"{step.TargetKey}: {err}");
                _store.AppendChangeLog(new ChangeLogEntry
                {
                    TimestampUtc = nowUtc,
                    ActionType = step.ActionType,
                    EntityId = step.EntityId,
                    SettingKey = step.SettingKey,
                    TargetDescription = step.Description,
                    PreviousValue = step.PreviousValue,
                    NewValue = step.NewValue,
                    CommandExecuted = cmdText,
                    ExitCode = null,
                    Succeeded = false,
                    ErrorMessage = err,
                    Initiator = ChangeInitiator.RevertAll
                });
                continue;
            }

            if (!res.IsSuccess)
            {
                failed++;
                if (step.EntityId is { } failedEid)
                {
                    failedEntityIds.Add(failedEid);
                }
                var err = string.IsNullOrWhiteSpace(res.StandardError)
                    ? $"Command exited with code {res.ExitCode}."
                    : res.StandardError.Trim();
                errors.Add($"{step.TargetKey}: {err}");
                _store.AppendChangeLog(new ChangeLogEntry
                {
                    TimestampUtc = nowUtc,
                    ActionType = step.ActionType,
                    EntityId = step.EntityId,
                    SettingKey = step.SettingKey,
                    TargetDescription = step.Description,
                    PreviousValue = step.PreviousValue,
                    NewValue = step.NewValue,
                    CommandExecuted = cmdText,
                    ExitCode = res.ExitCode,
                    Succeeded = false,
                    ErrorMessage = err,
                    Initiator = ChangeInitiator.RevertAll
                });
                continue;
            }

            if (step.ActionType == ChangeActionType.PowerSettingReverted)
            {
                touchedPowerPlan = true;
                if (readBackVerifier is not null)
                {
                    try
                    {
                        await _runner.RunAsync(CommandBuilder.BuildActivateCurrentScheme(), cancellationToken)
                            .ConfigureAwait(false);
                        touchedPowerPlan = false;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Leave touchedPowerPlan = true so end-of-loop activation retries once.
                    }
                }
            }

            if (readBackVerifier is not null)
            {
                var (verified, observedVal) = await readBackVerifier(step, cancellationToken).ConfigureAwait(false);
                if (!verified)
                {
                    failed++;
                    if (step.EntityId is { } failedEid)
                    {
                        failedEntityIds.Add(failedEid);
                    }
                    var verifyErr = $"Read-back verification failed for '{step.Description}': expected '{step.NewValue ?? "<removed>"}', observed '{observedVal ?? "<null>"}'.";
                    errors.Add($"{step.TargetKey}: {verifyErr}");
                    _store.AppendChangeLog(new ChangeLogEntry
                    {
                        TimestampUtc = nowUtc,
                        ActionType = step.ActionType,
                        EntityId = step.EntityId,
                        SettingKey = step.SettingKey,
                        TargetDescription = step.Description,
                        PreviousValue = step.PreviousValue,
                        NewValue = step.NewValue,
                        CommandExecuted = cmdText,
                        ExitCode = res.ExitCode,
                        Succeeded = false,
                        ErrorMessage = verifyErr,
                        Initiator = ChangeInitiator.RevertAll
                    });
                    continue;
                }
            }

            succeeded++;
            if (step.EntityId is { } eid)
            {
                MarkInstanceOverrideCleared(eid, step);
                remainingEntitySteps[eid] = Math.Max(0, remainingEntitySteps[eid] - 1);
                if (remainingEntitySteps[eid] == 0 && !failedEntityIds.Contains(eid))
                {
                    ApplyStoreSideEffect(step, nowUtc);
                }
            }
            else
            {
                ApplyStoreSideEffect(step, nowUtc);
            }
            _store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = nowUtc,
                ActionType = step.ActionType,
                EntityId = step.EntityId,
                SettingKey = step.SettingKey,
                TargetDescription = step.Description,
                PreviousValue = step.PreviousValue,
                NewValue = step.NewValue,
                CommandExecuted = cmdText,
                ExitCode = res.ExitCode,
                Succeeded = true,
                Initiator = ChangeInitiator.RevertAll
            });
        }

        if (touchedPowerPlan)
        {
            try
            {
                await _runner.RunAsync(CommandBuilder.BuildActivateCurrentScheme(), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"powercfg /setactive SCHEME_CURRENT: {ex.Message}");
            }
        }

        return new RevertExecutionResult(
            plan.Steps.Count,
            succeeded,
            failed,
            plan.SkippedLockedKeys,
            errors);
    }

    private void MarkInstanceOverrideCleared(long entityId, RevertStep step)
    {
        if (step.ActionType != ChangeActionType.OverrideRemoved || step.Command.Arguments.Count < 3)
        {
            return;
        }

        var rawName = step.Command.Arguments[2];
        var entity = _store.GetEntityById(entityId, includeInstances: true);
        var inst = entity?.Instances.FirstOrDefault(i =>
            string.Equals(i.RawCallerName.Trim(), rawName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (inst is not null)
        {
            _store.SetInstanceOverrideActive(inst.Id, false);
        }
    }

    private void ApplyStoreSideEffect(RevertStep step, DateTimeOffset nowUtc)
    {
        if (step.EntityId is { } eid)
        {
            var entity = _store.GetEntityById(eid, includeInstances: false);
            if (entity is not null)
            {
                entity.Status = EntityStatus.Unblocked;
                entity.IsDrifted = false;
                entity.LastObservedOverrideTypes = PowerRequestTypeFlags.None;
                entity.LastSeenUtc = nowUtc;
                _store.UpsertEntity(entity);
                _store.ClearAllInstanceOverridesForEntity(entity.Id);
            }
        }
        else if (!string.IsNullOrWhiteSpace(step.SettingKey))
        {
            var setting = _store.GetManagedSettingByKey(step.SettingKey);
            if (setting is not null)
            {
                setting.LastObservedValue = step.NewValue;
                setting.LastCheckedUtc = nowUtc;
                setting.UpdatedUtc = nowUtc;
                _store.UpsertManagedSetting(setting);
            }
        }
    }
}
