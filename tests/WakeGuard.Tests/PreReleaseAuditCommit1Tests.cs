using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class PreReleaseAuditCommit1Tests
{
    private sealed class StubTelemetry(
        Func<DateTimeOffset, SystemTelemetrySnapshot>? factory = null) : ISystemTelemetryProvider
    {
        public bool IsOnBattery { get; set; }
        public TimeSpan Idle { get; set; } = TimeSpan.FromMinutes(30);

        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx, bool pollXInput, bool includeProcesses, bool pollAudioPlayback,
            bool pollFullscreen, bool pollSystemResources, IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan, bool pollGameDetection = false, GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75, bool pollRemoteSession = false)
        {
            var now = DateTimeOffset.UtcNow;
            if (factory is not null)
            {
                return factory(now);
            }
            return new SystemTelemetrySnapshot(
                now, 1.0, 2.0, new Dictionary<string, double>(),
                HasBattery: IsOnBattery, IsOnBattery: IsOnBattery, BatteryPercent: IsOnBattery ? 80 : null,
                new HashSet<string>(), Idle, Idle, Idle, TimeSpan.MaxValue,
                false, 0, 0, 0, false, [], 0, false, null, "AcceptsNotifications",
                false, [], activePlan?.SchemeGuid, activePlan?.SchemeName ?? "Balanced",
                GpuUsagePercent: 1.0, IsGpuTelemetryAvailable: true,
                DiskIoMBps: 0.1, IsDiskTelemetryAvailable: true,
                ExternalRequests: activeExternalRequests);
        }

        public IReadOnlyList<string> GetNetworkAdapterNames() => ["Ethernet"];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class StubPower : ISystemPowerController
    {
        public SystemPowerCapabilities Capabilities { get; set; } = new(
            StandbyMode.ClassicS3, false, true, true, false, false);
        public List<PowerCompletionAction> ExecutedActions { get; } = [];
        public List<Guid> SetPlanCalls { get; } = [];
        public int TurnOffDisplaysCalls { get; private set; }

        public string CurrentExecutionStateSummary => "ES_CONTINUOUS";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;
        public bool IsHibernateAvailable() => Capabilities.IsHibernateAvailable;
        public bool IsModernStandbyS0ix() => Capabilities.IsModernStandbyS0ix;
        public SystemPowerCapabilities GetPowerCapabilities() => Capabilities;
        public PowerCommandResult ApplyKeepAwakeHold(bool s, bool d, bool sh, string r) => new(true, "hold");
        public PowerCommandResult ClearKeepAwakeHold() => new(true, "clear");
        public PowerCommandResult TurnOffDisplays()
        {
            TurnOffDisplaysCalls++;
            return new(true, "display-off");
        }
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction a)
        {
            ExecutedActions.Add(a);
            return new(true, $"exec:{a}");
        }
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid g, CancellationToken ct = default)
        {
            SetPlanCalls.Add(g);
            return Task.FromResult(new PowerCommandResult(true, $"plan:{g:D}"));
        }
        public void Dispose() { }
    }

    private sealed class StubMitigationController : ISystemMitigationController
    {
        public bool FailReverts { get; set; }
        public Func<Task>? OnApplyAsync { get; set; }
        public List<string> Applied { get; } = [];
        public List<string> Reverted { get; } = [];

        public async Task<PowerCommandResult> ApplyTemporaryRequestOverrideAsync(
            CallerType callerType, string rawCallerName, PowerRequestTypeFlags flags, CancellationToken ct = default)
        {
            Applied.Add($"override:{rawCallerName}");
            if (OnApplyAsync is not null) await OnApplyAsync();
            return new PowerCommandResult(true, "powercfg apply");
        }

        public Task<PowerCommandResult> RemoveTemporaryRequestOverrideAsync(
            CallerType callerType, string rawCallerName, PowerRequestTypeFlags previousFlags, CancellationToken ct = default)
        {
            Reverted.Add($"override:{rawCallerName}");
            return Task.FromResult(new PowerCommandResult(!FailReverts, "powercfg remove", FailReverts ? 1 : 0, FailReverts ? "access denied" : null));
        }

        public async Task<PowerCommandResult> ApplyTemporaryDisableDeviceWakeAsync(string deviceName, CancellationToken ct = default)
        {
            Applied.Add($"wake:{deviceName}");
            if (OnApplyAsync is not null) await OnApplyAsync();
            return new PowerCommandResult(true, "powercfg disable", AppliedTarget: deviceName);
        }

        public Task<PowerCommandResult> RestoreDeviceWakeAsync(string deviceName, CancellationToken ct = default)
        {
            Reverted.Add($"wake:{deviceName}");
            return Task.FromResult(new PowerCommandResult(!FailReverts, "powercfg enable", FailReverts ? 1 : 0, FailReverts ? "device busy" : null));
        }
    }

    private sealed class NoopRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    private static (string Dir, WakeGuardDatabase Db, WakeGuardStore Store, UserLearnedProfileStore ProfileStore, SleepControlConfigStore ConfigStore)
        CreateTempStores()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg-audit1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var db = new WakeGuardDatabase(Path.Combine(dir, "wg.db"), disablePooling: true);
        db.Initialize();
        var store = new WakeGuardStore(db);
        var profileStore = new UserLearnedProfileStore(Path.Combine(dir, "learned-profile.json"));
        var configStore = new SleepControlConfigStore(store, profileStore);
        return (dir, db, store, profileStore, configStore);
    }

    private static void TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private static TemporaryMitigationRecord MakeSystemMitigation(string id, string key, string target, DateTimeOffset now) => new()
    {
        MitigationId = id,
        Kind = MitigationKind.TemporaryRequestOverride,
        State = MitigationState.Active,
        TargetName = target,
        CanonicalKey = key,
        RawTargetName = target,
        CallerType = CallerType.Process,
        RequestScope = WakelockRequestScope.SystemSleep,
        CreatedUtc = now,
        ExpiresUtc = now.AddHours(24)
    };

    private static HeuristicBaselineState SeedNightRoutine(DateTimeOffset baseUtc)
    {
        var tracker = new HeuristicBaselineTracker(null, baseUtc.AddDays(-25));
        for (var d = 0; d < 21; d++)
        {
            var day = baseUtc.Date.AddDays(-21 + d);
            var eveningStart = new DateTimeOffset(day.Year, day.Month, day.Day, 20, 0, 0, TimeSpan.Zero);
            var nightStart = new DateTimeOffset(day.Year, day.Month, day.Day, 23, 0, 0, TimeSpan.Zero);
            tracker.RecordAway(new RecordedAway(eveningStart, TimeSpan.FromMinutes(10), AwayContext.Normal), eveningStart.AddMinutes(15));
            tracker.RecordAway(new RecordedAway(nightStart, TimeSpan.FromHours(9), AwayContext.Normal), nightStart.AddHours(9));
        }
        return tracker.State;
    }

    [Fact]
    public void StandbyPolicy_S0ixAdaptiveHibernateOnAc_AllowsHibernateOnlyWhenOptedInAndAvailable()
    {
        var s0ixWithHib = new SystemPowerCapabilities(
            StandbyMode.ModernStandbyS0ix, true, false, IsHibernateAvailable: true, HasLid: true, HasBattery: true);
        var s0ixNoHib = s0ixWithHib with { IsHibernateAvailable = false };

        var defaultDecision = StandbyPolicy.Resolve(
            s0ixWithHib, PowerCompletionAction.Sleep,
            preferAdaptiveHibernate: true, isLowBatteryOverride: false, isEmergencyHibernate: false,
            allowHibernateOnS0ix: false);
        Assert.Equal(PowerCompletionAction.Sleep, defaultDecision.EffectiveSleepAction);
        Assert.True(defaultDecision.CooperateWithNativeStandbyToHibernate);

        var acOptInDecision = StandbyPolicy.Resolve(
            s0ixWithHib, PowerCompletionAction.Sleep,
            preferAdaptiveHibernate: true, isLowBatteryOverride: false, isEmergencyHibernate: false,
            adaptiveHibernateReason: "long absence (AC power opt-in)",
            allowHibernateOnS0ix: true);
        Assert.Equal(PowerCompletionAction.Hibernate, acOptInDecision.EffectiveSleepAction);

        var noHibFallback = StandbyPolicy.Resolve(
            s0ixNoHib, PowerCompletionAction.Sleep,
            preferAdaptiveHibernate: true, isLowBatteryOverride: false, isEmergencyHibernate: false,
            allowHibernateOnS0ix: true);
        Assert.Equal(PowerCompletionAction.Sleep, noHibFallback.EffectiveSleepAction);
    }

    [Fact]
    public async Task Coordinator_S0ixOnAc_WithAdaptiveHibernateOnAc_ExecutesHibernate()
    {
        var (dir, _, store, _, configStore) = CreateTempStores();
        try
        {
            var baseDay = new DateTimeOffset(2026, 9, 28, 23, 25, 0, TimeSpan.Zero);
            var localDt = new DateTime(2026, 9, 28, 23, 25, 0, DateTimeKind.Local);
            var now = new DateTimeOffset(localDt, TimeZoneInfo.Local.GetUtcOffset(localDt));
            var baseline = new HeuristicBaselineTracker(null, now.AddDays(-25));
            for (var d = 0; d < 21; d++)
            {
                var day = now.Date.AddDays(-21 + d);
                var nightDt = new DateTime(day.Year, day.Month, day.Day, 23, 0, 0, DateTimeKind.Local);
                var nightStart = new DateTimeOffset(nightDt, TimeZoneInfo.Local.GetUtcOffset(nightDt));
                baseline.RecordAway(new RecordedAway(nightStart, TimeSpan.FromHours(9), AwayContext.Normal), nightStart.AddHours(9));
            }
            configStore.SaveHeuristicBaseline(baseline.State, now.AddMinutes(-30));

            var settings = configStore.Load();
            settings.Mode = SleepControlMode.Heuristic;
            settings.Heuristic.AdaptiveHibernate = true;
            settings.Heuristic.AdaptiveHibernateOnAc = true;
            settings.Heuristic.SleepAction = PowerCompletionAction.Sleep;
            settings.Heuristic.PreSleepWarningSeconds = 0;
            configStore.Save(settings, now.AddMinutes(-30));

            var power = new StubPower
            {
                Capabilities = new SystemPowerCapabilities(StandbyMode.ModernStandbyS0ix, true, false, true, true, false)
            };
            var tel = new StubTelemetry { IsOnBattery = false, Idle = TimeSpan.FromMinutes(25) };
            using var coord = new SleepControlCoordinator(
                configStore, store, tel, power, () => [], () => null,
                countdownPrompter: _ => Task.FromResult(CountdownOutcome.Confirmed),
                initialNowUtc: now.AddMinutes(-25));

            // Advance ticks until quiet target fires
            for (var i = 0; i < 6 && power.ExecutedActions.Count == 0; i++)
            {
                tel.Idle = TimeSpan.FromMinutes(25 + i * 15);
                await coord.TickAsync(now.AddMinutes(i * 15));
            }

            Assert.Contains(PowerCompletionAction.Hibernate, power.ExecutedActions);
            Assert.Equal(0, power.TurnOffDisplaysCalls);
            _ = baseDay;
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ReloadFromStoreAsync_RevertsActiveMitigations_RestoresPowerPlan_AndRetainsFailedReverts()
    {
        var (dir, _, store, _, configStore) = CreateTempStores();
        try
        {
            var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
            var origPlan = Guid.NewGuid();
            var otherPlan = Guid.NewGuid();
            var currentPlan = origPlan;

            var mits = new HeuristicMitigationStoreState();
            mits.ActiveMitigations.Add(MakeSystemMitigation("m-ok", "PROCESS:ok.exe", "ok.exe", now));
            mits.ActiveMitigations.Add(MakeSystemMitigation("m-fail", "PROCESS:fail.exe", "fail.exe", now));
            configStore.SaveHeuristicMitigations(mits, now);

            var s = configStore.Load();
            s.Mode = SleepControlMode.Heuristic;
            s.AutoSleep.AutoPowerPlanSwitchEnabled = true;
            s.AutoSleep.RestorePreviousPlanOnDisarm = true;
            configStore.Save(s, now);

            var power = new StubPower();
            var mitCtrl = new StubMitigationController { FailReverts = true };
            using var coord = new SleepControlCoordinator(
                configStore, store, new StubTelemetry(), power,
                () => [], () => new ActivePowerPlanInfo(currentPlan, "Test", 600, 900),
                initialNowUtc: now, mitigationController: mitCtrl);

            var imported = new HeuristicMitigationStoreState();
            configStore.SaveHeuristicMitigations(imported, now.AddMinutes(1));
            var s2 = configStore.Load();
            s2.Mode = SleepControlMode.MonitorOnly;
            configStore.Save(s2, now.AddMinutes(1));

            await coord.ReloadFromStoreAsync(now.AddMinutes(2));

            Assert.Contains("override:ok.exe", mitCtrl.Reverted);
            Assert.Contains("override:fail.exe", mitCtrl.Reverted);
            // Failed-to-revert system mitigations must be retained for retry
            var remaining = coord.GetActiveTemporaryMitigations();
            Assert.Contains(remaining, m => m.MitigationId == "m-ok");
            Assert.Contains(remaining, m => m.MitigationId == "m-fail");

            // Also verify ReloadFromStoreAsync restores the Auto-Sleep previous power plan
            coord.UpdateSettings(cfg =>
            {
                cfg.AutoSleep.AutoPowerPlanSwitchEnabled = true;
                cfg.AutoSleep.RestorePreviousPlanOnDisarm = true;
            }, nowOverrideUtc: now.AddMinutes(3));
            coord.SetMode(SleepControlMode.AutoSleep, nowOverrideUtc: now.AddMinutes(3));
            currentPlan = otherPlan;
            await coord.ReloadFromStoreAsync(now.AddMinutes(4));
            Assert.Contains(origPlan, power.SetPlanCalls);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task FactoryReset_SurfacesFailedTempReverts_AndDirectResetRevertsMitigationsAndPlan()
    {
        var (dir, _, store, _, configStore) = CreateTempStores();
        try
        {
            var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
            var origPlan = Guid.NewGuid();
            var currentPlan = origPlan;

            var mits = new HeuristicMitigationStoreState();
            mits.ActiveMitigations.Add(MakeSystemMitigation("m-stuck", "PROCESS:stuck.exe", "stuck.exe", now));
            configStore.SaveHeuristicMitigations(mits, now);

            var s = configStore.Load();
            s.Mode = SleepControlMode.Heuristic;
            s.AutoSleep.AutoPowerPlanSwitchEnabled = true;
            s.AutoSleep.RestorePreviousPlanOnDisarm = true;
            configStore.Save(s, now);

            var power = new StubPower();
            var mitCtrl = new StubMitigationController { FailReverts = true };
            using var coord = new SleepControlCoordinator(
                configStore, store, new StubTelemetry(), power,
                () => [], () => new ActivePowerPlanInfo(currentPlan, "Test", 600, 900),
                initialNowUtc: now, mitigationController: mitCtrl);

            var factoryReset = new FactoryResetService(store, configStore, coord, new RevertAllService(store, new NoopRunner()));
            var result = await factoryReset.ExecuteAsync(revertOsChanges: false, nowOverrideUtc: now.AddMinutes(1));

            Assert.True(result.OsRevertErrors >= 1);
            Assert.Contains(result.Errors, e => e.Contains("stuck.exe", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(coord.GetActiveTemporaryMitigations(), m => m.MitigationId == "m-stuck");

            // Now re-enable AutoPowerPlanSwitchEnabled (factory reset cleared settings), allow revert,
            // and call ResetToFactoryDefaultsAsync directly after capturing an AutoSleep plan
            coord.UpdateSettings(cfg =>
            {
                cfg.AutoSleep.AutoPowerPlanSwitchEnabled = true;
                cfg.AutoSleep.RestorePreviousPlanOnDisarm = true;
            }, nowOverrideUtc: now.AddMinutes(2));
            coord.SetMode(SleepControlMode.AutoSleep, nowOverrideUtc: now.AddMinutes(2));
            currentPlan = Guid.NewGuid();
            mitCtrl.FailReverts = false;
            await coord.ResetToFactoryDefaultsAsync(now.AddMinutes(3));

            Assert.Contains(origPlan, power.SetPlanCalls);
            Assert.Empty(coord.GetActiveTemporaryMitigations());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Dispose_DuringInFlightApplySystemMitigation_DoesNotThrowAndRevertsOrphan()
    {
        var (dir, _, store, _, configStore) = CreateTempStores();
        try
        {
            var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
            var s = configStore.Load();
            s.Mode = SleepControlMode.Heuristic;
            s.Heuristic.GhostWakeObservationMinutes = 4;
            s.Heuristic.RepeatGhostWakeThreshold = 2;
            s.Heuristic.EnableTemporarySystemMitigations = true;
            configStore.Save(s, now);

            var applyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var mitCtrl = new StubMitigationController
            {
                OnApplyAsync = async () =>
                {
                    applyEntered.TrySetResult();
                    await releaseApply.Task.ConfigureAwait(false);
                }
            };

            var coord = new SleepControlCoordinator(
                configStore, store, new StubTelemetry { Idle = TimeSpan.FromMinutes(15) }, new StubPower(),
                () => [], () => null, initialNowUtc: now, mitigationController: mitCtrl);

            var btWake1 = new LastWakeInfo(now, "Intel(R) Wireless Bluetooth(R)", "Bluetooth Radio", "EventLog");
            var btWake2 = new LastWakeInfo(now.AddHours(1), "Intel(R) Wireless Bluetooth(R)", "Bluetooth Radio", "EventLog");
            coord.NotifySystemResumed(now, btWake1);
            await coord.TickAsync(now.AddMinutes(5));
            coord.NotifySystemResumed(now.AddHours(1), btWake2);

            var tickTask = Task.Run(() => coord.TickAsync(now.AddHours(1).AddMinutes(5)));
            await applyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Dispose while ApplySystemMitigationAsync is blocked (times out on _tickLock wait)
            var disposeTask = Task.Run(coord.Dispose);
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

            // Now let the apply finish — coordinator must immediately revert the newly applied OS change
            releaseApply.TrySetResult();
            await tickTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Contains("wake:Intel(R) Wireless Bluetooth(R)", mitCtrl.Applied);
            Assert.Contains("wake:Intel(R) Wireless Bluetooth(R)", mitCtrl.Reverted);
            Assert.Empty(coord.GetActiveTemporaryMitigations());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task UndoLearnedAdjustment_And_AlwaysAllow_RetainSystemMitigationOnRevertFailure()
    {
        var (dir, _, store, _, configStore) = CreateTempStores();
        try
        {
            var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
            var baseline = new HeuristicBaselineTracker(null, now).State;
            baseline.LearnedAdjustments.Add(new LearnedAdjustment
            {
                Id = "adj-lock",
                AtUtc = now,
                Kind = LearnedAdjustmentKind.WakelockAutoIgnore,
                Subject = "noisy.exe",
                WakelockCanonicalKey = "PROCESS:noisy.exe",
                Description = "Auto-ignored noisy.exe"
            });
            configStore.SaveHeuristicBaseline(baseline, now);

            var mits = new HeuristicMitigationStoreState();
            mits.ActiveMitigations.Add(MakeSystemMitigation("m-noisy", "PROCESS:noisy.exe", "noisy.exe", now));
            mits.ActiveMitigations.Add(MakeSystemMitigation("m-allow", "PROCESS:allow.exe", "allow.exe", now));
            configStore.SaveHeuristicMitigations(mits, now);

            var mitCtrl = new StubMitigationController { FailReverts = true };
            using var coord = new SleepControlCoordinator(
                configStore, store, new StubTelemetry(), new StubPower(),
                () => [], () => null, initialNowUtc: now, mitigationController: mitCtrl);

            await coord.UndoLearnedAdjustmentAsync("adj-lock", now.AddMinutes(1));
            Assert.Contains(coord.GetActiveTemporaryMitigations(), m => m.MitigationId == "m-noisy");

            var allowReturned = await coord.AlwaysAllowHeuristicTargetAsync("m-allow", now.AddMinutes(2));
            Assert.False(allowReturned);
            Assert.Contains(coord.GetActiveTemporaryMitigations(), m => m.MitigationId == "m-allow");
            Assert.Contains(store.GetChangeLog(50), e => e.ErrorMessage?.Contains("device busy", StringComparison.OrdinalIgnoreCase) == true || e.ErrorMessage?.Contains("access denied", StringComparison.OrdinalIgnoreCase) == true);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void UserLearnedProfileStore_TransientLock_DoesNotCorruptOrOverwritePrimary()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg-lock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "learned-profile.json");
            var store = new UserLearnedProfileStore(path);
            var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

            var stateV1 = new HeuristicBaselineTracker(null, now).State;
            store.Save(stateV1, now);
            var stateV2 = SeedNightRoutine(now);
            store.Save(stateV2, now.AddMinutes(5)); // writes stateV1 into .bak

            // Exclusive lock without sharing -> sustained IOException
            using (var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var fallback = store.Load(now.AddMinutes(10));
                Assert.NotNull(fallback);
                Assert.False(File.Exists(store.CorruptBackupFilePath));
            }

            // Primary must still be untouched (still holds stateV2, not overwritten by .bak)
            var reloaded = store.Load(now.AddMinutes(11));
            Assert.NotNull(reloaded);
            Assert.Equal(now.AddMinutes(5), reloaded!.LastSavedUtc);

            // Without .bak, sustained exclusive lock must throw IOException rather than return null
            if (File.Exists(store.BackupFilePath))
            {
                File.Delete(store.BackupFilePath);
            }
            using (var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() => store.Load(now.AddMinutes(12)));
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Coordinator_ExecutePowerAction_StillExecutesWhenBaselineSaveThrowsIoException()
    {
        var (dir, _, store, profileStore, configStore) = CreateTempStores();
        try
        {
            var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
            var s = configStore.Load();
            s.Mode = SleepControlMode.Heuristic;
            s.Heuristic.SleepAction = PowerCompletionAction.Sleep;
            s.Heuristic.PreSleepWarningSeconds = 0;
            configStore.Save(s, now);

            var power = new StubPower();
            var tel = new StubTelemetry { Idle = TimeSpan.FromMinutes(180) };
            using var coord = new SleepControlCoordinator(
                configStore, store, tel, power, () => [], () => null,
                countdownPrompter: _ => Task.FromResult(CountdownOutcome.Confirmed),
                initialNowUtc: now);

            // Lock the profile directory path with an exclusive handle on the file so Save throws IOException
            File.WriteAllText(profileStore.ProfileFilePath, "{}");
            using var lockHandle = new FileStream(profileStore.ProfileFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            for (var i = 0; i < 6 && power.ExecutedActions.Count == 0; i++)
            {
                tel.Idle = TimeSpan.FromMinutes(180 + i * 30);
                await coord.TickAsync(now.AddMinutes(i * 30));
            }

            Assert.Contains(PowerCompletionAction.Sleep, power.ExecutedActions);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }
}
