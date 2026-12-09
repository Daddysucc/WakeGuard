using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Core.Seed;

public sealed record SeedOverrideReconciliationItem(
    SeedPowerOverride Seed,
    NormalizedCallerIdentity Identity,
    ReconciliationState State,
    PowerRequestTypeFlags ObservedFlags,
    string? ObservedRawName,
    string Details);

public sealed record SeedSettingReconciliationItem(
    SeedManagedPowerSetting Seed,
    ReconciliationState State,
    string? ObservedValue,
    string Details);

public sealed record SeedReconciliationReport(
    IReadOnlyList<SeedOverrideReconciliationItem> Overrides,
    IReadOnlyList<SeedSettingReconciliationItem> Settings,
    IReadOnlyList<SeedExternalNote> ExternalNotes)
{
    public int FoundCount =>
        Overrides.Count(o => o.State == ReconciliationState.Found)
        + Settings.Count(s => s.State == ReconciliationState.Found);

    public int MissingCount =>
        Overrides.Count(o => o.State == ReconciliationState.Missing)
        + Settings.Count(s => s.State == ReconciliationState.Missing);

    public int DriftedCount =>
        Overrides.Count(o => o.State == ReconciliationState.Drifted)
        + Settings.Count(s => s.State == ReconciliationState.Drifted);
}

public sealed record SeedImportSummary(
    int EntitiesImported,
    int SettingsImported,
    int NotesImported,
    bool AlreadyImported);

/// <summary>
/// Compares an external <see cref="SeedProfile"/> against live Windows state
/// (<c>Found</c> / <c>Missing</c> / <c>Drifted</c>) and idempotently imports it into SQLite.
/// </summary>
public sealed class SeedReconciliationService
{
    private readonly WakeGuardStore _store;
    private readonly CallerNormalizer _normalizer;

    public SeedReconciliationService(WakeGuardStore store, CallerNormalizer normalizer)
    {
        _store = store;
        _normalizer = normalizer;
    }

    public SeedReconciliationReport Preview(
        SeedProfile profile,
        IReadOnlyList<ParsedPowerOverride> liveOverrides,
        IReadOnlyDictionary<string, string?>? liveSettingValues = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var overrideItems = new List<SeedOverrideReconciliationItem>(profile.PowerRequestOverrides.Count);
        foreach (var seed in profile.PowerRequestOverrides)
        {
            var identity = _normalizer.Normalize(seed.CallerType, seed.ExactRawName);
            var exactMatch = liveOverrides.FirstOrDefault(o =>
                o.CallerType == seed.CallerType
                && string.Equals(o.RawCallerName.Trim(), seed.ExactRawName.Trim(), StringComparison.OrdinalIgnoreCase));

            if (exactMatch is not null)
            {
                if (exactMatch.RequestTypes == seed.RequestTypes)
                {
                    overrideItems.Add(new SeedOverrideReconciliationItem(
                        seed, identity, ReconciliationState.Found, exactMatch.RequestTypes, exactMatch.RawCallerName,
                        "Exact override found on Windows."));
                }
                else
                {
                    overrideItems.Add(new SeedOverrideReconciliationItem(
                        seed, identity, ReconciliationState.Drifted, exactMatch.RequestTypes, exactMatch.RawCallerName,
                        $"Override exists but flags differ (expected {PowerRequestTypeHelper.FormatFlags(seed.RequestTypes)}, observed {PowerRequestTypeHelper.FormatFlags(exactMatch.RequestTypes)})."));
                }
                continue;
            }

            // For drivers, check if another hardware instance ID exists under the same friendly name
            if (seed.CallerType == CallerType.Driver)
            {
                var sameFriendly = liveOverrides.FirstOrDefault(o =>
                    o.CallerType == CallerType.Driver
                    && string.Equals(_normalizer.Normalize(CallerType.Driver, o.RawCallerName).CanonicalKey,
                        identity.CanonicalKey,
                        StringComparison.OrdinalIgnoreCase));

                if (sameFriendly is not null)
                {
                    overrideItems.Add(new SeedOverrideReconciliationItem(
                        seed, identity, ReconciliationState.Drifted, sameFriendly.RequestTypes, sameFriendly.RawCallerName,
                        $"Driver override exists under different hardware instance ID: {sameFriendly.RawCallerName}"));
                    continue;
                }
            }

            overrideItems.Add(new SeedOverrideReconciliationItem(
                seed, identity, ReconciliationState.Missing, PowerRequestTypeFlags.None, null,
                "Override not present in Windows powercfg /requestsoverride."));
        }

        var settingItems = new List<SeedSettingReconciliationItem>(profile.ManagedPowerSettings.Count);
        foreach (var seed in profile.ManagedPowerSettings)
        {
            if (liveSettingValues is null || !liveSettingValues.TryGetValue(seed.SettingKey, out var observed) || observed is null)
            {
                settingItems.Add(new SeedSettingReconciliationItem(
                    seed,
                    ReconciliationState.Missing,
                    null,
                    "Live value not queried or not found."));
                continue;
            }

            if (string.Equals(observed.Trim(), seed.DesiredValue.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                settingItems.Add(new SeedSettingReconciliationItem(
                    seed,
                    ReconciliationState.Found,
                    observed,
                    "Matches desired baseline value."));
            }
            else
            {
                settingItems.Add(new SeedSettingReconciliationItem(
                    seed,
                    ReconciliationState.Drifted,
                    observed,
                    $"Observed '{observed}' differs from expected '{seed.DesiredValue}'."));
            }
        }

        return new SeedReconciliationReport(overrideItems, settingItems, profile.ExternalNotes);
    }

    public SeedImportSummary ApplyImport(
        SeedReconciliationReport report,
        DateTimeOffset nowUtc,
        ChangeInitiator initiator = ChangeInitiator.SeedImport)
    {
        var entitiesImported = 0;
        var settingsImported = 0;
        var notesImported = 0;

        foreach (var item in report.Overrides)
        {
            var existing = _store.GetEntityByCanonicalKey(item.Identity.CanonicalKey, includeInstances: false);
            var isDrifted = item.State != ReconciliationState.Found;
            var status = EntityStatus.Blocked;

            var entity = existing is null
                ? new RequestEntity
                {
                    CallerType = item.Identity.CallerType,
                    CanonicalName = item.Identity.CanonicalName,
                    CanonicalKey = item.Identity.CanonicalKey,
                    ResolvedPath = item.Identity.ResolvedWin32Path,
                    Status = status,
                    IsManaged = true,
                    IsDrifted = isDrifted,
                    DesiredOverrideTypes = item.Seed.RequestTypes,
                    LastObservedOverrideTypes = item.ObservedFlags,
                    ObservedRequestTypes = PowerRequestTypeFlags.None,
                    UserNote = item.Seed.Note,
                    DateAddedUtc = item.Seed.DateAddedUtc,
                    FirstSeenUtc = item.Seed.DateAddedUtc,
                    LastSeenUtc = nowUtc
                }
                : new RequestEntity
                {
                    Id = existing.Id,
                    CallerType = existing.CallerType,
                    CanonicalName = existing.CanonicalName,
                    CanonicalKey = existing.CanonicalKey,
                    ResolvedPath = existing.ResolvedPath ?? item.Identity.ResolvedWin32Path,
                    Status = existing.Status,
                    IsManaged = true,
                    IsDrifted = existing.Status == EntityStatus.Blocked && isDrifted,
                    DesiredOverrideTypes = existing.DesiredOverrideTypes == PowerRequestTypeFlags.None
                        ? item.Seed.RequestTypes
                        : existing.DesiredOverrideTypes,
                    LastObservedOverrideTypes = item.ObservedFlags,
                    ObservedRequestTypes = existing.ObservedRequestTypes,
                    LastReason = existing.LastReason,
                    UserNote = string.IsNullOrWhiteSpace(existing.UserNote) ? item.Seed.Note : existing.UserNote,
                    DateAddedUtc = existing.DateAddedUtc,
                    FirstSeenUtc = existing.FirstSeenUtc,
                    LastSeenUtc = nowUtc,
                    LastViolationUtc = existing.LastViolationUtc,
                    TotalViolationCount = existing.TotalViolationCount
                };

            var saved = _store.UpsertEntity(entity);
            _store.UpsertEntityInstance(
                saved.Id,
                item.Seed.ExactRawName,
                item.Identity.HardwareInstanceId,
                item.Identity.ResolvedWin32Path,
                isOverrideActive: item.State == ReconciliationState.Found,
                observedUtc: nowUtc,
                incrementSeenCount: existing is null);

            if (existing is null)
            {
                entitiesImported++;
                _store.AppendChangeLog(new ChangeLogEntry
                {
                    TimestampUtc = nowUtc,
                    ActionType = ChangeActionType.SeedImported,
                    EntityId = saved.Id,
                    TargetDescription = $"{saved.CallerType}: {saved.CanonicalName}",
                    NewValue = $"{saved.Status} ({PowerRequestTypeHelper.FormatFlags(saved.DesiredOverrideTypes)}) [{item.State}]",
                    Succeeded = true,
                    Initiator = initiator
                });
            }
        }

        foreach (var item in report.Settings)
        {
            var existing = _store.GetManagedSettingByKey(item.Seed.SettingKey);
            _store.UpsertManagedSetting(new ManagedSetting
            {
                SettingKey = item.Seed.SettingKey,
                Category = item.Seed.Category,
                ScopeId = item.Seed.ScopeId,
                DisplayName = item.Seed.DisplayName,
                OriginalValue = existing?.OriginalValue ?? item.Seed.OriginalValue,
                DesiredValue = item.Seed.DesiredValue,
                LastObservedValue = item.ObservedValue ?? existing?.LastObservedValue,
                IsLocked = item.Seed.IsLocked,
                LockReason = item.Seed.LockReason,
                IsManaged = true,
                LastCheckedUtc = item.ObservedValue is not null ? nowUtc : existing?.LastCheckedUtc,
                UpdatedUtc = nowUtc
            });

            if (existing is null)
            {
                settingsImported++;
            }
        }

        foreach (var note in report.ExternalNotes)
        {
            var existsBefore = _store.GetAllExternalNotes().Any(n => n.NoteKey == note.NoteKey);
            _store.UpsertExternalNote(new ExternalNote
            {
                NoteKey = note.NoteKey,
                Title = note.Title,
                Content = note.Content,
                IsSeed = true,
                UpdatedUtc = nowUtc
            });
            if (!existsBefore)
            {
                notesImported++;
            }
        }

        var alreadyImported = entitiesImported == 0 && settingsImported == 0 && notesImported == 0;
        if (!alreadyImported)
        {
            _store.SetAppSetting("seed_imported_utc", WakeGuardStore.ToIsoUtc(nowUtc), nowUtc);
        }

        return new SeedImportSummary(entitiesImported, settingsImported, notesImported, alreadyImported);
    }
}
