using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Stateful evaluator for Auto-Sleep Guard: separates keyboard/mouse/XInput idle tracking,
/// enforces media & video playback protection (audible audio + grace hold, fullscreen apps,
/// and external Windows power requests), and optionally recommends active vs idle power plans.
/// </summary>
public sealed class AutoSleepEvaluator
{
    /// <summary>Mic/webcam stop pausing sleep once there's been no input for this long.</summary>
    public static readonly TimeSpan StaleCaptureInputIdle = TimeSpan.FromMinutes(60);

    private DateTimeOffset _armedUtc;
    private DateTimeOffset? _delaySleepUntilUtc;
    private DateTimeOffset? _lastMediaActivityUtc;
    private DateTimeOffset? _lastAudioStoppedCheckUtc;
    private string _lastMediaReason = "Media playback";
    private bool _displayTurnedOffSinceLastActivity;
    private bool _wasInUnattendedGameFallback;
    private DateTimeOffset? _lastPlanSwitchUtc;
    private readonly StreamEndTracker _streamEnd = new();
    private bool _wasStreamClientLeft;
    private readonly StreamingClientTracker _streamClients = new();

    // How long a client recognised only by how it streams waits (it could be a film at a high bitrate)
    private const int BehaviourClientMinIdleMinutes = 240;

    public void Reset(DateTimeOffset armedUtc)
    {
        _armedUtc = armedUtc;
        _delaySleepUntilUtc = null;
        _lastMediaActivityUtc = null;
        _lastAudioStoppedCheckUtc = null;
        _displayTurnedOffSinceLastActivity = false;
        _wasInUnattendedGameFallback = false;
        _streamEnd.Reset();
        _wasStreamClientLeft = false;
        _streamClients.Reset();
    }

    public void DelaySleep(TimeSpan delta, DateTimeOffset nowUtc)
    {
        _delaySleepUntilUtc = nowUtc + delta;
        _displayTurnedOffSinceLastActivity = false;
    }

    public void MarkDisplayTurnedOff()
    {
        _displayTurnedOffSinceLastActivity = true;
    }

    public void MarkPlanSwitched(DateTimeOffset nowUtc)
    {
        _lastPlanSwitchUtc = nowUtc;
    }

    public AutoSleepEvaluationResult Evaluate(
        AutoSleepConfig config,
        SystemTelemetrySnapshot telemetry,
        DateTimeOffset nowUtc)
    {
        var armedElapsed = nowUtc >= _armedUtc ? nowUtc - _armedUtc : TimeSpan.Zero;

        // Compute combined input idle for Game Unattended Fallback & RDP idle fallback checks
        var combinedInputIdle = telemetry.KeyboardIdle < telemetry.MouseIdle ? telemetry.KeyboardIdle : telemetry.MouseIdle;
        if (config.RespectXInputControllers && telemetry.HasConnectedController && telemetry.ControllerIdle < combinedInputIdle)
        {
            combinedInputIdle = telemetry.ControllerIdle;
        }

        // Native Windows Remote Desktop (RDP) session awareness
        // A host-and-viewer app viewing another PC from here isn't this PC being used from elsewhere
        var clientObs = _streamClients.Observe(telemetry, telemetry.RemoteSession, nowUtc);
        var remoteSession = clientObs.RemoteSession;
        var rdpActive = config.RespectActiveRdpSession && remoteSession is { IsRemoteActive: true };
        var remoteIdleLimit = RemoteSessionSnapshot.IdleLimitMinutes(remoteSession, config.RdpIdleFallbackMinutes, config.StreamIdleFallbackMinutes);
        var rdpWithinHold = rdpActive
            && (remoteIdleLimit <= 0 || combinedInputIdle < TimeSpan.FromMinutes(remoteIdleLimit));
        var remoteLabel = RemoteSessionSnapshot.Describe(remoteSession);

        // A stream of this PC that ended with nobody touching the PC since: you've gone back to the other device, so a
        // game or fullscreen app left on screen stops pausing sleep once the grace has passed
        _streamEnd.Observe(
            !string.IsNullOrWhiteSpace(remoteSession?.StreamingHost),
            StreamEndTracker.LocalInputIdle(telemetry, config.RespectXInputControllers),
            nowUtc);
        var streamGraceMinutes = Math.Clamp(config.StreamEndedGraceMinutes, 0, 60);
        var streamLeftUntouched = _streamEnd.IsLeftUntouched(streamGraceMinutes, nowUtc);

        string? rdpStatusNote = rdpWithinHold
            ? $"Active {remoteLabel} — holding sleep"
            : rdpActive
                ? $"{char.ToUpperInvariant(remoteLabel[0])}{remoteLabel[1..]} idle past {remoteIdleLimit}m fallback — sleep allowed"
                : _streamEnd.EndedUtc is { } streamEnded && streamGraceMinutes > 0
                    ? streamLeftUntouched
                        ? $"Stream ended {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(nowUtc - streamEnded)} ago, PC untouched since — a game or fullscreen app left on screen no longer pauses sleep"
                        : $"Stream ended {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(nowUtc - streamEnded)} ago, PC untouched since — a game or fullscreen app left on screen stops pausing sleep after {streamGraceMinutes}m"
                    : null;

        // Layered Game Detection + Unattended Game Menu Fallback
        var game = config.EnableGameDetection && telemetry.GameDetection is { IsGameDetected: true }
            ? telemetry.GameDetection
            : null;

        // A streaming client (Moonlight, Remote Desktop, ...) showing another PC here, untouched for long enough: its
        // video, sound, window and wakelock stop pausing sleep (see HeuristicConfig.StreamClientIdleMinutes)
        var streamClient = clientObs.Client;
        var streamClientMinutes = Math.Clamp(config.StreamClientIdleMinutes, 0, 480);
        if (clientObs.RecognisedByBehaviour && streamClientMinutes > 0)
        {
            streamClientMinutes = Math.Max(streamClientMinutes, BehaviourClientMinIdleMinutes);
        }
        var leftStreamClient = streamClient is not null
            && streamClientMinutes > 0
            && combinedInputIdle >= TimeSpan.FromMinutes(streamClientMinutes)
            && !rdpWithinHold
            && (telemetry.ActiveMicCaptureApps?.Count ?? 0) == 0
            && (telemetry.ActiveWebcamApps?.Count ?? 0) == 0
                ? streamClient
                : null;
        bool IsLeftStreamClient(string? app) => leftStreamClient is not null && StreamingClients.IsSame(app, leftStreamClient);
        if (leftStreamClient is not null)
        {
            if (!_wasStreamClientLeft)
            {
                // Its pause ends now: count idle from your last input, not from the last moment it paused sleep
                _lastMediaActivityUtc = null;
                _lastAudioStoppedCheckUtc = null;
                _wasStreamClientLeft = true;
            }
            var clientNote = $"{StreamingClients.DisplayName(leftStreamClient)} left streaming with no input for {(int)combinedInputIdle.TotalMinutes}m — no longer pausing sleep";
            rdpStatusNote = rdpStatusNote is null ? clientNote : $"{rdpStatusNote} · {clientNote}";
        }
        else
        {
            _wasStreamClientLeft = false;
        }

        var hasNonGameAudio = config.PauseDuringAudioPlayback
            && telemetry.ActiveAudioPlaybackApps.Any(a => !HeuristicAutoSleepEvaluator.MatchesGameProcess(a, game?.ProcessName) && !IsLeftStreamClient(a));
        var fallbackMinutes = Math.Clamp(config.UnattendedGameFallbackMinutes, 0, 480);
        var gameIdlePastLimit = config.EnableUnattendedGameFallback
            && fallbackMinutes > 0
            && combinedInputIdle >= TimeSpan.FromMinutes(fallbackMinutes);
        var gameLeftAfterStream = game is not null && streamLeftUntouched;
        var gameIsLeftStreamClient = game is not null && IsLeftStreamClient(game.ProcessName);
        var isUnattendedGameFallback = game is not null
            && (gameIdlePastLimit || gameLeftAfterStream || gameIsLeftStreamClient)
            && !hasNonGameAudio
            && !rdpWithinHold;

        string? gameStatusNote = null;
        if (game is not null)
        {
            var procLabel = string.IsNullOrWhiteSpace(game.ProcessName) ? "detected game" : game.ProcessName;
            var layerLabel = HeuristicAutoSleepEvaluator.FormatGameDetail(game);
            gameStatusNote = isUnattendedGameFallback
                ? gameLeftAfterStream && !gameIdlePastLimit
                    ? $"Game left running after the stream ended — unattended menu fallback active ({procLabel})"
                    : $"Game idle with no input for {(int)combinedInputIdle.TotalMinutes}m — unattended menu fallback active ({procLabel})"
                : $"Active gameplay — holding sleep ({procLabel}, {layerLabel})";
        }

        // Track Media, Game, RDP, and Request protection signals
        string? activeMediaSuppression = null;
        var filterApps = isUnattendedGameFallback || leftStreamClient is not null;
        var audibleApps = !filterApps
            ? telemetry.ActiveAudioPlaybackApps
            : telemetry.ActiveAudioPlaybackApps
                .Where(a => (!isUnattendedGameFallback || !HeuristicAutoSleepEvaluator.MatchesGameProcess(a, game?.ProcessName))
                            && !IsLeftStreamClient(a))
                .ToList();
        var hasAudibleAudio = config.PauseDuringAudioPlayback && audibleApps.Count > 0;
        // A mic or camera left open (virtual camera, voice-effects app) with no input for an hour isn't a call anyone
        // is in: stop letting it hold sleep off forever. (Real calls have audio, which pauses sleep on its own.)
        var captureIsFresh = combinedInputIdle < StaleCaptureInputIdle;
        var hasMicCapture = config.PauseDuringAudioPlayback && captureIsFresh && telemetry.ActiveMicCaptureApps is { Count: > 0 };
        var hasWebcamActive = (config.PauseDuringAudioPlayback || config.PauseDuringFullscreenApp)
                              && captureIsFresh
                              && telemetry.ActiveWebcamApps is { Count: > 0 };

        var fullscreenIsOnlyGame = isUnattendedGameFallback
            && (string.IsNullOrWhiteSpace(telemetry.FullscreenAppName) || HeuristicAutoSleepEvaluator.MatchesGameProcess(telemetry.FullscreenAppName, game?.ProcessName));
        var hasFullscreen = config.PauseDuringFullscreenApp
            && !telemetry.IsSessionLocked
            && telemetry.DisplayPowerState != DisplayState.Off
            && !streamLeftUntouched
            && telemetry.IsFullscreenAppActive
            && !fullscreenIsOnlyGame
            && !(leftStreamClient is not null && StreamingClients.IsOnScreen(telemetry, leftStreamClient));

        var externalCallers = !filterApps
            ? telemetry.ActiveExternalRequestCallers
            : telemetry.ActiveExternalRequestCallers
                .Where(c => (!isUnattendedGameFallback || !HeuristicAutoSleepEvaluator.MatchesGameProcess(c, game?.ProcessName))
                            && !IsLeftStreamClient(c))
                .ToList();
        var hasExternalRequest = config.RespectActivePowerRequests && telemetry.HasActiveExternalBlockingRequests && externalCallers.Count > 0;

        if (isUnattendedGameFallback)
        {
            if (!_wasInUnattendedGameFallback)
            {
                _lastMediaActivityUtc = null;
                _lastAudioStoppedCheckUtc = null;
                _wasInUnattendedGameFallback = true;
            }
        }
        else
        {
            _wasInUnattendedGameFallback = false;
        }

        if (rdpWithinHold)
        {
            activeMediaSuppression = $"Paused: active {remoteLabel}";
            _lastMediaActivityUtc = nowUtc;
        }
        else if (game is not null && !isUnattendedGameFallback)
        {
            var procLabel = string.IsNullOrWhiteSpace(game.ProcessName) ? "game" : game.ProcessName;
            var detail = HeuristicAutoSleepEvaluator.FormatGameDetail(game);
            activeMediaSuppression = game.IsInAltTabGrace && !detail.Contains("Alt-Tab grace", StringComparison.OrdinalIgnoreCase)
                ? $"Paused: active game in Alt-Tab grace ({procLabel})"
                : $"Paused: active game ({procLabel}, {detail})";
            _lastMediaReason = activeMediaSuppression;
            _lastMediaActivityUtc = nowUtc;
        }
        else if (hasAudibleAudio)
        {
            var appPreview = string.Join(", ", audibleApps.Take(3));
            _lastMediaReason = $"audio playing ({appPreview})";
            _lastMediaActivityUtc = nowUtc;
            _lastAudioStoppedCheckUtc = nowUtc;
            activeMediaSuppression = $"Paused: audio playing ({appPreview})";
        }
        else if (hasWebcamActive)
        {
            var camPreview = string.Join(", ", telemetry.ActiveWebcamApps!.Take(3));
            _lastMediaReason = $"webcam active ({camPreview})";
            _lastMediaActivityUtc = nowUtc;
            activeMediaSuppression = $"Paused: webcam active ({camPreview})";
        }
        else if (hasMicCapture)
        {
            var micPreview = string.Join(", ", telemetry.ActiveMicCaptureApps!.Take(3));
            _lastMediaReason = $"active microphone / call ({micPreview})";
            _lastMediaActivityUtc = nowUtc;
            activeMediaSuppression = $"Paused: microphone active ({micPreview})";
        }
        else if (hasFullscreen)
        {
            var fsName = string.IsNullOrWhiteSpace(telemetry.FullscreenAppName)
                ? "fullscreen app or video"
                : telemetry.FullscreenAppName;
            _lastMediaReason = $"fullscreen active ({fsName})";
            _lastMediaActivityUtc = nowUtc;
            activeMediaSuppression = $"Paused: {fsName} is fullscreen";
        }
        else if (hasExternalRequest)
        {
            var callers = string.Join(", ", externalCallers.Take(2));
            _lastMediaReason = $"active power request ({callers})";
            _lastMediaActivityUtc = nowUtc;
            activeMediaSuppression = $"Paused: active Windows power request ({callers})";
        }
        else if (!isUnattendedGameFallback && config.PauseDuringAudioPlayback && _lastAudioStoppedCheckUtc.HasValue && config.AudioGraceHoldSeconds > 0)
        {
            var graceSpan = TimeSpan.FromSeconds(Math.Clamp(config.AudioGraceHoldSeconds, 0, 120));
            var sinceAudioStopped = nowUtc - _lastAudioStoppedCheckUtc.Value;
            if (sinceAudioStopped < graceSpan)
            {
                var rem = graceSpan - sinceAudioStopped;
                _lastMediaActivityUtc = nowUtc;
                activeMediaSuppression = $"Paused: audio grace window ({Math.Ceiling(rem.TotalSeconds):F0}s left after {_lastMediaReason})";
            }
            else
            {
                _lastAudioStoppedCheckUtc = null;
            }
        }

        // Compute input-specific idle times
        var displayInputIdle = GetFilterIdle(config.DisplayIdleFilter, telemetry);
        var sleepInputIdle = GetFilterIdle(config.SleepIdleFilter, telemetry);

        // Reset display-off once guard when real user input occurred recently (< 2s)
        if (displayInputIdle < TimeSpan.FromSeconds(2) || sleepInputIdle < TimeSpan.FromSeconds(2))
        {
            _displayTurnedOffSinceLastActivity = false;
        }

        // Cap idle elapsed to armed duration and post-media baseline so ending a movie starts fresh timers.
        var postMediaElapsed = _lastMediaActivityUtc.HasValue
            ? (nowUtc >= _lastMediaActivityUtc.Value ? nowUtc - _lastMediaActivityUtc.Value : TimeSpan.Zero)
            : TimeSpan.MaxValue;

        TimeSpan ClampIdle(TimeSpan inputIdle)
        {
            var min = inputIdle < armedElapsed ? inputIdle : armedElapsed;
            if (postMediaElapsed < min) min = postMediaElapsed;
            return min < TimeSpan.Zero ? TimeSpan.Zero : min;
        }

        var effectiveDisplayIdle = config.DisplayIdleFilter == IdleInputFilter.Off
            ? (TimeSpan?)null
            : ClampIdle(displayInputIdle);

        var effectiveSleepIdle = config.SleepIdleFilter == IdleInputFilter.Off
            ? (TimeSpan?)null
            : ClampIdle(sleepInputIdle);

        // Include optional XInput controller activity
        if (config.RespectXInputControllers && telemetry.HasConnectedController)
        {
            if (effectiveDisplayIdle.HasValue && telemetry.ControllerIdle < effectiveDisplayIdle.Value)
                effectiveDisplayIdle = telemetry.ControllerIdle;
            if (effectiveSleepIdle.HasValue && telemetry.ControllerIdle < effectiveSleepIdle.Value)
                effectiveSleepIdle = telemetry.ControllerIdle;
        }

        // Respect manual Delay +15m
        if (effectiveSleepIdle.HasValue && _delaySleepUntilUtc.HasValue && nowUtc < _delaySleepUntilUtc.Value)
        {
            var delayRemaining = _delaySleepUntilUtc.Value - nowUtc;
            var sleepLimit = TimeSpan.FromMinutes(Math.Max(1, config.SleepIdleMinutes));
            var capped = sleepLimit - delayRemaining;
            if (capped < effectiveSleepIdle.Value)
            {
                effectiveSleepIdle = capped < TimeSpan.Zero ? TimeSpan.Zero : capped;
            }
        }

        TimeSpan? displayRemaining = null;
        var shouldTurnOffDisplays = false;
        if (config.DisplayIdleFilter != IdleInputFilter.Off && effectiveDisplayIdle.HasValue)
        {
            var target = TimeSpan.FromMinutes(Math.Max(1, config.DisplayIdleMinutes));
            var rem = target - effectiveDisplayIdle.Value;
            displayRemaining = rem > TimeSpan.Zero ? rem : TimeSpan.Zero;
            shouldTurnOffDisplays = telemetry.DisplayPowerState != DisplayState.Off
                && activeMediaSuppression is null
                && !_displayTurnedOffSinceLastActivity
                && effectiveDisplayIdle.Value >= target;
        }

        TimeSpan? sleepRemaining = null;
        var shouldTriggerSleepWarning = false;
        if (config.SleepIdleFilter != IdleInputFilter.Off && effectiveSleepIdle.HasValue)
        {
            var target = TimeSpan.FromMinutes(Math.Max(1, config.SleepIdleMinutes));
            var rem = target - effectiveSleepIdle.Value;
            sleepRemaining = rem > TimeSpan.Zero ? rem : TimeSpan.Zero;
            shouldTriggerSleepWarning = activeMediaSuppression is null
                && effectiveSleepIdle.Value >= target
                && (!_delaySleepUntilUtc.HasValue || nowUtc >= _delaySleepUntilUtc.Value);
        }

        // Optional Auto Power Plan Switcher (strictly OFF unless explicitly opted in)
        Guid? desiredPlanGuid = null;
        if (config.AutoPowerPlanSwitchEnabled && activeMediaSuppression is null)
        {
            var hasActiveGuid = Guid.TryParse(config.ActivePowerPlanGuid, out var activeGuid);
            var hasIdleGuid = Guid.TryParse(config.IdlePowerPlanGuid, out var idleGuid);
            if (hasActiveGuid && hasIdleGuid && activeGuid != idleGuid)
            {
                var planCooldownReady = !_lastPlanSwitchUtc.HasValue || nowUtc - _lastPlanSwitchUtc.Value >= TimeSpan.FromSeconds(10);
                if (planCooldownReady)
                {
                    var idleSource = telemetry.RawLastInputIdle;
                    if (config.RespectXInputControllers && telemetry.HasConnectedController && telemetry.ControllerIdle < idleSource)
                        idleSource = telemetry.ControllerIdle;
                    var effectivePlanIdle = idleSource < armedElapsed ? idleSource : armedElapsed;
                    var idleThreshold = TimeSpan.FromMinutes(Math.Max(1, config.PowerPlanIdleMinutes));

                    var wantGuid = effectivePlanIdle >= idleThreshold ? idleGuid : activeGuid;
                    if (telemetry.ActivePowerPlanGuid != wantGuid)
                    {
                        desiredPlanGuid = wantGuid;
                    }
                }
            }
        }

        var inputSourceDesc = BuildInputSourceLabel(config, telemetry);
        string summary;
        if (activeMediaSuppression is not null)
        {
            summary = activeMediaSuppression;
        }
        else if (sleepRemaining.HasValue)
        {
            var fallbackTag = isUnattendedGameFallback ? " (unattended game menu fallback)" : string.Empty;
            summary = $"Armed{fallbackTag} — {FormatActionShort(config.SleepAction)} in {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(sleepRemaining.Value)}.";
        }
        else if (displayRemaining.HasValue)
        {
            var fallbackTag = isUnattendedGameFallback ? " (unattended game menu fallback)" : string.Empty;
            summary = $"Armed{fallbackTag} — Display off in {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(displayRemaining.Value)}.";
        }
        else
        {
            summary = "Armed — Both Display-Off and Sleep timers are set to Off.";
        }

        return new AutoSleepEvaluationResult(
            ShouldTurnOffDisplays: shouldTurnOffDisplays,
            ShouldTriggerSleepWarning: shouldTriggerSleepWarning,
            DisplayIdleElapsed: effectiveDisplayIdle,
            DisplayRemaining: displayRemaining,
            SleepIdleElapsed: effectiveSleepIdle,
            SleepRemaining: sleepRemaining,
            EffectiveInputSourceText: inputSourceDesc,
            SuppressedByReason: activeMediaSuppression,
            DesiredPowerPlanGuid: desiredPlanGuid,
            SummaryStatusText: summary,
            IsUnattendedGameFallbackActive: isUnattendedGameFallback,
            GameStatusNote: gameStatusNote,
            RdpStatusNote: rdpStatusNote);
    }

    private static TimeSpan GetFilterIdle(IdleInputFilter filter, SystemTelemetrySnapshot t) =>
        filter switch
        {
            IdleInputFilter.KeyboardOnly => t.KeyboardIdle,
            IdleInputFilter.MouseOnly => t.MouseIdle,
            IdleInputFilter.KeyboardOrMouse => t.KeyboardIdle < t.MouseIdle ? t.KeyboardIdle : t.MouseIdle,
            _ => TimeSpan.Zero
        };

    private static string BuildInputSourceLabel(AutoSleepConfig config, SystemTelemetrySnapshot telemetry)
    {
        var filterText = config.SleepIdleFilter != IdleInputFilter.Off
            ? config.SleepIdleFilter.ToString()
            : config.DisplayIdleFilter.ToString();
        return config.RespectXInputControllers && telemetry.HasConnectedController
            ? $"{filterText} + XInput controller"
            : filterText;
    }

    private static string FormatActionShort(PowerCompletionAction action) =>
        action switch
        {
            PowerCompletionAction.TurnOffDisplays => "Display off",
            PowerCompletionAction.Hibernate => "Hibernate",
            PowerCompletionAction.LockPc => "Lock PC",
            PowerCompletionAction.ShutDown => "Shut down",
            PowerCompletionAction.Restart => "Restart",
            PowerCompletionAction.LogOff => "Log off",
            _ => "Sleep"
        };
}
