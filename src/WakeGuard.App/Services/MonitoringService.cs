using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Services;

public sealed record LiveMonitorSnapshot(
    DateTimeOffset CapturedUtc,
    ActivePowerPlanInfo ActivePlan,
    IdleSnapshot Idle,
    DisplayState DisplayState,
    LastWakeInfo LastWake,
    PollEvaluationResult Evaluation,
    IReadOnlyList<ParsedPowerOverride> LiveOverrides,
    TrayStatusColor StatusColor,
    string StatusLine,
    bool IsPaused,
    DateTimeOffset? PauseUntilUtc,
    string? PollError);

public sealed record OffenderToastAlert(
    EvaluatedPowerRequest Request,
    bool IsDisplayViolation,
    bool IsSleepViolation,
    AudioDriverAttribution? AudioAttribution);

/// <summary>
/// Background 30-second monitoring engine running off the UI thread.
/// Coordinates <c>powercfg /requests</c>, cached <c>/requestsoverride</c>, live <c>PowrProf.dll</c>
/// timeouts, clamped <c>GetLastInputInfo</c>, WASAPI audio attribution (on demand),
/// and <c>PollEvaluator</c> persistence.
/// </summary>
public sealed class MonitoringService : IDisposable
{
    private readonly WakeGuardStore _store;
    private readonly IProcessRunner _runner;
    private readonly PowerRequestsParser _requestsParser;
    private readonly PowerOverridesParser _overridesParser;
    private readonly IPowerSchemeReader _schemeReader;
    private readonly IIdleTimeProvider _idleProvider;
    private readonly ILastWakeSourceProvider _lastWakeProvider;
    private readonly PollEvaluator _evaluator;
    private readonly PowerBroadcastListener _powerListener;

    private readonly SemaphoreSlim _pollLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<string> _ignoreOnceKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _toastedInEpisodeKeys = new(StringComparer.OrdinalIgnoreCase);

    private PeriodicTimer? _loopTimer;
    private int _pollIntervalSeconds = 30;
    private volatile bool _liveUiActive;
    private DateTimeOffset _lastPollUtc = DateTimeOffset.MinValue;
    private bool _toastNotificationsEnabled = true;

    private Task? _loopTask;
    private IReadOnlyList<ParsedPowerOverride> _cachedOverrides = [];
    private DateTimeOffset _lastOverridesRefreshUtc = DateTimeOffset.MinValue;
    private LastWakeInfo _lastWake = new(null, "Checking...", string.Empty, "Pending");
    private bool _needsLastWakeRefresh = true;
    private bool _pendingJustResumed;
    private int _pruneCounter;

    private volatile IReadOnlyList<ExternalRequestInfo> _cachedActiveExternalRequests = [];
    private volatile bool _externalRequestsCacheDirty = true;
    private bool _isPaused;
    private DateTimeOffset? _pauseUntilUtc;
    private Func<bool>? _isSelfKeepAwakeActiveProvider;
    private bool _disposed;

    public MonitoringService(
        WakeGuardStore store,
        IProcessRunner runner,
        PowerRequestsParser requestsParser,
        PowerOverridesParser overridesParser,
        IPowerSchemeReader schemeReader,
        IIdleTimeProvider idleProvider,
        ILastWakeSourceProvider lastWakeProvider,
        PollEvaluator evaluator,
        PowerBroadcastListener powerListener)
    {
        _store = store;
        _runner = runner;
        _requestsParser = requestsParser;
        _overridesParser = overridesParser;
        _schemeReader = schemeReader;
        _idleProvider = idleProvider;
        _lastWakeProvider = lastWakeProvider;
        _evaluator = evaluator;
        _powerListener = powerListener;

        _powerListener.ActivePowerSchemeChanged += (_, _) => _ = TriggerRefreshAsync(forceOverrideRefresh: false);
        _powerListener.DisplayStateChanged += (_, _) => _ = TriggerRefreshAsync(forceOverrideRefresh: false);
        _powerListener.SystemResumed += (_, _) =>
        {
            _pendingJustResumed = true;
            _needsLastWakeRefresh = true;
            _ = TriggerRefreshAsync(forceOverrideRefresh: true);
        };

        ReloadRuntimeSettings();
    }

    public void ReloadRuntimeSettings()
    {
        var pollSec = ParseClampedInt(_store.GetAppSetting("poll_interval_seconds"), 30, 5, 300);
        var graceSec = ParseClampedInt(_store.GetAppSetting("grace_buffer_seconds"), 60, 0, 600);
        var retentionDays = ParseClampedInt(_store.GetAppSetting("snapshot_retention_days"), 14, 1, 365);
        _toastNotificationsEnabled = !string.Equals(
            _store.GetAppSetting("toast_notifications_enabled"),
            "false",
            StringComparison.OrdinalIgnoreCase);

        _pollIntervalSeconds = pollSec;
        if (_loopTimer is { } timer)
        {
            try
            {
                timer.Period = TimeSpan.FromSeconds(pollSec);
            }
            catch
            {
                // Ignored if timer was disposed during shutdown
            }
        }

        _evaluator.UpdateOptions(new PollEvaluatorOptions
        {
            GraceBufferSeconds = graceSec,
            SnapshotIdleThresholdSeconds = 300,
            SnapshotRetentionDays = retentionDays
        });
    }

    private static int ParseClampedInt(string? raw, int fallback, int min, int max) =>
        int.TryParse(raw?.Trim(), out var v) ? Math.Clamp(v, min, max) : fallback;

    public LiveMonitorSnapshot? LatestSnapshot { get; private set; }
    public event EventHandler<LiveMonitorSnapshot>? SnapshotUpdated;
    public event EventHandler<OffenderToastAlert>? ToastAlertRequested;

    public void SetSelfKeepAwakeProvider(Func<bool> provider)
    {
        _isSelfKeepAwakeActiveProvider = provider;
    }

    /// <summary>Lets the active sleep mode veto toasts for wakelocks it considers legitimate (see Heuristic).</summary>
    public void SetToastWorthinessFilter(Func<string, bool> isWorthAlerting)
    {
        _isWakelockWorthAlerting = isWorthAlerting;
    }

    private Func<string, bool>? _isWakelockWorthAlerting;

    public void InvalidateExternalRequestsCache()
    {
        _externalRequestsCacheDirty = true;
    }

    public IReadOnlyList<ExternalRequestInfo> GetActiveExternalRequests()
    {
        if (_isPaused || LatestSnapshot is not { } snap)
        {
            return [];
        }

        if (!_externalRequestsCacheDirty)
        {
            return _cachedActiveExternalRequests;
        }

        var built = BuildExternalRequests(snap.Evaluation.EvaluatedRequests, snap.Evaluation.AudioAttributions);
        _cachedActiveExternalRequests = built;
        _externalRequestsCacheDirty = false;
        return built;
    }

    public async Task<IReadOnlyList<ExternalRequestInfo>> RefreshActiveExternalRequestsNowAsync(CancellationToken ct = default)
    {
        if (_disposed || _isPaused)
        {
            return [];
        }

        try
        {
            var reqRes = await _runner.RunAsync(CommandBuilder.BuildQueryRequests(), ct).ConfigureAwait(false);
            if (!reqRes.IsSuccess)
            {
                return GetActiveExternalRequests();
            }

            var rawRequests = _requestsParser.Parse(reqRes.StandardOutput);
            var (evaluated, audioAttribs) = _evaluator.EvaluateRawRequests(rawRequests, _cachedOverrides);
            var fresh = BuildExternalRequests(evaluated, audioAttribs);
            _cachedActiveExternalRequests = fresh;
            _externalRequestsCacheDirty = false;
            return fresh;
        }
        catch
        {
            return GetActiveExternalRequests();
        }
    }

    private IReadOnlyList<ExternalRequestInfo> BuildExternalRequests(
        IReadOnlyList<EvaluatedPowerRequest> evaluated,
        IReadOnlyDictionary<string, AudioDriverAttribution> audioAttributions)
    {
        var allowedKeys = _store.GetEntitiesOrdered(includeInstances: false)
            .Where(e => e.Status == EntityStatus.Allowed)
            .Select(e => e.CanonicalKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return evaluated
            .Where(r => r.Classification == RequestClassification.Blocking
                        && !PollEvaluator.IsWakeGuardSelfIdentity(r.Identity))
            .GroupBy(r => r.Identity.CanonicalKey, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                var name = string.IsNullOrWhiteSpace(first.Identity.CanonicalName)
                    ? first.Request.RawCallerName
                    : first.Identity.CanonicalName;
                var flags = g.Aggregate(
                    PowerRequestTypeFlags.None,
                    (acc, x) => acc | PowerRequestTypeHelper.ToFlag(x.Request.Category));
                var reason = g.Select(x => x.Request.Reason).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));
                var isSilentAudioDriver = false;
                if (first.Identity.CallerType == CallerType.Driver
                    && audioAttributions.TryGetValue(first.Request.RawCallerName, out var attr))
                {
                    isSilentAudioDriver = attr.Sessions.All(s => s.Session.Activity == AudioSessionActivity.Silent);
                }
                else if (first.Identity.CallerType == CallerType.Driver
                         && !string.IsNullOrWhiteSpace(reason)
                         && reason.Contains("audio stream", StringComparison.OrdinalIgnoreCase))
                {
                    // Even if audioAttributions had no entry because enumerator returned 0 sessions, flag if driver cites audio stream
                    isSilentAudioDriver = true;
                }

                var isAllowed = allowedKeys.Contains(g.Key);
                return new ExternalRequestInfo(
                    name,
                    flags,
                    isAllowed,
                    first.Identity.CallerType,
                    g.Key,
                    first.Request.RawCallerName,
                    Reason: reason,
                    IsSilentAudioDriverRequest: isSilentAudioDriver);
            })
            .OrderBy(e => e.CallerName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<LastWakeInfo> RefreshLastWakeAsync(DateTimeOffset resumedUtc, CancellationToken ct = default)
    {
        _needsLastWakeRefresh = false;
        try
        {
            var fresh = await _lastWakeProvider.GetLastWakeAsync(resumedUtc, ct).ConfigureAwait(false);
            _lastWake = fresh;
            return fresh;
        }
        catch
        {
            return _lastWake;
        }
    }

    public IReadOnlyList<string> GetActiveExternalBlockingCallers() =>
        GetActiveExternalRequests().Select(e => e.CallerName).ToList();

    public ActivePowerPlanInfo? GetLatestActivePlan() => LatestSnapshot?.ActivePlan;
    public LastWakeInfo GetLatestWakeInfo() => _lastWake;

    public void Start()
    {
        if (_loopTask is not null)
        {
            return;
        }

        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public void Pause(TimeSpan? duration)
    {
        _isPaused = true;
        _pauseUntilUtc = duration is { } d ? DateTimeOffset.UtcNow + d : null;
        if (LatestSnapshot is { } prev)
        {
            var pausedSnap = prev with
            {
                IsPaused = true,
                PauseUntilUtc = _pauseUntilUtc,
                StatusColor = TrayStatusColor.Gray,
                StatusLine = FormatPausedLine(_pauseUntilUtc)
            };
            LatestSnapshot = pausedSnap;
            SnapshotUpdated?.Invoke(this, pausedSnap);
        }
    }

    public void Resume()
    {
        _isPaused = false;
        _pauseUntilUtc = null;
        _ = TriggerRefreshAsync(forceOverrideRefresh: true);
    }

    public void IgnoreOnce(string canonicalKey)
    {
        if (!string.IsNullOrWhiteSpace(canonicalKey))
        {
            _ignoreOnceKeys.Add(canonicalKey);
        }
    }

    /// <summary>
    /// Whether a WakeGuard window is showing live readouts: timed scans then run at the configured interval even while
    /// you're at the PC, and one runs at once if the last is older than that.
    /// </summary>
    public bool LiveUiActive
    {
        get => _liveUiActive;
        set
        {
            if (_liveUiActive == value)
            {
                return;
            }
            _liveUiActive = value;
            if (value && DateTimeOffset.UtcNow - _lastPollUtc >= TimeSpan.FromSeconds(_pollIntervalSeconds))
            {
                _ = TriggerRefreshAsync(forceOverrideRefresh: false);
            }
        }
    }

    public Task TriggerRefreshAsync(bool forceOverrideRefresh = true) =>
        ExecutePollOnceAsync(forceOverrideRefresh, _cts.Token);

    private async Task RunLoopAsync(CancellationToken ct)
    {
        // Initial immediate poll
        await SafePollAsync(forceOverrideRefresh: true, ct).ConfigureAwait(false);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_pollIntervalSeconds));
        _loopTimer = timer;
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (!ShouldRunTimedPoll())
                {
                    continue;
                }
                await SafePollAsync(forceOverrideRefresh: false, ct).ConfigureAwait(false);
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

    /// <summary>Timed scans thin out to every two minutes while you're at the PC (see TickCadence).</summary>
    private bool ShouldRunTimedPoll()
    {
        var now = DateTimeOffset.UtcNow;
        TimeSpan inputIdle;
        try
        {
            inputIdle = _idleProvider.GetIdleSnapshot(now, _powerListener.LastResumeUtc).RawIdleTime;
        }
        catch
        {
            return true;
        }
        return TickCadence.ShouldScanWakelocks(inputIdle, _liveUiActive, now - _lastPollUtc);
    }

    /// <summary>
    /// Loop-side guard: ExecutePollOnceAsync catches most failures, but its error path (and the
    /// lock wait) can still throw; anything escaping here would end the polling loop for good.
    /// </summary>
    private async Task SafePollAsync(bool forceOverrideRefresh, CancellationToken ct)
    {
        try
        {
            await ExecutePollOnceAsync(forceOverrideRefresh, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("MonitoringService.RunLoop", ex);
        }
    }

    private async Task ExecutePollOnceAsync(bool forceOverrideRefresh, CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested)
        {
            return;
        }

        if (!await _pollLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            _lastPollUtc = now;

            if (_isPaused)
            {
                if (_pauseUntilUtc is { } until && now >= until)
                {
                    _isPaused = false;
                    _pauseUntilUtc = null;
                }
                else
                {
                    if (LatestSnapshot is { } prev)
                    {
                        var pausedSnap = prev with
                        {
                            CapturedUtc = now,
                            IsPaused = true,
                            PauseUntilUtc = _pauseUntilUtc,
                            StatusColor = TrayStatusColor.Gray,
                            StatusLine = FormatPausedLine(_pauseUntilUtc)
                        };
                        LatestSnapshot = pausedSnap;
                        SnapshotUpdated?.Invoke(this, pausedSnap);
                    }
                    return;
                }
            }

            string? pollError = null;

            if (_needsLastWakeRefresh)
            {
                _needsLastWakeRefresh = false;
                try
                {
                    var resumeAnchor = _powerListener.LastResumeUtc;
                    _lastWake = await _lastWakeProvider.GetLastWakeAsync(resumeAnchor, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    pollError = $"Last wake query failed: {ex.Message}";
                }
            }

            if (forceOverrideRefresh || (now - _lastOverridesRefreshUtc) >= TimeSpan.FromMinutes(2))
            {
                try
                {
                    var ovRes = await _runner.RunAsync(CommandBuilder.BuildQueryOverrides(), ct).ConfigureAwait(false);
                    if (ovRes.IsSuccess)
                    {
                        _cachedOverrides = _overridesParser.Parse(ovRes.StandardOutput);
                        _lastOverridesRefreshUtc = now;
                    }
                    else
                    {
                        pollError ??= $"powercfg /requestsoverride failed (exit {ovRes.ExitCode}): {ovRes.StandardError.Trim()}";
                    }
                }
                catch (Exception ex)
                {
                    pollError ??= $"Override query failed: {ex.Message}";
                }
            }

            IReadOnlyList<ParsedPowerRequest> activeRequests = [];
            try
            {
                var reqRes = await _runner.RunAsync(CommandBuilder.BuildQueryRequests(), ct).ConfigureAwait(false);
                if (reqRes.IsSuccess)
                {
                    activeRequests = _requestsParser.Parse(reqRes.StandardOutput);
                }
                else
                {
                    pollError ??= $"powercfg /requests failed (exit {reqRes.ExitCode}): {reqRes.StandardError.Trim()}";
                }
            }
            catch (Exception ex)
            {
                pollError ??= $"powercfg /requests failed: {ex.Message}";
            }

            ActivePowerPlanInfo plan;
            try
            {
                plan = _schemeReader.ReadActivePlan();
            }
            catch (Exception ex)
            {
                pollError ??= $"Active power plan read failed: {ex.Message}";
                plan = LatestSnapshot?.ActivePlan ?? new ActivePowerPlanInfo(Guid.Empty, "Unknown", 0, 0);
            }

            var idle = _idleProvider.GetIdleSnapshot(now, _powerListener.LastResumeUtc);
            var displayState = _powerListener.CurrentDisplayState;
            var justResumed = _pendingJustResumed;
            _pendingJustResumed = false;

            var eval = _evaluator.EvaluateTick(
                plan,
                idle,
                displayState,
                activeRequests,
                _cachedOverrides,
                now,
                justResumed,
                _isSelfKeepAwakeActiveProvider?.Invoke() ?? false);

            if (++_pruneCounter >= 120) // roughly hourly
            {
                _pruneCounter = 0;
                _evaluator.PruneOldSnapshots(now);
            }

            var (statusColor, statusLine) = ComputeBannerStatus(eval);

            var snapshot = new LiveMonitorSnapshot(
                now,
                plan,
                idle,
                displayState,
                _lastWake,
                eval,
                _cachedOverrides,
                statusColor,
                statusLine,
                IsPaused: false,
                PauseUntilUtc: null,
                pollError);

            LatestSnapshot = snapshot;
            _cachedActiveExternalRequests = BuildExternalRequests(eval.EvaluatedRequests, eval.AudioAttributions);
            _externalRequestsCacheDirty = false;
            SnapshotUpdated?.Invoke(this, snapshot);

            EvaluateToastAlerts(eval);
        }
        catch (OperationCanceledException)
        {
            // Shutdown
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("MonitoringService.ExecutePollOnceAsync", ex);
            if (LatestSnapshot is { } prev)
            {
                var errSnap = prev with { PollError = $"Monitoring error: {ex.Message}" };
                LatestSnapshot = errSnap;
                SnapshotUpdated?.Invoke(this, errSnap);
            }
        }
        finally
        {
            _pollLock.Release();
        }
    }

    private void EvaluateToastAlerts(PollEvaluationResult eval)
    {
        var blockingKeys = eval.EvaluatedRequests
            .Where(r => r.Classification == RequestClassification.Blocking)
            .Select(r => r.Identity.CanonicalKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _ignoreOnceKeys.RemoveWhere(k => !blockingKeys.Contains(k));
        _toastedInEpisodeKeys.RemoveWhere(k => !blockingKeys.Contains(k));

        if (!_toastNotificationsEnabled || (!eval.IsDisplayViolating && !eval.IsSleepViolating))
        {
            _toastedInEpisodeKeys.Clear();
            return;
        }

        var entities = _store.GetEntitiesOrdered(includeInstances: false)
            .ToDictionary(e => e.CanonicalKey, StringComparer.OrdinalIgnoreCase);

        foreach (var group in eval.EvaluatedRequests
                     .Where(r => r.Classification == RequestClassification.Blocking)
                     .GroupBy(r => r.Identity.CanonicalKey, StringComparer.OrdinalIgnoreCase))
        {
            var key = group.Key;
            if (_ignoreOnceKeys.Contains(key) || _toastedInEpisodeKeys.Contains(key))
            {
                continue;
            }

            if (entities.TryGetValue(key, out var existing) && existing.Status == EntityStatus.Allowed)
            {
                continue;
            }

            if (_isWakelockWorthAlerting is { } worth && !worth(key))
            {
                continue;
            }

            var sample = group.First();
            var blocksDisplay = eval.IsDisplayViolating && group.Any(g => g.Request.Category == PowerRequestCategory.Display);
            var blocksSleep = eval.IsSleepViolating && group.Any(g => (PowerRequestTypeHelper.ToFlag(g.Request.Category) & PowerRequestTypeHelper.SleepBlockingMask) != 0);
            if (!blocksDisplay && !blocksSleep)
            {
                continue;
            }

            eval.AudioAttributions.TryGetValue(sample.Request.RawCallerName, out var audioAttr);
            _toastedInEpisodeKeys.Add(key);
            ToastAlertRequested?.Invoke(this, new OffenderToastAlert(sample, blocksDisplay, blocksSleep, audioAttr));
            break; // One toast at a time to avoid stacking spam
        }
    }

    private static (TrayStatusColor Color, string Line) ComputeBannerStatus(PollEvaluationResult eval)
    {
        var blocking = eval.EvaluatedRequests
            .Where(r => r.Classification == RequestClassification.Blocking)
            .ToList();

        if (blocking.Count > 0)
        {
            var first = blocking[0];
            var flags = eval.EvaluatedRequests
                .Where(r => r.Classification == RequestClassification.Blocking
                            && string.Equals(r.Identity.CanonicalKey, first.Identity.CanonicalKey, StringComparison.OrdinalIgnoreCase))
                .Aggregate(PowerRequestTypeFlags.None, (acc, r) => acc | PowerRequestTypeHelper.ToFlag(r.Request.Category));

            var screenOnly = eval.IsDisplayViolating && !eval.IsSleepViolating && flags == PowerRequestTypeFlags.Display;
            var name = first.Identity.CallerType == CallerType.Process
                ? HeuristicAutoSleepEvaluator.FriendlyAppName(first.Identity.CanonicalName)
                : HeuristicAutoSleepEvaluator.FriendlyRequestName(new ExternalRequestInfo(
                    first.Identity.CanonicalName, flags, false, first.Identity.CallerType, first.Identity.CanonicalKey,
                    first.Request.RawCallerName, first.Request.Reason));

            var extra = blocking.Select(b => b.Identity.CanonicalKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() - 1;
            var suffix = extra > 0 ? $" (+{extra} more)" : string.Empty;
            return (TrayStatusColor.Red, screenOnly
                ? $"Screen kept on by {name}{suffix}"
                : $"Sleep blocked by {name}{suffix}");
        }

        var count = eval.EvaluatedRequests.Count(r => r.Classification == RequestClassification.Ignored);
        if (count > 0)
        {
            return (TrayStatusColor.Amber, $"Ignored: {count} request{(count == 1 ? string.Empty : "s")}");
        }

        if (eval.EvaluatedRequests.Any(r => r.Classification == RequestClassification.WakeGuardHold))
        {
            return (TrayStatusColor.Green, "Kept awake by WakeGuard");
        }

        return (TrayStatusColor.Green, "Can sleep");
    }

    private static string FormatPausedLine(DateTimeOffset? untilUtc) =>
        untilUtc is { } u
            ? $"Monitoring paused until {u.ToLocalTime():HH:mm}"
            : "Monitoring paused until resumed";

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        try { _loopTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
        _pollLock.Dispose();
    }
}
