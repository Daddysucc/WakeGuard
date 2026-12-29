using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

/// <summary>
/// Multi-hour simulations of how Heuristic Auto-Sleep judges unattended work and wakelocks: long jobs must not be
/// pruned as noise, real idle chatter still must be, and wakelocks are judged by their own process when it can be
/// measured.
/// </summary>
public sealed class HeuristicJudgementTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 20, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

    private static SystemTelemetrySnapshot Snapshot(
        TimeSpan inputIdle,
        double cpu = 2.0,
        double net = 10.0,
        double disk = 0.2,
        IReadOnlyList<ExternalRequestInfo>? reqs = null,
        IReadOnlyDictionary<string, RequestOwnerActivity>? owners = null)
    {
        reqs ??= [];
        return new SystemTelemetrySnapshot(
            SampledUtc: T0,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: net,
            AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: false,
            IsOnBattery: false,
            BatteryPercent: 100,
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
            MaxAudioPeakLevel: 0,
            IsFullscreenAppActive: false,
            FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications",
            HasActiveExternalBlockingRequests: reqs.Count > 0,
            ActiveExternalRequestCallers: reqs.Select(r => r.CallerName).ToList(),
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: 1.5,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: reqs,
            RequestOwnerActivity: owners);
    }

    /// <summary>An hour of quiet idle so every baseline is mature, as on a machine that has run WakeGuard a while.</summary>
    private static (HeuristicAutoSleepEvaluator Eval, HeuristicBaselineTracker Tracker, DateTimeOffset Now) WarmedUp(
        HeuristicConfig cfg)
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);
        var now = T0;
        for (var i = 1; i <= 120; i++)
        {
            now += Tick;
            eval.Evaluate(cfg, Snapshot(TimeSpan.FromMinutes(i / 2.0)), now);
        }

        return (eval, tracker, now);
    }

    [Theory]
    [InlineData("download (network only)", 2.0, 3000.0, 0.2)]
    [InlineData("download writing to disk", 2.0, 3000.0, 3.0)]
    [InlineData("CPU render", 55.0, 10.0, 0.2)]
    public void LongUnattendedJob_HoldsThePcAwakeForHours_InsteadOfBeingPrunedAsNoise(
        string job, double cpu, double net, double disk)
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var (eval, _, now) = WarmedUp(cfg);

        HeuristicEvaluationResult? last = null;
        for (var i = 1; i <= 240; i++)
        {
            now += Tick;
            last = eval.Evaluate(cfg, Snapshot(TimeSpan.FromMinutes(60 + i / 2.0), cpu, net, disk), now);
            Assert.False(last.ShouldTriggerSleepWarning, $"{job}: slept after {i / 2.0} minutes");
        }

        Assert.Equal(HeuristicPhase.BackgroundWork, last!.Phase);
        Assert.DoesNotContain(last.Signals, s => s.Status == SignalReliabilityStatus.Pruned);
    }

    [Fact]
    public void LowLevelIdleChatter_IsStillPruned_SoThePcSleeps()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var (eval, tracker, now) = WarmedUp(cfg);
        eval.Reset(now);

        // A sync agent trickling just above the quiet threshold all night: chatter, not work
        var chatter = tracker.ComputeEffectiveThreshold(HeuristicBaselineTracker.KeyNetworkDown, 2.5) * 1.8;
        var slept = false;
        for (var i = 1; i <= 240 && !slept; i++)
        {
            now += Tick;
            slept = eval.Evaluate(cfg, Snapshot(TimeSpan.FromMinutes(60 + i / 2.0), net: chatter), now).ShouldTriggerSleepWarning;
        }

        Assert.True(slept);
        Assert.True(tracker.GetRecord(HeuristicBaselineTracker.KeyNetworkDown).IsPruned);
    }

    [Fact]
    public void PrunedSignal_StillLetsARealJobThrough()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var (eval, tracker, now) = WarmedUp(cfg);
        eval.Reset(now);

        var threshold = tracker.ComputeEffectiveThreshold(HeuristicBaselineTracker.KeyNetworkDown, 2.5);
        for (var i = 1; i <= 120; i++)
        {
            now += Tick;
            eval.Evaluate(cfg, Snapshot(TimeSpan.FromMinutes(60 + i / 2.0), net: threshold * 1.8), now);
        }
        Assert.True(tracker.GetRecord(HeuristicBaselineTracker.KeyNetworkDown).IsPruned);

        HeuristicEvaluationResult? last = null;
        for (var i = 1; i <= 20; i++)
        {
            now += Tick;
            last = eval.Evaluate(cfg, Snapshot(TimeSpan.FromMinutes(120 + i / 2.0), net: 3000.0), now);
        }

        Assert.Equal(HeuristicPhase.BackgroundWork, last!.Phase);
        Assert.Contains(last.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyNetworkDown && s.IsRelativeSurge);
    }

    private static readonly ExternalRequestInfo ExportRequest = new(
        "exporter.exe", PowerRequestTypeFlags.Execution, false, CallerType.Process, "PROCESS:exporter.exe",
        @"\Device\HarddiskVolume3\Program Files\Exporter\exporter.exe");

    private static IReadOnlyDictionary<string, RequestOwnerActivity> Owner(double cpu, double ioKBps) =>
        new Dictionary<string, RequestOwnerActivity> { ["PROCESS:exporter.exe"] = new(cpu, ioKBps, 1) };

    [Fact]
    public void WakelockWhoseOwnerIsWorking_IsNotStuck_EvenThoughTheMachineLooksQuiet()
    {
        // A light single-thread export: too little load for the CPU signal, but its own process is busy
        var cfg = new HeuristicConfig { StuckRequestThresholdMinutes = 45 };
        var (eval, _, now) = WarmedUp(cfg);

        HeuristicEvaluationResult? last = null;
        for (var i = 1; i <= 180; i++)
        {
            now += Tick;
            last = eval.Evaluate(cfg, Snapshot(TimeSpan.FromMinutes(60 + i / 2.0), reqs: [ExportRequest], owners: Owner(HeuristicAutoSleepEvaluator.GetOwnerBusyCpuThreshold() + 1.0, 0)), now);
        }

        Assert.Empty(eval.Mitigations.ActiveMitigations);
        Assert.Equal(HeuristicPhase.BackgroundWork, last!.Phase);
        Assert.Contains("exporter.exe is still working", last.StuckExternalRequestNote);
    }

    [Fact]
    public void BusyOwnerExemption_EndsAfterThreeHours_SoASpinningProcessCannotHoldForever()
    {
        var cfg = new HeuristicConfig { StuckRequestThresholdMinutes = 45 };
        var (eval, _, now) = WarmedUp(cfg);

        var mitigatedAtMinutes = double.NaN;
        for (var i = 1; i <= 2 * 60 * 5 && double.IsNaN(mitigatedAtMinutes); i++)
        {
            now += Tick;
            eval.Evaluate(cfg, Snapshot(TimeSpan.FromMinutes(60 + i / 2.0), reqs: [ExportRequest], owners: Owner(HeuristicAutoSleepEvaluator.GetOwnerBusyCpuThreshold() + 1.0, 0)), now);
            if (eval.Mitigations.ActiveMitigations.Count > 0)
            {
                mitigatedAtMinutes = i / 2.0;
            }
        }

        // 3h busy exemption, then the usual 45m of whole-system quiet
        Assert.InRange(mitigatedAtMinutes, 180 + 44, 180 + 47);
    }

    [Fact]
    public void WakelockWhoseOwnerIsIdle_IsStuck_EvenWhileOtherWorkKeepsTheMachineBusy()
    {
        var cfg = new HeuristicConfig { StuckRequestThresholdMinutes = 45 };
        var (eval, _, now) = WarmedUp(cfg);

        for (var i = 1; i <= 2 * 50; i++)
        {
            now += Tick;
            // Something else renders at 55% CPU; the wakelock's own process does nothing
            eval.Evaluate(cfg, Snapshot(TimeSpan.FromMinutes(60 + i / 2.0), cpu: 55.0, reqs: [ExportRequest], owners: Owner(0, 0)), now);
        }

        var mitigation = Assert.Single(eval.Mitigations.ActiveMitigations);
        Assert.Equal("PROCESS:exporter.exe", mitigation.CanonicalKey);
    }

    [Fact]
    public void UnmeasurableOwner_FallsBackToWholeSystemActivity()
    {
        var cfg = new HeuristicConfig { StuckRequestThresholdMinutes = 45 };
        var (eval, _, now) = WarmedUp(cfg);

        for (var i = 1; i <= 2 * 50; i++)
        {
            now += Tick;
            // No owner sample (driver / protected process) and the machine is busy: not judged stuck
            eval.Evaluate(cfg, Snapshot(TimeSpan.FromMinutes(60 + i / 2.0), cpu: 55.0, reqs: [ExportRequest]), now);
        }

        Assert.Empty(eval.Mitigations.ActiveMitigations);
    }

    [Fact]
    public void Probe_DoesNotReMitigate_AWakelockHeldWhileTheUserIsAtThePc()
    {
        var cfg = new HeuristicConfig { StuckRequestThresholdMinutes = 45, MitigationTtlHours = 24, MitigationProbeWindowMinutes = 15 };
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        var req = new[] { new ExternalRequestInfo("stuck-svc", PowerRequestTypeFlags.System, false, CallerType.Service, "SERVICE:stuck-svc", "stuck-svc") };

        eval.Evaluate(cfg, Snapshot(TimeSpan.FromMinutes(15), reqs: req), T0.AddMinutes(46));
        Assert.Single(eval.Mitigations.ActiveMitigations);

        // TTL expires while the user is working: probe starts, and holding the request now is normal
        eval.Evaluate(cfg, Snapshot(TimeSpan.FromSeconds(3), reqs: req), T0.AddHours(24).AddMinutes(46));
        var during = eval.Evaluate(cfg, Snapshot(TimeSpan.FromSeconds(3), reqs: req), T0.AddHours(24).AddMinutes(50));

        Assert.DoesNotContain(during.MitigationEvents!, e => e.EventKind == HeuristicMitigationEventKind.ProbeReMitigated);
        Assert.Equal(MitigationState.Probing, eval.Mitigations.ActiveMitigations[0].State);
    }

    [Theory]
    [InlineData(CallerType.Process, @"\Device\HarddiskVolume3\Program Files\LGHUB\lghub_agent.exe", "lghub_agent", null)]
    [InlineData(CallerType.Service, @"\Device\HarddiskVolume3\Windows\System32\svchost.exe (wuauserv)", "svchost", "wuauserv")]
    [InlineData(CallerType.Service, "wuauserv", null, "wuauserv")]
    public void RequestOwnerResolver_FindsTheProcessOrService(CallerType type, string raw, string? image, string? service)
    {
        var owner = RequestOwnerResolver.Resolve(type, raw);
        Assert.NotNull(owner);
        Assert.Equal(image, owner.ImageName);
        Assert.Equal(service, owner.ServiceName);
    }

    [Fact]
    public void RequestOwnerResolver_DriversHaveNoProcess()
    {
        Assert.Null(RequestOwnerResolver.Resolve(CallerType.Driver, "NVIDIA High Definition Audio (HDAUDIO\\FUNC_01)"));
    }

    [Fact]
    public void LauncherTask_IsOnDemand_Elevated_AndRunsAtNormalPriority()
    {
        var xml = TaskSchedulerService.BuildLauncherTaskXml("S-1-5-21-1-2-3-1001", @"C:\Program Files\WakeGuard\WakeGuard.exe");

        Assert.DoesNotContain("LogonTrigger", xml);
        Assert.DoesNotContain("<Arguments>", xml);
        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", xml);
        Assert.Contains("<LogonType>InteractiveToken</LogonType>", xml);
        Assert.Contains("<Priority>5</Priority>", xml);

        var status = TaskSchedulerService.ParseTaskXml(xml);
        Assert.True(status.MatchesExecutable(@"C:\Program Files\WakeGuard\WakeGuard.exe"));
        Assert.True(status.RunsWithHighestPrivileges);

        Assert.Contains("<Priority>5</Priority>", TaskSchedulerService.BuildTaskXml("PC\\User", @"C:\Program Files\WakeGuard\WakeGuard.exe"));
    }
}
