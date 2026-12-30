using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Pre-seeded prior for a single <see cref="ActivityFlags"/> label used by the factorized Empirical Bayes layer.
/// </summary>
public sealed record ActivityPrior(
    ActivityFlags Flag,
    double PriorStrengthN0,
    double[] PriorAwayDistribution,
    double DefaultDisplayPatienceMinutes,
    double DefaultSleepWaitMinutes,
    IReadOnlyDictionary<string, double> SignalTrustMultipliers);

/// <summary>Empirical Bayes estimate for one single <see cref="ActivityFlags"/> label (before multitask max-composition).</summary>
public sealed record SingleActivityEstimate(
    ActivityFlags Flag,
    double LocalActivityObservations,
    double PriorStrengthN0,
    double ActivityObservationWeight,
    double LocalTimeObservations,
    double LocalAppObservations,
    double AppObservationWeight,
    double SleepWaitMinutes,
    double DisplayPatienceMinutes,
    double[] BlendedAwayDistribution,
    IReadOnlyDictionary<string, double> SignalTrustMultipliers);

/// <summary>
/// Multitask-composed policy combining active single-flag estimates via <c>max</c> patience,
/// <c>max</c> sleep survival wait, and <c>max</c> per-signal trust (zero combinatorial pair tables).
/// </summary>
public sealed record MultitaskActivityPolicy(
    ActivityFlags ActiveFlags,
    DepartureTransitionKind DepartureTransition,
    double DepartureWaitMultiplier,
    double SleepWaitMinutes,
    double DisplayPatienceMinutes,
    IReadOnlyDictionary<string, double> SignalTrustMultipliers,
    IReadOnlyList<SingleActivityEstimate> ComponentEstimates)
{
    public double GetSignalTrust(string signalKey) =>
        SignalTrustMultipliers.TryGetValue(signalKey, out var mult) ? mult : 1.0;

    /// <summary>
    /// Returns the active activity flag(s) responsible for scaling <paramref name="signalKey"/> away from neutral,
    /// or <see cref="ActivityFlags.Normal"/> when unscaled.
    /// </summary>
    public ActivityFlags GetScalingActivity(string signalKey)
    {
        var mult = GetSignalTrust(signalKey);
        if (Math.Abs(mult - 1.0) < 0.005)
        {
            return ActivityFlags.Normal;
        }

        var matched = ActivityFlags.Normal;
        foreach (var comp in ComponentEstimates)
        {
            var compMult = comp.SignalTrustMultipliers.TryGetValue(signalKey, out var v) ? v : 1.0;
            if (Math.Abs(compMult - mult) < 1e-6)
            {
                matched |= comp.Flag;
            }
        }

        return matched != ActivityFlags.Normal ? matched : ActiveFlags;
    }
}

/// <summary>
/// Factorized per-activity pre-seeded priors (`n0` in `6..8`) and 2-state departure transition defaults.
/// </summary>
public static class ActivityPriors
{
    public const double AppResidualPriorN0 = 6.0;
    public const double DepartureTransitionPriorN0 = 6.0;
    public const double CleanExitPriorWaitMultiplier = 0.65;
    public const double MidTaskPriorWaitMultiplier = 1.00;

    private static IReadOnlyDictionary<string, double> TrustMap(
        double cpu,
        double gpu,
        double gpuComputeEncode,
        double disk,
        double netDown,
        double netUp) =>
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            [HeuristicBaselineTracker.KeyCpu] = cpu,
            [HeuristicBaselineTracker.KeyGpu] = gpu,
            [HeuristicAutoSleepEvaluator.KeyGpuComputeEncode] = gpuComputeEncode,
            [HeuristicBaselineTracker.KeyDiskIo] = disk,
            [HeuristicBaselineTracker.KeyNetworkDown] = netDown,
            [HeuristicBaselineTracker.KeyNetworkUp] = netUp,
            [HeuristicBaselineTracker.KeyNetwork] = Math.Max(netDown, netUp)
        };

    private static double[] BuildLogNormalPrior(double medianMinutes, double logSigma)
    {
        var nb = AwayBuckets.Count;
        var dist = new double[nb];
        var mu = Math.Log(Math.Max(2.5, medianMinutes));
        var sum = 0.0;
        for (var i = 0; i < nb; i++)
        {
            var lo = AwayBuckets.Lower(i);
            var hi = AwayBuckets.Upper(i);
            var mid = Math.Sqrt(lo * hi);
            var z = (Math.Log(mid) - mu) / logSigma;
            var w = Math.Exp(-0.5 * z * z);
            dist[i] = w;
            sum += w;
        }
        if (sum > 0)
        {
            for (var i = 0; i < nb; i++) dist[i] /= sum;
        }
        return dist;
    }

    private static readonly Dictionary<ActivityFlags, ActivityPrior> Priors = new()
    {
        [ActivityFlags.Normal] = new(
            ActivityFlags.Normal,
            PriorStrengthN0: 6.0,
            PriorAwayDistribution: BuildLogNormalPrior(medianMinutes: 12.0, logSigma: 1.15),
            DefaultDisplayPatienceMinutes: 5.0,
            DefaultSleepWaitMinutes: 10.0,
            SignalTrustMultipliers: TrustMap(1.0, 1.0, 1.0, 1.0, 1.0, 1.0)),

        [ActivityFlags.Gaming] = new(
            ActivityFlags.Gaming,
            PriorStrengthN0: 8.0,
            PriorAwayDistribution: BuildLogNormalPrior(medianMinutes: 10.0, logSigma: 0.95),
            DefaultDisplayPatienceMinutes: 15.0,
            DefaultSleepWaitMinutes: 20.0,
            // Idle game menu 3D GPU load is untrusted; Compute/Encode and Disk/Network remain trusted
            SignalTrustMultipliers: TrustMap(0.75, 0.15, 0.80, 1.00, 1.00, 1.00)),

        [ActivityFlags.WatchingVideo] = new(
            ActivityFlags.WatchingVideo,
            PriorStrengthN0: 7.0,
            PriorAwayDistribution: BuildLogNormalPrior(medianMinutes: 22.0, logSigma: 0.85),
            DefaultDisplayPatienceMinutes: 20.0,
            DefaultSleepWaitMinutes: 25.0,
            SignalTrustMultipliers: TrustMap(0.70, 0.35, 0.40, 0.85, 0.60, 0.85)),

        [ActivityFlags.ListeningAudio] = new(
            ActivityFlags.ListeningAudio,
            PriorStrengthN0: 6.0,
            PriorAwayDistribution: BuildLogNormalPrior(medianMinutes: 15.0, logSigma: 1.05),
            DefaultDisplayPatienceMinutes: 3.0,
            DefaultSleepWaitMinutes: 15.0,
            SignalTrustMultipliers: TrustMap(0.90, 0.85, 0.90, 0.95, 0.75, 0.95)),

        [ActivityFlags.Creating] = new(
            ActivityFlags.Creating,
            PriorStrengthN0: 7.0,
            PriorAwayDistribution: BuildLogNormalPrior(medianMinutes: 14.0, logSigma: 0.95),
            DefaultDisplayPatienceMinutes: 10.0,
            DefaultSleepWaitMinutes: 15.0,
            SignalTrustMultipliers: TrustMap(1.15, 1.05, 1.20, 1.15, 1.00, 1.05)),

        [ActivityFlags.Call] = new(
            ActivityFlags.Call,
            PriorStrengthN0: 8.0,
            PriorAwayDistribution: BuildLogNormalPrior(medianMinutes: 25.0, logSigma: 0.80),
            DefaultDisplayPatienceMinutes: 25.0,
            DefaultSleepWaitMinutes: 30.0,
            SignalTrustMultipliers: TrustMap(0.95, 0.85, 0.90, 1.00, 0.95, 1.00)),

        [ActivityFlags.Remote] = new(
            ActivityFlags.Remote,
            PriorStrengthN0: 7.0,
            PriorAwayDistribution: BuildLogNormalPrior(medianMinutes: 18.0, logSigma: 1.00),
            DefaultDisplayPatienceMinutes: 12.0,
            DefaultSleepWaitMinutes: 20.0,
            SignalTrustMultipliers: TrustMap(1.00, 0.90, 1.00, 1.00, 1.00, 1.05)),

        [ActivityFlags.Locked] = new(
            ActivityFlags.Locked,
            PriorStrengthN0: 6.0,
            PriorAwayDistribution: BuildLogNormalPrior(medianMinutes: 45.0, logSigma: 1.25),
            DefaultDisplayPatienceMinutes: 2.0,
            DefaultSleepWaitMinutes: 4.0,
            SignalTrustMultipliers: TrustMap(1.00, 0.90, 1.00, 1.00, 1.00, 1.00))
    };

    public static ActivityPrior Get(ActivityFlags singleFlag) =>
        Priors.TryGetValue(singleFlag, out var prior) ? prior : Priors[ActivityFlags.Normal];

    public static ActivityPrior Get(ActivityFlags singleFlag, MachineArchetype archetype)
    {
        var basePrior = Get(singleFlag);
        return archetype switch
        {
            MachineArchetype.DesktopGamingWorkstation when singleFlag == ActivityFlags.Normal =>
                basePrior with { DefaultDisplayPatienceMinutes = 8.0, DefaultSleepWaitMinutes = 15.0 },
            MachineArchetype.ModernStandbyLaptop when singleFlag == ActivityFlags.Normal =>
                basePrior with { DefaultSleepWaitMinutes = 8.0 },
            MachineArchetype.ModernStandbyLaptop when singleFlag == ActivityFlags.Locked =>
                basePrior with { DefaultSleepWaitMinutes = 3.0 },
            MachineArchetype.HtpcHomeServer when singleFlag == ActivityFlags.Normal =>
                basePrior with { DefaultDisplayPatienceMinutes = 3.0, DefaultSleepWaitMinutes = 15.0 },
            MachineArchetype.HtpcHomeServer when singleFlag == ActivityFlags.WatchingVideo =>
                basePrior with { DefaultDisplayPatienceMinutes = 25.0, DefaultSleepWaitMinutes = 30.0 },
            MachineArchetype.HtpcHomeServer when singleFlag == ActivityFlags.Remote =>
                basePrior with { DefaultDisplayPatienceMinutes = 15.0, DefaultSleepWaitMinutes = 25.0 },
            _ => basePrior
        };
    }
}
