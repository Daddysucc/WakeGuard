using System.Globalization;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Stateful evaluator for Keep Awake auto-release rules (Timer, CPU, Network, Process, Battery)
/// supporting both ANY-rule and ALL-rule release logic with explicit holding diagnostics.
/// </summary>
public sealed class KeepAwakeRuleEvaluator
{
    private DateTimeOffset _startedUtc;
    private DateTimeOffset? _timerDeadlineUtc;
    private DateTimeOffset? _cpuBelowSinceUtc;
    private DateTimeOffset? _networkBelowSinceUtc;

    public DateTimeOffset? TimerDeadlineUtc => _timerDeadlineUtc;

    public void Reset(DateTimeOffset startedUtc, KeepAwakeConfig config, int? overrideDurationMinutes = null)
    {
        _startedUtc = startedUtc;
        _cpuBelowSinceUtc = null;
        _networkBelowSinceUtc = null;

        if (overrideDurationMinutes is > 0)
        {
            _timerDeadlineUtc = startedUtc.AddMinutes(overrideDurationMinutes.Value);
            return;
        }

        if (overrideDurationMinutes == 0)
        {
            // Explicit indefinite duration override (e.g. startup/wake preset set to 0)
            _timerDeadlineUtc = null;
            return;
        }

        if (config.TimerEnabled)
        {
            _timerDeadlineUtc = config.TimerKind == KeepAwakeTimerKind.TargetDateTime && config.TargetDateTimeLocal.HasValue
                ? config.TargetDateTimeLocal.Value.ToUniversalTime()
                : startedUtc.AddMinutes(Math.Max(1, config.TimerDurationMinutes));
        }
        else
        {
            _timerDeadlineUtc = null;
        }
    }

    public void ExtendTimer(TimeSpan delta, DateTimeOffset nowUtc)
    {
        var baseTime = _timerDeadlineUtc.HasValue && _timerDeadlineUtc.Value > nowUtc
            ? _timerDeadlineUtc.Value
            : nowUtc;
        _timerDeadlineUtc = baseTime + delta;
    }

    public KeepAwakeEvaluationResult Evaluate(
        KeepAwakeConfig config,
        SystemTelemetrySnapshot telemetry,
        DateTimeOffset nowUtc)
    {
        var details = new List<RuleEvaluationDetail>();
        TimeSpan? remainingTimer = null;

        // 1. Timer rule (can also be active via temporary preset override even if config.TimerEnabled is false)
        if (_timerDeadlineUtc.HasValue)
        {
            var rem = _timerDeadlineUtc.Value - nowUtc;
            remainingTimer = rem > TimeSpan.Zero ? rem : TimeSpan.Zero;
            var satisfied = nowUtc >= _timerDeadlineUtc.Value;
            details.Add(new RuleEvaluationDetail(
                RuleName: "Timer",
                IsEnabled: true,
                IsSatisfied: satisfied,
                CurrentReadingText: satisfied ? "Expired" : $"{FormatTimeSpanCompact(remainingTimer.Value)} left",
                ThresholdText: _timerDeadlineUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                SustainProgressText: satisfied ? "Done" : "Counting down",
                HoldingReasonText: satisfied
                    ? "Timer expired"
                    : $"Timer has {FormatTimeSpanCompact(remainingTimer.Value)} remaining"));
        }

        // 2. CPU rule (< X% for Y min)
        if (config.CpuRuleEnabled)
        {
            var threshold = Math.Clamp(config.CpuThresholdPercent, 1, 99);
            var sustain = TimeSpan.FromMinutes(Math.Clamp(config.CpuSustainMinutes, 1, 240));
            if (telemetry.CpuUsagePercent < threshold)
            {
                _cpuBelowSinceUtc ??= nowUtc;
            }
            else
            {
                _cpuBelowSinceUtc = null;
            }

            var elapsed = _cpuBelowSinceUtc.HasValue ? nowUtc - _cpuBelowSinceUtc.Value : TimeSpan.Zero;
            var satisfied = _cpuBelowSinceUtc.HasValue && elapsed >= sustain;
            details.Add(new RuleEvaluationDetail(
                RuleName: "CPU",
                IsEnabled: true,
                IsSatisfied: satisfied,
                CurrentReadingText: $"{telemetry.CpuUsagePercent:F1}%",
                ThresholdText: $"< {threshold}% for {config.CpuSustainMinutes}m",
                SustainProgressText: _cpuBelowSinceUtc.HasValue
                    ? $"{FormatTimeSpanCompact(elapsed)} / {config.CpuSustainMinutes}m"
                    : "Reset (above threshold)",
                HoldingReasonText: satisfied
                    ? $"CPU stayed below {threshold}% for {config.CpuSustainMinutes}m"
                    : telemetry.CpuUsagePercent >= threshold
                        ? $"CPU is {telemetry.CpuUsagePercent:F1}% (waiting for < {threshold}% for {config.CpuSustainMinutes}m)"
                        : $"CPU is {telemetry.CpuUsagePercent:F1}% ({FormatTimeSpanCompact(sustain - elapsed)} left of {config.CpuSustainMinutes}m low window)"));
        }
        else
        {
            _cpuBelowSinceUtc = null;
        }

        // 3. Network rule (< X KB/s for Y min, All or named adapter)
        if (config.NetworkRuleEnabled)
        {
            var thresholdKBps = Math.Clamp(config.NetworkThresholdKBps, 1, 1000000);
            var sustain = TimeSpan.FromMinutes(Math.Clamp(config.NetworkSustainMinutes, 1, 240));
            var adapter = config.NetworkAdapterName?.Trim() ?? string.Empty;
            var readingKBps = string.IsNullOrEmpty(adapter)
                ? telemetry.TotalNetworkKBps
                : telemetry.AdapterNetworkKBps.TryGetValue(adapter, out var val) ? val : 0.0;

            if (readingKBps < thresholdKBps)
            {
                _networkBelowSinceUtc ??= nowUtc;
            }
            else
            {
                _networkBelowSinceUtc = null;
            }

            var elapsed = _networkBelowSinceUtc.HasValue ? nowUtc - _networkBelowSinceUtc.Value : TimeSpan.Zero;
            var satisfied = _networkBelowSinceUtc.HasValue && elapsed >= sustain;
            var scopeLabel = string.IsNullOrEmpty(adapter) ? "All adapters" : adapter;
            var speedText = FormatThroughput(readingKBps);
            var targetSpeedText = FormatThroughput(thresholdKBps);

            details.Add(new RuleEvaluationDetail(
                RuleName: "Network",
                IsEnabled: true,
                IsSatisfied: satisfied,
                CurrentReadingText: $"{speedText} ({scopeLabel})",
                ThresholdText: $"< {targetSpeedText} for {config.NetworkSustainMinutes}m",
                SustainProgressText: _networkBelowSinceUtc.HasValue
                    ? $"{FormatTimeSpanCompact(elapsed)} / {config.NetworkSustainMinutes}m"
                    : "Reset (above threshold)",
                HoldingReasonText: satisfied
                    ? $"Network ({scopeLabel}) stayed below {targetSpeedText} for {config.NetworkSustainMinutes}m"
                    : readingKBps >= thresholdKBps
                        ? $"Network is {speedText} (waiting for < {targetSpeedText} for {config.NetworkSustainMinutes}m)"
                        : $"Network is {speedText} ({FormatTimeSpanCompact(sustain - elapsed)} left of {config.NetworkSustainMinutes}m idle window)"));
        }
        else
        {
            _networkBelowSinceUtc = null;
        }

        // 4. Process exit rule
        if (config.ProcessRuleEnabled)
        {
            var rawTarget = (config.TargetProcessName ?? string.Empty).Trim();
            var normalizedTarget = rawTarget.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? rawTarget[..^4]
                : rawTarget;

            var isConfigured = !string.IsNullOrWhiteSpace(normalizedTarget);
            var snapshotAvailable = telemetry.RunningProcessNames.Count > 0;
            var isRunning = isConfigured && snapshotAvailable && telemetry.RunningProcessNames.Any(p =>
            {
                var norm = p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p[..^4] : p;
                return string.Equals(norm, normalizedTarget, StringComparison.OrdinalIgnoreCase);
            });

            var satisfied = isConfigured && snapshotAvailable && !isRunning;
            details.Add(new RuleEvaluationDetail(
                RuleName: "Process",
                IsEnabled: true,
                IsSatisfied: satisfied,
                CurrentReadingText: !isConfigured
                    ? "No process selected"
                    : !snapshotAvailable
                        ? "Process list unavailable"
                        : isRunning ? $"{rawTarget} running" : $"{rawTarget} exited",
                ThresholdText: isConfigured ? $"Release when {rawTarget} exits" : "Select a process",
                SustainProgressText: satisfied
                    ? "Exited"
                    : !isConfigured
                        ? "Unconfigured"
                        : !snapshotAvailable ? "Waiting" : "Watching",
                HoldingReasonText: !isConfigured
                    ? "Process rule is enabled, but no target process is selected"
                    : !snapshotAvailable
                        ? $"Waiting for running process list before checking {rawTarget}"
                        : isRunning
                            ? $"Process {rawTarget} is still running"
                            : $"Process {rawTarget} exited"));
        }

        // 5. Battery rule (desktop-safe: never satisfies on AC or desktop without battery)
        if (config.BatteryRuleEnabled)
        {
            var threshold = Math.Clamp(config.BatteryThresholdPercent, 5, 95);
            var satisfied = telemetry.HasBattery && telemetry.IsOnBattery && telemetry.BatteryPercent is int bp && bp <= threshold;
            var pctText = telemetry.BatteryPercent is int pct ? $"{pct}%" : "unknown";
            var reading = !telemetry.HasBattery
                ? "No battery (Desktop)"
                : telemetry.IsOnBattery
                    ? $"On battery ({pctText})"
                    : $"Plugged in ({pctText})";

            details.Add(new RuleEvaluationDetail(
                RuleName: "Battery",
                IsEnabled: true,
                IsSatisfied: satisfied,
                CurrentReadingText: reading,
                ThresholdText: $"On battery ≤ {threshold}%",
                SustainProgressText: satisfied ? "Threshold reached" : "Waiting",
                HoldingReasonText: !telemetry.HasBattery
                    ? "No battery detected (desktop PC)"
                    : !telemetry.IsOnBattery
                        ? $"AC power connected ({pctText})"
                        : satisfied
                            ? $"Battery dropped to {pctText} (≤ {threshold}%)"
                            : telemetry.BatteryPercent.HasValue
                                ? $"Battery is {pctText} (waiting for ≤ {threshold}%)"
                                : "Battery level is currently unknown"));
        }

        if (details.Count == 0)
        {
            return new KeepAwakeEvaluationResult(
                ShouldRelease: false,
                RemainingTimer: null,
                RuleDetails: details,
                SummaryStatusText: "Keep Awake active indefinitely (no auto-release rules enabled).",
                HoldingExplanationText: "No auto-release rules enabled — stays awake until you stop it.");
        }

        var shouldRelease = config.MatchMode == KeepAwakeRuleMatchMode.All
            ? details.All(d => d.IsSatisfied)
            : details.Any(d => d.IsSatisfied);

        string summary;
        string holdingExplanation;

        if (shouldRelease)
        {
            var met = string.Join(", ", details.Where(d => d.IsSatisfied).Select(d => d.RuleName));
            summary = $"Auto-release triggered ({met}).";
            holdingExplanation = summary;
        }
        else if (config.MatchMode == KeepAwakeRuleMatchMode.All)
        {
            var satisfiedList = details.Where(d => d.IsSatisfied).Select(d => d.HoldingReasonText).ToList();
            var holdingList = details.Where(d => !d.IsSatisfied).Select(d => d.HoldingReasonText).ToList();

            if (satisfiedList.Count > 0)
            {
                holdingExplanation = $"{string.Join("; ", satisfiedList)}, but {string.Join("; ", holdingList)}.";
                summary = $"Holding (ALL rules required): {holdingExplanation}";
            }
            else
            {
                holdingExplanation = $"Waiting for all {details.Count} enabled rules: {string.Join("; ", holdingList)}.";
                summary = $"Holding until all {details.Count} rules match.";
            }
        }
        else
        {
            var holdingList = details.Select(d => d.HoldingReasonText).ToList();
            holdingExplanation = $"Waiting for any enabled rule: {string.Join("; ", holdingList)}.";
            summary = remainingTimer.HasValue
                ? $"Keep Awake active ({FormatTimeSpanCompact(remainingTimer.Value)} remaining)."
                : "Keep Awake active (watching enabled release rules).";
        }

        return new KeepAwakeEvaluationResult(
            ShouldRelease: shouldRelease,
            RemainingTimer: remainingTimer,
            RuleDetails: details,
            SummaryStatusText: summary,
            HoldingExplanationText: holdingExplanation);
    }

    public static string FormatTimeSpanCompact(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        if (ts.TotalDays >= 1)
            return $"{(int)ts.TotalDays}d {ts.Hours:D2}h {ts.Minutes:D2}m";
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours}h {ts.Minutes:D2}m {ts.Seconds:D2}s";
        if (ts.TotalMinutes >= 1)
            return $"{ts.Minutes}m {ts.Seconds:D2}s";
        return $"{ts.Seconds}s";
    }

    public static string FormatThroughput(double kbps) =>
        kbps >= 1024.0
            ? $"{kbps / 1024.0:F1} MB/s"
            : $"{kbps:F0} KB/s";
}
