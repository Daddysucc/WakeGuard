using System.Text.Json;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class FinalAuditStateStorageTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private sealed class StubTelemetry : ISystemTelemetryProvider
    {
        public TimeSpan Idle { get; set; } = TimeSpan.FromMinutes(30);
        public bool IsOnBattery { get; set; }
        public double CpuPercent { get; set; } = 1.0;

        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx, bool pollXInput, bool includeProcesses, bool pollAudioPlayback,
            bool pollFullscreen, bool pollSystemResources, IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan, bool pollGameDetection = false, GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75, bool pollRemoteSession = false) =>
            new(
                T0, CpuPercent, 0.0, new Dictionary<string, double>(),
                HasBattery: IsOnBattery, IsOnBattery: IsOnBattery, BatteryPercent: IsOnBattery ? 80 : null,
                new HashSet<string>(), Idle, Idle, Idle, TimeSpan.MaxValue,
                false, 0, 0, 0, false, [], 0, false, null, "AcceptsNotifications",
                false, [], activePlan?.SchemeGuid, activePlan?.SchemeName ?? "Balanced",
                GpuUsagePercent: 0.0, IsGpuTelemetryAvailable: true,
                DiskIoMBps: 0.0, IsDiskTelemetryAvailable: true,
                ExternalRequests: activeExternalRequests);

        public IReadOnlyList<string> GetNetworkAdapterNames() => ["Ethernet"];
        public IReadOnlyList<string> GetRunningProcessNames() => ["explorer.exe"];
    }

    private sealed class StubPower : ISystemPowerController
    {
        public SystemPowerCapabilities Capabilities { get; set; } = new(
            StandbyMode.ClassicS3, false, true, true, false, false);
        public List<PowerCompletionAction> ExecutedActions { get; } = [];
        public List<Guid> SetPlanCalls { get; } = [];
        public int ClearHoldCalls { get; private set; }
        public int ApplyHoldCalls { get; private set; }
        public int TurnOffDisplaysCalls { get; private set; }

        public string CurrentExecutionStateSummary => "ES_CONTINUOUS";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;
        public bool IsHibernateAvailable() => Capabilities.IsHibernateAvailable;
        public bool IsModernStandbyS0ix() => Capabilities.IsModernStandbyS0ix;
        public SystemPowerCapabilities GetPowerCapabilities() => Capabilities;

        public PowerCommandResult ApplyKeepAwakeHold(bool s, bool d, bool sh, string r)
        {
            ApplyHoldCalls++;
            return new(true, "hold");
        }

        public PowerCommandResult ClearKeepAwakeHold()
        {
            ClearHoldCalls++;
            return new(true, "clear");
        }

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
        public Func<string, Task<PowerCommandResult>>? OnRemoveOverrideAsync { get; set; }
        public List<string> Reverted { get; } = [];

        public Task<PowerCommandResult> ApplyTemporaryRequestOverrideAsync(
            CallerType callerType, string rawCallerName, PowerRequestTypeFlags flags, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "apply"));

        public Task<PowerCommandResult> RemoveTemporaryRequestOverrideAsync(
            CallerType callerType, string rawCallerName, PowerRequestTypeFlags previousFlags, CancellationToken ct = default)
        {
            Reverted.Add(rawCallerName);
            return OnRemoveOverrideAsync is not null
                ? OnRemoveOverrideAsync(rawCallerName)
                : Task.FromResult(new PowerCommandResult(true, "remove"));
        }

        public Task<PowerCommandResult> ApplyTemporaryDisableDeviceWakeAsync(string deviceName, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "disable-wake", AppliedTarget: deviceName));

        public Task<PowerCommandResult> RestoreDeviceWakeAsync(string deviceName, CancellationToken ct = default)
        {
            Reverted.Add(deviceName);
            return Task.FromResult(new PowerCommandResult(true, "restore-wake"));
        }
    }

    private sealed class NoopRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    private static (string Dir, WakeGuardDatabase Db, WakeGuardStore Store, UserLearnedProfileStore Profile, SleepControlConfigStore Config)
        CreateTempEnv()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg_final_storage_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var db = new WakeGuardDatabase(Path.Combine(dir, "wakeguard.db"), disablePooling: true);
        db.Initialize();
        var store = new WakeGuardStore(db);
        var profile = new UserLearnedProfileStore(Path.Combine(dir, "learned-profile.json"));
        var config = new SleepControlConfigStore(store, profile);
        return (dir, db, store, profile, config);
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, true); } catch { }
    }

    private static TemporaryMitigationRecord MakeOverrideMit(string id, string target, DateTimeOffset now, DateTimeOffset? expires = null) => new()
    {
        MitigationId = id,
        Kind = MitigationKind.TemporaryRequestOverride,
        State = MitigationState.Active,
        TargetName = target,
        CanonicalKey = $"PROCESS:{target}",
        RawTargetName = target,
        CallerType = CallerType.Process,
        RequestScope = WakelockRequestScope.SystemSleep,
        CreatedUtc = now,
        ExpiresUtc = expires ?? now.AddHours(24)
    };

    [Fact]
    public void P0_1_LoadHeuristicBaseline_PropagatesIoException_AndCoordinatorNeverOverwritesLockedProfile()
    {
        var (dir, _, store, profile, config) = CreateTempEnv();
        try
        {
            // Seed a valuable learned profile and legacy SQLite marker blob.
            var tracker = new HeuristicBaselineTracker(null, T0.AddDays(-10));
            tracker.State.Signals[HeuristicBaselineTracker.KeyCpu] = new SignalBaselineRecord
            {
                SignalKey = HeuristicBaselineTracker.KeyCpu,
                MedianP50 = 3.7,
                UpperP85 = 7.2,
                QuietSampleMinutes = 900.0
            };
            profile.Save(tracker.State, T0.AddMinutes(-5));
            const string sentinelLegacy = "{\"sentinel\":true}";
            store.SetAppSetting(SleepControlConfigStore.HeuristicBaselineKey, sentinelLegacy, T0.AddMinutes(-5));

            // Hold an exclusive lock on learned-profile.json (with no .bak present).
            using (var lockStream = new FileStream(profile.ProfileFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() => config.LoadHeuristicBaseline());

                var exporter = new StateExportService(store, config);
                Assert.Throws<IOException>(() => exporter.ExportToJson(T0));

                using var coord = new SleepControlCoordinator(
                    config, store, new StubTelemetry(), new StubPower(), () => [], () => null, initialNowUtc: T0);

                // Even after SaveLearningNow and Dispose, legacy SQLite blob must NOT be cleared.
                coord.SaveLearningNow();
            }

            Assert.Equal(sentinelLegacy, store.GetAppSetting(SleepControlConfigStore.HeuristicBaselineKey));
            var reloaded = profile.Load(T0);
            Assert.NotNull(reloaded);
            Assert.Equal(900.0, reloaded!.Signals[HeuristicBaselineTracker.KeyCpu].QuietSampleMinutes, 3);
            Assert.Equal(3.7, reloaded.Signals[HeuristicBaselineTracker.KeyCpu].MedianP50, 3);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void P1_13_WakeGuardDatabase_Initialize_SetsBusyTimeoutBeforeWal()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg_final_db_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var dbPath = Path.Combine(dir, "wakeguard.db");
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            using var conn = db.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", Convert.ToString(cmd.ExecuteScalar()), ignoreCase: true);

            // Structural check: busy_timeout pragma must precede journal_mode=WAL in Initialize().
            var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            var srcPath = Path.Combine(repoRoot, "src", "WakeGuard.Core", "Storage", "WakeGuardDatabase.cs");
            if (File.Exists(srcPath))
            {
                var src = File.ReadAllText(srcPath);
                var busyIdx = src.IndexOf("PRAGMA busy_timeout=5000;", StringComparison.Ordinal);
                var walIdx = src.IndexOf("PRAGMA journal_mode=WAL;", StringComparison.Ordinal);
                Assert.True(busyIdx >= 0 && walIdx > busyIdx, "PRAGMA busy_timeout must run before PRAGMA journal_mode=WAL.");
            }
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void P1_14_StateExportService_RollsBackAtomically_AndStripsMitigationsAndCorruptLegacyBaseline()
    {
        var (dir, _, store, _, config) = CreateTempEnv();
        try
        {
            // Seed existing entity that must survive a failed import.
            store.UpsertEntity(new RequestEntity
            {
                CallerType = CallerType.Process,
                CanonicalName = "existing.exe",
                CanonicalKey = "PROCESS:existing.exe",
                Status = EntityStatus.Allowed,
                DateAddedUtc = T0,
                FirstSeenUtc = T0,
                LastSeenUtc = T0
            });

            // Build import with one valid entity followed by a broken entity (null CanonicalKey triggers SQLite NOT NULL / arg error).
            var failingJson = JsonSerializer.Serialize(new
            {
                SchemaVersion = WakeGuardDatabase.CurrentSchemaVersion,
                ExportedUtc = T0,
                Entities = new object[]
                {
                    new
                    {
                        CallerType = "Process",
                        CanonicalName = "should_rollback.exe",
                        CanonicalKey = "PROCESS:should_rollback.exe",
                        Status = "Blocked",
                        DateAddedUtc = T0,
                        FirstSeenUtc = T0,
                        LastSeenUtc = T0
                    },
                    new
                    {
                        CallerType = "Process",
                        CanonicalName = "broken.exe",
                        CanonicalKey = (string?)null,
                        Status = "Blocked",
                        DateAddedUtc = T0,
                        FirstSeenUtc = T0,
                        LastSeenUtc = T0
                    }
                },
                ManagedSettings = Array.Empty<object>(),
                ExternalNotes = Array.Empty<object>(),
                AppSettings = new Dictionary<string, string>()
            });

            var importer = new StateExportService(store, config);
            Assert.ThrowsAny<Exception>(() => importer.ImportFromJson(failingJson, T0.AddMinutes(1)));
            Assert.Null(store.GetEntityByCanonicalKey("PROCESS:should_rollback.exe"));
            Assert.NotNull(store.GetEntityByCanonicalKey("PROCESS:existing.exe"));

            // Valid import containing foreign heuristic_mitigations and corrupt legacy heuristic_baseline must strip both.
            var sanitizedJson = JsonSerializer.Serialize(new
            {
                SchemaVersion = WakeGuardDatabase.CurrentSchemaVersion,
                ExportedUtc = T0,
                Entities = Array.Empty<object>(),
                ManagedSettings = Array.Empty<object>(),
                ExternalNotes = Array.Empty<object>(),
                AppSettings = new Dictionary<string, string>
                {
                    [SleepControlConfigStore.HeuristicMitigationsKey] = "{\"ActiveMitigations\":[{\"MitigationId\":\"foreign\"}]}",
                    [SleepControlConfigStore.HeuristicBaselineKey] = "{not-valid-json",
                    ["safe_key"] = "ok"
                }
            });

            importer.ImportFromJson(sanitizedJson, T0.AddMinutes(2));
            Assert.Equal("ok", store.GetAppSetting("safe_key"));
            Assert.Null(store.GetAppSetting(SleepControlConfigStore.HeuristicMitigationsKey));
            Assert.Null(store.GetAppSetting(SleepControlConfigStore.HeuristicBaselineKey));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void P1_1_StartupReconcileAndDisposeTeardown_ContinuePastThrowingRevert()
    {
        var (dir, _, store, _, config) = CreateTempEnv();
        try
        {
            var mits = new HeuristicMitigationStoreState();
            mits.ActiveMitigations.Add(MakeOverrideMit("m1", "throws.exe", T0.AddHours(-30), T0.AddHours(-1)));
            mits.ActiveMitigations.Add(MakeOverrideMit("m2", "ok.exe", T0.AddHours(-30), T0.AddHours(-1)));
            config.SaveHeuristicMitigations(mits, T0);

            var mitCtrl = new StubMitigationController
            {
                OnRemoveOverrideAsync = name => name == "throws.exe"
                    ? throw new TimeoutException("powercfg timed out")
                    : Task.FromResult(new PowerCommandResult(true, "remove"))
            };

            // Must NOT throw out of constructor even though item 1 throws TimeoutException.
            using var coord = new SleepControlCoordinator(
                config, store, new StubTelemetry(), new StubPower(), () => [], () => null,
                initialNowUtc: T0, mitigationController: mitCtrl);

            Assert.Contains("throws.exe", mitCtrl.Reverted);
            Assert.Contains("ok.exe", mitCtrl.Reverted);
            var remaining = coord.GetActiveTemporaryMitigations();
            Assert.DoesNotContain(remaining, m => m.TargetName == "ok.exe");
            Assert.Contains(remaining, m => m.TargetName == "throws.exe");

            // Dispose teardown also survives throwing revert and still persists remaining state.
            coord.Dispose();
            Assert.Contains(config.LoadHeuristicMitigations().ActiveMitigations, m => m.TargetName == "throws.exe");
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void P1_4_Dispose_RestoresAutoSleepPowerPlan()
    {
        var (dir, _, store, _, config) = CreateTempEnv();
        try
        {
            var origPlan = Guid.NewGuid();
            var currentPlan = origPlan;
            var power = new StubPower();
            var coord = new SleepControlCoordinator(
                config, store, new StubTelemetry(), power, () => [],
                () => new ActivePowerPlanInfo(currentPlan, "Plan", 600, 900),
                initialNowUtc: T0);

            coord.UpdateSettings(s =>
            {
                s.AutoSleep.AutoPowerPlanSwitchEnabled = true;
                s.AutoSleep.RestorePreviousPlanOnDisarm = true;
            }, nowOverrideUtc: T0);
            coord.SetMode(SleepControlMode.AutoSleep, nowOverrideUtc: T0);
            currentPlan = Guid.NewGuid();

            coord.Dispose();
            Assert.Contains(origPlan, power.SetPlanCalls);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task P1_3_And_P1_5_Countdowns_CancelOnDispose_PreventStacking_AndAbortOnModeSwitch()
    {
        var (dir, _, store, _, config) = CreateTempEnv();
        try
        {
            var promptCount = 0;
            var promptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePrompt = new TaskCompletionSource<CountdownOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            var power = new StubPower();

            using var coord = new SleepControlCoordinator(
                config, store, new StubTelemetry(), power, () => [], () => null,
                countdownPrompter: _ =>
                {
                    Interlocked.Increment(ref promptCount);
                    promptStarted.TrySetResult();
                    return releasePrompt.Task;
                },
                initialNowUtc: T0);

            // Start a quick Sleep countdown.
            var firstAction = coord.ExecuteQuickPowerActionAsync(PowerCompletionAction.Sleep, ChangeInitiator.User, T0);
            await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Duplicate quick action while countdown is open must NOT stack a second prompt.
            var secondAction = await coord.ExecuteQuickPowerActionAsync(PowerCompletionAction.Hibernate, ChangeInitiator.User, T0);
            Assert.False(secondAction);
            Assert.Equal(1, promptCount);

            // Switching to Keep Awake during countdown must prevent Sleep even if the prompt resolves Confirmed.
            coord.StartKeepAwake(30, ChangeInitiator.User, nowOverrideUtc: T0.AddSeconds(1));
            releasePrompt.TrySetResult(CountdownOutcome.Confirmed);
            Assert.False(await firstAction);
            Assert.Empty(power.ExecutedActions);

            // Dispose cancels an active countdown without blocking for the full timeout.
            var prompt2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePrompt2 = new TaskCompletionSource<CountdownOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            var coord2 = new SleepControlCoordinator(
                config, store, new StubTelemetry(), new StubPower(), () => [], () => null,
                countdownPrompter: _ =>
                {
                    prompt2Started.TrySetResult();
                    return releasePrompt2.Task;
                },
                initialNowUtc: T0);

            var action2 = coord2.ExecuteQuickPowerActionAsync(PowerCompletionAction.Sleep, ChangeInitiator.User, T0);
            await prompt2Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            coord2.Dispose();
            Assert.False(await action2.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task P1_7_LockedOrIgnoredAndAlwaysAllowedGetters_ThreadSafeUnderConcurrentMutations()
    {
        var (dir, _, store, _, config) = CreateTempEnv();
        try
        {
            using var coord = new SleepControlCoordinator(
                config, store, new StubTelemetry(), new StubPower(), () => [], () => null, initialNowUtc: T0);

            using var cts = new CancellationTokenSource();
            var writer = Task.Run(() =>
            {
                for (var i = 0; i < 200; i++)
                {
                    var key = $"PROCESS:app{i}.exe";
                    coord.SyncGameIgnoreList([], [$"app{i}.exe"], T0.AddSeconds(i));
                    coord.RemoveAlwaysAllowedKey(key, $"app{i}.exe", T0.AddSeconds(i));
                }
                cts.Cancel();
            });

            var reader = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    _ = coord.GetLockedOrIgnoredItems();
                    _ = coord.GetAlwaysAllowedCallerKeys();
                }
            });

            await Task.WhenAll(writer, reader);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task P1_15_FactoryResetAndSettingsChangeTracker_ClearPendingStateAndSleepOutcome()
    {
        var (dir, _, store, _, config) = CreateTempEnv();
        try
        {
            var tracker = new SettingsChangeTracker();
            tracker.Record(
                new Dictionary<string, string?> { ["Heuristic.MediaLeftPlayingMinutes"] = "60" },
                new Dictionary<string, string?> { ["Heuristic.MediaLeftPlayingMinutes"] = "90" },
                T0);
            Assert.True(tracker.HasPending);
            tracker.ClearPending();
            Assert.False(tracker.HasPending);
            Assert.Empty(tracker.TakeSettled(T0.AddMinutes(10), force: true));

            using var coord = new SleepControlCoordinator(
                config, store, new StubTelemetry(), new StubPower(), () => [], () => null, initialNowUtc: T0);
            coord.UpdateSettings(s => s.Heuristic.MediaLeftPlayingMinutes = 120, nowOverrideUtc: T0);

            var resetSvc = new FactoryResetService(store, config, coord, new RevertAllService(store, new NoopRunner()));
            await resetSvc.ExecuteAsync(revertOsChanges: false, nowOverrideUtc: T0.AddSeconds(1));

            // Flushing settings changes right after Factory Reset must NOT re-insert pre-reset rows into change_log.
            coord.FlushSettingChanges(T0.AddMinutes(5), force: true);
            Assert.Empty(store.GetChangeLog(50));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void P1_5_StartAndExtendKeepAwake_UseCopyOnWriteSettings()
    {
        var (dir, _, store, _, config) = CreateTempEnv();
        try
        {
            using var coord = new SleepControlCoordinator(
                config, store, new StubTelemetry(), new StubPower(), () => [], () => null, initialNowUtc: T0);

            var beforeRef = coord.Settings;
            var beforeEnabled = beforeRef.KeepAwake.TimerEnabled;
            var beforeMinutes = beforeRef.KeepAwake.TimerDurationMinutes;

            coord.StartKeepAwake(45, ChangeInitiator.User, nowOverrideUtc: T0);
            Assert.NotSame(beforeRef, coord.Settings);
            Assert.Equal(beforeEnabled, beforeRef.KeepAwake.TimerEnabled);
            Assert.Equal(beforeMinutes, beforeRef.KeepAwake.TimerDurationMinutes);
            Assert.Equal(45, coord.Settings.KeepAwake.TimerDurationMinutes);

            var midRef = coord.Settings;
            coord.ExtendKeepAwakeTimer(15, T0.AddMinutes(1));
            Assert.NotSame(midRef, coord.Settings);
            Assert.Equal(45, midRef.KeepAwake.TimerDurationMinutes);
            Assert.Equal(60, coord.Settings.KeepAwake.TimerDurationMinutes);
        }
        finally
        {
            TryDelete(dir);
        }
    }
}
