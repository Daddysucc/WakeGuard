using Microsoft.Data.Sqlite;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class Phase5PlatformAndHygieneTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static HeuristicBaselineTracker CreateWarmTracker(DateTimeOffset now)
    {
        var tracker = new HeuristicBaselineTracker(null, now);
        var notes = new List<string>();
        for (var i = 0; i < 30; i++)
        {
            var t = now.AddMinutes(-30 + i);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, 3.0, 2.5, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyGpu, 4.0, 2.5, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkDown, 20.0, 2.8, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkUp, 6.0, 2.8, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyDiskIo, 1.5, 3.0, 1.0, false, t, notes);
        }
        return tracker;
    }

    private static SystemTelemetrySnapshot Snap(
        TimeSpan? keyboardIdle = null,
        TimeSpan? mouseIdle = null,
        TimeSpan? controllerIdle = null,
        bool hasController = false,
        bool ignoredJitter = false,
        string? foregroundApp = "code.exe",
        bool isLocked = false,
        bool? isLidClosed = false,
        bool hasBattery = false,
        bool isOnBattery = false,
        int? batteryPercent = 100,
        double? thermalCelsius = null,
        DisplayState displayState = DisplayState.On,
        HumanPresenceSnapshot? humanPresence = null,
        double cpu = 2.0,
        double gpu = 3.0,
        bool gpuAvail = true,
        double disk = 1.0,
        bool diskAvail = true,
        IReadOnlyList<string>? audio = null,
        IReadOnlyList<ExternalRequestInfo>? externalRequests = null)
    {
        var kb = keyboardIdle ?? TimeSpan.FromMinutes(10);
        var ms = mouseIdle ?? TimeSpan.FromMinutes(10);
        var ctrl = controllerIdle ?? TimeSpan.FromMinutes(10);
        var raw = kb < ms ? kb : ms;
        if (hasController && ctrl < raw) raw = ctrl;
        return new SystemTelemetrySnapshot(
            SampledUtc: T0,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: 10.0,
            AdapterNetworkKBps: new Dictionary<string, double> { ["Ethernet"] = 10.0 },
            HasBattery: hasBattery,
            IsOnBattery: isOnBattery,
            BatteryPercent: batteryPercent,
            RunningProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            RawLastInputIdle: raw,
            KeyboardIdle: kb,
            MouseIdle: ms,
            ControllerIdle: ctrl,
            HasConnectedController: hasController,
            CursorX: 100,
            CursorY: 100,
            LastCursorDeltaPx: ignoredJitter ? 4.0 : 50.0,
            LastMouseMoveIgnoredAsJitter: ignoredJitter,
            ActiveAudioPlaybackApps: audio ?? [],
            MaxAudioPeakLevel: audio is { Count: > 0 } ? 0.4 : 0.0,
            IsFullscreenAppActive: false,
            FullscreenAppName: null,
            UserNotificationStateText: "AcceptsNotifications",
            HasActiveExternalBlockingRequests: externalRequests is { Count: > 0 },
            ActiveExternalRequestCallers: externalRequests?.Select(r => r.CallerName).ToList() ?? [],
            ActivePowerPlanGuid: PowerBroadcastConstants.SchemeBalanced,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: gpuAvail,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: diskAvail,
            ExternalRequests: externalRequests,
            ForegroundAppName: foregroundApp,
            IsSessionLocked: isLocked,
            DisplayPowerState: displayState,
            NetworkUploadKBps: 2.0,
            NetworkDownloadKBps: 8.0,
            HasExternalMonitor: true,
            HumanPresence: humanPresence,
            IsLidClosed: isLidClosed,
            ThermalCelsius: thermalCelsius);
    }

    // ---------- 1. Passive Quick-Wake Display Patience ----------

    [Fact]
    public void QuickWake_Within3sAnd3To15s_WeightsFeedback_ScopesStrictlyToDisplayPatience_AndIsUndoable()
    {
        var tracker = CreateWarmTracker(T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, EnableAdaptiveRoutineLearning = false };
        eval.Reset(T0);

        // Baseline quiet evaluation with "code" in front (Creating activity after 35s hysteresis)
        eval.Evaluate(cfg, Snap(keyboardIdle: TimeSpan.FromMinutes(6), mouseIdle: TimeSpan.FromMinutes(6), foregroundApp: "code.exe"), T0.AddSeconds(10));
        var preQuiet = eval.Evaluate(cfg, Snap(keyboardIdle: TimeSpan.FromMinutes(6), mouseIdle: TimeSpan.FromMinutes(6), foregroundApp: "code.exe"), T0.AddSeconds(45));
        var initialSleepTarget = preQuiet.QuietTarget;

        // 1. Strong quick-wake (<= 3s after WakeGuard turned displays off)
        eval.MarkDisplayTurnedOff(T0.AddMinutes(5), ActivityFlags.Creating, "code.exe", wasExplicitDeparture: false);
        var strongWake = eval.Evaluate(cfg, Snap(keyboardIdle: TimeSpan.FromSeconds(1), foregroundApp: "code.exe"), T0.AddMinutes(5).AddSeconds(3));

        Assert.Equal(2.0, eval.DisplayExtraPatienceMinutes, 3);
        Assert.Equal(1.0, tracker.GetAppDisplayPatienceMinutes("code", T0.AddMinutes(5).AddSeconds(3)), 3);
        Assert.Equal(1.0, tracker.GetActivityDisplayPatienceMinutes(ActivityFlags.Creating, T0.AddMinutes(5).AddSeconds(3)), 3);

        // Strict scoping: sleep patience & HourlyCancelWeight must NEVER inflate from a display quick-wake
        Assert.Equal(initialSleepTarget, strongWake.QuietTarget);
        Assert.Equal(0.0, strongWake.SessionExtraPatienceMinutes);
        Assert.Equal(0.0, tracker.GetAppPatienceMinutes("code", T0.AddMinutes(5).AddSeconds(3)));
        Assert.All(tracker.State.Routine.HourlyCancelWeight, w => Assert.Equal(0.0, w));

        // Undoable Learned From You entries recorded for AppDisplayPatience & ActivityDisplayPatience
        var lessons = tracker.GetLearnedAdjustments();
        var appLesson = Assert.Single(lessons, l => l.Kind == LearnedAdjustmentKind.AppDisplayPatience);
        var actLesson = Assert.Single(lessons, l => l.Kind == LearnedAdjustmentKind.ActivityDisplayPatience);

        // 2. Mild quick-wake (10s after display-off -> tapered weight in (0, 1))
        var expectedWeight = HeuristicAutoSleepEvaluator.ComputeQuickWakeWeight(10.0);
        Assert.InRange(expectedWeight, 0.20, 0.65);

        eval.MarkDisplayTurnedOff(T0.AddMinutes(10), ActivityFlags.Creating, "code.exe", wasExplicitDeparture: false);
        var mildWake = eval.Evaluate(cfg, Snap(mouseIdle: TimeSpan.FromSeconds(1), foregroundApp: "code.exe"), T0.AddMinutes(10).AddSeconds(11));

        Assert.Equal(2.0 + 2.0 * expectedWeight, eval.DisplayExtraPatienceMinutes, 2);
        Assert.Equal(1.0 + 1.0 * expectedWeight, tracker.GetAppDisplayPatienceMinutes("code", T0.AddMinutes(10).AddSeconds(11)), 2);
        Assert.Equal(0.0, mildWake.SessionExtraPatienceMinutes);

        // 3. Cascading undo restores App and Activity display patience cleanly
        Assert.Equal(2, tracker.UndoLearnedAdjustment(appLesson.Id, T0.AddMinutes(11)).Count);
        Assert.Equal(2, tracker.UndoLearnedAdjustment(actLesson.Id, T0.AddMinutes(11)).Count);
        Assert.Equal(0.0, tracker.GetAppDisplayPatienceMinutes("code", T0.AddMinutes(11)));
        Assert.Equal(0.0, tracker.GetActivityDisplayPatienceMinutes(ActivityFlags.Creating, T0.AddMinutes(11)));
    }

    [Fact]
    public void QuickWake_SupportsControllerAndHpdEngaged_IgnoresJitterAndOver15s_AndSkipsNonWakeGuardOrExplicitDeparture()
    {
        var tracker = CreateWarmTracker(T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, EnableAdaptiveRoutineLearning = false };
        eval.Reset(T0);

        // 1. > 15s (e.g. 17s) is ignored
        eval.MarkDisplayTurnedOff(T0.AddMinutes(1), ActivityFlags.Normal, "notepad.exe", wasExplicitDeparture: false);
        eval.Evaluate(cfg, Snap(keyboardIdle: TimeSpan.FromSeconds(1), foregroundApp: "notepad.exe"), T0.AddMinutes(1).AddSeconds(18));
        Assert.Equal(0.0, eval.DisplayExtraPatienceMinutes);
        Assert.Empty(tracker.GetLearnedAdjustments());

        // 2. Non-WakeGuard display-off (DisplayState.Off without MarkDisplayTurnedOff) is ignored
        eval.Evaluate(cfg, Snap(displayState: DisplayState.Off), T0.AddMinutes(2));
        eval.Evaluate(cfg, Snap(keyboardIdle: TimeSpan.FromSeconds(1), displayState: DisplayState.On), T0.AddMinutes(2).AddSeconds(2));
        Assert.Equal(0.0, eval.DisplayExtraPatienceMinutes);

        // 3. Explicit departure (Locked or lid closed) is ignored
        eval.MarkDisplayTurnedOff(T0.AddMinutes(3), ActivityFlags.Locked, "notepad.exe", wasExplicitDeparture: true);
        eval.Evaluate(cfg, Snap(keyboardIdle: TimeSpan.FromSeconds(1), isLocked: false), T0.AddMinutes(3).AddSeconds(2));
        Assert.Equal(0.0, eval.DisplayExtraPatienceMinutes);

        eval.MarkDisplayTurnedOff(T0.AddMinutes(4), ActivityFlags.Normal, "notepad.exe", wasExplicitDeparture: false);
        eval.Evaluate(cfg, Snap(isLidClosed: true, keyboardIdle: TimeSpan.FromSeconds(1)), T0.AddMinutes(4).AddSeconds(2));
        Assert.Equal(0.0, eval.DisplayExtraPatienceMinutes);

        // 4. Mouse jitter (LastMouseMoveIgnoredAsJitter == true) does not trigger quick-wake
        eval.MarkDisplayTurnedOff(T0.AddMinutes(5), ActivityFlags.Normal, "notepad.exe", wasExplicitDeparture: false);
        eval.Evaluate(cfg, Snap(mouseIdle: TimeSpan.FromSeconds(1), ignoredJitter: true), T0.AddMinutes(5).AddSeconds(2));
        Assert.Equal(0.0, eval.DisplayExtraPatienceMinutes);

        // 5. Controller wake within <= 3s triggers quick-wake
        eval.MarkDisplayTurnedOff(T0.AddMinutes(6), ActivityFlags.Normal, "notepad.exe", wasExplicitDeparture: false);
        eval.Evaluate(cfg, Snap(controllerIdle: TimeSpan.FromSeconds(1), hasController: true), T0.AddMinutes(6).AddSeconds(2));
        Assert.Equal(2.0, eval.DisplayExtraPatienceMinutes, 3);

        // 6. HumanPresenceSensor Engaged within <= 3s triggers quick-wake
        eval.MarkDisplayTurnedOff(T0.AddMinutes(7), ActivityFlags.Normal, "notepad.exe", wasExplicitDeparture: false);
        var hpd = new HumanPresenceSnapshot(true, HumanPresenceState.Engaged, T0.AddMinutes(7).AddSeconds(2));
        eval.Evaluate(cfg, Snap(humanPresence: hpd), T0.AddMinutes(7).AddSeconds(2));
        Assert.Equal(4.0, eval.DisplayExtraPatienceMinutes, 3);
    }

    [Fact]
    public void AllowDisplayOffDuringBackgroundWork_TurnsOffDisplaysAndRecordsQuickWakeContext()
    {
        var tracker = CreateWarmTracker(T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Responsive, // DisplayOff = 3m
            AllowDisplayOffDuringBackgroundWork = true,
            TurnOffDisplaysBeforeSleep = true,
            EnableAdaptiveRoutineLearning = false
        };
        eval.Reset(T0);

        // Heavy unattended CPU work while user idle 5 minutes (> 3m display target) across BriefBlipGraceSeconds
        eval.Evaluate(
            cfg,
            Snap(keyboardIdle: TimeSpan.FromMinutes(4), mouseIdle: TimeSpan.FromMinutes(4), cpu: 80.0, foregroundApp: "blender.exe"),
            T0.AddSeconds(25),
            isModernStandbyS0ix: false);
        var bgRes = eval.Evaluate(
            cfg,
            Snap(keyboardIdle: TimeSpan.FromMinutes(5), mouseIdle: TimeSpan.FromMinutes(5), cpu: 80.0, foregroundApp: "blender.exe"),
            T0.AddSeconds(60),
            isModernStandbyS0ix: false);

        Assert.Equal(HeuristicPhase.BackgroundWork, bgRes.Phase);
        Assert.True(bgRes.ShouldHoldSystemAwake);
        Assert.True(bgRes.ShouldTurnOffDisplays);

        eval.MarkDisplayTurnedOff(T0.AddSeconds(60));
        eval.Evaluate(cfg, Snap(keyboardIdle: TimeSpan.FromSeconds(1), cpu: 80.0, foregroundApp: "blender.exe"), T0.AddSeconds(62));
        Assert.Equal(2.0, eval.DisplayExtraPatienceMinutes, 3);
        Assert.True(tracker.GetAppDisplayPatienceMinutes("blender", T0.AddSeconds(62)) > 0.0);
    }

    // ---------- 2. Modern Standby (S0ix) vs. Classic S3 ----------

    [Fact]
    public async Task StandbyPolicy_S0ixCooperatesWithNativeStandbyToHibernate_WhileS3UsesPreSleepDisplayAndAdaptiveHibernate()
    {
        var s0ixCaps = new SystemPowerCapabilities(StandbyMode.ModernStandbyS0ix, IsModernStandbyS0ix: true, SupportsS3: false, IsHibernateAvailable: true, HasLid: true, HasBattery: true);
        var s3Caps = new SystemPowerCapabilities(StandbyMode.ClassicS3, IsModernStandbyS0ix: false, SupportsS3: true, IsHibernateAvailable: true, HasLid: true, HasBattery: true);

        // Healthy battery long absence -> S0ix cooperates with Windows standby-to-hibernate (Sleep); S3 upgrades to Hibernate
        var s0ixDecision = StandbyPolicy.Resolve(s0ixCaps, PowerCompletionAction.Sleep, preferAdaptiveHibernate: true, isLowBatteryOverride: false, isEmergencyHibernate: false, adaptiveHibernateReason: "away 4h+");
        Assert.Equal(StandbyMode.ModernStandbyS0ix, s0ixDecision.Mode);
        Assert.False(s0ixDecision.AllowPreSleepDisplayOff);
        Assert.True(s0ixDecision.CooperateWithNativeStandbyToHibernate);
        Assert.Equal(PowerCompletionAction.Sleep, s0ixDecision.EffectiveSleepAction);

        var s3Decision = StandbyPolicy.Resolve(s3Caps, PowerCompletionAction.Sleep, preferAdaptiveHibernate: true, isLowBatteryOverride: false, isEmergencyHibernate: false, adaptiveHibernateReason: "away 4h+");
        Assert.Equal(StandbyMode.ClassicS3, s3Decision.Mode);
        Assert.True(s3Decision.AllowPreSleepDisplayOff);
        Assert.False(s3Decision.CooperateWithNativeStandbyToHibernate);
        Assert.Equal(PowerCompletionAction.Hibernate, s3Decision.EffectiveSleepAction);

        // Emergency hot-bag hibernate overrides S0ix cooperation to Hibernate immediately
        var s0ixEmergency = StandbyPolicy.Resolve(s0ixCaps, PowerCompletionAction.Sleep, preferAdaptiveHibernate: false, isLowBatteryOverride: false, isEmergencyHibernate: true, emergencyReason: "hot-bag");
        Assert.Equal(PowerCompletionAction.Hibernate, s0ixEmergency.EffectiveSleepAction);

        // Coordinator integration on S0ix skips background/pre-sleep TurnOffDisplays
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var cfg = configStore.Load();
        cfg.Mode = SleepControlMode.Heuristic;
        cfg.Heuristic.Sensitivity = HeuristicSensitivity.Responsive;
        cfg.Heuristic.AllowDisplayOffDuringBackgroundWork = true;
        cfg.Heuristic.TurnOffDisplaysBeforeSleep = true;
        configStore.Save(cfg, T0);

        var telemetry = new ScriptedTelemetryProvider(Snap(keyboardIdle: TimeSpan.FromMinutes(5), mouseIdle: TimeSpan.FromMinutes(5), cpu: 80.0));
        var power = new StubS0ixPowerController { Capabilities = s0ixCaps };
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);

        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan, initialNowUtc: T0);

        var tick = await coord.TickAsync(T0.AddSeconds(10));
        Assert.False(tick.HeuristicEval!.ShouldTurnOffDisplays);
        Assert.Equal(0, power.DisplayOffCalls);
    }

    // ---------- 3. Lid-Closed Thermal / Drain ("Hot-Bag") Emergency Hibernate ----------

    [Fact]
    public async Task HotBagEmergencyHibernate_BypassesHoldsAndCountdown_OnLidClosedRapidDrainOrThermalRise()
    {
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var cfg = configStore.Load();
        cfg.Mode = SleepControlMode.Heuristic;
        cfg.Heuristic.PreSleepWarningSeconds = 45;
        cfg.Heuristic.EnableLidClosedHotBagGuard = true;
        configStore.Save(cfg, T0);

        var caps = new SystemPowerCapabilities(StandbyMode.ModernStandbyS0ix, IsModernStandbyS0ix: true, SupportsS3: false, IsHibernateAvailable: true, HasLid: true, HasBattery: true);
        var power = new StubS0ixPowerController { Capabilities = caps };
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        var prompted = false;

        // Active CPU + Audio + Wakelock holds normally prevent sleep, but lid-closed rapid drain must bypass ALL holds
        var req = new[] { new ExternalRequestInfo("work.exe", PowerRequestTypeFlags.System, true) };
        var telemetry = new ScriptedTelemetryProvider(Snap(
            keyboardIdle: TimeSpan.FromMinutes(2),
            mouseIdle: TimeSpan.FromMinutes(2),
            hasBattery: true,
            isOnBattery: true,
            batteryPercent: 80,
            isLidClosed: true,
            thermalCelsius: 45.0,
            cpu: 75.0,
            audio: ["spotify"],
            externalRequests: req));

        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => req, () => plan,
            _ => { prompted = true; return Task.FromResult(CountdownOutcome.Cancelled); },
            initialNowUtc: T0);

        // Initial sample
        var t1 = await coord.TickAsync(T0.AddMinutes(1));
        Assert.False(t1.HeuristicEval!.IsEmergencyHibernateActive);
        Assert.Empty(power.ExecutedActions);

        // 3 minutes later: battery dropped 3% (80 -> 77) -> immediate Hibernate, skipping prompt & holds!
        telemetry.Next = Snap(
            keyboardIdle: TimeSpan.FromMinutes(5),
            mouseIdle: TimeSpan.FromMinutes(5),
            hasBattery: true,
            isOnBattery: true,
            batteryPercent: 77,
            isLidClosed: true,
            thermalCelsius: 48.0,
            cpu: 75.0,
            audio: ["spotify"],
            externalRequests: req);

        var t2 = await coord.TickAsync(T0.AddMinutes(4));
        Assert.True(t2.HeuristicEval!.IsEmergencyHibernateActive);
        Assert.False(prompted);
        Assert.Contains(PowerCompletionAction.Hibernate, power.ExecutedActions);

        // Thermal rise alone while lid closed on battery also triggers HotBagThermalGuard
        var guard = new HotBagThermalGuard();
        Assert.False(guard.Evaluate(Snap(hasBattery: true, isOnBattery: true, batteryPercent: 80, isLidClosed: true, thermalCelsius: 52.0, keyboardIdle: TimeSpan.FromMinutes(1), mouseIdle: TimeSpan.FromMinutes(1)), TimeSpan.FromMinutes(1), T0, enabled: true).IsTriggered);
        var thermalTrigger = guard.Evaluate(Snap(hasBattery: true, isOnBattery: true, batteryPercent: 80, isLidClosed: true, thermalCelsius: 59.0, keyboardIdle: TimeSpan.FromMinutes(2), mouseIdle: TimeSpan.FromMinutes(2)), TimeSpan.FromMinutes(2), T0.AddMinutes(2), enabled: true);
        Assert.True(thermalTrigger.IsTriggered);

        // Suppressed when actively typing in clamshell mode (< 30s idle) or on AC power
        Assert.False(guard.Evaluate(Snap(hasBattery: true, isOnBattery: true, batteryPercent: 70, isLidClosed: true, thermalCelsius: 68.0, keyboardIdle: TimeSpan.FromSeconds(5), mouseIdle: TimeSpan.FromSeconds(5)), TimeSpan.FromSeconds(5), T0.AddMinutes(3), enabled: true).IsTriggered);
        Assert.False(guard.Evaluate(Snap(hasBattery: true, isOnBattery: false, batteryPercent: 70, isLidClosed: true, thermalCelsius: 68.0), TimeSpan.FromMinutes(2), T0.AddMinutes(4), enabled: true).IsTriggered);
    }

    // ---------- 4. Silent Zero-Config Machine-Archetype Auto-Seeding ----------

    [Fact]
    public void MachineArchetype_SilentlyDetectsAndSeedsDefaultsWithoutPopupsOrOverwritingExistingConfig()
    {
        var desktopHw = new HardwareProfileSnapshot("AMD Ryzen 9 7950X", "NVIDIA GeForce RTX 4090", true, false, false, true, true, false, 2, true, false, false, PlatformRole: AcpiPlatformRole.Desktop, ChassisTypes: [3], OsProductType: 1);
        var desktopUpsHw = new HardwareProfileSnapshot("Intel Core i7-14700K", "NVIDIA GeForce RTX 4070", true, true, false, true, true, false, 1, true, false, false, PlatformRole: AcpiPlatformRole.Desktop, ChassisTypes: [7], OsProductType: 1);
        var hdmiDesktopHw = new HardwareProfileSnapshot("AMD Ryzen 5 5600G", "AMD Radeon Graphics", false, false, false, true, true, false, 1, true, false, false, HasTvOrAvrDisplay: false, PlatformRole: AcpiPlatformRole.Desktop, ChassisTypes: [3], OsProductType: 1);
        var monitorsAsleepDesktopHw = new HardwareProfileSnapshot("Intel Core i5-13600K", "NVIDIA GeForce RTX 4060", true, false, false, true, false, false, 0, false, false, false, PlatformRole: AcpiPlatformRole.Desktop, ChassisTypes: [3], OsProductType: 1);
        var headlessIntegratedHw = new HardwareProfileSnapshot("Intel Core i5-13600", "Intel UHD Graphics 770", false, false, false, true, false, false, 0, false, false, false, PlatformRole: AcpiPlatformRole.Desktop, ChassisTypes: [3], OsProductType: 1);
        var laptopHw = new HardwareProfileSnapshot("Intel Core Ultra 7 155H", "Intel Arc Graphics", false, true, true, false, true, true, 1, false, true, false, PlatformRole: AcpiPlatformRole.Mobile, ChassisTypes: [10], PcSystemType: 2, OsProductType: 1);
        var serverHw = new HardwareProfileSnapshot("Intel Xeon E-2388G", "Microsoft Basic Display Adapter", false, false, false, true, false, false, 0, false, false, true, PlatformRole: AcpiPlatformRole.EnterpriseServer, ChassisTypes: [23], OsProductType: 3);

        Assert.Equal(MachineArchetype.DesktopGamingWorkstation, MachineArchetypeDetector.Detect(desktopHw));
        Assert.Equal(MachineArchetype.DesktopGamingWorkstation, MachineArchetypeDetector.Detect(desktopUpsHw));
        Assert.Equal(MachineArchetype.DesktopGamingWorkstation, MachineArchetypeDetector.Detect(hdmiDesktopHw));
        Assert.Equal(MachineArchetype.DesktopGamingWorkstation, MachineArchetypeDetector.Detect(monitorsAsleepDesktopHw));
        Assert.Equal(MachineArchetype.HtpcHomeServer, MachineArchetypeDetector.Detect(headlessIntegratedHw));
        Assert.Equal(MachineArchetype.ModernStandbyLaptop, MachineArchetypeDetector.Detect(laptopHw));
        Assert.Equal(MachineArchetype.HtpcHomeServer, MachineArchetypeDetector.Detect(serverHw));

        // First launch on Modern Standby laptop silently seeds laptop defaults & priors
        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var telemetry = new ScriptedTelemetryProvider(Snap());
        var power = new StubS0ixPowerController();
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);

        using (var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan,
            initialNowUtc: T0,
            hardwareProfileProvider: new StubHardwareProfileProvider(laptopHw)))
        {
            Assert.Equal(MachineArchetype.ModernStandbyLaptop, coord.DetectedArchetype);
            Assert.Equal(MachineArchetype.ModernStandbyLaptop, coord.EffectiveArchetype);
            Assert.Equal(HeuristicSensitivity.Balanced, coord.Settings.Heuristic.Sensitivity);
            Assert.Equal(15, coord.Settings.Heuristic.LowBatteryForceSleepPercent);
            Assert.True(coord.Settings.Heuristic.EnableLidClosedHotBagGuard);
            Assert.True(coord.Settings.Heuristic.AdaptiveHibernate);
        }

        // User quiet override updates preset without wiping AppCare / undo history
        using (var coord2 = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan,
            initialNowUtc: T0.AddMinutes(1),
            hardwareProfileProvider: new StubHardwareProfileProvider(laptopHw)))
        {
            coord2.SetArchetypeOverride(MachineArchetype.HtpcHomeServer, T0.AddMinutes(2));
            Assert.Equal(MachineArchetype.HtpcHomeServer, coord2.EffectiveArchetype);
            Assert.Equal(0, coord2.Settings.Heuristic.RdpIdleFallbackMinutes);
            Assert.Equal(0, coord2.Settings.Heuristic.StreamIdleFallbackMinutes);
            Assert.False(coord2.Settings.Heuristic.EnableLidClosedHotBagGuard);
        }

        // Verify archetype-conditioned priors differentiate laptop vs HTPC
        Assert.True(
            ActivityPriors.Get(ActivityFlags.WatchingVideo, MachineArchetype.HtpcHomeServer).DefaultSleepWaitMinutes
            > ActivityPriors.Get(ActivityFlags.Normal, MachineArchetype.ModernStandbyLaptop).DefaultSleepWaitMinutes);
    }

    [Fact]
    public void MachineArchetype_HardwareFirstClassification_HandlesFutureGpus_Ups_ServerRoles_And_StrictMediaRules()
    {
        // 1. Desktop tower + unknown future discrete GPU running apollo, sunshine, perplexity, and active SMB port 445 -> DesktopGamingWorkstation
        var gamingDesktopRunningStreamsAndSmb = new HardwareProfileSnapshot(
            CpuName: "AMD Ryzen 7 5800X3D",
            PrimaryGpuName: "FutureCorp Quantum 9000",
            HasDiscreteGpu: true,
            HasBattery: false,
            IsModernStandbyS0ix: false,
            SupportsS3: true,
            IsHibernateAvailable: true,
            HasLid: false,
            ActiveDisplayCount: 1,
            HasExternalMonitor: true,
            HasInternalPanel: false,
            HasInboundServerActivityOrShares: MachineArchetypeDetector.HasDedicatedMediaServerActivity(
                ["apollo", "sunshine", "perplexity", "audioduplex"],
                [445]),
            PlatformRole: AcpiPlatformRole.Desktop,
            ChassisTypes: [3],
            PcSystemType: 1,
            OsProductType: 1);
        Assert.False(gamingDesktopRunningStreamsAndSmb.HasInboundServerActivityOrShares);
        Assert.Equal(MachineArchetype.DesktopGamingWorkstation, MachineArchetypeDetector.Detect(gamingDesktopRunningStreamsAndSmb));

        // Even if HasInboundServerActivityOrShares were true, a discrete-GPU desktop with an active display stays DesktopGamingWorkstation
        var discreteDesktopWithMedia = gamingDesktopRunningStreamsAndSmb with { HasInboundServerActivityOrShares = true };
        Assert.Equal(MachineArchetype.DesktopGamingWorkstation, MachineArchetypeDetector.Detect(discreteDesktopWithMedia));

        // 2. Desktop tower + discrete GPU with a USB UPS (HasBattery = true, PlatformRole = Desktop/Workstation, chassis 3/7) -> DesktopGamingWorkstation
        foreach (var role in new[] { AcpiPlatformRole.Desktop, AcpiPlatformRole.Workstation })
        {
            foreach (var chassis in new[] { 3, 7 })
            {
                var upsDesktop = new HardwareProfileSnapshot(
                    "AMD Ryzen 7 5800X3D", "FutureCorp Quantum 9000", true, HasBattery: true,
                    false, true, true, false, 1, true, false, false,
                    PlatformRole: role, ChassisTypes: [chassis], PcSystemType: 1, OsProductType: 1);
                Assert.Equal(MachineArchetype.DesktopGamingWorkstation, MachineArchetypeDetector.Detect(upsDesktop));
            }
        }

        // 3. ACPI PlatformRole.Slate / Mobile, mobile chassis, and unknown-role battery fallback -> ModernStandbyLaptop
        Assert.Equal(MachineArchetype.ModernStandbyLaptop, MachineArchetypeDetector.Detect(
            new HardwareProfileSnapshot("CPU", "iGPU", false, false, true, false, true, false, 1, false, true, false, PlatformRole: AcpiPlatformRole.Slate)));
        Assert.Equal(MachineArchetype.ModernStandbyLaptop, MachineArchetypeDetector.Detect(
            new HardwareProfileSnapshot("CPU", "iGPU", false, true, true, false, true, true, 1, false, true, false, PlatformRole: AcpiPlatformRole.Mobile)));
        Assert.Equal(MachineArchetype.ModernStandbyLaptop, MachineArchetypeDetector.Detect(
            new HardwareProfileSnapshot("CPU", "iGPU", false, true, false, true, true, false, 1, false, true, false, PlatformRole: AcpiPlatformRole.Unspecified)));

        // 4. Server OS, Server/Appliance ACPI roles, Server chassis, or headless desktop -> HtpcHomeServer
        Assert.Equal(MachineArchetype.HtpcHomeServer, MachineArchetypeDetector.Detect(
            new HardwareProfileSnapshot("CPU", "GPU", true, false, false, true, false, false, 1, true, false, false, PlatformRole: AcpiPlatformRole.SohoServer)));
        Assert.Equal(MachineArchetype.HtpcHomeServer, MachineArchetypeDetector.Detect(
            new HardwareProfileSnapshot("CPU", "GPU", true, false, false, true, false, false, 1, true, false, false, PlatformRole: AcpiPlatformRole.AppliancePc)));
        Assert.Equal(MachineArchetype.HtpcHomeServer, MachineArchetypeDetector.Detect(
            new HardwareProfileSnapshot("CPU", "GPU", true, false, false, true, false, false, 1, true, false, false, PlatformRole: AcpiPlatformRole.PerformanceServer)));
        Assert.Equal(MachineArchetype.HtpcHomeServer, MachineArchetypeDetector.Detect(
            new HardwareProfileSnapshot("CPU", "GPU", true, false, false, true, false, false, 1, true, false, false, OsProductType: 3)));
        foreach (var serverChassis in new[] { 17, 23, 25, 28, 29 })
        {
            Assert.Equal(MachineArchetype.HtpcHomeServer, MachineArchetypeDetector.Detect(
                new HardwareProfileSnapshot("CPU", "GPU", true, false, false, true, false, false, 1, true, false, false, ChassisTypes: [serverChassis])));
        }
        // Desktop with discrete GPU launched with monitors asleep or over RDP (HasActiveDisplay == false) stays DesktopGamingWorkstation
        Assert.Equal(MachineArchetype.DesktopGamingWorkstation, MachineArchetypeDetector.Detect(
            new HardwareProfileSnapshot("AMD Ryzen 7 5800X3D", "NVIDIA GeForce RTX 4070 SUPER", HasDiscreteGpu: true, false, false, true, true, false, 0, false, false, false, PlatformRole: AcpiPlatformRole.Desktop, ChassisTypes: [3], HasActiveDisplayOverride: false)));

        // Non-discrete-GPU headless desktop (HasDiscreteGpu == false && HasActiveDisplay == false) -> HtpcHomeServer
        Assert.Equal(MachineArchetype.HtpcHomeServer, MachineArchetypeDetector.Detect(
            new HardwareProfileSnapshot("CPU", "iGPU", HasDiscreteGpu: false, false, false, true, false, false, 0, false, false, false, PlatformRole: AcpiPlatformRole.Desktop, ChassisTypes: [3], HasActiveDisplayOverride: false)));

        // 5. Non-discrete-GPU mini PC: exact media server or media port -> HtpcHomeServer; substring lookalike -> DesktopGamingWorkstation
        var miniPcJellyfin = new HardwareProfileSnapshot(
            "Intel N100", "Intel UHD Graphics", HasDiscreteGpu: false, HasBattery: false,
            false, true, true, false, 1, true, false,
            HasInboundServerActivityOrShares: MachineArchetypeDetector.HasDedicatedMediaServerActivity(["jellyfin.exe"]),
            PlatformRole: AcpiPlatformRole.Desktop, ChassisTypes: [35], PcSystemType: 1, OsProductType: 1);
        Assert.Equal(MachineArchetype.HtpcHomeServer, MachineArchetypeDetector.Detect(miniPcJellyfin));

        var miniPcPlexPort = miniPcJellyfin with
        {
            HasInboundServerActivityOrShares = MachineArchetypeDetector.HasDedicatedMediaServerActivity(["explorer"], [32400])
        };
        Assert.Equal(MachineArchetype.HtpcHomeServer, MachineArchetypeDetector.Detect(miniPcPlexPort));

        var miniPcLookalike = miniPcJellyfin with
        {
            HasInboundServerActivityOrShares = MachineArchetypeDetector.HasDedicatedMediaServerActivity(["audioduplex", "perplexity", "apollo", "sunshine"], [445])
        };
        Assert.False(miniPcLookalike.HasInboundServerActivityOrShares);
        Assert.Equal(MachineArchetype.DesktopGamingWorkstation, MachineArchetypeDetector.Detect(miniPcLookalike));
    }

    [Fact]
    public void GpuArchitectureClassifier_ClassifiesByHardwareFlagsAndUma_IndependentOfDescriptionStrings()
    {
        const ulong oneGiB = GpuArchitectureClassifier.DedicatedVramFallbackThresholdBytes;

        // Misleading integrated-sounding name with D3D12 UMA == false -> discrete
        var unknownFutureDiscrete = new GpuAdapterFacts(
            VendorId: 0x9999, Flags: 0, DedicatedVideoMemoryBytes: 12UL * oneGiB,
            WddmSoftwareDevice: false, WddmIndirectDisplayDevice: false,
            WddmHybridDiscrete: false, WddmHybridIntegrated: false,
            D3d12Uma: false, Description: "FutureCorp Integrated Graphics 1");
        Assert.True(GpuArchitectureClassifier.IsDiscreteAdapter(unknownFutureDiscrete));

        // Misleading discrete-sounding name with D3D12 UMA == true -> integrated
        var integratedWithDiscreteName = new GpuAdapterFacts(
            VendorId: 0x1002, Flags: 0, DedicatedVideoMemoryBytes: 2UL * oneGiB,
            WddmSoftwareDevice: false, WddmIndirectDisplayDevice: false,
            WddmHybridDiscrete: false, WddmHybridIntegrated: false,
            D3d12Uma: true, Description: "NVIDIA GeForce RTX 9999 Virtual Integrated");
        Assert.False(GpuArchitectureClassifier.IsDiscreteAdapter(integratedWithDiscreteName));

        // WDDM HybridDiscrete vs HybridIntegrated
        var hybridDiscrete = new GpuAdapterFacts(0x1234, 0, 512UL * 1024 * 1024, WddmHybridDiscrete: true, Description: "Muxed Discrete");
        var hybridIntegrated = new GpuAdapterFacts(0x1234, 0, 4UL * oneGiB, WddmHybridIntegrated: true, D3d12Uma: false, Description: "Muxed iGPU");
        Assert.True(GpuArchitectureClassifier.IsDiscreteAdapter(hybridDiscrete));
        Assert.False(GpuArchitectureClassifier.IsDiscreteAdapter(hybridIntegrated));

        // Software / WARP / IndirectDisplay adapters are always excluded
        var warpAdapter = new GpuAdapterFacts(0x1414, 0, 8UL * oneGiB, D3d12Uma: false, Description: "Microsoft Basic Render Driver");
        var flagSoftwareAdapter = new GpuAdapterFacts(0x10DE, GpuArchitectureClassifier.DxgiAdapterFlagSoftware, 8UL * oneGiB, D3d12Uma: false);
        var wddmSoftware = new GpuAdapterFacts(0x10DE, 0, 8UL * oneGiB, WddmSoftwareDevice: true, D3d12Uma: false);
        var wddmIndirect = new GpuAdapterFacts(0x10DE, 0, 8UL * oneGiB, WddmIndirectDisplayDevice: true, D3d12Uma: false);
        Assert.False(GpuArchitectureClassifier.IsDiscreteAdapter(warpAdapter));
        Assert.False(GpuArchitectureClassifier.IsDiscreteAdapter(flagSoftwareAdapter));
        Assert.False(GpuArchitectureClassifier.IsDiscreteAdapter(wddmSoftware));
        Assert.False(GpuArchitectureClassifier.IsDiscreteAdapter(wddmIndirect));

        // DedicatedVideoMemory fallback when D3D12 is unavailable (D3d12Uma == null)
        var fallbackDiscrete = new GpuAdapterFacts(0x7777, 0, oneGiB, D3d12Uma: null, Description: "Fallback dGPU");
        var fallbackIntegrated = new GpuAdapterFacts(0x7777, 0, oneGiB - 1, D3d12Uma: null, Description: "Fallback iGPU");
        Assert.True(GpuArchitectureClassifier.IsDiscreteAdapter(fallbackDiscrete));
        Assert.False(GpuArchitectureClassifier.IsDiscreteAdapter(fallbackIntegrated));

        // Combined selection prefers the discrete adapter description and ignores software adapters
        var all = new[] { warpAdapter, integratedWithDiscreteName, unknownFutureDiscrete };
        Assert.True(GpuArchitectureClassifier.HasDiscreteGpu(all));
        Assert.Equal("FutureCorp Integrated Graphics 1", GpuArchitectureClassifier.SelectPrimaryGpuName(all));
    }

    [Fact]
    public void MachineArchetype_UpgradeAutoHealsPreviousMisdetectedBaselineWhenOverrideIsAuto()
    {
        var desktopHw = new HardwareProfileSnapshot(
            "AMD Ryzen 7 5800X3D", "NVIDIA GeForce RTX 4070 SUPER", true, false,
            false, true, true, false, 1, true, false, false,
            PlatformRole: AcpiPlatformRole.Desktop, ChassisTypes: [3], PcSystemType: 1, OsProductType: 1);

        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var settings = configStore.Load();
        settings.DetectedArchetype = MachineArchetype.HtpcHomeServer;
        settings.ArchetypeOverride = MachineArchetype.Auto;
        configStore.Save(settings, T0);
        configStore.SaveHeuristicBaseline(new HeuristicBaselineState
        {
            Archetype = MachineArchetype.HtpcHomeServer,
            HardwareCapabilityHash = HardwareCapabilityHasher.ComputeHash(desktopHw)
        }, T0);

        var telemetry = new ScriptedTelemetryProvider(Snap());
        var power = new StubS0ixPowerController();
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);

        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan,
            initialNowUtc: T0.AddMinutes(5),
            hardwareProfileProvider: new StubHardwareProfileProvider(desktopHw));

        Assert.Equal(MachineArchetype.DesktopGamingWorkstation, coord.DetectedArchetype);
        Assert.Equal(MachineArchetype.DesktopGamingWorkstation, coord.EffectiveArchetype);
        Assert.Equal(MachineArchetype.DesktopGamingWorkstation, configStore.LoadHeuristicBaseline()!.Archetype);
    }

    // ---------- 5. Per-SID Storage, Migration, Hardware Hash, 90d Pruning, Export/Import & Dropout Freezing ----------

    [Fact]
    public void PerSidStore_SqlV3Preservation_AndProfileV1ToV2Upgrade_PreserveAllData()
    {
        // 1. SQLite stays cleanly at v3 (profile metadata lives in per-SID learned-profile.json)
        var dbPath = Path.Combine(Path.GetTempPath(), $"wakeguard_v3_mig_{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg_prof_{Guid.NewGuid():N}", "learned-profile.json");
        try
        {
            var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
            using (var conn = new SqliteConnection(connStr))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE app_settings (key TEXT PRIMARY KEY, value TEXT NOT NULL, updated_utc TEXT NOT NULL);
                    CREATE TABLE request_entities (id INTEGER PRIMARY KEY AUTOINCREMENT, caller_type TEXT NOT NULL, canonical_name TEXT NOT NULL, canonical_key TEXT NOT NULL UNIQUE, resolved_path TEXT, status TEXT NOT NULL, is_managed INTEGER NOT NULL DEFAULT 0, is_drifted INTEGER NOT NULL DEFAULT 0, desired_override_types TEXT NOT NULL DEFAULT '', last_observed_override_types TEXT NOT NULL DEFAULT '', observed_request_types TEXT NOT NULL DEFAULT '', last_reason TEXT, user_note TEXT, date_added_utc TEXT NOT NULL, first_seen_utc TEXT NOT NULL, last_seen_utc TEXT NOT NULL, last_violation_utc TEXT, total_violation_count INTEGER NOT NULL DEFAULT 0);
                    CREATE TABLE request_entity_instances (id INTEGER PRIMARY KEY AUTOINCREMENT, entity_id INTEGER NOT NULL, raw_caller_name TEXT NOT NULL, hardware_instance_id TEXT NOT NULL DEFAULT '', resolved_path TEXT, is_override_active INTEGER NOT NULL DEFAULT 0, first_seen_utc TEXT NOT NULL, last_seen_utc TEXT NOT NULL, seen_count INTEGER NOT NULL DEFAULT 1, UNIQUE(entity_id, raw_caller_name, hardware_instance_id));
                    CREATE TABLE poll_snapshots (id INTEGER PRIMARY KEY AUTOINCREMENT, captured_utc TEXT NOT NULL, active_plan_guid TEXT NOT NULL, active_plan_name TEXT NOT NULL, display_timeout_sec INTEGER NOT NULL, sleep_timeout_sec INTEGER NOT NULL, effective_idle_sec INTEGER NOT NULL, display_state TEXT NOT NULL, active_request_count INTEGER NOT NULL, blocking_request_count INTEGER NOT NULL, active_entities_json TEXT NOT NULL, is_display_violating INTEGER NOT NULL, is_sleep_violating INTEGER NOT NULL, trigger_reason TEXT NOT NULL);
                    CREATE TABLE sleep_violations (id INTEGER PRIMARY KEY AUTOINCREMENT, violation_type TEXT NOT NULL, started_utc TEXT NOT NULL, ended_utc TEXT, duration_over_timeout_sec INTEGER NOT NULL DEFAULT 0, max_idle_sec INTEGER NOT NULL DEFAULT 0, active_plan_guid TEXT NOT NULL, active_plan_name TEXT NOT NULL, configured_timeout_sec INTEGER NOT NULL, end_reason TEXT);
                    CREATE TABLE violation_culprits (id INTEGER PRIMARY KEY AUTOINCREMENT, violation_id INTEGER NOT NULL, entity_id INTEGER NOT NULL, request_types TEXT NOT NULL, reason TEXT, audio_sessions_summary TEXT, UNIQUE(violation_id, entity_id));
                    CREATE TABLE managed_settings (id INTEGER PRIMARY KEY AUTOINCREMENT, setting_key TEXT NOT NULL UNIQUE, category TEXT NOT NULL, scope_id TEXT NOT NULL, display_name TEXT NOT NULL, original_value TEXT NOT NULL, desired_value TEXT NOT NULL, last_observed_value TEXT, is_locked INTEGER NOT NULL DEFAULT 0, lock_reason TEXT, is_managed INTEGER NOT NULL DEFAULT 1, last_checked_utc TEXT, updated_utc TEXT NOT NULL);
                    CREATE TABLE change_log (id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp_utc TEXT NOT NULL, action_type TEXT NOT NULL, entity_id INTEGER, setting_key TEXT, target_description TEXT NOT NULL, previous_value TEXT, new_value TEXT, command_executed TEXT, exit_code INTEGER, succeeded INTEGER NOT NULL, error_message TEXT, initiator TEXT NOT NULL);
                    CREATE TABLE external_notes (id INTEGER PRIMARY KEY AUTOINCREMENT, note_key TEXT NOT NULL UNIQUE, title TEXT NOT NULL, content TEXT NOT NULL, is_seed INTEGER NOT NULL DEFAULT 0, updated_utc TEXT NOT NULL);
                    CREATE TABLE heuristic_history (minute_utc INTEGER PRIMARY KEY, score REAL NOT NULL, hold_threshold REAL NOT NULL, release_threshold REAL NOT NULL, phase INTEGER NOT NULL, is_holding INTEGER NOT NULL, label TEXT);
                    PRAGMA user_version = 3;
                    """;
                cmd.ExecuteNonQuery();
            }

            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            Assert.Equal(3, WakeGuardDatabase.CurrentSchemaVersion);

            using (var conn = db.OpenConnection())
            {
                using var ver = conn.CreateCommand();
                ver.CommandText = "PRAGMA user_version;";
                Assert.Equal(3L, Convert.ToInt64(ver.ExecuteScalar()));

                using var tbl = conn.CreateCommand();
                tbl.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='user_profile_meta';";
                Assert.Null(tbl.ExecuteScalar());
            }

            // 2. Legacy SQLite v1 heuristic_baseline upgrades losslessly into per-SID v2 file
            var store = new WakeGuardStore(db);
            var legacyState = new HeuristicBaselineState
            {
                SchemaVersion = 1,
                Signals = new Dictionary<string, SignalBaselineRecord>(StringComparer.OrdinalIgnoreCase)
                {
                    [HeuristicBaselineTracker.KeyNetwork] = new SignalBaselineRecord
                    {
                        SignalKey = HeuristicBaselineTracker.KeyNetwork,
                        MedianP50 = 42.0,
                        UpperP85 = 90.0,
                        MadSpread = 12.0,
                        QuietSampleMinutes = 45.0,
                        LastUpdatedUtc = T0
                    }
                },
                AppCare = new Dictionary<string, AppCareRecord>(StringComparer.OrdinalIgnoreCase)
                {
                    ["blender"] = new AppCareRecord { Care = 4.0, Ignore = 0.0, LastUpdatedUtc = T0 }
                }
            };
            store.SetAppSetting(SleepControlConfigStore.HeuristicBaselineKey, System.Text.Json.JsonSerializer.Serialize(legacyState), T0);

            var userStore = new UserLearnedProfileStore(profilePath);
            var configStore = new SleepControlConfigStore(store, userStore);
            var loaded = configStore.LoadHeuristicBaseline();

            Assert.NotNull(loaded);
            Assert.Equal(HeuristicBaselineState.CurrentSchemaVersion, loaded!.SchemaVersion);
            Assert.True(File.Exists(profilePath));
            Assert.Equal(42.0, loaded.Signals[HeuristicBaselineTracker.KeyNetworkDown].MedianP50);
            Assert.Equal(4.0, loaded.AppCare["blender"].Care);

            // Default per-SID path resolves inside %LocalAppData%\WakeGuard\Profiles\<SID>\learned-profile.json
            var defaultPath = UserLearnedProfileStore.GetDefaultProfilePath("S-1-5-21-1001");
            Assert.Contains(Path.Combine("WakeGuard", "Profiles", "S-1-5-21-1001", "learned-profile.json"), defaultPath);
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal"); } catch { }
            try { if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm"); } catch { }
            try { var dir = Path.GetDirectoryName(profilePath); if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void HardwareHashChange_SoftensMaturityWithoutWipingAppCareOrUndoHistory()
    {
        var tracker = CreateWarmTracker(T0);
        tracker.RecordAppFeedback(new[] { "blender" }, cared: true, T0);
        tracker.RecordAppFeedback(new[] { "blender" }, cared: true, T0.AddMinutes(1));
        tracker.RecordAppDisplayOutcome("code", premature: true, T0);
        tracker.GetRecord(HeuristicBaselineTracker.KeyGpu).IsPruned = true;
        tracker.GetRecord(HeuristicBaselineTracker.KeyGpu).ReliabilityWeight = 0.1;

        var oldHash = HardwareCapabilityHasher.ComputeHash("Intel Core i7-12700K", "NVIDIA RTX 3080", isModernStandbyS0ix: false, hasBattery: false);
        var newHash = HardwareCapabilityHasher.ComputeHash("AMD Ryzen 9 7950X", "NVIDIA RTX 4090", isModernStandbyS0ix: false, hasBattery: false);

        // First stamp records hash without softening
        Assert.False(tracker.ApplyHardwareCapabilityHash(oldHash, T0));
        Assert.Equal(30.0, tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).QuietSampleMinutes);

        // Matching hash is a no-op
        Assert.False(tracker.ApplyHardwareCapabilityHash(oldHash, T0.AddMinutes(5)));

        // Hardware swap softens maturity and un-prunes signals while preserving AppCare and undo history
        Assert.True(tracker.ApplyHardwareCapabilityHash(newHash, T0.AddMinutes(10)));
        Assert.True(tracker.GetRecord(HeuristicBaselineTracker.KeyCpu).QuietSampleMinutes <= 8.0);
        Assert.False(tracker.GetRecord(HeuristicBaselineTracker.KeyGpu).IsPruned);
        Assert.Equal(AppCareVerdict.Protected, tracker.GetAppCare("blender"));
        Assert.True(tracker.GetLearnedAdjustments().Count >= 2);
        Assert.Equal(newHash, tracker.State.HardwareCapabilityHash);
    }

    [Fact]
    public void NinetyDayPruning_AndPortableJsonExportImport_WorkCleanly()
    {
        var tracker = CreateWarmTracker(T0);
        var oldDate = T0.AddDays(-95);
        var recentDate = T0.AddDays(-30);

        tracker.State.AppHabits["oldapp"] = new AppHabitRecord { LastUpdatedUtc = oldDate, PatienceMinutes = 4.0, PatienceUpdatedUtc = oldDate };
        tracker.State.AppHabits["recentapp"] = new AppHabitRecord { LastUpdatedUtc = recentDate, PatienceMinutes = 2.0, PatienceUpdatedUtc = recentDate };
        tracker.State.AppCare["oldcare"] = new AppCareRecord { Care = 3.0, LastUpdatedUtc = oldDate };
        tracker.State.AppCare["recentcare"] = new AppCareRecord { Care = 3.0, LastUpdatedUtc = recentDate };
        tracker.State.LearnedAppKinds["oldgame"] = new LearnedAppKindRecord { GameMinutes = 120, GameDays = 3, LastSeenUtc = oldDate };
        tracker.State.LearnedAppKinds["recentgame"] = new LearnedAppKindRecord { GameMinutes = 120, GameDays = 3, LastSeenUtc = recentDate };
        tracker.State.RecurringJobs["oldjob"] = new RecurringJobRecord { StartsUtc = [oldDate] };
        tracker.State.RecurringJobs["recentjob"] = new RecurringJobRecord { StartsUtc = [oldDate, recentDate] };
        tracker.State.PendingAway = new PendingAwayEpisode { StartUtc = T0.AddMinutes(-5), LastSeenUtc = T0, ForegroundApp = "recentapp" };

        var pruned = tracker.PruneUnusedAppEntries(T0);
        Assert.Equal(4, pruned);
        Assert.False(tracker.State.AppHabits.ContainsKey("oldapp"));
        Assert.True(tracker.State.AppHabits.ContainsKey("recentapp"));
        Assert.False(tracker.State.AppCare.ContainsKey("oldcare"));
        Assert.True(tracker.State.AppCare.ContainsKey("recentcare"));
        Assert.False(tracker.State.LearnedAppKinds.ContainsKey("oldgame"));
        Assert.True(tracker.State.LearnedAppKinds.ContainsKey("recentgame"));
        Assert.False(tracker.State.RecurringJobs.ContainsKey("oldjob"));
        Assert.Single(tracker.State.RecurringJobs["recentjob"].StartsUtc);

        // Export excludes transient PendingAway & raw logs; import onto new hardware softens maturity
        tracker.State.HardwareCapabilityHash = HardwareCapabilityHasher.ComputeHash("CPU-A", "GPU-A", false, false);
        var exportedJson = UserLearnedProfileStore.ExportToJson(tracker.State, T0);
        Assert.DoesNotContain("poll_snapshots", exportedJson);
        Assert.DoesNotContain("heuristic_history", exportedJson);
        Assert.Contains("\"PendingAway\": null", exportedJson);

        var targetHash = HardwareCapabilityHasher.ComputeHash("CPU-B", "GPU-B", true, true);
        var imported = UserLearnedProfileStore.ImportFromJson(exportedJson, T0.AddHours(1), targetHash);
        Assert.True(imported.MaturitySoftenedForHardwareChange);
        Assert.Equal(AppCareVerdict.Protected, new HeuristicBaselineTracker(imported.Baseline, T0.AddHours(1)).GetAppCare("recentcare"));
        Assert.Equal(targetHash, imported.Baseline.HardwareCapabilityHash);
    }

    [Fact]
    public void SensorDropout_FreezesGpuAndDiskBaselinesWithoutCorruptingFloorsOrConfidence()
    {
        var tracker = CreateWarmTracker(T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, EnableGpuSignal = true, EnableDiskIoSignal = true };
        eval.Reset(T0);

        var gpuBefore = tracker.GetRecord(HeuristicBaselineTracker.KeyGpu);
        var diskBefore = tracker.GetRecord(HeuristicBaselineTracker.KeyDiskIo);
        var gpuSnapBefore = (gpuBefore.MedianP50, gpuBefore.UpperP85, gpuBefore.QuietSampleMinutes, gpuBefore.ReliabilityWeight);
        var diskSnapBefore = (diskBefore.MedianP50, diskBefore.UpperP85, diskBefore.QuietSampleMinutes, diskBefore.ReliabilityWeight);

        // Temporary GPU and Disk counter dropout + NaN attempt directly on tracker
        tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyGpu, double.NaN, 2.5, 1.0, false, T0.AddMinutes(1), []);
        tracker.ObserveWorkSample(HeuristicBaselineTracker.KeyDiskIo, -5.0, 1.0, T0.AddMinutes(1));

        for (var i = 1; i <= 5; i++)
        {
            var rDrop = eval.Evaluate(
                cfg,
                Snap(keyboardIdle: TimeSpan.FromMinutes(6 + i), mouseIdle: TimeSpan.FromMinutes(6 + i), gpu: 0.0, gpuAvail: false, disk: 0.0, diskAvail: false),
                T0.AddMinutes(i));
            var gpuRow = Assert.Single(rDrop.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyGpu);
            Assert.Equal(SignalReliabilityStatus.Unavailable, gpuRow.Status);
            Assert.Contains("frozen", gpuRow.ReasonText, StringComparison.OrdinalIgnoreCase);
            var diskRow = Assert.Single(rDrop.Signals, s => s.SignalKey == HeuristicBaselineTracker.KeyDiskIo);
            Assert.Equal(SignalReliabilityStatus.Unavailable, diskRow.Status);
            Assert.Contains("frozen", diskRow.ReasonText, StringComparison.OrdinalIgnoreCase);
        }

        // Exact floors, confidence, and weights remain frozen
        Assert.Equal(gpuSnapBefore, (gpuBefore.MedianP50, gpuBefore.UpperP85, gpuBefore.QuietSampleMinutes, gpuBefore.ReliabilityWeight));
        Assert.Equal(diskSnapBefore, (diskBefore.MedianP50, diskBefore.UpperP85, diskBefore.QuietSampleMinutes, diskBefore.ReliabilityWeight));

        // First recovery tick enters 10s settle window without corrupting floors even on transient post-dropout spike
        eval.Evaluate(
            cfg,
            Snap(keyboardIdle: TimeSpan.FromMinutes(12), mouseIdle: TimeSpan.FromMinutes(12), gpu: 95.0, gpuAvail: true, disk: 80.0, diskAvail: true),
            T0.AddMinutes(6));
        Assert.Equal(gpuSnapBefore.QuietSampleMinutes, gpuBefore.QuietSampleMinutes);
        Assert.Equal(diskSnapBefore.QuietSampleMinutes, diskBefore.QuietSampleMinutes);
    }

    // ---------- 6. Pre-Phase 6 Audit Regression Tests ----------

    [Fact]
    public void JsonImport_WithNullStartsUtcAndNullLearnedAdjustments_NormalizesWithoutThrowing()
    {
        const string json = """
            {
              "ProfileSchemaVersion": 2,
              "ExportedUtc": "2026-12-14T10:00:00Z",
              "Archetype": "DesktopGamingWorkstation",
              "Baseline": {
                "SchemaVersion": 2,
                "Signals": {},
                "AppHabits": {
                  "code": { "AwayCounts": null, "LastUpdatedUtc": "2026-12-14T09:00:00Z" }
                },
                "RecurringJobs": {
                  "backupjob": { "StartsUtc": null }
                },
                "LearnedAdjustments": [ null ]
              }
            }
            """;

        var imported = UserLearnedProfileStore.ImportFromJson(json, T0);
        var tracker = new HeuristicBaselineTracker(imported.Baseline, T0);

        Assert.Empty(tracker.GetLearnedAdjustments());
        Assert.False(imported.Baseline.RecurringJobs.ContainsKey("backupjob"));
        Assert.NotNull(imported.Baseline.AppHabits["code"].AwayCounts);
        Assert.Equal(AwayBuckets.Count, imported.Baseline.AppHabits["code"].AwayCounts.Length);
    }

    [Fact]
    public void HotBagThermalGuard_IgnoresNullAndOutOfRangeBatteryPercent_PreventingPhantomDrop()
    {
        var guard = new HotBagThermalGuard();

        // Win32 BatteryLifePercent=255 -> null unknown reading; must NEVER seed a phantom 100% baseline
        var unknown1 = guard.Evaluate(
            Snap(hasBattery: true, isOnBattery: true, batteryPercent: null, isLidClosed: true, keyboardIdle: TimeSpan.FromMinutes(2), mouseIdle: TimeSpan.FromMinutes(2)),
            TimeSpan.FromMinutes(2),
            T0,
            enabled: true);
        Assert.False(unknown1.IsTriggered);

        // Next sample arrives at 60% -> only one valid sample so far, no phantom 100% -> 60% drain!
        var firstReal = guard.Evaluate(
            Snap(hasBattery: true, isOnBattery: true, batteryPercent: 60, isLidClosed: true, keyboardIdle: TimeSpan.FromMinutes(3), mouseIdle: TimeSpan.FromMinutes(3)),
            TimeSpan.FromMinutes(3),
            T0.AddMinutes(1),
            enabled: true);
        Assert.False(firstReal.IsTriggered);

        // Passing out-of-range 255 directly also does not trigger
        var outOfRange = guard.Evaluate(
            Snap(hasBattery: true, isOnBattery: true, batteryPercent: 255, isLidClosed: true, keyboardIdle: TimeSpan.FromMinutes(4), mouseIdle: TimeSpan.FromMinutes(4)),
            TimeSpan.FromMinutes(4),
            T0.AddMinutes(2),
            enabled: true);
        Assert.False(outOfRange.IsTriggered);
    }

    [Fact]
    public void QuickWake_ActivityNormalDisplayPatience_ExtendsDisplayOffMin_EvenWhenRoutineLearningOffOrCustomQuietSet()
    {
        var tracker = CreateWarmTracker(T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        var cfgNoRoutine = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Responsive, // DisplayOff = 3m, Quiet = 10m
            EnableAdaptiveRoutineLearning = false,
            TurnOffDisplaysBeforeSleep = true
        };

        var baseline = eval.Evaluate(cfgNoRoutine, Snap(foregroundApp: null), T0.AddSeconds(10));
        Assert.NotNull(baseline.DisplayOffRemaining);
        var baseDisplayMinutes = (baseline.QuietElapsed + baseline.DisplayOffRemaining!.Value).TotalMinutes;

        // Quick-wake under ActivityFlags.Normal and null foreground app -> ActivityDisplayPatience for Normal
        eval.MarkDisplayTurnedOff(T0.AddMinutes(2), ActivityFlags.Normal, foregroundApp: null, wasExplicitDeparture: false);
        eval.Evaluate(cfgNoRoutine, Snap(keyboardIdle: TimeSpan.FromSeconds(1), foregroundApp: null), T0.AddMinutes(2).AddSeconds(2));
        var patienceNormal = tracker.GetActivityDisplayPatienceMinutes(ActivityFlags.Normal, T0.AddMinutes(2).AddSeconds(2));
        Assert.Equal(1.0, patienceNormal, 3);

        // Verify ActivityDisplayPatience applies cleanly when session patience is cleared and routine learning is off
        eval.Reset(T0.AddMinutes(3));
        var afterResetNoRoutine = eval.Evaluate(cfgNoRoutine, Snap(foregroundApp: null), T0.AddMinutes(3).AddSeconds(10));
        Assert.NotNull(afterResetNoRoutine.DisplayOffRemaining);
        var afterDisplayMinutes = (afterResetNoRoutine.QuietElapsed + afterResetNoRoutine.DisplayOffRemaining!.Value).TotalMinutes;
        Assert.Equal(baseDisplayMinutes + patienceNormal, afterDisplayMinutes, 2);

        // Also applies when CustomQuietMinutesAc is configured and routine learning is enabled
        var cfgCustom = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Responsive,
            CustomQuietMinutesAc = 30,
            FollowWindowsTimers = false,
            EnableAdaptiveRoutineLearning = true,
            TurnOffDisplaysBeforeSleep = true
        };
        var baseCustom = 3.0; // Responsive DisplayOff = 3m, capped below custom quiet 30m
        var withCustom = eval.Evaluate(cfgCustom, Snap(foregroundApp: null), T0.AddMinutes(4));
        Assert.NotNull(withCustom.DisplayOffRemaining);
        var customDisplayMinutes = (withCustom.QuietElapsed + withCustom.DisplayOffRemaining!.Value).TotalMinutes;
        Assert.True(customDisplayMinutes >= baseCustom + patienceNormal - 0.01);
        Assert.Equal(30.0, withCustom.QuietTarget.TotalMinutes, 2);
    }

    [Fact]
    public async Task S0ix_SuspendClearsQuickWakeMarker_AndCooperativeSleepTurnsOffDisplaysWithoutSetSuspendState()
    {
        var s0ixCaps = new SystemPowerCapabilities(StandbyMode.ModernStandbyS0ix, true, false, true, true, true);
        var telemetry = new ScriptedTelemetryProvider(Snap(keyboardIdle: TimeSpan.FromMinutes(2), mouseIdle: TimeSpan.FromMinutes(2), cpu: 2.0, foregroundApp: "notepad.exe"));
        var power = new StubS0ixPowerController { Capabilities = s0ixCaps };
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);

        using var db = new TempDatabaseFixture();
        var configStore = new SleepControlConfigStore(db.Store);
        var cfg = configStore.Load();
        cfg.Mode = SleepControlMode.Heuristic;
        cfg.Heuristic.Sensitivity = HeuristicSensitivity.Responsive;
        cfg.Heuristic.CustomQuietMinutesAc = 10;
        cfg.Heuristic.PreSleepWarningSeconds = 0;
        cfg.Heuristic.FollowWindowsTimers = false;
        cfg.Heuristic.EnableAdaptiveRoutineLearning = false;
        configStore.Save(cfg, T0);

        using var coord = new SleepControlCoordinator(
            configStore, db.Store, telemetry, power, () => [], () => plan, initialNowUtc: T0);

        // 1. NotifySystemSuspending clears pending quick-wake marker so waking immediately after does not teach false patience
        coord.NotifySystemSuspending(T0.AddSeconds(5));
        telemetry.Next = Snap(keyboardIdle: TimeSpan.FromSeconds(1), foregroundApp: "notepad.exe");
        var postWake = await coord.TickAsync(T0.AddSeconds(6));
        Assert.Equal(0.0, configStore.LoadHeuristicBaseline()!.LearnedAdjustments.Count);
        Assert.Equal(0.0, postWake.HeuristicEval!.SessionExtraPatienceMinutes);

        // 2. Normal idle sleep on S0ix uses cooperative TurnOffDisplays instead of SetSuspendState(hibernate: false)
        telemetry.Next = Snap(keyboardIdle: TimeSpan.FromMinutes(20), mouseIdle: TimeSpan.FromMinutes(20), cpu: 1.5, gpu: 1.0, disk: 0.5, foregroundApp: "notepad.exe");
        await coord.TickAsync(T0.AddMinutes(1));
        await coord.TickAsync(T0.AddMinutes(6));
        await coord.TickAsync(T0.AddMinutes(12));

        Assert.True(power.DisplayOffCalls >= 1);
        Assert.DoesNotContain(PowerCompletionAction.Sleep, power.ExecutedActions);

        // Immediate wake after S0ix cooperative sleep must NOT trigger bogus quick-wake learning
        telemetry.Next = Snap(keyboardIdle: TimeSpan.FromSeconds(1), foregroundApp: "notepad.exe");
        await coord.TickAsync(T0.AddMinutes(12).AddSeconds(2));
        Assert.DoesNotContain(configStore.LoadHeuristicBaseline()!.LearnedAdjustments,
            l => l.Kind is LearnedAdjustmentKind.AppDisplayPatience or LearnedAdjustmentKind.ActivityDisplayPatience);

        // 3. Emergency hot-bag on S0ix still invokes ExecutePowerAction(Hibernate) directly
        telemetry.Next = Snap(keyboardIdle: TimeSpan.FromMinutes(2), mouseIdle: TimeSpan.FromMinutes(2), hasBattery: true, isOnBattery: true, batteryPercent: 80, isLidClosed: true);
        await coord.TickAsync(T0.AddMinutes(13));
        telemetry.Next = Snap(keyboardIdle: TimeSpan.FromMinutes(4), mouseIdle: TimeSpan.FromMinutes(4), hasBattery: true, isOnBattery: true, batteryPercent: 76, isLidClosed: true);
        await coord.TickAsync(T0.AddMinutes(15));
        Assert.Contains(PowerCompletionAction.Hibernate, power.ExecutedActions);
    }

    [Fact]
    public void MigratingLegacyV1Profile_StampsDefaultTimestamps_SoEntriesSurviveDayZeroAndPruneAfter90Days()
    {
        var legacy = new HeuristicBaselineState
        {
            SchemaVersion = 1,
            AppHabits = new Dictionary<string, AppHabitRecord>(StringComparer.OrdinalIgnoreCase)
            {
                ["legacyapp"] = new AppHabitRecord { PatienceMinutes = 3.0 }
            },
            AppCare = new Dictionary<string, AppCareRecord>(StringComparer.OrdinalIgnoreCase)
            {
                ["legacycare"] = new AppCareRecord { Care = 3.0 }
            },
            LearnedAppKinds = new Dictionary<string, LearnedAppKindRecord>(StringComparer.OrdinalIgnoreCase)
            {
                ["legacygame"] = new LearnedAppKindRecord { GameMinutes = 90, GameDays = 2 }
            }
        };

        var migrated = LearnedProfileMigrator.MigrateToCurrent(legacy, T0);
        Assert.Equal(T0, migrated.AppHabits["legacyapp"].LastUpdatedUtc);
        Assert.Equal(T0, migrated.AppCare["legacycare"].LastUpdatedUtc);
        Assert.Equal(T0, migrated.LearnedAppKinds["legacygame"].LastSeenUtc);

        var tracker = new HeuristicBaselineTracker(migrated, T0);
        // Zero entries pruned on migration day
        Assert.Equal(0, tracker.PruneUnusedAppEntries(T0));
        Assert.True(migrated.AppHabits.ContainsKey("legacyapp"));
        Assert.True(migrated.AppCare.ContainsKey("legacycare"));
        Assert.True(migrated.LearnedAppKinds.ContainsKey("legacygame"));

        // After 91 unused days, all 3 entries enter the pruning window cleanly
        Assert.Equal(3, tracker.PruneUnusedAppEntries(T0.AddDays(91)));
        Assert.Empty(migrated.AppHabits);
        Assert.Empty(migrated.AppCare);
        Assert.Empty(migrated.LearnedAppKinds);
    }

    private sealed class ScriptedTelemetryProvider(SystemTelemetrySnapshot initial) : ISystemTelemetryProvider
    {
        public SystemTelemetrySnapshot Next { get; set; } = initial;

        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx, bool pollXInput, bool includeProcesses, bool pollAudioPlayback,
            bool pollFullscreen, bool pollSystemResources, IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan, bool pollGameDetection = false, GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75, bool pollRemoteSession = false) => Next;

        public IReadOnlyList<string> GetNetworkAdapterNames() => [];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class StubS0ixPowerController : ISystemPowerController
    {
        public SystemPowerCapabilities Capabilities { get; set; } = new(
            StandbyMode.ModernStandbyS0ix, true, false, true, true, true);
        public int DisplayOffCalls { get; private set; }
        public List<PowerCompletionAction> ExecutedActions { get; } = [];
        public string CurrentExecutionStateSummary => "ES_CONTINUOUS";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;

        public SystemPowerCapabilities GetPowerCapabilities() => Capabilities;
        public bool IsHibernateAvailable() => Capabilities.IsHibernateAvailable;
        public bool IsModernStandbyS0ix() => Capabilities.IsModernStandbyS0ix;

        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason) =>
            new(true, "SetThreadExecutionState");
        public PowerCommandResult ClearKeepAwakeHold() => new(true, "Clear");
        public PowerCommandResult TurnOffDisplays() { DisplayOffCalls++; return new(true, "DisplayOff"); }
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action) { ExecutedActions.Add(action); return new(true, action.ToString()); }
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "powercfg"));
        public void Dispose() { }
    }

    private sealed class StubHardwareProfileProvider(HardwareProfileSnapshot snapshot) : IHardwareProfileProvider
    {
        public HardwareProfileSnapshot Probe() => snapshot;
    }
}
