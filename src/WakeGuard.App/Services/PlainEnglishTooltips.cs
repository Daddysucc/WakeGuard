using System.Text;
using WakeGuard.Core.Models;

namespace WakeGuard.App.Services;

/// <summary>
/// Generates layperson-friendly hover explanations for Windows power request flags,
/// entity statuses, and telemetry terms.
/// </summary>
public static class PlainEnglishTooltips
{
    public static string ExplainRequestFlags(PowerRequestTypeFlags flags)
    {
        if (flags == PowerRequestTypeFlags.None)
        {
            return "No active power request flags.";
        }

        var lines = new List<string>();
        if ((flags & PowerRequestTypeFlags.Display) != 0)
            lines.Add("DISPLAY: Keeps your monitors from turning off (and prevents idle sleep).");
        if ((flags & PowerRequestTypeFlags.System) != 0)
            lines.Add("SYSTEM: Keeps the PC awake and prevents idle sleep.");
        if ((flags & PowerRequestTypeFlags.Execution) != 0)
            lines.Add("EXECUTION: Tells Windows work is running, preventing idle sleep.");
        if ((flags & PowerRequestTypeFlags.AwayMode) != 0)
            lines.Add("AWAYMODE: Makes Windows pretend to sleep while staying powered on.");
        if ((flags & PowerRequestTypeFlags.PerfBoost) != 0)
            lines.Add("PERFBOOST: Requests higher CPU performance (diagnostic only; cannot be overridden).");
        if ((flags & PowerRequestTypeFlags.ActiveLockScreen) != 0)
            lines.Add("ACTIVELOCKSCREEN: Keeps the lock screen awake (diagnostic only; cannot be overridden).");

        return string.Join("\n", lines);
    }

    public static string ExplainLiveClassification(
        RequestClassification classification,
        bool isScreenOnly = false,
        bool isDisplayViolating = false) =>
        classification switch
        {
            RequestClassification.Blocking when isScreenOnly && isDisplayViolating =>
                "Display Held: Keeping the screen on past your display timeout, without holding system sleep.",
            RequestClassification.Blocking when isScreenOnly =>
                "Keeping Screen On: Active DISPLAY-only request while you are using the PC (does not block system sleep).",
            RequestClassification.Blocking =>
                "Holding Sleep: Actively preventing your PC from sleeping.",
            RequestClassification.TemporarilyOverridden =>
                "Temp Overridden: Neutralized temporarily by Heuristic Auto-Sleep while the caller appears stuck.",
            RequestClassification.WakeGuardHold =>
                "WakeGuard Hold: WakeGuard itself is keeping the PC awake on purpose (Keep Awake mode, or Heuristic sees active work or user presence). Released automatically.",
            _ => "Overridden: Neutralized by a Windows or WakeGuard override so it will not block sleep."
        };

    public static string ExplainEntityStatus(EntityStatus status, bool isDrifted)
    {
        if (isDrifted)
        {
            return "Drifted: WakeGuard expects this caller to be overridden, but the Windows override is missing, changed, or using a new hardware ID.";
        }

        return status switch
        {
            EntityStatus.Blocked => "Overridden: A Windows override is active so this caller cannot block display-off or sleep.",
            EntityStatus.Unblocked => "Allowed: Past offender whose override is currently off; WakeGuard keeps its history.",
            EntityStatus.Allowed => "Always Allowed: Permitted to keep the PC awake; WakeGuard will not show alert popups for it.",
            EntityStatus.External => "Overridden (OS): Override was created outside WakeGuard (e.g., manually via powercfg).",
            _ => status.ToString()
        };
    }

    public static string BuildRegistryCrossCheckPath(CallerType callerType)
    {
        var sub = callerType switch
        {
            CallerType.Process => "Process",
            CallerType.Service => "Service",
            CallerType.Driver => "Driver",
            _ => "Process"
        };
        return $@"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerRequestOverride\{sub}";
    }

    public static string BuildDashboardTechnicalDetails(
        ActiveRequestRowViewModelLike row,
        IReadOnlyList<ParsedPowerOverride> liveOverrides)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Caller Type:   {row.CallerTypeText}");
        sb.AppendLine($"Canonical Key: {row.CanonicalKey}");
        sb.AppendLine($"Raw Caller:    {row.RawCallerName}");
        if (!string.IsNullOrWhiteSpace(row.ResolvedWin32Path))
        {
            sb.AppendLine($"Win32 Path:    {row.ResolvedWin32Path}");
        }
        sb.AppendLine($"Categories:    {row.RequestTypesText}");
        sb.AppendLine($"Status:        {row.StatusText}");
        sb.AppendLine($"Reason:        {row.ReasonText}");

        var matched = liveOverrides.Where(o =>
            o.CallerType == row.CallerType
            && (o.CallerType == CallerType.Driver
                ? string.Equals(o.RawCallerName.Trim(), row.RawCallerName.Trim(), StringComparison.OrdinalIgnoreCase)
                : string.Equals(o.RawCallerName.Trim(), (row.OverrideName ?? row.DisplayName).Trim(), StringComparison.OrdinalIgnoreCase)
                  || string.Equals(o.RawCallerName.Trim(), row.RawCallerName.Trim(), StringComparison.OrdinalIgnoreCase)))
            .ToList();

        sb.AppendLine();
        if (matched.Count > 0)
        {
            foreach (var ov in matched)
            {
                sb.AppendLine($"Matching Override: {ov.CallerType.ToPowerCfgToken()} \"{ov.RawCallerName}\" → {PowerRequestTypeHelper.FormatFlags(ov.RequestTypes)}");
            }
        }
        else
        {
            sb.AppendLine("Matching Override: None active");
        }

        if (row.AudioAttribution is { } audio)
        {
            sb.AppendLine();
            sb.AppendLine($"WASAPI Audio Attribution ({audio.Sessions.Count} active render session(s)):");
            if (audio.Sessions.Count == 0)
            {
                sb.AppendLine("  No active WASAPI render sessions detected.");
            }
            else
            {
                foreach (var s in audio.Sessions)
                {
                    var matchKind = s.IsDirectEndpointMatch ? "Direct endpoint" : "Routed/other endpoint";
                    sb.AppendLine($"  • {s.Session.ProcessName} (PID {s.Session.ProcessId}) — {s.Session.Activity} (peak {s.Session.PeakLevel:F4})");
                    sb.AppendLine($"    Endpoint: {s.Session.EndpointFriendlyName} [{matchKind}]");
                    if (!string.IsNullOrWhiteSpace(s.Session.ExecutablePath))
                    {
                        sb.AppendLine($"    Exe:      {s.Session.ExecutablePath}");
                    }
                }
            }
        }

        return sb.ToString().TrimEnd();
    }

    // ---- Keep Awake & Auto-Sleep Plain-English Tooltips (generic, machine-agnostic) ----

    public const string ModeMonitorOnlyTooltip =
        "Passive monitoring only: WakeGuard tracks sleep blockers, power plans, and timelines without holding your PC awake or forcing sleep. Persistent Windows overrides live in Blockers & Overrides.";

    public const string ModeKeepAwakeTooltip =
        "Temporary session hold: keeps your PC or displays awake right now using Windows execution states until you stop it or your auto-release rules are satisfied. Does not add persistent overrides.";

    public const string ModeAutoSleepTooltip =
        "Proactive idle guard: monitors real input, media playback, and fullscreen apps, then turns off displays or triggers your chosen sleep action when idle is reached.";

    public const string KeepAwakeBlockSleepTooltip =
        "Calls Windows SetThreadExecutionState with ES_SYSTEM_REQUIRED so idle timeouts will not put your computer into sleep or hibernation while Keep Awake is active.";

    public const string KeepAwakeBlockDisplayTooltip =
        "Calls Windows SetThreadExecutionState with ES_DISPLAY_REQUIRED so your screens stay on and your screensaver does not start while Keep Awake is active.";

    public const string KeepAwakeBlockShutdownTooltip =
        "Asks Windows to pause interactive user sign-out, restart, or shutdown requests (via ShutdownBlockReasonCreate) so unsaved work is not interrupted. Note: Windows only honors this for interactive session prompts and cannot block forced system updates or hard power loss.";

    public const string MatchModeAnyTooltip =
        "OR logic: Keep Awake ends as soon as ANY enabled auto-release rule is satisfied.";

    public const string MatchModeAllTooltip =
        "AND logic: Keep Awake continues holding until EVERY enabled rule is satisfied at the same time.";

    public const string TimerRuleTooltip =
        "Automatically releases Keep Awake when the countdown reaches zero or when the scheduled date and time arrives.";

    public const string CpuRuleTooltip =
        "Keeps the PC awake during heavy work such as rendering or compiling, then releases once total CPU usage stays below your threshold for the full sustained window.";

    public const string NetworkRuleTooltip =
        "Keeps the PC awake during active transfers or downloads, then releases once network throughput stays below your threshold for the full sustained window.";

    public const string NetworkAdapterTooltip =
        "Monitor all active network adapters combined, or pick a single adapter to ignore traffic on other interfaces.";

    public const string ProcessRuleTooltip =
        "Keeps the PC awake while the selected background or foreground program is running, and releases as soon as that program exits.";

    public const string BatteryRuleTooltip =
        "Safety limit for laptops/UPS batteries: releases Keep Awake once running on battery power at or below the chosen percentage. Never triggers while plugged in or on a desktop PC without a battery.";

    public const string CompletionActionTooltip =
        "Choose what WakeGuard should do immediately after Keep Awake finishes: return to Monitor Only, hand off to Auto-Sleep, or run a power action.";

    public const string StartupModeTooltip =
        "Choose whether WakeGuard always starts passively in Monitor Only mode (recommended) or automatically enables Keep Awake whenever the app launches.";

    public const string WakeAutoStartTooltip =
        "Automatically starts a timed Keep Awake session whenever Windows wakes up from sleep or hibernation.";

    public const string QuickPowerActionTooltip =
        "Runs a standard Windows power command safely. Any active Keep Awake hold is released automatically first, and sleep/shutdown actions show a cancelable countdown.";

    public const string AutoSleepDisplayGuardTooltip =
        "Turns off monitors when the selected input types stay idle for your chosen duration (even if your Windows power plan display timeout is longer or set to Never).";

    public const string AutoSleepSleepGuardTooltip =
        "Triggers your selected action (Sleep, Hibernate, Lock, or Shut Down) after qualifying idle time plus a cancelable warning countdown.";

    public const string PauseDuringAudioTooltip =
        "Uses Windows Core Audio (WASAPI) to detect real audible sound playback (ignoring silent idle audio sessions) and pauses Auto-Sleep timers throughout playback plus the grace window.";

    public const string AudioGraceHoldTooltip =
        "Extra hold time after audio stops playing (for example between video episodes or during quiet scenes) before idle countdowns resume.";

    public const string PauseDuringFullscreenTooltip =
        "Detects fullscreen DirectX games, presentations, and borderless fullscreen browser videos so displays never turn off or sleep while watching.";

    public const string RespectActiveRequestsTooltip =
        "Pauses Auto-Sleep whenever another active, non-overridden Windows power request (such as a browser video wake lock on a muted video) is present.";

    public const string MouseJitterTooltip =
        "Ignores tiny cursor movements up to this pixel distance so optical sensor vibration or desk bumps do not reset your idle timer.";

    public const string XInputControllerTooltip =
        "Treats active gamepad or controller input (past stick deadzones) as real user activity so your display does not turn off while gaming with a controller.";

    public const string AutoPowerPlanSwitcherTooltip =
        "Optional: switches to your chosen idle power plan after inactivity and back to your active plan on input. Keep this OFF if you already use an external power-plan manager.";

    // ---- Heuristic Auto-Sleep Plain-English Tooltips (generic, machine-agnostic) ----

    public const string ModeHeuristicTooltip =
        "Adaptive autopilot: holds the PC awake during unattended work (CPU, GPU, Disk, Network) using a rolling baseline learned from your quiet periods, then enters a cancelable sleep countdown once everything settles. Mutually exclusive with Keep Awake and Auto-Sleep.";

    public const string HeuristicSensitivityTooltip =
        "Choose how patient Heuristic Auto-Sleep is before sleeping: Conservative waits longer (15m AC / 10m battery) with higher hold sensitivity; Balanced uses 10m; Responsive sleeps sooner (5m).";

    public const string HeuristicFollowWindowsTimersTooltip =
        "Use your Windows power plan's 'Put my device to sleep after' and 'Turn off my screen after' times (the battery values while on battery) as the starting wait, instead of the Sensitivity Profile or the custom minutes below. WakeGuard still adapts them: it waits longer in your busy hours and after you cancel, sleeps sooner when locked or after a ghost wake, and still keeps the PC awake for real work, calls and media. If Windows sleep is set to Never, the profile wait is used.";

    public const string HeuristicCustomQuietMinutesTooltip =
        "Optional override for AC quiet observation minutes before sleeping (1–240 min). Leave at 0 to use the selected Sensitivity Profile duration.";

    public const string HeuristicCustomQuietMinutesBatteryTooltip =
        "Optional override for battery quiet observation minutes before sleeping (1–240 min). Leave at 0 to use the selected Sensitivity Profile duration.";

    public const string HeuristicLowBatterySleepTooltip =
        "Laptop safety override: when running on battery at or below this percentage with no recent user input, Heuristic bypasses soft background-work holds and prioritizes sleep. Set to 0 to disable.";

    public const string HeuristicGhostWakeFastSleepTooltip =
        "Minutes to wait before returning to sleep after any confirmed spurious wake (ghost wake) with zero user activity, including protected keyboards and mice. Set to 0 to use the normal quiet window.";

    public const string HeuristicAllowDisplayOffDuringWorkTooltip =
        "Allows your monitors to turn off on schedule while Heuristic is keeping the PC awake for unattended background work, saving power and protecting screens.";

    public const string HeuristicDimBeforeSleepTooltip =
        "Turns displays off partway through the quiet observation window before launching the final pre-sleep countdown.";

    public const string HeuristicDownWeightStuckTooltip =
        "Prevents a single leaky background request from keeping the PC awake all night: if an external SYSTEM request holds sleep with zero CPU, GPU, Disk, Network, or Audio activity past the threshold, Heuristic down-weights it. Explicit Allowed entries in Blockers & Overrides always stay respected.";

    public const string HeuristicStuckThresholdTooltip =
        "Minutes of zero real system, media, or user activity required before Heuristic classifies a non-Allowed external power request as stuck and stops letting it block sleep.";

    public const string HeuristicResetBaselineTooltip =
        "Clears the learned rolling quiet floors and restores all dynamically down-weighted or pruned signals back to their starting weights.";

    public const string HeuristicAdaptiveRoutineTooltip =
        "Learns your personal 24-hour active vs. sleep/offline schedule automatically (never hardcoded) so WakeGuard sleeps sooner during your quiet off-hours and gives extra patience during your peak active hours.";

    public const string HeuristicSignalGridTooltip =
        "Shows live telemetry readings, this PC's learned quiet baseline, reliability weight, and whether each signal is Active, Warming Up, Down-Weighted, or Pruned for noise.";

    public const string HeuristicGpuSignalTooltip =
        "Tracks overall GPU engine activity to detect local rendering, video transcoding, or compute workloads when the user is away.";

    public const string HeuristicDiskSignalTooltip =
        "Tracks physical disk throughput (MB/s) to catch file transfers, backups, and installers even when CPU and network usage are low.";

    public const string HeuristicStuckDisplayThresholdTooltip =
        "Stricter guardrail for DISPLAY locks: active video playback, fullscreen windows, or GPU/CPU/Network work always keep the screen awake. Only if all input, media, and background work remain flat quiet past this threshold is a stuck DISPLAY lock softened.";

    public const string HeuristicGhostWakeObsTooltip =
        "After waking from sleep, Heuristic observes user input, media playback, and background work for this many minutes to tell legitimate wakes apart from ghost wakes.";

    public const string HeuristicTempSystemMitigationsTooltip =
        "Allows Heuristic to apply temporary, reversible Windows overrides or non-input wake-arm mitigations when the same wake source triggers repeat ghost wakes within a 24-hour burst window (default: 3× in 24h). Keyboards, mice, composite wireless receivers, shared USB controllers, Ethernet Wake-on-LAN adapters, and explicitly Allowed callers are never auto-disarmed — WakeGuard uses fast re-sleep instead, and you can still toggle any device manually in Power & Wake Devices.";

    public const string HeuristicMitigationTtlTooltip =
        "How long an automatic mitigation stays active before stepping back for a Re-Observation Probe to verify whether the app or wake device has recovered.";

    public const string MitigationUndoTooltip =
        "Immediately revert this temporary mitigation (and restore any Windows override or device wake setting) back to normal.";

    public const string MitigationProbeNowTooltip =
        "Temporarily step back this mitigation right now for a Re-Observation Probe to test whether the caller or wake source still misbehaves.";

    public const string MitigationAlwaysAllowTooltip =
        "Stop Heuristic from flagging or mitigating this caller or wake source in the future (and mark matching request entities as Allowed in Blockers & Overrides).";

    // ---- Game Detection & Remote Desktop (RDP) Plain-English Tooltips ----

    public const string GameDetectionTooltip =
        "Passively recognizes games using Windows Game Bar, Steam, Epic, GOG, EA, Ubisoft, Riot, and Xbox libraries plus game-launcher process trees—never touching anti-cheat, never injecting DLLs or hooks, and excluding browsers, Windows Store inbox tools, and launchers themselves. Brief Alt-Tabs keep gameplay active until the grace timer expires.";

    public const string UnattendedGameFallbackTooltip =
        "Prevents a paused or idle title-screen menu from keeping your PC awake overnight: after this many minutes of zero keyboard, mouse, or controller input with quiet disk and network I/O, WakeGuard ignores the game's static GPU/audio/display holds and begins a cancelable sleep countdown. Set to 0 to disable.";

    public const string AdaptiveHibernateTooltip =
        "When the idle action is Sleep and what WakeGuard has learned about your breaks says you'll probably be gone for hours (3h+, e.g. overnight) while running on battery, it hibernates instead so the battery isn't drained while you're away. Also hibernates on low battery. Plugged in, it sleeps unless you turn on the AC power option below. If you come back soon after a hibernate it becomes more careful about choosing it. Needs hibernate enabled in Windows.";

    public const string AdaptiveHibernateOnAcTooltip =
        "Off by default. When turned on (along with Adaptive Hibernate and Windows Hibernate enabled), WakeGuard also chooses Hibernate instead of Sleep on AC power for predicted long absences (3h+). This saves power overnight without waking briefly from sleep, though resuming takes longer and Wake-on-LAN may not work from Hibernate on some PCs.";

    public const string KeepDecisionLogTooltip =
        "Keeps a compact record of what Heuristic saw (input idle time, CPU / GPU / disk / network load, audio, the apps involved) and what it decided, every 10 seconds while you're away and every minute while you're using the PC, plus each sleep, wake and cancelled countdown. Stored only on this PC in %ProgramData%\\WakeGuard\\decision-log, deleted after 14 days (150 MB at most), never uploaded. It lets WakeGuard's judgment be replayed and measured (how often it slept just before you came back, how long it stayed awake for nothing) when tuning it. Off by default, as it writes to disk all day and WakeGuard works the same without it. Turn off to stop recording; existing files age out on their own.";

    public const string MediaLeftPlayingTooltip =
        "On by default: lets sleep happen once audio or video has been playing this long with no keyboard, mouse or controller input (autoplay left running, a stream nobody is watching). It starts at 4 hours, longer than almost any film, so nothing you're watching is cut off before WakeGuard knows your habits. Turn off to let audio or video always keep your PC awake. Once WakeGuard has seen enough of your own \"media left playing\" breaks it uses what it learned instead (never under 45 minutes), so if you often watch whole movies without touching anything it waits longer. Calls, remote sessions and Allowed apps still keep the PC awake.";

    public const string GameAltTabGraceTooltip =
        "Seconds to keep active gameplay protection alive when you Alt-Tab out of a detected game while it stays running and you keep using the PC.";

    public const string GameAllowlistTooltip =
        "Optional comma- or line-separated process names (for example game.exe) or window-title keywords to always treat as games whenever visible on screen. Shared between Heuristic and Auto-Sleep.";

    public const string GameIgnoreListTooltip =
        "Optional comma- or line-separated process names or window-title keywords to exclude from game detection if an app triggers a false positive. Overrides all automatic detection layers and the Allowlist.";

    public const string RdpAwarenessTooltip =
        "Keeps your PC awake while you use it from elsewhere: an active Remote Desktop (RDP) session (native Windows session queries), or a live remote streaming / remote control session from hosts such as Sunshine, Apollo, Vibepollo, Steam Remote Play, Parsec, RustDesk, AnyDesk, TeamViewer or Chrome Remote Desktop (detected by the host's own log of clients connecting where it keeps one, otherwise by the host actually streaming traffic, not just running). No port scanning or network probing.";

    public const string StreamEndedGraceTooltip =
        "For game and desktop streaming (Sunshine, Apollo, Vibepollo, Steam Remote Play, Parsec and the like): when you stop streaming and go back to the other device, the game or fullscreen app you were using is often still open on this PC. Once the stream has ended and nobody has touched this PC for this many minutes, what's left on screen stops keeping it awake, as if it were behind the lock screen. Everything else still does (a download or install, music or video playing, an app that needs the PC awake), and you still get the countdown before sleep. Touching this PC or streaming again cancels it. Set to 0 to turn this off; a game then waits for its unattended game menu fallback instead.";

    public const string StreamIdleFallbackTooltip =
        "While another device streams this PC (Sunshine, Apollo, Vibepollo, Steam Remote Play, Parsec and the like), it counts as you using it, and keyboard, mouse and controller input through the stream counts as input here. If the stream is left open with no input for this long (on a TV, phone or handheld that can't let this PC go by itself), the stream stops keeping the PC awake. Sound playing here, such as a film you're watching through the stream, still keeps it awake as media does. Windows Remote Desktop has its own setting above. Set to 0 to keep the PC awake for as long as a stream is connected.";

    public const string StreamClientIdleTooltip =
        "For this PC showing another computer's screen: Moonlight, Steam Remote Play, Remote Desktop, GeForce NOW, a VNC viewer, Parsec / AnyDesk / RustDesk / TeamViewer when viewing, or an app WakeGuard recognises from how it streams (cloud gaming in a browser, say; those wait at least as long as media left playing, since a high-bitrate film looks alike). While one streams, its fullscreen video, sound, wakelock and big download all look like you using this PC, so it would never sleep if you walked away and left it streaming. After this many minutes with no keyboard, mouse or controller input on this PC, the stream stops keeping it awake; anything else still does (another app's download, music from another app, an Allowed app), and you still get the countdown before sleep. Once this PC sleeps the stream drops, so the computer it came from can sleep too. Not while a microphone or camera is in use (a call through Remote Desktop), or if you've Allowed the client. Set to 0 to keep this PC awake for as long as a stream runs.";

    public const string RdpIdleFallbackTooltip =
        "Optional safety timeout while connected over RDP: set to 0 to hold indefinitely while any RDP session stays active, or enter minutes of zero input before allowing sleep even during an active RDP connection.";

    public static string BuildKeepAwakeTechnicalDetails(
        SleepControlSettings settings,
        SystemTelemetrySnapshot telemetry,
        KeepAwakeEvaluationResult? eval,
        string executionStateSummary,
        bool isShutdownBlockActive,
        string? shutdownBlockReason,
        string lastCommandText) =>
        Core.Services.SleepControlTechnicalDetailsFormatter.BuildKeepAwakeDetails(
            settings,
            telemetry,
            eval,
            executionStateSummary,
            isShutdownBlockActive,
            shutdownBlockReason,
            lastCommandText);

    public static string BuildAutoSleepTechnicalDetails(
        SleepControlSettings settings,
        SystemTelemetrySnapshot telemetry,
        AutoSleepEvaluationResult? eval,
        string lastCommandText) =>
        Core.Services.SleepControlTechnicalDetailsFormatter.BuildAutoSleepDetails(
            settings,
            telemetry,
            eval,
            lastCommandText);
}

public interface ActiveRequestRowViewModelLike
{
    CallerType CallerType { get; }
    string CallerTypeText { get; }
    string DisplayName { get; }
    string? OverrideName => null;
    string RawCallerName { get; }
    string CanonicalKey { get; }
    string RequestTypesText { get; }
    string StatusText { get; }
    string ReasonText { get; }
    string? ResolvedWin32Path { get; }
    AudioDriverAttribution? AudioAttribution { get; }
}
