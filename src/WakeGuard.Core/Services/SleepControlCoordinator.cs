using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Storage;

namespace WakeGuard.Core.Services;

public enum CountdownOutcome
{
    Confirmed = 0,
    Cancelled = 1,
    Delayed = 2
}

public sealed record PowerActionCountdownRequest(
    string Headline,
    string ActionLabel,
    string Reason,
    int CountdownSeconds,
    bool AllowDelay,
    PowerCompletionAction? Action = null);

public sealed record SleepControlLiveState(
    SleepControlMode Mode,
    SleepControlSettings Settings,
    SystemTelemetrySnapshot Telemetry,
    KeepAwakeEvaluationResult? KeepAwakeEval,
    AutoSleepEvaluationResult? AutoSleepEval,
    HeuristicEvaluationResult? HeuristicEval,
    string ExecutionStateSummary,
    bool IsShutdownBlockActive,
    string? ShutdownBlockReason,
    string LastCommandText,
    string KeepAwakeTechnicalDetails,
    string AutoSleepTechnicalDetails,
    string HeuristicTechnicalDetails,
    OutcomeWindowSummary? SevenDayOutcomes = null,
    LearningConfidenceInfo? LearningConfidence = null);

/// <summary>
/// Core UI-independent state machine coordinating Keep Awake holds, Auto-Sleep Guard
/// (with media/video playback protection), startup/wake auto-activation, safe Quick Power Actions,
/// and full append-only SQLite <c>change_log</c> auditing.
/// </summary>
public sealed class SleepControlCoordinator : IDisposable
{
    private readonly SleepControlConfigStore _configStore;
    private readonly WakeGuardStore _store;
    private readonly HeuristicHistoryRecorder _historyRecorder;
    private readonly DecisionLog? _decisionLog;
    private readonly ISystemTelemetryProvider _telemetry;
    private readonly ISystemPowerController _powerController;
    private readonly ISystemMitigationController? _mitigationController;
    private readonly Func<LastWakeInfo?>? _lastWakeProvider;
    private readonly Func<CancellationToken, Task<IReadOnlyList<ExternalRequestInfo>>>? _freshExternalRequestsRefresher;
    private readonly Func<IReadOnlyList<ExternalRequestInfo>> _externalRequestsProvider;
    private readonly Func<ActivePowerPlanInfo?> _activePlanProvider;
    private readonly Func<PowerActionCountdownRequest, Task<CountdownOutcome>>? _countdownPrompter;
    private readonly Action? _onChangeLogMutated;
    private readonly Action? _onMitigationsChanged;
    private readonly SettingsChangeTracker _settingsChanges = new();

    private readonly KeepAwakeRuleEvaluator _keepAwakeEvaluator = new();
    private readonly AutoSleepEvaluator _autoSleepEvaluator = new();
    private readonly HeuristicBaselineTracker _baselineTracker;
    private readonly HeuristicAutoSleepEvaluator _heuristicEvaluator;
    private readonly SemaphoreSlim _tickLock = new(1, 1);

    // Settings are copy-on-write: the UI thread never mutates the live object, it swaps in an edited
    // clone (UpdateSettings), so the background tick can read Settings without ever seeing a half-applied
    // edit or a collection being modified under it. The few scalar writes the coordinator makes itself
    // (mode switches, keep-awake timer) and every save take this gate so neither side's edit is lost.
    private readonly object _settingsGate = new();
    // Short-held lock protecting hold transitions and non-concurrent _baselineTracker.State /
    // _heuristicEvaluator / Mitigations collections. Strict lock order:
    //   _tickLock -> _stateLock -> _settingsGate
    // Never acquire _stateLock inside _settingsGate, never acquire _tickLock inside _stateLock,
    // and never hold _stateLock across await, user prompts, Dispatcher calls, StateChanged, or subprocess waits.
    private readonly object _stateLock = new();
    private volatile SleepControlSettings _settings;

    private (bool Sleep, bool Display, bool Shutdown)? _appliedHoldSignature;
    private Guid? _planBeforeAutoSleepSwitch;
    private string _lastCommandText = "None (Monitor Only)";
    private bool _isHeuristicHoldingAwake;
    private DateTimeOffset _lastBaselinePersistUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastAppPruneUtc = DateTimeOffset.MinValue;
    private readonly HardwareProfileSnapshot? _hardwareProfile;
    private readonly string? _currentHardwareHash;

    // The learned baseline (over 100 KB) is saved on every sleep, resume, exit and change you make; this periodic save
    // only covers a crash or power cut, which then loses at most this much learning (it builds up over days)
    private static readonly TimeSpan BaselineSaveEvery = TimeSpan.FromHours(1);
    private DateTimeOffset? _lastSuspendUtc;
    private DateTimeOffset? _lastResumeHandledUtc;
    private volatile bool _isPromptOpen;
    public const int DestructiveMinimumCountdownSeconds = 15;

    public static bool IsDestructivePowerAction(PowerCompletionAction action) =>
        action is PowerCompletionAction.ShutDown
            or PowerCompletionAction.Restart
            or PowerCompletionAction.LogOff;

    private volatile bool _disposed;
    private volatile bool _baselineLoadFailed;
    private int _factoryResetDepth;
    private int _promptActive;
    private readonly object _promptGate = new();
    private TaskCompletionSource<CountdownOutcome>? _activePromptCancelTcs;

    private sealed class FactoryResetGateScope(SleepControlCoordinator owner) : IDisposable
    {
        private SleepControlCoordinator? _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is not null)
            {
                Interlocked.Decrement(ref owner._factoryResetDepth);
            }
        }
    }

    internal void CancelActivePrompt()
    {
        TaskCompletionSource<CountdownOutcome>? cancelTcs;
        lock (_promptGate)
        {
            cancelTcs = _activePromptCancelTcs;
        }
        cancelTcs?.TrySetResult(CountdownOutcome.Cancelled);
    }

    internal async Task<IDisposable> EnterFactoryResetGateAsync()
    {
        Interlocked.Increment(ref _factoryResetDepth);
        CancelActivePrompt();
        await _tickLock.WaitAsync().ConfigureAwait(false);
        _tickLock.Release();
        return new FactoryResetGateScope(this);
    }

    private void TrySaveHeuristicBaseline(DateTimeOffset nowUtc, string context)
    {
        if (_baselineLoadFailed)
        {
            return;
        }
        try
        {
            lock (_stateLock)
            {
                _configStore.SaveHeuristicBaseline(_baselineTracker.State, nowUtc);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SaveHeuristicBaseline failed ({context}): {ex.Message}");
        }
    }

    public SleepControlCoordinator(
        SleepControlConfigStore configStore,
        WakeGuardStore store,
        ISystemTelemetryProvider telemetry,
        ISystemPowerController powerController,
        Func<IReadOnlyList<ExternalRequestInfo>> externalRequestsProvider,
        Func<ActivePowerPlanInfo?> activePlanProvider,
        Func<PowerActionCountdownRequest, Task<CountdownOutcome>>? countdownPrompter = null,
        Action? onChangeLogMutated = null,
        DateTimeOffset? initialNowUtc = null,
        ISystemMitigationController? mitigationController = null,
        Func<LastWakeInfo?>? lastWakeProvider = null,
        Func<CancellationToken, Task<IReadOnlyList<ExternalRequestInfo>>>? freshExternalRequestsRefresher = null,
        DecisionLog? decisionLog = null,
        IHardwareProfileProvider? hardwareProfileProvider = null,
        Action? onMitigationsChanged = null)
    {
        _configStore = configStore;
        _decisionLog = decisionLog;
        _store = store;
        // Written once a minute until a window shows the chart (LiveUiActive)
        _historyRecorder = new HeuristicHistoryRecorder(store) { KeepLiveEdgeCurrent = false };
        _telemetry = telemetry;
        _powerController = powerController;
        _mitigationController = mitigationController;
        _lastWakeProvider = lastWakeProvider;
        _freshExternalRequestsRefresher = freshExternalRequestsRefresher;
        _externalRequestsProvider = externalRequestsProvider;
        _activePlanProvider = activePlanProvider;
        _countdownPrompter = countdownPrompter;
        _onChangeLogMutated = onChangeLogMutated;
        _onMitigationsChanged = onMitigationsChanged;

        var now = initialNowUtc ?? DateTimeOffset.UtcNow;
        var hasSavedSettings = _configStore.HasSavedSettings();
        _settings = _configStore.Load();
        HeuristicBaselineState? loadedBaseline = null;
        try
        {
            loadedBaseline = _configStore.LoadHeuristicBaseline();
        }
        catch (IOException ex)
        {
            // Keep baseline strictly read-only for this session so a transiently locked profile
            // (e.g., AV/backup/overlapping restart) is never overwritten with cold-start defaults.
            _baselineLoadFailed = true;
            System.Diagnostics.Debug.WriteLine($"LoadHeuristicBaseline failed on startup (read-only guard enabled): {ex.Message}");
        }
        var priorSavedUtc = loadedBaseline?.LastSavedUtc ?? default;
        _baselineTracker = new HeuristicBaselineTracker(loadedBaseline, now);
        var mitigationState = _configStore.LoadHeuristicMitigations();
        _heuristicEvaluator = new HeuristicAutoSleepEvaluator(_baselineTracker, mitigationState);
        _lastBaselinePersistUtc = now;

        // Phase 5.4 & 5.5: Silent hardware-profile probing, zero-config first-launch archetype seeding,
        // hardware-capability hash maturity softening, and 90-day unused app-entry pruning.
        try
        {
            _hardwareProfile = hardwareProfileProvider?.Probe();
        }
        catch
        {
            _hardwareProfile = null;
        }
        if (_hardwareProfile is not null)
        {
            _currentHardwareHash = HardwareCapabilityHasher.ComputeHash(_hardwareProfile);
            var detectedArchetype = MachineArchetypeDetector.Detect(_hardwareProfile);
            var settingsChanged = false;
            var baselineChanged = false;

            if (loadedBaseline is null && !hasSavedSettings && !_baselineLoadFailed)
            {
                lock (_settingsGate)
                {
                    Settings.DetectedArchetype = detectedArchetype;
                    Settings.ArchetypeOverride = MachineArchetype.Auto;
                    MachineArchetypeSeeder.ApplyDefaults(Settings, _baselineTracker.State, detectedArchetype);
                }
                _baselineTracker.State.HardwareCapabilityHash = _currentHardwareHash;
                settingsChanged = true;
                baselineChanged = true;
            }
            else
            {
                if (Settings.DetectedArchetype != detectedArchetype)
                {
                    lock (_settingsGate)
                    {
                        Settings.DetectedArchetype = detectedArchetype;
                    }
                    settingsChanged = true;
                }
                if (Settings.ArchetypeOverride == MachineArchetype.Auto
                    && _baselineTracker.State.Archetype != detectedArchetype)
                {
                    _baselineTracker.State.Archetype = detectedArchetype;
                    baselineChanged = true;
                }
            }

            if (_baselineTracker.ApplyHardwareCapabilityHash(_currentHardwareHash, now))
            {
                baselineChanged = true;
            }

            if (settingsChanged)
            {
                SaveSettings(now);
            }
            if (baselineChanged)
            {
                TrySaveHeuristicBaseline(now, "startup-archetype");
            }
        }

        var baselineDirty = false;
        _lastAppPruneUtc = now;
        if (_baselineTracker.PruneUnusedAppEntries(now) > 0)
        {
            baselineDirty = true;
        }

        if (loadedBaseline is not null
            && Settings.Heuristic.EnableAdaptiveRoutineLearning
            && priorSavedUtc != default)
        {
            var startupGapMinutes = _baselineTracker.ObserveOfflineOrSleepGap(priorSavedUtc, now);
            if (startupGapMinutes > 0)
            {
                baselineDirty = true;
            }
        }
        if (baselineDirty)
        {
            TrySaveHeuristicBaseline(now, "startup-prune-gap");
        }

        var startup = Settings.StartupBehavior;
        if (startup == StartupBehavior.ResumeLastMode)
        {
            // Backward-compatible programmatic fallback if a caller/test only set KeepAwake.StartupMode
            if (Settings.KeepAwake.StartupMode == StartupKeepAwakeMode.AutoStartKeepAwake)
            {
                startup = StartupBehavior.StartKeepAwakePreset;
            }
            else if (Settings.KeepAwake.StartupMode == StartupKeepAwakeMode.RestoreHeuristic)
            {
                startup = StartupBehavior.StartHeuristic;
            }
        }

        switch (startup)
        {
            case StartupBehavior.StartKeepAwakePreset:
                StartKeepAwakeInternal(
                    Settings.KeepAwake.StartupDurationMinutes,
                    ChangeInitiator.System,
                    "Keep Awake auto-started on application launch",
                    now);
                break;

            case StartupBehavior.StartHeuristic:
                ArmHeuristicInternal(
                    ChangeInitiator.System,
                    "Heuristic Auto-Sleep started on application launch",
                    now);
                break;

            case StartupBehavior.StartMonitorOnly:
                if (Settings.Mode != SleepControlMode.MonitorOnly)
                {
                    lock (_settingsGate) Settings.Mode = SleepControlMode.MonitorOnly;
                    SaveSettings(now);
                }
                break;

            default:
                if (Settings.Mode == SleepControlMode.Heuristic)
                {
                    ArmHeuristicInternal(
                        ChangeInitiator.System,
                        "Heuristic Auto-Sleep restored from saved session mode",
                        now);
                }
                else if (Settings.Mode == SleepControlMode.AutoSleep)
                {
                    ArmAutoSleepInternal(
                        ChangeInitiator.System,
                        "Auto-Sleep Guard restored from saved session mode",
                        now);
                }
                else if (Settings.Mode == SleepControlMode.KeepAwake)
                {
                    lock (_settingsGate) Settings.Mode = SleepControlMode.MonitorOnly;
                    SaveSettings(now);
                }
                break;
        }

        ReconcileMitigationsOnStartup(now);
    }

    public SleepControlSettings Settings => _settings;
    public SleepControlLiveState? LatestState { get; private set; }
    public bool IsKeepAwakeActive => Settings.Mode == SleepControlMode.KeepAwake;
    public bool IsHoldingWakeLock => Settings.Mode == SleepControlMode.KeepAwake || _isHeuristicHoldingAwake;

    /// <summary>
    /// Whether the monitor should toast about a blocking wakelock. In Heuristic mode the engine is the judge: a
    /// wakelock it's honoring (its owner is working, or it's still being judged) isn't an offender, so only ones it
    /// has judged stuck are worth interrupting you for.
    /// </summary>
    public bool IsWakelockWorthAlerting(string canonicalKey)
    {
        if (Settings.Mode != SleepControlMode.Heuristic)
        {
            return true;
        }

        // Called from the monitor's thread: synchronize with evaluator mutations.
        lock (_stateLock)
        {
            return _heuristicEvaluator.Mitigations.ActiveMitigations.Any(m =>
                m.State == MitigationState.Active
                && m.Kind is MitigationKind.SoftStuckRequest or MitigationKind.TemporaryRequestOverride
                && (string.Equals(m.CanonicalKey, canonicalKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(m.TargetName, canonicalKey, StringComparison.OrdinalIgnoreCase)));
        }
    }
    public bool IsHibernateAvailable => _powerController.IsHibernateAvailable();
    public bool IsModernStandbyS0ix => _powerController.IsModernStandbyS0ix();
    public MachineArchetype DetectedArchetype => Settings.DetectedArchetype;
    public MachineArchetype EffectiveArchetype =>
        Settings.ArchetypeOverride != MachineArchetype.Auto
            ? Settings.ArchetypeOverride
            : (Settings.DetectedArchetype != MachineArchetype.Auto
                ? Settings.DetectedArchetype
                : MachineArchetype.DesktopGamingWorkstation);
    public string? CurrentHardwareHash => _currentHardwareHash;
    public bool IsPromptOpen => _isPromptOpen;
    public bool PollMediaPreview { get; set; }
    public bool PollHeuristicPreview { get; set; }

    /// <summary>Whether a WakeGuard window is showing live readouts, such as the chart's minute in progress.</summary>
    public bool LiveUiActive
    {
        get => _historyRecorder.KeepLiveEdgeCurrent;
        set => _historyRecorder.KeepLiveEdgeCurrent = value;
    }

    public event EventHandler<SleepControlLiveState>? StateChanged;

    public IReadOnlyList<TemporaryMitigationRecord> GetActiveRequestMitigations()
    {
        lock (_stateLock)
        {
            return _heuristicEvaluator.Mitigations.ActiveMitigations
                .Where(m => m.State == MitigationState.Active
                            && m.Kind is MitigationKind.TemporaryRequestOverride or MitigationKind.SoftStuckRequest)
                .ToList();
        }
    }

    public IReadOnlyList<TemporaryMitigationRecord> GetActiveTemporaryMitigations()
    {
        lock (_stateLock)
        {
            return _heuristicEvaluator.Mitigations.ActiveMitigations
                .Where(m => m.State is MitigationState.Active or MitigationState.Probing)
                .OrderByDescending(m => m.CreatedUtc)
                .ThenByDescending(m => m.ExpiresUtc)
                .ThenBy(m => m.MitigationId, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public IReadOnlyList<GhostWakeIncident> GetRecentGhostWakes(DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        var windowDays = Math.Clamp(Settings.Heuristic.RepeatGhostWakeWindowDays, 1, 30);
        var cutoff = now.AddDays(-windowDays);
        lock (_stateLock)
        {
            return _heuristicEvaluator.Mitigations.GhostWakeIncidents
                .Where(g => g.WakeTimeUtc >= cutoff)
                .OrderByDescending(g => g.WakeTimeUtc)
                .ToList();
        }
    }

    public void NotifySystemSuspending(DateTimeOffset? nowOverrideUtc = null)
    {
        if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0)
        {
            return;
        }

        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        _lastSuspendUtc = now;
        try
        {
            _store.CloseAllOpenViolations(now, ViolationEndReason.SystemSuspend);
        }
        catch
        {
            // Best-effort closure prior to sleep/hibernate
        }

        lock (_stateLock)
        {
            // Attribute cooperative S0ix / pre-sleep Windows suspend transitions to Heuristic 7-day outcomes
            // without double-counting if ExecuteScheduledSleepNow already recorded this sleep episode.
            if (Settings.Mode == SleepControlMode.Heuristic
                && !_heuristicEvaluator.WasSleepRecordedRecently(now, TimeSpan.FromMinutes(2)))
            {
                var h = LatestState?.HeuristicEval;
                var cooperativeHeuristicSleep = _isPromptOpen
                    || (h is not null && (
                        h.Phase is HeuristicPhase.PreSleepCountdown or HeuristicPhase.DisplayDimmed
                        || (h.Phase == HeuristicPhase.QuietObservation
                            && (h.ShouldTurnOffDisplays
                                || (h.QuietTarget > TimeSpan.Zero && h.QuietElapsed >= TimeSpan.FromTicks(h.QuietTarget.Ticks / 2))))));
                if (cooperativeHeuristicSleep)
                {
                    _heuristicEvaluator.NoteSleepExecuted(now, hibernated: false);
                }
            }

            _heuristicEvaluator.NotifySystemSuspending();
            if (!_baselineLoadFailed)
            {
                try
                {
                    _configStore.SaveHeuristicBaseline(_baselineTracker.State, now);
                    _lastBaselinePersistUtc = now;
                }
                catch
                {
                    // Best-effort baseline persist prior to sleep/hibernate
                }
            }
        }
    }

    public void NotifySystemWakeDetected(DateTimeOffset? nowOverrideUtc = null)
    {
        if (_disposed)
        {
            return;
        }

        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        if (_lastResumeHandledUtc.HasValue
            && (now - _lastResumeHandledUtc.Value) >= TimeSpan.Zero
            && (now - _lastResumeHandledUtc.Value) < TimeSpan.FromSeconds(45))
        {
            return;
        }
        HandleSystemWakeReset(now, wakeInfo: null);
    }

    public void NotifySystemResumed(DateTimeOffset? nowOverrideUtc = null, LastWakeInfo? wakeInfo = null)
    {
        if (_disposed)
        {
            return;
        }

        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        var alreadyDetected = _lastResumeHandledUtc.HasValue
            && (now - _lastResumeHandledUtc.Value) >= TimeSpan.Zero
            && (now - _lastResumeHandledUtc.Value) < TimeSpan.FromSeconds(15);

        if (alreadyDetected)
        {
            if (Settings.Mode == SleepControlMode.Heuristic)
            {
                var resolved = wakeInfo ?? _lastWakeProvider?.Invoke();
                lock (_stateLock)
                {
                    _heuristicEvaluator.UpdatePostWakeSource(resolved, Settings.Heuristic);
                }
            }
        }
        else
        {
            HandleSystemWakeReset(now, wakeInfo);
        }

        if (!Settings.KeepAwake.AutoStartOnWake)
        {
            return;
        }

        if (Settings.Mode != SleepControlMode.KeepAwake)
        {
            StartKeepAwake(
                Settings.KeepAwake.WakeDurationMinutes,
                ChangeInitiator.System,
                "Keep Awake auto-started on wake from sleep",
                now);
        }
    }

    private void HandleSystemWakeReset(DateTimeOffset now, LastWakeInfo? wakeInfo)
    {
        _telemetry.NotifySystemResumed();
        LastWakeInfo? resolvedWake = null;
        var mode = Settings.Mode;
        if (mode == SleepControlMode.Heuristic)
        {
            resolvedWake = wakeInfo ?? _lastWakeProvider?.Invoke();
        }

        lock (_stateLock)
        {
            _heuristicEvaluator.NotifySystemSuspending();
            _lastResumeHandledUtc = now;

            if (Settings.Heuristic.EnableAdaptiveRoutineLearning)
            {
                var isKnownSuspend = _lastSuspendUtc.HasValue;
                var gapStart = _lastSuspendUtc
                    ?? (_baselineTracker.State.LastSavedUtc != default ? _baselineTracker.State.LastSavedUtc : DateTimeOffset.MinValue);
                _lastSuspendUtc = null;
                if (gapStart != DateTimeOffset.MinValue)
                {
                    var resumeGapMinutes = _baselineTracker.ObserveOfflineOrSleepGap(gapStart, now, isKnownSystemSuspend: isKnownSuspend);
                    if (resumeGapMinutes > 0 && !_baselineLoadFailed)
                    {
                        try
                        {
                            _configStore.SaveHeuristicBaseline(_baselineTracker.State, now);
                            _lastBaselinePersistUtc = now;
                        }
                        catch
                        {
                            // Ignore persistence transient on resume
                        }
                    }
                }
            }
            else
            {
                _lastSuspendUtc = null;
            }

            if (Settings.Mode == SleepControlMode.Heuristic)
            {
                _heuristicEvaluator.Reset(now);
                _heuristicEvaluator.BeginPostWakeObservation(resolvedWake, now, Settings.Heuristic);
            }
            else if (Settings.Mode == SleepControlMode.AutoSleep)
            {
                _autoSleepEvaluator.Reset(now);
            }
        }

        if (mode == SleepControlMode.Heuristic)
        {
            LogDecisionEvent(DecisionLogEntry.Wake, now, resolvedWake?.WakeSource);
        }
    }

    public void SetMode(
        SleepControlMode mode,
        ChangeInitiator initiator = ChangeInitiator.User,
        string? reason = null,
        DateTimeOffset? nowOverrideUtc = null)
    {
        if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0)
        {
            return;
        }
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        switch (mode)
        {
            case SleepControlMode.MonitorOnly:
                ActivateMonitorOnlyInternal(initiator, reason ?? "Switched to Monitor Only mode", now);
                break;
            case SleepControlMode.KeepAwake:
                StartKeepAwakeInternal(null, initiator, reason ?? "Keep Awake started by user", now);
                break;
            case SleepControlMode.AutoSleep:
                ArmAutoSleepInternal(initiator, reason ?? "Auto-Sleep Guard armed by user", now);
                break;
            case SleepControlMode.Heuristic:
                ArmHeuristicInternal(initiator, reason ?? "Heuristic Auto-Sleep armed by user", now);
                break;
        }
    }

    private void LogDecisionEvent(string kind, DateTimeOffset nowUtc, string? note)
    {
        if (_decisionLog is null || !Settings.Heuristic.KeepDecisionLog)
        {
            return;
        }
        try
        {
            _decisionLog.Event(kind, nowUtc, note);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Decision log write failed: {ex.Message}");
        }
    }

    public void DelayHeuristic(int addMinutes, DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        lock (_stateLock)
        {
            _heuristicEvaluator.RecordUserCancelOrDelay(TimeSpan.FromMinutes(addMinutes), now);
        }
        LogDecisionEvent(DecisionLogEntry.Cancel, now, $"delay +{addMinutes}m");
        AppendLog(
            ChangeActionType.PowerActionCancelled,
            target: $"Heuristic Auto-Sleep (+{addMinutes}m delay)",
            prev: Settings.Mode.ToString(),
            next: $"Delayed +{addMinutes}m",
            cmd: null,
            exitCode: null,
            succeeded: true,
            err: $"User delayed Heuristic Auto-Sleep by {addMinutes} minutes.",
            initiator: ChangeInitiator.User,
            nowUtc: now);
    }

    /// <summary>Recent lessons Heuristic learned from your reactions, newest first.</summary>
    public IReadOnlyList<LearnedAdjustment> GetLearnedAdjustments() => _baselineTracker.GetLearnedAdjustments();

    /// <summary>Recent plain-English habit and baseline updates, newest first.</summary>
    public IReadOnlyList<LearningChangeEvent> GetRecentLearningChanges() => _baselineTracker.GetRecentLearningChanges();

    /// <summary>Undoes a learned lesson (and later lessons about the same thing that built on it).</summary>
    public async Task<bool> UndoLearnedAdjustmentAsync(string adjustmentId, DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        IReadOnlyList<LearnedAdjustment> undone;
        var revertedAny = false;
        // The sleep loop changes the same learned state on every tick: undo between ticks
        await _tickLock.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return false;
                }
                undone = _baselineTracker.UndoLearnedAdjustment(adjustmentId, now);
                if (undone.Count == 0)
                {
                    return false;
                }
            }
            foreach (var adj in undone)
            {
                if (adj.Kind == LearnedAdjustmentKind.WakelockAutoIgnore && !string.IsNullOrWhiteSpace(adj.WakelockCanonicalKey))
                {
                    List<string> matchingMits;
                    lock (_stateLock)
                    {
                        matchingMits = _heuristicEvaluator.Mitigations.ActiveMitigations
                            .Where(m => m.Kind is MitigationKind.SoftStuckRequest or MitigationKind.TemporaryRequestOverride
                                && (string.Equals(m.CanonicalKey, adj.WakelockCanonicalKey, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(m.TargetName, adj.WakelockCanonicalKey, StringComparison.OrdinalIgnoreCase)))
                            .Select(m => m.MitigationId)
                            .ToList();
                    }
                    foreach (var mid in matchingMits)
                    {
                        TemporaryMitigationRecord? removed;
                        lock (_stateLock)
                        {
                            removed = _heuristicEvaluator.UndoMitigation(mid);
                        }
                        if (removed is not null)
                        {
                            var cmdRes = await RevertSystemMitigationAsync(removed).ConfigureAwait(false);
                            revertedAny = true;
                            if (removed.Kind.IsSystemChange() && !ShouldDropAfterRevert(removed, cmdRes))
                            {
                                lock (_stateLock)
                                {
                                    removed.State = MitigationState.Active;
                                    _heuristicEvaluator.Mitigations.ActiveMitigations.Add(removed);
                                }
                                LogFailedRevert(removed, cmdRes, "Undo learned adjustment", now);
                            }
                        }
                    }
                }
            }
            lock (_stateLock)
            {
                if (!_baselineLoadFailed)
                {
                    _configStore.SaveHeuristicBaseline(_baselineTracker.State, now);
                }
                if (revertedAny)
                {
                    _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
                }
                _lastBaselinePersistUtc = now;
            }
        }
        finally
        {
            _tickLock.Release();
        }
        if (revertedAny)
        {
            _onMitigationsChanged?.Invoke();
        }

        var first = undone[0];
        var revSettingKey = (string?)null;
        var targetDesc = $"Undid a learned adjustment ({first.Subject})";
        var prevDesc = first.Description;
        var nextDesc = "Undone by you";

        // Cross-view sync for ignored games: add directly into Settings.GameFilters.IgnoreList (unified with General)
        if (first.Kind == LearnedAdjustmentKind.AppActivity && (first.AppActivityKind & ActivityFlags.Gaming) != 0)
        {
            var normExe = GameDetectionClassifier.NormalizeFilterEntries([first.Subject]).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(normExe))
            {
                lock (_settingsGate)
                {
                    var next = SleepControlConfigStore.Clone(_settings);
                    next.GameFilters ??= new GameFilterLists();
                    if (!next.GameFilters.IgnoreList.Contains(normExe, StringComparer.OrdinalIgnoreCase))
                    {
                        next.GameFilters.IgnoreList.Add(normExe);
                        next.GameFilters.IgnoreList = GameDetectionClassifier.NormalizeFilterEntries(next.GameFilters.IgnoreList);
                        _settings = next;
                        _configStore.Save(next, now);
                    }
                }
                revSettingKey = $"rev:{HeuristicBaselineTracker.BuildLockedGameKey(normExe)}";
                targetDesc = $"Ignored recognized game ({normExe})";
                prevDesc = "Recognized as game";
                nextDesc = "Ignored";
            }
        }
        else if (first.Kind == LearnedAdjustmentKind.WakelockAutoIgnore)
        {
            var friendlyTarget = first.WakelockCanonicalKey ?? first.Subject;
            revSettingKey = $"rev:{HeuristicBaselineTracker.BuildLockedWakelockKey(first.Subject)}";
            targetDesc = $"Always Allowed power lock ({friendlyTarget})";
            prevDesc = "Auto-ignored";
            nextDesc = "Always Allowed";

            // Reflect Always Allowed in SQLite Blockers & Overrides if entity exists
            if (!string.IsNullOrWhiteSpace(first.WakelockCanonicalKey))
            {
                var entity = _store.GetEntityByCanonicalKey(first.WakelockCanonicalKey, includeInstances: false);
                if (entity is not null && entity.Status != EntityStatus.Allowed && entity.Status != EntityStatus.Blocked)
                {
                    entity.Status = EntityStatus.Allowed;
                    entity.IsManaged = true;
                    entity.IsDrifted = false;
                    entity.DesiredOverrideTypes = PowerRequestTypeFlags.None;
                    _store.UpsertEntity(entity);
                }
            }
        }
        else if (first.Kind == LearnedAdjustmentKind.AppActivity)
        {
            var nonGame = first.AppActivityKind & ~ActivityFlags.Gaming;
            if (nonGame != ActivityFlags.Normal)
            {
                revSettingKey = $"rev:{HeuristicBaselineTracker.BuildLockedAppActivityKey(first.Subject, nonGame)}";
            }
        }
        else
        {
            revSettingKey = $"rev:{HeuristicBaselineTracker.BuildLockedWaitKey(first.Kind, first.Subject)}";
        }

        AppendLogWithKey(
            ChangeActionType.HeuristicAdapted,
            settingKey: revSettingKey,
            target: targetDesc,
            prev: prevDesc,
            next: nextDesc,
            err: undone.Count > 1
                ? $"Also undid {undone.Count - 1} later adjustment(s) about {first.Subject} that built on it."
                : null,
            initiator: ChangeInitiator.User,
            nowUtc: now);
        return true;
    }

    private void AppendLogWithKey(
        ChangeActionType actionType,
        string? settingKey,
        string target,
        string? prev,
        string? next,
        string? err = null,
        ChangeInitiator initiator = ChangeInitiator.User,
        DateTimeOffset? nowUtc = null)
    {
        var ts = nowUtc ?? DateTimeOffset.UtcNow;
        try
        {
            _store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = ts,
                ActionType = actionType,
                SettingKey = settingKey,
                TargetDescription = target,
                PreviousValue = prev,
                NewValue = next,
                Succeeded = true,
                ErrorMessage = err,
                Initiator = initiator
            });
            _onChangeLogMutated?.Invoke();
        }
        catch
        {
            // Logging must not block user actions
        }
    }

    /// <summary>
    /// Returns every active suppression, undone adjustment, ignored game, and Always Allow pin
    /// merged across Settings, baseline state, and mitigation state.
    /// </summary>
    public IReadOnlyList<LockedOrIgnoredItem> GetLockedOrIgnoredItems()
    {
        lock (_stateLock)
        {
            return GetLockedOrIgnoredItemsCore();
        }
    }

    private IReadOnlyList<LockedOrIgnoredItem> GetLockedOrIgnoredItemsCore()
    {
        var result = new List<LockedOrIgnoredItem>();
        var coveredCallers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var ignoreList = Settings.GameFilters?.IgnoreList ?? [];
        foreach (var rawExe in ignoreList)
        {
            var exe = rawExe.Trim();
            if (exe.Length == 0) continue;
            var key = HeuristicBaselineTracker.BuildLockedGameKey(exe);
            var appKey = HeuristicBaselineTracker.AppKey(exe);
            var at = _baselineTracker.State.LearnedAppKinds.TryGetValue(appKey, out var rec) && rec.LastSeenUtc != default
                ? rec.LastSeenUtc
                : _baselineTracker.State.LastSavedUtc != default ? _baselineTracker.State.LastSavedUtc : DateTimeOffset.MinValue;
            result.Add(new LockedOrIgnoredItem(
                key,
                LockedOverrideKind.IgnoredGame,
                "Ignored game",
                exe,
                $"Won't treat {exe} as a game (synced with General → Game Ignore List).",
                at));
        }

        foreach (var item in _baselineTracker.GetLockedOrIgnoredItemsFromBaseline())
        {
            if (item.Kind == LockedOverrideKind.UndoneWakelockIgnore)
            {
                coveredCallers.Add(item.Subject);
                if (item.Key.StartsWith("wakelock:", StringComparison.OrdinalIgnoreCase))
                {
                    var postKey = item.Key["wakelock:".Length..];
                    if (_baselineTracker.State.WakelockPosteriors.TryGetValue(postKey, out var wp) && !string.IsNullOrWhiteSpace(wp.CallerKey))
                    {
                        coveredCallers.Add(wp.CallerKey);
                    }
                }
            }
            result.Add(item);
        }

        foreach (var alwaysKey in _heuristicEvaluator.Mitigations.AlwaysAllowedKeys)
        {
            if (string.IsNullOrWhiteSpace(alwaysKey) || coveredCallers.Contains(alwaysKey))
            {
                continue;
            }
            var friendly = alwaysKey.Contains(':') ? alwaysKey[(alwaysKey.IndexOf(':') + 1)..] : alwaysKey;
            if (coveredCallers.Contains(friendly))
            {
                continue;
            }
            var pinnedAt = _heuristicEvaluator.Mitigations.AlwaysAllowedAddedUtc.TryGetValue(alwaysKey, out var storedPinnedAt)
                           && storedPinnedAt != default
                           && storedPinnedAt != DateTimeOffset.MinValue
                ? storedPinnedAt
                : DateTimeOffset.MinValue;
            result.Add(new LockedOrIgnoredItem(
                HeuristicBaselineTracker.BuildAlwaysAllowKey(alwaysKey),
                LockedOverrideKind.AlwaysAllowedCaller,
                "Always Allowed",
                friendly,
                $"Power lock from {friendly} is pinned Always Allowed; Heuristic will never auto-ignore it.",
                pinnedAt));
        }

        return result
            .OrderByDescending(i => i.LockedAtUtc)
            .ThenBy(i => i.Subject, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Returns union of Always Allowed keys and callers whose wakelock auto-ignore was undone.</summary>
    public IReadOnlySet<string> GetAlwaysAllowedCallerKeys()
    {
        lock (_stateLock)
        {
            var keys = new HashSet<string>(_heuristicEvaluator.Mitigations.AlwaysAllowedKeys, StringComparer.OrdinalIgnoreCase);
            foreach (var k in _baselineTracker.GetSuppressedWakelockKeys())
            {
                keys.Add(k);
            }
            return keys;
        }
    }

    /// <summary>
    /// Restores any locked/ignored item (game ignore, undone wait shift, undone wakelock auto-ignore, or Always Allow pin),
    /// keeping Change Log append-only by recording a new <c>restored:&lt;key&gt;</c> entry.
    /// </summary>
    public async Task<bool> RestoreLockedItemAsync(string lockedKey, DateTimeOffset? nowOverrideUtc = null)
    {
        if (string.IsNullOrWhiteSpace(lockedKey))
        {
            return false;
        }
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        var key = lockedKey.Trim();
        var restored = false;
        var restoredFromSnapshot = false;
        var subject = key;

        await _tickLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return false;
            }
            if (key.StartsWith("game:", StringComparison.OrdinalIgnoreCase))
            {
                var exe = key["game:".Length..].Trim();
                subject = exe;
                lock (_settingsGate)
                {
                    var next = SleepControlConfigStore.Clone(_settings);
                    next.GameFilters ??= new GameFilterLists();
                    var removedCount = next.GameFilters.IgnoreList.RemoveAll(e =>
                        string.Equals(e.Trim(), exe, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(HeuristicBaselineTracker.AppKey(e), HeuristicBaselineTracker.AppKey(exe), StringComparison.OrdinalIgnoreCase));
                    if (removedCount > 0)
                    {
                        _settings = next;
                        _configStore.Save(next, now);
                        restored = true;
                    }
                }
                lock (_stateLock)
                {
                    var (gameRestored, gameFromSnap) = _baselineTracker.RestoreGameLearningDetailed(exe, now);
                    if (gameRestored)
                    {
                        restored = true;
                        restoredFromSnapshot |= gameFromSnap;
                        if (!_baselineLoadFailed)
                        {
                            _configStore.SaveHeuristicBaseline(_baselineTracker.State, now);
                            _lastBaselinePersistUtc = now;
                        }
                    }
                }
            }
            else if (key.StartsWith("always-allow:", StringComparison.OrdinalIgnoreCase))
            {
                var canonKey = key["always-allow:".Length..].Trim();
                subject = canonKey.Contains(':') ? canonKey[(canonKey.IndexOf(':') + 1)..] : canonKey;
                lock (_stateLock)
                {
                    if (_heuristicEvaluator.RemoveAlwaysAllowedKey(canonKey, subject))
                    {
                        _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
                        restored = true;
                    }
                }
                // Also clear any matching SQLite Allowed status
                var entity = _store.GetEntityByCanonicalKey(canonKey, includeInstances: false);
                if (entity is not null && entity.Status == EntityStatus.Allowed)
                {
                    entity.Status = EntityStatus.Unblocked;
                    entity.IsManaged = false;
                    _store.UpsertEntity(entity);
                    restored = true;
                }
                lock (_stateLock)
                {
                    var baselineChanged = false;
                    // Also clear matching undone wakelock posterior flags (and restore snapshot if captured)
                    foreach (var (pk, wp) in _baselineTracker.State.WakelockPosteriors.ToArray())
                    {
                        if (wp is not null && wp.AutoIgnoreSuppressedByUndo
                            && (string.Equals(wp.CallerKey, canonKey, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(wp.CallerName, subject, StringComparison.OrdinalIgnoreCase)))
                        {
                            restoredFromSnapshot |= _baselineTracker.RestoreWakelockPosteriorFromLock(pk, wp, now);
                            restored = true;
                            baselineChanged = true;
                        }
                    }
                    if (baselineChanged && !_baselineLoadFailed)
                    {
                        _configStore.SaveHeuristicBaseline(_baselineTracker.State, now);
                        _lastBaselinePersistUtc = now;
                    }
                }
            }
            else
            {
                string? canonWakelockKey = null;
                string? bSubject = null;
                bool bRestored;
                bool bFromSnap;
                lock (_stateLock)
                {
                    (bRestored, bSubject, canonWakelockKey, bFromSnap) = _baselineTracker.RestoreLockedItemInBaselineDetailed(key, now);
                    if (bRestored)
                    {
                        restored = true;
                        restoredFromSnapshot |= bFromSnap;
                        if (!string.IsNullOrWhiteSpace(bSubject))
                        {
                            subject = bSubject;
                        }
                        if (!_baselineLoadFailed)
                        {
                            _configStore.SaveHeuristicBaseline(_baselineTracker.State, now);
                            _lastBaselinePersistUtc = now;
                        }
                        if (!string.IsNullOrWhiteSpace(canonWakelockKey)
                            && _heuristicEvaluator.RemoveAlwaysAllowedKey(canonWakelockKey, bSubject))
                        {
                            _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
                        }
                    }
                }
                if (bRestored && !string.IsNullOrWhiteSpace(canonWakelockKey))
                {
                    var entity = _store.GetEntityByCanonicalKey(canonWakelockKey, includeInstances: false);
                    if (entity is not null && entity.Status == EntityStatus.Allowed)
                    {
                        entity.Status = EntityStatus.Unblocked;
                        entity.IsManaged = false;
                        _store.UpsertEntity(entity);
                    }
                }
            }
        }
        finally
        {
            _tickLock.Release();
        }

        if (!restored)
        {
            return false;
        }

        _onMitigationsChanged?.Invoke();
        AppendLogWithKey(
            ChangeActionType.HeuristicAdapted,
            settingKey: $"restored:{key}",
            target: $"Restored {subject}",
            prev: "Locked / Ignored",
            next: "Restored",
            err: restoredFromSnapshot
                ? "Restored previous learned state and returned entry to Recent."
                : "Cleared lock and resumed fresh learning for this item.",
            initiator: ChangeInitiator.User,
            nowUtc: now);
        return true;
    }

    /// <summary>
    /// Synchronizes an updated Game Ignore List from General into baseline game suppression
    /// and append-only Change Log entries.
    /// </summary>
    public void SyncGameIgnoreList(IReadOnlyList<string> allowlist, IReadOnlyList<string> ignoreList, DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        var normAllow = GameDetectionClassifier.NormalizeFilterEntries(allowlist);
        var normIgnore = GameDetectionClassifier.NormalizeFilterEntries(ignoreList);
        List<string> added;
        List<string> removed;

        lock (_settingsGate)
        {
            var prevIgnore = _settings.GameFilters?.IgnoreList ?? [];
            var prevSet = new HashSet<string>(prevIgnore, StringComparer.OrdinalIgnoreCase);
            var nextSet = new HashSet<string>(normIgnore, StringComparer.OrdinalIgnoreCase);
            added = normIgnore.Where(x => !prevSet.Contains(x)).ToList();
            removed = prevIgnore.Where(x => !nextSet.Contains(x)).ToList();

            var next = SleepControlConfigStore.Clone(_settings);
            next.GameFilters ??= new GameFilterLists();
            next.GameFilters.Allowlist = normAllow;
            next.GameFilters.IgnoreList = normIgnore;
            _settings = next;
            _configStore.Save(next, now);
        }

        var baselineChanged = false;
        lock (_stateLock)
        {
            foreach (var exe in added)
            {
                _baselineTracker.SuppressGameLearning(exe, now);
                baselineChanged = true;
            }
            foreach (var exe in removed)
            {
                if (_baselineTracker.RestoreGameLearning(exe, now))
                {
                    baselineChanged = true;
                }
            }
            if (baselineChanged && !_baselineLoadFailed)
            {
                _configStore.SaveHeuristicBaseline(_baselineTracker.State, now);
                _lastBaselinePersistUtc = now;
            }
        }
        foreach (var exe in added)
        {
            AppendLogWithKey(
                ChangeActionType.HeuristicAdapted,
                settingKey: $"rev:{HeuristicBaselineTracker.BuildLockedGameKey(exe)}",
                target: $"Ignored recognized game ({exe})",
                prev: "Allowed",
                next: "Ignored",
                initiator: ChangeInitiator.User,
                nowUtc: now);
        }
        foreach (var exe in removed)
        {
            AppendLogWithKey(
                ChangeActionType.HeuristicAdapted,
                settingKey: $"restored:{HeuristicBaselineTracker.BuildLockedGameKey(exe)}",
                target: $"Restored {exe}",
                prev: "Ignored game",
                next: "Restored",
                err: "Removed from General Game Ignore List.",
                initiator: ChangeInitiator.User,
                nowUtc: now);
        }
    }

    public int ClearDecisionLogs() => _decisionLog?.ClearAllLogs() ?? 0;

    /// <summary>Reverts all active temporary Heuristic mitigations (used by Reset Learning and Factory Reset).</summary>
    public async Task<int> RevertAllActiveMitigationsAsync(DateTimeOffset? nowOverrideUtc = null)
    {
        var (reverted, _) = await RevertAllActiveMitigationsWithErrorsAsync(nowOverrideUtc).ConfigureAwait(false);
        return reverted;
    }

    internal async Task<(int Reverted, IReadOnlyList<string> Errors)> RevertAllActiveMitigationsWithErrorsAsync(DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        var failedMessages = new List<string>();
        await _tickLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return (0, failedMessages);
            }
            var reverted = await RevertAllActiveMitigationsCoreAsync(now, saveMitigations: true, failedMessages).ConfigureAwait(false);
            return (reverted, failedMessages);
        }
        finally
        {
            _tickLock.Release();
        }
    }

    private async Task<int> RevertAllActiveMitigationsCoreAsync(
        DateTimeOffset now,
        bool saveMitigations,
        List<string>? failedMessages = null)
    {
        List<TemporaryMitigationRecord> list;
        lock (_stateLock)
        {
            list = _heuristicEvaluator.Mitigations.ActiveMitigations.ToList();
        }
        var reverted = 0;
        foreach (var m in list)
        {
            if (m.Kind.IsSystemChange())
            {
                var cmdRes = await RevertSystemMitigationAsync(m).ConfigureAwait(false);
                if (!ShouldDropAfterRevert(m, cmdRes))
                {
                    LogFailedRevert(m, cmdRes, "Revert all active mitigations", now);
                    failedMessages?.Add($"Temporary mitigation ({m.Kind}) for {m.TargetName}: {cmdRes?.ErrorMessage ?? "revert failed"}");
                    continue;
                }
            }
            lock (_stateLock)
            {
                _heuristicEvaluator.Mitigations.ActiveMitigations.Remove(m);
            }
            reverted++;
        }
        lock (_stateLock)
        {
            _heuristicEvaluator.Mitigations.WakelockHistory.Clear();
            if (saveMitigations)
            {
                _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
            }
        }
        if (reverted > 0)
        {
            _onMitigationsChanged?.Invoke();
        }
        return reverted;
    }

    /// <summary>
    /// Full Reset Learning: erases learned baselines, 24h×7d routines, wakelock trust, and learned overrides,
    /// while keeping app settings, manual game lists, persistent OS overrides, and history intact.
    /// </summary>
    public async Task ResetLearningAsync(DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        await _tickLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }
            await RevertAllActiveMitigationsCoreAsync(now, saveMitigations: false).ConfigureAwait(false);
            lock (_stateLock)
            {
                _heuristicEvaluator.Mitigations.AlwaysAllowedKeys.Clear();
                _heuristicEvaluator.Mitigations.AlwaysAllowedAddedUtc.Clear();
                _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
            }

            lock (_stateLock)
            {
                _baselineTracker.Reset(now);
                _baselineTracker.State.Archetype = EffectiveArchetype;
                if (!string.IsNullOrWhiteSpace(_currentHardwareHash))
                {
                    _baselineTracker.State.HardwareCapabilityHash = _currentHardwareHash;
                }
                var scratchSettings = SleepControlConfigStore.Clone(Settings);
                MachineArchetypeSeeder.ApplyDefaults(scratchSettings, _baselineTracker.State, EffectiveArchetype);
                _heuristicEvaluator.Reset(now, clearPendingSleepOutcome: true);
                _configStore.SaveHeuristicBaseline(_baselineTracker.State, now);
                _baselineLoadFailed = false;
                _lastBaselinePersistUtc = now;
            }
        }
        finally
        {
            _tickLock.Release();
        }

        AppendLog(
            ChangeActionType.HeuristicAdapted,
            target: "Reset Learning",
            prev: "Learned baselines, routines & wakelock trust",
            next: "Hardware-scaled cold-start priors",
            cmd: null,
            exitCode: null,
            succeeded: true,
            err: "App settings, manual game lists, persistent OS overrides, and history were preserved.",
            initiator: ChangeInitiator.User,
            nowUtc: now);
    }

    /// <summary>Re-initializes coordinator state to fresh just-installed defaults after SQLite/profile/log wipe.</summary>
    public async Task ResetToFactoryDefaultsAsync(DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        await _tickLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }
            bool hasSystemMits;
            lock (_stateLock)
            {
                hasSystemMits = _heuristicEvaluator.Mitigations.ActiveMitigations.Any(m => m.Kind.IsSystemChange());
            }
            if (hasSystemMits)
            {
                await RevertAllActiveMitigationsCoreAsync(now, saveMitigations: false).ConfigureAwait(false);
            }
            List<TemporaryMitigationRecord> unrevertedSystem;
            lock (_stateLock)
            {
                unrevertedSystem = _heuristicEvaluator.Mitigations.ActiveMitigations
                    .Where(m => m.Kind.IsSystemChange())
                    .ToList();
            }

            RestoreAutoSleepPowerPlanIfNeeded(now, ChangeInitiator.System);

            lock (_stateLock)
            {
                _powerController.ClearKeepAwakeHold();
                _isHeuristicHoldingAwake = false;
                _appliedHoldSignature = null;
                _planBeforeAutoSleepSwitch = null;
                _lastSuspendUtc = null;
                _lastResumeHandledUtc = null;

                _heuristicEvaluator.Mitigations.ActiveMitigations.Clear();
                foreach (var kept in unrevertedSystem)
                {
                    _heuristicEvaluator.Mitigations.ActiveMitigations.Add(kept);
                }
                _heuristicEvaluator.Mitigations.GhostWakeIncidents.Clear();
                _heuristicEvaluator.Mitigations.AlwaysAllowedKeys.Clear();
                _heuristicEvaluator.Mitigations.AlwaysAllowedAddedUtc.Clear();
                _heuristicEvaluator.Mitigations.WakelockHistory.Clear();
                _heuristicEvaluator.Reset(now, clearPendingSleepOutcome: true);
                _keepAwakeEvaluator.Reset(now, new KeepAwakeConfig());
                _autoSleepEvaluator.Reset(now);
                _settingsChanges.ClearPending();
                _historyRecorder.ClearPending();

                _baselineTracker.Reset(now);
                var freshSettings = new SleepControlSettings();
                var detected = _hardwareProfile is not null
                    ? MachineArchetypeDetector.Detect(_hardwareProfile)
                    : MachineArchetype.DesktopGamingWorkstation;
                freshSettings.DetectedArchetype = detected;
                freshSettings.ArchetypeOverride = MachineArchetype.Auto;
                MachineArchetypeSeeder.ApplyDefaults(freshSettings, _baselineTracker.State, detected);
                if (!string.IsNullOrWhiteSpace(_currentHardwareHash))
                {
                    _baselineTracker.State.HardwareCapabilityHash = _currentHardwareHash;
                }

                lock (_settingsGate)
                {
                    _settings = freshSettings;
                    _configStore.Save(freshSettings, now);
                }
                _configStore.SaveHeuristicBaseline(_baselineTracker.State, now);
                _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
                _baselineLoadFailed = false;
                _lastBaselinePersistUtc = now;
                _lastAppPruneUtc = now;
            }
        }
        finally
        {
            _tickLock.Release();
        }
        _onMitigationsChanged?.Invoke();
        _onChangeLogMutated?.Invoke();
    }

    public void ResetHeuristicBaseline(DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        lock (_stateLock)
        {
            _baselineTracker.Reset(now);
            _baselineTracker.State.Archetype = EffectiveArchetype;
            if (!string.IsNullOrWhiteSpace(_currentHardwareHash))
            {
                _baselineTracker.State.HardwareCapabilityHash = _currentHardwareHash;
            }
            _heuristicEvaluator.Reset(now, clearPendingSleepOutcome: true);
            _configStore.SaveHeuristicBaseline(_baselineTracker.State, now);
            _baselineLoadFailed = false;
            _lastBaselinePersistUtc = now;
        }
        AppendLog(
            ChangeActionType.HeuristicAdapted,
            target: "Reset Heuristic learned rolling baseline",
            prev: "Learned baseline",
            next: "Default (Warming Up)",
            cmd: null,
            exitCode: null,
            succeeded: true,
            err: "Cleared learned signal baselines and restored default weights.",
            initiator: ChangeInitiator.User,
            nowUtc: now);
    }

    /// <summary>Quietly overrides the machine archetype preset without wiping user App Care, habits, or undo history.</summary>
    public void SetArchetypeOverride(MachineArchetype overrideValue, DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        var prev = Settings.ArchetypeOverride;
        var resolved = overrideValue != MachineArchetype.Auto
            ? overrideValue
            : (Settings.DetectedArchetype != MachineArchetype.Auto
                ? Settings.DetectedArchetype
                : MachineArchetype.DesktopGamingWorkstation);

        // Acquire _stateLock BEFORE UpdateSettings (_settingsGate) to preserve _stateLock -> _settingsGate ordering.
        lock (_stateLock)
        {
            UpdateSettings(s =>
            {
                s.ArchetypeOverride = overrideValue;
                MachineArchetypeSeeder.ApplyDefaults(s, _baselineTracker.State, resolved);
            }, nowOverrideUtc: now);

            if (!_baselineLoadFailed)
            {
                _configStore.SaveHeuristicBaseline(_baselineTracker.State, now);
                _lastBaselinePersistUtc = now;
            }
        }

        if (prev != overrideValue)
        {
            AppendLog(
                ChangeActionType.SettingChanged,
                target: "Machine archetype preset",
                prev: MachineArchetypeDetector.FormatLabel(prev),
                next: MachineArchetypeDetector.FormatLabel(overrideValue),
                cmd: null,
                exitCode: null,
                succeeded: true,
                err: $"Applied {MachineArchetypeDetector.FormatLabel(resolved)} defaults while preserving learned habits.",
                initiator: ChangeInitiator.User,
                nowUtc: now);
        }
    }

    public string ExportLearnedProfileJson(DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        lock (_stateLock)
        {
            return _configStore.ExportLearnedProfileJson(_baselineTracker.State, now);
        }
    }

    public async Task<LearnedProfileImportResult> ImportLearnedProfileJsonAsync(
        string json,
        DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        LearnedProfileImportResult result;
        await _tickLock.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_stateLock)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(SleepControlCoordinator));
                }
                result = _configStore.ImportLearnedProfileJson(
                    json,
                    now,
                    _currentHardwareHash,
                    preserveLocalOutcomes: _baselineTracker.State.RecentDailyOutcomes,
                    preserveLocalLearningChanges: _baselineTracker.State.RecentLearningChanges);
                _baselineTracker.ReplaceState(result.Baseline, now);
                _baselineLoadFailed = false;
                _lastBaselinePersistUtc = now;
                _lastAppPruneUtc = now;
            }
        }
        finally
        {
            _tickLock.Release();
        }

        AppendLog(
            ChangeActionType.HeuristicAdapted,
            target: "Imported learned heuristic profile",
            prev: $"Schema v{result.SourceSchemaVersion}",
            next: $"Schema v{result.MigratedToVersion}",
            cmd: null,
            exitCode: null,
            succeeded: true,
            err: $"Imported learned profile (pruned {result.PrunedEntries} stale app entry/entries{(result.MaturitySoftenedForHardwareChange ? "; softened baseline maturity for current hardware" : string.Empty)}).",
            initiator: ChangeInitiator.User,
            nowUtc: now);
        return result;
    }

    public async Task ReloadFromStoreAsync(DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        await _tickLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            await RevertAllActiveMitigationsCoreAsync(now, saveMitigations: false).ConfigureAwait(false);
            List<TemporaryMitigationRecord> unrevertedSystem;
            lock (_stateLock)
            {
                unrevertedSystem = _heuristicEvaluator.Mitigations.ActiveMitigations
                    .Where(m => m.Kind.IsSystemChange())
                    .ToList();
            }
            RestoreAutoSleepPowerPlanIfNeeded(now, ChangeInitiator.System);

            lock (_stateLock)
            {
                lock (_settingsGate)
                {
                    _settings = _configStore.Load();
                }

                try
                {
                    var reloadedBaseline = _configStore.LoadHeuristicBaseline();
                    _baselineLoadFailed = false;
                    if (reloadedBaseline is not null)
                    {
                        _baselineTracker.ReplaceState(reloadedBaseline, now);
                        _lastBaselinePersistUtc = now;
                    }
                }
                catch (IOException ex)
                {
                    _baselineLoadFailed = true;
                    System.Diagnostics.Debug.WriteLine($"ReloadFromStoreAsync skipped baseline due to I/O lock: {ex.Message}");
                }

                var reloadedMitigations = _configStore.LoadHeuristicMitigations();
                _heuristicEvaluator.Mitigations.ActiveMitigations.Clear();
                _heuristicEvaluator.Mitigations.ActiveMitigations.AddRange(reloadedMitigations.ActiveMitigations);
                foreach (var kept in unrevertedSystem)
                {
                    var exists = _heuristicEvaluator.Mitigations.ActiveMitigations.Any(m =>
                        string.Equals(m.MitigationId, kept.MitigationId, StringComparison.OrdinalIgnoreCase)
                        || (m.Kind == kept.Kind && string.Equals(m.CanonicalKey, kept.CanonicalKey, StringComparison.OrdinalIgnoreCase)));
                    if (!exists)
                    {
                        _heuristicEvaluator.Mitigations.ActiveMitigations.Add(kept);
                    }
                }
                _heuristicEvaluator.Mitigations.GhostWakeIncidents.Clear();
                _heuristicEvaluator.Mitigations.GhostWakeIncidents.AddRange(reloadedMitigations.GhostWakeIncidents);
                _heuristicEvaluator.Mitigations.AlwaysAllowedKeys.Clear();
                foreach (var k in reloadedMitigations.AlwaysAllowedKeys)
                {
                    _heuristicEvaluator.Mitigations.AlwaysAllowedKeys.Add(k);
                }
                _heuristicEvaluator.Mitigations.AlwaysAllowedAddedUtc.Clear();
                foreach (var kv in reloadedMitigations.AlwaysAllowedAddedUtc)
                {
                    _heuristicEvaluator.Mitigations.AlwaysAllowedAddedUtc[kv.Key] = kv.Value;
                }
                _heuristicEvaluator.Mitigations.WakelockHistory.Clear();
                foreach (var kv in reloadedMitigations.WakelockHistory)
                {
                    _heuristicEvaluator.Mitigations.WakelockHistory[kv.Key] = kv.Value;
                }

                _powerController.ClearKeepAwakeHold();
                _isHeuristicHoldingAwake = false;
                _appliedHoldSignature = null;
                _planBeforeAutoSleepSwitch = null;
                _keepAwakeEvaluator.Reset(now, Settings.KeepAwake);
                _autoSleepEvaluator.Reset(now);
                _heuristicEvaluator.Reset(now);
                if (unrevertedSystem.Count > 0)
                {
                    _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
                }
            }
            ReconcileMitigationsOnStartup(now);
            if (Settings.Mode == SleepControlMode.KeepAwake)
            {
                EnsureHoldApplied();
            }
        }
        finally
        {
            _tickLock.Release();
        }
    }

    public async Task<bool> UndoHeuristicMitigationAsync(string mitigationId, DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        TemporaryMitigationRecord? removed;
        PowerCommandResult? cmdRes;
        await _tickLock.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return false;
                }
                removed = _heuristicEvaluator.UndoMitigation(mitigationId);
            }
            if (removed is null)
            {
                return false;
            }

            cmdRes = await RevertSystemMitigationAsync(removed).ConfigureAwait(false);
            if (removed.Kind.IsSystemChange() && !ShouldDropAfterRevert(removed, cmdRes))
            {
                lock (_stateLock)
                {
                    removed.State = MitigationState.Active;
                    _heuristicEvaluator.Mitigations.ActiveMitigations.Add(removed);
                    _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
                }
                LogFailedRevert(removed, cmdRes, "Undo mitigation", now);
                return false;
            }
            lock (_stateLock)
            {
                _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
                if (!_baselineLoadFailed)
                {
                    _configStore.SaveHeuristicBaseline(_baselineTracker.State, now);
                }
            }
        }
        finally
        {
            _tickLock.Release();
        }
        _onMitigationsChanged?.Invoke();

        AppendLog(
            ChangeActionType.HeuristicMitigationReverted,
            target: $"Reverted mitigation for {removed.TargetName}",
            prev: $"{removed.Kind} ({removed.State})",
            next: "RevertedByUser",
            cmd: cmdRes?.CommandText,
            exitCode: cmdRes?.ExitCode,
            succeeded: cmdRes?.Succeeded ?? true,
            err: cmdRes?.ErrorMessage,
            initiator: ChangeInitiator.User,
            nowUtc: now);
        return true;
    }

    public async Task<bool> ProbeHeuristicMitigationNowAsync(string mitigationId, DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        TemporaryMitigationRecord? rec;
        PowerCommandResult? cmdRes;
        await _tickLock.WaitAsync().ConfigureAwait(false);
        try
        {
            DateTimeOffset prevExpires;
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return false;
                }
                rec = _heuristicEvaluator.StartProbeNow(mitigationId, now, Settings.Heuristic);
                if (rec is null)
                {
                    return false;
                }
                prevExpires = rec.ExpiresUtc;
            }

            cmdRes = await RevertSystemMitigationAsync(rec).ConfigureAwait(false);
            if (cmdRes is { Succeeded: false })
            {
                lock (_stateLock)
                {
                    rec.State = MitigationState.Active;
                    rec.ProbeStartedUtc = null;
                    rec.ProbeEndsUtc = null;
                    rec.RevertFailureCount++;
                    rec.ExpiresUtc = prevExpires > now ? prevExpires : now.AddHours(Math.Clamp(Settings.Heuristic.MitigationTtlHours, 1, 168));
                    _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
                }
                LogFailedRevert(rec, cmdRes, "Manual probe", now);
                return false;
            }
            lock (_stateLock)
            {
                _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
            }
        }
        finally
        {
            _tickLock.Release();
        }
        _onMitigationsChanged?.Invoke();

        AppendLog(
            ChangeActionType.HeuristicProbeCompleted,
            target: $"Started manual probe for {rec.TargetName}",
            prev: "Active",
            next: $"Probing ({Settings.Heuristic.MitigationProbeWindowMinutes}m)",
            cmd: cmdRes?.CommandText,
            exitCode: cmdRes?.ExitCode,
            succeeded: cmdRes?.Succeeded ?? true,
            err: cmdRes?.ErrorMessage,
            initiator: ChangeInitiator.User,
            nowUtc: now);
        return true;
    }

    public async Task<bool> AlwaysAllowHeuristicTargetAsync(string mitigationIdOrKey, DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        List<TemporaryMitigationRecord> actuallyRemoved = [];
        await _tickLock.WaitAsync().ConfigureAwait(false);
        try
        {
            List<TemporaryMitigationRecord> removed;
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return false;
                }
                var byId = _heuristicEvaluator.Mitigations.ActiveMitigations
                    .FirstOrDefault(m => string.Equals(m.MitigationId, mitigationIdOrKey, StringComparison.OrdinalIgnoreCase));
                var targetKey = !string.IsNullOrWhiteSpace(byId?.CanonicalKey) ? byId!.CanonicalKey : mitigationIdOrKey;
                removed = _heuristicEvaluator.MarkAlwaysAllowed(targetKey, now).ToList();
            }
            foreach (var r in removed)
            {
                var cmdRes = await RevertSystemMitigationAsync(r).ConfigureAwait(false);
                if (r.Kind.IsSystemChange() && !ShouldDropAfterRevert(r, cmdRes))
                {
                    lock (_stateLock)
                    {
                        r.State = MitigationState.Active;
                        _heuristicEvaluator.Mitigations.ActiveMitigations.Add(r);
                    }
                    LogFailedRevert(r, cmdRes, "Always allow target", now);
                    continue;
                }
                actuallyRemoved.Add(r);
            }
            lock (_stateLock)
            {
                _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
            }
        }
        finally
        {
            _tickLock.Release();
        }

        foreach (var r in actuallyRemoved)
        {
            if (!string.IsNullOrWhiteSpace(r.CanonicalKey))
            {
                var entity = _store.GetEntityByCanonicalKey(r.CanonicalKey, includeInstances: false);
                if (entity is not null && entity.Status != EntityStatus.Allowed)
                {
                    var oldStatus = entity.Status;
                    entity.Status = EntityStatus.Allowed;
                    entity.IsManaged = true;
                    entity.IsDrifted = false;
                    entity.DesiredOverrideTypes = PowerRequestTypeFlags.None;
                    _store.UpsertEntity(entity);
                    AppendLog(
                        ChangeActionType.EntityStatusChanged,
                        target: $"{entity.CanonicalName} (Blockers & Overrides)",
                        prev: oldStatus.ToString(),
                        next: EntityStatus.Allowed.ToString(),
                        cmd: null,
                        exitCode: null,
                        succeeded: true,
                        err: null,
                        initiator: ChangeInitiator.User,
                        nowUtc: now);
                }
            }

            AppendLogWithKey(
                ChangeActionType.HeuristicMitigationReverted,
                settingKey: !string.IsNullOrWhiteSpace(r.CanonicalKey)
                    ? $"rev:{HeuristicBaselineTracker.BuildAlwaysAllowKey(r.CanonicalKey)}"
                    : null,
                target: $"Always Allow enabled for {r.TargetName}",
                prev: r.Kind.ToString(),
                next: "AlwaysAllowed",
                initiator: ChangeInitiator.User,
                nowUtc: now);
        }

        if (actuallyRemoved.Count > 0)
        {
            _onMitigationsChanged?.Invoke();
        }
        return actuallyRemoved.Count > 0;
    }

    public bool RemoveAlwaysAllowedKey(string? canonicalKey, string? canonicalName, DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        lock (_stateLock)
        {
            var changed = _heuristicEvaluator.RemoveAlwaysAllowedKey(canonicalKey, canonicalName);
            if (changed)
            {
                _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
            }
            return changed;
        }
    }

    public void StartKeepAwake(
        int? presetDurationMinutes,
        ChangeInitiator initiator = ChangeInitiator.User,
        string? reason = null,
        DateTimeOffset? nowOverrideUtc = null)
    {
        if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0)
        {
            return;
        }
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        lock (_settingsGate)
        {
            if (presetDurationMinutes is > 0 or 0)
            {
                var next = SleepControlConfigStore.Clone(_settings);
                if (presetDurationMinutes is > 0)
                {
                    next.KeepAwake.TimerEnabled = true;
                    next.KeepAwake.TimerKind = KeepAwakeTimerKind.Duration;
                    next.KeepAwake.TimerDurationMinutes = presetDurationMinutes.Value;
                }
                else
                {
                    next.KeepAwake.TimerEnabled = false;
                }
                _settings = next;
            }
        }

        StartKeepAwakeInternal(
            presetDurationMinutes,
            initiator,
            reason ?? BuildKeepAwakeStartDescription(presetDurationMinutes),
            now);
    }

    public void ExtendKeepAwakeTimer(int addMinutes, DateTimeOffset? nowOverrideUtc = null)
    {
        if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0)
        {
            return;
        }
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        lock (_stateLock)
        {
            lock (_settingsGate)
            {
                var next = SleepControlConfigStore.Clone(_settings);
                next.KeepAwake.TimerEnabled = true;
                next.KeepAwake.TimerKind = KeepAwakeTimerKind.Duration;
                next.KeepAwake.TimerDurationMinutes = Math.Max(1, next.KeepAwake.TimerDurationMinutes + addMinutes);
                _settings = next;
            }
            _keepAwakeEvaluator.ExtendTimer(TimeSpan.FromMinutes(addMinutes), now);
        }
        SaveSettings(now);
    }

    public void DelayAutoSleep(int addMinutes, DateTimeOffset? nowOverrideUtc = null)
    {
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        lock (_stateLock)
        {
            _autoSleepEvaluator.DelaySleep(TimeSpan.FromMinutes(addMinutes), now);
        }
        AppendLog(
            ChangeActionType.PowerActionCancelled,
            target: $"Auto-Sleep Guard (+{addMinutes}m delay)",
            prev: Settings.Mode.ToString(),
            next: $"Delayed +{addMinutes}m",
            cmd: null,
            exitCode: null,
            succeeded: true,
            err: $"User delayed Auto-Sleep by {addMinutes} minutes.",
            initiator: ChangeInitiator.User,
            nowUtc: now);
    }

    public void UpdateSettings(
        Action<SleepControlSettings> mutator,
        bool resetKeepAwakeTimerIfRunning = false,
        DateTimeOffset? nowOverrideUtc = null)
    {
        if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0)
        {
            return;
        }
        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        lock (_settingsGate)
        {
            var current = _settings;
            var next = SleepControlConfigStore.Clone(current);
            var prevShared = CaptureSharedPolicy(next);
            var prevHeuristic = CaptureSharedPolicy(next.Heuristic);
            var prevAutoSleep = CaptureSharedPolicy(next.AutoSleep);
            var prevStartupBehavior = next.StartupBehavior;
            var prevStartupMode = next.KeepAwake.StartupMode;

            mutator(next);

            var nextShared = CaptureSharedPolicy(next);
            var nextHeuristic = CaptureSharedPolicy(next.Heuristic);
            var nextAutoSleep = CaptureSharedPolicy(next.AutoSleep);

            if (nextShared != prevShared)
            {
                next.ClampPresenceAndMedia();
                next.SyncSharedPolicyToModes();
            }
            else if (nextHeuristic != prevHeuristic)
            {
                next.PullSharedPolicyFromHeuristic();
            }
            else if (nextAutoSleep != prevAutoSleep)
            {
                next.PullSharedPolicyFromAutoSleep();
            }

            if (next.StartupBehavior != prevStartupBehavior)
            {
                next.KeepAwake.StartupMode = next.StartupBehavior switch
                {
                    StartupBehavior.StartKeepAwakePreset => StartupKeepAwakeMode.AutoStartKeepAwake,
                    StartupBehavior.StartHeuristic => StartupKeepAwakeMode.RestoreHeuristic,
                    _ => StartupKeepAwakeMode.AlwaysMonitorOnly
                };
            }
            else if (next.KeepAwake.StartupMode != prevStartupMode)
            {
                next.StartupBehavior = next.KeepAwake.StartupMode switch
                {
                    StartupKeepAwakeMode.AutoStartKeepAwake => StartupBehavior.StartKeepAwakePreset,
                    StartupKeepAwakeMode.RestoreHeuristic => StartupBehavior.StartHeuristic,
                    _ => StartupBehavior.ResumeLastMode
                };
            }

            var before = SettingsChangeTracker.Flatten(current);
            _settings = next;
            _configStore.Save(next, now);
            _settingsChanges.Record(before, SettingsChangeTracker.Flatten(next), now);
        }

        if (!Settings.Heuristic.EnableTemporarySystemMitigations)
        {
            if (TeardownTemporarySystemMitigationsSync(now, ChangeInitiator.User, "Temporary system mitigations disabled by user"))
            {
                lock (_stateLock)
                {
                    _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
                }
            }
        }

        if (Settings.Mode == SleepControlMode.KeepAwake)
        {
            if (resetKeepAwakeTimerIfRunning)
            {
                lock (_stateLock)
                {
                    _keepAwakeEvaluator.Reset(now, Settings.KeepAwake);
                }
            }
            EnsureHoldApplied();
        }
    }

    /// <summary>Persists the current settings object; under the gate so a stale copy can never overwrite a newer one.</summary>
    private void SaveSettings(DateTimeOffset nowUtc)
    {
        lock (_settingsGate)
        {
            _configStore.Save(_settings, nowUtc);
        }
    }

    public IReadOnlyList<string> GetNetworkAdapterNames() => _telemetry.GetNetworkAdapterNames();
    public IReadOnlyList<string> GetRunningProcessNames() => _telemetry.GetRunningProcessNames();

    public async Task<bool> ExecuteQuickPowerActionAsync(
        PowerCompletionAction action,
        ChangeInitiator initiator = ChangeInitiator.User,
        DateTimeOffset? nowOverrideUtc = null)
    {
        if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0)
        {
            return false;
        }

        var now = nowOverrideUtc ?? DateTimeOffset.UtcNow;
        var isDestructive = IsDestructivePowerAction(action);
        var needsConfirmation = action is PowerCompletionAction.Sleep
            or PowerCompletionAction.Hibernate
            or PowerCompletionAction.ShutDown
            or PowerCompletionAction.Restart
            or PowerCompletionAction.LogOff;

        // Do not stack multiple modeless countdowns or disturb active holds on duplicate triggers.
        if (needsConfirmation && _countdownPrompter is not null && Volatile.Read(ref _promptActive) != 0)
        {
            return false;
        }

        bool needsRelease;
        lock (_stateLock)
        {
            needsRelease = Settings.Mode != SleepControlMode.MonitorOnly || _isHeuristicHoldingAwake;
        }
        if (needsRelease)
        {
            ActivateMonitorOnlyInternal(initiator, $"Released {Settings.Mode} before {action}", now);
        }
        else
        {
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return false;
                }
                _powerController.ClearKeepAwakeHold();
                _appliedHoldSignature = null;
                _isHeuristicHoldingAwake = false;
                lock (_settingsGate)
                {
                    Settings.Mode = SleepControlMode.MonitorOnly;
                }
            }
            SaveSettings(now);
        }

        if (needsConfirmation && _countdownPrompter is null && isDestructive)
        {
            AppendLog(
                ChangeActionType.PowerActionCancelled,
                target: $"Quick action: {action}",
                prev: Settings.Mode.ToString(),
                next: "Blocked",
                cmd: null,
                exitCode: null,
                succeeded: false,
                err: "Destructive power action blocked: no cancelable countdown prompter available.",
                initiator: initiator,
                nowUtc: now);
            return false;
        }

        if (needsConfirmation && _countdownPrompter is not null)
        {
            var configuredSeconds = Math.Clamp(Settings.PowerActionCountdownSeconds, 3, 60);
            var countdownSeconds = isDestructive
                ? Math.Max(configuredSeconds, DestructiveMinimumCountdownSeconds)
                : configuredSeconds;
            var outcome = await PromptUserAsync(new PowerActionCountdownRequest(
                Headline: $"{FormatActionVerb(action)} Confirmation",
                ActionLabel: FormatActionVerb(action),
                Reason: "Quick Power Action requested. Keep Awake holds have been released.",
                CountdownSeconds: countdownSeconds,
                AllowDelay: false,
                Action: action)).ConfigureAwait(false);

            if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0 || Settings.Mode != SleepControlMode.MonitorOnly)
            {
                return false;
            }

            if (outcome != CountdownOutcome.Confirmed)
            {
                AppendLog(
                    ChangeActionType.PowerActionCancelled,
                    target: $"Quick action: {action}",
                    prev: Settings.Mode.ToString(),
                    next: "Cancelled",
                    cmd: null,
                    exitCode: null,
                    succeeded: true,
                    err: "Cancelled by user during countdown.",
                    initiator: initiator,
                    nowUtc: now);
                if (!_disposed)
                {
                    await TickAsync(now).ConfigureAwait(false);
                }
                return false;
            }
        }

        if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0 || Settings.Mode != SleepControlMode.MonitorOnly)
        {
            return false;
        }

        CloseOpenViolationsForPowerAction(action, now);
        var result = _powerController.ExecutePowerAction(action);
        _lastCommandText = result.CommandText;
        AppendLog(
            ChangeActionType.PowerActionExecuted,
            target: $"Quick action: {action}",
            prev: null,
            next: action.ToString(),
            cmd: result.CommandText,
            exitCode: result.ExitCode,
            succeeded: result.Succeeded,
            err: result.ErrorMessage,
            initiator: initiator,
            nowUtc: now);

        if (!_disposed)
        {
            await TickAsync(now).ConfigureAwait(false);
        }
        return result.Succeeded;
    }

    /// <summary>Writes settings edits to the change log once they've settled (or now, with <paramref name="force"/>).</summary>
    public void FlushSettingChanges(DateTimeOffset nowUtc, bool force = false)
    {
        var settled = _settingsChanges.TakeSettled(nowUtc, force);
        if (settled.Count == 0)
        {
            return;
        }

        try
        {
            foreach (var (path, oldValue, newValue) in settled)
            {
                _store.AppendChangeLog(new ChangeLogEntry
                {
                    TimestampUtc = nowUtc,
                    ActionType = ChangeActionType.SettingChanged,
                    SettingKey = path,
                    TargetDescription = SettingsChangeTracker.FriendlyName(path),
                    PreviousValue = oldValue,
                    NewValue = newValue,
                    Succeeded = true,
                    Initiator = ChangeInitiator.User
                });
            }
        }
        catch
        {
            // Never let change logging disturb sleep control
        }

        _onChangeLogMutated?.Invoke();
    }

    public async Task<SleepControlLiveState> TickAsync(DateTimeOffset nowUtc)
    {
        if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0)
        {
            return LatestState!;
        }

        FlushSettingChanges(nowUtc);
        if (_isPromptOpen)
        {
            return LatestState!;
        }

        if (!await _tickLock.WaitAsync(0).ConfigureAwait(false))
        {
            return LatestState!;
        }

        try
        {
            if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0)
            {
                return LatestState!;
            }
            if (Settings.Mode == SleepControlMode.KeepAwake)
            {
                EnsureHoldApplied();
            }

            var extReqs = _externalRequestsProvider();
            var activePlan = _activePlanProvider();
            var pollAudio = Settings.Mode is SleepControlMode.AutoSleep or SleepControlMode.Heuristic || PollMediaPreview || PollHeuristicPreview;
            var pollFs = Settings.Mode is SleepControlMode.AutoSleep or SleepControlMode.Heuristic || PollMediaPreview || PollHeuristicPreview;
            var pollResources = Settings.Mode == SleepControlMode.Heuristic || PollHeuristicPreview;
            var pollGame = Settings.Mode is SleepControlMode.AutoSleep or SleepControlMode.Heuristic || PollMediaPreview || PollHeuristicPreview;
            var pollRdp = Settings.Mode is SleepControlMode.AutoSleep or SleepControlMode.Heuristic || PollMediaPreview || PollHeuristicPreview;

            var jitterPx = Settings.Mode == SleepControlMode.Heuristic
                ? Settings.Heuristic.MouseJitterTolerancePx
                : Settings.AutoSleep.MouseJitterTolerancePx;
            var altTabGraceSec = Settings.Mode == SleepControlMode.Heuristic
                ? Settings.Heuristic.GameAltTabGraceSeconds
                : Settings.AutoSleep.GameAltTabGraceSeconds;

            var telemetry = _telemetry.Sample(
                mouseJitterTolerancePx: jitterPx,
                pollXInput: Settings.Mode == SleepControlMode.Heuristic || Settings.AutoSleep.RespectXInputControllers,
                includeProcesses: Settings.Mode == SleepControlMode.KeepAwake && Settings.KeepAwake.ProcessRuleEnabled,
                pollAudioPlayback: pollAudio,
                pollFullscreen: pollFs,
                pollSystemResources: pollResources,
                activeExternalRequests: extReqs,
                activePlan: activePlan,
                pollGameDetection: pollGame,
                gameFilters: Settings.GameFilters,
                gameAltTabGraceSeconds: altTabGraceSec,
                pollRemoteSession: pollRdp);

            KeepAwakeEvaluationResult? keepAwakeEval = null;
            AutoSleepEvaluationResult? autoSleepEval = null;
            HeuristicEvaluationResult? heuristicEval = null;

            if (Settings.Mode == SleepControlMode.KeepAwake)
            {
                lock (_stateLock)
                {
                    keepAwakeEval = _keepAwakeEvaluator.Evaluate(Settings.KeepAwake, telemetry, nowUtc);
                }
                if (keepAwakeEval.ShouldRelease)
                {
                    await HandleKeepAwakeCompletionAsync(keepAwakeEval, nowUtc).ConfigureAwait(false);
                }
            }
            else if (Settings.Mode == SleepControlMode.AutoSleep)
            {
                lock (_stateLock)
                {
                    autoSleepEval = _autoSleepEvaluator.Evaluate(Settings.AutoSleep, telemetry, nowUtc);
                }
                await HandleAutoSleepEvaluationAsync(autoSleepEval, telemetry, nowUtc).ConfigureAwait(false);
            }
            else if (Settings.Mode == SleepControlMode.Heuristic)
            {
                var isS0ix = _powerController.IsModernStandbyS0ix();
                var isHibAvail = _powerController.IsHibernateAvailable();
                lock (_stateLock)
                {
                    if (_disposed || Settings.Mode != SleepControlMode.Heuristic)
                    {
                        return LatestState!;
                    }
                    heuristicEval = _heuristicEvaluator.Evaluate(
                        Settings.Heuristic,
                        telemetry,
                        nowUtc,
                        isS0ix,
                        isHibAvail);
                }
                await HandleHeuristicEvaluationAsync(heuristicEval, nowUtc, telemetry.IsOnBattery, telemetry.GameDetection?.ProcessName).ConfigureAwait(false);
                try
                {
                    bool holding;
                    lock (_stateLock) { holding = _isHeuristicHoldingAwake; }
                    _historyRecorder.Observe(heuristicEval, holding, nowUtc);
                }
                catch (Exception ex)
                {
                    // The chart's history is a nicety; never let a database hiccup disturb sleep control.
                    System.Diagnostics.Debug.WriteLine($"Heuristic history write failed: {ex.Message}");
                }
                if (Settings.Heuristic.KeepDecisionLog && _decisionLog is not null)
                {
                    try
                    {
                        _decisionLog.ObserveTick(telemetry, heuristicEval, nowUtc);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Decision log write failed: {ex.Message}");
                    }
                }
            }

            var previousLive = LatestState;
            string kaDetails;
            string asDetails;
            string hDetails;
            OutcomeWindowSummary? sevenDayOutcomes;
            LearningConfidenceInfo? learningConfidence;
            if (LiveUiActive || previousLive is null)
            {
                var execSummary = _powerController.CurrentExecutionStateSummary;
                var shutdownBlockActive = _powerController.IsShutdownBlockActive;
                var shutdownBlockReason = _powerController.ShutdownBlockReason;
                var isHibAvail = _powerController.IsHibernateAvailable();
                var isS0ix = _powerController.IsModernStandbyS0ix();
                var currentSettings = Settings;
                string lastCmd;
                lock (_stateLock)
                {
                    lastCmd = _lastCommandText;
                    sevenDayOutcomes = _baselineTracker.GetSevenDayOutcomeSummary(nowUtc);
                    learningConfidence = _baselineTracker.GetLearningConfidence(
                        heuristicEval?.ActiveActivities ?? ActivityFlags.Normal,
                        nowUtc);

                    hDetails = SleepControlTechnicalDetailsFormatter.BuildHeuristicDetails(
                        currentSettings,
                        telemetry,
                        heuristicEval,
                        _baselineTracker,
                        execSummary,
                        lastCmd,
                        isHibAvail,
                        isS0ix,
                        sevenDayOutcomes,
                        learningConfidence,
                        _heuristicEvaluator.LastUnifiedPosterior);
                }

                kaDetails = SleepControlTechnicalDetailsFormatter.BuildKeepAwakeDetails(
                    currentSettings,
                    telemetry,
                    keepAwakeEval,
                    execSummary,
                    shutdownBlockActive,
                    shutdownBlockReason,
                    lastCmd);

                asDetails = SleepControlTechnicalDetailsFormatter.BuildAutoSleepDetails(
                    currentSettings,
                    telemetry,
                    autoSleepEval,
                    lastCmd);
            }
            else
            {
                kaDetails = previousLive.KeepAwakeTechnicalDetails;
                asDetails = previousLive.AutoSleepTechnicalDetails;
                hDetails = previousLive.HeuristicTechnicalDetails;
                sevenDayOutcomes = previousLive.SevenDayOutcomes;
                learningConfidence = previousLive.LearningConfidence;
            }

            var live = new SleepControlLiveState(
                Mode: Settings.Mode,
                Settings: Settings,
                Telemetry: telemetry,
                KeepAwakeEval: keepAwakeEval,
                AutoSleepEval: autoSleepEval,
                HeuristicEval: heuristicEval,
                ExecutionStateSummary: _powerController.CurrentExecutionStateSummary,
                IsShutdownBlockActive: _powerController.IsShutdownBlockActive,
                ShutdownBlockReason: _powerController.ShutdownBlockReason,
                LastCommandText: _lastCommandText,
                KeepAwakeTechnicalDetails: kaDetails,
                AutoSleepTechnicalDetails: asDetails,
                HeuristicTechnicalDetails: hDetails,
                SevenDayOutcomes: sevenDayOutcomes,
                LearningConfidence: learningConfidence);

            LatestState = live;
            StateChanged?.Invoke(this, live);
            return live;
        }
        finally
        {
            _tickLock.Release();
        }
    }

    private async Task<CountdownOutcome> PromptUserAsync(PowerActionCountdownRequest request)
    {
        if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0)
        {
            return CountdownOutcome.Cancelled;
        }
        if (_countdownPrompter is null)
        {
            return CountdownOutcome.Confirmed;
        }
        if (Interlocked.CompareExchange(ref _promptActive, 1, 0) != 0)
        {
            return CountdownOutcome.Cancelled;
        }

        var cancelTcs = new TaskCompletionSource<CountdownOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_promptGate)
        {
            _activePromptCancelTcs = cancelTcs;
        }
        _isPromptOpen = true;
        try
        {
            if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0)
            {
                return CountdownOutcome.Cancelled;
            }
            var promptTask = _countdownPrompter(request);
            var completed = await Task.WhenAny(promptTask, cancelTcs.Task).ConfigureAwait(false);
            if (ReferenceEquals(completed, cancelTcs.Task))
            {
                _ = promptTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            return await completed.ConfigureAwait(false);
        }
        finally
        {
            lock (_promptGate)
            {
                if (ReferenceEquals(_activePromptCancelTcs, cancelTcs))
                {
                    _activePromptCancelTcs = null;
                }
            }
            _isPromptOpen = false;
            Interlocked.Exchange(ref _promptActive, 0);
        }
    }

    private void StartKeepAwakeInternal(int? presetDurationMinutes, ChangeInitiator initiator, string targetDesc, DateTimeOffset nowUtc)
    {
        if (_disposed)
        {
            return;
        }
        SleepControlMode prevMode;
        lock (_stateLock)
        {
            prevMode = Settings.Mode;
            lock (_settingsGate) Settings.Mode = SleepControlMode.KeepAwake;
            _isHeuristicHoldingAwake = false;
            _appliedHoldSignature = null;
            _keepAwakeEvaluator.Reset(nowUtc, Settings.KeepAwake, presetDurationMinutes);
        }
        if (prevMode == SleepControlMode.AutoSleep)
        {
            RestoreAutoSleepPowerPlanIfNeeded(nowUtc, initiator);
        }
        else if (prevMode == SleepControlMode.Heuristic)
        {
            DisarmHeuristicLog(nowUtc, initiator, "Switched to Keep Awake", null, SleepControlMode.KeepAwake);
        }

        var cmdResult = EnsureHoldApplied();
        SaveSettings(nowUtc);

        AppendLog(
            ChangeActionType.KeepAwakeStarted,
            target: targetDesc,
            prev: prevMode.ToString(),
            next: "KeepAwake",
            cmd: cmdResult.CommandText,
            exitCode: cmdResult.ExitCode,
            succeeded: cmdResult.Succeeded,
            err: cmdResult.ErrorMessage,
            initiator: initiator,
            nowUtc: nowUtc);
    }

    private void ActivateMonitorOnlyInternal(ChangeInitiator initiator, string targetDesc, DateTimeOffset nowUtc)
    {
        if (_disposed)
        {
            return;
        }
        SleepControlMode prevMode;
        PowerCommandResult clearRes;
        lock (_stateLock)
        {
            prevMode = Settings.Mode;
            clearRes = _powerController.ClearKeepAwakeHold();
            _appliedHoldSignature = null;
            _isHeuristicHoldingAwake = false;
            _lastCommandText = clearRes.CommandText;
            lock (_settingsGate) Settings.Mode = SleepControlMode.MonitorOnly;
        }

        if (prevMode == SleepControlMode.AutoSleep)
        {
            RestoreAutoSleepPowerPlanIfNeeded(nowUtc, initiator);
        }

        SaveSettings(nowUtc);

        if (prevMode == SleepControlMode.KeepAwake)
        {
            AppendLog(
                ChangeActionType.KeepAwakeStopped,
                target: targetDesc,
                prev: "KeepAwake",
                next: "MonitorOnly",
                cmd: clearRes.CommandText,
                exitCode: clearRes.ExitCode,
                succeeded: clearRes.Succeeded,
                err: clearRes.ErrorMessage,
                initiator: initiator,
                nowUtc: nowUtc);
        }
        else if (prevMode == SleepControlMode.AutoSleep)
        {
            AppendLog(
                ChangeActionType.AutoSleepDisarmed,
                target: targetDesc,
                prev: "AutoSleep",
                next: "MonitorOnly",
                cmd: clearRes.CommandText,
                exitCode: clearRes.ExitCode,
                succeeded: clearRes.Succeeded,
                err: clearRes.ErrorMessage,
                initiator: initiator,
                nowUtc: nowUtc);
        }
        else if (prevMode == SleepControlMode.Heuristic)
        {
            DisarmHeuristicLog(nowUtc, initiator, targetDesc, clearRes);
        }
    }

    private void ArmAutoSleepInternal(ChangeInitiator initiator, string targetDesc, DateTimeOffset nowUtc)
    {
        if (_disposed)
        {
            return;
        }
        var activeGuid = _activePlanProvider()?.SchemeGuid;
        SleepControlMode prevMode;
        PowerCommandResult clearRes;
        lock (_stateLock)
        {
            prevMode = Settings.Mode;
            clearRes = _powerController.ClearKeepAwakeHold();
            _appliedHoldSignature = null;
            _isHeuristicHoldingAwake = false;
            lock (_settingsGate) Settings.Mode = SleepControlMode.AutoSleep;
            _planBeforeAutoSleepSwitch = activeGuid;
            _autoSleepEvaluator.Reset(nowUtc);
        }

        if (prevMode == SleepControlMode.KeepAwake)
        {
            AppendLog(
                ChangeActionType.KeepAwakeStopped,
                target: "Stopped Keep Awake when switching to Auto-Sleep Guard",
                prev: "KeepAwake",
                next: "AutoSleep",
                cmd: clearRes.CommandText,
                exitCode: clearRes.ExitCode,
                succeeded: clearRes.Succeeded,
                err: clearRes.ErrorMessage,
                initiator: initiator,
                nowUtc: nowUtc);
        }
        else if (prevMode == SleepControlMode.Heuristic)
        {
            DisarmHeuristicLog(nowUtc, initiator, "Disarmed Heuristic when switching to Auto-Sleep Guard", clearRes, SleepControlMode.AutoSleep);
        }

        SaveSettings(nowUtc);

        AppendLog(
            ChangeActionType.AutoSleepArmed,
            target: targetDesc,
            prev: prevMode.ToString(),
            next: "AutoSleep",
            cmd: null,
            exitCode: null,
            succeeded: true,
            err: null,
            initiator: initiator,
            nowUtc: nowUtc);
    }

    private void ArmHeuristicInternal(ChangeInitiator initiator, string targetDesc, DateTimeOffset nowUtc)
    {
        if (_disposed)
        {
            return;
        }
        SleepControlMode prevMode;
        PowerCommandResult clearRes;
        lock (_stateLock)
        {
            prevMode = Settings.Mode;
            clearRes = _powerController.ClearKeepAwakeHold();
            _appliedHoldSignature = null;
            _isHeuristicHoldingAwake = false;
            lock (_settingsGate) Settings.Mode = SleepControlMode.Heuristic;
            _heuristicEvaluator.Reset(nowUtc);
        }

        if (prevMode == SleepControlMode.KeepAwake)
        {
            AppendLog(
                ChangeActionType.KeepAwakeStopped,
                target: "Stopped Keep Awake when switching to Heuristic Auto-Sleep",
                prev: "KeepAwake",
                next: "Heuristic",
                cmd: clearRes.CommandText,
                exitCode: clearRes.ExitCode,
                succeeded: clearRes.Succeeded,
                err: clearRes.ErrorMessage,
                initiator: initiator,
                nowUtc: nowUtc);
        }
        else if (prevMode == SleepControlMode.AutoSleep)
        {
            RestoreAutoSleepPowerPlanIfNeeded(nowUtc, initiator);
            AppendLog(
                ChangeActionType.AutoSleepDisarmed,
                target: "Disarmed Auto-Sleep Guard when switching to Heuristic Auto-Sleep",
                prev: "AutoSleep",
                next: "Heuristic",
                cmd: clearRes.CommandText,
                exitCode: clearRes.ExitCode,
                succeeded: clearRes.Succeeded,
                err: clearRes.ErrorMessage,
                initiator: initiator,
                nowUtc: nowUtc);
        }

        SaveSettings(nowUtc);

        AppendLog(
            ChangeActionType.HeuristicArmed,
            target: targetDesc,
            prev: prevMode.ToString(),
            next: "Heuristic",
            cmd: null,
            exitCode: null,
            succeeded: true,
            err: null,
            initiator: initiator,
            nowUtc: nowUtc);
    }

    private void DisarmHeuristicLog(
        DateTimeOffset nowUtc,
        ChangeInitiator initiator,
        string targetDesc,
        PowerCommandResult? clearRes,
        SleepControlMode? nextMode = null)
    {
        lock (_stateLock)
        {
            _isHeuristicHoldingAwake = false;
        }
        TeardownTemporarySystemMitigationsSync(nowUtc, initiator, "Heuristic mode disarmed");
        lock (_stateLock)
        {
            if (!_baselineLoadFailed)
            {
                _configStore.SaveHeuristicBaseline(_baselineTracker.State, nowUtc);
                _lastBaselinePersistUtc = nowUtc;
            }
            _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, nowUtc);
        }
        AppendLog(
            ChangeActionType.HeuristicDisarmed,
            target: targetDesc,
            prev: "Heuristic",
            next: (nextMode ?? Settings.Mode).ToString(),
            cmd: clearRes?.CommandText,
            exitCode: clearRes?.ExitCode,
            succeeded: clearRes?.Succeeded ?? true,
            err: clearRes?.ErrorMessage,
            initiator: initiator,
            nowUtc: nowUtc);
    }

    private PowerCommandResult EnsureHoldApplied()
    {
        lock (_stateLock)
        {
            if (_disposed || Settings.Mode != SleepControlMode.KeepAwake)
            {
                return new PowerCommandResult(true, _lastCommandText);
            }

            var sig = (Settings.KeepAwake.BlockSleep, Settings.KeepAwake.BlockDisplay, Settings.KeepAwake.BlockInteractiveShutdown);
            if (_appliedHoldSignature == sig)
            {
                return new PowerCommandResult(true, _lastCommandText);
            }

            var res = _powerController.ApplyKeepAwakeHold(
                sig.BlockSleep,
                sig.BlockDisplay,
                sig.BlockInteractiveShutdown,
                "WakeGuard Keep Awake is active");
            _appliedHoldSignature = sig;
            _lastCommandText = res.CommandText;
            return res;
        }
    }

    private async Task HandleKeepAwakeCompletionAsync(KeepAwakeEvaluationResult eval, DateTimeOffset nowUtc)
    {
        PowerCommandResult clearRes;
        lock (_stateLock)
        {
            clearRes = _powerController.ClearKeepAwakeHold();
            _appliedHoldSignature = null;
            _lastCommandText = clearRes.CommandText;
        }

        var completion = Settings.KeepAwake.CompletionAction;
        var nextModeName = completion switch
        {
            PowerCompletionAction.SwitchToAutoSleep => "AutoSleep",
            PowerCompletionAction.SwitchToHeuristic => "Heuristic",
            _ => "MonitorOnly"
        };
        AppendLog(
            ChangeActionType.KeepAwakeCompleted,
            target: $"Keep Awake rules met ({completion})",
            prev: "KeepAwake",
            next: nextModeName,
            cmd: clearRes.CommandText,
            exitCode: clearRes.ExitCode,
            succeeded: clearRes.Succeeded,
            err: eval.HoldingExplanationText,
            initiator: ChangeInitiator.System,
            nowUtc: nowUtc);

        if (completion == PowerCompletionAction.SwitchToAutoSleep)
        {
            ArmAutoSleepInternal(ChangeInitiator.System, "Auto-switched to Auto-Sleep Guard after Keep Awake completed", nowUtc);
            return;
        }

        if (completion == PowerCompletionAction.SwitchToHeuristic)
        {
            ArmHeuristicInternal(ChangeInitiator.System, "Returned to Heuristic Auto-Sleep after Keep Awake completed", nowUtc);
            return;
        }

        lock (_settingsGate) Settings.Mode = SleepControlMode.MonitorOnly;
        SaveSettings(nowUtc);

        if (completion == PowerCompletionAction.MonitorOnly)
        {
            return;
        }

        var isDestructive = IsDestructivePowerAction(completion);
        var needsCountdown = completion is PowerCompletionAction.Sleep
            or PowerCompletionAction.Hibernate
            or PowerCompletionAction.ShutDown
            or PowerCompletionAction.Restart
            or PowerCompletionAction.LogOff;

        if (needsCountdown && _countdownPrompter is null && isDestructive)
        {
            AppendLog(
                ChangeActionType.PowerActionCancelled,
                target: $"Keep Awake completion action: {completion}",
                prev: "Pending",
                next: "Blocked",
                cmd: null,
                exitCode: null,
                succeeded: false,
                err: "Destructive power action blocked: no cancelable countdown prompter available.",
                initiator: ChangeInitiator.System,
                nowUtc: nowUtc);
            return;
        }

        if (needsCountdown && _countdownPrompter is not null)
        {
            var configuredSeconds = Math.Clamp(Settings.PowerActionCountdownSeconds, 3, 60);
            var countdownSeconds = isDestructive
                ? Math.Max(configuredSeconds, DestructiveMinimumCountdownSeconds)
                : configuredSeconds;
            var outcome = await PromptUserAsync(new PowerActionCountdownRequest(
                Headline: $"Keep Awake Finished — {FormatActionVerb(completion)}",
                ActionLabel: FormatActionVerb(completion),
                Reason: eval.SummaryStatusText,
                CountdownSeconds: countdownSeconds,
                AllowDelay: false,
                Action: completion)).ConfigureAwait(false);

            if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0 || Settings.Mode != SleepControlMode.MonitorOnly)
            {
                return;
            }

            if (outcome != CountdownOutcome.Confirmed)
            {
                AppendLog(
                    ChangeActionType.PowerActionCancelled,
                    target: $"Keep Awake completion action: {completion}",
                    prev: "Pending",
                    next: "Cancelled",
                    cmd: null,
                    exitCode: null,
                    succeeded: true,
                    err: "Cancelled by user during completion countdown.",
                    initiator: ChangeInitiator.User,
                    nowUtc: nowUtc);
                return;
            }
        }

        if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0 || Settings.Mode != SleepControlMode.MonitorOnly)
        {
            return;
        }

        var effectiveCompletion = completion;
        if (completion == PowerCompletionAction.Hibernate && !_powerController.IsHibernateAvailable())
        {
            var policy = StandbyPolicy.Resolve(
                _powerController.GetPowerCapabilities(),
                completion,
                preferAdaptiveHibernate: false,
                isLowBatteryOverride: false,
                isEmergencyHibernate: false);
            effectiveCompletion = policy.EffectiveSleepAction;
        }

        CloseOpenViolationsForPowerAction(effectiveCompletion, nowUtc);
        var actionRes = _powerController.ExecutePowerAction(effectiveCompletion);
        _lastCommandText = actionRes.CommandText;
        AppendLog(
            ChangeActionType.PowerActionExecuted,
            target: $"Keep Awake completion action: {completion}",
            prev: "KeepAwake",
            next: completion.ToString(),
            cmd: actionRes.CommandText,
            exitCode: actionRes.ExitCode,
            succeeded: actionRes.Succeeded,
            err: actionRes.ErrorMessage,
            initiator: ChangeInitiator.System,
            nowUtc: nowUtc);
    }

    private async Task HandleAutoSleepEvaluationAsync(
        AutoSleepEvaluationResult eval,
        SystemTelemetrySnapshot telemetry,
        DateTimeOffset nowUtc)
    {
        if (eval.DesiredPowerPlanGuid is { } desiredPlan)
        {
            var planRes = await _powerController.SetActivePowerPlanAsync(desiredPlan).ConfigureAwait(false);
            if (_disposed || Settings.Mode != SleepControlMode.AutoSleep)
            {
                return;
            }
            _lastCommandText = planRes.CommandText;
            lock (_stateLock)
            {
                _autoSleepEvaluator.MarkPlanSwitched(nowUtc);
            }
            AppendLog(
                ChangeActionType.PowerSettingChanged,
                target: "Auto Power Plan Switcher",
                prev: telemetry.ActivePowerPlanGuid?.ToString("D"),
                next: desiredPlan.ToString("D"),
                cmd: planRes.CommandText,
                exitCode: planRes.ExitCode,
                succeeded: planRes.Succeeded,
                err: planRes.ErrorMessage,
                initiator: ChangeInitiator.System,
                nowUtc: nowUtc);
        }

        if (_disposed || Settings.Mode != SleepControlMode.AutoSleep)
        {
            return;
        }

        if (eval.ShouldTurnOffDisplays)
        {
            var dispRes = _powerController.TurnOffDisplays();
            _lastCommandText = dispRes.CommandText;
            lock (_stateLock)
            {
                _autoSleepEvaluator.MarkDisplayTurnedOff();
            }
            AppendLog(
                ChangeActionType.PowerActionExecuted,
                target: "Auto-Sleep Display Turn-Off",
                prev: "Displays On",
                next: "Displays Off",
                cmd: dispRes.CommandText,
                exitCode: dispRes.ExitCode,
                succeeded: dispRes.Succeeded,
                err: dispRes.ErrorMessage,
                initiator: ChangeInitiator.System,
                nowUtc: nowUtc);
        }

        if (eval.ShouldTriggerSleepWarning)
        {
            var action = Settings.AutoSleep.SleepAction;
            var isDestructive = IsDestructivePowerAction(action);
            var warnSeconds = Math.Clamp(Settings.AutoSleep.PreSleepWarningSeconds, 0, 120);
            if (isDestructive)
            {
                warnSeconds = Math.Max(warnSeconds, DestructiveMinimumCountdownSeconds);
            }

            if (isDestructive && _countdownPrompter is null)
            {
                lock (_stateLock)
                {
                    _autoSleepEvaluator.DelaySleep(TimeSpan.FromMinutes(Math.Max(1, Settings.AutoSleep.SleepIdleMinutes)), nowUtc);
                }
                AppendLog(
                    ChangeActionType.PowerActionCancelled,
                    target: $"Auto-Sleep Guard ({action})",
                    prev: "Countdown",
                    next: "Blocked",
                    cmd: null,
                    exitCode: null,
                    succeeded: false,
                    err: "Destructive power action blocked: no cancelable countdown prompter available.",
                    initiator: ChangeInitiator.System,
                    nowUtc: nowUtc);
                return;
            }

            if (warnSeconds > 0 && _countdownPrompter is not null)
            {
                var outcome = await PromptUserAsync(new PowerActionCountdownRequest(
                    Headline: $"Auto-Sleep Guard — {FormatActionVerb(action)}",
                    ActionLabel: FormatActionVerb(action),
                    Reason: $"No qualifying {eval.EffectiveInputSourceText} activity or media playback was detected for {Settings.AutoSleep.SleepIdleMinutes} minute(s).",
                    CountdownSeconds: warnSeconds,
                    AllowDelay: true,
                    Action: action)).ConfigureAwait(false);

                if (_disposed || Settings.Mode != SleepControlMode.AutoSleep)
                {
                    return;
                }

                if (outcome == CountdownOutcome.Delayed)
                {
                    lock (_stateLock)
                    {
                        _autoSleepEvaluator.DelaySleep(TimeSpan.FromMinutes(15), nowUtc);
                    }
                    AppendLog(
                        ChangeActionType.PowerActionCancelled,
                        target: $"Auto-Sleep Guard ({action})",
                        prev: "Countdown",
                        next: "Delayed +15m",
                        cmd: null,
                        exitCode: null,
                        succeeded: true,
                        err: "User clicked Delay +15 min.",
                        initiator: ChangeInitiator.User,
                        nowUtc: nowUtc);
                    return;
                }

                if (outcome == CountdownOutcome.Cancelled)
                {
                    lock (_stateLock)
                    {
                        _autoSleepEvaluator.DelaySleep(TimeSpan.FromMinutes(Math.Max(1, Settings.AutoSleep.SleepIdleMinutes)), nowUtc);
                    }
                    AppendLog(
                        ChangeActionType.PowerActionCancelled,
                        target: $"Auto-Sleep Guard ({action})",
                        prev: "Countdown",
                        next: "Cancelled (timer reset)",
                        cmd: null,
                        exitCode: null,
                        succeeded: true,
                        err: "User cancelled Auto-Sleep warning.",
                        initiator: ChangeInitiator.User,
                        nowUtc: nowUtc);
                    return;
                }
            }

            if (_disposed || Settings.Mode != SleepControlMode.AutoSleep)
            {
                return;
            }

            if (action == PowerCompletionAction.TurnOffDisplays)
            {
                var dRes = _powerController.TurnOffDisplays();
                _lastCommandText = dRes.CommandText;
                lock (_stateLock)
                {
                    _autoSleepEvaluator.DelaySleep(TimeSpan.FromMinutes(Math.Max(1, Settings.AutoSleep.SleepIdleMinutes)), nowUtc);
                }
                AppendLog(
                    ChangeActionType.PowerActionExecuted,
                    target: "Auto-Sleep Guard action (TurnOffDisplays)",
                    prev: "AutoSleep",
                    next: "TurnOffDisplays",
                    cmd: dRes.CommandText,
                    exitCode: dRes.ExitCode,
                    succeeded: dRes.Succeeded,
                    err: dRes.ErrorMessage,
                    initiator: ChangeInitiator.System,
                    nowUtc: nowUtc);
                return;
            }

            var effectiveAction = action;
            var useS0ixCooperativeSleep = false;
            if (action is PowerCompletionAction.Sleep or PowerCompletionAction.Hibernate)
            {
                var policy = StandbyPolicy.Resolve(
                    _powerController.GetPowerCapabilities(),
                    action,
                    preferAdaptiveHibernate: false,
                    isLowBatteryOverride: false,
                    isEmergencyHibernate: false);
                effectiveAction = policy.EffectiveSleepAction;
                useS0ixCooperativeSleep = policy.Mode == StandbyMode.ModernStandbyS0ix
                    && effectiveAction == PowerCompletionAction.Sleep;
            }

            ActivateMonitorOnlyInternal(ChangeInitiator.System, $"Disarmed Auto-Sleep before executing {effectiveAction}", nowUtc);
            CloseOpenViolationsForPowerAction(effectiveAction, nowUtc);
            var res = useS0ixCooperativeSleep
                ? _powerController.TurnOffDisplays()
                : _powerController.ExecutePowerAction(effectiveAction);
            _lastCommandText = res.CommandText;
            var logTarget = useS0ixCooperativeSleep
                ? "Auto-Sleep Guard action: S0ix cooperative standby"
                : $"Auto-Sleep Guard action: {effectiveAction}";
            AppendLog(
                ChangeActionType.PowerActionExecuted,
                target: logTarget,
                prev: "AutoSleep",
                next: effectiveAction.ToString(),
                cmd: res.CommandText,
                exitCode: res.ExitCode,
                succeeded: res.Succeeded,
                err: res.ErrorMessage,
                initiator: ChangeInitiator.System,
                nowUtc: nowUtc);
        }
    }

    private async Task HandleHeuristicEvaluationAsync(
        HeuristicEvaluationResult eval,
        DateTimeOffset nowUtc,
        bool isOnBattery = false,
        string? activeGameProcessName = null)
    {
        // Persist baseline immediately when adaptation events occurred, without cluttering Windows change_log
        if (eval.AdaptationEvents.Count > 0)
        {
            TrySaveHeuristicBaseline(nowUtc, "adaptation");
            lock (_stateLock)
            {
                if (_heuristicEvaluator.Mitigations.ActiveMitigations.Count > 0)
                {
                    _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, nowUtc);
                }
            }
            _lastBaselinePersistUtc = nowUtc;
        }
        else if (nowUtc - _lastBaselinePersistUtc >= BaselineSaveEvery)
        {
            if (nowUtc - _lastAppPruneUtc >= TimeSpan.FromHours(24))
            {
                lock (_stateLock)
                {
                    _baselineTracker.PruneUnusedAppEntries(nowUtc);
                }
                _lastAppPruneUtc = nowUtc;
            }
            TrySaveHeuristicBaseline(nowUtc, "periodic");
            _lastBaselinePersistUtc = nowUtc;
        }

        if (eval.MitigationEvents is { Count: > 0 } mitEvents)
        {
            foreach (var me in mitEvents)
            {
                await ProcessMitigationEventAsync(me, nowUtc).ConfigureAwait(false);
            }
            if (!_disposed)
            {
                lock (_stateLock)
                {
                    _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, nowUtc);
                }
                _onMitigationsChanged?.Invoke();
            }
        }

        // Apply or release ES_SYSTEM_REQUIRED (and optional ES_DISPLAY_REQUIRED strictly for visual ActiveUse vetoes)
        var wantBlockDisplay = eval.ShouldHoldSystemAwake && eval.Phase switch
        {
            HeuristicPhase.ActiveUse => eval.HoldOrQuietReason.StartsWith("active game", StringComparison.Ordinal)
                                        || eval.HoldOrQuietReason.StartsWith("presentation mode active", StringComparison.Ordinal)
                                        || eval.HoldOrQuietReason.StartsWith("human presence sensor", StringComparison.Ordinal)
                                        || eval.HoldOrQuietReason.StartsWith("fullscreen app or video", StringComparison.Ordinal)
                                        || eval.HoldOrQuietReason.StartsWith("video playback", StringComparison.Ordinal)
                                        || eval.HoldOrQuietReason.StartsWith("active Remote Desktop (RDP)", StringComparison.Ordinal)
                                        || eval.HoldOrQuietReason.StartsWith("active webcam / video call", StringComparison.Ordinal),
            HeuristicPhase.BackgroundWork => !Settings.Heuristic.AllowDisplayOffDuringBackgroundWork,
            _ => false
        };
        lock (_stateLock)
        {
            if (_disposed || Settings.Mode != SleepControlMode.Heuristic)
            {
                return;
            }
            if (eval.ShouldHoldSystemAwake && (!_isHeuristicHoldingAwake || _appliedHoldSignature != (true, wantBlockDisplay, false)))
            {
                var holdRes = _powerController.ApplyKeepAwakeHold(
                    blockSleep: true,
                    blockDisplay: wantBlockDisplay,
                    blockInteractiveShutdown: false,
                    reason: $"Heuristic hold ({eval.Phase}): {eval.HoldOrQuietReason}");
                _isHeuristicHoldingAwake = true;
                _appliedHoldSignature = (true, wantBlockDisplay, false);
                _lastCommandText = holdRes.CommandText;
            }
            else if (!eval.ShouldHoldSystemAwake && _isHeuristicHoldingAwake)
            {
                var clearRes = _powerController.ClearKeepAwakeHold();
                _isHeuristicHoldingAwake = false;
                _appliedHoldSignature = null;
                _lastCommandText = clearRes.CommandText;
            }
        }

        // On Modern Standby (S0ix) devices, SC_MONITORPOWER=2 triggers Connected Standby immediately,
        // so skip pre-sleep / background TurnOffDisplays calls and cooperate with Windows' S0ix display-off transition.
        if (eval.ShouldTurnOffDisplays && !_disposed && Settings.Mode == SleepControlMode.Heuristic && !_powerController.IsModernStandbyS0ix())
        {
            var dispRes = _powerController.TurnOffDisplays();
            _lastCommandText = dispRes.CommandText;
            lock (_stateLock)
            {
                _heuristicEvaluator.MarkDisplayTurnedOff(nowUtc);
            }
            AppendLog(
                ChangeActionType.PowerActionExecuted,
                target: "Heuristic Display Turn-Off",
                prev: "Displays On",
                next: "Displays Off",
                cmd: dispRes.CommandText,
                exitCode: dispRes.ExitCode,
                succeeded: dispRes.Succeeded,
                err: dispRes.ErrorMessage,
                initiator: ChangeInitiator.System,
                nowUtc: nowUtc);
        }

        if (eval.ShouldTriggerSleepWarning)
        {
            if (_disposed || Settings.Mode != SleepControlMode.Heuristic)
            {
                return;
            }
            var action = Settings.Heuristic.SleepAction;
            var isDestructive = !eval.IsEmergencyHibernateActive && IsDestructivePowerAction(action);
            var warnSec = Math.Clamp(Settings.Heuristic.PreSleepWarningSeconds, 0, 120);
            if (isDestructive)
            {
                warnSec = Math.Max(warnSec, DestructiveMinimumCountdownSeconds);
            }

            // Final pre-countdown fresh powercfg /requests check (catches wakelocks acquired between 30s polls)
            if (action != PowerCompletionAction.TurnOffDisplays
                && !eval.IsEmergencyHibernateActive
                && !eval.IsLowBatterySafetyOverrideActive
                && _freshExternalRequestsRefresher is not null)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    var freshReqs = await _freshExternalRequestsRefresher(cts.Token).ConfigureAwait(false);
                    if (_disposed || Settings.Mode != SleepControlMode.Heuristic)
                    {
                        return;
                    }
                    HashSet<string> mitigatedKeys;
                    lock (_stateLock)
                    {
                        mitigatedKeys = _heuristicEvaluator.Mitigations.ActiveMitigations
                            .Where(m => m.State == MitigationState.Active
                                        && m.Kind is MitigationKind.SoftStuckRequest or MitigationKind.TemporaryRequestOverride)
                            .SelectMany(m => new[] { m.CanonicalKey, m.TargetName })
                            .Where(k => !string.IsNullOrWhiteSpace(k))
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    }

                    var newlyBlocking = freshReqs
                        .Where(r => !mitigatedKeys.Contains(!string.IsNullOrWhiteSpace(r.CanonicalKey) ? r.CanonicalKey : r.CallerName)
                                    && !mitigatedKeys.Contains(r.CallerName)
                                    && !(eval.IsUnattendedGameFallbackActive && HeuristicAutoSleepEvaluator.MatchesGameProcess(r.CallerName, activeGameProcessName)))
                        .ToList();

                    if (newlyBlocking.Count > 0)
                    {
                        var names = string.Join(", ", newlyBlocking.Select(r => r.CallerName).Take(2));
                        // The refresh already fed the request into the monitor's cache, so the next ticks judge it
                        // properly; keep the quiet time observed so far instead of starting the whole window again.
                        lock (_stateLock)
                        {
                            _heuristicEvaluator.DeferSleepForRecheck(TimeSpan.FromSeconds(20), nowUtc);
                        }
                        LogDecisionEvent("note", nowUtc, $"Pre-sleep check deferred sleep ({names})");
                        return;
                    }
                }
                catch
                {
                    // Never block sleep countdown if pre-sleep refresh times out
                }
            }

            if (isDestructive && _countdownPrompter is null)
            {
                lock (_stateLock)
                {
                    _heuristicEvaluator.RecordUserCancelOrDelay(eval.QuietTarget, nowUtc);
                }
                AppendLog(
                    ChangeActionType.PowerActionCancelled,
                    target: $"Heuristic Auto-Sleep ({action})",
                    prev: "Countdown",
                    next: "Blocked",
                    cmd: null,
                    exitCode: null,
                    succeeded: false,
                    err: "Destructive power action blocked: no cancelable countdown prompter available.",
                    initiator: ChangeInitiator.System,
                    nowUtc: nowUtc);
                return;
            }

            if (!eval.IsEmergencyHibernateActive && warnSec > 0 && _countdownPrompter is not null)
            {
                var outcome = await PromptUserAsync(new PowerActionCountdownRequest(
                    Headline: $"Heuristic Auto-Sleep — {FormatActionVerb(action)}",
                    ActionLabel: FormatActionVerb(action),
                    Reason: eval.PlainEnglishSummary,
                    CountdownSeconds: warnSec,
                    AllowDelay: true,
                    Action: action)).ConfigureAwait(false);

                if (_disposed || Settings.Mode != SleepControlMode.Heuristic)
                {
                    return;
                }

                if (outcome == CountdownOutcome.Delayed)
                {
                    lock (_stateLock)
                    {
                        _heuristicEvaluator.RecordUserCancelOrDelay(TimeSpan.FromMinutes(15), nowUtc);
                    }
                    LogDecisionEvent(DecisionLogEntry.Cancel, nowUtc, "delay +15m");
                    TrySaveHeuristicBaseline(nowUtc, "delay");
                    _lastBaselinePersistUtc = nowUtc;
                    AppendLog(
                        ChangeActionType.PowerActionCancelled,
                        target: $"Heuristic Auto-Sleep ({action})",
                        prev: "Countdown",
                        next: "Delayed +15m",
                        cmd: null,
                        exitCode: null,
                        succeeded: true,
                        err: "User clicked Delay +15 min (+session patience).",
                        initiator: ChangeInitiator.User,
                        nowUtc: nowUtc);
                    return;
                }

                if (outcome == CountdownOutcome.Cancelled)
                {
                    lock (_stateLock)
                    {
                        _heuristicEvaluator.RecordUserCancelOrDelay(eval.QuietTarget, nowUtc);
                    }
                    LogDecisionEvent(DecisionLogEntry.Cancel, nowUtc, "cancelled");
                    TrySaveHeuristicBaseline(nowUtc, "cancel");
                    _lastBaselinePersistUtc = nowUtc;
                    AppendLog(
                        ChangeActionType.PowerActionCancelled,
                        target: $"Heuristic Auto-Sleep ({action})",
                        prev: "Countdown",
                        next: "Cancelled (timer reset)",
                        cmd: null,
                        exitCode: null,
                        succeeded: true,
                        err: "User cancelled Heuristic countdown (+session patience).",
                        initiator: ChangeInitiator.User,
                        nowUtc: nowUtc);
                    return;
                }
            }

            if (_disposed || Settings.Mode != SleepControlMode.Heuristic)
            {
                return;
            }

            if (!eval.IsEmergencyHibernateActive && action == PowerCompletionAction.TurnOffDisplays)
            {
                var dRes = _powerController.TurnOffDisplays();
                _lastCommandText = dRes.CommandText;
                lock (_stateLock)
                {
                    _heuristicEvaluator.MarkDisplayTurnedOff(nowUtc);
                    _heuristicEvaluator.RecordDisplayOnlyActionCompleted(eval.QuietTarget, nowUtc);
                }
                AppendLog(
                    ChangeActionType.PowerActionExecuted,
                    target: "Heuristic action (TurnOffDisplays)",
                    prev: "Heuristic",
                    next: "TurnOffDisplays",
                    cmd: dRes.CommandText,
                    exitCode: dRes.ExitCode,
                    succeeded: dRes.Succeeded,
                    err: dRes.ErrorMessage,
                    initiator: ChangeInitiator.System,
                    nowUtc: nowUtc);
                return;
            }

            // Resolve S0ix vs. S3 standby/hibernate policy and emergency hot-bag override
            var capabilities = _powerController.GetPowerCapabilities();
            var policy = StandbyPolicy.Resolve(
                capabilities,
                action,
                preferAdaptiveHibernate: Settings.Heuristic.AdaptiveHibernate && _heuristicEvaluator.PreferHibernateNow,
                isLowBatteryOverride: eval.IsLowBatterySafetyOverrideActive,
                isEmergencyHibernate: eval.IsEmergencyHibernateActive,
                adaptiveHibernateReason: _heuristicEvaluator.HibernateReason,
                emergencyReason: eval.EmergencyHibernateReason,
                allowHibernateOnS0ix: !isOnBattery && Settings.Heuristic.AdaptiveHibernateOnAc);

            var effectiveAction = policy.EffectiveSleepAction;
            string? fallbackNote = effectiveAction == PowerCompletionAction.Sleep && action == PowerCompletionAction.Hibernate
                ? policy.PolicyReason
                : null;
            string adaptiveSuffix = string.Empty;
            if (eval.IsEmergencyHibernateActive)
            {
                adaptiveSuffix = $" (emergency: {policy.PolicyReason})";
            }
            else if (effectiveAction == PowerCompletionAction.Hibernate && action == PowerCompletionAction.Sleep && !string.IsNullOrWhiteSpace(policy.PolicyReason))
            {
                // Learned: a long absence on a laptop — hibernate so the battery isn't drained while you're gone
                adaptiveSuffix = $" ({policy.PolicyReason})";
            }
            else if (policy.CooperateWithNativeStandbyToHibernate && !string.IsNullOrWhiteSpace(policy.PolicyReason))
            {
                adaptiveSuffix = $" ({policy.PolicyReason})";
            }

            // Keep Heuristic armed across sleep only if RestoreHeuristic startup or re-reset after wake; disarm hold cleanly first
            lock (_stateLock)
            {
                if (_disposed || Settings.Mode != SleepControlMode.Heuristic)
                {
                    return;
                }
                if (_isHeuristicHoldingAwake)
                {
                    _powerController.ClearKeepAwakeHold();
                    _isHeuristicHoldingAwake = false;
                    _appliedHoldSignature = null;
                }
                // Record sleep outcome snapshots BEFORE Reset clears absence/display-off/mitigation tracking!
                if (effectiveAction is PowerCompletionAction.Sleep or PowerCompletionAction.Hibernate)
                {
                    // Lets the evaluator tell, after resume, whether you came straight back (a premature sleep)
                    _heuristicEvaluator.NoteSleepExecuted(nowUtc, hibernated: effectiveAction == PowerCompletionAction.Hibernate);
                }
                _heuristicEvaluator.Reset(nowUtc);
            }
            LogDecisionEvent(DecisionLogEntry.Sleep, nowUtc, effectiveAction.ToString());
            TrySaveHeuristicBaseline(nowUtc, "pre-power-action");

            var useS0ixCooperativeSleep = policy.Mode == StandbyMode.ModernStandbyS0ix
                && effectiveAction == PowerCompletionAction.Sleep
                && !eval.IsEmergencyHibernateActive;
            CloseOpenViolationsForPowerAction(effectiveAction, nowUtc);
            var res = useS0ixCooperativeSleep
                ? _powerController.TurnOffDisplays()
                : _powerController.ExecutePowerAction(effectiveAction);
            _lastCommandText = res.CommandText;
            var logTarget = useS0ixCooperativeSleep
                ? $"Heuristic Auto-Sleep action: S0ix cooperative standby{adaptiveSuffix}"
                : $"Heuristic Auto-Sleep action: {effectiveAction}{adaptiveSuffix}";
            AppendLog(
                ChangeActionType.PowerActionExecuted,
                target: logTarget,
                prev: "Heuristic",
                next: effectiveAction.ToString(),
                cmd: res.CommandText,
                exitCode: res.ExitCode,
                succeeded: res.Succeeded,
                err: fallbackNote is not null && string.IsNullOrWhiteSpace(res.ErrorMessage) ? fallbackNote : res.ErrorMessage,
                initiator: ChangeInitiator.System,
                nowUtc: nowUtc);
        }
    }

    private void RestoreAutoSleepPowerPlanIfNeeded(DateTimeOffset nowUtc, ChangeInitiator initiator)
    {
        if (!Settings.AutoSleep.AutoPowerPlanSwitchEnabled || !Settings.AutoSleep.RestorePreviousPlanOnDisarm)
        {
            return;
        }

        if (_planBeforeAutoSleepSwitch is not { } prevGuid || prevGuid == Guid.Empty)
        {
            return;
        }

        var currentGuid = _activePlanProvider()?.SchemeGuid;
        if (currentGuid == prevGuid)
        {
            return;
        }

        var res = _powerController.SetActivePowerPlanAsync(prevGuid).GetAwaiter().GetResult();
        AppendLog(
            ChangeActionType.PowerSettingReverted,
            target: "Restore power plan on Auto-Sleep disarm",
            prev: currentGuid?.ToString("D"),
            next: prevGuid.ToString("D"),
            cmd: res.CommandText,
            exitCode: res.ExitCode,
            succeeded: res.Succeeded,
            err: res.ErrorMessage,
            initiator: initiator,
            nowUtc: nowUtc);
    }

    private void AppendLog(
        ChangeActionType actionType,
        string target,
        string? prev,
        string? next,
        string? cmd,
        int? exitCode,
        bool succeeded,
        string? err,
        ChangeInitiator initiator,
        DateTimeOffset nowUtc)
    {
        _store.AppendChangeLog(new ChangeLogEntry
        {
            TimestampUtc = nowUtc,
            ActionType = actionType,
            SettingKey = "sleep_control",
            TargetDescription = target,
            PreviousValue = prev,
            NewValue = next,
            CommandExecuted = cmd,
            ExitCode = exitCode,
            Succeeded = succeeded,
            ErrorMessage = err,
            Initiator = initiator
        });
        _onChangeLogMutated?.Invoke();
    }

    private static string BuildKeepAwakeStartDescription(int? presetMinutes) =>
        presetMinutes switch
        {
            0 => "Keep Awake started indefinitely",
            > 0 => $"Keep Awake started with {presetMinutes}m timer",
            _ => "Keep Awake started"
        };

    private static string FormatActionVerb(PowerCompletionAction action) =>
        action switch
        {
            PowerCompletionAction.TurnOffDisplays => "Turning off displays",
            PowerCompletionAction.Sleep => "Putting PC to sleep",
            PowerCompletionAction.Hibernate => "Hibernating PC",
            PowerCompletionAction.LockPc => "Locking PC",
            PowerCompletionAction.ShutDown => "Shutting down PC",
            PowerCompletionAction.Restart => "Restarting PC",
            PowerCompletionAction.LogOff => "Signing out",
            _ => "Completing action"
        };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try { FlushSettingChanges(DateTimeOffset.UtcNow, force: true); } catch { }
        _disposed = true;
        CancelActivePrompt();
        var acquired = false;
        try { acquired = _tickLock.Wait(TimeSpan.FromSeconds(2)); } catch { }
        try
        {
            try { _store.CloseAllOpenViolations(DateTimeOffset.UtcNow, ViolationEndReason.AppShutdown); } catch { }
            try { TeardownTemporarySystemMitigationsSync(DateTimeOffset.UtcNow, ChangeInitiator.System, "Application shutdown"); } catch { }
            try { RestoreAutoSleepPowerPlanIfNeeded(DateTimeOffset.UtcNow, ChangeInitiator.System); } catch { }
            lock (_stateLock)
            {
                if (!_baselineLoadFailed)
                {
                    try { _configStore.SaveHeuristicBaseline(_baselineTracker.State, DateTimeOffset.UtcNow); } catch { }
                }
                try { _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, DateTimeOffset.UtcNow); } catch { }
            }
            try { _powerController.Dispose(); } catch { }
        }
        finally
        {
            if (acquired)
            {
                try { _tickLock.Release(); } catch { }
            }
        }
    }

    /// <summary>
    /// Saves what's been learned at once, for when Windows is shutting down or restarting: the process can be ended
    /// before an orderly exit runs, and the periodic save is only hourly. Waits briefly for a tick in progress so the
    /// state isn't saved mid-update, but never long (a tick can be waiting on a countdown prompt on the UI thread).
    /// </summary>
    public void SaveLearningNow()
    {
        if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0)
        {
            return;
        }
        var locked = false;
        try
        {
            locked = _tickLock.Wait(TimeSpan.FromSeconds(2));
            if (_disposed || Volatile.Read(ref _factoryResetDepth) > 0)
            {
                return;
            }
            var now = DateTimeOffset.UtcNow;
            lock (_stateLock)
            {
                if (!_baselineLoadFailed)
                {
                    _configStore.SaveHeuristicBaseline(_baselineTracker.State, now);
                    _lastBaselinePersistUtc = now;
                }
                _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, now);
            }
        }
        catch
        {
            // Best effort while the session ends
        }
        finally
        {
            if (locked)
            {
                try { _tickLock.Release(); } catch { }
            }
        }
    }

    private void ReconcileMitigationsOnStartup(DateTimeOffset nowUtc)
    {
        List<TemporaryMitigationRecord> candidates;
        var modeNotHeuristic = Settings.Mode != SleepControlMode.Heuristic;
        lock (_stateLock)
        {
            candidates = _heuristicEvaluator.Mitigations.ActiveMitigations.ToList();
        }
        var changed = false;

        for (var i = candidates.Count - 1; i >= 0; i--)
        {
            var m = candidates[i];
            var isSystemMitigation = m.Kind.IsSystemChange();
            var isOverdue = nowUtc >= m.ExpiresUtc
                || m.ProbeDeferredOvernight
                || (m.State == MitigationState.Probing && m.ProbeEndsUtc is { } probeEnd && nowUtc >= probeEnd);

            var isProtectedWakeArm = m.Kind == MitigationKind.TemporaryWakeArmDisable
                && (WakeDeviceProtectionGuard.IsProtectedWakeDevice(m.AppliedTargetName ?? m.RawTargetName)
                    || WakeDeviceProtectionGuard.IsProtectedWakeDevice(m.TargetName));

            if ((isSystemMitigation && (modeNotHeuristic || isOverdue || isProtectedWakeArm)) || isOverdue)
            {
                PowerCommandResult? cmdRes;
                try
                {
                    cmdRes = RevertSystemMitigationAsync(m).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    cmdRes = new PowerCommandResult(false, $"{m.Kind}:{m.TargetName}", ErrorMessage: ex.Message);
                }
                changed = true;
                if (!ShouldDropAfterRevert(m, cmdRes))
                {
                    LogFailedRevert(m, cmdRes, "Startup reconciliation", nowUtc);
                    continue;
                }
                lock (_stateLock)
                {
                    _heuristicEvaluator.Mitigations.ActiveMitigations.Remove(m);
                }
                AppendLog(
                    ChangeActionType.HeuristicMitigationExpired,
                    target: $"Startup reconciliation cleared {m.TargetName}",
                    prev: $"{m.Kind} ({m.State})",
                    next: "Expired/Cleared",
                    cmd: cmdRes?.CommandText,
                    exitCode: cmdRes?.ExitCode,
                    succeeded: cmdRes?.Succeeded ?? true,
                    err: cmdRes?.ErrorMessage,
                    initiator: ChangeInitiator.System,
                    nowUtc: nowUtc);
            }
        }

        if (changed)
        {
            if (!_disposed)
            {
                lock (_stateLock)
                {
                    _configStore.SaveHeuristicMitigations(_heuristicEvaluator.Mitigations, nowUtc);
                }
                _onMitigationsChanged?.Invoke();
            }
        }
    }

    private void CloseOpenViolationsForPowerAction(PowerCompletionAction action, DateTimeOffset nowUtc)
    {
        ViolationEndReason? reason = action switch
        {
            PowerCompletionAction.Sleep or PowerCompletionAction.Hibernate => ViolationEndReason.SystemSuspend,
            PowerCompletionAction.ShutDown or PowerCompletionAction.Restart or PowerCompletionAction.LogOff => ViolationEndReason.AppShutdown,
            _ => null
        };
        if (reason is { } r)
        {
            try
            {
                _store.CloseAllOpenViolations(nowUtc, r);
            }
            catch
            {
                // Never block power action execution on SQLite close failure
            }
        }
    }

    private bool TeardownTemporarySystemMitigationsSync(DateTimeOffset nowUtc, ChangeInitiator initiator, string reason)
    {
        List<TemporaryMitigationRecord> candidates;
        lock (_stateLock)
        {
            candidates = _heuristicEvaluator.Mitigations.ActiveMitigations.ToList();
        }
        var revertedAny = false;
        for (var i = candidates.Count - 1; i >= 0; i--)
        {
            var m = candidates[i];
            if (m.Kind.IsSystemChange())
            {
                PowerCommandResult? cmdRes;
                try
                {
                    cmdRes = RevertSystemMitigationAsync(m).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    cmdRes = new PowerCommandResult(false, $"{m.Kind}:{m.TargetName}", ErrorMessage: ex.Message);
                }
                revertedAny = true;
                if (!ShouldDropAfterRevert(m, cmdRes))
                {
                    // Kept (and saved) so startup reconciliation retries the revert
                    LogFailedRevert(m, cmdRes, reason, nowUtc);
                    continue;
                }
                lock (_stateLock)
                {
                    _heuristicEvaluator.Mitigations.ActiveMitigations.Remove(m);
                }
                AppendLog(
                    ChangeActionType.HeuristicMitigationExpired,
                    target: $"{reason}: reverted temporary system mitigation ({m.TargetName})",
                    prev: m.Kind.ToString(),
                    next: "Restored",
                    cmd: cmdRes?.CommandText,
                    exitCode: cmdRes?.ExitCode,
                    succeeded: cmdRes?.Succeeded ?? true,
                    err: cmdRes?.ErrorMessage,
                    initiator: initiator,
                    nowUtc: nowUtc);
            }
        }

        if (revertedAny && !_disposed)
        {
            _onMitigationsChanged?.Invoke();
        }
        return revertedAny;
    }

    private async Task ProcessMitigationEventAsync(HeuristicMitigationEvent me, DateTimeOffset nowUtc)
    {
        switch (me.EventKind)
        {
            case HeuristicMitigationEventKind.GhostWakeDetected:
                AppendLog(
                    ChangeActionType.HeuristicGhostWakeDetected,
                    target: $"Ghost wake: {me.GhostWake?.RawWakeSource ?? "Unknown"}",
                    prev: "Resumed",
                    next: me.Summary,
                    cmd: null,
                    exitCode: null,
                    succeeded: true,
                    err: me.Evidence,
                    initiator: ChangeInitiator.System,
                    nowUtc: nowUtc);
                break;

            case HeuristicMitigationEventKind.MitigationApplied:
                AppendLog(
                    ChangeActionType.HeuristicMitigationApplied,
                    target: me.Mitigation?.TargetName ?? me.Summary,
                    prev: "Monitoring",
                    next: me.Mitigation?.Kind.ToString() ?? "SoftMitigation",
                    cmd: null,
                    exitCode: null,
                    succeeded: true,
                    err: me.Evidence,
                    initiator: ChangeInitiator.System,
                    nowUtc: nowUtc);
                break;

            case HeuristicMitigationEventKind.TemporarySystemMitigationRequested when me.Mitigation is { } m:
            {
                var res = await ApplySystemMitigationAsync(m).ConfigureAwait(false);
                if (_disposed || Settings.Mode != SleepControlMode.Heuristic || !Settings.Heuristic.EnableTemporarySystemMitigations)
                {
                    if (res is not { Succeeded: false })
                    {
                        try { await RevertSystemMitigationAsync(m).ConfigureAwait(false); } catch { }
                    }
                    lock (_stateLock) { _heuristicEvaluator.Mitigations.ActiveMitigations.Remove(m); }
                    break;
                }
                if (res is { Succeeded: false, BlockedByProtectionGuard: true } && m.Kind == MitigationKind.TemporaryWakeArmDisable)
                {
                    var skipNote = string.IsNullOrWhiteSpace(res.ErrorMessage)
                        ? WakeDeviceProtectionGuard.ProtectedInputSkipNote
                        : res.ErrorMessage!;
                    lock (_stateLock)
                    {
                        _heuristicEvaluator.Mitigations.ActiveMitigations.Remove(m);
                        var latest = _heuristicEvaluator.Mitigations.GhostWakeIncidents
                            .LastOrDefault(g => string.Equals(g.CanonicalWakeSource, m.CanonicalKey, StringComparison.OrdinalIgnoreCase));
                        if (latest is not null && !latest.EvidenceSummary.Contains(skipNote, StringComparison.Ordinal))
                        {
                            latest.EvidenceSummary = $"{latest.EvidenceSummary} {skipNote}".Trim();
                        }
                    }
                    AppendLog(
                        ChangeActionType.HeuristicGhostWakeDetected,
                        target: m.TargetName,
                        prev: m.PreviousSystemState ?? "WakeArmed",
                        next: "Fast re-sleep only (auto-disarm skipped)",
                        cmd: null,
                        exitCode: null,
                        succeeded: true,
                        err: skipNote,
                        initiator: ChangeInitiator.System,
                        nowUtc: nowUtc);
                    break;
                }
                if (res is { Succeeded: false })
                {
                    m.Kind = m.Kind.IsGhostWakeKind()
                        ? MitigationKind.SoftGhostWakeAlert
                        : MitigationKind.SoftStuckRequest;
                }
                AppendLog(
                    ChangeActionType.HeuristicMitigationApplied,
                    target: m.TargetName,
                    prev: m.PreviousSystemState ?? "Active",
                    next: $"{m.Kind} (TTL {Settings.Heuristic.MitigationTtlHours}h)",
                    cmd: res?.CommandText,
                    exitCode: res?.ExitCode,
                    succeeded: res?.Succeeded ?? true,
                    err: res?.ErrorMessage ?? me.Evidence,
                    initiator: ChangeInitiator.System,
                    nowUtc: nowUtc);
                break;
            }

            case HeuristicMitigationEventKind.ProbeStarted when me.Mitigation is { } mp:
            {
                var res = await RevertSystemMitigationAsync(mp).ConfigureAwait(false);
                if (res is { Succeeded: false })
                {
                    // The override is still applied, so the caller can't show up in powercfg /requests and the probe
                    // would wrongly "recover" and forget it. Stay active and retry the probe in an hour.
                    mp.State = MitigationState.Active;
                    mp.ProbeStartedUtc = null;
                    mp.ProbeEndsUtc = null;
                    mp.ExpiresUtc = nowUtc + TimeSpan.FromHours(1);
                    mp.RevertFailureCount++;
                }
                AppendLog(
                    ChangeActionType.HeuristicProbeCompleted,
                    target: $"Probe started for {mp.TargetName}",
                    prev: "Active",
                    next: $"Probing ({Settings.Heuristic.MitigationProbeWindowMinutes}m)",
                    cmd: res?.CommandText,
                    exitCode: res?.ExitCode,
                    succeeded: res?.Succeeded ?? true,
                    err: res?.ErrorMessage ?? me.Evidence,
                    initiator: ChangeInitiator.System,
                    nowUtc: nowUtc);
                break;
            }

            case HeuristicMitigationEventKind.ProbeReMitigated when me.Mitigation is { } mr:
            {
                PowerCommandResult? res = null;
                if (mr.Kind.IsSystemChange()
                    && Settings.Heuristic.EnableTemporarySystemMitigations)
                {
                    res = await ApplySystemMitigationAsync(mr).ConfigureAwait(false);
                    if (_disposed || Settings.Mode != SleepControlMode.Heuristic || !Settings.Heuristic.EnableTemporarySystemMitigations)
                    {
                        if (res is not { Succeeded: false })
                        {
                            try { await RevertSystemMitigationAsync(mr).ConfigureAwait(false); } catch { }
                        }
                        lock (_stateLock) { _heuristicEvaluator.Mitigations.ActiveMitigations.Remove(mr); }
                        break;
                    }
                    if (res is { Succeeded: false, BlockedByProtectionGuard: true } && mr.Kind == MitigationKind.TemporaryWakeArmDisable)
                    {
                        var skipNote = string.IsNullOrWhiteSpace(res.ErrorMessage)
                            ? WakeDeviceProtectionGuard.ProtectedInputSkipNote
                            : res.ErrorMessage!;
                        lock (_stateLock)
                        {
                            _heuristicEvaluator.Mitigations.ActiveMitigations.Remove(mr);
                            var latest = _heuristicEvaluator.Mitigations.GhostWakeIncidents
                                .LastOrDefault(g => string.Equals(g.CanonicalWakeSource, mr.CanonicalKey, StringComparison.OrdinalIgnoreCase));
                            if (latest is not null && !latest.EvidenceSummary.Contains(skipNote, StringComparison.Ordinal))
                            {
                                latest.EvidenceSummary = $"{latest.EvidenceSummary} {skipNote}".Trim();
                            }
                        }
                        AppendLog(
                            ChangeActionType.HeuristicGhostWakeDetected,
                            target: mr.TargetName,
                            prev: "Probing",
                            next: "Fast re-sleep only (auto-disarm skipped)",
                            cmd: null,
                            exitCode: null,
                            succeeded: true,
                            err: skipNote,
                            initiator: ChangeInitiator.System,
                            nowUtc: nowUtc);
                        break;
                    }
                    if (res is { Succeeded: false })
                    {
                        mr.Kind = mr.Kind == MitigationKind.TemporaryRequestOverride
                            ? MitigationKind.SoftStuckRequest
                            : MitigationKind.SoftGhostWakeAlert;
                    }
                }
                AppendLog(
                    ChangeActionType.HeuristicProbeCompleted,
                    target: $"Probe re-mitigated {mr.TargetName}",
                    prev: "Probing",
                    next: $"{mr.Kind} (TTL {Settings.Heuristic.MitigationTtlHours}h)",
                    cmd: res?.CommandText,
                    exitCode: res?.ExitCode,
                    succeeded: res?.Succeeded ?? true,
                    err: res?.ErrorMessage ?? me.Evidence,
                    initiator: ChangeInitiator.System,
                    nowUtc: nowUtc);
                break;
            }

            case HeuristicMitigationEventKind.ProbeRecovered:
                AppendLog(
                    ChangeActionType.HeuristicMitigationExpired,
                    target: $"Probe recovered: cleared mitigation for {me.Mitigation?.TargetName}",
                    prev: "Probing",
                    next: "Cleared (Recovered)",
                    cmd: null,
                    exitCode: null,
                    succeeded: true,
                    err: me.Evidence,
                    initiator: ChangeInitiator.System,
                    nowUtc: nowUtc);
                break;

            case HeuristicMitigationEventKind.MitigationBlockedByWolLock:
                AppendLog(
                    ChangeActionType.BlockedByLock,
                    target: me.Mitigation?.TargetName ?? "Ethernet Adapter",
                    prev: "TemporaryWakeArmDisable requested",
                    next: "SoftGhostWakeAlert (WoL Locked)",
                    cmd: null,
                    exitCode: null,
                    succeeded: false,
                    err: me.Evidence,
                    initiator: ChangeInitiator.System,
                    nowUtc: nowUtc);
                break;
        }
    }

    private const int MaxRevertAttempts = 5;

    /// <summary>
    /// Whether a system mitigation can be forgotten after a revert attempt: yes when it succeeded (or there was
    /// nothing to revert); after a failure only once it has failed <see cref="MaxRevertAttempts"/> times (e.g. the
    /// device is gone), so a transient failure never leaves a device disarmed or a caller overridden for good.
    /// </summary>
    private static bool ShouldDropAfterRevert(TemporaryMitigationRecord m, PowerCommandResult? res)
    {
        if (res is null || res.Succeeded)
        {
            return true;
        }

        m.RevertFailureCount++;
        return m.RevertFailureCount >= MaxRevertAttempts;
    }

    private void LogFailedRevert(TemporaryMitigationRecord m, PowerCommandResult? res, string reason, DateTimeOffset nowUtc) =>
        AppendLog(
            ChangeActionType.HeuristicMitigationExpired,
            target: $"{reason}: could not revert temporary system mitigation ({m.TargetName}); will retry",
            prev: m.Kind.ToString(),
            next: $"Revert failed ({m.RevertFailureCount}/{MaxRevertAttempts})",
            cmd: res?.CommandText,
            exitCode: res?.ExitCode,
            succeeded: false,
            err: res?.ErrorMessage,
            initiator: ChangeInitiator.System,
            nowUtc: nowUtc);

    private Task<PowerCommandResult?> ApplySystemMitigationAsync(TemporaryMitigationRecord m)
    {
        if (_mitigationController is null)
        {
            return Task.FromResult<PowerCommandResult?>(null);
        }

        if (m.Kind == MitigationKind.TemporaryRequestOverride)
        {
            var flags = m.MitigatedRequestFlags == PowerRequestTypeFlags.None
                ? PowerRequestTypeFlags.System
                : m.MitigatedRequestFlags;
            return _mitigationController.ApplyTemporaryRequestOverrideAsync(m.CallerType, m.RawTargetName, flags)
                .ContinueWith<PowerCommandResult?>(t =>
                {
                    var res = t.Result;
                    if (res.Succeeded)
                    {
                        m.PreviousOverrideFlags = res.PreviousOverrideFlags ?? PowerRequestTypeFlags.None;
                        m.PreviousSystemState = m.PreviousOverrideFlags == PowerRequestTypeFlags.None
                            ? "NoOverride"
                            : $"Override:{m.PreviousOverrideFlags}";
                    }
                    return res;
                }, TaskScheduler.Default);
        }

        if (m.Kind == MitigationKind.TemporaryWakeArmDisable)
        {
            return _mitigationController.ApplyTemporaryDisableDeviceWakeAsync(m.RawTargetName)
                .ContinueWith<PowerCommandResult?>(t =>
                {
                    var res = t.Result;
                    if (res.Succeeded && !string.IsNullOrWhiteSpace(res.AppliedTarget))
                    {
                        m.AppliedTargetName = res.AppliedTarget;
                    }
                    return res;
                }, TaskScheduler.Default);
        }

        if (m.Kind == MitigationKind.TemporaryWakeTimerDisable)
        {
            return _mitigationController.ApplyTemporaryDisableTaskWakeAsync(WakeTimerSource.TryGetTaskPath(m.RawTargetName) ?? string.Empty)
                .ContinueWith<PowerCommandResult?>(t => t.Result, TaskScheduler.Default);
        }

        return Task.FromResult<PowerCommandResult?>(null);
    }

    private Task<PowerCommandResult?> RevertSystemMitigationAsync(TemporaryMitigationRecord m)
    {
        if (_mitigationController is null)
        {
            return Task.FromResult<PowerCommandResult?>(null);
        }

        if (m.Kind == MitigationKind.TemporaryRequestOverride)
        {
            // Put back the override the caller had before (None removes it; records from older versions have none)
            return _mitigationController.RemoveTemporaryRequestOverrideAsync(
                    m.CallerType, m.RawTargetName, m.PreviousOverrideFlags ?? PowerRequestTypeFlags.None)
                .ContinueWith<PowerCommandResult?>(t => t.Result, TaskScheduler.Default);
        }

        if (m.Kind == MitigationKind.TemporaryWakeArmDisable)
        {
            // Re-arm the exact device that was disarmed, which can be named differently from the wake source
            var device = string.IsNullOrWhiteSpace(m.AppliedTargetName) ? m.RawTargetName : m.AppliedTargetName;
            return _mitigationController.RestoreDeviceWakeAsync(device)
                .ContinueWith<PowerCommandResult?>(t => t.Result, TaskScheduler.Default);
        }

        if (m.Kind == MitigationKind.TemporaryWakeTimerDisable && WakeTimerSource.TryGetTaskPath(m.RawTargetName) is { } task)
        {
            return _mitigationController.RestoreTaskWakeAsync(task)
                .ContinueWith<PowerCommandResult?>(t => t.Result, TaskScheduler.Default);
        }

        return Task.FromResult<PowerCommandResult?>(null);
    }

    private sealed record SharedPolicySnapshot(
        PowerCompletionAction SleepAction,
        int PreSleepWarningSeconds,
        int MouseJitterTolerancePx,
        bool EnableGameDetection,
        int UnattendedGameFallbackMinutes,
        int GameAltTabGraceSeconds,
        bool RespectActiveRdpSession,
        int RdpIdleFallbackMinutes,
        int StreamIdleFallbackMinutes,
        int StreamEndedGraceMinutes,
        int StreamClientIdleMinutes);

    private static SharedPolicySnapshot CaptureSharedPolicy(SleepControlSettings s)
    {
        var p = s.PresenceAndMedia ?? new PresenceAndMediaPolicy();
        return new SharedPolicySnapshot(
            p.SleepAction,
            p.PreSleepWarningSeconds,
            p.MouseJitterTolerancePx,
            p.EnableGameDetection,
            p.UnattendedGameFallbackMinutes,
            p.GameAltTabGraceSeconds,
            p.RespectActiveRdpSession,
            p.RdpIdleFallbackMinutes,
            p.StreamIdleFallbackMinutes,
            p.StreamEndedGraceMinutes,
            p.StreamClientIdleMinutes);
    }

    private static SharedPolicySnapshot CaptureSharedPolicy(HeuristicConfig h) =>
        new(
            h.SleepAction,
            h.PreSleepWarningSeconds,
            h.MouseJitterTolerancePx,
            h.EnableGameDetection,
            h.UnattendedGameFallbackMinutes,
            h.GameAltTabGraceSeconds,
            h.RespectActiveRdpSession,
            h.RdpIdleFallbackMinutes,
            h.StreamIdleFallbackMinutes,
            h.StreamEndedGraceMinutes,
            h.StreamClientIdleMinutes);

    private static SharedPolicySnapshot CaptureSharedPolicy(AutoSleepConfig a) =>
        new(
            a.SleepAction,
            a.PreSleepWarningSeconds,
            a.MouseJitterTolerancePx,
            a.EnableGameDetection,
            a.UnattendedGameFallbackMinutes,
            a.GameAltTabGraceSeconds,
            a.RespectActiveRdpSession,
            a.RdpIdleFallbackMinutes,
            a.StreamIdleFallbackMinutes,
            a.StreamEndedGraceMinutes,
            a.StreamClientIdleMinutes);
}
