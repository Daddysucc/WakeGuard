using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class Phase2ABaselineAndScoringTests
{
    private static readonly DateTimeOffset T0 = new(2026, 4, 6, 14, 0, 0, TimeSpan.Zero);

    private static SystemTelemetrySnapshot Snap(
        DateTimeOffset at,
        TimeSpan inputIdle,
        double cpu = 1.5,
        double gpu = 1.0,
        double netDown = 8.0,
        double netUp = 2.0,
        double disk = 0.2,
        bool hasBattery = true,
        bool onBattery = false,
        bool? hasExternalMonitor = true) =>
        new(
            SampledUtc: at,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: netDown + netUp,
            AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: hasBattery,
            IsOnBattery: onBattery,
            BatteryPercent: 85,
            RunningProcessNames: new HashSet<string>(),
            RawLastInputIdle: inputIdle,
            KeyboardIdle: inputIdle,
            MouseIdle: inputIdle,
            ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false,
            CursorX: 0,
            CursorY: 0,
            LastCursorDeltaPx: 0,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: [],
            MaxAudioPeakLevel: 0.0,
            IsFullscreenAppActive: false,
            FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications",
            HasActiveExternalBlockingRequests: false,
            ActiveExternalRequestCallers: [],
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: [],
            NetworkUploadKBps: netUp,
            NetworkDownloadKBps: netDown,
            HasExternalMonitor: hasExternalMonitor);

    [Fact]
    public void PowerSourceBaselines_AcAndBatteryRemainIsolated()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var events = new List<string>();

        // Higher quiet CPU floor on AC vs lower quiet CPU floor on Battery
        for (var m = 1; m <= 25; m++)
        {
            tracker.ObserveQuietSample(
                HeuristicBaselineTracker.KeyCpu, 12.0, 2.5, 1.0, false, T0.AddMinutes(m), events,
                BaselinePowerContext.Ac, PhysicalDisplayContext.ExternalMonitorConnected);
            tracker.ObserveQuietSample(
                HeuristicBaselineTracker.KeyCpu, 1.5, 2.5, 1.0, false, T0.AddMinutes(m), events,
                BaselinePowerContext.Battery, PhysicalDisplayContext.ExternalMonitorConnected);
        }

        var acRec = tracker.GetRecord(HeuristicBaselineTracker.KeyCpu, BaselinePowerContext.Ac, PhysicalDisplayContext.ExternalMonitorConnected);
        var batRec = tracker.GetRecord(HeuristicBaselineTracker.KeyCpu, BaselinePowerContext.Battery, PhysicalDisplayContext.ExternalMonitorConnected);

        Assert.True(acRec.MedianP50 > 5.0, $"AC P50={acRec.MedianP50:F2}");
        Assert.True(batRec.MedianP50 < 2.5, $"Battery P50={batRec.MedianP50:F2}");
        Assert.NotEqual(acRec.UpperP85, batRec.UpperP85);

        // Evaluator tracks active power context cleanly
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0.AddMinutes(30));
        eval.Evaluate(cfg, Snap(T0.AddMinutes(30), TimeSpan.FromMinutes(10), onBattery: false, hasExternalMonitor: true), T0.AddMinutes(30));
        Assert.Equal(BaselinePowerContext.Ac, eval.ActivePowerContext);

        eval.Evaluate(cfg, Snap(T0.AddMinutes(31), TimeSpan.FromMinutes(10), onBattery: true, hasExternalMonitor: true), T0.AddMinutes(31));
        Assert.Equal(BaselinePowerContext.Battery, eval.ActivePowerContext);
    }

    [Fact]
    public void PhysicalDisplayContext_UnifiesAcBaselineAcrossDockingAndFreezesDuringDisplayOff()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var events = new List<string>();

        for (var m = 1; m <= 25; m++)
        {
            tracker.ObserveQuietSample(
                HeuristicBaselineTracker.KeyGpu, 14.0, 2.5, 1.0, false, T0.AddMinutes(m), events,
                BaselinePowerContext.Ac, PhysicalDisplayContext.ExternalMonitorConnected);
            tracker.ObserveQuietSample(
                HeuristicBaselineTracker.KeyCpu, 3.0, 2.5, 1.0, false, T0.AddMinutes(m), events,
                BaselinePowerContext.Ac, PhysicalDisplayContext.ExternalMonitorConnected);
            tracker.ObserveQuietSample(
                HeuristicBaselineTracker.KeyNetworkDown, 12.0, 2.5, 1.0, false, T0.AddMinutes(m), events,
                BaselinePowerContext.Ac, PhysicalDisplayContext.ExternalMonitorConnected);
            tracker.ObserveQuietSample(
                HeuristicBaselineTracker.KeyNetworkUp, 4.0, 2.5, 1.0, false, T0.AddMinutes(m), events,
                BaselinePowerContext.Ac, PhysicalDisplayContext.ExternalMonitorConnected);
            tracker.ObserveQuietSample(
                HeuristicBaselineTracker.KeyDiskIo, 0.8, 2.5, 1.0, false, T0.AddMinutes(m), events,
                BaselinePowerContext.Ac, PhysicalDisplayContext.ExternalMonitorConnected);
        }

        var extGpu = tracker.GetRecord(HeuristicBaselineTracker.KeyGpu, BaselinePowerContext.Ac, PhysicalDisplayContext.ExternalMonitorConnected);
        var intGpu = tracker.GetRecord(HeuristicBaselineTracker.KeyGpu, BaselinePowerContext.Ac, PhysicalDisplayContext.InternalPanelOnly);
        Assert.Same(extGpu, intGpu);
        Assert.Equal(100, tracker.GetBaselineMaturityPercent([HeuristicBaselineTracker.KeyCpu, HeuristicBaselineTracker.KeyGpu], BaselinePowerContext.Ac, PhysicalDisplayContext.InternalPanelOnly));

        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0.AddMinutes(30));
        eval.Evaluate(cfg, Snap(T0.AddMinutes(30), TimeSpan.FromMinutes(10), hasExternalMonitor: true), T0.AddMinutes(30));
        Assert.Equal(PhysicalDisplayContext.ExternalMonitorConnected, eval.ActiveDisplayContext);

        // DisplayPort sleep drop (DisplayState.Off + HasExternalMonitor=false/null) keeps latched topology
        eval.Evaluate(cfg, Snap(T0.AddMinutes(31), TimeSpan.FromMinutes(11), hasExternalMonitor: false) with { DisplayPowerState = DisplayState.Off }, T0.AddMinutes(31));
        Assert.Equal(PhysicalDisplayContext.ExternalMonitorConnected, eval.ActiveDisplayContext);

        // Genuine undock while display is On updates ActiveDisplayContext without resetting baseline maturity
        var undockedEval = eval.Evaluate(cfg, Snap(T0.AddMinutes(32), TimeSpan.FromMinutes(12), hasExternalMonitor: false) with { DisplayPowerState = DisplayState.On }, T0.AddMinutes(32));
        Assert.Equal(PhysicalDisplayContext.InternalPanelOnly, eval.ActiveDisplayContext);
        Assert.Equal(100, undockedEval.BaselineMaturityPercent);
    }

    [Fact]
    public void SplitNetwork_ScoresUploadAndDownloadIndependently_AndPrunesIndependently()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);

        // Sustained Upload (e.g. cloud backup / media upload 500 KB/s) with quiet Download (5 KB/s)
        HeuristicEvaluationResult? uploadRes = null;
        for (var s = 0; s <= 150; s += 30)
        {
            uploadRes = eval.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromMinutes(10), netDown: 5.0, netUp: 500.0), T0.AddSeconds(s));
        }

        var upRow = uploadRes!.Signals.Single(x => x.SignalKey == HeuristicBaselineTracker.KeyNetworkUp);
        var downRow = uploadRes.Signals.Single(x => x.SignalKey == HeuristicBaselineTracker.KeyNetworkDown);
        Assert.True(uploadRes.ShouldHoldSystemAwake);
        Assert.True(upRow.EffectiveContribution > 0.5, $"NetworkUp contrib={upRow.EffectiveContribution}");
        Assert.Equal(0.0, downRow.EffectiveContribution);

        // Prune noisy NetworkDown chatter -> must NOT prune or blind NetworkUp
        var chatterDown = eval.Tracker.ComputeEffectiveThreshold(HeuristicBaselineTracker.KeyNetworkDown, 2.5) * 1.8;
        var pruneEval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        pruneEval.Reset(T0);
        for (var i = 1; i <= 120; i++)
        {
            pruneEval.Evaluate(cfg, Snap(T0.AddSeconds(i * 30), TimeSpan.FromMinutes(10 + i / 2.0), netDown: chatterDown, netUp: 2.0), T0.AddSeconds(i * 30));
        }

        Assert.True(pruneEval.Tracker.GetRecord(HeuristicBaselineTracker.KeyNetworkDown).IsPruned);
        Assert.False(pruneEval.Tracker.GetRecord(HeuristicBaselineTracker.KeyNetworkUp).IsPruned);
    }

    [Fact]
    public void FloorToEdgeDeadband_PreventsRazorThinCpuMarginFromHoldingOnMicroNoise()
    {
        var state = new HeuristicBaselineState { CreatedUtc = T0, LastSavedUtc = T0 };
        state.Signals[HeuristicBaselineTracker.KeyCpu] = new SignalBaselineRecord
        {
            SignalKey = HeuristicBaselineTracker.KeyCpu,
            MedianP50 = 4.7,
            UpperP85 = 5.4,
            MadSpread = 0.5,
            QuietSampleMinutes = 60.0,
            ReliabilityWeight = 1.0,
            LastUpdatedUtc = T0
        };
        var tracker = new HeuristicBaselineTracker(state, T0);

        // Deadband guarantees effective edge >= floor + 3.0% (>= 7.7%)
        Assert.True(tracker.GetEffectiveEdge(HeuristicBaselineTracker.KeyCpu) >= 7.7);

        // Quiet updates must also never compress UpperP85 below MedianP50 + 3.0%
        var events = new List<string>();
        for (var m = 1; m <= 10; m++)
        {
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, 4.7, 2.5, 1.0, false, T0.AddMinutes(m), events);
        }
        Assert.True(tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).UpperP85 >= tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).MedianP50 + 3.0 - 1e-6);

        // Routine 8.2% CPU micro-noise must stay well below HoldThreshold
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0.AddMinutes(11));
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced }; // HoldThreshold = 0.65
        HeuristicEvaluationResult? res = null;
        for (var s = 0; s <= 90; s += 15)
        {
            res = eval.Evaluate(cfg, Snap(T0.AddMinutes(11).AddSeconds(s), TimeSpan.FromMinutes(10), cpu: 8.2), T0.AddMinutes(11).AddSeconds(s));
        }
        Assert.False(res!.ShouldHoldSystemAwake);
        Assert.True(res.CompositeWorkScore < 0.25, $"Expected low noise score < 0.25, got {res.CompositeWorkScore:F2}");
    }

    [Fact]
    public void PerSignalEmaTau_MatchesConfiguredConstantsAndReactsAtExpectedRates()
    {
        Assert.Equal(30.0, HeuristicAutoSleepEvaluator.GetSignalSmoothingTauSeconds(HeuristicBaselineTracker.KeyCpu));
        Assert.Equal(30.0, HeuristicAutoSleepEvaluator.GetSignalSmoothingTauSeconds(HeuristicBaselineTracker.KeyGpu));
        Assert.Equal(35.0, HeuristicAutoSleepEvaluator.GetSignalSmoothingTauSeconds(HeuristicBaselineTracker.KeyDiskIo));
        Assert.Equal(35.0, HeuristicAutoSleepEvaluator.GetSignalSmoothingTauSeconds(HeuristicBaselineTracker.KeyNetworkDown));
        Assert.Equal(35.0, HeuristicAutoSleepEvaluator.GetSignalSmoothingTauSeconds(HeuristicBaselineTracker.KeyNetworkUp));
        Assert.Equal(18.0, HeuristicAutoSleepEvaluator.ReleaseTauSeconds);

        // After a uniform 30s step from 0 -> 100%, faster CPU (tau=30s) reacts >= slower NetDown (tau=35s)
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        eval.Reset(T0);
        eval.Evaluate(cfg, Snap(T0, TimeSpan.FromMinutes(10), cpu: 0, netDown: 0, disk: 0), T0);
        var step = eval.Evaluate(cfg, Snap(T0.AddSeconds(30), TimeSpan.FromMinutes(10), cpu: 100, netDown: 100, disk: 100), T0.AddSeconds(30));

        var cpuRatio = step.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyCpu).ActivityScore;
        var netRatio = step.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyNetworkDown).ActivityScore;
        Assert.True(cpuRatio >= netRatio, $"CPU faster EMA expected: cpuRatio={cpuRatio:F2}, netRatio={netRatio:F2}");
    }

    [Fact]
    public void ContinuousRoutineMultiplier_IsSmoothBoundedMonotonic_WithoutCliffs()
    {
        double prev = HeuristicBaselineTracker.ComputeRoutineMultiplier(0.0, 0.0, 60.0);
        Assert.Equal(0.65, prev, 4);

        for (var i = 1; i <= 100; i++)
        {
            var r = i / 100.0;
            var cur = HeuristicBaselineTracker.ComputeRoutineMultiplier(r, 0.0, 60.0);
            Assert.InRange(cur, 0.65, 1.25);
            Assert.True(cur >= prev - 1e-12, $"Non-monotonic at ratio {r:0.00}: {prev:F4} -> {cur:F4}");
            Assert.True(cur - prev <= 0.025, $"Cliff jump detected at ratio {r:0.00}: {prev:F4} -> {cur:F4}");
            prev = cur;
        }

        Assert.Equal(1.25, prev, 4);
    }

    [Fact]
    public void UnattendedJobBurstBridgeAndPostJobSnapping_HandleBriefPausesAndSnapCleanly()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Conservative }; // 15m base AC
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);

        // Run unattended CPU job for 6.5 minutes (>= PostJobMinWorkDuration = 5 min; first tick primes EMA past blip grace)
        eval.Evaluate(cfg, Snap(T0, TimeSpan.FromMinutes(15), cpu: 65.0), T0);
        for (var s = 30; s <= 390; s += 30)
        {
            var r = eval.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromMinutes(15), cpu: 65.0), T0.AddSeconds(s));
            Assert.Equal(HeuristicPhase.BackgroundWork, r.Phase);
        }

        // Brief pause: CPU drops cleanly to idle floor and triggers the 50s burst bridge (holds BackgroundWork), then resumes
        var t = T0.AddSeconds(390);
        HeuristicEvaluationResult? bridgeHold = null;
        for (var i = 1; i <= 4; i++)
        {
            t = t.AddSeconds(30);
            var candidate = eval.Evaluate(cfg, Snap(t, TimeSpan.FromMinutes(17), cpu: 1.5), t);
            if (candidate.HoldOrQuietReason.Contains("Bridging", StringComparison.OrdinalIgnoreCase))
            {
                bridgeHold = candidate;
                break;
            }
        }
        Assert.NotNull(bridgeHold);
        Assert.Equal(HeuristicPhase.BackgroundWork, bridgeHold!.Phase);
        Assert.True(bridgeHold.ShouldHoldSystemAwake);

        // Job bursts back up -> remains seamlessly in BackgroundWork without resetting job progress
        t = t.AddSeconds(15);
        var resumedWork = eval.Evaluate(cfg, Snap(t, TimeSpan.FromMinutes(18), cpu: 65.0), t);
        Assert.Equal(HeuristicPhase.BackgroundWork, resumedWork.Phase);

        // Now job completes cleanly: hold quiet until burst bridge (50s) + post-job confirm (75s) pass
        HeuristicEvaluationResult? postJob = null;
        for (var i = 1; i <= 10; i++)
        {
            t = t.AddSeconds(20);
            postJob = eval.Evaluate(cfg, Snap(t, TimeSpan.FromMinutes(20), cpu: 1.5), t);
            if (postJob.IsPostJobCooldownActive)
            {
                break;
            }
        }

        Assert.NotNull(postJob);
        Assert.Equal(HeuristicPhase.QuietObservation, postJob!.Phase);
        Assert.True(postJob.IsPostJobCooldownActive);
        Assert.Equal(TimeSpan.FromMinutes(HeuristicAutoSleepEvaluator.PostJobSnapCooldownMinutesAc), postJob.QuietTarget);

        // Battery snap target is 2.0m for >= 5m unattended job on battery
        var batEval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        batEval.Reset(T0);
        for (var s = 0; s <= 360; s += 30)
        {
            batEval.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromMinutes(15), cpu: 65.0, onBattery: true), T0.AddSeconds(s));
        }
        HeuristicEvaluationResult? batPost = null;
        for (var i = 1; i <= 12; i++)
        {
            var at = T0.AddSeconds(360 + i * 20);
            batPost = batEval.Evaluate(cfg, Snap(at, TimeSpan.FromMinutes(20), cpu: 1.5, onBattery: true), at);
            if (batPost.IsPostJobCooldownActive)
            {
                break;
            }
        }
        Assert.NotNull(batPost);
        Assert.True(batPost!.IsPostJobCooldownActive);
        Assert.Equal(TimeSpan.FromMinutes(HeuristicAutoSleepEvaluator.PostJobSnapCooldownMinutesBattery), batPost.QuietTarget);

        // Short job (< 5 min) must NOT trigger post-job snap cooldown
        var shortEval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        shortEval.Reset(T0);
        for (var s = 0; s <= 120; s += 30)
        {
            shortEval.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromMinutes(15), cpu: 65.0), T0.AddSeconds(s));
        }
        HeuristicEvaluationResult? shortPost = null;
        for (var i = 1; i <= 12; i++)
        {
            var at = T0.AddSeconds(120 + i * 20);
            shortPost = shortEval.Evaluate(cfg, Snap(at, TimeSpan.FromMinutes(20), cpu: 1.5), at);
        }
        Assert.False(shortPost!.IsPostJobCooldownActive);
        Assert.True(shortPost.QuietTarget >= TimeSpan.FromMinutes(10.0));
    }
}
