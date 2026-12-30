using Avalonia.Threading;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Services;

/// <summary>
/// Background timer wrapper around <see cref="SleepControlCoordinator"/>.
/// Runs telemetry sampling and evaluation off the UI thread even while MainWindow is hidden in the tray, as often as
/// <see cref="TickCadence"/> says: every second while a window shows live readouts, every 5 s while you're away and
/// the PC is being judged, and every 30 s otherwise.
/// </summary>
public sealed class SleepControlService : IDisposable
{
    private readonly SleepControlCoordinator _coordinator;
    private readonly ISystemTelemetryProvider _telemetry;
    private readonly CancellationTokenSource _cts = new();
    private static readonly TimeSpan StallCheckInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StallThreshold = TimeSpan.FromSeconds(30);

    private readonly Lock _immediateTicksLock = new();
    private readonly HashSet<Task> _inFlightImmediateTicks = [];
    private PeriodicTimer? _loopTimer;
    private volatile bool _liveUiActive;
    private Task? _loopTask;
    private volatile bool _disposed;
    private long _tickStartedMs;
    private int _consecutiveTickFailures;
    private volatile bool _stallReported;

    public SleepControlService(
        SleepControlConfigStore configStore,
        WakeGuardStore store,
        ISystemTelemetryProvider telemetry,
        ISystemPowerController powerController,
        Func<bool> _,
        Func<IReadOnlyList<ExternalRequestInfo>> externalRequestsProvider,
        Func<ActivePowerPlanInfo?> activePlanProvider,
        Func<PowerActionCountdownRequest, Task<CountdownOutcome>>? countdownPrompter = null,
        Action? onChangeLogMutated = null,
        ISystemMitigationController? mitigationController = null,
        Func<LastWakeInfo?>? lastWakeProvider = null,
        Func<CancellationToken, Task<IReadOnlyList<ExternalRequestInfo>>>? freshExternalRequestsRefresher = null,
        IHardwareProfileProvider? hardwareProfileProvider = null,
        Action? onMitigationsChanged = null)
    {
        _telemetry = telemetry;
        _coordinator = new SleepControlCoordinator(
            configStore,
            store,
            telemetry,
            powerController,
            externalRequestsProvider,
            activePlanProvider,
            countdownPrompter,
            onChangeLogMutated,
            initialNowUtc: null,
            mitigationController: mitigationController,
            lastWakeProvider: lastWakeProvider,
            freshExternalRequestsRefresher: freshExternalRequestsRefresher,
            decisionLog: new DecisionLog(DecisionLog.DefaultDirectory()),
            hardwareProfileProvider: hardwareProfileProvider,
            onMitigationsChanged: onMitigationsChanged);

        _coordinator.StateChanged += (_, s) =>
        {
            if (!_disposed)
            {
                StateChanged?.Invoke(this, s);
            }
        };
    }

    public SleepControlSettings Settings => _coordinator.Settings;
    public SleepControlLiveState? LatestState => _coordinator.LatestState;
    public bool IsKeepAwakeActive => _coordinator.IsKeepAwakeActive;
    public bool IsHoldingWakeLock => _coordinator.IsHoldingWakeLock;
    public bool IsWakelockWorthAlerting(string canonicalKey) => _coordinator.IsWakelockWorthAlerting(canonicalKey);
    public IReadOnlyList<TemporaryMitigationRecord> GetActiveRequestMitigations() => _coordinator.GetActiveRequestMitigations();
    public IReadOnlyList<TemporaryMitigationRecord> GetActiveTemporaryMitigations() => _coordinator.GetActiveTemporaryMitigations();
    public IReadOnlyList<GhostWakeIncident> GetRecentGhostWakes() => _coordinator.GetRecentGhostWakes();
    public bool IsHibernateAvailable => _coordinator.IsHibernateAvailable;
    public bool IsModernStandbyS0ix => _coordinator.IsModernStandbyS0ix;
    public MachineArchetype DetectedArchetype => _coordinator.DetectedArchetype;
    public MachineArchetype EffectiveArchetype => _coordinator.EffectiveArchetype;

    /// <inheritdoc cref="SleepControlCoordinator.SaveLearningNow"/>
    public void SaveLearningNow()
    {
        if (_disposed)
        {
            return;
        }
        _coordinator.SaveLearningNow();
    }

    public bool PollMediaPreview
    {
        get => _coordinator.PollMediaPreview;
        set => _coordinator.PollMediaPreview = value;
    }

    public bool PollHeuristicPreview
    {
        get => _coordinator.PollHeuristicPreview;
        set => _coordinator.PollHeuristicPreview = value;
    }

    /// <summary>
    /// Whether a WakeGuard window is showing live readouts: they refresh every second, and tick at once when one opens.
    /// </summary>
    public bool LiveUiActive
    {
        get => _liveUiActive;
        set
        {
            if (_disposed || _liveUiActive == value)
            {
                return;
            }
            _liveUiActive = value;
            if (_telemetry is WindowsSystemTelemetryProvider windowsTelemetry)
            {
                windowsTelemetry.LiveUiActive = value;
            }
            _coordinator.LiveUiActive = value;
            UpdateTickPeriod();
            if (value)
            {
                ScheduleImmediateTick();
            }
        }
    }

    private void UpdateTickPeriod()
    {
        if (_disposed)
        {
            return;
        }
        try
        {
            if (_telemetry is WindowsSystemTelemetryProvider windowsTelemetry)
            {
                windowsTelemetry.PreSleepStepUpActive = TickCadence.ShouldStepUp(_coordinator.LatestState);
            }
            if (_loopTimer is { } timer)
            {
                var period = TickCadence.Next(_coordinator.LatestState, _liveUiActive);
                if (timer.Period != period)
                {
                    timer.Period = period;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Shutting down
        }
    }

    public event EventHandler<SleepControlLiveState>? StateChanged;

    public void StartLoop()
    {
        if (_loopTask is not null || _disposed)
        {
            return;
        }

        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var watchdog = new Timer(_ => CheckForStalledTick(), null, StallCheckInterval, StallCheckInterval);

        await SafeTickAsync("startup").ConfigureAwait(false);

        using var timer = new PeriodicTimer(TickCadence.Next(_coordinator.LatestState, _liveUiActive));
        _loopTimer = timer;
        var lastLoopTickUtc = DateTimeOffset.UtcNow;
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var nowUtc = DateTimeOffset.UtcNow;
                if (nowUtc - lastLoopTickUtc > TimeSpan.FromMinutes(3))
                {
                    _coordinator.NotifySystemWakeDetected(nowUtc);
                }
                lastLoopTickUtc = nowUtc;

                if (!_coordinator.IsPromptOpen)
                {
                    await SafeTickAsync("loop").ConfigureAwait(false);
                }
                UpdateTickPeriod();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        finally
        {
            _loopTimer = null;
        }
    }

    /// <summary>
    /// Runs one tick and never lets an exception escape: a single faulted tick must not end the
    /// loop, or every live readout and auto-sleep decision freezes until restart.
    /// </summary>
    private async Task SafeTickAsync(string source, bool trackStall = true)
    {
        if (_disposed)
        {
            return;
        }

        if (trackStall)
        {
            Interlocked.Exchange(ref _tickStartedMs, Environment.TickCount64);
        }

        try
        {
            await TickAsync(DateTimeOffset.UtcNow).ConfigureAwait(false);
            _consecutiveTickFailures = 0;
        }
        catch (OperationCanceledException) when (_disposed || _cts.IsCancellationRequested)
        {
            // Shutdown
        }
        catch (Exception ex)
        {
            var failures = ++_consecutiveTickFailures;
            // Log the first few failures in a row, then only every 60th, to keep a persistent fault from flooding the log.
            if (failures <= 3 || failures % 60 == 0)
            {
                CrashLogger.LogException($"SleepControlService.Tick ({source}, consecutive failure #{failures})", ex);
            }
        }
        finally
        {
            if (trackStall)
            {
                Interlocked.Exchange(ref _tickStartedMs, 0);
                _stallReported = false;
            }
        }
    }

    private void CheckForStalledTick()
    {
        var started = Interlocked.Read(ref _tickStartedMs);
        if (started == 0 || _stallReported || _coordinator.IsPromptOpen)
        {
            return;
        }

        var runningFor = TimeSpan.FromMilliseconds(Environment.TickCount64 - started);
        if (runningFor < StallThreshold)
        {
            return;
        }

        _stallReported = true;
        CrashLogger.LogMessage(
            "SleepControlService.Watchdog",
            $"Sleep-control tick has not completed for {runningFor.TotalSeconds:0}s; live readouts are frozen until it returns.");
    }

    private void ScheduleImmediateTick()
    {
        if (_disposed || _cts.IsCancellationRequested)
        {
            return;
        }

        Task task;
        lock (_immediateTicksLock)
        {
            if (_disposed || _cts.IsCancellationRequested)
            {
                return;
            }

            task = Task.Run(() => SafeTickAsync("immediate", trackStall: false));
            _inFlightImmediateTicks.Add(task);
        }

        _ = task.ContinueWith(
            t =>
            {
                lock (_immediateTicksLock)
                {
                    _inFlightImmediateTicks.Remove(t);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    internal int PendingImmediateTickCount
    {
        get
        {
            lock (_immediateTicksLock)
            {
                return _inFlightImmediateTicks.Count;
            }
        }
    }

    public void NotifySystemSuspending()
    {
        if (_disposed)
        {
            return;
        }
        _coordinator.NotifySystemSuspending();
    }

    public void NotifySystemWakeDetected()
    {
        if (_disposed)
        {
            return;
        }
        _coordinator.NotifySystemWakeDetected();
    }

    public void NotifySystemResumed(LastWakeInfo? wakeInfo = null)
    {
        if (_disposed)
        {
            return;
        }
        _coordinator.NotifySystemResumed(null, wakeInfo);
    }

    public async Task<bool> UndoHeuristicMitigationAsync(string mitigationId)
    {
        var ok = await _coordinator.UndoHeuristicMitigationAsync(mitigationId).ConfigureAwait(false);
        ScheduleImmediateTick();
        return ok;
    }

    public async Task<bool> ProbeHeuristicMitigationNowAsync(string mitigationId)
    {
        var ok = await _coordinator.ProbeHeuristicMitigationNowAsync(mitigationId).ConfigureAwait(false);
        ScheduleImmediateTick();
        return ok;
    }

    public async Task<bool> AlwaysAllowHeuristicTargetAsync(string targetOrMitigationId)
    {
        var ok = await _coordinator.AlwaysAllowHeuristicTargetAsync(targetOrMitigationId).ConfigureAwait(false);
        ScheduleImmediateTick();
        return ok;
    }

    public void SetMode(SleepControlMode mode, ChangeInitiator initiator = ChangeInitiator.User, string? reason = null)
    {
        _coordinator.SetMode(mode, initiator, reason);
        ScheduleImmediateTick();
    }

    public void StartKeepAwake(int? presetDurationMinutes, ChangeInitiator initiator = ChangeInitiator.User, string? reason = null)
    {
        _coordinator.StartKeepAwake(presetDurationMinutes, initiator, reason);
        ScheduleImmediateTick();
    }

    public void ExtendKeepAwakeTimer(int addMinutes)
    {
        _coordinator.ExtendKeepAwakeTimer(addMinutes);
        ScheduleImmediateTick();
    }

    public void DelayAutoSleep(int addMinutes)
    {
        _coordinator.DelayAutoSleep(addMinutes);
        ScheduleImmediateTick();
    }

    public void DelayHeuristic(int addMinutes)
    {
        _coordinator.DelayHeuristic(addMinutes);
        ScheduleImmediateTick();
    }

    public IReadOnlyList<LearnedAdjustment> GetLearnedAdjustments() => _coordinator.GetLearnedAdjustments();

    public IReadOnlyList<LearningChangeEvent> GetRecentLearningChanges() => _coordinator.GetRecentLearningChanges();

    public IReadOnlyList<LockedOrIgnoredItem> GetLockedOrIgnoredItems() => _coordinator.GetLockedOrIgnoredItems();

    public IReadOnlySet<string> GetAlwaysAllowedCallerKeys() => _coordinator.GetAlwaysAllowedCallerKeys();

    public SleepControlCoordinator Coordinator => _coordinator;

    public async Task<bool> UndoLearnedAdjustmentAsync(string adjustmentId)
    {
        var ok = await _coordinator.UndoLearnedAdjustmentAsync(adjustmentId).ConfigureAwait(false);
        ScheduleImmediateTick();
        return ok;
    }

    public async Task<bool> RestoreLockedItemAsync(string lockedKey)
    {
        var ok = await _coordinator.RestoreLockedItemAsync(lockedKey).ConfigureAwait(false);
        ScheduleImmediateTick();
        return ok;
    }

    public void SyncGameIgnoreList(IReadOnlyList<string> allowlist, IReadOnlyList<string> ignoreList)
    {
        _coordinator.SyncGameIgnoreList(allowlist, ignoreList);
        ScheduleImmediateTick();
    }

    public async Task ResetLearningAsync()
    {
        await _coordinator.ResetLearningAsync().ConfigureAwait(false);
        ScheduleImmediateTick();
    }

    public void ResetHeuristicBaseline()
    {
        _coordinator.ResetHeuristicBaseline();
        ScheduleImmediateTick();
    }

    public void SetArchetypeOverride(MachineArchetype overrideValue)
    {
        _coordinator.SetArchetypeOverride(overrideValue);
        ScheduleImmediateTick();
    }

    public string ExportLearnedProfileJson() => _coordinator.ExportLearnedProfileJson();

    public async Task<LearnedProfileImportResult> ImportLearnedProfileJsonAsync(string json)
    {
        var result = await _coordinator.ImportLearnedProfileJsonAsync(json).ConfigureAwait(false);
        ScheduleImmediateTick();
        return result;
    }

    public async Task ReloadFromStoreAsync()
    {
        await _coordinator.ReloadFromStoreAsync().ConfigureAwait(false);
        ScheduleImmediateTick();
    }

    public bool RemoveAlwaysAllowedKey(string? canonicalKey, string? canonicalName)
    {
        var removed = _coordinator.RemoveAlwaysAllowedKey(canonicalKey, canonicalName);
        if (removed)
        {
            ScheduleImmediateTick();
        }
        return removed;
    }

    public void UpdateSettings(Action<SleepControlSettings> mutator, bool resetKeepAwakeTimerIfRunning = false)
    {
        _coordinator.UpdateSettings(mutator, resetKeepAwakeTimerIfRunning);
        ScheduleImmediateTick();
    }

    public IReadOnlyList<string> GetNetworkAdapterNames() => _coordinator.GetNetworkAdapterNames();
    public IReadOnlyList<string> GetRunningProcessNames() => _coordinator.GetRunningProcessNames();

    public Task<bool> ExecuteQuickPowerActionAsync(
        PowerCompletionAction action,
        ChangeInitiator initiator = ChangeInitiator.User,
        DateTimeOffset? nowOverrideUtc = null) =>
        _coordinator.ExecuteQuickPowerActionAsync(action, initiator, nowOverrideUtc);

    public Task<SleepControlLiveState> TickAsync(DateTimeOffset nowUtc)
    {
        if (_telemetry is WindowsSystemTelemetryProvider windowsTelemetry)
        {
            windowsTelemetry.PreSleepStepUpActive = TickCadence.ShouldStepUp(_coordinator.LatestState);
        }
        return _coordinator.TickAsync(nowUtc);
    }

    public void Dispose()
    {
        Task[] pendingImmediate;
        lock (_immediateTicksLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            pendingImmediate = [.. _inFlightImmediateTicks];
            _inFlightImmediateTicks.Clear();
        }

        _cts.Cancel();
        try { _loopTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        if (pendingImmediate.Length > 0)
        {
            try { Task.WhenAll(pendingImmediate).Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
        _cts.Dispose();

        _coordinator.Dispose();
        if (_telemetry is IDisposable dispTelemetry)
        {
            try { dispTelemetry.Dispose(); } catch { }
        }
    }
}
