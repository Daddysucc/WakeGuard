using System.Numerics;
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
    public double AttendedWorkP50 { get; set; }
    public double AttendedWorkSampleMinutes { get; set; }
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
    public double? LastReportedQuietFloor { get; set; }
    public DateTimeOffset? LastQuietFloorChangeReportedUtc { get; set; }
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

        SanitizeNonNegative(HourlyActiveMinutes);
        SanitizeNonNegative(HourlyObservedMinutes);
        SanitizeNonNegative(HourlyOfflineSleepMinutes);
        SanitizeNonNegative(HourlyCancelWeight);
        SanitizeNonNegative(HourlyGamingMinutes);
        SanitizeNonNegative(HourlyMediaMinutes);
        SanitizeNonNegative(HourlyRemoteMinutes);
        SanitizeNonNegative(AwayCounts);
        SanitizeNonNegative(LockedAwayCounts);
        SanitizeNonNegative(GameAwayCounts);
        SanitizeNonNegative(MediaAwayCounts);
    }

    internal static void SanitizeNonNegative(double[] arr)
    {
        for (var i = 0; i < arr.Length; i++)
        {
            if (!double.IsFinite(arr[i]) || arr[i] < 0.0)
            {
                arr[i] = 0.0;
            }
        }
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

    private static readonly double[] LogLowerTable = BuildLogLower();
    private static readonly double[] LogUpperTable = BuildLogUpper();
    private static readonly double[] InvLogWidthTable = BuildInvLogWidth();
    private static readonly double[] FullBucketQuadTable = BuildFullBucketQuad();

    private static double[] BuildLogLower()
    {
        var arr = new double[Edges.Length];
        for (var i = 0; i < Edges.Length; i++) arr[i] = Math.Log(Edges[i]);
        return arr;
    }

    private static double[] BuildLogUpper()
    {
        var arr = new double[Edges.Length];
        for (var i = 0; i < Edges.Length; i++) arr[i] = Math.Log(i + 1 < Edges.Length ? Edges[i + 1] : OpenBucketUpper);
        return arr;
    }

    private static double[] BuildInvLogWidth()
    {
        var arr = new double[Edges.Length];
        for (var i = 0; i < Edges.Length; i++) arr[i] = 1.0 / (LogUpperTable[i] - LogLowerTable[i]);
        return arr;
    }

    private static double[] BuildFullBucketQuad()
    {
        var arr = new double[Edges.Length * 4];
        for (var i = 0; i < Edges.Length; i++)
        {
            var lnA = LogLowerTable[i];
            var dLn = (LogUpperTable[i] - lnA) * 0.25;
            for (var q = 0; q < 4; q++)
            {
                arr[i * 4 + q] = Math.Exp(lnA + (q + 0.5) * dLn);
            }
        }
        return arr;
    }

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
    internal static double LogUpper(int i) => LogUpperTable[i];
    internal static double InvLogWidth(int i) => InvLogWidthTable[i];
    internal static double FullBucketQuadPoint(int i, int q) => FullBucketQuadTable[i * 4 + q];

    /// <summary>Share of bucket i lying above <paramref name="t"/>, assuming lengths spread evenly in log-time.</summary>
    public static double FractionAbove(int i, double t)
    {
        var a = Lower(i);
        var b = Upper(i);
        if (t <= a) return 1.0;
        if (t >= b) return 0.0;
        return (LogUpperTable[i] - Math.Log(t)) * InvLogWidthTable[i];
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
    public double ObservedAwayMinutes { get; set; }
    public double MediaAwayMinutes { get; set; }
    /// <summary>A call or remote session ran during the absence: the user may have been there without input.</summary>
    public bool HadPresenceHold { get; set; }

    /// <summary>The app in front when you left (normalized), if known.</summary>
    public string? ForegroundApp { get; set; }

    /// <summary>Multi-label activity flags active when the absence began.</summary>
    public ActivityFlags StartedActivities { get; set; } = ActivityFlags.Normal;

    /// <summary>2-state departure transition tag (`MidTask` vs `CleanExit`).</summary>
    public DepartureTransitionKind DepartureTransition { get; set; } = DepartureTransitionKind.MidTask;

    public bool HasDominantMedia =>
        ObservedAwayMinutes > 0.0
            ? (MediaAwayMinutes / ObservedAwayMinutes >= 0.50 || MediaAwayMinutes >= 15.0)
            : HadMedia;

    public AwayContext Context => StartedInGame
        ? AwayContext.GameOpen
        : HasDominantMedia
            ? AwayContext.Media
            : WasLocked ? AwayContext.Locked : AwayContext.Normal;
}

/// <summary>Tracks per-process presence across hours and burst durations to separate always-resident daemons from true batch jobs.</summary>
public sealed class BackgroundProcessDutyRecord
{
    public int ObservedHoursMask { get; set; }
    public double QuietPresenceMinutes { get; set; }
    public int ShortBurstCount { get; set; }
    public int SustainedBatchCount { get; set; }
    public double AwayOnlyCpuMinutes { get; set; }
    public double AttendedCpuMinutes { get; set; }
    public double? LastReportedQuietFloor { get; set; }
    public DateTimeOffset? LastQuietFloorChangeReportedUtc { get; set; }
    public DateTimeOffset LastUpdatedUtc { get; set; }
}

/// <summary>Scope of a Windows power request in the Bayesian wakelock model.</summary>
public enum WakelockRequestScope
{
    SystemSleep = 0,
    DisplayOnly = 1
}

/// <summary>Log-spaced silent-gap duration buckets (minutes) learned per wakelock caller.</summary>
public static class WakelockGapBuckets
{
    public static readonly double[] Edges =
        [0.5, 1.0, 2.0, 3.0, 5.0, 8.0, 12.0, 18.0, 27.0, 40.0, 60.0, 90.0, 140.0, 240.0];

    private const double OpenBucketUpper = 480.0;

    private static readonly double[] LogLowerTable = BuildLogLower();
    private static readonly double[] LogUpperTable = BuildLogUpper();
    private static readonly double[] InvLogWidthTable = BuildInvLogWidth();

    private static double[] BuildLogLower()
    {
        var arr = new double[Edges.Length];
        for (var i = 0; i < Edges.Length; i++) arr[i] = Math.Log(Edges[i]);
        return arr;
    }

    private static double[] BuildLogUpper()
    {
        var arr = new double[Edges.Length];
        for (var i = 0; i < Edges.Length; i++) arr[i] = Math.Log(i + 1 < Edges.Length ? Edges[i + 1] : OpenBucketUpper);
        return arr;
    }

    private static double[] BuildInvLogWidth()
    {
        var arr = new double[Edges.Length];
        for (var i = 0; i < Edges.Length; i++) arr[i] = 1.0 / (LogUpperTable[i] - LogLowerTable[i]);
        return arr;
    }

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

    public static double FractionAbove(int i, double t)
    {
        var a = Lower(i);
        var b = Upper(i);
        if (t <= a) return 1.0;
        if (t >= b) return 0.0;
        return (LogUpperTable[i] - Math.Log(t)) * InvLogWidthTable[i];
    }
}

/// <summary>Persisted Beta posterior + silent-gap survival counts for a single (caller_class, caller_id, scope) tuple.</summary>
public sealed class WakelockPosteriorRecord
{
    public const double PriorAlpha = 1.5;
    public const double PriorBeta = 1.5;

    public string CallerKey { get; set; } = string.Empty;
    public string CallerName { get; set; } = string.Empty;
    public CallerType CallerClass { get; set; } = CallerType.Process;
    public WakelockRequestScope Scope { get; set; } = WakelockRequestScope.SystemSleep;
    public double Alpha { get; set; } = PriorAlpha;
    public double Beta { get; set; } = PriorBeta;
    public double[] SilentGapCounts { get; set; } = new double[WakelockGapBuckets.Count];
    public int UncorroboratedOverrideCount { get; set; }
    public int RegretCount { get; set; }
    public bool AutoIgnoreSuppressedByUndo { get; set; }
    public bool AutoIgnoreAdjustmentEmitted { get; set; }
    public bool LegacyHistorySeeded { get; set; }
    public DateTimeOffset? LastUserRevertUtc { get; set; }
    public DateTimeOffset? LastStuckVerdictUtc { get; set; }
    public double? LastReportedQuietFloor { get; set; }
    public DateTimeOffset? LastQuietFloorChangeReportedUtc { get; set; }
    public DateTimeOffset LastUpdatedUtc { get; set; }

    /// <summary>Optional pre-undo snapshot so restoring from "Locked &amp; Ignored" truly reverses an Undo/Ignore.</summary>
    public UndoRestoreSnapshot? RestoreSnapshot { get; set; }
}

/// <summary>Continuous Bayesian evaluation result for an uncorroborated wakelock.</summary>
public readonly record struct WakelockScoreEvaluation(
    double Score,
    double PTrust,
    double Survival,
    double EstimatedRemainingMinutesToThreshold,
    bool IsAutoIgnoredAtZero,
    double EffectiveHorizonMinutes);

/// <summary>Unified posterior absence distribution paired with Expected-Regret stopping targets.</summary>
public sealed record UnifiedAwayPosterior(
    double[] Distribution,
    double SleepTargetMinutes,
    double DisplayTargetMinutes,
    double SleepLambda,
    double Confidence,
    double LocalTimeEpisodes,
    double EffectiveAppWeight,
    double AmbientAppDiscount,
    double DepartureMultiplier,
    string ContextLabel,
    string Summary,
    string PlainEnglishSummary = "");

/// <summary>When an app started working while you were away (recent starts only), to spot jobs that recur.</summary>
public sealed class RecurringJobRecord
{
    public List<DateTimeOffset> StartsUtc { get; set; } = [];
}

/// <summary>A job expected to start soon: which app, how it recurs, and when.</summary>
public sealed record RecurringJob(string App, string Pattern, DateTimeOffset ExpectedUtc, int Occurrences);

/// <summary>What an app has been seen doing, to recognise games, video players, streaming hosts and creative apps no list knows.</summary>
public sealed class LearnedAppKindRecord
{
    public double GameMinutes { get; set; }
    public int GameDays { get; set; }
    public int LastGameDay { get; set; }
    public double VideoMinutes { get; set; }
    public double StreamMinutes { get; set; }
    public int StreamOccasions { get; set; }
    public DateTimeOffset LastStreamUtc { get; set; }
    public double CreativeMinutes { get; set; }
    public ActivityFlags SuppressedKinds { get; set; } = ActivityFlags.Normal;
    public DateTimeOffset LastSeenUtc { get; set; }

    /// <summary>Optional pre-undo snapshots keyed by single <see cref="ActivityFlags"/> name for true reversible Restore.</summary>
    public Dictionary<string, UndoRestoreSnapshot>? RestoreSnapshots { get; set; }
}

/// <summary>Factorized 1D break-length counts for one single <see cref="ActivityFlags"/> label or <see cref="DepartureTransitionKind"/>.</summary>
public sealed class ActivityAwayRecord
{
    public double[] AwayCounts { get; set; } = new double[AwayBuckets.Count];
    public DateTimeOffset LastUpdatedUtc { get; set; }

    /// <summary>Extra minutes before displays turn off for this activity, earned from quick-wakes.</summary>
    public double DisplayPatienceMinutes { get; set; }
    public DateTimeOffset DisplayPatienceUpdatedUtc { get; set; }
}

/// <summary>How long an absence will probably go on: chance of lasting the asked-for extra time, and median time left.</summary>
public sealed record StayAwayEstimate(double Probability, double MedianRemainingMinutes, double Confidence, string ContextLabel);

public sealed record RecordedAway(
    DateTimeOffset StartUtc,
    TimeSpan Duration,
    AwayContext Context,
    string? App = null,
    bool IsRightCensored = false,
    ActivityFlags Activities = ActivityFlags.Normal,
    DepartureTransitionKind DepartureTransition = DepartureTransitionKind.MidTask);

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
    public double? LastReportedQuietFloor { get; set; }
    public DateTimeOffset? LastQuietFloorChangeReportedUtc { get; set; }
    public DateTimeOffset LastUpdatedUtc { get; set; }
}

/// <summary>What one of your reactions taught Heuristic.</summary>
public enum LearnedAdjustmentKind
{
    SignalTrust,
    AppCare,
    AppSleepPatience,
    AppDisplayPatience,
    MediaPatience,
    HibernateCaution,
    AppActivity,
    ActivityDisplayPatience,
    WakelockAutoIgnore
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

    /// <summary>For <see cref="LearnedAdjustmentKind.AppActivity"/>: the behavioral recognition snapshot before, or null if there was none.</summary>
    public LearnedAppKindRecord? BeforeAppKind { get; set; }

    /// <summary>For <see cref="LearnedAdjustmentKind.AppActivity"/>: the exact activity kind recognized (e.g. Gaming, WatchingVideo, Remote, Creating).</summary>
    public ActivityFlags AppActivityKind { get; set; } = ActivityFlags.Normal;

    /// <summary>For <see cref="LearnedAdjustmentKind.WakelockAutoIgnore"/>: posterior snapshot prior to auto-ignoring.</summary>
    public WakelockPosteriorRecord? BeforeWakelockPosterior { get; set; }

    /// <summary>For <see cref="LearnedAdjustmentKind.WakelockAutoIgnore"/>: canonical caller key for reverting active OS mitigations on Undo.</summary>
    public string? WakelockCanonicalKey { get; set; }
}

/// <summary>A learned wait before sleep for an absence, from how long absences like it usually last.</summary>
public sealed record LearnedAwayTarget(
    double TargetMinutes,
    double Confidence,
    double ExpectedEpisodes,
    double ReturnWithinTargetPercent,
    string ContextLabel,
    string Summary,
    double LocalEpisodes = 0);

/// <summary>Blended absence distribution paired with true local observation counts (for Empirical Bayes shrinkage without pooled-count leakage).</summary>
public readonly record struct AwayDistributionSnapshot(
    double[] Distribution,
    double LocalEpisodes,
    double DayOfWeekLocalEpisodes,
    double EffectiveEpisodes,
    string Label);

public enum BaselinePowerContext
{
    Ac = 0,
    Battery = 1
}

public enum PhysicalDisplayContext
{
    ExternalMonitorConnected = 0,
    InternalPanelOnly = 1
}

public sealed class DailyOutcomeBucket
{
    public string DayKey { get; set; } = string.Empty;
    public int Sleeps { get; set; }
    public int PrematureSleeps { get; set; }
    public double AwakeWhileAwayMinutes { get; set; }
}

public sealed record OutcomeWindowSummary(
    int Days,
    int Sleeps,
    int PrematureSleeps,
    double AwakeWhileAwayMinutes);

public sealed record LearningConfidenceInfo(
    bool IsStillLearning,
    int LocalBreakCount,
    int TargetBreakCount,
    string Label,
    string Detail,
    int TotalLearnedBreakCount = 0,
    int BaselineMaturityPercent = 0,
    string PlainEnglishLabel = "",
    string PlainEnglishDetail = "");

/// <summary>Persisted pre-undo snapshot allowing "Restore" in Locked &amp; Ignored to truly reverse an Undo/Ignore.</summary>
public sealed class UndoRestoreSnapshot
{
    public LearnedAdjustmentKind Kind { get; set; }
    public string Subject { get; set; } = string.Empty;
    public DateTimeOffset CapturedAtUtc { get; set; }
    public double AfterValue { get; set; }
    public DateTimeOffset AfterUpdatedUtc { get; set; }
    public AppCareRecord? AfterAppCare { get; set; }
    public LearnedAppKindRecord? AfterAppKind { get; set; }
    public ActivityFlags AppActivityKind { get; set; } = ActivityFlags.Normal;
    public WakelockPosteriorRecord? AfterWakelockPosterior { get; set; }
    public List<LearnedAdjustment> RemovedAdjustments { get; set; } = [];
    public List<LearningChangeEvent> RemovedLearningChanges { get; set; } = [];
}

/// <summary>Persisted record of an adjustment the user explicitly undid (shown in "Locked &amp; Ignored" until restored).</summary>
public sealed class UndoneAdjustmentRecord
{
    public string Key { get; set; } = string.Empty;
    public LearnedAdjustmentKind Kind { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string PlainSummary { get; set; } = string.Empty;
    public DateTimeOffset UndoneAtUtc { get; set; }

    /// <summary>Optional pre-undo snapshot so restoring returns the item to Recent and restores decayed learned state.</summary>
    public UndoRestoreSnapshot? RestoreSnapshot { get; set; }
}

public sealed class HeuristicBaselineState
{
    public const int CurrentSchemaVersion = 3;

    /// <summary>Learned-profile JSON schema version (v1 = legacy SQLite, v2 = per-SID + hardware hash + archetype, v3 = unified regret + Bayesian wakelocks + sanitized profile).</summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>Lightweight hash of CPU, GPU, standby mode (S0ix/S3), and battery presence for hardware-swap maturity softening.</summary>
    public string? HardwareCapabilityHash { get; set; }

    /// <summary>Effective machine archetype used to seed starting priors.</summary>
    public MachineArchetype Archetype { get; set; } = MachineArchetype.Auto;

    public Dictionary<string, SignalBaselineRecord> Signals { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Quiet/work signal baselines observed while on battery power (external monitor / docked).</summary>
    public Dictionary<string, SignalBaselineRecord> BatterySignals { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Context-conditioned signal baselines (e.g. Ac:Internal:, Battery:Internal:) separating internal-panel mobile usage from docked workstations.</summary>
    public Dictionary<string, SignalBaselineRecord> ContextSignals { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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

    /// <summary>Per-process duty-cycle profiles distinguishing always-resident tray/OS daemons from true batch jobs.</summary>
    public Dictionary<string, BackgroundProcessDutyRecord> ProcessDutyProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Bayesian trust and silent-gap survival posteriors keyed by <c>CLASS:callerKey:Scope</c>.</summary>
    public Dictionary<string, WakelockPosteriorRecord> WakelockPosteriors { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Daypart-isolated adaptive lambda offsets (0=00-05, 1=06-11, 2=12-17, 3=18-23) so overnight sleeps never drift daytime sensitivity.</summary>
    public double[] AdaptiveLambdaOffsetByDaypart { get; set; } = new double[4];

    public DateTimeOffset LastLambdaUpdatedUtc { get; set; }

    /// <summary>Apps recognised from behaviour as games, video players, remote streaming hosts, or creative apps.</summary>
    public Dictionary<string, LearnedAppKindRecord> LearnedAppKinds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per app in front when you left: break lengths and earned patience.</summary>
    public Dictionary<string, AppHabitRecord> AppHabits { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Factorized 1D break-length habits keyed by single <see cref="ActivityFlags"/> name (zero combinatorial pairs).</summary>
    public Dictionary<string, ActivityAwayRecord> ActivityAwayHabits { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>2-state break-length habits keyed by <see cref="DepartureTransitionKind"/> name (<c>CleanExit</c> vs <c>MidTask</c>).</summary>
    public Dictionary<string, ActivityAwayRecord> DepartureTransitionAwayHabits { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Recent lessons from your reactions, oldest first (capped), each undoable.</summary>
    public List<LearnedAdjustment> LearnedAdjustments { get; set; } = [];

    /// <summary>Bounded rolling feed of plain-English habit and baseline updates, oldest first.</summary>
    public List<LearningChangeEvent> RecentLearningChanges { get; set; } = [];

    /// <summary>Active undone adjustments tracked so users can inspect and restore them from "Locked &amp; Ignored".</summary>
    public List<UndoneAdjustmentRecord> UndoneAdjustments { get; set; } = [];

    /// <summary>Compact rolling 7-day outcome buckets for passive UI observability (PrematureSleeps vs AwakeWhileAwayMinutes).</summary>
    public List<DailyOutcomeBucket> RecentDailyOutcomes { get; set; } = [];
    public const double RecentDayOfWeekMemoryDays = 14.0;

    /// <summary>Last observed OS base UTC offset in minutes, used for silent timezone-shift routine guarding.</summary>
    public int? LastObservedBaseUtcOffsetMinutes { get; set; }

    /// <summary>When set in the future, routine-hour updates are paused and evaluation falls back to a day/hour-agnostic prior.</summary>
    public DateTimeOffset? TimezoneShiftGuardUntilUtc { get; set; }

    /// <summary>Routine-day key (yyyyMMdd using <see cref="HeuristicBaselineTracker.DayStartsAtHour"/>) for daily footprint drift checks.</summary>
    public int? CurrentRoutineDateKey { get; set; }

    /// <summary>Minutes observed per hour during the current routine day.</summary>
    public double[] TodayObservedMinutes { get; set; } = new double[24];

    /// <summary>Minutes user was active per hour during the current routine day.</summary>
    public double[] TodayActiveMinutes { get; set; } = new double[24];

    /// <summary>Whether today's active-hour footprint diverged strongly from the learned routine norm.</summary>
    public bool IsOffRoutineToday { get; set; }

    /// <summary>Consecutive off-routine days observed; once >= 2 consecutive days match, guard lifts so new schedules stabilize cleanly.</summary>
    public int ConsecutiveOffRoutineDays { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal bool IsNormalized { get; set; }

    public void EnsureRoutinesNormalized(bool force = false)
    {
        if (!force && IsNormalized)
        {
            return;
        }

        Routine ??= new HourlyUsageProfile();
        Routine.EnsureNormalized();
        WeekdayRoutine ??= new HourlyUsageProfile();
        WeekdayRoutine.EnsureNormalized();
        WeekendRoutine ??= new HourlyUsageProfile();
        WeekendRoutine.EnsureNormalized();
        AppHabits = EnsureIgnoreCaseDictionary(AppHabits);
        foreach (var rec in AppHabits.Values)
        {
            if (rec is null) continue;
            if (rec.AwayCounts is null || rec.AwayCounts.Length != AwayBuckets.Count)
            {
                rec.AwayCounts = new double[AwayBuckets.Count];
            }
            HourlyUsageProfile.SanitizeNonNegative(rec.AwayCounts);
            if (!double.IsFinite(rec.PatienceMinutes) || rec.PatienceMinutes < 0) rec.PatienceMinutes = 0.0;
            if (!double.IsFinite(rec.DisplayPatienceMinutes) || rec.DisplayPatienceMinutes < 0) rec.DisplayPatienceMinutes = 0.0;
        }
        Signals = EnsureIgnoreCaseDictionary(Signals);
        BatterySignals = EnsureIgnoreCaseDictionary(BatterySignals);
        ContextSignals = EnsureIgnoreCaseDictionary(ContextSignals);
        SanitizeSignalDictionary(Signals);
        SanitizeSignalDictionary(BatterySignals);
        SanitizeSignalDictionary(ContextSignals);
        FoldLegacyInternalContextSignals();
        AppCare = EnsureIgnoreCaseDictionary(AppCare);
        foreach (var care in AppCare.Values)
        {
            if (care is null) continue;
            if (!double.IsFinite(care.Care) || care.Care < 0) care.Care = 0.0;
            if (!double.IsFinite(care.Ignore) || care.Ignore < 0) care.Ignore = 0.0;
            if (care.Contradictions < 0) care.Contradictions = 0;
        }
        LearnedAppKinds = EnsureIgnoreCaseDictionary(LearnedAppKinds);
        foreach (var kind in LearnedAppKinds.Values)
        {
            if (kind is null) continue;
            if (!double.IsFinite(kind.GameMinutes) || kind.GameMinutes < 0) kind.GameMinutes = 0.0;
            if (!double.IsFinite(kind.VideoMinutes) || kind.VideoMinutes < 0) kind.VideoMinutes = 0.0;
            if (!double.IsFinite(kind.StreamMinutes) || kind.StreamMinutes < 0) kind.StreamMinutes = 0.0;
            if (!double.IsFinite(kind.CreativeMinutes) || kind.CreativeMinutes < 0) kind.CreativeMinutes = 0.0;
            if (kind.GameDays < 0) kind.GameDays = 0;
            if (kind.StreamOccasions < 0) kind.StreamOccasions = 0;
        }
        ActivityAwayHabits = EnsureIgnoreCaseDictionary(ActivityAwayHabits);
        foreach (var rec in ActivityAwayHabits.Values)
        {
            if (rec is null) continue;
            if (rec.AwayCounts is null || rec.AwayCounts.Length != AwayBuckets.Count)
            {
                rec.AwayCounts = new double[AwayBuckets.Count];
            }
            HourlyUsageProfile.SanitizeNonNegative(rec.AwayCounts);
            if (!double.IsFinite(rec.DisplayPatienceMinutes) || rec.DisplayPatienceMinutes < 0) rec.DisplayPatienceMinutes = 0.0;
        }
        DepartureTransitionAwayHabits = EnsureIgnoreCaseDictionary(DepartureTransitionAwayHabits);
        foreach (var rec in DepartureTransitionAwayHabits.Values)
        {
            if (rec is null) continue;
            if (rec.AwayCounts is null || rec.AwayCounts.Length != AwayBuckets.Count)
            {
                rec.AwayCounts = new double[AwayBuckets.Count];
            }
            HourlyUsageProfile.SanitizeNonNegative(rec.AwayCounts);
            if (!double.IsFinite(rec.DisplayPatienceMinutes) || rec.DisplayPatienceMinutes < 0) rec.DisplayPatienceMinutes = 0.0;
        }
        RecurringJobs = EnsureIgnoreCaseDictionary(RecurringJobs);
        foreach (var rec in RecurringJobs.Values)
        {
            rec.StartsUtc ??= [];
        }
        ProcessDutyProfiles = EnsureIgnoreCaseDictionary(ProcessDutyProfiles);
        foreach (var duty in ProcessDutyProfiles.Values)
        {
            if (duty is null) continue;
            if (!double.IsFinite(duty.QuietPresenceMinutes) || duty.QuietPresenceMinutes < 0) duty.QuietPresenceMinutes = 0.0;
            if (!double.IsFinite(duty.AwayOnlyCpuMinutes) || duty.AwayOnlyCpuMinutes < 0) duty.AwayOnlyCpuMinutes = 0.0;
            if (!double.IsFinite(duty.AttendedCpuMinutes) || duty.AttendedCpuMinutes < 0) duty.AttendedCpuMinutes = 0.0;
            if (duty.LastReportedQuietFloor is { } lq && (!double.IsFinite(lq) || lq < 0)) duty.LastReportedQuietFloor = null;
        }
        if (!double.IsFinite(HibernateCaution) || HibernateCaution < 0) HibernateCaution = 0.0;
        if (!double.IsFinite(MediaPatienceMinutes) || MediaPatienceMinutes < 0) MediaPatienceMinutes = 0.0;
        if (PendingAway is not null)
        {
            if (PendingAway.StartUtc == default)
            {
                PendingAway = null;
            }
            else
            {
                const ActivityFlags validFlags = ActivityFlags.Gaming | ActivityFlags.WatchingVideo | ActivityFlags.ListeningAudio
                    | ActivityFlags.Creating | ActivityFlags.Call | ActivityFlags.Remote | ActivityFlags.Locked;
                PendingAway.StartedActivities &= validFlags;
                if (!double.IsFinite(PendingAway.ObservedAwayMinutes) || PendingAway.ObservedAwayMinutes < 0) PendingAway.ObservedAwayMinutes = 0.0;
                if (!double.IsFinite(PendingAway.MediaAwayMinutes) || PendingAway.MediaAwayMinutes < 0) PendingAway.MediaAwayMinutes = 0.0;
            }
        }
        WakelockPosteriors = EnsureIgnoreCaseDictionary(WakelockPosteriors);
        foreach (var wp in WakelockPosteriors.Values)
        {
            if (wp.SilentGapCounts is null || wp.SilentGapCounts.Length != WakelockGapBuckets.Count)
            {
                wp.SilentGapCounts = new double[WakelockGapBuckets.Count];
            }
            for (var i = 0; i < wp.SilentGapCounts.Length; i++)
            {
                if (!double.IsFinite(wp.SilentGapCounts[i]) || wp.SilentGapCounts[i] < 0)
                    wp.SilentGapCounts[i] = 0;
            }
            if (!double.IsFinite(wp.Alpha) || wp.Alpha <= 0) wp.Alpha = WakelockPosteriorRecord.PriorAlpha;
            if (!double.IsFinite(wp.Beta) || wp.Beta <= 0) wp.Beta = WakelockPosteriorRecord.PriorBeta;
        }
        if (AdaptiveLambdaOffsetByDaypart is null || AdaptiveLambdaOffsetByDaypart.Length != 4)
        {
            var arr = new double[4];
            if (AdaptiveLambdaOffsetByDaypart is not null)
                Array.Copy(AdaptiveLambdaOffsetByDaypart, arr, Math.Min(AdaptiveLambdaOffsetByDaypart.Length, 4));
            AdaptiveLambdaOffsetByDaypart = arr;
        }
        for (var i = 0; i < 4; i++)
        {
            if (!double.IsFinite(AdaptiveLambdaOffsetByDaypart[i])) AdaptiveLambdaOffsetByDaypart[i] = 0.0;
            AdaptiveLambdaOffsetByDaypart[i] = Math.Clamp(AdaptiveLambdaOffsetByDaypart[i], -0.10, 0.04);
        }
        LearnedAdjustments ??= [];
        LearnedAdjustments.RemoveAll(a => a is null);
        foreach (var adj in LearnedAdjustments)
        {
            if (!double.IsFinite(adj.BeforeValue) || adj.BeforeValue < 0) adj.BeforeValue = 0.0;
            if (adj.BeforeWakelockPosterior is { } bwp)
            {
                if (!double.IsFinite(bwp.Alpha) || bwp.Alpha <= 0) bwp.Alpha = WakelockPosteriorRecord.PriorAlpha;
                if (!double.IsFinite(bwp.Beta) || bwp.Beta <= 0) bwp.Beta = WakelockPosteriorRecord.PriorBeta;
                if (bwp.SilentGapCounts is not null) HourlyUsageProfile.SanitizeNonNegative(bwp.SilentGapCounts);
            }
        }
        HeuristicBaselineTracker.SortAndTrimLearnedAdjustments(LearnedAdjustments);
        UndoneAdjustments ??= [];
        UndoneAdjustments.RemoveAll(u => u is null || string.IsNullOrWhiteSpace(u.Key));
        foreach (var u in UndoneAdjustments)
        {
            SanitizeUndoRestoreSnapshot(u.RestoreSnapshot);
        }
        foreach (var wp in WakelockPosteriors.Values)
        {
            if (wp is not null)
            {
                SanitizeUndoRestoreSnapshot(wp.RestoreSnapshot);
            }
        }
        foreach (var ak in LearnedAppKinds.Values)
        {
            if (ak?.RestoreSnapshots is { Count: > 0 } rawSnaps)
            {
                var normalized = EnsureIgnoreCaseDictionary(rawSnaps);
                foreach (var snap in normalized.Values)
                {
                    SanitizeUndoRestoreSnapshot(snap);
                }
                ak.RestoreSnapshots = normalized.Count > 0 ? normalized : null;
            }
            else if (ak is not null)
            {
                ak.RestoreSnapshots = null;
            }
        }
        RecentLearningChanges ??= [];
        RecentLearningChanges.RemoveAll(e => e is null || string.IsNullOrWhiteSpace(e.Title));
        if (RecentLearningChanges.Count == 0 && LearnedAdjustments.Count > 0)
        {
            foreach (var adj in LearnedAdjustments)
            {
                RecentLearningChanges.Add(HeuristicBaselineTracker.BuildLearningChangeEvent(adj));
            }
        }
        HeuristicBaselineTracker.SortAndTrimRecentLearningChanges(RecentLearningChanges);
        RecentDailyOutcomes ??= [];
        RecentDailyOutcomes.RemoveAll(b => b is null || string.IsNullOrWhiteSpace(b.DayKey));
        foreach (var outcome in RecentDailyOutcomes)
        {
            if (outcome.Sleeps < 0) outcome.Sleeps = 0;
            if (outcome.PrematureSleeps < 0) outcome.PrematureSleeps = 0;
            if (!double.IsFinite(outcome.AwakeWhileAwayMinutes) || outcome.AwakeWhileAwayMinutes < 0)
            {
                outcome.AwakeWhileAwayMinutes = 0.0;
            }
        }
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
        AwayCalibration = EnsureIgnoreCaseDictionary(AwayCalibration);
        foreach (var list in AwayCalibration.Values)
        {
            list?.RemoveAll(v => !double.IsFinite(v));
        }
        AwayRelearned = EnsureIgnoreCaseDictionary(AwayRelearned);
        if (TodayObservedMinutes is null || TodayObservedMinutes.Length != 24)
        {
            var arr = new double[24];
            if (TodayObservedMinutes is not null) Array.Copy(TodayObservedMinutes, arr, Math.Min(TodayObservedMinutes.Length, 24));
            TodayObservedMinutes = arr;
        }
        HourlyUsageProfile.SanitizeNonNegative(TodayObservedMinutes);
        if (TodayActiveMinutes is null || TodayActiveMinutes.Length != 24)
        {
            var arr = new double[24];
            if (TodayActiveMinutes is not null) Array.Copy(TodayActiveMinutes, arr, Math.Min(TodayActiveMinutes.Length, 24));
            TodayActiveMinutes = arr;
        }
        HourlyUsageProfile.SanitizeNonNegative(TodayActiveMinutes);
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
        IsNormalized = true;
    }

    private static void SanitizeUndoRestoreSnapshot(UndoRestoreSnapshot? snap)
    {
        if (snap is null) return;
        if (!double.IsFinite(snap.AfterValue) || snap.AfterValue < 0) snap.AfterValue = 0.0;
        if (snap.AfterWakelockPosterior is { } awp)
        {
            if (!double.IsFinite(awp.Alpha) || awp.Alpha <= 0) awp.Alpha = WakelockPosteriorRecord.PriorAlpha;
            if (!double.IsFinite(awp.Beta) || awp.Beta <= 0) awp.Beta = WakelockPosteriorRecord.PriorBeta;
            if (awp.SilentGapCounts is not null) HourlyUsageProfile.SanitizeNonNegative(awp.SilentGapCounts);
            awp.RestoreSnapshot = null;
        }
        if (snap.AfterAppKind is { } aak)
        {
            aak.RestoreSnapshots = null;
        }
        snap.RemovedAdjustments ??= [];
        snap.RemovedAdjustments.RemoveAll(a => a is null);
        foreach (var adj in snap.RemovedAdjustments)
        {
            if (!double.IsFinite(adj.BeforeValue) || adj.BeforeValue < 0) adj.BeforeValue = 0.0;
            if (adj.BeforeWakelockPosterior is { } bwp)
            {
                if (!double.IsFinite(bwp.Alpha) || bwp.Alpha <= 0) bwp.Alpha = WakelockPosteriorRecord.PriorAlpha;
                if (!double.IsFinite(bwp.Beta) || bwp.Beta <= 0) bwp.Beta = WakelockPosteriorRecord.PriorBeta;
                if (bwp.SilentGapCounts is not null) HourlyUsageProfile.SanitizeNonNegative(bwp.SilentGapCounts);
                bwp.RestoreSnapshot = null;
            }
            if (adj.BeforeAppKind is { } bak)
            {
                bak.RestoreSnapshots = null;
            }
        }
        snap.RemovedLearningChanges ??= [];
        snap.RemovedLearningChanges.RemoveAll(e => e is null || string.IsNullOrWhiteSpace(e.Title));
    }

    private void FoldLegacyInternalContextSignals()
    {
        if (ContextSignals.Count == 0)
        {
            return;
        }

        foreach (var (ctxKey, ctxRec) in ContextSignals)
        {
            if (ctxRec is null || !double.IsFinite(ctxRec.QuietSampleMinutes) || ctxRec.QuietSampleMinutes <= 0.001)
            {
                continue;
            }

            Dictionary<string, SignalBaselineRecord>? target = null;
            string? signalKey = null;
            if (ctxKey.StartsWith("Ac:Internal:", StringComparison.OrdinalIgnoreCase))
            {
                target = Signals;
                signalKey = ctxKey["Ac:Internal:".Length..];
            }
            else if (ctxKey.StartsWith("Battery:Internal:", StringComparison.OrdinalIgnoreCase))
            {
                target = BatterySignals;
                signalKey = ctxKey["Battery:Internal:".Length..];
            }

            if (target is null || string.IsNullOrWhiteSpace(signalKey))
            {
                continue;
            }

            if (!target.TryGetValue(signalKey, out var existing)
                || existing is null
                || existing.QuietSampleMinutes < ctxRec.QuietSampleMinutes)
            {
                target[signalKey] = new SignalBaselineRecord
                {
                    SignalKey = string.IsNullOrWhiteSpace(ctxRec.SignalKey) ? signalKey : ctxRec.SignalKey,
                    MedianP50 = ctxRec.MedianP50,
                    UpperP85 = ctxRec.UpperP85,
                    MadSpread = ctxRec.MadSpread,
                    QuietSampleMinutes = ctxRec.QuietSampleMinutes,
                    WorkP50 = ctxRec.WorkP50,
                    WorkP85 = ctxRec.WorkP85,
                    WorkSampleMinutes = ctxRec.WorkSampleMinutes,
                    AttendedWorkP50 = ctxRec.AttendedWorkP50,
                    AttendedWorkSampleMinutes = ctxRec.AttendedWorkSampleMinutes,
                    ReliabilityWeight = ctxRec.ReliabilityWeight,
                    FeedbackMultiplier = ctxRec.FeedbackMultiplier,
                    LastFeedbackUtc = ctxRec.LastFeedbackUtc,
                    ConsecutiveNoisyQuietMinutes = ctxRec.ConsecutiveNoisyQuietMinutes,
                    ConsecutiveCalmQuietMinutes = ctxRec.ConsecutiveCalmQuietMinutes,
                    IsPruned = ctxRec.IsPruned,
                    PrunedNoiseReference = ctxRec.PrunedNoiseReference,
                    LastUpdatedUtc = ctxRec.LastUpdatedUtc
                };
            }
        }
    }

    private static void SanitizeSignalDictionary(Dictionary<string, SignalBaselineRecord> dict)
    {
        foreach (var rec in dict.Values)
        {
            if (rec is null) continue;
            if (!double.IsFinite(rec.MedianP50) || rec.MedianP50 < 0) rec.MedianP50 = 0;
            if (!double.IsFinite(rec.UpperP85) || rec.UpperP85 < 0) rec.UpperP85 = rec.MedianP50;
            if (!double.IsFinite(rec.MadSpread) || rec.MadSpread < 0) rec.MadSpread = 0;
            if (!double.IsFinite(rec.QuietSampleMinutes) || rec.QuietSampleMinutes < 0) rec.QuietSampleMinutes = 0;
            if (!double.IsFinite(rec.WorkP50) || rec.WorkP50 < 0) rec.WorkP50 = 0;
            if (!double.IsFinite(rec.WorkP85) || rec.WorkP85 < 0) rec.WorkP85 = rec.WorkP50;
            if (!double.IsFinite(rec.WorkSampleMinutes) || rec.WorkSampleMinutes < 0) rec.WorkSampleMinutes = 0;
            if (!double.IsFinite(rec.AttendedWorkP50) || rec.AttendedWorkP50 < 0) rec.AttendedWorkP50 = 0;
            if (!double.IsFinite(rec.AttendedWorkSampleMinutes) || rec.AttendedWorkSampleMinutes < 0) rec.AttendedWorkSampleMinutes = 0;
            if (!double.IsFinite(rec.ReliabilityWeight) || rec.ReliabilityWeight <= 0) rec.ReliabilityWeight = 1.0;
            if (!double.IsFinite(rec.FeedbackMultiplier) || rec.FeedbackMultiplier <= 0) rec.FeedbackMultiplier = 1.0;
            if (!double.IsFinite(rec.ConsecutiveNoisyQuietMinutes) || rec.ConsecutiveNoisyQuietMinutes < 0) rec.ConsecutiveNoisyQuietMinutes = 0;
            if (!double.IsFinite(rec.ConsecutiveCalmQuietMinutes) || rec.ConsecutiveCalmQuietMinutes < 0) rec.ConsecutiveCalmQuietMinutes = 0;
            if (!double.IsFinite(rec.PrunedNoiseReference) || rec.PrunedNoiseReference < 0) rec.PrunedNoiseReference = 0;
        }
    }

    private static Dictionary<string, T> EnsureIgnoreCaseDictionary<T>(Dictionary<string, T>? dict)
    {
        if (dict is null)
        {
            return new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        }

        var hasNullValue = false;
        foreach (var kv in dict)
        {
            if (kv.Value is null)
            {
                hasNullValue = true;
                break;
            }
        }

        if (!hasNullValue && Equals(dict.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            return dict;
        }

        var res = new Dictionary<string, T>(dict.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in dict)
        {
            if (kv.Value is not null)
            {
                res[kv.Key] = kv.Value;
            }
        }
        return res;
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
public sealed partial class HeuristicBaselineTracker
{
    public const string KeyCpu = "Cpu";
    public const string KeyGpu = "Gpu";
    public const string KeyNetworkDown = "NetworkDown";
    public const string KeyNetworkUp = "NetworkUp";
    public const string KeyNetwork = "Network";
    public const string KeyDiskIo = "DiskIo";

    public static bool IsNetworkSignalKey(string? signalKey) =>
        string.Equals(signalKey, KeyNetworkDown, StringComparison.OrdinalIgnoreCase)
        || string.Equals(signalKey, KeyNetworkUp, StringComparison.OrdinalIgnoreCase)
        || string.Equals(signalKey, KeyNetwork, StringComparison.OrdinalIgnoreCase);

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
        double MaxWorkGuidedFloor,
        double MinFloorToEdgeDeadband);

    /// <summary>Hardware-scaled cold-start work prior used for Empirical-Bayes half-saturation before local unattended work samples mature.</summary>
    public static double GetColdStartWorkPrior(string signalKey, int? logicalCores = null)
    {
        var cores = Math.Clamp(logicalCores ?? Environment.ProcessorCount, 2, 64);
        return signalKey switch
        {
            var k when string.Equals(k, KeyCpu, StringComparison.OrdinalIgnoreCase) => Math.Clamp(160.0 / cores, 6.0, 28.0),
            var k when string.Equals(k, KeyGpu, StringComparison.OrdinalIgnoreCase) => 12.0,
            var k when string.Equals(k, KeyDiskIo, StringComparison.OrdinalIgnoreCase) => 3.0,
            var k when string.Equals(k, KeyNetworkDown, StringComparison.OrdinalIgnoreCase) => 300.0,
            var k when string.Equals(k, KeyNetworkUp, StringComparison.OrdinalIgnoreCase) => 150.0,
            var k when string.Equals(k, KeyNetwork, StringComparison.OrdinalIgnoreCase) => 300.0,
            _ => 10.0
        };
    }

    /// <summary>Hardware-scaled minimum MAD variance floor so sparse/low-noise baselines never collapse.</summary>
    public static double GetHardwareScaledMinMad(string signalKey, int? logicalCores = null)
    {
        var cores = Math.Clamp(logicalCores ?? Environment.ProcessorCount, 2, 64);
        return signalKey switch
        {
            var k when string.Equals(k, KeyCpu, StringComparison.OrdinalIgnoreCase) => Math.Max(0.35, 3.2 / cores),
            var k when string.Equals(k, KeyGpu, StringComparison.OrdinalIgnoreCase) => 0.50,
            var k when string.Equals(k, KeyDiskIo, StringComparison.OrdinalIgnoreCase) => 0.15,
            var k when string.Equals(k, KeyNetworkDown, StringComparison.OrdinalIgnoreCase) => 8.0,
            var k when string.Equals(k, KeyNetworkUp, StringComparison.OrdinalIgnoreCase) => 4.0,
            var k when string.Equals(k, KeyNetwork, StringComparison.OrdinalIgnoreCase) => 8.0,
            _ => 0.50
        };
    }

    private static readonly Dictionary<string, SignalBounds> BoundsByKey = new(StringComparer.OrdinalIgnoreCase)
    {
        [KeyCpu] = new(2.0, 6.0, 1.5, 1.0, 0.5, 20.0, 1.5, 28.0, 0.5, 10.0, 100.0, 28.0, 3.0),
        [KeyGpu] = new(2.0, 7.0, 2.0, 1.0, 0.5, 25.0, 1.5, 35.0, 0.5, 12.0, 100.0, 30.0, 3.0),
        [KeyNetworkDown] = new(15.0, 60.0, 15.0, 1.0, 5.0, 500.0, 15.0, 750.0, 3.0, 250.0, 250_000.0, 400.0, 15.0),
        [KeyNetworkUp] = new(5.0, 25.0, 6.0, 1.0, 2.0, 250.0, 8.0, 400.0, 2.0, 150.0, 100_000.0, 250.0, 8.0),
        [KeyNetwork] = new(15.0, 60.0, 15.0, 1.0, 5.0, 500.0, 15.0, 750.0, 3.0, 250.0, 250_000.0, 400.0, 15.0),
        [KeyDiskIo] = new(1.0, 3.5, 1.0, 0.75, 0.2, 15.0, 1.0, 30.0, 0.2, 10.0, 5_000.0, 25.0, 1.0)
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

    /// <summary>
    /// Fixed policy-invariant margin multiplier used strictly during quiet baseline learning and dynamic
    /// noise pruning so switching <see cref="HeuristicSensitivity"/> never alters or prunes learned state.
    /// </summary>
    public const double IntrinsicQuietLearningMargin = 2.5;

    private HeuristicBaselineState _state;

    public HeuristicBaselineTracker(HeuristicBaselineState? initialState = null, DateTimeOffset? nowUtc = null)
    {
        var effectiveNow = nowUtc ?? DateTimeOffset.UtcNow;
        _state = initialState ?? CreateDefaultState(effectiveNow);
        _state.EnsureRoutinesNormalized(force: true);
        _state.Signals.Remove("RamChurn");
        _state.BatterySignals.Remove("RamChurn");
        _state.ContextSignals.Remove("RamChurn");
        EnsureAllSignalsPresent(effectiveNow);
    }

    public HeuristicBaselineState State => _state;

    private Dictionary<string, SignalBaselineRecord> GetSignalStore(
        BaselinePowerContext power,
        PhysicalDisplayContext display,
        string signalKey,
        out string lookupKey)
    {
        _state.EnsureRoutinesNormalized();
        // Topology-invariant 2-way power-source store (AC vs Battery): prevents monitor sleep hotplugs
        // or docking/undocking from switching into an unlearned internal-panel baseline dictionary.
        lookupKey = signalKey;
        return power == BaselinePowerContext.Battery ? _state.BatterySignals : _state.Signals;
    }

    /// <summary>How much a signal's learned quiet floor can be trusted, 0..1, from the quiet time observed so far.</summary>
    public static double LearningConfidence(double quietSampleMinutes) =>
        quietSampleMinutes <= 0 ? 0.0 : 1.0 - Math.Exp(-quietSampleMinutes / ConfidenceTauMinutes);

    public bool IsWarmingUp => GetBaselineMaturityPercent() < 100;

    public bool IsWarmingUpFor(
        IEnumerable<string>? activeSignalKeys,
        BaselinePowerContext power = BaselinePowerContext.Ac,
        PhysicalDisplayContext display = PhysicalDisplayContext.ExternalMonitorConnected) =>
        GetBaselineMaturityPercent(activeSignalKeys, power, display) < 100;

    public int GetBaselineMaturityPercent()
    {
        var netSplitUnused = _state.Signals.TryGetValue(KeyNetwork, out var legacyNet)
            && legacyNet.QuietSampleMinutes > 0.001
            && GetRecord(KeyNetworkDown).QuietSampleMinutes <= 0.001
            && GetRecord(KeyNetworkUp).QuietSampleMinutes <= 0.001;
        return GetBaselineMaturityPercent(netSplitUnused
            ? [KeyCpu, KeyNetwork, KeyDiskIo]
            : [KeyCpu, KeyNetworkDown, KeyNetworkUp, KeyDiskIo]);
    }

    public int GetBaselineMaturityPercent(
        IEnumerable<string>? activeSignalKeys,
        BaselinePowerContext power = BaselinePowerContext.Ac,
        PhysicalDisplayContext display = PhysicalDisplayContext.ExternalMonitorConnected)
    {
        var source = activeSignalKeys ?? DefaultMaturityKeys;
        var seenCount = 0;
        var allConfidenceSum = 0.0;
        var nonPrunedCount = 0;
        var nonPrunedConfidenceSum = 0.0;

        var store = power == BaselinePowerContext.Battery ? _state.BatterySignals : _state.Signals;
        _state.EnsureRoutinesNormalized();

        List<string>? seenKeys = null;
        if (!ReferenceEquals(source, DefaultMaturityKeys))
        {
            seenKeys = new List<string>(8);
        }

        foreach (var k in source)
        {
            if (k is null || !BoundsByKey.ContainsKey(k))
            {
                continue;
            }
            if (seenKeys is not null)
            {
                if (seenKeys.Contains(k, StringComparer.OrdinalIgnoreCase)) continue;
                seenKeys.Add(k);
            }
            seenCount++;

            var rec = store.TryGetValue(k, out var existing) ? existing : GetRecord(k, power, display);
            var conf = LearningConfidence(rec.QuietSampleMinutes);
            allConfidenceSum += conf;
            if (!rec.IsPruned)
            {
                nonPrunedCount++;
                nonPrunedConfidenceSum += conf;
            }
        }

        if (seenCount == 0)
        {
            return 100;
        }

        var confidence = nonPrunedCount > 0 ? nonPrunedConfidenceSum / nonPrunedCount : allConfidenceSum / seenCount;
        return confidence >= 0.95 ? 100 : Math.Clamp((int)Math.Floor(confidence * 100.0), 0, 99);
    }

    private static readonly string[] DefaultMaturityKeys = [KeyCpu, KeyNetworkDown, KeyNetworkUp, KeyDiskIo];

    public void Reset(DateTimeOffset nowUtc)
    {
        var fresh = CreateDefaultState(nowUtc);
        fresh.EnsureRoutinesNormalized(force: true);
        lock (_learnedGate)
        {
            _state = fresh;
            _pendingAdaptationNotes.Clear();
        }
    }

    public void ReplaceState(HeuristicBaselineState newState, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(newState);
        newState.EnsureRoutinesNormalized(force: true);
        newState.Signals.Remove("RamChurn");
        newState.BatterySignals.Remove("RamChurn");
        newState.ContextSignals.Remove("RamChurn");
        lock (_learnedGate)
        {
            _state = newState;
            EnsureAllSignalsPresent(nowUtc);
            _pendingAdaptationNotes.Clear();
        }
    }

    public SignalBaselineRecord GetRecord(
        string signalKey,
        BaselinePowerContext power = BaselinePowerContext.Ac,
        PhysicalDisplayContext display = PhysicalDisplayContext.ExternalMonitorConnected)
    {
        return EnsureSignal(signalKey, DateTimeOffset.UtcNow, power, display);
    }

    public double GetNominalWeight(string signalKey) =>
        BoundsByKey.TryGetValue(signalKey, out var b) ? b.NominalWeight : 1.0;

    /// <summary>Returns the signal's quiet upper edge after enforcing its minimum floor-to-edge deadband.</summary>
    public double GetEffectiveEdge(
        string signalKey,
        BaselinePowerContext power = BaselinePowerContext.Ac,
        PhysicalDisplayContext display = PhysicalDisplayContext.ExternalMonitorConnected)
    {
        var rec = GetRecord(signalKey, power, display);
        return BoundsByKey.TryGetValue(signalKey, out var bounds)
            ? ComputeEffectiveEdge(rec, bounds)
            : rec.UpperP85;
    }

    private static double ComputeEffectiveEdge(SignalBaselineRecord rec, SignalBounds bounds) =>
        Math.Min(bounds.MaxP85, Math.Max(rec.UpperP85, rec.MedianP50 + bounds.MinFloorToEdgeDeadband));

    private static double ComputeEffectiveThreshold(SignalBaselineRecord rec, SignalBounds bounds, double effectiveEdge, double marginMult)
    {
        var quietThreshold = Math.Max(effectiveEdge * marginMult, rec.MedianP50 + rec.MadSpread * marginMult * 1.5);
        if (rec.WorkSampleMinutes < WorkWarmupMinutesTarget || rec.WorkP50 <= quietThreshold * 1.5)
        {
            return quietThreshold;
        }
        var workGuidedRaw = effectiveEdge + 0.18 * (rec.WorkP50 - effectiveEdge);
        var cappedWorkGuided = Math.Min(workGuidedRaw, Math.Min(quietThreshold * 2.5, bounds.MaxWorkGuidedFloor));
        var blendWeight = Math.Clamp((rec.WorkSampleMinutes - WorkWarmupMinutesTarget) / 30.0, 0.0, 1.0);
        return Math.Max(quietThreshold, quietThreshold + blendWeight * Math.Max(0.0, cappedWorkGuided - quietThreshold));
    }

    /// <summary>
    /// Updates rolling quiet floor only during gated quiet samples (below heavy-work ceilings).
    /// Uses <see cref="IntrinsicQuietLearningMargin"/> instead of the active sensitivity profile's
    /// multiplier so changing policy settings never mutates, prunes, or resets learned baselines.
    /// </summary>
    public void ObserveQuietSample(
        string signalKey,
        double rawValue,
        double quietFloorMarginMultiplier,
        double elapsedMinutes,
        bool isCorroboratedByOtherWork,
        DateTimeOffset nowUtc,
        List<string> adaptationEvents,
        BaselinePowerContext power = BaselinePowerContext.Ac,
        PhysicalDisplayContext display = PhysicalDisplayContext.ExternalMonitorConnected)
    {
        if (!BoundsByKey.TryGetValue(signalKey, out var bounds))
        {
            return;
        }

        if (!double.IsFinite(rawValue) || rawValue < 0 || !double.IsFinite(elapsedMinutes) || elapsedMinutes <= 0)
        {
            return;
        }

        var rec = EnsureSignal(signalKey, nowUtc, power, display);

        var dt = Math.Clamp(elapsedMinutes, 0.001, 5.0);
        var nominal = bounds.NominalWeight;

        var effectiveMargin = quietFloorMarginMultiplier > 1.0 ? quietFloorMarginMultiplier : IntrinsicQuietLearningMargin;
        var effectiveEdge = ComputeEffectiveEdge(rec, bounds);
        var effectiveThreshold = ComputeEffectiveThreshold(rec, bounds, effectiveEdge, effectiveMargin);
        var calmCeiling = Math.Max(effectiveEdge * 1.1, effectiveThreshold * 0.72);
        // Early on the floor may still sit below this PC's true idle level, so readings a little above the threshold
        // are still learned from (and not counted as noise). That allowance fades over the first 10 quiet minutes so
        // chatter strong enough to hold the PC awake can never sit unpruned inside the calm band.
        var earlyConfidence = Math.Clamp(rec.QuietSampleMinutes / 10.0, 0.0, 1.0);
        var tolerance = EarlyLearningTolerance * (1.0 - earlyConfidence);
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

            // True 85th-percentile pinball/Robbins-Monro sign step (scale-invariant, not asymmetric squared expectile)
            var quantileStepScale = Math.Max(rec.MadSpread * 2.5, bounds.MinFloorToEdgeDeadband);
            var signP85 = winsorized > rec.UpperP85 ? 0.85 : winsorized < rec.UpperP85 ? -0.15 : 0.0;
            var minEdge = Math.Max(bounds.MinP85, rec.MedianP50 + bounds.MinFloorToEdgeDeadband);
            rec.UpperP85 = Math.Clamp(
                rec.UpperP85 + alpha * quantileStepScale * signP85,
                minEdge,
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
                        var sigName = FormatSignalFriendlyName(signalKey);
                        NoteLearningChange(
                            "Background sensor",
                            $"Paused noisy {sigName} sensor",
                            $"It kept fluctuating during quiet idle time, so WakeGuard stopped letting those small spikes delay sleep.",
                            nowUtc);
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
                        var sigName = FormatSignalFriendlyName(signalKey);
                        NoteLearningChange(
                            "Background sensor",
                            $"Restored {sigName} sensor",
                            $"It settled back down during quiet idle time, so WakeGuard is watching it for real background work again.",
                            nowUtc);
                    }
                }
            }
        }

        // Report meaningful idle-baseline shifts (debounced per signal so the feed stays readable)
        if (!isCorroboratedByOtherWork && isWithinCalmLearnBand && rec.QuietSampleMinutes >= 10.0)
        {
            if (rec.LastReportedQuietFloor is null)
            {
                rec.LastReportedQuietFloor = rec.MedianP50;
            }
            else if (rec.QuietSampleMinutes >= 15.0)
            {
                var shiftThreshold = signalKey switch
                {
                    KeyCpu => 2.0,
                    KeyGpu => 3.0,
                    KeyDiskIo => 1.0,
                    KeyNetworkDown or KeyNetworkUp or KeyNetwork => 50.0,
                    _ => 2.0
                };
                var cooledDown = rec.LastQuietFloorChangeReportedUtc is null
                    || (nowUtc - rec.LastQuietFloorChangeReportedUtc.Value) >= TimeSpan.FromHours(6);
                if (cooledDown && Math.Abs(rec.MedianP50 - rec.LastReportedQuietFloor.Value) >= shiftThreshold)
                {
                    var oldFloor = rec.LastReportedQuietFloor.Value;
                    var newFloor = rec.MedianP50;
                    var dir = newFloor > oldFloor ? "rose slightly" : "dropped slightly";
                    var sigName = FormatSignalFriendlyName(signalKey);
                    var unitFmt = IsNetworkSignalKey(signalKey)
                        ? $"{KeepAwakeRuleEvaluator.FormatThroughput(oldFloor)} → {KeepAwakeRuleEvaluator.FormatThroughput(newFloor)}"
                        : signalKey == KeyDiskIo
                            ? $"{oldFloor:0.#} MB/s → {newFloor:0.#} MB/s"
                            : $"{oldFloor:0.#}% → {newFloor:0.#}%";
                    NoteLearningChange(
                        "Idle baseline",
                        $"Idle {sigName} baseline {dir} ({unitFmt})",
                        $"WakeGuard updated what normal quiet idle looks like for {sigName} based on recent calm periods.",
                        nowUtc);
                    rec.LastReportedQuietFloor = newFloor;
                    rec.LastQuietFloorChangeReportedUtc = nowUtc;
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
        DateTimeOffset nowUtc,
        BaselinePowerContext power = BaselinePowerContext.Ac,
        PhysicalDisplayContext display = PhysicalDisplayContext.ExternalMonitorConnected)
    {
        if (!double.IsFinite(rawValue) || rawValue < 0 || !double.IsFinite(elapsedMinutes) || elapsedMinutes <= 0 || !BoundsByKey.TryGetValue(signalKey, out var bounds))
        {
            return;
        }

        var rec = EnsureSignal(signalKey, nowUtc, power, display);
        var effectiveEdge = GetEffectiveEdge(signalKey, power, display);
        if (rawValue <= effectiveEdge * 1.5)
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

            rec.WorkP50 = Math.Clamp(rec.WorkP50 + alpha * (capped - rec.WorkP50), effectiveEdge, bounds.MaxWorkSample);
            var workSpread = Math.Max(Math.Abs(rec.WorkP85 - rec.WorkP50), bounds.MinFloorToEdgeDeadband);
            var signWork85 = capped > rec.WorkP85 ? 0.85 : capped < rec.WorkP85 ? -0.15 : 0.0;
            rec.WorkP85 = Math.Clamp(rec.WorkP85 + alpha * workSpread * signWork85, rec.WorkP50, bounds.MaxWorkSample);
        }

        rec.LastUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
    }

    /// <summary>
    /// Tracks attended/desktop active work separately from unattended work so gaming or desktop activity
    /// never inflates <see cref="ComputeEffectiveThreshold"/>.
    /// </summary>
    public void ObserveAttendedWorkSample(
        string signalKey,
        double rawValue,
        double elapsedMinutes,
        DateTimeOffset nowUtc,
        BaselinePowerContext power = BaselinePowerContext.Ac,
        PhysicalDisplayContext display = PhysicalDisplayContext.ExternalMonitorConnected)
    {
        if (!double.IsFinite(rawValue) || rawValue < 0 || !double.IsFinite(elapsedMinutes) || elapsedMinutes <= 0 || !BoundsByKey.TryGetValue(signalKey, out var bounds))
        {
            return;
        }

        var rec = EnsureSignal(signalKey, nowUtc, power, display);
        var effectiveEdge = GetEffectiveEdge(signalKey, power, display);
        if (rawValue <= effectiveEdge * 1.5)
        {
            return;
        }

        var dt = Math.Clamp(elapsedMinutes, 0.001, 5.0);
        var capped = Math.Clamp(rawValue, 0.0, bounds.MaxWorkSample);
        if (rec.AttendedWorkSampleMinutes <= 0.001 || rec.AttendedWorkP50 <= 0)
        {
            rec.AttendedWorkP50 = capped;
            rec.AttendedWorkSampleMinutes = dt;
        }
        else
        {
            rec.AttendedWorkSampleMinutes += dt;
            var alpha = rec.AttendedWorkSampleMinutes < WorkWarmupMinutesTarget
                ? 1.0 - Math.Exp(-dt / 15.0)
                : 1.0 - Math.Exp(-dt / 360.0);
            rec.AttendedWorkP50 = Math.Clamp(rec.AttendedWorkP50 + alpha * (capped - rec.AttendedWorkP50), effectiveEdge, bounds.MaxWorkSample);
        }

        rec.LastUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
    }

    /// <summary>
    /// Computes the bimodal work-hold threshold using the deadband-enforced quiet edge: defaults cleanly to
    /// effectiveEdge * marginMult during initial operation, then blends in a capped midpoint once WorkSampleMinutes >= 15.
    /// </summary>
    public double ComputeEffectiveThreshold(
        string signalKey,
        double marginMult,
        BaselinePowerContext power = BaselinePowerContext.Ac,
        PhysicalDisplayContext display = PhysicalDisplayContext.ExternalMonitorConnected)
    {
        var rec = GetRecord(signalKey, power, display);
        if (!BoundsByKey.TryGetValue(signalKey, out var bounds))
        {
            return Math.Max(rec.UpperP85 * marginMult, rec.MedianP50 + rec.MadSpread * marginMult * 1.5);
        }
        var effectiveEdge = ComputeEffectiveEdge(rec, bounds);
        return ComputeEffectiveThreshold(rec, bounds, effectiveEdge, marginMult);
    }

    /// <summary>
    /// Computes the surge threshold for a pruned noisy signal, anchored above both its effective quiet
    /// threshold multiplier and its observed chronic idle noise reference so self-chatter cannot re-trigger holds.
    /// </summary>
    public double ComputePrunedSurgeThreshold(
        string signalKey,
        double marginMult,
        double baseMultiplier,
        BaselinePowerContext power = BaselinePowerContext.Ac,
        PhysicalDisplayContext display = PhysicalDisplayContext.ExternalMonitorConnected)
    {
        var effective = ComputeEffectiveThreshold(signalKey, marginMult, power, display);
        var baseThreshold = effective * baseMultiplier;
        var rec = GetRecord(signalKey, power, display);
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

    private static readonly TimeSpan TimezoneGuardDuration = TimeSpan.FromDays(2);

    private static DateTimeOffset ResolveLocal(DateTimeOffset nowUtc, TimeSpan? localOffsetOverride) =>
        localOffsetOverride is { } off ? nowUtc.ToOffset(off) : nowUtc.ToLocalTime();

    private static int ResolveBaseUtcOffsetMinutes(TimeSpan? localOffsetOverride) =>
        localOffsetOverride is { } off
            ? (int)Math.Round(off.TotalMinutes)
            : (int)Math.Round(TimeZoneInfo.Local.BaseUtcOffset.TotalMinutes);

    private static int RoutineDateKey(DateTimeOffset localTime)
    {
        var d = localTime.AddHours(-DayStartsAtHour).Date;
        return d.Year * 10000 + d.Month * 100 + d.Day;
    }

    private void UpdateTimezoneShiftGuard(DateTimeOffset nowUtc, TimeSpan? localOffsetOverride)
    {
        var currentBaseMinutes = ResolveBaseUtcOffsetMinutes(localOffsetOverride);
        if (_state.LastObservedBaseUtcOffsetMinutes is null)
        {
            _state.LastObservedBaseUtcOffsetMinutes = currentBaseMinutes;
            return;
        }

        if (currentBaseMinutes != _state.LastObservedBaseUtcOffsetMinutes.Value)
        {
            _state.LastObservedBaseUtcOffsetMinutes = currentBaseMinutes;
            _state.TimezoneShiftGuardUntilUtc = nowUtc + TimezoneGuardDuration;
            Array.Clear(_state.TodayObservedMinutes);
            Array.Clear(_state.TodayActiveMinutes);
            _state.IsOffRoutineToday = false;
            _state.ConsecutiveOffRoutineDays = 0;
            _pendingAdaptationNotes.Add("Detected a timezone change: pausing routine-hour updates and using a schedule-agnostic baseline while your schedule settles.");
        }
    }

    /// <summary>True when a timezone shift or strongly off-routine day is temporarily pausing routine-hour updates.</summary>
    public bool IsRoutineDriftGuardActive(DateTimeOffset nowUtc, TimeSpan? localOffsetOverride = null)
    {
        _state.EnsureRoutinesNormalized();
        UpdateTimezoneShiftGuard(nowUtc, localOffsetOverride);
        return (_state.TimezoneShiftGuardUntilUtc is { } until && nowUtc < until) || _state.IsOffRoutineToday;
    }

    private bool CheckTodayOffRoutine(DateTimeOffset localTime)
    {
        if (_state.ConsecutiveOffRoutineDays >= 2)
        {
            return false;
        }

        if (CombinedRoutine.HourlyObservedMinutes.Sum() < 24.0 * 60.0)
        {
            return false;
        }

        var usualProfile = DayTypeRoutine(localTime);
        var compared = 0;
        var divergent = 0;
        var sumAbsDiff = 0.0;

        for (var h = 0; h < 24; h++)
        {
            var todayObs = _state.TodayObservedMinutes[h];
            if (todayObs < 30.0)
            {
                continue;
            }

            var refProfile = usualProfile.HourlyObservedMinutes[h] >= 60.0 ? usualProfile : CombinedRoutine;
            if (refProfile.HourlyObservedMinutes[h] < 60.0)
            {
                continue;
            }

            var todayRatio = Math.Clamp(_state.TodayActiveMinutes[h] / todayObs, 0.0, 1.0);
            var usualRatio = HourActiveRatio(refProfile, h);
            var diff = Math.Abs(todayRatio - usualRatio);
            compared++;
            sumAbsDiff += diff;
            if (diff >= 0.55)
            {
                divergent++;
            }
        }

        return compared >= 6
            && divergent >= 6
            && (double)divergent / compared >= 0.65
            && (sumAbsDiff / compared) >= 0.50;
    }

    public void ObserveRoutineMinute(
        DateTimeOffset nowUtc,
        bool isUserActive,
        double elapsedMinutes,
        bool isGaming = false,
        bool isMediaPlaying = false,
        bool isRemote = false,
        TimeSpan? localOffsetOverride = null)
    {
        if (!double.IsFinite(elapsedMinutes) || elapsedMinutes <= 0)
        {
            return;
        }

        _state.EnsureRoutinesNormalized();
        UpdateTimezoneShiftGuard(nowUtc, localOffsetOverride);

        var local = ResolveLocal(nowUtc, localOffsetOverride);
        var dt = Math.Clamp(elapsedMinutes, 0.001, 5.0);
        var localHour = Math.Clamp(local.Hour, 0, 23);
        var dateKey = RoutineDateKey(local);

        if (_state.CurrentRoutineDateKey is { } prevDateKey && prevDateKey != dateKey)
        {
            _state.ConsecutiveOffRoutineDays = _state.IsOffRoutineToday
                ? _state.ConsecutiveOffRoutineDays + 1
                : 0;
            Array.Clear(_state.TodayObservedMinutes);
            Array.Clear(_state.TodayActiveMinutes);
            _state.IsOffRoutineToday = false;
        }

        _state.CurrentRoutineDateKey = dateKey;
        _state.TodayObservedMinutes[localHour] += dt;
        if (isUserActive)
        {
            _state.TodayActiveMinutes[localHour] += dt;
        }

        if (!_state.IsOffRoutineToday && CheckTodayOffRoutine(local))
        {
            _state.IsOffRoutineToday = true;
            _pendingAdaptationNotes.Add("Today's hours look very different from your usual routine: pausing routine-hour updates silently while using a schedule-agnostic wait.");
        }

        var guardActive = (_state.TimezoneShiftGuardUntilUtc is { } guardUntil && nowUtc < guardUntil)
            || _state.IsOffRoutineToday;
        if (!guardActive)
        {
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
        }

        _state.LastSavedUtc = nowUtc;
    }

    public double ObserveOfflineOrSleepGap(DateTimeOffset gapStartUtc, DateTimeOffset gapEndUtc, bool isKnownSystemSuspend = false)
    {
        var gap = gapEndUtc - gapStartUtc;
        var maxGap = isKnownSystemSuspend ? TimeSpan.FromHours(96) : TimeSpan.FromHours(18);
        if (gap < TimeSpan.FromMinutes(15) || gap > maxGap || IsRoutineDriftGuardActive(gapEndUtc))
        {
            return 0.0;
        }

        foreach (var routine in _state.AllRoutines())
        {
            ApplyRoutineDecayIfNeeded(routine, gapEndUtc);
        }

        var cursorUtc = gapStartUtc;
        var totalCredited = 0.0;

        while (cursorUtc < gapEndUtc)
        {
            var localCursor = cursorUtc.ToLocalTime();
            var nextBoundaryUtc = new DateTimeOffset(
                localCursor.Year,
                localCursor.Month,
                localCursor.Day,
                localCursor.Hour,
                0,
                0,
                localCursor.Offset).AddHours(1).ToUniversalTime();
            if (nextBoundaryUtc <= cursorUtc)
            {
                nextBoundaryUtc = cursorUtc.AddHours(1);
            }
            var sliceEndUtc = nextBoundaryUtc < gapEndUtc ? nextBoundaryUtc : gapEndUtc;
            var minutes = (sliceEndUtc - cursorUtc).TotalMinutes;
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

            cursorUtc = sliceEndUtc;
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

    public void RecordRoutineCancelOrDelay(DateTimeOffset nowUtc, double weight = 1.0) =>
        AddRoutineCancelWeight(nowUtc, double.IsFinite(weight) ? Math.Clamp(weight, 0.0, 1.0) : 1.0);

    private void AddRoutineCancelWeight(DateTimeOffset nowUtc, double weight)
    {
        if (!double.IsFinite(weight) || weight <= 0 || IsRoutineDriftGuardActive(nowUtc))
        {
            return;
        }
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
        AssessHourDirect(((localHour % 24) + 24) % 24, CombinedRoutine, null, default, default, hasLayers: false);

    /// <summary>
    /// Routine assessment for the time of day and day of <paramref name="nowUtc"/>. Layers go from general to specific
    /// (all days → weekday/weekend → that day of the week); each more specific layer is blended in only as far as it has
    /// its own data for this time of day, so e.g. Saturday mornings can diverge from weekday mornings without ever
    /// starting from zero. Falls back silently to a day/hour-agnostic prior during timezone shifts or strong off-routine divergence.
    /// </summary>
    public RoutineHourAssessment EvaluateRoutine(DateTimeOffset nowUtc, TimeSpan? localOffsetOverride = null)
    {
        if (IsRoutineDriftGuardActive(nowUtc, localOffsetOverride))
        {
            var combined = CombinedRoutine;
            var obsTotal = combined.HourlyObservedMinutes.Sum();
            var actTotal = combined.HourlyActiveMinutes.Sum();
            var agnosticRatio = obsTotal > 0.1 ? Math.Clamp(actTotal / obsTotal, 0.0, 1.0) : 0.0;
            var reason = _state.TimezoneShiftGuardUntilUtc is { } until && nowUtc < until
                ? $"Schedule-agnostic prior active after timezone change ({agnosticRatio * 100:F0}% overall active)"
                : $"Schedule-agnostic prior active for off-routine day ({agnosticRatio * 100:F0}% overall active)";
            return new RoutineHourAssessment(
                LearnedRoutineBand.Neutral,
                1.0,
                agnosticRatio,
                obsTotal / 60.0,
                reason);
        }

        var local = ResolveLocal(nowUtc, localOffsetOverride);
        var day = RoutineDay(local);
        var (dtLayer, dowLayer) = BuildRoutineLayerViews(day, DayTypeTrustMinutes, DayOfWeekTrustMinutes);
        return AssessHourDirect(local.Hour, CombinedRoutine, day, dtLayer, dowLayer, hasLayers: true, recent: RecentPair(day), recentDay: RecentDayPair(day));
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

    private readonly struct RoutineLayerView(
        HourlyUsageProfile primary,
        HourlyUsageProfile? n1,
        double w1,
        HourlyUsageProfile? n2,
        double w2,
        double trust,
        string label)
    {
        public readonly HourlyUsageProfile Primary = primary;
        public readonly HourlyUsageProfile? N1 = n1;
        public readonly double W1 = w1;
        public readonly HourlyUsageProfile? N2 = n2;
        public readonly double W2 = w2;
        public readonly double Trust = trust;
        public readonly string Label = label;

        public double Obs(int h)
        {
            var v = Primary.HourlyObservedMinutes[h];
            if (N1 is not null) v += W1 * N1.HourlyObservedMinutes[h];
            if (N2 is not null) v += W2 * N2.HourlyObservedMinutes[h];
            return v;
        }

        public double Obs3(int prev, int h, int next) => Obs(prev) + Obs(h) + Obs(next);

        public double CancelWeight(int h)
        {
            var v = Primary.HourlyCancelWeight[h];
            if (N1 is not null) v += W1 * N1.HourlyCancelWeight[h];
            if (N2 is not null) v += W2 * N2.HourlyCancelWeight[h];
            return v;
        }

        public double Share(ActivityKind kind, int h)
        {
            var obs = Obs(h);
            if (obs <= 0.1) return 0.0;
            double num;
            switch (kind)
            {
                case ActivityKind.Gaming:
                    num = Primary.HourlyGamingMinutes[h];
                    if (N1 is not null) num += W1 * N1.HourlyGamingMinutes[h];
                    if (N2 is not null) num += W2 * N2.HourlyGamingMinutes[h];
                    break;
                case ActivityKind.Media:
                    num = Primary.HourlyMediaMinutes[h];
                    if (N1 is not null) num += W1 * N1.HourlyMediaMinutes[h];
                    if (N2 is not null) num += W2 * N2.HourlyMediaMinutes[h];
                    break;
                case ActivityKind.Remote:
                    num = Primary.HourlyRemoteMinutes[h];
                    if (N1 is not null) num += W1 * N1.HourlyRemoteMinutes[h];
                    if (N2 is not null) num += W2 * N2.HourlyRemoteMinutes[h];
                    break;
                default:
                    num = Primary.HourlyActiveMinutes[h];
                    if (N1 is not null) num += W1 * N1.HourlyActiveMinutes[h];
                    if (N2 is not null) num += W2 * N2.HourlyActiveMinutes[h];
                    break;
            }
            return Math.Clamp(num / obs, 0.0, 1.0);
        }

        public double AwayAround(AwayContext context, int prev, int h, int next, Span<double> dest)
        {
            var nb = AwayBuckets.Count;
            var pCounts = Primary.AwayCountsFor(context);
            var n1Counts = N1?.AwayCountsFor(context);
            var n2Counts = N2?.AwayCountsFor(context);
            var sum = 0.0;
            for (var b = 0; b < nb; b++)
            {
                var v = 0.25 * pCounts[prev * nb + b] + 0.5 * pCounts[h * nb + b] + 0.25 * pCounts[next * nb + b];
                if (n1Counts is not null)
                    v += W1 * (0.25 * n1Counts[prev * nb + b] + 0.5 * n1Counts[h * nb + b] + 0.25 * n1Counts[next * nb + b]);
                if (n2Counts is not null)
                    v += W2 * (0.25 * n2Counts[prev * nb + b] + 0.5 * n2Counts[h * nb + b] + 0.25 * n2Counts[next * nb + b]);
                dest[b] = v;
                sum += v;
            }
            return sum;
        }

        public double AwayEvidence(AwayContext context, int prev, int h, int next)
        {
            var nb = AwayBuckets.Count;
            var pCounts = Primary.AwayCountsFor(context);
            var n1Counts = N1?.AwayCountsFor(context);
            var n2Counts = N2?.AwayCountsFor(context);
            var n = 0.0;
            for (var b = 0; b < nb; b++)
            {
                n += pCounts[prev * nb + b] + pCounts[h * nb + b] + pCounts[next * nb + b];
                if (n1Counts is not null)
                    n += W1 * (n1Counts[prev * nb + b] + n1Counts[h * nb + b] + n1Counts[next * nb + b]);
                if (n2Counts is not null)
                    n += W2 * (n2Counts[prev * nb + b] + n2Counts[h * nb + b] + n2Counts[next * nb + b]);
            }
            return n;
        }
    }

    private (RoutineLayerView DayType, RoutineLayerView DayOfWeek) BuildRoutineLayerViews(DayOfWeek day, double dayTypeTrust, double dayOfWeekTrust)
    {
        _state.EnsureRoutinesNormalized();
        var weekend = IsWeekendDay(day);
        var dtProfile = weekend ? _state.WeekendRoutine : _state.WeekdayRoutine;
        var dtView = new RoutineLayerView(dtProfile, null, 0.0, null, 0.0, dayTypeTrust, weekend ? "weekend" : "weekday");

        var prevDay = (DayOfWeek)(((int)day + 6) % 7);
        var nextDay = (DayOfWeek)(((int)day + 1) % 7);
        HourlyUsageProfile? n1 = null;
        HourlyUsageProfile? n2 = null;
        var neighbours = 0;
        if (IsWeekendDay(prevDay) == weekend)
        {
            n1 = _state.DayOfWeekRoutines[(int)prevDay];
            neighbours++;
        }
        if (IsWeekendDay(nextDay) == weekend)
        {
            if (n1 is null) n1 = _state.DayOfWeekRoutines[(int)nextDay];
            else n2 = _state.DayOfWeekRoutines[(int)nextDay];
            neighbours++;
        }
        var scale = 1.0 + NeighbourDayShare * neighbours;
        var dowView = new RoutineLayerView(
            _state.DayOfWeekRoutines[(int)day],
            n1, n1 is not null ? NeighbourDayShare : 0.0,
            n2, n2 is not null ? NeighbourDayShare : 0.0,
            dayOfWeekTrust * scale,
            day.ToString());
        return (dtView, dowView);
    }

    private static RoutineHourAssessment AssessHourDirect(
        int h,
        HourlyUsageProfile combined,
        DayOfWeek? day,
        RoutineLayerView dtLayer,
        RoutineLayerView dowLayer,
        bool hasLayers,
        ActivityKind kind = ActivityKind.AtThePc,
        (HourlyUsageProfile Recent, HourlyUsageProfile Usual)? recent = null,
        (HourlyUsageProfile Recent, HourlyUsageProfile Usual, HourlyUsageProfile Own)? recentDay = null)
    {
        _ = day;
        var prev = (h + 23) % 24;
        var next = (h + 1) % 24;

        double totalObsMin = 0;
        var coveredHours = 0;
        for (var i = 0; i < 24; i++)
        {
            var obs = combined.HourlyObservedMinutes[i];
            totalObsMin += obs;
            if (obs >= 20.0) coveredHours++;
        }

        static double Obs3(HourlyUsageProfile p, int prev, int h, int next) =>
            p.HourlyObservedMinutes[prev] + p.HourlyObservedMinutes[h] + p.HourlyObservedMinutes[next];

        var t0 = hasLayers ? Math.Clamp(dtLayer.Obs3(prev, h, next) / dtLayer.Trust, 0.0, 1.0) : 0.0;
        var t1 = hasLayers ? Math.Clamp(dowLayer.Obs3(prev, h, next) / dowLayer.Trust, 0.0, 1.0) : 0.0;

        static double ShareOf(HourlyUsageProfile p, ActivityKind k, int hour) => k switch
        {
            ActivityKind.Gaming => ShareOfObserved(p, p.HourlyGamingMinutes, hour),
            ActivityKind.Media => ShareOfObserved(p, p.HourlyMediaMinutes, hour),
            ActivityKind.Remote => ShareOfObserved(p, p.HourlyRemoteMinutes, hour),
            _ => HourActiveRatio(p, hour)
        };

        double Ratio(int hour)
        {
            var v = ShareOf(combined, kind, hour);
            if (hasLayers)
            {
                v = t0 * dtLayer.Share(kind, hour) + (1.0 - t0) * v;
                v = t1 * dowLayer.Share(kind, hour) + (1.0 - t1) * v;
            }
            return v;
        }

        double Smoothed(HourlyUsageProfile p) => 0.2 * ShareOf(p, kind, prev) + 0.6 * ShareOf(p, kind, h) + 0.2 * ShareOf(p, kind, next);

        var smoothedRatio = 0.2 * Ratio(prev) + 0.6 * Ratio(h) + 0.2 * Ratio(next);

        var recentGate = 0.0;
        if (recent is { } rp)
        {
            var recentRatio = Smoothed(rp.Recent);
            var usualRatio = Smoothed(rp.Usual);
            recentGate = RecentOverride(Obs3(rp.Recent, prev, h, next), recentRatio, usualRatio);
            smoothedRatio = Math.Clamp(smoothedRatio + recentGate * (recentRatio - smoothedRatio), 0.0, 1.0);
        }

        if (recentDay is { } rd)
        {
            var recentRatio = Smoothed(rd.Recent);
            var usualRatio = Smoothed(rd.Usual);
            var dayGate = RecentOverride(Obs3(rd.Recent, prev, h, next), recentRatio, usualRatio, startGap: 0.20, fullGap: 0.45);
            smoothedRatio = Math.Clamp(smoothedRatio + dayGate * (recentRatio - smoothedRatio), 0.0, 1.0);
            if (Math.Abs(recentRatio - Smoothed(rd.Own)) >= 0.15)
            {
                recentGate = Math.Max(recentGate, dayGate);
            }
        }

        var cancelWeight = combined.HourlyCancelWeight[h];
        var observedThisHour = combined.HourlyObservedMinutes[h];
        if (hasLayers)
        {
            cancelWeight = t0 * dtLayer.CancelWeight(h) + (1.0 - t0) * cancelWeight;
            cancelWeight = t1 * dowLayer.CancelWeight(h) + (1.0 - t1) * cancelWeight;
            var obsDt = dtLayer.Obs(h);
            var obsDow = dowLayer.Obs(h);
            if (obsDt > observedThisHour) observedThisHour = obsDt;
            if (obsDow > observedThisHour) observedThisHour = obsDow;
        }

        var totalHours = totalObsMin / 60.0;
        string? steeringLabel = null;
        if (hasLayers)
        {
            if (t1 >= 0.5) steeringLabel = dowLayer.Label;
            else if (t0 >= 0.5) steeringLabel = dtLayer.Label;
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

        var continuousMult = ComputeRoutineMultiplier(smoothedRatio, cancelWeight, observedThisHour);

        if (cancelWeight >= 1.5 || smoothedRatio >= 0.45)
        {
            return new RoutineHourAssessment(
                LearnedRoutineBand.PeakActive,
                continuousMult,
                smoothedRatio,
                totalHours,
                $"Learned peak active hour ({when}, {smoothedRatio * 100:F0}% active, ×{continuousMult:0.00}) — extra patience enabled");
        }

        if (observedThisHour >= 30.0 && smoothedRatio <= 0.12 && cancelWeight < 0.5)
        {
            return new RoutineHourAssessment(
                LearnedRoutineBand.QuietOffHours,
                continuousMult,
                smoothedRatio,
                totalHours,
                $"Learned off-hours quiet window ({when}, {smoothedRatio * 100:F0}% active, ×{continuousMult:0.00}) — sleeping sooner");
        }

        return new RoutineHourAssessment(
            LearnedRoutineBand.Neutral,
            continuousMult,
            smoothedRatio,
            totalHours,
            $"Routine hour ({when}, {smoothedRatio * 100:F0}% active, ×{continuousMult:0.00})");
    }

    /// <summary>
    /// Smooth continuous routine-band multiplier mapping <paramref name="smoothedRatio"/> (plus any cancel regret weight)
    /// into [0.65, 1.25] using a C1 smoothstep curve, eliminating Peak (&gt;= 0.45) and Off (&lt;= 0.12) step cliffs.
    /// </summary>
    public static double ComputeRoutineMultiplier(
        double smoothedRatio,
        double cancelWeight = 0.0,
        double observedThisHour = 60.0)
    {
        var effectiveRatio = Math.Clamp(smoothedRatio + Math.Min(0.60, Math.Max(0.0, cancelWeight) * 0.40), 0.0, 1.0);
        var u = Math.Clamp((effectiveRatio - 0.05) / (0.55 - 0.05), 0.0, 1.0);
        var smoothstep = u * u * (3.0 - 2.0 * u);
        var raw = 0.65 + (1.25 - 0.65) * smoothstep;

        if (raw < 1.0 && cancelWeight < 0.5 && observedThisHour < 30.0)
        {
            var hourConfidence = Math.Clamp(observedThisHour / 30.0, 0.0, 1.0);
            raw = 1.0 + hourConfidence * (raw - 1.0);
        }

        return Math.Clamp(raw, 0.65, 1.25);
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
        string? foregroundApp = null,
        ActivityFlags activities = ActivityFlags.Normal,
        DepartureTransitionKind departureTransition = DepartureTransitionKind.MidTask)
    {
        var safeIdle = inputIdle > TimeSpan.Zero ? inputIdle : TimeSpan.Zero;
        var lastInputUtc = nowUtc - safeIdle;
        var pending = _state.PendingAway;

        // Evaluation stopped for a while (another mode was active) and you used the PC meanwhile: that absence is
        // unknowable, so drop it rather than record a fake long one. Keep overnight gaps alive across minor wake/resume delays.
        var wasLongGap = pending is not null && nowUtc - pending.LastSeenUtc > TimeSpan.FromMinutes(3);
        var returnIdleThreshold = wasLongGap ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(1);
        if (pending is not null
            && nowUtc - pending.LastSeenUtc > TimeSpan.FromMinutes(15)
            && lastInputUtc > pending.LastSeenUtc + TimeSpan.FromSeconds(30)
            && lastInputUtc < nowUtc - returnIdleThreshold)
        {
            _state.PendingAway = pending = null;
            wasLongGap = false;
            returnIdleThreshold = TimeSpan.FromMinutes(1);
        }

        if (pending is not null)
        {
            var returned = safeIdle < returnIdleThreshold
                && lastInputUtc > pending.StartUtc
                && (ignoreInputBeforeUtc is null || lastInputUtc >= ignoreInputBeforeUtc.Value);
            if (returned)
            {
                _state.PendingAway = null;
                var duration = lastInputUtc - pending.StartUtc;
                if (pending.HadPresenceHold
                    || duration < AwayStartIdle)
                {
                    return null;
                }

                var isCensored = duration.TotalMinutes >= AwayBuckets.MaxRecordedMinutes;
                var recorded = new RecordedAway(
                    pending.StartUtc,
                    duration,
                    pending.Context,
                    IsSelfProcess(pending.ForegroundApp) ? null : pending.ForegroundApp,
                    IsRightCensored: isCensored,
                    Activities: pending.StartedActivities,
                    DepartureTransition: pending.DepartureTransition);
                RecordAway(recorded, nowUtc);
                return recorded;
            }

            if (inputIdle >= TimeSpan.FromMinutes(1))
            {
                var stepMin = nowUtc > pending.LastSeenUtc
                    ? Math.Clamp((nowUtc - pending.LastSeenUtc).TotalMinutes, 0.0, 5.0)
                    : 0.0;
                pending.ObservedAwayMinutes += stepMin;
                if (isMediaPlaying)
                {
                    pending.MediaAwayMinutes += stepMin;
                }
                pending.WasLocked |= isLocked;
                pending.HadMedia = pending.HasDominantMedia;
                pending.HadPresenceHold |= presenceHold;
                if (departureTransition == DepartureTransitionKind.CleanExit
                    && nowUtc - pending.StartUtc <= AwayStartIdle + TimeSpan.FromSeconds(60))
                {
                    pending.DepartureTransition = DepartureTransitionKind.CleanExit;
                }
            }
            pending.LastSeenUtc = nowUtc;
            return null;
        }

        if (inputIdle >= AwayStartIdle && !presenceHold)
        {
            _state.PendingAway = new PendingAwayEpisode
            {
                StartUtc = lastInputUtc,
                LastSeenUtc = nowUtc,
                WasLocked = isLocked,
                StartedInGame = isGameOpen,
                HadMedia = isMediaPlaying,
                ObservedAwayMinutes = 0.0,
                MediaAwayMinutes = 0.0,
                HadPresenceHold = presenceHold,
                ForegroundApp = AppKey(foregroundApp) is { Length: > 0 } fg && !IsSelfProcess(fg) ? fg : null,
                StartedActivities = activities,
                DepartureTransition = departureTransition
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
        var bucket = away.IsRightCensored || away.Duration.TotalMinutes >= AwayBuckets.MaxRecordedMinutes
            ? AwayBuckets.Count - 1
            : AwayBuckets.IndexOf(away.Duration.TotalMinutes);
        if (bucket < 0)
        {
            return;
        }

        var startLocal = away.StartUtc.ToLocalTime();
        var h = Math.Clamp(startLocal.Hour, 0, 23);
        if (!IsRoutineDriftGuardActive(nowUtc))
        {
            CheckAwayCalibration(away, startLocal, nowUtc);
            foreach (var routine in ProfilesFor(startLocal))
            {
                ApplyRoutineDecayIfNeeded(routine, nowUtc);
                routine.AwayCountsFor(away.Context)[h * AwayBuckets.Count + bucket] += 1.0;
            }
        }
        if (away.App is { Length: > 0 } rawApp && AppKey(rawApp) is { Length: > 0 } app && !IsSelfProcess(app))
        {
            var rec = AppHabit(app, nowUtc);
            rec.AwayCounts[bucket] += 1.0;
        }

        // Factorized single-activity attribution: split 1.0 observation fractionally (1.0 / k) across active flags
        var activeFlags = ActivityFlagsHelper.EnumerateActiveFlags(away.Activities).ToList();
        if (activeFlags.Count == 0)
        {
            activeFlags.Add(ActivityFlags.Normal);
        }
        var weightPerFlag = 1.0 / activeFlags.Count;
        foreach (var flag in activeFlags)
        {
            var actRec = ActivityAwayHabit(flag, nowUtc);
            actRec.AwayCounts[bucket] += weightPerFlag;
        }

        // 2-state departure transition bucket (CleanExit vs MidTask)
        var depRec = DepartureTransitionAwayHabit(away.DepartureTransition, nowUtc);
        depRec.AwayCounts[bucket] += 1.0;

        _state.LastSavedUtc = nowUtc;
    }

    /// <summary>
    /// Scores the break against what was predicted for it. When the last several breaks in this situation all ran
    /// longer (or shorter) than predicted, most of the old evidence for that situation is dropped so the new habit is
    /// learned from the next few breaks instead of over weeks.
    /// </summary>
    private void CheckAwayCalibration(RecordedAway away, DateTimeOffset startLocal, DateTimeOffset nowUtc)
    {
        var snap = AwayDistribution(RoutineDay(startLocal), startLocal.Hour, away.Context);
        if (snap.EffectiveEpisodes < 6)
        {
            return;
        }
        var dist = snap.Distribution;

        var dayPart = Math.Clamp(startLocal.Hour, 0, 23) / 6;
        var key = $"{away.Context}:{dayPart}";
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

        var startHour = dayPart * 6;
        var endHour = startHour + 6;
        var nb = AwayBuckets.Count;
        foreach (var routine in _state.AllRoutines())
        {
            var counts = routine.AwayCountsFor(away.Context);
            for (var hr = startHour; hr < endHour; hr++)
            {
                var offset = hr * nb;
                for (var b = 0; b < nb && offset + b < counts.Length; b++)
                {
                    counts[offset + b] *= RelearnKeep;
                }
            }
        }

        var activityKeep = 0.5 + 0.5 * RelearnKeep;
        foreach (var flag in ActivityFlagsHelper.EnumerateActiveFlags(away.Activities))
        {
            if (_state.ActivityAwayHabits.TryGetValue(FlagKey(flag), out var actRec) && actRec.AwayCounts is not null)
            {
                for (var b = 0; b < actRec.AwayCounts.Length; b++)
                {
                    actRec.AwayCounts[b] *= activityKeep;
                }
            }
        }
        recent.Clear();

        var direction = skew > 0 ? "longer" : "shorter";
        var what = DescribeContext(away.Context);
        var partLabel = dayPart switch
        {
            0 => "overnight",
            1 => "mornings",
            2 => "afternoons",
            _ => "evenings"
        };
        _state.AwayRelearned[key] = $"{nowUtc.ToLocalTime():ddd d MMM}: {what} ({partLabel}) ran {direction} than learned";
        _pendingAdaptationNotes.Add($"Your {what} ({partLabel}) have been running {direction} than learned lately; re-learning them from recent breaks.");
    }

    private enum ActivityKind { AtThePc, Gaming, Media, Remote }

    /// <summary>
    /// Blended absence-length distribution for absences starting at <paramref name="hour"/> on <paramref name="day"/>
    /// in <paramref name="context"/>, separating true local observation counts from pooled fallback weight.
    /// </summary>
    public AwayDistributionSnapshot GetAwayDistribution(DayOfWeek day, int hour, AwayContext context, string? app = null) =>
        AwayDistribution(day, ((hour % 24) + 24) % 24, context, AppKey(app) is { Length: > 0 } k && !IsSelfProcess(k) ? k : null);

    private AwayDistributionSnapshot AwayDistribution(DayOfWeek day, int hour, AwayContext context, string? app = null)
    {
        _state.EnsureRoutinesNormalized();
        var prev = (hour + 23) % 24;
        var next = (hour + 1) % 24;
        var nb = AwayBuckets.Count;

        static double AroundSum(HourlyUsageProfile profile, AwayContext ctx, int prev, int hour, int next, Span<double> dest)
        {
            var counts = profile.AwayCountsFor(ctx);
            var sum = 0.0;
            for (var b = 0; b < AwayBuckets.Count; b++)
            {
                var v = 0.25 * counts[prev * AwayBuckets.Count + b] + 0.5 * counts[hour * AwayBuckets.Count + b] + 0.25 * counts[next * AwayBuckets.Count + b];
                dest[b] = v;
                sum += v;
            }
            return sum;
        }

        static double Evidence(HourlyUsageProfile profile, AwayContext ctx, int prev, int hour, int next)
        {
            var counts = profile.AwayCountsFor(ctx);
            var n = 0.0;
            for (var b = 0; b < AwayBuckets.Count; b++)
            {
                n += counts[prev * AwayBuckets.Count + b] + counts[hour * AwayBuckets.Count + b] + counts[next * AwayBuckets.Count + b];
            }
            return n;
        }

        Span<double> layerBuf = stackalloc double[nb];
        var dist = new double[nb];
        var combinedSum = AroundSum(CombinedRoutine, context, prev, hour, next, dist);
        var effectiveEpisodes = Evidence(CombinedRoutine, context, prev, hour, next);
        if (combinedSum > 0.0)
        {
            var inv = 1.0 / combinedSum;
            for (var i = 0; i < nb; i++) dist[i] *= inv;
        }
        else
        {
            Array.Clear(dist, 0, nb);
        }
        var label = $"{hour:00}:00";

        // True local counts on the target day-type and specific day-of-week (never contaminated by combined pooling or neighbour fuzzing)
        var dayTypeProfile = IsWeekendDay(day) ? _state.WeekendRoutine : _state.WeekdayRoutine;
        var dayTypeLocal = Evidence(dayTypeProfile, context, prev, hour, next);
        var dayOfWeekLocal = Evidence(_state.DayOfWeekRoutines[(int)day], context, prev, hour, next);

        var (dtLayer, dowLayer) = BuildRoutineLayerViews(day, DayTypeAwayTrustEpisodes, DayOfWeekAwayTrustEpisodes);
        for (var layerIdx = 0; layerIdx < 2; layerIdx++)
        {
            ref readonly var layer = ref (layerIdx == 0 ? ref dtLayer : ref dowLayer);
            var vSum = layer.AwayAround(context, prev, hour, next, layerBuf);
            var n = layer.AwayEvidence(context, prev, hour, next);
            if (n <= 0 || vSum <= 0) continue;
            var t = Math.Clamp(n / layer.Trust, 0.0, 1.0);
            var invV = 1.0 / vSum;
            for (var i = 0; i < nb; i++) dist[i] = t * (layerBuf[i] * invV) + (1.0 - t) * dist[i];
            if (t >= 0.5) label = $"{layer.Label} {hour:00}:00";
        }

        // The app you left in front: its own break habits, wherever in the day they happen
        var appLocal = 0.0;
        var appKey = AppKey(app);
        if (appKey.Length > 0 && !IsSelfProcess(appKey) && _state.AppHabits.TryGetValue(appKey, out var habit))
        {
            for (var i = 0; i < habit.AwayCounts.Length; i++) appLocal += habit.AwayCounts[i];
            if (appLocal > 0)
            {
                var t = Math.Clamp(appLocal / AppAwayTrustEpisodes, 0.0, 1.0);
                var invA = 1.0 / appLocal;
                for (var i = 0; i < nb; i++) dist[i] = t * (habit.AwayCounts[i] * invA) + (1.0 - t) * dist[i];
                effectiveEpisodes = Math.Max(effectiveEpisodes, appLocal);
                if (t >= 0.5) label = $"{label} with {appKey} in front";
            }
        }

        var localEpisodes = appKey.Length > 0 ? appLocal : dayTypeLocal;
        return new AwayDistributionSnapshot(dist, localEpisodes, dayOfWeekLocal, effectiveEpisodes, label);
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
        if (IsRoutineDriftGuardActive(absenceStartUtc))
        {
            return null;
        }
        var local = absenceStartUtc.ToLocalTime();
        var snap = AwayDistribution(RoutineDay(local), local.Hour, context, AppKey(app) is { Length: > 0 } k ? k : null);
        if (snap.EffectiveEpisodes <= 0)
        {
            return null;
        }
        var dist = snap.Distribution;
        var episodes = snap.EffectiveEpisodes;
        var label = snap.Label;

        if (!double.IsFinite(awaySoFarMinutes) || !double.IsFinite(moreMinutes))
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
        var median = Math.Max(0.0, AwayBuckets.MaxRecordedMinutes - soFar);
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
        var current = GetHibernateCaution(nowUtc);
        var (beforeValue, beforeUtc) = (_state.HibernateCaution, _state.HibernateCautionUpdatedUtc);
        _state.HibernateCaution = Math.Min(3.0, current + 1.0);
        _state.HibernateCautionUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
        if (_state.HibernateCaution > current + 1e-6)
        {
            NoteLearned(new LearnedAdjustment
            {
                AtUtc = nowUtc,
                Kind = LearnedAdjustmentKind.HibernateCaution,
                Subject = "hibernate",
                Description = $"You came back soon after hibernating: being more careful choosing hibernate (caution {_state.HibernateCaution:0.#})",
                BeforeValue = beforeValue,
                BeforeUpdatedUtc = beforeUtc
            });
        }
        return _state.HibernateCaution;
    }

    /// <summary>A long, clean hibernate means hibernate worked well: gently lower caution directly instead of waiting only on 30-day fade.</summary>
    public double ReduceHibernateCaution(DateTimeOffset nowUtc, double step = 0.5)
    {
        var current = GetHibernateCaution(nowUtc);
        if (current <= 0 || step <= 0)
        {
            return current;
        }
        var (beforeValue, beforeUtc) = (_state.HibernateCaution, _state.HibernateCautionUpdatedUtc);
        _state.HibernateCaution = Math.Max(0.0, current - step);
        _state.HibernateCautionUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
        if (_state.HibernateCaution < current - 1e-6)
        {
            NoteLearned(new LearnedAdjustment
            {
                AtUtc = nowUtc,
                Kind = LearnedAdjustmentKind.HibernateCaution,
                Subject = "hibernate",
                Description = $"You stayed away after hibernating: reducing hibernate caution to {_state.HibernateCaution:0.#}",
                BeforeValue = beforeValue,
                BeforeUpdatedUtc = beforeUtc
            });
        }
        return _state.HibernateCaution;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Recurring jobs (time of day / week / month)
    // ------------------------------------------------------------------------------------------------------------

    private static readonly TimeSpan JobHistory = TimeSpan.FromDays(120);
    private const int MaxJobStarts = 60;

    /// <summary>Records presence across local hours and short vs. sustained burst counts to separate resident daemons from batch jobs.</summary>
    public void ObserveProcessDuty(
        string? app,
        DateTimeOffset nowUtc,
        double quietPresenceMinutes = 0.0,
        bool completedShortBurst = false,
        bool completedSustainedBatch = false)
    {
        var key = AppKey(app);
        if (key.Length == 0 || IsSelfProcess(key))
        {
            return;
        }

        _state.EnsureRoutinesNormalized();
        if (!_state.ProcessDutyProfiles.TryGetValue(key, out var rec))
        {
            _state.ProcessDutyProfiles[key] = rec = new BackgroundProcessDutyRecord();
        }

        var hour = Math.Clamp(nowUtc.ToLocalTime().Hour, 0, 23);
        rec.ObservedHoursMask |= 1 << hour;
        if (quietPresenceMinutes > 0.0 && double.IsFinite(quietPresenceMinutes))
        {
            rec.QuietPresenceMinutes += quietPresenceMinutes;
        }
        if (completedShortBurst)
        {
            rec.ShortBurstCount++;
        }
        if (completedSustainedBatch)
        {
            rec.SustainedBatchCount++;
        }
        rec.LastUpdatedUtc = nowUtc;
    }

    /// <summary>True when a process behaves like an always-resident OS/tray daemon rather than a real batch job.</summary>
    public bool IsAlwaysResidentDaemon(string? app, DateTimeOffset? nowUtc = null) =>
        IsAlwaysResidentDaemonInState(_state, app, nowUtc);

    /// <summary>Stateless check usable by profile migration sanitizers before tracker construction.</summary>
    public static bool IsAlwaysResidentDaemonInState(HeuristicBaselineState state, string? app, DateTimeOffset? nowUtc = null)
    {
        var key = AppKey(app);
        if (key.Length == 0)
        {
            return false;
        }
        if (IsOsHostNonPromotionProcess(key))
        {
            return true;
        }

        state.EnsureRoutinesNormalized();
        var care = state.AppCare.TryGetValue(key, out var careRec) ? VerdictForApp(key, careRec) : AppCareVerdict.Unknown;
        if (care == AppCareVerdict.Protected)
        {
            return false;
        }

        state.ProcessDutyProfiles.TryGetValue(key, out var duty);
        if (care == AppCareVerdict.Background && (duty?.SustainedBatchCount ?? 0) == 0)
        {
            return true;
        }
        if (duty is not null
            && BitOperations.PopCount((uint)duty.ObservedHoursMask) >= 6
            && duty.ShortBurstCount >= 4
            && duty.SustainedBatchCount == 0)
        {
            return true;
        }

        if (state.RecurringJobs.TryGetValue(key, out var rj) && rj.StartsUtc is { Count: >= 6 })
        {
            var refUtc = nowUtc ?? rj.StartsUtc.Max();
            var cutoff = refUtc - TimeSpan.FromDays(14);
            Span<int> hourCounts = stackalloc int[24];
            var recentCount = 0;
            var distinctHours = 0;
            for (var i = 0; i < rj.StartsUtc.Count; i++)
            {
                var s = rj.StartsUtc[i];
                if (s < cutoff) continue;
                var h = s.ToLocalTime().Hour;
                if (hourCounts[h] == 0) distinctHours++;
                hourCounts[h]++;
                recentCount++;
            }
            if (recentCount >= 6 && distinctHours >= 6)
            {
                var maxInTwoHourWindow = 0;
                for (var h = 0; h < 24; h++)
                {
                    var count = hourCounts[h] + hourCounts[(h + 1) % 24];
                    if (count > maxInTwoHourWindow)
                    {
                        maxInTwoHourWindow = count;
                    }
                }
                if (maxInTwoHourWindow * 2 < recentCount)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Tracks whether a CPU-heavy process runs strictly while the user is away (idle maintenance) vs attended.</summary>
    public void ObserveCpuProcessContext(
        string? procName,
        bool isAwayIdle15mWithQuietGpuNet,
        bool isUserAttended,
        double elapsedMinutes,
        DateTimeOffset nowUtc)
    {
        var key = AppKey(procName);
        if (key.Length == 0 || IsSelfProcess(key) || !double.IsFinite(elapsedMinutes) || elapsedMinutes <= 0)
        {
            return;
        }
        _state.EnsureRoutinesNormalized();
        if (!_state.ProcessDutyProfiles.TryGetValue(key, out var rec))
        {
            _state.ProcessDutyProfiles[key] = rec = new BackgroundProcessDutyRecord { LastUpdatedUtc = nowUtc };
        }
        var dt = Math.Clamp(elapsedMinutes, 0.001, 5.0);
        if (isAwayIdle15mWithQuietGpuNet)
        {
            rec.AwayOnlyCpuMinutes += dt;
        }
        else if (isUserAttended)
        {
            rec.AttendedCpuMinutes += dt;
        }
        rec.LastUpdatedUtc = nowUtc;
    }

    /// <summary>
    /// Behavioral idle-only maintenance classifier: once >= 15m of CPU context has been observed, decides strictly
    /// from away-only ratio rather than hardcoded process names. Weak cold-start hints apply only before 15m.
    /// </summary>
    public bool IsLearnedIdleMaintenance(string? procName, IReadOnlySet<string>? coldStartHints = null)
    {
        var key = AppKey(procName);
        if (key.Length == 0 || IsSelfProcess(key) || IsVmWorkHost(key))
        {
            return false;
        }
        if (GetAppCare(key) == AppCareVerdict.Protected)
        {
            return false;
        }
        _state.EnsureRoutinesNormalized();
        if (_state.ProcessDutyProfiles.TryGetValue(key, out var rec))
        {
            var total = rec.AwayOnlyCpuMinutes + rec.AttendedCpuMinutes;
            if (total >= 15.0)
            {
                return rec.AwayOnlyCpuMinutes >= 15.0 && rec.AwayOnlyCpuMinutes >= 4.0 * rec.AttendedCpuMinutes;
            }
        }
        return coldStartHints is not null && coldStartHints.Contains(key);
    }

    /// <summary>An app started working while you were away.</summary>
    public void RecordJobStart(string? app, DateTimeOffset nowUtc)
    {
        var key = AppKey(app);
        if (key.Length == 0 || IsSelfProcess(key) || IsAlwaysResidentDaemon(key, nowUtc))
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
            if (rec.StartsUtc is not { Count: >= 2 }
                || GetAppCare(app) != AppCareVerdict.Protected
                || IsAlwaysResidentDaemon(app, nowUtc))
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
                    if (expected < nowUtc - TimeSpan.FromMinutes(10))
                    {
                        continue;
                    }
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
            if (rec.StartsUtc is not { Count: >= 2 } || IsAlwaysResidentDaemon(app)) continue;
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
    public const double LearnedCreativeMinutes = 15.0;
    private const double LearnedAppKindMemoryDays = 45.0;
    private const int MaxUnrecognizedAppKindEntries = 64;

    private static readonly string[] StreamingNameHints =
        ["stream", "remote", "desk", "vnc", "rdp", "cast", "mirror", "share", "screen", "moonlight", "sunshine", "apollo", "parsec", "host"];

    /// <summary>Whether a process name looks like it could be a remote streaming / remote control host.</summary>
    public static bool LooksLikeStreamingHost(string? app)
    {
        var key = AppKey(app);
        return key.Length > 0 && StreamingNameHints.Any(h => key.Contains(h, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Normalizes GSMTC <c>SourceAppId</c> AUMIDs (stripping <c>_PackageHash!AppId</c>) into a clean app key.</summary>
    public static string NormalizeGsmtcAppKey(string? sourceAppId)
    {
        if (string.IsNullOrWhiteSpace(sourceAppId))
        {
            return string.Empty;
        }
        var trimmed = sourceAppId.Trim();
        var bangIdx = trimmed.IndexOf('!');
        if (bangIdx > 0)
        {
            trimmed = trimmed[..bangIdx];
        }
        var underscoreIdx = trimmed.LastIndexOf('_');
        if (underscoreIdx > 0)
        {
            var suffix = trimmed.AsSpan(underscoreIdx + 1);
            if (suffix.Length is >= 8 and <= 16)
            {
                var allAlphaNum = true;
                for (var i = 0; i < suffix.Length; i++)
                {
                    if (!char.IsLetterOrDigit(suffix[i]))
                    {
                        allAlphaNum = false;
                        break;
                    }
                }
                if (allAlphaNum)
                {
                    trimmed = trimmed[..underscoreIdx];
                }
            }
        }
        return AppKey(trimmed);
    }

    private static LearnedAppKindRecord CopyAppKind(LearnedAppKindRecord r) => new()
    {
        GameMinutes = r.GameMinutes,
        GameDays = r.GameDays,
        LastGameDay = r.LastGameDay,
        VideoMinutes = r.VideoMinutes,
        StreamMinutes = r.StreamMinutes,
        StreamOccasions = r.StreamOccasions,
        LastStreamUtc = r.LastStreamUtc,
        CreativeMinutes = r.CreativeMinutes,
        SuppressedKinds = r.SuppressedKinds,
        LastSeenUtc = r.LastSeenUtc
    };

    private static void DecayAppKindRecord(LearnedAppKindRecord rec, DateTimeOffset nowUtc)
    {
        if (rec.LastSeenUtc != default && nowUtc - rec.LastSeenUtc >= TimeSpan.FromHours(1))
        {
            var days = (nowUtc - rec.LastSeenUtc).TotalDays;
            var f = Math.Exp(-days / LearnedAppKindMemoryDays);
            rec.GameMinutes *= f;
            rec.VideoMinutes *= f;
            rec.StreamMinutes *= f;
            rec.CreativeMinutes *= f;
        }
        if (nowUtc > rec.LastSeenUtc)
        {
            rec.LastSeenUtc = nowUtc;
        }
    }

    private LearnedAppKindRecord AppKind(string key, DateTimeOffset nowUtc)
    {
        _state.EnsureRoutinesNormalized();
        if (!_state.LearnedAppKinds.TryGetValue(key, out var rec))
        {
            _state.LearnedAppKinds[key] = rec = new LearnedAppKindRecord();
        }
        DecayAppKindRecord(rec, nowUtc);
        _state.LastSavedUtc = nowUtc;
        return rec;
    }

    public const int AppEntryRetentionDays = 90;

    /// <summary>
    /// Prunes app-specific learned entries (<c>AppHabits</c>, <c>AppCare</c>, <c>LearnedAppKinds</c>, <c>RecurringJobs</c>)
    /// unused for <paramref name="maxUnusedDays"/> or more days without touching core baselines or undo history.
    /// </summary>
    public int PruneUnusedAppEntries(DateTimeOffset nowUtc, int maxUnusedDays = AppEntryRetentionDays)
    {
        _state.EnsureRoutinesNormalized();
        var cutoff = nowUtc - TimeSpan.FromDays(Math.Max(1, maxUnusedDays));
        var removed = 0;

        foreach (var (key, rec) in _state.AppHabits.ToList())
        {
            var last = MaxUtc(rec.LastUpdatedUtc, MaxUtc(rec.PatienceUpdatedUtc, rec.DisplayPatienceUpdatedUtc));
            if (last != default && last <= cutoff && _state.AppHabits.Remove(key))
            {
                removed++;
            }
        }

        foreach (var (key, rec) in _state.AppCare.ToList())
        {
            if (rec.LastUpdatedUtc != default && rec.LastUpdatedUtc <= cutoff && _state.AppCare.Remove(key))
            {
                removed++;
            }
        }

        foreach (var (key, rec) in _state.LearnedAppKinds.ToList())
        {
            if (rec is null)
            {
                _state.LearnedAppKinds.Remove(key);
                continue;
            }
            if (rec.SuppressedKinds != ActivityFlags.Normal)
            {
                continue;
            }
            var last = MaxUtc(rec.LastSeenUtc, rec.LastStreamUtc);
            if (last != default && last <= cutoff && _state.LearnedAppKinds.Remove(key))
            {
                removed++;
            }
        }

        foreach (var (key, rec) in _state.RecurringJobs.ToList())
        {
            rec.StartsUtc.RemoveAll(t => t <= cutoff);
            if (rec.StartsUtc.Count == 0 && _state.RecurringJobs.Remove(key))
            {
                removed++;
            }
        }

        if (removed > 0)
        {
            _state.LastSavedUtc = nowUtc;
        }
        return removed;
    }

    private static DateTimeOffset MaxUtc(DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;

    /// <summary>
    /// Compares <paramref name="currentHardwareHash"/> against the persisted hash; on hardware or standby-mode
    /// change, partially softens signal baseline maturity so quiet/work floors re-adapt quickly without wiping
    /// user <c>AppCare</c> verdicts, app habits, or <c>LearnedAdjustments</c> undo history.
    /// </summary>
    public bool ApplyHardwareCapabilityHash(string? currentHardwareHash, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(currentHardwareHash))
        {
            return false;
        }

        _state.EnsureRoutinesNormalized();
        if (string.IsNullOrWhiteSpace(_state.HardwareCapabilityHash))
        {
            _state.HardwareCapabilityHash = currentHardwareHash;
            return false;
        }

        if (string.Equals(_state.HardwareCapabilityHash, currentHardwareHash, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        SoftenSignalMap(_state.Signals, nowUtc);
        SoftenSignalMap(_state.BatterySignals, nowUtc);
        SoftenSignalMap(_state.ContextSignals, nowUtc);
        _state.HardwareCapabilityHash = currentHardwareHash;
        _state.LastSavedUtc = nowUtc;
        _pendingAdaptationNotes.Add("Hardware or standby capability change detected — softened signal baseline maturity for fast re-tuning while keeping your App Care and undo history.");
        return true;
    }

    private void SoftenSignalMap(Dictionary<string, SignalBaselineRecord> map, DateTimeOffset nowUtc)
    {
        foreach (var rec in map.Values)
        {
            rec.QuietSampleMinutes = Math.Min(rec.QuietSampleMinutes * 0.25, 8.0);
            rec.WorkSampleMinutes = Math.Min(rec.WorkSampleMinutes * 0.25, 5.0);
            rec.IsPruned = false;
            rec.PrunedNoiseReference = 0;
            rec.ConsecutiveNoisyQuietMinutes = 0;
            rec.ConsecutiveCalmQuietMinutes = 0;
            rec.ReliabilityWeight = Math.Max(rec.ReliabilityWeight, GetNominalWeight(rec.SignalKey) * 0.75);
            rec.LastUpdatedUtc = nowUtc;
        }
    }

    /// <summary>Prunes stale low-minute unrecognized entries so transient utilities never accumulate unboundedly.</summary>
    public int PruneStaleAppKinds(DateTimeOffset nowUtc)
    {
        _state.EnsureRoutinesNormalized();
        if (_state.LearnedAppKinds.Count == 0)
        {
            return 0;
        }

        var removed = 0;
        var staleCutoff = nowUtc.AddDays(-14);
        var unrecognized = new List<(string Key, DateTimeOffset LastSeen)>();

        foreach (var (key, rec) in _state.LearnedAppKinds.ToList())
        {
            if (IsSelfProcess(key) || IsOsHostNonPromotionProcess(key))
            {
                _state.LearnedAppKinds.Remove(key);
                removed++;
                continue;
            }
            var isRecognized = IsLearnedGame(key) || IsLearnedVideoApp(key) || IsLearnedStreamingHost(key) || IsLearnedCreativeApp(key);
            if (isRecognized || rec.SuppressedKinds != ActivityFlags.Normal)
            {
                continue;
            }
            var totalMin = rec.GameMinutes + rec.VideoMinutes + rec.StreamMinutes + rec.CreativeMinutes;
            if (rec.LastSeenUtc != default && rec.LastSeenUtc < staleCutoff && totalMin < 2.0)
            {
                _state.LearnedAppKinds.Remove(key);
                removed++;
            }
            else
            {
                unrecognized.Add((key, rec.LastSeenUtc));
            }
        }

        if (unrecognized.Count > MaxUnrecognizedAppKindEntries)
        {
            unrecognized.Sort((a, b) => a.LastSeen.CompareTo(b.LastSeen));
            var excess = unrecognized.Count - MaxUnrecognizedAppKindEntries;
            for (var i = 0; i < excess; i++)
            {
                if (_state.LearnedAppKinds.Remove(unrecognized[i].Key))
                {
                    removed++;
                }
            }
        }

        return removed;
    }

    /// <summary>
    /// One tick of behaviour: an app playing like a game, playing/decoding video, streaming out remotely,
    /// or performing sustained creative/dev work. Newly recognized apps are logged in <c>Learned From You</c>.
    /// </summary>
    public void ObserveAppBehaviour(
        DateTimeOffset nowUtc,
        double elapsedMinutes,
        string? gameLikeApp,
        string? videoApp,
        string? streamingApp,
        string? creativeApp = null)
    {
        if (!double.IsFinite(elapsedMinutes) || elapsedMinutes <= 0)
        {
            return;
        }
        var dt = Math.Clamp(elapsedMinutes, 0.0, 1.0);

        static bool IsEligible(string key) =>
            key.Length > 0 && !IsSelfProcess(key) && !IsOsHostNonPromotionProcess(key);

        void RecordRecognitionTransition(string key, string activityLabel, ActivityFlags kind, LearnedAppKindRecord? beforeSnapshot)
        {
            NoteLearned(new LearnedAdjustment
            {
                AtUtc = nowUtc,
                Kind = LearnedAdjustmentKind.AppActivity,
                Subject = key,
                Description = $"Recognized {key} as a {activityLabel} from how you use it",
                BeforeAppKind = beforeSnapshot,
                AppActivityKind = kind
            });
        }

        if (AppKey(gameLikeApp) is var g && IsEligible(g))
        {
            _state.EnsureRoutinesNormalized();
            var hadBefore = _state.LearnedAppKinds.TryGetValue(g, out var prevRec);
            if (!hadBefore || (prevRec!.SuppressedKinds & ActivityFlags.Gaming) == 0)
            {
                var beforeSnapshot = hadBefore ? CopyAppKind(prevRec!) : null;
                var wasGame = IsLearnedGame(g);
                var rec = AppKind(g, nowUtc);
                rec.GameMinutes += dt;
                var day = (int)(nowUtc.ToLocalTime().AddHours(-DayStartsAtHour).Date - DateTime.UnixEpoch.Date).TotalDays;
                if (day > rec.LastGameDay)
                {
                    rec.LastGameDay = day;
                    rec.GameDays++;
                }
                if (!wasGame && IsLearnedGame(g))
                {
                    RecordRecognitionTransition(g, "game", ActivityFlags.Gaming, beforeSnapshot);
                }
            }
        }
        if (AppKey(videoApp) is var v && IsEligible(v))
        {
            _state.EnsureRoutinesNormalized();
            var hadBefore = _state.LearnedAppKinds.TryGetValue(v, out var prevRec);
            if (!hadBefore || (prevRec!.SuppressedKinds & ActivityFlags.WatchingVideo) == 0)
            {
                var beforeSnapshot = hadBefore ? CopyAppKind(prevRec!) : null;
                var wasVideo = IsLearnedVideoApp(v);
                AppKind(v, nowUtc).VideoMinutes += dt;
                if (!wasVideo && IsLearnedVideoApp(v))
                {
                    RecordRecognitionTransition(v, "video player", ActivityFlags.WatchingVideo, beforeSnapshot);
                }
            }
        }
        if (AppKey(streamingApp) is var s && IsEligible(s))
        {
            _state.EnsureRoutinesNormalized();
            var hadBefore = _state.LearnedAppKinds.TryGetValue(s, out var prevRec);
            if (!hadBefore || (prevRec!.SuppressedKinds & ActivityFlags.Remote) == 0)
            {
                var beforeSnapshot = hadBefore ? CopyAppKind(prevRec!) : null;
                var wasStream = IsLearnedStreamingHost(s);
                var rec = AppKind(s, nowUtc);
                if (rec.LastStreamUtc == default || nowUtc - rec.LastStreamUtc > TimeSpan.FromMinutes(30))
                {
                    rec.StreamOccasions++;
                }
                rec.LastStreamUtc = nowUtc;
                rec.StreamMinutes += dt;
                if (!wasStream && IsLearnedStreamingHost(s))
                {
                    RecordRecognitionTransition(s, "streaming host", ActivityFlags.Remote, beforeSnapshot);
                }
            }
        }
        if (AppKey(creativeApp) is var c && IsEligible(c))
        {
            _state.EnsureRoutinesNormalized();
            var hadBefore = _state.LearnedAppKinds.TryGetValue(c, out var prevRec);
            if (!hadBefore || (prevRec!.SuppressedKinds & ActivityFlags.Creating) == 0)
            {
                var beforeSnapshot = hadBefore ? CopyAppKind(prevRec!) : null;
                var wasCreative = IsLearnedCreativeApp(c);
                AppKind(c, nowUtc).CreativeMinutes += dt;
                if (!wasCreative && IsLearnedCreativeApp(c))
                {
                    RecordRecognitionTransition(c, "creative/dev tool", ActivityFlags.Creating, beforeSnapshot);
                }
            }
        }

        if (_state.LearnedAppKinds.Count > MaxUnrecognizedAppKindEntries)
        {
            PruneStaleAppKinds(nowUtc);
        }
    }

    public bool IsLearnedGame(string? app) =>
        AppKey(app) is { Length: > 0 } k && _state.LearnedAppKinds.TryGetValue(k, out var r)
        && (r.SuppressedKinds & ActivityFlags.Gaming) == 0
        && r.GameMinutes >= LearnedGameMinutes && r.GameDays >= LearnedGameDays;

    public bool IsLearnedVideoApp(string? app) =>
        AppKey(app) is { Length: > 0 } k && _state.LearnedAppKinds.TryGetValue(k, out var r)
        && (r.SuppressedKinds & ActivityFlags.WatchingVideo) == 0
        && r.VideoMinutes >= LearnedVideoMinutes;

    public bool IsLearnedStreamingHost(string? app) =>
        AppKey(app) is { Length: > 0 } k && _state.LearnedAppKinds.TryGetValue(k, out var r)
        && (r.SuppressedKinds & ActivityFlags.Remote) == 0
        && r.StreamMinutes >= LearnedStreamMinutes && r.StreamOccasions >= LearnedStreamOccasions;

    public bool IsLearnedCreativeApp(string? app) =>
        AppKey(app) is { Length: > 0 } k && _state.LearnedAppKinds.TryGetValue(k, out var r)
        && (r.SuppressedKinds & ActivityFlags.Creating) == 0
        && r.CreativeMinutes >= LearnedCreativeMinutes;

    public bool IsActivitySuppressedForApp(string? app, ActivityFlags flag) =>
        AppKey(app) is { Length: > 0 } k
        && _state.LearnedAppKinds.TryGetValue(k, out var r)
        && (r.SuppressedKinds & flag) != 0;

    /// <summary>Returns the parent <see cref="ActivityFlags"/> learned for an app from behavioral recognition (or <see cref="ActivityFlags.Normal"/>).</summary>
    public ActivityFlags GetLearnedActivityForApp(string? app)
    {
        var key = AppKey(app);
        if (key.Length == 0 || IsSelfProcess(key))
        {
            return ActivityFlags.Normal;
        }
        var flags = ActivityFlags.Normal;
        if (IsLearnedGame(key)) flags |= ActivityFlags.Gaming;
        if (IsLearnedVideoApp(key)) flags |= ActivityFlags.WatchingVideo;
        if (IsLearnedStreamingHost(key)) flags |= ActivityFlags.Remote;
        if (IsLearnedCreativeApp(key)
            || (ActivityClassifier.IsKnownCreativeProcess(key) && !IsActivitySuppressedForApp(key, ActivityFlags.Creating)))
        {
            flags |= ActivityFlags.Creating;
        }
        return flags;
    }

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
        if (key.Length == 0 || IsSelfProcess(key) || !_state.AppHabits.TryGetValue(key, out var rec) || rec.PatienceMinutes <= 0)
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
        if (key.Length == 0 || IsSelfProcess(key) || !_state.AppHabits.TryGetValue(key, out var rec) || rec.DisplayPatienceMinutes <= 0)
        {
            return 0.0;
        }
        var days = Math.Max(0.0, (nowUtc - rec.DisplayPatienceUpdatedUtc).TotalDays);
        return rec.DisplayPatienceMinutes * Math.Exp(-days / AppHabitMemoryDays);
    }

    /// <summary>
    /// Passive feedback about a display-off with <paramref name="app"/> in front: input within seconds means it was too
    /// soon (more patience scaled by <paramref name="weight"/>); otherwise a little patience is given back. Returns the new patience.
    /// </summary>
    public double RecordAppDisplayOutcome(string? app, bool premature, DateTimeOffset nowUtc, double weight = 1.0)
    {
        var key = AppKey(app);
        if (key.Length == 0 || IsSelfProcess(key))
        {
            return 0.0;
        }
        if (!double.IsFinite(weight))
        {
            return GetAppDisplayPatienceMinutes(key, nowUtc);
        }
        var current = GetAppDisplayPatienceMinutes(key, nowUtc);
        var scale = Math.Clamp(weight, 0.0, 1.0);
        if (premature && scale <= 0.0)
        {
            return current;
        }
        if (!premature && current <= 0.0)
        {
            return 0.0;
        }
        var rec = AppHabit(key, nowUtc);
        var (beforeValue, beforeUtc) = (rec.DisplayPatienceMinutes, rec.DisplayPatienceUpdatedUtc);
        rec.DisplayPatienceMinutes = premature
            ? Math.Min(MaxAppDisplayPatienceMinutes, current + AppDisplayPatienceStepMinutes * scale)
            : Math.Max(0.0, current - AppDisplayPatienceStepMinutes * 0.2);
        rec.DisplayPatienceUpdatedUtc = nowUtc;
        if (premature && rec.DisplayPatienceMinutes - current >= 0.25)
        {
            NoteLearned(new LearnedAdjustment
            {
                AtUtc = nowUtc,
                Kind = LearnedAdjustmentKind.AppDisplayPatience,
                Subject = key,
                Description = $"You woke the screen right after it turned off with {key} in front: screen now stays on {FormatPatienceDurationPlain(rec.DisplayPatienceMinutes)} longer with {key} in front",
                BeforeValue = beforeValue,
                BeforeUpdatedUtc = beforeUtc
            });
        }
        return rec.DisplayPatienceMinutes;
    }

    /// <summary>
    /// Passive feedback about a sleep that happened with <paramref name="app"/> in front: you came straight back and
    /// used the PC (too soon: more patience scaled by regret), or the sleep stood (a little less). Returns the new patience.
    /// </summary>
    public double RecordAppSleepOutcome(string? app, bool cameStraightBack, DateTimeOffset nowUtc, double regretScale = 1.0)
    {
        var key = AppKey(app);
        if (key.Length == 0 || IsSelfProcess(key))
        {
            return 0.0;
        }
        if (!double.IsFinite(regretScale))
        {
            return GetAppPatienceMinutes(key, nowUtc);
        }
        var current = GetAppPatienceMinutes(key, nowUtc);
        var rec = AppHabit(key, nowUtc);
        var (beforeValue, beforeUtc) = (rec.PatienceMinutes, rec.PatienceUpdatedUtc);
        var scale = Math.Clamp(regretScale, 0.0, 1.0);
        if (cameStraightBack)
        {
            if (scale <= 0.0)
            {
                return current;
            }
            rec.PatienceMinutes = Math.Min(MaxAppPatienceMinutes, current + AppPatienceStepMinutes * scale);
        }
        else
        {
            rec.PatienceMinutes = Math.Max(0.0, current - AppPatienceStepMinutes * 0.25);
        }
        rec.PatienceUpdatedUtc = nowUtc;
        if (cameStraightBack && rec.PatienceMinutes - current >= 0.25)
        {
            NoteLearned(new LearnedAdjustment
            {
                AtUtc = nowUtc,
                Kind = LearnedAdjustmentKind.AppSleepPatience,
                Subject = key,
                Description = $"You came straight back after a sleep with {key} in front: {FormatPatiencePhrase(rec.PatienceMinutes)} when you leave {key} in front",
                BeforeValue = beforeValue,
                BeforeUpdatedUtc = beforeUtc
            });
        }
        return rec.PatienceMinutes;
    }

    public static string FormatPatienceDurationPlain(double minutes)
    {
        if (minutes < 1.0)
        {
            var secs = Math.Max(1, (int)Math.Round(minutes * 60.0));
            return $"{secs}s";
        }
        var rounded = (int)Math.Round(minutes);
        return $"{rounded} min";
    }

    public static string FormatPatiencePhrase(double minutes) =>
        minutes < 1.0
            ? $"waiting slightly longer (+{Math.Max(1, (int)Math.Round(minutes * 60.0))}s)"
            : $"waiting {(int)Math.Round(minutes)} min longer";

    /// <summary>Counter-signal for earned patience when a long, clean absence completes without premature wake objections.</summary>
    public double DecayPatienceOnCleanAbsence(string? app, TimeSpan absenceDuration, DateTimeOffset nowUtc)
    {
        if (absenceDuration < TimeSpan.FromMinutes(30))
        {
            return 0.0;
        }
        var key = AppKey(app);
        if (key.Length == 0 || IsSelfProcess(key) || !_state.AppHabits.TryGetValue(key, out var rec))
        {
            return 0.0;
        }
        var current = GetAppPatienceMinutes(key, nowUtc);
        if (current <= 0)
        {
            return 0.0;
        }
        var factor = absenceDuration >= TimeSpan.FromHours(2) ? 0.5 : 0.25;
        rec.PatienceMinutes = Math.Max(0.0, current - AppPatienceStepMinutes * factor);
        rec.PatienceUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
        return rec.PatienceMinutes;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Factorized Empirical Bayes activity & 2-state departure transition model (zero combinatorial pair buckets)
    // ------------------------------------------------------------------------------------------------------------

    private const double ActivityAwayMemoryDays = 30.0;

    private static string FlagKey(ActivityFlags singleFlag) => singleFlag switch
    {
        ActivityFlags.Normal => nameof(ActivityFlags.Normal),
        ActivityFlags.Gaming => nameof(ActivityFlags.Gaming),
        ActivityFlags.WatchingVideo => nameof(ActivityFlags.WatchingVideo),
        ActivityFlags.ListeningAudio => nameof(ActivityFlags.ListeningAudio),
        ActivityFlags.Creating => nameof(ActivityFlags.Creating),
        ActivityFlags.Call => nameof(ActivityFlags.Call),
        ActivityFlags.Remote => nameof(ActivityFlags.Remote),
        ActivityFlags.Locked => nameof(ActivityFlags.Locked),
        _ => singleFlag.ToString()
    };

    private static string TransitionKey(DepartureTransitionKind transition) => transition switch
    {
        DepartureTransitionKind.CleanExit => nameof(DepartureTransitionKind.CleanExit),
        DepartureTransitionKind.MidTask => nameof(DepartureTransitionKind.MidTask),
        _ => transition.ToString()
    };

    private static double ComputeDecayFactor(DateTimeOffset lastUpdatedUtc, DateTimeOffset nowUtc, double memoryDays) =>
        lastUpdatedUtc != default && nowUtc > lastUpdatedUtc
            ? Math.Exp(-(nowUtc - lastUpdatedUtc).TotalDays / memoryDays)
            : 1.0;

    /// <summary>
    /// Pure read-only decayed distribution computation: never mutates <paramref name="counts"/> or <c>LastUpdatedUtc</c>.
    /// </summary>
    private static double ReadDecayedDistribution(
        double[]? counts,
        DateTimeOffset lastUpdatedUtc,
        DateTimeOffset nowUtc,
        double memoryDays,
        double[] destNormalized)
    {
        var nb = AwayBuckets.Count;
        if (counts is null || counts.Length != nb)
        {
            Array.Clear(destNormalized, 0, nb);
            return 0.0;
        }

        var rawSum = 0.0;
        for (var i = 0; i < nb; i++)
        {
            var c = counts[i];
            if (double.IsFinite(c) && c > 0.0)
            {
                rawSum += c;
            }
        }
        if (rawSum <= 0.0)
        {
            Array.Clear(destNormalized, 0, nb);
            return 0.0;
        }

        var inv = 1.0 / rawSum;
        for (var i = 0; i < nb; i++)
        {
            var c = counts[i];
            destNormalized[i] = double.IsFinite(c) && c > 0.0 ? c * inv : 0.0;
        }
        return rawSum * ComputeDecayFactor(lastUpdatedUtc, nowUtc, memoryDays);
    }

    private static void ApplyActivityAwayDecay(ActivityAwayRecord rec, DateTimeOffset nowUtc)
    {
        if (rec.AwayCounts is null || rec.AwayCounts.Length != AwayBuckets.Count)
        {
            rec.AwayCounts = new double[AwayBuckets.Count];
        }
        if (rec.LastUpdatedUtc != default && nowUtc > rec.LastUpdatedUtc)
        {
            var f = Math.Exp(-(nowUtc - rec.LastUpdatedUtc).TotalDays / ActivityAwayMemoryDays);
            for (var i = 0; i < rec.AwayCounts.Length; i++)
            {
                rec.AwayCounts[i] *= f;
            }
        }
        if (nowUtc > rec.LastUpdatedUtc)
        {
            rec.LastUpdatedUtc = nowUtc;
        }
    }

    private ActivityAwayRecord ActivityAwayHabit(ActivityFlags singleFlag, DateTimeOffset nowUtc)
    {
        _state.EnsureRoutinesNormalized();
        var key = FlagKey(singleFlag);
        if (!_state.ActivityAwayHabits.TryGetValue(key, out var rec))
        {
            _state.ActivityAwayHabits[key] = rec = new ActivityAwayRecord { LastUpdatedUtc = nowUtc };
        }
        ApplyActivityAwayDecay(rec, nowUtc);
        return rec;
    }

    /// <summary>Extra minutes before display-off for a single <see cref="ActivityFlags"/> label (earned from quick-wakes, fades over ~30d).</summary>
    public double GetActivityDisplayPatienceMinutes(ActivityFlags singleFlag, DateTimeOffset nowUtc)
    {
        if (singleFlag == ActivityFlags.Locked)
        {
            return 0.0;
        }
        _state.EnsureRoutinesNormalized();
        var key = FlagKey(singleFlag);
        if (!_state.ActivityAwayHabits.TryGetValue(key, out var rec) || rec.DisplayPatienceMinutes <= 0)
        {
            return 0.0;
        }
        return rec.DisplayPatienceMinutes * ComputeDecayFactor(rec.DisplayPatienceUpdatedUtc, nowUtc, ActivityAwayMemoryDays);
    }

    /// <summary>Highest active non-Locked display-patience bonus across all flags currently active.</summary>
    public double GetMaxActivityDisplayPatienceMinutes(ActivityFlags activeFlags, DateTimeOffset nowUtc)
    {
        var max = 0.0;
        foreach (var flag in ActivityFlagsHelper.EnumerateActiveFlags(activeFlags))
        {
            if (flag == ActivityFlags.Locked)
            {
                continue;
            }
            var patience = GetActivityDisplayPatienceMinutes(flag, nowUtc);
            if (patience > max)
            {
                max = patience;
            }
        }
        return max;
    }

    /// <summary>
    /// Routes passive quick-wake feedback strictly into display patience for the active <paramref name="activeFlags"/>
    /// (excluding <see cref="ActivityFlags.Locked"/>), splitting credit across concurrent flags and emitting undoable
    /// <see cref="LearnedAdjustmentKind.ActivityDisplayPatience"/> entries. Never affects sleep patience.
    /// </summary>
    public double RecordActivityDisplayOutcome(
        ActivityFlags activeFlags,
        bool premature,
        DateTimeOffset nowUtc,
        double weight = 1.0)
    {
        var eligible = new List<ActivityFlags>();
        foreach (var flag in ActivityFlagsHelper.EnumerateActiveFlags(activeFlags))
        {
            if (flag != ActivityFlags.Locked)
            {
                eligible.Add(flag);
            }
        }
        if (eligible.Count == 0)
        {
            return 0.0;
        }

        if (!double.IsFinite(weight))
        {
            return 0.0;
        }
        var scale = Math.Clamp(weight, 0.0, 1.0);
        if (premature && scale <= 0.0)
        {
            return eligible.Max(f => GetActivityDisplayPatienceMinutes(f, nowUtc));
        }

        var maxNew = 0.0;
        var share = 1.0 / eligible.Count;
        foreach (var flag in eligible)
        {
            var key = FlagKey(flag);
            var current = GetActivityDisplayPatienceMinutes(flag, nowUtc);
            if (!premature && current <= 0.0)
            {
                continue;
            }
            var rec = ActivityAwayHabit(flag, nowUtc);
            var (beforeValue, beforeUtc) = (rec.DisplayPatienceMinutes, rec.DisplayPatienceUpdatedUtc);
            rec.DisplayPatienceMinutes = premature
                ? Math.Min(MaxAppDisplayPatienceMinutes, current + AppDisplayPatienceStepMinutes * scale * share)
                : Math.Max(0.0, current - AppDisplayPatienceStepMinutes * 0.2 * share);
            rec.DisplayPatienceUpdatedUtc = nowUtc;
            maxNew = Math.Max(maxNew, rec.DisplayPatienceMinutes);
            if (premature && rec.DisplayPatienceMinutes - current >= 0.25)
            {
                NoteLearned(new LearnedAdjustment
                {
                    AtUtc = nowUtc,
                    Kind = LearnedAdjustmentKind.ActivityDisplayPatience,
                    Subject = key,
                    Description = $"You woke the screen right after it turned off during {key}: displays now wait {FormatPatienceDurationPlain(rec.DisplayPatienceMinutes)} longer during {key}",
                    BeforeValue = beforeValue,
                    BeforeUpdatedUtc = beforeUtc
                });
            }
        }
        _state.LastSavedUtc = nowUtc;
        return maxNew;
    }

    private ActivityAwayRecord DepartureTransitionAwayHabit(DepartureTransitionKind transition, DateTimeOffset nowUtc)
    {
        _state.EnsureRoutinesNormalized();
        var key = TransitionKey(transition);
        if (!_state.DepartureTransitionAwayHabits.TryGetValue(key, out var rec))
        {
            _state.DepartureTransitionAwayHabits[key] = rec = new ActivityAwayRecord { LastUpdatedUtc = nowUtc };
        }
        ApplyActivityAwayDecay(rec, nowUtc);
        return rec;
    }

    private static double ComputeSurvivalTarget(
        double[] dist,
        double lookAheadMinutes,
        double returnProbability,
        double minMinutes,
        double maxMinutes)
    {
        var lo = Math.Max(0.5, double.IsFinite(minMinutes) ? minMinutes : 0.5);
        var hi = Math.Max(lo, double.IsFinite(maxMinutes) ? Math.Min(maxMinutes, AwayBuckets.MaxRecordedMinutes * 2.0) : AwayBuckets.MaxRecordedMinutes);
        var target = hi;
        for (var t = lo; t <= hi; t += 0.5)
        {
            var st = Survival(dist, t);
            if (st <= 1e-9 || (st - Survival(dist, t + lookAheadMinutes)) / st < returnProbability)
            {
                target = t;
                break;
            }
        }
        return Math.Clamp(target, lo, hi);
    }

    private static AwayContext MapFlagToAwayContext(ActivityFlags singleFlag) => singleFlag switch
    {
        ActivityFlags.Locked => AwayContext.Locked,
        ActivityFlags.Gaming => AwayContext.GameOpen,
        ActivityFlags.WatchingVideo or ActivityFlags.ListeningAudio => AwayContext.Media,
        _ => AwayContext.Normal
    };

    /// <summary>
    /// Computes the 2-state departure transition multiplier (<c>CleanExit</c> vs <c>MidTask</c>)
    /// using pure read-only Empirical Bayes shrinkage over observed break durations when available.
    /// Longer <c>CleanExit</c> absences relative to <c>MidTask</c> pull the multiplier toward <c>0.50</c> to sleep sooner.
    /// </summary>
    public double GetDepartureTransitionModifier(DepartureTransitionKind transition, DateTimeOffset nowUtc)
    {
        if (transition != DepartureTransitionKind.CleanExit)
        {
            return ActivityPriors.MidTaskPriorWaitMultiplier;
        }

        _state.EnsureRoutinesNormalized();
        var nb = AwayBuckets.Count;
        var distBuf = new double[nb];
        var cleanN = 0.0;
        var cleanMean = 0.0;
        if (_state.DepartureTransitionAwayHabits.TryGetValue(TransitionKey(DepartureTransitionKind.CleanExit), out var cleanRec)
            && cleanRec is not null)
        {
            cleanN = ReadDecayedDistribution(cleanRec.AwayCounts, cleanRec.LastUpdatedUtc, nowUtc, ActivityAwayMemoryDays, distBuf);
            if (cleanN > 0)
            {
                cleanMean = Quantile(distBuf, 0.5);
            }
        }

        if (cleanN <= 0)
        {
            return ActivityPriors.CleanExitPriorWaitMultiplier;
        }

        var midRef = 20.0;
        if (_state.DepartureTransitionAwayHabits.TryGetValue(TransitionKey(DepartureTransitionKind.MidTask), out var midRec)
            && midRec is not null)
        {
            var midN = ReadDecayedDistribution(midRec.AwayCounts, midRec.LastUpdatedUtc, nowUtc, ActivityAwayMemoryDays, distBuf);
            if (midN > 0)
            {
                midRef = Math.Max(4.0, Quantile(distBuf, 0.5));
            }
        }

        // Longer CleanExit absences -> smaller midRef/cleanMean ratio -> lower multiplier (sleep sooner);
        // short CleanExit absences -> ratio clamps at 1.00 (no premature speedup).
        var observedRatio = Math.Clamp(midRef / Math.Max(1.0, cleanMean), 0.50, 1.00);
        var w = cleanN / (cleanN + ActivityPriors.DepartureTransitionPriorN0);
        return Math.Clamp(w * observedRatio + (1.0 - w) * ActivityPriors.CleanExitPriorWaitMultiplier, 0.50, 1.00);
    }

    /// <summary>
    /// Pure read-only Empirical Bayes estimate for a single <see cref="ActivityFlags"/> label combining:
    /// 1) pre-seeded Activity prior with virtual strength <c>n0</c> (`6..8`) blended via true local <c>n_act / (n_act + n0)</c>;
    /// 2) Time-layer modulation gated strictly by true local <c>n_time</c> (never weekend-pooled counts);
    /// 3) App residual shrinkage over the parent Activity (<c>n_app / (n_app + AppResidualPriorN0)</c>) so unseen apps generalize on day one.
    /// </summary>
    public SingleActivityEstimate EstimateSingleActivityPolicy(
        ActivityFlags singleFlag,
        DateTimeOffset absenceStartUtc,
        double lookAheadMinutes,
        double returnProbability,
        double sleepMinMinutes,
        double sleepMaxMinutes,
        double displayMinMinutes,
        double displayMaxMinutes,
        string? app = null,
        DepartureTransitionKind departureTransition = DepartureTransitionKind.MidTask)
    {
        var depMult = GetDepartureTransitionModifier(departureTransition, absenceStartUtc);
        return EstimateSingleActivityPolicyCore(
            singleFlag,
            absenceStartUtc,
            lookAheadMinutes,
            returnProbability,
            sleepMinMinutes,
            sleepMaxMinutes,
            displayMinMinutes,
            displayMaxMinutes,
            app,
            departureTransition,
            depMult);
    }

    private SingleActivityEstimate EstimateSingleActivityPolicyCore(
        ActivityFlags singleFlag,
        DateTimeOffset absenceStartUtc,
        double lookAheadMinutes,
        double returnProbability,
        double sleepMinMinutes,
        double sleepMaxMinutes,
        double displayMinMinutes,
        double displayMaxMinutes,
        string? app,
        DepartureTransitionKind departureTransition,
        double depMult)
    {
        _state.EnsureRoutinesNormalized();
        var prior = ActivityPriors.Get(singleFlag, _state.Archetype);
        var n0 = prior.PriorStrengthN0;
        var nb = AwayBuckets.Count;

        var scratchDist = new double[nb];
        var actN = 0.0;
        if (_state.ActivityAwayHabits.TryGetValue(FlagKey(singleFlag), out var actRec) && actRec is not null)
        {
            actN = ReadDecayedDistribution(actRec.AwayCounts, actRec.LastUpdatedUtc, absenceStartUtc, ActivityAwayMemoryDays, scratchDist);
        }

        var wAct = actN > 0 ? actN / (actN + n0) : 0.0;
        var blendedDist = new double[nb];
        var sleepEstimate = prior.DefaultSleepWaitMinutes;
        var displayEstimate = prior.DefaultDisplayPatienceMinutes;

        if (actN > 0)
        {
            for (var b = 0; b < nb; b++)
            {
                blendedDist[b] = wAct * scratchDist[b] + (1.0 - wAct) * prior.PriorAwayDistribution[b];
            }
            var obsSleep = ComputeSurvivalTarget(scratchDist, lookAheadMinutes, returnProbability, sleepMinMinutes, sleepMaxMinutes);
            var obsDisplay = ComputeSurvivalTarget(scratchDist, HeuristicAutoSleepEvaluator.DisplayLookAheadMinutes, HeuristicAutoSleepEvaluator.DisplayReturnProbability, displayMinMinutes, displayMaxMinutes);
            sleepEstimate = wAct * obsSleep + (1.0 - wAct) * prior.DefaultSleepWaitMinutes;
            displayEstimate = wAct * obsDisplay + (1.0 - wAct) * prior.DefaultDisplayPatienceMinutes;
        }
        else
        {
            Array.Copy(prior.PriorAwayDistribution, blendedDist, nb);
        }

        // Factorized Time layer: strictly uses true local n (never pooled weekend counts)
        var localTimeN = 0.0;
        if (!IsRoutineDriftGuardActive(absenceStartUtc))
        {
            var local = absenceStartUtc.ToLocalTime();
            var timeSnap = AwayDistribution(RoutineDay(local), local.Hour, MapFlagToAwayContext(singleFlag), app: null);
            localTimeN = Math.Max(timeSnap.LocalEpisodes, timeSnap.DayOfWeekLocalEpisodes);
            if (localTimeN > 0 && timeSnap.Distribution.Length == nb && timeSnap.Distribution.Sum() > 0)
            {
                var timeScale = singleFlag == ActivityFlags.Normal ? 1.0 : 0.5;
                var wTime = timeScale * (localTimeN / (localTimeN + n0));
                for (var b = 0; b < nb; b++)
                {
                    blendedDist[b] = wTime * timeSnap.Distribution[b] + (1.0 - wTime) * blendedDist[b];
                }
                var timeSleep = ComputeSurvivalTarget(timeSnap.Distribution, lookAheadMinutes, returnProbability, sleepMinMinutes, sleepMaxMinutes);
                var timeDisplay = ComputeSurvivalTarget(timeSnap.Distribution, HeuristicAutoSleepEvaluator.DisplayLookAheadMinutes, HeuristicAutoSleepEvaluator.DisplayReturnProbability, displayMinMinutes, displayMaxMinutes);
                sleepEstimate = wTime * timeSleep + (1.0 - wTime) * sleepEstimate;
                displayEstimate = wTime * timeDisplay + (1.0 - wTime) * displayEstimate;
            }
        }

        // App residual shrinkage over parent Activity: unseen apps (n_app == 0) inherit 100% of parent Activity on day one
        var appN = 0.0;
        var wApp = 0.0;
        var appKey = AppKey(app);
        if (appKey.Length > 0 && !IsSelfProcess(appKey) && _state.AppHabits.TryGetValue(appKey, out var appRec) && appRec is not null)
        {
            appN = ReadDecayedDistribution(appRec.AwayCounts, appRec.LastUpdatedUtc, absenceStartUtc, AppHabitMemoryDays, scratchDist);
            if (appN > 0)
            {
                wApp = appN / (appN + ActivityPriors.AppResidualPriorN0);
                for (var b = 0; b < nb; b++)
                {
                    blendedDist[b] = wApp * scratchDist[b] + (1.0 - wApp) * blendedDist[b];
                }
                var appSleep = ComputeSurvivalTarget(scratchDist, lookAheadMinutes, returnProbability, sleepMinMinutes, sleepMaxMinutes);
                var appDisplay = ComputeSurvivalTarget(scratchDist, HeuristicAutoSleepEvaluator.DisplayLookAheadMinutes, HeuristicAutoSleepEvaluator.DisplayReturnProbability, displayMinMinutes, displayMaxMinutes);
                sleepEstimate = wApp * appSleep + (1.0 - wApp) * sleepEstimate;
                displayEstimate = wApp * appDisplay + (1.0 - wApp) * displayEstimate;
            }
        }

        if (departureTransition == DepartureTransitionKind.CleanExit)
        {
            sleepEstimate = Math.Max(1.0, sleepEstimate * depMult);
            displayEstimate = Math.Max(1.0, displayEstimate * depMult);
        }

        var activityDisplayPatience = GetActivityDisplayPatienceMinutes(singleFlag, absenceStartUtc);
        if (activityDisplayPatience > 0.0)
        {
            displayEstimate = Math.Min(displayMaxMinutes, displayEstimate + activityDisplayPatience);
        }

        return new SingleActivityEstimate(
            Flag: singleFlag,
            LocalActivityObservations: actN,
            PriorStrengthN0: n0,
            ActivityObservationWeight: wAct,
            LocalTimeObservations: localTimeN,
            LocalAppObservations: appN,
            AppObservationWeight: wApp,
            SleepWaitMinutes: sleepEstimate,
            DisplayPatienceMinutes: displayEstimate,
            BlendedAwayDistribution: blendedDist,
            SignalTrustMultipliers: prior.SignalTrustMultipliers);
    }

    private static void ApplyAppHabitDecay(AppHabitRecord rec, DateTimeOffset nowUtc)
    {
        if (rec.AwayCounts is null || rec.AwayCounts.Length != AwayBuckets.Count)
        {
            rec.AwayCounts = new double[AwayBuckets.Count];
        }
        if (rec.LastUpdatedUtc != default && nowUtc > rec.LastUpdatedUtc)
        {
            var f = Math.Exp(-(nowUtc - rec.LastUpdatedUtc).TotalDays / AppHabitMemoryDays);
            for (var i = 0; i < rec.AwayCounts.Length; i++)
            {
                rec.AwayCounts[i] *= f;
            }
        }
        if (nowUtc > rec.LastUpdatedUtc)
        {
            rec.LastUpdatedUtc = nowUtc;
        }
    }

    /// <summary>
    /// Multitasking policy composition across concurrent active flags:
    /// evaluates each single flag independently and takes the <c>max</c> sleep wait, <c>max</c> display patience,
    /// and <c>max</c> per-signal trust so concurrent activities never lose display/sleep protection or signal trust.
    /// </summary>
    public MultitaskActivityPolicy EvaluateMultitaskPolicy(
        ActivityFlags activeFlags,
        DateTimeOffset absenceStartUtc,
        double lookAheadMinutes,
        double returnProbability,
        double sleepMinMinutes,
        double sleepMaxMinutes,
        double displayMinMinutes,
        double displayMaxMinutes,
        string? app = null,
        DepartureTransitionKind departureTransition = DepartureTransitionKind.MidTask)
    {
        var depMult = GetDepartureTransitionModifier(departureTransition, absenceStartUtc);
        var components = new List<SingleActivityEstimate>(ActivityFlagsHelper.CountActiveFlags(activeFlags));
        foreach (var flag in ActivityFlagsHelper.EnumerateActiveFlags(activeFlags))
        {
            components.Add(EstimateSingleActivityPolicyCore(
                flag,
                absenceStartUtc,
                lookAheadMinutes,
                returnProbability,
                sleepMinMinutes,
                sleepMaxMinutes,
                displayMinMinutes,
                displayMaxMinutes,
                app,
                departureTransition,
                depMult));
        }

        if (components.Count == 0)
        {
            components.Add(EstimateSingleActivityPolicyCore(
                ActivityFlags.Normal,
                absenceStartUtc,
                lookAheadMinutes,
                returnProbability,
                sleepMinMinutes,
                sleepMaxMinutes,
                displayMinMinutes,
                displayMaxMinutes,
                app,
                departureTransition,
                depMult));
        }

        var maxSleep = double.MinValue;
        var maxDisplay = double.MinValue;
        for (var i = 0; i < components.Count; i++)
        {
            if (components[i].SleepWaitMinutes > maxSleep) maxSleep = components[i].SleepWaitMinutes;
            if (components[i].DisplayPatienceMinutes > maxDisplay) maxDisplay = components[i].DisplayPatienceMinutes;
        }

        IReadOnlyDictionary<string, double> composedTrust;
        if (components.Count == 1)
        {
            composedTrust = components[0].SignalTrustMultipliers;
        }
        else
        {
            var merged = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < components.Count; i++)
            {
                foreach (var (key, trust) in components[i].SignalTrustMultipliers)
                {
                    merged[key] = merged.TryGetValue(key, out var existing)
                        ? Math.Max(existing, trust)
                        : trust;
                }
            }
            composedTrust = merged;
        }

        return new MultitaskActivityPolicy(
            ActiveFlags: activeFlags,
            DepartureTransition: departureTransition,
            DepartureWaitMultiplier: depMult,
            SleepWaitMinutes: maxSleep,
            DisplayPatienceMinutes: maxDisplay,
            SignalTrustMultipliers: composedTrust,
            ComponentEstimates: components);
    }

    private static double Survival(ReadOnlySpan<double> dist, double minutes)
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
        if (IsRoutineDriftGuardActive(absenceStartUtc))
        {
            return null;
        }
        var local = absenceStartUtc.ToLocalTime();
        var snap = AwayDistribution(RoutineDay(local), local.Hour, context, AppKey(app) is { Length: > 0 } k ? k : null);
        if (snap.EffectiveEpisodes <= 0)
        {
            return null;
        }
        var dist = snap.Distribution;
        var episodes = snap.EffectiveEpisodes;
        var label = snap.Label;

        var sMin = Survival(dist, minMinutes);
        var relevant = episodes * sMin;
        if (sMin < 1e-6 || relevant < 0.5)
        {
            return null;
        }

        var safeMin = Math.Max(0.5, double.IsFinite(minMinutes) ? minMinutes : 0.5);
        var safeMax = Math.Max(safeMin, double.IsFinite(maxMinutes) ? Math.Min(maxMinutes, AwayBuckets.MaxRecordedMinutes * 2.0) : AwayBuckets.MaxRecordedMinutes);
        var target = safeMax;
        for (var t = safeMin; t <= safeMax; t += 0.5)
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
            $"Learned {what} around {label}: {backByTarget:0}% of similar ones (~{relevant:0}) ended within {target:0.#}m, so waiting {target:0.#}m",
            snap.LocalEpisodes);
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
        var (dtLayer, dowLayer) = BuildRoutineLayerViews(day, DayTypeTrustMinutes, DayOfWeekTrustMinutes);
        var assessment = AssessHourDirect(hour, CombinedRoutine, day, dtLayer, dowLayer, hasLayers: true, kind, useRecent ? RecentPair(day) : null, useRecent ? RecentDayPair(day) : null);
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

    /// <summary>You objected to a media cutoff (a long movie, a long playlist): wait longer from now on (scaled by regret). Returns the new extra wait.</summary>
    public double AddMediaPatience(DateTimeOffset nowUtc, double regretScale = 1.0)
    {
        if (!double.IsFinite(regretScale))
        {
            return GetMediaPatienceMinutes(nowUtc);
        }
        var current = GetMediaPatienceMinutes(nowUtc);
        var scale = Math.Clamp(regretScale, 0.0, 1.0);
        if (scale <= 0.0)
        {
            return current;
        }
        var (beforeValue, beforeUtc) = (_state.MediaPatienceMinutes, _state.MediaPatienceUpdatedUtc);
        _state.MediaPatienceMinutes = Math.Min(MaxMediaPatienceMinutes, current + MediaPatienceStepMinutes * scale);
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

    /// <summary>Gently decay earned media patience when an absence after media cutoff completes cleanly.</summary>
    public double DecayMediaPatienceOnCleanSleep(DateTimeOffset nowUtc, double stepMinutes = MediaPatienceStepMinutes * 0.25)
    {
        var current = GetMediaPatienceMinutes(nowUtc);
        if (current <= 0 || stepMinutes <= 0)
        {
            return current;
        }
        _state.MediaPatienceMinutes = Math.Max(0.0, current - stepMinutes);
        _state.MediaPatienceUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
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
    public double GetEffectiveWeight(
        string signalKey,
        DateTimeOffset nowUtc,
        BaselinePowerContext power = BaselinePowerContext.Ac,
        PhysicalDisplayContext display = PhysicalDisplayContext.ExternalMonitorConnected)
    {
        var rec = GetRecord(signalKey, power, display);
        var canonical = GetRecord(signalKey, BaselinePowerContext.Ac, PhysicalDisplayContext.ExternalMonitorConnected);
        return rec.ReliabilityWeight * RelaxedFeedbackMultiplier(canonical, nowUtc);
    }

    /// <summary>
    /// Adjusts trust in signals that were busy around a sleep decision, splitting feedback across concurrent signals
    /// proportionally (total weight sums to 1.0) and scaling by regret.
    /// </summary>
    public IReadOnlyList<string> RecordSignalFeedback(
        IEnumerable<string> signalKeys,
        bool cared,
        DateTimeOffset nowUtc,
        double regretScale = 1.0) =>
        RecordSignalFeedback(
            signalKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(k => k, _ => 1.0, StringComparer.OrdinalIgnoreCase),
            cared,
            nowUtc,
            regretScale);

    /// <summary>
    /// Adjusts trust in signals that were busy around a sleep decision, proportionally weighted by
    /// <paramref name="activityByKey"/> and sum-normalized across concurrent active signals so one objection cannot
    /// shotgun-boost multiple signals at full step size simultaneously.
    /// </summary>
    public IReadOnlyList<string> RecordSignalFeedback(
        IReadOnlyDictionary<string, double> activityByKey,
        bool cared,
        DateTimeOffset nowUtc,
        double regretScale = 1.0)
    {
        var notes = new List<string>();
        if (!double.IsFinite(regretScale))
        {
            return notes;
        }
        var scale = Math.Clamp(regretScale, 0.0, 1.0);
        if (scale <= 0.0)
        {
            return notes;
        }

        var known = activityByKey
            .Where(kv => BoundsByKey.ContainsKey(kv.Key) && double.IsFinite(kv.Value) && kv.Value > 0.0)
            .ToList();
        var totalActivity = known.Sum(kv => kv.Value);
        if (totalActivity <= 0.0)
        {
            return notes;
        }

        foreach (var (key, activity) in known)
        {
            var rec = GetRecord(key);
            var (storedBefore, storedBeforeUtc) = (rec.FeedbackMultiplier, rec.LastFeedbackUtc);
            var before = RelaxedFeedbackMultiplier(rec, nowUtc);
            var share = Math.Clamp(activity / totalActivity, 0.0, 1.0);

            rec.FeedbackMultiplier = Math.Clamp(
                before + (cared ? 0.10 : -0.05) * share * scale,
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
    // Apps: which background work you care about, OS hosts, self-exclusion, and VM work hosts
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Generic OS, security, telemetry, and system host processes that must never be promoted into positive App Care.</summary>
    public static readonly IReadOnlySet<string> OsHostNonPromotionProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "svchost", "system", "idle", "taskmgr", "wmiprvse", "searchindexer",
        "runtimebroker", "csrss", "dwm", "conhost", "dllhost", "backgroundtaskhost",
        "msmpeng", "phoneexperiencehost", "dxdiag"
    };

    /// <summary>WakeGuard's own process names excluded from Breaks by app and App Care to prevent self-observation.</summary>
    public static readonly IReadOnlySet<string> SelfProcessNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "wakeguard", "wakeguard.app"
    };

    /// <summary>VM, container, and WSL host processes recognized as first-class unattended work hosts when actively working.</summary>
    public static readonly IReadOnlySet<string> VmWorkHostProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "vmmem", "vmmemwsl", "vmwp", "dockerd", "com.docker.backend", "virtualboxvm", "vmware-vmx"
    };

    public static bool IsOsHostNonPromotionProcess(string? nameOrPath)
    {
        var key = AppKey(nameOrPath);
        return key.Length > 0 && OsHostNonPromotionProcesses.Contains(key);
    }

    public static bool IsSelfProcess(string? nameOrPath)
    {
        var key = AppKey(nameOrPath);
        return key.Length > 0 && SelfProcessNames.Contains(key);
    }

    public static bool IsVmWorkHost(string? nameOrPath)
    {
        var key = AppKey(nameOrPath);
        return key.Length > 0 && VmWorkHostProcesses.Contains(key);
    }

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
    /// Equal-weight overload for tests and direct callers; splits blame evenly across concurrent apps
    /// and scales by <paramref name="regretScale"/>.
    /// </summary>
    public IReadOnlyList<string> RecordAppFeedback(
        IEnumerable<string> apps,
        bool cared,
        DateTimeOffset nowUtc,
        double regretScale = 1.0)
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in apps)
        {
            var key = AppKey(raw);
            if (key.Length > 0)
            {
                map[key] = 1.0;
            }
        }
        return RecordAppFeedback(map, cared, nowUtc, regretScale);
    }

    /// <summary>
    /// Feedback about apps busy during an absence around a sleep decision. <paramref name="cared"/>: you came straight
    /// back or cancelled (strong evidence, proportional by absence duration, sum-normalized across concurrent apps).
    /// Generic OS hosts are never promoted into positive App Care; WakeGuard itself is always excluded; VM work hosts
    /// are never demoted into Background noise.
    /// </summary>
    public IReadOnlyList<string> RecordAppFeedback(
        IReadOnlyDictionary<string, double> durationByApp,
        bool cared,
        DateTimeOffset nowUtc,
        double regretScale = 1.0)
    {
        var changed = new List<string>();
        if (!double.IsFinite(regretScale))
        {
            return changed;
        }
        var scale = Math.Clamp(regretScale, 0.0, 1.0);
        if (scale <= 0.0)
        {
            return changed;
        }

        var eligible = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawApp, weight) in durationByApp)
        {
            if (!double.IsFinite(weight) || weight <= 0.0)
            {
                continue;
            }
            var app = AppKey(rawApp);
            if (app.Length == 0 || IsSelfProcess(app))
            {
                continue;
            }
            if (cared && IsOsHostNonPromotionProcess(app))
            {
                continue;
            }
            if (!cared && IsVmWorkHost(app))
            {
                continue;
            }
            eligible[app] = (eligible.TryGetValue(app, out var existing) ? existing : 0.0) + weight;
        }

        var totalWeight = eligible.Values.Sum();
        if (totalWeight <= 0.0)
        {
            return changed;
        }

        foreach (var (app, weight) in eligible)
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

            var before = VerdictForApp(app, rec);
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

            var share = Math.Clamp(weight / totalWeight, 0.0, 1.0);
            if (cared) rec.Care += 1.0 * share * scale;
            else rec.Ignore += 0.5 * share * scale;

            var after = VerdictForApp(app, rec);
            if (after != before)
            {
                changed.Add(app);
                NoteLearned(new LearnedAdjustment
                {
                    AtUtc = nowUtc,
                    Kind = LearnedAdjustmentKind.AppCare,
                    Subject = app,
                    Description = DescribeAppCare(app, after),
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
    public const int MaxLearningChangeEvents = 45;

    // Guards the lesson list and plain-English change feed, which the UI reads while the sleep loop adds to them
    private readonly object _learnedGate = new();

    internal static void SortAndTrimLearnedAdjustments(List<LearnedAdjustment> list)
    {
        if (list.Count > 1)
        {
            var sorted = list
                .Select((item, idx) => (item, idx))
                .OrderBy(t => t.item.AtUtc)
                .ThenBy(t => t.idx)
                .Select(t => t.item)
                .ToList();
            list.Clear();
            list.AddRange(sorted);
        }
        if (list.Count > MaxLearnedAdjustments)
        {
            list.RemoveRange(0, list.Count - MaxLearnedAdjustments);
        }
    }

    internal static void SortAndTrimRecentLearningChanges(List<LearningChangeEvent> list)
    {
        if (list.Count > 1)
        {
            var sorted = list
                .Select((item, idx) => (item, idx))
                .OrderBy(t => t.item.AtUtc)
                .ThenBy(t => t.idx)
                .Select(t => t.item)
                .ToList();
            list.Clear();
            list.AddRange(sorted);
        }
        if (list.Count > MaxLearningChangeEvents)
        {
            list.RemoveRange(0, list.Count - MaxLearningChangeEvents);
        }
    }

    private void NoteLearned(LearnedAdjustment adjustment)
    {
        lock (_learnedGate)
        {
            _state.LearnedAdjustments ??= [];
            _state.LearnedAdjustments.Add(adjustment);
            SortAndTrimLearnedAdjustments(_state.LearnedAdjustments);

            _state.RecentLearningChanges ??= [];
            _state.RecentLearningChanges.Add(BuildLearningChangeEvent(adjustment));
            SortAndTrimRecentLearningChanges(_state.RecentLearningChanges);
        }
    }

    public void NoteLearningChange(string categoryLabel, string title, string plainReason, DateTimeOffset atUtc)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return;
        }
        lock (_learnedGate)
        {
            _state.RecentLearningChanges ??= [];
            _state.RecentLearningChanges.Add(new LearningChangeEvent
            {
                AtUtc = atUtc,
                CategoryLabel = categoryLabel,
                Title = title.Trim(),
                PlainReason = plainReason.Trim()
            });
            SortAndTrimRecentLearningChanges(_state.RecentLearningChanges);
        }
    }

    /// <summary>Recent plain-English habit and baseline updates, newest first.</summary>
    public IReadOnlyList<LearningChangeEvent> GetRecentLearningChanges()
    {
        lock (_learnedGate)
        {
            var list = _state.RecentLearningChanges ?? [];
            return list
                .Select((item, idx) => (item, idx))
                .OrderByDescending(t => t.item.AtUtc)
                .ThenByDescending(t => t.idx)
                .Select(t => t.item)
                .ToList();
        }
    }

    internal static LearningChangeEvent BuildLearningChangeEvent(LearnedAdjustment adj)
    {
        var (category, title) = adj.Kind switch
        {
            LearnedAdjustmentKind.AppSleepPatience => ("Wait time", $"Adjusted sleep wait for {FriendlySubject(adj.Subject)}"),
            LearnedAdjustmentKind.AppDisplayPatience => ("Screen timer", $"Adjusted screen-off wait for {FriendlySubject(adj.Subject)}"),
            LearnedAdjustmentKind.ActivityDisplayPatience => ("Screen timer", $"Adjusted screen-off wait during {adj.Subject.ToLowerInvariant()}"),
            LearnedAdjustmentKind.MediaPatience => ("Media", "Adjusted patience for media playback"),
            LearnedAdjustmentKind.HibernateCaution => ("Battery", "Adjusted hibernate caution on battery"),
            LearnedAdjustmentKind.AppActivity => ("Recognized app", $"Recognized {FriendlySubject(adj.Subject)}"),
            LearnedAdjustmentKind.AppCare => ("Background app", $"Updated priority for {FriendlySubject(adj.Subject)}"),
            LearnedAdjustmentKind.SignalTrust => ("Background sensor", $"Adjusted trust for {FormatSignalFriendlyName(adj.Subject)}"),
            LearnedAdjustmentKind.WakelockAutoIgnore => ("Ignored lock", $"Started ignoring silent lock from {FriendlySubject(adj.WakelockCanonicalKey ?? adj.Subject)}"),
            _ => ("Habit update", "Updated learned habit")
        };

        return new LearningChangeEvent
        {
            Id = $"adj:{adj.Id}",
            AtUtc = adj.AtUtc,
            CategoryLabel = category,
            Title = title,
            PlainReason = adj.Description.TrimEnd('.') + ".",
            ReversibleAdjustmentId = adj.Id,
            IsIgnoreAction = adj.Kind == LearnedAdjustmentKind.AppActivity
        };
    }

    private static string FriendlySubject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "this app";
        }
        var trimmed = raw.Trim();
        var colon = trimmed.IndexOf(':');
        if (colon >= 0 && colon + 1 < trimmed.Length)
        {
            trimmed = trimmed[(colon + 1)..];
        }
        var slash = trimmed.LastIndexOfAny(['\\', '/']);
        if (slash >= 0 && slash + 1 < trimmed.Length)
        {
            trimmed = trimmed[(slash + 1)..];
        }
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 4)
        {
            trimmed = trimmed[..^4];
        }
        return trimmed;
    }

    private static string FormatSignalFriendlyName(string key) => key switch
    {
        KeyCpu => "CPU",
        KeyGpu => "GPU",
        KeyDiskIo => "Disk",
        KeyNetworkDown => "Download",
        KeyNetworkUp => "Upload",
        KeyNetwork => "Network",
        _ => key
    };

    /// <summary>Recent lessons learned from your reactions, newest first.</summary>
    public IReadOnlyList<LearnedAdjustment> GetLearnedAdjustments()
    {
        lock (_learnedGate)
        {
            var list = _state.LearnedAdjustments ?? [];
            return list
                .Select((item, idx) => (item, idx))
                .OrderByDescending(t => t.item.AtUtc)
                .ThenByDescending(t => t.idx)
                .Select(t => t.item)
                .ToList();
        }
    }

    /// <summary>
    /// Undoes a lesson: puts back what it replaced. Later lessons about the same thing were built on it, so they are
    /// undone with it. Returns the lessons removed (the requested one first), or an empty list if it is no longer listed.
    /// </summary>
    public IReadOnlyList<LearnedAdjustment> UndoLearnedAdjustment(string id, DateTimeOffset nowUtc)
    {
        List<LearnedAdjustment> undone;
        List<LearningChangeEvent> removedChanges = [];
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
                .Where(a => a.Kind == target.Kind
                            && string.Equals(a.Subject, target.Subject, StringComparison.OrdinalIgnoreCase)
                            && (target.Kind != LearnedAdjustmentKind.AppActivity
                                || target.AppActivityKind == ActivityFlags.Normal
                                || a.AppActivityKind == ActivityFlags.Normal
                                || (a.AppActivityKind & target.AppActivityKind) != 0))
                .ToList();
            list.RemoveAll(undone.Contains);
            if (_state.RecentLearningChanges is { Count: > 0 } changes)
            {
                var undoneIds = new HashSet<string>(undone.Select(u => u.Id), StringComparer.OrdinalIgnoreCase);
                removedChanges = changes
                    .Where(e => e.ReversibleAdjustmentId is not null && undoneIds.Contains(e.ReversibleAdjustmentId))
                    .ToList();
                changes.RemoveAll(e => e.ReversibleAdjustmentId is not null && undoneIds.Contains(e.ReversibleAdjustmentId));
            }
        }

        var snapshot = new UndoRestoreSnapshot
        {
            Kind = target.Kind,
            Subject = target.Subject,
            CapturedAtUtc = nowUtc,
            AppActivityKind = target.AppActivityKind,
            RemovedAdjustments = undone.ToList(),
            RemovedLearningChanges = removedChanges
        };

        switch (target.Kind)
        {
            case LearnedAdjustmentKind.SignalTrust:
                if (BoundsByKey.ContainsKey(target.Subject))
                {
                    var rec = GetRecord(target.Subject);
                    snapshot.AfterValue = rec.FeedbackMultiplier;
                    snapshot.AfterUpdatedUtc = rec.LastFeedbackUtc;
                    rec.FeedbackMultiplier = target.BeforeValue;
                    rec.LastFeedbackUtc = target.BeforeUpdatedUtc;
                }
                break;
            case LearnedAdjustmentKind.AppCare:
                if (_state.AppCare.TryGetValue(target.Subject, out var currentCare) && currentCare is not null)
                {
                    snapshot.AfterAppCare = CopyAppCare(currentCare);
                }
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
                    snapshot.AfterValue = sleepHabit.PatienceMinutes;
                    snapshot.AfterUpdatedUtc = sleepHabit.PatienceUpdatedUtc;
                    sleepHabit.PatienceMinutes = target.BeforeValue;
                    sleepHabit.PatienceUpdatedUtc = target.BeforeUpdatedUtc;
                }
                break;
            case LearnedAdjustmentKind.AppDisplayPatience:
                if (_state.AppHabits.TryGetValue(target.Subject, out var displayHabit))
                {
                    snapshot.AfterValue = displayHabit.DisplayPatienceMinutes;
                    snapshot.AfterUpdatedUtc = displayHabit.DisplayPatienceUpdatedUtc;
                    displayHabit.DisplayPatienceMinutes = target.BeforeValue;
                    displayHabit.DisplayPatienceUpdatedUtc = target.BeforeUpdatedUtc;
                }
                break;
            case LearnedAdjustmentKind.ActivityDisplayPatience:
                if (_state.ActivityAwayHabits.TryGetValue(target.Subject, out var actDisplayHabit))
                {
                    snapshot.AfterValue = actDisplayHabit.DisplayPatienceMinutes;
                    snapshot.AfterUpdatedUtc = actDisplayHabit.DisplayPatienceUpdatedUtc;
                    actDisplayHabit.DisplayPatienceMinutes = target.BeforeValue;
                    actDisplayHabit.DisplayPatienceUpdatedUtc = target.BeforeUpdatedUtc;
                }
                break;
            case LearnedAdjustmentKind.MediaPatience:
                snapshot.AfterValue = _state.MediaPatienceMinutes;
                snapshot.AfterUpdatedUtc = _state.MediaPatienceUpdatedUtc;
                _state.MediaPatienceMinutes = target.BeforeValue;
                _state.MediaPatienceUpdatedUtc = target.BeforeUpdatedUtc;
                break;
            case LearnedAdjustmentKind.HibernateCaution:
                snapshot.AfterValue = _state.HibernateCaution;
                snapshot.AfterUpdatedUtc = _state.HibernateCautionUpdatedUtc;
                _state.HibernateCaution = target.BeforeValue;
                _state.HibernateCautionUpdatedUtc = target.BeforeUpdatedUtc;
                break;
            case LearnedAdjustmentKind.AppActivity:
            {
                _state.LearnedAppKinds.TryGetValue(target.Subject, out var existingKind);
                if (existingKind is not null)
                {
                    snapshot.AfterAppKind = CopyAppKind(existingKind);
                }
                var suppressed = target.AppActivityKind != ActivityFlags.Normal
                    ? target.AppActivityKind
                    : GetLearnedActivityForApp(target.Subject);
                snapshot.AppActivityKind = suppressed;
                var rec = target.BeforeAppKind is { } prevKind
                    ? CopyAppKind(prevKind)
                    : new LearnedAppKindRecord { LastSeenUtc = nowUtc };
                if ((suppressed & ActivityFlags.Gaming) != 0)
                {
                    rec.GameMinutes = 0;
                    rec.GameDays = 0;
                }
                if ((suppressed & ActivityFlags.WatchingVideo) != 0)
                {
                    rec.VideoMinutes = 0;
                }
                if ((suppressed & ActivityFlags.Remote) != 0)
                {
                    rec.StreamMinutes = 0;
                    rec.StreamOccasions = 0;
                }
                if ((suppressed & ActivityFlags.Creating) != 0)
                {
                    rec.CreativeMinutes = 0;
                }
                rec.SuppressedKinds |= suppressed;
                if (existingKind is not null)
                {
                    rec.SuppressedKinds |= existingKind.SuppressedKinds;
                    if (existingKind.RestoreSnapshots is { Count: > 0 } prevSnaps)
                    {
                        rec.RestoreSnapshots = new Dictionary<string, UndoRestoreSnapshot>(prevSnaps, StringComparer.OrdinalIgnoreCase);
                    }
                }
                rec.RestoreSnapshots ??= new Dictionary<string, UndoRestoreSnapshot>(StringComparer.OrdinalIgnoreCase);
                foreach (var flag in EnumerateSingleActivityFlags(suppressed))
                {
                    rec.RestoreSnapshots[flag.ToString()] = snapshot;
                }
                rec.LastSeenUtc = nowUtc;
                _state.LearnedAppKinds[target.Subject] = rec;
                break;
            }
            case LearnedAdjustmentKind.WakelockAutoIgnore:
            {
                _state.EnsureRoutinesNormalized();
                _state.WakelockPosteriors.TryGetValue(target.Subject, out var existingWp);
                if (existingWp is not null)
                {
                    snapshot.AfterWakelockPosterior = CopyWakelockPosterior(existingWp);
                }
                WakelockPosteriorRecord rec;
                if (target.BeforeWakelockPosterior is { } prevWp)
                {
                    rec = CopyWakelockPosterior(prevWp);
                }
                else
                {
                    rec = new WakelockPosteriorRecord
                    {
                        CallerKey = existingWp?.CallerKey ?? target.WakelockCanonicalKey ?? target.Subject,
                        CallerName = existingWp?.CallerName ?? string.Empty,
                        CallerClass = existingWp?.CallerClass ?? CallerType.Process,
                        Scope = existingWp?.Scope ?? WakelockRequestScope.SystemSleep,
                        Alpha = 2.5,
                        Beta = 1.5,
                        LastUpdatedUtc = nowUtc
                    };
                }
                rec.AutoIgnoreSuppressedByUndo = true;
                rec.AutoIgnoreAdjustmentEmitted = false;
                rec.RestoreSnapshot = snapshot;
                rec.LastUpdatedUtc = nowUtc;
                _state.WakelockPosteriors[target.Subject] = rec;
                break;
            }
        }

        if (target.Kind is LearnedAdjustmentKind.AppSleepPatience
            or LearnedAdjustmentKind.AppDisplayPatience
            or LearnedAdjustmentKind.ActivityDisplayPatience
            or LearnedAdjustmentKind.MediaPatience
            or LearnedAdjustmentKind.HibernateCaution
            or LearnedAdjustmentKind.SignalTrust
            or LearnedAdjustmentKind.AppCare)
        {
            _state.EnsureRoutinesNormalized();
            var lockedKey = BuildLockedWaitKey(target.Kind, target.Subject);
            var friendly = target.Kind switch
            {
                LearnedAdjustmentKind.AppSleepPatience => $"Sleep wait adjustment undone for {FriendlySubject(target.Subject)}",
                LearnedAdjustmentKind.AppDisplayPatience => $"Screen-off wait adjustment undone for {FriendlySubject(target.Subject)}",
                LearnedAdjustmentKind.ActivityDisplayPatience => $"Screen-off wait adjustment undone during {target.Subject.ToLowerInvariant()}",
                LearnedAdjustmentKind.MediaPatience => "Media patience adjustment undone",
                LearnedAdjustmentKind.HibernateCaution => "Hibernate caution adjustment undone",
                LearnedAdjustmentKind.SignalTrust => $"Signal trust adjustment undone for {FormatSignalFriendlyName(target.Subject)}",
                LearnedAdjustmentKind.AppCare => $"Background app priority undone for {FriendlySubject(target.Subject)}",
                _ => $"Undid adjustment for {FriendlySubject(target.Subject)}"
            };
            lock (_learnedGate)
            {
                _state.UndoneAdjustments.RemoveAll(u => string.Equals(u.Key, lockedKey, StringComparison.OrdinalIgnoreCase));
                _state.UndoneAdjustments.Add(new UndoneAdjustmentRecord
                {
                    Key = lockedKey,
                    Kind = target.Kind,
                    Subject = target.Subject,
                    PlainSummary = friendly,
                    UndoneAtUtc = nowUtc,
                    RestoreSnapshot = snapshot
                });
            }
        }

        _state.LastSavedUtc = nowUtc;
        return undone;
    }

    public static string BuildLockedGameKey(string exeName)
    {
        var norm = GameDetectionClassifier.NormalizeFilterEntries([exeName]).FirstOrDefault() ?? exeName.Trim().ToLowerInvariant();
        return $"game:{norm}";
    }

    public static string BuildLockedAppActivityKey(string appKey, ActivityFlags kind) =>
        $"app-activity:{AppKey(appKey)}:{kind}";

    public static string BuildLockedWaitKey(LearnedAdjustmentKind kind, string subject) =>
        $"wait:{kind}:{subject.Trim().ToLowerInvariant()}";

    public static string BuildLockedWakelockKey(string posteriorKey) =>
        $"wakelock:{posteriorKey.Trim()}";

    public static string BuildAlwaysAllowKey(string canonicalKey) =>
        $"always-allow:{canonicalKey.Trim()}";

    /// <summary>Suppresses behavioral game recognition for an ignored game executable (unified with General Ignore List).</summary>
    public void SuppressGameLearning(string exeName, DateTimeOffset nowUtc)
    {
        var key = AppKey(exeName);
        if (key.Length == 0)
        {
            return;
        }
        if (!_state.LearnedAppKinds.TryGetValue(key, out var rec) || rec is null)
        {
            rec = new LearnedAppKindRecord { LastSeenUtc = nowUtc };
            _state.LearnedAppKinds[key] = rec;
        }
        else
        {
            DecayAppKindRecord(rec, nowUtc);
        }
        rec.GameMinutes = 0;
        rec.GameDays = 0;
        rec.SuppressedKinds |= ActivityFlags.Gaming;
        rec.LastSeenUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
    }

    /// <summary>Clears game suppression so behavioral learning can recognize this executable again (restoring snapshot if present).</summary>
    public bool RestoreGameLearning(string exeName, DateTimeOffset nowUtc) =>
        RestoreGameLearningDetailed(exeName, nowUtc).Restored;

    /// <summary>Clears game suppression and restores any captured pre-undo snapshot decayed forward to <paramref name="nowUtc"/>.</summary>
    public (bool Restored, bool RestoredFromSnapshot) RestoreGameLearningDetailed(string exeName, DateTimeOffset nowUtc)
    {
        var key = AppKey(exeName);
        if (key.Length == 0 || !_state.LearnedAppKinds.TryGetValue(key, out var rec) || rec is null)
        {
            return (false, false);
        }
        if ((rec.SuppressedKinds & ActivityFlags.Gaming) == 0)
        {
            return (false, false);
        }
        var restoredFromSnapshot = RestoreAppKindFlags(rec, ActivityFlags.Gaming, nowUtc);
        _state.LastSavedUtc = nowUtc;
        return (true, restoredFromSnapshot);
    }

    /// <summary>Returns all baseline-backed suppressions/undone items for the "Locked &amp; Ignored" list.</summary>
    public IReadOnlyList<LockedOrIgnoredItem> GetLockedOrIgnoredItemsFromBaseline()
    {
        lock (_learnedGate)
        {
            _state.EnsureRoutinesNormalized();
            var items = new List<LockedOrIgnoredItem>();

            foreach (var (rawKey, rec) in _state.LearnedAppKinds.ToArray())
            {
                if (rec is null || rec.SuppressedKinds == ActivityFlags.Normal)
                {
                    continue;
                }
                var nonGame = rec.SuppressedKinds & ~ActivityFlags.Gaming;
                if (nonGame != ActivityFlags.Normal)
                {
                    var subject = FriendlySubject(rawKey);
                    items.Add(new LockedOrIgnoredItem(
                        BuildLockedAppActivityKey(rawKey, nonGame),
                        LockedOverrideKind.SuppressedAppActivity,
                        "Ignored app",
                        subject,
                        $"Stopped recognizing {subject} as {nonGame} automatically.",
                        rec.LastSeenUtc == default ? DateTimeOffset.MinValue : rec.LastSeenUtc));
                }
            }

            foreach (var u in _state.UndoneAdjustments.ToArray())
            {
                var subject = FriendlySubject(u.Subject);
                items.Add(new LockedOrIgnoredItem(
                    u.Key,
                    LockedOverrideKind.UndoneWaitShift,
                    "Undone change",
                    subject,
                    u.PlainSummary,
                    u.UndoneAtUtc));
            }

            foreach (var (postKey, wp) in _state.WakelockPosteriors.ToArray())
            {
                if (wp is null || !wp.AutoIgnoreSuppressedByUndo)
                {
                    continue;
                }
                var subject = FriendlySubject(!string.IsNullOrWhiteSpace(wp.CallerName) ? wp.CallerName : wp.CallerKey);
                items.Add(new LockedOrIgnoredItem(
                    BuildLockedWakelockKey(postKey),
                    LockedOverrideKind.UndoneWakelockIgnore,
                    "Always Allowed",
                    subject,
                    $"Auto-ignore undone for {subject}; WakeGuard won't auto-ignore its power lock.",
                    wp.LastUpdatedUtc == default ? DateTimeOffset.MinValue : wp.LastUpdatedUtc));
            }

            return items
                .OrderByDescending(i => i.LockedAtUtc)
                .ThenBy(i => i.Subject, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>Returns canonical/caller keys whose wakelock auto-ignore was explicitly undone by the user.</summary>
    public IReadOnlySet<string> GetSuppressedWakelockKeys()
    {
        lock (_learnedGate)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (postKey, wp) in _state.WakelockPosteriors.ToArray())
            {
                if (wp is null || !wp.AutoIgnoreSuppressedByUndo)
                {
                    continue;
                }
                keys.Add(postKey);
                if (!string.IsNullOrWhiteSpace(wp.CallerKey))
                {
                    keys.Add(wp.CallerKey);
                }
                if (!string.IsNullOrWhiteSpace(wp.CallerName))
                {
                    keys.Add(wp.CallerName);
                }
            }
            return keys;
        }
    }

    /// <summary>Restores a baseline-backed locked item so learning resumes normally.</summary>
    public (bool Restored, string? Subject, string? CanonicalWakelockKey) RestoreLockedItemInBaseline(string key, DateTimeOffset nowUtc)
    {
        var (restored, subject, canonKey, _) = RestoreLockedItemInBaselineDetailed(key, nowUtc);
        return (restored, subject, canonKey);
    }

    /// <summary>
    /// Restores a baseline-backed locked item. When a pre-undo snapshot exists, restores learned values
    /// decayed forward to <paramref name="nowUtc"/>, consumes the snapshot, and re-inserts removed
    /// entries back into <c>Recent</c> in their original chronological order.
    /// </summary>
    public (bool Restored, string? Subject, string? CanonicalWakelockKey, bool RestoredFromSnapshot) RestoreLockedItemInBaselineDetailed(
        string key,
        DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return (false, null, null, false);
        }
        _state.EnsureRoutinesNormalized();

        if (key.StartsWith("game:", StringComparison.OrdinalIgnoreCase))
        {
            var exe = key["game:".Length..].Trim();
            var (restored, fromSnap) = RestoreGameLearningDetailed(exe, nowUtc);
            return (restored, exe, null, fromSnap);
        }

        if (key.StartsWith("app-activity:", StringComparison.OrdinalIgnoreCase))
        {
            var rest = key["app-activity:".Length..];
            var colon = rest.LastIndexOf(':');
            if (colon > 0)
            {
                var appKey = AppKey(rest[..colon]);
                var flagText = rest[(colon + 1)..];
                if (_state.LearnedAppKinds.TryGetValue(appKey, out var rec) && rec is not null)
                {
                    var flagsToRestore = Enum.TryParse<ActivityFlags>(flagText, ignoreCase: true, out var parsed)
                        ? parsed & rec.SuppressedKinds
                        : rec.SuppressedKinds & ~ActivityFlags.Gaming;
                    if (flagsToRestore == ActivityFlags.Normal)
                    {
                        return (false, null, null, false);
                    }
                    var fromSnap = RestoreAppKindFlags(rec, flagsToRestore, nowUtc);
                    _state.LastSavedUtc = nowUtc;
                    return (true, FriendlySubject(appKey), null, fromSnap);
                }
            }
            return (false, null, null, false);
        }

        if (key.StartsWith("wait:", StringComparison.OrdinalIgnoreCase))
        {
            UndoneAdjustmentRecord? match;
            lock (_learnedGate)
            {
                match = _state.UndoneAdjustments.FirstOrDefault(u => string.Equals(u.Key, key, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    _state.UndoneAdjustments.Remove(match);
                }
            }
            if (match is not null)
            {
                var fromSnap = false;
                if (match.RestoreSnapshot is { } snap)
                {
                    match.RestoreSnapshot = null;
                    fromSnap = ApplyWaitRestoreSnapshot(snap, nowUtc);
                    ReinsertRestoredEntries(snap);
                }
                _state.LastSavedUtc = nowUtc;
                return (true, FriendlySubject(match.Subject), null, fromSnap);
            }
            return (false, null, null, false);
        }

        if (key.StartsWith("wakelock:", StringComparison.OrdinalIgnoreCase))
        {
            var postKey = key["wakelock:".Length..];
            if (_state.WakelockPosteriors.TryGetValue(postKey, out var wp) && wp is not null && wp.AutoIgnoreSuppressedByUndo)
            {
                var fromSnap = RestoreWakelockPosteriorFromLock(postKey, wp, nowUtc);
                var currentWp = _state.WakelockPosteriors[postKey];
                var subject = FriendlySubject(!string.IsNullOrWhiteSpace(currentWp.CallerName) ? currentWp.CallerName : currentWp.CallerKey);
                return (true, subject, currentWp.CallerKey, fromSnap);
            }
            return (false, null, null, false);
        }

        return (false, null, null, false);
    }

    internal bool RestoreWakelockPosteriorFromLock(string postKey, WakelockPosteriorRecord wp, DateTimeOffset nowUtc)
    {
        var snap = wp.RestoreSnapshot;
        wp.RestoreSnapshot = null;
        wp.AutoIgnoreSuppressedByUndo = false;

        var fromSnap = false;
        if (snap?.AfterWakelockPosterior is { } prevAfter)
        {
            var restored = CopyWakelockPosterior(prevAfter);
            restored.AutoIgnoreSuppressedByUndo = false;
            restored.RestoreSnapshot = null;
            if (restored.LastUpdatedUtc == default)
            {
                restored.LastUpdatedUtc = snap.CapturedAtUtc;
            }
            ApplyWakelockDecay(restored, nowUtc);
            _state.WakelockPosteriors[postKey] = restored;
            fromSnap = true;
        }
        else
        {
            ApplyWakelockDecay(wp, nowUtc);
            wp.LastUpdatedUtc = nowUtc;
        }

        if (snap is not null)
        {
            ReinsertRestoredEntries(snap);
            fromSnap = true;
        }
        _state.LastSavedUtc = nowUtc;
        return fromSnap;
    }

    private bool RestoreAppKindFlags(LearnedAppKindRecord rec, ActivityFlags flagsToRestore, DateTimeOffset nowUtc)
    {
        DecayAppKindRecord(rec, nowUtc);
        rec.SuppressedKinds &= ~flagsToRestore;
        rec.LastSeenUtc = nowUtc;

        if (rec.RestoreSnapshots is not { Count: > 0 } snapMap)
        {
            return false;
        }

        var restoredAny = false;
        var reinsertedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var flag in EnumerateSingleActivityFlags(flagsToRestore))
        {
            var fk = flag.ToString();
            if (!snapMap.Remove(fk, out var snap) || snap is null)
            {
                continue;
            }
            if (snap.AfterAppKind is { } after)
            {
                var decayed = CopyAppKind(after);
                if (decayed.LastSeenUtc == default)
                {
                    decayed.LastSeenUtc = snap.CapturedAtUtc;
                }
                DecayAppKindRecord(decayed, nowUtc);
                switch (flag)
                {
                    case ActivityFlags.Gaming:
                        rec.GameMinutes = decayed.GameMinutes;
                        rec.GameDays = decayed.GameDays;
                        rec.LastGameDay = decayed.LastGameDay;
                        break;
                    case ActivityFlags.WatchingVideo:
                        rec.VideoMinutes = decayed.VideoMinutes;
                        break;
                    case ActivityFlags.Remote:
                        rec.StreamMinutes = decayed.StreamMinutes;
                        rec.StreamOccasions = decayed.StreamOccasions;
                        rec.LastStreamUtc = decayed.LastStreamUtc;
                        break;
                    case ActivityFlags.Creating:
                        rec.CreativeMinutes = decayed.CreativeMinutes;
                        break;
                }
            }

            var sig = string.Join('|', snap.RemovedAdjustments.Select(a => a.Id));
            if (sig.Length == 0 || reinsertedIds.Add(sig))
            {
                ReinsertRestoredEntries(snap);
            }
            restoredAny = true;
        }

        if (snapMap.Count == 0)
        {
            rec.RestoreSnapshots = null;
        }
        return restoredAny;
    }

    private bool ApplyWaitRestoreSnapshot(UndoRestoreSnapshot snap, DateTimeOffset nowUtc)
    {
        var basisUtc = snap.AfterUpdatedUtc != default ? snap.AfterUpdatedUtc : snap.CapturedAtUtc;
        switch (snap.Kind)
        {
            case LearnedAdjustmentKind.SignalTrust:
                if (BoundsByKey.ContainsKey(snap.Subject))
                {
                    var rec = GetRecord(snap.Subject);
                    var keep = basisUtc != default && nowUtc > basisUtc
                        ? Math.Exp(-(nowUtc - basisUtc).TotalDays / FeedbackRelaxDays)
                        : 1.0;
                    var raw = double.IsFinite(snap.AfterValue) && snap.AfterValue > 0 ? snap.AfterValue : 1.0;
                    rec.FeedbackMultiplier = Math.Clamp(1.0 + (raw - 1.0) * keep, MinFeedbackMultiplier, MaxFeedbackMultiplier);
                    rec.LastFeedbackUtc = nowUtc;
                }
                return true;
            case LearnedAdjustmentKind.AppCare:
                if (snap.AfterAppCare is { } afterCare)
                {
                    var restored = CopyAppCare(afterCare);
                    var careBasis = restored.LastUpdatedUtc != default ? restored.LastUpdatedUtc : snap.CapturedAtUtc;
                    if (careBasis != default && nowUtc > careBasis)
                    {
                        var f = Math.Exp(-(nowUtc - careBasis).TotalDays / AppCareMemoryDays);
                        restored.Care *= f;
                        restored.Ignore *= f;
                    }
                    restored.LastUpdatedUtc = nowUtc;
                    _state.AppCare[snap.Subject] = restored;
                }
                return true;
            case LearnedAdjustmentKind.AppSleepPatience:
            {
                if (!_state.AppHabits.TryGetValue(snap.Subject, out var habit) || habit is null)
                {
                    habit = new AppHabitRecord();
                    _state.AppHabits[snap.Subject] = habit;
                }
                habit.PatienceMinutes = Math.Max(0.0, snap.AfterValue) * ComputeDecayFactor(basisUtc, nowUtc, AppHabitMemoryDays);
                habit.PatienceUpdatedUtc = nowUtc;
                return true;
            }
            case LearnedAdjustmentKind.AppDisplayPatience:
            {
                if (!_state.AppHabits.TryGetValue(snap.Subject, out var habit) || habit is null)
                {
                    habit = new AppHabitRecord();
                    _state.AppHabits[snap.Subject] = habit;
                }
                habit.DisplayPatienceMinutes = Math.Max(0.0, snap.AfterValue) * ComputeDecayFactor(basisUtc, nowUtc, AppHabitMemoryDays);
                habit.DisplayPatienceUpdatedUtc = nowUtc;
                return true;
            }
            case LearnedAdjustmentKind.ActivityDisplayPatience:
            {
                if (!_state.ActivityAwayHabits.TryGetValue(snap.Subject, out var actHabit) || actHabit is null)
                {
                    actHabit = new ActivityAwayRecord();
                    _state.ActivityAwayHabits[snap.Subject] = actHabit;
                }
                actHabit.DisplayPatienceMinutes = Math.Max(0.0, snap.AfterValue) * ComputeDecayFactor(basisUtc, nowUtc, ActivityAwayMemoryDays);
                actHabit.DisplayPatienceUpdatedUtc = nowUtc;
                return true;
            }
            case LearnedAdjustmentKind.MediaPatience:
                _state.MediaPatienceMinutes = Math.Max(0.0, snap.AfterValue) * ComputeDecayFactor(basisUtc, nowUtc, MediaPatienceMemoryDays);
                _state.MediaPatienceUpdatedUtc = nowUtc;
                return true;
            case LearnedAdjustmentKind.HibernateCaution:
                _state.HibernateCaution = Math.Max(0.0, snap.AfterValue) * ComputeDecayFactor(basisUtc, nowUtc, 30.0);
                _state.HibernateCautionUpdatedUtc = nowUtc;
                return true;
            default:
                return false;
        }
    }

    private void ReinsertRestoredEntries(UndoRestoreSnapshot snap)
    {
        lock (_learnedGate)
        {
            if (snap.RemovedAdjustments is { Count: > 0 })
            {
                _state.LearnedAdjustments ??= [];
                var existingIds = new HashSet<string>(_state.LearnedAdjustments.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
                foreach (var adj in snap.RemovedAdjustments)
                {
                    if (adj is not null && existingIds.Add(adj.Id))
                    {
                        _state.LearnedAdjustments.Add(adj);
                    }
                }
                SortAndTrimLearnedAdjustments(_state.LearnedAdjustments);
            }

            var eventsToRestore = snap.RemovedLearningChanges is { Count: > 0 }
                ? snap.RemovedLearningChanges
                : snap.RemovedAdjustments.Select(BuildLearningChangeEvent).ToList();

            if (eventsToRestore.Count > 0)
            {
                _state.RecentLearningChanges ??= [];
                var existingEventIds = new HashSet<string>(_state.RecentLearningChanges.Select(e => e.Id), StringComparer.OrdinalIgnoreCase);
                var existingRevIds = new HashSet<string>(
                    _state.RecentLearningChanges.Where(e => !string.IsNullOrWhiteSpace(e.ReversibleAdjustmentId)).Select(e => e.ReversibleAdjustmentId!),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var ev in eventsToRestore)
                {
                    if (ev is null || existingEventIds.Contains(ev.Id))
                    {
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(ev.ReversibleAdjustmentId) && existingRevIds.Contains(ev.ReversibleAdjustmentId))
                    {
                        continue;
                    }
                    _state.RecentLearningChanges.Add(ev);
                    existingEventIds.Add(ev.Id);
                    if (!string.IsNullOrWhiteSpace(ev.ReversibleAdjustmentId))
                    {
                        existingRevIds.Add(ev.ReversibleAdjustmentId);
                    }
                }

                SortAndTrimRecentLearningChanges(_state.RecentLearningChanges);
            }
        }
    }

    private static IEnumerable<ActivityFlags> EnumerateSingleActivityFlags(ActivityFlags flags)
    {
        if ((flags & ActivityFlags.Gaming) != 0) yield return ActivityFlags.Gaming;
        if ((flags & ActivityFlags.WatchingVideo) != 0) yield return ActivityFlags.WatchingVideo;
        if ((flags & ActivityFlags.Remote) != 0) yield return ActivityFlags.Remote;
        if ((flags & ActivityFlags.Creating) != 0) yield return ActivityFlags.Creating;
    }

    public AppCareVerdict GetAppCare(string? nameOrPath)
    {
        var key = AppKey(nameOrPath);
        if (key.Length == 0 || IsSelfProcess(key) || !_state.AppCare.TryGetValue(key, out var rec))
        {
            return AppCareVerdict.Unknown;
        }
        return VerdictForApp(key, rec);
    }

    private static AppCareVerdict VerdictForApp(string appKey, AppCareRecord rec)
    {
        var raw = Verdict(rec);
        if (raw == AppCareVerdict.Protected && IsOsHostNonPromotionProcess(appKey))
        {
            return AppCareVerdict.Unknown;
        }
        if (raw == AppCareVerdict.Background && IsVmWorkHost(appKey))
        {
            return AppCareVerdict.Unknown;
        }
        return raw;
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
            Section("Usually at the PC", (d, h) =>
            {
                var (dtL, dowL) = BuildRoutineLayerViews(d, DayTypeTrustMinutes, DayOfWeekTrustMinutes);
                return AssessHourDirect(h, CombinedRoutine, d, dtL, dowL, hasLayers: true).Band == LearnedRoutineBand.PeakActive;
            });
            Section("Usually away / asleep (sleeps sooner)", (d, h) =>
            {
                var (dtL, dowL) = BuildRoutineLayerViews(d, DayTypeTrustMinutes, DayOfWeekTrustMinutes);
                return AssessHourDirect(h, CombinedRoutine, d, dtL, dowL, hasLayers: true).Band == LearnedRoutineBand.QuietOffHours;
            });
            Section("Usually gaming", (d, h) => ActivityLikelihood(d, h, gaming: true).Likelihood >= 0.35);
            Section("Usually watching / listening", (d, h) => ActivityLikelihood(d, h, gaming: false).Likelihood >= 0.35);
            Section("Usually connected remotely (RDP / streaming)", (d, h) => ActivityLikelihood(d, h, ActivityKind.Remote).Likelihood >= 0.35);

            // Where the last few days override the long-term routine for today
            var today = RoutineDay(localNow ?? DateTimeOffset.Now);
            var more = new List<int>();
            var less = new List<int>();
            for (var h = 0; h < 24; h++)
            {
                var (dtToday, dowToday) = BuildRoutineLayerViews(today, DayTypeTrustMinutes, DayOfWeekTrustMinutes);
                var usual = AssessHourDirect(h, CombinedRoutine, today, dtToday, dowToday, hasLayers: true).ActiveRatio;
                var lately = AssessHourDirect(h, CombinedRoutine, today, dtToday, dowToday, hasLayers: true, recent: RecentPair(today), recentDay: RecentDayPair(today)).ActiveRatio;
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
            .Where(kv => !IsSelfProcess(kv.Key))
            .Select(kv => (App: kv.Key, Rec: kv.Value, Verdict: VerdictForApp(kv.Key, kv.Value)))
            .Where(x => x.Rec.Care + x.Rec.Ignore >= 0.5)
            .OrderBy(x => x.App, StringComparer.OrdinalIgnoreCase)
            .ToList();
        sb.AppendLine($"  Signal trust learned from your reactions (1.00 = neutral; drifts back over ~2 months): {string.Join(" · ", new[] { KeyCpu, KeyGpu, KeyNetworkDown, KeyNetworkUp, KeyDiskIo }.Select(k => $"{k} ×{GetFeedbackMultiplier(k, DateTimeOffset.UtcNow):0.00}"))}");
        var mediaPatience = GetMediaPatienceMinutes(DateTimeOffset.UtcNow);
        if (mediaPatience >= 1.0)
        {
            sb.AppendLine($"  Media left playing: waiting +{mediaPatience:0}m longer than usual (you objected to such sleeps; fades over ~a month)");
        }
        var nowForApps = DateTimeOffset.UtcNow;
        var appHabits = _state.AppHabits
            .Where(kv => !IsSelfProcess(kv.Key))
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
        var creative = kinds.Where(IsLearnedCreativeApp).ToList();
        var jobs = DescribeRecurringJobs().ToList();
        sb.AppendLine($"  Recurring jobs while you're away: {(jobs.Count == 0 ? "none spotted yet" : string.Join(" · ", jobs))}");
        var creativePart = creative.Count > 0 ? $" · creative apps {string.Join(", ", creative)}" : string.Empty;
        sb.AppendLine($"  Recognised from how you use them: games {(games.Count == 0 ? "—" : string.Join(", ", games))} · video players {(videos.Count == 0 ? "—" : string.Join(", ", videos))} · streaming hosts {(hosts.Count == 0 ? "—" : string.Join(", ", hosts))}{creativePart}");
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

    /// <summary>
    /// True local absence distribution for a 6-hour part of the day ([centerHour - 3 .. centerHour + 2]) on the target
    /// day-type (Weekday or Weekend), without pooling combined counts into empty day-type slices.
    /// </summary>
    private (double[] Distribution, double Episodes, string Label) AwayDistributionForPart(DayOfWeek day, int centerHour, AwayContext context)
    {
        _state.EnsureRoutinesNormalized();
        var profile = IsWeekendDay(day) ? _state.WeekendRoutine : _state.WeekdayRoutine;
        var counts = profile.AwayCountsFor(context);
        var nb = AwayBuckets.Count;
        var total = new double[nb];
        for (var h = centerHour - 3; h <= centerHour + 2; h++)
        {
            var hour = ((h % 24) + 24) % 24;
            for (var b = 0; b < nb; b++)
            {
                total[b] += counts[hour * nb + b];
            }
        }
        var episodes = total.Sum();
        if (episodes > 0)
        {
            for (var b = 0; b < nb; b++)
            {
                total[b] /= episodes;
            }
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

    private SignalBaselineRecord EnsureSignal(
        string key,
        DateTimeOffset nowUtc,
        BaselinePowerContext power = BaselinePowerContext.Ac,
        PhysicalDisplayContext display = PhysicalDisplayContext.ExternalMonitorConnected)
    {
        if (!BoundsByKey.TryGetValue(key, out var bounds))
        {
            bounds = new SignalBounds(0.0, 1.0, 0.5, 0.5, 0.0, 100.0, 0.0, 100.0, 0.0, 100.0, 1000.0, 100.0, 0.1);
        }
        var store = GetSignalStore(power, display, key, out var lookupKey);
        if (store.TryGetValue(lookupKey, out var existing))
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
            return existing;
        }

        var created = new SignalBaselineRecord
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
        store[lookupKey] = created;
        return created;
    }

    private static HeuristicBaselineState CreateDefaultState(DateTimeOffset nowUtc)
    {
        var state = new HeuristicBaselineState
        {
            SchemaVersion = HeuristicBaselineState.CurrentSchemaVersion,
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

    public void RecordSleepTriggered(DateTimeOffset nowUtc)
    {
        var bucket = GetOrCreateOutcomeBucket(nowUtc);
        bucket.Sleeps++;
    }

    public void RecordPrematureSleep(DateTimeOffset nowUtc)
    {
        var bucket = GetOrCreateOutcomeBucket(nowUtc);
        bucket.PrematureSleeps++;
    }

    public void RecordAwakeWhileAway(DateTimeOffset nowUtc, double minutes)
    {
        if (!double.IsFinite(minutes) || minutes <= 0.0)
        {
            return;
        }
        var bucket = GetOrCreateOutcomeBucket(nowUtc);
        bucket.AwakeWhileAwayMinutes += minutes;
    }

    /// <summary>Pure read-only 7-day outcome rollup (PrematureSleeps vs AwakeWhileAwayMinutes) by local calendar date.</summary>
    public OutcomeWindowSummary GetSevenDayOutcomeSummary(DateTimeOffset nowUtc)
    {
        _state.EnsureRoutinesNormalized();
        var cutoffDate = nowUtc.ToLocalTime().Date.AddDays(-6);
        var sleeps = 0;
        var premature = 0;
        var awakeAway = 0.0;
        foreach (var b in _state.RecentDailyOutcomes)
        {
            if (DateTime.TryParseExact(b.DayKey, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)
                && d >= cutoffDate)
            {
                sleeps += Math.Max(0, b.Sleeps);
                premature += Math.Max(0, b.PrematureSleeps);
                if (double.IsFinite(b.AwakeWhileAwayMinutes) && b.AwakeWhileAwayMinutes > 0)
                {
                    awakeAway += b.AwakeWhileAwayMinutes;
                }
            }
        }
        return new OutcomeWindowSummary(7, sleeps, premature, awakeAway);
    }

    /// <summary>
    /// Pure read-only learning confidence indicator over true decayed local activity breaks
    /// paired with global learned break count and quiet baseline maturity.
    /// </summary>
    public LearningConfidenceInfo GetLearningConfidence(ActivityFlags activeActivities, DateTimeOffset nowUtc)
    {
        _state.EnsureRoutinesNormalized();
        var dominantFlag = ActivityFlags.Normal;
        var bestPrior = 0.0;
        foreach (var flag in ActivityFlagsHelper.EnumerateActiveFlags(activeActivities))
        {
            if (flag == ActivityFlags.Normal)
            {
                continue;
            }
            var priorStrength = ActivityPriors.Get(flag, _state.Archetype).PriorStrengthN0;
            if (dominantFlag == ActivityFlags.Normal || priorStrength > bestPrior)
            {
                dominantFlag = flag;
                bestPrior = priorStrength;
            }
        }

        var priorN0 = ActivityPriors.Get(dominantFlag, _state.Archetype).PriorStrengthN0;
        var target = Math.Max(1, (int)Math.Round(priorN0));
        var buf = new double[AwayBuckets.Count];
        var localN = 0.0;
        if (_state.ActivityAwayHabits.TryGetValue(FlagKey(dominantFlag), out var actRec) && actRec is not null)
        {
            localN = ReadDecayedDistribution(actRec.AwayCounts, actRec.LastUpdatedUtc, nowUtc, ActivityAwayMemoryDays, buf);
        }

        var totalDecayedN = 0.0;
        foreach (var rec in _state.ActivityAwayHabits.Values)
        {
            if (rec is null) continue;
            Array.Clear(buf);
            totalDecayedN += ReadDecayedDistribution(rec.AwayCounts, rec.LastUpdatedUtc, nowUtc, ActivityAwayMemoryDays, buf);
        }

        var localBreaks = Math.Max(0, (int)Math.Round(localN));
        var totalBreaks = Math.Max(localBreaks, (int)Math.Round(totalDecayedN));
        var maturityPct = GetBaselineMaturityPercent();

        bool stillLearning;
        string label;
        string detail;
        if (localBreaks >= target)
        {
            stillLearning = false;
            label = $"Personalized ({localBreaks} local breaks)";
            detail = $"{dominantFlag} breaks (prior n0={target})";
        }
        else if (totalBreaks > localBreaks)
        {
            stillLearning = maturityPct < 100 && totalBreaks < target;
            label = maturityPct >= 100
                ? $"Tuned ({totalBreaks} total breaks · {localBreaks}/{target} {dominantFlag})"
                : $"Learning {dominantFlag} ({localBreaks}/{target} · {totalBreaks} total breaks)";
            detail = $"{dominantFlag} breaks (prior n0={target}) · {maturityPct}% quiet baseline";
        }
        else
        {
            stillLearning = true;
            label = $"Still learning ({localBreaks}/{target} local breaks)";
            detail = $"{dominantFlag} breaks (prior n0={target})";
        }

        string plainLabel;
        string plainDetail;
        if (localBreaks >= target)
        {
            plainLabel = $"Well calibrated ({localBreaks} breaks learned)";
            plainDetail = $"Tailored to your {FriendlyActivityLabel(dominantFlag).ToLowerInvariant()} habits";
        }
        else if (totalBreaks > localBreaks)
        {
            plainLabel = maturityPct >= 100
                ? $"Using your overall habits ({totalBreaks} breaks learned)"
                : $"Still learning {FriendlyActivityLabel(dominantFlag).ToLowerInvariant()} ({totalBreaks} breaks seen overall)";
            plainDetail = $"{localBreaks} of {target} {FriendlyActivityLabel(dominantFlag).ToLowerInvariant()} breaks recorded so far";
        }
        else
        {
            plainLabel = $"Still learning ({localBreaks} of {target} breaks)";
            plainDetail = $"Refines automatically as you step away";
        }

        return new LearningConfidenceInfo(stillLearning, localBreaks, target, label, detail, totalBreaks, maturityPct, plainLabel, plainDetail);
    }

    private static string FriendlyActivityLabel(ActivityFlags flag) => flag switch
    {
        ActivityFlags.Gaming => "gaming",
        ActivityFlags.WatchingVideo => "video",
        ActivityFlags.ListeningAudio => "listening",
        ActivityFlags.Creating => "creative work",
        ActivityFlags.Remote => "remote session",
        ActivityFlags.Call => "call",
        ActivityFlags.Locked => "locked PC",
        _ => "everyday"
    };

    private DailyOutcomeBucket GetOrCreateOutcomeBucket(DateTimeOffset nowUtc)
    {
        _state.EnsureRoutinesNormalized();
        var dayDate = nowUtc.ToLocalTime().Date;
        var cutoff = dayDate.AddDays(-6);
        _state.RecentDailyOutcomes.RemoveAll(b =>
            !DateTime.TryParseExact(b.DayKey, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)
            || d < cutoff);

        var key = dayDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var existing in _state.RecentDailyOutcomes)
        {
            if (string.Equals(existing.DayKey, key, StringComparison.Ordinal))
            {
                return existing;
            }
        }
        var created = new DailyOutcomeBucket { DayKey = key };
        _state.RecentDailyOutcomes.Add(created);
        return created;
    }
}
