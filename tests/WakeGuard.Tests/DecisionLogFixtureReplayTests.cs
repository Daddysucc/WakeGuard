using System.Text;
using System.Text.Json;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;
using Xunit.Abstractions;

namespace WakeGuard.Tests;

public sealed class DecisionLogFixtureReplayTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 22, 0, 0, TimeSpan.Zero);

    private static HeuristicConfig BalancedConfig() => new()
    {
        Sensitivity = HeuristicSensitivity.Balanced,
        SleepAction = PowerCompletionAction.Sleep,
        PreSleepWarningSeconds = 30,
        FollowWindowsTimers = false,
        EnableGpuSignal = true,
        EnableDiskIoSignal = true,
        EnableTemporarySystemMitigations = true,
        MitigationTtlHours = 4,
        MitigationProbeWindowMinutes = 10,
        StuckRequestThresholdMinutes = 15,
        DownWeightStuckNonAllowedRequests = true,
        AllowDisplayOffDuringBackgroundWork = true,
        TurnOffDisplaysBeforeSleep = true
    };

    private static HeuristicBaselineState WarmState(DateTimeOffset at)
    {
        var tracker = new HeuristicBaselineTracker(null, at);
        var notes = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            var t = at.AddMinutes(-40 + i);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, 3.0, 2.5, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyGpu, 2.0, 2.5, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkDown, 10.0, 2.5, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkUp, 3.0, 2.5, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyDiskIo, 0.8, 2.5, 1.0, false, t, notes);
        }
        return tracker.State;
    }

    private static SystemTelemetrySnapshot Snap(
        DateTimeOffset at,
        TimeSpan idle,
        double cpu = 2.0,
        double gpu = 1.5,
        double gpuEncode = 0.0,
        double gpuCompute = 0.0,
        double disk = 0.09,
        double netDown = 8.0,
        double netUp = 2.0,
        IReadOnlyList<ExternalRequestInfo>? externalRequests = null,
        IReadOnlyDictionary<string, RequestOwnerActivity>? ownerActivity = null,
        DisplayState displayState = DisplayState.On,
        DateTimeOffset? resourceSampledUtc = null) =>
        new(
            SampledUtc: at,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: netDown + netUp,
            AdapterNetworkKBps: new Dictionary<string, double> { ["Ethernet"] = netDown + netUp },
            HasBattery: false,
            IsOnBattery: false,
            BatteryPercent: null,
            RunningProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            RawLastInputIdle: idle,
            KeyboardIdle: idle,
            MouseIdle: idle,
            ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false,
            CursorX: 100,
            CursorY: 100,
            LastCursorDeltaPx: 25,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: [],
            MaxAudioPeakLevel: 0.0,
            IsFullscreenAppActive: false,
            FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications",
            HasActiveExternalBlockingRequests: externalRequests is { Count: > 0 },
            ActiveExternalRequestCallers: externalRequests?.Select(r => r.CallerName).ToList() ?? [],
            ActivePowerPlanGuid: PowerBroadcastConstants.SchemeBalanced,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: externalRequests ?? [],
            NetworkUploadKBps: netUp,
            NetworkDownloadKBps: netDown,
            GpuComputePercent: gpuCompute,
            GpuVideoEncodePercent: gpuEncode,
            DisplayPowerState: displayState,
            RequestOwnerActivity: ownerActivity,
            ResourceSampledUtc: resourceSampledUtc);

    private static string SerializeJsonl(IEnumerable<DecisionLogEntry> entries)
    {
        var sb = new StringBuilder();
        foreach (var e in entries)
        {
            sb.AppendLine(DecisionLog.SerializeEntry(e));
        }
        return sb.ToString();
    }

    [Fact]
    public void DiskSpike80MBpsFor4s_StaysBounded_DecaysUnder25s_ZeroFalseHold()
    {
        var entries = new List<DecisionLogEntry>();
        // 1 Hz fixture: 20s quiet, 4s 80 MB/s NVMe spike, then 15m at 0.09 MB/s
        for (var s = 0; s < 15 * 60; s++)
        {
            var at = T0.AddSeconds(s);
            var disk = s is >= 20 and < 24 ? 80.0 : 0.09;
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(at, TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(s), disk: disk)));
        }

        var report = DecisionReplay.RunJsonl(SerializeJsonl(entries), BalancedConfig(), WarmState(T0));

        // Also measure exact post-spike decay time below ReleaseThreshold
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(WarmState(T0), T0));
        eval.Reset(T0);
        var cfg = BalancedConfig();
        double peakScore = 0;
        double peakDiskScore = 0;
        int? decaySec = null;
        for (var s = 0; s < 60; s++)
        {
            var at = T0.AddSeconds(s);
            var disk = s is >= 20 and < 24 ? 80.0 : 0.09;
            var res = eval.Evaluate(cfg, Snap(at, TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(s), disk: disk), at);
            peakScore = Math.Max(peakScore, res.CompositeWorkScore);
            var ds = res.Signals.First(x => x.SignalKey == HeuristicBaselineTracker.KeyDiskIo).ActivityScore;
            peakDiskScore = Math.Max(peakDiskScore, ds);
            if (s >= 24 && decaySec is null && res.CompositeWorkScore < res.ReleaseThreshold)
            {
                decaySec = s - 24;
            }
        }

        output.WriteLine($"DiskSpike80MBps: MaxComposite={report.MaxCompositeWorkScore:F3}, MaxSignal={report.MaxSingleSignalScore:F3}, PeakDisk={peakDiskScore:F3}, DecayBelowRelease={decaySec}s, WorkHoldMin={report.WorkHoldMinutes:F2}, Sleeps={report.Sleeps}");

        Assert.InRange(report.MaxCompositeWorkScore, 0.0, 1.0);
        Assert.InRange(report.MaxSingleSignalScore, 0.0, 1.0);
        Assert.Equal(0.0, report.WorkHoldMinutes);
        Assert.NotNull(decaySec);
        Assert.True(decaySec < 25, $"Expected decay below ReleaseThreshold in < 25s, got {decaySec}s");
        Assert.Equal(1, report.Sleeps);
    }

    [Fact]
    public void StaleCached30sPdhSampleAt1Hz_DoesNotInflateDiskOrGpuEma()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(WarmState(T0), T0));
        eval.Reset(T0);
        var cfg = BalancedConfig();

        // First fresh PDH sample at 0.09 MB/s, 1% GPU
        var r0 = eval.Evaluate(cfg, Snap(T0, TimeSpan.FromMinutes(3), disk: 0.09, gpu: 1.0, resourceSampledUtc: T0), T0);
        var initialDisk = r0.Signals.First(s => s.SignalKey == HeuristicBaselineTracker.KeyDiskIo).ActivityScore;
        Assert.Equal(0.0, initialDisk);

        // Next fresh sample at t=30s reports a transient 12 MB/s disk reading and 30% GPU
        var sampleTs = T0.AddSeconds(30);
        var rSpike = eval.Evaluate(cfg, Snap(sampleTs, TimeSpan.FromMinutes(3.5), disk: 12.0, gpu: 30.0, resourceSampledUtc: sampleTs), sampleTs);
        var spikeDisk = rSpike.Signals.First(s => s.SignalKey == HeuristicBaselineTracker.KeyDiskIo).ActivityScore;
        var spikeGpu = rSpike.Signals.First(s => s.SignalKey == HeuristicBaselineTracker.KeyGpu).ActivityScore;

        // Replay the exact same cached ResourceSampledUtc 29 times at 1 Hz: EMA must NOT move
        for (var i = 1; i <= 29; i++)
        {
            var at = sampleTs.AddSeconds(i);
            var rStale = eval.Evaluate(cfg, Snap(at, TimeSpan.FromMinutes(3.5).Add(TimeSpan.FromSeconds(i)), disk: 12.0, gpu: 30.0, resourceSampledUtc: sampleTs), at);
            Assert.Equal(spikeDisk, rStale.Signals.First(s => s.SignalKey == HeuristicBaselineTracker.KeyDiskIo).ActivityScore);
            Assert.Equal(spikeGpu, rStale.Signals.First(s => s.SignalKey == HeuristicBaselineTracker.KeyGpu).ActivityScore);
        }

        // Next fresh sample at t=60s returns to quiet -> decays cleanly
        var freshQuiet = sampleTs.AddSeconds(30);
        var rQuiet = eval.Evaluate(cfg, Snap(freshQuiet, TimeSpan.FromMinutes(4), disk: 0.09, gpu: 1.0, resourceSampledUtc: freshQuiet), freshQuiet);
        Assert.True(rQuiet.Signals.First(s => s.SignalKey == HeuristicBaselineTracker.KeyDiskIo).ActivityScore < spikeDisk);
        Assert.True(rQuiet.Signals.First(s => s.SignalKey == HeuristicBaselineTracker.KeyGpu).ActivityScore < spikeGpu);
    }

    [Fact]
    public void Single30sTrayPdhDiskSpike_DoesNotTriggerFalseHold_WhileTwoConsecutiveSamplesConfirm()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(WarmState(T0), T0));
        eval.Reset(T0);
        var cfgConservative = BalancedConfig();
        cfgConservative.Sensitivity = HeuristicSensitivity.Conservative; // lowest hold threshold (0.38)

        // Establish quiet baseline at t=0
        var lastPdhTs = T0;
        eval.Evaluate(cfgConservative, Snap(T0, TimeSpan.FromMinutes(3), disk: 0.09, resourceSampledUtc: lastPdhTs), T0);

        // Single 30s tray PDH sample at 10.8 MB/s (e.g., 4s x 80 MB/s spike averaged into 30s window), polled at 3s tray cadence
        var spikeTs = T0.AddSeconds(30);
        var spikeRes = eval.Evaluate(cfgConservative, Snap(spikeTs, TimeSpan.FromMinutes(3.5), disk: 10.8, resourceSampledUtc: spikeTs), spikeTs);
        output.WriteLine($"Single30sSpike (Conservative): Composite={spikeRes.CompositeWorkScore:F3}, Hold={spikeRes.HoldThreshold:F2}, Phase={spikeRes.Phase}");
        Assert.True(spikeRes.CompositeWorkScore < spikeRes.HoldThreshold,
            $"Single 30s PDH spike should stay below Conservative HoldThreshold ({spikeRes.HoldThreshold:F2}), got {spikeRes.CompositeWorkScore:F3}");
        Assert.NotEqual(HeuristicPhase.BackgroundWork, spikeRes.Phase);

        // Replay cached stale reading for 27s at 3s tray cadence -> still no false hold
        for (var s = 3; s <= 27; s += 3)
        {
            var at = spikeTs.AddSeconds(s);
            var r = eval.Evaluate(cfgConservative, Snap(at, TimeSpan.FromMinutes(3.5).Add(TimeSpan.FromSeconds(s)), disk: 10.8, resourceSampledUtc: spikeTs), at);
            Assert.NotEqual(HeuristicPhase.BackgroundWork, r.Phase);
        }

        // Next fresh 30s PDH sample returns to quiet -> decays cleanly
        var quietTs = spikeTs.AddSeconds(30);
        var quietRes = eval.Evaluate(cfgConservative, Snap(quietTs, TimeSpan.FromMinutes(4), disk: 0.09, resourceSampledUtc: quietTs), quietTs);
        Assert.True(quietRes.CompositeWorkScore < spikeRes.CompositeWorkScore);

        // Balanced (0.45): two consecutive fresh 30s PDH samples at 10.8 MB/s confirm real sustained disk work at t=60s
        var cfgBalanced = BalancedConfig();
        var evalSustained = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(WarmState(T0), T0));
        evalSustained.Reset(T0);
        evalSustained.Evaluate(cfgBalanced, Snap(T0, TimeSpan.FromMinutes(3), disk: 0.09, resourceSampledUtc: T0), T0);
        evalSustained.Evaluate(cfgBalanced, Snap(T0.AddSeconds(30), TimeSpan.FromMinutes(3.5), disk: 10.8, resourceSampledUtc: T0.AddSeconds(30)), T0.AddSeconds(30));
        var secondSample = evalSustained.Evaluate(cfgBalanced, Snap(T0.AddSeconds(60), TimeSpan.FromMinutes(4), disk: 10.8, resourceSampledUtc: T0.AddSeconds(60)), T0.AddSeconds(60));
        output.WriteLine($"TwoConsecutive30sSamples (Balanced): Composite={secondSample.CompositeWorkScore:F3}, Hold={secondSample.HoldThreshold:F2}, Phase={secondSample.Phase}");
        Assert.True(secondSample.CompositeWorkScore >= secondSample.HoldThreshold,
            $"Two consecutive 30s PDH work samples should hold ({secondSample.HoldThreshold:F2}), got {secondSample.CompositeWorkScore:F3}");
        Assert.Equal(HeuristicPhase.BackgroundWork, secondSample.Phase);

        // Responsive (0.52): sustained 10.8 MB/s confirms BackgroundWork by sample #3 (t=90s), well inside 5m quiet window
        var cfgResponsive = BalancedConfig();
        cfgResponsive.Sensitivity = HeuristicSensitivity.Responsive;
        var evalResp = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(WarmState(T0), T0));
        evalResp.Reset(T0);
        evalResp.Evaluate(cfgResponsive, Snap(T0, TimeSpan.FromMinutes(3), disk: 0.09, resourceSampledUtc: T0), T0);
        evalResp.Evaluate(cfgResponsive, Snap(T0.AddSeconds(30), TimeSpan.FromMinutes(3.5), disk: 10.8, resourceSampledUtc: T0.AddSeconds(30)), T0.AddSeconds(30));
        evalResp.Evaluate(cfgResponsive, Snap(T0.AddSeconds(60), TimeSpan.FromMinutes(4), disk: 10.8, resourceSampledUtc: T0.AddSeconds(60)), T0.AddSeconds(60));
        var thirdSample = evalResp.Evaluate(cfgResponsive, Snap(T0.AddSeconds(90), TimeSpan.FromMinutes(4.5), disk: 10.8, resourceSampledUtc: T0.AddSeconds(90)), T0.AddSeconds(90));
        output.WriteLine($"ThreeConsecutive30sSamples (Responsive): Composite={thirdSample.CompositeWorkScore:F3}, Hold={thirdSample.HoldThreshold:F2}, Phase={thirdSample.Phase}");
        Assert.True(thirdSample.CompositeWorkScore >= thirdSample.HoldThreshold,
            $"Three consecutive 30s PDH work samples should hold on Responsive ({thirdSample.HoldThreshold:F2}), got {thirdSample.CompositeWorkScore:F3}");
        Assert.Equal(HeuristicPhase.BackgroundWork, thirdSample.Phase);
    }

    [Fact]
    public void Periodic3sBurstsEvery45s_SleepOnSchedule_WhileSustainedDownloadAndGpuEncode_HoldPromptlyAndSnapPostJob()
    {
        var cfg = BalancedConfig();

        // Part A: Periodic 3s 20 MB/s disk bursts every 45s -> sleep on schedule with 0 false holds
        var burstEntries = new List<DecisionLogEntry>();
        for (var s = 0; s < 20 * 60; s++)
        {
            var at = T0.AddSeconds(s);
            var isBurst = (s % 45) is >= 10 and < 13;
            burstEntries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(at, TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(s), disk: isBurst ? 20.0 : 0.09)));
        }
        var burstReport = DecisionReplay.Run(burstEntries, cfg, WarmState(T0));
        output.WriteLine($"Periodic3sBursts: MaxComp={burstReport.MaxCompositeWorkScore:F3}, WorkHoldMin={burstReport.WorkHoldMinutes:F2}, Sleeps={burstReport.Sleeps}, Premature={burstReport.PrematureSleeps}");
        Assert.Equal(0.0, burstReport.WorkHoldMinutes);
        Assert.Equal(1, burstReport.Sleeps);
        Assert.Equal(0, burstReport.PrematureSleeps);

        // Part A2: Verify 45 MB/s 3s bursts actually land above quiet edge on evaluated ticks (non-zero score)
        // AND stay attenuated below HoldThreshold (0.45) by median/continuity math
        var burst45Entries = new List<DecisionLogEntry>();
        for (var s = 0; s < 20 * 60; s++)
        {
            var at = T0.AddSeconds(s);
            var isBurst = (s % 45) is >= 10 and < 13;
            burst45Entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(at, TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(s), disk: isBurst ? 45.0 : 0.09)));
        }
        var burst45Report = DecisionReplay.Run(burst45Entries, cfg, WarmState(T0));
        output.WriteLine($"Periodic3sBursts45: MaxComp={burst45Report.MaxCompositeWorkScore:F3}, MaxSignal={burst45Report.MaxSingleSignalScore:F3}, WorkHoldMin={burst45Report.WorkHoldMinutes:F2}, Sleeps={burst45Report.Sleeps}");
        Assert.True(burst45Report.MaxSingleSignalScore > 0.05, "Expected 45 MB/s 3s bursts to produce measurable signal score before attenuation.");
        Assert.Equal(0.0, burst45Report.WorkHoldMinutes);
        Assert.Equal(1, burst45Report.Sleeps);

        // Part B: Sustained 4.0 MB/s disk download (8 minutes) -> prompt hold (<= 45s), holds full job, sleeps after completion
        var dlStart = T0.AddSeconds(30);
        var dlEnd = dlStart.AddMinutes(8);
        var dlEntries = new List<DecisionLogEntry>();
        for (var s = 0; s < 20 * 60; s += 5)
        {
            var at = T0.AddSeconds(s);
            var downloading = at >= dlStart && at < dlEnd;
            dlEntries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(
                at, TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(s),
                disk: downloading ? 4.0 : 0.09,
                netDown: downloading ? 4096.0 : 8.0)));
        }
        var dlReport = DecisionReplay.Run(dlEntries, cfg, WarmState(T0));
        Assert.NotNull(dlReport.FirstWorkHoldUtc);
        var dlLatencySec = (dlReport.FirstWorkHoldUtc!.Value - dlStart).TotalSeconds;
        output.WriteLine($"SustainedDownload (tau_attack=35s): HoldLatency={dlLatencySec:F0}s, WorkHoldMin={dlReport.WorkHoldMinutes:F1}m, Sleeps={dlReport.Sleeps}");
        Assert.True(dlLatencySec <= 45, $"Expected download hold within 45s, got {dlLatencySec}s");
        Assert.Equal(1, dlReport.Sleeps);
        Assert.True(dlReport.SleepTimesUtc[0] > dlEnd, "Must not sleep before download completes");

        // Part C: Sustained 45% GPU video encode (8 minutes) -> prompt hold (<= 45s) & sleeps cleanly after completion
        var encStart = T0.AddSeconds(30);
        var encEnd = encStart.AddMinutes(8);
        var encEntries = new List<DecisionLogEntry>();
        for (var s = 0; s < 20 * 60; s += 5)
        {
            var at = T0.AddSeconds(s);
            var encoding = at >= encStart && at < encEnd;
            encEntries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(
                at, TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(s),
                gpu: encoding ? 45.0 : 1.5,
                gpuEncode: encoding ? 45.0 : 0.0)));
        }
        var encReport = DecisionReplay.Run(encEntries, cfg, WarmState(T0));
        Assert.NotNull(encReport.FirstWorkHoldUtc);
        var encLatencySec = (encReport.FirstWorkHoldUtc!.Value - encStart).TotalSeconds;
        output.WriteLine($"SustainedGpuEncode (tau_attack=30s): HoldLatency={encLatencySec:F0}s, WorkHoldMin={encReport.WorkHoldMinutes:F1}m, Sleeps={encReport.Sleeps}");
        Assert.True(encLatencySec <= 45, $"Expected encode hold within 45s, got {encLatencySec}s");
        Assert.Equal(1, encReport.Sleeps);
        Assert.True(encReport.SleepTimesUtc[0] > encEnd, "Must not sleep before encode completes");
    }

    [Fact]
    public void MitigatedCaller_ScoresZeroAtPcAndAway_NormalizesProcessName_AndDefersOvernightProbeWithCleanReconciliation()
    {
        // Canonical process name resolution strips NT device path
        Assert.Equal("vivaldi.exe", OverrideManagementService.ResolveTargetRawName(
            CallerType.Process, "vivaldi.exe", @"\Device\HarddiskVolume3\Apps\vivaldi.exe"));
        Assert.Equal("Realtek Audio", OverrideManagementService.ResolveTargetRawName(
            CallerType.Driver, "Realtek Audio", "Realtek Audio"));

        var mitState = new HeuristicMitigationStoreState();
        mitState.ActiveMitigations.Add(new TemporaryMitigationRecord
        {
            MitigationId = "sr_test",
            Kind = MitigationKind.TemporaryRequestOverride,
            State = MitigationState.Active,
            TargetName = "vivaldi.exe",
            CanonicalKey = "process:vivaldi.exe",
            RawTargetName = "vivaldi.exe",
            CallerType = CallerType.Process,
            MitigatedRequestFlags = PowerRequestTypeFlags.System,
            CreatedUtc = T0,
            ExpiresUtc = T0.AddHours(4),
            HadUserReturnSinceCreation = false
        });

        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(WarmState(T0), T0), mitState);
        var cfg = BalancedConfig();
        var req = new ExternalRequestInfo(
            "vivaldi.exe", PowerRequestTypeFlags.System, false,
            CallerType.Process, "process:vivaldi.exe",
            @"\Device\HarddiskVolume3\Apps\vivaldi.exe", "Playing audio");

        // 1. ActiveUse: mitigated caller must score 0.00 / weight 0.00 ("Temporarily overridden")
        var activeRes = eval.Evaluate(cfg, Snap(T0.AddMinutes(1), TimeSpan.FromSeconds(5), externalRequests: [req]), T0.AddMinutes(1));
        var activeWl = Assert.Single(activeRes.Signals, s => s.SignalKey == "ExternalSystemReq");
        Assert.Equal(0.0, activeWl.ActivityScore);
        Assert.Equal(0.0, activeWl.ReliabilityWeight);
        Assert.Contains("Temporarily overridden", activeWl.ReasonText);

        // Note: interactive tick above happened before absence, reset HadUserReturnSinceCreation for overnight absence test
        mitState.ActiveMitigations[0].HadUserReturnSinceCreation = false;

        // 2. Away phase (even with ~1% owner CPU): mitigated caller evaluated FIRST and scores 0.00 / weight 0.00
        var busyOwner = new Dictionary<string, RequestOwnerActivity>(StringComparer.OrdinalIgnoreCase)
        {
            ["process:vivaldi.exe"] = new(1.2, 50.0, 1)
        };
        var awayRes = eval.Evaluate(cfg, Snap(T0.AddMinutes(35), TimeSpan.FromMinutes(35), externalRequests: [req], ownerActivity: busyOwner), T0.AddMinutes(35));
        var awayWl = Assert.Single(awayRes.Signals, s => s.SignalKey == "ExternalSystemReq");
        Assert.Equal(0.0, awayWl.ActivityScore);
        Assert.Equal(0.0, awayWl.ReliabilityWeight);
        Assert.Contains("Temporarily overridden", awayWl.ReasonText);

        // 3. Even after evening PC use (HadUserReturnSinceCreation == true), 8h continuous overnight absence past 4h TTL
        //    must STILL defer the probe (no 3 AM re-hold) until the next interactive return.
        mitState.ActiveMitigations[0].HadUserReturnSinceCreation = true;
        var overnightRes = eval.Evaluate(cfg, Snap(T0.AddHours(8), TimeSpan.FromHours(8), externalRequests: [req]), T0.AddHours(8));
        Assert.Equal(MitigationState.Active, mitState.ActiveMitigations[0].State);
        Assert.True(mitState.ActiveMitigations[0].ProbeDeferredOvernight);
        Assert.DoesNotContain(overnightRes.MitigationEvents ?? [], e => e.EventKind == HeuristicMitigationEventKind.ProbeStarted);

        // 4. Interactive user return immediately transitions deferred mitigation to Probing (reverts temporary override)
        var returnRes = eval.Evaluate(cfg, Snap(T0.AddHours(8).AddMinutes(1), TimeSpan.FromSeconds(2), externalRequests: [req]), T0.AddHours(8).AddMinutes(1));
        Assert.Equal(MitigationState.Probing, mitState.ActiveMitigations[0].State);
        Assert.False(mitState.ActiveMitigations[0].ProbeDeferredOvernight);
        Assert.Contains(returnRes.MitigationEvents ?? [], e => e.EventKind == HeuristicMitigationEventKind.ProbeStarted);

        // 5. Startup reconciliation after crash/power-loss reverts persisted ProbeDeferredOvernight override
        using var db = new TempDatabaseFixture();
        var profPath = Path.Combine(Path.GetTempPath(), $"wg-phaseC-rec-{Guid.NewGuid():N}.json");
        try
        {
            var configStore = new SleepControlConfigStore(db.Store, new UserLearnedProfileStore(profPath));
            var crashState = new HeuristicMitigationStoreState();
            crashState.ActiveMitigations.Add(new TemporaryMitigationRecord
            {
                MitigationId = "sr_crash",
                Kind = MitigationKind.TemporaryRequestOverride,
                State = MitigationState.Active,
                TargetName = "vivaldi.exe",
                CanonicalKey = "process:vivaldi.exe",
                RawTargetName = "vivaldi.exe",
                CallerType = CallerType.Process,
                MitigatedRequestFlags = PowerRequestTypeFlags.System,
                CreatedUtc = T0,
                ExpiresUtc = T0.AddHours(12), // not even overdue by wall clock, but marked ProbeDeferredOvernight
                ProbeDeferredOvernight = true
            });
            configStore.SaveHeuristicMitigations(crashState, T0);
            configStore.Save(new SleepControlSettings { Mode = SleepControlMode.Heuristic }, T0);

            var fakeMit = new RecordingMitigationController();
            using (var coord = new SleepControlCoordinator(
                configStore, db.Store, new DummyTelemetry(), new DummyPowerController(),
                () => [], () => null, mitigationController: fakeMit, initialNowUtc: T0.AddHours(1)))
            {
                Assert.Contains("vivaldi.exe", fakeMit.RemovedOverrides);
                Assert.Empty(coord.GetActiveRequestMitigations());
            }

            // 5b. Startup reconciliation also clears an overdue crashed Probing mitigation even before ExpiresUtc
            var probingCrashState = new HeuristicMitigationStoreState();
            probingCrashState.ActiveMitigations.Add(new TemporaryMitigationRecord
            {
                MitigationId = "sr_probe_crash",
                Kind = MitigationKind.TemporaryRequestOverride,
                State = MitigationState.Probing,
                TargetName = "probe.exe",
                CanonicalKey = "process:probe.exe",
                RawTargetName = "probe.exe",
                CallerType = CallerType.Process,
                MitigatedRequestFlags = PowerRequestTypeFlags.System,
                CreatedUtc = T0,
                ExpiresUtc = T0.AddHours(12),
                ProbeStartedUtc = T0.AddMinutes(10),
                ProbeEndsUtc = T0.AddMinutes(25)
            });
            configStore.SaveHeuristicMitigations(probingCrashState, T0);
            var fakeMitProbe = new RecordingMitigationController();
            using (var coordProbe = new SleepControlCoordinator(
                configStore, db.Store, new DummyTelemetry(), new DummyPowerController(),
                () => [], () => null, mitigationController: fakeMitProbe, initialNowUtc: T0.AddHours(1)))
            {
                Assert.Contains("probe.exe", fakeMitProbe.RemovedOverrides);
                Assert.Empty(coordProbe.GetActiveRequestMitigations());
            }

            // 6. Clean Dispose reverts active temporary OS override
            var disposeState = new HeuristicMitigationStoreState();
            disposeState.ActiveMitigations.Add(new TemporaryMitigationRecord
            {
                MitigationId = "sr_disp",
                Kind = MitigationKind.TemporaryRequestOverride,
                State = MitigationState.Active,
                TargetName = "app.exe",
                CanonicalKey = "process:app.exe",
                RawTargetName = "app.exe",
                CallerType = CallerType.Process,
                MitigatedRequestFlags = PowerRequestTypeFlags.System,
                CreatedUtc = T0,
                ExpiresUtc = T0.AddHours(12)
            });
            configStore.SaveHeuristicMitigations(disposeState, T0);
            var fakeMit2 = new RecordingMitigationController();
            var coord2 = new SleepControlCoordinator(
                configStore, db.Store, new DummyTelemetry(), new DummyPowerController(),
                () => [], () => null, mitigationController: fakeMit2, initialNowUtc: T0.AddMinutes(5));
            coord2.Dispose();
            Assert.Contains("app.exe", fakeMit2.RemovedOverrides);
        }
        finally
        {
            try { if (File.Exists(profPath)) File.Delete(profPath); } catch { }
            try { if (File.Exists(profPath + ".bak")) File.Delete(profPath + ".bak"); } catch { }
        }
    }

    [Fact]
    public void AdaptiveCadence_StepsUpBeforePreSleepCountdown_AndMouseJitterAccuracyHoldsAt3sAnd5s()
    {
        var baseEval = new HeuristicEvaluationResult(
            HeuristicPhase.QuietObservation, false, false, false, 0.1, 0.45, 0.27,
            TimeSpan.FromMinutes(9.8), TimeSpan.FromMinutes(10), null, TimeSpan.FromSeconds(12),
            false, 100, "Quiet", "quiet", null, null, [], []);
        var state = new SleepControlLiveState(
            Mode: SleepControlMode.Heuristic,
            Settings: new SleepControlSettings { Mode = SleepControlMode.Heuristic },
            Telemetry: Snap(T0, TimeSpan.FromMinutes(9.8)),
            KeepAwakeEval: null,
            AutoSleepEval: null,
            HeuristicEval: baseEval,
            ExecutionStateSummary: "ES_CONTINUOUS",
            IsShutdownBlockActive: false,
            ShutdownBlockReason: null,
            LastCommandText: string.Empty,
            KeepAwakeTechnicalDetails: string.Empty,
            AutoSleepTechnicalDetails: string.Empty,
            HeuristicTechnicalDetails: string.Empty);
        Assert.Equal(TimeSpan.FromSeconds(1), TickCadence.Next(state, liveUi: false));

        // KeepAwake steps up from 10s to 1s during the final 15s countdown window
        var keepAwakeState = state with
        {
            Mode = SleepControlMode.KeepAwake,
            HeuristicEval = null,
            KeepAwakeEval = new KeepAwakeEvaluationResult(false, TimeSpan.FromSeconds(10), [], "Active", "Timer")
        };
        Assert.Equal(TimeSpan.FromSeconds(1), TickCadence.Next(keepAwakeState, liveUi: false));
        Assert.Equal(TimeSpan.FromSeconds(10), TickCadence.Next(keepAwakeState with
        {
            KeepAwakeEval = new KeepAwakeEvaluationResult(false, TimeSpan.FromSeconds(120), [], "Active", "Timer")
        }, liveUi: false));

        // DisplayState.Off with HasExternalMonitor = false must NOT trigger a false laptopUndocked CleanExit
        var topoEval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(WarmState(T0), T0));
        topoEval.Reset(T0);
        var cfgTopo = BalancedConfig();
        var onExt = Snap(T0.AddSeconds(5), TimeSpan.FromMinutes(1), displayState: DisplayState.On) with { HasExternalMonitor = true };
        topoEval.Evaluate(cfgTopo, onExt, T0.AddSeconds(5));
        var offDrop = Snap(T0.AddSeconds(15), TimeSpan.FromMinutes(1.2), displayState: DisplayState.Off) with { HasExternalMonitor = false };
        var offRes = topoEval.Evaluate(cfgTopo, offDrop, T0.AddSeconds(15));
        Assert.NotEqual(DepartureTransitionKind.CleanExit, offRes.DepartureTransition);

        // Mouse jitter tolerance at 3s and 5s polling intervals
        int ax = 100, ay = 100, px = 100, py = 100;
        var jitter = InputIdleFilter.EvaluateCursorAndInput(106, 105, tolerancePx: 12, false, false, true, ref ax, ref ay, ref px, ref py);
        Assert.True(jitter.IgnoredAsJitter);
        Assert.False(jitter.IsMouseActivity);

        var realMove = InputIdleFilter.EvaluateCursorAndInput(120, 100, tolerancePx: 12, false, false, true, ref ax, ref ay, ref px, ref py);
        Assert.False(realMove.IgnoredAsJitter);
        Assert.True(realMove.IsMouseActivity);
    }

    private sealed class RecordingMitigationController : ISystemMitigationController
    {
        public List<string> RemovedOverrides { get; } = [];
        public Task<PowerCommandResult> ApplyTemporaryRequestOverrideAsync(CallerType callerType, string rawName, PowerRequestTypeFlags flags, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PowerCommandResult(true, "set"));
        public Task<PowerCommandResult> RemoveTemporaryRequestOverrideAsync(CallerType callerType, string rawName, PowerRequestTypeFlags restoreFlags = PowerRequestTypeFlags.None, CancellationToken cancellationToken = default)
        {
            RemovedOverrides.Add(rawName);
            return Task.FromResult(new PowerCommandResult(true, "remove"));
        }
        public Task<PowerCommandResult> ApplyTemporaryDisableDeviceWakeAsync(string deviceName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PowerCommandResult(true, "disable-dev"));
        public Task<PowerCommandResult> RestoreDeviceWakeAsync(string deviceName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PowerCommandResult(true, "restore-dev"));
        public Task<PowerCommandResult> ApplyTemporaryDisableTaskWakeAsync(string taskPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PowerCommandResult(true, "disable-task"));
        public Task<PowerCommandResult> RestoreTaskWakeAsync(string taskPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PowerCommandResult(true, "restore-task"));
    }

    private sealed class DummyTelemetry : ISystemTelemetryProvider
    {
        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx, bool pollXInput, bool includeProcesses, bool pollAudioPlayback,
            bool pollFullscreen, bool pollSystemResources, IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan, bool pollGameDetection = false, GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75, bool pollRemoteSession = false) =>
            Snap(T0, TimeSpan.Zero);
        public IReadOnlyList<string> GetNetworkAdapterNames() => [];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class DummyPowerController : ISystemPowerController
    {
        public string CurrentExecutionStateSummary => "ES_CONTINUOUS";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;
        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason) => new(true, "noop");
        public PowerCommandResult ClearKeepAwakeHold() => new(true, "noop");
        public PowerCommandResult TurnOffDisplays() => new(true, "noop");
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action) => new(true, "noop");
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) => Task.FromResult(new PowerCommandResult(true, "noop"));
        public void Dispose() { }
    }
}
