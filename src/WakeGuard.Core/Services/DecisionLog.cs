using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>What Heuristic decided on one tick, in brief.</summary>
public sealed record DecisionSummary(
    HeuristicPhase Phase,
    double Score,
    double Hold,
    bool HoldAwake,
    double? SleepRemainingMinutes,
    string? Reason,
    string? DecisionReason = null);

/// <summary>
/// One line of the decision log: a telemetry tick with Heuristic's decision ("tick"), or an event: "sleep" (the PC was
/// put to sleep / hibernated), "wake" (it resumed) or "cancel" (you cancelled or delayed a countdown).
/// </summary>
public sealed record DecisionLogEntry(
    DateTimeOffset AtUtc,
    string Kind,
    SystemTelemetrySnapshot? Snapshot = null,
    DecisionSummary? Decision = null,
    string? Note = null)
{
    public const string Tick = "tick";
    public const string Sleep = "sleep";
    public const string Wake = "wake";
    public const string Cancel = "cancel";
}

/// <summary>
/// A compact, local-only JSON-lines log of what Heuristic saw and decided, so its judgement can be replayed and
/// measured later (<see cref="DecisionReplay"/>). One file per day; kept for <see cref="RetentionDays"/> days and
/// <see cref="MaxTotalBytes"/> in all. Ticks are written every 10 s while you're away (and whenever the phase
/// changes) and every minute while you're at the PC. Never sent anywhere; failures are ignored.
/// </summary>
public sealed class DecisionLog
{
    public const int RetentionDays = 14;
    public const long MaxTotalBytes = 150L * 1024 * 1024;
    public static readonly TimeSpan AwayInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan PresentInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AwayAfter = TimeSpan.FromMinutes(1);
    private const string FilePrefix = "decisions-";

    public static string SerializeEntry(DecisionLogEntry entry) =>
        JsonSerializer.Serialize(entry, JsonOptions);

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        Converters = { new JsonStringEnumConverter(), new ReadOnlyStringSetConverter() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { AlwaysWriteUnusualDefaults } },
    };

    /// <summary>
    /// Leaving out default values keeps lines short, but a value left out is read back as the constructor parameter's
    /// default: where that isn't the type's zero (e.g. DisplayPowerState = On), the value must always be written.
    /// </summary>
    private static void AlwaysWriteUnusualDefaults(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }
        var ctor = info.Type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
        if (ctor is null)
        {
            return;
        }
        var parameters = ctor.GetParameters();
        foreach (var prop in info.Properties)
        {
            var param = parameters.FirstOrDefault(x => string.Equals(x.Name, prop.Name, StringComparison.OrdinalIgnoreCase));
            if (param is not { HasDefaultValue: true } || param.DefaultValue is null)
            {
                continue;
            }
            var t = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            var isZero = t.IsEnum
                ? Convert.ToInt64(param.DefaultValue, CultureInfo.InvariantCulture) == 0
                : t.IsValueType && Equals(param.DefaultValue, Activator.CreateInstance(t));
            if (!isZero)
            {
                prop.ShouldSerialize = static (_, _) => true;
            }
        }
    }

    private readonly string _directory;
    private readonly object _gate = new();
    private DateTimeOffset _lastTickUtc = DateTimeOffset.MinValue;
    private HeuristicPhase? _lastPhase;
    private DateOnly _lastPrunedDay;

    public DecisionLog(string directory) => _directory = directory;

    public string Directory => _directory;

    /// <summary>Deletes all local decision-log JSONL files (used by Factory Reset).</summary>
    public int ClearAllLogs()
    {
        lock (_gate)
        {
            if (!System.IO.Directory.Exists(_directory))
            {
                return 0;
            }
            var deleted = 0;
            foreach (var file in System.IO.Directory.GetFiles(_directory, FilePrefix + "*.jsonl"))
            {
                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch
                {
                    // Best-effort cleanup
                }
            }
            _lastTickUtc = DateTimeOffset.MinValue;
            _lastPhase = null;
            return deleted;
        }
    }

    /// <summary>Beside WakeGuard's database: %ProgramData%\WakeGuard\decision-log.</summary>
    public static string DefaultDirectory() =>
        Path.Combine(Path.GetDirectoryName(Storage.WakeGuardDatabase.GetDefaultDatabasePath()) ?? ".", "decision-log");

    /// <summary>Logs a tick if it's due (see the class summary). Returns whether it was written.</summary>
    public bool ObserveTick(SystemTelemetrySnapshot telemetry, HeuristicEvaluationResult eval, DateTimeOffset nowUtc)
    {
        var away = telemetry.RawLastInputIdle >= AwayAfter;
        var interval = away ? AwayInterval : PresentInterval;
        lock (_gate)
        {
            if (nowUtc - _lastTickUtc < interval && _lastPhase == eval.Phase && nowUtc >= _lastTickUtc)
            {
                return false;
            }
            _lastTickUtc = nowUtc;
            _lastPhase = eval.Phase;
        }

        var decision = new DecisionSummary(
            eval.Phase,
            Math.Round(eval.CompositeWorkScore, 3),
            Math.Round(eval.HoldThreshold, 3),
            eval.ShouldHoldSystemAwake,
            eval.SleepRemaining is { } rem ? Math.Round(rem.TotalMinutes, 2) : null,
            eval.HoldOrQuietReason,
            eval.DecisionReason);
        // Which processes are running, and each adapter's traffic, aren't used by Heuristic and would dominate the log
        var snap = telemetry with
        {
            RunningProcessNames = new HashSet<string>(),
            AdapterNetworkKBps = new Dictionary<string, double>(),
            SampledUtc = nowUtc
        };
        Write(new DecisionLogEntry(nowUtc, DecisionLogEntry.Tick, snap, decision));
        return true;
    }

    public void Event(string kind, DateTimeOffset nowUtc, string? note = null) =>
        Write(new DecisionLogEntry(nowUtc, kind, Note: note));

    private void Write(DecisionLogEntry entry)
    {
        try
        {
            var line = JsonSerializer.Serialize(entry, JsonOptions);
            lock (_gate)
            {
                System.IO.Directory.CreateDirectory(_directory);
                var day = DateOnly.FromDateTime(entry.AtUtc.UtcDateTime);
                File.AppendAllText(PathFor(day), line + "\n", Encoding.UTF8);
                if (day != _lastPrunedDay)
                {
                    _lastPrunedDay = day;
                    Prune(entry.AtUtc);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Decision log write failed: {ex.Message}");
        }
    }

    private string PathFor(DateOnly day) =>
        Path.Combine(_directory, $"{FilePrefix}{day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.jsonl");

    private void Prune(DateTimeOffset nowUtc)
    {
        var files = new DirectoryInfo(_directory).GetFiles(FilePrefix + "*.jsonl")
            .OrderByDescending(f => f.Name, StringComparer.Ordinal)
            .ToList();
        var cutoff = DateOnly.FromDateTime(nowUtc.UtcDateTime).AddDays(-RetentionDays);
        long total = 0;
        foreach (var f in files)
        {
            total += f.Length;
            var tooOld = DateOnly.TryParseExact(f.Name[FilePrefix.Length..^".jsonl".Length], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                && d < cutoff;
            if (tooOld || total > MaxTotalBytes)
            {
                f.Delete();
            }
        }
    }

    /// <summary>Reads a log file, or every log file in a directory, in time order. Unreadable lines are skipped.</summary>
    public static IEnumerable<DecisionLogEntry> Read(string fileOrDirectory)
    {
        var files = System.IO.Directory.Exists(fileOrDirectory)
            ? System.IO.Directory.GetFiles(fileOrDirectory, FilePrefix + "*.jsonl").OrderBy(f => f, StringComparer.Ordinal).ToArray()
            : [fileOrDirectory];
        foreach (var file in files)
        {
            foreach (var line in File.ReadLines(file))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }
                DecisionLogEntry? entry = null;
                try
                {
                    entry = JsonSerializer.Deserialize<DecisionLogEntry>(line, JsonOptions);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    // a line cut short by a crash or power loss
                }
                if (entry is not null)
                {
                    yield return entry;
                }
            }
        }
    }
}

/// <summary>System.Text.Json can write an <see cref="IReadOnlySet{T}"/> but not read one back.</summary>
internal sealed class ReadOnlyStringSetConverter : JsonConverter<IReadOnlySet<string>>
{
    public override IReadOnlySet<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new HashSet<string>(JsonSerializer.Deserialize<string[]>(ref reader, options) ?? [], StringComparer.OrdinalIgnoreCase);

    public override void Write(Utf8JsonWriter writer, IReadOnlySet<string> value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.ToArray(), options);
}
