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
    }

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

public sealed class HeuristicBaselineState
{
    public Dictionary<string, SignalBaselineRecord> Signals { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>All days combined: the fallback while a day type is still thin on data.</summary>
    public HourlyUsageProfile Routine { get; set; } = new();
    public HourlyUsageProfile WeekdayRoutine { get; set; } = new();
    public HourlyUsageProfile WeekendRoutine { get; set; } = new();

    /// <summary>One profile per <see cref="DayOfWeek"/> (index 0 = Sunday), the most specific routine layer.</summary>
    public List<HourlyUsageProfile> DayOfWeekRoutines { get; set; } = [];

    public void EnsureRoutinesNormalized()
    {
        Routine ??= new HourlyUsageProfile();
        Routine.EnsureNormalized();
        WeekdayRoutine ??= new HourlyUsageProfile();
        WeekdayRoutine.EnsureNormalized();
        WeekendRoutine ??= new HourlyUsageProfile();
        WeekendRoutine.EnsureNormalized();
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

    public static bool IsWeekend(DateTimeOffset localTime) =>
        localTime.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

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
        return _state.DayOfWeekRoutines[(int)localTime.DayOfWeek];
    }

    /// <summary>Every routine layer that <paramref name="localTime"/> belongs to: all days, its day type, its weekday.</summary>
    private IEnumerable<HourlyUsageProfile> ProfilesFor(DateTimeOffset localTime)
    {
        yield return CombinedRoutine;
        yield return DayTypeRoutine(localTime);
        yield return DayOfWeekRoutine(localTime);
    }

    public void ObserveRoutineMinute(DateTimeOffset nowUtc, bool isUserActive, double elapsedMinutes)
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
        var dayName = local.DayOfWeek.ToString();
        return AssessHour(
            local.Hour,
            CombinedRoutine,
            [
                (DayTypeRoutine(local), DayTypeTrustMinutes, IsWeekend(local) ? "weekend" : "weekday"),
                (DayOfWeekRoutine(local), DayOfWeekTrustMinutes, dayName)
            ]);
    }

    private static RoutineHourAssessment AssessHour(
        int h,
        HourlyUsageProfile combined,
        IReadOnlyList<(HourlyUsageProfile Profile, double TrustMinutes, string Label)> layers)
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

        // How far to trust each layer's own data for this time of day (0 = defer entirely to the layer below).
        var trusts = layers
            .Select(l => Math.Clamp(
                (l.Profile.HourlyObservedMinutes[prev] + l.Profile.HourlyObservedMinutes[h] + l.Profile.HourlyObservedMinutes[next]) / l.TrustMinutes,
                0.0,
                1.0))
            .ToArray();

        double Blend(Func<HourlyUsageProfile, double> read)
        {
            var value = read(combined);
            for (var i = 0; i < layers.Count; i++)
            {
                value = trusts[i] * read(layers[i].Profile) + (1.0 - trusts[i]) * value;
            }
            return value;
        }

        double Ratio(int hour) => Blend(p => HourActiveRatio(p, hour));

        var smoothedRatio = 0.2 * Ratio(prev) + 0.6 * Ratio(h) + 0.2 * Ratio(next);
        var cancelWeight = Blend(p => p.HourlyCancelWeight[h]);
        var observedThisHour = layers.Aggregate(combined.HourlyObservedMinutes[h], (m, l) => Math.Max(m, l.Profile.HourlyObservedMinutes[h]));

        var totalHours = totalObsMin / 60.0;
        // Name the most specific layer that is actually steering this hour.
        string? steeringLabel = null;
        for (var i = layers.Count - 1; i >= 0; i--)
        {
            if (trusts[i] >= 0.5)
            {
                steeringLabel = layers[i].Label;
                break;
            }
        }
        var when = steeringLabel is not null ? $"{steeringLabel} {h:00}:00" : $"{h:00}:00";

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
