using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

/// <summary>
/// Behaviour added in the engine review: learning from premature sleeps and display-offs, wakelock verdict history,
/// pending wakelocks that don't restart the quiet window, ghost-wake input handling, idle capture devices, games left
/// behind the lock screen, presentation mode, and low-battery safety that respects real use.
/// </summary>
public sealed class HeuristicLearningAndEdgeCaseTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 4, 14, 0, 0, TimeSpan.Zero);

    private static SystemTelemetrySnapshot Snap(
        TimeSpan? inputIdle = null,
        IReadOnlyList<ExternalRequestInfo>? reqs = null,
        IReadOnlyList<string>? audio = null,
        IReadOnlyList<string>? mic = null,
        IReadOnlyList<string>? webcam = null,
        double net = 8.0,
        double cpu = 1.5,
        double gpu = 1.0,
        bool locked = false,
        GameDetectionSnapshot? game = null,
        bool isFullscreen = false,
        string notificationState = "AcceptsNotifications",
        bool onBattery = false,
        int batteryPercent = 80,
        IReadOnlyDictionary<string, RequestOwnerActivity>? owners = null,
        int? osSleepSec = null,
        int? osDisplaySec = null)
    {
        var idle = inputIdle ?? TimeSpan.FromMinutes(30);
        var r = reqs ?? [];
        return new SystemTelemetrySnapshot(
            SampledUtc: T0,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: net,
            AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: onBattery,
            IsOnBattery: onBattery,
            BatteryPercent: batteryPercent,
            RunningProcessNames: new HashSet<string>(),
            RawLastInputIdle: idle,
            KeyboardIdle: idle,
            MouseIdle: idle,
            ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false,
            CursorX: 0,
            CursorY: 0,
            LastCursorDeltaPx: 0,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: audio ?? [],
            MaxAudioPeakLevel: audio is { Count: > 0 } ? 0.4 : 0,
            IsFullscreenAppActive: isFullscreen,
            FullscreenAppName: isFullscreen ? "POWERPNT" : null,
            UserNotificationStateText: notificationState,
            HasActiveExternalBlockingRequests: r.Count > 0,
            ActiveExternalRequestCallers: r.Select(x => x.CallerName).ToList(),
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: 0.2,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: r,
            GameDetection: game,
            ActiveMicCaptureApps: mic,
            ActiveWebcamApps: webcam,
            IsSessionLocked: locked,
            RequestOwnerActivity: owners,
            ActivePowerPlanSleepTimeoutSeconds: osSleepSec,
            ActivePowerPlanDisplayTimeoutSeconds: osDisplaySec);
    }

    private static HeuristicAutoSleepEvaluator NewEval(DateTimeOffset at)
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, at));
        eval.Reset(at);
        return eval;
    }

    // ---------- Premature sleep ----------

    [Fact]
    public void ComingStraightBackAfterHeuristicSlept_AddsPatienceAndLearnsTheHour()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, EnableAdaptiveRoutineLearning = false };
        var eval = NewEval(T0);

        // Heuristic sleeps the PC; the user wakes it 3 minutes later (the coordinator resets, then begins observation)
        eval.Reset(T0);
        eval.NoteSleepExecuted(T0);
        var resumed = T0.AddMinutes(3);
        eval.Reset(resumed);
        eval.BeginPostWakeObservation(new LastWakeInfo(resumed, "HID Keyboard Device", "", "EventLog"), resumed, cfg);

        // ...and keeps using it (input well after the waking keypress)
        var r = eval.Evaluate(cfg, Snap(inputIdle: TimeSpan.FromSeconds(2)), resumed.AddSeconds(40));

        var expectedRegret = HeuristicAutoSleepEvaluator.ComputeSleepRegret(3.0);
        Assert.Equal(5.0 * expectedRegret, r.SessionExtraPatienceMinutes, 3);
        Assert.Contains(r.AdaptationEvents, e => e.Contains("premature", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(expectedRegret, eval.Tracker.State.Routine.HourlyCancelWeight[T0.ToLocalTime().Hour], 3);
    }

    [Fact]
    public void WakingLongAfterHeuristicSlept_IsNotTreatedAsPremature()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = NewEval(T0);

        eval.NoteSleepExecuted(T0);
        var resumed = T0.AddHours(7);
        eval.Reset(resumed);
        eval.BeginPostWakeObservation(new LastWakeInfo(resumed, "HID Keyboard Device", "", "EventLog"), resumed, cfg);
        var r = eval.Evaluate(cfg, Snap(inputIdle: TimeSpan.FromSeconds(2)), resumed.AddSeconds(40));

        Assert.Equal(0.0, r.SessionExtraPatienceMinutes);
        Assert.DoesNotContain(r.AdaptationEvents, e => e.Contains("premature", StringComparison.OrdinalIgnoreCase));
    }

    // ---------- Premature display-off ----------

    [Fact]
    public void InputRightAfterDisplaysTurnedOff_DelaysTheNextDisplayOff()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, EnableAdaptiveRoutineLearning = false };
        var eval = NewEval(T0);

        var before = eval.Evaluate(cfg, Snap(), T0.AddMinutes(1));
        var displayTargetBefore = before.DisplayOffRemaining!.Value + before.QuietElapsed;

        // Heuristic turns the displays off; the user moves the mouse 2 seconds later (<= 3s strong quick-wake)
        eval.MarkDisplayTurnedOff(T0.AddMinutes(5));
        var r = eval.Evaluate(cfg, Snap(inputIdle: TimeSpan.FromSeconds(1)), T0.AddMinutes(5).AddSeconds(3));

        Assert.Equal(2.0, eval.DisplayExtraPatienceMinutes, 3);
        Assert.Contains(r.AdaptationEvents, e => e.Contains("displays", StringComparison.OrdinalIgnoreCase)
                                                 && e.Contains("premature", StringComparison.OrdinalIgnoreCase));

        // Next quiet period: displays wait 2 minutes longer
        var after = eval.Evaluate(cfg, Snap(), T0.AddMinutes(6));
        var displayTargetAfter = after.DisplayOffRemaining!.Value + after.QuietElapsed;
        Assert.Equal(displayTargetBefore + TimeSpan.FromMinutes(2), displayTargetAfter);
    }

    [Fact]
    public void ReturningMinutesAfterDisplaysTurnedOff_IsNotPremature()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = NewEval(T0);

        eval.MarkDisplayTurnedOff(T0.AddMinutes(5));
        eval.Evaluate(cfg, Snap(inputIdle: TimeSpan.FromSeconds(1)), T0.AddMinutes(9));

        Assert.Equal(0.0, eval.DisplayExtraPatienceMinutes);
    }

    // ---------- Ghost wakes ----------

    [Fact]
    public void GhostWake_TheBumpThatWokeThePc_DoesNotMakeTheWakeLegitimate()
    {
        var cfg = new HeuristicConfig { GhostWakeObservationMinutes = 4 };
        var eval = NewEval(T0);
        eval.BeginPostWakeObservation(new LastWakeInfo(T0, "HID-compliant mouse", "", "EventLog"), T0, cfg);

        // The only input is the bump that woke it (just before the resume was handled), then nothing
        eval.Evaluate(cfg, Snap(inputIdle: TimeSpan.FromSeconds(3)), T0.AddSeconds(1));
        eval.Evaluate(cfg, Snap(inputIdle: TimeSpan.FromMinutes(2)), T0.AddMinutes(2));
        var r = eval.Evaluate(cfg, Snap(inputIdle: TimeSpan.FromMinutes(5)), T0.AddMinutes(5));

        Assert.Single(r.RecentGhostWakes!);
        Assert.True(r.IsGhostWakeFastSleepActive);
    }

    [Fact]
    public void Wake_FollowedByRealInput_IsLegitimate()
    {
        var cfg = new HeuristicConfig { GhostWakeObservationMinutes = 4 };
        var eval = NewEval(T0);
        eval.BeginPostWakeObservation(new LastWakeInfo(T0, "HID-compliant mouse", "", "EventLog"), T0, cfg);

        var r = eval.Evaluate(cfg, Snap(inputIdle: TimeSpan.FromSeconds(1)), T0.AddSeconds(30));

        Assert.Contains("normal wake", r.PostWakeObservationNote, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(r.RecentGhostWakes!);
    }

    // ---------- Pending wakelocks ----------

    [Fact]
    public void PendingWakelock_QuietWindowRunsAlongside_SleepFollowsTheMomentItIsReleased()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, StuckRequestThresholdMinutes = 30 };
        var eval = NewEval(T0);
        var req = new[] { new ExternalRequestInfo("updater.exe", PowerRequestTypeFlags.System, false, CanonicalKey: "updater.exe") };

        var held = eval.Evaluate(cfg, Snap(reqs: req), T0.AddMinutes(12));
        Assert.False(held.ShouldTriggerSleepWarning);
        Assert.True(held.QuietElapsed >= TimeSpan.FromMinutes(10));
        Assert.Equal("Waiting on Wakelock", held.ActivityContextLabel);

        // The app releases its wakelock: no fresh 10-minute window, sleep is due now
        var released = eval.Evaluate(cfg, Snap(), T0.AddMinutes(12).AddSeconds(5));
        Assert.True(released.ShouldTriggerSleepWarning);
    }

    [Fact]
    public void RepeatOffender_IsJudgedInHalfTheTime_AndAWakelockYouVouchedFor_GetsDouble()
    {
        var cfg = new HeuristicConfig { StuckRequestThresholdMinutes = 30, EnableTemporarySystemMitigations = false };
        var req = new[] { new ExternalRequestInfo("agent.exe", PowerRequestTypeFlags.System, false, CanonicalKey: "agent.exe") };

        // First offence: judged stuck at 30m
        var eval = NewEval(T0);
        eval.Evaluate(cfg, Snap(reqs: req), T0.AddMinutes(29));
        Assert.Empty(eval.Mitigations.ActiveMitigations);
        eval.Evaluate(cfg, Snap(reqs: req), T0.AddMinutes(31));
        var first = Assert.Single(eval.Mitigations.ActiveMitigations);
        Assert.Equal(1, eval.Mitigations.WakelockHistory["agent.exe"].StuckVerdicts);

        // It's cleared (probe recovered); next day it's stuck again -> judged after 15m
        eval.Mitigations.ActiveMitigations.Clear();
        var day2 = T0.AddDays(1);
        eval.Reset(day2);
        eval.Evaluate(cfg, Snap(reqs: req), day2.AddMinutes(16));
        Assert.Single(eval.Mitigations.ActiveMitigations);

        // You undo it: you vouched for it, so it now gets 60m
        Assert.NotNull(eval.UndoMitigation(eval.Mitigations.ActiveMitigations[0].MitigationId));
        var day3 = T0.AddDays(2);
        eval.Reset(day3);
        eval.Evaluate(cfg, Snap(reqs: req), day3.AddMinutes(45));
        Assert.Empty(eval.Mitigations.ActiveMitigations);
        eval.Evaluate(cfg, Snap(reqs: req), day3.AddMinutes(61));
        Assert.Single(eval.Mitigations.ActiveMitigations);
        Assert.Equal(1, eval.Mitigations.WakelockHistory["agent.exe"].UserReverts);
    }

    [Fact]
    public void DeferSleepForRecheck_KeepsTheQuietTimeAlreadyObserved()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = NewEval(T0);
        var due = eval.Evaluate(cfg, Snap(), T0.AddMinutes(11));
        Assert.True(due.ShouldTriggerSleepWarning);

        eval.DeferSleepForRecheck(TimeSpan.FromSeconds(20), T0.AddMinutes(11));
        var during = eval.Evaluate(cfg, Snap(), T0.AddMinutes(11).AddSeconds(10));
        Assert.False(during.ShouldTriggerSleepWarning);

        var after = eval.Evaluate(cfg, Snap(), T0.AddMinutes(11).AddSeconds(25));
        Assert.True(after.ShouldTriggerSleepWarning);
    }

    // ---------- Capture devices ----------

    [Fact]
    public void WebcamLeftOpen_WithNoCallTraffic_StopsHoldingAfterTheSilentCaptureCutoff()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = NewEval(T0);
        var cam = new[] { "NVIDIA Broadcast" };

        var early = eval.Evaluate(cfg, Snap(webcam: cam), T0.AddMinutes(10));
        Assert.Equal(HeuristicPhase.ActiveUse, early.Phase);
        Assert.StartsWith("active webcam", early.HoldOrQuietReason);

        var late = eval.Evaluate(cfg, Snap(webcam: cam), T0.AddMinutes(16));
        Assert.NotEqual(HeuristicPhase.ActiveUse, late.Phase);
    }

    [Fact]
    public void WebcamDuringARealCall_KeepsHolding()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = NewEval(T0);

        // Video call traffic far above the idle network floor
        eval.Evaluate(cfg, Snap(webcam: ["Teams"], net: 2500), T0.AddMinutes(1));
        var r = eval.Evaluate(cfg, Snap(webcam: ["Teams"], net: 2500), T0.AddMinutes(40));
        Assert.Equal(HeuristicPhase.ActiveUse, r.Phase);
    }

    // ---------- Lock screen, presentation, low battery ----------

    [Fact]
    public void GameLeftRunningBehindTheLockScreen_DoesNotHoldThePcAwake()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = NewEval(T0);
        var game = new GameDetectionSnapshot(true, false, GameDetectionLayer.KnownGame, "eldenring", "ELDEN RING", "Known game", true, 1234);

        var unlocked = eval.Evaluate(cfg, Snap(game: game, gpu: 60, inputIdle: TimeSpan.FromMinutes(5)), T0.AddMinutes(1));
        Assert.Equal(HeuristicPhase.ActiveUse, unlocked.Phase);

        var locked = eval.Evaluate(cfg, Snap(game: game, gpu: 60, inputIdle: TimeSpan.FromMinutes(6), locked: true), T0.AddMinutes(2));
        Assert.True(locked.IsUnattendedGameFallbackActive);
        Assert.NotEqual(HeuristicPhase.ActiveUse, locked.Phase);
        Assert.NotEqual(HeuristicPhase.BackgroundWork, locked.Phase);
        Assert.Contains("lock screen", locked.GameStatusNote);
    }

    [Fact]
    public void PresentationMode_HoldsEvenWithoutInput()
    {
        var cfg = new HeuristicConfig { StuckDisplayRequestThresholdMinutes = 15 };
        var eval = NewEval(T0);

        var r = eval.Evaluate(cfg, Snap(isFullscreen: true, notificationState: "PresentationMode"), T0.AddMinutes(90));
        Assert.Equal(HeuristicPhase.ActiveUse, r.Phase);
        Assert.Contains("presenting", r.HoldOrQuietReason);
    }

    [Fact]
    public void LowBatterySafety_NeverSleepsThroughAudibleMedia()
    {
        var cfg = new HeuristicConfig { LowBatteryForceSleepPercent = 12 };
        var eval = NewEval(T0);

        var r = eval.Evaluate(cfg, Snap(onBattery: true, batteryPercent: 8, audio: ["vlc"], inputIdle: TimeSpan.FromMinutes(5)), T0.AddMinutes(5));
        Assert.Equal(HeuristicPhase.ActiveUse, r.Phase);
        Assert.False(r.IsLowBatterySafetyOverrideActive);
    }

    [Fact]
    public void LowBatterySafety_StillOverridesAWakelockWhileYouAreAway()
    {
        var cfg = new HeuristicConfig { LowBatteryForceSleepPercent = 12 };
        var eval = NewEval(T0);
        var req = new[] { new ExternalRequestInfo("updater.exe", PowerRequestTypeFlags.System, false) };

        eval.Evaluate(cfg, Snap(onBattery: true, batteryPercent: 8, reqs: req, inputIdle: TimeSpan.FromMinutes(5)), T0.AddMinutes(1));
        var r = eval.Evaluate(cfg, Snap(onBattery: true, batteryPercent: 8, reqs: req, inputIdle: TimeSpan.FromMinutes(8)), T0.AddMinutes(4));
        Assert.True(r.IsLowBatterySafetyOverrideActive);
        Assert.True(r.ShouldTriggerSleepWarning);
    }

    // ---------- Auto-Sleep Guard ----------

    [Fact]
    public void AutoSleep_MicLeftOpenForAnHourWithNoInput_StopsPausingSleep()
    {
        var eval = new AutoSleepEvaluator();
        eval.Reset(T0.AddHours(-3));
        var cfg = new AutoSleepConfig();

        var fresh = eval.Evaluate(cfg, Snap(mic: ["voicemod"], inputIdle: TimeSpan.FromMinutes(20)), T0);
        Assert.NotNull(fresh.SuppressedByReason);

        var stale = eval.Evaluate(cfg, Snap(mic: ["voicemod"], inputIdle: TimeSpan.FromMinutes(61)), T0.AddMinutes(41));
        Assert.Null(stale.SuppressedByReason);
    }

    // ---------- Follow my Windows timers ----------

    [Fact]
    public void FollowWindowsTimers_UsesThePlanTimesAsTheBase_WithoutAConflictBanner()
    {
        var cfg = new HeuristicConfig { FollowWindowsTimers = true, CustomQuietMinutesAc = 60 };
        var eval = NewEval(T0);

        var r = eval.Evaluate(cfg, Snap(osSleepSec: 20 * 60, osDisplaySec: 7 * 60), T0.AddSeconds(30));

        Assert.Equal(TimeSpan.FromMinutes(20), r.QuietTarget); // not the profile's 15m, not the custom 60m
        Assert.Null(r.PowerPlanConflictNote);
        Assert.Contains("Following Windows timers", r.RoutineWindowNote);
        Assert.Contains("displays off after 7m", r.RoutineWindowNote);
    }

    [Fact]
    public void FollowWindowsTimers_TurnsDisplaysOffAtTheWindowsScreenTime()
    {
        var cfg = new HeuristicConfig { FollowWindowsTimers = true };
        var eval = NewEval(T0);
        for (var sec = 30; sec <= 6 * 60 + 30; sec += 30)
        {
            var early = eval.Evaluate(cfg, Snap(osSleepSec: 20 * 60, osDisplaySec: 7 * 60), T0.AddSeconds(sec));
            Assert.False(early.ShouldTurnOffDisplays);
        }

        HeuristicEvaluationResult? r = null;
        for (var sec = 7 * 60; sec <= 8 * 60; sec += 30)
        {
            r = eval.Evaluate(cfg, Snap(osSleepSec: 20 * 60, osDisplaySec: 7 * 60), T0.AddSeconds(sec));
        }

        Assert.True(r!.ShouldTurnOffDisplays);
        Assert.False(r.ShouldTriggerSleepWarning);
    }

    [Fact]
    public void FollowWindowsTimers_WithSleepSetToNever_FallsBackToTheProfile()
    {
        var cfg = new HeuristicConfig { FollowWindowsTimers = true };
        var eval = NewEval(T0);

        var r = eval.Evaluate(cfg, Snap(osSleepSec: 0, osDisplaySec: 10 * 60), T0.AddSeconds(30));

        Assert.Equal(TimeSpan.FromMinutes(15), r.QuietTarget);
        Assert.Contains("Never", r.RoutineWindowNote);
    }

    [Fact]
    public void FollowWindowsTimers_StillAdapts_LockingShortensTheWait()
    {
        var cfg = new HeuristicConfig { FollowWindowsTimers = true };
        var eval = NewEval(T0);

        var r = eval.Evaluate(cfg, Snap(locked: true, osSleepSec: 30 * 60, osDisplaySec: 10 * 60), T0.AddSeconds(30));

        Assert.Equal(TimeSpan.FromMinutes(15), r.QuietTarget);
    }

    [Fact]
    public void WindowsTimersAreIgnoredByDefault()
    {
        var eval = NewEval(T0);

        var r = eval.Evaluate(new HeuristicConfig(), Snap(osSleepSec: 60 * 60, osDisplaySec: 30 * 60), T0.AddSeconds(30));

        Assert.False(new HeuristicConfig().FollowWindowsTimers);
        Assert.Equal(TimeSpan.FromMinutes(15), r.QuietTarget);
        Assert.Null(r.RoutineWindowNote);
    }
}
