using System.Text.Json;
using System.Text.Json.Serialization;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Core.Storage;

public sealed record StateExportDocument(
    int SchemaVersion,
    DateTimeOffset ExportedUtc,
    IReadOnlyList<RequestEntity> Entities,
    IReadOnlyList<ManagedSetting> ManagedSettings,
    IReadOnlyList<ExternalNote> ExternalNotes,
    IReadOnlyDictionary<string, string> AppSettings,
    HeuristicBaselineState? LearnedProfile = null);

public sealed record StateImportResult(
    int EntitiesImported,
    int InstancesImported,
    int ManagedSettingsImported,
    int ExternalNotesImported,
    int AppSettingsImported,
    bool LearnedProfileImported = false);

/// <summary>
/// Exports and idempotently imports WakeGuard managed state as JSON.
/// </summary>
public sealed class StateExportService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly WakeGuardStore _store;
    private readonly SleepControlConfigStore? _configStore;

    public StateExportService(WakeGuardStore store, SleepControlConfigStore? configStore = null)
    {
        _store = store;
        _configStore = configStore;
    }

    public string ExportToJson(DateTimeOffset exportedUtc)
    {
        var doc = new StateExportDocument(
            WakeGuardDatabase.CurrentSchemaVersion,
            exportedUtc,
            _store.GetEntitiesOrdered(includeInstances: true),
            _store.GetAllManagedSettings(),
            _store.GetAllExternalNotes(),
            _store.GetAllAppSettings(),
            _configStore?.LoadHeuristicBaseline());

        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public StateImportResult ImportFromJson(string json, DateTimeOffset importedUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var doc = JsonSerializer.Deserialize<StateExportDocument>(json, JsonOptions)
                  ?? throw new InvalidDataException("Invalid WakeGuard export JSON.");

        var entitiesImported = 0;
        var instancesImported = 0;
        foreach (var entity in doc.Entities ?? [])
        {
            var upserted = _store.UpsertEntity(new RequestEntity
            {
                CallerType = entity.CallerType,
                CanonicalName = entity.CanonicalName,
                CanonicalKey = entity.CanonicalKey,
                ResolvedPath = entity.ResolvedPath,
                Status = entity.Status,
                IsManaged = entity.IsManaged,
                IsDrifted = entity.IsDrifted,
                DesiredOverrideTypes = entity.DesiredOverrideTypes,
                LastObservedOverrideTypes = entity.LastObservedOverrideTypes,
                ObservedRequestTypes = entity.ObservedRequestTypes,
                LastReason = entity.LastReason,
                UserNote = entity.UserNote,
                DateAddedUtc = entity.DateAddedUtc,
                FirstSeenUtc = entity.FirstSeenUtc,
                LastSeenUtc = entity.LastSeenUtc,
                LastViolationUtc = entity.LastViolationUtc,
                TotalViolationCount = entity.TotalViolationCount
            });
            entitiesImported++;

            foreach (var inst in entity.Instances ?? [])
            {
                _store.UpsertEntityInstance(
                    upserted.Id,
                    inst.RawCallerName,
                    inst.HardwareInstanceId,
                    inst.ResolvedPath,
                    inst.IsOverrideActive,
                    inst.LastSeenUtc,
                    incrementSeenCount: false);
                instancesImported++;
            }
        }

        var settingsImported = 0;
        foreach (var setting in doc.ManagedSettings ?? [])
        {
            _store.UpsertManagedSetting(new ManagedSetting
            {
                SettingKey = setting.SettingKey,
                Category = setting.Category,
                ScopeId = setting.ScopeId,
                DisplayName = setting.DisplayName,
                OriginalValue = setting.OriginalValue,
                DesiredValue = setting.DesiredValue,
                LastObservedValue = setting.LastObservedValue,
                IsLocked = setting.IsLocked,
                LockReason = setting.LockReason,
                IsManaged = setting.IsManaged,
                LastCheckedUtc = setting.LastCheckedUtc,
                UpdatedUtc = setting.UpdatedUtc
            });
            settingsImported++;
        }

        var notesImported = 0;
        foreach (var note in doc.ExternalNotes ?? [])
        {
            _store.UpsertExternalNote(new ExternalNote
            {
                NoteKey = note.NoteKey,
                Title = note.Title,
                Content = note.Content,
                IsSeed = note.IsSeed,
                UpdatedUtc = note.UpdatedUtc
            });
            notesImported++;
        }

        var appSettingsImported = 0;
        if (doc.AppSettings is not null)
        {
            foreach (var (key, value) in doc.AppSettings)
            {
                _store.SetAppSetting(key, value, importedUtc);
                appSettingsImported++;
            }
        }

        var learnedProfileImported = false;
        if (doc.LearnedProfile is not null && _configStore is not null)
        {
            var migrated = LearnedProfileMigrator.MigrateToCurrent(doc.LearnedProfile, importedUtc);
            _configStore.SaveHeuristicBaseline(migrated, importedUtc);
            learnedProfileImported = true;
        }
        else if (_configStore is not null
                 && doc.AppSettings is not null
                 && doc.AppSettings.TryGetValue(SleepControlConfigStore.HeuristicBaselineKey, out var legacyBaselineJson)
                 && !string.IsNullOrWhiteSpace(legacyBaselineJson))
        {
            try
            {
                var legacyBaseline = JsonSerializer.Deserialize<HeuristicBaselineState>(legacyBaselineJson, JsonOptions);
                if (legacyBaseline?.Signals is not null)
                {
                    var migrated = LearnedProfileMigrator.MigrateToCurrent(legacyBaseline, importedUtc);
                    _configStore.SaveHeuristicBaseline(migrated, importedUtc);
                    learnedProfileImported = true;
                }
            }
            catch
            {
                // Ignore malformed legacy baseline blobs so the rest of the state import still succeeds
            }
        }

        return new StateImportResult(
            entitiesImported,
            instancesImported,
            settingsImported,
            notesImported,
            appSettingsImported,
            learnedProfileImported);
    }
}
