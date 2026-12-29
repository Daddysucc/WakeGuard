using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Core.Storage;

/// <summary>
/// Shared writability probing for portable non-admin fallback when <c>%ProgramData%</c> is read-only.
/// </summary>
public static class StoragePathHelper
{
    private static readonly ConcurrentDictionary<string, bool> WritabilityCache = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsDirectoryWritable(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        var full = Path.GetFullPath(directoryPath);
        return WritabilityCache.GetOrAdd(full, static path => ProbeDirectoryWritable(path));
    }

    internal static bool ProbeDirectoryWritable(string directoryPath)
    {
        try
        {
            Directory.CreateDirectory(directoryPath);
            var probePath = Path.Combine(directoryPath, $".wg-write-probe-{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                fs.WriteByte(0);
            }
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }
}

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
            state.SchemaVersion = 2;
        }

        if (state.SchemaVersion < 3)
        {
            SanitizeV2ToV3(state, nowUtc);
            state.SchemaVersion = HeuristicBaselineState.CurrentSchemaVersion;
        }

        state.EnsureRoutinesNormalized();
        return state;
    }

    private static readonly HashSet<string> LegacyResidentTrayDaemons = new(StringComparer.OrdinalIgnoreCase)
    {
        "hass.agent", "blitz", "overwolf", "overwolfbrowser", "lghub_agent", "steelseriesgg",
        "steelseriessonar", "sonar", "discord", "steamwebhelper", "nvcontainer", "nvidia share",
        "widgets", "phoneexperiencehost", "compattelrunner", "searchindexer", "msmpeng",
        "tiworker", "trustedinstaller"
    };

    private static readonly HashSet<string> LegacyAmbientBrowsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "vivaldi", "chrome", "msedge", "firefox", "brave", "opera", "arc", "waterfox", "explorer"
    };

    private static void SanitizeV2ToV3(HeuristicBaselineState state, DateTimeOffset nowUtc)
    {
        state.EnsureRoutinesNormalized(force: true);

        // 1. Remove audiodg ghost entries completely
        state.AppHabits.Remove("audiodg");
        state.AppHabits.Remove("audiodg.exe");
        state.AppCare.Remove("audiodg");
        state.AppCare.Remove("audiodg.exe");
        state.RecurringJobs.Remove("audiodg");
        state.RecurringJobs.Remove("audiodg.exe");
        state.LearnedAppKinds.Remove("audiodg");
        state.LearnedAppKinds.Remove("audiodg.exe");

        // 2. Prune resident OS/tray daemons, scattered jobs, and non-Protected ambient browsers from RecurringJobs
        var jobsToRemove = new List<string>();
        foreach (var (rawKey, rec) in state.RecurringJobs)
        {
            var key = HeuristicBaselineTracker.AppKey(rawKey);
            var isProtected = state.AppCare.TryGetValue(key, out var careRec)
                && careRec is not null
                && careRec.Care >= 1.8
                && careRec.Care >= 2.0 * careRec.Ignore;

            if (key.Length == 0
                || HeuristicBaselineTracker.IsSelfProcess(key)
                || HeuristicBaselineTracker.IsOsHostNonPromotionProcess(key)
                || (!isProtected && LegacyResidentTrayDaemons.Contains(key))
                || (!isProtected && LegacyAmbientBrowsers.Contains(key))
                || HeuristicBaselineTracker.IsAlwaysResidentDaemonInState(state, key, nowUtc))
            {
                jobsToRemove.Add(rawKey);
                continue;
            }

            if (!isProtected && rec.StartsUtc is { Count: >= 5 })
            {
                var distinctHours = rec.StartsUtc.Select(s => s.ToLocalTime().Hour).Distinct().Count();
                if (distinctHours >= 5)
                {
                    jobsToRemove.Add(rawKey);
                }
            }
        }
        foreach (var k in jobsToRemove)
        {
            state.RecurringJobs.Remove(k);
        }

        // 3. Repair pre-Stage-1 WoW/game-inflated Gpu.WorkP50 / WorkP85
        var hasGamingHistory = state.Routine.GameAwayCounts.Sum() > 0.0
            || state.Routine.HourlyGamingMinutes.Sum() > 0.0
            || state.LearnedAppKinds.Values.Any(x => x.GameMinutes > 0.0);
        if (hasGamingHistory)
        {
            foreach (var dict in new[] { state.Signals, state.BatterySignals, state.ContextSignals })
            {
                foreach (var (k, rec) in dict)
                {
                    if (rec is null) continue;
                    var isGpu = string.Equals(k, HeuristicBaselineTracker.KeyGpu, StringComparison.OrdinalIgnoreCase)
                        || k.EndsWith(":Gpu", StringComparison.OrdinalIgnoreCase);
                    if (isGpu && rec.WorkP50 > 20.0)
                    {
                        rec.WorkP50 = Math.Min(rec.WorkP50, Math.Max(12.0, rec.UpperP85 + 8.0));
                        rec.WorkP85 = Math.Min(rec.WorkP85, Math.Max(rec.WorkP50, 24.0));
                        rec.WorkSampleMinutes = Math.Min(rec.WorkSampleMinutes, 12.0);
                    }
                }
            }
        }

        // 4. Rebalance audiodg.exe-skewed MediaAwayCounts back into Normal AwayCounts
        foreach (var p in state.AllRoutines())
        {
            var mediaSum = p.MediaAwayCounts.Sum();
            var normalSum = p.AwayCounts.Sum();
            var obsSum = Math.Max(1.0, p.HourlyObservedMinutes.Sum());
            var mediaShare = p.HourlyMediaMinutes.Sum() / obsSum;
            if (mediaSum > Math.Max(6.0, normalSum * 1.15) && mediaShare < 0.35)
            {
                for (var i = 0; i < p.MediaAwayCounts.Length && i < p.AwayCounts.Length; i++)
                {
                    var transfer = p.MediaAwayCounts[i] * 0.65;
                    p.MediaAwayCounts[i] -= transfer;
                    p.AwayCounts[i] += transfer;
                }
            }
        }

        // 5. Ensure new Stage 2 fields are initialized cleanly
        state.WakelockPosteriors ??= new Dictionary<string, WakelockPosteriorRecord>(StringComparer.OrdinalIgnoreCase);
        if (state.AdaptiveLambdaOffsetByDaypart is null || state.AdaptiveLambdaOffsetByDaypart.Length != 4)
        {
            state.AdaptiveLambdaOffsetByDaypart = new double[4];
        }
    }
}

/// <summary>
/// Persists the learned heuristic profile per interactive Windows user SID under
/// <c>%ProgramData%\WakeGuard\Profiles\&lt;InteractiveUserSid&gt;\learned-profile.json</c>
/// (falling back to <c>%LocalAppData%\WakeGuard\Profiles\&lt;InteractiveUserSid&gt;\learned-profile.json</c>
/// when <c>%ProgramData%</c> is not writable) and handles schema-validated, log-free JSON export/import.
/// </summary>
public sealed partial class UserLearnedProfileStore
{
    private const int WtsUserName = 5;
    private const int WtsDomainName = 7;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly bool _usedDefaultPath;
    private readonly Action<string, Exception?>? _diagnosticLogger;

    public UserLearnedProfileStore(string? profileFilePath = null, Action<string, Exception?>? diagnosticLogger = null)
    {
        _diagnosticLogger = diagnosticLogger;
        UserSid = ResolveCurrentUserSid();
        _usedDefaultPath = string.IsNullOrWhiteSpace(profileFilePath);
        ProfileFilePath = _usedDefaultPath
            ? GetDefaultProfilePath(UserSid)
            : profileFilePath!;
    }

    public string UserSid { get; }
    private readonly object _ioLock = new();

    public string ProfileFilePath { get; }
    public string BackupFilePath => $"{ProfileFilePath}.bak";
    public string CorruptBackupFilePath => $"{ProfileFilePath}.corrupt";

    /// <summary>Deletes the per-SID learned profile along with its .bak and .corrupt backups (used by Factory Reset).</summary>
    public int DeleteAllProfileFiles()
    {
        lock (_ioLock)
        {
            var deleted = 0;
            foreach (var path in new[] { ProfileFilePath, BackupFilePath, CorruptBackupFilePath })
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        deleted++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _diagnosticLogger?.Invoke($"Failed to delete profile file '{path}'", ex);
                }
            }
            return deleted;
        }
    }

    public static string ResolveCurrentUserSid()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var interactiveSid = TryResolveInteractiveSessionUserSid();
                if (!string.IsNullOrWhiteSpace(interactiveSid))
                {
                    return interactiveSid;
                }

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

    private static string? TryResolveProcessTokenSid()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var identity = WindowsIdentity.GetCurrent();
                return identity.User?.Value;
            }
        }
        catch
        {
            // Ignore
        }
        return null;
    }

    private static string? TryResolveInteractiveSessionUserSid()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            if (!ProcessIdToSessionId(Environment.ProcessId, out var sessionId) || sessionId <= 0)
            {
                return null;
            }

            var userName = TryQuerySessionString(sessionId, WtsUserName);
            if (string.IsNullOrWhiteSpace(userName))
            {
                return null;
            }

            var domain = TryQuerySessionString(sessionId, WtsDomainName);
            var account = string.IsNullOrWhiteSpace(domain)
                ? new NTAccount(userName)
                : new NTAccount(domain, userName);
            return ((SecurityIdentifier)account.Translate(typeof(SecurityIdentifier))).Value;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryQuerySessionString(int sessionId, int infoClass)
    {
        var buffer = IntPtr.Zero;
        try
        {
            if (WTSQuerySessionInformationW(IntPtr.Zero, sessionId, infoClass, out buffer, out var bytes)
                && buffer != IntPtr.Zero
                && bytes > 0)
            {
                var value = Marshal.PtrToStringUni(buffer)?.Trim('\0', ' ');
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }
        catch
        {
            // Ignore WTS failures
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                WTSFreeMemory(buffer);
            }
        }

        return null;
    }

    public static string GetDefaultProfilePath(
        string? userSid = null,
        string? programDataRoot = null,
        string? localAppDataRoot = null)
    {
        var sid = SanitizePathSegment(string.IsNullOrWhiteSpace(userSid) ? ResolveCurrentUserSid() : userSid);
        var programData = string.IsNullOrWhiteSpace(programDataRoot)
            ? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
            : programDataRoot;
        var localAppData = string.IsNullOrWhiteSpace(localAppDataRoot)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataRoot;
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }

        if (!string.IsNullOrWhiteSpace(programData))
        {
            var primaryDir = Path.Combine(programData, "WakeGuard", "Profiles", sid);
            if (StoragePathHelper.IsDirectoryWritable(primaryDir))
            {
                return Path.Combine(primaryDir, "learned-profile.json");
            }
        }

        return Path.Combine(localAppData, "WakeGuard", "Profiles", sid, "learned-profile.json");
    }

    public HeuristicBaselineState? Load(DateTimeOffset? nowUtc = null)
    {
        lock (_ioLock)
        {
            var effectiveNow = nowUtc ?? DateTimeOffset.UtcNow;

            if (!File.Exists(ProfileFilePath))
            {
                var fromBackup = TryLoadAndMigrateFile(BackupFilePath, effectiveNow, out var backupEx, out _);
                if (fromBackup is not null)
                {
                    _diagnosticLogger?.Invoke($"Primary learned profile '{ProfileFilePath}' missing; recovered from .bak.", backupEx);
                    var preserveSavedUtc = fromBackup.LastSavedUtc != default ? fromBackup.LastSavedUtc : effectiveNow;
                    TrySaveSilently(fromBackup, preserveSavedUtc, backupExistingPrimary: false);
                    return fromBackup;
                }

                if (_usedDefaultPath)
                {
                    var migrated = TryMigrateFromLegacyLocalAppData(effectiveNow);
                    if (migrated is not null)
                    {
                        return migrated;
                    }
                }

                return null;
            }

            var loaded = TryLoadAndMigrateFile(ProfileFilePath, effectiveNow, out var primaryError, out var primaryIsTransientIo);
            if (loaded is not null)
            {
                return loaded;
            }

            if (primaryIsTransientIo)
            {
                _diagnosticLogger?.Invoke(
                    $"Transient I/O error reading learned profile '{ProfileFilePath}'; skipping .corrupt copy and attempting read-only .bak fallback.",
                    primaryError);

                var fallback = TryLoadAndMigrateFile(BackupFilePath, effectiveNow, out var fallbackError, out _);
                if (fallback is not null)
                {
                    return fallback;
                }

                if (fallbackError is not null)
                {
                    _diagnosticLogger?.Invoke(
                        $"Backup learned profile '{BackupFilePath}' also failed to load during transient I/O lock.",
                        fallbackError);
                }

                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primaryError!).Throw();
            }

            _diagnosticLogger?.Invoke(
                $"Failed to load learned profile '{ProfileFilePath}'; attempting .bak recovery.",
                primaryError);
            TryCopyCorruptFile(ProfileFilePath, CorruptBackupFilePath);

            var recovered = TryLoadAndMigrateFile(BackupFilePath, effectiveNow, out var backupError, out _);
            if (recovered is not null)
            {
                _diagnosticLogger?.Invoke(
                    $"Recovered learned profile '{ProfileFilePath}' from backup '{BackupFilePath}'.",
                    null);
                var preserveSavedUtc = recovered.LastSavedUtc != default ? recovered.LastSavedUtc : effectiveNow;
                TrySaveSilently(recovered, preserveSavedUtc, backupExistingPrimary: false);
                return recovered;
            }

            if (backupError is not null)
            {
                _diagnosticLogger?.Invoke(
                    $"Backup learned profile '{BackupFilePath}' also failed to load.",
                    backupError);
            }

            return null;
        }
    }

    private HeuristicBaselineState? TryMigrateFromLegacyLocalAppData(DateTimeOffset nowUtc)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            return null;
        }

        var candidateSids = new List<string> { UserSid };
        var processSid = TryResolveProcessTokenSid();
        if (!string.IsNullOrWhiteSpace(processSid) && !string.Equals(processSid, UserSid, StringComparison.OrdinalIgnoreCase))
        {
            candidateSids.Add(processSid);
        }

        foreach (var rawSid in candidateSids)
        {
            var sid = SanitizePathSegment(rawSid);
            var legacyPath = Path.Combine(localAppData, "WakeGuard", "Profiles", sid, "learned-profile.json");
            if (string.Equals(Path.GetFullPath(legacyPath), Path.GetFullPath(ProfileFilePath), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!File.Exists(legacyPath))
            {
                continue;
            }

            var migrated = TryLoadAndMigrateFile(legacyPath, nowUtc, out var err, out _);
            if (migrated is not null)
            {
                _diagnosticLogger?.Invoke($"Migrated legacy learned profile from '{legacyPath}' to '{ProfileFilePath}'.", null);
                TrySaveSilently(migrated, migrated.LastSavedUtc != default ? migrated.LastSavedUtc : nowUtc);
                return migrated;
            }

            if (err is not null)
            {
                _diagnosticLogger?.Invoke($"Legacy learned profile '{legacyPath}' could not be migrated.", err);
            }
        }

        return null;
    }

    private static readonly int[] IoRetryBackoffMs = [25, 60, 120];

    private static bool IsTransientIoException(Exception ex) =>
        ex is IOException
            and not FileNotFoundException
            and not DirectoryNotFoundException
            and not PathTooLongException;

    private static T ExecuteWithIoRetry<T>(Func<T> action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (attempt < IoRetryBackoffMs.Length && IsTransientIoException(ex))
            {
                Thread.Sleep(IoRetryBackoffMs[attempt]);
            }
        }
    }

    private static void ExecuteWithIoRetry(Action action) =>
        ExecuteWithIoRetry(() =>
        {
            action();
            return 0;
        });

    private static HeuristicBaselineState? TryLoadAndMigrateFile(
        string path,
        DateTimeOffset nowUtc,
        out Exception? error,
        out bool isTransientIoError)
    {
        error = null;
        isTransientIoError = false;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var raw = ExecuteWithIoRetry(() =>
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                return reader.ReadToEnd();
            });
            if (string.IsNullOrWhiteSpace(raw))
            {
                error = new InvalidDataException("Profile file is empty.");
                return null;
            }

            var parsed = JsonSerializer.Deserialize<HeuristicBaselineState>(raw, JsonOptions);
            if (parsed is null || parsed.Signals is null)
            {
                error = new InvalidDataException("Profile JSON deserialized without a Signals dictionary.");
                return null;
            }

            return LearnedProfileMigrator.MigrateToCurrent(parsed, nowUtc);
        }
        catch (Exception ex) when (IsTransientIoException(ex))
        {
            error = ex;
            isTransientIoError = true;
            return null;
        }
        catch (Exception ex)
        {
            error = ex;
            return null;
        }
    }

    private static void TryCopyCorruptFile(string sourcePath, string corruptPath)
    {
        try
        {
            if (File.Exists(sourcePath))
            {
                File.Copy(sourcePath, corruptPath, overwrite: true);
            }
        }
        catch
        {
            // Best-effort forensic copy
        }
    }

    private void TrySaveSilently(HeuristicBaselineState baseline, DateTimeOffset nowUtc, bool backupExistingPrimary = true)
    {
        try
        {
            Save(baseline, nowUtc, backupExistingPrimary);
        }
        catch (Exception ex)
        {
            _diagnosticLogger?.Invoke($"Failed to persist recovered learned profile '{ProfileFilePath}'.", ex);
        }
    }

    public void Save(HeuristicBaselineState baseline, DateTimeOffset nowUtc) =>
        Save(baseline, nowUtc, backupExistingPrimary: true);

    public void Save(HeuristicBaselineState baseline, DateTimeOffset nowUtc, bool backupExistingPrimary)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        lock (_ioLock)
        {
            baseline.SchemaVersion = HeuristicBaselineState.CurrentSchemaVersion;
            baseline.LastSavedUtc = nowUtc;

            var dir = Path.GetDirectoryName(ProfileFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = $"{ProfileFilePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(fs, baseline, JsonOptions);
                    fs.Flush(flushToDisk: true);
                }

                if (backupExistingPrimary && File.Exists(ProfileFilePath))
                {
                    try
                    {
                        ExecuteWithIoRetry(() => File.Replace(tempPath, ProfileFilePath, BackupFilePath, ignoreMetadataErrors: true));
                        return;
                    }
                    catch
                    {
                        // Fall through to File.Move if atomic File.Replace is unsupported or blocked
                    }
                }
                ExecuteWithIoRetry(() => File.Move(tempPath, ProfileFilePath, overwrite: true));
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
    }

    public static string ExportToJson(HeuristicBaselineState baseline, DateTimeOffset exportedUtc)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        // Deep-clone through JSON and strip transient live-absence state so exports exclude raw transient data
        var cloned = CloneState(baseline);
        cloned.PendingAway = null;
        cloned.RecentDailyOutcomes = [];
        cloned.RecentLearningChanges = [];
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
        string? currentHardwareHash = null,
        IReadOnlyList<DailyOutcomeBucket>? preserveLocalOutcomes = null,
        IReadOnlyList<LearningChangeEvent>? preserveLocalLearningChanges = null)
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
        if (preserveLocalOutcomes is not null)
        {
            migrated.RecentDailyOutcomes = preserveLocalOutcomes
                .Where(b => b is not null && !string.IsNullOrWhiteSpace(b.DayKey))
                .Select(b => new DailyOutcomeBucket
                {
                    DayKey = b.DayKey,
                    Sleeps = Math.Max(0, b.Sleeps),
                    PrematureSleeps = Math.Max(0, b.PrematureSleeps),
                    AwakeWhileAwayMinutes = double.IsFinite(b.AwakeWhileAwayMinutes) && b.AwakeWhileAwayMinutes > 0
                        ? b.AwakeWhileAwayMinutes
                        : 0.0
                })
                .ToList();
        }
        if (preserveLocalLearningChanges is not null)
        {
            migrated.RecentLearningChanges = preserveLocalLearningChanges
                .Where(e => e is not null && !string.IsNullOrWhiteSpace(e.Title))
                .Select(e => e with { })
                .ToList();
        }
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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(int dwProcessId, out int pSessionId);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "WTSQuerySessionInformationW")]
    private static extern bool WTSQuerySessionInformationW(
        IntPtr hServer,
        int sessionId,
        int wtsInfoClass,
        out IntPtr ppBuffer,
        out int pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);
}
