using System.Text.Json.Serialization;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

public sealed class SignalBaselineRecord
{
    public string SignalKey { get; set; } = string.Empty;
    public double MedianP50 { get; set; }
    public double UpperP85 { get; set; }
    public double MadSpread { get; set; }
    public double QuietSampleMinutes { get; set; }
    public double WorkP50 { get; set; }
    public double WorkP85 { get; set; }
    public double WorkSampleMinutes { get; set; }
    public double ReliabilityWeight { get; set; } = 1.0;

    /// <summary>
    /// Learned from your reactions (0.5–1.5): above 1 when this signal was busy around sleeps you objected to, below 1
    /// when it was busy around sleeps nobody minded. Multiplies the reliability weight.
    /// </summary>
    public double FeedbackMultiplier { get; set; } = 1.0;
    public DateTimeOffset LastFeedbackUtc { get; set; }
    public double ConsecutiveNoisyQuietMinutes { get; set; }
    public double ConsecutiveCalmQuietMinutes { get; set; }
    public bool IsPruned { get; set; }
    public double PrunedNoiseReference { get; set; }
    public DateTimeOffset LastUpdatedUtc { get; set; }
}

public enum LearnedRoutineBand
{
    Learning = 0,
    Neutral = 1,
    PeakActive = 2,
    QuietOffHours = 3
}

public sealed record RoutineHourAssessment(
    LearnedRoutineBand Band,
    double QuietTargetMultiplier,
    double ActiveRatio,
    double TotalObservedHours,
    string Summary);

public sealed class HourlyUsageProfile
{
    public double[] HourlyActiveMinutes { get; set; } = new double[24];
    public double[] HourlyObservedMinutes { get; set; } = new double[24];
    public double[] HourlyOfflineSleepMinutes { get; set; } = new double[24];
    public double[] HourlyCancelWeight { get; set; } = new double[24];

    /// <summary>
    /// Absence-length histogram per start hour: index <c>hour * AwayBuckets.Count + bucket</c>. Absences that began
    /// with the workstation locked are kept apart, since locking usually means a different kind of break.
    /// </summary>
    public double[] AwayCounts { get; set; } = new double[24 * AwayBuckets.Count];
    public double[] LockedAwayCounts { get; set; } = new double[24 * AwayBuckets.Count];
    public double[] GameAwayCounts { get; set; } = new double[24 * AwayBuckets.Count];
    public double[] MediaAwayCounts { get; set; } = new double[24 * AwayBuckets.Count];

    /// <summary>Minutes per hour with audible audio or video playing.</summary>
    public double[] HourlyMediaMinutes { get; set; } = new double[24];

    /// <summary>Minutes per hour spent actively playing (a game open and recent input).</summary>
    public double[] HourlyGamingMinutes { get; set; } = new double[24];

    /// <summary>Minutes per hour used from elsewhere: an RDP or remote streaming session holding the PC.</summary>
    public double[] HourlyRemoteMinutes { get; set; } = new double[24];
    public DateTimeOffset LastDecayUtc { get; set; }

    /// <summary>
    /// Time constant of the routine's fading memory. A single weekday's profile only gets new data once a week, so it
    /// keeps a longer memory than the all-days and weekday/weekend profiles. Set on load, not persisted.
    /// </summary>
    [JsonIgnore]
    public double MemoryDays { get; set; } = 14.0;

    public void EnsureNormalized()
    {
        if (HourlyActiveMinutes is null || HourlyActiveMinutes.Length != 24)
            HourlyActiveMinutes = Resize24(HourlyActiveMinutes);
        if (HourlyObservedMinutes is null || HourlyObservedMinutes.Length != 24)
            HourlyObservedMinutes = Resize24(HourlyObservedMinutes);
        if (HourlyOfflineSleepMinutes is null || HourlyOfflineSleepMinutes.Length != 24)
            HourlyOfflineSleepMinutes = Resize24(HourlyOfflineSleepMinutes);
        if (HourlyCancelWeight is null || HourlyCancelWeight.Length != 24)
            HourlyCancelWeight = Resize24(HourlyCancelWeight);
        if (AwayCounts is null || AwayCounts.Length != 24 * AwayBuckets.Count)
            AwayCounts = new double[24 * AwayBuckets.Count];
        if (LockedAwayCounts is null || LockedAwayCounts.Length != 24 * AwayBuckets.Count)
            LockedAwayCounts = new double[24 * AwayBuckets.Count];
        if (GameAwayCounts is null || GameAwayCounts.Length != 24 * AwayBuckets.Count)
            GameAwayCounts = new double[24 * AwayBuckets.Count];
        if (HourlyGamingMinutes is null || HourlyGamingMinutes.Length != 24)
            HourlyGamingMinutes = Resize24(HourlyGamingMinutes);
        if (MediaAwayCounts is null || MediaAwayCounts.Length != 24 * AwayBuckets.Count)
            MediaAwayCounts = new double[24 * AwayBuckets.Count];
        if (HourlyMediaMinutes is null || HourlyMediaMinutes.Length != 24)
            HourlyMediaMinutes = Resize24(HourlyMediaMinutes);
        if (HourlyRemoteMinutes is null || HourlyRemoteMinutes.Length != 24)
            HourlyRemoteMinutes = Resize24(HourlyRemoteMinutes);
    }

    /// <summary>Read-only weighted sum of several profiles (minutes and counts add up), e.g. a day blended with its neighbours.</summary>
    public static HourlyUsageProfile Combine(IReadOnlyList<(HourlyUsageProfile Profile, double Weight)> parts)
    {
        var result = new HourlyUsageProfile();
        static void Add(double[] into, double[] from, double w)
        {
            for (var i = 0; i < into.Length && i < from.Length; i++) into[i] += w * from[i];
        }
        foreach (var (p, w) in parts)
        {
            p.EnsureNormalized();
            Add(result.HourlyObservedMinutes, p.HourlyObservedMinutes, w);
            Add(result.HourlyActiveMinutes, p.HourlyActiveMinutes, w);
            Add(result.HourlyOfflineSleepMinutes, p.HourlyOfflineSleepMinutes, w);
            Add(result.HourlyCancelWeight, p.HourlyCancelWeight, w);
            Add(result.HourlyGamingMinutes, p.HourlyGamingMinutes, w);
            Add(result.HourlyMediaMinutes, p.HourlyMediaMinutes, w);
            Add(result.HourlyRemoteMinutes, p.HourlyRemoteMinutes, w);
            Add(result.AwayCounts, p.AwayCounts, w);
            Add(result.LockedAwayCounts, p.LockedAwayCounts, w);
            Add(result.GameAwayCounts, p.GameAwayCounts, w);
            Add(result.MediaAwayCounts, p.MediaAwayCounts, w);
        }
        return result;
    }

    public double[] AwayCountsFor(AwayContext context) => context switch
    {
        AwayContext.Locked => LockedAwayCounts,
        AwayContext.GameOpen => GameAwayCounts,
        AwayContext.Media => MediaAwayCounts,
        _ => AwayCounts
    };

    private static double[] Resize24(double[]? src)
    {
        var arr = new double[24];
        if (src is not null)
        {
            Array.Copy(src, arr, Math.Min(src.Length, 24));
        }
        return arr;
    }
}

/// <summary>Log-spaced absence-length buckets (minutes). Bucket i covers [Edges[i], Edges[i+1]); the last is open-ended.</summary>
public static class AwayBuckets
{
    public static readonly double[] Edges =
        [2, 3, 4, 5, 7, 10, 13, 17, 22, 30, 40, 55, 75, 100, 135, 180, 240, 330, 450, 600, 900, 1440];

    public const double MaxRecordedMinutes = 1440.0;
    private const double OpenBucketUpper = 2880.0;

    public static int Count => Edges.Length;

    public static int IndexOf(double minutes)
    {
        for (var i = Edges.Length - 1; i >= 0; i--)
        {
            if (minutes >= Edges[i])
            {
                return i;
            }
        }
        return -1;
    }

    public static double Lower(int i) => Edges[i];
    public static double Upper(int i) => i + 1 < Edges.Length ? Edges[i + 1] : OpenBucketUpper;

    /// <summary>Share of bucket i lying above <paramref name="t"/>, assuming lengths spread evenly in log-time.</summary>
    public static double FractionAbove(int i, double t)
    {
        var a = Lower(i);
        var b = Upper(i);
        if (t <= a) return 1.0;
        if (t >= b) return 0.0;
        return (Math.Log(b) - Math.Log(t)) / (Math.Log(b) - Math.Log(a));
    }
}

/// <summary>An absence in progress: input stopped at <see cref="StartUtc"/> and the user has not come back yet.</summary>
public enum AwayContext
{
    /// <summary>Stepped away from an unlocked PC.</summary>
    Normal = 0,
    /// <summary>Locked the workstation (at the start or during the absence).</summary>
    Locked = 1,
    /// <summary>Left with a game open.</summary>
    GameOpen = 2,
    /// <summary>Audio or video kept playing (no game). Learned and reported only; it never ends a media hold.</summary>
    Media = 3
}

public sealed class PendingAwayEpisode
{
    public DateTimeOffset StartUtc { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; }
    public bool WasLocked { get; set; }
    public bool StartedInGame { get; set; }
    public bool HadMedia { get; set; }
    /// <summary>A call or remote session ran during the absence: the user may have been there without input.</summary>
    public bool HadPresenceHold { get; set; }

    /// <summary>The app in front when you left (normalized), if known.</summary>
    public string? ForegroundApp { get; set; }

    public AwayContext Context => StartedInGame
        ? AwayContext.GameOpen
        : HadMedia
            ? AwayContext.Media
            : WasLocked ? AwayContext.Locked : AwayContext.Normal;
}

/// <summary>When an app started working while you were away (recent starts only), to spot jobs that recur.</summary>
public sealed class RecurringJobRecord
{
    public List<DateTimeOffset> StartsUtc { get; set; } = [];
}

/// <summary>A job expected to start soon: which app, how it recurs, and when.</summary>
public sealed record RecurringJob(string App, string Pattern, DateTimeOffset ExpectedUtc, int Occurrences);

/// <summary>What an app has been seen doing, to recognise games, video players and streaming hosts no list knows.</summary>
public sealed class LearnedAppKindRecord
{
    public double GameMinutes { get; set; }
    public int GameDays { get; set; }
    public int LastGameDay { get; set; }
    public double VideoMinutes { get; set; }
    public double StreamMinutes { get; set; }
    public int StreamOccasions { get; set; }
    public DateTimeOffset LastStreamUtc { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; }
}

/// <summary>How long an absence will probably go on: chance of lasting the asked-for extra time, and median time left.</summary>
public sealed record StayAwayEstimate(double Probability, double MedianRemainingMinutes, double Confidence, string ContextLabel);

public sealed record RecordedAway(DateTimeOffset StartUtc, TimeSpan Duration, AwayContext Context, string? App = null);

/// <summary>
/// What WakeGuard has learned about breaks taken with one app in front: how long they last (all hours pooled; the
/// app's habits are what matter, e.g. a render left in front vs. a browser) and how much extra patience it has earned
/// from sleeps you came straight back from.
/// </summary>
public sealed class AppHabitRecord
{
    public double[] AwayCounts { get; set; } = new double[AwayBuckets.Count];
    public DateTimeOffset LastUpdatedUtc { get; set; }
    public double PatienceMinutes { get; set; }
    public DateTimeOffset PatienceUpdatedUtc { get; set; }

    /// <summary>Extra minutes before the displays go dark with this app in front, earned from premature display-offs.</summary>
    public double DisplayPatienceMinutes { get; set; }
    public DateTimeOffset DisplayPatienceUpdatedUtc { get; set; }
}

/// <summary>What WakeGuard has learned about whether you care when an app keeps working while you're away.</summary>
public enum AppCareVerdict
{
    Unknown = 0,
    /// <summary>You came back or cancelled when it was busy: its work holds the PC awake.</summary>
    Protected = 1,
    /// <summary>It has kept running through sleeps you never objected to: its work stops holding while you're away.</summary>
    Background = 2
}

public sealed class AppCareRecord
{
    public double Care { get; set; }
    public double Ignore { get; set; }

    /// <summary>Feedback in a row that went against the current verdict; enough of it means your view changed.</summary>
    public int Contradictions { get; set; }
    public DateTimeOffset LastUpdatedUtc { get; set; }
}

/// <summary>What one of your reactions taught Heuristic.</summary>
public enum LearnedAdjustmentKind
{
    SignalTrust,
    AppCare,
    AppSleepPatience,
    AppDisplayPatience,
    MediaPatience
}

/// <summary>
/// One lesson learned from your reactions to sleeps and display-offs, with the state it replaced so it can be undone.
/// Never changed after it is recorded.
/// </summary>
public sealed class LearnedAdjustment
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset AtUtc { get; set; }
    public LearnedAdjustmentKind Kind { get; set; }

    /// <summary>Signal key, app key, or "media".</summary>
    public string Subject { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    /// <summary>The stored value before the change (multiplier or minutes) and when it was last set.</summary>
    public double BeforeValue { get; set; }
    public DateTimeOffset BeforeUpdatedUtc { get; set; }

    /// <summary>For <see cref="LearnedAdjustmentKind.AppCare"/>: the app's evidence before, or null if there was none.</summary>
    public AppCareRecord? BeforeAppCare { get; set; }
}

/// <summary>A learned wait before sleep for an absence, from how long absences like it usually last.</summary>
public sealed record LearnedAwayTarget(
    double TargetMinutes,
    double Confidence,
    double ExpectedEpisodes,
    double ReturnWithinTargetPercent,
    string ContextLabel,
    string Summary);

public sealed class HeuristicBaselineState
{
    public Dictionary<string, SignalBaselineRecord> Signals { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>All days combined: the fallback while a day type is still thin on data.</summary>
    public HourlyUsageProfile Routine { get; set; } = new();
    public HourlyUsageProfile WeekdayRoutine { get; set; } = new();
    public HourlyUsageProfile WeekendRoutine { get; set; } = new();

    /// <summary>One profile per <see cref="DayOfWeek"/> (index 0 = Sunday), the most specific routine layer.</summary>
    public List<HourlyUsageProfile> DayOfWeekRoutines { get; set; } = [];

    /// <summary>
    /// Weekdays / weekends with a short (~5 day) memory. Compared against the long-term weekday / weekend profile; only
    /// a clear difference shifts the routine, which is how a change of habits (new job, holidays, a new sleep schedule)
    /// takes effect within days instead of weeks.
    /// </summary>
    public HourlyUsageProfile RecentWeekdayRoutine { get; set; } = new() { MemoryDays = RecentMemoryDays };
    public HourlyUsageProfile RecentWeekendRoutine { get; set; } = new() { MemoryDays = RecentMemoryDays };
    public const double RecentMemoryDays = 5.0;

    /// <summary>
    /// Per break context: where each recent break fell in the distribution predicted for it (0 = shorter than all
    /// learned breaks, 1 = longer). Well-calibrated predictions average 0.5; a lasting skew means habits changed.
    /// </summary>
    public Dictionary<string, List<double>> AwayCalibration { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When break learning was last re-based per context, and in which direction.</summary>
    public Dictionary<string, string> AwayRelearned { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public PendingAwayEpisode? PendingAway { get; set; }

    /// <summary>Hibernates you came back from within the hour (fades): makes choosing hibernate more careful.</summary>
    public double HibernateCaution { get; set; }
    public DateTimeOffset HibernateCautionUpdatedUtc { get; set; }

    /// <summary>Extra minutes before "media left playing" counts, earned by objecting to such a sleep (fades).</summary>
    public double MediaPatienceMinutes { get; set; }
    public DateTimeOffset MediaPatienceUpdatedUtc { get; set; }

    /// <summary>Per app (normalized process name): evidence that you care, or don't, when it works while you're away.</summary>
    public Dictionary<string, AppCareRecord> AppCare { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One short-memory (~2 week) profile per day of the week: catches a habit that changed on one day only (say, a
    /// new Friday evening routine), which the pooled weekday layer would dilute.
    /// </summary>
    public List<HourlyUsageProfile> RecentDayOfWeekRoutines { get; set; } = [];

    /// <summary>Starts of background work per app, to recognise daily / weekly / monthly jobs.</summary>
    public Dictionary<string, RecurringJobRecord> RecurringJobs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Apps recognised from behaviour as games, video players or remote streaming hosts.</summary>
    public Dictionary<string, LearnedAppKindRecord> LearnedAppKinds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per app in front when you left: break lengths and earned patience.</summary>
    public Dictionary<string, AppHabitRecord> AppHabits { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Recent lessons from your reactions, oldest first (capped), each undoable.</summary>
    public List<LearnedAdjustment> LearnedAdjustments { get; set; } = [];
    public const double RecentDayOfWeekMemoryDays = 14.0;

    public void EnsureRoutinesNormalized()
    {
        Routine ??= new HourlyUsageProfile();
        Routine.EnsureNormalized();
        WeekdayRoutine ??= new HourlyUsageProfile();
        WeekdayRoutine.EnsureNormalized();
        WeekendRoutine ??= new HourlyUsageProfile();
        WeekendRoutine.EnsureNormalized();
        AppHabits ??= new(StringComparer.OrdinalIgnoreCase);
        LearnedAppKinds ??= new(StringComparer.OrdinalIgnoreCase);
        RecurringJobs ??= new(StringComparer.OrdinalIgnoreCase);
        LearnedAdjustments ??= [];
        RecentDayOfWeekRoutines ??= [];
        while (RecentDayOfWeekRoutines.Count < 7)
        {
            RecentDayOfWeekRoutines.Add(new HourlyUsageProfile());
        }
        if (RecentDayOfWeekRoutines.Count > 7)
        {
            RecentDayOfWeekRoutines.RemoveRange(7, RecentDayOfWeekRoutines.Count - 7);
        }
        for (var i = 0; i < 7; i++)
        {
            RecentDayOfWeekRoutines[i] ??= new HourlyUsageProfile();
            RecentDayOfWeekRoutines[i].EnsureNormalized();
            RecentDayOfWeekRoutines[i].MemoryDays = RecentDayOfWeekMemoryDays;
        }
        RecentWeekdayRoutine ??= new HourlyUsageProfile();
        RecentWeekdayRoutine.EnsureNormalized();
        RecentWeekdayRoutine.MemoryDays = RecentMemoryDays;
        RecentWeekendRoutine ??= new HourlyUsageProfile();
        RecentWeekendRoutine.EnsureNormalized();
        RecentWeekendRoutine.MemoryDays = RecentMemoryDays;
        AwayCalibration ??= new(StringComparer.OrdinalIgnoreCase);
        AwayRelearned ??= new(StringComparer.OrdinalIgnoreCase);
        DayOfWeekRoutines ??= [];
        while (DayOfWeekRoutines.Count < 7)
        {
            DayOfWeekRoutines.Add(new HourlyUsageProfile());
        }
        if (DayOfWeekRoutines.Count > 7)
        {
            DayOfWeekRoutines.RemoveRange(7, DayOfWeekRoutines.Count - 7);
        }
        for (var i = 0; i < 7; i++)
        {
            DayOfWeekRoutines[i] ??= new HourlyUsageProfile();
            DayOfWeekRoutines[i].EnsureNormalized();
            DayOfWeekRoutines[i].MemoryDays = 42.0;
        }
    }

    public IEnumerable<HourlyUsageProfile> AllRoutines()
    {
        EnsureRoutinesNormalized();
        yield return Routine;
        yield return WeekdayRoutine;
        yield return WeekendRoutine;
        yield return RecentWeekdayRoutine;
        yield return RecentWeekendRoutine;
        foreach (var d in RecentDayOfWeekRoutines)
        {
            yield return d;
        }
        foreach (var d in DayOfWeekRoutines)
        {
            yield return d;
        }
    }
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset LastSavedUtc { get; set; }
}

/// <summary>
/// Maintains gated, sample-time-decaying rolling quiet-floor baselines (P50 / P85 / MAD)
/// with outlier winsorization, physical sanity clamps, and reversible dynamic signal pruning.
/// </summary>
public sealed class HeuristicBaselineTracker
{
    public const string KeyCpu = "Cpu";
    public const string KeyGpu = "Gpu";
    public const string KeyNetwork = "Network";
    public const string KeyDiskIo = "DiskIo";

    private sealed record SignalBounds(
        double DefaultP50,
        double DefaultP85,
        double DefaultMad,
        double NominalWeight,
        double MinP50,
        double MaxP50,
        double MinP85,
        double MaxP85,
        double MinMad,
        double MaxMad,
        double MaxWorkSample,
        double MaxWorkGuidedFloor);

    private static readonly Dictionary<string, SignalBounds> BoundsByKey = new(StringComparer.OrdinalIgnoreCase)
    {
        [KeyCpu] = new(2.0, 6.0, 1.5, 1.0, 0.5, 20.0, 1.5, 28.0, 0.5, 10.0, 100.0, 28.0),
        [KeyGpu] = new(2.0, 7.0, 2.0, 1.0, 0.5, 25.0, 1.5, 35.0, 0.5, 12.0, 100.0, 30.0),
        [KeyNetwork] = new(15.0, 60.0, 15.0, 1.0, 5.0, 500.0, 15.0, 750.0, 3.0, 250.0, 250_000.0, 400.0),
        [KeyDiskIo] = new(1.0, 3.5, 1.0, 0.75, 0.2, 15.0, 1.0, 30.0, 0.2, 10.0, 5_000.0, 25.0)
    };

    /// <summary>
    /// Quiet-floor confidence grows smoothly with observed quiet time: ~50% after 5 min, ~95% after 20 min.
    /// There is no fixed warm-up period to complete; learning simply slows as evidence accumulates.
    /// </summary>
    private const double ConfidenceTauMinutes = 6.6;
    private const double MinLearningTauMinutes = 8.0;
    private const double MaxLearningTauMinutes = 600.0;
    private const double EarlyLearningTolerance = 0.35;
    private const double WorkWarmupMinutesTarget = 15.0;

    /// <summary>Minutes of observation (over an hour and its neighbours) for a day type's own routine to be fully trusted.</summary>
    private const double DayTypeTrustMinutes = 180.0;

    /// <summary>Same, for a single day of the week; it fills ~5x slower than "weekday", so it asks for less.</summary>
    private const double DayOfWeekTrustMinutes = 120.0;
    private const double PruneThresholdWeight = 0.25;
    private const double RecoveryThresholdWeight = 0.45;

    /// <summary>
    /// Pruning is for chatter: an idle signal that sits a little above its quiet threshold for hours. A reading
    /// above this multiple of the effective threshold is real work (a download, render, backup), never evidence of
    /// noise; it neither counts toward pruning nor moves the noise reference. Without this ceiling, any long
    /// unattended job looked like "sustained uncorroborated chatter" and was pruned after ~15 minutes.
    /// </summary>
    public const double ChatterAmplitudeCeilingMultiplier = 3.0;

    private HeuristicBaselineState _state;

    public HeuristicBaselineTracker(HeuristicBaselineState? initialState = null, DateTimeOffset? nowUtc = null)
    {
        _state = initialState ?? CreateDefaultState(nowUtc ?? DateTimeOffset.UtcNow);
        _state.Signals.Remove("RamChurn");
        _state.EnsureRoutinesNormalized();
        _state.AppCare = new Dictionary<string, AppCareRecord>(_state.AppCare ?? [], StringComparer.OrdinalIgnoreCase);
        EnsureAllSignalsPresent(nowUtc ?? DateTimeOffset.UtcNow);
    }

    public HeuristicBaselineState State => _state;

    /// <summary>How much a signal's learned quiet floor can be trusted, 0..1, from the quiet time observed so far.</summary>
    public static double LearningConfidence(double quietSampleMinutes) =>
        quietSampleMinutes <= 0 ? 0.0 : 1.0 - Math.Exp(-quietSampleMinutes / ConfidenceTauMinutes);

    public bool IsWarmingUp => GetBaselineMaturityPercent() < 100;

    public bool IsWarmingUpFor(IEnumerable<string>? activeSignalKeys) =>
        GetBaselineMaturityPercent(activeSignalKeys) < 100;

    public int GetBaselineMaturityPercent() =>
        GetBaselineMaturityPercent([KeyCpu, KeyNetwork, KeyDiskIo]);

    public int GetBaselineMaturityPercent(IEnumerable<string>? activeSignalKeys)
    {
        var keys = (activeSignalKeys ?? [KeyCpu, KeyNetwork, KeyDiskIo])
            .Where(BoundsByKey.ContainsKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (keys.Length == 0)
        {
            return 100;
        }

        // Exclude signals already dynamically pruned for chronic idle noise so one noisy sensor
        // cannot hold the user's baseline maturity below 100% indefinitely.
        var nonPruned = keys.Where(k => !GetRecord(k).IsPruned).ToArray();
        var targetKeys = nonPruned.Length > 0 ? nonPruned : keys;
        var confidence = targetKeys.Average(k => LearningConfidence(GetRecord(k).QuietSampleMinutes));
        return confidence >= 0.95 ? 100 : Math.Clamp((int)Math.Floor(confidence * 100.0), 0, 99);
    }

    public void Reset(DateTimeOffset nowUtc)
    {
        _state = CreateDefaultState(nowUtc);
    }

    public SignalBaselineRecord GetRecord(string signalKey)
    {
        EnsureSignal(signalKey, DateTimeOffset.UtcNow);
        return _state.Signals[signalKey];
    }

    public double GetNominalWeight(string signalKey) =>
        BoundsByKey.TryGetValue(signalKey, out var b) ? b.NominalWeight : 1.0;

    /// <summary>
    /// Updates rolling quiet floor only during gated quiet samples (below heavy-work ceilings).
    /// Also performs dynamic noise pruning and shadow recovery without losing baseline bounds.
    /// </summary>
    public void ObserveQuietSample(
        string signalKey,
        double rawValue,
        double quietFloorMarginMultiplier,
        double elapsedMinutes,
        bool isCorroboratedByOtherWork,
        DateTimeOffset nowUtc,
        List<string> adaptationEvents)
    {
        if (!BoundsByKey.TryGetValue(signalKey, out var bounds))
        {
            return;
        }

        EnsureSignal(signalKey, nowUtc);
        var rec = _state.Signals[signalKey];
        if (elapsedMinutes <= 0)
        {
            return;
        }

        var dt = Math.Clamp(elapsedMinutes, 0.001, 5.0);
        var nominal = bounds.NominalWeight;

        var effectiveThreshold = ComputeEffectiveThreshold(signalKey, quietFloorMarginMultiplier);
        var calmCeiling = Math.Max(rec.UpperP85 * 1.1, effectiveThreshold * 0.72);
        // Early on the floor may still sit below this PC's true idle level, so readings a little above the threshold
        // are still learned from (and not counted as noise). That allowance fades smoothly as confidence grows.
        var confidence = LearningConfidence(rec.QuietSampleMinutes);
        var tolerance = EarlyLearningTolerance * (1.0 - confidence);
        var learnCeiling = Math.Max(effectiveThreshold, Math.Min(bounds.MaxP50, effectiveThreshold * (1.0 + tolerance)));
        var isWithinCalmLearnBand = rawValue <= learnCeiling;

        // 1. Update rolling quiet floor only when NOT corroborated by real multi-signal work
        //    and value is within calm band (prevents erratic noise from inflating floor before pruning,
        //    while allowing slightly higher-idle PCs to adapt upward during warm-up instead of self-pruning).
        if (!isCorroboratedByOtherWork && isWithinCalmLearnBand)
        {
            rec.QuietSampleMinutes += dt;

            // Running-average style learning: the time constant grows with the evidence already gathered (fast first fit,
            // then steadier), up to a ~10h memory so the floor keeps tracking slow changes in this PC's background load.
            var learningTau = Math.Clamp(MinLearningTauMinutes + rec.QuietSampleMinutes, MinLearningTauMinutes, MaxLearningTauMinutes);
            var alpha = 1.0 - Math.Exp(-dt / learningTau);

            // Winsorize outlier before updating median so a brief spike cannot yank the floor up
            var maxWinsorized = rec.MedianP50 + Math.Max(rec.MadSpread * 3.0, rec.MedianP50 * 0.6 + bounds.DefaultMad);
            var winsorized = Math.Clamp(rawValue, 0.0, Math.Min(bounds.MaxP85 * 1.5, maxWinsorized));

            rec.MedianP50 = Math.Clamp(
                rec.MedianP50 + alpha * (winsorized - rec.MedianP50),
                bounds.MinP50,
                bounds.MaxP50);

            // Stochastic 85th percentile step
            var residualP85 = winsorized >= rec.UpperP85
                ? 0.85 * Math.Min(winsorized - rec.UpperP85, maxWinsorized)
                : -0.15 * (rec.UpperP85 - winsorized);
            rec.UpperP85 = Math.Clamp(
                rec.UpperP85 + alpha * 1.3 * residualP85,
                Math.Max(bounds.MinP85, rec.MedianP50 + bounds.MinMad * 0.5),
                bounds.MaxP85);

            var absDev = Math.Abs(winsorized - rec.MedianP50);
            rec.MadSpread = Math.Clamp(
                rec.MadSpread + alpha * (absDev - rec.MadSpread),
                bounds.MinMad,
                bounds.MaxMad);
        }

        // 2. Dynamic noise pruning vs shadow recovery during uncorroborated quiet observation
        var chatterCeiling = effectiveThreshold * ChatterAmplitudeCeilingMultiplier;
        if (!isCorroboratedByOtherWork && rawValue > chatterCeiling)
        {
            // Work-level reading: real work, not chatter. Pruning evidence only builds from chatter-range readings.
            rec.ConsecutiveNoisyQuietMinutes = 0;
            rec.ConsecutiveCalmQuietMinutes = 0;
        }
        else if (!isCorroboratedByOtherWork)
        {
            if (rawValue > learnCeiling)
            {
                rec.ConsecutiveNoisyQuietMinutes += dt;
                rec.ConsecutiveCalmQuietMinutes = 0;

                if (!rec.IsPruned)
                {
                    var noiseAlpha = 1.0 - Math.Exp(-dt / 4.0);
                    rec.PrunedNoiseReference = rec.PrunedNoiseReference <= 0
                        ? rawValue
                        : rec.PrunedNoiseReference + noiseAlpha * (rawValue - rec.PrunedNoiseReference);
                }
                else if (rawValue < Math.Max(effectiveThreshold * 3.5, rec.PrunedNoiseReference * 2.5))
                {
                    var noiseAlpha = 1.0 - Math.Exp(-dt / 10.0);
                    rec.PrunedNoiseReference = rec.PrunedNoiseReference <= 0
                        ? rawValue
                        : rec.PrunedNoiseReference + noiseAlpha * (rawValue - rec.PrunedNoiseReference);
                }

                if (rec.ConsecutiveNoisyQuietMinutes >= 3.0)
                {
                    var minWeight = 0.10;
                    rec.ReliabilityWeight = Math.Max(minWeight, rec.ReliabilityWeight - 0.08 * dt);
                    if (rec.ReliabilityWeight < PruneThresholdWeight && !rec.IsPruned)
                    {
                        rec.IsPruned = true;
                        adaptationEvents.Add(
                            $"Pruned noisy {signalKey} signal (weight {rec.ReliabilityWeight:F2}) after sustained uncorroborated chatter above quiet floor.");
                    }
                }
            }
            else if (rawValue <= calmCeiling)
            {
                rec.ConsecutiveCalmQuietMinutes += dt;
                // Leaky decay allows intermittent noisy bursts (e.g. 2m on / 1m off) to still prune cleanly
                rec.ConsecutiveNoisyQuietMinutes = Math.Max(0.0, rec.ConsecutiveNoisyQuietMinutes - dt * 0.5);

                if (rec.ConsecutiveCalmQuietMinutes >= 3.0 && rec.ReliabilityWeight < nominal)
                {
                    rec.ReliabilityWeight = Math.Min(nominal, rec.ReliabilityWeight + 0.05 * dt);
                    if (rec.IsPruned && rec.ReliabilityWeight >= RecoveryThresholdWeight)
                    {
                        rec.IsPruned = false;
                        rec.PrunedNoiseReference = 0;
                        adaptationEvents.Add(
                            $"Restored {signalKey} signal (weight {rec.ReliabilityWeight:F2}) after calm quiet-window behavior.");
                    }
                }
            }
        }

        rec.LastUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
    }

    /// <summary>
    /// Updates a signal's expected active-work highs (WorkP50 / WorkP85) exclusively during real user
    /// work or corroborated busy periods so high-throughput hardware distinguishes true work from minor noise.
    /// </summary>
    public void ObserveWorkSample(
        string signalKey,
        double rawValue,
        double elapsedMinutes,
        DateTimeOffset nowUtc)
    {
        if (elapsedMinutes <= 0 || !BoundsByKey.TryGetValue(signalKey, out var bounds))
        {
            return;
        }

        EnsureSignal(signalKey, nowUtc);
        var rec = _state.Signals[signalKey];
        if (rawValue <= rec.UpperP85 * 1.5)
        {
            return;
        }

        var dt = Math.Clamp(elapsedMinutes, 0.001, 5.0);
        var capped = Math.Clamp(rawValue, 0.0, bounds.MaxWorkSample);

        if (rec.WorkSampleMinutes <= 0.001 || rec.WorkP50 <= 0)
        {
            rec.WorkP50 = capped;
            rec.WorkP85 = Math.Min(bounds.MaxWorkSample, capped * 1.2);
            rec.WorkSampleMinutes = dt;
        }
        else
        {
            rec.WorkSampleMinutes += dt;
            var inWorkWarmup = rec.WorkSampleMinutes < WorkWarmupMinutesTarget;
            var alpha = inWorkWarmup
                ? 1.0 - Math.Exp(-dt / 15.0)
                : 1.0 - Math.Exp(-dt / 360.0);

            rec.WorkP50 = Math.Clamp(rec.WorkP50 + alpha * (capped - rec.WorkP50), rec.UpperP85, bounds.MaxWorkSample);
            var residual85 = capped >= rec.WorkP85
                ? 0.85 * (capped - rec.WorkP85)
                : -0.15 * (rec.WorkP85 - capped);
            rec.WorkP85 = Math.Clamp(rec.WorkP85 + alpha * 1.3 * residual85, rec.WorkP50, bounds.MaxWorkSample);
        }

        rec.LastUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
    }

    /// <summary>
    /// Computes the bimodal work-hold threshold: defaults cleanly to quiet-floor * marginMult during
    /// initial operation, then blends in a capped signal-to-noise midpoint once WorkSampleMinutes >= 15.
    /// </summary>
    public double ComputeEffectiveThreshold(string signalKey, double marginMult)
    {
        var rec = GetRecord(signalKey);
        var quietThreshold = Math.Max(rec.UpperP85 * marginMult, rec.MedianP50 + rec.MadSpread * marginMult * 1.5);

        if (!BoundsByKey.TryGetValue(signalKey, out var bounds)
            || rec.WorkSampleMinutes < WorkWarmupMinutesTarget
            || rec.WorkP50 <= quietThreshold * 1.5)
        {
            return quietThreshold;
        }

        var workGuidedRaw = rec.UpperP85 + 0.18 * (rec.WorkP50 - rec.UpperP85);
        var cappedWorkGuided = Math.Min(workGuidedRaw, Math.Min(quietThreshold * 2.5, bounds.MaxWorkGuidedFloor));
        var blendWeight = Math.Clamp((rec.WorkSampleMinutes - WorkWarmupMinutesTarget) / 30.0, 0.0, 1.0);
        return Math.Max(quietThreshold, quietThreshold + blendWeight * Math.Max(0.0, cappedWorkGuided - quietThreshold));
    }

    /// <summary>
    /// Computes the surge threshold for a pruned noisy signal, anchored above both its effective quiet
    /// threshold multiplier and its observed chronic idle noise reference so self-chatter cannot re-trigger holds.
    /// </summary>
    public double ComputePrunedSurgeThreshold(string signalKey, double marginMult, double baseMultiplier)
    {
        var effective = ComputeEffectiveThreshold(signalKey, marginMult);
        var baseThreshold = effective * baseMultiplier;
        var rec = GetRecord(signalKey);
        // The noise reference only learns from chatter-range readings (<= ChatterAmplitudeCeilingMultiplier x
        // threshold), and the cap keeps a real job above the chatter range able to surge through a pruned signal.
        var noiseAnchored = Math.Min(rec.PrunedNoiseReference * 2.5, effective * (ChatterAmplitudeCeilingMultiplier * 1.5));
        return Math.Max(baseThreshold, noiseAnchored);
    }

    /// <summary>Habits follow your day, not the calendar: until this hour, the small hours count as the night before.</summary>
    public const int DayStartsAtHour = 4;

    /// <summary>The day <paramref name="localTime"/> belongs to for habits: 02:00 Saturday is still Friday night.</summary>
    public static DayOfWeek RoutineDay(DateTimeOffset localTime) => localTime.AddHours(-DayStartsAtHour).DayOfWeek;

    private static bool IsWeekendDay(DayOfWeek day) => day is DayOfWeek.Saturday or DayOfWeek.Sunday;

    /// <summary>Whether <paramref name="localTime"/> belongs to a weekend day (by <see cref="RoutineDay"/>).</summary>
    public static bool IsWeekend(DateTimeOffset localTime) => IsWeekendDay(RoutineDay(localTime));

    // A day of the week borrows a little from its neighbours of the same kind (Tue from Mon and Wed; Sat from Sun), so
    // one odd Tuesday doesn't define Tuesdays. Never across the weekday/weekend line, where habits really do change.
    private const double NeighbourDayShare = 0.15;

    private (HourlyUsageProfile Profile, double TrustScale) FuzzedDay(DayOfWeek day)
    {
        _state.EnsureRoutinesNormalized();
        var parts = new List<(HourlyUsageProfile, double)> { (_state.DayOfWeekRoutines[(int)day], 1.0) };
        foreach (var n in new[] { (DayOfWeek)(((int)day + 6) % 7), (DayOfWeek)(((int)day + 1) % 7) })
        {
            if (IsWeekendDay(n) == IsWeekendDay(day))
            {
                parts.Add((_state.DayOfWeekRoutines[(int)n], NeighbourDayShare));
            }
        }
        // Trust still comes (roughly) from the day's own data: scale the bar by what was borrowed
        return (HourlyUsageProfile.Combine(parts), 1.0 + NeighbourDayShare * (parts.Count - 1));
    }

    private HourlyUsageProfile CombinedRoutine
    {
        get
        {
            _state.Routine ??= new HourlyUsageProfile();
            _state.Routine.EnsureNormalized();
            return _state.Routine;
        }
    }

    private HourlyUsageProfile DayTypeRoutine(DateTimeOffset localTime)
    {
        _state.EnsureRoutinesNormalized();
        return IsWeekend(localTime) ? _state.WeekendRoutine : _state.WeekdayRoutine;
    }

    private HourlyUsageProfile DayOfWeekRoutine(DateTimeOffset localTime)
    {
        _state.EnsureRoutinesNormalized();
        return _state.DayOfWeekRoutines[(int)RoutineDay(localTime)];
    }

    /// <summary>Every routine layer that <paramref name="localTime"/> belongs to: all days, its day type, its weekday.</summary>
    private IEnumerable<HourlyUsageProfile> ProfilesFor(DateTimeOffset localTime)
    {
        yield return CombinedRoutine;
        yield return RecentDayTypeRoutine(RoutineDay(localTime));
        yield return _state.RecentDayOfWeekRoutines[(int)RoutineDay(localTime)];
        yield return DayTypeRoutine(localTime);
        yield return DayOfWeekRoutine(localTime);
    }

    public void ObserveRoutineMinute(
        DateTimeOffset nowUtc,
        bool isUserActive,
        double elapsedMinutes,
        bool isGaming = false,
        bool isMediaPlaying = false,
        bool isRemote = false)
    {
        if (elapsedMinutes <= 0)
        {
            return;
        }

        var local = nowUtc.ToLocalTime();
        var dt = Math.Clamp(elapsedMinutes, 0.001, 5.0);
        var localHour = Math.Clamp(local.Hour, 0, 23);
        foreach (var routine in ProfilesFor(local))
        {
            ApplyRoutineDecayIfNeeded(routine, nowUtc);
            routine.HourlyObservedMinutes[localHour] += dt;
            if (isUserActive)
            {
                routine.HourlyActiveMinutes[localHour] += dt;
            }
            if (isGaming)
            {
                routine.HourlyGamingMinutes[localHour] += dt;
            }
            if (isMediaPlaying)
            {
                routine.HourlyMediaMinutes[localHour] += dt;
            }
            if (isRemote)
            {
                routine.HourlyRemoteMinutes[localHour] += dt;
            }
        }

        _state.LastSavedUtc = nowUtc;
    }

    public double ObserveOfflineOrSleepGap(DateTimeOffset gapStartUtc, DateTimeOffset gapEndUtc)
    {
        var gap = gapEndUtc - gapStartUtc;
        if (gap < TimeSpan.FromMinutes(15) || gap > TimeSpan.FromHours(18))
        {
            return 0.0;
        }

        foreach (var routine in _state.AllRoutines())
        {
            ApplyRoutineDecayIfNeeded(routine, gapEndUtc);
        }

        var localCursor = gapStartUtc.ToLocalTime();
        var localEnd = gapEndUtc.ToLocalTime();
        var totalCredited = 0.0;

        while (localCursor < localEnd)
        {
            var nextHourBoundary = new DateTimeOffset(
                localCursor.Year,
                localCursor.Month,
                localCursor.Day,
                localCursor.Hour,
                0,
                0,
                localCursor.Offset).AddHours(1);
            var sliceEnd = nextHourBoundary < localEnd ? nextHourBoundary : localEnd;
            var minutes = (sliceEnd - localCursor).TotalMinutes;
            if (minutes > 0)
            {
                var h = Math.Clamp(localCursor.Hour, 0, 23);
                foreach (var routine in ProfilesFor(localCursor))
                {
                    routine.HourlyObservedMinutes[h] += minutes;
                    routine.HourlyOfflineSleepMinutes[h] += minutes;
                }
                totalCredited += minutes;
            }

            localCursor = sliceEnd;
        }

        _state.LastSavedUtc = gapEndUtc;
        return totalCredited;
    }

    private static void ApplyRoutineDecayIfNeeded(HourlyUsageProfile routine, DateTimeOffset nowUtc)
    {
        if (routine.LastDecayUtc == default || routine.LastDecayUtc > nowUtc)
        {
            routine.LastDecayUtc = nowUtc;
            return;
        }

        if (nowUtc - routine.LastDecayUtc < TimeSpan.FromHours(1))
        {
            return;
        }

        var days = (nowUtc - routine.LastDecayUtc).TotalDays;
        var decay = Math.Exp(-days / routine.MemoryDays);
        for (var h = 0; h < 24; h++)
        {
            routine.HourlyObservedMinutes[h] *= decay;
            routine.HourlyActiveMinutes[h] *= decay;
            routine.HourlyOfflineSleepMinutes[h] *= decay;
            routine.HourlyCancelWeight[h] *= decay;
            routine.HourlyGamingMinutes[h] *= decay;
            routine.HourlyMediaMinutes[h] *= decay;
            routine.HourlyRemoteMinutes[h] *= decay;
        }
        for (var i = 0; i < routine.AwayCounts.Length; i++)
        {
            routine.AwayCounts[i] *= decay;
            routine.LockedAwayCounts[i] *= decay;
            routine.GameAwayCounts[i] *= decay;
            routine.MediaAwayCounts[i] *= decay;
        }
        routine.LastDecayUtc = nowUtc;
    }

    public void RecordRoutineCancelOrDelay(DateTimeOffset nowUtc) => AddRoutineCancelWeight(nowUtc, 1.0);

    /// <summary>
    /// A premature display-off is a weaker sign than a cancelled sleep (you were reading or watching, maybe briefly),
    /// so it weighs less: two in the same hour (within the ~2-week memory) make that hour a learned active one.
    /// </summary>
    public void RecordRoutineDisplayRegret(DateTimeOffset nowUtc) => AddRoutineCancelWeight(nowUtc, 0.75);

    private void AddRoutineCancelWeight(DateTimeOffset nowUtc, double weight)
    {
        var local = nowUtc.ToLocalTime();
        var localHour = Math.Clamp(local.Hour, 0, 23);
        foreach (var routine in ProfilesFor(local))
        {
            routine.HourlyCancelWeight[localHour] = Math.Min(10.0, routine.HourlyCancelWeight[localHour] + weight);
        }
        _state.LastSavedUtc = nowUtc;
    }

    /// <summary>Routine assessment for an hour from the all-days profile alone.</summary>
    public RoutineHourAssessment EvaluateRoutineForHour(int localHour) =>
        AssessHour(((localHour % 24) + 24) % 24, CombinedRoutine, []);

    /// <summary>
    /// Routine assessment for the time of day and day of <paramref name="nowUtc"/>. Layers go from general to specific
    /// (all days → weekday/weekend → that day of the week); each more specific layer is blended in only as far as it has
    /// its own data for this time of day, so e.g. Saturday mornings can diverge from weekday mornings without ever
    /// starting from zero.
    /// </summary>
    public RoutineHourAssessment EvaluateRoutine(DateTimeOffset nowUtc)
    {
        var local = nowUtc.ToLocalTime();
        var day = RoutineDay(local);
        return AssessHour(local.Hour, CombinedRoutine, RoutineLayers(day), recent: RecentPair(day), recentDay: RecentDayPair(day));
    }

    private HourlyUsageProfile RecentDayTypeRoutine(DayOfWeek day)
    {
        _state.EnsureRoutinesNormalized();
        return IsWeekendDay(day) ? _state.RecentWeekendRoutine : _state.RecentWeekdayRoutine;
    }

    /// <summary>The recent-days profile for this day type and the long-term profile it is compared against.</summary>
    /// <summary>
    /// The recent profile of this one day of the week, compared against the long-term profile of its day type. (Its own
    /// long-term profile holds only a handful of samples and absorbs a change almost as fast as the recent one; when a
    /// day differs from its day type for good, moving toward its recent data is harmless.)
    /// </summary>
    private (HourlyUsageProfile Recent, HourlyUsageProfile Usual, HourlyUsageProfile Own) RecentDayPair(DayOfWeek day)
    {
        _state.EnsureRoutinesNormalized();
        return (
            _state.RecentDayOfWeekRoutines[(int)day],
            IsWeekendDay(day) ? _state.WeekendRoutine : _state.WeekdayRoutine,
            _state.DayOfWeekRoutines[(int)day]);
    }

    private (HourlyUsageProfile Recent, HourlyUsageProfile Usual) RecentPair(DayOfWeek day)
    {
        _state.EnsureRoutinesNormalized();
        return IsWeekendDay(day)
            ? (_state.RecentWeekendRoutine, _state.WeekendRoutine)
            : (_state.RecentWeekdayRoutine, _state.WeekdayRoutine);
    }

    private const double RecentTrustMinutes = 240.0;

    /// <summary>
    /// How far the recent-days profile should take over an hour: enough recent data, and a clear disagreement with the
    /// long-term profile of the same day type (a 10-point gap starts to count, 30 points takes over fully; the long-term
    /// profile already holds some of the new days, so a real change shows as a smaller gap than it is).
    /// </summary>
    private static double RecentOverride(double recentObservedMinutes, double recentRatio, double usualRatio, double startGap = 0.10, double fullGap = 0.30) =>
        Math.Clamp(recentObservedMinutes / RecentTrustMinutes, 0.0, 1.0)
        * Math.Clamp((Math.Abs(recentRatio - usualRatio) - startGap) / (fullGap - startGap), 0.0, 1.0);

    private (HourlyUsageProfile Profile, double TrustMinutes, string Label)[] RoutineLayers(DayOfWeek day)
    {
        _state.EnsureRoutinesNormalized();
        var weekend = IsWeekendDay(day);
        var (fuzzed, scale) = FuzzedDay(day);
        return
        [
            (weekend ? _state.WeekendRoutine : _state.WeekdayRoutine, DayTypeTrustMinutes, weekend ? "weekend" : "weekday"),
            (fuzzed, DayOfWeekTrustMinutes * scale, day.ToString())
        ];
    }

    private enum ActivityKind { AtThePc, Gaming, Media, Remote }

    private static RoutineHourAssessment AssessHour(
        int h,
        HourlyUsageProfile combined,
        IReadOnlyList<(HourlyUsageProfile Profile, double TrustMinutes, string Label)> layers,
        ActivityKind kind = ActivityKind.AtThePc,
        (HourlyUsageProfile Recent, HourlyUsageProfile Usual)? recent = null,
        (HourlyUsageProfile Recent, HourlyUsageProfile Usual, HourlyUsageProfile Own)? recentDay = null)
    {
        var prev = (h + 23) % 24;
        var next = (h + 1) % 24;

        double totalObsMin = 0;
        var coveredHours = 0;
        for (var i = 0; i < 24; i++)
        {
            totalObsMin += combined.HourlyObservedMinutes[i];
            if (combined.HourlyObservedMinutes[i] >= 20.0)
            {
                coveredHours++;
            }
        }

        static double Obs3(HourlyUsageProfile p, int prev, int h, int next) =>
            p.HourlyObservedMinutes[prev] + p.HourlyObservedMinutes[h] + p.HourlyObservedMinutes[next];

        // How far to trust each layer's own data for this time of day (0 = defer entirely to the layer below).
        var layerList = layers.ToList();
        var trusts = layers
            .Select(l => Math.Clamp(Obs3(l.Profile, prev, h, next) / l.TrustMinutes, 0.0, 1.0))
            .ToList();

        double Blend(Func<HourlyUsageProfile, double> read)
        {
            var value = read(combined);
            for (var i = 0; i < layerList.Count; i++)
            {
                value = trusts[i] * read(layerList[i].Profile) + (1.0 - trusts[i]) * value;
            }
            return value;
        }

        double Share(HourlyUsageProfile p, int hour) => kind switch
        {
            ActivityKind.Gaming => ShareOfObserved(p, p.HourlyGamingMinutes, hour),
            ActivityKind.Media => ShareOfObserved(p, p.HourlyMediaMinutes, hour),
            ActivityKind.Remote => ShareOfObserved(p, p.HourlyRemoteMinutes, hour),
            _ => HourActiveRatio(p, hour)
        };

        double Ratio(int hour) => Blend(p => Share(p, hour));
        double Smoothed(HourlyUsageProfile p) => 0.2 * Share(p, prev) + 0.6 * Share(p, h) + 0.2 * Share(p, next);

        var smoothedRatio = 0.2 * Ratio(prev) + 0.6 * Ratio(h) + 0.2 * Ratio(next);

        // Habits changed lately: where the last few days clearly differ from the long-term profile of the same day type
        // (like with like, so weekday/weekend mixes never trigger it), move toward what the last few days show.
        var recentGate = 0.0;
        if (recent is { } rp)
        {
            var recentRatio = Smoothed(rp.Recent);
            var usualRatio = Smoothed(rp.Usual);
            recentGate = RecentOverride(Obs3(rp.Recent, prev, h, next), recentRatio, usualRatio);
            smoothedRatio = Math.Clamp(smoothedRatio + recentGate * (recentRatio - smoothedRatio), 0.0, 1.0);
        }

        // A change on one day of the week only: needs a bigger gap (one odd Friday nudges, two take over)
        if (recentDay is { } rd)
        {
            var recentRatio = Smoothed(rd.Recent);
            var usualRatio = Smoothed(rd.Usual);
            var dayGate = RecentOverride(Obs3(rd.Recent, prev, h, next), recentRatio, usualRatio, startGap: 0.20, fullGap: 0.45);
            smoothedRatio = Math.Clamp(smoothedRatio + dayGate * (recentRatio - smoothedRatio), 0.0, 1.0);
            if (Math.Abs(recentRatio - Smoothed(rd.Own)) >= 0.15)
            {
                // Only call it "recent days" when the last weeks differ from this day's own history
                recentGate = Math.Max(recentGate, dayGate);
            }
        }
        var cancelWeight = Blend(p => p.HourlyCancelWeight[h]);
        var observedThisHour = layers.Aggregate(combined.HourlyObservedMinutes[h], (m, l) => Math.Max(m, l.Profile.HourlyObservedMinutes[h]));

        var totalHours = totalObsMin / 60.0;
        // Name the most specific layer that is actually steering this hour.
        string? steeringLabel = null;
        for (var i = layerList.Count - 1; i >= 0; i--)
        {
            if (trusts[i] >= 0.5)
            {
                steeringLabel = layerList[i].Label;
                break;
            }
        }
        if (recentGate >= 0.5)
        {
            steeringLabel = "recent days";
        }
        var when = steeringLabel is not null ? $"{steeringLabel} {h:00}:00" : $"{h:00}:00";

        if (kind != ActivityKind.AtThePc)
        {
            var activity = kind switch
            {
                ActivityKind.Gaming => "gaming",
                ActivityKind.Remote => "connected remotely",
                _ => "watching / listening"
            };
            return new RoutineHourAssessment(
                LearnedRoutineBand.Neutral,
                1.0,
                smoothedRatio,
                totalObsMin / 60.0,
                $"Usually {activity} around {when} ({smoothedRatio * 100:F0}% of the time)");
        }

        if (totalHours < 24.0 || coveredHours < 8)
        {
            return new RoutineHourAssessment(
                LearnedRoutineBand.Learning,
                1.0,
                smoothedRatio,
                totalHours,
                $"Learning daily routine ({totalHours:F1}h / 24.0h across {coveredHours}/8 hours)");
        }

        if (cancelWeight >= 1.5 || smoothedRatio >= 0.45)
        {
            return new RoutineHourAssessment(
                LearnedRoutineBand.PeakActive,
                1.25,
                smoothedRatio,
                totalHours,
                $"Learned peak active hour ({when}, {smoothedRatio * 100:F0}% active) — extra patience enabled");
        }

        if (observedThisHour >= 30.0 && smoothedRatio <= 0.12 && cancelWeight < 0.5)
        {
            return new RoutineHourAssessment(
                LearnedRoutineBand.QuietOffHours,
                0.65,
                smoothedRatio,
                totalHours,
                $"Learned off-hours quiet window ({when}, {smoothedRatio * 100:F0}% active) — sleeping sooner");
        }

        return new RoutineHourAssessment(
            LearnedRoutineBand.Neutral,
            1.0,
            smoothedRatio,
            totalHours,
            $"Neutral routine hour ({when}, {smoothedRatio * 100:F0}% active)");
    }

    public string FormatLearnedOffHoursSummary()
    {
        var offHours = new List<int>();
        var totalHours = 0.0;
        var coveredHours = 0;
        var combined = CombinedRoutine;

        for (var h = 0; h < 24; h++)
        {
            var obs = combined.HourlyObservedMinutes[h];
            totalHours += obs / 60.0;
            if (obs >= 20.0)
            {
                coveredHours++;
            }
        }

        if (totalHours < 24.0 || coveredHours < 8)
        {
            return $"Learning ({totalHours:F1}h / 24h observed)";
        }

        for (var h = 0; h < 24; h++)
        {
            if (EvaluateRoutineForHour(h).Band == LearnedRoutineBand.QuietOffHours)
            {
                offHours.Add(h);
            }
        }

        if (offHours.Count == 0)
        {
            return $"Observed {totalHours:F1}h (no distinct off-hours window yet)";
        }

        var ranges = new List<(int StartHour, int EndHourExclusive)>();
        var start = offHours[0];
        var prev = offHours[0];
        for (var i = 1; i < offHours.Count; i++)
        {
            if (offHours[i] == prev + 1)
            {
                prev = offHours[i];
            }
            else
            {
                ranges.Add((start, prev + 1));
                start = prev = offHours[i];
            }
        }
        ranges.Add((start, prev + 1));

        // Merge overnight midnight wraparound (e.g. [0..6) and [23..24) -> [23..6))
        if (ranges.Count >= 2 && ranges[0].StartHour == 0 && ranges[^1].EndHourExclusive == 24)
        {
            ranges[0] = (ranges[^1].StartHour, ranges[0].EndHourExclusive);
            ranges.RemoveAt(ranges.Count - 1);
        }

        return string.Join(", ", ranges.Select(r => $"{r.StartHour:00}:00–{r.EndHourExclusive % 24:00}:00"));
    }

    // ------------------------------------------------------------------------------------------------------------
    // Absences: how long you are usually away, by day, time of day and situation
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>No input for this long starts an absence.</summary>
    public static readonly TimeSpan AwayStartIdle = TimeSpan.FromMinutes(2);

    private const double DayTypeAwayTrustEpisodes = 10.0;
    private const double DayOfWeekAwayTrustEpisodes = 6.0;
    private const double FullConfidenceAwayEpisodes = 8.0;

    /// <summary>
    /// Follows absences tick by tick. An absence starts when input has stopped for <see cref="AwayStartIdle"/> and ends at
    /// the next real input, even if the PC slept or the app restarted in between (it is kept in the saved state), so
    /// "left for the evening" is learned as well as "back in five minutes". Returns the absence just completed, if any.
    /// </summary>
    /// <param name="ignoreInputBeforeUtc">Input before this time does not end an absence (e.g. the resume itself).</param>
    public RecordedAway? ObserveAwayTick(
        DateTimeOffset nowUtc,
        TimeSpan inputIdle,
        bool isLocked,
        bool isGameOpen,
        bool isMediaPlaying,
        bool presenceHold,
        DateTimeOffset? ignoreInputBeforeUtc = null,
        string? foregroundApp = null)
    {
        var lastInputUtc = nowUtc - inputIdle;
        var pending = _state.PendingAway;

        // Evaluation stopped for a while (another mode was active) and you used the PC meanwhile: that absence is
        // unknowable, so drop it rather than record a fake long one. After a sleep, the returning input comes at the end.
        if (pending is not null
            && nowUtc - pending.LastSeenUtc > TimeSpan.FromMinutes(3)
            && lastInputUtc > pending.LastSeenUtc + TimeSpan.FromSeconds(30)
            && lastInputUtc < nowUtc - TimeSpan.FromSeconds(30))
        {
            _state.PendingAway = pending = null;
        }

        if (pending is not null)
        {
            var returned = inputIdle < TimeSpan.FromMinutes(1)
                && lastInputUtc > pending.StartUtc
                && (ignoreInputBeforeUtc is null || lastInputUtc >= ignoreInputBeforeUtc.Value);
            if (returned)
            {
                _state.PendingAway = null;
                var duration = lastInputUtc - pending.StartUtc;
                if (pending.HadPresenceHold
                    || duration < AwayStartIdle
                    || duration.TotalMinutes > AwayBuckets.MaxRecordedMinutes)
                {
                    return null;
                }

                var recorded = new RecordedAway(pending.StartUtc, duration, pending.Context, pending.ForegroundApp);
                RecordAway(recorded, nowUtc);
                return recorded;
            }

            if (inputIdle >= TimeSpan.FromMinutes(1))
            {
                pending.WasLocked |= isLocked;
                pending.HadMedia |= isMediaPlaying;
                pending.HadPresenceHold |= presenceHold;
            }
            pending.LastSeenUtc = nowUtc;
            return null;
        }

        if (inputIdle >= AwayStartIdle)
        {
            _state.PendingAway = new PendingAwayEpisode
            {
                StartUtc = lastInputUtc,
                LastSeenUtc = nowUtc,
                WasLocked = isLocked,
                StartedInGame = isGameOpen,
                HadMedia = isMediaPlaying,
                HadPresenceHold = presenceHold,
                ForegroundApp = AppKey(foregroundApp) is { Length: > 0 } fg ? fg : null
            };
        }

        return null;
    }

    private const int CalibrationWindow = 8;
    private const double CalibrationSkew = 0.25;
    private const double RelearnKeep = 0.25;

    private readonly List<string> _pendingAdaptationNotes = [];

    /// <summary>Readable notes about learning that changed course since the last call (e.g. breaks re-learned).</summary>
    public IReadOnlyList<string> DrainAdaptationNotes()
    {
        var notes = _pendingAdaptationNotes.ToList();
        _pendingAdaptationNotes.Clear();
        return notes;
    }

    public void RecordAway(RecordedAway away, DateTimeOffset nowUtc)
    {
        var bucket = AwayBuckets.IndexOf(away.Duration.TotalMinutes);
        if (bucket < 0)
        {
            return;
        }

        var startLocal = away.StartUtc.ToLocalTime();
        var h = Math.Clamp(startLocal.Hour, 0, 23);
        CheckAwayCalibration(away, startLocal, nowUtc);
        foreach (var routine in ProfilesFor(startLocal))
        {
            ApplyRoutineDecayIfNeeded(routine, nowUtc);
            routine.AwayCountsFor(away.Context)[h * AwayBuckets.Count + bucket] += 1.0;
        }
        if (away.App is { Length: > 0 } app)
        {
            var rec = AppHabit(app, nowUtc);
            rec.AwayCounts[bucket] += 1.0;
        }
        _state.LastSavedUtc = nowUtc;
    }

    /// <summary>
    /// Scores the break against what was predicted for it. When the last several breaks in this situation all ran
    /// longer (or shorter) than predicted, most of the old evidence for that situation is dropped so the new habit is
    /// learned from the next few breaks instead of over weeks.
    /// </summary>
    private void CheckAwayCalibration(RecordedAway away, DateTimeOffset startLocal, DateTimeOffset nowUtc)
    {
        var (dist, episodes, _) = AwayDistribution(RoutineDay(startLocal), startLocal.Hour, away.Context);
        if (episodes < 6)
        {
            return;
        }

        var key = away.Context.ToString();
        if (!_state.AwayCalibration.TryGetValue(key, out var recent))
        {
            _state.AwayCalibration[key] = recent = [];
        }
        recent.Add(Math.Clamp(1.0 - Survival(dist, away.Duration.TotalMinutes), 0.0, 1.0));
        if (recent.Count > CalibrationWindow)
        {
            recent.RemoveRange(0, recent.Count - CalibrationWindow);
        }
        if (recent.Count < CalibrationWindow)
        {
            return;
        }

        var skew = recent.Average() - 0.5;
        if (Math.Abs(skew) < CalibrationSkew)
        {
            return;
        }

        foreach (var routine in _state.AllRoutines())
        {
            var counts = routine.AwayCountsFor(away.Context);
            for (var i = 0; i < counts.Length; i++)
            {
                counts[i] *= RelearnKeep;
            }
        }
        recent.Clear();

        var direction = skew > 0 ? "longer" : "shorter";
        var what = DescribeContext(away.Context);
        _state.AwayRelearned[key] = $"{nowUtc.ToLocalTime():ddd d MMM}: {what} ran {direction} than learned";
        _pendingAdaptationNotes.Add($"Your {what} have been running {direction} than learned lately; re-learning them from recent breaks.");
    }

    private (HourlyUsageProfile Profile, double Trust, string Label)[] AwayLayers(DayOfWeek day)
    {
        _state.EnsureRoutinesNormalized();
        var weekend = IsWeekendDay(day);
        var (fuzzed, scale) = FuzzedDay(day);
        return
        [
            (weekend ? _state.WeekendRoutine : _state.WeekdayRoutine, DayTypeAwayTrustEpisodes, weekend ? "weekend" : "weekday"),
            (fuzzed, DayOfWeekAwayTrustEpisodes * scale, day.ToString())
        ];
    }

    /// <summary>
    /// Blended absence-length distribution for absences starting at <paramref name="hour"/> on <paramref name="day"/>
    /// in <paramref name="context"/>, plus how many such absences the all-days profile holds and which layer steers it.
    /// </summary>
    private (double[] Distribution, double Episodes, string Label) AwayDistribution(DayOfWeek day, int hour, AwayContext context, string? app = null)
    {
        var prev = (hour + 23) % 24;
        var next = (hour + 1) % 24;
        var nb = AwayBuckets.Count;

        // Shape: weighted toward the hour itself. Evidence: every break within an hour either side counts in full.
        double[] Around(HourlyUsageProfile profile)
        {
            var counts = profile.AwayCountsFor(context);
            var v = new double[nb];
            for (var b = 0; b < nb; b++)
            {
                v[b] = 0.25 * counts[prev * nb + b] + 0.5 * counts[hour * nb + b] + 0.25 * counts[next * nb + b];
            }
            return v;
        }

        double Evidence(HourlyUsageProfile profile)
        {
            var counts = profile.AwayCountsFor(context);
            var n = 0.0;
            for (var b = 0; b < nb; b++)
            {
                n += counts[prev * nb + b] + counts[hour * nb + b] + counts[next * nb + b];
            }
            return n;
        }

        static double[] Normalize(double[] v, double total)
        {
            var n = new double[v.Length];
            if (total <= 0) return n;
            for (var i = 0; i < v.Length; i++) n[i] = v[i] / total;
            return n;
        }

        var combined = Around(CombinedRoutine);
        var episodes = Evidence(CombinedRoutine);
        var dist = Normalize(combined, combined.Sum());
        var label = $"{hour:00}:00";
        foreach (var (profile, trustEpisodes, layerLabel) in AwayLayers(day))
        {
            var v = Around(profile);
            var n = Evidence(profile);
            if (n <= 0 || v.Sum() <= 0) continue;
            var t = Math.Clamp(n / trustEpisodes, 0.0, 1.0);
            var layer = Normalize(v, v.Sum());
            for (var i = 0; i < nb; i++) dist[i] = t * layer[i] + (1.0 - t) * dist[i];
            if (t >= 0.5) label = $"{layerLabel} {hour:00}:00";
        }

        // The app you left in front: its own break habits, wherever in the day they happen
        if (app is { Length: > 0 } && _state.AppHabits.TryGetValue(app, out var habit))
        {
            var n = habit.AwayCounts.Sum();
            if (n > 0)
            {
                var t = Math.Clamp(n / AppAwayTrustEpisodes, 0.0, 1.0);
                var layer = Normalize(habit.AwayCounts, n);
                for (var i = 0; i < nb; i++) dist[i] = t * layer[i] + (1.0 - t) * dist[i];
                episodes = Math.Max(episodes, n);
                if (t >= 0.5) label = $"{label} with {app} in front";
            }
        }

        return (dist, episodes, label);
    }

    /// <summary>
    /// How long you'll probably stay away, given you've been gone <paramref name="awaySoFarMinutes"/> already: the chance
    /// the absence lasts at least <paramref name="moreMinutes"/> longer, and the median time until you're back. Null
    /// when there is nothing to go on.
    /// </summary>
    public StayAwayEstimate? EstimateStayAway(
        DateTimeOffset absenceStartUtc,
        AwayContext context,
        double awaySoFarMinutes,
        double moreMinutes,
        string? app = null)
    {
        var local = absenceStartUtc.ToLocalTime();
        var (dist, episodes, label) = AwayDistribution(RoutineDay(local), local.Hour, context, AppKey(app) is { Length: > 0 } k ? k : null);
        if (episodes <= 0)
        {
            return null;
        }

        var soFar = Math.Max(AwayBuckets.Edges[0], awaySoFarMinutes);
        var sNow = Survival(dist, soFar);
        if (sNow < 1e-6)
        {
            return null;
        }

        var probability = Math.Clamp(Survival(dist, soFar + moreMinutes) / sNow, 0.0, 1.0);
        var median = AwayBuckets.MaxRecordedMinutes - soFar;
        for (var m = 1.0; soFar + m <= AwayBuckets.MaxRecordedMinutes; m *= 1.05)
        {
            if (Survival(dist, soFar + m) / sNow <= 0.5)
            {
                median = m;
                break;
            }
        }
        var confidence = Math.Clamp(episodes * sNow / FullConfidenceAwayEpisodes, 0.0, 1.0);
        return new StayAwayEstimate(probability, median, confidence, label);
    }

    public double GetHibernateCaution(DateTimeOffset nowUtc)
    {
        if (_state.HibernateCaution <= 0 || _state.HibernateCautionUpdatedUtc == default)
        {
            return 0.0;
        }
        return _state.HibernateCaution * Math.Exp(-Math.Max(0.0, (nowUtc - _state.HibernateCautionUpdatedUtc).TotalDays) / 30.0);
    }

    /// <summary>You were back soon after a hibernate (a slow resume you didn't need): be more careful choosing it.</summary>
    public double AddHibernateCaution(DateTimeOffset nowUtc)
    {
        _state.HibernateCaution = Math.Min(3.0, GetHibernateCaution(nowUtc) + 1.0);
        _state.HibernateCautionUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
        return _state.HibernateCaution;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Recurring jobs (time of day / week / month)
    // ------------------------------------------------------------------------------------------------------------

    private static readonly TimeSpan JobHistory = TimeSpan.FromDays(120);
    private const int MaxJobStarts = 60;

    /// <summary>An app started working while you were away.</summary>
    public void RecordJobStart(string? app, DateTimeOffset nowUtc)
    {
        var key = AppKey(app);
        if (key.Length == 0)
        {
            return;
        }
        _state.EnsureRoutinesNormalized();
        if (!_state.RecurringJobs.TryGetValue(key, out var rec))
        {
            _state.RecurringJobs[key] = rec = new RecurringJobRecord();
        }
        rec.StartsUtc ??= [];
        rec.StartsUtc.Add(nowUtc);
        rec.StartsUtc.RemoveAll(s => nowUtc - s > JobHistory);
        if (rec.StartsUtc.Count > MaxJobStarts)
        {
            rec.StartsUtc.RemoveRange(0, rec.StartsUtc.Count - MaxJobStarts);
        }
        _state.LastSavedUtc = nowUtc;
    }

    private static double MinutesApartInDay(DateTimeOffset a, DateTimeOffset b)
    {
        var d = Math.Abs(a.TimeOfDay.TotalMinutes - b.TimeOfDay.TotalMinutes) % 1440.0;
        return Math.Min(d, 1440.0 - d);
    }

    /// <summary>Minutes from <paramref name="b"/>'s time of day to <paramref name="a"/>'s, wrapped to [-720, 720).</summary>
    private static double SignedMinutesInDay(DateTimeOffset a, DateTimeOffset b)
    {
        var d = (a.TimeOfDay.TotalMinutes - b.TimeOfDay.TotalMinutes) % 1440.0;
        return d >= 720 ? d - 1440 : d < -720 ? d + 1440 : d;
    }

    /// <summary>How an app's past starts line up with a start at <paramref name="whenLocal"/>, if they recur.</summary>
    private static (string Pattern, int Occurrences)? MatchRecurrence(IReadOnlyList<DateTimeOffset> startsUtc, DateTimeOffset whenLocal)
    {
        var starts = startsUtc.Select(s => s.ToLocalTime()).Where(s => s < whenLocal - TimeSpan.FromHours(1)).ToList();
        var sameTime = starts.Where(s => MinutesApartInDay(s, whenLocal) <= 60).ToList();

        var monthly = starts
            .Where(s => MinutesApartInDay(s, whenLocal) <= 120 && Math.Abs(s.Day - whenLocal.Day) <= 1)
            .Select(s => (s.Year, s.Month)).Distinct().Count();
        var weekly = sameTime.Where(s => s.DayOfWeek == whenLocal.DayOfWeek)
            .Select(s => s.Date).Distinct().Count();
        var daily = sameTime.Where(s => whenLocal - s <= TimeSpan.FromDays(30))
            .Select(s => s.Date).Distinct().Count();

        if (daily >= 4) return ($"daily ~{whenLocal:HH:mm}", daily);
        if (weekly >= 3) return ($"weekly on {whenLocal:dddd}s ~{whenLocal:HH:mm}", weekly);
        if (monthly >= 2) return ($"monthly around the {Ordinal(whenLocal.Day)} ~{whenLocal:HH:mm}", monthly);
        return null;
    }

    private static string Ordinal(int day) => day + (day % 100 is 11 or 12 or 13 ? "th" : (day % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" });

    /// <summary>
    /// A recurring job of an app you care about that is due to start within <paramref name="horizon"/>, if any. Only
    /// jobs whose app is learned as cared-about (Protected) are worth staying awake for.
    /// </summary>
    public RecurringJob? PredictCaredJob(DateTimeOffset nowUtc, TimeSpan horizon)
    {
        _state.EnsureRoutinesNormalized();
        foreach (var (app, rec) in _state.RecurringJobs)
        {
            if (rec.StartsUtc is not { Count: >= 2 } || GetAppCare(app) != AppCareVerdict.Protected)
            {
                continue;
            }
            for (var m = 0.0; m <= horizon.TotalMinutes; m += 5.0)
            {
                var at = nowUtc.AddMinutes(m);
                // Recently started already: nothing to wait for
                if (rec.StartsUtc.Any(s => Math.Abs((s - at).TotalMinutes) <= 90))
                {
                    break;
                }
                if (MatchRecurrence(rec.StartsUtc, at.ToLocalTime()) is { } match)
                {
                    // The scan only finds the window; the job's usual start is the median time of day of its runs near it
                    var offsets = rec.StartsUtc
                        .Select(st => SignedMinutesInDay(st.ToLocalTime(), at.ToLocalTime()))
                        .Where(d => Math.Abs(d) <= 120)
                        .OrderBy(d => d)
                        .ToList();
                    var expected = offsets.Count > 0 ? at.AddMinutes(offsets[offsets.Count / 2]) : at;
                    if (expected - nowUtc > horizon)
                    {
                        break;
                    }
                    // Describe the pattern at the job's usual start, not the scan step that found it
                    var pattern = MatchRecurrence(rec.StartsUtc, expected.ToLocalTime()) ?? match;
                    return new RecurringJob(app, pattern.Pattern, expected, pattern.Occurrences);
                }
            }
        }
        return null;
    }

    /// <summary>Readable recurring jobs, from each app's most recent start.</summary>
    private IEnumerable<string> DescribeRecurringJobs()
    {
        foreach (var (app, rec) in _state.RecurringJobs)
        {
            if (rec.StartsUtc is not { Count: >= 2 }) continue;
            // Would the next day / week / month at the same time count as a repeat?
            var last = rec.StartsUtc.Max().ToLocalTime();
            var match = MatchRecurrence(rec.StartsUtc, last.AddDays(1))
                ?? MatchRecurrence(rec.StartsUtc, last.AddDays(7))
                ?? MatchRecurrence(rec.StartsUtc, last.AddMonths(1));
            if (match is { } m)
            {
                var care = GetAppCare(app) switch
                {
                    AppCareVerdict.Protected => "waits for it",
                    AppCareVerdict.Background => "ignored",
                    _ => "not yet known if you care"
                };
                yield return $"{app}: {m.Pattern} ({care})";
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Apps recognised from behaviour (games, video players, streaming hosts no list knows about)
    // ------------------------------------------------------------------------------------------------------------

    public const double LearnedGameMinutes = 15.0;
    public const int LearnedGameDays = 2;
    public const double LearnedVideoMinutes = 10.0;
    public const double LearnedStreamMinutes = 4.0;
    public const int LearnedStreamOccasions = 2;

    private static readonly string[] StreamingNameHints =
        ["stream", "remote", "desk", "vnc", "rdp", "cast", "mirror", "share", "screen", "moonlight", "sunshine", "parsec", "host"];

    /// <summary>Whether a process name looks like it could be a remote streaming / remote control host.</summary>
    public static bool LooksLikeStreamingHost(string? app)
    {
        var key = AppKey(app);
        return key.Length > 0 && StreamingNameHints.Any(h => key.Contains(h, StringComparison.OrdinalIgnoreCase));
    }

    private LearnedAppKindRecord AppKind(string key, DateTimeOffset nowUtc)
    {
        _state.EnsureRoutinesNormalized();
        if (!_state.LearnedAppKinds.TryGetValue(key, out var rec))
        {
            _state.LearnedAppKinds[key] = rec = new LearnedAppKindRecord();
        }
        rec.LastSeenUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
        return rec;
    }

    /// <summary>
    /// One tick of behaviour: an app playing like a game (fullscreen, GPU-heavy, you at the controls), an app in front
    /// while video decodes, or a process streaming out (mostly upload) with a remote-ish name.
    /// </summary>
    public void ObserveAppBehaviour(
        DateTimeOffset nowUtc,
        double elapsedMinutes,
        string? gameLikeApp,
        string? videoApp,
        string? streamingApp)
    {
        var dt = Math.Clamp(elapsedMinutes, 0.0, 1.0);
        if (dt <= 0)
        {
            return;
        }

        if (AppKey(gameLikeApp) is { Length: > 0 } g)
        {
            var rec = AppKind(g, nowUtc);
            rec.GameMinutes += dt;
            var day = (int)(nowUtc.ToLocalTime().AddHours(-DayStartsAtHour).Date - DateTime.UnixEpoch.Date).TotalDays;
            if (rec.LastGameDay != day)
            {
                rec.LastGameDay = day;
                rec.GameDays++;
            }
        }
        if (AppKey(videoApp) is { Length: > 0 } v)
        {
            AppKind(v, nowUtc).VideoMinutes += dt;
        }
        if (AppKey(streamingApp) is { Length: > 0 } s)
        {
            var rec = AppKind(s, nowUtc);
            if (rec.LastStreamUtc == default || nowUtc - rec.LastStreamUtc > TimeSpan.FromMinutes(30))
            {
                rec.StreamOccasions++;
            }
            rec.LastStreamUtc = nowUtc;
            rec.StreamMinutes += dt;
        }
    }

    public bool IsLearnedGame(string? app) =>
        AppKey(app) is { Length: > 0 } k && _state.LearnedAppKinds.TryGetValue(k, out var r)
        && r.GameMinutes >= LearnedGameMinutes && r.GameDays >= LearnedGameDays;

    public bool IsLearnedVideoApp(string? app) =>
        AppKey(app) is { Length: > 0 } k && _state.LearnedAppKinds.TryGetValue(k, out var r) && r.VideoMinutes >= LearnedVideoMinutes;

    public bool IsLearnedStreamingHost(string? app) =>
        AppKey(app) is { Length: > 0 } k && _state.LearnedAppKinds.TryGetValue(k, out var r)
        && r.StreamMinutes >= LearnedStreamMinutes && r.StreamOccasions >= LearnedStreamOccasions;

    private const double AppAwayTrustEpisodes = 6.0;
    private const double AppHabitMemoryDays = 30.0;
    public const double AppPatienceStepMinutes = 2.0;
    public const double MaxAppPatienceMinutes = 15.0;

    /// <summary>The app's record with its break evidence aged to <paramref name="nowUtc"/>.</summary>
    private AppHabitRecord AppHabit(string app, DateTimeOffset nowUtc)
    {
        _state.EnsureRoutinesNormalized();
        if (!_state.AppHabits.TryGetValue(app, out var rec))
        {
            _state.AppHabits[app] = rec = new AppHabitRecord { LastUpdatedUtc = nowUtc };
        }
        if (rec.AwayCounts is null || rec.AwayCounts.Length != AwayBuckets.Count)
        {
            rec.AwayCounts = new double[AwayBuckets.Count];
        }
        if (rec.LastUpdatedUtc != default && nowUtc > rec.LastUpdatedUtc)
        {
            var f = Math.Exp(-(nowUtc - rec.LastUpdatedUtc).TotalDays / AppHabitMemoryDays);
            for (var i = 0; i < rec.AwayCounts.Length; i++) rec.AwayCounts[i] *= f;
        }
        rec.LastUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
        return rec;
    }

    /// <summary>Extra minutes to wait when <paramref name="app"/> was in front as you left (earned, fades over ~a month).</summary>
    public double GetAppPatienceMinutes(string? app, DateTimeOffset nowUtc)
    {
        var key = AppKey(app);
        if (key.Length == 0 || !_state.AppHabits.TryGetValue(key, out var rec) || rec.PatienceMinutes <= 0)
        {
            return 0.0;
        }
        var days = Math.Max(0.0, (nowUtc - rec.PatienceUpdatedUtc).TotalDays);
        return rec.PatienceMinutes * Math.Exp(-days / AppHabitMemoryDays);
    }

    public const double AppDisplayPatienceStepMinutes = 1.0;
    public const double MaxAppDisplayPatienceMinutes = 10.0;

    /// <summary>Extra minutes before display-off with <paramref name="app"/> in front (earned, fades over ~a month).</summary>
    public double GetAppDisplayPatienceMinutes(string? app, DateTimeOffset nowUtc)
    {
        var key = AppKey(app);
        if (key.Length == 0 || !_state.AppHabits.TryGetValue(key, out var rec) || rec.DisplayPatienceMinutes <= 0)
        {
            return 0.0;
        }
        var days = Math.Max(0.0, (nowUtc - rec.DisplayPatienceUpdatedUtc).TotalDays);
        return rec.DisplayPatienceMinutes * Math.Exp(-days / AppHabitMemoryDays);
    }

    /// <summary>
    /// Passive feedback about a display-off with <paramref name="app"/> in front: input within seconds means it was too
    /// soon (more patience); otherwise a little patience is given back. Returns the new patience.
    /// </summary>
    public double RecordAppDisplayOutcome(string? app, bool premature, DateTimeOffset nowUtc)
    {
        var key = AppKey(app);
        if (key.Length == 0)
        {
            return 0.0;
        }
        var current = GetAppDisplayPatienceMinutes(key, nowUtc);
        var rec = AppHabit(key, nowUtc);
        var (beforeValue, beforeUtc) = (rec.DisplayPatienceMinutes, rec.DisplayPatienceUpdatedUtc);
        rec.DisplayPatienceMinutes = premature
            ? Math.Min(MaxAppDisplayPatienceMinutes, current + AppDisplayPatienceStepMinutes)
            : Math.Max(0.0, current - AppDisplayPatienceStepMinutes * 0.2);
        rec.DisplayPatienceUpdatedUtc = nowUtc;
        if (premature && rec.DisplayPatienceMinutes > current)
        {
            NoteLearned(new LearnedAdjustment
            {
                AtUtc = nowUtc,
                Kind = LearnedAdjustmentKind.AppDisplayPatience,
                Subject = key,
                Description = $"You woke the screen right after it turned off with {key} in front: it now stays on {rec.DisplayPatienceMinutes:0.#}m longer with {key} in front",
                BeforeValue = beforeValue,
                BeforeUpdatedUtc = beforeUtc
            });
        }
        return rec.DisplayPatienceMinutes;
    }

    /// <summary>
    /// Passive feedback about a sleep that happened with <paramref name="app"/> in front: you came straight back and
    /// used the PC (too soon: more patience), or the sleep stood (a little less). Returns the new patience.
    /// </summary>
    public double RecordAppSleepOutcome(string? app, bool cameStraightBack, DateTimeOffset nowUtc)
    {
        var key = AppKey(app);
        if (key.Length == 0)
        {
            return 0.0;
        }
        var current = GetAppPatienceMinutes(key, nowUtc);
        var rec = AppHabit(key, nowUtc);
        var (beforeValue, beforeUtc) = (rec.PatienceMinutes, rec.PatienceUpdatedUtc);
        rec.PatienceMinutes = cameStraightBack
            ? Math.Min(MaxAppPatienceMinutes, current + AppPatienceStepMinutes)
            : Math.Max(0.0, current - AppPatienceStepMinutes * 0.25);
        rec.PatienceUpdatedUtc = nowUtc;
        if (cameStraightBack && rec.PatienceMinutes > current)
        {
            NoteLearned(new LearnedAdjustment
            {
                AtUtc = nowUtc,
                Kind = LearnedAdjustmentKind.AppSleepPatience,
                Subject = key,
                Description = $"You came straight back after a sleep with {key} in front: waiting {rec.PatienceMinutes:0.#}m longer when you leave {key} in front",
                BeforeValue = beforeValue,
                BeforeUpdatedUtc = beforeUtc
            });
        }
        return rec.PatienceMinutes;
    }

    private static double Survival(double[] dist, double minutes)
    {
        var s = 0.0;
        for (var i = 0; i < dist.Length; i++) s += dist[i] * AwayBuckets.FractionAbove(i, minutes);
        return s;
    }

    /// <summary>Absence length by which <paramref name="share"/> of absences (of those lasting at least 2 min) had ended.</summary>
    private static double Quantile(double[] dist, double share)
    {
        for (var t = AwayBuckets.Edges[0]; t <= AwayBuckets.MaxRecordedMinutes; t *= 1.05)
        {
            if (1.0 - Survival(dist, t) >= share) return t;
        }
        return AwayBuckets.MaxRecordedMinutes;
    }

    /// <summary>
    /// How long to wait in an absence before sleeping, learned from how absences like this one (same situation, day and
    /// time of day) usually end. Waits until the chance you'd be back within <paramref name="lookAheadMinutes"/> (soon
    /// enough that sleeping would only be an annoyance) falls below <paramref name="returnProbability"/>, within [<paramref name="minMinutes"/>, <paramref name="maxMinutes"/>].
    /// Confidence reflects how many similar absences lasted past the minimum; null when there is nothing to go on.
    /// </summary>
    public LearnedAwayTarget? EstimateAwayTarget(
        DateTimeOffset absenceStartUtc,
        AwayContext context,
        double lookAheadMinutes,
        double returnProbability,
        double minMinutes,
        double maxMinutes,
        string? app = null)
    {
        var local = absenceStartUtc.ToLocalTime();
        var (dist, episodes, label) = AwayDistribution(RoutineDay(local), local.Hour, context, AppKey(app) is { Length: > 0 } k ? k : null);
        if (episodes <= 0)
        {
            return null;
        }

        var sMin = Survival(dist, minMinutes);
        var relevant = episodes * sMin;
        if (sMin < 1e-6 || relevant < 0.5)
        {
            return null;
        }

        var target = maxMinutes;
        for (var t = minMinutes; t <= maxMinutes; t += 0.5)
        {
            var st = Survival(dist, t);
            if (st <= 1e-9 || (st - Survival(dist, t + lookAheadMinutes)) / st < returnProbability)
            {
                target = t;
                break;
            }
        }

        var backByTarget = Math.Clamp(1.0 - Survival(dist, target) / sMin, 0.0, 1.0) * 100.0;
        var confidence = Math.Clamp(relevant / FullConfidenceAwayEpisodes, 0.0, 1.0);
        var what = DescribeContext(context);
        return new LearnedAwayTarget(
            target,
            confidence,
            relevant,
            backByTarget,
            label,
            $"Learned {what} around {label}: {backByTarget:0}% of similar ones (~{relevant:0}) ended within {target:0.#}m, so waiting {target:0.#}m");
    }

    private static string DescribeContext(AwayContext context) => context switch
    {
        AwayContext.Locked => "locked breaks",
        AwayContext.GameOpen => "breaks with a game left open",
        AwayContext.Media => "breaks with media left playing",
        _ => "breaks"
    };

    /// <summary>Blended share (0..1) of observed time around now spent gaming (or with media playing).</summary>
    public (double Likelihood, string Label) EvaluateActivityLikelihood(DateTimeOffset nowUtc, bool gaming)
    {
        var local = nowUtc.ToLocalTime();
        return ActivityLikelihood(RoutineDay(local), local.Hour, gaming ? ActivityKind.Gaming : ActivityKind.Media, useRecent: true);
    }

    private (double Likelihood, string Label) ActivityLikelihood(DayOfWeek day, int hour, bool gaming) =>
        ActivityLikelihood(day, hour, gaming ? ActivityKind.Gaming : ActivityKind.Media);

    private (double Likelihood, string Label) ActivityLikelihood(DayOfWeek day, int hour, ActivityKind kind, bool useRecent = false)
    {
        var assessment = AssessHour(hour, CombinedRoutine, RoutineLayers(day), kind, useRecent ? RecentPair(day) : null, useRecent ? RecentDayPair(day) : null);
        return (assessment.ActiveRatio, assessment.Summary);
    }

    /// <summary>Blended share (0..1) of observed time around now spent connected over RDP or remote streaming.</summary>
    public (double Likelihood, string Label) EvaluateRemoteLikelihood(DateTimeOffset nowUtc)
    {
        var local = nowUtc.ToLocalTime();
        return ActivityLikelihood(RoutineDay(local), local.Hour, ActivityKind.Remote, useRecent: true);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Media left playing: patience earned from objections
    // ------------------------------------------------------------------------------------------------------------

    public const double MediaPatienceStepMinutes = 30.0;
    public const double MaxMediaPatienceMinutes = 180.0;
    private const double MediaPatienceMemoryDays = 30.0;

    /// <summary>Current extra wait before media left playing stops holding the PC awake (fades over ~a month).</summary>
    public double GetMediaPatienceMinutes(DateTimeOffset nowUtc)
    {
        if (_state.MediaPatienceMinutes <= 0 || _state.MediaPatienceUpdatedUtc == default)
        {
            return 0.0;
        }
        var days = Math.Max(0.0, (nowUtc - _state.MediaPatienceUpdatedUtc).TotalDays);
        return _state.MediaPatienceMinutes * Math.Exp(-days / MediaPatienceMemoryDays);
    }

    /// <summary>You objected to a media cutoff (a long movie, a long playlist): wait longer from now on. Returns the new extra wait.</summary>
    public double AddMediaPatience(DateTimeOffset nowUtc)
    {
        var (beforeValue, beforeUtc) = (_state.MediaPatienceMinutes, _state.MediaPatienceUpdatedUtc);
        var current = GetMediaPatienceMinutes(nowUtc);
        _state.MediaPatienceMinutes = Math.Min(MaxMediaPatienceMinutes, current + MediaPatienceStepMinutes);
        _state.MediaPatienceUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
        if (_state.MediaPatienceMinutes > current)
        {
            NoteLearned(new LearnedAdjustment
            {
                AtUtc = nowUtc,
                Kind = LearnedAdjustmentKind.MediaPatience,
                Subject = "media",
                Description = $"You objected to sleeping with media left playing: waiting +{_state.MediaPatienceMinutes:0}m longer before media stops holding the PC awake",
                BeforeValue = beforeValue,
                BeforeUpdatedUtc = beforeUtc
            });
        }
        return _state.MediaPatienceMinutes;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Signal trust learned from feedback
    // ------------------------------------------------------------------------------------------------------------

    private const double MinFeedbackMultiplier = 0.5;
    private const double MaxFeedbackMultiplier = 1.5;
    private const double FeedbackRelaxDays = 60.0;

    /// <summary>Smallest share of a feedback step a busy signal gets, however minor its part next to the busiest one.</summary>
    private const double MinFeedbackShare = 0.25;

    /// <summary>
    /// The learned multiplier as it stands at <paramref name="nowUtc"/>: without fresh feedback, trust drifts back to
    /// neutral (time constant <see cref="FeedbackRelaxDays"/>) so an old lesson doesn't stick forever. The stored value
    /// is the multiplier as of <see cref="SignalBaselineRecord.LastFeedbackUtc"/>; the drift is applied on every read.
    /// </summary>
    private static double RelaxedFeedbackMultiplier(SignalBaselineRecord rec, DateTimeOffset nowUtc)
    {
        var m = rec.FeedbackMultiplier;
        if (rec.LastFeedbackUtc != default && nowUtc > rec.LastFeedbackUtc)
        {
            var keep = Math.Exp(-(nowUtc - rec.LastFeedbackUtc).TotalDays / FeedbackRelaxDays);
            m = 1.0 + (m - 1.0) * keep;
        }
        return Math.Clamp(m, MinFeedbackMultiplier, MaxFeedbackMultiplier);
    }

    /// <summary>The learned trust multiplier for a signal as of <paramref name="nowUtc"/> (1.00 = neutral).</summary>
    public double GetFeedbackMultiplier(string signalKey, DateTimeOffset nowUtc) =>
        RelaxedFeedbackMultiplier(GetRecord(signalKey), nowUtc);

    /// <summary>Reliability weight times the learned feedback multiplier: what the signal actually counts for.</summary>
    public double GetEffectiveWeight(string signalKey, DateTimeOffset nowUtc)
    {
        var rec = GetRecord(signalKey);
        return rec.ReliabilityWeight * RelaxedFeedbackMultiplier(rec, nowUtc);
    }

    /// <summary>
    /// Adjusts trust in signals that were busy around a sleep decision, each by a full step. Returns readable notes for
    /// multipliers that moved by a visible step.
    /// </summary>
    public IReadOnlyList<string> RecordSignalFeedback(IEnumerable<string> signalKeys, bool cared, DateTimeOffset nowUtc) =>
        RecordSignalFeedback(
            signalKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(k => k, _ => 1.0, StringComparer.OrdinalIgnoreCase),
            cared,
            nowUtc);

    /// <summary>
    /// Adjusts trust in signals that were busy around a sleep decision, in proportion to how busy each one was: the
    /// busiest signal takes the full step, the others a share matching their activity relative to it (at least
    /// <see cref="MinFeedbackShare"/>). <paramref name="activityByKey"/> holds each signal's unweighted activity score,
    /// so a signal that is already trusted more does not also collect more credit. Returns readable notes for
    /// multipliers that moved by a visible step.
    /// </summary>
    public IReadOnlyList<string> RecordSignalFeedback(IReadOnlyDictionary<string, double> activityByKey, bool cared, DateTimeOffset nowUtc)
    {
        var notes = new List<string>();
        var known = activityByKey.Where(kv => BoundsByKey.ContainsKey(kv.Key)).ToList();
        var peak = known.Count > 0 ? known.Max(kv => Math.Max(0.0, kv.Value)) : 0.0;
        foreach (var (key, activity) in known)
        {
            var rec = GetRecord(key);
            var (storedBefore, storedBeforeUtc) = (rec.FeedbackMultiplier, rec.LastFeedbackUtc);
            var before = RelaxedFeedbackMultiplier(rec, nowUtc);
            var share = peak > 0 ? Math.Clamp(Math.Max(0.0, activity) / peak, MinFeedbackShare, 1.0) : 1.0;

            rec.FeedbackMultiplier = Math.Clamp(
                before + (cared ? 0.10 : -0.05) * share,
                MinFeedbackMultiplier,
                MaxFeedbackMultiplier);
            rec.LastFeedbackUtc = nowUtc;

            if (Math.Abs(Math.Round(rec.FeedbackMultiplier, 1) - Math.Round(before, 1)) >= 0.1 - 1e-9)
            {
                var note = cared
                    ? $"Trusting {key} activity more (×{rec.FeedbackMultiplier:0.00}): it was busy when you objected to a sleep"
                    : $"Trusting {key} activity less (×{rec.FeedbackMultiplier:0.00}): it was busy during sleeps nobody minded";
                notes.Add(note);
                NoteLearned(new LearnedAdjustment
                {
                    AtUtc = nowUtc,
                    Kind = LearnedAdjustmentKind.SignalTrust,
                    Subject = key,
                    Description = note,
                    BeforeValue = storedBefore,
                    BeforeUpdatedUtc = storedBeforeUtc
                });
            }
        }
        _state.LastSavedUtc = nowUtc;
        return notes;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Apps: which background work you care about
    // ------------------------------------------------------------------------------------------------------------

    private const double AppCareMemoryDays = 30.0;
    private const double ProtectedCareEvidence = 1.8; // ~2 objections, allowing for fade between them
    private const double BackgroundIgnoreEvidence = 2.5; // ~5–6 unchallenged sleeps within a few weeks

    /// <summary>"C:\Games\steam.exe", "process:Steam.exe" and "steam" all become "steam".</summary>
    public static string AppKey(string? nameOrPath)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath)) return string.Empty;
        var s = nameOrPath.Trim().Trim('"');
        var cut = s.LastIndexOfAny(['\\', '/', ':']);
        if (cut >= 0) s = s[(cut + 1)..];
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        return s.Trim().ToLowerInvariant();
    }

    private const int AppCareContradictionsToRelearn = 3;

    private static void DecayAppRecord(AppCareRecord rec, DateTimeOffset nowUtc)
    {
        if (rec.LastUpdatedUtc != default && nowUtc > rec.LastUpdatedUtc)
        {
            var f = Math.Exp(-(nowUtc - rec.LastUpdatedUtc).TotalDays / AppCareMemoryDays);
            rec.Care *= f;
            rec.Ignore *= f;
        }
        rec.LastUpdatedUtc = nowUtc;
    }

    /// <summary>
    /// Feedback about apps that were busy around a sleep decision. <paramref name="cared"/>: you came straight back or
    /// cancelled (strong evidence). Otherwise the sleep went unchallenged (weaker evidence that their work didn't matter).
    /// </summary>
    public IReadOnlyList<string> RecordAppFeedback(IEnumerable<string> apps, bool cared, DateTimeOffset nowUtc)
    {
        var changed = new List<string>();
        foreach (var app in apps.Select(AppKey).Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            AppCareRecord? stored = null;
            if (!_state.AppCare.TryGetValue(app, out var rec))
            {
                rec = new AppCareRecord { LastUpdatedUtc = nowUtc };
                _state.AppCare[app] = rec;
            }
            else
            {
                stored = CopyAppCare(rec);
            }

            var before = Verdict(rec);
            DecayAppRecord(rec, nowUtc);

            // Your view of an app changed: after 3 reactions in a row against the verdict, most old evidence goes
            var contradicts = (before == AppCareVerdict.Protected && !cared) || (before == AppCareVerdict.Background && cared);
            rec.Contradictions = contradicts ? rec.Contradictions + 1 : 0;
            if (rec.Contradictions >= AppCareContradictionsToRelearn)
            {
                if (before == AppCareVerdict.Protected) rec.Care *= 0.25;
                else rec.Ignore *= 0.25;
                rec.Contradictions = 0;
            }

            if (cared) rec.Care += 1.0;
            else rec.Ignore += 0.5;
            if (Verdict(rec) != before)
            {
                changed.Add(app);
                NoteLearned(new LearnedAdjustment
                {
                    AtUtc = nowUtc,
                    Kind = LearnedAdjustmentKind.AppCare,
                    Subject = app,
                    Description = DescribeAppCare(app, Verdict(rec)),
                    BeforeAppCare = stored
                });
            }
        }
        _state.LastSavedUtc = nowUtc;
        return changed;
    }

    private static AppCareRecord CopyAppCare(AppCareRecord r) => new()
    {
        Care = r.Care,
        Ignore = r.Ignore,
        Contradictions = r.Contradictions,
        LastUpdatedUtc = r.LastUpdatedUtc
    };

    // ------------------------------------------------------------------------------------------------------------
    // Learned from you: lessons from your reactions, each undoable
    // ------------------------------------------------------------------------------------------------------------

    public const int MaxLearnedAdjustments = 40;

    // Guards the lesson list, which the UI reads while the sleep loop adds to it
    private readonly object _learnedGate = new();

    private void NoteLearned(LearnedAdjustment adjustment)
    {
        lock (_learnedGate)
        {
            _state.LearnedAdjustments ??= [];
            var list = _state.LearnedAdjustments;
            list.Add(adjustment);
            if (list.Count > MaxLearnedAdjustments)
            {
                list.RemoveRange(0, list.Count - MaxLearnedAdjustments);
            }
        }
    }

    /// <summary>Recent lessons learned from your reactions, newest first.</summary>
    public IReadOnlyList<LearnedAdjustment> GetLearnedAdjustments()
    {
        lock (_learnedGate)
        {
            var list = _state.LearnedAdjustments ?? [];
            return Enumerable.Reverse(list).ToList();
        }
    }

    /// <summary>
    /// Undoes a lesson: puts back what it replaced. Later lessons about the same thing were built on it, so they are
    /// undone with it. Returns the lessons removed (the requested one first), or an empty list if it is no longer listed.
    /// </summary>
    public IReadOnlyList<LearnedAdjustment> UndoLearnedAdjustment(string id, DateTimeOffset nowUtc)
    {
        List<LearnedAdjustment> undone;
        LearnedAdjustment target;
        lock (_learnedGate)
        {
            var list = _state.LearnedAdjustments ?? [];
            var idx = list.FindIndex(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return [];
            }
            target = list[idx];
            undone = list
                .Skip(idx)
                .Where(a => a.Kind == target.Kind && string.Equals(a.Subject, target.Subject, StringComparison.OrdinalIgnoreCase))
                .ToList();
            list.RemoveAll(undone.Contains);
        }

        switch (target.Kind)
        {
            case LearnedAdjustmentKind.SignalTrust:
                if (BoundsByKey.ContainsKey(target.Subject))
                {
                    var rec = GetRecord(target.Subject);
                    rec.FeedbackMultiplier = target.BeforeValue;
                    rec.LastFeedbackUtc = target.BeforeUpdatedUtc;
                }
                break;
            case LearnedAdjustmentKind.AppCare:
                if (target.BeforeAppCare is { } care)
                {
                    _state.AppCare[target.Subject] = CopyAppCare(care);
                }
                else
                {
                    _state.AppCare.Remove(target.Subject);
                }
                break;
            case LearnedAdjustmentKind.AppSleepPatience:
                if (_state.AppHabits.TryGetValue(target.Subject, out var sleepHabit))
                {
                    sleepHabit.PatienceMinutes = target.BeforeValue;
                    sleepHabit.PatienceUpdatedUtc = target.BeforeUpdatedUtc;
                }
                break;
            case LearnedAdjustmentKind.AppDisplayPatience:
                if (_state.AppHabits.TryGetValue(target.Subject, out var displayHabit))
                {
                    displayHabit.DisplayPatienceMinutes = target.BeforeValue;
                    displayHabit.DisplayPatienceUpdatedUtc = target.BeforeUpdatedUtc;
                }
                break;
            case LearnedAdjustmentKind.MediaPatience:
                _state.MediaPatienceMinutes = target.BeforeValue;
                _state.MediaPatienceUpdatedUtc = target.BeforeUpdatedUtc;
                break;
        }
        _state.LastSavedUtc = nowUtc;
        return undone;
    }

    public AppCareVerdict GetAppCare(string? nameOrPath)
    {
        var key = AppKey(nameOrPath);
        return key.Length > 0 && _state.AppCare.TryGetValue(key, out var rec) ? Verdict(rec) : AppCareVerdict.Unknown;
    }

    private static AppCareVerdict Verdict(AppCareRecord rec) =>
        rec.Care >= ProtectedCareEvidence && rec.Care >= 2.0 * rec.Ignore
            ? AppCareVerdict.Protected
            : rec.Ignore >= BackgroundIgnoreEvidence && rec.Care < 0.5
                ? AppCareVerdict.Background
                : AppCareVerdict.Unknown;

    public static string DescribeAppCare(string app, AppCareVerdict verdict) => verdict switch
    {
        AppCareVerdict.Protected => $"Learned that you care about {app} working: it now holds the PC awake",
        AppCareVerdict.Background => $"Learned that {app} working in the background doesn't matter to you: it no longer holds the PC while you're away",
        _ => $"No longer sure about {app}: back to judging it like any other app"
    };

    // ------------------------------------------------------------------------------------------------------------
    // Human-readable report of everything learned (technical details)
    // ------------------------------------------------------------------------------------------------------------

    /// <param name="localNow">The time the "Lately" line is about (its day of the week); now if not given.</param>
    public string FormatLearnedHabitsReport(DateTimeOffset? localNow = null)
    {
        var sb = new System.Text.StringBuilder();
        _state.EnsureRoutinesNormalized();
        double Hours(HourlyUsageProfile p) => p.HourlyObservedMinutes.Sum() / 60.0;

        sb.AppendLine("Learned Habits (older data fades: all-days & weekday/weekend ~2 weeks, single days ~6 weeks)");
        sb.AppendLine($"  Observed: {Hours(CombinedRoutine):F1}h total · weekdays {Hours(_state.WeekdayRoutine):F1}h · weekends {Hours(_state.WeekendRoutine):F1}h");
        sb.AppendLine($"  Per day:  {string.Join(" · ", Enum.GetValues<DayOfWeek>().Select(d => $"{d.ToString()[..3]} {Hours(_state.DayOfWeekRoutines[(int)d]):F1}h"))}");

        var days = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };

        void Section(string title, Func<DayOfWeek, int, bool> include)
        {
            sb.AppendLine($"  {title}:");
            foreach (var d in days)
            {
                // In the order of your day (04:00 → 03:59), so a late night reads as one stretch
                var hours = Enumerable.Range(DayStartsAtHour, 24).Where(h => include(d, h % 24)).ToList();
                sb.AppendLine($"    {d.ToString()[..3]}  {(hours.Count == 0 ? "—" : FormatHourRanges(hours))}");
            }
        }

        if (Hours(CombinedRoutine) < 24.0)
        {
            sb.AppendLine("  Daily patterns: still learning (needs ~24h of observation)");
        }
        else
        {
            Section("Usually at the PC", (d, h) => AssessHour(h, CombinedRoutine, RoutineLayers(d)).Band == LearnedRoutineBand.PeakActive);
            Section("Usually away / asleep (sleeps sooner)", (d, h) => AssessHour(h, CombinedRoutine, RoutineLayers(d)).Band == LearnedRoutineBand.QuietOffHours);
            Section("Usually gaming", (d, h) => ActivityLikelihood(d, h, gaming: true).Likelihood >= 0.35);
            Section("Usually watching / listening", (d, h) => ActivityLikelihood(d, h, gaming: false).Likelihood >= 0.35);
            Section("Usually connected remotely (RDP / streaming)", (d, h) => ActivityLikelihood(d, h, ActivityKind.Remote).Likelihood >= 0.35);

            // Where the last few days override the long-term routine for today
            var today = RoutineDay(localNow ?? DateTimeOffset.Now);
            var more = new List<int>();
            var less = new List<int>();
            for (var h = 0; h < 24; h++)
            {
                var usual = AssessHour(h, CombinedRoutine, RoutineLayers(today)).ActiveRatio;
                var lately = AssessHour(h, CombinedRoutine, RoutineLayers(today), recent: RecentPair(today), recentDay: RecentDayPair(today)).ActiveRatio;
                if (lately - usual >= 0.1) more.Add(h);
                else if (usual - lately >= 0.1) less.Add(h);
            }
            sb.AppendLine(more.Count == 0 && less.Count == 0
                ? "  Lately: your last few days match your usual routine"
                : $"  Lately (last few days override the usual routine): at the PC more {(more.Count == 0 ? "—" : FormatHourRanges(more))} · less {(less.Count == 0 ? "—" : FormatHourRanges(less))}");
        }
        foreach (var note in _state.AwayRelearned.Values)
        {
            sb.AppendLine($"  Breaks re-learned after a change of habit: {note}");
        }

        sb.AppendLine("  Breaks (how long you're usually away; half back within / most (80%) back within):");
        var parts = new (string Name, int Hour)[] { ("night", 3), ("morning", 9), ("afternoon", 15), ("evening", 21) };
        var any = false;
        foreach (var context in Enum.GetValues<AwayContext>())
        {
            foreach (var (dayLabel, day) in new[] { ("Weekdays", DayOfWeek.Wednesday), ("Weekends", DayOfWeek.Saturday) })
            {
                foreach (var (partName, hour) in parts)
                {
                    var (dist, episodes, _) = AwayDistributionForPart(day, hour, context);
                    if (episodes < 1.0) continue;
                    any = true;
                    sb.AppendLine(
                        $"    {DescribeContext(context),-30} {dayLabel} {partName,-9} ~{episodes,4:0} · half within {FormatMinutes(Quantile(dist, 0.5))}, most within {FormatMinutes(Quantile(dist, 0.8))}");
                }
            }
        }
        if (!any)
        {
            sb.AppendLine("    none recorded yet (a break starts after 2m without input)");
        }

        var apps = _state.AppCare
            .Select(kv => (App: kv.Key, Rec: kv.Value, Verdict: Verdict(kv.Value)))
            .Where(x => x.Rec.Care + x.Rec.Ignore >= 0.5)
            .OrderBy(x => x.App, StringComparer.OrdinalIgnoreCase)
            .ToList();
        sb.AppendLine($"  Signal trust learned from your reactions (1.00 = neutral; drifts back over ~2 months): {string.Join(" · ", BoundsByKey.Keys.Select(k => $"{k} ×{GetFeedbackMultiplier(k, DateTimeOffset.UtcNow):0.00}"))}");
        var mediaPatience = GetMediaPatienceMinutes(DateTimeOffset.UtcNow);
        if (mediaPatience >= 1.0)
        {
            sb.AppendLine($"  Media left playing: waiting +{mediaPatience:0}m longer than usual (you objected to such sleeps; fades over ~a month)");
        }
        var nowForApps = DateTimeOffset.UtcNow;
        var appHabits = _state.AppHabits
            .Select(kv => (App: kv.Key, Rec: kv.Value, N: kv.Value.AwayCounts?.Sum() ?? 0.0, Patience: GetAppPatienceMinutes(kv.Key, nowForApps), Display: GetAppDisplayPatienceMinutes(kv.Key, nowForApps)))
            .Where(x => x.N >= 3.0 || x.Patience >= 1.0 || x.Display >= 1.0)
            .OrderByDescending(x => x.N)
            .Take(10)
            .ToList();
        if (appHabits.Count > 0)
        {
            sb.AppendLine("  Breaks by app in front when you left (half back within / most back within · extra sleep / display patience earned):");
            foreach (var (app, rec, n, patience, display) in appHabits)
            {
                var stats = n >= 3.0
                    ? $"~{Quantile(rec.AwayCounts.Select(c => c / n).ToArray(), 0.5):0}m / ~{Quantile(rec.AwayCounts.Select(c => c / n).ToArray(), 0.8):0}m ({n:0} breaks)"
                    : "few breaks yet";
                sb.AppendLine($"    {app}: {stats}{(patience >= 1.0 ? $" · sleep +{patience:0.#}m" : string.Empty)}{(display >= 1.0 ? $" · display +{display:0.#}m" : string.Empty)}");
            }
        }
        var kinds = _state.LearnedAppKinds.Keys.ToList();
        var games = kinds.Where(IsLearnedGame).ToList();
        var videos = kinds.Where(IsLearnedVideoApp).ToList();
        var hosts = kinds.Where(IsLearnedStreamingHost).ToList();
        var jobs = DescribeRecurringJobs().ToList();
        sb.AppendLine($"  Recurring jobs while you're away: {(jobs.Count == 0 ? "none spotted yet" : string.Join(" · ", jobs))}");
        sb.AppendLine($"  Recognised from how you use them: games {(games.Count == 0 ? "—" : string.Join(", ", games))} · video players {(videos.Count == 0 ? "—" : string.Join(", ", videos))} · streaming hosts {(hosts.Count == 0 ? "—" : string.Join(", ", hosts))}");
        sb.AppendLine("  Apps working while you're away (evidence fades over ~30 days):");
        if (apps.Count == 0)
        {
            sb.AppendLine("    nothing learned yet");
        }
        foreach (var (app, rec, verdict) in apps)
        {
            var label = verdict switch
            {
                AppCareVerdict.Protected => "you care — holds awake",
                AppCareVerdict.Background => "background — ignored while away",
                _ => "undecided"
            };
            sb.AppendLine($"    {app,-24} {label,-32} (came back/cancelled {rec.Care:0.#} · slept fine {rec.Ignore * 2:0.#})");
        }

        if (_state.PendingAway is { } pending)
        {
            sb.AppendLine($"  Current break: started {pending.StartUtc.ToLocalTime():ddd HH:mm} ({DescribeContext(pending.Context)})");
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>Absence distribution over a 6-hour part of the day (the given hour ±3), used for the report.</summary>
    private (double[] Distribution, double Episodes, string Label) AwayDistributionForPart(DayOfWeek day, int centerHour, AwayContext context)
    {
        var nb = AwayBuckets.Count;
        var total = new double[nb];
        var episodes = 0.0;
        for (var h = centerHour - 3; h < centerHour + 3; h += 2)
        {
            var (dist, n, _) = AwayDistribution(day, ((h % 24) + 24) % 24, context);
            for (var i = 0; i < nb; i++) total[i] += dist[i] * n;
            episodes += n;
        }
        if (episodes > 0)
        {
            for (var i = 0; i < nb; i++) total[i] /= episodes;
        }
        return (total, episodes, string.Empty);
    }

    private static string FormatMinutes(double minutes) =>
        minutes >= 120 ? $"{minutes / 60.0:0.#}h" : $"{minutes:0}m";

    private static string FormatHourRanges(List<int> hours)
    {
        var ranges = new List<(int Start, int End)>();
        var start = hours[0];
        var prev = hours[0];
        for (var i = 1; i < hours.Count; i++)
        {
            if (hours[i] == prev + 1)
            {
                prev = hours[i];
            }
            else
            {
                ranges.Add((start, prev + 1));
                start = prev = hours[i];
            }
        }
        ranges.Add((start, prev + 1));
        if (ranges.Count >= 2 && ranges[0].Start == 0 && ranges[^1].End == 24)
        {
            ranges[0] = (ranges[^1].Start, ranges[0].End);
            ranges.RemoveAt(ranges.Count - 1);
        }
        return string.Join(", ", ranges.Select(r => $"{r.Start % 24:00}–{r.End % 24:00}"));
    }

    private static double ShareOfObserved(HourlyUsageProfile routine, double[] minutes, int hour)
    {
        var obs = routine.HourlyObservedMinutes[hour];
        return obs > 0.1 ? Math.Clamp(minutes[hour] / obs, 0.0, 1.0) : 0.0;
    }

    private static double HourActiveRatio(HourlyUsageProfile routine, int hour)
    {
        var obs = routine.HourlyObservedMinutes[hour];
        return obs > 0.1 ? Math.Clamp(routine.HourlyActiveMinutes[hour] / obs, 0.0, 1.0) : 0.0;
    }

    private void EnsureAllSignalsPresent(DateTimeOffset nowUtc)
    {
        foreach (var key in BoundsByKey.Keys)
        {
            EnsureSignal(key, nowUtc);
        }
    }

    private void EnsureSignal(string key, DateTimeOffset nowUtc)
    {
        var bounds = BoundsByKey[key];
        if (_state.Signals.TryGetValue(key, out var existing))
        {
            // Automatically upgrade unlearned factory defaults (e.g. tightened DiskIo NVMe baseline)
            // while preserving any signal that has already accumulated quiet learning samples.
            if (existing.QuietSampleMinutes <= 0.001 && existing.UpperP85 < bounds.DefaultP85)
            {
                existing.MedianP50 = Math.Max(existing.MedianP50, bounds.DefaultP50);
                existing.UpperP85 = bounds.DefaultP85;
                existing.MadSpread = Math.Max(existing.MadSpread, bounds.DefaultMad);
            }
            if (existing.QuietSampleMinutes <= 0.001 && !existing.IsPruned && existing.ConsecutiveNoisyQuietMinutes <= 0.001)
            {
                existing.ReliabilityWeight = Math.Min(existing.ReliabilityWeight, bounds.NominalWeight);
            }
            return;
        }

        _state.Signals[key] = new SignalBaselineRecord
        {
            SignalKey = key,
            MedianP50 = bounds.DefaultP50,
            UpperP85 = bounds.DefaultP85,
            MadSpread = bounds.DefaultMad,
            QuietSampleMinutes = 0,
            ReliabilityWeight = bounds.NominalWeight,
            ConsecutiveNoisyQuietMinutes = 0,
            ConsecutiveCalmQuietMinutes = 0,
            IsPruned = false,
            LastUpdatedUtc = nowUtc
        };
    }

    private static HeuristicBaselineState CreateDefaultState(DateTimeOffset nowUtc)
    {
        var state = new HeuristicBaselineState
        {
            CreatedUtc = nowUtc,
            LastSavedUtc = nowUtc
        };
        foreach (var (key, bounds) in BoundsByKey)
        {
            state.Signals[key] = new SignalBaselineRecord
            {
                SignalKey = key,
                MedianP50 = bounds.DefaultP50,
                UpperP85 = bounds.DefaultP85,
                MadSpread = bounds.DefaultMad,
                QuietSampleMinutes = 0,
                ReliabilityWeight = bounds.NominalWeight,
                LastUpdatedUtc = nowUtc
            };
        }
        return state;
    }
}
