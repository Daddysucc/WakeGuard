using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class HeuristicMitigationAndGhostWakeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 16, 0, 0, TimeSpan.Zero);

    private sealed class FakeTelemetryProvider : ISystemTelemetryProvider
    {
        public double CpuPercent { get; set; } = 2.0;
        public double GpuPercent { get; set; } = 1.5;
        public double TotalNetworkKBps { get; set; } = 10.0;
        public double DiskIoMBps { get; set; } = 0.2;
        public TimeSpan KeyboardIdle { get; set; } = TimeSpan.FromMinutes(15);
        public TimeSpan MouseIdle { get; set; } = TimeSpan.FromMinutes(15);
        public TimeSpan ControllerIdle { get; set; } = TimeSpan.MaxValue;
        public bool HasConnectedController { get; set; }
        public List<string> AudibleAudioApps { get; set; } = [];
        public bool IsFullscreenAppActive { get; set; }

        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx,
            bool pollXInput,
            bool includeProcesses,
            bool pollAudioPlayback,
            bool pollFullscreen,
            bool pollSystemResources,
            IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan,
            bool pollGameDetection = false,
            GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75,
            bool pollRemoteSession = false)
        {
            var raw = KeyboardIdle < MouseIdle ? KeyboardIdle : MouseIdle;
            var callers = activeExternalRequests.Select(r => r.CallerName).ToList();
            return new SystemTelemetrySnapshot(
                SampledUtc: DateTimeOffset.UtcNow,
                CpuUsagePercent: CpuPercent,
                TotalNetworkKBps: TotalNetworkKBps,
                AdapterNetworkKBps: new Dictionary<string, double>(),
                HasBattery: false,
                IsOnBattery: false,
                BatteryPercent: 100,
                RunningProcessNames: new HashSet<string>(),
                RawLastInputIdle: raw,
                KeyboardIdle: KeyboardIdle,
                MouseIdle: MouseIdle,
                ControllerIdle: pollXInput ? ControllerIdle : TimeSpan.MaxValue,
                HasConnectedController: pollXInput && HasConnectedController,
                CursorX: 100,
                CursorY: 100,
                LastCursorDeltaPx: 0,
                LastMouseMoveIgnoredAsJitter: false,
                ActiveAudioPlaybackApps: pollAudioPlayback ? AudibleAudioApps.ToList() : [],
                MaxAudioPeakLevel: pollAudioPlayback && AudibleAudioApps.Count > 0 ? 0.3 : 0,
                IsFullscreenAppActive: pollFullscreen && IsFullscreenAppActive,
                FullscreenAppName: pollFullscreen && IsFullscreenAppActive ? "video-app" : null,
                UserNotificationStateText: IsFullscreenAppActive ? "RunningD3DFullScreen" : "AcceptsNotifications",
                HasActiveExternalBlockingRequests: callers.Count > 0,
                ActiveExternalRequestCallers: callers,
                ActivePowerPlanGuid: activePlan?.SchemeGuid,
                ActivePowerPlanName: activePlan?.SchemeName ?? "Balanced",
                GpuUsagePercent: pollSystemResources ? GpuPercent : 0,
                IsGpuTelemetryAvailable: pollSystemResources,
                DiskIoMBps: pollSystemResources ? DiskIoMBps : 0,
                IsDiskTelemetryAvailable: pollSystemResources,
                ExternalRequests: activeExternalRequests);
        }

        public IReadOnlyList<string> GetNetworkAdapterNames() => [];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class FakePowerController : ISystemPowerController
    {
        public string CurrentExecutionStateSummary { get; private set; } = "ES_CONTINUOUS (None)";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;

        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason)
        {
            CurrentExecutionStateSummary = blockSleep ? "ES_CONTINUOUS | ES_SYSTEM_REQUIRED" : "ES_CONTINUOUS";
            return new PowerCommandResult(true, $"FAKE_Hold({CurrentExecutionStateSummary})");
        }

        public PowerCommandResult ClearKeepAwakeHold()
        {
            CurrentExecutionStateSummary = "ES_CONTINUOUS (None)";
            return new PowerCommandResult(true, "FAKE_ClearHold");
        }

        public PowerCommandResult TurnOffDisplays() => new(true, "FAKE_DisplayOff");
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action) => new(true, $"FAKE_{action}");
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, $"FAKE_Plan({schemeGuid:D})"));
        public void Dispose() { }
    }

    private sealed class FakeMitigationController : ISystemMitigationController
    {
        public List<(CallerType Type, string Raw, PowerRequestTypeFlags Flags)> AppliedOverrides { get; } = [];
        public List<(CallerType Type, string Raw)> RemovedOverrides { get; } = [];
        public List<string> DisabledWakeDevices { get; } = [];
        public List<string> RestoredWakeDevices { get; } = [];
        public PowerRequestTypeFlags PreviousFlagsOnApply { get; set; } = PowerRequestTypeFlags.None;
        public string? ResolvedWakeDeviceName { get; set; }
        public bool FailReverts { get; set; }

        public Task<PowerCommandResult> ApplyTemporaryRequestOverrideAsync(
            CallerType callerType,
            string rawCallerName,
            PowerRequestTypeFlags flags,
            CancellationToken ct = default)
        {
            AppliedOverrides.Add((callerType, rawCallerName, flags));
            return Task.FromResult(new PowerCommandResult(true, $"FAKE_powercfg /requestsoverride {callerType} \"{rawCallerName}\" {flags}", 0, null, PreviousFlagsOnApply));
        }

        public List<PowerRequestTypeFlags> RestoredOverrideFlags { get; } = [];

        public Task<PowerCommandResult> RemoveTemporaryRequestOverrideAsync(
            CallerType callerType,
            string rawCallerName,
            PowerRequestTypeFlags previousFlags,
            CancellationToken ct = default)
        {
            RemovedOverrides.Add((callerType, rawCallerName));
            RestoredOverrideFlags.Add(previousFlags);
            return Task.FromResult(new PowerCommandResult(!FailReverts, $"FAKE_powercfg /requestsoverride {callerType} \"{rawCallerName}\""));
        }

        public Task<PowerCommandResult> ApplyTemporaryDisableDeviceWakeAsync(
            string deviceName,
            CancellationToken ct = default)
        {
            DisabledWakeDevices.Add(deviceName);
            return Task.FromResult(new PowerCommandResult(true, $"FAKE_powercfg /devicedisablewake \"{deviceName}\"", AppliedTarget: ResolvedWakeDeviceName ?? deviceName));
        }

        public Task<PowerCommandResult> RestoreDeviceWakeAsync(
            string deviceName,
            CancellationToken ct = default)
        {
            RestoredWakeDevices.Add(deviceName);
            return Task.FromResult(new PowerCommandResult(!FailReverts, $"FAKE_powercfg /deviceenablewake \"{deviceName}\""));
        }
    }

    private static SystemTelemetrySnapshot QuietSnapshot(
        IReadOnlyList<ExternalRequestInfo>? externalReqs = null,
        TimeSpan? kbIdle = null,
        TimeSpan? mouseIdle = null,
        double cpu = 2.0,
        double gpu = 1.5,
        double net = 10.0,
        double disk = 0.2,
        IEnumerable<string>? audio = null,
        bool isFullscreen = false)
    {
        var kb = kbIdle ?? TimeSpan.FromMinutes(15);
        var ms = mouseIdle ?? TimeSpan.FromMinutes(15);
        var reqs = externalReqs ?? [];
        var audioList = audio?.ToList() ?? [];
        return new SystemTelemetrySnapshot(
            SampledUtc: T0,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: net,
            AdapterNetworkKBps: new Dictionary<string, double>(),
            HasBattery: false,
            IsOnBattery: false,
            BatteryPercent: 100,
            RunningProcessNames: new HashSet<string>(),
            RawLastInputIdle: kb < ms ? kb : ms,
            KeyboardIdle: kb,
            MouseIdle: ms,
            ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false,
            CursorX: 100,
            CursorY: 100,
            LastCursorDeltaPx: 0,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: audioList,
            MaxAudioPeakLevel: audioList.Count > 0 ? 0.3 : 0,
            IsFullscreenAppActive: isFullscreen,
            FullscreenAppName: isFullscreen ? "video-app" : null,
            UserNotificationStateText: isFullscreen ? "RunningD3DFullScreen" : "AcceptsNotifications",
            HasActiveExternalBlockingRequests: reqs.Count > 0,
            ActiveExternalRequestCallers: reqs.Select(r => r.CallerName).ToList(),
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: reqs);
    }

    [Fact]
    public void StuckExecutionOrAwayModeRequest_DownWeightsAfterThreshold()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { StuckRequestThresholdMinutes = 45, EnableTemporarySystemMitigations = false };
        eval.Reset(T0);

        // Before the threshold the idle request blocks sleep while the quiet window runs alongside it
        var reqs = new[] { new ExternalRequestInfo("background-sync.exe", PowerRequestTypeFlags.Execution | PowerRequestTypeFlags.AwayMode, false) };
        var pending = eval.Evaluate(cfg, QuietSnapshot(reqs), T0.AddMinutes(30));
        Assert.Equal(HeuristicPhase.QuietObservation, pending.Phase);
        Assert.False(pending.ShouldTriggerSleepWarning);

        var after = eval.Evaluate(cfg, QuietSnapshot(reqs), T0.AddMinutes(46));
        Assert.True(after.ShouldTriggerSleepWarning);
        Assert.Single(after.ActiveMitigations!);
        Assert.Equal(MitigationKind.SoftStuckRequest, after.ActiveMitigations![0].Kind);
    }

    [Fact]
    public void RepeatedIdleRenewals_AccelerateStuckDetectionAcrossQuietCycles()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { StuckRequestThresholdMinutes = 45 };
        eval.Reset(T0);

        var req = new[] { new ExternalRequestInfo("periodic-agent.exe", PowerRequestTypeFlags.System, false) };

        // Renewal #1 (6m quiet) -> disappears -> Renewal #2 (6m) -> disappears -> Renewal #3 (6m) -> cumulative 18m >= 15m triggers early
        eval.Evaluate(cfg, QuietSnapshot(req), T0.AddMinutes(6));
        eval.Evaluate(cfg, QuietSnapshot([]), T0.AddMinutes(7));
        eval.Evaluate(cfg, QuietSnapshot(req), T0.AddMinutes(13));
        eval.Evaluate(cfg, QuietSnapshot([]), T0.AddMinutes(14));
        eval.Evaluate(cfg, QuietSnapshot(req), T0.AddMinutes(15));
        var r3 = eval.Evaluate(cfg, QuietSnapshot(req), T0.AddMinutes(21));

        Assert.NotEqual(HeuristicPhase.BackgroundWork, r3.Phase);
        Assert.Single(r3.ActiveMitigations!);
    }

    [Fact]
    public void StuckDisplayGuardrail_ProtectsVideoAndWork_AndOnlyFlagsAfterLongFlatQuiet()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { StuckRequestThresholdMinutes = 45, StuckDisplayRequestThresholdMinutes = 60, CustomQuietMinutesAc = 90 };
        eval.Reset(T0);

        var dispReq = new[] { new ExternalRequestInfo("viewer-app.exe", PowerRequestTypeFlags.Display, false) };

        // 1. At 50m of quiet (< 90m sleep target), the DISPLAY request keeps displays on without blocking system sleep
        var r50 = eval.Evaluate(cfg, QuietSnapshot(dispReq), T0.AddMinutes(50));
        Assert.False(r50.ShouldTriggerSleepWarning);
        Assert.False(r50.ShouldTurnOffDisplays);
        Assert.False(r50.ShouldHoldSystemAwake);
        Assert.Contains("keeps the displays on", r50.HoldOrQuietReason);
        Assert.Empty(r50.ActiveMitigations!);

        // 1b. With default wait (15m), a DISPLAY-only request NEVER blocks system sleep once QuietTarget is reached
        var defaultEval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var defaultCfg = new HeuristicConfig { StuckRequestThresholdMinutes = 45, StuckDisplayRequestThresholdMinutes = 60 };
        defaultEval.Reset(T0);
        defaultEval.Evaluate(defaultCfg, QuietSnapshot(dispReq), T0.AddMinutes(10));
        var rSleep = defaultEval.Evaluate(defaultCfg, QuietSnapshot(dispReq), T0.AddMinutes(20));
        Assert.True(rSleep.ShouldTriggerSleepWarning);
        Assert.False(rSleep.ShouldHoldSystemAwake);

        // 2. Real GPU work resets the DISPLAY request's idle clock (and holds as background work)
        var rMedia = eval.Evaluate(cfg, QuietSnapshot(dispReq, gpu: 55.0), T0.AddMinutes(55));
        Assert.Equal(HeuristicPhase.BackgroundWork, rMedia.Phase);

        // 3. Past 60m of flat quiet with zero media, GPU, CPU, Net, Disk, and input -> DISPLAY lock mitigated
        eval.Evaluate(cfg, QuietSnapshot(dispReq), T0.AddMinutes(56));
        eval.Evaluate(cfg, QuietSnapshot(dispReq), T0.AddMinutes(90));
        var r65 = eval.Evaluate(cfg, QuietSnapshot(dispReq), T0.AddMinutes(120));
        Assert.NotEqual(HeuristicPhase.BackgroundWork, r65.Phase);
        Assert.Single(r65.ActiveMitigations!);
    }

    [Fact]
    public void GhostWake_ZeroActivityAcrossObservationWindow_RecordsIncident()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { GhostWakeObservationMinutes = 4, RepeatGhostWakeThreshold = 2 };
        eval.Reset(T0);

        eval.BeginPostWakeObservation(new LastWakeInfo(T0, "USB Receiver", "Wake Details", "EventLog"), T0, cfg);
        eval.Evaluate(cfg, QuietSnapshot(), T0.AddMinutes(2));
        var res = eval.Evaluate(cfg, QuietSnapshot(), T0.AddMinutes(5));

        Assert.Single(res.RecentGhostWakes!);
        Assert.Contains(res.MitigationEvents!, e => e.EventKind == HeuristicMitigationEventKind.GhostWakeDetected);
        Assert.Empty(res.ActiveMitigations!); // Single isolated ghost wake does NOT trigger repeat probation yet
    }

    [Fact]
    public void LegitimateWake_InputOrAudioOrWorkDuringObservation_DoesNotRecordGhostWake()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { GhostWakeObservationMinutes = 4 };
        eval.Reset(T0);

        // Input makes wake legitimate
        eval.BeginPostWakeObservation(new LastWakeInfo(T0, "HID Keyboard", "", "EventLog"), T0, cfg);
        var rInput = eval.Evaluate(cfg, QuietSnapshot(kbIdle: TimeSpan.FromSeconds(5)), T0.AddMinutes(1));
        Assert.Contains("normal wake", rInput.PostWakeObservationNote, StringComparison.OrdinalIgnoreCase);

        // Audible audio makes wake legitimate
        eval.BeginPostWakeObservation(new LastWakeInfo(T0, "Audio Timer", "", "EventLog"), T0.AddMinutes(2), cfg);
        eval.Evaluate(cfg, QuietSnapshot(audio: ["media-player"]), T0.AddMinutes(3));
        var rAfterAudio = eval.Evaluate(cfg, QuietSnapshot(), T0.AddMinutes(8));
        Assert.Empty(rAfterAudio.RecentGhostWakes!);
    }

    [Fact]
    public void RepeatGhostWaker_EscalatesOnThreshold_AndRespectsEthernetWolHardLock()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig
        {
            GhostWakeObservationMinutes = 4,
            RepeatGhostWakeThreshold = 2,
            EnableTemporarySystemMitigations = true
        };
        eval.Reset(T0);

        var ethWake = new LastWakeInfo(T0, "Ethernet GbE Controller", "PCI Express Root Port", "EventLog");

        // Ghost wake #1
        eval.BeginPostWakeObservation(ethWake, T0, cfg);
        eval.Evaluate(cfg, QuietSnapshot(), T0.AddMinutes(5));
        Assert.Empty(eval.Mitigations.ActiveMitigations);

        // Ghost wake #2 within 7 days -> escalates, but Ethernet WoL lock blocks TemporaryWakeArmDisable!
        eval.BeginPostWakeObservation(ethWake, T0.AddHours(2), cfg);
        var res = eval.Evaluate(cfg, QuietSnapshot(), T0.AddHours(2).AddMinutes(5));

        Assert.Contains(res.MitigationEvents!, e => e.EventKind == HeuristicMitigationEventKind.MitigationBlockedByWolLock);
        Assert.Single(res.ActiveMitigations!);
        Assert.Equal(MitigationKind.SoftGhostWakeAlert, res.ActiveMitigations![0].Kind);
    }

    [Fact]
    public void OptInTemporarySystemMitigation_AppliesOverrideAndWakeDisableForNonEthernet()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig
        {
            GhostWakeObservationMinutes = 4,
            RepeatGhostWakeThreshold = 2,
            EnableTemporarySystemMitigations = true
        };
        eval.Reset(T0);

        var btWake = new LastWakeInfo(T0, "Intel(R) Wireless Bluetooth(R)", "Bluetooth Radio", "EventLog");
        eval.BeginPostWakeObservation(btWake, T0, cfg);
        eval.Evaluate(cfg, QuietSnapshot(), T0.AddMinutes(5));
        eval.BeginPostWakeObservation(btWake, T0.AddHours(1), cfg);
        var res = eval.Evaluate(cfg, QuietSnapshot(), T0.AddHours(1).AddMinutes(5));

        Assert.Single(res.ActiveMitigations!);
        Assert.Equal(MitigationKind.TemporaryWakeArmDisable, res.ActiveMitigations![0].Kind);
        Assert.Contains(res.MitigationEvents!, e => e.EventKind == HeuristicMitigationEventKind.TemporarySystemMitigationRequested);
    }

    [Fact]
    public void RepeatWakeTimerGhostWakes_NamedTask_RequestsATaskWakeTimerDisable_TrackedPerTask()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { GhostWakeObservationMinutes = 4, RepeatGhostWakeThreshold = 2, EnableTemporarySystemMitigations = true };
        eval.Reset(T0);

        const string details = "Wake Source: Timer - Windows will execute 'NT TASK\\Vendor\\Updater\\Nightly Check' scheduled task that requested waking the computer.";
        var timerWake = new LastWakeInfo(T0, "Scheduled wake timer", details, "Power-Troubleshooter (Event ID 1)");
        var otherTask = new LastWakeInfo(T0, "Scheduled wake timer",
            "Windows will execute 'NT TASK\\Backup\\Daily' scheduled task that requested waking the computer.", "EventLog");

        eval.BeginPostWakeObservation(timerWake, T0, cfg);
        eval.Evaluate(cfg, QuietSnapshot(), T0.AddMinutes(5));
        eval.BeginPostWakeObservation(otherTask, T0.AddHours(1), cfg);
        var afterOther = eval.Evaluate(cfg, QuietSnapshot(), T0.AddHours(1).AddMinutes(5));
        Assert.Empty(afterOther.ActiveMitigations!); // two different tasks, one wake each

        eval.BeginPostWakeObservation(timerWake, T0.AddHours(2), cfg);
        var res = eval.Evaluate(cfg, QuietSnapshot(), T0.AddHours(2).AddMinutes(5));

        var m = Assert.Single(res.ActiveMitigations!);
        Assert.Equal(MitigationKind.TemporaryWakeTimerDisable, m.Kind);
        Assert.Equal("\\Vendor\\Updater\\Nightly Check", WakeTimerSource.TryGetTaskPath(m.RawTargetName));
        Assert.True(m.Kind.IsSystemChange());
        Assert.Contains(res.MitigationEvents!, e => e.EventKind == HeuristicMitigationEventKind.TemporarySystemMitigationRequested);
    }

    [Fact]
    public void RepeatWakeTimerGhostWakes_UnknownTask_StayASoftAlertWithAWakeTimersHint()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig { GhostWakeObservationMinutes = 4, RepeatGhostWakeThreshold = 2, EnableTemporarySystemMitigations = true };
        eval.Reset(T0);

        var timerWake = new LastWakeInfo(T0, "Scheduled wake timer", "Wake Source: Timer", "EventLog");
        eval.BeginPostWakeObservation(timerWake, T0, cfg);
        eval.Evaluate(cfg, QuietSnapshot(), T0.AddMinutes(5));
        eval.BeginPostWakeObservation(timerWake, T0.AddHours(1), cfg);
        var res = eval.Evaluate(cfg, QuietSnapshot(), T0.AddHours(1).AddMinutes(5));

        var m = Assert.Single(res.ActiveMitigations!);
        Assert.Equal(MitigationKind.SoftGhostWakeAlert, m.Kind);
        Assert.Contains("Allow wake timers", m.EvidenceSummary);
    }

    [Theory]
    [InlineData("Wake Source: Timer - Windows will execute 'NT TASK\\Microsoft\\Windows\\UpdateOrchestrator\\Reboot_AC' scheduled task that requested waking the computer.", "\\Microsoft\\Windows\\UpdateOrchestrator\\Reboot_AC")]
    [InlineData("Wake Timer | Windows will execute 'NT TASK\\Foo' scheduled task that requested waking the computer.", "\\Foo")]
    [InlineData("Wake Source: Device -USB Root Hub (USB 3.0)", null)]
    public void WakeTimerSource_ExtractsTheTaskPath(string text, string? expected)
    {
        Assert.Equal(expected, WakeTimerSource.TryExtractTaskPath(text));
    }

    [Fact]
    public void LastWakeParser_KeepsTheOwnerSuppliedReason_SoTheTaskCanBeNamed()
    {
        const string output = "Wake History Count - 1\r\nWake History [0]\r\n  Wake Source Count - 1\r\n  Wake Source [0]\r\n    Type: Wake Timer\r\n    Owner: [PROCESS] \\Device\\HarddiskVolume3\\Windows\\System32\\svchost.exe\r\n    Owner Supplied Reason: Windows will execute 'NT TASK\\Vendor\\Sync' scheduled task that requested waking the computer.\r\n";
        var info = LastWakeParser.ParsePowerCfgLastWake(output);

        Assert.True(WakeTimerSource.IsWakeTimer(info.WakeSource));
        Assert.Equal("Wake timer: \\Vendor\\Sync", WakeTimerSource.Describe(info.WakeSource, info.Details));
        Assert.Equal(("\\Vendor\\", "Sync"), WakeTimerSource.SplitTaskPath("\\Vendor\\Sync"));
    }

    [Fact]
    public void TtlExpiration_EntersProbe_AndClearsOnRecovery_OrReMitigatesIfStillMisbehaving()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig
        {
            StuckRequestThresholdMinutes = 45,
            MitigationTtlHours = 24,
            MitigationProbeWindowMinutes = 15
        };
        eval.Reset(T0);

        var req = new[] { new ExternalRequestInfo("stuck-svc", PowerRequestTypeFlags.System, false, CallerType.Service, "SERVICE:stuck-svc", "stuck-svc") };
        eval.Evaluate(cfg, QuietSnapshot(req), T0.AddMinutes(46));
        Assert.Single(eval.Mitigations.ActiveMitigations);

        // Jump to 24h TTL expiry -> enters Probing
        var probeStartRes = eval.Evaluate(cfg, QuietSnapshot(req), T0.AddHours(24).AddMinutes(46));
        Assert.Contains(probeStartRes.MitigationEvents!, e => e.EventKind == HeuristicMitigationEventKind.ProbeStarted);
        Assert.Equal(MitigationState.Probing, eval.Mitigations.ActiveMitigations[0].State);

        // Caller is still holding quietly after 3m of probing -> re-mitigates, for longer (2nd confirmation = 48h)
        var reMitAt = T0.AddHours(24).AddMinutes(49);
        var reMitRes = eval.Evaluate(cfg, QuietSnapshot(req), reMitAt);
        Assert.Contains(reMitRes.MitigationEvents!, e => e.EventKind == HeuristicMitigationEventKind.ProbeReMitigated);
        Assert.Equal(MitigationState.Active, eval.Mitigations.ActiveMitigations[0].State);
        Assert.Equal(2, eval.Mitigations.ActiveMitigations[0].RepeatCount);
        Assert.Equal(reMitAt.AddHours(48), eval.Mitigations.ActiveMitigations[0].ExpiresUtc);

        // Next TTL expires and caller has exited -> ProbeRecovered removes mitigation automatically!
        eval.Evaluate(cfg, QuietSnapshot([]), reMitAt.AddHours(48).AddMinutes(1));
        var recRes = eval.Evaluate(cfg, QuietSnapshot([]), reMitAt.AddHours(48).AddMinutes(20));
        Assert.Contains(recRes.MitigationEvents!, e => e.EventKind == HeuristicMitigationEventKind.ProbeRecovered);
        Assert.Empty(eval.Mitigations.ActiveMitigations);
    }

    [Fact]
    public async Task Coordinator_StartupReconcilesOverdueMitigations_AndModeSwitchTearsDownOsMitigations()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var telemetry = new FakeTelemetryProvider();
        var power = new FakePowerController();
        var mitController = new FakeMitigationController();
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);

        // Seed an expired temporary OS mitigation persisted before a crash
        configStore.SaveHeuristicMitigations(new HeuristicMitigationStoreState
        {
            ActiveMitigations =
            [
                new TemporaryMitigationRecord
                {
                    MitigationId = "stale_1",
                    Kind = MitigationKind.TemporaryRequestOverride,
                    State = MitigationState.Active,
                    TargetName = "stale-app.exe",
                    CanonicalKey = "PROCESS:stale-app.exe",
                    RawTargetName = "stale-app.exe",
                    CallerType = CallerType.Process,
                    MitigatedRequestFlags = PowerRequestTypeFlags.System,
                    CreatedUtc = T0.AddHours(-30),
                    ExpiresUtc = T0.AddHours(-6)
                }
            ]
        }, T0.AddHours(-30));

        var cfg = configStore.Load();
        cfg.Mode = SleepControlMode.Heuristic;
        cfg.Heuristic.EnableTemporarySystemMitigations = true;
        configStore.Save(cfg, T0.AddMinutes(-1));

        // 1. Startup must revert the expired OS override immediately
        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan,
            initialNowUtc: T0, mitigationController: mitController);

        Assert.Contains((CallerType.Process, "stale-app.exe"), mitController.RemovedOverrides);
        Assert.Empty(configStore.LoadHeuristicMitigations().ActiveMitigations);

        // 2. Apply a live non-Ethernet wake disable mitigation then switch mode -> teardown must restore device wake!
        var activeState = configStore.LoadHeuristicMitigations();
        activeState.ActiveMitigations.Add(new TemporaryMitigationRecord
        {
            MitigationId = "usb_1",
            Kind = MitigationKind.TemporaryWakeArmDisable,
            State = MitigationState.Active,
            TargetName = "USB Mouse",
            CanonicalKey = "USB Mouse",
            RawTargetName = "USB Mouse",
            CreatedUtc = T0,
            ExpiresUtc = T0.AddHours(24)
        });
        configStore.SaveHeuristicMitigations(activeState, T0);

        using var coord2 = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan,
            initialNowUtc: T0.AddMinutes(1), mitigationController: mitController);
        coord2.SetMode(SleepControlMode.MonitorOnly, ChangeInitiator.User, nowOverrideUtc: T0.AddMinutes(2));

        Assert.Contains("USB Mouse", mitController.RestoredWakeDevices);
        Assert.Contains(db.Store.GetChangeLog(50), e => e.ActionType == ChangeActionType.HeuristicMitigationExpired);
    }

    [Fact]
    public async Task ExplicitAllowedCallerAndActiveManualKeepAwake_NeverMitigatedOrSuppressed()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var telemetry = new FakeTelemetryProvider();
        var power = new FakePowerController();
        var mitController = new FakeMitigationController();
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);

        var allowedReqs = new List<ExternalRequestInfo>
        {
            new("media-server.exe", PowerRequestTypeFlags.System | PowerRequestTypeFlags.Display, true, CallerType.Process, "PROCESS:media-server.exe", "media-server.exe")
        };

        var cfg = configStore.Load();
        cfg.Mode = SleepControlMode.Heuristic;
        cfg.Heuristic.EnableTemporarySystemMitigations = true;
        configStore.Save(cfg, T0);

        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => allowedReqs, () => plan,
            initialNowUtc: T0, mitigationController: mitController);

        // 1. Even after 120 minutes, Allowed caller stays honored and receives zero mitigations
        await coord.TickAsync(T0.AddMinutes(1));
        var tick120 = await coord.TickAsync(T0.AddMinutes(120));
        Assert.Equal(HeuristicPhase.ActiveUse, tick120.HeuristicEval!.Phase);
        Assert.Empty(tick120.HeuristicEval.ActiveMitigations!);
        Assert.Empty(mitController.AppliedOverrides);

        // 2. Switching to manual Keep Awake disarms Heuristic completely and holds manual session cleanly
        coord.SetMode(SleepControlMode.KeepAwake, ChangeInitiator.User, nowOverrideUtc: T0.AddMinutes(121));
        var tickKa = await coord.TickAsync(T0.AddMinutes(122));
        Assert.Equal(SleepControlMode.KeepAwake, tickKa.Mode);
        Assert.Null(tickKa.HeuristicEval);
        Assert.Empty(mitController.AppliedOverrides);
    }

    [Fact]
    public async Task Coordinator_UserActions_Undo_ProbeNow_And_AlwaysAllow_UpdateEntitiesAndChangeLog()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var telemetry = new FakeTelemetryProvider();
        var power = new FakePowerController();
        var mitController = new FakeMitigationController();
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);

        // Seed existing request entity in Blockers & Overrides
        db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "tool.exe",
            CanonicalKey = "PROCESS:tool.exe",
            Status = EntityStatus.Unblocked,
            DateAddedUtc = T0,
            FirstSeenUtc = T0,
            LastSeenUtc = T0
        });

        var extList = new List<ExternalRequestInfo>
        {
            new("tool.exe", PowerRequestTypeFlags.System, false, CallerType.Process, "PROCESS:tool.exe", "tool.exe")
        };

        var cfg = configStore.Load();
        cfg.Mode = SleepControlMode.Heuristic;
        cfg.Heuristic.EnableTemporarySystemMitigations = true;
        cfg.Heuristic.StuckRequestThresholdMinutes = 45;
        configStore.Save(cfg, T0);

        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => extList, () => plan,
            initialNowUtc: T0, mitigationController: mitController);

        await coord.TickAsync(T0.AddMinutes(1));
        var tickApplied = await coord.TickAsync(T0.AddMinutes(47));
        var mitId = Assert.Single(tickApplied.HeuristicEval!.ActiveMitigations!).MitigationId;
        Assert.Single(mitController.AppliedOverrides);

        // Probe Now steps back OS override and sets Probing state
        Assert.True(await coord.ProbeHeuristicMitigationNowAsync(mitId, T0.AddMinutes(48)));
        Assert.Single(mitController.RemovedOverrides);

        // Undo removes mitigation cleanly
        Assert.True(await coord.UndoHeuristicMitigationAsync(mitId, T0.AddMinutes(49)));
        Assert.Empty(configStore.LoadHeuristicMitigations().ActiveMitigations);

        // Undo is the user vouching for the wakelock: it now gets twice the patience (90m instead of 45m)
        await coord.TickAsync(T0.AddMinutes(50));
        var tickTrusted = await coord.TickAsync(T0.AddMinutes(96));
        Assert.Empty(tickTrusted.HeuristicEval!.ActiveMitigations!);

        // Re-trigger past the doubled threshold, then click Always Allow -> promotes entity to Allowed and remembers it
        var tickRe = await coord.TickAsync(T0.AddMinutes(141));
        var mitId2 = Assert.Single(tickRe.HeuristicEval!.ActiveMitigations!).MitigationId;
        Assert.True(await coord.AlwaysAllowHeuristicTargetAsync(mitId2, T0.AddMinutes(142)));

        var updatedEntity = db.Store.GetEntityByCanonicalKey("PROCESS:tool.exe", includeInstances: false);
        Assert.Equal(EntityStatus.Allowed, updatedEntity?.Status);
        Assert.Contains("PROCESS:tool.exe", configStore.LoadHeuristicMitigations().AlwaysAllowedKeys);

        var actions = db.Store.GetChangeLog(100).Select(e => e.ActionType).ToHashSet();
        Assert.Contains(ChangeActionType.HeuristicMitigationApplied, actions);
        Assert.Contains(ChangeActionType.HeuristicProbeCompleted, actions);
        Assert.Contains(ChangeActionType.HeuristicMitigationReverted, actions);
    }

    private static TemporaryMitigationRecord OverdueOverride(PowerRequestTypeFlags? previousFlags) => new()
    {
        MitigationId = "ov_1",
        Kind = MitigationKind.TemporaryRequestOverride,
        State = MitigationState.Active,
        TargetName = "sync-agent.exe",
        CanonicalKey = "PROCESS:sync-agent.exe",
        RawTargetName = "sync-agent.exe",
        CallerType = CallerType.Process,
        MitigatedRequestFlags = PowerRequestTypeFlags.System,
        PreviousOverrideFlags = previousFlags,
        CreatedUtc = T0.AddHours(-30),
        ExpiresUtc = T0.AddHours(-6)
    };

    private static SleepControlCoordinator StartCoordinator(
        TempDatabaseFixture db,
        SleepControlConfigStore configStore,
        FakeMitigationController mitController,
        HeuristicMitigationStoreState state)
    {
        configStore.SaveHeuristicMitigations(state, T0.AddHours(-30));
        var cfg = configStore.Load();
        cfg.Mode = SleepControlMode.Heuristic;
        cfg.Heuristic.EnableTemporarySystemMitigations = true;
        configStore.Save(cfg, T0.AddMinutes(-1));
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        return new SleepControlCoordinator(
            configStore, db.Store, new FakeTelemetryProvider(), new FakePowerController(), () => [], () => plan,
            initialNowUtc: T0, mitigationController: mitController);
    }

    [Fact]
    public void Revert_RestoresTheUsersOwnPreviousOverride_InsteadOfDeletingIt()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var mitController = new FakeMitigationController();

        using var coord = StartCoordinator(db, configStore, mitController, new HeuristicMitigationStoreState
        {
            ActiveMitigations = [OverdueOverride(PowerRequestTypeFlags.Display)]
        });

        // The user had their own DISPLAY override before the temporary SYSTEM one: it is put back, not removed
        Assert.Equal([PowerRequestTypeFlags.Display], mitController.RestoredOverrideFlags);
        Assert.Empty(configStore.LoadHeuristicMitigations().ActiveMitigations);
    }

    [Fact]
    public void Revert_OfRecordsFromOlderVersions_StillRemovesTheOverride()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var mitController = new FakeMitigationController();

        using var coord = StartCoordinator(db, configStore, mitController, new HeuristicMitigationStoreState
        {
            ActiveMitigations = [OverdueOverride(previousFlags: null)]
        });

        Assert.Equal([PowerRequestTypeFlags.None], mitController.RestoredOverrideFlags);
    }

    [Fact]
    public void WakeArmRestore_UsesTheExactDeviceNameThatWasDisarmed()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var mitController = new FakeMitigationController();

        using var coord = StartCoordinator(db, configStore, mitController, new HeuristicMitigationStoreState
        {
            ActiveMitigations =
            [
                new TemporaryMitigationRecord
                {
                    MitigationId = "gw_1",
                    Kind = MitigationKind.TemporaryWakeArmDisable,
                    State = MitigationState.Active,
                    TargetName = "USB Mouse",
                    CanonicalKey = "USB Mouse",
                    RawTargetName = "USB Mouse",
                    AppliedTargetName = "HID-compliant mouse (002)",
                    CreatedUtc = T0.AddHours(-30),
                    ExpiresUtc = T0.AddHours(-6)
                }
            ]
        });

        Assert.Equal(["HID-compliant mouse (002)"], mitController.RestoredWakeDevices);
    }

    [Fact]
    public void FailedAutomaticRevert_KeepsTheMitigation_SoItIsRetried()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var mitController = new FakeMitigationController { FailReverts = true };

        using var coord = StartCoordinator(db, configStore, mitController, new HeuristicMitigationStoreState
        {
            ActiveMitigations = [OverdueOverride(PowerRequestTypeFlags.None)]
        });

        var kept = Assert.Single(configStore.LoadHeuristicMitigations().ActiveMitigations);
        Assert.Equal(1, kept.RevertFailureCount);
        Assert.Contains(db.Store.GetChangeLog(50), e => e.ActionType == ChangeActionType.HeuristicMitigationExpired && !e.Succeeded);
    }

    [Theory]
    [InlineData("HID Keyboard Device", "")]
    [InlineData("HID-compliant mouse (001)", "USB Optical Mouse")]
    [InlineData("LIGHTSPEED Receiver", "HID Keyboard Device")]
    [InlineData("Logi Bolt Receiver", "")]
    [InlineData("AMD USB 3.10 eXtensible Host Controller - 1.10 (Microsoft)", "")]
    [InlineData("USB Root Hub (USB 3.0)", "")]
    public void ProtectedHidAndUsbWakeSources_RecordGhostWakeAndFastSleep_WithoutAutoDisarm(string wakeSource, string wakeDetails)
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig
        {
            GhostWakeObservationMinutes = 4,
            PostGhostWakeFastSleepMinutes = 2,
            EnableTemporarySystemMitigations = true
        };
        eval.Reset(T0);

        HeuristicEvaluationResult? last = null;
        for (var i = 0; i < 3; i++)
        {
            var wakeAt = T0.AddHours(i * 2);
            eval.BeginPostWakeObservation(new LastWakeInfo(wakeAt, wakeSource, wakeDetails, "EventLog"), wakeAt, cfg);
            last = eval.Evaluate(cfg, QuietSnapshot(), wakeAt.AddMinutes(5));
        }

        Assert.NotNull(last);
        Assert.Equal(3, last!.RecentGhostWakes!.Count);
        Assert.True(last.IsGhostWakeFastSleepActive);
        Assert.Empty(last.ActiveMitigations!);
        Assert.DoesNotContain(last.MitigationEvents!, e => e.EventKind == HeuristicMitigationEventKind.TemporarySystemMitigationRequested);
        Assert.Contains("Power & Wake Devices", last.RecentGhostWakes[0].EvidenceSummary, StringComparison.Ordinal);
        Assert.Contains("fast re-sleep", last.RecentGhostWakes[0].EvidenceSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WakeDeviceProtectionGuard_DoesNotFalseMatchThunderboltOrNonControllerUsb()
    {
        Assert.True(WakeDeviceProtectionGuard.IsProtectedWakeDevice("Logi Bolt Receiver"));
        Assert.True(WakeDeviceProtectionGuard.IsProtectedWakeDevice("Unifying Receiver"));
        Assert.True(WakeDeviceProtectionGuard.IsProtectedWakeDevice("Generic Device", pnpInstanceId: @"HID\VID_046D&PID_C547\7&1234"));
        Assert.True(WakeDeviceProtectionGuard.IsProtectedWakeDevice("Generic Device", deviceClass: "Keyboard"));
        Assert.True(WakeDeviceProtectionGuard.IsProtectedWakeDevice("Generic USB Hub"));
        Assert.False(WakeDeviceProtectionGuard.IsProtectedWakeDevice("Thunderbolt(TM) Controller - 9A1B"));
        Assert.False(WakeDeviceProtectionGuard.IsProtectedWakeDevice("Intel(R) Wireless Bluetooth(R)"));
        Assert.False(WakeDeviceProtectionGuard.IsProtectedWakeDevice("MediaTek Wi-Fi 6E USB Adapter"));
    }

    [Fact]
    public void WakeDeviceProtectionGuard_EnforcesLastRemainingWakeDeviceFloor()
    {
        // Only one HID device remains (plus a network adapter) -> blocked
        Assert.True(WakeDeviceProtectionGuard.WouldViolateLastWakeDeviceFloor(
            "Custom Input",
            ["Custom Input", "Intel(R) Wi-Fi 6E AX210"],
            new Dictionary<string, WakeDeviceHardwareMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["Custom Input"] = new("Custom Input", "Custom Gamepad", "USB", @"HID\VID_1234&PID_5678", null, "HIDClass")
            }));

        // Disarming a non-HID Bluetooth device while a keyboard remains -> allowed
        Assert.False(WakeDeviceProtectionGuard.WouldViolateLastWakeDeviceFloor(
            "Intel(R) Wireless Bluetooth(R)",
            ["Intel(R) Wireless Bluetooth(R)", "HID Keyboard Device"]));

        // Disarming the last remaining non-network user wake device -> blocked
        Assert.True(WakeDeviceProtectionGuard.WouldViolateLastWakeDeviceFloor(
            "Intel(R) Wireless Bluetooth(R)",
            ["Intel(R) Wireless Bluetooth(R)", "Intel(R) Wi-Fi 6E AX210"]));
    }

    [Fact]
    public void RepeatGhostWake_BurstWindow24h_IgnoresOlderStrikesWhileKeepingRecentHistory()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        var cfg = new HeuristicConfig
        {
            GhostWakeObservationMinutes = 4,
            EnableTemporarySystemMitigations = true
        };
        Assert.Equal(3, cfg.RepeatGhostWakeThreshold);
        Assert.Equal(24, cfg.RepeatGhostWakeWindowHours);
        eval.Reset(T0);

        var btWake = new LastWakeInfo(T0, "Intel(R) Wireless Bluetooth(R)", "Bluetooth Radio", "EventLog");

        // 2 strikes at T0 and T0 + 1h, then 1 strike at T0 + 25h (outside 24h burst window)
        eval.BeginPostWakeObservation(btWake, T0, cfg);
        eval.Evaluate(cfg, QuietSnapshot(), T0.AddMinutes(5));
        eval.BeginPostWakeObservation(btWake, T0.AddHours(1), cfg);
        eval.Evaluate(cfg, QuietSnapshot(), T0.AddHours(1).AddMinutes(5));
        eval.BeginPostWakeObservation(btWake, T0.AddHours(25), cfg);
        var outsideBurst = eval.Evaluate(cfg, QuietSnapshot(), T0.AddHours(25).AddMinutes(5));

        Assert.Equal(3, outsideBurst.RecentGhostWakes!.Count); // 7d display history intact
        Assert.Empty(outsideBurst.ActiveMitigations!); // only 2 strikes inside rolling 24h window

        // 3rd strike inside the 24h window (T0 + 25h, T0 + 30h; T0 + 1h is 29h earlier -> still 2; add T0 + 32h -> 3!)
        eval.BeginPostWakeObservation(btWake, T0.AddHours(30), cfg);
        eval.Evaluate(cfg, QuietSnapshot(), T0.AddHours(30).AddMinutes(5));
        eval.BeginPostWakeObservation(btWake, T0.AddHours(32), cfg);
        var insideBurst = eval.Evaluate(cfg, QuietSnapshot(), T0.AddHours(32).AddMinutes(5));

        var mitigation = Assert.Single(insideBurst.ActiveMitigations!);
        Assert.Equal(MitigationKind.TemporaryWakeArmDisable, mitigation.Kind);
        Assert.Contains("24h", mitigation.EvidenceSummary, StringComparison.Ordinal);
        Assert.Contains("in 24h", insideBurst.PostWakeObservationNote, StringComparison.Ordinal);
    }

    [Fact]
    public void RepeatGhostWakeThreshold_DefaultsToThree_AndPreservesSavedUserValue()
    {
        var fresh = new HeuristicConfig();
        Assert.Equal(3, fresh.RepeatGhostWakeThreshold);
        Assert.Equal(24, fresh.RepeatGhostWakeWindowHours);

        var seeded = new SleepControlSettings();
        MachineArchetypeSeeder.ApplyDefaults(seeded, new HeuristicBaselineState(), MachineArchetype.DesktopGamingWorkstation);
        Assert.Equal(3, seeded.Heuristic.RepeatGhostWakeThreshold);
        Assert.Equal(24, seeded.Heuristic.RepeatGhostWakeWindowHours);

        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var saved = configStore.Load();
        saved.Heuristic.RepeatGhostWakeThreshold = 2;
        saved.Heuristic.RepeatGhostWakeWindowHours = 0; // simulate legacy saved JSON lacking the property
        configStore.Save(saved, T0);

        var reloaded = configStore.Load();
        Assert.Equal(2, reloaded.Heuristic.RepeatGhostWakeThreshold);
        Assert.Equal(24, reloaded.Heuristic.RepeatGhostWakeWindowHours);
    }

    [Fact]
    public void LegacyV121AndV130RawJson_PreservesThreshold_Defaults24hWindow_AndKeepsAdaptiveHibernateOnAcOff()
    {
        using var db = new TempDatabaseFixture();
        const string legacyJson = """
        {
          "Mode": 2,
          "Heuristic": {
            "GhostWakeObservationMinutes": 4,
            "RepeatGhostWakeThreshold": 2,
            "RepeatGhostWakeWindowDays": 7,
            "EnableTemporarySystemMitigations": true
          }
        }
        """;
        db.Store.SetAppSetting("sleep_control_config", legacyJson, T0);
        var configStore = new SleepControlConfigStore(db.Store);

        var loaded = configStore.Load();
        Assert.Equal(2, loaded.Heuristic.RepeatGhostWakeThreshold);
        Assert.Equal(24, loaded.Heuristic.RepeatGhostWakeWindowHours);
        Assert.False(loaded.Heuristic.AdaptiveHibernateOnAc);
    }

    [Fact]
    public void PortabilityGuards_ClassGuid_NonEnglish_Elan_UsbFloor_AndNonAsciiKeys()
    {
        // 1. Canonical DEVPKEY_Device_ClassGuid protects non-English localized devices
        Assert.True(WakeDeviceProtectionGuard.IsHidInputDevice("HID-Tastatur", classGuid: WakeDeviceProtectionGuard.KeyboardClassGuid));
        Assert.True(WakeDeviceProtectionGuard.IsHidInputDevice("マウス", classGuid: WakeDeviceProtectionGuard.MouseClassGuid));
        Assert.True(WakeDeviceProtectionGuard.IsHidInputDevice("Устройство HID", classGuid: WakeDeviceProtectionGuard.HidClassGuid));
        Assert.True(WakeDeviceProtectionGuard.IsHidInputDevice("Generic Peripheral", pnpInstanceId: @"BTHLEDEVICE\{00001812-0000-1000-8000-00805f9b34fb}"));
        Assert.True(WakeDeviceProtectionGuard.IsHidInputDevice("Generic Peripheral", pnpInstanceId: @"BTHENUM\{00001124-0000-1000-8000-00805f9b34fb}"));
        Assert.True(WakeDeviceProtectionGuard.IsSharedUsbControllerOrHub("USB-Stammhub", classGuid: WakeDeviceProtectionGuard.UsbClassGuid));
        Assert.True(WakeDeviceProtectionGuard.IsSharedUsbControllerOrHub("コントローラー", pnpInstanceId: @"USB\ROOT_HUB30\4&1234"));
        Assert.True(WakeDeviceProtectionGuard.IsNetworkWakeDevice("イーサネット", classGuid: WakeDeviceProtectionGuard.NetClassGuid));

        // 2. WolLockGuard no longer false-matches "ELAN" / "Plantronics" on "LAN" substring
        Assert.False(WolLockGuard.IsEthernetAdapter("ELAN Touchpad"));
        Assert.False(WolLockGuard.IsEthernetAdapter("Plantronics Headset"));
        Assert.True(WolLockGuard.IsEthernetAdapter("USB LAN Adapter"));
        Assert.True(WolLockGuard.IsEthernetAdapter("Intel(R) Ethernet Controller I225-V"));

        // 3. Shared USB Root Hub cannot satisfy the last non-network user wake device floor
        Assert.True(WakeDeviceProtectionGuard.WouldViolateLastWakeDeviceFloor(
            "UnrecognizedInputDevice",
            ["UnrecognizedInputDevice", "USB Root Hub (USB 3.0)", "Intel(R) Ethernet I225-V"]));

        // 4. Non-ASCII setting keys remain distinct while ASCII keys stay unchanged
        Assert.Equal("device.wake.hid_compliant_mouse_001", WindowsPowerSettingsInspector.BuildDeviceSettingKey("HID-compliant mouse (001)"));
        var key1 = WindowsPowerSettingsInspector.BuildNicSettingKey("以太网", "*WakeOnPattern");
        var key2 = WindowsPowerSettingsInspector.BuildNicSettingKey("本地连接", "*WakeOnPattern");
        Assert.NotEqual(key1, key2);

        // 5. PowerOverridesParser detects unmapped localized section headers
        var parser = new WakeGuard.Core.Parsing.PowerOverridesParser();
        Assert.True(parser.HasUnrecognizedHeader("[ÖZEL]\r\nfoo.exe SYSTEM\r\n"));
        Assert.False(parser.HasUnrecognizedHeader("[PROCESS]\r\nfoo.exe SYSTEM\r\n"));
    }

    [Fact]
    public void StartupReconciliation_RevertsSavedHidWakeArmDisable_EvenWhenNotOverdue()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var settings = configStore.Load();
        settings.Mode = SleepControlMode.Heuristic;
        configStore.Save(settings, T0);

        var mitController = new FakeMitigationController();
        using var coord = StartCoordinator(db, configStore, mitController, new HeuristicMitigationStoreState
        {
            ActiveMitigations =
            [
                new TemporaryMitigationRecord
                {
                    MitigationId = "gw_old_hid",
                    Kind = MitigationKind.TemporaryWakeArmDisable,
                    State = MitigationState.Active,
                    TargetName = "USB Optical Mouse (001)",
                    CanonicalKey = "USB Optical Mouse",
                    RawTargetName = "USB Optical Mouse (001)",
                    AppliedTargetName = "HID-compliant mouse (001)",
                    CreatedUtc = T0.AddHours(-1),
                    ExpiresUtc = T0.AddHours(23) // not overdue yet!
                }
            ]
        });

        Assert.Equal(["HID-compliant mouse (001)"], mitController.RestoredWakeDevices);
        Assert.Empty(coord.GetActiveTemporaryMitigations());
    }

    [Fact]
    public void PrunedSignal_ReportsZeroLearnedTrust_AndGpuComputeOverrideClearsPrunedStatus()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var gpuRec = tracker.GetRecord(HeuristicBaselineTracker.KeyGpu);
        gpuRec.IsPruned = true;
        gpuRec.ReliabilityWeight = 0.15;

        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);
        var cfg = new HeuristicConfig { EnableGpuSignal = true };

        // Quiet pruned GPU -> LearnedTrust == 0.0 and Status == Pruned
        var quietRes = eval.Evaluate(cfg, QuietSnapshot(gpu: 1.0), T0.AddSeconds(10));
        var quietGpu = Assert.Single(quietRes.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyGpu);
        Assert.Equal(SignalReliabilityStatus.Pruned, quietGpu.Status);
        Assert.Equal(0.0, quietGpu.LearnedTrust!.Value, 4);

        // Active GPU Compute (past EMA/median filter warmup) overrides pruned status cleanly without "smoothed" jargon
        var computeSnap = QuietSnapshot(gpu: 40.0) with { GpuComputePercent = 45.0 };
        HeuristicEvaluationResult? computeRes = null;
        for (var i = 1; i <= 8; i++)
        {
            var t = T0.AddSeconds(10 + i * 10);
            computeRes = eval.Evaluate(cfg, computeSnap with { SampledUtc = t }, t);
        }
        var computeGpu = Assert.Single(computeRes!.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyGpu);
        Assert.NotEqual(SignalReliabilityStatus.Pruned, computeGpu.Status);
        Assert.DoesNotContain("smoothed", computeGpu.ReasonText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GhostWake_BackwardClockJump_IgnoresFutureTimestampedIncidentsInBurstCount()
    {
        var mitState = new HeuristicMitigationStoreState
        {
            GhostWakeIncidents =
            [
                new GhostWakeIncident { WakeTimeUtc = T0.AddHours(10), CanonicalWakeSource = "Intel(R) Wireless Bluetooth(R)", RawWakeSource = "Intel(R) Wireless Bluetooth(R)" },
                new GhostWakeIncident { WakeTimeUtc = T0.AddHours(11), CanonicalWakeSource = "Intel(R) Wireless Bluetooth(R)", RawWakeSource = "Intel(R) Wireless Bluetooth(R)" }
            ]
        };
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0), mitState);
        var cfg = new HeuristicConfig { GhostWakeObservationMinutes = 4, RepeatGhostWakeThreshold = 3, EnableTemporarySystemMitigations = true };
        eval.Reset(T0);

        eval.BeginPostWakeObservation(new LastWakeInfo(T0, "Intel(R) Wireless Bluetooth(R)", "", "EventLog"), T0, cfg);
        var res = eval.Evaluate(cfg, QuietSnapshot(), T0.AddMinutes(5));

        Assert.Empty(res.ActiveMitigations!); // future incidents excluded -> count is 1, not 3
    }

    [Fact]
    public void LoadHeuristicBaseline_DoesNotFallThroughToStaleSqlite_WhenProfileFileIsLocked()
    {
        using var db = new TempDatabaseFixture();
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-lock-{Guid.NewGuid():N}.json");
        try
        {
            var profileStore = new WakeGuard.Core.Storage.UserLearnedProfileStore(profilePath);
            var configStore = new SleepControlConfigStore(db.Store, profileStore);

            // Seed a stale legacy SQLite blob
            var stale = new HeuristicBaselineTracker(null, T0.AddDays(-10)).State;
            stale.Signals[HeuristicBaselineTracker.KeyCpu].QuietSampleMinutes = 999;
            db.Store.SetAppSetting("heuristic_baseline_v1", System.Text.Json.JsonSerializer.Serialize(stale), T0.AddDays(-10));

            // Write and exclusively lock learned-profile.json
            File.WriteAllText(profilePath, "{}");
            using var exclusiveLock = new FileStream(profilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            Assert.Throws<IOException>(() => configStore.LoadHeuristicBaseline());
        }
        finally
        {
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
        }
    }
}
