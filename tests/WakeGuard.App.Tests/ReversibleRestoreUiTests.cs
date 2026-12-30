using System.IO;
using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Tests;

[Collection("AvaloniaHeadless")]
public sealed class ReversibleRestoreUiTests(AvaloniaHeadlessFixture fx)
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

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
    public void HeuristicViewModel_RestoreLockedItem_ImmediatelyMovesEntryBackToRecentInOrder()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg-revrestore-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "wg.db");
        var profPath = Path.Combine(dir, "learned-profile.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profPath));

            var baseline = new HeuristicBaselineTracker(null, T0).State;
            var adjOld = new LearnedAdjustment
            {
                Id = "ui-old",
                AtUtc = T0,
                Kind = LearnedAdjustmentKind.MediaPatience,
                Subject = "media",
                Description = "Added media patience"
            };
            var adjMid = new LearnedAdjustment
            {
                Id = "ui-mid",
                AtUtc = T0.AddMinutes(10),
                Kind = LearnedAdjustmentKind.SignalTrust,
                Subject = HeuristicBaselineTracker.KeyCpu,
                Description = "Trusting CPU activity more",
                BeforeValue = 1.0
            };
            var adjNew = new LearnedAdjustment
            {
                Id = "ui-new",
                AtUtc = T0.AddMinutes(20),
                Kind = LearnedAdjustmentKind.HibernateCaution,
                Subject = "hibernate",
                Description = "Raised hibernate caution"
            };
            baseline.Signals[HeuristicBaselineTracker.KeyCpu] = new SignalBaselineRecord
            {
                SignalKey = HeuristicBaselineTracker.KeyCpu,
                FeedbackMultiplier = 1.25,
                LastFeedbackUtc = T0.AddMinutes(10),
                LastUpdatedUtc = T0.AddMinutes(10)
            };
            foreach (var a in new[] { adjOld, adjMid, adjNew })
            {
                baseline.LearnedAdjustments.Add(a);
                baseline.RecentLearningChanges.Add(new LearningChangeEvent
                {
                    Id = $"adj:{a.Id}",
                    AtUtc = a.AtUtc,
                    CategoryLabel = "Habit",
                    Title = a.Description,
                    PlainReason = a.Description + ".",
                    ReversibleAdjustmentId = a.Id
                });
            }
            configStore.SaveHeuristicBaseline(baseline, T0.AddMinutes(25));

            using var sleepControl = new SleepControlService(
                configStore, store, new StubTelemetry(), new StubPower(),
                () => false, () => [], () => null);

            var feedbackMessages = new List<string>();
            fx.RunOnUi(() =>
            {
                var vm = new HeuristicViewModel(sleepControl, new DialogService(store), (msg, _) => feedbackMessages.Add(msg ?? string.Empty));
                vm.RefreshLockedAndLearningLists();
                Assert.Equal(["ui-new", "ui-mid", "ui-old"], vm.LearningChanges.Select(r => r.ReversibleAdjustmentId ?? string.Empty).ToArray());

                // Two-step inline confirm undo for middle entry
                vm.UndoLearnedAdjustmentCommand.Execute("ui-mid");
                vm.UndoLearnedAdjustmentCommand.ExecuteAsync("ui-mid").GetAwaiter().GetResult();

                Assert.Equal(["ui-new", "ui-old"], vm.LearningChanges.Select(r => r.ReversibleAdjustmentId ?? string.Empty).ToArray());
                Assert.Equal(1, vm.LockedOrIgnoredCount);

                var lockedKey = vm.LockedOrIgnoredItems.Single().Key;
                vm.RestoreLockedItemCommand.ExecuteAsync(lockedKey).GetAwaiter().GetResult();

                Assert.Equal(0, vm.LockedOrIgnoredCount);
                Assert.Equal(["ui-new", "ui-mid", "ui-old"], vm.LearningChanges.Select(r => r.ReversibleAdjustmentId ?? string.Empty).ToArray());
                Assert.Contains(feedbackMessages, m => m.Contains("Recent", StringComparison.Ordinal));
            });

            // Hard window invariants remain intact
            fx.RunOnUi(() =>
            {
                var main = new MainWindow();
                Assert.Equal(Avalonia.Controls.SizeToContent.Manual, main.SizeToContent);
                Assert.Equal(780, main.MinWidth);
                Assert.Equal(640, main.MinHeight);
                main.Close();
            });
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }
}
