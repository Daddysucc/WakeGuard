using System.Text;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Builds machine-agnostic, structured monospace Technical Details breakdowns for
/// Keep Awake and Auto-Sleep state, rules, media/fullscreen/input telemetry, and power commands.
/// </summary>
public static class SleepControlTechnicalDetailsFormatter
{
    public static string BuildKeepAwakeDetails(
        SleepControlSettings settings,
        SystemTelemetrySnapshot telemetry,
        KeepAwakeEvaluationResult? eval,
        string executionStateSummary,
        bool isShutdownBlockActive,
        string? shutdownBlockReason,
        string lastCommandText)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Session Mode:       {settings.Mode}");
        sb.AppendLine($"Execution State:    {executionStateSummary}");
        sb.AppendLine($"Shutdown Block:     {(isShutdownBlockActive ? $"Active ({shutdownBlockReason})" : "Inactive")}");
        sb.AppendLine($"Hold Flags:         Sleep={settings.KeepAwake.BlockSleep}, Display={settings.KeepAwake.BlockDisplay}, InteractiveShutdown={settings.KeepAwake.BlockInteractiveShutdown}");
        sb.AppendLine($"Rule Match Mode:    {settings.KeepAwake.MatchMode}");
        sb.AppendLine($"Completion Action:  {settings.KeepAwake.CompletionAction}");
        sb.AppendLine($"CPU / Network:      CPU={telemetry.CpuUsagePercent:F1}% | Net={KeepAwakeRuleEvaluator.FormatThroughput(telemetry.TotalNetworkKBps)}");
        var batteryText = telemetry.BatteryPercent is int pct ? $"{pct}%" : "Unknown";
        sb.AppendLine($"Battery State:      {(telemetry.HasBattery ? $"{(telemetry.IsOnBattery ? "On Battery" : "AC Power")} ({batteryText})" : "No System Battery")}");
        sb.AppendLine($"Last Power Command: {lastCommandText}");

        if (eval is not null)
        {
            sb.AppendLine($"Evaluation Summary: {eval.SummaryStatusText}");
            if (eval.RuleDetails.Count > 0)
            {
                sb.AppendLine("Rule Breakdown:");
                foreach (var d in eval.RuleDetails)
                {
                    sb.AppendLine($"  • {d.RuleName,-8} | {(d.IsSatisfied ? "MET     " : "HOLDING "),-8} | Now={d.CurrentReadingText} | Target={d.ThresholdText} | Window={d.SustainProgressText}");
                }
            }
        }

        return sb.ToString().TrimEnd();
    }

    public static string BuildAutoSleepDetails(
        SleepControlSettings settings,
        SystemTelemetrySnapshot telemetry,
        AutoSleepEvaluationResult? eval,
        string lastCommandText)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Session Mode:       {settings.Mode}");
        sb.AppendLine($"Display Filter:     {settings.AutoSleep.DisplayIdleFilter} (target {settings.AutoSleep.DisplayIdleMinutes}m)");
        sb.AppendLine($"Sleep Filter:       {settings.AutoSleep.SleepIdleFilter} (target {settings.AutoSleep.SleepIdleMinutes}m -> {settings.AutoSleep.SleepAction}, warn {settings.AutoSleep.PreSleepWarningSeconds}s)");
        sb.AppendLine($"Input Idle Times:   Raw={KeepAwakeRuleEvaluator.FormatTimeSpanCompact(telemetry.RawLastInputIdle)} | Keyboard={KeepAwakeRuleEvaluator.FormatTimeSpanCompact(telemetry.KeyboardIdle)} | Mouse={KeepAwakeRuleEvaluator.FormatTimeSpanCompact(telemetry.MouseIdle)}");
        sb.AppendLine($"Cursor & Jitter:    Pos=({telemetry.CursorX}, {telemetry.CursorY}) | Delta={telemetry.LastCursorDeltaPx:F1}px | Tolerance={settings.AutoSleep.MouseJitterTolerancePx}px | IgnoredAsJitter={telemetry.LastMouseMoveIgnoredAsJitter}");
        sb.AppendLine($"XInput Controller:  Connected={telemetry.HasConnectedController} | Idle={(telemetry.HasConnectedController ? KeepAwakeRuleEvaluator.FormatTimeSpanCompact(telemetry.ControllerIdle) : "N/A")}");
        sb.AppendLine($"WASAPI Audible:     {(telemetry.ActiveAudioPlaybackApps.Count > 0 ? $"{string.Join(", ", telemetry.ActiveAudioPlaybackApps)} (max peak {telemetry.MaxAudioPeakLevel:F4})" : "None playing")}");
        sb.AppendLine($"Fullscreen / QUNS:  Fullscreen={telemetry.IsFullscreenAppActive} ({telemetry.FullscreenAppName ?? "none"}) | ShellState={telemetry.UserNotificationStateText}");
        sb.AppendLine($"Game Detection:     {FormatGameLine(telemetry.GameDetection, settings.AutoSleep.EnableGameDetection, settings.AutoSleep.EnableUnattendedGameFallback ? settings.AutoSleep.UnattendedGameFallbackMinutes : 0, settings.AutoSleep.GameAltTabGraceSeconds, settings.GameFilters, eval?.IsUnattendedGameFallbackActive == true)}");
        sb.AppendLine($"Remote Desktop:     {FormatRdpLine(telemetry.RemoteSession, settings.AutoSleep.RespectActiveRdpSession, RemoteSessionSnapshot.IdleLimitMinutes(telemetry.RemoteSession, settings.AutoSleep.RdpIdleFallbackMinutes, settings.AutoSleep.StreamIdleFallbackMinutes))}");
        sb.AppendLine($"External Requests:  {(telemetry.ActiveExternalRequestCallers.Count > 0 ? string.Join(", ", telemetry.ActiveExternalRequestCallers) : "None active")}");
        sb.AppendLine($"Active Power Plan:  {telemetry.ActivePowerPlanName} ({telemetry.ActivePowerPlanGuid?.ToString("D") ?? "Unknown"})");
        sb.AppendLine($"Auto Plan Switcher: {(settings.AutoSleep.AutoPowerPlanSwitchEnabled ? $"Enabled (Active={settings.AutoSleep.ActivePowerPlanGuid}, Idle={settings.AutoSleep.IdlePowerPlanGuid} @ {settings.AutoSleep.PowerPlanIdleMinutes}m)" : "Disabled (default)")}");
        sb.AppendLine($"Last Power Command: {lastCommandText}");

        if (eval is not null)
        {
            sb.AppendLine($"Evaluator Status:   {eval.SummaryStatusText}");
        }

        return sb.ToString().TrimEnd();
    }

    public static string BuildHeuristicDetails(
        SleepControlSettings settings,
        SystemTelemetrySnapshot telemetry,
        HeuristicEvaluationResult? eval,
        HeuristicBaselineTracker tracker,
        string executionStateSummary,
        string lastCommandText,
        bool hibernateAvailable = true,
        bool isModernStandbyS0ix = false,
        OutcomeWindowSummary? sevenDayOutcomes = null,
        LearningConfidenceInfo? learningConfidence = null,
        UnifiedAwayPosterior? unifiedPosterior = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Session Mode:       {settings.Mode}");
        sb.AppendLine($"Sensitivity Preset: {settings.Heuristic.Sensitivity}");
        if (settings.Heuristic.FollowWindowsTimers)
        {
            sb.AppendLine("Base Timers:        Following Windows power plan (custom quiet minutes ignored)");
        }
        else if (settings.Heuristic.CustomQuietMinutesAc > 0 || settings.Heuristic.CustomQuietMinutesBattery > 0)
        {
            sb.AppendLine($"Custom Quiet Mins:  AC={(settings.Heuristic.CustomQuietMinutesAc > 0 ? $"{settings.Heuristic.CustomQuietMinutesAc}m" : "Profile")} | Battery={(settings.Heuristic.CustomQuietMinutesBattery > 0 ? $"{settings.Heuristic.CustomQuietMinutesBattery}m" : "Profile")}");
        }
        sb.AppendLine($"Execution State:    {executionStateSummary}");
        sb.AppendLine($"Baseline Maturity:  {(eval is not null ? eval.BaselineMaturityPercent : tracker.GetBaselineMaturityPercent())}% ({(eval is not null ? (eval.IsWarmingUp ? "Still learning; adapts quickly at first" : "Tuned; keeps adapting slowly") : (tracker.IsWarmingUp ? "Still learning; adapts quickly at first" : "Tuned; keeps adapting slowly"))})");
        sb.AppendLine($"Display Options:    AllowDisplayOffDuringWork={settings.Heuristic.AllowDisplayOffDuringBackgroundWork}, DimBeforeSleep={settings.Heuristic.TurnOffDisplaysBeforeSleep}");
        sb.AppendLine($"Sleep Action:       {settings.Heuristic.SleepAction} (warning {settings.Heuristic.PreSleepWarningSeconds}s, low-battery={settings.Heuristic.LowBatteryForceSleepPercent}%)");
        sb.AppendLine($"Power Capabilities: Hibernate={(hibernateAvailable ? "Available" : "Disabled (no hiberfil.sys)")} | Standby={(isModernStandbyS0ix ? "Modern Standby (S0ix)" : "Classic Sleep (S3)")}");
        var effectiveArchetype = settings.ArchetypeOverride != MachineArchetype.Auto
            ? settings.ArchetypeOverride
            : (settings.DetectedArchetype != MachineArchetype.Auto ? settings.DetectedArchetype : MachineArchetype.DesktopGamingWorkstation);
        sb.AppendLine($"Machine Archetype:  {MachineArchetypeDetector.FormatLabel(effectiveArchetype)} (Detected: {MachineArchetypeDetector.FormatLabel(settings.DetectedArchetype)}, Override: {MachineArchetypeDetector.FormatLabel(settings.ArchetypeOverride)})");
        sb.AppendLine($"Hot-Bag Guard:      Enabled={settings.Heuristic.EnableLidClosedHotBagGuard} | Lid={(telemetry.IsLidClosed == true ? "Closed" : telemetry.IsLidClosed == false ? "Open" : "Unknown")} | Thermal={(telemetry.ThermalCelsius is { } tc ? $"{tc:0.#}°C" : "N/A")}");
        sb.AppendLine($"Stuck Request Rule: System={settings.Heuristic.StuckRequestThresholdMinutes}m, Display={settings.Heuristic.StuckDisplayRequestThresholdMinutes}m (DownWeight={settings.Heuristic.DownWeightStuckNonAllowedRequests})");
        sb.AppendLine($"Temp System Mit.:   Enabled={settings.Heuristic.EnableTemporarySystemMitigations} (TTL={settings.Heuristic.MitigationTtlHours}h, Probe={settings.Heuristic.MitigationProbeWindowMinutes}m)");
        sb.AppendLine($"Ghost-Wake Config:  Obs={settings.Heuristic.GhostWakeObservationMinutes}m, Threshold={settings.Heuristic.RepeatGhostWakeThreshold} in {settings.Heuristic.RepeatGhostWakeWindowHours}h (history {settings.Heuristic.RepeatGhostWakeWindowDays}d), FastReSleep={(settings.Heuristic.PostGhostWakeFastSleepMinutes > 0 ? $"{settings.Heuristic.PostGhostWakeFastSleepMinutes}m" : "Off")}");
        sb.AppendLine($"Input Idle Times:   Keyboard={KeepAwakeRuleEvaluator.FormatTimeSpanCompact(telemetry.KeyboardIdle)} | Mouse={KeepAwakeRuleEvaluator.FormatTimeSpanCompact(telemetry.MouseIdle)} | Controller={(telemetry.HasConnectedController ? KeepAwakeRuleEvaluator.FormatTimeSpanCompact(telemetry.ControllerIdle) : "N/A")}");
        sb.AppendLine($"Session / Display:  Locked={telemetry.IsSessionLocked} | Display={telemetry.DisplayPowerState} | Foreground={telemetry.ForegroundAppName ?? "none"}");
        sb.AppendLine($"Cursor & Jitter:    Pos=({telemetry.CursorX}, {telemetry.CursorY}) | Delta={telemetry.LastCursorDeltaPx:F1}px | Tolerance={settings.Heuristic.MouseJitterTolerancePx}px | IgnoredAsJitter={telemetry.LastMouseMoveIgnoredAsJitter}");
        sb.AppendLine($"Media & Mic:        Audio={(telemetry.ActiveAudioPlaybackApps.Count > 0 ? string.Join(", ", telemetry.ActiveAudioPlaybackApps) : "None")} (peak {telemetry.MaxAudioPeakLevel:F4}) | Mic={(telemetry.ActiveMicCaptureApps is { Count: > 0 } mics ? string.Join(", ", mics) : "None")} | Webcam={(telemetry.ActiveWebcamApps is { Count: > 0 } webcams ? string.Join(", ", webcams) : "None")} | Fullscreen={telemetry.IsFullscreenAppActive} ({telemetry.FullscreenAppName ?? "none"}) | VideoDecode={telemetry.GpuVideoDecodePercent:F0}%");
        sb.AppendLine($"Routine Learning:   Enabled={settings.Heuristic.EnableAdaptiveRoutineLearning} | LearnedOffHours={tracker.FormatLearnedOffHoursSummary()}");
        sb.AppendLine($"Game Detection:     {FormatGameLine(telemetry.GameDetection, settings.Heuristic.EnableGameDetection, settings.Heuristic.UnattendedGameFallbackMinutes, settings.Heuristic.GameAltTabGraceSeconds, settings.GameFilters, eval?.IsUnattendedGameFallbackActive == true)}");
        sb.AppendLine($"Remote Desktop:     {FormatRdpLine(telemetry.RemoteSession, settings.Heuristic.RespectActiveRdpSession, RemoteSessionSnapshot.IdleLimitMinutes(telemetry.RemoteSession, settings.Heuristic.RdpIdleFallbackMinutes, settings.Heuristic.StreamIdleFallbackMinutes))}");
        sb.AppendLine($"Top CPU Process:    {(string.IsNullOrWhiteSpace(telemetry.TopCpuProcessName) ? "None" : telemetry.TopCpuProcessName)}");
        sb.AppendLine($"Top Network App:    {(string.IsNullOrWhiteSpace(telemetry.TopNetworkProcessName) ? "None" : $"{telemetry.TopNetworkProcessName} ({telemetry.TopNetworkKBps:0} KB/s)")}");
        sb.AppendLine($"Top Disk App:       {(string.IsNullOrWhiteSpace(telemetry.TopDiskProcessName) ? "None" : $"{telemetry.TopDiskProcessName} ({telemetry.TopDiskKBps:0} KB/s)")}");
        sb.AppendLine($"Network Up / Down:  {telemetry.NetworkUploadKBps:0.#} / {telemetry.NetworkDownloadKBps:0.#} KB/s");
        if (telemetry.ExternalRequests is { Count: > 0 } extReqs)
        {
            sb.AppendLine("Raw Power Requests:");
            foreach (var r in extReqs)
            {
                sb.AppendLine($"  • [{r.CallerType.ToPowerCfgToken()}] {r.CallerName} | Flags={r.RequestFlags} | Key={r.CanonicalKey ?? "n/a"} | Reason={r.Reason ?? "none"}");
            }
        }
        if (tracker.State.WakelockPosteriors.Count > 0)
        {
            sb.AppendLine("Bayesian Wakelock Posteriors:");
            foreach (var kv in tracker.State.WakelockPosteriors.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Take(25))
            {
                var wp = kv.Value;
                var rawTrust = wp.Alpha / Math.Max(1e-6, wp.Alpha + wp.Beta);
                var mappedTrust = wp.AutoIgnoreSuppressedByUndo ? Math.Max(0.60, rawTrust) : Math.Clamp((rawTrust - 0.15) / 0.70, 0.0, 1.0);
                sb.AppendLine($"  • {kv.Key} | alpha={wp.Alpha:F2} beta={wp.Beta:F2} p_trust={mappedTrust:F2} | overrides={wp.UncorroboratedOverrideCount} regrets={wp.RegretCount} undoSuppressed={wp.AutoIgnoreSuppressedByUndo}");
            }
        }
        if (unifiedPosterior is { } up)
        {
            sb.AppendLine($"Unified Posterior:  {up.Summary} | LocalEpisodes={up.LocalTimeEpisodes:F1} | Confidence={up.Confidence:P0} | AmbientAppDiscount={up.AmbientAppDiscount:F2}");
        }
        if (tracker.State.AdaptiveLambdaOffsetByDaypart is { Length: 4 } dpOffsets)
        {
            sb.AppendLine($"Lambda Dayparts:    00-06={dpOffsets[0]:+0.000;-0.000;0.000} | 06-12={dpOffsets[1]:+0.000;-0.000;0.000} | 12-18={dpOffsets[2]:+0.000;-0.000;0.000} | 18-24={dpOffsets[3]:+0.000;-0.000;0.000}");
        }
        if (sevenDayOutcomes is not null)
        {
            sb.AppendLine($"7-Day Outcomes:     {sevenDayOutcomes.PrematureSleeps} premature {(sevenDayOutcomes.PrematureSleeps == 1 ? "sleep" : "sleeps")} ({sevenDayOutcomes.Sleeps} total) | {sevenDayOutcomes.AwakeWhileAwayMinutes:F0}m awake while away");
        }
        if (learningConfidence is not null)
        {
            sb.AppendLine($"Learning Status:    {learningConfidence.Label} ({learningConfidence.Detail})");
        }
        sb.AppendLine($"Last Power Command: {lastCommandText}");

        sb.AppendLine();
        sb.AppendLine(tracker.FormatLearnedHabitsReport());

        if (eval is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"Activity Context:   {eval.ActivityContextLabel}");
            sb.AppendLine($"Phase:              {eval.Phase} (HoldSystemAwake={eval.ShouldHoldSystemAwake})");
            sb.AppendLine($"Decision Reason:    {eval.DecisionReason ?? eval.HoldOrQuietReason}");
            sb.AppendLine($"Background Score:   {eval.CompositeWorkScore:F2} (Hold >= {eval.HoldThreshold:F2}, Release <= {eval.ReleaseThreshold:F2}; holds sleep after you step away)");
            sb.AppendLine($"Quiet Window:       {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(eval.QuietElapsed)} / {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(eval.QuietTarget)}{(eval.SessionExtraPatienceMinutes > 0 ? $" (+{eval.SessionExtraPatienceMinutes:F0}m patience)" : string.Empty)}{(eval.IsGhostWakeFastSleepActive ? " [Ghost-Wake Fast Re-Sleep]" : string.Empty)}");
            sb.AppendLine($"Decision Summary:   {eval.PlainEnglishSummary}");
            if (!string.IsNullOrWhiteSpace(eval.RoutineWindowNote))
                sb.AppendLine($"Routine Window:     {eval.RoutineWindowNote}");
            if (!string.IsNullOrWhiteSpace(eval.PowerPlanConflictNote))
                sb.AppendLine($"OS Plan Note:       {eval.PowerPlanConflictNote}");
            if (!string.IsNullOrWhiteSpace(eval.PostWakeObservationNote))
                sb.AppendLine($"Post-Wake State:    {eval.PostWakeObservationNote}");
            if (!string.IsNullOrWhiteSpace(eval.AllowedExternalRequestNote))
                sb.AppendLine($"Allowed Requests:   {eval.AllowedExternalRequestNote}");
            if (!string.IsNullOrWhiteSpace(eval.StuckExternalRequestNote))
                sb.AppendLine($"External Req State: {eval.StuckExternalRequestNote}");
            if (!string.IsNullOrWhiteSpace(eval.GameStatusNote))
                sb.AppendLine($"Game Status Note:   {eval.GameStatusNote}");
            if (!string.IsNullOrWhiteSpace(eval.RdpStatusNote))
                sb.AppendLine($"RDP Status Note:    {eval.RdpStatusNote}");

            sb.AppendLine("Signals & Learned Baselines:");
            foreach (var s in eval.Signals)
            {
                var detailSuffix = string.Empty;
                if (tracker.State.Signals.TryGetValue(s.SignalKey, out var rec))
                {
                    detailSuffix = $" | MAD={rec.MadSpread:F2}";
                    if (rec.WorkSampleMinutes >= 15.0)
                    {
                        detailSuffix += $" | WorkP50={rec.WorkP50:F1}, WorkP85={rec.WorkP85:F1}";
                    }
                }
                var breakdownSuffix = s.LearnedTrust.HasValue
                    ? $" | Base={s.RawReliabilityWeight:F2}/{s.NominalWeight:F2} · Fb=×{s.FeedbackMultiplier:F2} · Act=×{s.ActivityTrustMultiplier:F2}"
                    : string.Empty;
                sb.AppendLine($"  • {s.DisplayName,-13} | {s.Status,-12} | Wt={s.ReliabilityWeight:F2} | Score={s.ActivityScore:F2} | Now={s.CurrentReadingText} | {s.BaselineText} ({s.ReasonText}){breakdownSuffix}{detailSuffix}");
            }

            if (eval.ActiveMitigations is { Count: > 0 } mits)
            {
                sb.AppendLine("Active / Probing Reversible Mitigations:");
                foreach (var m in mits)
                {
                    var rem = m.State == MitigationState.Probing && m.ProbeEndsUtc.HasValue
                        ? $"Probe ends in {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(m.ProbeEndsUtc.Value - telemetry.SampledUtc)}"
                        : $"TTL left {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(m.ExpiresUtc - telemetry.SampledUtc)}";
                    sb.AppendLine($"  • {m.TargetName} [{m.Kind}, {m.State}] | {rem} | Repeats={m.RepeatCount} | {m.EvidenceSummary}");
                }
            }

            if (eval.RecentGhostWakes is { Count: > 0 } gws)
            {
                sb.AppendLine("Recent Ghost-Wake Incidents:");
                foreach (var g in gws.Take(5))
                {
                    sb.AppendLine($"  • {g.WakeTimeUtc.ToLocalTime():yyyy-MM-dd HH:mm} — {g.RawWakeSource}: {g.EvidenceSummary}");
                }
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatGameLine(
        GameDetectionSnapshot? game,
        bool enabled,
        int fallbackMinutes,
        int altTabGraceSec,
        GameFilterLists filters,
        bool fallbackActive)
    {
        if (!enabled)
        {
            return "Disabled in settings";
        }

        var listSummary = $"Allowlist={filters.Allowlist.Count}, Ignore={filters.IgnoreList.Count}";
        var fallbackLabel = fallbackMinutes > 0 ? $"{fallbackMinutes}m" : "Off";
        if (game is null || !game.IsGameDetected)
        {
            return $"None detected (AltTabGrace={altTabGraceSec}s, MenuFallback={fallbackLabel}, {listSummary})";
        }

        var graceTag = game.IsInAltTabGrace ? ", Alt-Tab Grace" : string.Empty;
        var fbTag = fallbackActive ? ", UnattendedFallback=ACTIVE" : $", MenuFallback={fallbackLabel}";
        return $"Detected ({game.ProcessName ?? "game"}, Layer={game.MatchedLayer}{graceTag}, BorderlessOrFS={game.IsExclusiveOrBorderless}{fbTag}, {listSummary})";
    }

    private static string FormatRdpLine(
        RemoteSessionSnapshot? rdp,
        bool enabled,
        int idleFallbackMinutes)
    {
        if (!enabled)
        {
            return "Disabled in settings";
        }

        var fbText = idleFallbackMinutes > 0 ? $"{idleFallbackMinutes}m idle fallback" : "Indefinite hold";
        if (rdp is null || !rdp.IsRemoteActive)
        {
            return $"Local console / No active RDP or remote streaming ({fbText})";
        }

        if (!rdp.IsRdpSessionActive)
        {
            return $"Active remote streaming ({rdp.StreamingHost}, {fbText})";
        }

        var client = string.IsNullOrWhiteSpace(rdp.ClientName) ? "unknown client" : rdp.ClientName;
        return $"Active ({rdp.SessionProtocol ?? "RDP"}, Client={client}, Sessions={rdp.ActiveRdpSessionCount}, {fbText})";
    }
}
