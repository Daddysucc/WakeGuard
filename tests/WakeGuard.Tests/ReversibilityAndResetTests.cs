using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class ReversibilityAndResetTests
{
    private sealed class RecordingMitigationController(List<string> callOrder) : ISystemMitigationController
    {
        public Task<PowerCommandResult> ApplyTemporaryRequestOverrideAsync(CallerType callerType, string rawCallerName, PowerRequestTypeFlags flags, CancellationToken ct = default)
        {
            callOrder.Add($"apply-override:{rawCallerName}");
            return Task.FromResult(new PowerCommandResult(true, "powercfg apply"));
        }

        public Task<PowerCommandResult> RemoveTemporaryRequestOverrideAsync(CallerType callerType, string rawCallerName, PowerRequestTypeFlags previousFlags, CancellationToken ct = default)
        {
            callOrder.Add($"revert-temp-mitigation:{rawCallerName}");
            return Task.FromResult(new PowerCommandResult(true, "powercfg remove"));
        }

        public Task<PowerCommandResult> ApplyTemporaryDisableDeviceWakeAsync(string deviceName, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "powercfg device disable", AppliedTarget: deviceName));

        public Task<PowerCommandResult> RestoreDeviceWakeAsync(string deviceName, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "powercfg device enable"));
    }

    private sealed class RecordingRunner(List<string> callOrder) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default)
        {
            var text = CommandBuilder.FormatForLog(command);
            callOrder.Add($"os-revert:{text}");
            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
    }

    private sealed class StubPower : ISystemPowerController
    {
        public string CurrentExecutionStateSummary => "ES_CONTINUOUS";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;
        public bool IsHibernateAvailable() => true;
        public PowerCommandResult ApplyKeepAwakeHold(bool s, bool d, bool sh, string r) => new(true, "noop");
        public PowerCommandResult ClearKeepAwakeHold() => new(true, "noop");
        public PowerCommandResult TurnOffDisplays() => new(true, "noop");
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction a) => new(true, "noop");
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid g, CancellationToken ct = default) => Task.FromResult(new PowerCommandResult(true, "noop"));
        public void Dispose() { }
    }

    private sealed class StubTelemetry : ISystemTelemetryProvider
    {
        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx, bool pollXInput, bool includeProcesses, bool pollAudioPlayback,
            bool pollFullscreen, bool pollSystemResources, IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan, bool pollGameDetection = false, GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75, bool pollRemoteSession = false) =>
            new(DateTimeOffset.UtcNow, 1, 0, new Dictionary<string, double>(), false, false, null,
                new HashSet<string>(), TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.MaxValue, false,
                0, 0, 0, false, [], 0, false, null, "AcceptsNotifications", false, [],
                activePlan?.SchemeGuid, activePlan?.SchemeName ?? "Balanced");

        public IReadOnlyList<string> GetNetworkAdapterNames() => ["Ethernet"];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    [Fact]
    public async Task IgnoreGame_RoundTrip_SyncsLockedIgnored_General_And_AppendOnlyChangeLog()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg-rev-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "wg.db");
        var profPath = Path.Combine(dir, "learned-profile.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profPath));
            var calls = new List<string>();
            using var coord = new SleepControlCoordinator(
                configStore, store, new StubTelemetry(), new StubPower(), () => [], () => null,
                mitigationController: new RecordingMitigationController(calls),
                decisionLog: new DecisionLog(Path.Combine(dir, "decision-log")));

            // Seed a recognized game adjustment
            var now = new DateTimeOffset(2026, 12, 28, 18, 0, 0, TimeSpan.Zero);
            var baseline = configStore.LoadHeuristicBaseline() ?? new HeuristicBaselineTracker(null, now).State;
            baseline.LearnedAdjustments.Add(new LearnedAdjustment
            {
                Id = "adj-wow",
                AtUtc = now,
                Kind = LearnedAdjustmentKind.AppActivity,
                Subject = "wow",
                AppActivityKind = ActivityFlags.Gaming,
                Description = "Recognized wow as a game"
            });
            configStore.SaveHeuristicBaseline(baseline, now);
            await coord.ReloadFromStoreAsync(now);

            // User clicks Ignore on wow
            Assert.True(await coord.UndoLearnedAdjustmentAsync("adj-wow", now.AddMinutes(1)));
            Assert.Contains("wow", coord.Settings.GameFilters.IgnoreList, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(coord.GetLockedOrIgnoredItems(), i => i.Key == "game:wow" && i.Kind == LockedOverrideKind.IgnoredGame);
            var revLog = Assert.Single(store.GetChangeLog(50), e => e.SettingKey == "rev:game:wow");
            Assert.Equal("Ignored", revLog.NewValue);

            // Restore from Locked & Ignored / Change Log Undo
            Assert.True(await coord.RestoreLockedItemAsync("game:wow", now.AddMinutes(2)));
            Assert.DoesNotContain("wow", coord.Settings.GameFilters.IgnoreList, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(coord.GetLockedOrIgnoredItems(), i => i.Key == "game:wow");

            // Change Log is append-only: original entry remains AND a new restored entry is appended
            var logs = store.GetChangeLog(50);
            Assert.Contains(logs, e => e.Id == revLog.Id && e.SettingKey == "rev:game:wow");
            Assert.Contains(logs, e => e.SettingKey == "restored:game:wow" && e.NewValue == "Restored");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task WakelockUndoAndAlwaysAllow_SyncWithBlockersAndRestoreCleanly()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg-wlrev-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "wg.db");
        var profPath = Path.Combine(dir, "learned-profile.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var entity = store.UpsertEntity(new RequestEntity
            {
                CallerType = CallerType.Driver,
                CanonicalName = "NVIDIA Audio",
                CanonicalKey = "DRIVER:nvidia audio",
                Status = EntityStatus.Unblocked,
                DateAddedUtc = DateTimeOffset.UtcNow,
                FirstSeenUtc = DateTimeOffset.UtcNow,
                LastSeenUtc = DateTimeOffset.UtcNow
            });

            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profPath));
            var calls = new List<string>();
            using var coord = new SleepControlCoordinator(
                configStore, store, new StubTelemetry(), new StubPower(), () => [], () => null,
                mitigationController: new RecordingMitigationController(calls));

            var now = DateTimeOffset.UtcNow;
            var baseline = configStore.LoadHeuristicBaseline() ?? new HeuristicBaselineTracker(null, now).State;
            baseline.LearnedAdjustments.Add(new LearnedAdjustment
            {
                Id = "adj-nv",
                AtUtc = now,
                Kind = LearnedAdjustmentKind.WakelockAutoIgnore,
                Subject = "DRIVER:nvidia audio:System",
                WakelockCanonicalKey = "DRIVER:nvidia audio",
                Description = "Auto-ignored silent lock from NVIDIA Audio"
            });
            configStore.SaveHeuristicBaseline(baseline, now);
            await coord.ReloadFromStoreAsync(now);

            Assert.True(await coord.UndoLearnedAdjustmentAsync("adj-nv", now.AddMinutes(1)));
            Assert.Contains("DRIVER:nvidia audio", coord.GetAlwaysAllowedCallerKeys());
            Assert.Equal(EntityStatus.Allowed, store.GetEntityByCanonicalKey(entity.CanonicalKey, false)!.Status);
            Assert.Contains(coord.GetLockedOrIgnoredItems(), i => i.Key == "wakelock:DRIVER:nvidia audio:System");

            // Restore resumes scoring and clears Always Allowed in SQLite + Locked & Ignored
            Assert.True(await coord.RestoreLockedItemAsync("wakelock:DRIVER:nvidia audio:System", now.AddMinutes(2)));
            Assert.DoesNotContain("DRIVER:nvidia audio", coord.GetAlwaysAllowedCallerKeys());
            Assert.Equal(EntityStatus.Unblocked, store.GetEntityByCanonicalKey(entity.CanonicalKey, false)!.Status);
            Assert.DoesNotContain(coord.GetLockedOrIgnoredItems(), i => i.Key == "wakelock:DRIVER:nvidia audio:System");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task ResetLearning_PreservesSettingsOverridesAndHistory_WhileFactoryResetTearsDownBeforeWipe()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg-reset-{Guid.NewGuid():N}");
        var logDir = Path.Combine(dir, "decision-log");
        Directory.CreateDirectory(logDir);
        var dbPath = Path.Combine(dir, "wg.db");
        var profPath = Path.Combine(dir, "learned-profile.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var profileStore = new UserLearnedProfileStore(profPath);
            var configStore = new SleepControlConfigStore(store, profileStore);
            var callOrder = new List<string>();
            var runner = new RecordingRunner(callOrder);
            var mitController = new RecordingMitigationController(callOrder);
            var revertAll = new RevertAllService(store, runner);
            using var coord = new SleepControlCoordinator(
                configStore, store, new StubTelemetry(), new StubPower(), () => [], () => null,
                mitigationController: mitController,
                decisionLog: new DecisionLog(logDir));

            var now = DateTimeOffset.UtcNow;
            coord.UpdateSettings(s =>
            {
                s.Heuristic.Sensitivity = HeuristicSensitivity.Responsive;
                s.Heuristic.AdaptiveHibernateOnAc = true;
                s.GameFilters.IgnoreList = ["manual.exe"];
            }, nowOverrideUtc: now);

            var entity = store.UpsertEntity(new RequestEntity
            {
                CallerType = CallerType.Process,
                CanonicalName = "noisy.exe",
                CanonicalKey = "PROCESS:noisy.exe",
                Status = EntityStatus.Blocked,
                IsManaged = true,
                DesiredOverrideTypes = PowerRequestTypeFlags.System,
                LastObservedOverrideTypes = PowerRequestTypeFlags.System,
                DateAddedUtc = now,
                FirstSeenUtc = now,
                LastSeenUtc = now,
                Instances = [new RequestEntityInstance { RawCallerName = "noisy.exe", IsOverrideActive = true, FirstSeenUtc = now, LastSeenUtc = now }]
            });
            store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = now,
                ActionType = ChangeActionType.OverrideAdded,
                EntityId = entity.Id,
                TargetDescription = "noisy.exe",
                NewValue = "SYSTEM",
                Succeeded = true,
                Initiator = ChangeInitiator.User
            });

            // Create .bak, .corrupt, and decision log JSONL
            await File.WriteAllTextAsync(profPath, "{}");
            await File.WriteAllTextAsync(profileStore.BackupFilePath, "{}");
            await File.WriteAllTextAsync(profileStore.CorruptBackupFilePath, "{}");
            await File.WriteAllTextAsync(Path.Combine(logDir, "decisions-20261228.jsonl"), "{\"Kind\":\"tick\"}\n");

            // 1. Reset Learning keeps settings, manual game list, persistent OS overrides, and Change Log
            await coord.ResetLearningAsync(now.AddMinutes(1));
            Assert.Equal(HeuristicSensitivity.Responsive, coord.Settings.Heuristic.Sensitivity);
            Assert.True(coord.Settings.Heuristic.AdaptiveHibernateOnAc);
            Assert.Contains("manual.exe", coord.Settings.GameFilters.IgnoreList, StringComparer.OrdinalIgnoreCase);
            Assert.NotNull(store.GetEntityByCanonicalKey("PROCESS:noisy.exe", false));
            Assert.Contains(store.GetChangeLog(50), e => e.TargetDescription == "Reset Learning");

            // Seed an active temporary mitigation to verify teardown runs BEFORE OS revert & wipe
            var mitState = configStore.LoadHeuristicMitigations();
            mitState.ActiveMitigations.Add(new TemporaryMitigationRecord
            {
                MitigationId = "tm-1",
                Kind = MitigationKind.TemporaryRequestOverride,
                State = MitigationState.Active,
                TargetName = "temp-audio",
                CanonicalKey = "DRIVER:temp-audio",
                RawTargetName = "temp-audio",
                CallerType = CallerType.Driver,
                MitigatedRequestFlags = PowerRequestTypeFlags.System,
                CreatedUtc = now,
                ExpiresUtc = now.AddHours(24),
                EvidenceSummary = "test"
            });
            configStore.SaveHeuristicMitigations(mitState, now.AddMinutes(2));
            await coord.ReloadFromStoreAsync(now.AddMinutes(2));

            // 2. Factory Reset executes temp mitigation teardown -> persistent OS revert -> wipe files/SQLite -> fresh defaults
            var factoryReset = new FactoryResetService(store, configStore, coord, revertAll);
            var res = await factoryReset.ExecuteAsync(revertOsChanges: true, nowOverrideUtc: now.AddMinutes(3));

            Assert.True(res.TemporaryMitigationsReverted >= 1);
            Assert.Equal(1, res.PersistentOsChangesReverted);
            Assert.True(callOrder.Count >= 2);
            Assert.StartsWith("revert-temp-mitigation:", callOrder[0], StringComparison.Ordinal);
            Assert.StartsWith("os-revert:", callOrder[1], StringComparison.Ordinal);
            Assert.False(File.Exists(profileStore.BackupFilePath));
            Assert.False(File.Exists(profileStore.CorruptBackupFilePath));
            Assert.Empty(Directory.GetFiles(logDir, "decisions-*.jsonl"));
            Assert.Empty(store.GetEntitiesOrdered(false));
            Assert.Empty(store.GetChangeLog(50));
            Assert.Empty(coord.Settings.GameFilters.IgnoreList);
            Assert.False(coord.Settings.Heuristic.AdaptiveHibernateOnAc);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
