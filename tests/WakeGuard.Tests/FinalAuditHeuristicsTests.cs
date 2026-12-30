using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class FinalAuditHeuristicsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 30, 14, 0, 0, TimeSpan.Zero);

    private static HeuristicBaselineTracker CreateWarmTracker(DateTimeOffset now)
    {
        var tracker = new HeuristicBaselineTracker(null, now);
        var notes = new List<string>();
        for (var i = 0; i < 30; i++)
        {
            var t = now.AddMinutes(-30 + i);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, 2.0, 2.5, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyGpu, 2.0, 2.5, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkDown, 15.0, 2.5, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkUp, 5.0, 2.5, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyDiskIo, 0.5, 2.5, 1.0, false, t, notes);
        }
        return tracker;
    }

    private static SystemTelemetrySnapshot Snap(
        DateTimeOffset sampledUtc,
        TimeSpan? idle = null,
        double cpu = 1.5,
        double gpu = 1.5,
        double gpu3D = 0.0,
        double gpuCompute = 0.0,
        double gpuEncode = 0.0,
        double gpuDecode = 0.0,
        bool gpuAvail = true,
        double disk = 0.2,
        bool diskAvail = true,
        double totalNet = 0.0,
        double netDown = 0.0,
        double netUp = 0.0,
        string? topNetProc = null,
        IReadOnlyList<string>? audioApps = null,
        double maxAudioPeak = 0.0,
        IReadOnlyList<ExternalRequestInfo>? externalReqs = null,
        string? foregroundApp = "notepad.exe")
    {
        var inputIdle = idle ?? TimeSpan.FromMinutes(10);
        return new SystemTelemetrySnapshot(
            SampledUtc: sampledUtc,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: totalNet,
            AdapterNetworkKBps: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            HasBattery: false,
            IsOnBattery: false,
            BatteryPercent: null,
            RunningProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            RawLastInputIdle: inputIdle,
            KeyboardIdle: inputIdle,
            MouseIdle: inputIdle,
            ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false,
            CursorX: 100,
            CursorY: 100,
            LastCursorDeltaPx: 0,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: audioApps ?? [],
            MaxAudioPeakLevel: maxAudioPeak,
            IsFullscreenAppActive: false,
            FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications",
            HasActiveExternalBlockingRequests: externalReqs is { Count: > 0 },
            ActiveExternalRequestCallers: externalReqs?.Select(r => r.CallerName).ToList() ?? [],
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: gpuAvail,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: diskAvail,
            ExternalRequests: externalReqs,
            ForegroundAppName: foregroundApp,
            NetworkUploadKBps: netUp,
            NetworkDownloadKBps: netDown,
            TopNetworkProcessName: topNetProc,
            TopNetworkKBps: totalNet > 0 ? totalNet : Math.Max(netDown, netUp),
            Gpu3DPercent: gpu3D,
            GpuComputePercent: gpuCompute,
            GpuVideoDecodePercent: gpuDecode,
            GpuVideoEncodePercent: gpuEncode);
    }

    [Fact]
    public void Reset_ClearPendingSleepOutcome_ClearsSnapshotsWhileDefaultPreservesForResume()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Responsive };

        // 1. Default Reset(t) preserves _lastSleepExecutedUtc / _lastHibernateUtc for BeginPostWakeObservation
        var trackerPreserve = CreateWarmTracker(T0);
        var evalPreserve = new HeuristicAutoSleepEvaluator(trackerPreserve);
        evalPreserve.Reset(T0);
        evalPreserve.NoteSleepExecuted(T0, hibernated: true);
        evalPreserve.Reset(T0);
        evalPreserve.BeginPostWakeObservation(null, T0.AddMinutes(5), cfg);
        Assert.True(trackerPreserve.GetHibernateCaution(T0.AddMinutes(5)) > 0.0);

        // 2. Reset(t, clearPendingSleepOutcome: true) clears pending sleep/hibernate/app snapshots
        var trackerClear = CreateWarmTracker(T0);
        var evalClear = new HeuristicAutoSleepEvaluator(trackerClear);
        evalClear.Reset(T0);
        evalClear.Evaluate(cfg, Snap(T0, idle: TimeSpan.FromMinutes(10), foregroundApp: "blender.exe"), T0);
        evalClear.NoteSleepExecuted(T0, hibernated: true);
        evalClear.Reset(T0, clearPendingSleepOutcome: true);
        evalClear.BeginPostWakeObservation(null, T0.AddMinutes(5), cfg);
        var afterWake = evalClear.Evaluate(cfg, Snap(T0.AddMinutes(5).AddSeconds(30), idle: TimeSpan.Zero, foregroundApp: "blender.exe"), T0.AddMinutes(5).AddSeconds(30));

        Assert.Equal(0.0, trackerClear.GetHibernateCaution(T0.AddMinutes(6)));
        Assert.Equal(0.0, trackerClear.GetAppPatienceMinutes("blender", T0.AddMinutes(6)));
        Assert.Equal(0.0, afterWake.SessionExtraPatienceMinutes);
    }

    [Fact]
    public void StaleSplitNetworkWithZeroTotal_DoesNotHoldSleepOrCorroborateOrDetectStreamHost()
    {
        var tracker = CreateWarmTracker(T0);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Responsive };
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        var netReq = new ExternalRequestInfo("srvnet", PowerRequestTypeFlags.System, false, CallerType.Driver, "DRIVER:srvnet", "srvnet");
        var res = eval.Evaluate(
            cfg,
            Snap(
                T0.AddSeconds(10),
                idle: TimeSpan.FromMinutes(10),
                totalNet: 0.0,
                netDown: 800.0,
                netUp: 600.0,
                topNetProc: "sunshine.exe",
                externalReqs: [netReq]),
            T0.AddSeconds(10));

        Assert.NotEqual(HeuristicPhase.BackgroundWork, res.Phase);
        Assert.NotEqual(HeuristicPhase.ActiveUse, res.Phase);
        var downScore = res.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyNetworkDown);
        var upScore = res.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyNetworkUp);
        Assert.Equal(0.0, downScore.EffectiveContribution);
        Assert.Equal(0.0, upScore.EffectiveContribution);
        Assert.DoesNotContain("sunshine", res.RdpStatusNote ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void NonFiniteMaxAudioPeakLevel_FiltersStandaloneAudiodgAndTreatsStreamAsSilent(double badPeak)
    {
        var tracker = CreateWarmTracker(T0);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Responsive };
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        var audioReq = new ExternalRequestInfo(
            "Audio Stream",
            PowerRequestTypeFlags.System,
            false,
            CallerType.Driver,
            "DRIVER:audio",
            "Legacy Kernel Caller",
            Reason: "An audio stream is currently in use.");

        var res = eval.Evaluate(
            cfg,
            Snap(
                T0.AddSeconds(10),
                idle: TimeSpan.FromMinutes(10),
                audioApps: ["audiodg.exe"],
                maxAudioPeak: badPeak,
                externalReqs: [audioReq]),
            T0.AddSeconds(10));

        // Standalone audiodg must be filtered out when peak is non-finite (treated as 0.0)
        Assert.NotEqual(HeuristicPhase.ActiveUse, res.Phase);
        // Must use the shorter 10m silent-audio cutoff rather than the 45m normal wakelock cutoff
        Assert.Contains("silent-audio", res.StuckExternalRequestNote ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void NonFiniteGpuTelemetry_NeverRendersNaNOrPoisonsScore(double badGpu)
    {
        var tracker = CreateWarmTracker(T0);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        var res = eval.Evaluate(
            cfg,
            Snap(
                T0.AddSeconds(10),
                idle: TimeSpan.FromMinutes(10),
                gpu: badGpu,
                gpu3D: badGpu,
                gpuCompute: badGpu,
                gpuEncode: badGpu,
                gpuDecode: badGpu,
                gpuAvail: true),
            T0.AddSeconds(10));

        var gpuRow = res.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyGpu);
        Assert.DoesNotContain("NaN", gpuRow.CurrentReadingText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Infinity", gpuRow.CurrentReadingText, StringComparison.OrdinalIgnoreCase);
        Assert.True(double.IsFinite(gpuRow.ActivityScore));
        Assert.True(double.IsFinite(gpuRow.EffectiveContribution));
        Assert.True(double.IsFinite(res.CompositeWorkScore));
    }

    [Fact]
    public void UnflaggedForwardGapOverOneHour_AndShortSuspendGap_ResetQuietTimers()
    {
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Responsive, // 5m quiet target
            StuckRequestThresholdMinutes = 45
        };

        // 1. Un-flagged forward jump > 1 hour (65m) must reset instead of triggering instant sleep
        var evalGap = new HeuristicAutoSleepEvaluator(CreateWarmTracker(T0));
        evalGap.Reset(T0);
        var stuckReq = new ExternalRequestInfo("leaky.exe", PowerRequestTypeFlags.System, false, CallerType.Process, "PROCESS:leaky.exe", "leaky.exe");
        evalGap.Evaluate(cfg, Snap(T0.AddSeconds(10), idle: TimeSpan.FromMinutes(10), externalReqs: [stuckReq]), T0.AddSeconds(10));
        var afterGap = evalGap.Evaluate(cfg, Snap(T0.AddMinutes(66), idle: TimeSpan.FromMinutes(10), externalReqs: [stuckReq]), T0.AddMinutes(66));
        Assert.False(afterGap.ShouldTriggerSleepWarning);
        Assert.Empty(afterGap.ActiveMitigations!);
        Assert.True(afterGap.QuietElapsed < TimeSpan.FromSeconds(10));

        // 2. Explicit NotifySystemSuspending followed by a short 45s gap must also reset quiet timers
        var evalSusp = new HeuristicAutoSleepEvaluator(CreateWarmTracker(T0));
        evalSusp.Reset(T0);
        evalSusp.Evaluate(cfg, Snap(T0.AddMinutes(1), idle: TimeSpan.FromMinutes(10)), T0.AddMinutes(1));
        evalSusp.Evaluate(cfg, Snap(T0.AddMinutes(4), idle: TimeSpan.FromMinutes(10)), T0.AddMinutes(4));
        evalSusp.NotifySystemSuspending();
        var afterShortSuspend = evalSusp.Evaluate(cfg, Snap(T0.AddMinutes(4).AddSeconds(45), idle: TimeSpan.FromMinutes(10)), T0.AddMinutes(4).AddSeconds(45));
        Assert.False(afterShortSuspend.ShouldTriggerSleepWarning);
        Assert.True(afterShortSuspend.QuietElapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void HeuristicHistoryRecorder_ClearPending_DropsUnflushedSample()
    {
        using var db = new TempDatabaseFixture();
        var recorder = new HeuristicHistoryRecorder(db.Store) { KeepLiveEdgeCurrent = false };

        var evalResult = new HeuristicEvaluationResult(
            HeuristicPhase.BackgroundWork, true, false, false, 0.8, 0.45, 0.27,
            TimeSpan.Zero, TimeSpan.FromMinutes(10), null, null, false, 100,
            "summary", "busy", null, null, [], []);

        recorder.Observe(evalResult, isHolding: true, T0);
        recorder.ClearPending();
        // Advance to next minute: pre-clear sample must NOT be flushed
        recorder.Observe(evalResult with { CompositeWorkScore = 0.1, Phase = HeuristicPhase.QuietObservation }, isHolding: false, T0.AddMinutes(1));
        recorder.Observe(evalResult with { CompositeWorkScore = 0.05, Phase = HeuristicPhase.QuietObservation }, isHolding: false, T0.AddMinutes(2));

        var history = db.Store.GetHeuristicHistory(T0.AddMinutes(-1), T0.AddMinutes(3));
        Assert.DoesNotContain(history, p => p.MinuteUtc == T0);
        Assert.Contains(history, p => p.MinuteUtc == T0.AddMinutes(1));
    }

    [Fact]
    public void LockedOrIgnoredSnapshots_ReturnIndependentCopies()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        tracker.SuppressGameLearning("testgame.exe", T0);
        tracker.State.WakelockPosteriors["PROCESS:app.exe:SystemSleep"] = new WakelockPosteriorRecord
        {
            CallerKey = "PROCESS:app.exe",
            CallerName = "app.exe",
            CallerClass = CallerType.Process,
            Scope = WakelockRequestScope.SystemSleep,
            AutoIgnoreSuppressedByUndo = true,
            LastUpdatedUtc = T0
        };
        tracker.State.UndoneAdjustments.Add(new UndoneAdjustmentRecord
        {
            Key = "wait:AppSleepPatience:notepad",
            Kind = LearnedAdjustmentKind.AppSleepPatience,
            Subject = "notepad",
            PlainSummary = "Sleep wait adjustment undone",
            UndoneAtUtc = T0
        });

        var items = tracker.GetLockedOrIgnoredItemsFromBaseline();
        var keys = tracker.GetSuppressedWakelockKeys();

        Assert.Equal(2, items.Count);
        Assert.Contains("PROCESS:app.exe:SystemSleep", keys);
        Assert.Contains("PROCESS:app.exe", keys);

        // Mutating underlying state after snapshot must not affect previously returned snapshots
        tracker.State.UndoneAdjustments.Clear();
        tracker.State.WakelockPosteriors.Clear();
        Assert.Equal(2, items.Count);
        Assert.Contains("PROCESS:app.exe:SystemSleep", keys);
    }
}
