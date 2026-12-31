using System.IO;
using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Seed;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Tests;

[Collection("AvaloniaHeadless")]
public sealed class TimestampOrderingUiTests(AvaloniaHeadlessFixture fx)
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class StubRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    private sealed class StubTelemetry : ISystemTelemetryProvider
    {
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
            bool pollRemoteSession = false) =>
            new(
                SampledUtc: T0,
                CpuUsagePercent: 1,
                TotalNetworkKBps: 0,
                AdapterNetworkKBps: new Dictionary<string, double>(),
                HasBattery: false,
                IsOnBattery: false,
                BatteryPercent: null,
                RunningProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                RawLastInputIdle: TimeSpan.FromMinutes(1),
                KeyboardIdle: TimeSpan.FromMinutes(1),
                MouseIdle: TimeSpan.FromMinutes(1),
                ControllerIdle: TimeSpan.FromMinutes(1),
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
                ActivePowerPlanGuid: null,
                ActivePowerPlanName: "Balanced");

        public IReadOnlyList<string> GetNetworkAdapterNames() => [];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class StubPower : ISystemPowerController
    {
        public string CurrentExecutionStateSummary => "ES_CONTINUOUS";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;
        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason) => new(true, "noop");
        public PowerCommandResult ClearKeepAwakeHold() => new(true, "noop");
        public PowerCommandResult TurnOffDisplays() => new(true, "noop");
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action) => new(true, "noop");
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) => Task.FromResult(new PowerCommandResult(true, "noop"));
        public bool IsHibernateAvailable() => true;
        public void Dispose() { }
    }

    [Fact]
    public void LockedOrIgnoredRowViewModel_RendersEarlierForMissingTimestamp_AndUpdatesInPlace()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg-ts-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var db = new WakeGuardDatabase(Path.Combine(dir, "wg.db"), disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(Path.Combine(dir, "learned-profile.json")));

            // Seed a legacy AlwaysAllowed entry without AlwaysAllowedAddedUtc and a timestamped undone item
            var baseline = new HeuristicBaselineTracker(null, T0).State;
            var initialUndoneAt = T0.AddMinutes(5);
            baseline.UndoneAdjustments.Add(new UndoneAdjustmentRecord
            {
                Key = HeuristicBaselineTracker.BuildLockedWaitKey(LearnedAdjustmentKind.SignalTrust, HeuristicBaselineTracker.KeyCpu),
                Kind = LearnedAdjustmentKind.SignalTrust,
                Subject = HeuristicBaselineTracker.KeyCpu,
                PlainSummary = "Undid CPU trust shift",
                UndoneAtUtc = initialUndoneAt
            });
            configStore.SaveHeuristicBaseline(baseline, T0.AddMinutes(10));

            var mitigations = new HeuristicMitigationStoreState();
            mitigations.AlwaysAllowedKeys.Add("PROCESS:legacy.exe");
            configStore.SaveHeuristicMitigations(mitigations, T0.AddMinutes(10));

            var minRow = new LockedOrIgnoredRowViewModel(new LockedOrIgnoredItem(
                "always:min", LockedOverrideKind.AlwaysAllowedCaller, "Always Allowed", "min.exe", "summary", DateTimeOffset.MinValue));
            var defaultRow = new LockedOrIgnoredRowViewModel(new LockedOrIgnoredItem(
                "always:def", LockedOverrideKind.AlwaysAllowedCaller, "Always Allowed", "def.exe", "summary", default));
            Assert.Equal("Earlier", minRow.WhenText);
            Assert.Equal("Earlier", defaultRow.WhenText);

            using var sleepControl = new SleepControlService(
                configStore, store, new StubTelemetry(), new StubPower(),
                () => false, () => [], () => null);

            fx.RunOnUi(() =>
            {
                var vm = new HeuristicViewModel(sleepControl, new DialogService(store), (_, _) => { });
                vm.RefreshLockedAndLearningLists();

                Assert.Equal(2, vm.LockedOrIgnoredItems.Count);
                var existingRow = vm.LockedOrIgnoredItems[0];
                Assert.Equal(DisplayFormatHelper.FormatLocalTimestamp(initialUndoneAt), existingRow.WhenText);
                Assert.Equal("Earlier", vm.LockedOrIgnoredItems[1].WhenText);

                // Mutate the locked item's timestamp and reload; CollectionSync must update WhenText in place
                var updatedAt = T0.AddHours(2);
                var updatedBaseline = configStore.LoadHeuristicBaseline()!;
                updatedBaseline.UndoneAdjustments[0].UndoneAtUtc = updatedAt;
                configStore.SaveHeuristicBaseline(updatedBaseline, updatedAt);
                sleepControl.Coordinator.ReloadFromStoreAsync(updatedAt).GetAwaiter().GetResult();

                var changedProps = new List<string?>();
                existingRow.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

                vm.RefreshLockedAndLearningLists();

                Assert.Same(existingRow, vm.LockedOrIgnoredItems[0]);
                Assert.Equal(DisplayFormatHelper.FormatLocalTimestamp(updatedAt), existingRow.WhenText);
                Assert.NotEmpty(changedProps);
            });
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ChangeLogAndBlockerHistory_SortByTimestampDescThenIdDesc_OnBackwardClockJump()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg-ts-cl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var db = new WakeGuardDatabase(Path.Combine(dir, "wg.db"), disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(Path.Combine(dir, "learned-profile.json")));

            var entity = store.UpsertEntity(new RequestEntity
            {
                CallerType = CallerType.Process,
                CanonicalName = "clockapp.exe",
                CanonicalKey = "PROCESS:clockapp.exe",
                Status = EntityStatus.Blocked,
                IsManaged = true,
                DateAddedUtc = T0,
                FirstSeenUtc = T0,
                LastSeenUtc = T0.AddMinutes(30)
            });

            // Insert 3 entries where a higher Id has an earlier TimestampUtc (backward clock step)
            var id1 = store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = T0.AddMinutes(20),
                ActionType = ChangeActionType.OverrideAdded,
                EntityId = entity.Id,
                TargetDescription = "Newest by time (id1)",
                PreviousValue = "None",
                NewValue = "SYSTEM",
                Succeeded = true,
                Initiator = ChangeInitiator.User
            });
            var id2 = store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = T0.AddMinutes(10),
                ActionType = ChangeActionType.OverrideUpdated,
                EntityId = entity.Id,
                TargetDescription = "Older by time (id2)",
                PreviousValue = "SYSTEM",
                NewValue = "DISPLAY,SYSTEM",
                Succeeded = true,
                Initiator = ChangeInitiator.User
            });
            var id3 = store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = T0.AddMinutes(20),
                ActionType = ChangeActionType.OverrideUpdated,
                EntityId = entity.Id,
                TargetDescription = "Tie newest by time (id3)",
                PreviousValue = "DISPLAY,SYSTEM",
                NewValue = "SYSTEM",
                Succeeded = true,
                Initiator = ChangeInitiator.User
            });

            // RevertAllPlanner must still plan from strict execution Id descending (id3 first)
            var plan = RevertAllPlanner.BuildPlan(store.GetChangeLog(50), store.GetEntitiesOrdered(), store.GetAllManagedSettings());
            Assert.NotEmpty(plan.Steps);
            Assert.Equal(id3, plan.Steps[0].SourceChangeLogId);

            using var sleepControl = new SleepControlService(
                configStore, store, new StubTelemetry(), new StubPower(),
                () => false, () => [], () => null);

            var runner = new StubRunner();
            var overridesParser = new PowerOverridesParser();
            var normalizer = new CallerNormalizer(new Win32DosDevicePathResolver());
            using var monitoring = new MonitoringService(
                store, runner, new PowerRequestsParser(), overridesParser,
                new Win32PowerSchemeReader(), new Win32IdleTimeProvider(),
                new WindowsLastWakeSourceProvider(runner),
                new PollEvaluator(store, new RequestCrossReferencer(normalizer), normalizer),
                new PowerBroadcastListener());
            var dialogs = new DialogService(store);
            var inspector = new WindowsPowerSettingsInspector(store, runner, new Win32PowerPlanValueReader(), new WindowsRegistryValueReader());
            var overrideService = new OverrideManagementService(store, runner, overridesParser, normalizer);

            fx.RunOnUi(() =>
            {
                using var settingsVm = new SettingsViewModel(
                    store, runner, overridesParser, new Win32PowerPlanValueReader(), normalizer, monitoring,
                    new RevertAllService(store, runner), new StateExportService(store, configStore),
                    new SeedProfileLoader(), new SeedReconciliationService(store, normalizer), inspector,
                    new TaskSchedulerService(store, runner), dialogs, configStore, sleepControl,
                    () => throw new NotSupportedException(), () => { }, _ => { }, (_, _) => { });
                settingsVm.ReloadChangeLog();
                var targetIds = new HashSet<long> { id1, id2, id3 };
                Assert.Equal([id3, id1, id2], settingsVm.ChangeLogEntries.Where(e => targetIds.Contains(e.Id)).Select(e => e.Id).ToArray());

                var blockersVm = new BlockersViewModel(store, overrideService, monitoring, dialogs, (_, _) => { });
                blockersVm.SelectedRow = Assert.Single(blockersVm.FilteredEntities, r => r.Id == entity.Id);
                Assert.Equal(
                    [
                        DisplayFormatHelper.FormatLocalTimestamp(T0.AddMinutes(20)),
                        DisplayFormatHelper.FormatLocalTimestamp(T0.AddMinutes(20)),
                        DisplayFormatHelper.FormatLocalTimestamp(T0.AddMinutes(10))
                    ],
                    blockersVm.SelectedChangeLog.Select(x => x.TimestampText).ToArray());
                Assert.Equal("DISPLAY,SYSTEM → SYSTEM", blockersVm.SelectedChangeLog[0].TransitionText);
                Assert.Equal("None → SYSTEM", blockersVm.SelectedChangeLog[1].TransitionText);
                Assert.Equal("SYSTEM → DISPLAY,SYSTEM", blockersVm.SelectedChangeLog[2].TransitionText);
            });
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }
}
