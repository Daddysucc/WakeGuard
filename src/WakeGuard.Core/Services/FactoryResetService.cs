using WakeGuard.Core.Storage;

namespace WakeGuard.Core.Services;

public sealed record FactoryResetResult(
    int TemporaryMitigationsReverted,
    int PersistentOsChangesReverted,
    int OsRevertErrors,
    int ProfileFilesDeleted,
    int DecisionLogsDeleted,
    IReadOnlyList<string> Errors);

/// <summary>
/// Orchestrates a safe Factory Reset with strict teardown-before-wipe ordering:
/// (1) revert active temporary Heuristic mitigations,
/// (2) optionally revert persistent WakeGuard-applied OS overrides/wake settings,
/// (3) delete per-SID learned profile files (.json/.bak/.corrupt),
/// (4) clear decision JSONL logs,
/// (5) wipe SQLite database tables,
/// (6) re-initialize fresh defaults &amp; hardware cold-start priors.
/// </summary>
public sealed class FactoryResetService
{
    private readonly WakeGuardStore _store;
    private readonly SleepControlConfigStore _configStore;
    private readonly SleepControlCoordinator _coordinator;
    private readonly RevertAllService _revertAllService;

    public FactoryResetService(
        WakeGuardStore store,
        SleepControlConfigStore configStore,
        SleepControlCoordinator coordinator,
        RevertAllService revertAllService)
    {
        _store = store;
        _configStore = configStore;
        _coordinator = coordinator;
        _revertAllService = revertAllService;
    }

    public async Task<FactoryResetResult> ExecuteAsync(
        bool revertOsChanges,
        DateTimeOffset? nowOverrideUtc = null,
        Func<RevertStep, CancellationToken, Task<(bool Verified, string? ObservedValue)>>? readBackVerifier = null,
        CancellationToken ct = default)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        var errors = new List<string>();

        using var _ = await _coordinator.EnterFactoryResetGateAsync().ConfigureAwait(false);

        // 1. Always revert active temporary mitigations FIRST before wiping any state.
        var (tempReverted, tempErrors) = await _coordinator.RevertAllActiveMitigationsWithErrorsAsync(now).ConfigureAwait(false);
        if (tempErrors.Count > 0)
        {
            errors.AddRange(tempErrors);
        }

        // 2. Optionally revert persistent WakeGuard-applied OS overrides / power plan / wake-device changes.
        var osReverted = 0;
        var osErrors = tempErrors.Count;
        if (revertOsChanges)
        {
            var revertRes = await _revertAllService.ExecuteRevertAllAsync(now, readBackVerifier, ct).ConfigureAwait(false);
            osReverted = revertRes.SucceededCount;
            osErrors += revertRes.FailedCount;
            if (revertRes.Errors.Count > 0)
            {
                errors.AddRange(revertRes.Errors);
            }
        }

        // 3. Delete per-SID learned profile and backup files (.json, .bak, .corrupt).
        var profilesDeleted = _configStore.UserProfileStore?.DeleteAllProfileFiles() ?? 0;

        // 4. Delete local decision-log JSONL files.
        var logsDeleted = _coordinator.ClearDecisionLogs();

        // 5. Wipe SQLite tables cleanly in a single transaction.
        _store.ResetAllData();

        // 6. Re-initialize coordinator to fresh just-installed defaults + hardware cold-start priors
        //    (also clears pending settings-change and heuristic-history queues).
        await _coordinator.ResetToFactoryDefaultsAsync(now).ConfigureAwait(false);

        return new FactoryResetResult(tempReverted, osReverted, osErrors, profilesDeleted, logsDeleted, errors);
    }
}
