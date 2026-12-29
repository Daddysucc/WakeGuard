using System.Globalization;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

public sealed partial class HeuristicAutoSleepEvaluator
{
    private HeuristicNarrativeSummary BuildPlainEnglishNarrative(
        HeuristicPhase phase,
        HeuristicConfig config,
        SystemTelemetrySnapshot? telemetry,
        DateTimeOffset nowUtc,
        string? vetoReason,
        IReadOnlyList<HeuristicSignalScore> signalScores,
        bool isUnattendedGameFallback,
        bool isPostJobCooldownActive,
        bool isGhostWakeFastSleepActive,
        bool isLowBatteryOverride,
        bool isOsMaintenanceDampened,
        string? routineWindowNote,
        string? topWorkProcessHint,
        string? safeIoHoldReason,
        IReadOnlyList<string> busyOwnerCallers,
        PendingWakelock? pendingWakelock,
        string? overrideReason,
        bool isBurstBridge = false,
        string? emergencyReason = null)
    {
        var yourActivity = BuildYourActivityNarrative(
            phase, telemetry, vetoReason, isUnattendedGameFallback, isGhostWakeFastSleepActive, isLowBatteryOverride, emergencyReason);

        var backgroundActivity = BuildBackgroundActivityNarrative(
            phase, config, telemetry, nowUtc, signalScores, isUnattendedGameFallback, isPostJobCooldownActive,
            isOsMaintenanceDampened, topWorkProcessHint, safeIoHoldReason, busyOwnerCallers, pendingWakelock,
            overrideReason, isBurstBridge, emergencyReason);

        var yourRoutine = BuildYourRoutineNarrative(
            nowUtc, routineWindowNote, isLowBatteryOverride, isGhostWakeFastSleepActive, emergencyReason,
            isOnBattery: telemetry?.IsOnBattery ?? false, config: config);

        return new HeuristicNarrativeSummary(yourActivity, backgroundActivity, yourRoutine);
    }

    private string BuildYourActivityNarrative(
        HeuristicPhase phase,
        SystemTelemetrySnapshot? telemetry,
        string? vetoReason,
        bool isUnattendedGameFallback,
        bool isGhostWakeFastSleepActive,
        bool isLowBatteryOverride,
        string? emergencyReason)
    {
        if (!string.IsNullOrWhiteSpace(emergencyReason))
        {
            return $"Safety protection stepped in: {emergencyReason.TrimEnd('.')}.";
        }

        if (telemetry is null)
        {
            return phase == HeuristicPhase.ActiveUse
                ? "You appear to be using the PC right now."
                : "No recent keyboard, mouse, or controller input.";
        }

        var idle = GetCombinedInputIdle(telemetry);
        var idleText = KeepAwakeRuleEvaluator.FormatTimeSpanCompact(idle);
        var lastApp = !string.IsNullOrWhiteSpace(telemetry.ForegroundAppName)
            ? FriendlyAppName(telemetry.ForegroundAppName)
            : null;

        if (isGhostWakeFastSleepActive)
        {
            return $"No one has used the PC since it woke unexpectedly ({idleText} quiet).";
        }

        if (isUnattendedGameFallback && telemetry.GameDetection is { IsGameDetected: true } fallbackGame)
        {
            var gameName = FriendlyAppName(fallbackGame.ProcessName);
            return $"{gameName} is still open in the background with no input for {idleText} — treated as an unattended game.";
        }

        if (isUnattendedGameFallback && !string.IsNullOrWhiteSpace(_lastDetectedGameProcessName))
        {
            var gameName = FriendlyAppName(_lastDetectedGameProcessName);
            return $"{gameName} is running in the background with no input for {idleText} — treated as an unattended game.";
        }

        if (phase == HeuristicPhase.ActiveUse && !string.IsNullOrWhiteSpace(vetoReason))
        {
            if (vetoReason.StartsWith("presentation mode active", StringComparison.Ordinal))
                return "You're in presentation mode, so WakeGuard is keeping the PC and screen awake.";
            if (vetoReason.StartsWith("active game", StringComparison.Ordinal))
            {
                var gameName = telemetry.GameDetection?.ProcessName is { Length: > 0 } gp ? FriendlyAppName(gp) : "a game";
                return $"You're playing {gameName}, so WakeGuard is keeping the PC awake.";
            }
            if (vetoReason.StartsWith("active webcam", StringComparison.Ordinal)
                || vetoReason.StartsWith("active microphone", StringComparison.Ordinal))
            {
                return "You're on a call (microphone or camera is active), so WakeGuard is staying awake.";
            }
            if (vetoReason.StartsWith("audible Bluetooth audio", StringComparison.Ordinal))
                return "Audio is playing over Bluetooth — keeping the PC awake while you listen.";
            if (vetoReason.StartsWith("audible audio", StringComparison.Ordinal)
                || vetoReason.StartsWith("video playback", StringComparison.Ordinal)
                || vetoReason.StartsWith("fullscreen app or video", StringComparison.Ordinal))
            {
                return $"Media is playing ({vetoReason.TrimEnd('.')}), so WakeGuard is staying awake.";
            }
            if (vetoReason.StartsWith("active Remote Desktop", StringComparison.Ordinal)
                || vetoReason.StartsWith("active remote streaming", StringComparison.Ordinal))
            {
                return $"Someone is connected remotely ({vetoReason.TrimEnd('.')}).";
            }
            return lastApp is not null
                ? $"Using the PC right now (active app: {lastApp})."
                : "Using the PC right now.";
        }

        if (isLowBatteryOverride)
        {
            return $"Away for {idleText} while battery is low ({telemetry.BatteryPercent}%) — prioritizing sleep to save power.";
        }

        if (telemetry.IsSessionLocked)
        {
            return $"PC is locked and idle for {idleText}.";
        }

        if (lastApp is not null)
        {
            return $"Away for {idleText}. Last active app: {lastApp} (idle).";
        }

        return $"Away for {idleText}.";
    }

    private string BuildBackgroundActivityNarrative(
        HeuristicPhase phase,
        HeuristicConfig config,
        SystemTelemetrySnapshot? telemetry,
        DateTimeOffset nowUtc,
        IReadOnlyList<HeuristicSignalScore> signalScores,
        bool isUnattendedGameFallback,
        bool isPostJobCooldownActive,
        bool isOsMaintenanceDampened,
        string? topWorkProcessHint,
        string? safeIoHoldReason,
        IReadOnlyList<string> busyOwnerCallers,
        PendingWakelock? pendingWakelock,
        string? overrideReason,
        bool isBurstBridge,
        string? emergencyReason)
    {
        if (!string.IsNullOrWhiteSpace(emergencyReason))
        {
            return "All background holds are bypassed so the PC can protect itself immediately.";
        }

        if (isBurstBridge)
        {
            var jobName = !string.IsNullOrWhiteSpace(_lastUnattendedJobKind) && _lastUnattendedJobKind != "work"
                ? FriendlyAppName(_lastUnattendedJobKind)
                : "a background job";
            return $"Briefly holding sleep between short bursts from {jobName} so multi-step work can finish.";
        }

        if (phase == HeuristicPhase.BackgroundWork)
        {
            if (!string.IsNullOrWhiteSpace(safeIoHoldReason))
            {
                return $"Holding sleep for {safeIoHoldReason.TrimEnd('.')}.";
            }
            if (busyOwnerCallers.Count > 0)
            {
                var who = FriendlyAppName(busyOwnerCallers[0]);
                return $"Holding sleep for {who} — it is still actively working in the background.";
            }
            var topDriver = signalScores
                .Where(s => HeuristicSignalRowIsLoad(s.SignalKey) && (s.IsRelativeSurge || s.EffectiveContribution >= 0.40))
                .OrderByDescending(s => s.EffectiveContribution)
                .FirstOrDefault();
            if (topDriver is not null)
            {
                var app = PickAppForSignal(topDriver.SignalKey, telemetry, topWorkProcessHint);
                var normalText = ExtractFloorLabel(topDriver.BaselineText);
                var appPart = !string.IsNullOrWhiteSpace(app) ? FriendlyAppName(app) : "Background activity";
                var loadLabel = topDriver.DisplayName;
                var vsPart = !string.IsNullOrWhiteSpace(normalText) ? $" vs. your usual {normalText}" : string.Empty;
                return $"Holding sleep for {appPart} — using {topDriver.CurrentReadingText} {loadLabel}{vsPart}.";
            }
            return "Holding sleep because background activity is above your normal idle level.";
        }

        if (telemetry is not null)
        {
            if (phase == HeuristicPhase.ActiveUse)
            {
                var ignoredLocks = BuildIgnoredWakelockSummaries(telemetry, nowUtc);
                var activeGroupSummary = BuildActiveUseLockGroupSummary(telemetry);
                if (activeGroupSummary is not null && ignoredLocks.Count > 0)
                {
                    return $"Power locks are present ({activeGroupSummary}), but WakeGuard doesn't judge them while you're using the PC. Already ignoring {ignoredLocks[0]}.";
                }
                if (activeGroupSummary is not null)
                {
                    return $"Power locks are present ({activeGroupSummary}), but WakeGuard doesn't judge them while you're using the PC.";
                }
                if (ignoredLocks.Count > 0)
                {
                    return $"No background hold needed right now. Already ignoring {ignoredLocks[0]}.";
                }
                return "No active background jobs or power locks holding sleep.";
            }

            if (pendingWakelock is { HoldsSystemSleep: true })
            {
                var activeLocks = BuildActiveWakelockSummaries(telemetry, phase, nowUtc);
                var detail = activeLocks.Count > 0 ? activeLocks[0] : pendingWakelock.Note;
                return $"Waiting before sleep because of {detail}.";
            }

            if (pendingWakelock is { HoldsDisplay: true })
            {
                var activeLocks = BuildActiveWakelockSummaries(telemetry, phase, nowUtc);
                var detail = activeLocks.Count > 0 ? activeLocks[0] : pendingWakelock.Note;
                return $"Screen stays on for now because of {detail} (this will not stop system sleep).";
            }

            if (isPostJobCooldownActive)
            {
                var finishedName = !string.IsNullOrWhiteSpace(_lastUnattendedJobKind) && _lastUnattendedJobKind != "work"
                    ? FriendlyAppName(_lastUnattendedJobKind)
                    : "a background job";
                return $"{finishedName} finished cleanly, so WakeGuard is wrapping up with a short cooldown.";
            }

            if (isOsMaintenanceDampened)
            {
                return "Windows background maintenance has run long enough while you're away — letting sleep proceed.";
            }

            if (isUnattendedGameFallback)
            {
                return "Ignoring the unattended game's graphics hold so the PC won't stay awake all night.";
            }

            var ignoredFallback = BuildIgnoredWakelockSummaries(telemetry, nowUtc);
            if (ignoredFallback.Count > 0)
            {
                return $"No active jobs. Ignoring {ignoredFallback[0]}.";
            }
        }

        if (!string.IsNullOrWhiteSpace(overrideReason))
        {
            return overrideReason.TrimEnd('.') + ".";
        }

        return "No active background jobs. Everything is near your normal idle level.";
    }

    private string BuildYourRoutineNarrative(
        DateTimeOffset nowUtc,
        string? routineWindowNote,
        bool isLowBatteryOverride,
        bool isGhostWakeFastSleepActive,
        string? emergencyReason,
        bool isOnBattery = false,
        HeuristicConfig? config = null)
    {
        if (!string.IsNullOrWhiteSpace(emergencyReason))
        {
            return "Routine wait times are paused during this safety protection.";
        }
        if (isLowBatteryOverride)
        {
            return "Routine wait times are shortened right now to protect your battery.";
        }
        if (isGhostWakeFastSleepActive)
        {
            return "Using a shorter wait because this looks like an accidental wake.";
        }
        var acHibernateNote = PreferHibernateNow
            && config is { SleepAction: PowerCompletionAction.Sleep }
            && !isOnBattery
            ? " Planning to hibernate instead of sleep on AC power for this long break."
            : string.Empty;
        if (!string.IsNullOrWhiteSpace(routineWindowNote))
        {
            return routineWindowNote.TrimEnd('.') + "." + acHibernateNote;
        }
        if (LastUnifiedPosterior is { PlainEnglishSummary.Length: > 0 } up)
        {
            return up.PlainEnglishSummary.TrimEnd('.') + "." + acHibernateNote;
        }
        var routine = _tracker.EvaluateRoutine(nowUtc);
        var localDay = nowUtc.ToLocalTime().ToString("dddd", CultureInfo.InvariantCulture);
        return routine.Band switch
        {
            LearnedRoutineBand.PeakActive => $"On {localDay} around this hour, you're usually active — WakeGuard is being extra patient.{acHibernateNote}",
            LearnedRoutineBand.QuietOffHours => $"On {localDay} around this hour, you're usually away — WakeGuard can sleep sooner.{acHibernateNote}",
            _ => $"Still learning your {localDay} routine — using your starting wait times while WakeGuard observes your breaks.{acHibernateNote}"
        };
    }

    private WaitTimeReceipt BuildWaitTimeReceipt(
        HeuristicConfig config,
        TimeSpan quietTarget,
        TimeSpan displayTarget,
        bool isModernStandbyS0ix,
        bool isLowBatteryOverride,
        bool isGhostWakeFastSleepActive,
        bool isPostJobCooldownActive,
        bool isSessionLocked,
        double baseQuietMinutes,
        double sessionExtraPatienceMinutes,
        double appPatienceMinutes,
        string? departureApp,
        PendingWakelock? pendingWakelock,
        string? activeHoldLabel,
        bool isEmergencyHibernate = false,
        bool isOnBattery = false)
    {
        var factors = new List<WaitTimeFactor>();

        if (isEmergencyHibernate)
        {
            factors.Add(new WaitTimeFactor("Safety protection", "Now", "Lid-closed heat or rapid drain detected — bypassing wait timers."));
            return new WaitTimeReceipt(factors, "Hibernate immediately to protect the PC.");
        }

        if (isLowBatteryOverride)
        {
            factors.Add(new WaitTimeFactor("Low battery safety", $"{quietTarget.TotalMinutes:0} min", "Battery is low while away — using a short safety wait."));
        }
        else if (isGhostWakeFastSleepActive)
        {
            factors.Add(new WaitTimeFactor("Unintended wake recovery", $"{quietTarget.TotalMinutes:0} min", "No one returned after the last wake, so WakeGuard is sleeping back quickly."));
        }
        else
        {
            var routineLabel = LastUnifiedPosterior is { ContextLabel.Length: > 0 } up
                ? $"Typical break ({up.ContextLabel})"
                : config.FollowWindowsTimers
                    ? "Windows timer starting point"
                    : "Starting wait time";
            var routineMin = LastUnifiedPosterior is { Confidence: >= 0.15 } post
                ? post.SleepTargetMinutes
                : baseQuietMinutes;
            factors.Add(new WaitTimeFactor(
                routineLabel,
                $"{routineMin:0} min",
                LastUnifiedPosterior is { LocalTimeEpisodes: >= 3.0 }
                    ? "Learned from how long you're usually away around this day and hour."
                    : "Starting wait time while WakeGuard learns more breaks for this time."));
        }

        if (isSessionLocked && !isLowBatteryOverride && !isGhostWakeFastSleepActive)
        {
            factors.Add(new WaitTimeFactor("PC is locked", "Shorter cap", "Locking the screen usually means you've stepped away for longer."));
        }

        if (sessionExtraPatienceMinutes >= 0.5 && !isLowBatteryOverride)
        {
            factors.Add(new WaitTimeFactor(
                "Recent quick-wake patience",
                $"+{sessionExtraPatienceMinutes:0} min",
                "Extra buffer after you recently returned quickly or delayed sleep."));
        }

        if (appPatienceMinutes >= 0.5 && !string.IsNullOrWhiteSpace(departureApp) && !isLowBatteryOverride)
        {
            factors.Add(new WaitTimeFactor(
                $"Patience for {FriendlyAppName(departureApp)}",
                $"+{appPatienceMinutes:0} min",
                "Added based on how you've reacted when this app was open."));
        }

        if (isPostJobCooldownActive)
        {
            factors.Add(new WaitTimeFactor(
                "After-job cooldown",
                $"{quietTarget.TotalMinutes:0.#} min",
                "Background work finished cleanly, so WakeGuard shortened the final wait."));
        }

        if (!string.IsNullOrWhiteSpace(activeHoldLabel))
        {
            factors.Add(new WaitTimeFactor(
                "Active background hold",
                "Paused",
                activeHoldLabel.TrimEnd('.') + "."));
        }
        else if (pendingWakelock is { HoldsSystemSleep: true })
        {
            factors.Add(new WaitTimeFactor(
                "Power lock waiting",
                "Holding",
                pendingWakelock.Note.TrimEnd('.') + "."));
        }

        if (PreferHibernateNow && config.SleepAction == PowerCompletionAction.Sleep && !isEmergencyHibernate && !isLowBatteryOverride)
        {
            if (!isOnBattery)
            {
                factors.Add(new WaitTimeFactor(
                    "Adaptive Hibernate (AC)",
                    "Hibernate",
                    $"Choosing Hibernate instead of Sleep on AC power because {HibernateReason ?? "you'll likely be away for hours"} — saves power without waking from sleep."));
            }
            else
            {
                factors.Add(new WaitTimeFactor(
                    "Adaptive Hibernate",
                    "Hibernate",
                    $"Choosing Hibernate instead of Sleep on battery because {HibernateReason ?? "you'll likely be away for hours"}."));
            }
        }

        var actionWord = (PreferHibernateNow && config.SleepAction == PowerCompletionAction.Sleep) || config.SleepAction == PowerCompletionAction.Hibernate
            ? "Hibernate"
            : config.SleepAction switch
            {
                PowerCompletionAction.TurnOffDisplays => "Turn off displays",
                PowerCompletionAction.LockPc => "Lock PC",
                PowerCompletionAction.ShutDown => "Shut down",
                PowerCompletionAction.Restart => "Restart",
                PowerCompletionAction.LogOff => "Sign out",
                _ => "Sleep"
            };
        var sleepPlan = $"{actionWord} at {FormatCompactMinutes(quietTarget)}";
        var planText = !isModernStandbyS0ix
                       && config.TurnOffDisplaysBeforeSleep
                       && config.SleepAction != PowerCompletionAction.TurnOffDisplays
                       && displayTarget < quietTarget
            ? $"Turn off displays at {FormatCompactMinutes(displayTarget)} → {sleepPlan}"
            : sleepPlan;

        return new WaitTimeReceipt(factors, planText);
    }

    private List<string> BuildIgnoredWakelockSummaries(SystemTelemetrySnapshot telemetry, DateTimeOffset nowUtc)
    {
        var result = new List<string>();
        foreach (var r in telemetry.ExternalRequests ?? [])
        {
            if ((r.RequestFlags & ~PowerRequestTypeFlags.PerfBoost) == PowerRequestTypeFlags.None)
                continue;
            var key = GetCallerKey(r);
            var scope = (r.RequestFlags & (PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode | PowerRequestTypeFlags.Execution)) != 0
                ? WakelockRequestScope.SystemSleep
                : WakelockRequestScope.DisplayOnly;
            var mit = FindMitigation(key, MitigationKind.SoftStuckRequest, MitigationKind.TemporaryRequestOverride, scope);
            if (mit is not { State: MitigationState.Active })
                continue;

            var name = FriendlyRequestName(r);
            var classLabel = HeuristicBaselineTracker.DescribeWakelockCallerClassPlain(r.CallerType, r.CallerName, r.Reason);
            var track = _tracker.DescribeWakelockTrackRecordPlain(r.CallerType, key, scope, nowUtc);
            var reasonTail = IsAudioDriverRequest(r) && telemetry.ActiveAudioPlaybackApps.Count == 0
                ? "because no sound is playing"
                : scope == WakelockRequestScope.DisplayOnly
                    ? "because it stayed silent while keeping the screen on"
                    : $"because it {track}";
            result.Add($"{name}'s {classLabel} lock {reasonTail}");
            if (result.Count >= 2)
                break;
        }
        return result;
    }

    private string? BuildActiveUseLockGroupSummary(SystemTelemetrySnapshot telemetry)
    {
        var screenNames = new List<string>();
        var audioNames = new List<string>();
        var otherSystemNames = new List<string>();

        foreach (var r in telemetry.ExternalRequests ?? [])
        {
            var effectiveFlags = r.RequestFlags & ~PowerRequestTypeFlags.PerfBoost;
            if (effectiveFlags == PowerRequestTypeFlags.None)
                continue;
            var key = GetCallerKey(r);
            var isSystem = (effectiveFlags & (PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode | PowerRequestTypeFlags.Execution)) != 0;
            var scope = isSystem ? WakelockRequestScope.SystemSleep : WakelockRequestScope.DisplayOnly;
            var mit = FindMitigation(key, MitigationKind.SoftStuckRequest, MitigationKind.TemporaryRequestOverride, scope);
            if (mit is { State: MitigationState.Active })
                continue;

            var name = FriendlyRequestName(r);
            if (!isSystem)
            {
                if (!screenNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    screenNames.Add(name);
            }
            else if (IsAudioDriverRequest(r))
            {
                if (!audioNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    audioNames.Add(name);
            }
            else
            {
                if (!otherSystemNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    otherSystemNames.Add(name);
            }
        }

        var groups = new List<string>();
        if (screenNames.Count == 1)
            groups.Add($"{screenNames[0]} keeping the screen on");
        else if (screenNames.Count > 1)
            groups.Add($"{screenNames[0]} and {screenNames.Count - 1} more keeping the screen on");

        if (audioNames.Count == 1)
            groups.Add($"{audioNames[0]} audio lock");
        else if (audioNames.Count > 1)
            groups.Add($"{audioNames.Count} audio locks");

        if (otherSystemNames.Count == 1)
            groups.Add($"{otherSystemNames[0]} keeping the PC awake");
        else if (otherSystemNames.Count > 1)
            groups.Add($"{otherSystemNames.Count} system power locks");

        return groups.Count switch
        {
            0 => null,
            1 => groups[0],
            _ => $"{groups[0]}, plus {string.Join(" and ", groups.Skip(1))}"
        };
    }

    private List<string> BuildActiveWakelockSummaries(SystemTelemetrySnapshot telemetry, HeuristicPhase phase, DateTimeOffset nowUtc)
    {
        var result = new List<string>();
        foreach (var r in telemetry.ExternalRequests ?? [])
        {
            if ((r.RequestFlags & ~PowerRequestTypeFlags.PerfBoost) == PowerRequestTypeFlags.None)
                continue;
            var key = GetCallerKey(r);
            var scope = (r.RequestFlags & (PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode | PowerRequestTypeFlags.Execution)) != 0
                ? WakelockRequestScope.SystemSleep
                : WakelockRequestScope.DisplayOnly;
            var mit = FindMitigation(key, MitigationKind.SoftStuckRequest, MitigationKind.TemporaryRequestOverride, scope);
            if (mit is { State: MitigationState.Active })
                continue;

            var name = FriendlyRequestName(r);
            var classLabel = HeuristicBaselineTracker.DescribeWakelockCallerClassPlain(r.CallerType, r.CallerName, r.Reason);
            var scopePhrase = HeuristicBaselineTracker.DescribeWakelockRequestScopePlain(r.RequestFlags);
            if (phase == HeuristicPhase.ActiveUse)
            {
                result.Add($"{name} — {scopePhrase}");
            }
            else
            {
                var track = _tracker.DescribeWakelockTrackRecordPlain(r.CallerType, key, scope, nowUtc);
                result.Add($"{name} — {classLabel} {scopePhrase}; {track}");
            }
            if (result.Count >= 2)
                break;
        }
        return result;
    }

    private static bool HeuristicSignalRowIsLoad(string signalKey) =>
        signalKey is HeuristicBaselineTracker.KeyCpu
            or HeuristicBaselineTracker.KeyGpu
            or HeuristicBaselineTracker.KeyDiskIo
            or HeuristicBaselineTracker.KeyNetworkDown
            or HeuristicBaselineTracker.KeyNetworkUp
            or HeuristicBaselineTracker.KeyNetwork;

    private static string? PickAppForSignal(string signalKey, SystemTelemetrySnapshot? telemetry, string? fallback)
    {
        if (telemetry is null)
            return fallback;
        var candidate = signalKey switch
        {
            HeuristicBaselineTracker.KeyCpu => telemetry.TopCpuProcessName,
            HeuristicBaselineTracker.KeyGpu => telemetry.TopGpuProcessName,
            HeuristicBaselineTracker.KeyDiskIo => telemetry.TopDiskProcessName,
            HeuristicBaselineTracker.KeyNetworkDown or HeuristicBaselineTracker.KeyNetworkUp or HeuristicBaselineTracker.KeyNetwork => telemetry.TopNetworkProcessName,
            _ => null
        };
        return !string.IsNullOrWhiteSpace(candidate) ? candidate : fallback;
    }

    private static string? ExtractFloorLabel(string? baselineText)
    {
        if (string.IsNullOrWhiteSpace(baselineText))
            return null;
        const string prefix = "floor ";
        if (!baselineText.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        var paren = baselineText.IndexOf('(');
        return paren > prefix.Length
            ? baselineText[prefix.Length..paren].Trim()
            : baselineText[prefix.Length..].Trim();
    }
}
