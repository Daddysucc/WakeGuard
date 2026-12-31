using System.Globalization;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Evaluates Heuristic Auto-Sleep state with Tier-1 hard presence/media/Allowed vetoes,
/// Tier-2 rolling-EMA-smoothed, baseline-relative work signals with dynamic pruning and relative surge recovery,
/// hysteresis anti-flapping, stricter stuck-DISPLAY guardrails, post-wake ghost-wake detection,
/// and finite-TTL reversible mitigations with automatic Re-Observation Probes.
/// </summary>
public sealed partial class HeuristicAutoSleepEvaluator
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
        public string? RawWakeDetails { get; init; }
    }

    private static readonly Dictionary<HeuristicSensitivity, SensitivityProfile> Profiles = new()
    {
        [HeuristicSensitivity.Conservative] = new(15.0, 10.0, 8.0, 0.38, 0.22, 2.2),
        [HeuristicSensitivity.Balanced] = new(10.0, 7.0, 5.0, 0.45, 0.27, 2.5),
        [HeuristicSensitivity.Responsive] = new(5.0, 4.0, 3.0, 0.52, 0.32, 2.8)
    };

    /// <summary>
    /// Learned-break tuning per sensitivity: sleep once the chance you'd be back within LookAhead minutes (soon enough that
    /// the sleep would only be an annoyance) drops below ReturnProbability, given how breaks like this one (situation,
    /// day, time of day) usually end. A short horizon would sleep at minute 5 on someone whose lunch is always 18 minutes.
    /// </summary>
    private static readonly Dictionary<HeuristicSensitivity, (double LookAhead, double ReturnProbability)> AwayTuning = new()
    {
        [HeuristicSensitivity.Conservative] = (30.0, 0.15),
        [HeuristicSensitivity.Balanced] = (25.0, 0.20),
        [HeuristicSensitivity.Responsive] = (20.0, 0.30)
    };

    public const double ReleaseTauSeconds = 18.0;

    public static double GetSignalSmoothingTauSeconds(string signalKey) => signalKey switch
    {
        HeuristicBaselineTracker.KeyCpu => 30.0,
        HeuristicBaselineTracker.KeyGpu => 30.0,
        KeyGpuComputeEncode => 30.0,
        HeuristicBaselineTracker.KeyDiskIo => 35.0,
        HeuristicBaselineTracker.KeyNetworkDown => 35.0,
        HeuristicBaselineTracker.KeyNetworkUp => 35.0,
        HeuristicBaselineTracker.KeyNetwork => 35.0,
        _ => 35.0
    };

    public const string KeyGpuComputeEncode = "GpuComputeEncode";
    private const double GpuComputeEncodeMinWorkPercent = 15.0;
    private const double MediaTimelineGraceMinutes = 5.0;
    private const double MediaTimelineMaxHintMinutes = 240.0;
    private const double BluetoothAudioSleepPatienceMinutes = 15.0;
    private const double PostBluetoothAudioPatienceMinutes = 5.0;
    private static readonly TimeSpan PostBluetoothAudioGraceWindow = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan InstallerHoldMaxCap = TimeSpan.FromMinutes(50);

    private static readonly HashSet<string> InstallerAndUpdateProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "msiexec", "TiWorker", "TrustedInstaller", "MoUsoCoreWorker", "setuphost"
    };

    public static readonly TimeSpan UnattendedBurstBridgeDuration = TimeSpan.FromSeconds(50);
    public static readonly TimeSpan PostJobMinWorkDuration = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan PostJobQuietConfirmDuration = TimeSpan.FromSeconds(75);
    public const double PostJobSnapCooldownMinutesAc = 2.5;
    public const double PostJobSnapCooldownMinutesBattery = 2.0;

    private const double PrunedRelativeSurgeMultiplier = 3.5;
    private const double PrunedSurgeResidualWeight = 0.65;
    private const double BriefBlipGraceSeconds = 15.0;

    /// <summary>
    /// A microphone or webcam that stays open with no audio, no input and no system work (a virtual camera, a
    /// voice-effects app, an always-on capture) stops counting as a call after this long. Real calls carry audio or
    /// network traffic, which keeps them held regardless.
    /// </summary>
    public static readonly TimeSpan SilentCaptureCutoff = TimeSpan.FromMinutes(15);

    /// <summary>Input this soon after resume is the input that woke the PC (a bumped mouse), not proof of a user.</summary>
    public static readonly TimeSpan WakeInputGrace = TimeSpan.FromSeconds(5);

    /// <summary>Woken by the user this soon (minutes) after Heuristic put the PC to sleep: that sleep was premature.</summary>
    public const double PrematureReturnWindowMinutes = 10.0;

    /// <summary>Woken by the user this soon after Heuristic put the PC to sleep: that sleep was premature.</summary>
    public static readonly TimeSpan PrematureSleepWindow = TimeSpan.FromMinutes(PrematureReturnWindowMinutes);
    private const double PrematureSleepPatienceMinutes = 5.0;
    private const double MaxSessionPatienceMinutes = 15.0;

    /// <summary>
    /// Smooth plateaued regret for how premature a wake was: full regret (1.0) up to 2 minutes asleep, smooth
    /// exponential decay to 0.0 at <see cref="PrematureReturnWindowMinutes"/> (10 min), and 0.0 beyond that.
    /// </summary>
    public static double ComputeSleepRegret(double minutesAsleep)
    {
        if (!double.IsFinite(minutesAsleep) || minutesAsleep < 0.0)
        {
            return 0.0;
        }
        if (minutesAsleep <= 2.0)
        {
            return 1.0;
        }
        if (minutesAsleep >= PrematureReturnWindowMinutes)
        {
            return 0.0;
        }
        const double k = 0.35;
        var span = PrematureReturnWindowMinutes - 2.0;
        var raw = Math.Exp(-k * (minutesAsleep - 2.0));
        var end = Math.Exp(-k * span);
        return Math.Clamp((raw - end) / (1.0 - end), 0.0, 1.0);
    }

    /// <summary>Input or presence engagement this soon after WakeGuard turned the displays off: treat as premature display-off.</summary>
    public static readonly TimeSpan PrematureDisplayOffWindow = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan QuickWakeDisplayWindow = PrematureDisplayOffWindow;
    public static readonly TimeSpan QuickWakeStrongWindow = TimeSpan.FromSeconds(3);
    private const double PrematureDisplayOffPatienceMinutes = 2.0;
    private const double MaxDisplayPatienceMinutes = 10.0;
    public const double DisplayReturnProbability = 0.3;
    public const double DisplayLookAheadMinutes = 5.0;

    /// <summary>
    /// Weights quick-wake display-off feedback by reaction speed: &lt;= 3s is full weight (1.0),
    /// 3–15s tapers smoothly down to 0.20, and &gt; 15s returns 0.0 (ignored).
    /// </summary>
    public static double ComputeQuickWakeWeight(double reactedSeconds)
    {
        if (!double.IsFinite(reactedSeconds) || reactedSeconds < 0.0 || reactedSeconds > PrematureDisplayOffWindow.TotalSeconds)
        {
            return 0.0;
        }
        if (reactedSeconds <= QuickWakeStrongWindow.TotalSeconds)
        {
            return 1.0;
        }
        var span = PrematureDisplayOffWindow.TotalSeconds - QuickWakeStrongWindow.TotalSeconds;
        var norm = (reactedSeconds - QuickWakeStrongWindow.TotalSeconds) / Math.Max(1.0, span);
        // Smooth exponential taper from 1.0 at 3s down to 0.20 at 15s
        const double decayRate = 2.5;
        var raw = Math.Exp(-decayRate * norm);
        var end = Math.Exp(-decayRate);
        var normalized = (raw - end) / (1.0 - end);
        return Math.Clamp(0.20 + 0.80 * normalized, 0.20, 1.0);
    }

    /// <summary>A wakelock judged stuck within this window is judged again in half the time.</summary>
    public static readonly TimeSpan RepeatOffenderWindow = TimeSpan.FromDays(14);

    /// <summary>A wakelock whose mitigation the user undid within this window gets twice the patience.</summary>
    public static readonly TimeSpan UserTrustWindow = TimeSpan.FromDays(30);

    /// <summary>
    /// A request's owning process counts as working (so its wakelock isn't stuck) at or above this share of the
    /// whole machine's CPU (1% = a sixth of one core on a 16-thread CPU) or this much disk/other I/O.
    /// </summary>
    public const double OwnerBusyCpuPercent = 1.0;
    public static double GetOwnerBusyCpuThreshold(int? logicalCores = null) =>
        Math.Clamp(16.0 / Math.Max(2, logicalCores ?? Environment.ProcessorCount), 0.35, 4.0);
    public const double OwnerBusyIoKBps = 100.0;

    /// <summary>
    /// How long a busy owner can keep its wakelock exempt from the stuck timer while the user is away. Past this,
    /// the wakelock is judged by whole-system activity again, so a process that spins forever can't hold the PC
    /// awake indefinitely (heavy work still holds it through the CPU/GPU/Disk/Network signals).
    /// </summary>
    public static readonly TimeSpan OwnerBusyMaxHold = TimeSpan.FromHours(3);

    private readonly HeuristicBaselineTracker _tracker;
    private readonly HeuristicMitigationStoreState _mitigationState;

    private sealed class SignalFilterState
    {
        private const int DutyBuckets = 18; // 18 x 5s = 90s rolling window
        private double _s0;
        private double _s1;
        private double _s2;
        private int _sampleCount;
        private int _ringIdx;

        private readonly double[] _bucketAboveSec = new double[DutyBuckets];
        private readonly double[] _bucketTotalSec = new double[DutyBuckets];
        private long _lastBucketId = long.MinValue;
        private double _consecutiveAboveSec;
        private int _aboveEdgeSampleCount;

        public bool HasSmoothed { get; set; }
        public double Smoothed { get; set; }
        public double ContinuityFactor { get; private set; } = 0.25;
        public int AboveEdgeSampleCount => _aboveEdgeSampleCount;

        public void IncrementAboveEdgeStreak() => _aboveEdgeSampleCount = Math.Min(1000, _aboveEdgeSampleCount + 1);
        public void ResetAboveEdgeStreak() => _aboveEdgeSampleCount = 0;

        public void ResetMedianWindow(double value)
        {
            _s0 = value;
            _s1 = value;
            _s2 = value;
            _sampleCount = 1;
            _ringIdx = 1;
        }

        public double PushAndGetMedian(double rawValue)
        {
            switch (_ringIdx)
            {
                case 0: _s0 = rawValue; break;
                case 1: _s1 = rawValue; break;
                default: _s2 = rawValue; break;
            }
            _ringIdx = (_ringIdx + 1) % 3;
            if (_sampleCount < 3)
            {
                _sampleCount++;
            }

            return _sampleCount switch
            {
                1 => _s0,
                2 => Math.Min(_s0, _s1),
                _ => Median3(_s0, _s1, _s2)
            };
        }

        public void UpdateDutyCycle(bool isAboveEdge, double dtSec, DateTimeOffset nowUtc)
        {
            if (!double.IsFinite(dtSec))
            {
                dtSec = 1.0;
            }
            var dt = Math.Clamp(dtSec, 0.5, 30.0);
            var bucketId = nowUtc.ToUnixTimeSeconds() / 5;
            if (_lastBucketId == long.MinValue || bucketId < _lastBucketId)
            {
                Array.Clear(_bucketAboveSec, 0, DutyBuckets);
                Array.Clear(_bucketTotalSec, 0, DutyBuckets);
                _consecutiveAboveSec = 0.0;
                _lastBucketId = bucketId;
            }
            else
            {
                var advance = bucketId - _lastBucketId;
                if (advance >= DutyBuckets)
                {
                    Array.Clear(_bucketAboveSec, 0, DutyBuckets);
                    Array.Clear(_bucketTotalSec, 0, DutyBuckets);
                    _consecutiveAboveSec = 0.0;
                }
                else
                {
                    for (var step = 1; step <= advance; step++)
                    {
                        var clearSlot = (int)(((_lastBucketId + step) % DutyBuckets + DutyBuckets) % DutyBuckets);
                        _bucketAboveSec[clearSlot] = 0.0;
                        _bucketTotalSec[clearSlot] = 0.0;
                    }
                }
                _lastBucketId = bucketId;
            }

            var slot = (int)((bucketId % DutyBuckets + DutyBuckets) % DutyBuckets);
            _bucketTotalSec[slot] += dt;
            if (isAboveEdge)
            {
                _bucketAboveSec[slot] += dt;
                _consecutiveAboveSec = Math.Min(90.0, _consecutiveAboveSec + dt);
            }
            else
            {
                _consecutiveAboveSec = 0.0;
            }

            double aboveSum = 0.0;
            double totalSum = 0.0;
            for (var i = 0; i < DutyBuckets; i++)
            {
                aboveSum += _bucketAboveSec[i];
                totalSum += _bucketTotalSec[i];
            }

            var duty90 = totalSum > 0.0 ? Math.Clamp(aboveSum / Math.Max(90.0, totalSum), 0.0, 1.0) : 0.0;
            var streakDuty = Math.Clamp(_consecutiveAboveSec / 35.0, 0.0, 1.0);
            var effectiveDuty = Math.Max(duty90, streakDuty);
            ContinuityFactor = Math.Clamp((effectiveDuty - 0.20) / 0.45, 0.25, 1.0);
        }

        private static double Median3(double a, double b, double c)
        {
            if (a > b) (a, b) = (b, a);
            if (b > c) (b, c) = (c, b);
            if (a > b) (a, b) = (b, a);
            return b;
        }
    }

    private readonly Dictionary<string, double> _smoothedSignals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SignalFilterState> _signalFilters = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _lastDiskResourceSampleUtc;
    private DateTimeOffset? _lastGpuResourceSampleUtc;

    private readonly Dictionary<string, TimeSpan> _perCallerQuietElapsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TimeSpan> _perCallerCumulativeQuietElapsed = new(StringComparer.OrdinalIgnoreCase);
    // How long each audio-driver wakelock has been held with nothing playing, whether you were here or not
    private readonly Dictionary<string, TimeSpan> _silentAudioHeldElapsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _perCallerIdleRenewals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TimeSpan> _perCallerDisplayQuietElapsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TimeSpan> _perCallerOwnerBusyElapsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (ExternalRequestInfo Req, DateTimeOffset MitigatedAtUtc, bool CleanGraded)> _mitigatedSystemCallersThisAbsence = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (ExternalRequestInfo Req, DateTimeOffset MitigatedAtUtc, bool CleanGraded)> _mitigatedDisplayCallersThisAbsence = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, ExternalRequestInfo> _mitigatedSystemCallersAtSleep = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, ExternalRequestInfo> _mitigatedDisplayCallersAtDisplayOff = new(StringComparer.OrdinalIgnoreCase);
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
    private TimeSpan _workBurstBridgeElapsed = TimeSpan.Zero;
    private TimeSpan _postJobQuietConfirmElapsed = TimeSpan.Zero;
    private TimeSpan _osMaintenanceHoldElapsed = TimeSpan.Zero;
    private TimeSpan _installerHoldElapsed = TimeSpan.Zero;
    private DateTimeOffset? _lastBluetoothAudioUtc;

    public BaselinePowerContext ActivePowerContext { get; private set; } = BaselinePowerContext.Ac;
    public PhysicalDisplayContext ActiveDisplayContext { get; private set; } = PhysicalDisplayContext.ExternalMonitorConnected;
    private DateTimeOffset? _delayUntilUtc;
    private double _sessionExtraPatienceMinutes;
    private bool _displayTurnedOffSinceActivity;
    private bool _ghostWakeFastSleepActive;
    private bool _postJobCooldownActive;
    private bool _postJobCooldownLogged;
    private string? _lastUnattendedJobKind;
    private bool _osMaintenanceDampenedLogged;
    private bool _installerCapLogged;
    private LearnedRoutineBand? _lastLoggedRoutineBand;

    // Apps and signals busy strictly during absence (combinedInputIdle >= AwayStartIdle) so pre-departure usage never leaks into feedback.
    // Snapshots survive Reset so the outcome of a sleep can be credited proportionally.
    private static readonly TimeSpan BackgroundAppGrace = TimeSpan.FromMinutes(5);
    private const double MaxAbsenceCreditSeconds = 300.0;
    private const double AbsenceQuietDecayTauSeconds = 300.0;
    private const double AbsenceTrailingQuietNoPunishSeconds = 90.0;
    private readonly Dictionary<string, double> _absenceBusyAppSeconds = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, double> _appsBusyAtSleep = new(StringComparer.OrdinalIgnoreCase);
    private double _absenceTrailingQuietSeconds;
    private double _trailingQuietAtSleepSec;

    private readonly Dictionary<string, double> _absenceSignalActivitySeconds = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, double> _signalsActiveAtSleep = new(StringComparer.OrdinalIgnoreCase);
    private const double SignalActiveForFeedback = 0.2;
    private TimeSpan _backgroundAppHoldElapsed = TimeSpan.Zero;
    private readonly List<string> _deferredAdaptationEvents = [];

    private bool _mediaCutoffAnnounced;
    private TimeSpan _backgroundIoHoldElapsed;
    private string? _learnedStreamHost;
    private string? _currentJobApp;
    private DateTimeOffset _currentJobStartedUtc;
    private double _currentJobSustainedSeconds;
    private bool _currentJobStartRecorded;
    private DateTimeOffset _lastJobSeenUtc;
    private string? _jobWaitKey;
    private TimeSpan _explorerCopyZeroIoElapsed = TimeSpan.Zero;
    private bool _suspendedPendingResume;
    private string? _lastDetectedGameProcessName;
    private TimeSpan _lastDetectedGameGpuQuietElapsed = TimeSpan.Zero;
    private DateTimeOffset _learnedStreamUntilUtc;
    private readonly StreamEndTracker _streamEnd = new();
    private readonly StreamingClientTracker _streamClients = new();
    private bool _mediaLeftPlayingNow;
    private bool _mediaCutoffAtSleep;
    private string? _departureApp;
    private DateTimeOffset? _lastHibernateUtc;

    /// <summary>
    /// Whether this absence calls for hibernate rather than sleep (laptops: you'll probably be gone for hours), with the
    /// reason. Recomputed on every evaluation; the coordinator uses it when the configured action is Sleep.
    /// </summary>
    public bool PreferHibernateNow { get; private set; }
    public string? HibernateReason { get; private set; }

    /// <summary>Median minutes until you're probably back from the current absence (null while present or unknown).</summary>
    public double? ExpectedMinutesUntilBack { get; private set; }
    private string? _appInFrontAtSleep;
    private const double MinMediaCutoffMinutes = 45.0;
    // Up to a 4K stream (~25 Mbit/s): heavier traffic is a real download and still holds
    private const double MaxMediaStreamKBps = 3500.0;
    private TimeSpan _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
    private TimeSpan _silentCaptureQuietElapsed = TimeSpan.Zero;
    private PostWakeObservationWindow? _postWakeObs;
    private string? _lastPostWakeOutcomeNote;

    // Phase 3: Multi-label activity classifier (30s per-flag hysteresis), HPD state, and multitask-aware departure transitions
    private readonly ActivityClassifier _activityClassifier = new();
    private TimeSpan _humanNotPresentElapsed = TimeSpan.Zero;
    private static readonly TimeSpan HumanNotPresentCleanDepartureDuration = TimeSpan.FromSeconds(50);
    private static readonly TimeSpan DepartureExitMatchWindow = TimeSpan.FromSeconds(60);
    private const double MaxHysteresisTickSeconds = 35.0;
    private bool? _prevOnBattery;
    private bool? _prevHasExternalMonitor;
    private bool _prevBluetoothConnected;
    private bool _prevRawGaming;
    private bool _prevRawWatchingVideo;
    private bool _prevRawRemote;
    private string? _prevFullscreenApp;
    private DateTimeOffset? _lastUnconditionalExitUtc;
    private DateTimeOffset? _lastAppSessionExitUtc;
    private DateTimeOffset? _lastRecordedStreamEndUtc;
    private TimeSpan _sustainedActiveInputElapsed = TimeSpan.Zero;
    private DepartureTransitionKind _latchedDepartureTransition = DepartureTransitionKind.MidTask;

    public ActivityFlags ActiveActivities => _activityClassifier.ActiveFlags;
    public ActivityFlags RawActivities => _activityClassifier.RawFlags;
    public DepartureTransitionKind ActiveDepartureTransition => _latchedDepartureTransition;
    public UnifiedAwayPosterior? LastUnifiedPosterior { get; private set; }
    public MultitaskActivityPolicy? LastMultitaskPolicy { get; private set; }

    // Survives Reset (which runs right before the power action and again on resume) so a quick return can be judged
    private DateTimeOffset? _lastSleepExecutedUtc;
    private DateTimeOffset? _prematureSleepCheckUntilUtc;
    private DateTimeOffset _prematureSleepAtUtc;
    private DateTimeOffset _prematureSleepResumedUtc;

    // Display-off regret: quick wake right after WakeGuard turned the displays off means you were still there
    private DateTimeOffset? _displayTurnedOffAtUtc;
    private bool _displayTurnedOffByWakeGuard;
    private ActivityFlags _displayTurnedOffActivities = ActivityFlags.Normal;
    private string? _displayTurnedOffApp;
    private double _displayExtraPatienceMinutes;

    // Context captured on the most recent evaluation tick so MarkDisplayTurnedOff records exact display-off metadata
    private ActivityFlags _lastEvaluatedActivities = ActivityFlags.Normal;
    private string? _lastEvaluatedDepartureApp;
    private bool _lastEvaluatedWasExplicitDeparture;

    // Phase 5: Lid-closed thermal/drain ("hot-bag") emergency guard + sensor-dropout baseline freeze tracking
    private readonly HotBagThermalGuard _hotBagGuard = new();
    private readonly HashSet<string> _frozenDropoutSignals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _dropoutRecoverySettleUntil = new(StringComparer.OrdinalIgnoreCase);
    private PhysicalDisplayContext? _latchedDisplayContext;

    public HeuristicAutoSleepEvaluator(
        HeuristicBaselineTracker tracker,
        HeuristicMitigationStoreState? mitigationState = null)
    {
        _tracker = tracker;
        _mitigationState = mitigationState ?? new HeuristicMitigationStoreState();
    }

    public HeuristicBaselineTracker Tracker => _tracker;
    public HeuristicMitigationStoreState Mitigations => _mitigationState;

    public void Reset(DateTimeOffset armedUtc) => Reset(armedUtc, clearPendingSleepOutcome: false);

    public void Reset(DateTimeOffset armedUtc, bool clearPendingSleepOutcome)
    {
        if (clearPendingSleepOutcome)
        {
            _lastSleepExecutedUtc = null;
            _lastHibernateUtc = null;
            _appsBusyAtSleep.Clear();
            _signalsActiveAtSleep.Clear();
            _mitigatedSystemCallersAtSleep.Clear();
            _mitigatedDisplayCallersAtDisplayOff.Clear();
            _mediaCutoffAtSleep = false;
            _appInFrontAtSleep = null;
            _trailingQuietAtSleepSec = 0.0;
            _deferredAdaptationEvents.Clear();
        }

        _armedUtc = armedUtc;
        _lastTickUtc = armedUtc;
        _lastAudioStoppedUtc = null;
        _lastAudioWasGameOnly = false;
        _phase = HeuristicPhase.QuietObservation;
        _quietElapsed = TimeSpan.Zero;
        _transientBlipElapsed = TimeSpan.Zero;
        _backgroundWorkElapsed = TimeSpan.Zero;
        _unattendedWorkDuration = TimeSpan.Zero;
        _workBurstBridgeElapsed = TimeSpan.Zero;
        _postJobQuietConfirmElapsed = TimeSpan.Zero;
        _osMaintenanceHoldElapsed = TimeSpan.Zero;
        _installerHoldElapsed = TimeSpan.Zero;
        _lastBluetoothAudioUtc = null;
        _delayUntilUtc = null;
        _jobWait = null;
        _jobWaitKey = null;
        _jobWaitUntilUtc = default;
        _postWakeObs = null;
        _learnedStreamHost = null;
        _learnedStreamUntilUtc = default;
        _departureApp = null;
        _mediaCutoffAnnounced = false;
        _mediaLeftPlayingNow = false;
        _backgroundAppHoldElapsed = TimeSpan.Zero;
        _backgroundIoHoldElapsed = TimeSpan.Zero;
        PreferHibernateNow = false;
        HibernateReason = null;
        ExpectedMinutesUntilBack = null;
        _sessionExtraPatienceMinutes = 0;
        _displayTurnedOffSinceActivity = false;
        _ghostWakeFastSleepActive = false;
        _postJobCooldownActive = false;
        _postJobCooldownLogged = false;
        _lastUnattendedJobKind = null;
        _osMaintenanceDampenedLogged = false;
        _installerCapLogged = false;
        _lastLoggedRoutineBand = null;
        _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
        _silentCaptureQuietElapsed = TimeSpan.Zero;
        _activityClassifier.Reset();
        _humanNotPresentElapsed = TimeSpan.Zero;
        _prevOnBattery = null;
        _prevHasExternalMonitor = null;
        _prevBluetoothConnected = false;
        _prevRawGaming = false;
        _prevRawWatchingVideo = false;
        _prevRawRemote = false;
        _prevFullscreenApp = null;
        _lastUnconditionalExitUtc = null;
        _lastAppSessionExitUtc = null;
        _lastRecordedStreamEndUtc = null;
        _sustainedActiveInputElapsed = TimeSpan.Zero;
        _latchedDepartureTransition = DepartureTransitionKind.MidTask;
        LastMultitaskPolicy = null;
        LastUnifiedPosterior = null;
        _prematureSleepCheckUntilUtc = null;
        _displayTurnedOffAtUtc = null;
        _displayTurnedOffByWakeGuard = false;
        _displayTurnedOffActivities = ActivityFlags.Normal;
        _displayTurnedOffApp = null;
        _displayExtraPatienceMinutes = 0;
        _lastEvaluatedActivities = ActivityFlags.Normal;
        _lastEvaluatedDepartureApp = null;
        _lastEvaluatedWasExplicitDeparture = false;
        _hotBagGuard.Reset();
        _frozenDropoutSignals.Clear();
        _dropoutRecoverySettleUntil.Clear();
        _latchedDisplayContext = null;
        _perCallerQuietElapsed.Clear();
        _perCallerCumulativeQuietElapsed.Clear();
        _silentAudioHeldElapsed.Clear();
        _perCallerIdleRenewals.Clear();
        _perCallerDisplayQuietElapsed.Clear();
        _perCallerOwnerBusyElapsed.Clear();
        _mitigatedSystemCallersThisAbsence.Clear();
        _mitigatedDisplayCallersThisAbsence.Clear();
        _previousNonAllowedSystemKeys.Clear();
        _smoothedSignals.Clear();
        _signalFilters.Clear();
        _lastDiskResourceSampleUtc = null;
        _lastGpuResourceSampleUtc = null;
        _absenceBusyAppSeconds.Clear();
        _absenceSignalActivitySeconds.Clear();
        _absenceTrailingQuietSeconds = 0.0;
        _explorerCopyZeroIoElapsed = TimeSpan.Zero;
        _suspendedPendingResume = false;
        _lastDetectedGameProcessName = null;
        _lastDetectedGameGpuQuietElapsed = TimeSpan.Zero;
        _currentJobApp = null;
        _currentJobSustainedSeconds = 0.0;
        _currentJobStartRecorded = false;
        _streamEnd.Reset();
        _streamClients.Reset();
    }

    public void BeginPostWakeObservation(
        LastWakeInfo? wakeInfo,
        DateTimeOffset resumedUtc,
        HeuristicConfig? config = null)
    {
        if (_lastHibernateUtc is { } hibernatedAt && resumedUtc >= hibernatedAt)
        {
            var hibernateDuration = resumedUtc - hibernatedAt;
            if (hibernateDuration < TimeSpan.FromHours(1))
            {
                // Back within the hour of a hibernate: the slow resume wasn't worth it, so be more careful choosing it next time
                var caution = _tracker.AddHibernateCaution(resumedUtc);
                _deferredAdaptationEvents.Add($"Resumed {(int)hibernateDuration.TotalMinutes}m after a hibernate: choosing hibernate more carefully from now on (caution {caution:0.#}).");
            }
            else if (_tracker.GetHibernateCaution(resumedUtc) > 0)
            {
                // Clean long hibernate reduces caution directly rather than waiting only on 30-day fade
                var caution = _tracker.ReduceHibernateCaution(resumedUtc);
                _deferredAdaptationEvents.Add($"Clean {hibernateDuration.TotalHours:0.#}h hibernate completed: reducing hibernate caution ({caution:0.#}).");
            }
        }
        _lastHibernateUtc = null;

        var obsMinutes = Math.Clamp(config?.GhostWakeObservationMinutes ?? 4, 1, 15);
        var rawSource = string.IsNullOrWhiteSpace(wakeInfo?.WakeSource)
            ? "Unknown wake source"
            : WakeTimerSource.Describe(wakeInfo.WakeSource.Trim(), wakeInfo.Details);
        var canonicalSource = NormalizeWakeSourceKey(rawSource);

        _postWakeObs = new PostWakeObservationWindow
        {
            StartedUtc = resumedUtc,
            EndsUtc = resumedUtc + TimeSpan.FromMinutes(obsMinutes),
            CanonicalWakeSource = canonicalSource,
            RawWakeSource = rawSource,
            RawWakeDetails = wakeInfo?.Details
        };
        _lastPostWakeOutcomeNote = $"Observing post-wake activity for {obsMinutes}m ({rawSource})";

        // Heuristic put the PC to sleep recently: if you're back within PrematureSleepWindow, that sleep gets graded regret
        if (_lastSleepExecutedUtc is { } sleptAt && resumedUtc < sleptAt)
        {
            // Backward system-clock jump: discard sleep feedback snapshots cleanly without crediting
            _appsBusyAtSleep.Clear();
            _signalsActiveAtSleep.Clear();
            _mitigatedSystemCallersAtSleep.Clear();
            _mediaCutoffAtSleep = false;
            _appInFrontAtSleep = null;
        }
        else if (_lastSleepExecutedUtc is { } sleptAt2
            && resumedUtc - sleptAt2 < PrematureSleepWindow)
        {
            _prematureSleepAtUtc = sleptAt2;
            _prematureSleepResumedUtc = resumedUtc;
            _prematureSleepCheckUntilUtc = resumedUtc + TimeSpan.FromMinutes(2);
        }
        else if (_lastSleepExecutedUtc is { } slept && resumedUtc - slept >= PrematureSleepWindow)
        {
            if (_appsBusyAtSleep.Count > 0 && _trailingQuietAtSleepSec < AbsenceTrailingQuietNoPunishSeconds)
            {
                // Slept cleanly past the premature window while these apps were still working right at sleep
                CreditApps(_appsBusyAtSleep, cared: false, resumedUtc, _deferredAdaptationEvents);
            }
            if (_signalsActiveAtSleep.Count > 0 && _trailingQuietAtSleepSec < AbsenceTrailingQuietNoPunishSeconds)
            {
                CreditSignals(_signalsActiveAtSleep, cared: false, resumedUtc, _deferredAdaptationEvents);
            }
            _tracker.RecordSleepLambdaOutcome(slept, prematureOrCancelled: false, recordedAtUtc: resumedUtc);
            foreach (var (mitKey, mitReq) in _mitigatedSystemCallersAtSleep)
            {
                _tracker.RecordWakelockSilentOverrideClean(mitReq, mitKey, WakelockRequestScope.SystemSleep, resumedUtc);
            }
            _appsBusyAtSleep.Clear();
            _signalsActiveAtSleep.Clear();
            _mitigatedSystemCallersAtSleep.Clear();
            if (_mediaCutoffAtSleep)
            {
                _tracker.DecayMediaPatienceOnCleanSleep(resumedUtc);
                _mediaCutoffAtSleep = false;
            }
            _sessionExtraPatienceMinutes = Math.Max(0.0, _sessionExtraPatienceMinutes - PrematureSleepPatienceMinutes * 0.5);
            CreditAppInFront(cameStraightBack: false, resumedUtc, _deferredAdaptationEvents);
        }
        _lastSleepExecutedUtc = null;
    }

    public bool WasSleepRecordedRecently(DateTimeOffset nowUtc, TimeSpan window) =>
        _lastSleepExecutedUtc is { } prev && (nowUtc - prev).Duration() <= window;

    /// <summary>Called right before Heuristic executes its sleep/hibernate action.</summary>
    public void NoteSleepExecuted(DateTimeOffset nowUtc, bool hibernated = false)
    {
        CompleteCleanDisplayOffIfEligible(nowUtc);
        var alreadyRecordedRecently = _lastSleepExecutedUtc is { } prev
                                      && (nowUtc - prev).Duration() < TimeSpan.FromMinutes(2);
        _lastHibernateUtc = hibernated ? nowUtc : null;
        _lastSleepExecutedUtc = nowUtc;
        _appsBusyAtSleep = SnapshotAbsenceApps();
        _signalsActiveAtSleep = SnapshotAbsenceSignals();
        _trailingQuietAtSleepSec = _absenceTrailingQuietSeconds;
        _mediaCutoffAtSleep = _mediaLeftPlayingNow;
        _appInFrontAtSleep = _departureApp;
        _mitigatedSystemCallersAtSleep = _mitigatedSystemCallersThisAbsence
            .Where(kv => !kv.Value.CleanGraded)
            .ToDictionary(kv => kv.Key, kv => kv.Value.Req, StringComparer.OrdinalIgnoreCase);
        _mitigatedSystemCallersThisAbsence.Clear();
        _unattendedWorkDuration = TimeSpan.Zero;
        _postJobQuietConfirmElapsed = TimeSpan.Zero;
        _postJobCooldownActive = false;
        _postJobCooldownLogged = false;
        if (!alreadyRecordedRecently)
        {
            _tracker.RecordSleepTriggered(nowUtc);
        }
    }

    private void CompleteCleanDisplayOffIfEligible(DateTimeOffset nowUtc)
    {
        if (!_displayTurnedOffByWakeGuard
            || _displayTurnedOffAtUtc is not { } offAt
            || nowUtc - offAt < TimeSpan.FromSeconds(60))
        {
            return;
        }

        _displayExtraPatienceMinutes = Math.Max(0.0, _displayExtraPatienceMinutes - 1.0);
        if (!string.IsNullOrEmpty(_displayTurnedOffApp))
        {
            _tracker.RecordAppDisplayOutcome(_displayTurnedOffApp, premature: false, nowUtc);
        }
        _tracker.RecordActivityDisplayOutcome(_displayTurnedOffActivities, premature: false, nowUtc);
        foreach (var (k, req) in _mitigatedDisplayCallersAtDisplayOff)
        {
            _tracker.RecordWakelockSilentOverrideClean(req, k, WakelockRequestScope.DisplayOnly, nowUtc);
        }
        _mitigatedDisplayCallersAtDisplayOff.Clear();
        ClearPendingDisplayOffQuickWake();
    }

    /// <summary>Passive per-app feedback once a sleep's outcome is known (no clicks needed: coming back is the signal).</summary>
    private void CreditAppInFront(bool cameStraightBack, DateTimeOffset nowUtc, List<string> events, double regretScale = 1.0)
    {
        if (_appInFrontAtSleep is not { Length: > 0 } app || HeuristicBaselineTracker.IsSelfProcess(app))
        {
            _appInFrontAtSleep = null;
            return;
        }
        var patience = _tracker.RecordAppSleepOutcome(app, cameStraightBack, nowUtc, regretScale);
        if (cameStraightBack && regretScale > 0)
        {
            var waitText = HeuristicBaselineTracker.FormatPatiencePhrase(patience);
            events.Add($"You came straight back after a sleep with {app} in front: {waitText} when you leave {app} in front.");
        }
        _appInFrontAtSleep = null;
    }

    private void ObjectToMediaCutoff(DateTimeOffset nowUtc, List<string> events, double regretScale = 1.0)
    {
        if (regretScale <= 0)
        {
            return;
        }
        var extra = _tracker.AddMediaPatience(nowUtc, regretScale);
        events.Add($"You objected to sleeping with media left playing (a long movie or playlist?): waiting +{extra:0}m longer before media stops holding the PC awake.");
    }

    /// <summary>Signals weighted by activity accumulated strictly while away (for proportional blame splitting).</summary>
    private Dictionary<string, double> SnapshotAbsenceSignals() =>
        _absenceSignalActivitySeconds
            .Where(kv => kv.Value > 0.0)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

    private void CreditSignals(IReadOnlyDictionary<string, double> signals, bool cared, DateTimeOffset nowUtc, List<string> events, double regretScale = 1.0)
    {
        foreach (var note in _tracker.RecordSignalFeedback(signals, cared, nowUtc, regretScale))
        {
            events.Add(note + ".");
        }
    }

    private Dictionary<string, double> SnapshotAbsenceApps() =>
        _absenceBusyAppSeconds
            .Where(kv => kv.Value > 0.0)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

    private bool IsAppAlwaysAllowed(string appKey)
    {
        if (IsKeyAlwaysAllowed(appKey))
        {
            return true;
        }
        foreach (var k in _mitigationState.AlwaysAllowedKeys)
        {
            if (string.Equals(HeuristicBaselineTracker.AppKey(k), appKey, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private void CreditApps(IReadOnlyDictionary<string, double> appDurations, bool cared, DateTimeOffset nowUtc, List<string> events, double regretScale = 1.0)
    {
        var eligible = appDurations
            .Where(kv => kv.Value > 0.0 && !IsAppAlwaysAllowed(kv.Key) && !HeuristicBaselineTracker.IsSelfProcess(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var app in _tracker.RecordAppFeedback(eligible, cared, nowUtc, regretScale))
        {
            events.Add(HeuristicBaselineTracker.DescribeAppCare(app, _tracker.GetAppCare(app)) + ".");
        }
    }

    /// <summary>
    /// The pre-sleep wakelock re-check found a request the regular poll hadn't seen yet: hold the countdown briefly
    /// so the next ticks can judge it, without throwing away the quiet time already observed.
    /// </summary>
    public void DeferSleepForRecheck(TimeSpan delay, DateTimeOffset nowUtc)
    {
        var until = nowUtc + delay;
        if (!_delayUntilUtc.HasValue || _delayUntilUtc.Value < until)
        {
            _delayUntilUtc = until;
        }
        _phase = _displayTurnedOffSinceActivity ? HeuristicPhase.DisplayDimmed : HeuristicPhase.QuietObservation;
    }

    public void UpdatePostWakeSource(LastWakeInfo? wakeInfo, HeuristicConfig? config = null)
    {
        if (_postWakeObs is null || wakeInfo is null || string.IsNullOrWhiteSpace(wakeInfo.WakeSource))
        {
            return;
        }

        var obsMinutes = Math.Clamp(config?.GhostWakeObservationMinutes ?? 4, 1, 15);
        var rawSource = WakeTimerSource.Describe(wakeInfo.WakeSource.Trim(), wakeInfo.Details);
        _postWakeObs = new PostWakeObservationWindow
        {
            StartedUtc = _postWakeObs.StartedUtc,
            EndsUtc = _postWakeObs.EndsUtc,
            RawWakeSource = rawSource,
            CanonicalWakeSource = NormalizeWakeSourceKey(rawSource),
            RawWakeDetails = wakeInfo.Details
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
        if (rec.Kind is MitigationKind.SoftStuckRequest or MitigationKind.TemporaryRequestOverride
            && !string.IsNullOrWhiteSpace(rec.CanonicalKey))
        {
            var history = GetWakelockHistory(rec.CanonicalKey);
            history.UserReverts++;
            history.LastUserRevertUtc = _lastTickUtc ?? DateTimeOffset.UtcNow;
            _tracker.RecordWakelockUserRevert(
                new ExternalRequestInfo(rec.TargetName, rec.MitigatedRequestFlags, false, rec.CallerType, rec.CanonicalKey, rec.RawTargetName),
                rec.CanonicalKey,
                rec.RequestScope ?? WakelockRequestScope.SystemSleep,
                _lastTickUtc ?? DateTimeOffset.UtcNow);
        }
        ClearCallerTracking(rec.CanonicalKey);
        return rec;
    }

    public IReadOnlyList<TemporaryMitigationRecord> MarkAlwaysAllowed(string canonicalKeyOrTarget, DateTimeOffset? addedAtUtc = null)
    {
        var ts = addedAtUtc ?? _lastTickUtc ?? DateTimeOffset.UtcNow;
        var key = canonicalKeyOrTarget.Trim();
        if (!string.IsNullOrWhiteSpace(key))
        {
            _mitigationState.AlwaysAllowedKeys.Add(key);
            if (!_mitigationState.AlwaysAllowedAddedUtc.TryGetValue(key, out var existingTs)
                || existingTs == default
                || existingTs == DateTimeOffset.MinValue)
            {
                _mitigationState.AlwaysAllowedAddedUtc[key] = ts;
            }
        }

        var removed = _mitigationState.ActiveMitigations
            .Where(m => string.Equals(m.CanonicalKey, key, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(m.TargetName, key, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var r in removed)
        {
            _mitigationState.ActiveMitigations.Remove(r);
            _mitigationState.AlwaysAllowedKeys.Add(r.CanonicalKey);
            if (!_mitigationState.AlwaysAllowedAddedUtc.TryGetValue(r.CanonicalKey, out var existingTs)
                || existingTs == default
                || existingTs == DateTimeOffset.MinValue)
            {
                _mitigationState.AlwaysAllowedAddedUtc[r.CanonicalKey] = ts;
            }
            ClearCallerTracking(r.CanonicalKey);
        }

        return removed;
    }

    public bool RemoveAlwaysAllowedKey(string? canonicalKey, string? canonicalName)
    {
        var changed = false;
        if (!string.IsNullOrWhiteSpace(canonicalKey))
        {
            var trimmedKey = canonicalKey.Trim();
            if (_mitigationState.AlwaysAllowedKeys.Remove(trimmedKey)) changed = true;
            if (_mitigationState.AlwaysAllowedAddedUtc.Remove(trimmedKey)) changed = true;
        }
        if (!string.IsNullOrWhiteSpace(canonicalName))
        {
            var trimmedName = canonicalName.Trim();
            if (_mitigationState.AlwaysAllowedKeys.Remove(trimmedName)) changed = true;
            if (_mitigationState.AlwaysAllowedAddedUtc.Remove(trimmedName)) changed = true;
        }
        return changed;
    }

    public void RecordUserCancelOrDelay(TimeSpan delay, DateTimeOffset nowUtc)
    {
        _phase = HeuristicPhase.QuietObservation;
        _delayUntilUtc = nowUtc + delay;
        _sessionExtraPatienceMinutes = Math.Min(MaxSessionPatienceMinutes, _sessionExtraPatienceMinutes + 3.0);
        _quietElapsed = TimeSpan.Zero;
        _backgroundWorkElapsed = TimeSpan.Zero;
        _displayTurnedOffSinceActivity = false;
        _displayTurnedOffAtUtc = null;
        _displayTurnedOffByWakeGuard = false;
        _ghostWakeFastSleepActive = false;
        _postJobCooldownActive = false;
        _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
        _silentCaptureQuietElapsed = TimeSpan.Zero;
        _tracker.RecordRoutineCancelOrDelay(nowUtc);
        _tracker.RecordSleepLambdaOutcome(nowUtc, prematureOrCancelled: true, regretWeight: 0.75, recordedAtUtc: nowUtc);
        foreach (var (k, entry) in _mitigatedSystemCallersThisAbsence)
        {
            _tracker.RecordWakelockRegret(entry.Req, k, WakelockRequestScope.SystemSleep, 0.75, nowUtc);
        }
        foreach (var (k, entry) in _mitigatedDisplayCallersThisAbsence)
        {
            _tracker.RecordWakelockRegret(entry.Req, k, WakelockRequestScope.DisplayOnly, 0.75, nowUtc);
        }
        _mitigatedSystemCallersThisAbsence.Clear();
        _mitigatedDisplayCallersThisAbsence.Clear();
        CreditApps(SnapshotAbsenceApps(), cared: true, nowUtc, _deferredAdaptationEvents);
        CreditSignals(SnapshotAbsenceSignals(), cared: true, nowUtc, _deferredAdaptationEvents);
        _absenceBusyAppSeconds.Clear();
        _absenceSignalActivitySeconds.Clear();
        if (_mediaLeftPlayingNow)
        {
            ObjectToMediaCutoff(nowUtc, _deferredAdaptationEvents);
            _mediaLeftPlayingNow = false;
        }
    }

    public void RecordDisplayOnlyActionCompleted(TimeSpan cooldown, DateTimeOffset nowUtc)
    {
        _phase = HeuristicPhase.QuietObservation;
        _delayUntilUtc = nowUtc + cooldown;
        _quietElapsed = TimeSpan.Zero;
        _backgroundWorkElapsed = TimeSpan.Zero;
    }

    public void ClearPendingDisplayOffQuickWake()
    {
        _displayTurnedOffAtUtc = null;
        _displayTurnedOffByWakeGuard = false;
        _displayTurnedOffActivities = ActivityFlags.Normal;
        _displayTurnedOffApp = null;
    }

    public void NotifySystemSuspending()
    {
        ClearPendingDisplayOffQuickWake();
        _postWakeObs = null;
        _ghostWakeFastSleepActive = false;
        _suspendedPendingResume = true;
        _hotBagGuard.Reset();
    }

    public void MarkDisplayTurnedOff(
        DateTimeOffset? nowUtc = null,
        ActivityFlags? activeActivities = null,
        string? foregroundApp = null,
        bool? wasExplicitDeparture = null)
    {
        _displayTurnedOffSinceActivity = true;
        if (wasExplicitDeparture ?? _lastEvaluatedWasExplicitDeparture)
        {
            // Never trigger quick-wake display learning after an explicit Locked / lid-closed departure
            _displayTurnedOffByWakeGuard = false;
            _displayTurnedOffAtUtc = null;
            return;
        }

        _displayTurnedOffByWakeGuard = true;
        _displayTurnedOffAtUtc = nowUtc ?? _lastTickUtc ?? DateTimeOffset.UtcNow;
        _displayTurnedOffActivities = activeActivities ?? _lastEvaluatedActivities;
        var resolvedApp = foregroundApp ?? _lastEvaluatedDepartureApp;
        _displayTurnedOffApp = string.IsNullOrWhiteSpace(resolvedApp) ? null : HeuristicBaselineTracker.AppKey(resolvedApp);
        _mitigatedDisplayCallersAtDisplayOff = _mitigatedDisplayCallersThisAbsence
            .Where(kv => !kv.Value.CleanGraded)
            .ToDictionary(kv => kv.Key, kv => kv.Value.Req, StringComparer.OrdinalIgnoreCase);
    }

    public double DisplayExtraPatienceMinutes => _displayExtraPatienceMinutes;

    private double _lastOutcomeElapsedMinutes;
    private TimeSpan _lastOutcomeCombinedIdle;

    public HeuristicEvaluationResult Evaluate(
        HeuristicConfig config,
        SystemTelemetrySnapshot telemetry,
        DateTimeOffset nowUtc,
        bool isModernStandbyS0ix = false,
        bool isHibernateAvailable = true)
    {
        _tickFacts = null;
        _wakelockNotes.Clear();
        _displayHorizonCache.Clear();
        _lastOutcomeElapsedMinutes = 0.0;
        _lastOutcomeCombinedIdle = TimeSpan.Zero;
        var result = EvaluateCore(config, telemetry, nowUtc, isModernStandbyS0ix, isHibernateAvailable);
        if (_lastOutcomeElapsedMinutes > 0.0
            && _lastOutcomeCombinedIdle >= DecisionReplay.AwayFor
            && !result.ShouldHoldSystemAwake)
        {
            _tracker.RecordAwakeWhileAway(nowUtc, _lastOutcomeElapsedMinutes);
        }
        // Explain the decision: plainer notes on the load signals, and a row for everything else that's involved
        var contextRows = BuildContextRows();
        var signals = new List<HeuristicSignalScore>(result.Signals.Count + contextRows.Count);
        for (var i = 0; i < result.Signals.Count; i++)
        {
            signals.Add(DescribeLoadRow(result.Signals[i], telemetry));
        }
        signals.AddRange(contextRows);
        var notesCopy = _wakelockNotes.Count > 0
            ? new Dictionary<string, WakelockNote>(_wakelockNotes, StringComparer.OrdinalIgnoreCase)
            : EmptyWakelockNotes;
        return result with
        {
            Signals = signals,
            WakelockNotes = notesCopy,
        };
    }

    private static readonly IReadOnlyDictionary<string, WakelockNote> EmptyWakelockNotes =
        new Dictionary<string, WakelockNote>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _displayHorizonCache = new(StringComparer.OrdinalIgnoreCase);

    private HeuristicEvaluationResult EvaluateCore(
        HeuristicConfig config,
        SystemTelemetrySnapshot telemetry,
        DateTimeOffset nowUtc,
        bool isModernStandbyS0ix = false,
        bool isHibernateAvailable = true)
    {
        var adaptationEvents = _deferredAdaptationEvents.Count > 0
            ? new List<string>(_deferredAdaptationEvents)
            : [];
        _deferredAdaptationEvents.Clear();
        adaptationEvents.AddRange(_tracker.DrainAdaptationNotes());
        var mitigationEvents = new List<HeuristicMitigationEvent>();
        var profile = Profiles.TryGetValue(config.Sensitivity, out var p) ? p : Profiles[HeuristicSensitivity.Conservative];

        var isBackwardClockJump = _lastTickUtc.HasValue && nowUtc < _lastTickUtc.Value;
        var backwardJumpSpan = isBackwardClockJump ? _lastTickUtc!.Value - nowUtc : TimeSpan.Zero;
        if (backwardJumpSpan > TimeSpan.FromSeconds(5))
        {
            _lastAudioStoppedUtc = null;
            _lastBluetoothAudioUtc = null;
            _learnedStreamHost = null;
            _learnedStreamUntilUtc = default;
            _dropoutRecoverySettleUntil.Clear();
            _delayUntilUtc = null;
            _postWakeObs = null;
            _prematureSleepCheckUntilUtc = null;
            _jobWaitUntilUtc = default;
            _jobWait = null;
        }
        var rawDeltaSec = _lastTickUtc.HasValue
            ? (nowUtc > _lastTickUtc.Value
                ? (nowUtc - _lastTickUtc.Value).TotalSeconds
                : (nowUtc == _lastTickUtc.Value ? 1.0 : 0.0))
            : 1.0;
        var isSuspendOrClockJump = _lastTickUtc.HasValue
            && ((_suspendedPendingResume && rawDeltaSec > 30.0)
                || (_postWakeObs is not null && rawDeltaSec > 180.0)
                || rawDeltaSec > 3600.0);
        _suspendedPendingResume = false;
        double elapsedSec;
        if (isSuspendOrClockJump)
        {
            // A real un-reset suspend or clock jump (either after NotifySystemSuspending or >1h without a tick)
            // must never inject fake quiet time or advance wakelock cutoffs.
            elapsedSec = 1.0;
            _quietElapsed = TimeSpan.Zero;
            _transientBlipElapsed = TimeSpan.Zero;
            _workBurstBridgeElapsed = TimeSpan.Zero;
            _backgroundWorkElapsed = TimeSpan.Zero;
            _postJobQuietConfirmElapsed = TimeSpan.Zero;
            _osMaintenanceHoldElapsed = TimeSpan.Zero;
            _installerHoldElapsed = TimeSpan.Zero;
            _backgroundAppHoldElapsed = TimeSpan.Zero;
            _backgroundIoHoldElapsed = TimeSpan.Zero;
            _explorerCopyZeroIoElapsed = TimeSpan.Zero;
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentCaptureQuietElapsed = TimeSpan.Zero;
            _perCallerQuietElapsed.Clear();
            _perCallerCumulativeQuietElapsed.Clear();
            _perCallerOwnerBusyElapsed.Clear();
            _perCallerDisplayQuietElapsed.Clear();
            _silentAudioHeldElapsed.Clear();
            _smoothedSignals.Clear();
            _signalFilters.Clear();
            _lastDiskResourceSampleUtc = null;
            _lastGpuResourceSampleUtc = null;
            _activityClassifier.ResetPendingTimers();
            if (_postWakeObs is not null && nowUtc > _postWakeObs.EndsUtc + TimeSpan.FromMinutes(2))
            {
                _postWakeObs = null;
            }
        }
        else
        {
            elapsedSec = Math.Clamp(rawDeltaSec, 0.0, 3600.0);
        }
        var outcomeElapsedMinutes = _lastTickUtc.HasValue
            && nowUtc > _lastTickUtc.Value
            && rawDeltaSec <= 180.0
            && !isSuspendOrClockJump
                ? rawDeltaSec / 60.0
                : 0.0;
        var elapsedMin = elapsedSec / 60.0;
        _lastTickUtc = nowUtc;

        // Determine custom or profile quiet target, decaying session patience, adaptive 24h routine, post-job cooldown, ghost-wake fast sleep & low-battery safety
        var onBattery = telemetry.HasBattery && telemetry.IsOnBattery;
        var powerCtx = onBattery ? BaselinePowerContext.Battery : BaselinePowerContext.Ac;
        PhysicalDisplayContext displayCtx;
        if (telemetry.DisplayPowerState == DisplayState.On && telemetry.HasExternalMonitor.HasValue)
        {
            displayCtx = telemetry.HasExternalMonitor.Value
                ? PhysicalDisplayContext.ExternalMonitorConnected
                : PhysicalDisplayContext.InternalPanelOnly;
            _latchedDisplayContext = displayCtx;
        }
        else if (_latchedDisplayContext is { } latched)
        {
            displayCtx = latched;
        }
        else
        {
            displayCtx = telemetry.HasExternalMonitor == false
                ? PhysicalDisplayContext.InternalPanelOnly
                : PhysicalDisplayContext.ExternalMonitorConnected;
        }
        ActivePowerContext = powerCtx;
        ActiveDisplayContext = displayCtx;
        // "Follow my Windows timers" replaces the profile/custom base with the plan's own timeouts (a "Never" timer
        // falls back). Unlike a custom value it keeps routine learning on: Windows' number is a starting point, not a pin.
        double? osSleepMinutes = telemetry.ActivePowerPlanSleepTimeoutSeconds is > 0 and var osSleepSecs ? osSleepSecs / 60.0 : null;
        double? osDisplayMinutes = telemetry.ActivePowerPlanDisplayTimeoutSeconds is > 0 and var osDispSecs ? osDispSecs / 60.0 : null;
        var followingWindowsSleep = config.FollowWindowsTimers && osSleepMinutes.HasValue;
        var hasCustomQuiet = !followingWindowsSleep
            && (onBattery ? config.CustomQuietMinutesBattery > 0 : config.CustomQuietMinutesAc > 0);
        var baseQuietMinutes = followingWindowsSleep
            ? Math.Clamp(osSleepMinutes!.Value, 1.0, 240.0)
            : onBattery
                ? (hasCustomQuiet ? Math.Clamp(config.CustomQuietMinutesBattery, 1, 240) : profile.QuietMinutesBattery)
                : (hasCustomQuiet ? Math.Clamp(config.CustomQuietMinutesAc, 1, 240) : profile.QuietMinutesAc);

        var combinedInputIdle = GetCombinedInputIdle(telemetry);
        _lastOutcomeElapsedMinutes = outcomeElapsedMinutes;
        _lastOutcomeCombinedIdle = combinedInputIdle;

        // Phase 5.3: Lid-closed thermal / rapid-drain ("hot-bag") emergency hibernate bypasses all heuristic holds
        var hotBag = _hotBagGuard.Evaluate(telemetry, combinedInputIdle, nowUtc, config.EnableLidClosedHotBagGuard);
        if (hotBag.IsTriggered)
        {
            PreferHibernateNow = true;
            HibernateReason = hotBag.Reason;
            _phase = HeuristicPhase.PreSleepCountdown;
            var reason = hotBag.Reason ?? "Lid-closed hot-bag emergency hibernate triggered";
            adaptationEvents.Add(reason);
            return new HeuristicEvaluationResult(
                Phase: HeuristicPhase.PreSleepCountdown,
                ShouldHoldSystemAwake: false,
                ShouldTurnOffDisplays: false,
                ShouldTriggerSleepWarning: true,
                CompositeWorkScore: 0.0,
                HoldThreshold: profile.HoldThreshold,
                ReleaseThreshold: profile.ReleaseThreshold,
                QuietElapsed: _quietElapsed,
                QuietTarget: TimeSpan.FromMinutes(1),
                DisplayOffRemaining: null,
                SleepRemaining: TimeSpan.Zero,
                IsWarmingUp: _tracker.IsWarmingUp,
                BaselineMaturityPercent: _tracker.GetBaselineMaturityPercent(),
                PlainEnglishSummary: $"{reason} — hibernating immediately.",
                HoldOrQuietReason: reason,
                StuckExternalRequestNote: null,
                AllowedExternalRequestNote: null,
                Signals: [],
                AdaptationEvents: adaptationEvents,
                ActiveMitigations: GetOrderedActiveMitigations(),
                RecentGhostWakes: GetRecentGhostWakes(config, nowUtc),
                PostWakeObservationNote: _lastPostWakeOutcomeNote,
                MitigationEvents: mitigationEvents,
                ActivityContextLabel: "Hot-Bag Emergency",
                ActiveActivities: telemetry.IsSessionLocked ? ActivityFlags.Locked : ActivityFlags.Normal,
                IsEmergencyHibernateActive: true,
                EmergencyHibernateReason: reason,
                DecisionReason: $"Emergency: Hot-bag hibernate ({reason})",
                Narrative: BuildPlainEnglishNarrative(
                    HeuristicPhase.PreSleepCountdown, config, telemetry, nowUtc,
                    vetoReason: null, signalScores: [], isUnattendedGameFallback: false,
                    isPostJobCooldownActive: false, isGhostWakeFastSleepActive: false,
                    isLowBatteryOverride: false, isOsMaintenanceDampened: false,
                    routineWindowNote: null, topWorkProcessHint: null, safeIoHoldReason: null,
                    busyOwnerCallers: [], pendingWakelock: null, overrideReason: null,
                    emergencyReason: reason),
                WaitReceipt: BuildWaitTimeReceipt(
                    config, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1),
                    isModernStandbyS0ix: false, isLowBatteryOverride: false,
                    isGhostWakeFastSleepActive: false, isPostJobCooldownActive: false,
                    isSessionLocked: telemetry.IsSessionLocked, baseQuietMinutes: baseQuietMinutes,
                    sessionExtraPatienceMinutes: 0, appPatienceMinutes: 0, departureApp: null,
                    pendingWakelock: null, activeHoldLabel: null, isEmergencyHibernate: true));
        }

        var lowBatteryOverride = telemetry.HasBattery
            && telemetry.IsOnBattery
            && config.LowBatteryForceSleepPercent > 0
            && telemetry.BatteryPercent is int batPct
            && batPct > 0
            && batPct <= Math.Clamp(config.LowBatteryForceSleepPercent, 5, 40)
            && combinedInputIdle >= TimeSpan.FromMinutes(2);

        string? routineWindowNote = null;
        var routineBand = LearnedRoutineBand.Learning;
        var routineMultiplier = 1.0;
        var routineQuietMinutes = baseQuietMinutes;
        if (config.EnableAdaptiveRoutineLearning && !hasCustomQuiet && !lowBatteryOverride && !_ghostWakeFastSleepActive)
        {
            var routine = _tracker.EvaluateRoutine(nowUtc);
            routineBand = routine.Band;
            if (routine.Band != LearnedRoutineBand.Learning)
            {
                routineMultiplier = routine.QuietTargetMultiplier;
                if (routine.QuietTargetMultiplier > 1.0)
                {
                    routineQuietMinutes = baseQuietMinutes + Math.Min(5.0, baseQuietMinutes * (routine.QuietTargetMultiplier - 1.0));
                }
                else if (routine.QuietTargetMultiplier < 1.0)
                {
                    routineQuietMinutes = Math.Max(onBattery ? 3.0 : 4.0, baseQuietMinutes * routine.QuietTargetMultiplier);
                }

                if (Math.Abs(routine.QuietTargetMultiplier - 1.0) >= 0.05
                    || routine.Band is LearnedRoutineBand.PeakActive or LearnedRoutineBand.QuietOffHours)
                {
                    routineWindowNote = routine.Summary;
                }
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

        // Learned breaks: how long absences like this one (same situation, day and time of day) usually last. Blended
        // with the routine-based wait by how much evidence there is; bounded around the base wait either way.
        var learningBreaks = config.EnableAdaptiveRoutineLearning && !hasCustomQuiet && !lowBatteryOverride && !_ghostWakeFastSleepActive;
        var awayTuning = AwayTuning.TryGetValue(config.Sensitivity, out var at) ? at : AwayTuning[HeuristicSensitivity.Conservative];
        var absenceStartUtc = _tracker.State.PendingAway?.StartUtc ?? nowUtc - combinedInputIdle;
        // The app in front as you left: its own break habits and earned patience steer the wait (never WakeGuard itself)
        _departureApp = _tracker.State.PendingAway?.ForegroundApp ?? HeuristicBaselineTracker.AppKey(telemetry.ForegroundAppName);
        if (string.IsNullOrEmpty(_departureApp) || HeuristicBaselineTracker.IsSelfProcess(_departureApp))
        {
            _departureApp = null;
        }
        var breakMinMinutes = Math.Max(onBattery ? 3.0 : 4.0, baseQuietMinutes * 0.5);
        var breakMaxMinutes = Math.Max(breakMinMinutes + 1.0, baseQuietMinutes * 2.5);

        // Adaptive hibernate & ExpectedMinutesUntilBack are computed from BuildUnifiedAwayPosterior below.
        PreferHibernateNow = false;
        HibernateReason = null;
        ExpectedMinutesUntilBack = null;
        if (config.AdaptiveHibernate && telemetry.IsOnBattery && lowBatteryOverride && isHibernateAvailable)
        {
            PreferHibernateNow = true;
            HibernateReason = $"battery low ({telemetry.BatteryPercent}%): hibernate keeps your work safe if it runs out";
        }

        var appPatience = lowBatteryOverride ? 0.0 : _tracker.GetAppPatienceMinutes(_departureApp, nowUtc);
        var combinedRoutineAndApp = hasCustomQuiet
            ? routineQuietMinutes + appPatience
            : Math.Min(breakMaxMinutes, routineQuietMinutes + appPatience);
        var effectiveAppPatience = Math.Max(0.0, combinedRoutineAndApp - routineQuietMinutes);
        var effectiveAudioApps = FilterStandaloneAudiodg(telemetry.ActiveAudioPlaybackApps, telemetry.MaxAudioPeakLevel);

        var postBtPatience = !lowBatteryOverride
            && effectiveAudioApps.Count == 0
            && _lastBluetoothAudioUtc.HasValue
            && nowUtc >= _lastBluetoothAudioUtc.Value
            && nowUtc - _lastBluetoothAudioUtc.Value <= PostBluetoothAudioGraceWindow
                ? PostBluetoothAudioPatienceMinutes
                : 0.0;
        var quietTargetMin = combinedRoutineAndApp + (lowBatteryOverride ? 0.0 : _sessionExtraPatienceMinutes + postBtPatience);
        if (effectiveAppPatience >= 1.0)
        {
            routineWindowNote = $"{routineWindowNote} (+{effectiveAppPatience:0.#}m with {_departureApp} in front)".Trim();
        }
        if (_postJobCooldownActive && !lowBatteryOverride)
        {
            quietTargetMin = Math.Min(quietTargetMin, onBattery ? PostJobSnapCooldownMinutesBattery : PostJobSnapCooldownMinutesAc);
        }
        if (_ghostWakeFastSleepActive && config.PostGhostWakeFastSleepMinutes > 0)
        {
            quietTargetMin = Math.Min(quietTargetMin, Math.Clamp(config.PostGhostWakeFastSleepMinutes, 1, 15));
        }
        if (telemetry.IsSessionLocked && !lowBatteryOverride && !_ghostWakeFastSleepActive)
        {
            // Locking is a deliberate "I'm stepping away": shorten the wait, scaled to the chosen sensitivity so a
            // Conservative user who locks for a coffee isn't slept as fast as a Responsive one.
            var lockedCap = Math.Max(3.0, baseQuietMinutes * 0.5);
            if (lockedCap < quietTargetMin)
            {
                quietTargetMin = lockedCap;
                routineWindowNote = string.IsNullOrWhiteSpace(routineWindowNote)
                    ? $"Workstation locked — quiet target shortened to {lockedCap:0.#}m"
                    : $"Workstation locked ({lockedCap:0.#}m cap) · {routineWindowNote}";
            }
        }
        if (lowBatteryOverride)
        {
            quietTargetMin = Math.Min(quietTargetMin, 2.0);
        }
        if (config.FollowWindowsTimers)
        {
            var followNote = followingWindowsSleep
                ? $"Following Windows timers ({(onBattery ? "on battery" : "plugged in")}): sleep after {baseQuietMinutes:0.#}m"
                    + (osDisplayMinutes is { } dm ? $", displays off after {dm:0.#}m" : ", displays stay on until sleep")
                : "Windows sleep is set to Never — using the Sensitivity Profile wait instead";
            routineWindowNote = string.IsNullOrWhiteSpace(routineWindowNote) ? followNote : $"{followNote} · {routineWindowNote}";
        }

        var quietTarget = TimeSpan.FromMinutes(Math.Max(1.0, quietTargetMin));
        // Display patience learned from premature display-offs this session; never pushes display-off past sleep
        var displayOffMin = !config.FollowWindowsTimers
            ? Math.Min(profile.DisplayOffMinutes, Math.Max(1.0, baseQuietMinutes * 0.6))
            : osDisplayMinutes is { } osDisplay
                ? Math.Clamp(osDisplay, 1.0, Math.Max(1.0, baseQuietMinutes))
                // Windows display-off is "Never": the displays only go dark with the PC
                : Math.Max(1.0, baseQuietMinutes);
        if (routineBand != LearnedRoutineBand.Learning && routineMultiplier > 1.0 && !lowBatteryOverride)
        {
            // Continuously scale display-off patience during active routine hours
            displayOffMin *= routineMultiplier;
        }
        var displayCeiling = Math.Max(1.0, quietTarget.TotalMinutes - 1.0);
        var appDisplayPatience = lowBatteryOverride ? 0.0 : _tracker.GetAppDisplayPatienceMinutes(_departureApp, nowUtc);
        var displayBeforePatienceBonus = displayOffMin;
        if ((_displayExtraPatienceMinutes > 0 || appDisplayPatience > 0) && !lowBatteryOverride)
        {
            displayOffMin = Math.Min(displayOffMin + _displayExtraPatienceMinutes + appDisplayPatience, displayCeiling);
        }
        if (!(config.FollowWindowsTimers && osDisplayMinutes is null))
        {
            displayOffMin = Math.Min(displayOffMin, displayCeiling);
        }
        var displayTarget = TimeSpan.FromMinutes(displayOffMin);

        // Structured external requests: explicit Always-Ignore bypasses completely, and PERFBOOST is excluded from sleep/display scoring.
        var extRequests = (telemetry.ExternalRequests
                ?? telemetry.ActiveExternalRequestCallers
                    .Select(c => new ExternalRequestInfo(c, PowerRequestTypeFlags.System, false)))
            .Where(r => !r.IsExplicitlyIgnored)
            .Select(r => r with { RequestFlags = r.RequestFlags & ~PowerRequestTypeFlags.PerfBoost })
            .Where(r => r.RequestFlags != PowerRequestTypeFlags.None)
            .ToList();

        var allowedRequests = extRequests.Where(IsRequestExplicitlyAllowed).ToList();

        // Recognise from behaviour what no list knows (and detected games/browsers/creative apps)
        var fgOrFullscreen = telemetry.IsFullscreenAppActive && !string.IsNullOrWhiteSpace(telemetry.FullscreenAppName)
            ? telemetry.FullscreenAppName
            : telemetry.ForegroundAppName;
        var fgKey = HeuristicBaselineTracker.AppKey(fgOrFullscreen);
        var isListedVideoOrBrowser = !string.IsNullOrWhiteSpace(fgOrFullscreen)
            && VideoPlayerOrBrowserProcesses.Contains(fgKey);

        // A learned streaming host sending a stream counts like a known one (a minute's grace for still screens)
        var (liveNetDown, liveNetUp) = ResolveLiveNetworkThroughput(telemetry);
        var remoteSession = telemetry.RemoteSession;
        if (remoteSession is not { IsRemoteActive: true }
            && telemetry.TopNetworkProcessName is { } learnedHost
            && _tracker.IsLearnedStreamingHost(learnedHost)
            && liveNetUp >= 150.0)
        {
            _learnedStreamHost = learnedHost;
            _learnedStreamUntilUtc = nowUtc + TimeSpan.FromSeconds(60);
        }
        if (remoteSession is not { IsRemoteActive: true } && _learnedStreamHost is { } host && nowUtc <= _learnedStreamUntilUtc)
        {
            remoteSession = (remoteSession ?? new RemoteSessionSnapshot(false, null, null, 0)) with { StreamingHost = $"{host}, learned" };
        }

        // A host-and-viewer app (Parsec, AnyDesk, ...) viewing another PC from here isn't this PC being used from
        // elsewhere; this also finds the streaming client this PC is showing another one through, if any
        var clientObs = _streamClients.Observe(telemetry, remoteSession, nowUtc);
        remoteSession = clientObs.RemoteSession;

        // A stream of this PC just ended: remember when, until someone touches the PC itself or a new stream starts
        _streamEnd.Observe(
            !string.IsNullOrWhiteSpace(remoteSession?.StreamingHost),
            StreamEndTracker.LocalInputIdle(telemetry, includeController: true),
            nowUtc);

        // Compute RDP session status and game detection context
        var rdpActive = config.RespectActiveRdpSession && remoteSession is { IsRemoteActive: true };
        var remoteIdleLimit = RemoteSessionSnapshot.IdleLimitMinutes(remoteSession, config.RdpIdleFallbackMinutes, config.StreamIdleFallbackMinutes);
        var rdpWithinHold = rdpActive
            && (remoteIdleLimit <= 0 || combinedInputIdle < TimeSpan.FromMinutes(remoteIdleLimit));
        var remoteLabel = RemoteSessionSnapshot.Describe(remoteSession);
        string? rdpStatusNote = rdpWithinHold
            ? $"Active {remoteLabel} — holding sleep"
            : rdpActive
                ? $"{char.ToUpperInvariant(remoteLabel[0])}{remoteLabel[1..]} idle past {remoteIdleLimit}m fallback — sleep allowed"
                : null;

        var game = config.EnableGameDetection && telemetry.GameDetection is { IsGameDetected: true }
            ? telemetry.GameDetection
            : config.EnableGameDetection && !string.IsNullOrWhiteSpace(fgOrFullscreen) && _tracker.IsLearnedGame(fgOrFullscreen)
                ? new GameDetectionSnapshot(
                    IsGameDetected: true,
                    IsInAltTabGrace: false,
                    MatchedLayer: GameDetectionLayer.Learned,
                    ProcessName: fgOrFullscreen,
                    WindowTitle: null,
                    MatchedRuleReason: "Learned from how you play it",
                    IsExclusiveOrBorderless: telemetry.IsFullscreenAppActive)
                : null;

        if (config.EnableGameDetection && game is not null && !string.IsNullOrWhiteSpace(game.ProcessName))
        {
            _lastDetectedGameProcessName = game.ProcessName;
            _lastDetectedGameGpuQuietElapsed = TimeSpan.Zero;
        }
        else if (config.EnableGameDetection && game is null)
        {
            var topGpuProc = telemetry.TopGpuProcessName;
            var safeBgGpu3D = SanitizePercent(telemetry.Gpu3DPercent);
            var safeBgGpuUsage = SanitizePercent(telemetry.GpuUsagePercent);
            var safeBgGpuCompute = SanitizePercent(telemetry.GpuComputePercent);
            var safeBgGpuEncode = SanitizePercent(telemetry.GpuVideoEncodePercent);
            var safeBgGpuDecode = SanitizePercent(telemetry.GpuVideoDecodePercent);
            var bgThreeDGpu = Math.Max(safeBgGpu3D, safeBgGpuUsage);
            var isBg3DGame = !string.IsNullOrWhiteSpace(topGpuProc)
                && bgThreeDGpu >= 20.0
                && Math.Max(safeBgGpuCompute, safeBgGpuEncode) < 15.0
                && safeBgGpuDecode < 15.0
                && (_tracker.IsLearnedGame(topGpuProc)
                    || (_lastDetectedGameProcessName is not null && MatchesGameProcess(topGpuProc, _lastDetectedGameProcessName)));
            if (isBg3DGame)
            {
                game = new GameDetectionSnapshot(
                    IsGameDetected: true,
                    IsInAltTabGrace: false,
                    MatchedLayer: GameDetectionLayer.Learned,
                    ProcessName: topGpuProc,
                    WindowTitle: null,
                    MatchedRuleReason: "Background 3D game running on GPU",
                    IsExclusiveOrBorderless: false);
                _lastDetectedGameProcessName = topGpuProc;
                _lastDetectedGameGpuQuietElapsed = TimeSpan.Zero;
            }
            else if (_lastDetectedGameProcessName is not null)
            {
                _lastDetectedGameGpuQuietElapsed += TimeSpan.FromSeconds(elapsedSec);
                if (_lastDetectedGameGpuQuietElapsed >= TimeSpan.FromSeconds(90))
                {
                    _lastDetectedGameProcessName = null;
                    _lastDetectedGameGpuQuietElapsed = TimeSpan.Zero;
                }
            }
        }

        // A streaming client (Moonlight, Remote Desktop, ...) showing another PC here with nobody touching this one for
        // long enough: you've walked away from it, so the stream (its download, video, sound, window and wakelocks)
        // stops keeping this PC awake. Once this PC sleeps the stream drops, and the PC it came from can sleep too.
        // Not during a call (a mic or camera in use), or when you've Allowed the client.
        // One recognised only by how it streams (cloud gaming in a browser, say) could be a film at a high bitrate,
        // so it waits as long as media left playing does, and not at all if that's turned off
        var streamClient = clientObs.Client;
        var streamClientMinutes = Math.Clamp(config.StreamClientIdleMinutes, 0, 480);
        if (clientObs.RecognisedByBehaviour)
        {
            if (config.EndMediaLeftPlaying && streamClientMinutes > 0)
            {
                var mediaPrior = Math.Clamp(config.MediaLeftPlayingMinutes, 30, 480);
                if (config.EnableAdaptiveRoutineLearning)
                {
                    var learnedStreamBreak = _tracker.EstimateAwayTarget(
                        absenceStartUtc, AwayContext.Media, lookAheadMinutes: 30, returnProbability: 0.15,
                        Math.Max(MinMediaCutoffMinutes, mediaPrior * 0.5), Math.Max(60.0, mediaPrior * 2.0));
                    if (learnedStreamBreak is { Confidence: > 0.05 } ls)
                    {
                        mediaPrior = (int)Math.Round(ls.Confidence * ls.TargetMinutes + (1.0 - ls.Confidence) * mediaPrior);
                    }
                }
                streamClientMinutes = Math.Max(streamClientMinutes, mediaPrior);
            }
            else
            {
                streamClientMinutes = 0;
            }
        }
        var streamClientLeft = streamClient is not null
            && streamClientMinutes > 0
            && combinedInputIdle >= TimeSpan.FromMinutes(streamClientMinutes)
            && !rdpWithinHold
            && (telemetry.ActiveMicCaptureApps?.Count ?? 0) == 0
            && (telemetry.ActiveWebcamApps?.Count ?? 0) == 0
            && !allowedRequests.Any(r => StreamingClients.IsSame(r.CallerName, streamClient!));
        var leftStreamClient = streamClientLeft ? streamClient : null;
        bool IsLeftStreamClient(string? app) => leftStreamClient is not null && StreamingClients.IsSame(app, leftStreamClient);

        var gsmtc = telemetry.MediaTransport;
        var gsmtcPaused = gsmtc is { IsPaused: true };
        var gsmtcPlaying = gsmtc is { IsPlaying: true };
        bool IsSuppressedByPausedGsmtc(string? app) =>
            gsmtcPaused
            && !string.IsNullOrWhiteSpace(app)
            && (!string.IsNullOrWhiteSpace(gsmtc!.SourceAppId)
                ? MatchesGsmtcApp(app, gsmtc.SourceAppId)
                : effectiveAudioApps.Count <= 1);

        var hasNonGameAudio = effectiveAudioApps.Any(a =>
            !MatchesGameProcess(a, game?.ProcessName)
            && !IsLeftStreamClient(a)
            && !IsSuppressedByPausedGsmtc(a));

        // Phase 3.1: Multi-label [Flags] Activity Classifier + fixed behavioral app recognition
        var isPausedGsmtcForeground = (!string.IsNullOrWhiteSpace(fgOrFullscreen) && IsSuppressedByPausedGsmtc(fgOrFullscreen))
            || (gsmtcPaused && string.IsNullOrWhiteSpace(fgOrFullscreen));
        var isOsMaintLikelyNow = !string.IsNullOrWhiteSpace(telemetry.TopCpuProcessName)
            && _tracker.IsLearnedIdleMaintenance(telemetry.TopCpuProcessName, OsMaintenanceProcesses);
        var rawActivities = ActivityClassifier.ComputeRawFlags(
            telemetry,
            game,
            rdpWithinHold,
            remoteSession,
            streamClient is not null && !streamClientLeft,
            hasNonGameAudio,
            gsmtc,
            isPausedGsmtcForeground,
            isOsMaintenance: isOsMaintLikelyNow,
            isSilentCaptureExpired: _silentCaptureQuietElapsed >= SilentCaptureCutoff,
            isLearnedVideo: !string.IsNullOrWhiteSpace(fgOrFullscreen) && _tracker.IsLearnedVideoApp(fgOrFullscreen),
            isLearnedCreative: !string.IsNullOrWhiteSpace(fgOrFullscreen) && _tracker.IsLearnedCreativeApp(fgOrFullscreen),
            isListedVideoOrBrowser: isListedVideoOrBrowser,
            isCreativeSuppressed: _tracker.IsActivitySuppressedForApp(fgKey, ActivityFlags.Creating));
        ActivityFlags activeActivities;
        if (elapsedSec > MaxHysteresisTickSeconds)
        {
            // Clock jump / missed resume guard: never snap 30s hysteresis timers in one jump
            _activityClassifier.ResetPendingTimers();
            activeActivities = _activityClassifier.Update(rawActivities, TimeSpan.Zero);
        }
        else
        {
            activeActivities = _activityClassifier.Update(rawActivities, TimeSpan.FromSeconds(elapsedSec));
        }

        // Behavioral recognition (fixed in Phase 3): learns detected games, browsers/video players (via decode >= 8% or GSMTC Video),
        // streaming hosts (via network asymmetry or RemoteSession.StreamingHost), and creative/dev apps.
        var isCreativeFg = ActivityClassifier.IsKnownCreativeProcess(fgKey) || _tracker.IsLearnedCreativeApp(fgKey);
        var threeDGpu = Math.Max(SanitizePercent(telemetry.Gpu3DPercent), SanitizePercent(telemetry.GpuUsagePercent));
        var gameLikeApp = game is { IsInAltTabGrace: false } && combinedInputIdle < TimeSpan.FromMinutes(2)
            ? game.ProcessName
            : telemetry.IsFullscreenAppActive
              && !isListedVideoOrBrowser
              && !isCreativeFg
              && telemetry.IsGpuTelemetryAvailable
              && threeDGpu >= 35.0
              && SanitizePercent(telemetry.GpuVideoDecodePercent) < 15.0
              && combinedInputIdle < TimeSpan.FromMinutes(2)
                ? telemetry.FullscreenAppName
                : null;
        string? videoApp = null;
        if (!telemetry.IsSessionLocked && telemetry.DisplayPowerState != DisplayState.Off && (rawActivities & ActivityFlags.Gaming) == 0)
        {
            if (telemetry.GpuVideoDecodePercent >= 8.0 && !string.IsNullOrWhiteSpace(fgOrFullscreen))
            {
                videoApp = fgOrFullscreen;
            }
            else if (gsmtcPlaying && gsmtc!.MediaType == MediaTransportType.Video)
            {
                videoApp = !string.IsNullOrWhiteSpace(fgOrFullscreen)
                    ? fgOrFullscreen
                    : HeuristicBaselineTracker.NormalizeGsmtcAppKey(gsmtc.SourceAppId);
            }
            if (videoApp is not null && game is not null && MatchesGameProcess(videoApp, game.ProcessName))
            {
                videoApp = null;
            }
        }
        string? streamingAppNow = null;
        if (telemetry.TopNetworkProcessName is { } netProc
            && HeuristicBaselineTracker.LooksLikeStreamingHost(netProc)
            && telemetry.TopNetworkKBps >= 250.0
            && liveNetUp >= 200.0
            && liveNetUp >= 2.0 * liveNetDown)
        {
            streamingAppNow = netProc;
        }
        else if (!string.IsNullOrWhiteSpace(remoteSession?.StreamingHost))
        {
            var rawHost = remoteSession.StreamingHost.Replace(", learned", string.Empty, StringComparison.Ordinal).Trim();
            if (!string.IsNullOrWhiteSpace(rawHost) && !string.Equals(rawHost, "RDP", StringComparison.OrdinalIgnoreCase))
            {
                streamingAppNow = StreamingHostDetector.ResolveProcessNameOrInput(rawHost);
            }
        }
        string? creativeAppNow = null;
        if ((rawActivities & ActivityFlags.Creating) != 0 && (rawActivities & ActivityFlags.Gaming) == 0 && !isListedVideoOrBrowser)
        {
            var candidate = !string.IsNullOrWhiteSpace(fgOrFullscreen) && (ActivityClassifier.IsKnownCreativeProcess(fgKey) || _tracker.IsLearnedCreativeApp(fgKey))
                ? fgOrFullscreen
                : !string.IsNullOrWhiteSpace(telemetry.TopGpuProcessName) && Math.Max(telemetry.GpuComputePercent, telemetry.GpuVideoEncodePercent) >= 12.0
                    ? telemetry.TopGpuProcessName
                    : !string.IsNullOrWhiteSpace(telemetry.TopCpuProcessName) && telemetry.CpuUsagePercent >= 25.0
                        ? telemetry.TopCpuProcessName
                        : null;
            if (candidate is not null)
            {
                var candKey = HeuristicBaselineTracker.AppKey(candidate);
                if (candKey.Length > 0
                    && !VideoPlayerOrBrowserProcesses.Contains(candKey)
                    && !OsMaintenanceProcesses.Contains(candKey)
                    && !InstallerAndUpdateProcesses.Contains(candKey)
                    && !HeuristicBaselineTracker.IsOsHostNonPromotionProcess(candKey)
                    && (game is null || !MatchesGameProcess(candidate, game.ProcessName)))
                {
                    creativeAppNow = candidate;
                }
            }
        }
        if (config.EnableAdaptiveRoutineLearning)
        {
            _tracker.ObserveAppBehaviour(nowUtc, elapsedSec / 60.0, gameLikeApp, videoApp, streamingAppNow, creativeAppNow);
        }

        // Phase 3.3: Opportunistic HumanPresenceSensor tracking (hard display-off veto while Present/Engaged; clean departure cue after >= 50s NotPresent)
        var humanPresence = telemetry.HumanPresence;
        var isHumanPresentOrEngaged = !telemetry.IsSessionLocked && humanPresence is { IsPresentOrEngaged: true };
        if (humanPresence is { IsNotPresent: true })
        {
            if (humanPresence.StateChangedUtc is { } changedAt && nowUtc >= changedAt)
            {
                _humanNotPresentElapsed = nowUtc - changedAt;
            }
            else if (elapsedSec <= MaxHysteresisTickSeconds)
            {
                _humanNotPresentElapsed += TimeSpan.FromSeconds(elapsedSec);
            }
            else
            {
                _humanNotPresentElapsed = TimeSpan.Zero;
            }
        }
        else
        {
            _humanNotPresentElapsed = TimeSpan.Zero;
        }
        var isHumanSustainedNotPresent = _humanNotPresentElapsed >= HumanNotPresentCleanDepartureDuration;

        // Phase 3.4: Multitask-aware departure-transition detection (CleanExit vs MidTask)
        var btConnectedNow = telemetry.IsBluetoothHeadsetConnected || telemetry.IsBluetoothAudioOutputActive;
        var rawGaming = (rawActivities & ActivityFlags.Gaming) != 0;
        var rawWatchingVideo = (rawActivities & ActivityFlags.WatchingVideo) != 0;
        var rawRemote = (rawActivities & ActivityFlags.Remote) != 0;
        var otherInteractiveRemains = (rawActivities & ActivityFlagsHelper.InteractivePresenceFlags) != ActivityFlags.Normal;

        var effectiveHasExternalMonitor = telemetry.DisplayPowerState == DisplayState.On
            ? telemetry.HasExternalMonitor
            : _prevHasExternalMonitor;
        var acUnpluggedWhileIdle = _prevOnBattery == false && telemetry.HasBattery && telemetry.IsOnBattery && combinedInputIdle >= TimeSpan.FromSeconds(15);
        var laptopUndocked = telemetry.DisplayPowerState == DisplayState.On
            && _prevHasExternalMonitor == true
            && effectiveHasExternalMonitor == false;
        var lidClosed = telemetry.IsLidClosed == true;
        var btDisconnectedWhileIdle = _prevBluetoothConnected && !btConnectedNow && combinedInputIdle >= TimeSpan.FromSeconds(15);
        if (telemetry.IsSessionLocked || acUnpluggedWhileIdle || laptopUndocked || lidClosed || btDisconnectedWhileIdle || isHumanSustainedNotPresent)
        {
            _lastUnconditionalExitUtc = nowUtc;
        }

        var fullscreenClosed = !string.IsNullOrWhiteSpace(_prevFullscreenApp) && !telemetry.IsFullscreenAppActive && !rawGaming;
        var gameClosed = _prevRawGaming && !rawGaming;
        var videoEndedOrPaused = _prevRawWatchingVideo && !rawWatchingVideo;
        DateTimeOffset? newStreamEndUtc = null;
        if (_streamEnd.EndedUtc is { } se && se != _lastRecordedStreamEndUtc && nowUtc - se <= DepartureExitMatchWindow)
        {
            _lastRecordedStreamEndUtc = se;
            newStreamEndUtc = se;
        }
        var streamDisconnected = (_prevRawRemote && !rawRemote) || newStreamEndUtc.HasValue;
        // Only record an app/session exit when no other interactive presence flag remains active
        if (!otherInteractiveRemains && (fullscreenClosed || gameClosed || videoEndedOrPaused || streamDisconnected))
        {
            _lastAppSessionExitUtc = newStreamEndUtc ?? nowUtc;
        }

        _prevOnBattery = telemetry.HasBattery ? telemetry.IsOnBattery : null;
        _prevHasExternalMonitor = effectiveHasExternalMonitor;
        _prevBluetoothConnected = btConnectedNow;
        _prevRawGaming = rawGaming;
        _prevRawWatchingVideo = rawWatchingVideo;
        _prevRawRemote = rawRemote;
        _prevFullscreenApp = telemetry.IsFullscreenAppActive ? telemetry.FullscreenAppName : null;

        if (combinedInputIdle < TimeSpan.FromSeconds(15) && !telemetry.IsSessionLocked && !lidClosed && !isHumanSustainedNotPresent)
        {
            _sustainedActiveInputElapsed += elapsedSec <= MaxHysteresisTickSeconds
                ? TimeSpan.FromSeconds(elapsedSec)
                : TimeSpan.FromSeconds(1);
            if (_sustainedActiveInputElapsed > TimeSpan.FromSeconds(10))
            {
                _latchedDepartureTransition = DepartureTransitionKind.MidTask;
                _lastAppSessionExitUtc = null;
                _lastUnconditionalExitUtc = null;
            }
        }
        else
        {
            _sustainedActiveInputElapsed = TimeSpan.Zero;
            if (combinedInputIdle < TimeSpan.FromSeconds(30) && !telemetry.IsSessionLocked && !lidClosed && !isHumanSustainedNotPresent)
            {
                _latchedDepartureTransition = DepartureTransitionKind.MidTask;
                if (_lastUnconditionalExitUtc is { } ue && nowUtc - ue > DepartureExitMatchWindow) _lastUnconditionalExitUtc = null;
                if (_lastAppSessionExitUtc is { } ae && nowUtc - ae > DepartureExitMatchWindow) _lastAppSessionExitUtc = null;
            }
        }

        var awayStartReferenceUtc = _tracker.State.PendingAway?.StartUtc
            ?? (combinedInputIdle >= TimeSpan.FromSeconds(15) ? nowUtc - combinedInputIdle : nowUtc);
        static bool IsNearAwayStart(DateTimeOffset evUtc, DateTimeOffset startUtc)
        {
            var awayBoundaryUtc = startUtc + HeuristicBaselineTracker.AwayStartIdle;
            return evUtc >= startUtc - DepartureExitMatchWindow
                && evUtc <= awayBoundaryUtc + DepartureExitMatchWindow;
        }
        var unconditionalExitNearAway = telemetry.IsSessionLocked
            || lidClosed
            || isHumanSustainedNotPresent
            || (_lastUnconditionalExitUtc is { } uAt && IsNearAwayStart(uAt, awayStartReferenceUtc));
        var appExitNearAway = !otherInteractiveRemains
            && _lastAppSessionExitUtc is { } aAt
            && IsNearAwayStart(aAt, awayStartReferenceUtc);
        var departureTransition = unconditionalExitNearAway || appExitNearAway
            ? DepartureTransitionKind.CleanExit
            : _latchedDepartureTransition;
        if (combinedInputIdle >= HeuristicBaselineTracker.AwayStartIdle)
        {
            _latchedDepartureTransition = departureTransition;
        }

        // Capture current tick's activity/app/explicit-departure metadata for MarkDisplayTurnedOff.
        // If the session is locked or lid is closed, cancel any pending WakeGuard display-off quick-wake window.
        _lastEvaluatedActivities = activeActivities;
        _lastEvaluatedDepartureApp = _departureApp;
        _lastEvaluatedWasExplicitDeparture = telemetry.IsSessionLocked || lidClosed;
        if (_lastEvaluatedWasExplicitDeparture)
        {
            _displayTurnedOffByWakeGuard = false;
            _displayTurnedOffAtUtc = null;
        }

        // Evaluate Factorized Empirical Bayes & Multitasking Composition Policy
        var multitaskPolicy = _tracker.EvaluateMultitaskPolicy(
            activeActivities,
            absenceStartUtc,
            awayTuning.LookAhead,
            awayTuning.ReturnProbability,
            breakMinMinutes,
            breakMaxMinutes,
            Math.Min(2.0, displayCeiling),
            displayCeiling,
            _departureApp,
            departureTransition);
        // Evaluated later once unattended game / media / stream fallbacks are known; store pre-fallback policy here
        LastMultitaskPolicy = multitaskPolicy;

        // Evaluate Tier-2 signals against context-conditioned quiet floors using fixed per-signal EMA smoothing
        var signalScores = new List<HeuristicSignalScore>();

        var rawNetDown = liveNetDown;
        var rawNetUp = liveNetUp;

        var safeGpuUsage = SanitizePercent(telemetry.GpuUsagePercent);
        var safeGpu3D = SanitizePercent(telemetry.Gpu3DPercent);
        var safeGpuCompute = SanitizePercent(telemetry.GpuComputePercent);
        var safeGpuEncode = SanitizePercent(telemetry.GpuVideoEncodePercent);
        var rawGpuComputeEncode = Math.Max(safeGpuCompute, safeGpuEncode);
        var gpuTelemetryAvail = telemetry.IsGpuTelemetryAvailable || rawGpuComputeEncode > 0.0;
        var effectiveGpuRaw = Math.Max(safeGpuUsage, rawGpuComputeEncode);

        // Phase 5.5: Freeze baseline updates & clear stale EMA during temporary GPU / Disk counter dropouts
        var gpuBaselineFrozen = UpdateDropoutFreezeState(HeuristicBaselineTracker.KeyGpu, config.EnableGpuSignal && gpuTelemetryAvail, nowUtc);
        var diskBaselineFrozen = UpdateDropoutFreezeState(HeuristicBaselineTracker.KeyDiskIo, config.EnableDiskIoSignal && telemetry.IsDiskTelemetryAvailable, nowUtc);

        var cpuEdge = _tracker.GetEffectiveEdge(HeuristicBaselineTracker.KeyCpu, powerCtx, displayCtx);
        var netDownEdge = _tracker.GetEffectiveEdge(HeuristicBaselineTracker.KeyNetworkDown, powerCtx, displayCtx);
        var netUpEdge = _tracker.GetEffectiveEdge(HeuristicBaselineTracker.KeyNetworkUp, powerCtx, displayCtx);
        var diskEdge = _tracker.GetEffectiveEdge(HeuristicBaselineTracker.KeyDiskIo, powerCtx, displayCtx);

        var cpuSmoothed = SmoothSignalValue(HeuristicBaselineTracker.KeyCpu, telemetry.CpuUsagePercent, elapsedSec, cpuEdge, nowUtc);
        var netDownSmoothed = SmoothSignalValue(HeuristicBaselineTracker.KeyNetworkDown, rawNetDown, elapsedSec, netDownEdge, nowUtc);
        var netUpSmoothed = SmoothSignalValue(HeuristicBaselineTracker.KeyNetworkUp, rawNetUp, elapsedSec, netUpEdge, nowUtc);
        double diskSmoothed;
        if (config.EnableDiskIoSignal && telemetry.IsDiskTelemetryAvailable)
        {
            if (ShouldAdvanceResourceFilter(telemetry.ResourceSampledUtc, ref _lastDiskResourceSampleUtc, elapsedSec, out var diskDt))
            {
                diskSmoothed = SmoothSignalValue(HeuristicBaselineTracker.KeyDiskIo, telemetry.DiskIoMBps, diskDt, diskEdge, nowUtc, isCoarseResourceSample: telemetry.ResourceSampledUtc.HasValue);
            }
            else
            {
                diskSmoothed = _smoothedSignals.TryGetValue(HeuristicBaselineTracker.KeyDiskIo, out var cachedDisk)
                    ? cachedDisk
                    : telemetry.DiskIoMBps;
            }
        }
        else
        {
            diskSmoothed = 0.0;
        }

        // Build active baseline keys from enabled & available hardware signals so disabled/unavailable signals never lock maturity < 100%
        var activeBaselineKeys = new List<string>(5)
        {
            HeuristicBaselineTracker.KeyCpu,
            HeuristicBaselineTracker.KeyNetworkDown,
            HeuristicBaselineTracker.KeyNetworkUp
        };
        if (config.EnableGpuSignal && gpuTelemetryAvail)
            activeBaselineKeys.Add(HeuristicBaselineTracker.KeyGpu);
        if (config.EnableDiskIoSignal && telemetry.IsDiskTelemetryAvailable)
            activeBaselineKeys.Add(HeuristicBaselineTracker.KeyDiskIo);

        var isWarmingUp = _tracker.IsWarmingUpFor(activeBaselineKeys, powerCtx, displayCtx);
        var baselineMaturityPercent = _tracker.GetBaselineMaturityPercent(activeBaselineKeys, powerCtx, displayCtx);

        var cpuScore = BuildSoftSignalScore(
            HeuristicBaselineTracker.KeyCpu, "CPU", profile.FloorMarginMultiplier,
            telemetry.CpuUsagePercent, cpuSmoothed, $"{telemetry.CpuUsagePercent:F1}%", $"{cpuSmoothed:F1}%", "%",
            enabled: true, available: true, isWarmingUp, powerCtx, displayCtx,
            activityTrustMultiplier: multitaskPolicy.GetSignalTrust(HeuristicBaselineTracker.KeyCpu),
            holdThreshold: profile.HoldThreshold,
            scalingActivities: multitaskPolicy.GetScalingActivity(HeuristicBaselineTracker.KeyCpu));

        var networkDownScore = BuildSoftSignalScore(
            HeuristicBaselineTracker.KeyNetworkDown, "Network Down", profile.FloorMarginMultiplier,
            rawNetDown, netDownSmoothed,
            KeepAwakeRuleEvaluator.FormatThroughput(rawNetDown),
            KeepAwakeRuleEvaluator.FormatThroughput(netDownSmoothed),
            " KB/s",
            enabled: true, available: true, isWarmingUp, powerCtx, displayCtx,
            activityTrustMultiplier: multitaskPolicy.GetSignalTrust(HeuristicBaselineTracker.KeyNetworkDown),
            holdThreshold: profile.HoldThreshold,
            scalingActivities: multitaskPolicy.GetScalingActivity(HeuristicBaselineTracker.KeyNetworkDown));

        var networkUpScore = BuildSoftSignalScore(
            HeuristicBaselineTracker.KeyNetworkUp, "Network Up", profile.FloorMarginMultiplier,
            rawNetUp, netUpSmoothed,
            KeepAwakeRuleEvaluator.FormatThroughput(rawNetUp),
            KeepAwakeRuleEvaluator.FormatThroughput(netUpSmoothed),
            " KB/s",
            enabled: true, available: true, isWarmingUp, powerCtx, displayCtx,
            activityTrustMultiplier: multitaskPolicy.GetSignalTrust(HeuristicBaselineTracker.KeyNetworkUp),
            holdThreshold: profile.HoldThreshold,
            scalingActivities: multitaskPolicy.GetScalingActivity(HeuristicBaselineTracker.KeyNetworkUp));

        if (leftStreamClient is not null && StreamingClients.CarriesMostTraffic(telemetry, leftStreamClient))
        {
            var streamLabel = $"{StreamingClients.DisplayName(leftStreamClient)} stream ignored: left streaming with nobody around";
            if (networkDownScore.Status != SignalReliabilityStatus.Unavailable)
            {
                networkDownScore = networkDownScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = streamLabel };
            }
            if (networkUpScore.Status != SignalReliabilityStatus.Unavailable && rawNetUp <= 200.0)
            {
                networkUpScore = networkUpScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = streamLabel };
            }
        }

        var diskScore = BuildSoftSignalScore(
            HeuristicBaselineTracker.KeyDiskIo, "Disk I/O", profile.FloorMarginMultiplier,
            telemetry.DiskIoMBps, diskSmoothed,
            telemetry.IsDiskTelemetryAvailable ? $"{telemetry.DiskIoMBps:F2} MB/s" : "Unavailable",
            telemetry.IsDiskTelemetryAvailable ? $"{diskSmoothed:F2} MB/s" : "Unavailable",
            " MB/s",
            config.EnableDiskIoSignal, telemetry.IsDiskTelemetryAvailable, isWarmingUp, powerCtx, displayCtx,
            activityTrustMultiplier: multitaskPolicy.GetSignalTrust(HeuristicBaselineTracker.KeyDiskIo),
            holdThreshold: profile.HoldThreshold,
            scalingActivities: multitaskPolicy.GetScalingActivity(HeuristicBaselineTracker.KeyDiskIo));

        var netMaxContribution = Math.Max(networkDownScore.EffectiveContribution, networkUpScore.EffectiveContribution);
        var netAnyRelativeSurge = networkDownScore.IsRelativeSurge || networkUpScore.IsRelativeSurge;
        var diskOrNetContribution = Math.Max(netMaxContribution, diskScore.EffectiveContribution);
        var diskOrNetActive = diskOrNetContribution >= profile.HoldThreshold
            || netAnyRelativeSurge
            || diskScore.IsRelativeSurge;

        // A game left running behind the lock screen can't be being played: treat it as unattended straight away
        // (its render loop is ignored; a patch download still holds through Disk/Network).
        double fallbackMinutes = Math.Clamp(config.UnattendedGameFallbackMinutes, 0, 480);
        LearnedAwayTarget? learnedGameBreak = null;
        if (game is not null && fallbackMinutes > 0 && config.EnableAdaptiveRoutineLearning && !lowBatteryOverride)
        {
            // A game left open: learn how long you usually leave it before coming back (a paused match vs. done for
            // the night), within half to double your configured fallback.
            learnedGameBreak = _tracker.EstimateAwayTarget(
                absenceStartUtc, AwayContext.GameOpen, awayTuning.LookAhead, awayTuning.ReturnProbability,
                Math.Max(5.0, fallbackMinutes * 0.5), Math.Max(10.0, fallbackMinutes * 2.0));
            if (learnedGameBreak is { } lg)
            {
                fallbackMinutes = lg.Confidence * lg.TargetMinutes + (1.0 - lg.Confidence) * fallbackMinutes;
            }
        }
        var gameLeftBehindLock = game is not null && telemetry.IsSessionLocked;
        // You were using the PC through the stream, so once it has ended with nobody touching the PC since, you've gone
        // back to the other device: what's left on screen (a game, a fullscreen launcher) is treated like it is behind the
        // lock screen. The grace rides out a reconnect after a network drop.
        var streamLeftUntouched = _streamEnd.IsLeftUntouched(config.StreamEndedGraceMinutes, nowUtc);
        var gameLeftAfterStream = game is not null && !gameLeftBehindLock && streamLeftUntouched;
        var gamePastFallbackTimeout = game is not null
            && !rdpWithinHold
            && (gameLeftBehindLock
                || gameLeftAfterStream
                || IsLeftStreamClient(game.ProcessName)
                || (fallbackMinutes > 0 && combinedInputIdle >= TimeSpan.FromMinutes(fallbackMinutes)))
            && !hasNonGameAudio
            && allowedRequests.Count == 0;
        var isUnattendedGameFallback = gamePastFallbackTimeout && !diskOrNetActive;

        string? gameStatusNote = null;
        if (game is not null)
        {
            var layerLabel = FormatGameDetail(game);
            var procLabel = string.IsNullOrWhiteSpace(game.ProcessName) ? "detected game" : game.ProcessName;
            var idleLabel = gameLeftBehindLock
                ? "Game left running behind the lock screen"
                : gameLeftAfterStream
                    ? "Game left running after the stream ended"
                    : $"Game idle with no input for {(int)combinedInputIdle.TotalMinutes}m"
                    + (learnedGameBreak is { Confidence: >= 0.5 } lgb ? $" (learned: you usually leave a game open ≤{lgb.TargetMinutes:0}m around {lgb.ContextLabel})" : string.Empty);
            gameStatusNote = isUnattendedGameFallback
                ? $"{idleLabel} — unattended menu fallback active ({procLabel})"
                : gamePastFallbackTimeout
                    ? $"{idleLabel} — holding awake for Disk/Network activity ({procLabel})"
                    : $"Active gameplay — holding sleep ({procLabel}, {layerLabel})";
        }

        // Media left playing (opt-in): audio / video that has played this long with nobody at the PC stops holding it
        // awake. The cutoff is your configured minutes, or the learned length of such breaks once that is well known
        // (movies you sit through without touching anything teach it to wait longer). Calls, remote sessions and
        // Allowed callers still hold.
        TimeSpan? mediaTimelineHintRemaining = null;
        var gsmtcValidRemaining = gsmtcPlaying && (gsmtc!.MediaType == MediaTransportType.Video || telemetry.GpuVideoDecodePercent >= 12.0 || telemetry.IsFullscreenAppActive)
            ? gsmtc.TryGetValidRemainingDuration(nowUtc)
            : null;
        if (gsmtcValidRemaining is { } finiteRemHint)
        {
            mediaTimelineHintRemaining = finiteRemHint + TimeSpan.FromMinutes(MediaTimelineGraceMinutes);
        }

        var hasActiveMedia = hasNonGameAudio
            || (gsmtcPlaying && gsmtc!.MediaType == MediaTransportType.Video && !telemetry.IsSessionLocked && telemetry.DisplayPowerState != DisplayState.Off);
        double mediaCutoffMinutes = Math.Clamp(config.MediaLeftPlayingMinutes, 30, 480);
        LearnedAwayTarget? learnedMediaBreak = null;
        if (config.EndMediaLeftPlaying && hasActiveMedia && config.EnableAdaptiveRoutineLearning && !lowBatteryOverride)
        {
            learnedMediaBreak = _tracker.EstimateAwayTarget(
                absenceStartUtc, AwayContext.Media, lookAheadMinutes: 30, returnProbability: 0.15,
                Math.Max(MinMediaCutoffMinutes, mediaCutoffMinutes * 0.5), Math.Max(60.0, mediaCutoffMinutes * 2.0));
            if (learnedMediaBreak is { Confidence: > 0.05 } lm)
            {
                mediaCutoffMinutes = lm.Confidence * lm.TargetMinutes + (1.0 - lm.Confidence) * mediaCutoffMinutes;
            }
        }
        // Each time you objected (a movie longer than the cutoff, a long playlist) it waits longer
        var mediaPatience = _tracker.GetMediaPatienceMinutes(nowUtc);
        mediaCutoffMinutes += mediaPatience;
        if (gsmtcValidRemaining is { } finiteRem && hasActiveMedia)
        {
            var hintTarget = Math.Min(
                MediaTimelineMaxHintMinutes,
                combinedInputIdle.TotalMinutes + finiteRem.TotalMinutes + MediaTimelineGraceMinutes);
            mediaCutoffMinutes = Math.Max(mediaCutoffMinutes, hintTarget);
        }
        if (telemetry.IsBluetoothAudioOutputActive
            && hasNonGameAudio
            && !gsmtcPaused
            && combinedInputIdle >= TimeSpan.FromSeconds(15))
        {
            _lastBluetoothAudioUtc = nowUtc;
            mediaCutoffMinutes += BluetoothAudioSleepPatienceMinutes;
        }
        else if (telemetry.IsBluetoothAudioOutputActive && hasNonGameAudio && !gsmtcPaused)
        {
            mediaCutoffMinutes += BluetoothAudioSleepPatienceMinutes;
        }

        var mediaLeftPlaying = config.EndMediaLeftPlaying
            && hasActiveMedia
            && !rdpWithinHold
            && (telemetry.ActiveMicCaptureApps?.Count ?? 0) == 0
            && (telemetry.ActiveWebcamApps?.Count ?? 0) == 0
            && allowedRequests.Count == 0
            && combinedInputIdle >= TimeSpan.FromMinutes(mediaCutoffMinutes);
        _mediaLeftPlayingNow = mediaLeftPlaying;
        if (mediaLeftPlaying)
        {
            var filteredMediaApps = effectiveAudioApps
                .Where(a => !MatchesGameProcess(a, game?.ProcessName) && !IsSuppressedByPausedGsmtc(a))
                .ToList();
            if (filteredMediaApps.Count == 0 && !string.IsNullOrWhiteSpace(gsmtc?.SourceAppId))
            {
                filteredMediaApps.Add(gsmtc.SourceAppId);
            }
            var mediaApps = string.Join(", ", filteredMediaApps.Take(2));
            if (string.IsNullOrWhiteSpace(mediaApps))
            {
                mediaApps = "media";
            }
            var mediaNote = $"Media left playing ({mediaApps}) with no input for {(int)combinedInputIdle.TotalMinutes}m — no longer holding awake"
                + (learnedMediaBreak is { Confidence: >= 0.7 } lmb ? $" (learned: you're usually back within {lmb.TargetMinutes:0}m around {lmb.ContextLabel})" : string.Empty)
                + (mediaPatience >= 1.0 ? $" (+{mediaPatience:0}m after past objections)" : string.Empty);
            gameStatusNote = gameStatusNote is null ? mediaNote : $"{gameStatusNote} · {mediaNote}";
            if (!_mediaCutoffAnnounced)
            {
                _mediaCutoffAnnounced = true;
                adaptationEvents.Add($"Media left playing ({mediaApps}) for {(int)combinedInputIdle.TotalMinutes}m with nobody around: no longer holding the PC awake.");
            }
        }
        else
        {
            _mediaCutoffAnnounced = false;
        }

        var expiredFallback = isUnattendedGameFallback || gamePastFallbackTimeout || streamClientLeft || streamLeftUntouched || mediaLeftPlaying;
        // Stage 2: Single Unified Posterior S(tau | context) evaluated via Expected-Regret Stopping E[R(T - t) | T > t] <= lambda
        if (config.EnableAdaptiveRoutineLearning && !lowBatteryOverride && !_ghostWakeFastSleepActive)
        {
            var unifiedActivities = expiredFallback ? (telemetry.IsSessionLocked ? ActivityFlags.Locked : ActivityFlags.Normal) : activeActivities;
            var unified = _tracker.BuildUnifiedAwayPosterior(
                unifiedActivities,
                absenceStartUtc,
                departureTransition,
                telemetry.IsSessionLocked,
                config.Sensitivity,
                awayTuning.LookAhead,
                DisplayLookAheadMinutes,
                telemetry.IsSessionLocked ? Math.Min(3.0, Math.Max(onBattery ? 3.0 : 4.0, baseQuietMinutes * 0.5)) : breakMinMinutes,
                breakMaxMinutes,
                Math.Min(2.0, Math.Max(1.0, breakMaxMinutes - 1.0)),
                Math.Max(2.0, breakMaxMinutes - 1.0),
                _departureApp);
            LastUnifiedPosterior = unified;

            if (!hasCustomQuiet && unified.Confidence > 0.05)
            {
                var uWeight = Math.Clamp(unified.Confidence * 1.15, 0.0, 1.0);
                var baseSleepRef = telemetry.IsSessionLocked
                    ? Math.Min(quietTargetMin, Math.Max(3.0, baseQuietMinutes * 0.5))
                    : baseQuietMinutes;
                var targetFromUnified = uWeight * unified.SleepTargetMinutes + (1.0 - uWeight) * baseSleepRef;
                if (expiredFallback)
                {
                    targetFromUnified = Math.Min(targetFromUnified, breakMaxMinutes);
                }
                var bonusSleepPatience = effectiveAppPatience + _sessionExtraPatienceMinutes + postBtPatience;
                var maxWaitCap = hasCustomQuiet ? breakMaxMinutes + MaxSessionPatienceMinutes : breakMaxMinutes;
                if (telemetry.IsSessionLocked && unified.LocalTimeEpisodes < 6.0)
                {
                    maxWaitCap = Math.Min(maxWaitCap, Math.Max(3.0, baseQuietMinutes * 0.5));
                }
                quietTargetMin = Math.Clamp(
                    telemetry.IsSessionLocked && unified.LocalTimeEpisodes < 6.0
                        ? Math.Min(targetFromUnified, maxWaitCap)
                        : targetFromUnified + bonusSleepPatience,
                    Math.Min(3.0, breakMinMinutes),
                    maxWaitCap);
                if (_postJobCooldownActive)
                {
                    quietTargetMin = Math.Min(quietTargetMin, onBattery ? PostJobSnapCooldownMinutesBattery : PostJobSnapCooldownMinutesAc);
                }
                quietTarget = TimeSpan.FromMinutes(Math.Max(1.0, quietTargetMin));
                displayCeiling = Math.Max(1.0, quietTarget.TotalMinutes - 1.0);

                var baseDispRef = !config.FollowWindowsTimers
                    ? Math.Min(profile.DisplayOffMinutes, Math.Max(1.0, baseQuietMinutes * 0.6))
                    : osDisplayMinutes is { } osDispVal
                        ? Math.Clamp(osDispVal, 1.0, Math.Max(1.0, baseQuietMinutes))
                        : Math.Max(1.0, baseQuietMinutes);
                var dispFromUnified = uWeight * unified.DisplayTargetMinutes + (1.0 - uWeight) * baseDispRef;
                displayOffMin = Math.Clamp(dispFromUnified + _displayExtraPatienceMinutes + appDisplayPatience, 1.0, displayCeiling);
                displayTarget = TimeSpan.FromMinutes(displayOffMin);
                displayBeforePatienceBonus = Math.Clamp(dispFromUnified, 1.0, displayCeiling);

                if (unified.Confidence >= 0.40)
                {
                    var lockPrefix = telemetry.IsSessionLocked ? "Workstation locked · " : string.Empty;
                    routineWindowNote = lockPrefix + (string.IsNullOrWhiteSpace(unified.PlainEnglishSummary) ? unified.Summary : unified.PlainEnglishSummary) + (effectiveAppPatience >= 1.0 ? $" (+{effectiveAppPatience:0.#}m with {_departureApp} in front)" : string.Empty);
                }
            }

            // De-hardcoded adaptive hibernate: evaluate remaining absence median + resume-regret directly on the unified posterior
            if (combinedInputIdle >= HeuristicBaselineTracker.AwayStartIdle && unified.Confidence >= 0.35)
            {
                var medianRemaining = HeuristicBaselineTracker.EstimatePosteriorMedianRemaining(unified.Distribution, combinedInputIdle.TotalMinutes);
                ExpectedMinutesUntilBack = medianRemaining;
                var caution = _tracker.GetHibernateCaution(nowUtc);
                var tauHib = 135.0 * (1.0 + 0.40 * caution);
                var hibRegret = HeuristicBaselineTracker.ComputeExpectedRegret(unified.Distribution, combinedInputIdle.TotalMinutes, tauHib);
                var maxHibRegret = Math.Clamp(0.22 - 0.04 * caution, 0.05, 0.22);
                var allowAdaptiveOnPower = telemetry.IsOnBattery || config.AdaptiveHibernateOnAc;
                if (config.AdaptiveHibernate
                    && allowAdaptiveOnPower
                    && isHibernateAvailable
                    && unified.Confidence >= 0.45
                    && hibRegret <= maxHibRegret
                    && medianRemaining >= 120.0)
                {
                    PreferHibernateNow = true;
                    HibernateReason = telemetry.IsOnBattery
                        ? $"you'll probably be away ~{medianRemaining / 60.0:0.#}h+ around {unified.ContextLabel}"
                        : $"you'll probably be away ~{medianRemaining / 60.0:0.#}h+ around {unified.ContextLabel} (AC power opt-in)";
                }
                else if (!(config.AdaptiveHibernate && telemetry.IsOnBattery && lowBatteryOverride && isHibernateAvailable))
                {
                    PreferHibernateNow = false;
                    HibernateReason = null;
                }
            }
        }
        else if (departureTransition == DepartureTransitionKind.CleanExit
            && !telemetry.IsSessionLocked
            && !lowBatteryOverride
            && !hasCustomQuiet
            && !_ghostWakeFastSleepActive)
        {
            var depMult = multitaskPolicy.DepartureWaitMultiplier;
            var adjustedWait = Math.Max(breakMinMinutes, quietTargetMin * depMult);
            if (adjustedWait < quietTargetMin)
            {
                quietTargetMin = adjustedWait;
                quietTarget = TimeSpan.FromMinutes(Math.Max(1.0, quietTargetMin));
                displayCeiling = Math.Max(1.0, quietTarget.TotalMinutes - 1.0);
                displayOffMin = Math.Clamp(displayOffMin * depMult, 1.0, displayCeiling);
                displayTarget = TimeSpan.FromMinutes(displayOffMin);
            }
        }
        if (!lowBatteryOverride && !telemetry.IsSessionLocked && !expiredFallback)
        {
            var activityDisplayPatience = _tracker.GetMaxActivityDisplayPatienceMinutes(activeActivities, nowUtc);
            if (activityDisplayPatience > 0.0)
            {
                var withActivityPatience = Math.Min(
                    displayBeforePatienceBonus + Math.Max(_displayExtraPatienceMinutes, activityDisplayPatience) + appDisplayPatience,
                    displayCeiling);
                if (withActivityPatience > displayOffMin)
                {
                    displayOffMin = withActivityPatience;
                    displayTarget = TimeSpan.FromMinutes(displayOffMin);
                }
            }
        }

        var cpuEffectiveThreshold = _tracker.ComputeEffectiveThreshold(HeuristicBaselineTracker.KeyCpu, profile.FloorMarginMultiplier, powerCtx, displayCtx);
        var gpuEffectiveThreshold = _tracker.ComputeEffectiveThreshold(HeuristicBaselineTracker.KeyGpu, profile.FloorMarginMultiplier, powerCtx, displayCtx);

        // In unattended game menu fallback, suppress the game's render-loop GPU score (and moderate render CPU loop)
        // so static high-GPU title/pause screens don't keep the PC awake indefinitely overnight.
        if (isUnattendedGameFallback && cpuScore.ActivityScore > 0 && cpuSmoothed < cpuEffectiveThreshold * 2.2)
        {
            cpuScore = cpuScore with
            {
                ActivityScore = 0,
                EffectiveContribution = 0,
                ReasonText = "Render-loop CPU ignored during unattended game menu fallback"
            };
        }

        double gpuSmoothed;
        double gpuComputeEncodeSmoothed;
        if (config.EnableGpuSignal && gpuTelemetryAvail)
        {
            var gpuEdge = _tracker.GetEffectiveEdge(HeuristicBaselineTracker.KeyGpu, powerCtx, displayCtx);
            if (ShouldAdvanceResourceFilter(telemetry.ResourceSampledUtc, ref _lastGpuResourceSampleUtc, elapsedSec, out var gpuDt))
            {
                gpuSmoothed = SmoothSignalValue(HeuristicBaselineTracker.KeyGpu, effectiveGpuRaw, gpuDt, gpuEdge, nowUtc, isCoarseResourceSample: telemetry.ResourceSampledUtc.HasValue);
                gpuComputeEncodeSmoothed = SmoothSignalValue(KeyGpuComputeEncode, rawGpuComputeEncode, gpuDt, GpuComputeEncodeMinWorkPercent * 0.5, nowUtc, isCoarseResourceSample: telemetry.ResourceSampledUtc.HasValue);
            }
            else
            {
                gpuSmoothed = _smoothedSignals.TryGetValue(HeuristicBaselineTracker.KeyGpu, out var cachedGpu)
                    ? cachedGpu
                    : effectiveGpuRaw;
                gpuComputeEncodeSmoothed = _smoothedSignals.TryGetValue(KeyGpuComputeEncode, out var cachedComp)
                    ? cachedComp
                    : rawGpuComputeEncode;
            }
        }
        else
        {
            gpuSmoothed = 0.0;
            gpuComputeEncodeSmoothed = 0.0;
        }
        var gpuRawText = !gpuTelemetryAvail
            ? "Unavailable"
            : rawGpuComputeEncode >= 5.0
                ? safeGpuCompute >= safeGpuEncode
                    ? $"{effectiveGpuRaw:F1}% (Compute {safeGpuCompute:F0}%)"
                    : $"{effectiveGpuRaw:F1}% (Encode {safeGpuEncode:F0}%)"
                : safeGpu3D >= 5.0
                    ? $"{effectiveGpuRaw:F1}% (3D {safeGpu3D:F0}%)"
                    : $"{effectiveGpuRaw:F1}%";
        var gpuScore = BuildSoftSignalScore(
            HeuristicBaselineTracker.KeyGpu, "GPU", profile.FloorMarginMultiplier,
            effectiveGpuRaw, gpuSmoothed,
            gpuRawText,
            gpuTelemetryAvail ? $"{gpuSmoothed:F1}%" : "Unavailable",
            "%",
            config.EnableGpuSignal, gpuTelemetryAvail, isWarmingUp, powerCtx, displayCtx,
            activityTrustMultiplier: multitaskPolicy.GetSignalTrust(HeuristicBaselineTracker.KeyGpu),
            holdThreshold: profile.HoldThreshold,
            scalingActivities: multitaskPolicy.GetScalingActivity(HeuristicBaselineTracker.KeyGpu));

        if (isUnattendedGameFallback && gpuScore.Status != SignalReliabilityStatus.Unavailable && gpuComputeEncodeSmoothed < GpuComputeEncodeMinWorkPercent)
        {
            gpuScore = gpuScore with
            {
                ActivityScore = 0,
                EffectiveContribution = 0,
                IsRelativeSurge = false,
                ReasonText = $"Ignored during unattended game menu fallback ({game!.ProcessName} idle {(int)combinedInputIdle.TotalMinutes}m)"
            };
        }

        // Media left playing: the player's own decode CPU/GPU and a stream-sized download are the media itself, not
        // other work. Heavier load (a real job, a big download, or GPU Compute/VideoEncode) still holds.
        if (mediaLeftPlaying)
        {
            const string mediaLoad = "Playback load ignored: media left playing with nobody around";
            if (cpuScore.ActivityScore > 0 && cpuSmoothed < cpuEffectiveThreshold * 2.2)
            {
                cpuScore = cpuScore with { ActivityScore = 0, EffectiveContribution = 0, ReasonText = mediaLoad };
            }
            if (gpuScore.Status != SignalReliabilityStatus.Unavailable && gpuSmoothed < gpuEffectiveThreshold * 2.2 && gpuComputeEncodeSmoothed < GpuComputeEncodeMinWorkPercent)
            {
                gpuScore = gpuScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = mediaLoad };
            }
            if (networkDownScore.Status != SignalReliabilityStatus.Unavailable && netDownSmoothed <= MaxMediaStreamKBps)
            {
                networkDownScore = networkDownScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = mediaLoad };
            }
        }

        // A streaming client left streaming: decoding its video is the stream itself, not other work
        if (leftStreamClient is not null)
        {
            var clientLoad = $"Stream decoding ignored: {StreamingClients.DisplayName(leftStreamClient)} left streaming with nobody around";
            if (cpuScore.ActivityScore > 0 && cpuSmoothed < cpuEffectiveThreshold * 2.2)
            {
                cpuScore = cpuScore with { ActivityScore = 0, EffectiveContribution = 0, ReasonText = clientLoad };
            }
            if (gpuScore.Status != SignalReliabilityStatus.Unavailable && gpuSmoothed < gpuEffectiveThreshold * 2.2 && gpuComputeEncodeSmoothed < GpuComputeEncodeMinWorkPercent)
            {
                gpuScore = gpuScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = clientLoad };
            }
            var clientNote = $"{StreamingClients.DisplayName(leftStreamClient)} left streaming with no input for {(int)combinedInputIdle.TotalMinutes}m — no longer holding awake";
            gameStatusNote = gameStatusNote is null ? clientNote : $"{gameStatusNote} · {clientNote}";
        }

        var careFloor = Math.Min(0.95, Math.Round(profile.HoldThreshold + 0.08, 2));
        var gpuComputeEncodeTrust = multitaskPolicy.GetSignalTrust(KeyGpuComputeEncode);
        var gpuComputeEncodeActive = config.EnableGpuSignal
            && gpuTelemetryAvail
            && gpuComputeEncodeSmoothed >= GpuComputeEncodeMinWorkPercent
            && gpuComputeEncodeTrust >= 0.5
            && (game is null || isUnattendedGameFallback || (activeActivities & ActivityFlags.Creating) != 0);
        if (gpuComputeEncodeActive)
        {
            var engineKind = safeGpuCompute >= safeGpuEncode ? "GPU Compute" : "GPU Video Encode";
            var clampedEncodeTrust = Math.Clamp(double.IsFinite(gpuComputeEncodeTrust) ? gpuComputeEncodeTrust : 1.0, 0.1, 1.5);
            gpuScore = gpuScore with
            {
                ActivityScore = Math.Max(gpuScore.ActivityScore, 1.0),
                EffectiveContribution = Math.Clamp(Math.Max(gpuScore.EffectiveContribution, careFloor * Math.Min(1.2, clampedEncodeTrust)), 0.0, 1.0),
                Status = gpuScore.Status == SignalReliabilityStatus.Pruned ? SignalReliabilityStatus.Active : gpuScore.Status,
                ActivityTrustMultiplier = clampedEncodeTrust,
                ScalingActivities = Math.Abs(clampedEncodeTrust - 1.0) < 0.005
                    ? ActivityFlags.Normal
                    : multitaskPolicy.GetScalingActivity(KeyGpuComputeEncode),
                ReasonText = $"{engineKind} active ({gpuComputeEncodeSmoothed:F0}%)"
            };
        }

        // Safe I/O & capped installer/update holds (before OS idle-maintenance so active updates honor the 50m cap).
        var safeIo = telemetry.SafeIoHold;
        if (safeIo is { HasActiveInstallerOrUpdate: true } && combinedInputIdle >= TimeSpan.FromSeconds(15))
        {
            _installerHoldElapsed += TimeSpan.FromSeconds(elapsedSec);
        }
        else if (safeIo is not { HasActiveInstallerOrUpdate: true } || combinedInputIdle < TimeSpan.FromSeconds(15))
        {
            _installerHoldElapsed = TimeSpan.Zero;
            _installerCapLogged = false;
        }

        // Defense-in-depth staleness cap: a cached/paused Explorer copy dialog with zero disk & network I/O
        // continuously for 3m releases instead of holding the PC awake forever.
        if (safeIo is { HasActiveExplorerFileCopy: true })
        {
            if (telemetry.DiskIoMBps < 0.25 && telemetry.TotalNetworkKBps < 50.0)
            {
                _explorerCopyZeroIoElapsed += TimeSpan.FromSeconds(elapsedSec);
                if (_explorerCopyZeroIoElapsed >= TimeSpan.FromMinutes(3))
                {
                    safeIo = safeIo with { HasActiveExplorerFileCopy = false };
                }
            }
            else
            {
                _explorerCopyZeroIoElapsed = TimeSpan.Zero;
            }
        }
        else
        {
            _explorerCopyZeroIoElapsed = TimeSpan.Zero;
        }

        var installerHoldActive = safeIo is { HasActiveInstallerOrUpdate: true }
            && !lowBatteryOverride
            && _installerHoldElapsed < InstallerHoldMaxCap;
        var installerHoldCapped = safeIo is { HasActiveInstallerOrUpdate: true }
            && _installerHoldElapsed >= InstallerHoldMaxCap;
        var uncappedSafeIoHoldActive = safeIo is { HasUncappedSafeIoHold: true } && !lowBatteryOverride;
        var safeIoHoldActive = uncappedSafeIoHoldActive || installerHoldActive;
        var safeIoHoldReason = BuildSafeIoHoldReason(safeIo, installerHoldActive, _installerHoldElapsed);

        if (installerHoldCapped)
        {
            var installerName = safeIo?.ActiveInstallerProcessName ?? telemetry.TopCpuProcessName;
            var installerKey = HeuristicBaselineTracker.AppKey(installerName);
            var isInstallerTopProc = installerKey.Length > 0 && InstallerAndUpdateProcesses.Contains(installerKey)
                || (!string.IsNullOrWhiteSpace(safeIo?.ActiveInstallerProcessName)
                    && string.Equals(telemetry.TopCpuProcessName, safeIo.ActiveInstallerProcessName, StringComparison.OrdinalIgnoreCase));
            var quietGate = profile.HoldThreshold * 0.85;
            var gpuAndNetQuietForInstaller = gpuScore.EffectiveContribution < quietGate
                && networkDownScore.EffectiveContribution < quietGate
                && networkUpScore.EffectiveContribution < quietGate
                && !gpuScore.IsRelativeSurge
                && !networkDownScore.IsRelativeSurge
                && !networkUpScore.IsRelativeSurge;
            if (gpuAndNetQuietForInstaller)
            {
                var capLabel = $"Installer / Windows Update ({installerName ?? "updater"}) exceeded {(int)InstallerHoldMaxCap.TotalMinutes}m cap — allowing sleep";
                if (cpuScore.ActivityScore > 0 && isInstallerTopProc)
                {
                    cpuScore = cpuScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = capLabel };
                }
                if (diskScore.Status != SignalReliabilityStatus.Unavailable
                    && (string.IsNullOrWhiteSpace(telemetry.TopDiskProcessName)
                        || InstallerAndUpdateProcesses.Contains(HeuristicBaselineTracker.AppKey(telemetry.TopDiskProcessName))))
                {
                    diskScore = diskScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = capLabel };
                }
                if (!_installerCapLogged)
                {
                    _installerCapLogged = true;
                    adaptationEvents.Add($"{capLabel}.");
                }
            }
        }

        // OS Idle-Maintenance Fingerprinting: Windows maintenance tasks run deliberately when idle; cap hold to 10m while away.
        // Never dampen first-class VM / container / WSL work hosts or an active installer hold inside its 50m cap.
        var isOsMaintenanceDampened = false;
        var isOsMaintProc = !installerHoldActive
            && !string.IsNullOrWhiteSpace(telemetry.TopCpuProcessName)
            && !HeuristicBaselineTracker.IsVmWorkHost(telemetry.TopCpuProcessName)
            && _tracker.IsLearnedIdleMaintenance(telemetry.TopCpuProcessName, OsMaintenanceProcesses);
        var maintQuietGate = profile.HoldThreshold * 0.85;
        var gpuAndNetQuiet = gpuScore.EffectiveContribution < maintQuietGate
            && networkDownScore.EffectiveContribution < maintQuietGate
            && networkUpScore.EffectiveContribution < maintQuietGate
            && !gpuScore.IsRelativeSurge
            && !networkDownScore.IsRelativeSurge
            && !networkUpScore.IsRelativeSurge;
        if (config.EnableAdaptiveRoutineLearning && cpuScore.ActivityScore > 0 && !string.IsNullOrWhiteSpace(telemetry.TopCpuProcessName))
        {
            _tracker.ObserveCpuProcessContext(
                telemetry.TopCpuProcessName,
                isAwayIdle15mWithQuietGpuNet: combinedInputIdle >= TimeSpan.FromMinutes(15) && gpuAndNetQuiet,
                isUserAttended: combinedInputIdle < TimeSpan.FromMinutes(2),
                elapsedMinutes: elapsedMin,
                nowUtc: nowUtc);
        }

        if (combinedInputIdle >= TimeSpan.FromMinutes(15) && isOsMaintProc && gpuAndNetQuiet)
        {
            _osMaintenanceHoldElapsed += TimeSpan.FromSeconds(elapsedSec);
            if (_osMaintenanceHoldElapsed >= TimeSpan.FromMinutes(10))
            {
                isOsMaintenanceDampened = true;
                var maintLabel = $"Windows idle maintenance ({telemetry.TopCpuProcessName}) capped at 10m while user away";
                cpuScore = cpuScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = maintLabel };
                if (diskScore.Status != SignalReliabilityStatus.Unavailable
                    && (string.IsNullOrWhiteSpace(telemetry.TopDiskProcessName)
                        || (!HeuristicBaselineTracker.IsVmWorkHost(telemetry.TopDiskProcessName)
                            && _tracker.IsLearnedIdleMaintenance(telemetry.TopDiskProcessName, OsMaintenanceProcesses))))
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

        // Learned per-app care & first-class VM/container work hosts. Explicit Allowed choices win.
        var topApp = HeuristicBaselineTracker.AppKey(telemetry.TopCpuProcessName);
        var gpuApp = HeuristicBaselineTracker.AppKey(telemetry.TopGpuProcessName);
        var netApp = HeuristicBaselineTracker.AppKey(telemetry.TopNetworkProcessName);
        var diskApp = HeuristicBaselineTracker.AppKey(telemetry.TopDiskProcessName);
        string? PickWorkProcessHint()
        {
            var cCpu = cpuScore.EffectiveContribution > 0 || cpuScore.IsRelativeSurge ? cpuScore.EffectiveContribution + (cpuScore.IsRelativeSurge ? 0.5 : 0.0) : -1.0;
            var cGpu = gpuScore.EffectiveContribution > 0 || gpuScore.IsRelativeSurge ? gpuScore.EffectiveContribution + (gpuScore.IsRelativeSurge ? 0.5 : 0.0) : -1.0;
            var netMax = Math.Max(networkDownScore.EffectiveContribution, networkUpScore.EffectiveContribution);
            var netSurge = networkDownScore.IsRelativeSurge || networkUpScore.IsRelativeSurge;
            var cNet = netMax > 0 || netSurge ? netMax + (netSurge ? 0.5 : 0.0) : -1.0;
            var cDisk = diskScore.EffectiveContribution > 0 || diskScore.IsRelativeSurge ? diskScore.EffectiveContribution + (diskScore.IsRelativeSurge ? 0.5 : 0.0) : -1.0;

            if (cCpu < 0.0 && cGpu < 0.0 && cNet < 0.0 && cDisk < 0.0)
            {
                return null;
            }

            Span<bool> tried = stackalloc bool[4];
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var bestIdx = -1;
                var bestScore = -1.0;
                if (!tried[0] && cCpu >= 0.0 && cCpu > bestScore) { bestScore = cCpu; bestIdx = 0; }
                if (!tried[1] && cGpu >= 0.0 && cGpu > bestScore) { bestScore = cGpu; bestIdx = 1; }
                if (!tried[2] && cNet >= 0.0 && cNet > bestScore) { bestScore = cNet; bestIdx = 2; }
                if (!tried[3] && cDisk >= 0.0 && cDisk > bestScore) { bestScore = cDisk; bestIdx = 3; }
                if (bestIdx < 0) break;
                tried[bestIdx] = true;

                var name = bestIdx switch
                {
                    0 => telemetry.TopCpuProcessName,
                    1 => telemetry.TopGpuProcessName,
                    2 => telemetry.TopNetworkProcessName,
                    _ => telemetry.TopDiskProcessName
                };
                if (!string.IsNullOrWhiteSpace(name)
                    && !HeuristicBaselineTracker.IsSelfProcess(name)
                    && !HeuristicBaselineTracker.IsOsHostNonPromotionProcess(name)
                    && !_tracker.IsAlwaysResidentDaemon(name, nowUtc))
                {
                    return name;
                }
            }
            return null;
        }
        var topWorkProcessHint = PickWorkProcessHint();

        var topAppCare = config.EnableAdaptiveRoutineLearning && topApp.Length > 0 && cpuScore.ActivityScore > 0 && !isOsMaintenanceDampened
            ? _tracker.GetAppCare(topApp)
            : AppCareVerdict.Unknown;
        if (topAppCare == AppCareVerdict.Protected)
        {
            cpuScore = cpuScore with
            {
                EffectiveContribution = Math.Max(cpuScore.EffectiveContribution, careFloor),
                ReasonText = $"{cpuScore.ReasonText} · {telemetry.TopCpuProcessName} (learned: you care when it works)"
            };
        }
        else if (HeuristicBaselineTracker.IsVmWorkHost(topApp) && cpuScore.ActivityScore > 0)
        {
            cpuScore = cpuScore with
            {
                EffectiveContribution = Math.Max(cpuScore.EffectiveContribution, careFloor),
                ReasonText = $"{cpuScore.ReasonText} · {telemetry.TopCpuProcessName} (VM/container work host active)"
            };
        }

        if (topAppCare == AppCareVerdict.Background && combinedInputIdle >= TimeSpan.FromMinutes(5))
        {
            _backgroundAppHoldElapsed += TimeSpan.FromSeconds(elapsedSec);
            if (_backgroundAppHoldElapsed >= BackgroundAppGrace)
            {
                var bgLabel = $"{telemetry.TopCpuProcessName} working in the background (learned: doesn't matter while you're away)";
                cpuScore = cpuScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = bgLabel };
                if (diskScore.Status != SignalReliabilityStatus.Unavailable
                    && (diskApp.Length == 0 || string.Equals(diskApp, topApp, StringComparison.OrdinalIgnoreCase)))
                {
                    diskScore = diskScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = bgLabel };
                }
            }
        }
        else
        {
            _backgroundAppHoldElapsed = TimeSpan.Zero;
        }

        // The same for the apps moving data (downloads, uploads, cloud sync, backups), which may use little CPU. The
        // app behind the network judges only the network signals and the app behind the disk only the disk signal:
        // they're often different apps, and one app's verdict mustn't switch off a signal another app is driving.
        var netBusy = netApp.Length > 0 && (networkDownScore.ActivityScore > 0 || networkUpScore.ActivityScore > 0);
        var diskBusy = diskApp.Length > 0 && diskScore.ActivityScore > 0;
        AppCareVerdict CareOf(string app, bool busy) =>
            config.EnableAdaptiveRoutineLearning && busy && !isOsMaintenanceDampened
                ? _tracker.GetAppCare(app)
                : AppCareVerdict.Unknown;
        var netCare = CareOf(netApp, netBusy);
        var diskCare = CareOf(diskApp, diskBusy);
        if (netCare == AppCareVerdict.Protected)
        {
            var careLabel = $"{telemetry.TopNetworkProcessName} moving data (learned: you care when it works)";
            if (networkDownScore.ActivityScore >= networkUpScore.ActivityScore)
                networkDownScore = networkDownScore with { EffectiveContribution = Math.Max(networkDownScore.EffectiveContribution, careFloor), ReasonText = $"{networkDownScore.ReasonText} · {careLabel}" };
            if (networkUpScore.ActivityScore > 0)
                networkUpScore = networkUpScore with { EffectiveContribution = Math.Max(networkUpScore.EffectiveContribution, careFloor), ReasonText = $"{networkUpScore.ReasonText} · {careLabel}" };
        }
        else if (netBusy && HeuristicBaselineTracker.IsVmWorkHost(netApp))
        {
            var vmLabel = $"{telemetry.TopNetworkProcessName} (VM/container work host active)";
            if (networkDownScore.ActivityScore > 0)
                networkDownScore = networkDownScore with { EffectiveContribution = Math.Max(networkDownScore.EffectiveContribution, careFloor), ReasonText = $"{networkDownScore.ReasonText} · {vmLabel}" };
            if (networkUpScore.ActivityScore > 0)
                networkUpScore = networkUpScore with { EffectiveContribution = Math.Max(networkUpScore.EffectiveContribution, careFloor), ReasonText = $"{networkUpScore.ReasonText} · {vmLabel}" };
        }
        if (diskCare == AppCareVerdict.Protected)
        {
            var careLabel = $"{telemetry.TopDiskProcessName} moving data (learned: you care when it works)";
            diskScore = diskScore with { EffectiveContribution = Math.Max(diskScore.EffectiveContribution, careFloor), ReasonText = $"{diskScore.ReasonText} · {careLabel}" };
        }
        else if (diskBusy && HeuristicBaselineTracker.IsVmWorkHost(diskApp))
        {
            diskScore = diskScore with
            {
                EffectiveContribution = Math.Max(diskScore.EffectiveContribution, careFloor),
                ReasonText = $"{diskScore.ReasonText} · {telemetry.TopDiskProcessName} (VM/container work host active)"
            };
        }
        if ((netCare == AppCareVerdict.Background || diskCare == AppCareVerdict.Background) && combinedInputIdle >= TimeSpan.FromMinutes(5))
        {
            _backgroundIoHoldElapsed += TimeSpan.FromSeconds(elapsedSec);
            if (_backgroundIoHoldElapsed >= BackgroundAppGrace)
            {
                if (netCare == AppCareVerdict.Background)
                {
                    var bgLabel = $"{telemetry.TopNetworkProcessName} moving data in the background (learned: doesn't matter while you're away)";
                    if (networkDownScore.Status != SignalReliabilityStatus.Unavailable)
                        networkDownScore = networkDownScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = bgLabel };
                    if (networkUpScore.Status != SignalReliabilityStatus.Unavailable)
                        networkUpScore = networkUpScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = bgLabel };
                }
                if (diskCare == AppCareVerdict.Background && diskScore.Status != SignalReliabilityStatus.Unavailable)
                {
                    var bgLabel = $"{telemetry.TopDiskProcessName} moving data in the background (learned: doesn't matter while you're away)";
                    diskScore = diskScore with { ActivityScore = 0, EffectiveContribution = 0, IsRelativeSurge = false, ReasonText = bgLabel };
                }
            }
        }
        else
        {
            _backgroundIoHoldElapsed = TimeSpan.Zero;
        }

        var gpuBusy = gpuApp.Length > 0 && gpuScore.ActivityScore > 0;
        var gpuCare = CareOf(gpuApp, gpuBusy);
        if (gpuCare == AppCareVerdict.Protected)
        {
            gpuScore = gpuScore with
            {
                EffectiveContribution = Math.Max(gpuScore.EffectiveContribution, careFloor),
                ReasonText = $"{gpuScore.ReasonText} · {telemetry.TopGpuProcessName} (learned: you care when it works)"
            };
        }
        else if (gpuBusy && HeuristicBaselineTracker.IsVmWorkHost(gpuApp))
        {
            gpuScore = gpuScore with
            {
                EffectiveContribution = Math.Max(gpuScore.EffectiveContribution, careFloor),
                ReasonText = $"{gpuScore.ReasonText} · {telemetry.TopGpuProcessName} (VM/container work host active)"
            };
        }

        // Accumulate busy apps and signal activity strictly while absent (combinedInputIdle >= AwayStartIdle) so
        // pre-departure desktop work never leaks into sleep feedback.
        if (combinedInputIdle >= HeuristicBaselineTracker.AwayStartIdle)
        {
            var busyAppsThisTick = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (topApp.Length > 0 && cpuScore.ActivityScore > 0 && !HeuristicBaselineTracker.IsSelfProcess(topApp))
            {
                busyAppsThisTick.Add(topApp);
            }
            if (gpuBusy && !HeuristicBaselineTracker.IsSelfProcess(gpuApp))
            {
                busyAppsThisTick.Add(gpuApp);
            }
            if (netBusy && !HeuristicBaselineTracker.IsSelfProcess(netApp))
            {
                busyAppsThisTick.Add(netApp);
            }
            if (diskBusy && !HeuristicBaselineTracker.IsSelfProcess(diskApp))
            {
                busyAppsThisTick.Add(diskApp);
            }
            foreach (var r in extRequests)
            {
                if (r.CallerType == CallerType.Process && !IsRequestExplicitlyAllowed(r))
                {
                    var app = HeuristicBaselineTracker.AppKey(r.CallerName);
                    if (app.Length > 0 && !HeuristicBaselineTracker.IsSelfProcess(app))
                    {
                        busyAppsThisTick.Add(app);
                    }
                }
            }
            foreach (var app in busyAppsThisTick)
            {
                _absenceBusyAppSeconds[app] = Math.Min(
                    MaxAbsenceCreditSeconds,
                    (_absenceBusyAppSeconds.TryGetValue(app, out var prevSec) ? prevSec : 0.0) + elapsedSec);
            }

            var anySignalActiveThisTick = false;
            void TrackSig(HeuristicSignalScore sc)
            {
                if (sc.ActivityScore >= SignalActiveForFeedback)
                {
                    anySignalActiveThisTick = true;
                    _absenceSignalActivitySeconds[sc.SignalKey] = Math.Min(
                        MaxAbsenceCreditSeconds,
                        (_absenceSignalActivitySeconds.TryGetValue(sc.SignalKey, out var prevAct) ? prevAct : 0.0) + elapsedSec * sc.ActivityScore);
                }
            }
            TrackSig(cpuScore);
            TrackSig(gpuScore);
            TrackSig(networkDownScore);
            TrackSig(networkUpScore);
            TrackSig(diskScore);

            if (busyAppsThisTick.Count > 0 || anySignalActiveThisTick)
            {
                _absenceTrailingQuietSeconds = 0.0;
            }
            else
            {
                _absenceTrailingQuietSeconds += elapsedSec;
                var decay = Math.Exp(-elapsedSec / AbsenceQuietDecayTauSeconds);
                if (_absenceBusyAppSeconds.Count > 0)
                {
                    foreach (var k in _absenceBusyAppSeconds.Keys.ToList())
                    {
                        var nextVal = _absenceBusyAppSeconds[k] * decay;
                        if (nextVal < 1e-3) _absenceBusyAppSeconds.Remove(k);
                        else _absenceBusyAppSeconds[k] = nextVal;
                    }
                }
                if (_absenceSignalActivitySeconds.Count > 0)
                {
                    foreach (var k in _absenceSignalActivitySeconds.Keys.ToList())
                    {
                        var nextVal = _absenceSignalActivitySeconds[k] * decay;
                        if (nextVal < 1e-3) _absenceSignalActivitySeconds.Remove(k);
                        else _absenceSignalActivitySeconds[k] = nextVal;
                    }
                }
            }
        }
        else
        {
            _absenceBusyAppSeconds.Clear();
            _absenceSignalActivitySeconds.Clear();
            _absenceTrailingQuietSeconds = 0.0;
        }

        // A player left running holds its own requests (keep display on / system awake); past the cutoff those go too.
        // Scope every Windows request type strictly: DISPLAY/ACTIVELOCKSCREEN -> DisplayOnly, SYSTEM/AWAYMODE/EXECUTION -> SystemSleep.
        bool IsLeftPlayingMedia(ExternalRequestInfo r) =>
            mediaLeftPlaying
            && (effectiveAudioApps.Any(a => MatchesGameProcess(r.CallerName, a))
                || (gsmtc?.SourceAppId is { Length: > 0 } src && MatchesGsmtcApp(r.CallerName, src)));
        var ignoreAudioPeak = mediaLeftPlaying || isUnattendedGameFallback || leftStreamClient is not null || gsmtcPaused;
        var activeCaptureAllowed = _silentCaptureQuietElapsed < SilentCaptureCutoff;
        IReadOnlyList<string> wakelockAudioApps = mediaLeftPlaying || leftStreamClient is not null
            ? []
            : isUnattendedGameFallback && game?.ProcessName is { Length: > 0 } gName
                ? effectiveAudioApps.Where(a => !MatchesGameProcess(a, gName)).ToList()
                : gsmtcPaused && gsmtc?.SourceAppId is { Length: > 0 } pausedSrc
                    ? effectiveAudioApps.Where(a => !MatchesGsmtcApp(a, pausedSrc)).ToList()
                    : effectiveAudioApps;
        var nonAllowedDisplayRequests = extRequests
            .Where(r => !IsRequestExplicitlyAllowed(r)
                        && (r.RequestFlags & (PowerRequestTypeFlags.Display | PowerRequestTypeFlags.ActiveLockScreen)) != 0
                        && (!isUnattendedGameFallback || !MatchesGameProcess(r.CallerName, game?.ProcessName))
                        && !IsLeftPlayingMedia(r)
                        && !IsLeftStreamClient(r.CallerName))
            .ToList();
        var nonAllowedSystemRequests = extRequests
            .Where(r => !IsRequestExplicitlyAllowed(r)
                        && (r.RequestFlags & (PowerRequestTypeFlags.System | PowerRequestTypeFlags.Execution | PowerRequestTypeFlags.AwayMode)) != 0
                        && (!isUnattendedGameFallback || !MatchesGameProcess(r.CallerName, game?.ProcessName))
                        && !IsLeftPlayingMedia(r)
                        && !IsLeftStreamClient(r.CallerName))
            .ToList();
        TrackSilentAudioHolds(nonAllowedSystemRequests, wakelockAudioApps, telemetry, elapsedSec, ignoreAudioPeak, activeCaptureAllowed);

        var hasUnmitigatedSystemRequest = nonAllowedSystemRequests.Any(sr =>
            FindMitigation(GetCallerKey(sr), MitigationKind.SoftStuckRequest, MitigationKind.TemporaryRequestOverride, WakelockRequestScope.SystemSleep) is not { State: MitigationState.Active });
        var rawActiveSignals =
            (cpuScore.EffectiveContribution >= 0.25 || cpuScore.IsRelativeSurge ? 1 : 0)
            + (gpuScore.EffectiveContribution >= 0.25 || gpuScore.IsRelativeSurge ? 1 : 0)
            + (networkDownScore.EffectiveContribution >= 0.25 || networkDownScore.IsRelativeSurge ? 1 : 0)
            + (networkUpScore.EffectiveContribution >= 0.25 || networkUpScore.IsRelativeSurge ? 1 : 0)
            + (diskScore.EffectiveContribution >= 0.25 || diskScore.IsRelativeSurge ? 1 : 0);
        var isUncorroboratedSingleSignal = rawActiveSignals == 1
                                           && !safeIoHoldActive
                                           && !gpuComputeEncodeActive
                                           && !hasUnmitigatedSystemRequest;
        if (isUncorroboratedSingleSignal)
        {
            var protectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (topAppCare == AppCareVerdict.Protected || (topApp.Length > 0 && HeuristicBaselineTracker.IsVmWorkHost(topApp)))
                protectedKeys.Add(HeuristicBaselineTracker.KeyCpu);
            if (gpuComputeEncodeActive || gpuCare == AppCareVerdict.Protected || (gpuApp.Length > 0 && HeuristicBaselineTracker.IsVmWorkHost(gpuApp)))
                protectedKeys.Add(HeuristicBaselineTracker.KeyGpu);
            if (netCare == AppCareVerdict.Protected || (netApp.Length > 0 && HeuristicBaselineTracker.IsVmWorkHost(netApp)))
            {
                protectedKeys.Add(HeuristicBaselineTracker.KeyNetworkDown);
                protectedKeys.Add(HeuristicBaselineTracker.KeyNetworkUp);
            }
            if (diskCare == AppCareVerdict.Protected || (diskApp.Length > 0 && HeuristicBaselineTracker.IsVmWorkHost(diskApp)))
                protectedKeys.Add(HeuristicBaselineTracker.KeyDiskIo);
            HeuristicSignalScore Attenuate(HeuristicSignalScore s)
            {
                if ((s.EffectiveContribution < 0.25 && !s.IsRelativeSurge)
                    || s.IsRelativeSurge
                    || protectedKeys.Contains(s.SignalKey))
                {
                    return s;
                }
                var continuity = _signalFilters.TryGetValue(s.SignalKey, out var fs) ? fs.ContinuityFactor : 1.0;
                if (continuity >= 0.999)
                {
                    return s;
                }
                return s with
                {
                    ActivityScore = Math.Round(s.ActivityScore * continuity, 2),
                    EffectiveContribution = Math.Round(Math.Clamp(s.EffectiveContribution * continuity, 0.0, 1.0), 2)
                };
            }

            cpuScore = Attenuate(cpuScore);
            gpuScore = Attenuate(gpuScore);
            networkDownScore = Attenuate(networkDownScore);
            networkUpScore = Attenuate(networkUpScore);
            diskScore = Attenuate(diskScore);
        }

        signalScores.Add(cpuScore);
        signalScores.Add(gpuScore);
        signalScores.Add(networkDownScore);
        signalScores.Add(networkUpScore);
        signalScores.Add(diskScore);

        string? allowedNote = allowedRequests.Count > 0
            ? $"Explicitly Allowed caller(s) honored from Blockers & Overrides: {string.Join(", ", allowedRequests.Select(r => r.CallerName))}."
            : null;

        // Bounded [0.00, 1.00] dominant-signal + corroboration composite score across real work signals.
        var maxPrimaryContrib = 0.0;
        var totalContrib = 0.0;
        var activePrimarySignals = 0;
        foreach (var s in signalScores)
        {
            if (s.EffectiveContribution > maxPrimaryContrib)
            {
                maxPrimaryContrib = s.EffectiveContribution;
            }
            if (s.ActivityScore >= 0.45)
            {
                activePrimarySignals++;
            }
            totalContrib += s.EffectiveContribution;
        }
        var otherContrib = Math.Max(0.0, totalContrib - maxPrimaryContrib);
        var compositeScore = Math.Clamp(maxPrimaryContrib + otherContrib * 0.35, 0.0, 1.0);
        var anyPrimaryWork = maxPrimaryContrib >= profile.HoldThreshold;
        var anyNonExtWork = compositeScore >= profile.HoldThreshold;
        var isMultiPrimaryWork = activePrimarySignals >= 2;

        // Check Tier-1 presence/media/game/RDP/Allowed vetoes first (bypassed under critical low-battery safety when user is idle >= 2m).
        // Passing gamePastFallbackTimeout lets an idle patching game drop its display/game Tier-1 lock
        // while diskOrNetActive guarantees BackgroundWork holds the PC awake (and lets displays dim).
        var nonDisplayVeto = DetectNonDisplayTier1Veto(
            telemetry, allowedRequests, rdpWithinHold, remoteLabel,
            game, gamePastFallbackTimeout, config.StuckDisplayRequestThresholdMinutes, anyNonExtWork, elapsedSec, nowUtc, mediaLeftPlaying,
            streamLeftUntouched, leftStreamClient, IsSuppressedByPausedGsmtc, gsmtc);

        // Low-battery safety sleeps an unattended PC early, but never through something clearly in use (sound, a
        // call, a game, a remote session): those are left to Windows' own critical-battery action.
        if (lowBatteryOverride && nonDisplayVeto is not null)
        {
            if (IsLowBatteryBypassableVeto(nonDisplayVeto))
            {
                nonDisplayVeto = null;
            }
            else
            {
                lowBatteryOverride = false;
            }
        }

        // Learn from your reaction: input moments after Heuristic slept the PC or turned the displays off means it
        // misjudged you as away. Quick-wake display feedback routes strictly to display patience (never sleep patience).
        var learnedPatienceThisTick = LearnFromPrematureActions(telemetry, nonDisplayVeto, combinedInputIdle, activeActivities, nowUtc, adaptationEvents);

        // Advance active/probing mitigation TTL lifecycles (after the veto, so a probe never re-mitigates a request
        // that is only being held while the user is at the PC)
        AdvanceMitigationTtlAndProbes(
            config, extRequests, telemetry, anyNonExtWork, userPresent: nonDisplayVeto is not null, combinedInputIdle,
            nowUtc, adaptationEvents, mitigationEvents);

        // Evaluate ghost wake observation window BEFORE computing OS sleep timeout conflict so fast re-sleep caps quietTarget cleanly
        EvaluatePostWakeObservation(config, nonDisplayVeto, combinedInputIdle, anyNonExtWork, nowUtc, adaptationEvents, mitigationEvents);
        if (_ghostWakeFastSleepActive && config.PostGhostWakeFastSleepMinutes > 0)
        {
            var fastCap = TimeSpan.FromMinutes(Math.Clamp(config.PostGhostWakeFastSleepMinutes, 1, 15));
            if (fastCap < quietTarget)
            {
                quietTarget = fastCap;
                var clampedDisplayCap = TimeSpan.FromMinutes(Math.Max(1.0, quietTarget.TotalMinutes - 1.0));
                if (!(config.FollowWindowsTimers && osDisplayMinutes is null) && displayTarget > clampedDisplayCap)
                {
                    displayTarget = clampedDisplayCap;
                }
            }
        }

        // Feed 24h routine learner & expected active-work highs (bimodal baseline)
        var isUserActiveNow = nonDisplayVeto is not null && !telemetry.IsSessionLocked;
        _tracker.ObserveRoutineMinute(
            nowUtc,
            isUserActive: isUserActiveNow,
            elapsedMin,
            isGaming: game is not null && combinedInputIdle < TimeSpan.FromMinutes(2),
            isMediaPlaying: hasNonGameAudio,
            isRemote: rdpWithinHold);

        // Follow the current break (if any) so its length is learned once you're back. A call or a remote session means
        // you may be there without touching anything, so such a break is not learned from.
        var callOrRemote = (telemetry.ActiveMicCaptureApps?.Count ?? 0) > 0
            || (telemetry.ActiveWebcamApps?.Count ?? 0) > 0
            || rdpWithinHold;
        var completedAway = _tracker.ObserveAwayTick(
            nowUtc,
            combinedInputIdle,
            telemetry.IsSessionLocked,
            isGameOpen: game is not null,
            isMediaPlaying: hasNonGameAudio,
            presenceHold: callOrRemote || isHumanPresentOrEngaged,
            ignoreInputBeforeUtc: _postWakeObs is { } pwo ? pwo.StartedUtc + WakeInputGrace : null,
            foregroundApp: telemetry.ForegroundAppName,
            activities: activeActivities,
            departureTransition: departureTransition);
        if (completedAway is not null && completedAway.Duration >= TimeSpan.FromMinutes(30) && !learnedPatienceThisTick)
        {
            // Patience counter-signal: long, clean absences gently decay earned patience instead of ratcheting waits up forever
            _sessionExtraPatienceMinutes = Math.Max(0.0, _sessionExtraPatienceMinutes - 2.0);
            _tracker.DecayPatienceOnCleanAbsence(completedAway.App, completedAway.Duration, nowUtc);
        }

        // Keep attended/gaming load completely isolated from unattended WorkP50 used by ComputeEffectiveThreshold
        // (including 0-29s unlisted fullscreen 3D games before hysteresis latches).
        var isGamingActivity = game is not null
            || isUnattendedGameFallback
            || (activeActivities & ActivityFlags.Gaming) != 0
            || (rawActivities & ActivityFlags.Gaming) != 0;
        var isAttendedNonGame = nonDisplayVeto is not null && !isGamingActivity;
        var allowUnattendedWorkBase = nonDisplayVeto is null && !isGamingActivity && anyNonExtWork && !isOsMaintenanceDampened;

        // Recurring jobs: note when an app sustains real unattended work (>= 2m) while you're away; wait for a cared-about one that's due
        if (config.EnableAdaptiveRoutineLearning && combinedInputIdle >= TimeSpan.FromMinutes(5))
        {
            // The app moving the most data (network or disk) is the job; failing that, CPU or GPU Compute/Encode
            var dataApp = netBusy && diskBusy
                ? (telemetry.TopNetworkKBps >= telemetry.TopDiskKBps ? netApp : diskApp)
                : netBusy ? netApp : diskBusy ? diskApp : null;
            var gpuComputeOrEncodeJob = gpuBusy && gpuApp.Length > 0 && rawGpuComputeEncode >= GpuComputeEncodeMinWorkPercent;
            var jobApp = dataApp ?? (cpuScore.ActivityScore > 0 && topApp.Length > 0
                ? topApp
                : gpuComputeOrEncodeJob ? gpuApp : null);
            var isInteractiveUiApp = jobApp is not null
                && (VideoPlayerOrBrowserProcesses.Contains(jobApp)
                    || string.Equals(jobApp, fgKey, StringComparison.OrdinalIgnoreCase));
            var hasRealBatchThroughput = rawGpuComputeEncode >= GpuComputeEncodeMinWorkPercent
                || diskScore.ActivityScore >= 0.45
                || netMaxContribution >= profile.HoldThreshold
                || cpuSmoothed >= Math.Max(25.0, cpuEffectiveThreshold * 2.0);
            if (allowUnattendedWorkBase
                && jobApp is not null
                && !HeuristicBaselineTracker.IsSelfProcess(jobApp)
                && !HeuristicBaselineTracker.IsOsHostNonPromotionProcess(jobApp)
                && !_tracker.IsAlwaysResidentDaemon(jobApp, nowUtc)
                && (!isInteractiveUiApp || hasRealBatchThroughput))
            {
                if (!string.Equals(jobApp, _currentJobApp, StringComparison.OrdinalIgnoreCase) || nowUtc - _lastJobSeenUtc > TimeSpan.FromMinutes(30))
                {
                    if (_currentJobApp is not null && !_currentJobStartRecorded && _currentJobSustainedSeconds is > 0 and < 90.0)
                    {
                        _tracker.ObserveProcessDuty(_currentJobApp, _lastJobSeenUtc, completedShortBurst: true);
                    }
                    else if (_currentJobApp is not null && _currentJobSustainedSeconds >= 180.0)
                    {
                        _tracker.ObserveProcessDuty(_currentJobApp, _lastJobSeenUtc, completedSustainedBatch: true);
                    }
                    _currentJobApp = jobApp;
                    _currentJobStartedUtc = nowUtc;
                    _currentJobSustainedSeconds = elapsedSec;
                    _currentJobStartRecorded = false;
                }
                else
                {
                    _currentJobSustainedSeconds += elapsedSec;
                }
                _tracker.ObserveProcessDuty(jobApp, nowUtc, quietPresenceMinutes: elapsedMin);
                if (!_currentJobStartRecorded && _currentJobSustainedSeconds >= 120.0)
                {
                    _currentJobStartRecorded = true;
                    _tracker.RecordJobStart(jobApp, _currentJobStartedUtc);
                }
                _lastJobSeenUtc = nowUtc;
            }
            else
            {
                if (_currentJobApp is not null && nowUtc - _lastJobSeenUtc > TimeSpan.FromSeconds(90))
                {
                    if (!_currentJobStartRecorded && _currentJobSustainedSeconds is > 0 and < 90.0)
                    {
                        _tracker.ObserveProcessDuty(_currentJobApp, _lastJobSeenUtc, completedShortBurst: true);
                    }
                    else if (_currentJobSustainedSeconds >= 180.0)
                    {
                        _tracker.ObserveProcessDuty(_currentJobApp, _lastJobSeenUtc, completedSustainedBatch: true);
                    }
                    _currentJobApp = null;
                    _currentJobSustainedSeconds = 0.0;
                    _currentJobStartRecorded = false;
                }

                if (!lowBatteryOverride && _tracker.PredictCaredJob(nowUtc, TimeSpan.FromMinutes(20)) is { } dueJob)
                {
                    var waitKey = $"{dueJob.App}@{dueJob.ExpectedUtc:yyyyMMddHH}";
                    if (_jobWaitKey != waitKey)
                    {
                        _jobWaitKey = waitKey;
                        var until = dueJob.ExpectedUtc + TimeSpan.FromMinutes(15);
                        _jobWait = dueJob;
                        _jobWaitUntilUtc = until;
                        if (!_delayUntilUtc.HasValue || _delayUntilUtc.Value < until)
                        {
                            _delayUntilUtc = until;
                        }
                        adaptationEvents.Add($"Waiting for {dueJob.App} ({dueJob.Pattern}, due ~{dueJob.ExpectedUtc.ToLocalTime():HH:mm}): it usually runs about now and you care when it works.");
                    }
                }
            }
        }
        if (isAttendedNonGame)
        {
            _tracker.ObserveAttendedWorkSample(HeuristicBaselineTracker.KeyCpu, cpuSmoothed, elapsedMin, nowUtc, powerCtx, displayCtx);
            if (config.EnableGpuSignal && gpuTelemetryAvail && !gpuBaselineFrozen)
                _tracker.ObserveAttendedWorkSample(HeuristicBaselineTracker.KeyGpu, gpuSmoothed, elapsedMin, nowUtc, powerCtx, displayCtx);
            _tracker.ObserveAttendedWorkSample(HeuristicBaselineTracker.KeyNetworkDown, netDownSmoothed, elapsedMin, nowUtc, powerCtx, displayCtx);
            _tracker.ObserveAttendedWorkSample(HeuristicBaselineTracker.KeyNetworkUp, netUpSmoothed, elapsedMin, nowUtc, powerCtx, displayCtx);
            if (config.EnableDiskIoSignal && telemetry.IsDiskTelemetryAvailable && !diskBaselineFrozen)
                _tracker.ObserveAttendedWorkSample(HeuristicBaselineTracker.KeyDiskIo, diskSmoothed, elapsedMin, nowUtc, powerCtx, displayCtx);
        }
        else if (allowUnattendedWorkBase)
        {
            if (isMultiPrimaryWork || !_tracker.GetRecord(HeuristicBaselineTracker.KeyCpu, powerCtx, displayCtx).IsPruned)
                _tracker.ObserveWorkSample(HeuristicBaselineTracker.KeyCpu, cpuSmoothed, elapsedMin, nowUtc, powerCtx, displayCtx);
            if (config.EnableGpuSignal && gpuTelemetryAvail && !gpuBaselineFrozen
                && (isMultiPrimaryWork || !_tracker.GetRecord(HeuristicBaselineTracker.KeyGpu, powerCtx, displayCtx).IsPruned))
                _tracker.ObserveWorkSample(HeuristicBaselineTracker.KeyGpu, gpuSmoothed, elapsedMin, nowUtc, powerCtx, displayCtx);
            if (isMultiPrimaryWork || !_tracker.GetRecord(HeuristicBaselineTracker.KeyNetworkDown, powerCtx, displayCtx).IsPruned)
                _tracker.ObserveWorkSample(HeuristicBaselineTracker.KeyNetworkDown, netDownSmoothed, elapsedMin, nowUtc, powerCtx, displayCtx);
            if (isMultiPrimaryWork || !_tracker.GetRecord(HeuristicBaselineTracker.KeyNetworkUp, powerCtx, displayCtx).IsPruned)
                _tracker.ObserveWorkSample(HeuristicBaselineTracker.KeyNetworkUp, netUpSmoothed, elapsedMin, nowUtc, powerCtx, displayCtx);
            if (config.EnableDiskIoSignal && telemetry.IsDiskTelemetryAvailable && !diskBaselineFrozen
                && (isMultiPrimaryWork || !_tracker.GetRecord(HeuristicBaselineTracker.KeyDiskIo, powerCtx, displayCtx).IsPruned))
                _tracker.ObserveWorkSample(HeuristicBaselineTracker.KeyDiskIo, diskSmoothed, elapsedMin, nowUtc, powerCtx, displayCtx);
        }

        // Check Windows power-plan sleep timeout conflict (only after ghost-wake cap, and never hold against OS sleep during low-battery override)
        string? powerPlanConflictNote = null;
        var hasShorterOsSleepTimeout = false;
        if (!lowBatteryOverride
            && telemetry.ActivePowerPlanSleepTimeoutSeconds is > 0 and var osSleepSec
            && osSleepSec < quietTarget.TotalSeconds + 30.0)
        {
            hasShorterOsSleepTimeout = true;
            // When following Windows' timers the two match by design; WakeGuard still holds Windows' own timer so
            // its wakelock judgement, patience and countdown decide the moment. That's not a conflict worth a banner.
            if (!followingWindowsSleep)
                powerPlanConflictNote = $"Windows' built-in sleep timer ({Math.Round(osSleepSec / 60.0, 1):0.#}m) is shorter than WakeGuard's {quietTarget.TotalMinutes:F0}m wait — keeping Windows awake until WakeGuard's sleep countdown.";
        }

        // DISPLAY / ACTIVELOCKSCREEN requests while away: evaluated with the universal Bayesian model in DisplayOnly
        // scope — they keep displays on while Score_wakelock >= 0.20, NEVER blocking system sleep.
        string? stuckDisplayNote = null;
        var pendingDisplayCallers = new List<ExternalRequestInfo>();
        var pendingDisplayRemaining = TimeSpan.Zero;
        if (nonDisplayVeto is null && nonAllowedDisplayRequests.Count > 0 && !lowBatteryOverride)
        {
            var baseDispHorizon = Math.Clamp(config.StuckDisplayRequestThresholdMinutes, 15, 240);
            foreach (var dr in nonAllowedDisplayRequests)
            {
                var key = GetCallerKey(dr);
                SeedLegacyWakelockHistory(dr, key, WakelockRequestScope.DisplayOnly, nowUtc);
                if (HasNonProbingActiveMitigation(key, MitigationKind.SoftStuckRequest, MitigationKind.TemporaryRequestOverride, WakelockRequestScope.DisplayOnly))
                {
                    if (_mitigatedDisplayCallersThisAbsence.TryGetValue(key, out var mitEntry)
                        && !mitEntry.CleanGraded
                        && nowUtc - mitEntry.MitigatedAtUtc >= TimeSpan.FromMinutes(15))
                    {
                        _tracker.RecordWakelockSilentOverrideClean(mitEntry.Req, key, WakelockRequestScope.DisplayOnly, nowUtc);
                        _mitigatedDisplayCallersThisAbsence[key] = (mitEntry.Req, mitEntry.MitigatedAtUtc, true);
                    }
                    continue;
                }

                var corrob = ClassifyWakelockCorroboration(
                    dr, WakelockRequestScope.DisplayOnly, telemetry, effectiveAudioApps,
                    networkDownScore, networkUpScore, diskScore, safeIo, anyPrimaryWork, gsmtcPlaying, gsmtc);
                if (corrob != WakelockCorroboration.None || anyPrimaryWork)
                {
                    if (_perCallerDisplayQuietElapsed.TryGetValue(key, out var prevDispQ) && prevDispQ >= TimeSpan.FromSeconds(15))
                    {
                        _tracker.RecordWakelockWorkResumedAfterSilentGap(dr, key, WakelockRequestScope.DisplayOnly, prevDispQ.TotalMinutes, nowUtc);
                    }
                    _perCallerDisplayQuietElapsed[key] = TimeSpan.Zero;
                    pendingDisplayCallers.Add(dr);
                    continue;
                }

                var quiet = _perCallerDisplayQuietElapsed.TryGetValue(key, out var existing)
                    ? existing + TimeSpan.FromSeconds(elapsedSec)
                    : TimeSpan.FromSeconds(elapsedSec);
                _perCallerDisplayQuietElapsed[key] = quiet;

                var wlEval = _tracker.EvaluateWakelockScore(
                    dr, key, WakelockRequestScope.DisplayOnly, quiet.TotalMinutes, baseDispHorizon, 0, quiet.TotalMinutes, nowUtc);
                _displayHorizonCache[key] = wlEval.EffectiveHorizonMinutes;
                var shouldMitigate = config.DownWeightStuckNonAllowedRequests
                    && wlEval.Score < HeuristicBaselineTracker.WakelockHoldScoreThreshold;
                if (shouldMitigate)
                {
                    var osFlags = dr.RequestFlags & PowerRequestTypeFlags.Display;
                    var trackDisp = _tracker.DescribeWakelockTrackRecordPlain(dr.CallerType, key, WakelockRequestScope.DisplayOnly, nowUtc);
                    var created = EnsureStuckRequestMitigation(
                        dr, WakelockRequestScope.DisplayOnly, osFlags, quiet,
                        $"silent screen lock ({trackDisp})",
                        config, nowUtc, adaptationEvents, mitigationEvents);
                    stuckDisplayNote = $"Down-weighted stuck DISPLAY lock ({dr.CallerName}) after {quiet.TotalMinutes:F0}m of zero input, audio, fullscreen, or GPU/CPU/IO activity.";
                    _mitigatedDisplayCallersThisAbsence.TryAdd(key, (dr, nowUtc, false));
                    if (created is null)
                    {
                        pendingDisplayCallers.Add(dr);
                        var probe = FindMitigation(key, MitigationKind.SoftStuckRequest, MitigationKind.TemporaryRequestOverride, WakelockRequestScope.DisplayOnly);
                        if (probe?.ProbeEndsUtc is { } probeEnd && probeEnd > nowUtc && probeEnd - nowUtc > pendingDisplayRemaining)
                        {
                            pendingDisplayRemaining = probeEnd - nowUtc;
                        }
                    }
                }
                else
                {
                    pendingDisplayCallers.Add(dr);
                    var rem = config.DownWeightStuckNonAllowedRequests
                        ? TimeSpan.FromMinutes(wlEval.EstimatedRemainingMinutesToThreshold)
                        : TimeSpan.MaxValue;
                    if (rem > pendingDisplayRemaining)
                    {
                        pendingDisplayRemaining = rem;
                    }
                }
            }
        }
        else if (nonDisplayVeto is not null)
        {
            _perCallerDisplayQuietElapsed.Clear();
        }

        var isLearningQuietNow = nonDisplayVeto is null && combinedInputIdle >= TimeSpan.FromMinutes(5);
        var tier1VetoReason = nonDisplayVeto;
        _tickFacts = new TickFacts(
            config, telemetry, nowUtc, combinedInputIdle, nonDisplayVeto,
            game, gamePastFallbackTimeout, isUnattendedGameFallback, gameLeftBehindLock, gameLeftAfterStream, fallbackMinutes,
            learnedGameBreak is { Confidence: >= 0.5 },
            remoteSession, rdpWithinHold, _streamEnd.EndedUtc, streamLeftUntouched,
            streamClient, streamClientLeft, streamClientMinutes, clientObs.RecognisedByBehaviour,
            effectiveAudioApps.Where(a => !MatchesGameProcess(a, game?.ProcessName) && !IsSuppressedByPausedGsmtc(a)).ToList(),
            mediaCutoffMinutes, learnedMediaBreak is { Confidence: >= 0.7 }, mediaPatience, mediaLeftPlaying,
            allowedRequests, nonAllowedDisplayRequests);
        if (tier1VetoReason is not null)
        {
            var isBluetoothAudioIdle = tier1VetoReason.StartsWith("audible Bluetooth audio playback", StringComparison.Ordinal);
            _phase = HeuristicPhase.ActiveUse;
            _quietElapsed = TimeSpan.Zero;
            _transientBlipElapsed = TimeSpan.Zero;
            _backgroundWorkElapsed = TimeSpan.Zero;
            if (!isBluetoothAudioIdle)
            {
                _displayTurnedOffSinceActivity = false;
                _displayTurnedOffAtUtc = null;
                _displayTurnedOffByWakeGuard = false;
            }

            _unattendedWorkDuration = TimeSpan.Zero;
            _workBurstBridgeElapsed = TimeSpan.Zero;
            _postJobQuietConfirmElapsed = TimeSpan.Zero;
            _postJobCooldownActive = false;
            _postJobCooldownLogged = false;
            _ghostWakeFastSleepActive = false;
            _perCallerQuietElapsed.Clear();
            _perCallerCumulativeQuietElapsed.Clear();
            _perCallerIdleRenewals.Clear();
            _perCallerOwnerBusyElapsed.Clear();
            _previousNonAllowedSystemKeys.Clear();

            // Learned session patience wears off with use: ~3m per hour for sleep, ~2m per hour for display-off
            // (not on the tick that granted it: the time since the last tick was spent away, not in use)
            if (_sessionExtraPatienceMinutes > 0 && !learnedPatienceThisTick)
            {
                _sessionExtraPatienceMinutes = Math.Max(0.0, _sessionExtraPatienceMinutes - elapsedMin * (3.0 / 60.0));
            }
            if (_displayExtraPatienceMinutes > 0 && !learnedPatienceThisTick)
            {
                _displayExtraPatienceMinutes = Math.Max(0.0, _displayExtraPatienceMinutes - elapsedMin * (2.0 / 60.0));
            }

            var isKeyboardMouseVeto = string.Equals(tier1VetoReason, "recent keyboard or mouse input", StringComparison.Ordinal);
            var holdAwakeDuringActiveUse = !isKeyboardMouseVeto || hasShorterOsSleepTimeout;
            var btShouldTurnOffDisplays = isBluetoothAudioIdle
                && !isModernStandbyS0ix
                && !isHumanPresentOrEngaged
                && config.AllowDisplayOffDuringBackgroundWork
                && config.TurnOffDisplaysBeforeSleep
                && telemetry.DisplayPowerState != DisplayState.Off
                && !_displayTurnedOffSinceActivity
                && combinedInputIdle >= displayTarget;
            TimeSpan? btDisplayOffRemaining = !isModernStandbyS0ix && isBluetoothAudioIdle && config.AllowDisplayOffDuringBackgroundWork && config.TurnOffDisplaysBeforeSleep && !isHumanPresentOrEngaged
                ? (displayTarget > combinedInputIdle ? displayTarget - combinedInputIdle : TimeSpan.Zero)
                : (isModernStandbyS0ix ? null : displayTarget);

            if (nonAllowedSystemRequests.Count > 0)
            {
                var activeUseStates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var allMitigatedInActiveUse = true;
                foreach (var sr in nonAllowedSystemRequests)
                {
                    var key = GetCallerKey(sr);
                    var existingMit = FindMitigation(key, MitigationKind.SoftStuckRequest, MitigationKind.TemporaryRequestOverride, WakelockRequestScope.SystemSleep);
                    if (existingMit is { State: MitigationState.Active })
                    {
                        activeUseStates[key] = "Overridden (TTL) — ignored temporarily by Heuristic";
                    }
                    else
                    {
                        allMitigatedInActiveUse = false;
                        activeUseStates[key] = isKeyboardMouseVeto
                            ? "not judged while you're using the PC"
                            : $"not judged while something else keeps the PC awake ({tier1VetoReason})";
                    }
                }

                signalScores.Add(MakeExternalSystemSignalRow(
                    nonAllowedSystemRequests, config.StuckRequestThresholdMinutes,
                    isDownWeighted: allMitigatedInActiveUse,
                    isActive: telemetry.HasActiveExternalBlockingRequests, telemetry, config,
                    states: activeUseStates,
                    defaultState: isKeyboardMouseVeto
                        ? "not judged while you're using the PC"
                        : $"not judged while something else keeps the PC awake ({tier1VetoReason})",
                    isMitigatedOverride: allMitigatedInActiveUse,
                    isUnjudged: !allMitigatedInActiveUse));
            }

            var activeContextLabel = ClassifyActiveContext(tier1VetoReason, telemetry.IsSessionLocked, anyNonExtWork, isOsMaintenanceDampened);
            var activeDecisionReason = BuildActiveUseDecisionReason(
                tier1VetoReason, activeActivities, remoteLabel, game, telemetry, btDisplayOffRemaining);
            return new HeuristicEvaluationResult(
                Phase: HeuristicPhase.ActiveUse,
                ShouldHoldSystemAwake: holdAwakeDuringActiveUse,
                ShouldTurnOffDisplays: btShouldTurnOffDisplays,
                ShouldTriggerSleepWarning: false,
                CompositeWorkScore: compositeScore,
                HoldThreshold: profile.HoldThreshold,
                ReleaseThreshold: profile.ReleaseThreshold,
                QuietElapsed: TimeSpan.Zero,
                QuietTarget: quietTarget,
                DisplayOffRemaining: btDisplayOffRemaining,
                SleepRemaining: quietTarget,
                IsWarmingUp: isWarmingUp,
                BaselineMaturityPercent: baselineMaturityPercent,
                PlainEnglishSummary: $"Active use detected — {tier1VetoReason}.",
                HoldOrQuietReason: tier1VetoReason,
                StuckExternalRequestNote: stuckDisplayNote,
                AllowedExternalRequestNote: allowedNote,
                Signals: signalScores,
                AdaptationEvents: adaptationEvents,
                ActiveMitigations: GetOrderedActiveMitigations(),
                RecentGhostWakes: GetRecentGhostWakes(config, nowUtc),
                PostWakeObservationNote: _lastPostWakeOutcomeNote,
                MitigationEvents: mitigationEvents,
                IsUnattendedGameFallbackActive: false,
                GameStatusNote: gameStatusNote,
                RdpStatusNote: rdpStatusNote,
                PowerPlanConflictNote: powerPlanConflictNote,
                SessionExtraPatienceMinutes: _sessionExtraPatienceMinutes,
                TopWorkProcessHint: topWorkProcessHint,
                IsGhostWakeFastSleepActive: false,
                IsLowBatterySafetyOverrideActive: lowBatteryOverride,
                RoutineWindowNote: routineWindowNote,
                IsPostJobCooldownActive: false,
                IsOsMaintenanceDampened: isOsMaintenanceDampened,
                ActivityContextLabel: activeContextLabel,
                IsLearningQuietBaselineNow: isLearningQuietNow,
                MediaTimelineHintRemaining: mediaTimelineHintRemaining,
                ActiveActivities: activeActivities,
                DepartureTransition: departureTransition,
                DecisionReason: activeDecisionReason,
                Narrative: BuildPlainEnglishNarrative(
                    HeuristicPhase.ActiveUse, config, telemetry, nowUtc,
                    vetoReason: tier1VetoReason, signalScores: signalScores, isUnattendedGameFallback: false,
                    isPostJobCooldownActive: false, isGhostWakeFastSleepActive: false,
                    isLowBatteryOverride: lowBatteryOverride, isOsMaintenanceDampened: isOsMaintenanceDampened,
                    routineWindowNote: routineWindowNote, topWorkProcessHint: topWorkProcessHint, safeIoHoldReason: null,
                    busyOwnerCallers: [], pendingWakelock: null, overrideReason: null),
                WaitReceipt: BuildWaitTimeReceipt(
                    config, quietTarget, displayTarget, isModernStandbyS0ix, lowBatteryOverride,
                    isGhostWakeFastSleepActive: false, isPostJobCooldownActive: false, telemetry.IsSessionLocked,
                    baseQuietMinutes, _sessionExtraPatienceMinutes, effectiveAppPatience, _departureApp,
                    pendingWakelock: null, activeHoldLabel: null));
        }

        // ---- User is away (no Tier-1 veto). Track SYSTEM / EXECUTION / AWAYMODE requests & repeated idle renewals ----
        var hasNonAllowedSysReq = nonAllowedSystemRequests.Count > 0;
        var sysCutoff = TimeSpan.FromMinutes(Math.Clamp(config.StuckRequestThresholdMinutes, 5, 240));
        var activeCutoffMinutes = sysCutoff.TotalMinutes;
        var anySilentAudioHolding = false;
        string? stuckNote = stuckDisplayNote;
        var anyNonMitigatedSysReq = false;
        // busy: the request's owner (or, unmeasurable, the machine) is working -> hold awake as background work.
        // pending: the request is idle but not yet judged stuck -> block sleep, but let the quiet window run.
        var busyRequestHold = false;
        var pendingSysCallers = new List<string>();
        var pendingSysRemaining = TimeSpan.Zero;
        var busyOwnerCallers = new List<string>();
        double maxQuietMinutes = 0;
        // What's happening to each wakelock right now, for the Signal Health row
        var requestStates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var currentSysKeys = new HashSet<string>(nonAllowedSystemRequests.Select(GetCallerKey), StringComparer.OrdinalIgnoreCase);

        // Feed gated rolling baseline once combined user input (KB/mouse/controller) has been idle > 5 min using smoothed values
        // so one noisy signal spike never freezes baseline learning or pruning for other signals.
        if (combinedInputIdle >= TimeSpan.FromMinutes(5))
        {
            FeedQuietBaselineAndPruning(
                config, telemetry, profile, isUnattendedGameFallback, isMultiPrimaryWork,
                cpuSmoothed, gpuSmoothed, netDownSmoothed, netUpSmoothed, diskSmoothed,
                elapsedMin, nowUtc, adaptationEvents, powerCtx, displayCtx,
                gpuBaselineFrozen, diskBaselineFrozen);
        }

        if (hasNonAllowedSysReq)
        {
            var anyMitigatedOverrideApplied = false;
            var maxSystemWakelockScore = 0.0;
            foreach (var sr in nonAllowedSystemRequests)
            {
                var key = GetCallerKey(sr);
                SeedLegacyWakelockHistory(sr, key, WakelockRequestScope.SystemSleep, nowUtc);

                // Evaluate active non-probing mitigations FIRST so drivers or noisy ~1% CPU owners never bypass their own TTL override.
                var existingMitigation = FindMitigation(key, MitigationKind.SoftStuckRequest, MitigationKind.TemporaryRequestOverride, WakelockRequestScope.SystemSleep);
                if (existingMitigation is { State: MitigationState.Active })
                {
                    anyMitigatedOverrideApplied = true;
                    if (_mitigatedSystemCallersThisAbsence.TryGetValue(key, out var mitEntry)
                        && !mitEntry.CleanGraded
                        && nowUtc - mitEntry.MitigatedAtUtc >= TimeSpan.FromMinutes(15))
                    {
                        _tracker.RecordWakelockSilentOverrideClean(mitEntry.Req, key, WakelockRequestScope.SystemSleep, nowUtc);
                        _mitigatedSystemCallersThisAbsence[key] = (mitEntry.Req, mitEntry.MitigatedAtUtc, true);
                    }
                    requestStates[key] = existingMitigation.ProbeDeferredOvernight
                        ? "Overridden (TTL) — probe deferred until you return"
                        : "Overridden (TTL): ignored temporarily so it doesn't keep the PC awake";
                    continue;
                }

                var isNewAppearanceInIdle = !_previousNonAllowedSystemKeys.Contains(key);
                var isAudioDriver = IsAudioDriverRequest(sr);
                var isConfirmedSilentAudio = wakelockAudioApps.Count == 0
                    && (!activeCaptureAllowed || (telemetry.ActiveMicCaptureApps?.Count ?? 0) == 0)
                    && (ignoreAudioPeak || SanitizeAudioPeak(telemetry.MaxAudioPeakLevel) < 0.01)
                    && isAudioDriver;

                var corrob = ClassifyWakelockCorroboration(
                    sr, WakelockRequestScope.SystemSleep, telemetry, wakelockAudioApps,
                    networkDownScore, networkUpScore, diskScore, safeIo, anyNonExtWork, gsmtcPlaying, gsmtc,
                    ignoreAudioPeak, activeCaptureAllowed);

                // Active WASAPI audio hands off to media session model (neither rewarding nor penalizing silent p_trust).
                if (corrob == WakelockCorroboration.ActiveAudioMedia)
                {
                    if (_perCallerQuietElapsed.TryGetValue(key, out var prevAudioQ) && prevAudioQ >= TimeSpan.FromSeconds(15))
                    {
                        _tracker.RecordWakelockWorkResumedAfterSilentGap(sr, key, WakelockRequestScope.SystemSleep, prevAudioQ.TotalMinutes, nowUtc);
                    }
                    _perCallerQuietElapsed[key] = TimeSpan.Zero;
                    requestStates[key] = "audio or capture is active (tracked by media model)";
                    anyNonMitigatedSysReq = true;
                    maxSystemWakelockScore = Math.Max(maxSystemWakelockScore, 0.50);
                    continue;
                }

                // Active corroborated compute / I/O holds awake without double-counting into silent p_trust.
                if (corrob == WakelockCorroboration.ActiveComputeOrIo)
                {
                    var busyFor = (_perCallerOwnerBusyElapsed.TryGetValue(key, out var b) ? b : TimeSpan.Zero)
                                  + TimeSpan.FromSeconds(elapsedSec);
                    _perCallerOwnerBusyElapsed[key] = busyFor;
                    if (busyFor < OwnerBusyMaxHold)
                    {
                        if (_perCallerQuietElapsed.TryGetValue(key, out var prevWorkQ) && prevWorkQ >= TimeSpan.FromSeconds(15))
                        {
                            _tracker.RecordWakelockWorkResumedAfterSilentGap(sr, key, WakelockRequestScope.SystemSleep, prevWorkQ.TotalMinutes, nowUtc);
                        }
                        _perCallerQuietElapsed[key] = TimeSpan.Zero;
                        requestStates[key] = telemetry.RequestOwnerActivity is { } actMap && actMap.TryGetValue(key, out var own)
                            ? $"working ({own.CpuPercent:0.#}% CPU, {own.IoKBps:0} KB/s disk and network of its own), so it keeps the PC awake (for up to {OwnerBusyMaxHold.TotalHours:0}h while you're away)"
                            : "corroborated by active subsystem load, so it keeps the PC awake";
                        anyNonMitigatedSysReq = true;
                        busyRequestHold = true;
                        busyOwnerCallers.Add(sr.CallerName);
                        maxSystemWakelockScore = 1.0;
                        continue;
                    }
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

                if (existingMitigation is { State: MitigationState.Probing })
                {
                    requestStates[key] = "judged stuck before; its temporary fix has ended and it's being watched to see whether it's still stuck";
                    anyNonMitigatedSysReq = true;
                    pendingSysCallers.Add(sr.CallerName);
                    maxSystemWakelockScore = Math.Max(maxSystemWakelockScore, 0.50);
                    if (existingMitigation.ProbeEndsUtc is { } probeEnd && probeEnd > nowUtc && probeEnd - nowUtc > pendingSysRemaining)
                    {
                        pendingSysRemaining = probeEnd - nowUtc;
                    }
                }
                else
                {
                    var heldSilent = _silentAudioHeldElapsed.TryGetValue(key, out var hs) ? hs : TimeSpan.Zero;
                    var baseHorizon = isConfirmedSilentAudio ? SilentAudioCutoff.TotalMinutes : sysCutoff.TotalMinutes;
                    var priorHorizon = _tracker.GetAppCare(key) switch
                    {
                        AppCareVerdict.Protected => Math.Min(baseHorizon * 2.0, 240.0),
                        AppCareVerdict.Background => Math.Max(10.0, baseHorizon * 0.5),
                        _ => baseHorizon
                    };
                    var preAwaySilentMin = isConfirmedSilentAudio
                        ? Math.Max(0.0, Math.Min(SilentAudioCutoff.TotalMinutes - SilentAudioMinAwayQuiet.TotalMinutes, (heldSilent - quiet).TotalMinutes))
                        : 0.0;
                    var effectiveSilentMin = (renewals >= 3 && cumQuiet > quiet ? cumQuiet.TotalMinutes : quiet.TotalMinutes) + preAwaySilentMin;

                    var wlEval = _tracker.EvaluateWakelockScore(
                        sr, key, WakelockRequestScope.SystemSleep,
                        effectiveSilentMin, priorHorizon, renewals, cumQuiet.TotalMinutes, nowUtc);
                    var shouldMitigate = config.DownWeightStuckNonAllowedRequests
                        && wlEval.Score < HeuristicBaselineTracker.WakelockHoldScoreThreshold;

                    if (shouldMitigate)
                    {
                        var osFlags = sr.RequestFlags & (PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode);
                        var trackSys = _tracker.DescribeWakelockTrackRecordPlain(sr.CallerType, key, WakelockRequestScope.SystemSleep, nowUtc);
                        var reasonLabel = isConfirmedSilentAudio
                            ? $"silent audio stream with nothing playing ({Math.Max(1, (int)Math.Round((heldSilent > quiet ? heldSilent : quiet).TotalMinutes))}m total)"
                            : renewals >= 3 && cumQuiet >= TimeSpan.FromMinutes(15)
                                ? $"repeatedly renewed hold {renewals}× across {cumQuiet.TotalMinutes:F0}m of quiet idle"
                                : $"idle power hold with no activity ({trackSys})";
                        EnsureStuckRequestMitigation(
                            sr, WakelockRequestScope.SystemSleep, osFlags, quiet, reasonLabel, config, nowUtc, adaptationEvents, mitigationEvents);
                        _mitigatedSystemCallersThisAbsence.TryAdd(key, (sr, nowUtc, false));
                        anyMitigatedOverrideApplied = true;
                        requestStates[key] = osFlags == PowerRequestTypeFlags.None
                            ? $"Soft-ignored ({reasonLabel}): EXECUTION-only hold decayed without OS override"
                            : $"Overridden (TTL) just now ({reasonLabel}): ignored temporarily so it doesn't keep the PC awake";
                    }
                    else
                    {
                        anyNonMitigatedSysReq = true;
                        pendingSysCallers.Add(sr.CallerName);
                        var effScore = config.DownWeightStuckNonAllowedRequests ? wlEval.Score : 1.0;
                        maxSystemWakelockScore = Math.Max(maxSystemWakelockScore, effScore);
                        var horizonDisplay = Math.Max(1.0, wlEval.EffectiveHorizonMinutes);
                        var trackSys = _tracker.DescribeWakelockTrackRecordPlain(sr.CallerType, key, WakelockRequestScope.SystemSleep, nowUtc);
                        requestStates[key] = !config.DownWeightStuckNonAllowedRequests
                            ? $"idle for {quiet.TotalMinutes:F0} min; stuck wakelocks aren't being judged (off in settings), so it keeps the PC awake for as long as it's held"
                            : $"idle for {quiet.TotalMinutes:F0} of {horizonDisplay:F0} min ({trackSys}): sleep waits until released or ignored"
                              + (isConfirmedSilentAudio ? " (a silent audio stream gets a shorter limit)" : "");
                        if (!config.DownWeightStuckNonAllowedRequests)
                        {
                            pendingSysRemaining = TimeSpan.MaxValue;
                        }
                        else
                        {
                            var rem = TimeSpan.FromMinutes(wlEval.EstimatedRemainingMinutesToThreshold);
                            if (rem > pendingSysRemaining)
                            {
                                pendingSysRemaining = rem;
                            }
                        }
                        activeCutoffMinutes = Math.Min(activeCutoffMinutes, horizonDisplay);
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
                    : $"Waiting on wakelock ({callersPreview}): idle for {maxQuietMinutes:F1}m / {activeCutoffMinutes:F0}m {cutoffLabel}; sleep waits until it's released or judged stuck.";
            }
            else
            {
                stuckNote = $"Chronically stuck request down-weighted ({callersPreview}): mitigated with zero CPU, GPU, Disk, Network, or Audio activity. Add to Allowed in Blockers & Overrides if intentional.";
            }

            signalScores.Add(MakeExternalSystemSignalRow(
                nonAllowedSystemRequests,
                (int)Math.Round(activeCutoffMinutes),
                isDownWeighted: !anyNonMitigatedSysReq,
                isActive: true,
                telemetry,
                config,
                requestStates,
                defaultState: "keeping the PC awake",
                isMitigatedOverride: !anyNonMitigatedSysReq && anyMitigatedOverrideApplied,
                continuousScore: anyNonMitigatedSysReq ? maxSystemWakelockScore : 0.0));
        }
        else
        {
            _perCallerQuietElapsed.Clear();
        }

        _previousNonAllowedSystemKeys = currentSysKeys;

        // (quiet baseline feeding handled directly via FeedQuietBaselineAndPruning above)

        // Hysteresis state update (low-battery override bypasses soft BackgroundWork holds). Only a request whose
        // owner is working counts as background work; an idle one waiting to be judged blocks sleep from the quiet path.
        var extHoldActive = busyRequestHold && !lowBatteryOverride;
        var pendingWakelock = BuildPendingWakelock(
            lowBatteryOverride ? [] : pendingSysCallers,
            pendingSysRemaining,
            lowBatteryOverride ? [] : pendingDisplayCallers.Select(r => r.CallerName).ToList(),
            pendingDisplayRemaining);
        var shouldEnterOrKeepWork = !lowBatteryOverride && (_phase == HeuristicPhase.BackgroundWork
            ? ((maxPrimaryContrib > 0.0 && compositeScore > profile.ReleaseThreshold) || extHoldActive || safeIoHoldActive)
            : (compositeScore >= profile.HoldThreshold || extHoldActive || safeIoHoldActive));

        if (shouldEnterOrKeepWork)
        {
            if (!extHoldActive && !safeIoHoldActive && _phase is HeuristicPhase.QuietObservation or HeuristicPhase.DisplayDimmed)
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
                        topWorkProcessHint, lowBatteryOverride,
                        routineWindowNote, _postJobCooldownActive, isOsMaintenanceDampened,
                        telemetry.IsSessionLocked, telemetry.DisplayPowerState, isLearningQuietNow,
                        pendingWakelock, mediaTimelineHintRemaining,
                        isHumanPresentOrEngaged, activeActivities, departureTransition, isModernStandbyS0ix,
                        multitaskPolicy, telemetry.BatteryPercent, telemetry, baseQuietMinutes, effectiveAppPatience, _departureApp);
                }
            }

            _transientBlipElapsed = TimeSpan.Zero;
            _workBurstBridgeElapsed = TimeSpan.Zero;
            _postJobQuietConfirmElapsed = TimeSpan.Zero;
            _backgroundWorkElapsed += TimeSpan.FromSeconds(elapsedSec);
            var hasAnyNamedDriverProc = !string.IsNullOrWhiteSpace(telemetry.TopCpuProcessName)
                || !string.IsNullOrWhiteSpace(telemetry.TopGpuProcessName)
                || !string.IsNullOrWhiteSpace(telemetry.TopNetworkProcessName)
                || !string.IsNullOrWhiteSpace(telemetry.TopDiskProcessName);
            var hasUnnamedBatchWork = !hasAnyNamedDriverProc
                && (diskScore.ActivityScore > 0 || netMaxContribution > 0 || cpuScore.ActivityScore >= 0.45);
            var hasBatchWorkForPostJobSnap = !isOsMaintenanceDampened
                && (rawGpuComputeEncode >= GpuComputeEncodeMinWorkPercent
                    || busyOwnerCallers.Count > 0
                    || hasUnnamedBatchWork
                    || (topWorkProcessHint is not null
                        && !_tracker.IsAlwaysResidentDaemon(topWorkProcessHint, nowUtc)
                        && (!VideoPlayerOrBrowserProcesses.Contains(HeuristicBaselineTracker.AppKey(topWorkProcessHint))
                            || diskScore.ActivityScore >= 0.45
                            || netMaxContribution >= profile.HoldThreshold)
                        && (diskScore.ActivityScore > 0 || netMaxContribution > 0 || cpuScore.ActivityScore >= 0.45)));
            if (hasBatchWorkForPostJobSnap)
            {
                _unattendedWorkDuration += TimeSpan.FromSeconds(elapsedSec);
                _lastUnattendedJobKind = telemetry.GpuVideoEncodePercent >= GpuComputeEncodeMinWorkPercent
                    ? "encode"
                    : telemetry.GpuComputePercent >= GpuComputeEncodeMinWorkPercent
                        ? "compute"
                        : !string.IsNullOrWhiteSpace(topWorkProcessHint)
                            ? topWorkProcessHint
                            : "work";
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
                    : s.SignalKey == HeuristicBaselineTracker.KeyGpu && !string.IsNullOrWhiteSpace(telemetry.TopGpuProcessName)
                        ? $"{s.DisplayName} ({s.CurrentReadingText} — {telemetry.TopGpuProcessName})"
                        : $"{s.DisplayName} ({s.CurrentReadingText})")
                .ToList();
            if (safeIoHoldActive && safeIoHoldReason is not null)
            {
                topDrivers.Insert(0, safeIoHoldReason);
            }
            var driverText = topDrivers.Count > 0 ? string.Join(", ", topDrivers.Take(3)) : "background activity";

            var bgContextLabel = isOsMaintenanceDampened
                ? "OS Maintenance (Dampened)"
                : safeIoHoldActive && installerHoldActive && safeIo is not { HasUncappedSafeIoHold: true }
                    ? "Installer / Update"
                    : safeIoHoldActive
                        ? "Safe I/O Hold"
                        : isUnattendedGameFallback
                            ? "Unattended Game Patching"
                            : telemetry.IsSessionLocked
                                ? "Locked (Background Work)"
                                : "Background Work";

            var bgShouldTurnOffDisplays = !isModernStandbyS0ix
                && !isHumanPresentOrEngaged
                && config.AllowDisplayOffDuringBackgroundWork
                && config.TurnOffDisplaysBeforeSleep
                && telemetry.DisplayPowerState != DisplayState.Off
                && !_displayTurnedOffSinceActivity
                && pendingDisplayCallers.Count == 0
                && combinedInputIdle >= displayTarget;
            TimeSpan? bgDisplayOffRemaining = !isModernStandbyS0ix
                && !isHumanPresentOrEngaged
                && config.AllowDisplayOffDuringBackgroundWork
                && config.TurnOffDisplaysBeforeSleep
                ? (displayTarget > combinedInputIdle ? displayTarget - combinedInputIdle : TimeSpan.Zero)
                : null;

            var bgDecisionReason = BuildHoldDecisionReason(
                activeActivities, telemetry, signalScores, safeIoHoldActive, safeIo, safeIoHoldReason,
                installerHoldActive, isOsMaintenanceDampened, busyOwnerCallers);

            return new HeuristicEvaluationResult(
                Phase: HeuristicPhase.BackgroundWork,
                ShouldHoldSystemAwake: true,
                ShouldTurnOffDisplays: bgShouldTurnOffDisplays,
                ShouldTriggerSleepWarning: false,
                CompositeWorkScore: compositeScore,
                HoldThreshold: profile.HoldThreshold,
                ReleaseThreshold: profile.ReleaseThreshold,
                QuietElapsed: _quietElapsed,
                QuietTarget: quietTarget,
                DisplayOffRemaining: bgDisplayOffRemaining,
                SleepRemaining: null,
                IsWarmingUp: isWarmingUp,
                BaselineMaturityPercent: baselineMaturityPercent,
                PlainEnglishSummary: $"Holding PC awake for unattended work — {driverText}.{(config.AllowDisplayOffDuringBackgroundWork ? " Monitors may still turn off." : string.Empty)}",
                HoldOrQuietReason: driverText,
                StuckExternalRequestNote: stuckNote,
                AllowedExternalRequestNote: allowedNote,
                Signals: signalScores,
                AdaptationEvents: adaptationEvents,
                ActiveMitigations: GetOrderedActiveMitigations(),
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
                IsPostJobCooldownActive: false,
                IsOsMaintenanceDampened: isOsMaintenanceDampened,
                ActivityContextLabel: bgContextLabel,
                IsLearningQuietBaselineNow: isLearningQuietNow,
                MediaTimelineHintRemaining: mediaTimelineHintRemaining,
                ActiveActivities: activeActivities,
                DepartureTransition: departureTransition,
                DecisionReason: bgDecisionReason,
                Narrative: BuildPlainEnglishNarrative(
                    HeuristicPhase.BackgroundWork, config, telemetry, nowUtc,
                    vetoReason: null, signalScores: signalScores, isUnattendedGameFallback: isUnattendedGameFallback,
                    isPostJobCooldownActive: false, isGhostWakeFastSleepActive: _ghostWakeFastSleepActive,
                    isLowBatteryOverride: lowBatteryOverride, isOsMaintenanceDampened: isOsMaintenanceDampened,
                    routineWindowNote: routineWindowNote, topWorkProcessHint: topWorkProcessHint,
                    safeIoHoldReason: safeIoHoldActive ? safeIoHoldReason : null,
                    busyOwnerCallers: busyOwnerCallers, pendingWakelock: null, overrideReason: null),
                WaitReceipt: BuildWaitTimeReceipt(
                    config, quietTarget, displayTarget, isModernStandbyS0ix, lowBatteryOverride,
                    _ghostWakeFastSleepActive, isPostJobCooldownActive: false, telemetry.IsSessionLocked,
                    baseQuietMinutes, _sessionExtraPatienceMinutes, effectiveAppPatience, _departureApp,
                    pendingWakelock: null, activeHoldLabel: driverText));
        }

        // 50s burst bridge during active unattended work so periodic pauses (multi-step compiles, API loops)
        // don't drop the BackgroundWork hold prematurely.
        var bridgeJustExpiredElapsed = TimeSpan.Zero;
        if (!lowBatteryOverride
            && _phase == HeuristicPhase.BackgroundWork
            && !isOsMaintenanceDampened
            && !installerHoldCapped
            && _backgroundWorkElapsed >= TimeSpan.FromSeconds(10))
        {
            _workBurstBridgeElapsed += TimeSpan.FromSeconds(elapsedSec);
            if (_workBurstBridgeElapsed < UnattendedBurstBridgeDuration)
            {
                var bridgeReason = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Hold: Burst bridge ({_workBurstBridgeElapsed.TotalSeconds:0}s/{UnattendedBurstBridgeDuration.TotalSeconds:0}s{(_lastUnattendedJobKind is { Length: > 0 } k ? $" after {k}" : string.Empty)})");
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
                    PlainEnglishSummary: $"Holding PC awake briefly between unattended work bursts ({_workBurstBridgeElapsed.TotalSeconds:0}s / {UnattendedBurstBridgeDuration.TotalSeconds:0}s).",
                    HoldOrQuietReason: "Bridging brief pause between unattended work bursts",
                    StuckExternalRequestNote: stuckNote,
                    AllowedExternalRequestNote: allowedNote,
                    Signals: signalScores,
                    AdaptationEvents: adaptationEvents,
                    ActiveMitigations: GetOrderedActiveMitigations(),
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
                    IsPostJobCooldownActive: false,
                    IsOsMaintenanceDampened: isOsMaintenanceDampened,
                    ActivityContextLabel: telemetry.IsSessionLocked ? "Locked (Background Work)" : "Background Work",
                    IsLearningQuietBaselineNow: isLearningQuietNow,
                    MediaTimelineHintRemaining: mediaTimelineHintRemaining,
                    ActiveActivities: activeActivities,
                    DepartureTransition: departureTransition,
                    DecisionReason: bridgeReason,
                    Narrative: BuildPlainEnglishNarrative(
                        HeuristicPhase.BackgroundWork, config, telemetry, nowUtc,
                        vetoReason: null, signalScores: signalScores, isUnattendedGameFallback: isUnattendedGameFallback,
                        isPostJobCooldownActive: false, isGhostWakeFastSleepActive: _ghostWakeFastSleepActive,
                        isLowBatteryOverride: lowBatteryOverride, isOsMaintenanceDampened: isOsMaintenanceDampened,
                        routineWindowNote: routineWindowNote, topWorkProcessHint: topWorkProcessHint, safeIoHoldReason: null,
                        busyOwnerCallers: busyOwnerCallers, pendingWakelock: null, overrideReason: null, isBurstBridge: true),
                    WaitReceipt: BuildWaitTimeReceipt(
                        config, quietTarget, displayTarget, isModernStandbyS0ix, lowBatteryOverride,
                        _ghostWakeFastSleepActive, isPostJobCooldownActive: false, telemetry.IsSessionLocked,
                        baseQuietMinutes, _sessionExtraPatienceMinutes, effectiveAppPatience, _departureApp,
                        pendingWakelock: null, activeHoldLabel: "Briefly bridging a pause between work bursts"));
            }

            bridgeJustExpiredElapsed = _workBurstBridgeElapsed;
            _workBurstBridgeElapsed = TimeSpan.Zero;
        }

        // Post-job snapping: once an unattended job that ran >= 5 min returns cleanly to the quiet floor
        // for 75s, snap to a short post-job sleep cooldown (2.5m AC / 2.0m Battery).
        if (_unattendedWorkDuration >= PostJobMinWorkDuration && !lowBatteryOverride)
        {
            if (compositeScore <= profile.ReleaseThreshold * 0.6)
            {
                _postJobQuietConfirmElapsed = bridgeJustExpiredElapsed > TimeSpan.Zero
                    ? bridgeJustExpiredElapsed
                    : _postJobQuietConfirmElapsed + TimeSpan.FromSeconds(elapsedSec);
                if (_postJobQuietConfirmElapsed >= PostJobQuietConfirmDuration)
                {
                    _postJobCooldownActive = true;
                    var postJobCap = TimeSpan.FromMinutes(onBattery ? PostJobSnapCooldownMinutesBattery : PostJobSnapCooldownMinutesAc);
                    if (postJobCap < quietTarget)
                    {
                        quietTarget = postJobCap;
                        var clampedDisplayCap = TimeSpan.FromMinutes(Math.Max(1.0, quietTarget.TotalMinutes - 1.0));
                        if (!(config.FollowWindowsTimers && osDisplayMinutes is null) && displayTarget > clampedDisplayCap)
                        {
                            displayTarget = clampedDisplayCap;
                        }
                    }
                    if (!_postJobCooldownLogged)
                    {
                        _postJobCooldownLogged = true;
                        adaptationEvents.Add($"Unattended job ({_unattendedWorkDuration.TotalMinutes:F0}m) finished cleanly — snapping to {quietTarget.TotalMinutes:0.#}m post-job sleep cooldown.");
                    }
                }
            }
            else
            {
                _postJobQuietConfirmElapsed = TimeSpan.Zero;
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
            topWorkProcessHint, lowBatteryOverride,
            routineWindowNote, _postJobCooldownActive, isOsMaintenanceDampened,
            telemetry.IsSessionLocked, telemetry.DisplayPowerState, isLearningQuietNow,
            pendingWakelock, mediaTimelineHintRemaining,
            isHumanPresentOrEngaged, activeActivities, departureTransition, isModernStandbyS0ix,
            multitaskPolicy, telemetry.BatteryPercent, telemetry, baseQuietMinutes, effectiveAppPatience, _departureApp);
    }

    private void AdvanceMitigationTtlAndProbes(
        HeuristicConfig config,
        IReadOnlyList<ExternalRequestInfo> currentRequests,
        SystemTelemetrySnapshot telemetry,
        bool anyNonExtWork,
        bool userPresent,
        TimeSpan combinedInputIdle,
        DateTimeOffset nowUtc,
        List<string> adaptationEvents,
        List<HeuristicMitigationEvent> mitigationEvents)
    {
        var probeWindow = TimeSpan.FromMinutes(Math.Clamp(config.MitigationProbeWindowMinutes, 2, 120));
        var ttl = TimeSpan.FromHours(Math.Clamp(config.MitigationTtlHours, 1, 168));
        var interactiveReturn = userPresent && combinedInputIdle < TimeSpan.FromMinutes(2);

        for (var i = _mitigationState.ActiveMitigations.Count - 1; i >= 0; i--)
        {
            var m = _mitigationState.ActiveMitigations[i];

            if (m.State == MitigationState.Active && interactiveReturn)
            {
                m.HadUserReturnSinceCreation = true;
                if (m.ProbeDeferredOvernight)
                {
                    m.ProbeDeferredOvernight = false;
                    m.State = MitigationState.Probing;
                    m.ProbeStartedUtc = nowUtc;
                    m.ProbeEndsUtc = nowUtc + probeWindow;
                    var returnMsg = $"User returned — starting deferred {probeWindow.TotalMinutes:F0}m probe and reverting temporary override for {m.TargetName}.";
                    adaptationEvents.Add(returnMsg);
                    mitigationEvents.Add(new HeuristicMitigationEvent(
                        HeuristicMitigationEventKind.ProbeStarted, m, null, returnMsg, m.EvidenceSummary));
                    continue;
                }
            }

            if (m.State == MitigationState.Active && nowUtc >= m.ExpiresUtc)
            {
                // Overnight Probe Deferral: never expire or probe a stuck-blocker override while the user remains
                // continuously absent overnight (combinedInputIdle >= 30m with no interactive return).
                if (m.Kind is MitigationKind.SoftStuckRequest or MitigationKind.TemporaryRequestOverride
                    && !userPresent
                    && combinedInputIdle >= TimeSpan.FromMinutes(30))
                {
                    if (!m.ProbeDeferredOvernight)
                    {
                        m.ProbeDeferredOvernight = true;
                        adaptationEvents.Add($"Deferred TTL probe for {m.TargetName} until interactive return (user absent {combinedInputIdle.TotalMinutes:F0}m).");
                    }
                    continue;
                }

                m.ProbeDeferredOvernight = false;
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
                    {
                        var matchesKey = string.Equals(GetCallerKey(r), m.CanonicalKey, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(r.CallerName, m.TargetName, StringComparison.OrdinalIgnoreCase);
                        if (!matchesKey) return false;
                        if (m.RequestScope is WakelockRequestScope reqScope)
                        {
                            var isSys = (r.RequestFlags & (PowerRequestTypeFlags.System | PowerRequestTypeFlags.Execution | PowerRequestTypeFlags.AwayMode)) != 0;
                            var isDisp = (r.RequestFlags & (PowerRequestTypeFlags.Display | PowerRequestTypeFlags.ActiveLockScreen)) != 0;
                            return reqScope == WakelockRequestScope.SystemSleep ? isSys : isDisp;
                        }
                        return true;
                    });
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
                        ttl = EscalatedTtl(config, m.RepeatCount);
                        m.ExpiresUtc = nowUtc + ttl;
                        m.EvidenceSummary = $"Still holding quietly during re-observation probe; renewed {ttl.TotalHours:F0}h mitigation (#{m.RepeatCount}).";
                        var msg = $"Probe confirmed {m.TargetName} still misbehaving; re-applied {ttl.TotalHours:F0}h finite mitigation.";
                        adaptationEvents.Add(msg);
                        mitigationEvents.Add(new HeuristicMitigationEvent(
                            HeuristicMitigationEventKind.ProbeReMitigated, m, null, msg, m.EvidenceSummary));
                        continue;
                    }
                }

                if (!m.ProbeEndsUtc.HasValue || nowUtc >= m.ProbeEndsUtc.Value)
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
        string? nonDisplayVeto,
        TimeSpan combinedInputIdle,
        bool anyNonExtWork,
        DateTimeOffset nowUtc,
        List<string> adaptationEvents,
        List<HeuristicMitigationEvent> mitigationEvents)
    {
        if (_postWakeObs is null)
        {
            return;
        }

        // The input that woke the PC (a bumped mouse, a cat on the keyboard) isn't proof anyone is there: only input
        // after the wake, or any other sign of use or work, makes the wake legitimate.
        var engaged = nonDisplayVeto is not null
                      && (!IsInputVeto(nonDisplayVeto)
                          || nowUtc - combinedInputIdle >= _postWakeObs.StartedUtc + WakeInputGrace);
        if (engaged || anyNonExtWork)
        {
            _lastPostWakeOutcomeNote = $"Last wake ({_postWakeObs.RawWakeSource}) was a normal wake (you or an active app woke the PC).";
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

        var isWakeTimer = WakeTimerSource.IsWakeTimer(obs.RawWakeSource);
        var isProtectedWakeDevice = !isWakeTimer
            && WakeDeviceProtectionGuard.IsProtectedWakeDevice(obs.RawWakeSource, obs.RawWakeDetails);

        var evidenceSummary = $"No user input, audio, fullscreen media, or work above quiet baseline during {config.GhostWakeObservationMinutes}m post-wake window.";
        if (isProtectedWakeDevice)
        {
            evidenceSummary = $"{evidenceSummary} {WakeDeviceProtectionGuard.ProtectedInputSkipNote}";
        }

        var incident = new GhostWakeIncident
        {
            WakeTimeUtc = obs.StartedUtc,
            CanonicalWakeSource = obs.CanonicalWakeSource,
            RawWakeSource = obs.RawWakeSource,
            EvidenceSummary = evidenceSummary
        };
        _mitigationState.GhostWakeIncidents.Add(incident);

        var windowDays = Math.Clamp(config.RepeatGhostWakeWindowDays, 1, 30);
        var burstHours = Math.Clamp(config.RepeatGhostWakeWindowHours <= 0 ? 24 : config.RepeatGhostWakeWindowHours, 1, 168);
        var historyCutoff = nowUtc.AddHours(-Math.Max(windowDays * 24, burstHours));
        _mitigationState.GhostWakeIncidents.RemoveAll(g => g.WakeTimeUtc < historyCutoff);

        var burstCutoff = nowUtc.AddHours(-burstHours);
        var threshold = Math.Clamp(config.RepeatGhostWakeThreshold, 2, 10);
        var count = _mitigationState.GhostWakeIncidents.Count(g =>
            g.WakeTimeUtc >= burstCutoff
            && g.WakeTimeUtc <= nowUtc
            && string.Equals(g.CanonicalWakeSource, obs.CanonicalWakeSource, StringComparison.OrdinalIgnoreCase));

        if (isProtectedWakeDevice)
        {
            _lastPostWakeOutcomeNote = $"Ghost wake recorded from '{obs.RawWakeSource}' ({count}/{threshold} in {burstHours}h). {WakeDeviceProtectionGuard.ProtectedInputSkipNote}";
            adaptationEvents.Add($"Ghost wake detected from {obs.RawWakeSource} ({count} in rolling {burstHours}h window); auto-disarm skipped to keep keyboard/mouse wake working.");
            mitigationEvents.Add(new HeuristicMitigationEvent(
                HeuristicMitigationEventKind.GhostWakeDetected, null, incident, _lastPostWakeOutcomeNote, incident.EvidenceSummary));
            return;
        }

        _lastPostWakeOutcomeNote = $"Ghost wake recorded from '{obs.RawWakeSource}' ({count}/{threshold} in {burstHours}h).";
        adaptationEvents.Add($"Ghost wake detected from {obs.RawWakeSource} ({count} in rolling {burstHours}h window).");
        mitigationEvents.Add(new HeuristicMitigationEvent(
            HeuristicMitigationEventKind.GhostWakeDetected, null, incident, _lastPostWakeOutcomeNote, incident.EvidenceSummary));

        if (IsKeyAlwaysAllowed(obs.CanonicalWakeSource) || IsKeyAlwaysAllowed(obs.RawWakeSource))
        {
            return;
        }

        var ttl = TimeSpan.FromHours(Math.Clamp(config.MitigationTtlHours, 1, 168));
        var existing = _mitigationState.ActiveMitigations.FirstOrDefault(m =>
            string.Equals(m.CanonicalKey, obs.CanonicalWakeSource, StringComparison.OrdinalIgnoreCase)
            && m.Kind.IsGhostWakeKind());
        var timerTask = WakeTimerSource.TryGetTaskPath(obs.RawWakeSource);
        if (existing is { State: MitigationState.Probing })
        {
            existing.State = MitigationState.Active;
            existing.RepeatCount += 1;
            existing.ProbeStartedUtc = null;
            existing.ProbeEndsUtc = null;
            ttl = EscalatedTtl(config, existing.RepeatCount);
            existing.ExpiresUtc = nowUtc + ttl;
            existing.EvidenceSummary = $"Ghost wake recurred during probe ({count}x in {burstHours}h).";
            var msg = $"Probe confirmed repeat ghost-waker '{obs.RawWakeSource}'; renewed {ttl.TotalHours:F0}h mitigation.";
            adaptationEvents.Add(msg);
            mitigationEvents.Add(new HeuristicMitigationEvent(HeuristicMitigationEventKind.ProbeReMitigated, existing, incident, msg, existing.EvidenceSummary));
            return;
        }

        if (count >= threshold)
        {
            var isEthernetLocked = !isWakeTimer
                && (WolLockGuard.IsEthernetAdapter(obs.RawWakeSource) || WolLockGuard.IsEthernetAdapter(obs.CanonicalWakeSource));
            // A wake timer can only be stopped per task, so an unnamed one stays a soft alert (fast re-sleep still applies)
            var wantSystemWakeDisable = config.EnableTemporarySystemMitigations && !isEthernetLocked
                && (!isWakeTimer || timerTask is not null);
            var systemKind = isWakeTimer ? MitigationKind.TemporaryWakeTimerDisable : MitigationKind.TemporaryWakeArmDisable;

            var record = existing ?? new TemporaryMitigationRecord
            {
                MitigationId = $"gw_{Guid.NewGuid():N}",
                TargetName = obs.RawWakeSource,
                CanonicalKey = obs.CanonicalWakeSource,
                RawTargetName = obs.RawWakeSource,
                CallerType = CallerType.Driver,
                CreatedUtc = nowUtc
            };
            record.Kind = wantSystemWakeDisable ? systemKind : MitigationKind.SoftGhostWakeAlert;
            record.State = MitigationState.Active;
            // Ghost wakes beyond the threshold escalate how long the waker stays disarmed
            ttl = EscalatedTtl(config, count - threshold + 1);
            record.ExpiresUtc = nowUtc + ttl;
            record.RepeatCount = count;
            record.PreviousSystemState = isWakeTimer ? "WakeToRun" : "WakeArmed";
            record.EvidenceSummary = $"{count} ghost wakes within {burstHours}h (no post-wake input/media/work).";
            if (isWakeTimer)
            {
                record.EvidenceSummary += timerTask is null
                    ? " Windows didn't say which task set the timer; WakeGuard re-sleeps quickly after these wakes. To stop them entirely, turn off 'Allow wake timers' in Power Settings."
                    : " If Windows protects this task, WakeGuard re-sleeps quickly after its wakes instead; turning off 'Allow wake timers' in Power Settings stops it entirely.";
            }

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
                    ? isWakeTimer
                        ? $"Requested temporary wake-timer disable (TTL {ttl.TotalHours:F0}h) for scheduled task '{timerTask}', a repeat ghost-waker."
                        : $"Requested temporary wake-arm disable (TTL {ttl.TotalHours:F0}h) for repeat ghost-waker '{obs.RawWakeSource}'."
                    : $"Escalated '{obs.RawWakeSource}' to Repeat Ghost-Waker alert ({count} ghost wakes in {burstHours}h).";
                adaptationEvents.Add(msg);
                mitigationEvents.Add(new HeuristicMitigationEvent(evKind, record, incident, msg, record.EvidenceSummary));
            }
        }
    }

    private TemporaryMitigationRecord? EnsureStuckRequestMitigation(
        ExternalRequestInfo req,
        WakelockRequestScope scope,
        PowerRequestTypeFlags osOverrideFlags,
        TimeSpan quiet,
        string reasonLabel,
        HeuristicConfig config,
        DateTimeOffset nowUtc,
        List<string> adaptationEvents,
        List<HeuristicMitigationEvent> mitigationEvents)
    {
        var key = GetCallerKey(req);
        var existing = FindMitigation(key, MitigationKind.SoftStuckRequest, MitigationKind.TemporaryRequestOverride, scope);
        if (existing is { State: MitigationState.Probing })
        {
            return null;
        }

        var ttl = EscalatedTtl(config, 1);
        // EXECUTION-only and ACTIVELOCKSCREEN-only never pass unsupported flags to powercfg /requestsoverride.
        var desiredKind = config.EnableTemporarySystemMitigations && osOverrideFlags != PowerRequestTypeFlags.None
            ? MitigationKind.TemporaryRequestOverride
            : MitigationKind.SoftStuckRequest;

        if (existing is null)
        {
            var rawName = OverrideManagementService.ResolveTargetRawName(req.CallerType, req.CallerName, req.RawCallerName);
            var rec = new TemporaryMitigationRecord
            {
                MitigationId = $"sr_{Guid.NewGuid():N}",
                Kind = desiredKind,
                State = MitigationState.Active,
                TargetName = req.CallerName,
                CanonicalKey = key,
                RawTargetName = rawName,
                CallerType = req.CallerType,
                MitigatedRequestFlags = desiredKind == MitigationKind.TemporaryRequestOverride
                    ? PowerRequestTypeHelper.FilterOverridable(osOverrideFlags)
                    : PowerRequestTypeFlags.None,
                RequestScope = scope,
                PreviousSystemState = "NoTempOverride",
                CreatedUtc = nowUtc,
                ExpiresUtc = nowUtc + ttl,
                RepeatCount = 1,
                EvidenceSummary = scope == WakelockRequestScope.DisplayOnly
                    ? $"Silent screen lock keeping monitors on with no activity ({Math.Max(1, (int)Math.Round(quiet.TotalMinutes))}m idle)."
                    : reasonLabel.StartsWith("silent audio", StringComparison.OrdinalIgnoreCase)
                        ? $"{char.ToUpperInvariant(reasonLabel[0])}{reasonLabel[1..].Replace("silent audio stream", "silent audio stream holding sleep", StringComparison.OrdinalIgnoreCase)}."
                        : $"Idle power lock holding sleep across {reasonLabel}."
            };
            _mitigationState.ActiveMitigations.Add(rec);

            var history = GetWakelockHistory(key);
            history.StuckVerdicts++;
            history.LastStuckUtc = nowUtc;
            _tracker.RecordWakelockStuckVerdict(req, key, scope, nowUtc);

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
        bool isLearningQuietBaselineNow,
        PendingWakelock? pendingWakelock = null,
        TimeSpan? mediaTimelineHintRemaining = null,
        bool isHumanPresentOrEngaged = false,
        ActivityFlags activeActivities = ActivityFlags.Normal,
        DepartureTransitionKind departureTransition = DepartureTransitionKind.MidTask,
        bool isModernStandbyS0ix = false,
        MultitaskActivityPolicy? multitaskPolicy = null,
        int? batteryPercent = null,
        SystemTelemetrySnapshot? telemetry = null,
        double baseQuietMinutes = 15.0,
        double appPatienceMinutes = 0.0,
        string? departureApp = null)
    {
        var effectiveQuiet = _quietElapsed;
        if (_delayUntilUtc.HasValue && nowUtc < _delayUntilUtc.Value)
        {
            var delayRem = _delayUntilUtc.Value - nowUtc;
            var capped = quietTarget - delayRem;
            if (capped < effectiveQuiet)
                effectiveQuiet = capped < TimeSpan.Zero ? TimeSpan.Zero : capped;
        }

        var quietRem = quietTarget > effectiveQuiet ? quietTarget - effectiveQuiet : TimeSpan.Zero;

        // A SystemSleep wakelock still being judged holds sleep back; DISPLAY/ACTIVELOCKSCREEN only holds displays on
        // and NEVER blocks system sleep.
        var sleepBlockedByWakelock = pendingWakelock is { HoldsSystemSleep: true };
        var sleepRem = sleepBlockedByWakelock && pendingWakelock!.SystemRemaining > quietRem
            ? pendingWakelock.SystemRemaining
            : quietRem;
        // A post-wake delay can outlast the quiet window; sleep still waits for it
        if (_delayUntilUtc.HasValue && _delayUntilUtc.Value - nowUtc > sleepRem)
            sleepRem = _delayUntilUtc.Value - nowUtc;
        TimeSpan? displayRem = config.TurnOffDisplaysBeforeSleep && !isHumanPresentOrEngaged && !isModernStandbyS0ix
            ? (displayTarget > effectiveQuiet ? displayTarget - effectiveQuiet : TimeSpan.Zero)
            : null;

        var shouldTurnOffDisplays = !isModernStandbyS0ix
            && !isHumanPresentOrEngaged
            && displayPowerState != DisplayState.Off
            && config.TurnOffDisplaysBeforeSleep
            && !_displayTurnedOffSinceActivity
            && !(pendingWakelock?.HoldsDisplay ?? false)
            && effectiveQuiet >= displayTarget
            && (quietRem > TimeSpan.Zero || sleepBlockedByWakelock);

        var shouldTriggerSleep = !sleepBlockedByWakelock
            && effectiveQuiet >= quietTarget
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

        var summary = pendingWakelock is not null && overrideReason is null
            ? $"{pendingWakelock.Note} Quiet for {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(effectiveQuiet)} / {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(quietTarget)}."
            : overrideReason is not null
            ? $"{overrideReason} ({KeepAwakeRuleEvaluator.FormatTimeSpanCompact(sleepRem)} until {config.SleepAction})."
            : isUnattendedGameFallback
                ? $"Unattended game menu fallback — {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(effectiveQuiet)} / {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(quietTarget)} until {config.SleepAction}."
                : _ghostWakeFastSleepActive
                    ? $"Fast re-sleep after ghost wake — {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(effectiveQuiet)} / {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(quietTarget)} until {config.SleepAction}."
                    : isWarmingUp
                        ? $"Quiet for {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(effectiveQuiet)} / {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(quietTarget)} until {config.SleepAction} (still learning this PC's quiet levels){prunedSuffix}."
                        : $"Quiet window: {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(effectiveQuiet)} / {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(quietTarget)} until {config.SleepAction}{prunedSuffix}{ghostSuffix}.";

        var quietContextLabel = pendingWakelock is not null
            ? "Waiting on Wakelock"
            : _ghostWakeFastSleepActive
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
            // DISPLAY-only locks hold displays on, never system sleep.
            ShouldHoldSystemAwake: (holdForShorterOsTimeout || sleepBlockedByWakelock) && !shouldTriggerSleep,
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
            HoldOrQuietReason: overrideReason ?? pendingWakelock?.Note ?? (isUnattendedGameFallback ? gameStatusNote! : _ghostWakeFastSleepActive ? "Fast re-sleep after confirmed ghost wake" : "All monitored signals are near this PC's quiet baseline"),
            StuckExternalRequestNote: stuckNote,
            AllowedExternalRequestNote: allowedNote,
            Signals: signalScores,
            AdaptationEvents: adaptationEvents,
            ActiveMitigations: GetOrderedActiveMitigations(),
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
            IsLearningQuietBaselineNow: isLearningQuietBaselineNow,
            MediaTimelineHintRemaining: mediaTimelineHintRemaining,
            ActiveActivities: activeActivities,
            DepartureTransition: departureTransition,
            DecisionReason: BuildQuietDecisionReason(
                config, shouldTriggerSleep, isPostJobCooldownActive, lowBatteryOverride, batteryPercent,
                pendingWakelock, overrideReason, displayRem, sleepRem, isModernStandbyS0ix,
                activeActivities, departureTransition, multitaskPolicy, quietTarget),
            Narrative: BuildPlainEnglishNarrative(
                _phase, config, telemetry, nowUtc,
                vetoReason: null, signalScores: signalScores, isUnattendedGameFallback: isUnattendedGameFallback,
                isPostJobCooldownActive: isPostJobCooldownActive, isGhostWakeFastSleepActive: _ghostWakeFastSleepActive,
                isLowBatteryOverride: lowBatteryOverride, isOsMaintenanceDampened: isOsMaintenanceDampened,
                routineWindowNote: routineWindowNote, topWorkProcessHint: topWorkProcessHint, safeIoHoldReason: null,
                busyOwnerCallers: [], pendingWakelock: pendingWakelock, overrideReason: overrideReason),
            WaitReceipt: BuildWaitTimeReceipt(
                config, quietTarget, displayTarget, isModernStandbyS0ix, lowBatteryOverride,
                _ghostWakeFastSleepActive, isPostJobCooldownActive, isSessionLocked,
                baseQuietMinutes, _sessionExtraPatienceMinutes, appPatienceMinutes, departureApp,
                pendingWakelock: pendingWakelock, activeHoldLabel: null, isOnBattery: telemetry?.IsOnBattery ?? false));
    }

    private static string ClassifyActiveContext(
        string tier1VetoReason,
        bool isSessionLocked,
        bool anyNonExtWork,
        bool isOsMaintenanceDampened)
    {
        if (tier1VetoReason.StartsWith("another Windows user session is active", StringComparison.Ordinal))
            return "Other User Session";
        if (tier1VetoReason.StartsWith("presentation mode active", StringComparison.Ordinal))
            return "Presentation Mode";
        if (tier1VetoReason.StartsWith("human presence sensor", StringComparison.Ordinal))
            return "Human Presence";
        if (tier1VetoReason.StartsWith("active game controller", StringComparison.Ordinal))
            return "Gaming (Controller)";
        if (tier1VetoReason.StartsWith("active game", StringComparison.Ordinal))
            return "Gaming";
        if (tier1VetoReason.StartsWith("active webcam", StringComparison.Ordinal)
            || tier1VetoReason.StartsWith("active microphone", StringComparison.Ordinal))
            return "Call / Camera";
        if (tier1VetoReason.StartsWith("audible Bluetooth audio playback", StringComparison.Ordinal))
            return "Audio (Bluetooth)";
        if (tier1VetoReason.StartsWith("audible audio", StringComparison.Ordinal)
            || tier1VetoReason.StartsWith("post-audio", StringComparison.Ordinal)
            || tier1VetoReason.StartsWith("fullscreen app or video", StringComparison.Ordinal)
            || tier1VetoReason.StartsWith("video playback", StringComparison.Ordinal))
            return "Media / Video";
        if (tier1VetoReason.StartsWith("active Remote Desktop", StringComparison.Ordinal)
            || tier1VetoReason.StartsWith("active remote streaming", StringComparison.Ordinal))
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
        string remoteLabel,
        GameDetectionSnapshot? game,
        bool isUnattendedGameFallback,
        int stuckDisplayThresholdMinutes,
        bool anyNonExtWork,
        double elapsedSec,
        DateTimeOffset nowUtc,
        bool mediaLeftPlaying = false,
        bool streamLeftUntouched = false,
        string? leftStreamClient = null,
        Func<string?, bool>? isPausedGsmtcApp = null,
        MediaTransportSnapshot? gsmtc = null)
    {
        var inputIdle = t.KeyboardIdle < t.MouseIdle ? t.KeyboardIdle : t.MouseIdle;
        if (inputIdle < TimeSpan.FromSeconds(15))
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentCaptureQuietElapsed = TimeSpan.Zero;
            return "recent keyboard or mouse input";
        }

        if (t.HasConnectedController && t.ControllerIdle < TimeSpan.FromSeconds(20))
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentCaptureQuietElapsed = TimeSpan.Zero;
            return "active game controller input";
        }

        // Multi-user session guard: never sleep a shared PC while another logged-in Windows user account is active
        var hasOtherUser = t.HasOtherActiveUserSession || (t.RemoteSession?.HasOtherActiveUserSession ?? false);
        if (hasOtherUser)
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentCaptureQuietElapsed = TimeSpan.Zero;
            var otherUser = !string.IsNullOrWhiteSpace(t.OtherActiveUserSessionName)
                ? t.OtherActiveUserSessionName
                : t.RemoteSession?.OtherActiveUserSessionName;
            return string.IsNullOrWhiteSpace(otherUser)
                ? "another Windows user session is active"
                : $"another Windows user session is active ({otherUser})";
        }

        // Presentation mode (QUNS_PRESENTATION_MODE) is a hard display-and-sleep veto while unlocked
        if (!t.IsSessionLocked
            && string.Equals(t.UserNotificationStateText, "PresentationMode", StringComparison.Ordinal))
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentCaptureQuietElapsed = TimeSpan.Zero;
            return $"presentation mode active ({t.FullscreenAppName ?? "Windows Presentation Mode"}, presenting)";
        }

        // Opportunistic HumanPresenceSensor (Present/Engaged) vetoes display-off & sleep for hands-free reading
        if (!t.IsSessionLocked && t.HumanPresence is { IsPresentOrEngaged: true } hpd)
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentCaptureQuietElapsed = TimeSpan.Zero;
            return hpd.State == HumanPresenceState.Engaged
                ? "human presence sensor detected user engaged"
                : "human presence sensor detected user present";
        }

        if (rdpWithinHold)
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentCaptureQuietElapsed = TimeSpan.Zero;
            return $"active {remoteLabel}";
        }

        if (game is not null && !isUnattendedGameFallback)
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentCaptureQuietElapsed = TimeSpan.Zero;
            var layerText = FormatGameDetail(game);
            return game.IsInAltTabGrace && !layerText.Contains("Alt-Tab grace", StringComparison.OrdinalIgnoreCase)
                ? $"active game in Alt-Tab grace ({game.ProcessName})"
                : $"active game ({game.ProcessName}, {layerText})";
        }

        var gsmtcPaused = gsmtc is { IsPaused: true };
        IReadOnlyList<string> audibleApps = mediaLeftPlaying
            ? []
            : FilterStandaloneAudiodg(t.ActiveAudioPlaybackApps, t.MaxAudioPeakLevel)
                .Where(a => (!isUnattendedGameFallback || !MatchesGameProcess(a, game?.ProcessName))
                            && (leftStreamClient is null || !StreamingClients.IsSame(a, leftStreamClient))
                            && !(isPausedGsmtcApp?.Invoke(a) ?? false))
                .ToList();
        if (audibleApps.Count > 0)
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentCaptureQuietElapsed = TimeSpan.Zero;
            _lastAudioStoppedUtc = nowUtc;
            _lastAudioLabel = string.Join(", ", audibleApps.Take(2));
            _lastAudioWasGameOnly = game is not null && audibleApps.All(a => MatchesGameProcess(a, game.ProcessName));
            var isBluetoothAudioOnly = t.IsBluetoothAudioOutputActive
                && !t.IsFullscreenAppActive
                && t.GpuVideoDecodePercent < 12.0
                && !(gsmtc is { IsPlaying: true, MediaType: MediaTransportType.Video })
                && (t.ActiveMicCaptureApps?.Count ?? 0) == 0
                && (t.ActiveWebcamApps?.Count ?? 0) == 0;
            return isBluetoothAudioOnly
                ? $"audible Bluetooth audio playback ({_lastAudioLabel})"
                : $"audible audio playback ({_lastAudioLabel})";
        }

        if (_lastAudioStoppedUtc.HasValue
            && nowUtc >= _lastAudioStoppedUtc.Value
            && nowUtc - _lastAudioStoppedUtc.Value < TimeSpan.FromSeconds(15)
            && !mediaLeftPlaying
            && (!isUnattendedGameFallback || !_lastAudioWasGameOnly)
            && (!gsmtcPaused || !MatchesGsmtcApp(_lastAudioLabel, gsmtc!.SourceAppId)))
        {
            _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
            _silentCaptureQuietElapsed = TimeSpan.Zero;
            return $"post-audio grace window ({_lastAudioLabel})";
        }

        // Microphone / webcam: a real call carries audio (handled above) or network traffic (system work), so it holds
        // for as long as it lasts. A capture device left open with neither (a virtual camera, a voice-effects app, an
        // always-listening mic) stops counting after SilentCaptureCutoff instead of holding the PC awake forever.
        var micApps = t.ActiveMicCaptureApps ?? [];
        var camApps = t.ActiveWebcamApps ?? [];
        if (micApps.Count > 0 || camApps.Count > 0)
        {
            var captureReason = camApps.Count > 0
                ? $"active webcam / video call ({string.Join(", ", camApps.Take(2))})"
                : $"active microphone / voice call ({string.Join(", ", micApps.Take(2))})";
            if (anyNonExtWork)
            {
                _silentCaptureQuietElapsed = TimeSpan.Zero;
                _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
                return captureReason;
            }

            _silentCaptureQuietElapsed += TimeSpan.FromSeconds(elapsedSec);
            if (_silentCaptureQuietElapsed < SilentCaptureCutoff)
            {
                _nonGameFullscreenQuietElapsed = TimeSpan.Zero;
                return captureReason;
            }
        }
        else
        {
            _silentCaptureQuietElapsed = TimeSpan.Zero;
        }

        // Nobody can be watching a locked or dark screen, or one left behind when the stream it was watched through ended
        var allowVisualVetoes = !t.IsSessionLocked && t.DisplayPowerState != DisplayState.Off && !streamLeftUntouched;
        var fullscreenIsOnlyGame = isUnattendedGameFallback
            && (string.IsNullOrWhiteSpace(t.FullscreenAppName) || MatchesGameProcess(t.FullscreenAppName, game?.ProcessName));
        // A streaming client left streaming is a screen nobody is watching
        var screenIsLeftStreamClient = leftStreamClient is not null && StreamingClients.IsOnScreen(t, leftStreamClient);
        var pausedFsApp = isPausedGsmtcApp?.Invoke(t.FullscreenAppName) ?? false;
        var pausedFgApp = isPausedGsmtcApp?.Invoke(t.ForegroundAppName) ?? false;
        var hasGsmtcVideoPlaying = allowVisualVetoes
            && !mediaLeftPlaying
            && !screenIsLeftStreamClient
            && gsmtc is { IsPlaying: true, MediaType: MediaTransportType.Video };
        var hasFullscreenVisual = allowVisualVetoes
            && t.IsFullscreenAppActive
            && !fullscreenIsOnlyGame
            && !mediaLeftPlaying
            && !screenIsLeftStreamClient
            && !pausedFsApp;
        var isForegroundVideoApp = IsVideoCapableApp(t.ForegroundAppName);
        var hasWindowedVideoDecode = allowVisualVetoes
            && !mediaLeftPlaying
            && !screenIsLeftStreamClient
            && !hasFullscreenVisual
            && !pausedFgApp
            && ((t.GpuVideoDecodePercent >= 12.0 && isForegroundVideoApp) || hasGsmtcVideoPlaying);

        if (hasFullscreenVisual || hasWindowedVideoDecode)
        {
            var visualReason = hasFullscreenVisual
                ? $"fullscreen app or video ({t.FullscreenAppName ?? t.UserNotificationStateText})"
                : t.GpuVideoDecodePercent >= 12.0 && isForegroundVideoApp
                    ? $"video playback (GPU decode, {t.ForegroundAppName})"
                    : $"video playback (media session, {gsmtc?.SourceAppId ?? t.ForegroundAppName ?? "player"})";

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

    private static string? BuildSafeIoHoldReason(SafeIoHoldSnapshot? safeIo, bool installerHoldActive, TimeSpan installerElapsed)
    {
        if (safeIo is null)
        {
            return null;
        }

        var parts = new List<string>(5);
        if (safeIo.HasRemovableDriveWrite)
        {
            parts.Add($"writing to removable drive ({safeIo.RemovableDriveLabel ?? "USB"})");
        }
        if (safeIo.HasInboundSmbOrMediaServerSession)
        {
            parts.Add($"inbound SMB / media server session ({safeIo.InboundSessionLabel ?? "network client"})");
        }
        if (safeIo.HasActivePrintSpoolerJobs)
        {
            parts.Add(safeIo.PrintSpoolerJobCount > 1
                ? $"active print spooler jobs ({safeIo.PrintSpoolerJobCount})"
                : "active print spooler job");
        }
        if (safeIo.HasActiveExplorerFileCopy)
        {
            parts.Add("Explorer file copy in progress");
        }
        if (installerHoldActive)
        {
            parts.Add($"installer / Windows update active ({safeIo.ActiveInstallerProcessName ?? "updater"}, {(int)installerElapsed.TotalMinutes}m / {(int)InstallerHoldMaxCap.TotalMinutes}m cap)");
        }
        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }

    internal static bool MatchesGsmtcApp(string? processOrApp, string? sourceAppId)
    {
        if (string.IsNullOrWhiteSpace(processOrApp) || string.IsNullOrWhiteSpace(sourceAppId))
        {
            return false;
        }

        var app = HeuristicBaselineTracker.AppKey(processOrApp);
        var src = sourceAppId.Trim();
        if (app.Length == 0 || src.Length == 0)
        {
            return false;
        }

        // Direct match (e.g. "chrome" vs "chrome.exe" or "MSEdge" vs "msedge")
        var srcKey = HeuristicBaselineTracker.AppKey(src);
        if (string.Equals(app, srcKey, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // AUMID format: "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify" or "308046B0AF4A39CB!..."
        var bang = src.LastIndexOf('!');
        var suffix = bang >= 0 && bang + 1 < src.Length ? src[(bang + 1)..] : src;
        var prefix = bang >= 0 ? src[..bang] : src;
        var underscore = prefix.IndexOf('_');
        if (underscore > 0)
        {
            prefix = prefix[..underscore];
        }

        if (string.Equals(app, HeuristicBaselineTracker.AppKey(suffix), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return app.Length >= 3
            && (suffix.Contains(app, StringComparison.OrdinalIgnoreCase)
                || prefix.Contains(app, StringComparison.OrdinalIgnoreCase));
    }

    private bool UpdateDropoutFreezeState(string key, bool isAvailable, DateTimeOffset nowUtc)
    {
        if (!isAvailable)
        {
            _frozenDropoutSignals.Add(key);
            _dropoutRecoverySettleUntil.Remove(key);
            _smoothedSignals.Remove(key);
            _signalFilters.Remove(key);
            if (string.Equals(key, HeuristicBaselineTracker.KeyDiskIo, StringComparison.OrdinalIgnoreCase))
            {
                _lastDiskResourceSampleUtc = null;
            }
            else if (string.Equals(key, HeuristicBaselineTracker.KeyGpu, StringComparison.OrdinalIgnoreCase))
            {
                _lastGpuResourceSampleUtc = null;
                _smoothedSignals.Remove(KeyGpuComputeEncode);
                _signalFilters.Remove(KeyGpuComputeEncode);
            }
            return true;
        }

        if (_frozenDropoutSignals.Remove(key))
        {
            // Brief settle window after counter recovery so the initial EMA sample re-seeds cleanly without corrupting floors
            _dropoutRecoverySettleUntil[key] = nowUtc + TimeSpan.FromSeconds(10);
            return true;
        }

        if (_dropoutRecoverySettleUntil.TryGetValue(key, out var settleUntil))
        {
            if (nowUtc < settleUntil)
            {
                return true;
            }
            _dropoutRecoverySettleUntil.Remove(key);
        }

        return false;
    }

    private void FeedQuietBaselineAndPruning(
        HeuristicConfig config,
        SystemTelemetrySnapshot telemetry,
        SensitivityProfile profile,
        bool isUnattendedGameFallback,
        bool isMultiPrimaryWork,
        double cpuSmoothed,
        double gpuSmoothed,
        double netDownSmoothed,
        double netUpSmoothed,
        double diskSmoothed,
        double elapsedMin,
        DateTimeOffset nowUtc,
        List<string> adaptationEvents,
        BaselinePowerContext powerCtx,
        PhysicalDisplayContext displayCtx,
        bool gpuBaselineFrozen = false,
        bool diskBaselineFrozen = false)
    {
        if (!isUnattendedGameFallback)
        {
            _tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, cpuSmoothed, profile.FloorMarginMultiplier, elapsedMin, isMultiPrimaryWork, nowUtc, adaptationEvents, powerCtx, displayCtx);
        }
        if (!isUnattendedGameFallback && !gpuBaselineFrozen && (telemetry.IsGpuTelemetryAvailable || Math.Max(telemetry.GpuComputePercent, telemetry.GpuVideoEncodePercent) > 0.0) && config.EnableGpuSignal)
        {
            _tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyGpu, gpuSmoothed, profile.FloorMarginMultiplier, elapsedMin, isMultiPrimaryWork, nowUtc, adaptationEvents, powerCtx, displayCtx);
        }
        _tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkDown, netDownSmoothed, profile.FloorMarginMultiplier, elapsedMin, isMultiPrimaryWork, nowUtc, adaptationEvents, powerCtx, displayCtx);
        _tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkUp, netUpSmoothed, profile.FloorMarginMultiplier, elapsedMin, isMultiPrimaryWork, nowUtc, adaptationEvents, powerCtx, displayCtx);
        if (telemetry.IsDiskTelemetryAvailable && config.EnableDiskIoSignal && !diskBaselineFrozen)
        {
            _tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyDiskIo, diskSmoothed, profile.FloorMarginMultiplier, elapsedMin, isMultiPrimaryWork, nowUtc, adaptationEvents, powerCtx, displayCtx);
        }
    }

    private static bool ShouldAdvanceResourceFilter(
        DateTimeOffset? resourceSampledUtc,
        ref DateTimeOffset? lastSeenUtc,
        double fallbackElapsedSec,
        out double sampleDtSec)
    {
        if (resourceSampledUtc is not { } sampleUtc)
        {
            sampleDtSec = fallbackElapsedSec;
            return true;
        }

        if (lastSeenUtc is { } prev && sampleUtc == prev)
        {
            sampleDtSec = 0.0;
            return false;
        }

        sampleDtSec = lastSeenUtc is { } prevTs && sampleUtc > prevTs
            ? Math.Clamp((sampleUtc - prevTs).TotalSeconds, 1.0, 300.0)
            : Math.Clamp(fallbackElapsedSec, 1.0, 300.0);
        lastSeenUtc = sampleUtc;
        return true;
    }

    private double ComputeHalfSaturationSpan(
        string key,
        double marginMult,
        double holdThreshold,
        BaselinePowerContext powerCtx,
        PhysicalDisplayContext displayCtx)
    {
        var rec = _tracker.GetRecord(key, powerCtx, displayCtx);
        var effectiveEdge = _tracker.GetEffectiveEdge(key, powerCtx, displayCtx);
        var threshold = _tracker.ComputeEffectiveThreshold(key, marginMult, powerCtx, displayCtx);
        var baseSpan = Math.Max(0.1, threshold - effectiveEdge);
        var nominalWeight = _tracker.GetNominalWeight(key);
        var h = Math.Clamp(holdThreshold, 0.20, 0.68);
        var scale = nominalWeight > h + 0.05
            ? Math.Clamp((nominalWeight - h) / h, 0.35, 1.75)
            : (string.Equals(key, HeuristicBaselineTracker.KeyDiskIo, StringComparison.OrdinalIgnoreCase) ? 0.50 : 0.75);
        var halfSat = Math.Max(0.1, baseSpan * scale);
        if (rec.WorkSampleMinutes >= 15.0 && rec.WorkP50 > effectiveEdge + halfSat)
        {
            halfSat = Math.Min(baseSpan * Math.Max(1.5, scale * 2.0), 0.75 * halfSat + 0.25 * (rec.WorkP50 - effectiveEdge));
        }
        else if (rec.WorkSampleMinutes < 15.0)
        {
            // Empirical-Bayes hardware-scaled cold-start work prior (e.g. 1/N_cores CPU scaling)
            var workPrior = HeuristicBaselineTracker.GetColdStartWorkPrior(key);
            var wWork = Math.Clamp(rec.WorkSampleMinutes / 15.0, 0.0, 1.0);
            var muWork = rec.WorkSampleMinutes > 0.0 ? wWork * rec.WorkP50 + (1.0 - wWork) * workPrior : workPrior;
            if (muWork > effectiveEdge + halfSat)
            {
                halfSat = Math.Min(baseSpan * Math.Max(1.5, scale * 2.0), 0.75 * halfSat + 0.25 * (muWork - effectiveEdge));
            }
        }
        return halfSat;
    }

    private double SmoothSignalValue(
        string key,
        double rawValue,
        double elapsedSec,
        double effectiveEdge,
        DateTimeOffset nowUtc,
        bool isCoarseResourceSample = false)
    {
        if (!_signalFilters.TryGetValue(key, out var filter))
        {
            filter = new SignalFilterState();
            _signalFilters[key] = filter;
        }

        if (!double.IsFinite(rawValue))
        {
            return filter.HasSmoothed ? filter.Smoothed : 0.0;
        }
        if (rawValue < 0.0)
        {
            rawValue = 0.0;
        }

        var dt = Math.Clamp(elapsedSec, 0.5, 300.0);
        // Rolling median-of-3 suppresses transient high-frequency spikes (dt <= 10s).
        // Sparse samples (dt > 10s, e.g. 30s PDH averages or multi-minute intervals) are already
        // time-averaged, so reset the 3-slot window to avoid adding 30-180s of artificial lag.
        double filteredRaw;
        if (dt > 10.0)
        {
            filter.ResetMedianWindow(rawValue);
            filteredRaw = rawValue;
        }
        else
        {
            filteredRaw = filter.PushAndGetMedian(rawValue);
        }

        var isAboveEdge = filteredRaw > effectiveEdge;

        if (!filter.HasSmoothed)
        {
            filter.Smoothed = filteredRaw;
            filter.HasSmoothed = true;
            if (isAboveEdge) filter.IncrementAboveEdgeStreak();
            else filter.ResetAboveEdgeStreak();
            filter.UpdateDutyCycle(isAboveEdge, elapsedSec, nowUtc);
            _smoothedSignals[key] = filter.Smoothed;
            return filter.Smoothed;
        }

        if (isAboveEdge)
        {
            filter.IncrementAboveEdgeStreak();
        }
        else
        {
            filter.ResetAboveEdgeStreak();
        }

        var isReleasing = filteredRaw <= effectiveEdge && filter.Smoothed > filteredRaw;
        var tau = isReleasing ? ReleaseTauSeconds : GetSignalSmoothingTauSeconds(key);
        // On coarse 30s tray PDH intervals (10s < dt <= 45s), cap an unconfirmed first above-edge sample
        // so a single transient 4s burst averaged into one 30s bucket cannot inflate the EMA past HoldThreshold.
        // Real sustained work confirms on sample #2 (60s) and advances with full dt.
        var effectiveDt = isCoarseResourceSample && isAboveEdge && filter.AboveEdgeSampleCount == 1 && dt is > 10.0 and <= 45.0
            ? Math.Min(dt, 15.0)
            : dt;
        // Hill saturation bounds the score to [0, 1] without truncating real physical units (MB/s or %).
        var alpha = 1.0 - Math.Exp(-effectiveDt / tau);
        filter.Smoothed = filter.Smoothed + alpha * (filteredRaw - filter.Smoothed);
        filter.UpdateDutyCycle(isAboveEdge, effectiveDt, nowUtc);
        _smoothedSignals[key] = filter.Smoothed;
        return filter.Smoothed;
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
        bool isWarmingUp,
        BaselinePowerContext powerCtx = BaselinePowerContext.Ac,
        PhysicalDisplayContext displayCtx = PhysicalDisplayContext.ExternalMonitorConnected,
        double activityTrustMultiplier = 1.0,
        double holdThreshold = 0.45,
        ActivityFlags scalingActivities = ActivityFlags.Normal)
    {
        var evalNowUtc = _lastTickUtc ?? DateTimeOffset.UtcNow;
        var rec = _tracker.GetRecord(key, powerCtx, displayCtx);
        var nominalWeight = _tracker.GetNominalWeight(key);
        var safeNominal = double.IsFinite(nominalWeight) && nominalWeight > 0.0 ? nominalWeight : 0.0;
        var safeRelWeight = double.IsFinite(rec.ReliabilityWeight) ? Math.Max(0.0, rec.ReliabilityWeight) : 0.0;
        var rawFbMult = _tracker.GetFeedbackMultiplier(key, evalNowUtc);
        var feedbackMultiplier = double.IsFinite(rawFbMult) ? rawFbMult : 1.0;
        var clampedActivityMult = Math.Clamp(double.IsFinite(activityTrustMultiplier) ? activityTrustMultiplier : 1.0, 0.1, 1.5);
        var learnedTrust = rec.IsPruned || safeNominal <= 0.0
            ? 0.0
            : Math.Clamp((safeRelWeight / safeNominal) * feedbackMultiplier, 0.0, 1.0);
        var effectiveEdge = _tracker.GetEffectiveEdge(key, powerCtx, displayCtx);
        var threshold = _tracker.ComputeEffectiveThreshold(key, marginMult, powerCtx, displayCtx);
        var baselineText = available ? $"floor {rec.MedianP50:F1}{unitSuffix} (edge {effectiveEdge:F1}{unitSuffix})" : "N/A";
        var isNet = HeuristicBaselineTracker.IsNetworkSignalKey(key);
        var workAvgText = rec.WorkSampleMinutes >= 1.0 && rec.WorkP50 > 0
            ? (isNet
                ? KeepAwakeRuleEvaluator.FormatThroughput(rec.WorkP50)
                : $"{rec.WorkP50:F1}{unitSuffix}")
            : null;
        var thresholdText = isNet
            ? KeepAwakeRuleEvaluator.FormatThroughput(threshold)
            : $"{threshold:F1}{unitSuffix}";

        if (!enabled || !available)
        {
            return new HeuristicSignalScore(
                key, displayName, rawReadingText, baselineText, 0, 0, 0,
                SignalReliabilityStatus.Unavailable, false,
                !enabled
                    ? "Disabled in settings"
                    : rec.QuietSampleMinutes > 0
                        ? "Telemetry counter temporarily unavailable — baseline frozen"
                        : "Telemetry counter unavailable",
                rec.QuietSampleMinutes,
                20.0,
                rec.WorkSampleMinutes,
                workAvgText,
                thresholdText,
                LearnedTrust: 0.0,
                NominalWeight: nominalWeight,
                RawReliabilityWeight: rec.ReliabilityWeight,
                FeedbackMultiplier: feedbackMultiplier,
                ActivityTrustMultiplier: 1.0,
                ScalingActivities: ActivityFlags.Normal);
        }

        // Bounded [0.00, 1.00] Hill saturation curve starting cleanly from 0 at the deadband-enforced quiet edge.
        // Scale half-saturation K_1/2 by effective trust instead of multiplying the [0, 1) asymptote so down-weighted
        // high-throughput jobs can still reach HoldThreshold instead of hitting an unreachable ceiling.
        var halfSat = ComputeHalfSaturationSpan(key, marginMult, holdThreshold, powerCtx, displayCtx);
        var excess = Math.Max(0.0, smoothedValue - effectiveEdge);

        // No separate warm-up status: a signal counts from its first reading, and its quiet floor simply firms up
        // as confidence grows (noted in the reason text while it is still low).
        var status = rec.IsPruned
            ? SignalReliabilityStatus.Pruned
            : rec.ReliabilityWeight < nominalWeight * 0.9
                ? SignalReliabilityStatus.DownWeighted
                : SignalReliabilityStatus.Active;

        var surgeThreshold = _tracker.ComputePrunedSurgeThreshold(key, marginMult, PrunedRelativeSurgeMultiplier, powerCtx, displayCtx);
        var isRelativeSurge = rec.IsPruned && smoothedValue >= surgeThreshold;
        var cappedResidualWeight = Math.Min(nominalWeight, PrunedSurgeResidualWeight);
        var effectiveWeight = (rec.IsPruned
            ? (isRelativeSurge ? cappedResidualWeight : 0.0)
            : _tracker.GetEffectiveWeight(key, evalNowUtc, powerCtx, displayCtx))
            * clampedActivityMult;
        var asymptote = effectiveWeight <= 0.0
            ? 0.0
            : Math.Clamp(Math.Max(nominalWeight, effectiveWeight), 0.0, 1.0);
        var trustMod = nominalWeight > 0.0 && effectiveWeight > 0.0
            ? Math.Clamp(effectiveWeight / nominalWeight, 0.05, 2.0)
            : 1.0;
        var scaledHalfSat = Math.Max(0.05, halfSat / trustMod);
        var ratio = excess <= 0.0 || effectiveWeight <= 0.0
            ? 0.0
            : Math.Clamp(excess / (excess + scaledHalfSat), 0.0, 1.0);
        var contrib = effectiveWeight <= 0.0
            ? 0.0
            : Math.Clamp(ratio * asymptote, 0.0, 1.0);
        var displayedHoldThreshold = rec.IsPruned
            ? surgeThreshold
            : asymptote > holdThreshold + 0.02
                ? effectiveEdge + scaledHalfSat * (holdThreshold / (asymptote - holdThreshold))
                : threshold;
        thresholdText = isNet
            ? KeepAwakeRuleEvaluator.FormatThroughput(displayedHoldThreshold)
            : $"{displayedHoldThreshold:F1}{unitSuffix}";
        var tauSec = GetSignalSmoothingTauSeconds(key);

        string reasonText;
        if (isRelativeSurge)
        {
            reasonText = $"Ignored as idle noise, but surging now: {smoothedReadingText} on average over the last {tauSec:0}s";
        }
        else if (rec.IsPruned)
        {
            reasonText = $"Ignored: too noisy at idle to judge by ({smoothedReadingText} on average over the last {tauSec:0}s)";
        }
        else
        {
            var workPart = workAvgText is not null ? $" · usually {workAvgText} when busy" : string.Empty;
            var quietPart = HeuristicBaselineTracker.LearningConfidence(rec.QuietSampleMinutes) < 0.5
                ? " · still learning its idle level"
                : string.Empty;
            reasonText = $"{smoothedReadingText} on average over the last {tauSec:0}s{workPart}{quietPart}";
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
            thresholdText,
            LearnedTrust: Math.Round(learnedTrust, 4),
            NominalWeight: nominalWeight,
            RawReliabilityWeight: rec.ReliabilityWeight,
            FeedbackMultiplier: feedbackMultiplier,
            ActivityTrustMultiplier: clampedActivityMult,
            ScalingActivities: Math.Abs(clampedActivityMult - 1.0) < 0.005 ? ActivityFlags.Normal : scalingActivities);
    }

    /// <summary>A wakelock still being judged: SystemSleep blocks sleep; DisplayOnly holds displays on without blocking sleep.</summary>
    private sealed record PendingWakelock(
        string Note,
        TimeSpan SystemRemaining,
        TimeSpan DisplayRemaining,
        bool HoldsSystemSleep,
        bool HoldsDisplay);

    private static PendingWakelock? BuildPendingWakelock(
        IReadOnlyList<string> sysCallers,
        TimeSpan sysRemaining,
        IReadOnlyList<string> displayCallers,
        TimeSpan displayRemaining)
    {
        if (sysCallers.Count == 0 && displayCallers.Count == 0)
        {
            return null;
        }

        var holdsSystem = sysCallers.Count > 0;
        var holdsDisplay = displayCallers.Count > 0;
        var names = sysCallers.Concat(displayCallers).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var preview = string.Join(", ", names.Take(2)) + (names.Count > 2 ? $" +{names.Count - 2}" : string.Empty);
        var sysText = sysRemaining == TimeSpan.MaxValue
            ? "until it's released (stuck-wakelock judgement is off)"
            : $"until it's released or judged stuck (≤{KeepAwakeRuleEvaluator.FormatTimeSpanCompact(sysRemaining)})";
        var dispText = displayRemaining == TimeSpan.MaxValue
            ? "until it's released"
            : $"until it's released or judged stuck (≤{KeepAwakeRuleEvaluator.FormatTimeSpanCompact(displayRemaining)})";
        var note = holdsSystem && holdsDisplay
            ? $"Waiting on wakelock ({preview}): sleep waits and keeps the displays on {sysText}."
            : holdsSystem
                ? $"Waiting on wakelock ({preview}): sleep waits {sysText}."
                : $"Display lock ({preview}): keeps the displays on {dispText}.";
        return new PendingWakelock(
            note,
            sysRemaining == TimeSpan.MaxValue ? TimeSpan.Zero : sysRemaining,
            displayRemaining == TimeSpan.MaxValue ? TimeSpan.Zero : displayRemaining,
            holdsSystem,
            holdsDisplay);
    }

    /// <summary>
    /// Scales a wakelock's stuck threshold by what Heuristic has learned about it: one you undid a mitigation for
    /// (you vouched for it) gets twice the patience; a repeat offender judged stuck recently is judged in half the time.
    /// </summary>
    private TimeSpan AdjustCutoffForHistory(string key, TimeSpan baseCutoff, DateTimeOffset nowUtc)
    {
        var learned = AdjustCutoffForWakelockHistory(key, baseCutoff, nowUtc);
        return _tracker.GetAppCare(key) switch
        {
            AppCareVerdict.Protected => TimeSpan.FromMinutes(Math.Min(learned.TotalMinutes * 2.0, 240.0)),
            AppCareVerdict.Background => TimeSpan.FromMinutes(Math.Max(10.0, learned.TotalMinutes * 0.5)),
            _ => learned
        };
    }

    private TimeSpan AdjustCutoffForWakelockHistory(string key, TimeSpan baseCutoff, DateTimeOffset nowUtc)
    {
        if (!_mitigationState.WakelockHistory.TryGetValue(key, out var h))
        {
            return baseCutoff;
        }

        if (h.LastUserRevertUtc is { } revertedAt && nowUtc - revertedAt <= UserTrustWindow)
        {
            return TimeSpan.FromMinutes(Math.Min(baseCutoff.TotalMinutes * 2.0, 240.0));
        }

        if (h.LastStuckUtc is { } stuckAt && nowUtc - stuckAt <= RepeatOffenderWindow && h.StuckVerdicts > 0)
        {
            return TimeSpan.FromMinutes(Math.Max(10.0, baseCutoff.TotalMinutes * 0.5));
        }

        return baseCutoff;
    }

    private WakelockVerdictHistory GetWakelockHistory(string key)
    {
        if (!_mitigationState.WakelockHistory.TryGetValue(key, out var h))
        {
            h = new WakelockVerdictHistory();
            _mitigationState.WakelockHistory[key] = h;
        }
        return h;
    }

    /// <summary>
    /// Mitigations last longer each time the same offender is confirmed again (24h → 48h → 96h → 7d with the
    /// default TTL), so a chronic offender isn't re-observed every day.
    /// </summary>
    private static TimeSpan EscalatedTtl(HeuristicConfig config, int repeatCount)
    {
        var baseHours = Math.Clamp(config.MitigationTtlHours, 1, 168);
        var factor = Math.Pow(2, Math.Clamp(repeatCount - 1, 0, 3));
        return TimeSpan.FromHours(Math.Min(168.0, baseHours * factor));
    }

    private static bool IsInputVeto(string veto) =>
        veto.StartsWith("recent keyboard or mouse input", StringComparison.Ordinal)
        || veto.StartsWith("active game controller input", StringComparison.Ordinal);

    /// <summary>Under low-battery safety, purely visual or "Allowed" holds give way; sound, calls, games and remote sessions don't.</summary>
    private static bool IsLowBatteryBypassableVeto(string veto) =>
        veto.StartsWith("fullscreen app or video", StringComparison.Ordinal)
        || veto.StartsWith("video playback", StringComparison.Ordinal)
        || veto.StartsWith("explicitly Allowed", StringComparison.Ordinal);

    /// <returns>True when patience was granted on this tick.</returns>
    private bool LearnFromPrematureActions(
        SystemTelemetrySnapshot telemetry,
        string? nonDisplayVeto,
        TimeSpan combinedInputIdle,
        ActivityFlags activeActivities,
        DateTimeOffset nowUtc,
        List<string> adaptationEvents)
    {
        var granted = false;
        var lastInputUtc = nowUtc - combinedInputIdle;
        var hasInput = nonDisplayVeto is not null && IsInputVeto(nonDisplayVeto);

        if (_prematureSleepCheckUntilUtc is { } checkUntil)
        {
            if (nowUtc > checkUntil)
            {
                _prematureSleepCheckUntilUtc = null;
                // A quick wake without you at the PC (e.g. a wake timer): the sleep itself stood unchallenged
                if (_trailingQuietAtSleepSec < AbsenceTrailingQuietNoPunishSeconds)
                {
                    CreditApps(_appsBusyAtSleep, cared: false, nowUtc, adaptationEvents);
                    CreditSignals(_signalsActiveAtSleep, cared: false, nowUtc, adaptationEvents);
                }
                _tracker.RecordSleepLambdaOutcome(_prematureSleepAtUtc, prematureOrCancelled: false, recordedAtUtc: nowUtc);
                foreach (var (k, req) in _mitigatedSystemCallersAtSleep)
                {
                    _tracker.RecordWakelockSilentOverrideClean(req, k, WakelockRequestScope.SystemSleep, nowUtc);
                }
                _mitigatedSystemCallersAtSleep.Clear();
                _appsBusyAtSleep.Clear();
                _signalsActiveAtSleep.Clear();
                _mediaCutoffAtSleep = false;
                CreditAppInFront(cameStraightBack: false, nowUtc, adaptationEvents);
            }
            else if (hasInput && lastInputUtc >= _prematureSleepResumedUtc + WakeInputGrace)
            {
                _prematureSleepCheckUntilUtc = null;
                var asleepFor = _prematureSleepResumedUtc - _prematureSleepAtUtc;
                var regret = ComputeSleepRegret(asleepFor.TotalMinutes);
                if (regret > 0.0)
                {
                    _tracker.RecordPrematureSleep(nowUtc);
                    var appSum = _appsBusyAtSleep.Values.Sum();
                    var sigSum = _signalsActiveAtSleep.Values.Sum();
                    var appEnvelope = appSum > 0.0
                        ? appSum / (appSum + _trailingQuietAtSleepSec * 0.04)
                        : 0.0;
                    var sigEnvelope = sigSum > 0.0
                        ? sigSum / (sigSum + _trailingQuietAtSleepSec * 0.02)
                        : 0.0;
                    if (appEnvelope > 0.0)
                    {
                        CreditApps(_appsBusyAtSleep, cared: true, nowUtc, adaptationEvents, regret * appEnvelope);
                    }
                    if (sigEnvelope > 0.0)
                    {
                        CreditSignals(_signalsActiveAtSleep, cared: true, nowUtc, adaptationEvents, regret * sigEnvelope);
                    }
                    if (_mediaCutoffAtSleep)
                    {
                        ObjectToMediaCutoff(nowUtc, adaptationEvents, regret);
                    }
                    CreditAppInFront(cameStraightBack: true, nowUtc, adaptationEvents, regret);
                    var patienceAdded = PrematureSleepPatienceMinutes * regret;
                    _sessionExtraPatienceMinutes = Math.Min(MaxSessionPatienceMinutes, _sessionExtraPatienceMinutes + patienceAdded);
                    _tracker.RecordRoutineCancelOrDelay(_prematureSleepAtUtc, regret);
                    _tracker.RecordSleepLambdaOutcome(_prematureSleepAtUtc, prematureOrCancelled: true, regret, recordedAtUtc: nowUtc);
                    foreach (var (k, req) in _mitigatedSystemCallersAtSleep)
                    {
                        _tracker.RecordWakelockRegret(req, k, WakelockRequestScope.SystemSleep, regret, nowUtc);
                    }
                    _mitigatedSystemCallersAtSleep.Clear();
                    granted = true;
                    adaptationEvents.Add(
                        $"You were back {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(asleepFor)} after Heuristic put the PC to sleep — treating that sleep as premature (regret {regret:0.00}): +{patienceAdded:0.#}m patience this session, and learning {_prematureSleepAtUtc.ToLocalTime():HH}:00 as an active hour.");
                }
                else
                {
                    if (_trailingQuietAtSleepSec < AbsenceTrailingQuietNoPunishSeconds)
                    {
                        CreditApps(_appsBusyAtSleep, cared: false, nowUtc, adaptationEvents);
                        CreditSignals(_signalsActiveAtSleep, cared: false, nowUtc, adaptationEvents);
                    }
                    _tracker.RecordSleepLambdaOutcome(_prematureSleepAtUtc, prematureOrCancelled: false, recordedAtUtc: nowUtc);
                    foreach (var (k, req) in _mitigatedSystemCallersAtSleep)
                    {
                        _tracker.RecordWakelockSilentOverrideClean(req, k, WakelockRequestScope.SystemSleep, nowUtc);
                    }
                    _mitigatedSystemCallersAtSleep.Clear();
                    CreditAppInFront(cameStraightBack: false, nowUtc, adaptationEvents);
                }
                _appsBusyAtSleep.Clear();
                _signalsActiveAtSleep.Clear();
                _mediaCutoffAtSleep = false;
            }
        }

        // Phase 5.1: Passive Quick-Wake Display Patience (strictly scoped to WakeGuard-initiated display-offs
        // and non-explicit-departure state; never inflates sleep patience).
        if (_displayTurnedOffSinceActivity
            && _displayTurnedOffByWakeGuard
            && _displayTurnedOffAtUtc is { } offAt
            && !telemetry.IsSessionLocked
            && telemetry.IsLidClosed != true)
        {
            var effectiveWakeIdle = telemetry.KeyboardIdle;
            if (!telemetry.LastMouseMoveIgnoredAsJitter && telemetry.MouseIdle < effectiveWakeIdle)
            {
                effectiveWakeIdle = telemetry.MouseIdle;
            }
            if (telemetry.HasConnectedController && telemetry.ControllerIdle < effectiveWakeIdle)
            {
                effectiveWakeIdle = telemetry.ControllerIdle;
            }

            TimeSpan? wakeDelay = null;
            if (effectiveWakeIdle <= TimeSpan.FromMinutes(1))
            {
                var wakeInputUtc = nowUtc - effectiveWakeIdle;
                if (wakeInputUtc >= offAt)
                {
                    wakeDelay = wakeInputUtc - offAt;
                }
            }

            if (telemetry.HumanPresence is { IsAvailable: true, State: HumanPresenceState.Engaged } hpd)
            {
                var hpdAt = hpd.StateChangedUtc ?? nowUtc;
                if (hpdAt >= offAt)
                {
                    var hpdDelay = hpdAt - offAt;
                    if (!wakeDelay.HasValue || hpdDelay < wakeDelay.Value)
                    {
                        wakeDelay = hpdDelay;
                    }
                }
            }

            if (wakeDelay is { } reactedAfter)
            {
                var offApp = _displayTurnedOffApp;
                var offActivities = _displayTurnedOffActivities != ActivityFlags.Normal
                    ? _displayTurnedOffActivities
                    : activeActivities;
                _displayTurnedOffAtUtc = null;
                _displayTurnedOffByWakeGuard = false;

                var weight = ComputeQuickWakeWeight(reactedAfter.TotalSeconds);
                if (weight > 0.0)
                {
                    _displayExtraPatienceMinutes = Math.Min(
                        MaxDisplayPatienceMinutes,
                        _displayExtraPatienceMinutes + PrematureDisplayOffPatienceMinutes * weight);
                    if (!string.IsNullOrEmpty(offApp))
                    {
                        _tracker.RecordAppDisplayOutcome(offApp, premature: true, nowUtc, weight);
                    }
                    _tracker.RecordActivityDisplayOutcome(offActivities, premature: true, nowUtc, weight);
                    foreach (var (k, req) in _mitigatedDisplayCallersAtDisplayOff)
                    {
                        _tracker.RecordWakelockRegret(req, k, WakelockRequestScope.DisplayOnly, weight, nowUtc);
                    }
                    _mitigatedDisplayCallersAtDisplayOff.Clear();
                    granted = true;
                    adaptationEvents.Add(
                        $"Quick wake {reactedAfter.TotalSeconds:F1}s after WakeGuard turned displays off — treating display-off as premature (weight {weight:0.00}): displays now wait {_displayExtraPatienceMinutes:0.#}m longer this session.");
                }
                else if (reactedAfter >= TimeSpan.FromSeconds(60))
                {
                    _displayExtraPatienceMinutes = Math.Max(0.0, _displayExtraPatienceMinutes - 1.0);
                    if (!string.IsNullOrEmpty(offApp))
                    {
                        _tracker.RecordAppDisplayOutcome(offApp, premature: false, nowUtc);
                    }
                    _tracker.RecordActivityDisplayOutcome(offActivities, premature: false, nowUtc);
                    foreach (var (k, req) in _mitigatedDisplayCallersAtDisplayOff)
                    {
                        _tracker.RecordWakelockSilentOverrideClean(req, k, WakelockRequestScope.DisplayOnly, nowUtc);
                    }
                    _mitigatedDisplayCallersAtDisplayOff.Clear();
                }
            }
        }

        return granted;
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
            GameDetectionLayer.Learned => "Learned",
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
            ? owner.CpuPercent >= GetOwnerBusyCpuThreshold() || owner.IoKBps >= OwnerBusyIoKBps
            : null;

    private static string GetCallerKey(ExternalRequestInfo req) =>
        !string.IsNullOrWhiteSpace(req.CanonicalKey) ? req.CanonicalKey : req.CallerName;

    private enum WakelockCorroboration
    {
        None = 0,
        ActiveAudioMedia = 1,
        ActiveComputeOrIo = 2,
        ActiveVisualOrPresentation = 3
    }

    private void SeedLegacyWakelockHistory(
        ExternalRequestInfo req,
        string callerKey,
        WakelockRequestScope scope,
        DateTimeOffset nowUtc)
    {
        if (_mitigationState.WakelockHistory.TryGetValue(callerKey, out var h)
            && (h.StuckVerdicts > 0 || h.UserReverts > 0))
        {
            _tracker.SeedWakelockPosteriorFromLegacyHistory(req, callerKey, scope, h.StuckVerdicts, h.UserReverts, nowUtc, h.LastUserRevertUtc);
        }
    }

    private static WakelockCorroboration ClassifyWakelockCorroboration(
        ExternalRequestInfo r,
        WakelockRequestScope scope,
        SystemTelemetrySnapshot telemetry,
        IReadOnlyList<string> effectiveAudioApps,
        HeuristicSignalScore networkDownScore,
        HeuristicSignalScore networkUpScore,
        HeuristicSignalScore diskScore,
        SafeIoHoldSnapshot? safeIo,
        bool anyPrimaryWork,
        bool gsmtcPlaying,
        MediaTransportSnapshot? gsmtc,
        bool ignoreAudioPeak = false,
        bool activeCaptureAllowed = true)
    {
        var key = GetCallerKey(r);
        var callerAppKey = HeuristicBaselineTracker.AppKey(r.CallerName);
        if (r.CallerType == CallerType.Driver)
        {
            if (IsAudioDriverRequest(r))
            {
                var hasRealAudio = effectiveAudioApps.Count > 0
                    || (activeCaptureAllowed && (telemetry.ActiveMicCaptureApps?.Count ?? 0) > 0)
                    || (!ignoreAudioPeak && SanitizeAudioPeak(telemetry.MaxAudioPeakLevel) >= 0.01);
                return hasRealAudio ? WakelockCorroboration.ActiveAudioMedia : WakelockCorroboration.None;
            }
            if (IsNetworkDriverRequest(r))
            {
                var (drvDown, drvUp) = ResolveLiveNetworkThroughput(telemetry);
                var hasActiveNet = networkDownScore.ActivityScore >= 0.25
                    || networkUpScore.ActivityScore >= 0.25
                    || drvDown >= 64.0
                    || drvUp >= 64.0;
                return hasActiveNet ? WakelockCorroboration.ActiveComputeOrIo : WakelockCorroboration.None;
            }
            var ownerBusyDrv = GetOwnerBusy(telemetry, key);
            var hasStorageOrUsb = diskScore.ActivityScore >= 0.25
                || safeIo?.HasRemovableDriveWrite == true
                || (telemetry.ActiveWebcamApps?.Count ?? 0) > 0
                || (ownerBusyDrv is null && anyPrimaryWork);
            return hasStorageOrUsb ? WakelockCorroboration.ActiveComputeOrIo : WakelockCorroboration.None;
        }

        if (r.CallerType == CallerType.Service)
        {
            if (GetOwnerBusy(telemetry, key) == true)
            {
                return WakelockCorroboration.ActiveComputeOrIo;
            }
            var matchesActiveProc = callerAppKey.Length > 0 && (
                MatchesGameProcess(telemetry.TopCpuProcessName, callerAppKey) && telemetry.CpuUsagePercent >= GetOwnerBusyCpuThreshold()
                || MatchesGameProcess(telemetry.TopDiskProcessName, callerAppKey) && diskScore.ActivityScore >= 0.35
                || MatchesGameProcess(telemetry.TopNetworkProcessName, callerAppKey) && Math.Max(networkDownScore.ActivityScore, networkUpScore.ActivityScore) >= 0.35);
            var matchesSafeIoService = safeIo is { HasActivePrintSpoolerJobs: true } && r.CallerName.Contains("spool", StringComparison.OrdinalIgnoreCase)
                || safeIo is { HasActiveInstallerOrUpdate: true } && (r.CallerName.Contains("trustedinstaller", StringComparison.OrdinalIgnoreCase) || r.CallerName.Contains("wuauserv", StringComparison.OrdinalIgnoreCase))
                || safeIo is { HasInboundSmbOrMediaServerSession: true } && r.CallerName.Contains("lanman", StringComparison.OrdinalIgnoreCase);
            return matchesActiveProc || matchesSafeIoService
                ? WakelockCorroboration.ActiveComputeOrIo
                : WakelockCorroboration.None;
        }

        // CallerType.Process
        var hasProcAudio = effectiveAudioApps.Any(a => MatchesGameProcess(a, r.CallerName))
            || (activeCaptureAllowed && (telemetry.ActiveMicCaptureApps?.Any(a => MatchesGameProcess(a, r.CallerName)) ?? false))
            || (activeCaptureAllowed && (telemetry.ActiveWebcamApps?.Any(a => MatchesGameProcess(a, r.CallerName)) ?? false));
        if (hasProcAudio)
        {
            return WakelockCorroboration.ActiveAudioMedia;
        }
        if (scope == WakelockRequestScope.DisplayOnly
            && !telemetry.IsSessionLocked
            && telemetry.DisplayPowerState != DisplayState.Off)
        {
            var isPresentingOrVideo = string.Equals(telemetry.UserNotificationStateText, "PresentationMode", StringComparison.Ordinal)
                || (gsmtcPlaying && gsmtc?.MediaType == MediaTransportType.Video && MatchesGsmtcApp(r.CallerName, gsmtc.SourceAppId))
                || (telemetry.GpuVideoDecodePercent >= 8.0 && MatchesGameProcess(telemetry.ForegroundAppName, r.CallerName));
            if (isPresentingOrVideo)
            {
                return WakelockCorroboration.ActiveVisualOrPresentation;
            }
        }
        var ownerBusyProc = GetOwnerBusy(telemetry, key);
        if (ownerBusyProc == true)
        {
            return WakelockCorroboration.ActiveComputeOrIo;
        }
        var procMatchesBusySignal = callerAppKey.Length > 0 && (
            (MatchesGameProcess(telemetry.TopCpuProcessName, callerAppKey) && telemetry.CpuUsagePercent >= GetOwnerBusyCpuThreshold())
            || (MatchesGameProcess(telemetry.TopGpuProcessName, callerAppKey) && telemetry.GpuUsagePercent >= 15.0)
            || (MatchesGameProcess(telemetry.TopDiskProcessName, callerAppKey) && diskScore.ActivityScore >= 0.35)
            || (MatchesGameProcess(telemetry.TopNetworkProcessName, callerAppKey) && Math.Max(networkDownScore.ActivityScore, networkUpScore.ActivityScore) >= 0.35));
        if (procMatchesBusySignal)
        {
            return WakelockCorroboration.ActiveComputeOrIo;
        }
        // When a process owner cannot be measured (protected/driver-wrapped/exited), fall back to whole-system work
        return ownerBusyProc is null && anyPrimaryWork
            ? WakelockCorroboration.ActiveComputeOrIo
            : WakelockCorroboration.None;
    }

    private static bool IsNetworkDriverRequest(ExternalRequestInfo r) =>
        r.CallerName.Contains("srvnet", StringComparison.OrdinalIgnoreCase)
        || r.CallerName.Contains("smb", StringComparison.OrdinalIgnoreCase)
        || r.CallerName.Contains("ndis", StringComparison.OrdinalIgnoreCase)
        || r.CallerName.Contains("afd", StringComparison.OrdinalIgnoreCase)
        || (!string.IsNullOrWhiteSpace(r.Reason)
            && (r.Reason.Contains("network", StringComparison.OrdinalIgnoreCase)
                || r.Reason.Contains("file share", StringComparison.OrdinalIgnoreCase)
                || r.Reason.Contains("smb", StringComparison.OrdinalIgnoreCase)));

    private TemporaryMitigationRecord? FindMitigation(
        string canonicalKey,
        MitigationKind kindA,
        MitigationKind kindB,
        WakelockRequestScope? scope = null) =>
        _mitigationState.ActiveMitigations.FirstOrDefault(m =>
            (m.Kind == kindA || m.Kind == kindB)
            && (scope is null || m.RequestScope is null || m.RequestScope == scope)
            && (string.Equals(m.CanonicalKey, canonicalKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.TargetName, canonicalKey, StringComparison.OrdinalIgnoreCase)));

    private bool HasNonProbingActiveMitigation(
        string canonicalKey,
        MitigationKind kindA,
        MitigationKind kindB,
        WakelockRequestScope? scope = null) =>
        FindMitigation(canonicalKey, kindA, kindB, scope) is { State: MitigationState.Active };

    private void ClearCallerTracking(string canonicalKey)
    {
        _perCallerQuietElapsed.Remove(canonicalKey);
        _perCallerCumulativeQuietElapsed.Remove(canonicalKey);
        _perCallerIdleRenewals.Remove(canonicalKey);
        _perCallerDisplayQuietElapsed.Remove(canonicalKey);
        _perCallerOwnerBusyElapsed.Remove(canonicalKey);
        _mitigatedSystemCallersThisAbsence.Remove(canonicalKey);
        _mitigatedDisplayCallersThisAbsence.Remove(canonicalKey);
        _silentAudioHeldElapsed.Remove(canonicalKey);
    }

    private List<TemporaryMitigationRecord> GetOrderedActiveMitigations() =>
        _mitigationState.ActiveMitigations
            .OrderByDescending(m => m.CreatedUtc)
            .ThenByDescending(m => m.ExpiresUtc)
            .ThenBy(m => m.MitigationId, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private IReadOnlyList<GhostWakeIncident> GetRecentGhostWakes(HeuristicConfig config, DateTimeOffset nowUtc)
    {
        if (_mitigationState.GhostWakeIncidents.Count == 0)
        {
            return [];
        }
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

    private const string LegacyKernelCaller = "Legacy Kernel Caller";

    private static readonly TimeSpan SilentAudioCutoff = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SilentAudioMinAwayQuiet = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan SilentAudioRepeatOffenderCutoff = TimeSpan.FromMinutes(2);

    private static (double DownKBps, double UpKBps) ResolveLiveNetworkThroughput(SystemTelemetrySnapshot telemetry)
    {
        var total = double.IsFinite(telemetry.TotalNetworkKBps) && telemetry.TotalNetworkKBps > 0.0
            ? telemetry.TotalNetworkKBps
            : 0.0;
        if (total <= 0.0)
        {
            return (0.0, 0.0);
        }

        var down = double.IsFinite(telemetry.NetworkDownloadKBps) && telemetry.NetworkDownloadKBps > 0.0
            ? telemetry.NetworkDownloadKBps
            : 0.0;
        var up = double.IsFinite(telemetry.NetworkUploadKBps) && telemetry.NetworkUploadKBps > 0.0
            ? telemetry.NetworkUploadKBps
            : 0.0;
        return up > 0.0 || down > 0.0 ? (down, up) : (total, 0.0);
    }

    private static double SanitizeAudioPeak(double peak) =>
        double.IsFinite(peak) ? Math.Clamp(peak, 0.0, 1.0) : 0.0;

    private static double SanitizePercent(double value) =>
        double.IsFinite(value) && value > 0.0 ? value : 0.0;

    private static IReadOnlyList<string> FilterStandaloneAudiodg(IReadOnlyList<string> apps, double maxPeak)
    {
        if (apps.Count == 0)
        {
            return apps;
        }

        var hasAudiodg = false;
        var hasOther = false;
        foreach (var app in apps)
        {
            if (IsAudiodgProcess(app)) hasAudiodg = true;
            else hasOther = true;
        }

        if (!hasAudiodg)
        {
            return apps;
        }

        if (hasOther || SanitizeAudioPeak(maxPeak) < 0.01)
        {
            return apps.Where(a => !IsAudiodgProcess(a)).ToList();
        }

        return apps;
    }

    private static bool IsAudiodgProcess(string? app) =>
        string.Equals(app?.Trim(), "audiodg", StringComparison.OrdinalIgnoreCase)
        || string.Equals(app?.Trim(), "audiodg.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Follows how long each audio-driver wakelock has been held with nothing playing. Any sound, or the wakelock
    /// being released, starts it over.
    /// </summary>
    private void TrackSilentAudioHolds(
        IReadOnlyList<ExternalRequestInfo> systemRequests,
        IReadOnlyList<string> effectiveAudioApps,
        SystemTelemetrySnapshot telemetry,
        double elapsedSec,
        bool ignoreAudioPeak = false,
        bool activeCaptureAllowed = true)
    {
        if (effectiveAudioApps.Count > 0
            || (activeCaptureAllowed && (telemetry.ActiveMicCaptureApps?.Count ?? 0) > 0)
            || (!ignoreAudioPeak && SanitizeAudioPeak(telemetry.MaxAudioPeakLevel) >= 0.01))
        {
            _silentAudioHeldElapsed.Clear();
            return;
        }

        if (_silentAudioHeldElapsed.Count == 0 && systemRequests.Count == 0)
        {
            return;
        }

        HashSet<string>? held = null;
        foreach (var r in systemRequests)
        {
            if (!IsAudioDriverRequest(r))
            {
                continue;
            }
            held ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var key = GetCallerKey(r);
            if (held.Add(key))
            {
                _silentAudioHeldElapsed[key] = (_silentAudioHeldElapsed.TryGetValue(key, out var t) ? t : TimeSpan.Zero)
                                               + TimeSpan.FromSeconds(elapsedSec);
            }
        }
        if (held is null)
        {
            _silentAudioHeldElapsed.Clear();
            return;
        }
        if (_silentAudioHeldElapsed.Count > held.Count)
        {
            foreach (var stale in _silentAudioHeldElapsed.Keys.Where(k => !held.Contains(k)).ToList())
            {
                _silentAudioHeldElapsed.Remove(stale);
            }
        }
    }

    /// <summary>
    /// A silent audio stream is judged stuck after 10 minutes of silence. Silence while you were still here counts,
    /// so a stream that sat silent the whole time you were working is judged after a short away window (3 minutes).
    /// </summary>
    private TimeSpan SilentAudioCutoffAfterHeldSilent(string key, TimeSpan awayQuiet)
    {
        var heldSilent = _silentAudioHeldElapsed.TryGetValue(key, out var t) ? t : TimeSpan.Zero;
        var silentBeforeAway = heldSilent - awayQuiet;
        if (silentBeforeAway <= TimeSpan.Zero)
        {
            return SilentAudioCutoff;
        }
        var remaining = SilentAudioCutoff - silentBeforeAway;
        return remaining > SilentAudioMinAwayQuiet ? remaining : SilentAudioMinAwayQuiet;
    }

    public static bool IsAudioDriverRequest(ExternalRequestInfo r) =>
        r.IsSilentAudioDriverRequest
        || (r.CallerType == CallerType.Driver
            && (ContainsAudioDriverKeyword(r.Reason)
                || ContainsAudioDriverKeyword(r.CallerName)));

    private static bool ContainsAudioDriverKeyword(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && (text.Contains("audio", StringComparison.OrdinalIgnoreCase)
            || text.Contains("sonar", StringComparison.OrdinalIgnoreCase)
            || text.Contains("microphone", StringComparison.OrdinalIgnoreCase)
            || text.Contains("headset", StringComparison.OrdinalIgnoreCase)
            || text.Contains("speaker", StringComparison.OrdinalIgnoreCase)
            || text.Contains("realtek", StringComparison.OrdinalIgnoreCase));

    /// <summary>A short, readable name for whoever holds a wakelock: the app's name, or what a driver is for.</summary>
    public static string FriendlyRequestName(ExternalRequestInfo r)
    {
        var isUnnamedDriver = r.CallerType == CallerType.Driver
            && string.Equals(r.CallerName.Trim(), LegacyKernelCaller, StringComparison.OrdinalIgnoreCase);
        if (IsAudioDriverRequest(r))
        {
            return isUnnamedDriver ? "Audio output" : r.CallerName.Trim();
        }
        if (isUnnamedDriver)
        {
            return "Unnamed driver";
        }
        if (r.CallerType == CallerType.Process)
        {
            var name = FriendlyAppName(r.CallerName);
            return name.Length > 0 && name != "an app" ? name : r.CallerName;
        }
        return r.CallerName.Trim();
    }

    /// <summary>One plain-English line about a wakelock: what holds it, what it keeps on, why, and what's happening.</summary>
    internal static string DescribeRequest(
        ExternalRequestInfo r,
        SystemTelemetrySnapshot telemetry,
        string state,
        HeuristicBaselineTracker? tracker = null,
        string? preInferredActivity = null,
        bool hasPreInferredActivity = false)
    {
        var kind = r.CallerType switch
        {
            CallerType.Process => $"app ({Path.GetFileName(r.CallerName.Trim())})",
            CallerType.Service => "Windows service",
            _ when string.Equals(r.CallerName.Trim(), LegacyKernelCaller, StringComparison.OrdinalIgnoreCase)
                => $"a driver that doesn't give its name (Windows lists it as \"{LegacyKernelCaller}\")",
            _ => "device driver",
        };

        var keeps = new List<string>();
        if (r.RequestFlags.HasFlag(PowerRequestTypeFlags.System)) keeps.Add("the PC awake");
        if (r.RequestFlags.HasFlag(PowerRequestTypeFlags.Display)) keeps.Add("the screen on");
        if (r.RequestFlags.HasFlag(PowerRequestTypeFlags.AwayMode)) keeps.Add("the PC running in away mode");
        if (r.RequestFlags.HasFlag(PowerRequestTypeFlags.Execution)) keeps.Add("its program running");
        if (keeps.Count == 0) keeps.Add("the PC awake");

        var parts = new List<string> { $"{FriendlyRequestName(r)}: {kind}, asking Windows to keep {string.Join(" and ", keeps)}" };
        if (IsAudioDriverRequest(r))
        {
            parts.Add(telemetry.ActiveAudioPlaybackApps.Count > 0
                ? $"sound is playing from {string.Join(", ", telemetry.ActiveAudioPlaybackApps.Take(3))}"
                : r.IsSilentAudioDriverRequest ? "its audio stream is silent" : "an audio stream is open");
        }
        if (!string.IsNullOrWhiteSpace(r.Reason))
        {
            var reason = r.Reason.Trim();
            parts.Add($"reason given: \"{(reason.Length > 90 ? reason[..87] + "..." : reason)}\"");
        }
        else if (!IsAudioDriverRequest(r))
        {
            var seems = hasPreInferredActivity ? preInferredActivity : InferRequestActivity(r, telemetry, tracker);
            if (seems is not null && seems != DisplayOnlyActivity)
            {
                parts.Add($"no reason given; what WakeGuard can see: {seems}");
            }
        }
        parts.Add($"now: {state}");
        return string.Join(" · ", parts);
    }

    private HeuristicSignalScore MakeExternalSystemSignalRow(
        IReadOnlyList<ExternalRequestInfo> reqs,
        int thresholdMinutes,
        bool isDownWeighted,
        bool isActive,
        SystemTelemetrySnapshot telemetry,
        HeuristicConfig config,
        IReadOnlyDictionary<string, string>? states,
        string defaultState,
        bool isMitigatedOverride = false,
        double? continuousScore = null,
        bool isUnjudged = false)
    {
        string StateOf(ExternalRequestInfo r) =>
            states is not null && states.TryGetValue(GetCallerKey(r), out var st) ? st : defaultState;

        var names = reqs.Select(FriendlyRequestName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var reading = names.Count == 0 ? "None" : $"{names.Count} active";

        var details = new List<string>(reqs.Count);
        foreach (var r in reqs)
        {
            details.Add(NoteWakelock(r, telemetry, StateOf(r)));
        }
        var description = "Apps, services and drivers asking Windows to keep the PC awake (what powercfg /requests lists). "
            + (config.DownWeightStuckNonAllowedRequests
                ? $"While you're away, one whose owner shows no activity of its own for {thresholdMinutes} min is judged stuck and stops keeping the PC awake for a while. To always respect one, add it to Allowed in Blockers & Overrides."
                : "Judging stuck wakelocks is off, so these keep the PC awake for as long as they're held.");

        string notes;
        if (isDownWeighted && isMitigatedOverride)
        {
            notes = $"Temporarily overridden: {string.Join(", ", names.Take(2))}";
        }
        else if (isDownWeighted)
        {
            notes = $"Judged stuck and ignored for now: {string.Join(", ", names.Take(2))}";
        }
        else if (isUnjudged && names.Count > 0)
        {
            notes = $"{string.Join(", ", names.Take(2))}{(names.Count > 2 ? $" +{names.Count - 2}" : "")} · judged once idle";
        }
        else if (reqs.Count > 0)
        {
            notes = $"{FriendlyRequestName(reqs[0])}: {StateOf(reqs[0])}" + (reqs.Count > 1 ? $" (+{reqs.Count - 1} more; hover for details)" : "");
        }
        else
        {
            notes = "No wakelocks";
        }

        return new HeuristicSignalScore(
            SignalKey: "ExternalSystemReq",
            DisplayName: "Wakelocks",
            CurrentReadingText: isActive ? reading : "None",
            BaselineText: isMitigatedOverride && isDownWeighted ? "Temporarily overridden" : $"Stuck after {thresholdMinutes}m idle",
            ActivityScore: isUnjudged || isDownWeighted ? 0.0 : Math.Round(Math.Clamp(continuousScore ?? 1.0, 0.0, 1.0), 2),
            ReliabilityWeight: isUnjudged ? 0.0 : isDownWeighted ? (isMitigatedOverride ? 0.0 : 0.15) : 1.0,
            EffectiveContribution: isUnjudged || isDownWeighted ? 0.0 : Math.Round(Math.Clamp(continuousScore ?? 1.0, 0.0, 1.0), 2),
            Status: isDownWeighted ? SignalReliabilityStatus.DownWeighted : SignalReliabilityStatus.Active,
            IsRelativeSurge: false,
            ReasonText: notes,
            Description: description,
            DetailLines: details,
            IsUnjudged: isUnjudged);
    }

    private string BuildActiveUseDecisionReason(
        string tier1VetoReason,
        ActivityFlags activeActivities,
        string remoteLabel,
        GameDetectionSnapshot? game,
        SystemTelemetrySnapshot telemetry,
        TimeSpan? btDisplayOffRemaining)
    {
        if (tier1VetoReason.StartsWith("presentation mode active", StringComparison.Ordinal))
        {
            return "Veto: Presentation mode";
        }
        if (tier1VetoReason.StartsWith("another Windows user session", StringComparison.Ordinal))
        {
            var detail = ExtractParenDetail(tier1VetoReason);
            return detail is not null ? $"Veto: Other user session ({detail})" : "Veto: Other user session";
        }
        if (tier1VetoReason.StartsWith("human presence sensor", StringComparison.Ordinal))
        {
            return "Veto: Human presence detected";
        }
        if (string.Equals(tier1VetoReason, "recent keyboard or mouse input", StringComparison.Ordinal))
        {
            return $"Active: {FormatActivityLabel(activeActivities)} (input)";
        }
        if (string.Equals(tier1VetoReason, "active game controller input", StringComparison.Ordinal))
        {
            return $"Active: {FormatActivityLabel(activeActivities)} (controller)";
        }
        if (tier1VetoReason.StartsWith("active webcam", StringComparison.Ordinal)
            || tier1VetoReason.StartsWith("active microphone", StringComparison.Ordinal))
        {
            return $"Veto: Call ({ExtractParenDetail(tier1VetoReason) ?? "mic/cam"})";
        }
        if (game is not null && tier1VetoReason.StartsWith("active game", StringComparison.Ordinal))
        {
            return $"Veto: Gaming ({game.ProcessName ?? "game"})";
        }
        if ((tier1VetoReason.StartsWith("active Remote Desktop", StringComparison.Ordinal)
             || tier1VetoReason.StartsWith("active remote streaming", StringComparison.Ordinal))
            && !string.IsNullOrWhiteSpace(remoteLabel))
        {
            return $"Veto: Remote ({remoteLabel})";
        }
        if (tier1VetoReason.StartsWith("audible Bluetooth audio playback", StringComparison.Ordinal))
        {
            var baseText = $"Veto: ListeningAudio ({_lastAudioLabel ?? "Bluetooth"})";
            return btDisplayOffRemaining is { } rem && rem > TimeSpan.Zero
                ? $"{baseText}; display off in {FormatCompactMinutes(rem)}"
                : baseText;
        }
        if (tier1VetoReason.StartsWith("audible audio playback", StringComparison.Ordinal)
            || tier1VetoReason.StartsWith("post-audio grace", StringComparison.Ordinal)
            || tier1VetoReason.StartsWith("fullscreen app or video", StringComparison.Ordinal)
            || tier1VetoReason.StartsWith("video playback", StringComparison.Ordinal))
        {
            var label = activeActivities.HasFlag(ActivityFlags.WatchingVideo)
                || tier1VetoReason.StartsWith("video playback", StringComparison.Ordinal)
                || tier1VetoReason.StartsWith("fullscreen app or video", StringComparison.Ordinal)
                ? "WatchingVideo"
                : "ListeningAudio";
            var detail = ExtractParenDetail(tier1VetoReason) ?? telemetry.ForegroundAppName ?? "media";
            return $"Veto: {label} ({detail})";
        }
        if (tier1VetoReason.StartsWith("explicitly Allowed request", StringComparison.Ordinal))
        {
            return $"Veto: Allowed request ({ExtractParenDetail(tier1VetoReason) ?? "caller"})";
        }
        return $"Veto: {tier1VetoReason}";
    }

    private static string BuildHoldDecisionReason(
        ActivityFlags activeActivities,
        SystemTelemetrySnapshot telemetry,
        IReadOnlyList<HeuristicSignalScore> signalScores,
        bool safeIoHoldActive,
        SafeIoHoldSnapshot? safeIo,
        string? safeIoReason,
        bool installerHoldActive,
        bool isOsMaintenanceDampened,
        IReadOnlyList<string> busyOwnerCallers)
    {
        if (isOsMaintenanceDampened)
        {
            return "Hold: OS maintenance (dampened, 10m cap)";
        }
        if (safeIoHoldActive)
        {
            if (installerHoldActive && safeIo is not { HasUncappedSafeIoHold: true })
            {
                return $"Hold: Installer ({safeIo?.ActiveInstallerProcessName ?? "updater"}, 50m cap)";
            }
            return $"Hold: Safe I/O ({safeIoReason ?? "active"})";
        }

        var actLabel = activeActivities == ActivityFlags.Normal ? "BackgroundWork" : FormatActivityLabel(activeActivities);
        if (telemetry.GpuComputePercent >= GpuComputeEncodeMinWorkPercent
            && telemetry.GpuComputePercent >= telemetry.GpuVideoEncodePercent)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Hold: {actLabel} (GPU Compute {telemetry.GpuComputePercent:0}%)");
        }
        if (telemetry.GpuVideoEncodePercent >= GpuComputeEncodeMinWorkPercent)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Hold: {actLabel} (GPU Encode {telemetry.GpuVideoEncodePercent:0}%)");
        }

        var topSignal = signalScores
            .Where(s => s.IsRelativeSurge || s.EffectiveContribution > 0)
            .OrderByDescending(s => s.EffectiveContribution)
            .FirstOrDefault();
        if (topSignal is not null)
        {
            var proc = topSignal.SignalKey == HeuristicBaselineTracker.KeyCpu ? telemetry.TopCpuProcessName
                : topSignal.SignalKey == HeuristicBaselineTracker.KeyGpu ? telemetry.TopGpuProcessName
                : HeuristicBaselineTracker.IsNetworkSignalKey(topSignal.SignalKey) ? telemetry.TopNetworkProcessName
                : topSignal.SignalKey == HeuristicBaselineTracker.KeyDiskIo ? telemetry.TopDiskProcessName
                : null;
            var procSuffix = !string.IsNullOrWhiteSpace(proc) ? $" — {proc}" : string.Empty;
            return $"Hold: {actLabel} ({topSignal.DisplayName} {topSignal.CurrentReadingText}{procSuffix})";
        }
        if (busyOwnerCallers.Count > 0)
        {
            return $"Hold: {actLabel} (Wakelock {string.Join(", ", busyOwnerCallers.Take(2))})";
        }
        return $"Hold: {actLabel}";
    }

    private string BuildQuietDecisionReason(
        HeuristicConfig config,
        bool shouldTriggerSleep,
        bool isPostJobCooldownActive,
        bool lowBatteryOverride,
        int? batteryPercent,
        PendingWakelock? pendingWakelock,
        string? overrideReason,
        TimeSpan? displayRem,
        TimeSpan sleepRem,
        bool isModernStandbyS0ix,
        ActivityFlags activeActivities,
        DepartureTransitionKind departureTransition,
        MultitaskActivityPolicy? multitaskPolicy,
        TimeSpan quietTarget)
    {
        if (isPostJobCooldownActive)
        {
            var kind = string.IsNullOrWhiteSpace(_lastUnattendedJobKind) ? "job" : _lastUnattendedJobKind;
            var suffix = shouldTriggerSleep ? " — sleeping" : string.Empty;
            return $"Post-job snap: {FormatCompactMinutes(quietTarget)} cooldown after {kind}{suffix}";
        }
        if (lowBatteryOverride)
        {
            var pctText = batteryPercent is int p ? $"{p}%" : "low";
            return $"Override: Low battery ({pctText}) — sleep in {FormatCompactMinutes(sleepRem)}";
        }
        if (_ghostWakeFastSleepActive)
        {
            return $"Fast re-sleep: Ghost wake ({FormatCompactMinutes(sleepRem)})";
        }
        if (pendingWakelock is not null)
        {
            return $"Waiting: Wakelock ({pendingWakelock.Note})";
        }
        if (overrideReason is not null)
        {
            return $"Quiet: {overrideReason}";
        }
        if (shouldTriggerSleep)
        {
            return $"Sleep now ({config.SleepAction}): {FormatLocalPriorTag(activeActivities, multitaskPolicy, preferDisplay: false)}";
        }
        if (!_displayTurnedOffSinceActivity && displayRem is { } dr && dr > TimeSpan.Zero && dr < sleepRem && !isModernStandbyS0ix)
        {
            return $"Display off in {FormatCompactMinutes(dr)}: {FormatLocalPriorTag(activeActivities, multitaskPolicy, preferDisplay: true)}";
        }
        var cleanTag = departureTransition == DepartureTransitionKind.CleanExit ? ", CleanExit" : string.Empty;
        return $"Sleep in {FormatCompactMinutes(sleepRem)}: {FormatLocalPriorTag(activeActivities, multitaskPolicy, preferDisplay: false)}{cleanTag}";
    }

    private static string FormatLocalPriorTag(
        ActivityFlags activeActivities,
        MultitaskActivityPolicy? policy,
        bool preferDisplay)
    {
        if (policy is { ComponentEstimates.Count: > 0 })
        {
            var est = preferDisplay
                ? policy.ComponentEstimates.OrderByDescending(e => e.DisplayPatienceMinutes).First()
                : policy.ComponentEstimates.OrderByDescending(e => e.SleepWaitMinutes).First();
            var n = Math.Max(0, (int)Math.Round(est.LocalActivityObservations));
            var n0 = Math.Max(1, (int)Math.Round(est.PriorStrengthN0));
            return string.Create(CultureInfo.InvariantCulture, $"{FormatActivityLabel(est.Flag)} [local n={n}, prior={n0}]");
        }
        return FormatActivityLabel(activeActivities);
    }

    private static string FormatActivityLabel(ActivityFlags flags)
    {
        if (flags.HasFlag(ActivityFlags.Creating)) return nameof(ActivityFlags.Creating);
        if (flags.HasFlag(ActivityFlags.Gaming)) return nameof(ActivityFlags.Gaming);
        if (flags.HasFlag(ActivityFlags.WatchingVideo)) return nameof(ActivityFlags.WatchingVideo);
        if (flags.HasFlag(ActivityFlags.Call)) return nameof(ActivityFlags.Call);
        if (flags.HasFlag(ActivityFlags.Remote)) return nameof(ActivityFlags.Remote);
        if (flags.HasFlag(ActivityFlags.ListeningAudio)) return nameof(ActivityFlags.ListeningAudio);
        if (flags.HasFlag(ActivityFlags.Locked)) return nameof(ActivityFlags.Locked);
        return nameof(ActivityFlags.Normal);
    }

    private static string FormatCompactMinutes(TimeSpan span)
    {
        if (span <= TimeSpan.Zero)
        {
            return "0m";
        }
        if (span.TotalMinutes < 1.0)
        {
            return "<1m";
        }
        if (span.TotalHours >= 1.0)
        {
            var totalMin = (int)Math.Round(span.TotalMinutes);
            return string.Create(CultureInfo.InvariantCulture, $"{totalMin / 60}h {totalMin % 60}m");
        }
        var mins = span.TotalMinutes;
        if (mins < 10.0 && Math.Abs(mins - Math.Round(mins)) >= 0.25)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{mins:0.#}m");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(mins):0}m");
    }

    private static string? ExtractParenDetail(string text)
    {
        var open = text.LastIndexOf('(');
        var close = text.LastIndexOf(')');
        if (open >= 0 && close > open + 1)
        {
            return text[(open + 1)..close].Trim();
        }
        return null;
    }
}
