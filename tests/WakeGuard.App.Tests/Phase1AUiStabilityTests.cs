using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using WakeGuard.App.Services;
using WakeGuard.App.Views;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Tests;

[Collection("AvaloniaHeadless")]
public sealed class Phase1AUiStabilityTests(AvaloniaHeadlessFixture fx)
{
    [Fact]
    public void AllWindowsAndDialogs_UseManualSizing_WithFiniteDimensions()
    {
        fx.RunOnUi(() =>
        {
            Window[] windows =
            [
                new MainWindow(),
                new SettingsWindow(),
                new OnboardingDialog(),
                new AlertDialog("Title", "Body"),
                new WriteConfirmationDialog("Header", "Desc", ["powercfg /requests"], allowSkipFuturePrompts: true),
                new AddManualOverrideDialog(),
                new EditRequestTypesDialog("app.exe", Core.Models.PowerRequestTypeFlags.System),
                new PowerActionCountdownWindow(),
                new ToastNotificationWindow()
            ];

            foreach (var win in windows)
            {
                Assert.Equal(SizeToContent.Manual, win.SizeToContent);
                Assert.False(double.IsNaN(win.Width), $"{win.GetType().Name}.Width must be explicit.");
                Assert.False(double.IsNaN(win.Height), $"{win.GetType().Name}.Height must be explicit.");
                Assert.True(win.Width > 0 && win.Height > 0, $"{win.GetType().Name} must have positive dimensions.");
            }

            Assert.False(windows.OfType<PowerActionCountdownWindow>().Single().ShowActivated);
            Assert.False(windows.OfType<ToastNotificationWindow>().Single().ShowActivated);

            foreach (var win in windows)
            {
                win.Close();
            }
        });
    }

    [Fact]
    public void TablesAndDynamicPanels_HaveBoundedScrollContainers()
    {
        fx.RunOnUi(() =>
        {
            var dashboard = new DashboardView();
            var rightNowScroll = Assert.IsType<ScrollViewer>(dashboard.FindControl<ScrollViewer>("RightNowScrollViewer"));
            Assert.True(rightNowScroll.MaxHeight > 0 && rightNowScroll.MaxHeight <= 300);
            Assert.Equal(ScrollBarVisibility.Auto, rightNowScroll.VerticalScrollBarVisibility);

            var heuristic = new HeuristicView();
            var signalList = Assert.IsType<ListBox>(heuristic.FindControl<ListBox>("SignalRowsListBox"));
            Assert.True(signalList.MaxHeight > 0 && signalList.MaxHeight <= 400);
            Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetVerticalScrollBarVisibility(signalList));

            foreach (var scrollName in new[]
                     {
                         "ActiveMitigationsScrollViewer",
                         "RecentGhostWakesScrollViewer",
                         "LearnedFromYouScrollViewer"
                     })
            {
                var sv = Assert.IsType<ScrollViewer>(heuristic.FindControl<ScrollViewer>(scrollName));
                Assert.True(sv.MaxHeight > 0 && sv.MaxHeight <= 300, $"{scrollName} should be bounded.");
                Assert.Equal(ScrollBarVisibility.Auto, sv.VerticalScrollBarVisibility);
            }

            var power = new PowerSettingsView();
            foreach (var listName in new[] { "PowerPlansListBox", "WakeDevicesListBox", "NicPropertiesListBox" })
            {
                var lb = Assert.IsType<ListBox>(power.FindControl<ListBox>(listName));
                Assert.True(lb.MaxHeight > 0 && lb.MaxHeight <= 320, $"{listName} should be bounded.");
                Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetVerticalScrollBarVisibility(lb));
            }
            var extNotes = Assert.IsType<ScrollViewer>(power.FindControl<ScrollViewer>("ExternalNotesScrollViewer"));
            Assert.True(extNotes.MaxHeight > 0 && extNotes.MaxHeight <= 260);
            Assert.Equal(ScrollBarVisibility.Auto, extNotes.VerticalScrollBarVisibility);

            var blockers = new BlockersView();
            var blockersList = Assert.IsType<ListBox>(blockers.FindControl<ListBox>("BlockersListBox"));
            Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetVerticalScrollBarVisibility(blockersList));
            foreach (var scrollName in new[]
                     {
                         "BlockerInstancesScrollViewer",
                         "BlockerViolationsScrollViewer",
                         "BlockerChangeLogScrollViewer"
                     })
            {
                var sv = Assert.IsType<ScrollViewer>(blockers.FindControl<ScrollViewer>(scrollName));
                Assert.True(sv.MaxHeight > 0 && sv.MaxHeight <= 240, $"{scrollName} should be bounded.");
                Assert.Equal(ScrollBarVisibility.Auto, sv.VerticalScrollBarVisibility);
            }

            var timeline = new TimelineView();
            var timelineList = Assert.IsType<ListBox>(timeline.FindControl<ListBox>("TimelineListBox"));
            Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetVerticalScrollBarVisibility(timelineList));

            var changeLog = new ChangeLogView();
            var changeLogList = Assert.IsType<ListBox>(changeLog.FindControl<ListBox>("ChangeLogListBox"));
            Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetVerticalScrollBarVisibility(changeLogList));

            var settingsView = new SettingsView();
            Assert.NotNull(settingsView);
        });
    }

    [Fact]
    public void NotificationPolicy_IsHandsFreeByDefault_AndRespectsExplicitOptIn()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-notif-policy-{Guid.NewGuid():N}.db");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);

            Assert.False(NotificationPolicy.IsToastNotificationsEnabled(store));
            Assert.False(NotificationPolicy.IsPreSleepCountdownPopupEnabled(store));
            Assert.False(NotificationPolicy.ShouldAutoShowOnboardingOnStartup());
            Assert.False(NotificationPolicy.ShouldShowNativeUacCancelDialog(["--tray"]));
            Assert.True(NotificationPolicy.ShouldShowNativeUacCancelDialog([]));

            var autoCountdown = new PowerActionCountdownRequest("Sleep", "Putting PC to sleep", "Quiet", 30, AllowDelay: true);
            var manualQuickAction = new PowerActionCountdownRequest("Sleep", "Putting PC to sleep", "Quick action", 15, AllowDelay: false);
            Assert.False(NotificationPolicy.ShouldShowCountdownWindow(store, autoCountdown));
            Assert.True(NotificationPolicy.ShouldShowCountdownWindow(store, manualQuickAction));

            var now = DateTimeOffset.UtcNow;
            store.SetAppSetting(NotificationPolicy.ToastNotificationsEnabledKey, "true", now);
            store.SetAppSetting(NotificationPolicy.PreSleepCountdownPopupEnabledKey, "true", now);

            Assert.True(NotificationPolicy.IsToastNotificationsEnabled(store));
            Assert.True(NotificationPolicy.IsPreSleepCountdownPopupEnabled(store));
            Assert.True(NotificationPolicy.ShouldShowCountdownWindow(store, autoCountdown));

            string? receivedPassive = null;
            var dialogService = new DialogService(store)
            {
                PassiveNoticeSink = (msg, _) => receivedPassive = msg
            };
            dialogService.ShowInfoBannerNotice("Info", "Head", "Detail");
            fx.RunOnUi(() => Avalonia.Threading.Dispatcher.UIThread.RunJobs());
            Assert.Contains("Info: Head", receivedPassive);
        }
        finally
        {
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public void Phase6_HeuristicView_AndViewModel_ExposePassiveObservability_WithoutBreakingBounds()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-phase6-ui-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-phase6-profile-{Guid.NewGuid():N}.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));

            var telemetry = new SystemTelemetrySnapshot(
                SampledUtc: DateTimeOffset.UtcNow,
                CpuUsagePercent: 12.0,
                TotalNetworkKBps: 10.0,
                AdapterNetworkKBps: new Dictionary<string, double>(),
                HasBattery: false,
                IsOnBattery: false,
                BatteryPercent: 100,
                RunningProcessNames: new HashSet<string>(),
                RawLastInputIdle: TimeSpan.FromMinutes(2),
                KeyboardIdle: TimeSpan.FromMinutes(2),
                MouseIdle: TimeSpan.FromMinutes(2),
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
                UserNotificationStateText: "PresentationMode",
                HasActiveExternalBlockingRequests: false,
                ActiveExternalRequestCallers: [],
                ActivePowerPlanGuid: null,
                ActivePowerPlanName: "Balanced",
                GpuUsagePercent: 2.0,
                IsGpuTelemetryAvailable: true,
                DiskIoMBps: 0.5,
                IsDiskTelemetryAvailable: true,
                ExternalRequests: []);

            var tracker = new HeuristicBaselineTracker(null, DateTimeOffset.UtcNow);
            tracker.RecordSleepTriggered(DateTimeOffset.UtcNow);
            tracker.RecordPrematureSleep(DateTimeOffset.UtcNow);
            tracker.RecordAwakeWhileAway(DateTimeOffset.UtcNow, 9.0);
            var evaluator = new HeuristicAutoSleepEvaluator(tracker);
            var eval = evaluator.Evaluate(new Core.Models.HeuristicConfig(), telemetry, DateTimeOffset.UtcNow);
            var outcomes = tracker.GetSevenDayOutcomeSummary(DateTimeOffset.UtcNow);
            var confidence = tracker.GetLearningConfidence(Core.Models.ActivityFlags.Gaming, DateTimeOffset.UtcNow);

            var details = SleepControlTechnicalDetailsFormatter.BuildHeuristicDetails(
                new Core.Models.SleepControlSettings { Mode = Core.Models.SleepControlMode.Heuristic },
                telemetry,
                eval,
                tracker,
                "ES_CONTINUOUS",
                "None",
                hibernateAvailable: true,
                isModernStandbyS0ix: false,
                sevenDayOutcomes: outcomes,
                learningConfidence: confidence);

            Assert.Contains("Decision Reason:    Veto: Presentation mode", details, StringComparison.Ordinal);
            Assert.Contains("7-Day Outcomes:     1 premature sleeps (1 total) | 9m awake while away", details, StringComparison.Ordinal);
            Assert.Contains("Learning Status:    Still learning (0/8 local breaks)", details, StringComparison.Ordinal);
            Assert.Contains("Background Score:", details, StringComparison.Ordinal);

            fx.RunOnUi(() =>
            {
                var heuristicView = new HeuristicView();
                var bgTitle = Assert.IsType<TextBlock>(heuristicView.FindControl<TextBlock>("BackgroundWorkScoreTitleBlock"));
                Assert.Equal("BACKGROUND WORK SCORE", bgTitle.Text);
                Assert.NotNull(heuristicView.FindControl<TextBlock>("DecisionReasonTextBlock"));
                Assert.NotNull(heuristicView.FindControl<TextBlock>("SevenDayOutcomesTextBlock"));
                Assert.NotNull(heuristicView.FindControl<TextBlock>("LearningConfidenceTextBlock"));

                var signalList = Assert.IsType<ListBox>(heuristicView.FindControl<ListBox>("SignalRowsListBox"));
                Assert.True(signalList.MaxHeight > 0 && signalList.MaxHeight <= 400);
                var learnedScroll = Assert.IsType<ScrollViewer>(heuristicView.FindControl<ScrollViewer>("LearnedFromYouScrollViewer"));
                Assert.True(learnedScroll.MaxHeight > 0 && learnedScroll.MaxHeight <= 300);
            });
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (File.Exists(profilePath)) File.Delete(profilePath);
        }
    }
}
