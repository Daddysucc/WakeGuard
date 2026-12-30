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

        // Validate and migrate any learned profile BEFORE mutating SQLite.
        HeuristicBaselineState? migratedBaseline = null;
        if (doc.LearnedProfile is not null && _configStore is not null)
        {
            migratedBaseline = LearnedProfileMigrator.MigrateToCurrent(doc.LearnedProfile, importedUtc);
        }

        var filteredAppSettings = new List<KeyValuePair<string, string>>();
        if (doc.AppSettings is not null)
        {
            foreach (var (key, value) in doc.AppSettings)
            {
                // Never import machine-specific active temporary OS mitigations from a backup/another PC.
                if (string.Equals(key, SleepControlConfigStore.HeuristicMitigationsKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(key, SleepControlConfigStore.HeuristicBaselineKey, StringComparison.OrdinalIgnoreCase))
                {
                    // Skip legacy SQLite baseline blob when a top-level LearnedProfile is present, or if corrupt/unreadable.
                    if (migratedBaseline is not null || string.IsNullOrWhiteSpace(value))
                    {
                        continue;
                    }

                    try
                    {
                        var legacyBaseline = JsonSerializer.Deserialize<HeuristicBaselineState>(value, JsonOptions);
                        if (legacyBaseline?.Signals is null)
                        {
                            continue;
                        }

                        var migratedLegacy = LearnedProfileMigrator.MigrateToCurrent(legacyBaseline, importedUtc);
                        if (_configStore is not null)
                        {
                            migratedBaseline = migratedLegacy;
                            // Will be saved via SaveHeuristicBaseline (clearing legacy SQLite blob).
                            continue;
                        }
                    }
                    catch
                    {
                        // Skip corrupt or unsupported legacy baseline blobs instead of persisting them in app_settings.
                        continue;
                    }
                }

                filteredAppSettings.Add(new KeyValuePair<string, string>(key, value));
            }
        }

        var (entitiesImported, instancesImported, settingsImported, notesImported, appSettingsImported) =
            _store.ImportStateTransaction(
                doc.Entities ?? [],
                doc.ManagedSettings ?? [],
                doc.ExternalNotes ?? [],
                filteredAppSettings,
                importedUtc);

        var learnedProfileImported = false;
        if (migratedBaseline is not null && _configStore is not null)
        {
            _configStore.SaveHeuristicBaseline(migratedBaseline, importedUtc);
            learnedProfileImported = true;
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
