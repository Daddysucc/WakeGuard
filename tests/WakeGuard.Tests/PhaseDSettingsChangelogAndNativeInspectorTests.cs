using System.Text.Json;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class PhaseDSettingsChangelogAndNativeInspectorTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly TempDatabaseFixture _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void LegacyJson_MigratesPresenceAndMediaFromActiveMode_AndMapsStartupMode()
    {
        // Legacy JSON without PresenceAndMedia or StartupBehavior (Mode = AutoSleep)
        const string legacyAutoSleepJson = """
            {
              "Mode": 2,
              "KeepAwake": { "StartupMode": 2, "StartupDurationMinutes": 45 },
              "AutoSleep": {
                "SleepAction": 4,
                "PreSleepWarningSeconds": 45,
                "MouseJitterTolerancePx": 22,
                "EnableGameDetection": false,
                "UnattendedGameFallbackMinutes": 90,
                "GameAltTabGraceSeconds": 120,
                "RespectActiveRdpSession": false,
                "RdpIdleFallbackMinutes": 30,
                "StreamIdleFallbackMinutes": 180,
                "StreamEndedGraceMinutes": 10,
                "StreamClientIdleMinutes": 40
              },
              "Heuristic": {
                "SleepAction": 3,
                "MouseJitterTolerancePx": 8
              }
            }
            """;

        _db.Store.SetAppSetting(SleepControlConfigStore.SettingsKey, legacyAutoSleepJson, T0);
        var configStore = new SleepControlConfigStore(_db.Store);
        var loaded = configStore.Load();

        Assert.Equal(StartupBehavior.StartHeuristic, loaded.StartupBehavior);
        Assert.Equal(PowerCompletionAction.Hibernate, loaded.PresenceAndMedia.SleepAction);
        Assert.Equal(45, loaded.PresenceAndMedia.PreSleepWarningSeconds);
        Assert.Equal(22, loaded.PresenceAndMedia.MouseJitterTolerancePx);
        Assert.False(loaded.PresenceAndMedia.EnableGameDetection);
        Assert.Equal(90, loaded.PresenceAndMedia.UnattendedGameFallbackMinutes);
        Assert.Equal(120, loaded.PresenceAndMedia.GameAltTabGraceSeconds);
        Assert.False(loaded.PresenceAndMedia.RespectActiveRdpSession);
        Assert.Equal(30, loaded.PresenceAndMedia.RdpIdleFallbackMinutes);
        Assert.Equal(180, loaded.PresenceAndMedia.StreamIdleFallbackMinutes);
        Assert.Equal(10, loaded.PresenceAndMedia.StreamEndedGraceMinutes);
        Assert.Equal(40, loaded.PresenceAndMedia.StreamClientIdleMinutes);

        // Synced into both Heuristic and AutoSleep mirrors
        Assert.Equal(PowerCompletionAction.Hibernate, loaded.Heuristic.SleepAction);
        Assert.Equal(22, loaded.Heuristic.MouseJitterTolerancePx);
        Assert.Equal(40, loaded.Heuristic.StreamClientIdleMinutes);

        // Legacy AlwaysMonitorOnly -> ResumeLastMode
        const string legacyDefaultStartup = """
            {
              "Mode": 3,
              "KeepAwake": { "StartupMode": 0 }
            }
            """;
        _db.Store.SetAppSetting(SleepControlConfigStore.SettingsKey, legacyDefaultStartup, T0);
        Assert.Equal(StartupBehavior.ResumeLastMode, configStore.Load().StartupBehavior);
    }

    [Fact]
    public void StartupBehavior_StartsInExactRequestedMode()
    {
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);

        // StartMonitorOnly must NOT arm Heuristic even when saved Mode was Heuristic
        using (var db1 = new TempDatabaseFixture())
        {
            var cs = new SleepControlConfigStore(db1.Store);
            var s = cs.Load();
            s.Mode = SleepControlMode.Heuristic;
            s.StartupBehavior = StartupBehavior.StartMonitorOnly;
            cs.Save(s, T0);

            using var coord = new SleepControlCoordinator(cs, db1.Store, new StubTelemetry(), new StubPower(), () => [], () => plan, initialNowUtc: T0);
            Assert.Equal(SleepControlMode.MonitorOnly, coord.Settings.Mode);
        }

        // StartHeuristic arms Heuristic even when saved Mode was MonitorOnly
        using (var db2 = new TempDatabaseFixture())
        {
            var cs = new SleepControlConfigStore(db2.Store);
            var s = cs.Load();
            s.Mode = SleepControlMode.MonitorOnly;
            s.StartupBehavior = StartupBehavior.StartHeuristic;
            cs.Save(s, T0);

            using var coord = new SleepControlCoordinator(cs, db2.Store, new StubTelemetry(), new StubPower(), () => [], () => plan, initialNowUtc: T0);
            Assert.Equal(SleepControlMode.Heuristic, coord.Settings.Mode);
        }

        // StartKeepAwakePreset starts KeepAwake
        using (var db3 = new TempDatabaseFixture())
        {
            var cs = new SleepControlConfigStore(db3.Store);
            var s = cs.Load();
            s.Mode = SleepControlMode.MonitorOnly;
            s.StartupBehavior = StartupBehavior.StartKeepAwakePreset;
            cs.Save(s, T0);

            using var coord = new SleepControlCoordinator(cs, db3.Store, new StubTelemetry(), new StubPower(), () => [], () => plan, initialNowUtc: T0);
            Assert.Equal(SleepControlMode.KeepAwake, coord.Settings.Mode);
        }

        // ResumeLastMode resumes AutoSleep
        using (var db4 = new TempDatabaseFixture())
        {
            var cs = new SleepControlConfigStore(db4.Store);
            var s = cs.Load();
            s.Mode = SleepControlMode.AutoSleep;
            s.StartupBehavior = StartupBehavior.ResumeLastMode;
            cs.Save(s, T0);

            using var coord = new SleepControlCoordinator(cs, db4.Store, new StubTelemetry(), new StubPower(), () => [], () => plan, initialNowUtc: T0);
            Assert.Equal(SleepControlMode.AutoSleep, coord.Settings.Mode);
        }
    }

    [Fact]
    public void SettingsChangeTracker_DeduplicatesMirroredSharedPolicyFields()
    {
        var tracker = new SettingsChangeTracker();
        var s = new SleepControlSettings();
        var before = SettingsChangeTracker.Flatten(s);

        s.PresenceAndMedia.MouseJitterTolerancePx = 24;
        s.SyncSharedPolicyToModes();
        s.StartupBehavior = StartupBehavior.StartMonitorOnly;
        s.KeepAwake.StartupMode = StartupKeepAwakeMode.AlwaysMonitorOnly;

        tracker.Record(before, SettingsChangeTracker.Flatten(s), T0);
        var settled = tracker.TakeSettled(T0.AddSeconds(10));

        Assert.Equal(2, settled.Count);
        Assert.Contains(settled, c => c.Path == "PresenceAndMedia.MouseJitterTolerancePx" && c.New == "24");
        Assert.Contains(settled, c => c.Path == "StartupBehavior" && c.New == "StartMonitorOnly");
    }

    [Fact]
    public void ChangeLogHygiene_SuppressesSystemHeuristicAdapted_ButKeepsExplicitUserActions()
    {
        var configStore = new SleepControlConfigStore(_db.Store);
        var baseline = new HeuristicBaselineState
        {
            CreatedUtc = T0.AddDays(-1),
            LastSavedUtc = T0.AddHours(-3),
            HardwareCapabilityHash = "OLD-HASH"
        };
        configStore.SaveHeuristicBaseline(baseline, T0.AddHours(-3));

        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        using var coord = new SleepControlCoordinator(
            configStore,
            _db.Store,
            new StubTelemetry(),
            new StubPower(),
            () => [],
            () => plan,
            initialNowUtc: T0,
            hardwareProfileProvider: new StubHardwareProfile());

        // Startup hash change + 3h offline gap must NOT write System HeuristicAdapted entries
        Assert.DoesNotContain(_db.Store.GetChangeLog(50), e =>
            e.ActionType == ChangeActionType.HeuristicAdapted && e.Initiator == ChangeInitiator.System);

        // Explicit user reset still logs cleanly
        coord.ResetHeuristicBaseline(T0.AddSeconds(5));
        Assert.Contains(_db.Store.GetChangeLog(50), e =>
            e.ActionType == ChangeActionType.HeuristicAdapted && e.Initiator == ChangeInitiator.User);
    }

    [Fact]
    public async Task PowerSettingsInspector_UsesNativeInspectorFirst_AndPreservesWolLock()
    {
        var runner = new FakeProcessRunner();
        runner.EnqueueResponse(new ProcessResult(0, "Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced) *\r\n", string.Empty));
        runner.EnqueueResponse(new ProcessResult(0, "HID Keyboard Device (001)\r\n", string.Empty));

        var native = new StubNativeHardwareInspector
        {
            Nics = WindowsNativeHardwareInspector.BuildNicWakePropertyInfos([
                new NativeNicRegistryRecord(
                    "Ethernet",
                    "Realtek Gaming 2.5GbE Family Controller",
                    "802.3",
                    "Up",
                    [
                        new NativeNicPropertyValue("*WakeOnMagicPacket", "Wake on Magic Packet", "1", "Enabled"),
                        new NativeNicPropertyValue("*WakeOnPattern", "Wake on Pattern Match", "0", "Disabled"),
                        new NativeNicPropertyValue("S5WakeOnLan", "S5 Wake on LAN", "1", "Enabled")
                    ])
            ]),
            WakeMeta = new Dictionary<string, WakeDeviceHardwareMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["HID Keyboard Device (001)"] = new("HID Keyboard Device (001)", "Mechanical Keyboard", "USB", @"HID\VID_1234\1", "Keychron")
            }
        };

        var inspector = new WindowsPowerSettingsInspector(_db.Store, runner, new StubPlanValues(), new StubRegistry(), native);
        var snap = await inspector.InspectAsync();

        // Zero powershell.exe spawns!
        Assert.DoesNotContain(runner.ExecutedCommands, c => c.FileName.Contains("powershell", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(3, snap.NicProperties.Count);
        Assert.True(snap.NicProperties.Single(p => p.RegistryKeyword == "*WakeOnMagicPacket").IsLocked);
        Assert.True(snap.NicProperties.Single(p => p.RegistryKeyword == "S5WakeOnLan").IsLocked);
        Assert.False(snap.NicProperties.Single(p => p.RegistryKeyword == "*WakeOnPattern").IsLocked);
        Assert.Equal("Mechanical Keyboard", snap.WakeDevices.Single().FriendlyHardwareName);
        Assert.Equal("USB", snap.WakeDevices.Single().Transport);
    }

    [Fact]
    public async Task PowerSettingsInspector_FallsBackToPowerShell_WhenNativeInspectorThrows()
    {
        var runner = new FakeProcessRunner();
        runner.EnqueueResponse(new ProcessResult(0, "Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced) *\r\n", string.Empty));
        runner.EnqueueResponse(new ProcessResult(0, "HID Keyboard Device (001)\r\n", string.Empty));
        runner.EnqueueResponse(new ProcessResult(0, """
            {
              "Name": "Ethernet",
              "InterfaceDescription": "Intel(R) Ethernet Controller I225-V",
              "MediaType": "802.3",
              "Status": "Up",
              "Properties": { "RegistryKeyword": "*WakeOnMagicPacket", "DisplayName": "Wake on Magic Packet", "RegistryValue": "1", "DisplayValue": "Enabled" }
            }
            """, string.Empty));
        runner.EnqueueResponse(new ProcessResult(0, "[]", string.Empty));

        var throwingNative = new StubNativeHardwareInspector { ThrowOnQuery = true };
        var inspector = new WindowsPowerSettingsInspector(_db.Store, runner, new StubPlanValues(), new StubRegistry(), throwingNative);
        var snap = await inspector.InspectAsync();

        var nic = Assert.Single(snap.NicProperties);
        Assert.True(nic.IsEthernet);
        Assert.True(nic.IsLocked);
        Assert.Contains(runner.ExecutedCommands, c => c.FileName.Contains("powershell", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task KeepAwakeCompletion_HibernateFallsBackToSleep_WhenHibernateUnavailable()
    {
        var configStore = new SleepControlConfigStore(_db.Store);
        var s = configStore.Load();
        s.Mode = SleepControlMode.KeepAwake;
        s.StartupBehavior = StartupBehavior.StartKeepAwakePreset;
        s.KeepAwake.TimerEnabled = true;
        s.KeepAwake.TimerKind = KeepAwakeTimerKind.Duration;
        s.KeepAwake.TimerDurationMinutes = 1;
        s.KeepAwake.StartupDurationMinutes = 1;
        s.KeepAwake.CompletionAction = PowerCompletionAction.Hibernate;
        configStore.Save(s, T0);

        var power = new StubPower { HibernateAvailable = false };
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        using var coord = new SleepControlCoordinator(
            configStore,
            _db.Store,
            new StubTelemetry(),
            power,
            () => [],
            () => plan,
            _ => Task.FromResult(CountdownOutcome.Confirmed),
            initialNowUtc: T0);

        await coord.TickAsync(T0.AddMinutes(2));

        Assert.Contains(PowerCompletionAction.Sleep, power.ExecutedActions);
        Assert.DoesNotContain(PowerCompletionAction.Hibernate, power.ExecutedActions);
    }

    [Fact]
    public void MachineArchetypeSeeder_WritesSharedPresenceAndMedia_AndSurvivesRoundTrip()
    {
        var configStore = new SleepControlConfigStore(_db.Store);
        var s = configStore.Load();
        var baseline = new HeuristicBaselineState();

        MachineArchetypeSeeder.ApplyDefaults(s, baseline, MachineArchetype.ModernStandbyLaptop);
        configStore.Save(s, T0);
        var laptopReloaded = configStore.Load();
        Assert.Equal(45, laptopReloaded.PresenceAndMedia.UnattendedGameFallbackMinutes);
        Assert.Equal(45, laptopReloaded.Heuristic.UnattendedGameFallbackMinutes);
        Assert.Equal(45, laptopReloaded.AutoSleep.UnattendedGameFallbackMinutes);

        MachineArchetypeSeeder.ApplyDefaults(laptopReloaded, baseline, MachineArchetype.HtpcHomeServer);
        configStore.Save(laptopReloaded, T0);
        var htpcReloaded = configStore.Load();
        Assert.Equal(0, htpcReloaded.PresenceAndMedia.StreamIdleFallbackMinutes);
        Assert.Equal(0, htpcReloaded.Heuristic.StreamIdleFallbackMinutes);
        Assert.Equal(0, htpcReloaded.AutoSleep.StreamIdleFallbackMinutes);
    }

    [Fact]
    public void LearnedProfileImport_UnconditionallyPreservesLocalRecentDailyOutcomes()
    {
        var foreign = new HeuristicBaselineState { SchemaVersion = HeuristicBaselineState.CurrentSchemaVersion };
        foreign.RecentDailyOutcomes.Add(new DailyOutcomeBucket { DayKey = "2026-12-09", Sleeps = 99, PrematureSleeps = 50 });
        var doc = new LearnedProfileExportDocument(
            HeuristicBaselineState.CurrentSchemaVersion,
            T0,
            MachineArchetype.DesktopGamingWorkstation,
            foreign);
        var json = JsonSerializer.Serialize(doc);

        var localOutcomes = new List<DailyOutcomeBucket>
        {
            new() { DayKey = "2026-12-10", Sleeps = 3, PrematureSleeps = 0, AwakeWhileAwayMinutes = 12 }
        };

        var result = UserLearnedProfileStore.ImportFromJson(json, T0, preserveLocalOutcomes: localOutcomes);
        var kept = Assert.Single(result.Baseline.RecentDailyOutcomes);
        Assert.Equal("2026-12-10", kept.DayKey);
        Assert.Equal(3, kept.Sleeps);
    }

    [Fact]
    public void NativeHardwareInspector_InferMediaType_ProtectsUnpluggedUsbEthernetDock()
    {
        var mediaType = WindowsNativeHardwareInspector.InferMediaType(
            liveMediaType: null,
            physicalMediaType: 14, // NdisPhysicalMedium802_3
            ifType: 6,             // IF_TYPE_ETHERNET_CSMACD
            characteristics: 0x84,
            adapterName: "Dock Connection",
            ifaceDesc: "Realtek USB FE Family Controller");

        Assert.Equal("802.3", mediaType);
        Assert.True(WolLockGuard.IsEthernetAdapter("Dock Connection", "Realtek USB FE Family Controller", mediaType));
        Assert.True(WolLockGuard.IsLockedNicProperty("Dock Connection", "*WakeOnMagicPacket", "Realtek USB FE Family Controller", mediaType));
    }

    [Fact]
    public void PowerPlanNameResolver_UnknownHistoricalGuid_QueriesFallbackAtMostOnce()
    {
        var runner = new FakeProcessRunner();
        runner.EnqueueResponse(new ProcessResult(0, "Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced) *\r\n", string.Empty));
        var resolver = new PowerPlanNameResolver(runner);
        var unknownGuid = Guid.Parse("deadbeef-1234-5678-9abc-def012345678");

        Assert.Null(resolver.ResolvePlanName(unknownGuid));
        Assert.Null(resolver.ResolvePlanName(unknownGuid));
        Assert.Null(resolver.ResolvePlanName(unknownGuid));

        var powerCfgListCalls = runner.ExecutedCommands.Count(c =>
            c.FileName.Equals("powercfg", StringComparison.OrdinalIgnoreCase)
            && c.Arguments.Count == 1
            && c.Arguments[0] == "/l");
        Assert.Equal(1, powerCfgListCalls);
    }

    private sealed class StubNativeHardwareInspector : INativeHardwareInspector
    {
        public bool ThrowOnQuery { get; set; }
        public IReadOnlyList<NicWakePropertyInfo>? Nics { get; set; }
        public Dictionary<string, WakeDeviceHardwareMetadata>? WakeMeta { get; set; }

        public IReadOnlyList<NicWakePropertyInfo>? TryQueryNicWakeProperties()
        {
            if (ThrowOnQuery) throw new InvalidOperationException("Simulated registry error");
            return Nics;
        }

        public Dictionary<string, WakeDeviceHardwareMetadata>? TryQueryWakeDeviceHardwareNames(IReadOnlyCollection<string> powerCfgDeviceNames)
        {
            if (ThrowOnQuery) throw new InvalidOperationException("Simulated CfgMgr32 error");
            return WakeMeta;
        }
    }

    private sealed class StubPlanValues : IPowerPlanValueReader
    {
        public uint? ReadAcValue(Guid planGuid, Guid subgroupGuid, Guid settingGuid) => 0;
        public uint? ReadDcValue(Guid planGuid, Guid subgroupGuid, Guid settingGuid) => 0;
    }

    private sealed class StubHardwareProfile : IHardwareProfileProvider
    {
        public HardwareProfileSnapshot Probe() => new(
            CpuName: "Test CPU",
            PrimaryGpuName: "Test GPU",
            HasDiscreteGpu: true,
            HasBattery: false,
            IsModernStandbyS0ix: false,
            SupportsS3: true,
            IsHibernateAvailable: true,
            HasLid: false,
            ActiveDisplayCount: 1,
            HasExternalMonitor: true,
            HasInternalPanel: false,
            HasInboundServerActivityOrShares: false);
    }

    private sealed class StubRegistry : IRegistryValueReader
    {
        public int? ReadLocalMachineDword(string subKeyPath, string valueName) => 0;
    }

    private sealed class StubTelemetry : ISystemTelemetryProvider
    {
        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx, bool pollXInput, bool includeProcesses, bool pollAudioPlayback,
            bool pollFullscreen, bool pollSystemResources, IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan, bool pollGameDetection = false, GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75, bool pollRemoteSession = false) =>
            new(
                SampledUtc: T0,
                CpuUsagePercent: 2.0,
                TotalNetworkKBps: 1.0,
                AdapterNetworkKBps: new Dictionary<string, double>(),
                HasBattery: false,
                IsOnBattery: false,
                BatteryPercent: null,
                RunningProcessNames: new HashSet<string>(),
                RawLastInputIdle: TimeSpan.FromMinutes(1),
                KeyboardIdle: TimeSpan.FromMinutes(1),
                MouseIdle: TimeSpan.FromMinutes(1),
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
                ActivePowerPlanGuid: activePlan?.SchemeGuid,
                ActivePowerPlanName: activePlan?.SchemeName ?? "Balanced");

        public IReadOnlyList<string> GetNetworkAdapterNames() => ["Ethernet"];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class StubPower : ISystemPowerController
    {
        public bool HibernateAvailable { get; set; } = true;
        public List<PowerCompletionAction> ExecutedActions { get; } = [];
        public string CurrentExecutionStateSummary => "ES_CONTINUOUS";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;
        public bool IsHibernateAvailable() => HibernateAvailable;
        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason) => new(true, "noop");
        public PowerCommandResult ClearKeepAwakeHold() => new(true, "noop");
        public PowerCommandResult TurnOffDisplays() => new(true, "noop");
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action)
        {
            ExecutedActions.Add(action);
            return new(true, action.ToString());
        }
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "noop"));
        public void Dispose() { }
    }
}
