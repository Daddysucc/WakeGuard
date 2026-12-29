using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class KeepAwakeAndAutoSleepTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeTelemetryProvider : ISystemTelemetryProvider
    {
        public double CpuPercent { get; set; }
        public double TotalNetworkKBps { get; set; }
        public Dictionary<string, double> AdapterNetworkKBps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public bool HasBattery { get; set; }
        public bool IsOnBattery { get; set; }
        public int BatteryPercent { get; set; } = 100;
        public HashSet<string> RunningProcesses { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public TimeSpan KeyboardIdle { get; set; } = TimeSpan.Zero;
        public TimeSpan MouseIdle { get; set; } = TimeSpan.Zero;
        public TimeSpan ControllerIdle { get; set; } = TimeSpan.MaxValue;
        public bool HasConnectedController { get; set; }
        public bool LastMouseMoveIgnoredAsJitter { get; set; }
        public double LastCursorDeltaPx { get; set; }
        public List<string> AudibleAudioApps { get; set; } = [];
        public double MaxAudioPeakLevel { get; set; }
        public bool IsFullscreenAppActive { get; set; }
        public string? FullscreenAppName { get; set; }
        public string UserNotificationStateText { get; set; } = "AcceptsNotifications";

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
            var rawIdle = KeyboardIdle < MouseIdle ? KeyboardIdle : MouseIdle;
            var callers = activeExternalRequests.Select(r => r.CallerName).ToList();
            return new SystemTelemetrySnapshot(
                SampledUtc: DateTimeOffset.UtcNow,
                CpuUsagePercent: CpuPercent,
                TotalNetworkKBps: TotalNetworkKBps,
                AdapterNetworkKBps: new Dictionary<string, double>(AdapterNetworkKBps, StringComparer.OrdinalIgnoreCase),
                HasBattery: HasBattery,
                IsOnBattery: IsOnBattery,
                BatteryPercent: BatteryPercent,
                RunningProcessNames: new HashSet<string>(RunningProcesses, StringComparer.OrdinalIgnoreCase),
                RawLastInputIdle: rawIdle,
                KeyboardIdle: KeyboardIdle,
                MouseIdle: MouseIdle,
                ControllerIdle: pollXInput ? ControllerIdle : TimeSpan.MaxValue,
                HasConnectedController: pollXInput && HasConnectedController,
                CursorX: 500,
                CursorY: 400,
                LastCursorDeltaPx: LastCursorDeltaPx,
                LastMouseMoveIgnoredAsJitter: LastMouseMoveIgnoredAsJitter,
                ActiveAudioPlaybackApps: pollAudioPlayback ? AudibleAudioApps.ToList() : [],
                MaxAudioPeakLevel: pollAudioPlayback ? MaxAudioPeakLevel : 0,
                IsFullscreenAppActive: pollFullscreen && IsFullscreenAppActive,
                FullscreenAppName: pollFullscreen ? FullscreenAppName : null,
                UserNotificationStateText: UserNotificationStateText,
                HasActiveExternalBlockingRequests: callers.Count > 0,
                ActiveExternalRequestCallers: callers,
                ActivePowerPlanGuid: activePlan?.SchemeGuid,
                ActivePowerPlanName: activePlan?.SchemeName ?? "Balanced",
                ExternalRequests: activeExternalRequests);
        }

        public IReadOnlyList<string> GetNetworkAdapterNames() => AdapterNetworkKBps.Keys.ToList();
        public IReadOnlyList<string> GetRunningProcessNames() => RunningProcesses.ToList();
    }

    private sealed class FakePowerController : ISystemPowerController
    {
        public List<string> Calls { get; } = [];
        public int ClearHoldCount { get; private set; }
        public List<PowerCompletionAction> ExecutedActions { get; } = [];
        public List<Guid> SwitchedPlanGuids { get; } = [];

        public string CurrentExecutionStateSummary { get; private set; } = "ES_CONTINUOUS (None)";
        public bool IsShutdownBlockActive { get; private set; }
        public string? ShutdownBlockReason { get; private set; }

        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason)
        {
            CurrentExecutionStateSummary = $"Sleep={blockSleep},Display={blockDisplay},Shutdown={blockInteractiveShutdown}";
            IsShutdownBlockActive = blockInteractiveShutdown;
            ShutdownBlockReason = blockInteractiveShutdown ? reason : null;
            var cmd = $"FAKE_ApplyHold({CurrentExecutionStateSummary})";
            Calls.Add(cmd);
            return new PowerCommandResult(true, cmd);
        }

        public PowerCommandResult ClearKeepAwakeHold()
        {
            ClearHoldCount++;
            CurrentExecutionStateSummary = "ES_CONTINUOUS (None)";
            IsShutdownBlockActive = false;
            ShutdownBlockReason = null;
            Calls.Add("FAKE_ClearHold");
            return new PowerCommandResult(true, "FAKE_SetThreadExecutionState(ES_CONTINUOUS)");
        }

        public PowerCommandResult TurnOffDisplays()
        {
            Calls.Add("FAKE_TurnOffDisplays");
            ExecutedActions.Add(PowerCompletionAction.TurnOffDisplays);
            return new PowerCommandResult(true, "FAKE_PostMessage(SC_MONITORPOWER, 2)");
        }

        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action)
        {
            Calls.Add($"FAKE_Action({action})");
            ExecutedActions.Add(action);
            return new PowerCommandResult(true, $"FAKE_Execute({action})");
        }

        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default)
        {
            SwitchedPlanGuids.Add(schemeGuid);
            var cmd = $"FAKE_powercfg /setactive {schemeGuid:D}";
            Calls.Add(cmd);
            return Task.FromResult(new PowerCommandResult(true, cmd));
        }

        public void Dispose() => ClearKeepAwakeHold();
    }

    private static SystemTelemetrySnapshot MakeTelemetry(
        double cpu = 2,
        double totalNet = 10,
        Dictionary<string, double>? adapterNet = null,
        bool hasBattery = false,
        bool isOnBattery = false,
        int batteryPct = 100,
        IEnumerable<string>? procs = null,
        TimeSpan? kbIdle = null,
        TimeSpan? mouseIdle = null,
        bool hasController = false,
        TimeSpan? controllerIdle = null,
        IEnumerable<string>? audioApps = null,
        bool isFullscreen = false,
        string? fullscreenApp = null,
        IEnumerable<string>? externalCallers = null,
        Guid? activePlanGuid = null)
    {
        var kb = kbIdle ?? TimeSpan.Zero;
        var ms = mouseIdle ?? TimeSpan.Zero;
        var callers = externalCallers?.ToList() ?? [];
        var audio = audioApps?.ToList() ?? [];
        return new SystemTelemetrySnapshot(
            SampledUtc: T0,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: totalNet,
            AdapterNetworkKBps: adapterNet ?? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            HasBattery: hasBattery,
            IsOnBattery: isOnBattery,
            BatteryPercent: batteryPct,
            RunningProcessNames: new HashSet<string>(procs ?? [], StringComparer.OrdinalIgnoreCase),
            RawLastInputIdle: kb < ms ? kb : ms,
            KeyboardIdle: kb,
            MouseIdle: ms,
            ControllerIdle: controllerIdle ?? TimeSpan.MaxValue,
            HasConnectedController: hasController,
            CursorX: 100,
            CursorY: 100,
            LastCursorDeltaPx: 0,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: audio,
            MaxAudioPeakLevel: audio.Count > 0 ? 0.25 : 0,
            IsFullscreenAppActive: isFullscreen,
            FullscreenAppName: fullscreenApp,
            UserNotificationStateText: isFullscreen ? "RunningD3DFullScreen" : "AcceptsNotifications",
            HasActiveExternalBlockingRequests: callers.Count > 0,
            ActiveExternalRequestCallers: callers,
            ActivePowerPlanGuid: activePlanGuid,
            ActivePowerPlanName: "Balanced");
    }

    [Fact]
    public void KeepAwake_TimerAndExtend_ExpiresOnlyAtDeadline()
    {
        var eval = new KeepAwakeRuleEvaluator();
        var cfg = new KeepAwakeConfig { TimerEnabled = true, TimerDurationMinutes = 10 };
        eval.Reset(T0, cfg);

        var r1 = eval.Evaluate(cfg, MakeTelemetry(), T0.AddMinutes(9));
        Assert.False(r1.ShouldRelease);
        Assert.Equal(TimeSpan.FromMinutes(1), r1.RemainingTimer);

        eval.ExtendTimer(TimeSpan.FromMinutes(15), T0.AddMinutes(9));
        var r2 = eval.Evaluate(cfg, MakeTelemetry(), T0.AddMinutes(11));
        Assert.False(r2.ShouldRelease);

        var r3 = eval.Evaluate(cfg, MakeTelemetry(), T0.AddMinutes(25));
        Assert.True(r3.ShouldRelease);
    }

    [Fact]
    public void KeepAwake_CpuSustainedWindow_ResetsOnSpike()
    {
        var eval = new KeepAwakeRuleEvaluator();
        var cfg = new KeepAwakeConfig { CpuRuleEnabled = true, CpuThresholdPercent = 15, CpuSustainMinutes = 5 };
        eval.Reset(T0, cfg);

        Assert.False(eval.Evaluate(cfg, MakeTelemetry(cpu: 5), T0).ShouldRelease);
        Assert.False(eval.Evaluate(cfg, MakeTelemetry(cpu: 5), T0.AddMinutes(4)).ShouldRelease);
        // Spike resets the 5-minute window
        Assert.False(eval.Evaluate(cfg, MakeTelemetry(cpu: 25), T0.AddMinutes(4.5)).ShouldRelease);
        Assert.False(eval.Evaluate(cfg, MakeTelemetry(cpu: 5), T0.AddMinutes(6)).ShouldRelease);
        Assert.False(eval.Evaluate(cfg, MakeTelemetry(cpu: 5), T0.AddMinutes(9)).ShouldRelease);
        // 5 full low minutes after spike was cleared
        Assert.True(eval.Evaluate(cfg, MakeTelemetry(cpu: 5), T0.AddMinutes(11)).ShouldRelease);
    }

    [Fact]
    public void KeepAwake_NetworkNamedAdapter_IsolatesFromTotalTraffic()
    {
        var eval = new KeepAwakeRuleEvaluator();
        var cfg = new KeepAwakeConfig
        {
            NetworkRuleEnabled = true,
            NetworkThresholdKBps = 100,
            NetworkSustainMinutes = 3,
            NetworkAdapterName = "Ethernet"
        };
        eval.Reset(T0, cfg);

        var nets = new Dictionary<string, double> { ["Ethernet"] = 20, ["Wi-Fi"] = 5000 };
        Assert.False(eval.Evaluate(cfg, MakeTelemetry(totalNet: 5020, adapterNet: nets), T0).ShouldRelease);
        Assert.True(eval.Evaluate(cfg, MakeTelemetry(totalNet: 5020, adapterNet: nets), T0.AddMinutes(3)).ShouldRelease);
    }

    [Fact]
    public void KeepAwake_ProcessExitAndBatteryDesktopSafety()
    {
        var eval = new KeepAwakeRuleEvaluator();
        var procCfg = new KeepAwakeConfig { ProcessRuleEnabled = true, TargetProcessName = "encoder.exe" };
        eval.Reset(T0, procCfg);

        Assert.False(eval.Evaluate(procCfg, MakeTelemetry(procs: ["encoder"]), T0).ShouldRelease);
        Assert.True(eval.Evaluate(procCfg, MakeTelemetry(procs: ["other"]), T0.AddSeconds(5)).ShouldRelease);

        var batCfg = new KeepAwakeConfig { BatteryRuleEnabled = true, BatteryThresholdPercent = 25 };
        eval.Reset(T0, batCfg);
        // Desktop (no battery) and AC-connected laptop never false-trigger
        Assert.False(eval.Evaluate(batCfg, MakeTelemetry(hasBattery: false, batteryPct: 0), T0).ShouldRelease);
        Assert.False(eval.Evaluate(batCfg, MakeTelemetry(hasBattery: true, isOnBattery: false, batteryPct: 15), T0).ShouldRelease);
        Assert.True(eval.Evaluate(batCfg, MakeTelemetry(hasBattery: true, isOnBattery: true, batteryPct: 20), T0).ShouldRelease);
    }

    [Fact]
    public void KeepAwake_AllMode_BuildsExplicitHoldingExplanation()
    {
        var eval = new KeepAwakeRuleEvaluator();
        var cfg = new KeepAwakeConfig
        {
            MatchMode = KeepAwakeRuleMatchMode.All,
            TimerEnabled = true,
            TimerDurationMinutes = 5,
            NetworkRuleEnabled = true,
            NetworkThresholdKBps = 100,
            NetworkSustainMinutes = 2
        };
        eval.Reset(T0, cfg);

        // Timer has expired (6m >= 5m), but Network is still high at 4200 KB/s
        var res = eval.Evaluate(cfg, MakeTelemetry(totalNet: 4200), T0.AddMinutes(6));
        Assert.False(res.ShouldRelease);
        Assert.Contains("Timer expired", res.HoldingExplanationText);
        Assert.Contains("Network", res.HoldingExplanationText);
        Assert.Contains("4.1 MB/s", res.HoldingExplanationText);
    }

    [Fact]
    public void AutoSleep_MediaAudioAndGraceHold_PauseTimersAndResetBaselineAfterVideoEnds()
    {
        var eval = new AutoSleepEvaluator();
        var cfg = new AutoSleepConfig
        {
            DisplayIdleFilter = IdleInputFilter.KeyboardOrMouse,
            DisplayIdleMinutes = 5,
            SleepIdleFilter = IdleInputFilter.KeyboardOrMouse,
            SleepIdleMinutes = 10,
            PauseDuringAudioPlayback = true,
            AudioGraceHoldSeconds = 15,
            PauseDuringFullscreenApp = true,
            RespectActivePowerRequests = true
        };
        eval.Reset(T0);

        // 20 minutes of zero keyboard/mouse input WHILE video audio is playing -> must NOT sleep or turn off display
        var playing = MakeTelemetry(kbIdle: TimeSpan.FromMinutes(20), mouseIdle: TimeSpan.FromMinutes(20), audioApps: ["vlc"]);
        var rPlay = eval.Evaluate(cfg, playing, T0.AddMinutes(20));
        Assert.False(rPlay.ShouldTurnOffDisplays);
        Assert.False(rPlay.ShouldTriggerSleepWarning);
        Assert.Contains("audio playing", rPlay.SuppressedByReason, StringComparison.OrdinalIgnoreCase);

        // 5 seconds after audio pauses (still within 15s grace) -> stays paused
        var silenceWithinGrace = MakeTelemetry(kbIdle: TimeSpan.FromMinutes(20).Add(TimeSpan.FromSeconds(5)), mouseIdle: TimeSpan.FromMinutes(20).Add(TimeSpan.FromSeconds(5)));
        var rGrace = eval.Evaluate(cfg, silenceWithinGrace, T0.AddMinutes(20).AddSeconds(5));
        Assert.False(rGrace.ShouldTurnOffDisplays);
        Assert.Contains("grace window", rGrace.SuppressedByReason, StringComparison.OrdinalIgnoreCase);

        // At 2 minutes after grace ended: baseline reset so 5m display timeout has NOT elapsed yet (only ~1m45s since grace ended)
        var t2mPost = T0.AddMinutes(22);
        var rPostShort = eval.Evaluate(cfg, MakeTelemetry(kbIdle: TimeSpan.FromMinutes(22), mouseIdle: TimeSpan.FromMinutes(22)), t2mPost);
        Assert.Null(rPostShort.SuppressedByReason);
        Assert.False(rPostShort.ShouldTurnOffDisplays);

        // At 6 minutes post-audio: display timer (5m) now legitimately fires
        var t6mPost = T0.AddMinutes(26);
        var rPost5m = eval.Evaluate(cfg, MakeTelemetry(kbIdle: TimeSpan.FromMinutes(26), mouseIdle: TimeSpan.FromMinutes(26)), t6mPost);
        Assert.True(rPost5m.ShouldTurnOffDisplays);
    }

    [Fact]
    public void AutoSleep_SilentAudioSessionsDoNotPause_ButFullscreenAndExternalRequestsDo()
    {
        var eval = new AutoSleepEvaluator();
        var cfg = new AutoSleepConfig
        {
            DisplayIdleFilter = IdleInputFilter.KeyboardOrMouse,
            DisplayIdleMinutes = 5,
            SleepIdleFilter = IdleInputFilter.KeyboardOrMouse,
            SleepIdleMinutes = 10,
            PauseDuringAudioPlayback = true,
            PauseDuringFullscreenApp = true,
            RespectActivePowerRequests = true
        };
        eval.Reset(T0);

        // Empty AudibleAudioApps simulates silent zombie audio sessions -> does NOT block Auto-Sleep
        var silentIdle = MakeTelemetry(kbIdle: TimeSpan.FromMinutes(6), mouseIdle: TimeSpan.FromMinutes(6), audioApps: []);
        var rSilent = eval.Evaluate(cfg, silentIdle, T0.AddMinutes(6));
        Assert.True(rSilent.ShouldTurnOffDisplays);

        // Fullscreen muted video pauses Auto-Sleep
        eval.Reset(T0);
        var fs = MakeTelemetry(kbIdle: TimeSpan.FromMinutes(12), mouseIdle: TimeSpan.FromMinutes(12), isFullscreen: true, fullscreenApp: "msedge");
        var rFs = eval.Evaluate(cfg, fs, T0.AddMinutes(12));
        Assert.False(rFs.ShouldTurnOffDisplays);
        Assert.False(rFs.ShouldTriggerSleepWarning);
        Assert.Contains("fullscreen", rFs.SuppressedByReason, StringComparison.OrdinalIgnoreCase);

        // Active external DISPLAY/SYSTEM request pauses when RespectActivePowerRequests == true
        var ext = MakeTelemetry(kbIdle: TimeSpan.FromMinutes(12), mouseIdle: TimeSpan.FromMinutes(12), externalCallers: ["chrome.exe"]);
        var rExt = eval.Evaluate(cfg, ext, T0.AddMinutes(13));
        Assert.False(rExt.ShouldTriggerSleepWarning);

        // When user unchecks RespectActivePowerRequests, external requests do not suppress
        cfg.RespectActivePowerRequests = false;
        eval.Reset(T0);
        var rExtOff = eval.Evaluate(cfg, ext, T0.AddMinutes(13));
        Assert.True(rExtOff.ShouldTriggerSleepWarning);
    }

    [Fact]
    public void AutoSleep_InputFiltersAndXInputControllerAndAutoPlanSwitcherDefaults()
    {
        var eval = new AutoSleepEvaluator();
        var cfg = new AutoSleepConfig
        {
            DisplayIdleFilter = IdleInputFilter.KeyboardOnly,
            DisplayIdleMinutes = 5,
            SleepIdleFilter = IdleInputFilter.KeyboardOrMouse,
            SleepIdleMinutes = 10,
            RespectXInputControllers = true,
            RespectActivePowerRequests = false
        };
        Assert.False(cfg.AutoPowerPlanSwitchEnabled); // OFF by default

        eval.Reset(T0);
        // Mouse moved 10s ago, Keyboard idle 6m -> Display (KeyboardOnly @ 5m) fires while Sleep (KeyboardOrMouse @ 10m) does not
        var r1 = eval.Evaluate(cfg, MakeTelemetry(kbIdle: TimeSpan.FromMinutes(6), mouseIdle: TimeSpan.FromSeconds(10)), T0.AddMinutes(6));
        Assert.True(r1.ShouldTurnOffDisplays);
        Assert.False(r1.ShouldTriggerSleepWarning);

        // Active XInput controller overrides idle time so Display/Sleep won't fire while gaming
        eval.Reset(T0);
        var rPad = eval.Evaluate(
            cfg,
            MakeTelemetry(
                kbIdle: TimeSpan.FromMinutes(15),
                mouseIdle: TimeSpan.FromMinutes(15),
                hasController: true,
                controllerIdle: TimeSpan.FromSeconds(5)),
            T0.AddMinutes(15));
        Assert.False(rPad.ShouldTurnOffDisplays);
        Assert.False(rPad.ShouldTriggerSleepWarning);

        // Optional Auto Power Plan Switcher when explicitly enabled
        var activeGuid = Guid.NewGuid();
        var idleGuid = Guid.NewGuid();
        cfg.AutoPowerPlanSwitchEnabled = true;
        cfg.ActivePowerPlanGuid = activeGuid.ToString("D");
        cfg.IdlePowerPlanGuid = idleGuid.ToString("D");
        cfg.PowerPlanIdleMinutes = 3;

        var rPlanIdle = eval.Evaluate(cfg, MakeTelemetry(kbIdle: TimeSpan.FromMinutes(4), mouseIdle: TimeSpan.FromMinutes(4), activePlanGuid: activeGuid), T0.AddMinutes(4));
        Assert.Equal(idleGuid, rPlanIdle.DesiredPowerPlanGuid);
    }

    [Fact]
    public void ConfigStore_DefaultsAndRoundTrip()
    {
        using var db = new TempDatabaseFixture();
        var store = new SleepControlConfigStore(db.Store);

        var defaults = store.Load();
        // A fresh install manages sleep with Heuristic (Conservative) from the start
        Assert.Equal(SleepControlMode.Heuristic, defaults.Mode);
        Assert.Equal(HeuristicSensitivity.Conservative, defaults.Heuristic.Sensitivity);
        Assert.Equal(30, defaults.Heuristic.StuckRequestThresholdMinutes);
        Assert.Equal(45, defaults.Heuristic.StuckDisplayRequestThresholdMinutes);
        Assert.True(defaults.Heuristic.EnableTemporarySystemMitigations);
        Assert.True(defaults.Heuristic.EnableGpuSignal);
        Assert.True(defaults.Heuristic.EnableDiskIoSignal);
        Assert.Equal(StartupKeepAwakeMode.AlwaysMonitorOnly, defaults.KeepAwake.StartupMode);
        Assert.False(defaults.AutoSleep.AutoPowerPlanSwitchEnabled);
        Assert.True(defaults.AutoSleep.PauseDuringAudioPlayback);
        Assert.True(defaults.AutoSleep.PauseDuringFullscreenApp);

        defaults.Mode = SleepControlMode.KeepAwake;
        defaults.KeepAwake.BlockInteractiveShutdown = true;
        defaults.AutoSleep.AudioGraceHoldSeconds = 25;
        store.Save(defaults, T0);

        var reloaded = store.Load();
        Assert.Equal(SleepControlMode.KeepAwake, reloaded.Mode);
        Assert.True(reloaded.KeepAwake.BlockInteractiveShutdown);
        Assert.Equal(25, reloaded.AutoSleep.AudioGraceHoldSeconds);
    }

    [Fact]
    public void PollEvaluator_ExcludesWakeGuardSelf_WhenKeepAwakeActive()
    {
        using var db = new TempDatabaseFixture();
        var normalizer = new CallerNormalizer(new FakeDosDevicePathResolver());
        var evaluator = new PollEvaluator(db.Store, new RequestCrossReferencer(normalizer), normalizer);
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        var idle = new IdleSnapshot(TimeSpan.FromSeconds(2000), TimeSpan.FromSeconds(2000), false, T0, null);
        var selfReq = new List<ParsedPowerRequest>
        {
            new(PowerRequestCategory.Display, CallerType.Process, @"\Device\HarddiskVolume3\Apps\WakeGuard.App.exe", "Keep Awake")
        };

        var excluded = evaluator.EvaluateTick(plan, idle, DisplayState.On, selfReq, [], T0, isSelfKeepAwakeActive: true);
        Assert.False(excluded.IsDisplayViolating);
        Assert.False(excluded.IsSleepViolating);
        Assert.Empty(db.Store.GetEntitiesOrdered());
        // The UI (title bar, dashboard banner, request rows) keys off Classification, so WakeGuard's own
        // deliberate hold must not surface as "Blocking" with an Ignore button on itself.
        Assert.All(excluded.EvaluatedRequests, r => Assert.Equal(RequestClassification.WakeGuardHold, r.Classification));

        var normal = evaluator.EvaluateTick(plan, idle, DisplayState.On, selfReq, [], T0.AddSeconds(30), isSelfKeepAwakeActive: false);
        Assert.True(normal.IsDisplayViolating);
        Assert.All(normal.EvaluatedRequests, r => Assert.Equal(RequestClassification.Blocking, r.Classification));
        Assert.Single(db.Store.GetEntitiesOrdered());
    }

    [Fact]
    public async Task Coordinator_RecordsAllLifecycleAndPowerActionEvents_InChangeLog_WithoutLiveCommands()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var telemetry = new FakeTelemetryProvider();
        var power = new FakePowerController();
        var promptResult = CountdownOutcome.Cancelled;
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);

        using var coord = new SleepControlCoordinator(
            configStore,
            db.Store,
            telemetry,
            power,
            () => [],
            () => plan,
            _ => Task.FromResult(promptResult),
            initialNowUtc: T0);

        // 1. KeepAwake start -> stop
        coord.StartKeepAwake(10, ChangeInitiator.User);
        await coord.TickAsync(T0.AddSeconds(1));
        Assert.True(coord.IsKeepAwakeActive);

        // Quick power action cancelled during countdown -> must clear hold first, log cancellation, never call ExecutePowerAction
        promptResult = CountdownOutcome.Cancelled;
        var ranCancelled = await coord.ExecuteQuickPowerActionAsync(PowerCompletionAction.ShutDown, ChangeInitiator.User, T0.AddSeconds(2));
        Assert.False(ranCancelled);
        Assert.Equal(SleepControlMode.MonitorOnly, coord.Settings.Mode);
        Assert.DoesNotContain(PowerCompletionAction.ShutDown, power.ExecutedActions);

        // 2. KeepAwake completion (CPU rule already low after 1m) -> SwitchToAutoSleep
        coord.UpdateSettings(s =>
        {
            s.KeepAwake.TimerEnabled = false;
            s.KeepAwake.CpuRuleEnabled = true;
            s.KeepAwake.CpuThresholdPercent = 50;
            s.KeepAwake.CpuSustainMinutes = 1;
            s.KeepAwake.CompletionAction = PowerCompletionAction.SwitchToAutoSleep;
        }, nowOverrideUtc: T0.AddSeconds(3));
        telemetry.CpuPercent = 5;
        coord.StartKeepAwake(null, ChangeInitiator.User, nowOverrideUtc: T0.AddSeconds(4));
        await coord.TickAsync(T0.AddSeconds(5));
        await coord.TickAsync(T0.AddSeconds(70));
        Assert.Equal(SleepControlMode.AutoSleep, coord.Settings.Mode);

        // 3. Auto-Sleep Delay +15m then Quick TurnOffDisplays -> Disarm
        coord.DelayAutoSleep(15, T0.AddSeconds(71));
        var okDisp = await coord.ExecuteQuickPowerActionAsync(PowerCompletionAction.TurnOffDisplays, ChangeInitiator.User, T0.AddSeconds(72));
        Assert.True(okDisp);
        Assert.Contains(PowerCompletionAction.TurnOffDisplays, power.ExecutedActions);

        coord.SetMode(SleepControlMode.MonitorOnly, ChangeInitiator.User, nowOverrideUtc: T0.AddSeconds(73));

        var actions = db.Store.GetChangeLog(100).Select(e => e.ActionType).ToHashSet();
        Assert.Contains(ChangeActionType.KeepAwakeStarted, actions);
        Assert.Contains(ChangeActionType.KeepAwakeStopped, actions);
        Assert.Contains(ChangeActionType.KeepAwakeCompleted, actions);
        Assert.Contains(ChangeActionType.AutoSleepArmed, actions);
        Assert.Contains(ChangeActionType.AutoSleepDisarmed, actions);
        Assert.Contains(ChangeActionType.PowerActionCancelled, actions);
        Assert.Contains(ChangeActionType.PowerActionExecuted, actions);
    }

    [Fact]
    public async Task Coordinator_LogsSettledSettingChangesOnTick_ButNotModeChanges()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        using var coord = new SleepControlCoordinator(
            configStore,
            db.Store,
            new FakeTelemetryProvider(),
            new FakePowerController(),
            () => [],
            () => plan,
            _ => Task.FromResult(CountdownOutcome.Cancelled),
            initialNowUtc: T0);

        coord.UpdateSettings(s => s.Heuristic.FollowWindowsTimers = true, nowOverrideUtc: T0);
        coord.UpdateSettings(s => s.Mode = SleepControlMode.MonitorOnly, nowOverrideUtc: T0);
        await coord.TickAsync(T0.AddSeconds(1));
        Assert.DoesNotContain(db.Store.GetChangeLog(50), e => e.ActionType == ChangeActionType.SettingChanged);

        await coord.TickAsync(T0.AddSeconds(6));
        var entry = Assert.Single(db.Store.GetChangeLog(50), e => e.ActionType == ChangeActionType.SettingChanged);
        Assert.Equal("Heuristic.FollowWindowsTimers", entry.SettingKey);
        Assert.Equal("False", entry.PreviousValue, ignoreCase: true);
        Assert.Equal("True", entry.NewValue, ignoreCase: true);
        Assert.Equal(ChangeInitiator.User, entry.Initiator);
    }

    [Fact]
    public void Coordinator_UpdateSettings_SwapsInEditedCopy_AndKeepsOwnWrites()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        using var coord = new SleepControlCoordinator(
            configStore,
            db.Store,
            new FakeTelemetryProvider(),
            new FakePowerController(),
            () => [],
            () => plan,
            _ => Task.FromResult(CountdownOutcome.Cancelled),
            initialNowUtc: T0);

        coord.StartKeepAwake(30, ChangeInitiator.User, nowOverrideUtc: T0);
        var before = coord.Settings;

        coord.UpdateSettings(s => s.GameFilters.Allowlist = ["game"], nowOverrideUtc: T0.AddSeconds(1));

        // The object a background tick may still be reading is never mutated by a UI edit.
        Assert.NotSame(before, coord.Settings);
        Assert.Empty(before.GameFilters.Allowlist);
        Assert.Equal(new List<string> { "game" }, coord.Settings.GameFilters.Allowlist);

        // The coordinator's own earlier writes carry over into the swapped-in copy...
        Assert.Equal(SleepControlMode.KeepAwake, coord.Settings.Mode);
        Assert.Equal(30, coord.Settings.KeepAwake.TimerDurationMinutes);

        // ...and later ones land on the current copy and are what gets persisted.
        coord.ExtendKeepAwakeTimer(15, nowOverrideUtc: T0.AddSeconds(2));
        var persisted = configStore.Load();
        Assert.Equal(45, persisted.KeepAwake.TimerDurationMinutes);
        Assert.Equal(new List<string> { "game" }, persisted.GameFilters.Allowlist);
    }

    [Fact]
    public async Task Coordinator_DestructiveActions_EnforceMinimumCountdownFloor_AndBlockWithoutPrompter()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var telemetry = new FakeTelemetryProvider
        {
            KeyboardIdle = TimeSpan.FromMinutes(30),
            MouseIdle = TimeSpan.FromMinutes(30)
        };
        var power = new FakePowerController();
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        PowerActionCountdownRequest? captured = null;

        using var coordWithPrompt = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan,
            req =>
            {
                captured = req;
                return Task.FromResult(CountdownOutcome.Cancelled);
            },
            initialNowUtc: T0);

        coordWithPrompt.UpdateSettings(s =>
        {
            s.PresenceAndMedia.SleepAction = PowerCompletionAction.ShutDown;
            s.PresenceAndMedia.PreSleepWarningSeconds = 0;
        }, nowOverrideUtc: T0);
        coordWithPrompt.SetMode(SleepControlMode.AutoSleep, ChangeInitiator.User, nowOverrideUtc: T0);
        await coordWithPrompt.TickAsync(T0.AddMinutes(16));
        Assert.NotNull(captured);
        Assert.Equal(PowerCompletionAction.ShutDown, captured!.Action);
        Assert.True(captured.CountdownSeconds >= SleepControlCoordinator.DestructiveMinimumCountdownSeconds);
        Assert.DoesNotContain(PowerCompletionAction.ShutDown, power.ExecutedActions);

        // Without a countdown prompter, destructive actions must NEVER run unconfirmed
        using var db2 = new TempDatabaseFixture();
        var configStore2 = new SleepControlConfigStore(db2.Store);
        var power2 = new FakePowerController();
        using var coordNoPrompt = new SleepControlCoordinator(
            configStore2, db2.Store, telemetry, power2, () => [], () => plan,
            countdownPrompter: null,
            initialNowUtc: T0);
        coordNoPrompt.UpdateSettings(s =>
        {
            s.PresenceAndMedia.SleepAction = PowerCompletionAction.ShutDown;
            s.PresenceAndMedia.PreSleepWarningSeconds = 0;
        }, nowOverrideUtc: T0);
        coordNoPrompt.SetMode(SleepControlMode.AutoSleep, ChangeInitiator.User, nowOverrideUtc: T0);
        await coordNoPrompt.TickAsync(T0.AddMinutes(16));
        Assert.DoesNotContain(PowerCompletionAction.ShutDown, power2.ExecutedActions);
        Assert.Contains(db2.Store.GetChangeLog(50), e => e.ActionType == ChangeActionType.PowerActionCancelled && e.NewValue == "Blocked");
    }
}
