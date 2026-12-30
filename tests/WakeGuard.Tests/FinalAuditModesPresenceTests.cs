using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class FinalAuditModesPresenceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 30, 9, 0, 0, TimeSpan.Zero);

    private static SystemTelemetrySnapshot MakeSnapshot(IReadOnlySet<string> runningProcesses) =>
        new(
            SampledUtc: T0,
            CpuUsagePercent: 0,
            TotalNetworkKBps: 0,
            AdapterNetworkKBps: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            HasBattery: false,
            IsOnBattery: false,
            BatteryPercent: null,
            RunningProcessNames: runningProcesses,
            RawLastInputIdle: TimeSpan.Zero,
            KeyboardIdle: TimeSpan.Zero,
            MouseIdle: TimeSpan.Zero,
            ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false,
            CursorX: 0,
            CursorY: 0,
            LastCursorDeltaPx: 0,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: [],
            MaxAudioPeakLevel: 0,
            IsFullscreenAppActive: false,
            FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications",
            HasActiveExternalBlockingRequests: false,
            ActiveExternalRequestCallers: [],
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced");

    [Fact]
    public void KeepAwake_ProcessRule_EmptySnapshotHoldsInsteadOfReleasing()
    {
        var evaluator = new KeepAwakeRuleEvaluator();
        var config = new KeepAwakeConfig
        {
            ProcessRuleEnabled = true,
            TargetProcessName = "encoder.exe",
            MatchMode = KeepAwakeRuleMatchMode.Any
        };
        evaluator.Reset(T0, config);

        // Target is running in a valid snapshot
        var runningResult = evaluator.Evaluate(
            config,
            MakeSnapshot(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "encoder", "explorer" }),
            T0);
        Assert.False(runningResult.ShouldRelease);

        // Transient enumeration failure produces an empty snapshot — must hold, not release
        var emptyResult = evaluator.Evaluate(
            config,
            MakeSnapshot(new HashSet<string>(StringComparer.OrdinalIgnoreCase)),
            T0.AddSeconds(5));
        Assert.False(emptyResult.ShouldRelease);
        var emptyDetail = Assert.Single(emptyResult.RuleDetails);
        Assert.False(emptyDetail.IsSatisfied);
        Assert.Equal("Process list unavailable", emptyDetail.CurrentReadingText);
        Assert.Equal("Waiting", emptyDetail.SustainProgressText);
        Assert.Contains("Waiting for running process list", emptyDetail.HoldingReasonText, StringComparison.Ordinal);

        // Non-empty snapshot without target confirms real exit and releases
        var exitedResult = evaluator.Evaluate(
            config,
            MakeSnapshot(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "explorer" }),
            T0.AddSeconds(10));
        Assert.True(exitedResult.ShouldRelease);
        var exitedDetail = Assert.Single(exitedResult.RuleDetails);
        Assert.True(exitedDetail.IsSatisfied);
        Assert.Equal("encoder.exe exited", exitedDetail.CurrentReadingText);
    }

    [Fact]
    public void KeepAwake_ProcessRule_EmptySnapshotWithAllModeStaysHoldingWithReason()
    {
        var evaluator = new KeepAwakeRuleEvaluator();
        var config = new KeepAwakeConfig
        {
            ProcessRuleEnabled = true,
            TargetProcessName = "setup.exe",
            TimerEnabled = true,
            TimerKind = KeepAwakeTimerKind.Duration,
            TimerDurationMinutes = 1,
            MatchMode = KeepAwakeRuleMatchMode.All
        };
        evaluator.Reset(T0, config);

        // Timer expired, but process snapshot is empty — must still hold
        var result = evaluator.Evaluate(
            config,
            MakeSnapshot(new HashSet<string>(StringComparer.OrdinalIgnoreCase)),
            T0.AddMinutes(2));
        Assert.False(result.ShouldRelease);
        Assert.Contains("Waiting for running process list", result.HoldingExplanationText, StringComparison.Ordinal);
    }
}
