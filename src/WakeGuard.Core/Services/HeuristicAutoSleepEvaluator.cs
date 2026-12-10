using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Evaluates Heuristic Auto-Sleep state with Tier-1 hard presence/media/Allowed vetoes,
/// Tier-2 rolling-EMA-smoothed, baseline-relative work signals with dynamic pruning and relative surge recovery,
/// hysteresis anti-flapping, stricter stuck-DISPLAY guardrails, post-wake ghost-wake detection,
/// and finite-TTL reversible mitigations with automatic Re-Observation Probes.
/// </summary>
public sealed class HeuristicAutoSleepEvaluator
{
    private sealed record SensitivityProfile(
        double QuietMinutesAc,
        double QuietMinutesBattery,
        double DisplayOffMinutes,
        double HoldThreshold,
        double ReleaseThreshold,
        double FloorMarginMultiplier);

    private sealed class PostWakeObservationWindow
    {
        public required DateTimeOffset StartedUtc { get; init; }
        public required DateTimeOffset EndsUtc { get; init; }
        public required string CanonicalWakeSource { get; init; }
        public required string RawWakeSource { get; init; }
    }

    private static readonly Dictionary<HeuristicSensitivity, SensitivityProfile> Profiles = new()
    {
        [HeuristicSensitivity.Conservative] = new(15.0, 10.0, 8.0, 0.55, 0.28, 2.2),
        [HeuristicSensitivity.Balanced] = new(10.0, 7.0, 5.0, 0.65, 0.35, 2.5),
        [HeuristicSensitivity.Responsive] = new(5.0, 4.0, 3.0, 0.72, 0.42, 2.8)
    };

    private const double SignalSmoothingTauSeconds = 45.0;
    private const double PrunedRelativeSurgeMultiplier = 3.5;
    private const double PrunedSurgeResidualWeight = 0.55;
    private const double BriefBlipGraceSeconds = 15.0;

    /// <summary>
    /// A request's owning process counts as working (so its wakelock isn't stuck) at or above this share of the
    /// whole machine's CPU (1% = a sixth of one core on a 16-thread CPU) or this much disk/other I/O.
    /// </summary>
    public const double OwnerBusyCpuPercent = 1.0;
    public const double OwnerBusyIoKBps = 100.0;

    /// <summary>
    /// How long a busy owner can keep its wakelock exempt from the stuck timer while the user is away. Past this,
    /// the wakelock is judged by whole-system activity again, so a process that spins forever can't hold the PC
    /// awake indefinitely (heavy work still holds it through the CPU/GPU/Disk/Network signals).
    /// </summary>
    public static readonly TimeSpan OwnerBusyMaxHold = TimeSpan.FromHours(3);

    private readonly HeuristicBaselineTracker _tracker;
    private readonly HeuristicMitigationStoreState _mitigationState;

    private readonly Dictionary<string, double> _smoothedSignals = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, TimeSpan> _perCallerQuietElapsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TimeSpan> _perCallerCumulativeQuietElapsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _perCallerIdleRenewals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TimeSpan> _perCallerDisplayQuietElapsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TimeSpan> _perCallerOwnerBusyElapsed = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _previousNonAllowedSystemKeys = new(StringComparer.OrdinalIgnoreCase);

    private DateTimeOffset _armedUtc;
    private DateTimeOffset? _lastTickUtc;
    private DateTimeOffset? _lastAudioStoppedUtc;
    private string _lastAudioLabel = "audio";
    private bool _lastAudioWasGameOnly;
    private HeuristicPhase _phase = HeuristicPhase.QuietObservation;

    private static readonly HashSet<string> OsMaintenanceProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "MsMpEng", "MpCmdRun", "TiWorker", "TrustedInstaller", "wuauclt", "UsoClient",
        "SearchIndexer", "SearchProtocolHost", "CompatTelRunner", "MoUsoCoreWorker",
        "Ngen", "mscorsvw"
    };

    private static readonly HashSet<string> VideoPlayerOrBrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "waterfox",
        "vlc", "mpv", "mpc-hc64", "mpc-hc", "mpc-be64", "potplayermini64",
        "plex", "kodi", "stremio", "video.ui"
    };

    private TimeSpan _quietElapsed = TimeSpan.Zero;
    private TimeSpan _transientBlipElapsed = TimeSpan.Zero;
    private TimeSpan _backgroundWorkElapsed = TimeSpan.Zero;
    private TimeSpan _unattendedWorkDuration = TimeSpan.Zero;
    private TimeSpan _osMaintenanceHoldElapsed = TimeSpan.Zero;
    private DateTimeOffset? _delayUntilUtc;
    private double _sessionExtraPatienceMinutes;
    private bool _displayTurnedOffSinceActivity;
    private bool _ghostWakeFastSleepActive;
    private bool _postJobCooldownActive;
    private bool _postJobCooldownLogged;
    private bool _osMaintenanceDampenedLogged;
    private LearnedRoutineBand? _lastLoggedRoutineBand;
    private TimeSpan _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
    private TimeSpan _silentMicQuietElapsed = TimeSpan.Zero;
    private PostWakeObservationWindow? _postWakeObs;
    private string? _lastPostWakeOutcomeNote;

    public HeuristicAutoSleepEvaluator(
        HeuristicBaselineTracker tracker,
        HeuristicMitigationStoreState? mitigationState = null)
    {
        _tracker = tracker;
        _mitigationState = mitigationState ?? new HeuristicMitigationStoreState();
    }

    public HeuristicBaselineTracker Tracker => _tracker;
    public HeuristicMitigationStoreState Mitigations => _mitigationState;

    public void Reset(DateTimeOffset armedUtc)
    {
        _armedUtc = armedUtc;
        _lastTickUtc = armedUtc;
        _lastAudioStoppedUtc = null;
        _lastAudioWasGameOnly = false;
        _phase = HeuristicPhase.QuietObservation;
        _quietElapsed = TimeSpan.Zero;
        _transientBlipElapsed = TimeSpan.Zero;
        _backgroundWorkElapsed = TimeSpan.Zero;
        _unattendedWorkDuration = TimeSpan.Zero;
        _osMaintenanceHoldElapsed = TimeSpan.Zero;
        _delayUntilUtc = null;
        _sessionExtraPatienceMinutes = 0;
        _displayTurnedOffSinceActivity = false;
        _ghostWakeFastSleepActive = false;
        _postJobCooldownActive = false;
        _postJobCooldownLogged = false;
        _osMaintenanceDampenedLogged = false;
        _lastLoggedRoutineBand = null;
        _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
        _silentMicQuietElapsed = TimeSpan.Zero;
        _perCallerQuietElapsed.Clear();
        _perCallerCumulativeQuietElapsed.Clear();
        _perCallerIdleRenewals.Clear();
        _perCallerDisplayQuietElapsed.Clear();
        _perCallerOwnerBusyElapsed.Clear();
        _previousNonAllowedSystemKeys.Clear();
        _smoothedSignals.Clear();
    }

    public void BeginPostWakeObservation(
        LastWakeInfo? wakeInfo,
        DateTimeOffset resumedUtc,
        HeuristicConfig? config = null)
    {
        var obsMinutes = Math.Clamp(config?.GhostWakeObservationMinutes ?? 4, 1, 15);
        var rawSource = string.IsNullOrWhiteSpace(wakeInfo?.WakeSource)
            ? "Unknown wake source"
            : wakeInfo.WakeSource.Trim();
        var canonicalSource = NormalizeWakeSourceKey(rawSource);

        _postWakeObs = new PostWakeObservationWindow
        {
            StartedUtc = resumedUtc,
            EndsUtc = resumedUtc + TimeSpan.FromMinutes(obsMinutes),
            CanonicalWakeSource = canonicalSource,
            RawWakeSource = rawSource
        };
        _lastPostWakeOutcomeNote = $"Observing post-wake activity for {obsMinutes}m ({rawSource})";
    }

    public void UpdatePostWakeSource(LastWakeInfo? wakeInfo, HeuristicConfig? config = null)
    {
        if (_postWakeObs is null || wakeInfo is null || string.IsNullOrWhiteSpace(wakeInfo.WakeSource))
        {
            return;
        }

        var obsMinutes = Math.Clamp(config?.GhostWakeObservationMinutes ?? 4, 1, 15);
        var rawSource = wakeInfo.WakeSource.Trim();
        _postWakeObs = new PostWakeObservationWindow
        {
            StartedUtc = _postWakeObs.StartedUtc,
            EndsUtc = _postWakeObs.EndsUtc,
            RawWakeSource = rawSource,
            CanonicalWakeSource = NormalizeWakeSourceKey(rawSource)
        };
        _lastPostWakeOutcomeNote = $"Observing post-wake activity for {obsMinutes}m ({rawSource})";
    }

    public TemporaryMitigationRecord? StartProbeNow(string mitigationId, DateTimeOffset nowUtc, HeuristicConfig config)
    {
        var rec = _mitigationState.ActiveMitigations.FirstOrDefault(m =>
            string.Equals(m.MitigationId, mitigationId, StringComparison.OrdinalIgnoreCase));
        if (rec is null)
        {
            return null;
        }

        rec.State = MitigationState.Probing;
        rec.ProbeStartedUtc = nowUtc;
        rec.ProbeEndsUtc = nowUtc + TimeSpan.FromMinutes(Math.Clamp(config.MitigationProbeWindowMinutes, 2, 120));
        return rec;
    }

    public TemporaryMitigationRecord? UndoMitigation(string mitigationId)
    {
        var idx = _mitigationState.ActiveMitigations.FindIndex(m =>
            string.Equals(m.MitigationId, mitigationId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
        {
            return null;
        }

        var rec = _mitigationState.ActiveMitigations[idx];
        rec.State = MitigationState.RevertedByUser;
        _mitigationState.ActiveMitigations.RemoveAt(idx);
        ClearCallerTracking(rec.CanonicalKey);
        return rec;
    }

    public IReadOnlyList<TemporaryMitigationRecord> MarkAlwaysAllowed(string canonicalKeyOrTarget)
    {
        var key = canonicalKeyOrTarget.Trim();
        if (!string.IsNullOrWhiteSpace(key))
        {
            _mitigationState.AlwaysAllowedKeys.Add(key);
        }

        var removed = _mitigationState.ActiveMitigations
            .Where(m => string.Equals(m.CanonicalKey, key, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(m.TargetName, key, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var r in removed)
        {
            _mitigationState.ActiveMitigations.Remove(r);
            _mitigationState.AlwaysAllowedKeys.Add(r.CanonicalKey);
            ClearCallerTracking(r.CanonicalKey);
        }

        return removed;
    }

    public bool RemoveAlwaysAllowedKey(string? canonicalKey, string? canonicalName)
    {
        var changed = false;
        if (!string.IsNullOrWhiteSpace(canonicalKey) && _mitigationState.AlwaysAllowedKeys.Remove(canonicalKey.Trim()))
        {
            changed = true;
        }
        if (!string.IsNullOrWhiteSpace(canonicalName) && _mitigationState.AlwaysAllowedKeys.Remove(canonicalName.Trim()))
        {
            changed = true;
        }
        return changed;
    }

    public void RecordUserCancelOrDelay(TimeSpan delay, DateTimeOffset nowUtc)
    {
        _phase = HeuristicPhase.QuietObservation;
        _delayUntilUtc = nowUtc + delay;
        _sessionExtraPatienceMinutes = Math.Min(15.0, _sessionExtraPatienceMinutes + 3.0);
        _quietElapsed = TimeSpan.Zero;
        _backgroundWorkElapsed = TimeSpan.Zero;
        _displayTurnedOffSinceActivity = false;
        _ghostWakeFastSleepActive = false;
        _postJobCooldownActive = false;
        _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
        _silentMicQuietElapsed = TimeSpan.Zero;
        _tracker.RecordRoutineCancelOrDelay(nowUtc);
    }

    public void RecordDisplayOnlyActionCompleted(TimeSpan cooldown, DateTimeOffset nowUtc)
    {
        _phase = HeuristicPhase.QuietObservation;
        _delayUntilUtc = nowUtc + cooldown;
        _quietElapsed = TimeSpan.Zero;
        _backgroundWorkElapsed = TimeSpan.Zero;
    }

    public void MarkDisplayTurnedOff()
    {
        _displayTurnedOffSinceActivity = true;
    }

    public HeuristicEvaluationResult Evaluate(
        HeuristicConfig config,
        SystemTelemetrySnapshot telemetry,
        DateTimeOffset nowUtc)
    {
        var adaptationEvents = new List<string>();
        var mitigationEvents = new List<HeuristicMitigationEvent>();
        var profile = Profiles.TryGetValue(config.Sensitivity, out var p) ? p : Profiles[HeuristicSensitivity.Conservative];

        var elapsedSec = _lastTickUtc.HasValue && nowUtc > _lastTickUtc.Value
            ? Math.Clamp((nowUtc - _lastTickUtc.Value).TotalSeconds, 0.0, 3600.0)
            : 1.0;
        var elapsedMin = elapsedSec / 60.0;
        _lastTickUtc = nowUtc;

        // Determine custom or profile quiet target, decaying session patience, adaptive 24h routine, post-job cooldown, ghost-wake fast sleep & low-battery safety
        var onBattery = telemetry.HasBattery && telemetry.IsOnBattery;
        var hasCustomQuiet = onBattery ? config.CustomQuietMinutesBattery > 0 : config.CustomQuietMinutesAc > 0;
        var baseQuietMinutes = onBattery
            ? (hasCustomQuiet ? Math.Clamp(config.CustomQuietMinutesBattery, 1, 240) : profile.QuietMinutesBattery)
            : (hasCustomQuiet ? Math.Clamp(config.CustomQuietMinutesAc, 1, 240) : profile.QuietMinutesAc);

        var combinedInputIdle = GetCombinedInputIdle(telemetry);
        var lowBatteryOverride = telemetry.HasBattery
            && telemetry.IsOnBattery
            && config.LowBatteryForceSleepPercent > 0
            && telemetry.BatteryPercent > 0
            && telemetry.BatteryPercent <= Math.Clamp(config.LowBatteryForceSleepPercent, 5, 40)
            && combinedInputIdle >= TimeSpan.FromMinutes(2);

        string? routineWindowNote = null;
        var routineQuietMinutes = baseQuietMinutes;
        if (config.EnableAdaptiveRoutineLearning && !hasCustomQuiet && !lowBatteryOverride && !_ghostWakeFastSleepActive)
        {
            var routine = _tracker.EvaluateRoutineForHour(nowUtc.ToLocalTime().Hour);
            if (routine.Band == LearnedRoutineBand.PeakActive)
            {
                routineQuietMinutes = baseQuietMinutes + Math.Min(5.0, baseQuietMinutes * 0.25);
                routineWindowNote = routine.Summary;
            }
            else if (routine.Band == LearnedRoutineBand.QuietOffHours)
            {
                routineQuietMinutes = Math.Max(onBattery ? 3.0 : 4.0, baseQuietMinutes * 0.65);
                routineWindowNote = routine.Summary;
            }

            if (routine.Band is LearnedRoutineBand.PeakActive or LearnedRoutineBand.QuietOffHours
                && _lastLoggedRoutineBand != routine.Band)
            {
                adaptationEvents.Add(routine.Summary);
                _lastLoggedRoutineBand = routine.Band;
            }
            else if (routine.Band == LearnedRoutineBand.Neutral
                     && _lastLoggedRoutineBand is LearnedRoutineBand.PeakActive or LearnedRoutineBand.QuietOffHours)
            {
                _lastLoggedRoutineBand = LearnedRoutineBand.Neutral;
            }
        }

        var quietTargetMin = routineQuietMinutes + (lowBatteryOverride ? 0.0 : _sessionExtraPatienceMinutes);
        if (_postJobCooldownActive && !lowBatteryOverride)
        {
            quietTargetMin = Math.Min(quietTargetMin, Math.Max(onBattery ? 4.0 : 5.0, baseQuietMinutes * 0.5));
        }
        if (_ghostWakeFastSleepActive && config.PostGhostWakeFastSleepMinutes > 0)
        {
            quietTargetMin = Math.Min(quietTargetMin, Math.Clamp(config.PostGhostWakeFastSleepMinutes, 1, 15));
        }
        if (telemetry.IsSessionLocked && !lowBatteryOverride && !_ghostWakeFastSleepActive)
        {
            if (3.0 < quietTargetMin)
            {
                quietTargetMin = 3.0;
                routineWindowNote = string.IsNullOrWhiteSpace(routineWindowNote)
                    ? "Workstation locked — accelerated quiet target (3m)"
                    : $"Workstation locked (3m cap) · {routineWindowNote}";
            }
        }
        if (lowBatteryOverride)
        {
            quietTargetMin = Math.Min(quietTargetMin, 2.0);
        }

        var quietTarget = TimeSpan.FromMinutes(Math.Max(1.0, quietTargetMin));
        var displayOffMin = Math.Min(profile.DisplayOffMinutes, Math.Max(1.0, baseQuietMinutes * 0.6));
        var displayTarget = TimeSpan.FromMinutes(displayOffMin);

        // Structured external requests
        var extRequests = telemetry.ExternalRequests
            ?? telemetry.ActiveExternalRequestCallers
                .Select(c => new ExternalRequestInfo(c, PowerRequestTypeFlags.System, false))
                .ToList();

        var allowedRequests = extRequests.Where(IsRequestExplicitlyAllowed).ToList();

        // Compute RDP session status and game detection context
        var rdpActive = config.RespectActiveRdpSession && telemetry.RemoteSession is { IsRdpSessionActive: true };
        var rdpWithinHold = rdpActive
            && (config.RdpIdleFallbackMinutes <= 0
                || combinedInputIdle < TimeSpan.FromMinutes(Math.Clamp(config.RdpIdleFallbackMinutes, 0, 480)));
        var rdpClientSuffix = !string.IsNullOrWhiteSpace(telemetry.RemoteSession?.ClientName)
            ? $" ({telemetry.RemoteSession!.ClientName})"
            : string.Empty;
        string? rdpStatusNote = rdpWithinHold
            ? $"Active Remote Desktop (RDP) session{rdpClientSuffix} — holding sleep"
            : rdpActive
                ? $"Remote Desktop (RDP) session{rdpClientSuffix} idle past {config.RdpIdleFallbackMinutes}m fallback — sleep allowed"
                : null;

        var game = config.EnableGameDetection && telemetry.GameDetection is { IsGameDetected: true }
            ? telemetry.GameDetection
            : null;
        var hasNonGameAudio = telemetry.ActiveAudioPlaybackApps.Any(a => !MatchesGameProcess(a, game?.ProcessName));

        // Evaluate Tier-2 signals against learned quiet floor using 45s rolling EMA smoothing (zero fixed hard caps)
        var signalScores = new List<HeuristicSignalScore>();

        var cpuSmoothed = SmoothSignalValue(HeuristicBaselineTracker.KeyCpu, telemetry.CpuUsagePercent, elapsedSec);
        var netSmoothed = SmoothSignalValue(HeuristicBaselineTracker.KeyNetwork, telemetry.TotalNetworkKBps, elapsedSec);
        var diskSmoothed = config.EnableDiskIoSignal && telemetry.IsDiskTelemetryAvailable
            ? SmoothSignalValue(HeuristicBaselineTracker.KeyDiskIo, telemetry.DiskIoMBps, elapsedSec)
            : 0.0;

        // Build active baseline keys from enabled & available hardware signals so disabled/unavailable signals never lock maturity < 100%
        var activeBaselineKeys = new List<string>(4)
        {
            HeuristicBaselineTracker.KeyCpu,
            HeuristicBaselineTracker.KeyNetwork
        };
        if (config.EnableGpuSignal && telemetry.IsGpuTelemetryAvailable)
            activeBaselineKeys.Add(HeuristicBaselineTracker.KeyGpu);
        if (config.EnableDiskIoSignal && telemetry.IsDiskTelemetryAvailable)
            activeBaselineKeys.Add(HeuristicBaselineTracker.KeyDiskIo);

        var isWarmingUp = _tracker.IsWarmingUpFor(activeBaselineKeys);
        var baselineMaturityPercent = _tracker.GetBaselineMaturityPercent(activeBaselineKeys);

        var cpuScore = BuildSoftSignalScore(
            HeuristicBaselineTracker.KeyCpu, "CPU", profile.FloorMarginMultiplier,
            telemetry.CpuUsagePercent, cpuSmoothed, $"{telemetry.CpuUsagePercent:F1}%", $"{cpuSmoothed:F1}%", "%",
            enabled: true, available: true, isWarmingUp);

        var networkScore = BuildSoftSignalScore(
            HeuristicBaselineTracker.KeyNetwork, "Network", profile.FloorMarginMultiplier,
            telemetry.TotalNetworkKBps, netSmoothed,
            KeepAwakeRuleEvaluator.FormatThroughput(telemetry.TotalNetworkKBps),
            KeepAwakeRuleEvaluator.FormatThroughput(netSmoothed),
            " KB/s",
            enabled: true, available: true, isWarmingUp);

        var diskScore = BuildSoftSignalScore(
            HeuristicBaselineTracker.KeyDiskIo, "Disk I/O", profile.FloorMarginMultiplier,
            telemetry.DiskIoMBps, diskSmoothed,
            telemetry.IsDiskTelemetryAvailable ? $"{telemetry.DiskIoMBps:F2} MB/s" : "Unavailable",
            telemetry.IsDiskTelemetryAvailable ? $"{diskSmoothed:F2} MB/s" : "Unavailable",
            " MB/s",
            config.EnableDiskIoSignal, telemetry.IsDiskTelemetryAvailable, isWarmingUp);

        var diskOrNetContribution = Math.Max(networkScore.EffectiveContribution, diskScore.EffectiveContribution);
        var diskOrNetActive = diskOrNetContribution * 0.85 >= profile.HoldThreshold
            || networkScore.IsRelativeSurge
            || diskScore.IsRelativeSurge;

        var fallbackMinutes = Math.Clamp(config.UnattendedGameFallbackMinutes, 0, 480);
        var gamePastFallbackTimeout = game is not null
            && !rdpWithinHold
            && fallbackMinutes > 0
            && combinedInputIdle >= TimeSpan.FromMinutes(fallbackMinutes)
            && !hasNonGameAudio
            && allowedRequests.Count == 0;
        var isUnattendedGameFallback = gamePastFallbackTimeout && !diskOrNetActive;

        string? gameStatusNote = null;
        if (game is not null)
        {
            var layerLabel = FormatGameDetail(game);
            var procLabel = string.IsNullOrWhiteSpace(game.ProcessName) ? "detected game" : game.ProcessName;
            gameStatusNote = isUnattendedGameFallback
                ? $"Game idle with no input for {(int)combinedInputIdle.TotalMinutes}m — unattended menu fallback active ({procLabel})"
                : gamePastFallbackTimeout
                    ? $"Game idle with no input for {(int)combinedInputIdle.TotalMinutes}m — holding awake for Disk/Network activity ({procLabel})"
                    : game.IsInAltTabGrace
                        ? $"Active gameplay — holding sleep ({procLabel}, {layerLabel})"
                        : $"Active gameplay — holding sleep ({procLabel}, {layerLabel})";
        }

        // In unattended game menu fallback, suppress the game's render-loop GPU score (and moderate render CPU loop)
        // so static high-GPU title/pause screens don't keep the PC awake indefinitely overnight.
        if (isUnattendedGameFallback && cpuScore.ActivityScore > 0 && cpuScore.ActivityScore < 2.2)
        {
            cpuScore = cpuScore with
            {
                ActivityScore = 0,
                EffectiveContribution = 0,
                ReasonText = "Render-loop CPU ignored during unattended game menu fallback"
            };
        }

        var gpuSmoothed = config.EnableGpuSignal && telemetry.IsGpuTelemetryAvailable
            ? SmoothSignalValue(HeuristicBaselineTracker.KeyGpu, telemetry.GpuUsagePercent, elapsedSec)
            : 0.0;
        var gpuScore = BuildSoftSignalScore(
            HeuristicBaselineTracker.KeyGpu, "GPU", profile.FloorMarginMultiplier,
            telemetry.GpuUsagePercent, gpuSmoothed,
            telemetry.IsGpuTelemetryAvailable ? $"{telemetry.GpuUsagePercent:F1}%" : "Unavailable",
            telemetry.IsGpuTelemetryAvailable ? $"{gpuSmoothed:F1}%" : "Unavailable",
            "%",
            config.EnableGpuSignal, telemetry.IsGpuTelemetryAvailable, isWarmingUp);

        if (isUnattendedGameFallback && gpuScore.Status != SignalReliabilityStatus.Unavailable)
        {
            gpuScore = gpuScore with
            {
                ActivityScore = 0,
                EffectiveContribution = 0,
                IsRelativeSurge = false,
                ReasonText = $"Ignored during unattended game menu fallback ({game!.ProcessName} idle {(int)combinedInputIdle.TotalMinutes}m)"
            };
        }

        // OS Idle-Maintenance Fingerprinting: Windows maintenance tasks run deliberately when idle; cap hold to 10m while away.
        var isOsMaintenanceDampened = false;
        var isOsMaintProc = !string.IsNullOrWhiteSpace(telemetry.TopCpuProcessName)
            && OsMaintenanceProcesses.Contains(telemetry.TopCpuProcessName);
        var gpuAndNetQuiet = gpuScore.EffectiveContribution < 0.45
            && networkScore.EffectiveContribution < 0.45
            && !gpuScore.IsRelativeSurge
            && !networkScore.IsRelativeSurge;

        if (combinedInputIdle >= TimeSpan.FromMinutes(15) && isOsMaintProc && gpuAndNetQuiet)
        {
            _osMaintenanceHoldElapsed += TimeSpan.FromSeconds(elapsedSec);
            if (_osMaintenanceHoldElapsed >= TimeSpan.FromMinutes(10))
            {
                isOsMaintenanceDampened = true;
                var maintLabel = $"Windows idle maintenance ({telemetry.TopCpuProcessName}) capped at 10m while user away";
                cpuScore = cpuScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = maintLabel };
                if (diskScore.Status != SignalReliabilityStatus.Unavailable)
                {
                    diskScore = diskScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = maintLabel };
                }
                if (!_osMaintenanceDampenedLogged)
                {
                    _osMaintenanceDampenedLogged = true;
                    adaptationEvents.Add($"Windows idle maintenance ({telemetry.TopCpuProcessName}) exceeded 10m cap while user away — allowing sleep observation.");
                }
            }
        }
        else if (!isOsMaintProc || combinedInputIdle < TimeSpan.FromMinutes(5))
        {
            _osMaintenanceHoldElapsed = TimeSpan.Zero;
            _osMaintenanceDampenedLogged = false;
        }

        signalScores.Add(cpuScore);
        signalScores.Add(gpuScore);
        signalScores.Add(networkScore);
        signalScores.Add(diskScore);

        var nonAllowedDisplayRequests = extRequests
            .Where(r => !IsRequestExplicitlyAllowed(r)
                        && (r.RequestFlags & PowerRequestTypeFlags.Display) != 0
                        && (!isUnattendedGameFallback || !MatchesGameProcess(r.CallerName, game?.ProcessName)))
            .ToList();
        var nonAllowedSystemRequests = extRequests
            .Where(r => !IsRequestExplicitlyAllowed(r)
                        && (r.RequestFlags & (PowerRequestTypeFlags.System | PowerRequestTypeFlags.Execution | PowerRequestTypeFlags.AwayMode)) != 0
                        && (!isUnattendedGameFallback || !MatchesGameProcess(r.CallerName, game?.ProcessName)))
            .ToList();

        string? allowedNote = allowedRequests.Count > 0
            ? $"Explicitly Allowed caller(s) honored from Blockers & Overrides: {string.Join(", ", allowedRequests.Select(r => r.CallerName))}."
            : null;

        // Scale-invariant dominant-signal + corroboration composite score across real work signals (CPU, GPU, Network, Disk I/O).
        var maxPrimaryContrib = 0.0;
        var totalContrib = 0.0;
        var activePrimarySignals = 0;
        foreach (var s in signalScores)
        {
            if (s.EffectiveContribution > maxPrimaryContrib)
            {
                maxPrimaryContrib = s.EffectiveContribution;
            }
            if (s.ActivityScore >= 0.75)
            {
                activePrimarySignals++;
            }
            totalContrib += s.EffectiveContribution;
        }
        var otherContrib = Math.Max(0.0, totalContrib - maxPrimaryContrib);
        var compositeScore = Math.Clamp(maxPrimaryContrib * 0.85 + otherContrib * 0.35, 0.0, 1.5);
        var anyPrimaryWork = maxPrimaryContrib * 0.85 >= profile.HoldThreshold;
        var anyNonExtWork = compositeScore >= profile.HoldThreshold;
        var isMultiPrimaryWork = activePrimarySignals >= 2;

        // Check Tier-1 presence/media/game/RDP/Allowed vetoes first (bypassed under critical low-battery safety when user is idle >= 2m).
        // Passing gamePastFallbackTimeout lets an idle patching game drop its display/game Tier-1 lock
        // while diskOrNetActive guarantees BackgroundWork holds the PC awake (and lets displays dim).
        var nonDisplayVeto = lowBatteryOverride
            ? null
            : DetectNonDisplayTier1Veto(
                telemetry, allowedRequests, rdpWithinHold, rdpClientSuffix,
                game, gamePastFallbackTimeout, config.StuckDisplayRequestThresholdMinutes, anyNonExtWork, elapsedSec, nowUtc);

        // Advance active/probing mitigation TTL lifecycles (after the veto, so a probe never re-mitigates a request
        // that is only being held while the user is at the PC)
        AdvanceMitigationTtlAndProbes(
            config, extRequests, telemetry, anyNonExtWork, userPresent: nonDisplayVeto is not null,
            nowUtc, adaptationEvents, mitigationEvents);

        // Evaluate ghost wake observation window BEFORE computing OS sleep timeout conflict so fast re-sleep caps quietTarget cleanly
        EvaluatePostWakeObservation(config, nonDisplayVeto is not null, anyNonExtWork, nowUtc, adaptationEvents, mitigationEvents);
        if (_ghostWakeFastSleepActive && config.PostGhostWakeFastSleepMinutes > 0)
        {
            var fastCap = TimeSpan.FromMinutes(Math.Clamp(config.PostGhostWakeFastSleepMinutes, 1, 15));
            if (fastCap < quietTarget)
            {
                quietTarget = fastCap;
            }
        }

        // Feed 24h routine learner & expected active-work highs (bimodal baseline)
        _tracker.ObserveRoutineMinute(nowUtc, isUserActive: nonDisplayVeto is not null && !telemetry.IsSessionLocked, elapsedMin);
        var allowUserWorkSample = nonDisplayVeto is not null && !isUnattendedGameFallback;
        var allowUnattendedWorkBase = anyNonExtWork && !isOsMaintenanceDampened && !isUnattendedGameFallback;
        if (allowUserWorkSample || (allowUnattendedWorkBase && (isMultiPrimaryWork || !_tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).IsPruned)))
            _tracker.ObserveWorkSample(HeuristicBaselineTracker.KeyCpu, cpuSmoothed, elapsedMin, nowUtc);
        if (config.EnableGpuSignal && telemetry.IsGpuTelemetryAvailable
            && (allowUserWorkSample || (allowUnattendedWorkBase && (isMultiPrimaryWork || !_tracker.GetRecord(HeuristicBaselineTracker.KeyGpu).IsPruned))))
            _tracker.ObserveWorkSample(HeuristicBaselineTracker.KeyGpu, gpuSmoothed, elapsedMin, nowUtc);
        if (allowUserWorkSample || (allowUnattendedWorkBase && (isMultiPrimaryWork || !_tracker.GetRecord(HeuristicBaselineTracker.KeyNetwork).IsPruned)))
            _tracker.ObserveWorkSample(HeuristicBaselineTracker.KeyNetwork, netSmoothed, elapsedMin, nowUtc);
        if (config.EnableDiskIoSignal && telemetry.IsDiskTelemetryAvailable
            && (allowUserWorkSample || (allowUnattendedWorkBase && (isMultiPrimaryWork || !_tracker.GetRecord(HeuristicBaselineTracker.KeyDiskIo).IsPruned))))
            _tracker.ObserveWorkSample(HeuristicBaselineTracker.KeyDiskIo, diskSmoothed, elapsedMin, nowUtc);

        // Check Windows power-plan sleep timeout conflict (only after ghost-wake cap, and never hold against OS sleep during low-battery override)
        string? powerPlanConflictNote = null;
        var hasShorterOsSleepTimeout = false;
        if (!lowBatteryOverride
            && telemetry.ActivePowerPlanSleepTimeoutSeconds is > 0 and var osSleepSec
            && osSleepSec < quietTarget.TotalSeconds + 30.0)
        {
            hasShorterOsSleepTimeout = true;
            powerPlanConflictNote = $"Windows sleep timeout ({Math.Round(osSleepSec / 60.0, 1):0.#}m) is shorter than Heuristic's {quietTarget.TotalMinutes:F0}m quiet target — holding ES_SYSTEM_REQUIRED until sleep countdown.";
        }

        // Check DISPLAY requests with stricter guardrail:
        // Active media/work protects DISPLAY immediately; only if ALL signals remain flat quiet for StuckDisplayRequestThresholdMinutes does DISPLAY get soft-mitigated.
        string? stuckDisplayNote = null;
        string? displayVeto = null;
        if (nonDisplayVeto is null && nonAllowedDisplayRequests.Count > 0 && !lowBatteryOverride)
        {
            if (anyPrimaryWork)
            {
                foreach (var dr in nonAllowedDisplayRequests)
                {
                    _perCallerDisplayQuietElapsed[GetCallerKey(dr)] = TimeSpan.Zero;
                }
                displayVeto = $"active display wake request with workload ({string.Join(", ", nonAllowedDisplayRequests.Select(r => r.CallerName).Take(2))})";
            }
            else
            {
                var dispCutoff = TimeSpan.FromMinutes(Math.Clamp(config.StuckDisplayRequestThresholdMinutes, 15, 240));
                var holdingCallers = new List<ExternalRequestInfo>();

                foreach (var dr in nonAllowedDisplayRequests)
                {
                    var key = GetCallerKey(dr);
                    if (HasNonProbingActiveMitigation(key, MitigationKind.SoftStuckRequest, MitigationKind.TemporaryRequestOverride))
                    {
                        continue;
                    }

                    var quiet = _perCallerDisplayQuietElapsed.TryGetValue(key, out var existing)
                        ? existing + TimeSpan.FromSeconds(elapsedSec)
                        : TimeSpan.FromSeconds(elapsedSec);
                    _perCallerDisplayQuietElapsed[key] = quiet;

                    if (quiet >= dispCutoff)
                    {
                        var created = EnsureStuckRequestMitigation(dr, PowerRequestTypeFlags.Display, quiet, "flat quiet DISPLAY hold past threshold", config, nowUtc, adaptationEvents, mitigationEvents);
                        stuckDisplayNote = $"Down-weighted stuck DISPLAY lock ({dr.CallerName}) after {quiet.TotalMinutes:F0}m of zero input, audio, fullscreen, or GPU/CPU/IO activity.";
                        if (created is null)
                        {
                            // Already probing: allow probe check cleanly while counting
                            holdingCallers.Add(dr);
                        }
                    }
                    else
                    {
                        holdingCallers.Add(dr);
                    }
                }

                if (holdingCallers.Count > 0)
                {
                    displayVeto = $"active display wake request ({string.Join(", ", holdingCallers.Select(r => r.CallerName).Take(2))})";
                }
            }
        }
        else if (nonDisplayVeto is not null)
        {
            _perCallerDisplayQuietElapsed.Clear();
        }

        var isLearningQuietNow = nonDisplayVeto is null && combinedInputIdle >= TimeSpan.FromMinutes(5);
        var tier1VetoReason = nonDisplayVeto ?? displayVeto;
        if (tier1VetoReason is not null)
        {
            // If user is genuinely away (no Tier-1 input/media/game/RDP veto) and only an un-Allowed DISPLAY lock
            // is holding while waiting for StuckDisplayRequestThreshold, continue warming quiet baselines & pruning noisy sensors.
            if (isLearningQuietNow && displayVeto is not null)
            {
                FeedQuietBaselineAndPruning(
                    config, telemetry, profile, isUnattendedGameFallback, isMultiPrimaryWork,
                    cpuSmoothed, gpuSmoothed, netSmoothed, diskSmoothed,
                    elapsedMin, nowUtc, adaptationEvents);
            }

            _phase = HeuristicPhase.ActiveUse;
            _quietElapsed = TimeSpan.Zero;
            _transientBlipElapsed = TimeSpan.Zero;
            _backgroundWorkElapsed = TimeSpan.Zero;
            _displayTurnedOffSinceActivity = false;

            if (nonDisplayVeto is not null)
            {
                _unattendedWorkDuration = TimeSpan.Zero;
                _postJobCooldownActive = false;
                _postJobCooldownLogged = false;
                _ghostWakeFastSleepActive = false;
                _perCallerQuietElapsed.Clear();
                _perCallerCumulativeQuietElapsed.Clear();
                _perCallerIdleRenewals.Clear();
                _perCallerOwnerBusyElapsed.Clear();
                _previousNonAllowedSystemKeys.Clear();

                if (_sessionExtraPatienceMinutes > 0)
                {
                    _sessionExtraPatienceMinutes = Math.Max(0.0, _sessionExtraPatienceMinutes - elapsedMin * (3.0 / 60.0));
                }
            }

            var isKeyboardMouseVeto = string.Equals(tier1VetoReason, "recent keyboard or mouse input", StringComparison.Ordinal);
            var holdAwakeDuringActiveUse = !isKeyboardMouseVeto || hasShorterOsSleepTimeout;

            if (nonAllowedSystemRequests.Count > 0)
            {
                signalScores.Add(MakeExternalSystemSignalRow(nonAllowedSystemRequests, 0, config.StuckRequestThresholdMinutes, isDownWeighted: false, telemetry.HasActiveExternalBlockingRequests));
            }

            var activeContextLabel = ClassifyActiveContext(tier1VetoReason, telemetry.IsSessionLocked, anyNonExtWork, isOsMaintenanceDampened);
            return new HeuristicEvaluationResult(
                Phase: HeuristicPhase.ActiveUse,
                ShouldHoldSystemAwake: holdAwakeDuringActiveUse,
                ShouldTurnOffDisplays: false,
                ShouldTriggerSleepWarning: false,
                CompositeWorkScore: compositeScore,
                HoldThreshold: profile.HoldThreshold,
                ReleaseThreshold: profile.ReleaseThreshold,
                QuietElapsed: TimeSpan.Zero,
                QuietTarget: quietTarget,
                DisplayOffRemaining: displayTarget,
                SleepRemaining: quietTarget,
                IsWarmingUp: isWarmingUp,
                BaselineMaturityPercent: baselineMaturityPercent,
                PlainEnglishSummary: $"Active use detected — {tier1VetoReason}.",
                HoldOrQuietReason: tier1VetoReason,
                StuckExternalRequestNote: stuckDisplayNote,
                AllowedExternalRequestNote: allowedNote,
                Signals: signalScores,
                AdaptationEvents: adaptationEvents,
                ActiveMitigations: _mitigationState.ActiveMitigations.ToList(),
                RecentGhostWakes: GetRecentGhostWakes(config, nowUtc),
                PostWakeObservationNote: _lastPostWakeOutcomeNote,
                MitigationEvents: mitigationEvents,
                IsUnattendedGameFallbackActive: false,
                GameStatusNote: gameStatusNote,
                RdpStatusNote: rdpStatusNote,
                PowerPlanConflictNote: powerPlanConflictNote,
                SessionExtraPatienceMinutes: _sessionExtraPatienceMinutes,
                TopWorkProcessHint: telemetry.TopCpuProcessName,
                IsGhostWakeFastSleepActive: false,
                IsLowBatterySafetyOverrideActive: lowBatteryOverride,
                RoutineWindowNote: routineWindowNote,
                IsPostJobCooldownActive: false,
                IsOsMaintenanceDampened: isOsMaintenanceDampened,
                ActivityContextLabel: activeContextLabel,
                IsLearningQuietBaselineNow: isLearningQuietNow);
        }

        // ---- User is away (no Tier-1 veto). Track SYSTEM / EXECUTION / AWAYMODE requests & repeated idle renewals ----
        var hasNonAllowedSysReq = nonAllowedSystemRequests.Count > 0;
        var sysCutoff = TimeSpan.FromMinutes(Math.Clamp(config.StuckRequestThresholdMinutes, 5, 240));
        var activeCutoffMinutes = sysCutoff.TotalMinutes;
        var anySilentAudioHolding = false;
        string? stuckNote = stuckDisplayNote;
        var anyNonMitigatedSysReq = false;
        var busyOwnerCallers = new List<string>();
        double maxQuietMinutes = 0;

        var currentSysKeys = new HashSet<string>(nonAllowedSystemRequests.Select(GetCallerKey), StringComparer.OrdinalIgnoreCase);

        // Feed gated rolling baseline once combined user input (KB/mouse/controller) has been idle > 5 min using smoothed values
        // so one noisy signal spike never freezes baseline learning or pruning for other signals.
        if (combinedInputIdle >= TimeSpan.FromMinutes(5))
        {
            FeedQuietBaselineAndPruning(
                config, telemetry, profile, isUnattendedGameFallback, isMultiPrimaryWork,
                cpuSmoothed, gpuSmoothed, netSmoothed, diskSmoothed,
                elapsedMin, nowUtc, adaptationEvents);
        }

        if (hasNonAllowedSysReq)
        {
            foreach (var sr in nonAllowedSystemRequests)
            {
                var key = GetCallerKey(sr);
                var isNewAppearanceInIdle = !_previousNonAllowedSystemKeys.Contains(key);

                // Judge the wakelock by its own process when that can be measured: a working owner isn't stuck
                // however quiet the machine is, and an idle owner is stuck however busy the rest of the machine is.
                // Unknown owners (drivers, protected processes) fall back to whole-system activity.
                var ownerBusy = GetOwnerBusy(telemetry, key);
                if (ownerBusy == true)
                {
                    var busyFor = (_perCallerOwnerBusyElapsed.TryGetValue(key, out var b) ? b : TimeSpan.Zero)
                                  + TimeSpan.FromSeconds(elapsedSec);
                    _perCallerOwnerBusyElapsed[key] = busyFor;
                    if (busyFor < OwnerBusyMaxHold)
                    {
                        _perCallerQuietElapsed[key] = TimeSpan.Zero;
                        anyNonMitigatedSysReq = true;
                        busyOwnerCallers.Add(sr.CallerName);
                        continue;
                    }

                    ownerBusy = null;
                }

                if (ownerBusy is null && anyNonExtWork)
                {
                    _perCallerQuietElapsed[key] = TimeSpan.Zero;
                    anyNonMitigatedSysReq = true;
                    continue;
                }

                if (isNewAppearanceInIdle)
                {
                    _perCallerIdleRenewals[key] = _perCallerIdleRenewals.TryGetValue(key, out var cnt) ? cnt + 1 : 1;
                }

                var quiet = _perCallerQuietElapsed.TryGetValue(key, out var prevQ)
                    ? prevQ + TimeSpan.FromSeconds(elapsedSec)
                    : TimeSpan.FromSeconds(elapsedSec);
                _perCallerQuietElapsed[key] = quiet;

                var cumQuiet = _perCallerCumulativeQuietElapsed.TryGetValue(key, out var prevCum)
                    ? prevCum + TimeSpan.FromSeconds(elapsedSec)
                    : TimeSpan.FromSeconds(elapsedSec);
                _perCallerCumulativeQuietElapsed[key] = cumQuiet;

                maxQuietMinutes = Math.Max(maxQuietMinutes, quiet.TotalMinutes);
                var renewals = _perCallerIdleRenewals.TryGetValue(key, out var rCnt) ? rCnt : 0;

                var existingMitigation = FindMitigation(key, MitigationKind.SoftStuckRequest, MitigationKind.TemporaryRequestOverride);
                if (existingMitigation is { State: MitigationState.Probing })
                {
                    // During probe: let it be observed cleanly; if it stays holding quietly >= 2m, Probe check re-mitigates on next pass
                    anyNonMitigatedSysReq = true;
                }
                else if (existingMitigation is { State: MitigationState.Active })
                {
                    // Active soft/system mitigation in place -> down-weighted
                }
                else
                {
                    var isConfirmedSilentAudio = sr.IsSilentAudioDriverRequest && telemetry.ActiveAudioPlaybackApps.Count == 0;
                    var perCallerCutoff = isConfirmedSilentAudio
                        ? TimeSpan.FromMinutes(Math.Min(Math.Clamp(config.StuckRequestThresholdMinutes, 5, 240), 10))
                        : sysCutoff;

                    var isStuckDuration = config.DownWeightStuckNonAllowedRequests && quiet >= perCallerCutoff;
                    var isRepeatedIdleRenewal = config.DownWeightStuckNonAllowedRequests
                        && renewals >= 3
                        && cumQuiet >= TimeSpan.FromMinutes(15);

                    if (isStuckDuration || isRepeatedIdleRenewal)
                    {
                        var reasonLabel = isConfirmedSilentAudio
                            ? $"silent audio-driver stream confirmed by WASAPI across {quiet.TotalMinutes:F0}m of quiet idle"
                            : isRepeatedIdleRenewal && !isStuckDuration
                                ? $"repeatedly renewed hold {renewals}x across {cumQuiet.TotalMinutes:F0}m of quiet idle"
                                : $"{quiet.TotalMinutes:F0}m+ of complete system quiet";
                        EnsureStuckRequestMitigation(sr, sr.RequestFlags, quiet, reasonLabel, config, nowUtc, adaptationEvents, mitigationEvents);
                    }
                    else
                    {
                        anyNonMitigatedSysReq = true;
                        activeCutoffMinutes = Math.Min(activeCutoffMinutes, perCallerCutoff.TotalMinutes);
                        if (isConfirmedSilentAudio)
                        {
                            anySilentAudioHolding = true;
                        }
                    }
                }
            }

            var callersPreview = string.Join(", ", nonAllowedSystemRequests.Select(r => r.CallerName).Take(2));
            var cutoffLabel = anySilentAudioHolding && activeCutoffMinutes < sysCutoff.TotalMinutes
                ? "silent-audio threshold"
                : "stuck threshold";
            if (anyNonMitigatedSysReq)
            {
                stuckNote = busyOwnerCallers.Count > 0
                    ? $"Actively holding sleep: {string.Join(", ", busyOwnerCallers.Take(2))} is still working (its own CPU or disk activity)."
                    : anyNonExtWork
                    ? $"Actively holding sleep: external request ({callersPreview}) with active system workload."
                    : $"Actively holding sleep for external request ({callersPreview}): quiet for {maxQuietMinutes:F1}m / {activeCutoffMinutes:F0}m {cutoffLabel}.";
            }
            else
            {
                stuckNote = $"Chronically stuck request down-weighted ({callersPreview}): mitigated with zero CPU, GPU, Disk, Network, or Audio activity. Add to Allowed in Blockers & Overrides if intentional.";
            }

            signalScores.Add(MakeExternalSystemSignalRow(
                nonAllowedSystemRequests,
                maxQuietMinutes,
                (int)Math.Round(activeCutoffMinutes),
                isDownWeighted: !anyNonMitigatedSysReq,
                isActive: true));
        }
        else
        {
            _perCallerQuietElapsed.Clear();
        }

        _previousNonAllowedSystemKeys = currentSysKeys;

        // (quiet baseline feeding handled directly via FeedQuietBaselineAndPruning above)

        // Hysteresis state update (low-battery override bypasses soft BackgroundWork holds)
        var extHoldActive = anyNonMitigatedSysReq && !lowBatteryOverride;
        var shouldEnterOrKeepWork = !lowBatteryOverride && (_phase == HeuristicPhase.BackgroundWork
            ? ((maxPrimaryContrib > 0.0 && compositeScore > profile.ReleaseThreshold) || extHoldActive)
            : (compositeScore >= profile.HoldThreshold || extHoldActive));

        if (shouldEnterOrKeepWork)
        {
            if (!extHoldActive && _phase is HeuristicPhase.QuietObservation or HeuristicPhase.DisplayDimmed)
            {
                _transientBlipElapsed += TimeSpan.FromSeconds(elapsedSec);
                if (_transientBlipElapsed.TotalSeconds < BriefBlipGraceSeconds)
                {
                    return BuildQuietResult(
                        config, signalScores, profile, compositeScore, quietTarget, displayTarget, nowUtc,
                        stuckNote, allowedNote, adaptationEvents, mitigationEvents,
                        "Brief background blip paused quiet timer", isUnattendedGameFallback,
                        gameStatusNote, rdpStatusNote, powerPlanConflictNote,
                        isWarmingUp, baselineMaturityPercent, hasShorterOsSleepTimeout,
                        telemetry.TopCpuProcessName, lowBatteryOverride,
                        routineWindowNote, _postJobCooldownActive, isOsMaintenanceDampened,
                        telemetry.IsSessionLocked, telemetry.DisplayPowerState, isLearningQuietNow);
                }
            }

            _transientBlipElapsed = TimeSpan.Zero;
            _backgroundWorkElapsed += TimeSpan.FromSeconds(elapsedSec);
            if (!isOsMaintenanceDampened)
            {
                _unattendedWorkDuration += TimeSpan.FromSeconds(elapsedSec);
            }
            _postJobCooldownActive = false;
            _postJobCooldownLogged = false;
            if (_backgroundWorkElapsed >= TimeSpan.FromMinutes(2))
            {
                _quietElapsed = TimeSpan.Zero;
            }
            else if (_quietElapsed > TimeSpan.Zero)
            {
                // Leaky-bucket decay: short OS/updater bursts erode quiet progress smoothly instead of starving sleep
                var decay = TimeSpan.FromSeconds(elapsedSec * 2.0);
                _quietElapsed = _quietElapsed > decay ? _quietElapsed - decay : TimeSpan.Zero;
            }
            _phase = HeuristicPhase.BackgroundWork;

            var topDrivers = signalScores
                .Where(s => s.IsRelativeSurge || s.EffectiveContribution >= 0.45)
                .Select(s => s.SignalKey == HeuristicBaselineTracker.KeyCpu && !string.IsNullOrWhiteSpace(telemetry.TopCpuProcessName)
                    ? $"{s.DisplayName} ({s.CurrentReadingText} — {telemetry.TopCpuProcessName})"
                    : $"{s.DisplayName} ({s.CurrentReadingText})")
                .ToList();
            var driverText = topDrivers.Count > 0 ? string.Join(", ", topDrivers.Take(3)) : "background activity";

            var bgContextLabel = isOsMaintenanceDampened
                ? "OS Maintenance (Dampened)"
                : isUnattendedGameFallback
                    ? "Unattended Game Patching"
                    : telemetry.IsSessionLocked
                        ? "Locked (Background Work)"
                        : "Background Work";

            return new HeuristicEvaluationResult(
                Phase: HeuristicPhase.BackgroundWork,
                ShouldHoldSystemAwake: true,
                ShouldTurnOffDisplays: false,
                ShouldTriggerSleepWarning: false,
                CompositeWorkScore: compositeScore,
                HoldThreshold: profile.HoldThreshold,
                ReleaseThreshold: profile.ReleaseThreshold,
                QuietElapsed: _quietElapsed,
                QuietTarget: quietTarget,
                DisplayOffRemaining: null,
                SleepRemaining: null,
                IsWarmingUp: isWarmingUp,
                BaselineMaturityPercent: baselineMaturityPercent,
                PlainEnglishSummary: $"Holding PC awake for unattended work — {driverText}.{(config.AllowDisplayOffDuringBackgroundWork ? " Monitors may still turn off." : string.Empty)}",
                HoldOrQuietReason: driverText,
                StuckExternalRequestNote: stuckNote,
                AllowedExternalRequestNote: allowedNote,
                Signals: signalScores,
                AdaptationEvents: adaptationEvents,
                ActiveMitigations: _mitigationState.ActiveMitigations.ToList(),
                RecentGhostWakes: GetRecentGhostWakes(config, nowUtc),
                PostWakeObservationNote: _lastPostWakeOutcomeNote,
                MitigationEvents: mitigationEvents,
                IsUnattendedGameFallbackActive: isUnattendedGameFallback,
                GameStatusNote: gameStatusNote,
                RdpStatusNote: rdpStatusNote,
                PowerPlanConflictNote: powerPlanConflictNote,
                SessionExtraPatienceMinutes: _sessionExtraPatienceMinutes,
                TopWorkProcessHint: telemetry.TopCpuProcessName,
                IsGhostWakeFastSleepActive: _ghostWakeFastSleepActive,
                IsLowBatterySafetyOverrideActive: lowBatteryOverride,
                RoutineWindowNote: routineWindowNote,
                IsPostJobCooldownActive: false,
                IsOsMaintenanceDampened: isOsMaintenanceDampened,
                ActivityContextLabel: bgContextLabel,
                IsLearningQuietBaselineNow: isLearningQuietNow);
        }

        // Post-long-job cooldown extrapolation: when >= 20m unattended job finishes cleanly while user is >= 25m away, shorten cooldown
        if (_unattendedWorkDuration >= TimeSpan.FromMinutes(20)
            && combinedInputIdle >= TimeSpan.FromMinutes(25)
            && compositeScore <= profile.ReleaseThreshold * 0.6
            && !lowBatteryOverride)
        {
            _postJobCooldownActive = true;
            var postJobCap = TimeSpan.FromMinutes(Math.Max(onBattery ? 4.0 : 5.0, baseQuietMinutes * 0.5));
            if (postJobCap < quietTarget)
            {
                quietTarget = postJobCap;
            }
            if (!_postJobCooldownLogged)
            {
                _postJobCooldownLogged = true;
                adaptationEvents.Add($"Long unattended job ({_unattendedWorkDuration.TotalMinutes:F0}m) finished cleanly — shortened post-job cooldown to {quietTarget.TotalMinutes:F0}m.");
            }
        }

        // Truly quiet! Preserve any remaining leaky-bucket quiet progress on BackgroundWork -> QuietObservation
        // without crediting the outgoing BackgroundWork interval as quiet time; zero on ActiveUse.
        _transientBlipElapsed = TimeSpan.Zero;
        _backgroundWorkElapsed = TimeSpan.Zero;
        if (_phase == HeuristicPhase.ActiveUse)
        {
            _quietElapsed = TimeSpan.Zero;
        }
        else if (_phase is HeuristicPhase.QuietObservation or HeuristicPhase.DisplayDimmed or HeuristicPhase.PreSleepCountdown)
        {
            _quietElapsed += TimeSpan.FromSeconds(elapsedSec);
        }

        return BuildQuietResult(
            config, signalScores, profile, compositeScore, quietTarget, displayTarget, nowUtc,
            stuckNote, allowedNote, adaptationEvents, mitigationEvents,
            lowBatteryOverride ? $"Low battery safety ({telemetry.BatteryPercent}%) — prioritizing {config.SleepAction}" : null,
            isUnattendedGameFallback, gameStatusNote, rdpStatusNote, powerPlanConflictNote,
            isWarmingUp, baselineMaturityPercent, hasShorterOsSleepTimeout,
            telemetry.TopCpuProcessName, lowBatteryOverride,
            routineWindowNote, _postJobCooldownActive, isOsMaintenanceDampened,
            telemetry.IsSessionLocked, telemetry.DisplayPowerState, isLearningQuietNow);
    }

    private void AdvanceMitigationTtlAndProbes(
        HeuristicConfig config,
        IReadOnlyList<ExternalRequestInfo> currentRequests,
        SystemTelemetrySnapshot telemetry,
        bool anyNonExtWork,
        bool userPresent,
        DateTimeOffset nowUtc,
        List<string> adaptationEvents,
        List<HeuristicMitigationEvent> mitigationEvents)
    {
        var probeWindow = TimeSpan.FromMinutes(Math.Clamp(config.MitigationProbeWindowMinutes, 2, 120));
        var ttl = TimeSpan.FromHours(Math.Clamp(config.MitigationTtlHours, 1, 168));

        for (var i = _mitigationState.ActiveMitigations.Count - 1; i >= 0; i--)
        {
            var m = _mitigationState.ActiveMitigations[i];

            if (m.State == MitigationState.Active && nowUtc >= m.ExpiresUtc)
            {
                m.State = MitigationState.Probing;
                m.ProbeStartedUtc = nowUtc;
                m.ProbeEndsUtc = nowUtc + probeWindow;
                var msg = $"TTL expired — starting {probeWindow.TotalMinutes:F0}m re-observation probe for {m.TargetName}.";
                adaptationEvents.Add(msg);
                mitigationEvents.Add(new HeuristicMitigationEvent(
                    HeuristicMitigationEventKind.ProbeStarted, m, null, msg, m.EvidenceSummary));
                continue;
            }

            if (m.State == MitigationState.Probing)
            {
                var probeElapsed = m.ProbeStartedUtc.HasValue ? nowUtc - m.ProbeStartedUtc.Value : TimeSpan.Zero;

                if (m.Kind is MitigationKind.SoftStuckRequest or MitigationKind.TemporaryRequestOverride)
                {
                    var holding = currentRequests.FirstOrDefault(r =>
                        string.Equals(GetCallerKey(r), m.CanonicalKey, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(r.CallerName, m.TargetName, StringComparison.OrdinalIgnoreCase));
                    // Quietly = the user is away and the owner is idle (or, when the owner can't be measured,
                    // the whole machine is quiet). Holding while the user is present is normal, not misbehaving.
                    var ownerBusy = holding is null ? null : GetOwnerBusy(telemetry, GetCallerKey(holding));
                    var stillHoldingQuietly = holding is not null
                        && !userPresent
                        && probeElapsed >= TimeSpan.FromMinutes(2)
                        && (ownerBusy == false || (ownerBusy is null && !anyNonExtWork));

                    if (stillHoldingQuietly)
                    {
                        m.State = MitigationState.Active;
                        m.RepeatCount += 1;
                        m.ProbeStartedUtc = null;
                        m.ProbeEndsUtc = null;
                        m.ExpiresUtc = nowUtc + ttl;
                        m.EvidenceSummary = $"Still holding quietly during re-observation probe; renewed {ttl.TotalHours:F0}h mitigation (#{m.RepeatCount}).";
                        var msg = $"Probe confirmed {m.TargetName} still misbehaving; re-applied {ttl.TotalHours:F0}h finite mitigation.";
                        adaptationEvents.Add(msg);
                        mitigationEvents.Add(new HeuristicMitigationEvent(
                            HeuristicMitigationEventKind.ProbeReMitigated, m, null, msg, m.EvidenceSummary));
                        continue;
                    }
                }

                if (m.ProbeEndsUtc.HasValue && nowUtc >= m.ProbeEndsUtc.Value)
                {
                    m.State = MitigationState.Cleared;
                    _mitigationState.ActiveMitigations.RemoveAt(i);
                    ClearCallerTracking(m.CanonicalKey);
                    var msg = $"Probe recovered: {m.TargetName} behaved normally — cleared temporary mitigation.";
                    adaptationEvents.Add(msg);
                    mitigationEvents.Add(new HeuristicMitigationEvent(
                        HeuristicMitigationEventKind.ProbeRecovered, m, null, msg, m.EvidenceSummary));
                }
            }
        }
    }

    private void EvaluatePostWakeObservation(
        HeuristicConfig config,
        bool hasNonDisplayTier1Veto,
        bool anyNonExtWork,
        DateTimeOffset nowUtc,
        List<string> adaptationEvents,
        List<HeuristicMitigationEvent> mitigationEvents)
    {
        if (_postWakeObs is null)
        {
            return;
        }

        if (hasNonDisplayTier1Veto || anyNonExtWork)
        {
            _lastPostWakeOutcomeNote = $"Last wake ({_postWakeObs.RawWakeSource}) classified legitimate (real user or background activity detected).";
            _postWakeObs = null;
            _ghostWakeFastSleepActive = false;
            return;
        }

        if (nowUtc < _postWakeObs.EndsUtc)
        {
            var rem = _postWakeObs.EndsUtc - nowUtc;
            _lastPostWakeOutcomeNote = $"Observing post-wake window ({KeepAwakeRuleEvaluator.FormatTimeSpanCompact(rem)} left) for {_postWakeObs.RawWakeSource}...";
            return;
        }

        // Observation window ended with zero Tier-1 activity and quiet baseline Tier-2 -> Ghost Wake!
        var obs = _postWakeObs;
        _postWakeObs = null;
        if (config.PostGhostWakeFastSleepMinutes > 0)
        {
            _ghostWakeFastSleepActive = true;
        }

        var incident = new GhostWakeIncident
        {
            WakeTimeUtc = obs.StartedUtc,
            CanonicalWakeSource = obs.CanonicalWakeSource,
            RawWakeSource = obs.RawWakeSource,
            EvidenceSummary = $"No user input, audio, fullscreen media, or work above quiet baseline during {config.GhostWakeObservationMinutes}m post-wake window."
        };
        _mitigationState.GhostWakeIncidents.Add(incident);

        var cutoff = nowUtc.AddDays(-Math.Clamp(config.RepeatGhostWakeWindowDays, 1, 30));
        _mitigationState.GhostWakeIncidents.RemoveAll(g => g.WakeTimeUtc < cutoff);

        var count = _mitigationState.GhostWakeIncidents.Count(g =>
            string.Equals(g.CanonicalWakeSource, obs.CanonicalWakeSource, StringComparison.OrdinalIgnoreCase));

        _lastPostWakeOutcomeNote = $"Ghost wake recorded from '{obs.RawWakeSource}' ({count}/{config.RepeatGhostWakeThreshold} in {config.RepeatGhostWakeWindowDays}d).";
        adaptationEvents.Add($"Ghost wake detected from {obs.RawWakeSource} ({count} in rolling {config.RepeatGhostWakeWindowDays}d window).");
        mitigationEvents.Add(new HeuristicMitigationEvent(
            HeuristicMitigationEventKind.GhostWakeDetected, null, incident, _lastPostWakeOutcomeNote, incident.EvidenceSummary));

        if (IsKeyAlwaysAllowed(obs.CanonicalWakeSource) || IsKeyAlwaysAllowed(obs.RawWakeSource))
        {
            return;
        }

        var ttl = TimeSpan.FromHours(Math.Clamp(config.MitigationTtlHours, 1, 168));
        var existing = FindMitigation(obs.CanonicalWakeSource, MitigationKind.SoftGhostWakeAlert, MitigationKind.TemporaryWakeArmDisable);
        if (existing is { State: MitigationState.Probing })
        {
            existing.State = MitigationState.Active;
            existing.RepeatCount += 1;
            existing.ProbeStartedUtc = null;
            existing.ProbeEndsUtc = null;
            existing.ExpiresUtc = nowUtc + ttl;
            existing.EvidenceSummary = $"Ghost wake recurred during probe ({count}x in {config.RepeatGhostWakeWindowDays}d).";
            var msg = $"Probe confirmed repeat ghost-waker '{obs.RawWakeSource}'; renewed {ttl.TotalHours:F0}h mitigation.";
            adaptationEvents.Add(msg);
            mitigationEvents.Add(new HeuristicMitigationEvent(HeuristicMitigationEventKind.ProbeReMitigated, existing, incident, msg, existing.EvidenceSummary));
            return;
        }

        if (count >= Math.Clamp(config.RepeatGhostWakeThreshold, 2, 10))
        {
            var isEthernetLocked = WolLockGuard.IsEthernetAdapter(obs.RawWakeSource) || WolLockGuard.IsEthernetAdapter(obs.CanonicalWakeSource);
            var wantSystemWakeDisable = config.EnableTemporarySystemMitigations && !isEthernetLocked;

            var record = existing ?? new TemporaryMitigationRecord
            {
                MitigationId = $"gw_{Guid.NewGuid():N}",
                TargetName = obs.RawWakeSource,
                CanonicalKey = obs.CanonicalWakeSource,
                RawTargetName = obs.RawWakeSource,
                CallerType = CallerType.Driver,
                CreatedUtc = nowUtc
            };
            record.Kind = wantSystemWakeDisable ? MitigationKind.TemporaryWakeArmDisable : MitigationKind.SoftGhostWakeAlert;
            record.State = MitigationState.Active;
            record.ExpiresUtc = nowUtc + ttl;
            record.RepeatCount = count;
            record.PreviousSystemState = "WakeArmed";
            record.EvidenceSummary = $"{count} ghost wakes within {config.RepeatGhostWakeWindowDays}d (no post-wake input/media/work).";

            if (existing is null)
            {
                _mitigationState.ActiveMitigations.Add(record);
            }

            if (config.EnableTemporarySystemMitigations && isEthernetLocked)
            {
                var wolMsg = $"Flagged repeat ghost-waker '{obs.RawWakeSource}' (soft alert only — Ethernet Wake-on-LAN hard lock prevented wake disable).";
                adaptationEvents.Add(wolMsg);
                mitigationEvents.Add(new HeuristicMitigationEvent(
                    HeuristicMitigationEventKind.MitigationBlockedByWolLock, record, incident, wolMsg, WolLockGuard.DefaultLockReason));
            }
            else
            {
                var evKind = wantSystemWakeDisable
                    ? HeuristicMitigationEventKind.TemporarySystemMitigationRequested
                    : HeuristicMitigationEventKind.MitigationApplied;
                var msg = wantSystemWakeDisable
                    ? $"Requested temporary wake-arm disable (TTL {ttl.TotalHours:F0}h) for repeat ghost-waker '{obs.RawWakeSource}'."
                    : $"Escalated '{obs.RawWakeSource}' to Repeat Ghost-Waker alert ({count} ghost wakes in {config.RepeatGhostWakeWindowDays}d).";
                adaptationEvents.Add(msg);
                mitigationEvents.Add(new HeuristicMitigationEvent(evKind, record, incident, msg, record.EvidenceSummary));
            }
        }
    }

    private TemporaryMitigationRecord? EnsureStuckRequestMitigation(
        ExternalRequestInfo req,
        PowerRequestTypeFlags flags,
        TimeSpan quiet,
        string reasonLabel,
        HeuristicConfig config,
        DateTimeOffset nowUtc,
        List<string> adaptationEvents,
        List<HeuristicMitigationEvent> mitigationEvents)
    {
        var key = GetCallerKey(req);
        var existing = FindMitigation(key, MitigationKind.SoftStuckRequest, MitigationKind.TemporaryRequestOverride);
        if (existing is { State: MitigationState.Probing })
        {
            return null;
        }

        var ttl = TimeSpan.FromHours(Math.Clamp(config.MitigationTtlHours, 1, 168));
        var desiredKind = config.EnableTemporarySystemMitigations
            ? MitigationKind.TemporaryRequestOverride
            : MitigationKind.SoftStuckRequest;

        if (existing is null)
        {
            var rawName = string.IsNullOrWhiteSpace(req.RawCallerName) ? req.CallerName : req.RawCallerName.Trim();
            var rec = new TemporaryMitigationRecord
            {
                MitigationId = $"sr_{Guid.NewGuid():N}",
                Kind = desiredKind,
                State = MitigationState.Active,
                TargetName = req.CallerName,
                CanonicalKey = key,
                RawTargetName = rawName,
                CallerType = req.CallerType,
                MitigatedRequestFlags = PowerRequestTypeHelper.FilterOverridable(flags),
                PreviousSystemState = "NoTempOverride",
                CreatedUtc = nowUtc,
                ExpiresUtc = nowUtc + ttl,
                RepeatCount = 1,
                EvidenceSummary = $"{flags} request held across {reasonLabel}."
            };
            _mitigationState.ActiveMitigations.Add(rec);

            var msg = desiredKind == MitigationKind.TemporaryRequestOverride
                ? $"Applied {ttl.TotalHours:F0}h temporary request mitigation for stuck caller ({req.CallerName}) after {reasonLabel}."
                : $"Down-weighted chronically stuck external request ({req.CallerName}) after {reasonLabel}.";
            adaptationEvents.Add(msg);
            mitigationEvents.Add(new HeuristicMitigationEvent(
                desiredKind == MitigationKind.TemporaryRequestOverride
                    ? HeuristicMitigationEventKind.TemporarySystemMitigationRequested
                    : HeuristicMitigationEventKind.MitigationApplied,
                rec,
                null,
                msg,
                rec.EvidenceSummary));
            return rec;
        }

        existing.ExpiresUtc = nowUtc + ttl;
        return existing;
    }

    private HeuristicEvaluationResult BuildQuietResult(
        HeuristicConfig config,
        List<HeuristicSignalScore> signalScores,
        SensitivityProfile profile,
        double compositeScore,
        TimeSpan quietTarget,
        TimeSpan displayTarget,
        DateTimeOffset nowUtc,
        string? stuckNote,
        string? allowedNote,
        List<string> adaptationEvents,
        List<HeuristicMitigationEvent> mitigationEvents,
        string? overrideReason,
        bool isUnattendedGameFallback,
        string? gameStatusNote,
        string? rdpStatusNote,
        string? powerPlanConflictNote,
        bool isWarmingUp,
        int baselineMaturityPercent,
        bool holdForShorterOsTimeout,
        string? topWorkProcessHint,
        bool lowBatteryOverride,
        string? routineWindowNote,
        bool isPostJobCooldownActive,
        bool isOsMaintenanceDampened,
        bool isSessionLocked,
        DisplayState displayPowerState,
        bool isLearningQuietBaselineNow)
    {
        var effectiveQuiet = _quietElapsed;
        if (_delayUntilUtc.HasValue && nowUtc < _delayUntilUtc.Value)
        {
            var delayRem = _delayUntilUtc.Value - nowUtc;
            var capped = quietTarget - delayRem;
            if (capped < effectiveQuiet)
                effectiveQuiet = capped < TimeSpan.Zero ? TimeSpan.Zero : capped;
        }

        var sleepRem = quietTarget > effectiveQuiet ? quietTarget - effectiveQuiet : TimeSpan.Zero;
        TimeSpan? displayRem = config.TurnOffDisplaysBeforeSleep
            ? (displayTarget > effectiveQuiet ? displayTarget - effectiveQuiet : TimeSpan.Zero)
            : null;

        var shouldTurnOffDisplays = displayPowerState != DisplayState.Off
            && config.TurnOffDisplaysBeforeSleep
            && !_displayTurnedOffSinceActivity
            && effectiveQuiet >= displayTarget
            && sleepRem > TimeSpan.Zero;

        var shouldTriggerSleep = effectiveQuiet >= quietTarget
            && (!_delayUntilUtc.HasValue || nowUtc >= _delayUntilUtc.Value);

        if (shouldTriggerSleep)
            _phase = HeuristicPhase.PreSleepCountdown;
        else if (_displayTurnedOffSinceActivity)
            _phase = HeuristicPhase.DisplayDimmed;
        else
            _phase = HeuristicPhase.QuietObservation;

        var prunedNames = signalScores
            .Where(s => s.Status == SignalReliabilityStatus.Pruned)
            .Select(s => s.DisplayName)
            .ToList();
        var prunedSuffix = prunedNames.Count > 0
            ? $" ({string.Join(", ", prunedNames)} pruned as noisy)"
            : string.Empty;

        var ghostSuffix = _ghostWakeFastSleepActive ? " [fast re-sleep after ghost wake]" : string.Empty;

        var summary = overrideReason is not null
            ? $"{overrideReason} ({KeepAwakeRuleEvaluator.FormatTimeSpanCompact(sleepRem)} until {config.SleepAction})."
            : isUnattendedGameFallback
                ? $"Unattended game menu fallback — {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(effectiveQuiet)} / {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(quietTarget)} until {config.SleepAction}."
                : _ghostWakeFastSleepActive
                    ? $"Fast re-sleep after ghost wake — {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(effectiveQuiet)} / {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(quietTarget)} until {config.SleepAction}."
                    : isWarmingUp
                        ? $"Warming up baseline ({baselineMaturityPercent}%) — quiet for {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(effectiveQuiet)} / {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(quietTarget)}{prunedSuffix}."
                        : $"Quiet window: {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(effectiveQuiet)} / {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(quietTarget)} until {config.SleepAction}{prunedSuffix}{ghostSuffix}.";

        var quietContextLabel = _ghostWakeFastSleepActive
            ? "Ghost Wake Recovery"
            : isSessionLocked
                ? "Away (Locked)"
                : displayPowerState == DisplayState.Off
                    ? "Away (Display Off)"
                    : isUnattendedGameFallback
                        ? "Unattended Game Idle"
                        : isPostJobCooldownActive
                            ? "Post-Job Cooldown"
                            : _phase == HeuristicPhase.PreSleepCountdown
                                ? "Ready to Sleep"
                                : _phase == HeuristicPhase.DisplayDimmed
                                    ? "Display Off / Quiet"
                                    : "Away / Quiet";

        return new HeuristicEvaluationResult(
            Phase: _phase,
            ShouldHoldSystemAwake: holdForShorterOsTimeout && !shouldTriggerSleep,
            ShouldTurnOffDisplays: shouldTurnOffDisplays,
            ShouldTriggerSleepWarning: shouldTriggerSleep,
            CompositeWorkScore: compositeScore,
            HoldThreshold: profile.HoldThreshold,
            ReleaseThreshold: profile.ReleaseThreshold,
            QuietElapsed: effectiveQuiet,
            QuietTarget: quietTarget,
            DisplayOffRemaining: displayRem,
            SleepRemaining: sleepRem,
            IsWarmingUp: isWarmingUp,
            BaselineMaturityPercent: baselineMaturityPercent,
            PlainEnglishSummary: summary,
            HoldOrQuietReason: overrideReason ?? (isUnattendedGameFallback ? gameStatusNote! : _ghostWakeFastSleepActive ? "Fast re-sleep after confirmed ghost wake" : "All monitored signals are near this PC's quiet baseline"),
            StuckExternalRequestNote: stuckNote,
            AllowedExternalRequestNote: allowedNote,
            Signals: signalScores,
            AdaptationEvents: adaptationEvents,
            ActiveMitigations: _mitigationState.ActiveMitigations.ToList(),
            RecentGhostWakes: GetRecentGhostWakes(config, nowUtc),
            PostWakeObservationNote: _lastPostWakeOutcomeNote,
            MitigationEvents: mitigationEvents,
            IsUnattendedGameFallbackActive: isUnattendedGameFallback,
            GameStatusNote: gameStatusNote,
            RdpStatusNote: rdpStatusNote,
            PowerPlanConflictNote: powerPlanConflictNote,
            SessionExtraPatienceMinutes: _sessionExtraPatienceMinutes,
            TopWorkProcessHint: topWorkProcessHint,
            IsGhostWakeFastSleepActive: _ghostWakeFastSleepActive,
            IsLowBatterySafetyOverrideActive: lowBatteryOverride,
            RoutineWindowNote: routineWindowNote,
            IsPostJobCooldownActive: isPostJobCooldownActive,
            IsOsMaintenanceDampened: isOsMaintenanceDampened,
            ActivityContextLabel: quietContextLabel,
            IsLearningQuietBaselineNow: isLearningQuietBaselineNow);
    }

    private static string ClassifyActiveContext(
        string tier1VetoReason,
        bool isSessionLocked,
        bool anyNonExtWork,
        bool isOsMaintenanceDampened)
    {
        if (tier1VetoReason.StartsWith("active game controller", StringComparison.Ordinal))
            return "Gaming (Controller)";
        if (tier1VetoReason.StartsWith("active game", StringComparison.Ordinal))
            return "Gaming";
        if (tier1VetoReason.StartsWith("active webcam", StringComparison.Ordinal)
            || tier1VetoReason.StartsWith("active microphone", StringComparison.Ordinal))
            return "Call / Camera";
        if (tier1VetoReason.StartsWith("audible audio", StringComparison.Ordinal)
            || tier1VetoReason.StartsWith("post-audio", StringComparison.Ordinal)
            || tier1VetoReason.StartsWith("fullscreen app or video", StringComparison.Ordinal)
            || tier1VetoReason.StartsWith("video playback", StringComparison.Ordinal))
            return "Media / Video";
        if (tier1VetoReason.StartsWith("active Remote Desktop", StringComparison.Ordinal))
            return "Remote Session";
        if (tier1VetoReason.StartsWith("explicitly Allowed", StringComparison.Ordinal))
            return "Allowed Keep-Awake";
        if (tier1VetoReason.StartsWith("recent keyboard or mouse", StringComparison.Ordinal))
            return isSessionLocked
                ? "Session Locked"
                : anyNonExtWork && !isOsMaintenanceDampened
                    ? "Active Work"
                    : "Active Desktop Use";
        return "Active Use";
    }

    private string? DetectNonDisplayTier1Veto(
        SystemTelemetrySnapshot t,
        IReadOnlyList<ExternalRequestInfo> allowedRequests,
        bool rdpWithinHold,
        string rdpClientSuffix,
        GameDetectionSnapshot? game,
        bool isUnattendedGameFallback,
        int stuckDisplayThresholdMinutes,
        bool anyNonExtWork,
        double elapsedSec,
        DateTimeOffset nowUtc)
    {
        var inputIdle = t.KeyboardIdle < t.MouseIdle ? t.KeyboardIdle : t.MouseIdle;
        if (inputIdle < TimeSpan.FromSeconds(15))
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentMicQuietElapsed = TimeSpan.Zero;
            return "recent keyboard or mouse input";
        }

        if (t.HasConnectedController && t.ControllerIdle < TimeSpan.FromSeconds(20))
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentMicQuietElapsed = TimeSpan.Zero;
            return "active game controller input";
        }

        if (rdpWithinHold)
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentMicQuietElapsed = TimeSpan.Zero;
            return $"active Remote Desktop (RDP) session{rdpClientSuffix}";
        }

        if (game is not null && !isUnattendedGameFallback)
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentMicQuietElapsed = TimeSpan.Zero;
            var layerText = FormatGameDetail(game);
            return game.IsInAltTabGrace && !layerText.Contains("Alt-Tab grace", StringComparison.OrdinalIgnoreCase)
                ? $"active game in Alt-Tab grace ({game.ProcessName})"
                : $"active game ({game.ProcessName}, {layerText})";
        }

        var audibleApps = isUnattendedGameFallback
            ? t.ActiveAudioPlaybackApps.Where(a => !MatchesGameProcess(a, game?.ProcessName)).ToList()
            : t.ActiveAudioPlaybackApps;
        if (audibleApps.Count > 0)
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentMicQuietElapsed = TimeSpan.Zero;
            _lastAudioStoppedUtc = nowUtc;
            _lastAudioLabel = string.Join(", ", audibleApps.Take(2));
            _lastAudioWasGameOnly = game is not null && audibleApps.All(a => MatchesGameProcess(a, game.ProcessName));
            return $"audible audio playback ({_lastAudioLabel})";
        }

        if (_lastAudioStoppedUtc.HasValue
            && nowUtc - _lastAudioStoppedUtc.Value < TimeSpan.FromSeconds(15)
            && (!isUnattendedGameFallback || !_lastAudioWasGameOnly))
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentMicQuietElapsed = TimeSpan.Zero;
            return $"post-audio grace window ({_lastAudioLabel})";
        }

        if (t.ActiveMicCaptureApps is { Count: > 0 } micApps)
        {
            var micReason = $"active microphone / voice call ({string.Join(", ", micApps.Take(2))})";
            if (anyNonExtWork)
            {
                _silentMicQuietElapsed = TimeSpan.Zero;
                _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
                return micReason;
            }

            _silentMicQuietElapsed += TimeSpan.FromSeconds(elapsedSec);
            var micCutoff = TimeSpan.FromMinutes(Math.Clamp(stuckDisplayThresholdMinutes, 15, 240));
            if (_silentMicQuietElapsed < micCutoff)
            {
                _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
                return micReason;
            }
        }
        else
        {
            _silentMicQuietElapsed = TimeSpan.Zero;
        }

        if (t.ActiveWebcamApps is { Count: > 0 } webcams)
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            return $"active webcam / video call ({string.Join(", ", webcams.Take(2))})";
        }

        var allowVisualVetoes = !t.IsSessionLocked && t.DisplayPowerState != DisplayState.Off;
        var fullscreenIsOnlyGame = isUnattendedGameFallback
            && (string.IsNullOrWhiteSpace(t.FullscreenAppName) || MatchesGameProcess(t.FullscreenAppName, game?.ProcessName));
        var hasFullscreenVisual = allowVisualVetoes && t.IsFullscreenAppActive && !fullscreenIsOnlyGame;
        var isForegroundVideoApp = !string.IsNullOrWhiteSpace(t.ForegroundAppName)
            && VideoPlayerOrBrowserProcesses.Contains(t.ForegroundAppName);
        var hasWindowedVideoDecode = allowVisualVetoes
            && !hasFullscreenVisual
            && t.GpuVideoDecodePercent >= 12.0
            && isForegroundVideoApp;

        if (hasFullscreenVisual || hasWindowedVideoDecode)
        {
            var visualReason = hasFullscreenVisual
                ? $"fullscreen app or video ({t.FullscreenAppName ?? t.UserNotificationStateText})"
                : $"video playback (GPU decode, {t.ForegroundAppName})";

            if (anyNonExtWork)
            {
                _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
                return visualReason;
            }

            _nonGameFullscreenQuietElapsed += TimeSpan.FromSeconds(elapsedSec);
            var fsCutoff = TimeSpan.FromMinutes(Math.Clamp(stuckDisplayThresholdMinutes, 15, 240));
            if (_nonGameFullscreenQuietElapsed < fsCutoff)
            {
                return visualReason;
            }
        }
        else
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
        }

        if (allowedRequests.Count > 0)
            return $"explicitly Allowed request ({string.Join(", ", allowedRequests.Select(r => r.CallerName).Take(2))})";

        return null;
    }

    private void FeedQuietBaselineAndPruning(
        HeuristicConfig config,
        SystemTelemetrySnapshot telemetry,
        SensitivityProfile profile,
        bool isUnattendedGameFallback,
        bool isMultiPrimaryWork,
        double cpuSmoothed,
        double gpuSmoothed,
        double netSmoothed,
        double diskSmoothed,
        double elapsedMin,
        DateTimeOffset nowUtc,
        List<string> adaptationEvents)
    {
        if (!isUnattendedGameFallback)
        {
            _tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, cpuSmoothed, profile.FloorMarginMultiplier, elapsedMin, isMultiPrimaryWork, nowUtc, adaptationEvents);
        }
        if (!isUnattendedGameFallback && telemetry.IsGpuTelemetryAvailable && config.EnableGpuSignal)
        {
            _tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyGpu, gpuSmoothed, profile.FloorMarginMultiplier, elapsedMin, isMultiPrimaryWork, nowUtc, adaptationEvents);
        }
        _tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetwork, netSmoothed, profile.FloorMarginMultiplier, elapsedMin, isMultiPrimaryWork, nowUtc, adaptationEvents);
        if (telemetry.IsDiskTelemetryAvailable && config.EnableDiskIoSignal)
        {
            _tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyDiskIo, diskSmoothed, profile.FloorMarginMultiplier, elapsedMin, isMultiPrimaryWork, nowUtc, adaptationEvents);
        }
    }

    private double SmoothSignalValue(string key, double rawValue, double elapsedSec)
    {
        if (!_smoothedSignals.TryGetValue(key, out var prev))
        {
            _smoothedSignals[key] = rawValue;
            return rawValue;
        }

        var dt = Math.Clamp(elapsedSec, 0.5, 300.0);
        var alpha = 1.0 - Math.Exp(-dt / SignalSmoothingTauSeconds);
        var next = prev + alpha * (rawValue - prev);
        _smoothedSignals[key] = next;
        return next;
    }

    private HeuristicSignalScore BuildSoftSignalScore(
        string key,
        string displayName,
        double marginMult,
        double rawValue,
        double smoothedValue,
        string rawReadingText,
        string smoothedReadingText,
        string unitSuffix,
        bool enabled,
        bool available,
        bool isWarmingUp)
    {
        var rec = _tracker.GetRecord(key);
        var threshold = _tracker.ComputeEffectiveThreshold(key, marginMult);
        var baselineText = available ? $"floor {rec.MedianP50:F1}{unitSuffix} (edge {rec.UpperP85:F1}{unitSuffix})" : "N/A";
        var workAvgText = rec.WorkSampleMinutes >= 1.0 && rec.WorkP50 > 0
            ? (string.Equals(key, HeuristicBaselineTracker.KeyNetwork, StringComparison.OrdinalIgnoreCase)
                ? KeepAwakeRuleEvaluator.FormatThroughput(rec.WorkP50)
                : $"{rec.WorkP50:F1}{unitSuffix}")
            : null;
        var thresholdText = string.Equals(key, HeuristicBaselineTracker.KeyNetwork, StringComparison.OrdinalIgnoreCase)
            ? KeepAwakeRuleEvaluator.FormatThroughput(threshold)
            : $"{threshold:F1}{unitSuffix}";

        if (!enabled || !available)
        {
            return new HeuristicSignalScore(
                key, displayName, rawReadingText, baselineText, 0, 0, 0,
                SignalReliabilityStatus.Unavailable, false,
                !enabled ? "Disabled in settings" : "Telemetry counter unavailable",
                rec.QuietSampleMinutes,
                20.0,
                rec.WorkSampleMinutes,
                workAvgText,
                thresholdText);
        }

        // Smooth continuous ramp starting cleanly from 0 at UpperP85
        var denom = Math.Max(0.1, threshold - rec.UpperP85);
        var ratio = smoothedValue <= rec.UpperP85
            ? 0.0
            : Math.Clamp((smoothedValue - rec.UpperP85) / denom, 0.0, 2.5);

        // Check Pruned BEFORE WarmingUp so a pruned signal never hides behind "Warming Up" while weight = 0
        var status = rec.IsPruned
            ? SignalReliabilityStatus.Pruned
            : isWarmingUp
                ? SignalReliabilityStatus.WarmingUp
                : rec.ReliabilityWeight < _tracker.GetNominalWeight(key) * 0.9
                    ? SignalReliabilityStatus.DownWeighted
                    : SignalReliabilityStatus.Active;

        var surgeThreshold = _tracker.ComputePrunedSurgeThreshold(key, marginMult, PrunedRelativeSurgeMultiplier);
        var isRelativeSurge = rec.IsPruned && smoothedValue >= surgeThreshold;
        var cappedResidualWeight = Math.Min(_tracker.GetNominalWeight(key), PrunedSurgeResidualWeight);
        var effectiveWeight = rec.IsPruned
            ? (isRelativeSurge ? cappedResidualWeight : 0.0)
            : rec.ReliabilityWeight;
        var contrib = ratio * effectiveWeight;

        string reasonText;
        if (isRelativeSurge)
        {
            reasonText = $"Relative surge (45s avg {smoothedReadingText})";
        }
        else if (rec.IsPruned)
        {
            reasonText = $"Pruned for idle noise (45s avg {smoothedReadingText})";
        }
        else
        {
            var workPart = workAvgText is not null ? $" · Work {workAvgText}" : string.Empty;
            var quietPart = isWarmingUp && rec.QuietSampleMinutes < 20.0
                ? $" · {rec.QuietSampleMinutes:F0}/20m quiet"
                : string.Empty;
            reasonText = $"45s avg {smoothedReadingText}{workPart}{quietPart}";
        }

        return new HeuristicSignalScore(
            key, displayName, rawReadingText, baselineText,
            Math.Round(ratio, 2),
            Math.Round(effectiveWeight, 2),
            Math.Round(contrib, 2),
            status,
            isRelativeSurge,
            reasonText,
            rec.QuietSampleMinutes,
            20.0,
            rec.WorkSampleMinutes,
            workAvgText,
            thresholdText);
    }

    private static TimeSpan GetCombinedInputIdle(SystemTelemetrySnapshot t)
    {
        var min = t.KeyboardIdle < t.MouseIdle ? t.KeyboardIdle : t.MouseIdle;
        if (t.HasConnectedController && t.ControllerIdle < min)
        {
            min = t.ControllerIdle;
        }
        return min;
    }

    public static bool MatchesGameProcess(string? candidate, string? gameProcessName)
    {
        var a = GameDetectionClassifier.NormalizeProcessName(candidate);
        var g = GameDetectionClassifier.NormalizeProcessName(gameProcessName);
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(g))
        {
            return false;
        }

        if (string.Equals(a, g, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Only match separated tokens when the shorter name is >= 4 chars so short titles ("cod", "ark", "eve")
        // never falsely match unrelated executables ("code", "benchmark", "event...")
        if (g.Length >= 4 && IsWholeTokenMatch(a, g))
        {
            return true;
        }

        return a.Length >= 4 && IsWholeTokenMatch(g, a);
    }

    private static bool IsWholeTokenMatch(string haystack, string needle)
    {
        var tokens = haystack.Split([' ', '(', ')', '[', ']', '/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            if (string.Equals(token, needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static string FormatGameDetail(GameDetectionSnapshot game) =>
        !string.IsNullOrWhiteSpace(game.MatchedRuleReason)
            ? game.MatchedRuleReason
            : FormatGameLayer(game.MatchedLayer);

    public static string FormatGameLayer(GameDetectionLayer layer) =>
        layer switch
        {
            GameDetectionLayer.KnownGame => "Game Bar / Store",
            GameDetectionLayer.GameFolder => "Game Library",
            GameDetectionLayer.Launcher => "Game Launcher",
            GameDetectionLayer.ExclusiveFullscreen => "Exclusive Fullscreen",
            GameDetectionLayer.BorderlessWindowed => "Borderless Windowed",
            GameDetectionLayer.LibraryPathOrLauncher => "Library/Launcher",
            GameDetectionLayer.UserAllowlist => "User Allowlist",
            _ => "Game"
        };

    private bool IsRequestExplicitlyAllowed(ExternalRequestInfo req) =>
        req.IsExplicitlyAllowed
        || IsKeyAlwaysAllowed(GetCallerKey(req))
        || IsKeyAlwaysAllowed(req.CallerName);

    private bool IsKeyAlwaysAllowed(string key) =>
        !string.IsNullOrWhiteSpace(key) && _mitigationState.AlwaysAllowedKeys.Contains(key);

    /// <summary>True/false when the request's owning process was measured, null when it couldn't be.</summary>
    private static bool? GetOwnerBusy(SystemTelemetrySnapshot telemetry, string callerKey) =>
        telemetry.RequestOwnerActivity is { } activity && activity.TryGetValue(callerKey, out var owner)
            ? owner.CpuPercent >= OwnerBusyCpuPercent || owner.IoKBps >= OwnerBusyIoKBps
            : null;

    private static string GetCallerKey(ExternalRequestInfo req) =>
        !string.IsNullOrWhiteSpace(req.CanonicalKey) ? req.CanonicalKey : req.CallerName;

    private TemporaryMitigationRecord? FindMitigation(string canonicalKey, MitigationKind kindA, MitigationKind kindB) =>
        _mitigationState.ActiveMitigations.FirstOrDefault(m =>
            (m.Kind == kindA || m.Kind == kindB)
            && (string.Equals(m.CanonicalKey, canonicalKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.TargetName, canonicalKey, StringComparison.OrdinalIgnoreCase)));

    private bool HasNonProbingActiveMitigation(string canonicalKey, MitigationKind kindA, MitigationKind kindB) =>
        FindMitigation(canonicalKey, kindA, kindB) is { State: MitigationState.Active };

    private void ClearCallerTracking(string canonicalKey)
    {
        _perCallerQuietElapsed.Remove(canonicalKey);
        _perCallerCumulativeQuietElapsed.Remove(canonicalKey);
        _perCallerIdleRenewals.Remove(canonicalKey);
        _perCallerDisplayQuietElapsed.Remove(canonicalKey);
        _perCallerOwnerBusyElapsed.Remove(canonicalKey);
    }

    private IReadOnlyList<GhostWakeIncident> GetRecentGhostWakes(HeuristicConfig config, DateTimeOffset nowUtc)
    {
        var cutoff = nowUtc.AddDays(-Math.Clamp(config.RepeatGhostWakeWindowDays, 1, 30));
        return _mitigationState.GhostWakeIncidents
            .Where(g => g.WakeTimeUtc >= cutoff)
            .OrderByDescending(g => g.WakeTimeUtc)
            .ToList();
    }

    private static string NormalizeWakeSourceKey(string rawSource)
    {
        var trimmed = rawSource.Trim();
        var parenIdx = trimmed.LastIndexOf(" (", StringComparison.Ordinal);
        if (parenIdx > 0 && trimmed.EndsWith(')') && trimmed.Length - parenIdx == 6)
        {
            return trimmed[..parenIdx].Trim();
        }
        return trimmed;
    }

    private static HeuristicSignalScore MakeExternalSystemSignalRow(
        IReadOnlyList<ExternalRequestInfo> reqs,
        double quietMinutes,
        int thresholdMinutes,
        bool isDownWeighted,
        bool isActive)
    {
        var names = string.Join(", ", reqs.Select(r => r.CallerName).Take(2));
        return new HeuristicSignalScore(
            SignalKey: "ExternalSystemReq",
            DisplayName: "Power Request",
            CurrentReadingText: isActive ? $"{names} ({quietMinutes:F0}m quiet)" : "None",
            BaselineText: $"Stuck cutoff {thresholdMinutes}m",
            ActivityScore: isDownWeighted ? 0.0 : 1.0,
            ReliabilityWeight: isDownWeighted ? 0.15 : 1.0,
            EffectiveContribution: isDownWeighted ? 0.0 : 1.0,
            Status: isDownWeighted ? SignalReliabilityStatus.DownWeighted : SignalReliabilityStatus.Active,
            IsRelativeSurge: false,
            ReasonText: isDownWeighted
                ? $"Mitigated/down-weighted ({quietMinutes:F0}m+ quiet) with finite TTL"
                : $"Actively holding sleep until {thresholdMinutes}m quiet or caller clears");
    }
}
