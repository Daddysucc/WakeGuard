using System.Text.Json;
using System.Text.Json.Serialization;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Storage;

public sealed record StateExportDocument(
    int SchemaVersion,
    DateTimeOffset ExportedUtc,
    IReadOnlyList<RequestEntity> Entities,
    IReadOnlyList<ManagedSetting> ManagedSettings,
    IReadOnlyList<ExternalNote> ExternalNotes,
    IReadOnlyDictionary<string, string> AppSettings);

public sealed record StateImportResult(
    int EntitiesImported,
    int InstancesImported,
    int ManagedSettingsImported,
    int ExternalNotesImported,
    int AppSettingsImported);

/// <summary>
/// Exports and idempotently imports WakeGuard managed state as JSON.
/// </summary>
public sealed class StateExportService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly WakeGuardStore _store;

    public StateExportService(WakeGuardStore store)
    {
        _store = store;
    }

    public string ExportToJson(DateTimeOffset exportedUtc)
    {
        var doc = new StateExportDocument(
            WakeGuardDatabase.CurrentSchemaVersion,
            exportedUtc,
            _store.GetEntitiesOrdered(includeInstances: true),
            _store.GetAllManagedSettings(),
            _store.GetAllExternalNotes(),
            _store.GetAllAppSettings());

        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public StateImportResult ImportFromJson(string json, DateTimeOffset importedUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var doc = JsonSerializer.Deserialize<StateExportDocument>(json, JsonOptions)
                  ?? throw new InvalidDataException("Invalid WakeGuard export JSON.");

        var entitiesImported = 0;
        var instancesImported = 0;
        foreach (var entity in doc.Entities)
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

            foreach (var inst in entity.Instances)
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
        foreach (var setting in doc.ManagedSettings)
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
        foreach (var note in doc.ExternalNotes)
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
        foreach (var (key, value) in doc.AppSettings)
        {
            _store.SetAppSetting(key, value, importedUtc);
            appSettingsImported++;
        }

        return new StateImportResult(
            entitiesImported,
            instancesImported,
            settingsImported,
            notesImported,
            appSettingsImported);
    }
}
