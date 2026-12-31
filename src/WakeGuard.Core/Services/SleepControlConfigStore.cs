using System.Text.Json;
using System.Text.Json.Serialization;
using WakeGuard.Core.Models;
using WakeGuard.Core.Storage;

namespace WakeGuard.Core.Services;

/// <summary>
/// Persists Keep Awake and Auto-Sleep configuration JSON in SQLite <c>app_settings</c>.
/// </summary>
public sealed class SleepControlConfigStore
{
    public const string SettingsKey = "sleep_control_config";
    public const string HeuristicBaselineKey = "heuristic_baseline";
    public const string HeuristicMitigationsKey = "heuristic_mitigations";
    public const string ThemeSettingKey = "app_theme";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private readonly WakeGuardStore _store;
    private readonly UserLearnedProfileStore? _userProfileStore;

    public SleepControlConfigStore(WakeGuardStore store, UserLearnedProfileStore? userProfileStore = null)
    {
        _store = store;
        _userProfileStore = userProfileStore;
    }

    public UserLearnedProfileStore? UserProfileStore => _userProfileStore;

    public bool HasSavedSettings() =>
        !string.IsNullOrWhiteSpace(_store.GetAppSetting(SettingsKey));

    public SleepControlSettings Load()
    {
        var raw = _store.GetAppSetting(SettingsKey);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new SleepControlSettings();
        }

        try
        {
            bool hasPresenceAndMedia = false;
            bool hasStartupBehavior = false;
            using (var doc = JsonDocument.Parse(raw))
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, nameof(SleepControlSettings.PresenceAndMedia), StringComparison.OrdinalIgnoreCase))
                        {
                            hasPresenceAndMedia = true;
                        }
                        else if (string.Equals(prop.Name, nameof(SleepControlSettings.StartupBehavior), StringComparison.OrdinalIgnoreCase))
                        {
                            hasStartupBehavior = true;
                        }
                    }
                }
            }

            var parsed = JsonSerializer.Deserialize<SleepControlSettings>(raw, JsonOptions);
            if (parsed is null)
            {
                return new SleepControlSettings();
            }

            parsed.PresenceAndMedia ??= new PresenceAndMediaPolicy();
            parsed.KeepAwake ??= new KeepAwakeConfig();
            parsed.AutoSleep ??= new AutoSleepConfig();
            parsed.Heuristic ??= new HeuristicConfig();

            if (!hasPresenceAndMedia)
            {
                if (parsed.Mode == SleepControlMode.AutoSleep)
                {
                    parsed.PullSharedPolicyFromAutoSleep();
                }
                else
                {
                    parsed.PullSharedPolicyFromHeuristic();
                }
            }

            if (!hasStartupBehavior)
            {
                parsed.StartupBehavior = parsed.KeepAwake.StartupMode switch
                {
                    StartupKeepAwakeMode.AutoStartKeepAwake => StartupBehavior.StartKeepAwakePreset,
                    StartupKeepAwakeMode.RestoreHeuristic => StartupBehavior.StartHeuristic,
                    _ => StartupBehavior.ResumeLastMode
                };
            }

            parsed.PowerActionCountdownSeconds = Math.Clamp(parsed.PowerActionCountdownSeconds, 3, 60);
            parsed.ClampPresenceAndMedia();
            parsed.SyncSharedPolicyToModes();
            parsed.AutoSleep.PreSleepWarningSeconds = Math.Clamp(parsed.AutoSleep.PreSleepWarningSeconds, 0, 120);
            parsed.AutoSleep.AudioGraceHoldSeconds = Math.Clamp(parsed.AutoSleep.AudioGraceHoldSeconds, 0, 120);
            parsed.AutoSleep.MouseJitterTolerancePx = Math.Clamp(parsed.AutoSleep.MouseJitterTolerancePx, 0, 50);
            parsed.AutoSleep.DisplayIdleMinutes = Math.Clamp(parsed.AutoSleep.DisplayIdleMinutes, 1, 1440);
            parsed.AutoSleep.SleepIdleMinutes = Math.Clamp(parsed.AutoSleep.SleepIdleMinutes, 1, 1440);
            parsed.AutoSleep.PowerPlanIdleMinutes = Math.Clamp(parsed.AutoSleep.PowerPlanIdleMinutes, 1, 240);
            parsed.AutoSleep.UnattendedGameFallbackMinutes = Math.Clamp(parsed.AutoSleep.UnattendedGameFallbackMinutes, 0, 480);
            parsed.AutoSleep.GameAltTabGraceSeconds = Math.Clamp(parsed.AutoSleep.GameAltTabGraceSeconds, 0, 300);
            parsed.AutoSleep.RdpIdleFallbackMinutes = Math.Clamp(parsed.AutoSleep.RdpIdleFallbackMinutes, 0, 480);
            parsed.AutoSleep.StreamEndedGraceMinutes = Math.Clamp(parsed.AutoSleep.StreamEndedGraceMinutes, 0, 60);
            parsed.AutoSleep.StreamClientIdleMinutes = Math.Clamp(parsed.AutoSleep.StreamClientIdleMinutes, 0, 480);
            parsed.AutoSleep.StreamIdleFallbackMinutes = Math.Clamp(parsed.AutoSleep.StreamIdleFallbackMinutes, 0, 480);
            parsed.Heuristic.PreSleepWarningSeconds = Math.Clamp(parsed.Heuristic.PreSleepWarningSeconds, 0, 120);
            parsed.Heuristic.MouseJitterTolerancePx = Math.Clamp(parsed.Heuristic.MouseJitterTolerancePx, 0, 50);
            parsed.Heuristic.StuckRequestThresholdMinutes = Math.Clamp(parsed.Heuristic.StuckRequestThresholdMinutes, 5, 240);
            parsed.Heuristic.StuckDisplayRequestThresholdMinutes = Math.Clamp(parsed.Heuristic.StuckDisplayRequestThresholdMinutes, 15, 240);
            parsed.Heuristic.GhostWakeObservationMinutes = Math.Clamp(parsed.Heuristic.GhostWakeObservationMinutes, 1, 15);
            parsed.Heuristic.RepeatGhostWakeThreshold = Math.Clamp(parsed.Heuristic.RepeatGhostWakeThreshold, 2, 10);
            parsed.Heuristic.RepeatGhostWakeWindowDays = Math.Clamp(parsed.Heuristic.RepeatGhostWakeWindowDays, 1, 30);
            parsed.Heuristic.RepeatGhostWakeWindowHours = parsed.Heuristic.RepeatGhostWakeWindowHours <= 0
                ? 24
                : Math.Clamp(parsed.Heuristic.RepeatGhostWakeWindowHours, 1, 168);
            parsed.Heuristic.MitigationTtlHours = Math.Clamp(parsed.Heuristic.MitigationTtlHours, 1, 168);
            parsed.Heuristic.MitigationProbeWindowMinutes = Math.Clamp(parsed.Heuristic.MitigationProbeWindowMinutes, 2, 120);
            parsed.Heuristic.UnattendedGameFallbackMinutes = Math.Clamp(parsed.Heuristic.UnattendedGameFallbackMinutes, 0, 480);
            parsed.Heuristic.GameAltTabGraceSeconds = Math.Clamp(parsed.Heuristic.GameAltTabGraceSeconds, 0, 300);
            parsed.Heuristic.RdpIdleFallbackMinutes = Math.Clamp(parsed.Heuristic.RdpIdleFallbackMinutes, 0, 480);
            parsed.Heuristic.StreamEndedGraceMinutes = Math.Clamp(parsed.Heuristic.StreamEndedGraceMinutes, 0, 60);
            parsed.Heuristic.StreamClientIdleMinutes = Math.Clamp(parsed.Heuristic.StreamClientIdleMinutes, 0, 480);
            parsed.Heuristic.StreamIdleFallbackMinutes = Math.Clamp(parsed.Heuristic.StreamIdleFallbackMinutes, 0, 480);
            parsed.Heuristic.MediaLeftPlayingMinutes = Math.Clamp(parsed.Heuristic.MediaLeftPlayingMinutes, 30, 480);
            parsed.Heuristic.CustomQuietMinutesAc = Math.Clamp(parsed.Heuristic.CustomQuietMinutesAc, 0, 240);
            parsed.Heuristic.CustomQuietMinutesBattery = Math.Clamp(parsed.Heuristic.CustomQuietMinutesBattery, 0, 240);
            parsed.Heuristic.PostGhostWakeFastSleepMinutes = Math.Clamp(parsed.Heuristic.PostGhostWakeFastSleepMinutes, 0, 15);
            parsed.Heuristic.LowBatteryForceSleepPercent = parsed.Heuristic.LowBatteryForceSleepPercent <= 0
                ? 0
                : Math.Clamp(parsed.Heuristic.LowBatteryForceSleepPercent, 5, 40);
            parsed.GameFilters ??= new GameFilterLists();
            parsed.GameFilters.Allowlist = GameDetectionClassifier.NormalizeFilterEntries(parsed.GameFilters.Allowlist);
            parsed.GameFilters.IgnoreList = GameDetectionClassifier.NormalizeFilterEntries(parsed.GameFilters.IgnoreList);
            return parsed;
        }
        catch
        {
            return new SleepControlSettings();
        }
    }

    /// <summary>
    /// Deep copy via the same JSON shape used for persistence, so a clone carries exactly what a
    /// save/load round-trip would.
    /// </summary>
    public static SleepControlSettings Clone(SleepControlSettings settings) =>
        JsonSerializer.Deserialize<SleepControlSettings>(JsonSerializer.Serialize(settings, JsonOptions), JsonOptions)
        ?? new SleepControlSettings();

    public void Save(SleepControlSettings settings, DateTimeOffset nowUtc)
    {
        settings.PresenceAndMedia ??= new PresenceAndMediaPolicy();
        settings.ClampPresenceAndMedia();
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        _store.SetAppSetting(SettingsKey, json, nowUtc);
    }

    public HeuristicBaselineState? LoadHeuristicBaseline()
    {
        if (_userProfileStore is not null)
        {
            // Let transient IOException propagate so callers distinguish a locked profile from an absent one
            // and never overwrite the user's learned profile with cold-start defaults.
            var perUser = _userProfileStore.Load();
            if (perUser is not null)
            {
                return perUser;
            }
        }

        var raw = _store.GetAppSetting(HeuristicBaselineKey);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<HeuristicBaselineState>(raw, JsonOptions);
            if (parsed is null || parsed.Signals is null)
            {
                return null;
            }

            var migrated = LearnedProfileMigrator.MigrateToCurrent(parsed, DateTimeOffset.UtcNow);
            if (_userProfileStore is not null)
            {
                // Lossless one-time upgrade from legacy SQLite blob to per-SID storage (best-effort so transient I/O errors never wipe state)
                try
                {
                    _userProfileStore.Save(migrated, migrated.LastSavedUtc != default ? migrated.LastSavedUtc : DateTimeOffset.UtcNow);
                }
                catch
                {
                    // Keep returning migrated in-memory profile
                }
            }
            return migrated;
        }
        catch
        {
            return null;
        }
    }

    public void SaveHeuristicBaseline(HeuristicBaselineState baseline, DateTimeOffset nowUtc)
    {
        baseline.SchemaVersion = HeuristicBaselineState.CurrentSchemaVersion;
        baseline.LastSavedUtc = nowUtc;
        if (_userProfileStore is not null)
        {
            _userProfileStore.Save(baseline, nowUtc);
            // Clear legacy SQLite blob once per-SID storage succeeds so stale v1 data can never resurrect.
            _store.SetAppSetting(HeuristicBaselineKey, string.Empty, nowUtc);
            return;
        }

        var json = JsonSerializer.Serialize(baseline, JsonOptions);
        _store.SetAppSetting(HeuristicBaselineKey, json, nowUtc);
    }

    public string ExportLearnedProfileJson(HeuristicBaselineState baseline, DateTimeOffset exportedUtc) =>
        UserLearnedProfileStore.ExportToJson(baseline, exportedUtc);

    public LearnedProfileImportResult ImportLearnedProfileJson(
        string json,
        DateTimeOffset importedUtc,
        string? currentHardwareHash = null,
        IReadOnlyList<DailyOutcomeBucket>? preserveLocalOutcomes = null,
        IReadOnlyList<LearningChangeEvent>? preserveLocalLearningChanges = null)
    {
        var existing = (preserveLocalOutcomes is null || preserveLocalLearningChanges is null)
            ? LoadHeuristicBaseline()
            : null;
        var outcomesToPreserve = preserveLocalOutcomes ?? existing?.RecentDailyOutcomes;
        var changesToPreserve = preserveLocalLearningChanges ?? existing?.RecentLearningChanges;
        var result = UserLearnedProfileStore.ImportFromJson(json, importedUtc, currentHardwareHash, outcomesToPreserve, changesToPreserve);
        SaveHeuristicBaseline(result.Baseline, importedUtc);
        return result;
    }

    public HeuristicMitigationStoreState LoadHeuristicMitigations()
    {
        var raw = _store.GetAppSetting(HeuristicMitigationsKey);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new HeuristicMitigationStoreState();
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<HeuristicMitigationStoreState>(raw, JsonOptions);
            if (parsed is null)
            {
                return new HeuristicMitigationStoreState();
            }

            parsed.GhostWakeIncidents ??= [];
            parsed.GhostWakeIncidents.RemoveAll(g => g is null);
            parsed.ActiveMitigations ??= [];
            parsed.ActiveMitigations.RemoveAll(m => m is null);
            parsed.AlwaysAllowedKeys = parsed.AlwaysAllowedKeys is not null
                ? new HashSet<string>(parsed.AlwaysAllowedKeys.Where(k => !string.IsNullOrWhiteSpace(k)), StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var alwaysAllowedAdded = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            if (parsed.AlwaysAllowedAddedUtc is not null)
            {
                foreach (var kv in parsed.AlwaysAllowedAddedUtc)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key)
                        && parsed.AlwaysAllowedKeys.Contains(kv.Key)
                        && kv.Value != default
                        && kv.Value != DateTimeOffset.MinValue)
                    {
                        alwaysAllowedAdded[kv.Key] = kv.Value;
                    }
                }
            }
            parsed.AlwaysAllowedAddedUtc = alwaysAllowedAdded;
            var history = new Dictionary<string, WakelockVerdictHistory>(StringComparer.OrdinalIgnoreCase);
            if (parsed.WakelockHistory is not null)
            {
                foreach (var kv in parsed.WakelockHistory)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
                    {
                        history[kv.Key] = kv.Value;
                    }
                }
            }
            parsed.WakelockHistory = history;
            return parsed;
        }
        catch
        {
            return new HeuristicMitigationStoreState();
        }
    }

    public void SaveHeuristicMitigations(HeuristicMitigationStoreState state, DateTimeOffset nowUtc)
    {
        var json = JsonSerializer.Serialize(state, JsonOptions);
        _store.SetAppSetting(HeuristicMitigationsKey, json, nowUtc);
    }

    public AppThemePreference LoadThemePreference()
    {
        var raw = _store.GetAppSetting(ThemeSettingKey);
        return Enum.TryParse<AppThemePreference>(raw, ignoreCase: true, out var parsed)
            ? parsed
            : AppThemePreference.System;
    }

    public void SaveThemePreference(AppThemePreference theme, DateTimeOffset nowUtc) =>
        _store.SetAppSetting(ThemeSettingKey, theme.ToString(), nowUtc);

    public static bool RemoveAlwaysAllowedKeys(
        WakeGuardStore store,
        string? canonicalKey,
        string? canonicalName,
        DateTimeOffset nowUtc)
    {
        var raw = store.GetAppSetting(HeuristicMitigationsKey);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        try
        {
            var state = JsonSerializer.Deserialize<HeuristicMitigationStoreState>(raw, JsonOptions);
            if (state?.AlwaysAllowedKeys is null || state.AlwaysAllowedKeys.Count == 0)
            {
                return false;
            }

            var set = new HashSet<string>(state.AlwaysAllowedKeys, StringComparer.OrdinalIgnoreCase);
            var addedMap = state.AlwaysAllowedAddedUtc is not null
                ? new Dictionary<string, DateTimeOffset>(state.AlwaysAllowedAddedUtc, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            var changed = false;
            if (!string.IsNullOrWhiteSpace(canonicalKey))
            {
                var trimmedKey = canonicalKey.Trim();
                if (set.Remove(trimmedKey)) changed = true;
                if (addedMap.Remove(trimmedKey)) changed = true;
            }
            if (!string.IsNullOrWhiteSpace(canonicalName))
            {
                var trimmedName = canonicalName.Trim();
                if (set.Remove(trimmedName)) changed = true;
                if (addedMap.Remove(trimmedName)) changed = true;
            }

            if (!changed)
            {
                return false;
            }

            state.AlwaysAllowedKeys = set;
            state.AlwaysAllowedAddedUtc = addedMap;
            store.SetAppSetting(HeuristicMitigationsKey, JsonSerializer.Serialize(state, JsonOptions), nowUtc);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
