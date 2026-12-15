using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Core.Storage;

public sealed record LearnedProfileExportDocument(
    int ProfileSchemaVersion,
    DateTimeOffset ExportedUtc,
    MachineArchetype Archetype,
    HeuristicBaselineState Baseline);

public sealed record LearnedProfileImportResult(
    int SourceSchemaVersion,
    int MigratedToVersion,
    int PrunedEntries,
    bool MaturitySoftenedForHardwareChange,
    HeuristicBaselineState Baseline);

/// <summary>
/// Forward-only schema migrator for <see cref="HeuristicBaselineState"/> so legacy SQLite v1 profiles
/// and older exports upgrade cleanly without data loss.
/// </summary>
public static class LearnedProfileMigrator
{
    public static HeuristicBaselineState MigrateToCurrent(HeuristicBaselineState state, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (state.SchemaVersion > HeuristicBaselineState.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Learned profile schema v{state.SchemaVersion} is newer than supported v{HeuristicBaselineState.CurrentSchemaVersion}.");
        }

        if (state.SchemaVersion < 1)
        {
            state.EnsureRoutinesNormalized(force: true);
            state.SchemaVersion = 1;
        }

        if (state.SchemaVersion < 2)
        {
            state.EnsureRoutinesNormalized(force: true);
            // Stamp legacy default(DateTimeOffset) app entries with nowUtc so migration never triggers
            // immediate 90-day pruning on first launch while starting their aging clock fairly.
            foreach (var rec in state.AppHabits.Values)
            {
                if (rec.LastUpdatedUtc == default && rec.PatienceUpdatedUtc == default && rec.DisplayPatienceUpdatedUtc == default)
                {
                    rec.LastUpdatedUtc = nowUtc;
                }
            }
            foreach (var rec in state.AppCare.Values)
            {
                if (rec.LastUpdatedUtc == default)
                {
                    rec.LastUpdatedUtc = nowUtc;
                }
            }
            foreach (var rec in state.LearnedAppKinds.Values)
            {
                if (rec.LastSeenUtc == default && rec.LastStreamUtc == default)
                {
                    rec.LastSeenUtc = nowUtc;
                }
            }
            // Carry legacy pooled Network quiet/work floor into NetworkDown when upgrading from v1
            if (state.Signals.TryGetValue(HeuristicBaselineTracker.KeyNetwork, out var legacyNet)
                && legacyNet is not null
                && legacyNet.QuietSampleMinutes > 0.001
                && (!state.Signals.TryGetValue(HeuristicBaselineTracker.KeyNetworkDown, out var down)
                    || down is null
                    || down.QuietSampleMinutes <= 0.001))
            {
                state.Signals[HeuristicBaselineTracker.KeyNetworkDown] = new SignalBaselineRecord
                {
                    SignalKey = HeuristicBaselineTracker.KeyNetworkDown,
                    MedianP50 = legacyNet.MedianP50,
                    UpperP85 = legacyNet.UpperP85,
                    MadSpread = legacyNet.MadSpread,
                    QuietSampleMinutes = legacyNet.QuietSampleMinutes,
                    WorkP50 = legacyNet.WorkP50,
                    WorkP85 = legacyNet.WorkP85,
                    WorkSampleMinutes = legacyNet.WorkSampleMinutes,
                    AttendedWorkP50 = legacyNet.AttendedWorkP50,
                    AttendedWorkSampleMinutes = legacyNet.AttendedWorkSampleMinutes,
                    ReliabilityWeight = legacyNet.ReliabilityWeight,
                    FeedbackMultiplier = legacyNet.FeedbackMultiplier,
                    LastFeedbackUtc = legacyNet.LastFeedbackUtc,
                    IsPruned = legacyNet.IsPruned,
                    PrunedNoiseReference = legacyNet.PrunedNoiseReference,
                    LastUpdatedUtc = legacyNet.LastUpdatedUtc == default ? nowUtc : legacyNet.LastUpdatedUtc
                };
            }

            if (state.CreatedUtc == default)
            {
                state.CreatedUtc = nowUtc;
            }
            state.SchemaVersion = HeuristicBaselineState.CurrentSchemaVersion;
        }

        state.EnsureRoutinesNormalized();
        return state;
    }
}

/// <summary>
/// Persists the learned heuristic profile per Windows user SID under <c>%LocalAppData%\WakeGuard\Profiles\&lt;SID&gt;\learned-profile.json</c>
/// and handles schema-validated, log-free JSON export/import.
/// </summary>
public sealed class UserLearnedProfileStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public UserLearnedProfileStore(string? profileFilePath = null)
    {
        UserSid = ResolveCurrentUserSid();
        ProfileFilePath = string.IsNullOrWhiteSpace(profileFilePath)
            ? GetDefaultProfilePath(UserSid)
            : profileFilePath;
    }

    public string UserSid { get; }
    public string ProfileFilePath { get; }

    public static string ResolveCurrentUserSid()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var identity = WindowsIdentity.GetCurrent();
                var sid = identity.User?.Value;
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    return sid;
                }
            }
        }
        catch
        {
            // Fall back to user name when SID resolution is unavailable
        }

        return string.IsNullOrWhiteSpace(Environment.UserName) ? "default" : Environment.UserName;
    }

    public static string GetDefaultProfilePath(string? userSid = null)
    {
        var sid = SanitizePathSegment(string.IsNullOrWhiteSpace(userSid) ? ResolveCurrentUserSid() : userSid);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }
        return Path.Combine(localAppData, "WakeGuard", "Profiles", sid, "learned-profile.json");
    }

    public HeuristicBaselineState? Load(DateTimeOffset? nowUtc = null)
    {
        if (!File.Exists(ProfileFilePath))
        {
            return null;
        }

        try
        {
            var raw = File.ReadAllText(ProfileFilePath);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var parsed = JsonSerializer.Deserialize<HeuristicBaselineState>(raw, JsonOptions);
            if (parsed is null || parsed.Signals is null)
            {
                return null;
            }

            return LearnedProfileMigrator.MigrateToCurrent(parsed, nowUtc ?? DateTimeOffset.UtcNow);
        }
        catch
        {
            return null;
        }
    }

    public void Save(HeuristicBaselineState baseline, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        baseline.SchemaVersion = HeuristicBaselineState.CurrentSchemaVersion;
        baseline.LastSavedUtc = nowUtc;

        var dir = Path.GetDirectoryName(ProfileFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(baseline, JsonOptions);
        var tempPath = $"{ProfileFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, ProfileFilePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore temp cleanup failure
            }
        }
    }

    public static string ExportToJson(HeuristicBaselineState baseline, DateTimeOffset exportedUtc)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        // Deep-clone through JSON and strip transient live-absence state so exports exclude raw transient data
        var cloned = CloneState(baseline);
        cloned.PendingAway = null;
        cloned.RecentDailyOutcomes = [];
        cloned.SchemaVersion = HeuristicBaselineState.CurrentSchemaVersion;

        var doc = new LearnedProfileExportDocument(
            ProfileSchemaVersion: HeuristicBaselineState.CurrentSchemaVersion,
            ExportedUtc: exportedUtc,
            Archetype: cloned.Archetype,
            Baseline: cloned);

        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public static LearnedProfileImportResult ImportFromJson(
        string json,
        DateTimeOffset importedUtc,
        string? currentHardwareHash = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var doc = JsonSerializer.Deserialize<LearnedProfileExportDocument>(json, JsonOptions)
                  ?? throw new InvalidDataException("Invalid WakeGuard learned profile export JSON.");
        if (doc.Baseline is null || doc.Baseline.Signals is null)
        {
            throw new InvalidDataException("Learned profile export is missing baseline data.");
        }
        if (doc.ProfileSchemaVersion > HeuristicBaselineState.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Learned profile export schema v{doc.ProfileSchemaVersion} is newer than supported v{HeuristicBaselineState.CurrentSchemaVersion}.");
        }

        var sourceVersion = doc.Baseline.SchemaVersion > 0
            ? Math.Max(doc.Baseline.SchemaVersion, doc.ProfileSchemaVersion)
            : doc.ProfileSchemaVersion;
        if (doc.Baseline.SchemaVersion == 0 && doc.ProfileSchemaVersion > 0)
        {
            doc.Baseline.SchemaVersion = doc.ProfileSchemaVersion;
        }
        if (doc.Baseline.Archetype == MachineArchetype.Auto && doc.Archetype != MachineArchetype.Auto)
        {
            doc.Baseline.Archetype = doc.Archetype;
        }

        doc.Baseline.PendingAway = null;
        var migrated = LearnedProfileMigrator.MigrateToCurrent(doc.Baseline, importedUtc);
        var tracker = new HeuristicBaselineTracker(migrated, importedUtc);
        var pruned = tracker.PruneUnusedAppEntries(importedUtc);
        var softened = tracker.ApplyHardwareCapabilityHash(currentHardwareHash, importedUtc);
        migrated.LastSavedUtc = importedUtc;

        return new LearnedProfileImportResult(
            SourceSchemaVersion: sourceVersion,
            MigratedToVersion: migrated.SchemaVersion,
            PrunedEntries: pruned,
            MaturitySoftenedForHardwareChange: softened,
            Baseline: tracker.State);
    }

    private static HeuristicBaselineState CloneState(HeuristicBaselineState state)
    {
        var raw = JsonSerializer.Serialize(state, JsonOptions);
        return JsonSerializer.Deserialize<HeuristicBaselineState>(raw, JsonOptions) ?? new HeuristicBaselineState();
    }

    private static string SanitizePathSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return chars.Length == 0 ? "default" : new string(chars);
    }
}
