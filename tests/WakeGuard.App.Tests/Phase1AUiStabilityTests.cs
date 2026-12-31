using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using WakeGuard.App.Controls;
using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;
using WakeGuard.App.Views;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Events;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Seed;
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
                new DestructiveConfirmationDialog("Title", "Header", "Body", "Confirm", isDestructive: true),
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
                         "LearnedFromYouScrollViewer",
                         "LockedIgnoredScrollViewer",
                         "WaitFactorsScrollViewer"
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
            Assert.Contains("7-Day Outcomes:     1 premature sleep (1 total) | 9m awake while away", details, StringComparison.Ordinal);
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

    [Fact]
    public void KeepAwake_RollForwardTargetIfPast_MovesPastTimeToNextUpcomingOccurrence()
    {
        var nowLocal = new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 10, 14, 0, 0)));

        // Past date, later time of day -> rolls to today 23:30
        var pastLater = new DateTimeOffset(2026, 11, 20, 23, 30, 0, nowLocal.Offset);
        var rolledToday = KeepAwakeViewModel.RollForwardTargetIfPast(pastLater, nowLocal);
        Assert.Equal(nowLocal.Date, rolledToday.Date);
        Assert.Equal(new TimeSpan(23, 30, 0), rolledToday.TimeOfDay);
        Assert.True(rolledToday >= nowLocal);

        // Past date, earlier time of day -> rolls to tomorrow 09:00
        var pastEarlier = new DateTimeOffset(2026, 11, 20, 9, 0, 0, nowLocal.Offset);
        var rolledTomorrow = KeepAwakeViewModel.RollForwardTargetIfPast(pastEarlier, nowLocal);
        Assert.Equal(nowLocal.Date.AddDays(1), rolledTomorrow.Date);
        Assert.Equal(new TimeSpan(9, 0, 0), rolledTomorrow.TimeOfDay);

        // Future date -> stays untouched
        var future = nowLocal.AddDays(2).AddHours(3);
        Assert.Equal(future, KeepAwakeViewModel.RollForwardTargetIfPast(future, nowLocal));
    }

    [Fact]
    public async Task PhaseD_RenderedLayoutBounds_And_GeneralTabHydration_HaveNoClippingOrSpuriousWrites()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-phaseD-ui-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-phaseD-prof-{Guid.NewGuid():N}.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));

            // Save stale past target date to verify load rolls forward without writing change_log
            var stalePast = DateTimeOffset.Now.AddDays(-14);
            var cfg = configStore.Load();
            cfg.KeepAwake.TargetDateTimeLocal = stalePast;
            configStore.Save(cfg, DateTimeOffset.UtcNow);

            store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                ActionType = ChangeActionType.PowerActionExecuted,
                TargetDescription = "Put PC to Sleep after quiet window",
                PreviousValue = "Heuristic",
                NewValue = "Sleep",
                CommandExecuted = "SetSuspendState(false, false, false)",
                ExitCode = 0,
                Succeeded = true,
                Initiator = ChangeInitiator.System
            });

            var runner = new StubRunner();
            var normalizer = new CallerNormalizer(new StubDosResolver());
            var overridesParser = new PowerOverridesParser();
            var planReader = new StubPlanReader();
            using var listener = new PowerBroadcastListener();
            var eval = new PollEvaluator(store, new RequestCrossReferencer(normalizer), normalizer);
            using var monitoring = new MonitoringService(
                store, runner, new PowerRequestsParser(), overridesParser, new StubSchemeReader(),
                new StubIdleProvider(), new StubLastWakeProvider(), eval, listener);
            var revertAll = new RevertAllService(store, runner);
            var stateExport = new StateExportService(store, configStore);
            var seedLoader = new SeedProfileLoader();
            var seedRecon = new SeedReconciliationService(store, normalizer);
            var inspector = new WindowsPowerSettingsInspector(store, runner, planReader, new StubRegistry());
            var scheduler = new TaskSchedulerService(store, runner);
            var dialogs = new DialogService(store);
            using var sleepControl = new SleepControlService(
                configStore, store, new StubTelemetry(), new StubPower(hibernateAvailable: false),
                () => false, () => [], () => new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800));

            SettingsViewModel? settingsVm = null;
            KeepAwakeViewModel? keepVm = null;
            HeuristicViewModel? heurVm = null;
            fx.RunOnUi(() =>
            {
                settingsVm = new SettingsViewModel(
                    store, runner, overridesParser, planReader, normalizer, monitoring,
                    revertAll, stateExport, seedLoader, seedRecon, inspector, scheduler, dialogs,
                    configStore, sleepControl, () => throw new NotSupportedException(),
                    () => { }, _ => { }, (_, _) => { });
                keepVm = new KeepAwakeViewModel(sleepControl, dialogs, (_, _) => { });
                heurVm = new HeuristicViewModel(sleepControl, dialogs, (_, _) => { });
            });

            await settingsVm!.EnsureLoadedAsync();
            Assert.DoesNotContain(store.GetChangeLog(50), e => e.ActionType == ChangeActionType.SettingChanged);

            fx.RunOnUi(() =>
            {
                // 1. ChangeLogView unclipped Source column with drawer closed and open
                var changeLogView = new ChangeLogView { DataContext = settingsVm };
                var host = new Window { Width = 1000, Height = 760, Content = changeLogView };
                host.Show();
                host.UpdateLayout();

                var changeLogViewport = Assert.IsType<TableViewport>(changeLogView.FindControl<TableViewport>("ChangeLogHorizontalScrollViewer"));
                var grid = Assert.IsType<Grid>(changeLogView.FindControl<Grid>("ChangeLogTableGrid"));
                Assert.Equal(ScrollBarVisibility.Disabled, changeLogViewport.HorizontalScrollBarVisibility);
                Assert.True(grid.Bounds.Width >= 940 - 0.5, $"ChangeLogTableGrid width {grid.Bounds.Width} should be >= 940.");

                settingsVm.IsDetailPanelVisible = true;
                host.UpdateLayout();
                Assert.True(grid.Bounds.Width >= 740 - 0.5, $"ChangeLogTableGrid width with drawer open {grid.Bounds.Width} should remain >= 740.");
                host.Close();

                // 2. HeuristicView Signal Health Column 0 >= 136px
                heurVm!.SignalRows.Add(new HeuristicSignalRowViewModel
                {
                    Score = new HeuristicSignalScore(
                        "ctx.wakelock.1", "Realtek High Definition Audio", "Active", "—", 0.0, 0.0, 0.0,
                        SignalReliabilityStatus.Active, false, "Audio stream active")
                });
                heurVm.SignalRows.Add(new HeuristicSignalRowViewModel
                {
                    Score = new HeuristicSignalScore(
                        "ctx.wakelock.2", "Legacy Kernel Caller", "Active", "—", 0.0, 0.0, 0.0,
                        SignalReliabilityStatus.Active, false, "Kernel hold")
                });
                heurVm.SelectedSubTab = HeuristicSubTab.Activity;
                var heurView = new HeuristicView { DataContext = heurVm };
                var hHost = new Window { Width = 1000, Height = 760, Content = heurView };
                hHost.Show();
                hHost.UpdateLayout();

                var signalList = Assert.IsType<ListBox>(heurView.FindControl<ListBox>("SignalRowsListBox"));
                var firstName = signalList.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(tb => tb.Text == "Realtek High Definition Audio");
                Assert.NotNull(firstName);
                Assert.True(firstName!.Bounds.Width >= 136 - 0.5, $"Signal Column 0 width {firstName.Bounds.Width} should be >= 136.");
                hHost.Close();

                // 3. KeepAwakeView Quick Power Actions non-clipping + Hibernate disabled + past target rolled forward
                var keepView = new KeepAwakeView { DataContext = keepVm };
                var kHost = new Window { Width = 1000, Height = 760, Content = keepView };
                kHost.Show();
                kHost.UpdateLayout();

                foreach (var btnName in new[]
                         {
                             "QuickTurnOffDisplaysButton", "QuickLockPcButton", "QuickSignOutButton",
                             "QuickSleepNowButton", "QuickHibernateButton", "QuickRestartButton", "QuickShutDownButton"
                         })
                {
                    var btn = Assert.IsType<Button>(keepView.FindControl<Button>(btnName));
                    Assert.True(btn.DesiredSize.Width <= btn.Bounds.Width + 1.0,
                        $"{btnName} clips horizontally: Desired={btn.DesiredSize.Width}, Actual={btn.Bounds.Width}");
                }
                Assert.False(Assert.IsType<Button>(keepView.FindControl<Button>("QuickHibernateButton")).IsEnabled);

                Assert.True(KeepAwakeViewModel.TryParseLocalTimeOfDay(keepVm!.TargetTimeText, out var parsedTod));
                var displayedTarget = new DateTimeOffset(keepVm.TargetDate.Date + parsedTod, TimeZoneInfo.Local.GetUtcOffset(keepVm.TargetDate.Date + parsedTod));
                Assert.True(displayedTarget >= DateTimeOffset.Now.AddMinutes(-1), "Past TargetDateTimeLocal must roll forward.");
                kHost.Close();

                // 4. PresenceMediaView Incoming Host & Outgoing Client headers rendered; slim General omits card
                var presenceView = new PresenceMediaView { DataContext = settingsVm };
                var pHost = new Window { Width = 1000, Height = 760, Content = presenceView };
                pHost.Show();
                pHost.UpdateLayout();
                var incoming = Assert.IsType<TextBlock>(presenceView.FindControl<TextBlock>("IncomingHostGroupHeader"));
                var outgoing = Assert.IsType<TextBlock>(presenceView.FindControl<TextBlock>("OutgoingClientGroupHeader"));
                Assert.Contains("Incoming Host", incoming.Text);
                Assert.Contains("Outgoing Client", outgoing.Text);
                pHost.Close();

                var settingsView = new SettingsView { DataContext = settingsVm };
                var sHost = new Window { Width = 1000, Height = 760, Content = settingsView };
                sHost.Show();
                sHost.UpdateLayout();
                Assert.Null(settingsView.FindControl<Border>("PresenceAndMediaPolicyCard"));
                Assert.Equal("General", Assert.IsType<TextBlock>(settingsView.FindControl<TextBlock>("SettingsPageTitle")).Text);
                sHost.Close();

                // 5. SettingsWindow & MainWindow Feedback Dismiss buttons
                var sw = new SettingsWindow { Width = 1000, Height = 760 };
                sw.Show();
                sw.UpdateLayout();
                var swDismiss = Assert.IsType<Button>(sw.FindControl<Button>("FeedbackDismissButton"));
                swDismiss.Measure(new Avalonia.Size(200, 100));
                Assert.True(swDismiss.MinHeight >= 26);
                Assert.True(swDismiss.DesiredSize.Width > 0);
                sw.Close();

                var mw = new MainWindow { Width = 860, Height = 640 };
                mw.Show();
                mw.UpdateLayout();
                var mwDismiss = Assert.IsType<Button>(mw.FindControl<Button>("FeedbackDismissButton"));
                mwDismiss.Measure(new Avalonia.Size(200, 100));
                Assert.True(mwDismiss.MinHeight >= 26);
                Assert.True(mwDismiss.DesiredSize.Width > 0);
                mw.Close();

                // 6. Hidden-window SetUiActive(false -> true) re-hydrates settings changed while hidden
                keepVm.SetUiActive(false);
                sleepControl.StartKeepAwake(presetDurationMinutes: 180, ChangeInitiator.User);
                keepVm.SetUiActive(true);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.True(keepVm.TimerEnabled);
                Assert.Equal(180, keepVm.TimerDurationMinutes);
                // Editing unrelated BlockDisplay must NOT clobber the preset started while hidden
                keepVm.BlockDisplay = !keepVm.BlockDisplay;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                var afterEdit = configStore.Load();
                Assert.True(afterEdit.KeepAwake.TimerEnabled);
                Assert.Equal(180, afterEdit.KeepAwake.TimerDurationMinutes);
            });
        }
        finally
        {
            monitoringDisposeSafe();
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
        }

        static void monitoringDisposeSafe() { }
    }

    [Fact]
    public void AllDataTables_KeepColumnsAlignedAndLocked_AcrossLongStringsLiveUpdatesAndThemes()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-table-align-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-table-align-prof-{Guid.NewGuid():N}.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));

            var runner = new StubRunner();
            var normalizer = new CallerNormalizer(new StubDosResolver());
            var overridesParser = new PowerOverridesParser();
            var planReader = new StubPlanReader();
            using var listener = new PowerBroadcastListener();
            var eval = new PollEvaluator(store, new RequestCrossReferencer(normalizer), normalizer);
            using var monitoring = new MonitoringService(
                store, runner, new PowerRequestsParser(), overridesParser, new StubSchemeReader(),
                new StubIdleProvider(), new StubLastWakeProvider(), eval, listener);
            var overrideService = new OverrideManagementService(store, runner, overridesParser, normalizer);
            var revertAll = new RevertAllService(store, runner);
            var stateExport = new StateExportService(store, configStore);
            var seedLoader = new SeedProfileLoader();
            var seedRecon = new SeedReconciliationService(store, normalizer);
            var inspector = new WindowsPowerSettingsInspector(store, runner, planReader, new StubRegistry());
            var settingService = new PowerSettingService(store, runner);
            var scheduler = new TaskSchedulerService(store, runner);
            var dialogs = new DialogService(store);
            var timelineService = new DayTimelineService(store, new StubEventReader());
            using var sleepControl = new SleepControlService(
                configStore, store, new StubTelemetry(), new StubPower(hibernateAvailable: true),
                () => false, () => [], () => new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800));

            var originalTheme = fx.App.RequestedThemeVariant;
            try
            {
                fx.RunOnUi(() =>
                {
                    var unbrokenLongPath = @"\Device\HarddiskVolume3\ProgramFiles\ExtremelyLongVendorNameWithoutSpaces\Subfolder\DeepExecutableNameHoldingWakeLock.exe";
                    var longReason = $"Antigravity: app ({unbrokenLongPath}) asking Windows to keep the display and system awake continuously " + new string('X', 160);

                    // 1. Signal Health & Dynamic Pruning (HeuristicView)
                    var heurVm = new HeuristicViewModel(sleepControl, dialogs, (_, _) => { });
                    var shortRow = new HeuristicSignalRowViewModel
                    {
                        Score = new HeuristicSignalScore(
                            "Cpu", "CPU", "9.8%", "floor 2.0% (edge 6.0%)", 0.0, 1.0, 0.0,
                            SignalReliabilityStatus.Active, false, "3.6% on average")
                    };
                    var longWakelockRow = new HeuristicSignalRowViewModel
                    {
                        Score = new HeuristicSignalScore(
                            "ExternalSystemReq", "Wakelocks", "Steam Streaming Microphone", "Stuck after 30m idle", 1.0, 1.0, 1.0,
                            SignalReliabilityStatus.Active, false, longReason)
                    };
                    var screenRow = new HeuristicSignalRowViewModel
                    {
                        Score = new HeuristicSignalScore(
                            HeuristicAutoSleepEvaluator.ContextRowPrefix + "Screen", "Screen", "Antigravity", "Stuck after 45m idle", 0.0, 0.0, 0.0,
                            SignalReliabilityStatus.Active, false, longReason)
                    };
                    heurVm.SignalRows.Add(shortRow);
                    heurVm.SignalRows.Add(longWakelockRow);
                    heurVm.SignalRows.Add(screenRow);

                    heurVm.SelectedSubTab = HeuristicSubTab.Activity;
                    var heurView = new HeuristicView { DataContext = heurVm };
                    var hHost = new Window { Width = 1180, Height = 800, Content = heurView };
                    hHost.Show();
                    hHost.UpdateLayout();

                    var signalViewport = Assert.IsType<TableViewport>(heurView.FindControl<TableViewport>("SignalTableViewport"));
                    var signalGrid = Assert.IsType<Grid>(heurView.FindControl<Grid>("SignalTableGrid"));
                    var signalList = Assert.IsType<ListBox>(heurView.FindControl<ListBox>("SignalRowsListBox"));

                    Assert.Equal(ScrollBarVisibility.Disabled, signalViewport.HorizontalScrollBarVisibility);
                    Assert.True(signalViewport.Extent.Width <= signalViewport.Viewport.Width + 0.5,
                        $"SignalTableViewport extent {signalViewport.Extent.Width} exceeds viewport {signalViewport.Viewport.Width}.");

                    var initialOffsets = AssertTableColumnsAligned("HeuristicView@1180", signalGrid, signalList);

                    // Verify Columns 1..6 are right-aligned in both header and rows
                    var headerGrid = Assert.IsType<Grid>(Assert.IsType<Border>(signalGrid.Children[0]).Child);
                    for (var c = 1; c < headerGrid.ColumnDefinitions.Count; c++)
                    {
                        var htb = Assert.IsType<TextBlock>(headerGrid.Children[c]);
                        Assert.Equal(HorizontalAlignment.Right, htb.HorizontalAlignment);
                        Assert.Equal(TextAlignment.Right, htb.TextAlignment);
                    }
                    var firstRowGrid = GetRowGrids(signalList).First();
                    for (var c = 1; c < firstRowGrid.ColumnDefinitions.Count; c++)
                    {
                        var cell = firstRowGrid.Children[c];
                        if (cell is TextBlock tb)
                        {
                            Assert.Equal(TextAlignment.Right, tb.TextAlignment);
                        }
                        else if (cell is Border b)
                        {
                            Assert.Equal(HorizontalAlignment.Right, b.HorizontalAlignment);
                        }
                    }

                    // Live in-place mutation must not shift any column X-offset
                    shortRow.Score = shortRow.Score with { ReasonText = new string('M', 300) };
                    hHost.UpdateLayout();
                    var afterMutationOffsets = AssertTableColumnsAligned("HeuristicView@1180-mutated", signalGrid, signalList);
                    Assert.Equal(initialOffsets.Count, afterMutationOffsets.Count);
                    for (var i = 0; i < initialOffsets.Count; i++)
                    {
                        Assert.Equal(initialOffsets[i], afterMutationOffsets[i], 0.01);
                    }

                    // Resize to narrowest supported SettingsWindow width (1000x760)
                    hHost.Width = 1000;
                    hHost.Height = 760;
                    hHost.UpdateLayout();
                    Assert.Equal(ScrollBarVisibility.Disabled, signalViewport.HorizontalScrollBarVisibility);
                    Assert.True(signalViewport.Extent.Width <= signalViewport.Viewport.Width + 0.5);
                    AssertTableColumnsAligned("HeuristicView@1000", signalGrid, signalList);
                    hHost.Close();

                    // 2. TimelineView with 320-char Headline/Details and 140-char clickable CulpritName
                    var timelineVm = new TimelineViewModel(timelineService, dialogs, _ => { }, (_, _) => { });
                    var now = DateTimeOffset.UtcNow;
                    timelineVm.FilteredEntries.Add(new TimelineEntryRowViewModel
                    {
                        Entry = new TimelineEntry(now, now.AddMinutes(5), TimelineCategory.SleepResume, "Sleep", "Slept", "Entered S3.", TimeSpan.FromMinutes(5), null, "Power Button", null, null, "Kernel-Power", 42),
                        TimeSpanText = "08:00 → 08:05",
                        CategoryBadgeText = "Sleep / Wake",
                        CategoryToolTip = "Sleep",
                        Category = TimelineCategory.SleepResume,
                        Headline = "Slept",
                        Details = "Entered S3.",
                        DurationText = "5m"
                    });
                    timelineVm.FilteredEntries.Add(new TimelineEntryRowViewModel
                    {
                        Entry = new TimelineEntry(
                            now.AddHours(-1), now, TimelineCategory.SleepBlocked, "Blocked",
                            "Blocked " + new string('H', 160) + " " + unbrokenLongPath,
                            "Details " + new string('D', 160) + " " + unbrokenLongPath,
                            TimeSpan.FromHours(1), 42,
                            "VeryLongCulpritProcessName_" + new string('C', 115) + ".exe",
                            "SYSTEM", null, "WakeGuard", 1),
                        TimeSpanText = "07:00 → 08:00",
                        CategoryBadgeText = "Sleep Blocked",
                        CategoryToolTip = "Sleep blocked",
                        Category = TimelineCategory.SleepBlocked,
                        Headline = "Blocked " + new string('H', 160) + " " + unbrokenLongPath,
                        Details = "Details " + new string('D', 160) + " " + unbrokenLongPath,
                        DurationText = "1h 0m"
                    });
                    timelineVm.HasNoEntries = false;

                    var timelineView = new TimelineView { DataContext = timelineVm };
                    var tHost = new Window { Width = 1000, Height = 760, Content = timelineView };
                    tHost.Show();
                    tHost.UpdateLayout();
                    var tlViewport = Assert.IsType<TableViewport>(timelineView.FindControl<TableViewport>("TimelineTableViewport"));
                    var tlGrid = Assert.IsType<Grid>(timelineView.FindControl<Grid>("TimelineTableGrid"));
                    var tlList = Assert.IsType<ListBox>(timelineView.FindControl<ListBox>("TimelineListBox"));
                    Assert.Equal(ScrollBarVisibility.Disabled, tlViewport.HorizontalScrollBarVisibility);
                    Assert.True(tlViewport.Extent.Width <= tlViewport.Viewport.Width + 0.5);
                    AssertTableColumnsAligned("TimelineView@1000", tlGrid, tlList);
                    tHost.Close();

                    // 3. BlockersView
                    var blockersVm = new BlockersViewModel(store, overrideService, monitoring, dialogs, (_, _) => { });
                    blockersVm.FilteredEntities.Add(new BlockerEntityRowViewModel
                    {
                        Entity = new RequestEntity
                        {
                            Id = 1, CallerType = CallerType.Process, CanonicalName = "short.exe",
                            CanonicalKey = "PROCESS:short.exe", Status = EntityStatus.Blocked,
                            ObservedRequestTypes = PowerRequestTypeFlags.System, LastSeenUtc = now, TotalViolationCount = 2
                        },
                        HasSleepViolation = true
                    });
                    blockersVm.FilteredEntities.Add(new BlockerEntityRowViewModel
                    {
                        Entity = new RequestEntity
                        {
                            Id = 2, CallerType = CallerType.Driver,
                            CanonicalName = "ExtremelyLongKernelDriverName_" + new string('K', 120),
                            CanonicalKey = "DRIVER:long", Status = EntityStatus.External,
                            ObservedRequestTypes = PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode | PowerRequestTypeFlags.Execution,
                            LastSeenUtc = now, TotalViolationCount = 999
                        },
                        HasDisplayViolation = true,
                        HasSleepViolation = true
                    });

                    var blockersView = new BlockersView { DataContext = blockersVm };
                    var bHost = new Window { Width = 1000, Height = 760, Content = blockersView };
                    bHost.Show();
                    bHost.UpdateLayout();
                    var bViewport = Assert.IsType<TableViewport>(blockersView.FindControl<TableViewport>("BlockersTableViewport"));
                    var bGrid = Assert.IsType<Grid>(blockersView.FindControl<Grid>("BlockersTableGrid"));
                    var bList = Assert.IsType<ListBox>(blockersView.FindControl<ListBox>("BlockersListBox"));
                    Assert.Equal(ScrollBarVisibility.Disabled, bViewport.HorizontalScrollBarVisibility);
                    AssertTableColumnsAligned("BlockersView@1000", bGrid, bList);
                    bHost.Close();

                    // 4. ChangeLogView
                    var settingsVm = new SettingsViewModel(
                        store, runner, overridesParser, planReader, normalizer, monitoring,
                        revertAll, stateExport, seedLoader, seedRecon, inspector, scheduler, dialogs,
                        configStore, sleepControl, () => throw new NotSupportedException(),
                        () => { }, _ => { }, (_, _) => { });
                    settingsVm.ChangeLogEntries.Add(new ChangeLogRowViewModel
                    {
                        Entry = new ChangeLogEntry
                        {
                            Id = 1, TimestampUtc = now, ActionType = ChangeActionType.OverrideAdded,
                            TargetDescription = "short.exe", PreviousValue = "None", NewValue = "SYSTEM",
                            Succeeded = true, Initiator = ChangeInitiator.User
                        }
                    });
                    settingsVm.ChangeLogEntries.Add(new ChangeLogRowViewModel
                    {
                        Entry = new ChangeLogEntry
                        {
                            Id = 2, TimestampUtc = now, ActionType = ChangeActionType.PowerSettingChanged,
                            TargetDescription = "Target " + new string('T', 180) + " " + unbrokenLongPath,
                            PreviousValue = "Disabled_" + new string('P', 80),
                            NewValue = "Enabled_" + new string('N', 80),
                            CommandExecuted = "powercfg /setacvalueindex", Succeeded = true, Initiator = ChangeInitiator.DriftMonitor
                        }
                    });

                    var changeLogView = new ChangeLogView { DataContext = settingsVm };
                    var cHost = new Window { Width = 1000, Height = 760, Content = changeLogView };
                    cHost.Show();
                    cHost.UpdateLayout();
                    var cViewport = Assert.IsType<TableViewport>(changeLogView.FindControl<TableViewport>("ChangeLogHorizontalScrollViewer"));
                    var cGrid = Assert.IsType<Grid>(changeLogView.FindControl<Grid>("ChangeLogTableGrid"));
                    var cList = Assert.IsType<ListBox>(changeLogView.FindControl<ListBox>("ChangeLogListBox"));
                    Assert.Equal(ScrollBarVisibility.Disabled, cViewport.HorizontalScrollBarVisibility);
                    AssertTableColumnsAligned("ChangeLogView@1000", cGrid, cList);
                    cHost.Close();

                    // 5. PowerSettingsView (PowerPlans, WakeDevices, NicProperties) with 100-char active plan name
                    var powerVm = new PowerSettingsViewModel(store, inspector, settingService, planReader, runner, dialogs, (_, _) => { })
                    {
                        IsLoaded = true
                    };
                    powerVm.PowerPlans.Add(new PowerPlanRowViewModel
                    {
                        Plan = new PowerPlanSnapshot(Guid.NewGuid(), "Balanced", false, 600, 1800, 0, 0, 0, 0),
                        OriginalSummary = "None", IsDrifted = false, DriftBadgeText = "Synced", DriftToolTip = "",
                        CanApplyRecommended = true, CanRevert = false
                    });
                    powerVm.PowerPlans.Add(new PowerPlanRowViewModel
                    {
                        Plan = new PowerPlanSnapshot(Guid.NewGuid(), "ActivePlan_" + new string('A', 90), true, 900, 3600, 0, 1, 1, 1),
                        OriginalSummary = "None", IsDrifted = true, DriftBadgeText = "Drifted", DriftToolTip = "Drifted",
                        CanApplyRecommended = true, CanRevert = true
                    });
                    powerVm.WakeDevices.Add(new WakeDeviceRowViewModel
                    {
                        Device = new WakeDeviceInfo("HID Mouse", true, false, null, "dev:1")
                    });
                    powerVm.WakeDevices.Add(new WakeDeviceRowViewModel
                    {
                        Device = new WakeDeviceInfo(
                            "HID-compliant mouse " + new string('W', 100), false, true, "armed", "dev:2",
                            FriendlyHardwareName: "Very Long Friendly Gaming Mouse Name " + new string('F', 90),
                            Transport: "USB / Bluetooth")
                    });
                    powerVm.NicProperties.Add(new NicPropertyRowViewModel
                    {
                        Property = new NicWakePropertyInfo("Ethernet", "Intel NIC", "802.3", "Up", true, "*WakeOnMagicPacket", "Wake on Magic Packet", "1", "Enabled", true, "Locked", "nic:1", "1", true)
                    });
                    powerVm.NicProperties.Add(new NicPropertyRowViewModel
                    {
                        Property = new NicWakePropertyInfo(
                            "EthernetAdapterWithExtremelyLongName_" + new string('E', 60), "NIC", "802.3", "Up", true,
                            "*WakeOnPattern", "Wake on Pattern Match " + new string('N', 90),
                            "0", "DisabledVeryLongLocalizedValueText", false, null, "nic:2", "1", true)
                    });

                    var powerView = new PowerSettingsView { DataContext = powerVm };
                    var pHost = new Window { Width = 1000, Height = 760, Content = powerView };
                    pHost.Show();
                    pHost.UpdateLayout();
                    foreach (var (vpName, gridName, listName) in new[]
                             {
                                 ("PowerPlansTableViewport", "PowerPlansTableGrid", "PowerPlansListBox"),
                                 ("WakeDevicesTableViewport", "WakeDevicesTableGrid", "WakeDevicesListBox"),
                                 ("NicPropertiesTableViewport", "NicPropertiesTableGrid", "NicPropertiesListBox")
                             })
                    {
                        var vp = Assert.IsType<TableViewport>(powerView.FindControl<TableViewport>(vpName));
                        var g = Assert.IsType<Grid>(powerView.FindControl<Grid>(gridName));
                        var lb = Assert.IsType<ListBox>(powerView.FindControl<ListBox>(listName));
                        Assert.Equal(ScrollBarVisibility.Disabled, vp.HorizontalScrollBarVisibility);
                        AssertTableColumnsAligned($"{gridName}@1000", g, lb);
                    }
                    pHost.Close();

                    // 6. Theme variants (Dark & Light): WCAG >= 4.5 contrast for AccentTextBrush on CardBrush
                    foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
                    {
                        fx.App.RequestedThemeVariant = variant;
                        Assert.True(fx.App.TryGetResource("AccentTextBrush", variant, out var accentObj));
                        Assert.True(fx.App.TryGetResource("CardBrush", variant, out var cardObj));
                        var accentColor = Assert.IsAssignableFrom<ISolidColorBrush>(accentObj).Color;
                        var cardColor = Assert.IsAssignableFrom<ISolidColorBrush>(cardObj).Color;
                        var ratio = ContrastRatio(accentColor, cardColor);
                        Assert.True(ratio >= 4.5, $"AccentTextBrush on CardBrush contrast in {variant} is {ratio:F2}:1 (< 4.5:1).");

                        heurVm.SelectedSubTab = HeuristicSubTab.Activity;
                        var themeHost = new Window { Width = 1000, Height = 760, Content = new HeuristicView { DataContext = heurVm } };
                        themeHost.Show();
                        themeHost.UpdateLayout();
                        AssertTableColumnsAligned($"HeuristicView-{variant}",
                            Assert.IsType<Grid>(Assert.IsType<HeuristicView>(themeHost.Content).FindControl<Grid>("SignalTableGrid")),
                            Assert.IsType<ListBox>(Assert.IsType<HeuristicView>(themeHost.Content).FindControl<ListBox>("SignalRowsListBox")));
                        themeHost.Close();
                    }
                });
            }
            finally
            {
                fx.RunOnUi(() => fx.App.RequestedThemeVariant = originalTheme);
            }
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
        }
    }

    [Fact]
    public void Stage3_PlainEnglishHeuristicView_HidesJargon_RendersUnjudgedRows_AndBoundsNarrowLayout()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-stage3-ui-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-stage3-prof-{Guid.NewGuid():N}.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));
            var dialogs = new DialogService(store);
            using var sleepControl = new SleepControlService(
                configStore, store, new StubTelemetry(), new StubPower(hibernateAvailable: true),
                () => false, () => [], () => new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800));

            var originalTheme = fx.App.RequestedThemeVariant;
            try
            {
                fx.RunOnUi(() =>
                {
                    var heurVm = new HeuristicViewModel(sleepControl, dialogs, (_, _) => { })
                    {
                        NarrativeYourActivityText = "Away for 6 min. Last active app: Vivaldi (idle).",
                        NarrativeBackgroundActivityText = "No active jobs. Ignoring SteelSeries Sonar's audio lock because no sound is playing.",
                        NarrativeYourRoutineText = "Around Sunday evening, you usually return quickly — WakeGuard is being extra patient.",
                        WaitReceiptPlanText = "Turn off displays at 5 min → Sleep at 13 min",
                        LearningConfidencePlainText = "Still learning (2 of 6 breaks)",
                        LearningConfidencePlainDetailText = "Refines automatically as you step away",
                        HasLearningChanges = true,
                        HasNoLearningChanges = false
                    };
                    heurVm.WaitTimeFactors.Add(new WaitTimeFactor("Typical break (Sunday evening)", "11 min", "Learned from your usual evening breaks."));
                    heurVm.WaitTimeFactors.Add(new WaitTimeFactor("Recent quick-wake patience", "+2 min", "Extra buffer after you returned quickly."));
                    heurVm.LearningChanges.Add(new LearningChangeRowViewModel(new LearningChangeEvent
                    {
                        AtUtc = DateTimeOffset.UtcNow,
                        CategoryLabel = "Wait time",
                        Title = "Added extra wait time (+2 min)",
                        PlainReason = "You came back 3 min after sleep.",
                        ReversibleAdjustmentId = "adj-1",
                        IsIgnoreAction = false
                    }));
                    heurVm.LearningChanges.Add(new LearningChangeRowViewModel(new LearningChangeEvent
                    {
                        AtUtc = DateTimeOffset.UtcNow,
                        CategoryLabel = "Recognized app",
                        Title = "Recognized wow as a Game",
                        PlainReason = "Detected across 4 heavy 3D sessions.",
                        ReversibleAdjustmentId = "adj-2",
                        IsIgnoreAction = true
                    }));

                    var unjudgedWakelock = new HeuristicSignalRowViewModel
                    {
                        Score = new HeuristicSignalScore(
                            "ExternalSystemReq", "Wakelocks", "Spotify", "Stuck after 30m idle", 0.0, 0.0, 0.0,
                            SignalReliabilityStatus.Active, false, "not judged while you're using the PC", IsUnjudged: true)
                    };
                    var unjudgedScreen = new HeuristicSignalRowViewModel
                    {
                        Score = new HeuristicSignalScore(
                            HeuristicAutoSleepEvaluator.ContextRowPrefix + "Screen", "Screen", "Vivaldi", "Stuck after 45m idle", 0.0, 0.0, 0.0,
                            SignalReliabilityStatus.DownWeighted, false, "not judged while you're using the PC", IsUnjudged: true)
                    };
                    Assert.Equal("—", unjudgedWakelock.WeightText);
                    Assert.Equal("—", unjudgedWakelock.ScoreText);
                    Assert.Equal("Unjudged", unjudgedWakelock.ShortStatusText);
                    Assert.False(unjudgedWakelock.IsStatusOk);
                    Assert.Equal("—", unjudgedScreen.WeightText);
                    Assert.Equal("—", unjudgedScreen.ScoreText);
                    Assert.Equal("Unjudged", unjudgedScreen.ShortStatusText);
                    Assert.False(unjudgedScreen.IsStatusOk);
                    Assert.False(unjudgedScreen.IsStatusWarn);
                    heurVm.SignalRows.Add(unjudgedWakelock);
                    heurVm.SignalRows.Add(unjudgedScreen);

                    var heurView = new HeuristicView { DataContext = heurVm };
                    var expander = Assert.IsType<Expander>(heurView.FindControl<Expander>("TechnicalDetailsExpander"));
                    Assert.False(expander.IsExpanded);

                    foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
                    {
                        fx.App.RequestedThemeVariant = variant;
                        foreach (var (w, h) in new[] { (780, 640), (1000, 760) })
                        {
                            var host = new Window { Width = w, Height = h, Content = heurView };
                            host.Show();
                            host.UpdateLayout();

                            Assert.NotNull(heurView.FindControl<Border>("DrivingNowCard"));
                            Assert.NotNull(heurView.FindControl<Border>("WaitTimeReceiptCard"));
                            Assert.NotNull(heurView.FindControl<Border>("WhatChangedCard"));
                            Assert.False(expander.IsExpanded);

                            // No raw CS/math jargon or internal enum/TTL terms visible anywhere outside the collapsed Technical Details expander
                            var forbidden = new[] { "E[R]", "WorkP50", "LocalEpisodes", "prior n0=", "p_trust", "ES_CONTINUOUS", "lambda", "SystemSleep", "TTL" };
                            foreach (var tb in heurView.GetVisualDescendants().OfType<TextBlock>())
                            {
                                if (!tb.IsEffectivelyVisible || string.IsNullOrWhiteSpace(tb.Text)) continue;
                                if (tb.GetVisualAncestors().Contains(expander)) continue;
                                foreach (var bad in forbidden)
                                {
                                    Assert.DoesNotContain(bad, tb.Text, StringComparison.OrdinalIgnoreCase);
                                }
                            }

                            var waitScroll = Assert.IsType<ScrollViewer>(heurView.FindControl<ScrollViewer>("WaitFactorsScrollViewer"));
                            var learnedScroll = Assert.IsType<ScrollViewer>(heurView.FindControl<ScrollViewer>("LearnedFromYouScrollViewer"));
                            Assert.True(waitScroll.Extent.Width <= waitScroll.Viewport.Width + 1.0, $"WaitFactorsScrollViewer overflows at {w}x{h} ({variant})");
                            Assert.True(learnedScroll.Extent.Width <= learnedScroll.Viewport.Width + 1.0, $"LearnedFromYouScrollViewer overflows at {w}x{h} ({variant})");

                            host.Content = null;
                            host.Close();
                        }
                    }
                });
            }
            finally
            {
                fx.RunOnUi(() => fx.App.RequestedThemeVariant = originalTheme);
            }
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
        }
    }

    [Fact]
    public void PolishPass_DashboardFitsDefaultViewport_And_HeuristicTableHasZeroVerticalJitter()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-polish-ui-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-polish-prof-{Guid.NewGuid():N}.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));
            var runner = new StubRunner();
            var normalizer = new CallerNormalizer(new StubDosResolver());
            var overridesParser = new PowerOverridesParser();
            using var listener = new PowerBroadcastListener();
            var eval = new PollEvaluator(store, new RequestCrossReferencer(normalizer), normalizer);
            using var monitoring = new MonitoringService(
                store, runner, new PowerRequestsParser(), overridesParser, new StubSchemeReader(),
                new StubIdleProvider(), new StubLastWakeProvider(), eval, listener);
            var overrideService = new OverrideManagementService(store, runner, overridesParser, normalizer);
            var dialogs = new DialogService(store);
            var timelineService = new DayTimelineService(store, new StubEventReader());
            using var sleepControl = new SleepControlService(
                configStore, store, new StubTelemetry(), new StubPower(hibernateAvailable: true),
                () => false, () => [], () => new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800));

            fx.RunOnUi(() =>
            {
                // 1. Dashboard fits inside default 860x760 window with 3 Right now caller rows visible (not clipped off bottom)
                var dashVm = new DashboardViewModel(monitoring, overrideService, store, dialogs, sleepControl, timelineService, () => { }, (_, _) => { })
                {
                    HeadlineText = "In use",
                    HeadlineModeText = "Heuristic",
                    HeadlineDetailText = "You're using the PC. Once you leave and nothing else needs it, it sleeps after about 8 min.",
                    PlanChipText = "Heuristic · Responsive · ~8m target",
                    StatusSubtext = "1 caller keeping screen on · 0 holding sleep",
                    StatusPillText = "1 Keeping Screen On",
                    IsStatusPillAccent = true
                };
                dashVm.WhatsHappening.Add(new StatusItem("Network", "1.5 MB/s down · 2.4 MB/s up (Brave Browser)", "Full details", false));
                dashVm.WhatsHappening.Add(new StatusItem("Fixes", "2 temporary fixes active", "Full details", false));
                for (var i = 1; i <= 3; i++)
                {
                    dashVm.ActiveRequests.Add(new ActiveRequestRowViewModel
                    {
                        CallerType = CallerType.Process,
                        CallerTypeText = "PROCESS",
                        DisplayName = $"app{i}.exe",
                        RawCallerName = $"app{i}.exe",
                        CanonicalKey = $"PROCESS:app{i}.exe",
                        RequestFlags = PowerRequestTypeFlags.Display,
                        OverridableFlags = PowerRequestTypeFlags.Display,
                        RequestTypesText = "DISPLAY",
                        RequestTypesToolTip = "Display",
                        ReasonText = "Keeping screen on while you use this app",
                        Classification = RequestClassification.Blocking,
                        BlockingFlags = PowerRequestTypeFlags.Display
                    });
                }

                var dashView = new DashboardView { DataContext = dashVm };
                var dHost = new Window { Width = 860, Height = 760, Content = dashView };
                dHost.Show();
                dHost.UpdateLayout();

                var rightNowScroll = Assert.IsType<ScrollViewer>(dashView.FindControl<ScrollViewer>("RightNowScrollViewer"));
                var reqList = Assert.IsType<ItemsControl>(dashView.FindControl<ItemsControl>("ActiveRequestsItemsControl"));
                var rowBorders = reqList.GetVisualDescendants().OfType<Border>().Where(b => b.DataContext is ActiveRequestRowViewModel && b.BorderThickness == new Thickness(0, 1, 0, 0)).ToList();
                Assert.Equal(3, rowBorders.Count);
                for (var i = 0; i < 3; i++)
                {
                    var bottomInWin = (rowBorders[i].TranslatePoint(new Point(0, rowBorders[i].Bounds.Height), dHost)?.Y ?? double.MaxValue);
                    Assert.True(bottomInWin <= dHost.ClientSize.Height + 1.0,
                        $"Right now caller row {i + 1} clipped off bottom of 860x760 window: bottom={bottomInWin:F1}, height={dHost.ClientSize.Height:F1}");
                }
                Assert.True(rightNowScroll.Viewport.Height >= 60);
                dHost.Close();
                dashVm.Dispose();

                // 2. HeuristicView Signal Health table: fixed 38px row height & 0.0px Y shift on card below when Notes grows 12 -> 180 chars
                var heurVm = new HeuristicViewModel(sleepControl, dialogs, (_, _) => { });
                var netRow = new HeuristicSignalRowViewModel
                {
                    Score = new HeuristicSignalScore(
                        HeuristicBaselineTracker.KeyNetworkDown, "Network Down", "872 KB/s", "floor 7.8 KB/s (edge 25.6 KB/s)",
                        0.93, 1.0, 0.93, SignalReliabilityStatus.Active, false, "short note")
                };
                heurVm.SignalRows.Add(netRow);
                heurVm.SignalRows.Add(new HeuristicSignalRowViewModel
                {
                    Score = new HeuristicSignalScore(
                        HeuristicBaselineTracker.KeyCpu, "CPU", "9.1%", "floor 3.7% (edge 6.7%)",
                        0.21, 1.0, 0.21, SignalReliabilityStatus.Active, false, "30s avg 9.7%")
                });
                var gwTime = new DateTimeOffset(2026, 12, 27, 10, 15, 15, TimeSpan.Zero);
                heurVm.RecentGhostWakes.Add(new GhostWakeRowViewModel(new GhostWakeIncident
                {
                    WakeTimeUtc = gwTime,
                    CanonicalWakeSource = "USB Root Hub",
                    RawWakeSource = "USB Root Hub",
                    EvidenceSummary = "No user input after wake."
                }));
                heurVm.HasRecentGhostWakes = true;
                Assert.DoesNotContain("+00:00", heurVm.RecentGhostWakes[0].WhenLocalText, StringComparison.Ordinal);

                heurVm.ActiveMitigations.Add(new HeuristicMitigationRowViewModel
                {
                    Record = new TemporaryMitigationRecord
                    {
                        MitigationId = "m1",
                        Kind = MitigationKind.SoftStuckRequest,
                        State = MitigationState.Active,
                        TargetName = "NVIDIA High Definition Audio",
                        CanonicalKey = "DRIVER:nvidia",
                        RawTargetName = "NVIDIA High Definition Audio",
                        CallerType = CallerType.Driver,
                        CreatedUtc = gwTime,
                        ExpiresUtc = gwTime.AddHours(24),
                        EvidenceSummary = "System request (SystemSleep) held across silent audio-driver stream: held with nothing playing for 1m, 0m of it while you were away."
                    }
                });
                Assert.DoesNotContain("SystemSleep", heurVm.ActiveMitigations[0].EvidenceSummary, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("0m of it while you were away", heurVm.ActiveMitigations[0].EvidenceSummary, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("1m total)", heurVm.ActiveMitigations[0].EvidenceSummary, StringComparison.OrdinalIgnoreCase);

                heurVm.SelectedSubTab = HeuristicSubTab.Activity;
                var heurView = new HeuristicView { DataContext = heurVm };
                var hHost = new Window { Width = 1000, Height = 760, Content = heurView };
                hHost.Show();
                hHost.UpdateLayout();
                hHost.UpdateLayout();

                var signalList = Assert.IsType<ListBox>(heurView.FindControl<ListBox>("SignalRowsListBox"));
                var belowCard = Assert.IsType<Border>(heurView.FindControl<Border>("ActiveMitigationsCard"));
                var initialListHeight = signalList.Bounds.Height;
                var initialCardY = belowCard.TranslatePoint(default, heurView)?.Y ?? 0;
                var initialHeights = signalList.GetVisualDescendants().OfType<Border>()
                    .Where(b => b.Classes.Contains("table-row"))
                    .Select(b => b.Bounds.Height)
                    .ToList();
                Assert.All(initialHeights, ht => Assert.Equal(38.0, ht, 0.5));

                // Mutate Notes from short to 180 chars
                netRow.Score = netRow.Score with { ReasonText = new string('W', 180) + " · mostly VeryLongProcessNameWithoutSpaces" };
                hHost.UpdateLayout();
                hHost.UpdateLayout();

                var afterListHeight = signalList.Bounds.Height;
                var afterCardY = belowCard.TranslatePoint(default, heurView)?.Y ?? 0;
                var afterHeights = signalList.GetVisualDescendants().OfType<Border>()
                    .Where(b => b.Classes.Contains("table-row"))
                    .Select(b => b.Bounds.Height)
                    .ToList();
                Assert.Equal(initialListHeight, afterListHeight, 0.01);
                Assert.Equal(initialCardY, afterCardY, 0.01);
                Assert.Equal(initialHeights, afterHeights);
                hHost.Close();
            });
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
        }
    }

    [Fact]
    public void InlineConfirm_ResetPlacement_AndFormatting_PassZeroJitterAndSafetyChecks()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-confirm-ui-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-confirm-prof-{Guid.NewGuid():N}.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));
            var dialogs = new DialogService(store);
            using var sleepControl = new SleepControlService(configStore, store, new StubTelemetry(), new StubPower(true), () => false, () => [], () => null);

            fx.RunOnUi(() =>
            {
                var heurVm = new HeuristicViewModel(sleepControl, dialogs, (_, _) => { });
                var now = DateTimeOffset.UtcNow;
                var changeEvt = new LearningChangeEvent
                {
                    Id = "e1",
                    AtUtc = now,
                    CategoryLabel = "Recognized app",
                    Title = "Recognized wow",
                    PlainReason = "Observed heavy 3D sessions.",
                    ReversibleAdjustmentId = "adj-1",
                    IsIgnoreAction = true
                };
                heurVm.LearningChanges.Add(new LearningChangeRowViewModel(changeEvt, heurVm.InlineConfirm));
                heurVm.HasLearningChanges = true;
                heurVm.HasNoLearningChanges = false;
                heurVm.ActiveMitigations.Add(new HeuristicMitigationRowViewModel(heurVm.InlineConfirm)
                {
                    Record = new TemporaryMitigationRecord
                    {
                        MitigationId = "mit-1",
                        Kind = MitigationKind.SoftStuckRequest,
                        State = MitigationState.Active,
                        TargetName = "NVIDIA Audio",
                        CanonicalKey = "DRIVER:nvidia",
                        RawTargetName = "NVIDIA Audio",
                        CallerType = CallerType.Driver,
                        CreatedUtc = now,
                        ExpiresUtc = now.AddHours(23).AddMinutes(58).AddSeconds(45),
                        EvidenceSummary = "Silent audio stream holding sleep with nothing playing (2m total)."
                    }
                });
                heurVm.HasActiveMitigations = true;

                Assert.DoesNotContain("45s", heurVm.ActiveMitigations[0].RemainingText, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("h ", heurVm.ActiveMitigations[0].RemainingText, StringComparison.Ordinal);

                var heurView = new HeuristicView { DataContext = heurVm };
                var hHost = new Window { Width = 1000, Height = 800, Content = heurView };
                hHost.Show();
                hHost.UpdateLayout();

                var allHeurButtons = heurView.GetVisualDescendants().OfType<Button>().ToList();
                Assert.DoesNotContain(allHeurButtons, b => string.Equals(b.Content?.ToString(), "Reset Learning", StringComparison.Ordinal));
                Assert.DoesNotContain(allHeurButtons, b => string.Equals(b.Content?.ToString(), "Probe Now", StringComparison.Ordinal));

                var ignoreBtn = Assert.Single(allHeurButtons, b => b.IsVisible && string.Equals(b.Content?.ToString(), "Ignore", StringComparison.Ordinal));
                var ignoreWidthBefore = ignoreBtn.Bounds.Width;
                var ignoreXBefore = ignoreBtn.TranslatePoint(default, heurView)?.X ?? 0;
                Assert.False(heurVm.InlineConfirm.ArmOrConfirm("learn:adj-1"));
                hHost.UpdateLayout();
                Assert.Equal("Confirm?", ignoreBtn.Content?.ToString());
                Assert.Equal(ignoreWidthBefore, ignoreBtn.Bounds.Width, 0.01);
                Assert.Equal(ignoreXBefore, ignoreBtn.TranslatePoint(default, heurView)?.X ?? 0, 0.01);
                heurVm.InlineConfirm.TickTimeoutForTest();
                hHost.UpdateLayout();
                Assert.Equal("Ignore", ignoreBtn.Content?.ToString());

                // Switch to Activity & Locks sub-tab to verify Re-check Now, Always Allow, and Undo buttons
                heurVm.SelectedSubTab = HeuristicSubTab.Activity;
                hHost.UpdateLayout();
                allHeurButtons = heurView.GetVisualDescendants().OfType<Button>().ToList();
                Assert.Contains(allHeurButtons, b => b.IsEffectivelyVisible && string.Equals(b.Content?.ToString(), "Re-check Now", StringComparison.Ordinal));
                var allowBtn = Assert.Single(allHeurButtons, b => b.IsEffectivelyVisible && string.Equals(b.Content?.ToString(), "Always Allow", StringComparison.Ordinal));
                var undoBtn = Assert.Single(allHeurButtons, b => b.IsEffectivelyVisible && string.Equals(b.Content?.ToString(), "Undo", StringComparison.Ordinal));
                var allowW0 = allowBtn.Bounds.Width;
                var undoW0 = undoBtn.Bounds.Width;
                var undoX0 = undoBtn.TranslatePoint(default, heurView)?.X ?? 0;
                var allowX0 = allowBtn.TranslatePoint(default, heurView)?.X ?? 0;
                heurVm.InlineConfirm.ArmOrConfirm("mit-allow:mit-1");
                hHost.UpdateLayout();
                Assert.Equal("Confirm?", allowBtn.Content?.ToString());
                Assert.Equal(allowW0, allowBtn.Bounds.Width, 0.01);
                Assert.Equal(allowX0, allowBtn.TranslatePoint(default, heurView)?.X ?? 0, 0.01);
                Assert.Equal(undoW0, undoBtn.Bounds.Width, 0.01);
                Assert.Equal(undoX0, undoBtn.TranslatePoint(default, heurView)?.X ?? 0, 0.01);
                heurVm.InlineConfirm.ArmOrConfirm("mit-undo:mit-1");
                hHost.UpdateLayout();
                Assert.Equal("Always Allow", allowBtn.Content?.ToString());
                Assert.Equal("Confirm?", undoBtn.Content?.ToString());
                Assert.Equal(undoW0, undoBtn.Bounds.Width, 0.01);
                Assert.Equal(undoX0, undoBtn.TranslatePoint(default, heurView)?.X ?? 0, 0.01);
                hHost.Close();

                var settingsView = new SettingsView();
                Assert.NotNull(settingsView.FindControl<Button>("ResetLearningButton"));
                Assert.NotNull(settingsView.FindControl<Button>("ResetEverythingButton"));

                var dlg = new DestructiveConfirmationDialog("Reset Everything", "Factory reset?", "Wipes data.", "Reset Everything", isDestructive: true, checkboxLabel: "Also revert Windows changes", checkboxDefault: true);
                Assert.False(dlg.ConfirmButtonControl.IsDefault);
                Assert.True(dlg.CancelButtonControl.IsCancel);
                Assert.True(dlg.IsOptionChecked);
                dlg.Show();
                dlg.UpdateLayout();
                Assert.True(dlg.CancelButtonControl.IsFocused);
                dlg.Close();

                var planRow = new PowerPlanRowViewModel
                {
                    Plan = new PowerPlanSnapshot(Guid.NewGuid(), "Balanced", true, 600, 1800, 0, 0, 1, 0),
                    OriginalSummary = "Not stored yet",
                    IsDrifted = false,
                    DriftBadgeText = "OK",
                    DriftToolTip = "",
                    CanApplyRecommended = true,
                    CanRevert = false
                };
                Assert.Equal("Disabled", planRow.AwayModeAcText);
                Assert.Equal("Allowed", planRow.AwayModeDcText);
                Assert.Equal("Disabled", planRow.RtcWakeAcText);
                Assert.Contains("(0)", planRow.TechnicalDetails, StringComparison.Ordinal);
                Assert.Contains("(1)", planRow.TechnicalDetails, StringComparison.Ordinal);

                var nicRow = new NicPropertyRowViewModel
                {
                    Property = new NicWakePropertyInfo("Ethernet", "Intel I225-V", "802.3", "Up", true, "*WakeOnMagicPacket", "Wake on Magic Packet", "1", "Enabled", true, "WoL locked", "nic.eth.wol", null, false)
                };
                Assert.Equal("Enabled", nicRow.CurrentValueText);
                Assert.DoesNotContain("(1)", nicRow.CurrentValueText, StringComparison.Ordinal);
                Assert.Contains("Enabled (1)", nicRow.TechnicalDetails, StringComparison.Ordinal);

                Assert.Equal("1 event", DisplayFormatHelper.Pluralize(1, "event"));
                Assert.Equal("2 events", DisplayFormatHelper.Pluralize(2, "event"));
                Assert.Equal("1 violation span", DisplayFormatHelper.Pluralize(1, "violation span"));
                Assert.Equal("3 violation spans", DisplayFormatHelper.Pluralize(3, "violation span"));
                Assert.Equal("45s", DisplayFormatHelper.FormatMitigationRemaining(TimeSpan.FromSeconds(45)));
                Assert.Equal("1m 30s", DisplayFormatHelper.FormatMitigationRemaining(TimeSpan.FromSeconds(90)));
                Assert.Equal("5m", DisplayFormatHelper.FormatMitigationRemaining(TimeSpan.FromMinutes(4.5)));
                Assert.Equal("23h 58m", DisplayFormatHelper.FormatMitigationRemaining(new TimeSpan(23, 58, 45)));
                Assert.DoesNotContain("+00:00", DisplayFormatHelper.FormatLocalTimestamp(new DateTimeOffset(2026, 12, 27, 10, 15, 0, TimeSpan.Zero)), StringComparison.Ordinal);

                // 6. ChangeLogView Undo zero-jitter & full reversible round-trip (syncs General Ignore List, Locked & Ignored, and Change Log)
                var runner = new StubRunner();
                var normalizer = new CallerNormalizer(new StubDosResolver());
                var overridesParser = new PowerOverridesParser();
                var planReader = new StubPlanReader();
                using var listener = new PowerBroadcastListener();
                var pollEval = new PollEvaluator(store, new RequestCrossReferencer(normalizer), normalizer);
                using var monitoring = new MonitoringService(
                    store, runner, new PowerRequestsParser(), overridesParser, new StubSchemeReader(),
                    new StubIdleProvider(), new StubLastWakeProvider(), pollEval, listener);
                var revertAll = new RevertAllService(store, runner);
                var stateExport = new StateExportService(store, configStore);
                var seedLoader = new SeedProfileLoader();
                var seedRecon = new SeedReconciliationService(store, normalizer);
                var inspector = new WindowsPowerSettingsInspector(store, runner, planReader, new StubRegistry());
                var scheduler = new TaskSchedulerService(store, runner);
                var settingsVm = new SettingsViewModel(
                    store, runner, overridesParser, planReader, normalizer, monitoring,
                    revertAll, stateExport, seedLoader, seedRecon, inspector, scheduler, dialogs,
                    configStore, sleepControl, () => throw new NotSupportedException(),
                    () => { }, _ => { }, (_, _) => { });

                sleepControl.SyncGameIgnoreList([], ["wow"]);
                Assert.Contains("wow", sleepControl.Settings.GameFilters.IgnoreList, StringComparer.OrdinalIgnoreCase);
                Assert.Contains(sleepControl.GetLockedOrIgnoredItems(), i => i.Key == "game:wow");
                settingsVm.ReloadChangeLog();
                var revRow = Assert.Single(settingsVm.ChangeLogEntries, r => r.ReversibleKey == "game:wow" && r.CanUndo);

                var clView = new ChangeLogView { DataContext = settingsVm };
                var clHost = new Window { Width = 780, Height = 640, Content = clView };
                clHost.Show();
                clHost.UpdateLayout();

                var clUndoBtn = Assert.Single(
                    clView.GetVisualDescendants().OfType<Button>(),
                    b => b.IsVisible && string.Equals(b.Content?.ToString(), "Undo", StringComparison.Ordinal));
                var clUndoW0 = clUndoBtn.Bounds.Width;
                var clUndoX0 = clUndoBtn.TranslatePoint(default, clView)?.X ?? 0;

                // First click arms inline confirm to "Confirm?" with zero width/X shift
                settingsVm.UndoChangeLogRowCommand.Execute(revRow);
                clHost.UpdateLayout();
                Assert.Equal("Confirm?", clUndoBtn.Content?.ToString());
                Assert.Equal(clUndoW0, clUndoBtn.Bounds.Width, 0.01);
                Assert.Equal(clUndoX0, clUndoBtn.TranslatePoint(default, clView)?.X ?? 0, 0.01);

                // Second click executes restore, marks original row Restored, and appends a new Restored entry
                settingsVm.UndoChangeLogRowCommand.ExecuteAsync(revRow).GetAwaiter().GetResult();
                clHost.UpdateLayout();
                Assert.DoesNotContain("wow", sleepControl.Settings.GameFilters.IgnoreList, StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain(sleepControl.GetLockedOrIgnoredItems(), i => i.Key == "game:wow");
                var originalAfter = Assert.Single(settingsVm.ChangeLogEntries, r => r.Id == revRow.Id);
                Assert.True(originalAfter.IsRestored);
                Assert.False(originalAfter.CanUndo);
                Assert.Equal("Restored", originalAfter.ResultBadgeText);
                Assert.Contains(settingsVm.ChangeLogEntries, r => r.Entry.SettingKey == "restored:game:wow");
                clHost.Close();
            });
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
        }
    }

    [Fact]
    public void Phase4B_HeuristicSubTabs_SwitchCleanly_ShowActiveCountBadge_AndFit780x640()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-p4b-ui-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-p4b-prof-{Guid.NewGuid():N}.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));
            var dialogs = new DialogService(store);
            using var sleepControl = new SleepControlService(configStore, store, new StubTelemetry(), new StubPower(true), () => false, () => [], () => null);

            fx.RunOnUi(() =>
            {
                var heurVm = new HeuristicViewModel(sleepControl, dialogs, (_, _) => { });
                var heurView = new HeuristicView { DataContext = heurVm };
                var host = new Window { Width = 780, Height = 640, Content = heurView };
                host.Show();
                host.UpdateLayout();

                var overviewPanel = Assert.IsType<StackPanel>(heurView.FindControl<StackPanel>("OverviewTabPanel"));
                var activityPanel = Assert.IsType<StackPanel>(heurView.FindControl<StackPanel>("ActivityTabPanel"));
                var tuningPanel = Assert.IsType<Grid>(heurView.FindControl<Grid>("TuningTabPanel"));
                var expander = Assert.IsType<Expander>(heurView.FindControl<Expander>("TechnicalDetailsExpander"));

                Assert.Equal(HeuristicSubTab.Overview, heurVm.SelectedSubTab);
                Assert.True(overviewPanel.IsVisible);
                Assert.False(activityPanel.IsVisible);
                Assert.False(tuningPanel.IsVisible);
                Assert.False(expander.IsExpanded);
                Assert.Equal("Activity & Locks", heurVm.ActivityTabLabel);
                Assert.DoesNotContain(heurVm.NarrativeYourRoutineText, heurVm.RoutineStatusBannerText, StringComparison.OrdinalIgnoreCase);

                var now = DateTimeOffset.UtcNow;
                heurVm.ActiveMitigations.Add(new HeuristicMitigationRowViewModel(heurVm.InlineConfirm)
                {
                    Record = new TemporaryMitigationRecord { MitigationId = "m1", Kind = MitigationKind.SoftStuckRequest, State = MitigationState.Active, TargetName = "Audio A", CanonicalKey = "DRIVER:a", RawTargetName = "Audio A", CallerType = CallerType.Driver, CreatedUtc = now, ExpiresUtc = now.AddHours(12), EvidenceSummary = "Silent." }
                });
                heurVm.ActiveMitigations.Add(new HeuristicMitigationRowViewModel(heurVm.InlineConfirm)
                {
                    Record = new TemporaryMitigationRecord { MitigationId = "m2", Kind = MitigationKind.SoftStuckRequest, State = MitigationState.Active, TargetName = "Audio B", CanonicalKey = "DRIVER:b", RawTargetName = "Audio B", CallerType = CallerType.Driver, CreatedUtc = now, ExpiresUtc = now.AddHours(12), EvidenceSummary = "Silent." }
                });
                heurVm.HasActiveMitigations = true;
                Assert.Equal("Activity & Locks (2)", heurVm.ActivityTabLabel);

                heurVm.InlineConfirm.ArmOrConfirm("learn:test");
                Assert.True(heurVm.InlineConfirm.IsArmed("learn:test"));
                heurVm.SelectActivityTabCommand.Execute(null);
                host.UpdateLayout();
                Assert.False(heurVm.InlineConfirm.IsArmed("learn:test"));
                Assert.False(overviewPanel.IsVisible);
                Assert.True(activityPanel.IsVisible);
                Assert.False(tuningPanel.IsVisible);
                Assert.False(expander.IsExpanded);

                heurVm.SelectTuningTabCommand.Execute(null);
                host.UpdateLayout();
                Assert.False(overviewPanel.IsVisible);
                Assert.False(activityPanel.IsVisible);
                Assert.True(tuningPanel.IsVisible);

                foreach (var tab in new[] { HeuristicSubTab.Overview, HeuristicSubTab.Activity, HeuristicSubTab.Tuning })
                {
                    heurVm.SelectedSubTab = tab;
                    host.UpdateLayout();
                    var outerScroll = heurView.GetVisualDescendants().OfType<ScrollViewer>().First();
                    Assert.True(outerScroll.Extent.Width <= outerScroll.Viewport.Width + 1.5,
                        $"HeuristicView sub-tab {tab} overflows horizontally at 780x640: extent={outerScroll.Extent.Width:F1}, viewport={outerScroll.Viewport.Width:F1}");
                }

                heurVm.ActiveMitigations.Clear();
                Assert.Equal("Activity & Locks", heurVm.ActivityTabLabel);
                host.Close();
            });
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
        }
    }

    [Fact]
    public void Phase4C_PresenceMediaExtraction_SlimGeneral_AndShortcutsMove()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-p4c-ui-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-p4c-prof-{Guid.NewGuid():N}.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));
            var runner = new StubRunner();
            var normalizer = new CallerNormalizer(new StubDosResolver());
            var overridesParser = new PowerOverridesParser();
            var planReader = new StubPlanReader();
            using var listener = new PowerBroadcastListener();
            var eval = new PollEvaluator(store, new RequestCrossReferencer(normalizer), normalizer);
            using var monitoring = new MonitoringService(
                store, runner, new PowerRequestsParser(), overridesParser, new StubSchemeReader(),
                new StubIdleProvider(), new StubLastWakeProvider(), eval, listener);
            var revertAll = new RevertAllService(store, runner);
            var stateExport = new StateExportService(store, configStore);
            var seedLoader = new SeedProfileLoader();
            var seedRecon = new SeedReconciliationService(store, normalizer);
            var inspector = new WindowsPowerSettingsInspector(store, runner, planReader, new StubRegistry());
            var settingService = new PowerSettingService(store, runner);
            var overrideService = new OverrideManagementService(store, runner, overridesParser, normalizer);
            var timelineService = new DayTimelineService(store, new StubEventReader());
            var scheduler = new TaskSchedulerService(store, runner);
            var dialogs = new DialogService(store);
            using var sleepControl = new SleepControlService(
                configStore, store, new StubTelemetry(), new StubPower(hibernateAvailable: true),
                () => false, () => [], () => new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800));

            fx.RunOnUi(() =>
            {
                MainWindowViewModel? mainVm = null;
                HeuristicViewModel? heurVm = null;
                SettingsViewModel? settingsVm = null;

                Action openGeneral = () => mainVm?.SelectTabCommand.Execute(AppTab.General);
                Action openPresenceMedia = () => mainVm?.SelectTabCommand.Execute(AppTab.PresenceMedia);

                settingsVm = new SettingsViewModel(
                    store, runner, overridesParser, planReader, normalizer, monitoring,
                    revertAll, stateExport, seedLoader, seedRecon, inspector, scheduler, dialogs,
                    configStore, sleepControl, () => throw new NotSupportedException(),
                    () => heurVm?.RefreshLockedAndLearningLists(), _ => { }, (_, _) => { });
                var keepVm = new KeepAwakeViewModel(sleepControl, dialogs, (_, _) => { }, openGeneral);
                var autoSleepVm = new AutoSleepViewModel(sleepControl, runner, dialogs, (_, _) => { }, openGeneral, openPresenceMedia);
                heurVm = new HeuristicViewModel(
                    sleepControl, dialogs, (_, _) => { }, openGeneral,
                    () => settingsVm.ReloadChangeLogAndSettingsFromStore(),
                    openPresenceMedia);
                var dashboardVm = new DashboardViewModel(monitoring, overrideService, store, dialogs, sleepControl, timelineService, () => { }, (_, _) => { });
                var blockersVm = new BlockersViewModel(store, overrideService, monitoring, dialogs, (_, _) => { });
                var timelineVm = new TimelineViewModel(timelineService, dialogs, _ => { }, (_, _) => { });
                var powerVm = new PowerSettingsViewModel(store, inspector, settingService, planReader, runner, dialogs, (_, _) => { });

                mainVm = new MainWindowViewModel(
                    monitoring, store, dashboardVm, keepVm, autoSleepVm, heurVm,
                    blockersVm, timelineVm, powerVm, settingsVm, sleepControl);

                // 1. Sidebar order: Sleep modes strictly 3 items; Manage starts with Games, Media & Presence
                var settingsWindow = new SettingsWindow { DataContext = mainVm, Width = 1000, Height = 760 };
                settingsWindow.Show();
                settingsWindow.UpdateLayout();

                var navPanel = Assert.IsType<StackPanel>(settingsWindow.FindControl<StackPanel>("SidebarNavPanel"));
                var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                string? currentGroup = null;
                foreach (var child in navPanel.Children)
                {
                    if (child is TextBlock tb && tb.Classes.Contains("nav-group"))
                    {
                        currentGroup = tb.Text ?? string.Empty;
                        groups[currentGroup] = [];
                    }
                    else if (child is Button btn && currentGroup is not null)
                    {
                        var label = btn.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text ?? string.Empty;
                        groups[currentGroup].Add(label);
                    }
                }

                Assert.Equal(["Heuristic", "Keep Awake", "Auto-Sleep Guard"], groups["Sleep modes"]);
                Assert.Equal(["Games, Media & Presence", "Blockers & Overrides", "Power & Wake Devices"], groups["Manage"]);

                mainVm.SelectTabCommand.Execute(AppTab.PresenceMedia);
                Assert.True(mainVm.IsPresenceMediaSelected);
                Assert.Equal("Games, Media & Presence", mainVm.SelectedPageTitle);
                settingsWindow.Close();

                // 2. Slim General: titled "General", Data & Reset intact, PresenceAndMediaPolicyCard absent
                var settingsView = new SettingsView { DataContext = settingsVm };
                Assert.Equal("General", Assert.IsType<TextBlock>(settingsView.FindControl<TextBlock>("SettingsPageTitle")).Text);
                Assert.NotNull(settingsView.FindControl<Border>("DataAndResetCard"));
                Assert.NotNull(settingsView.FindControl<Button>("ResetLearningButton"));
                Assert.NotNull(settingsView.FindControl<Button>("ResetEverythingButton"));
                Assert.Null(settingsView.FindControl<Border>("PresenceAndMediaPolicyCard"));

                // 3. Cross-link navigation: Heuristic & Auto-Sleep Guard -> PresenceMedia; Keep Awake -> General
                mainVm.SelectedTab = AppTab.Heuristic;
                var heurView = new HeuristicView { DataContext = heurVm };
                var heurLink = Assert.IsType<Button>(heurView.FindControl<Button>("HeuristicPresenceMediaLinkButton"));
                heurLink.Command!.Execute(heurLink.CommandParameter);
                Assert.Equal(AppTab.PresenceMedia, mainVm.SelectedTab);

                mainVm.SelectedTab = AppTab.AutoSleep;
                var autoSleepView = new AutoSleepView { DataContext = autoSleepVm };
                var autoSleepLink = Assert.IsType<Button>(autoSleepView.FindControl<Button>("AutoSleepPresenceMediaLinkButton"));
                autoSleepLink.Command!.Execute(autoSleepLink.CommandParameter);
                Assert.Equal(AppTab.PresenceMedia, mainVm.SelectedTab);

                keepVm.OpenGeneralSettingsCommand.Execute(null);
                Assert.Equal(AppTab.General, mainVm.SelectedTab);

                // 4. Ignored-game 1:1 round-trip via PresenceMediaView -> Locked & Ignored + Change Log
                var presenceView = new PresenceMediaView { DataContext = settingsVm };
                Assert.Equal("Games, Media & Presence", Assert.IsType<TextBlock>(presenceView.FindControl<TextBlock>("PresenceMediaPageTitle")).Text);
                Assert.NotNull(presenceView.FindControl<TextBox>("GameAllowlistTextBox"));
                Assert.NotNull(presenceView.FindControl<TextBox>("GameIgnoreListTextBox"));
                settingsVm.GameIgnoreListText = "wow.exe";
                settingsVm.ApplyGameListsCommand.Execute(null);
                Assert.Contains("wow", sleepControl.Settings.GameFilters.IgnoreList);
                heurVm.RefreshLockedAndLearningLists();
                Assert.Contains(heurVm.LockedOrIgnoredItems, x => x.Key == "game:wow");

                settingsVm.GameIgnoreListText = string.Empty;
                settingsVm.ApplyGameListsCommand.Execute(null);
                Assert.DoesNotContain("wow", sleepControl.Settings.GameFilters.IgnoreList);
                heurVm.RefreshLockedAndLearningLists();
                Assert.DoesNotContain(heurVm.LockedOrIgnoredItems, x => x.Key == "game:wow");

                // 5. Windows System Shortcuts relocated to PowerSettingsView and removed from AutoSleepView
                var powerView = new PowerSettingsView { DataContext = powerVm };
                var shortcutsCard = Assert.IsType<Border>(powerView.FindControl<Border>("WindowsSystemShortcutsCard"));
                var shortcutLabels = shortcutsCard.GetVisualDescendants().OfType<Button>().Select(b => b.Content?.ToString()).ToList();
                Assert.Contains("Power Options", shortcutLabels);
                Assert.Contains("Display Settings", shortcutLabels);
                Assert.Contains("Task Manager", shortcutLabels);
                Assert.Null(autoSleepView.FindControl<Border>("WindowsSystemShortcutsCard"));
                var autoSleepButtons = autoSleepView.GetVisualDescendants().OfType<Button>().Select(b => b.Content?.ToString()).ToList();
                Assert.DoesNotContain("Power Options", autoSleepButtons);
                Assert.DoesNotContain("Display Settings", autoSleepButtons);
                Assert.DoesNotContain("Task Manager", autoSleepButtons);

                // 6. Zero horizontal clipping at 780x640 across PresenceMediaView, SettingsView, AutoSleepView, PowerSettingsView
                foreach (var (name, view) in new (string, UserControl)[]
                         {
                             ("PresenceMediaView", presenceView),
                             ("SettingsView", settingsView),
                             ("AutoSleepView", autoSleepView),
                             ("PowerSettingsView", powerView)
                         })
                {
                    var host = new Window { Width = 780, Height = 640, Content = view };
                    host.Show();
                    host.UpdateLayout();

                    var outerScroll = view.GetVisualDescendants().OfType<ScrollViewer>().First();
                    Assert.True(outerScroll.Extent.Width <= outerScroll.Viewport.Width + 1.5,
                        $"{name} overflows horizontally at 780x640: extent={outerScroll.Extent.Width:F1}, viewport={outerScroll.Viewport.Width:F1}");

                    foreach (var ctrl in view.GetVisualDescendants().OfType<Control>()
                                 .Where(c => c is Button or TextBox or ComboBox && c.IsEffectivelyVisible))
                    {
                        var topLeft = ctrl.TranslatePoint(default, host);
                        if (topLeft is { } p && ctrl.Bounds.Width > 0)
                        {
                            var label = (ctrl as Button)?.Content?.ToString() ?? ctrl.Name ?? string.Empty;
                            Assert.True(p.X + ctrl.Bounds.Width <= host.Bounds.Width + 1.5,
                                $"{name} control {ctrl.GetType().Name}('{label}') clips right edge at 780x640: right={p.X + ctrl.Bounds.Width:F1} > {host.Bounds.Width:F1}");
                        }
                    }

                    host.Close();
                }
            });
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
        }
    }

    [Fact]
    public void Phase4D_ActiveOnlyMitigationsOnBlockers_AndWakeupsOnTimeline_SyncAndZeroJitter()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-p4d-ui-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-p4d-prof-{Guid.NewGuid():N}.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));
            var runner = new StubRunner();
            var normalizer = new CallerNormalizer(new StubDosResolver());
            var overridesParser = new PowerOverridesParser();
            var planReader = new StubPlanReader();
            using var listener = new PowerBroadcastListener();
            var eval = new PollEvaluator(store, new RequestCrossReferencer(normalizer), normalizer);
            using var monitoring = new MonitoringService(
                store, runner, new PowerRequestsParser(), overridesParser, new StubSchemeReader(),
                new StubIdleProvider(), new StubLastWakeProvider(), eval, listener);
            var revertAll = new RevertAllService(store, runner);
            var stateExport = new StateExportService(store, configStore);
            var seedLoader = new SeedProfileLoader();
            var seedRecon = new SeedReconciliationService(store, normalizer);
            var inspector = new WindowsPowerSettingsInspector(store, runner, planReader, new StubRegistry());
            var settingService = new PowerSettingService(store, runner);
            var overrideService = new OverrideManagementService(store, runner, overridesParser, normalizer);
            var timelineService = new DayTimelineService(store, new StubEventReader());
            var scheduler = new TaskSchedulerService(store, runner);
            var dialogs = new DialogService(store);

            // Empty state first
            using (var emptySleepControl = new SleepControlService(
                configStore, store, new StubTelemetry(), new StubPower(hibernateAvailable: true),
                () => false, () => [], () => new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800)))
            {
                fx.RunOnUi(() =>
                {
                    var bVm = new BlockersViewModel(
                        store, overrideService, monitoring, dialogs, (_, _) => { },
                        () => emptySleepControl.GetActiveRequestMitigations(),
                        () => emptySleepControl.GetAlwaysAllowedCallerKeys(),
                        key => emptySleepControl.RestoreLockedItemAsync(key),
                        null,
                        () => emptySleepControl.GetActiveTemporaryMitigations(),
                        id => emptySleepControl.ProbeHeuristicMitigationNowAsync(id),
                        id => emptySleepControl.AlwaysAllowHeuristicTargetAsync(id),
                        id => emptySleepControl.UndoHeuristicMitigationAsync(id));
                    var tVm = new TimelineViewModel(timelineService, dialogs, _ => { }, (_, _) => { }, () => emptySleepControl.GetRecentGhostWakes());

                    var bView = new BlockersView { DataContext = bVm };
                    var bHost = new Window { Width = 780, Height = 640, Content = bView };
                    bHost.Show();
                    bHost.UpdateLayout();
                    var bCard = Assert.IsType<Border>(bView.FindControl<Border>("BlockersActiveMitigationsCard"));
                    Assert.False(bVm.HasActiveMitigations);
                    Assert.False(bCard.IsVisible);
                    bHost.Close();

                    var tView = new TimelineView { DataContext = tVm };
                    var tHost = new Window { Width = 780, Height = 640, Content = tView };
                    tHost.Show();
                    tHost.UpdateLayout();
                    var tStrip = Assert.IsType<Border>(tView.FindControl<Border>("TimelineRecentWakeupsStrip"));
                    Assert.False(tVm.HasRecentGhostWakes);
                    Assert.False(tStrip.IsVisible);
                    tHost.Close();
                });
            }

            // Populated state: seed 2 active temporary mitigations + 1 recent unintended wakeup
            var now = DateTimeOffset.UtcNow;
            var seededMitState = new HeuristicMitigationStoreState();
            seededMitState.ActiveMitigations.Add(new TemporaryMitigationRecord
            {
                MitigationId = "mit-allow-1",
                Kind = MitigationKind.SoftStuckRequest,
                State = MitigationState.Active,
                TargetName = "NVIDIA Audio",
                CanonicalKey = "DRIVER:nvidia-audio",
                RawTargetName = "NVIDIA Audio",
                CallerType = CallerType.Driver,
                CreatedUtc = now.AddMinutes(-10),
                ExpiresUtc = now.AddHours(23).AddMinutes(58).AddSeconds(40),
                EvidenceSummary = "Silent audio stream holding sleep with nothing playing (2m total)."
            });
            seededMitState.ActiveMitigations.Add(new TemporaryMitigationRecord
            {
                MitigationId = "mit-undo-1",
                Kind = MitigationKind.SoftStuckRequest,
                State = MitigationState.Active,
                TargetName = "SteelSeries Sonar",
                CanonicalKey = "DRIVER:sonar-audio",
                RawTargetName = "SteelSeries Sonar",
                CallerType = CallerType.Driver,
                CreatedUtc = now.AddMinutes(-5),
                ExpiresUtc = now.AddHours(11).AddMinutes(30),
                EvidenceSummary = "Silent audio stream holding sleep with nothing playing (1m total)."
            });
            var wakeTimeUtc = now.AddHours(-2);
            seededMitState.GhostWakeIncidents.Add(new GhostWakeIncident
            {
                WakeTimeUtc = wakeTimeUtc,
                CanonicalWakeSource = "Intel Ethernet I225-V",
                RawWakeSource = "PCI\\VEN_8086&DEV_15F3",
                EvidenceSummary = "Resumed from sleep with no keyboard or mouse input."
            });
            configStore.SaveHeuristicMitigations(seededMitState, now);

            using var sleepControl = new SleepControlService(
                configStore, store, new StubTelemetry(), new StubPower(hibernateAvailable: true),
                () => false, () => [], () => new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800));

            fx.RunOnUi(() =>
            {
                MainWindowViewModel? mainVm = null;
                HeuristicViewModel? heurVm = null;
                SettingsViewModel? settingsVm = null;

                settingsVm = new SettingsViewModel(
                    store, runner, overridesParser, planReader, normalizer, monitoring,
                    revertAll, stateExport, seedLoader, seedRecon, inspector, scheduler, dialogs,
                    configStore, sleepControl, () => throw new NotSupportedException(),
                    () => heurVm?.RefreshLockedAndLearningLists(), _ => { }, (_, _) => { });
                var keepVm = new KeepAwakeViewModel(sleepControl, dialogs, (_, _) => { });
                var autoSleepVm = new AutoSleepViewModel(sleepControl, runner, dialogs, (_, _) => { });
                heurVm = new HeuristicViewModel(
                    sleepControl, dialogs, (_, _) => { }, null,
                    () => settingsVm.ReloadChangeLogAndSettingsFromStore());
                heurVm.RefreshActiveMitigationsAndWakeups();
                var dashboardVm = new DashboardViewModel(monitoring, overrideService, store, dialogs, sleepControl, timelineService, () => { }, (_, _) => { });
                var blockersVm = new BlockersViewModel(
                    store, overrideService, monitoring, dialogs, (_, _) => { },
                    () => sleepControl.GetActiveRequestMitigations(),
                    () => sleepControl.GetAlwaysAllowedCallerKeys(),
                    key => sleepControl.RestoreLockedItemAsync(key),
                    () =>
                    {
                        settingsVm.ReloadChangeLogAndSettingsFromStore();
                        heurVm.RefreshLockedAndLearningLists();
                        heurVm.RefreshActiveMitigationsAndWakeups();
                    },
                    () => sleepControl.GetActiveTemporaryMitigations(),
                    id => sleepControl.ProbeHeuristicMitigationNowAsync(id),
                    id => sleepControl.AlwaysAllowHeuristicTargetAsync(id),
                    id => sleepControl.UndoHeuristicMitigationAsync(id));
                var timelineVm = new TimelineViewModel(timelineService, dialogs, _ => { }, (_, _) => { }, () => sleepControl.GetRecentGhostWakes());
                var powerVm = new PowerSettingsViewModel(store, inspector, settingService, planReader, runner, dialogs, (_, _) => { });
                mainVm = new MainWindowViewModel(
                    monitoring, store, dashboardVm, keepVm, autoSleepVm, heurVm,
                    blockersVm, timelineVm, powerVm, settingsVm, sleepControl);

                Assert.Equal(2, blockersVm.ActiveMitigations.Count);
                Assert.Equal("Activity & Locks (2)", heurVm.ActivityTabLabel);
                Assert.Equal("mit-undo-1", blockersVm.ActiveMitigations[0].MitigationId);
                Assert.Equal("mit-allow-1", blockersVm.ActiveMitigations[1].MitigationId);
                Assert.Contains("23h 58m", blockersVm.ActiveMitigations[1].RemainingText, StringComparison.Ordinal);

                // BlockersView populated render, zero clipping, zero-jitter inline confirm, tab-switch disarm
                var bView = new BlockersView { DataContext = blockersVm };
                var bHost = new Window { Width = 780, Height = 640, Content = bView };
                bHost.Show();
                bHost.UpdateLayout();

                var bCard = Assert.IsType<Border>(bView.FindControl<Border>("BlockersActiveMitigationsCard"));
                Assert.True(bCard.IsVisible);
                var allowBtns = bCard.GetVisualDescendants().OfType<Button>()
                    .Where(b => string.Equals(b.Content?.ToString(), "Always Allow", StringComparison.Ordinal)).ToList();
                var undoBtns = bCard.GetVisualDescendants().OfType<Button>()
                    .Where(b => string.Equals(b.Content?.ToString(), "Undo", StringComparison.Ordinal)).ToList();
                var recheckBtns = bCard.GetVisualDescendants().OfType<Button>()
                    .Where(b => string.Equals(b.Content?.ToString(), "Re-check Now", StringComparison.Ordinal)).ToList();
                Assert.Equal(2, allowBtns.Count);
                Assert.Equal(2, undoBtns.Count);
                Assert.Equal(2, recheckBtns.Count);

                foreach (var btn in bCard.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
                {
                    var p = btn.TranslatePoint(default, bHost);
                    Assert.True(p is not null && p.Value.X + btn.Bounds.Width <= bHost.Bounds.Width + 1.5,
                        $"BlockersActiveMitigationsCard button '{btn.Content}' clips at 780x640.");
                }

                var firstAllow = allowBtns[1];
                var firstUndo = undoBtns[1];
                var firstRecheck = recheckBtns[1];
                var wAllow0 = firstAllow.Bounds.Width;
                var wUndo0 = firstUndo.Bounds.Width;
                var xAllow0 = firstAllow.TranslatePoint(default, bCard)?.X ?? 0;
                var xUndo0 = firstUndo.TranslatePoint(default, bCard)?.X ?? 0;
                var xRecheck0 = firstRecheck.TranslatePoint(default, bCard)?.X ?? 0;

                // First click arms inline confirm with zero width/X shift
                blockersVm.AlwaysAllowMitigationCommand.Execute("mit-allow-1");
                bHost.UpdateLayout();
                Assert.Equal("Confirm?", firstAllow.Content?.ToString());
                Assert.Equal(wAllow0, firstAllow.Bounds.Width, 0.01);
                Assert.Equal(wUndo0, firstUndo.Bounds.Width, 0.01);
                Assert.Equal(xAllow0, firstAllow.TranslatePoint(default, bCard)?.X ?? 0, 0.01);
                Assert.Equal(xUndo0, firstUndo.TranslatePoint(default, bCard)?.X ?? 0, 0.01);
                Assert.Equal(xRecheck0, firstRecheck.TranslatePoint(default, bCard)?.X ?? 0, 0.01);

                // Tab switch disarms Blockers inline confirm
                mainVm.SelectedTab = AppTab.Timeline;
                bHost.UpdateLayout();
                Assert.Equal("Always Allow", firstAllow.Content?.ToString());
                Assert.False(blockersVm.InlineConfirm.IsArmed("mit-allow:mit-allow-1"));

                // Re-arm and confirm Always Allow -> lockstep sync across Blockers, Heuristic, Locked & Ignored, Change Log
                mainVm.SelectedTab = AppTab.Blockers;
                blockersVm.AlwaysAllowMitigationCommand.Execute("mit-allow-1");
                blockersVm.AlwaysAllowMitigationCommand.ExecuteAsync("mit-allow-1").GetAwaiter().GetResult();
                bHost.UpdateLayout();
                Assert.Single(blockersVm.ActiveMitigations);
                Assert.Single(heurVm.ActiveMitigations);
                Assert.Equal("Activity & Locks (1)", heurVm.ActivityTabLabel);
                Assert.Contains(heurVm.LockedOrIgnoredItems, i => i.Key.Contains("nvidia", StringComparison.OrdinalIgnoreCase));
                Assert.NotEmpty(store.GetChangeLog(limit: 10));

                // Arm and confirm Undo -> empties both views, hides card, resets badge
                blockersVm.UndoMitigationCommand.Execute("mit-undo-1");
                blockersVm.UndoMitigationCommand.ExecuteAsync("mit-undo-1").GetAwaiter().GetResult();
                bHost.UpdateLayout();
                Assert.Empty(blockersVm.ActiveMitigations);
                Assert.False(blockersVm.HasActiveMitigations);
                Assert.False(bCard.IsVisible);
                Assert.Empty(heurVm.ActiveMitigations);
                Assert.Equal("Activity & Locks", heurVm.ActivityTabLabel);
                bHost.Close();

                // TimelineView populated strip: local timestamp (no raw +00:00), fits 780x640
                var tView = new TimelineView { DataContext = timelineVm };
                var tHost = new Window { Width = 780, Height = 640, Content = tView };
                tHost.Show();
                tHost.UpdateLayout();
                var tStrip = Assert.IsType<Border>(tView.FindControl<Border>("TimelineRecentWakeupsStrip"));
                Assert.True(tStrip.IsVisible);
                var expectedLocal = DisplayFormatHelper.FormatLocalTimestamp(wakeTimeUtc);
                var stripTexts = tStrip.GetVisualDescendants().OfType<TextBlock>().Select(tb => tb.Text ?? string.Empty).ToList();
                Assert.Contains("Intel Ethernet I225-V", stripTexts);
                Assert.Contains(expectedLocal, stripTexts);
                Assert.DoesNotContain(stripTexts, s => s.Contains("+00:00", StringComparison.Ordinal));
                var stripRight = (tStrip.TranslatePoint(default, tHost)?.X ?? 0) + tStrip.Bounds.Width;
                Assert.True(stripRight <= tHost.Bounds.Width + 1.5,
                    $"TimelineRecentWakeupsStrip overflows 780x640: right={stripRight:F1}");
                tHost.Close();
            });
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
        }
    }

    [Fact]
    public void PreReleasePolish_Part1_CopyFormattingLayoutAndMultiLockChecks()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-polish-p1-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-polish-p1-{Guid.NewGuid():N}.json");
        try
        {
            // 1. Change Log concise action labels & humanized legacy transitions
            Assert.Equal("Mitigation Applied", ChangeLogRowViewModel.FormatActionLabel(ChangeActionType.HeuristicMitigationApplied));
            Assert.Equal("Mitigation Reverted", ChangeLogRowViewModel.FormatActionLabel(ChangeActionType.HeuristicMitigationReverted));
            Assert.Equal("Power Action", ChangeLogRowViewModel.FormatActionLabel(ChangeActionType.PowerActionExecuted));
            Assert.Equal("Ghost Wake", ChangeLogRowViewModel.FormatActionLabel(ChangeActionType.HeuristicGhostWakeDetected));
            Assert.Equal("None → Temporary override (24h)", ChangeLogRowViewModel.FormatTransition("NoOverride", "TemporaryRequestOverride (TTL 24h)"));
            Assert.Equal("Temporary override → Restored", ChangeLogRowViewModel.FormatTransition("TemporaryRequestOverride", "Restored"));

            // 2. Dashboard active-use caller pill consistency (no bright red Holding Sleep while in active use)
            var activeUseRow = new ActiveRequestRowViewModel
            {
                CallerType = CallerType.Driver,
                CallerTypeText = "DRIVER",
                DisplayName = "NVIDIA Audio",
                RawCallerName = "NVIDIA Audio",
                CanonicalKey = "driver:nvidia",
                RequestFlags = PowerRequestTypeFlags.System,
                BlockingFlags = PowerRequestTypeFlags.System,
                OverridableFlags = PowerRequestTypeFlags.System,
                RequestTypesText = "SYSTEM",
                RequestTypesToolTip = "System",
                ReasonText = "Audio stream open, no sound playing · judged once idle",
                Classification = RequestClassification.Blocking,
                IsActiveUseUnjudged = true
            };
            Assert.False(activeUseRow.IsSleepHoldingAlert);
            Assert.Equal("Sleep Lock", activeUseRow.StatusText);

            var awayRow = new ActiveRequestRowViewModel
            {
                CallerType = CallerType.Driver,
                CallerTypeText = "DRIVER",
                DisplayName = "NVIDIA Audio",
                RawCallerName = "NVIDIA Audio",
                CanonicalKey = "driver:nvidia",
                RequestFlags = PowerRequestTypeFlags.System,
                BlockingFlags = PowerRequestTypeFlags.System,
                OverridableFlags = PowerRequestTypeFlags.System,
                RequestTypesText = "SYSTEM",
                RequestTypesToolTip = "System",
                ReasonText = "Audio stream open, no sound playing",
                Classification = RequestClassification.Blocking,
                IsActiveUseUnjudged = false
            };
            Assert.True(awayRow.IsSleepHoldingAlert);
            Assert.Equal("Holding Sleep", awayRow.StatusText);

            // 3. Multi-lock Overview active-use narrative + compact "3 active" Wakelocks Current cell
            var t0 = new DateTimeOffset(2026, 12, 28, 21, 0, 0, TimeSpan.Zero);
            var evaluator = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, t0));
            evaluator.Reset(t0);
            var multiReqs = new[]
            {
                new ExternalRequestInfo("Antigravity.exe", PowerRequestTypeFlags.Display, false, CallerType.Process, "process:antigravity.exe", Reason: "Electron"),
                new ExternalRequestInfo("NVIDIA High Definition Audio", PowerRequestTypeFlags.System, false, CallerType.Driver, "driver:nvidia-audio", Reason: "An audio stream is currently in use.", IsSilentAudioDriverRequest: true),
                new ExternalRequestInfo("SteelSeries Sonar", PowerRequestTypeFlags.System, false, CallerType.Driver, "driver:sonar", Reason: "An audio stream is currently in use.", IsSilentAudioDriverRequest: true)
            };
            var multiSnap = new SystemTelemetrySnapshot(
                SampledUtc: t0.AddSeconds(5), CpuUsagePercent: 4.0, TotalNetworkKBps: 10, AdapterNetworkKBps: new Dictionary<string, double>(),
                HasBattery: false, IsOnBattery: false, BatteryPercent: null, RunningProcessNames: new HashSet<string>(),
                RawLastInputIdle: TimeSpan.FromSeconds(2), KeyboardIdle: TimeSpan.FromSeconds(2), MouseIdle: TimeSpan.FromSeconds(2),
                ControllerIdle: TimeSpan.MaxValue, HasConnectedController: false, CursorX: 0, CursorY: 0,
                LastCursorDeltaPx: 0, LastMouseMoveIgnoredAsJitter: false, ActiveAudioPlaybackApps: [], MaxAudioPeakLevel: 0,
                IsFullscreenAppActive: false, FullscreenAppName: null, UserNotificationStateText: "AcceptsNotifications",
                HasActiveExternalBlockingRequests: true, ActiveExternalRequestCallers: multiReqs.Select(r => r.CallerName).ToList(),
                ActivePowerPlanGuid: null, ActivePowerPlanName: "Balanced", GpuUsagePercent: 2, IsGpuTelemetryAvailable: true,
                DiskIoMBps: 0.2, IsDiskTelemetryAvailable: true, ExternalRequests: multiReqs);
            var multiEval = evaluator.Evaluate(new HeuristicConfig(), multiSnap, t0.AddSeconds(5));
            Assert.NotNull(multiEval.Narrative);
            Assert.Contains("Antigravity", multiEval.Narrative!.BackgroundActivity, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("2 audio locks", multiEval.Narrative.BackgroundActivity, StringComparison.OrdinalIgnoreCase);
            var wlSig = multiEval.Signals.Single(s => s.SignalKey == "ExternalSystemReq");
            Assert.Equal("2 active", wlSig.CurrentReadingText);
            Assert.Contains("judged once idle", wlSig.ReasonText, StringComparison.OrdinalIgnoreCase);

            // 4. Keep Awake plain-English hold status pill & local time parsing
            Assert.Equal("No hold active", KeepAwakeViewModel.FormatHoldStatusPill("ES_CONTINUOUS (None)"));
            Assert.Equal("Holding system", KeepAwakeViewModel.FormatHoldStatusPill("ES_CONTINUOUS | ES_SYSTEM_REQUIRED"));
            Assert.Equal("Holding display & system", KeepAwakeViewModel.FormatHoldStatusPill("ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED"));
            Assert.True(KeepAwakeViewModel.TryParseLocalTimeOfDay("10:30 PM", out var pmTod));
            Assert.Equal(new TimeSpan(22, 30, 0), pmTod);
            Assert.True(KeepAwakeViewModel.TryParseLocalTimeOfDay("22:30", out var h24Tod));
            Assert.Equal(new TimeSpan(22, 30, 0), h24Tod);

            // 5. Headless UI layout checks at 780x640 (PowerSettings spacing, Timeline MaxHeight, KeepAwake pill, ChangeLog columns)
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));
            var runner = new StubRunner();
            var normalizer = new CallerNormalizer(new StubDosResolver());
            var overridesParser = new PowerOverridesParser();
            var planReader = new StubPlanReader();
            using var listener = new PowerBroadcastListener();
            var pollEval = new PollEvaluator(store, new RequestCrossReferencer(normalizer), normalizer);
            using var monitoring = new MonitoringService(
                store, runner, new PowerRequestsParser(), overridesParser, new StubSchemeReader(),
                new StubIdleProvider(), new StubLastWakeProvider(), pollEval, listener);
            var revertAll = new RevertAllService(store, runner);
            var stateExport = new StateExportService(store, configStore);
            var seedLoader = new SeedProfileLoader();
            var seedRecon = new SeedReconciliationService(store, normalizer);
            var inspector = new WindowsPowerSettingsInspector(store, runner, planReader, new StubRegistry());
            var settingService = new PowerSettingService(store, runner);
            var timelineService = new DayTimelineService(store, new StubEventReader());
            var scheduler = new TaskSchedulerService(store, runner);
            var dialogs = new DialogService(store);
            using var sleepControl = new SleepControlService(
                configStore, store, new StubTelemetry(), new StubPower(true), () => false, () => [], () => null);

            fx.RunOnUi(() =>
            {
                var keepVm = new KeepAwakeViewModel(sleepControl, dialogs, (_, _) => { });
                var keepView = new KeepAwakeView { DataContext = keepVm };
                var kHost = new Window { Width = 780, Height = 640, Content = keepView };
                kHost.Show();
                kHost.UpdateLayout();
                var pill = Assert.IsType<TextBlock>(keepView.FindControl<TextBlock>("KeepAwakeHoldStatusPillText"));
                Assert.DoesNotContain("ES_CONTINUOUS", pill.Text ?? string.Empty, StringComparison.Ordinal);
                Assert.Equal("No hold active", pill.Text);
                kHost.Close();

                var timelineVm = new TimelineViewModel(timelineService, dialogs, _ => { }, (_, _) => { });
                var timelineView = new TimelineView { DataContext = timelineVm };
                var tlHost = new Window { Width = 780, Height = 640, Content = timelineView };
                tlHost.Show();
                tlHost.UpdateLayout();
                var wakeScroll = Assert.IsType<ScrollViewer>(timelineView.FindControl<ScrollViewer>("TimelineRecentWakeupsScrollViewer"));
                Assert.Equal(106, wakeScroll.MaxHeight);
                tlHost.Close();

                var powerVm = new PowerSettingsViewModel(store, inspector, settingService, planReader, runner, dialogs, (_, _) => { });
                var powerView = new PowerSettingsView { DataContext = powerVm };
                var pHost = new Window { Width = 780, Height = 640, Content = powerView };
                pHost.Show();
                pHost.UpdateLayout();
                var awayAcHeader = Assert.IsType<TextBlock>(powerView.FindControl<TextBlock>("AwayAcHeaderText"));
                Assert.True(awayAcHeader.Margin.Left >= 10);
                pHost.Close();

                var settingsVm = new SettingsViewModel(
                    store, runner, overridesParser, planReader, normalizer, monitoring,
                    revertAll, stateExport, seedLoader, seedRecon, inspector, scheduler, dialogs,
                    configStore, sleepControl, () => throw new NotSupportedException(),
                    () => { }, _ => { }, (_, _) => { });
                var clView = new ChangeLogView { DataContext = settingsVm };
                var clHost = new Window { Width = 780, Height = 640, Content = clView };
                clHost.Show();
                clHost.UpdateLayout();
                var clViewport = Assert.IsType<WakeGuard.App.Controls.TableViewport>(clView.FindControl<WakeGuard.App.Controls.TableViewport>("ChangeLogHorizontalScrollViewer"));
                Assert.True(clViewport.Bounds.Width <= clHost.Bounds.Width + 1.5);
                clHost.Close();
            });
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
        }
    }

    private static List<Grid> GetRowGrids(ListBox listBox) =>
        listBox.GetVisualDescendants()
            .OfType<Border>()
            .Where(b => b.Classes.Contains("table-row"))
            .Select(b => b.Child)
            .OfType<Grid>()
            .ToList();

    private static List<double> AssertTableColumnsAligned(string label, Grid tableGrid, ListBox listBox)
    {
        var headerBorder = Assert.IsType<Border>(tableGrid.Children[0]);
        var headerGrid = Assert.IsType<Grid>(headerBorder.Child);
        var rows = GetRowGrids(listBox);
        Assert.NotEmpty(rows);

        var headerX = headerGrid.TranslatePoint(default, tableGrid)?.X ?? 0;
        var headerOffsets = ComputeColumnOffsets(headerGrid, headerX);

        for (var r = 0; r < rows.Count; r++)
        {
            var rowGrid = rows[r];
            Assert.Equal(headerGrid.ColumnDefinitions.Count, rowGrid.ColumnDefinitions.Count);
            var rowX = rowGrid.TranslatePoint(default, tableGrid)?.X ?? 0;
            Assert.True(Math.Abs(headerX - rowX) <= 0.5,
                $"{label} row {r}: rowGrid X={rowX:F2} != headerGrid X={headerX:F2}");

            var rowOffsets = ComputeColumnOffsets(rowGrid, rowX);
            for (var c = 0; c < headerGrid.ColumnDefinitions.Count; c++)
            {
                var hw = headerGrid.ColumnDefinitions[c].ActualWidth;
                var rw = rowGrid.ColumnDefinitions[c].ActualWidth;
                Assert.True(Math.Abs(hw - rw) <= 0.5,
                    $"{label} row {r} col {c}: width {rw:F2} != header width {hw:F2}");
                Assert.True(Math.Abs(headerOffsets[c] - rowOffsets[c]) <= 0.5,
                    $"{label} row {r} col {c}: offset {rowOffsets[c]:F2} != header offset {headerOffsets[c]:F2}");
            }
        }

        return headerOffsets;
    }

    private static List<double> ComputeColumnOffsets(Grid grid, double originX)
    {
        var offsets = new List<double>(grid.ColumnDefinitions.Count);
        var x = originX;
        for (var c = 0; c < grid.ColumnDefinitions.Count; c++)
        {
            offsets.Add(x);
            x += grid.ColumnDefinitions[c].ActualWidth + grid.ColumnSpacing;
        }
        return offsets;
    }

    private static double ContrastRatio(Color c1, Color c2)
    {
        static double RelativeLuminance(Color c)
        {
            static double Channel(byte v)
            {
                var s = v / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        }

        var l1 = RelativeLuminance(c1);
        var l2 = RelativeLuminance(c2);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private sealed class StubEventReader : IEventLogReader
    {
        public Task<IReadOnlyList<NormalizedSystemEvent>> ReadSystemEventsAsync(DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NormalizedSystemEvent>>([]);
    }

    private sealed class StubRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    private sealed class StubDosResolver : IDosDevicePathResolver
    {
        public string? ResolveNtPath(string ntPath) => ntPath;
    }

    private sealed class StubPlanReader : IPowerPlanValueReader
    {
        public uint? ReadAcValue(Guid planGuid, Guid subgroupGuid, Guid settingGuid) => 0;
        public uint? ReadDcValue(Guid planGuid, Guid subgroupGuid, Guid settingGuid) => 0;
    }

    private sealed class StubRegistry : IRegistryValueReader
    {
        public int? ReadLocalMachineDword(string subKeyPath, string valueName) => 0;
    }

    private sealed class StubSchemeReader : IPowerSchemeReader
    {
        public ActivePowerPlanInfo ReadActivePlan() => new(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
    }

    private sealed class StubIdleProvider : IIdleTimeProvider
    {
        public IdleSnapshot GetIdleSnapshot(DateTimeOffset nowUtc, DateTimeOffset? lastWakeUtc) =>
            new(TimeSpan.Zero, TimeSpan.Zero, false, nowUtc, lastWakeUtc);
    }

    private sealed class StubLastWakeProvider : ILastWakeSourceProvider
    {
        public Task<LastWakeInfo> GetLastWakeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new LastWakeInfo(null, "Unknown", string.Empty, "Test"));
    }

    private sealed class StubTelemetry : ISystemTelemetryProvider
    {
        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx, bool pollXInput, bool includeProcesses, bool pollAudioPlayback,
            bool pollFullscreen, bool pollSystemResources, IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan, bool pollGameDetection = false, GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75, bool pollRemoteSession = false) =>
            new(
                SampledUtc: DateTimeOffset.UtcNow,
                CpuUsagePercent: 2.0,
                TotalNetworkKBps: 1.0,
                AdapterNetworkKBps: new Dictionary<string, double>(),
                HasBattery: false,
                IsOnBattery: false,
                BatteryPercent: null,
                RunningProcessNames: new HashSet<string>(),
                RawLastInputIdle: TimeSpan.Zero,
                KeyboardIdle: TimeSpan.Zero,
                MouseIdle: TimeSpan.Zero,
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

    private sealed class StubPower(bool hibernateAvailable) : ISystemPowerController
    {
        public string CurrentExecutionStateSummary => "ES_CONTINUOUS";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;
        public bool IsHibernateAvailable() => hibernateAvailable;
        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason) => new(true, "noop");
        public PowerCommandResult ClearKeepAwakeHold() => new(true, "noop");
        public PowerCommandResult TurnOffDisplays() => new(true, "noop");
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action) => new(true, "noop");
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) => Task.FromResult(new PowerCommandResult(true, "noop"));
        public void Dispose() { }
    }

    [Fact]
    public void V131_DestructiveCountdownPolicy_ActionAlignment_AndAdaptiveHibernateAcLayout780x640()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-v131-ui-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-v131-prof-{Guid.NewGuid():N}.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));
            var dialogs = new DialogService(store);
            using var sleepControl = new SleepControlService(configStore, store, new StubTelemetry(), new StubPower(true), () => false, () => [], () => null);

            // 1. NotificationPolicy: destructive actions ALWAYS require countdown even when optional popup is off and AllowDelay == true
            Assert.False(NotificationPolicy.IsPreSleepCountdownPopupEnabled(store));
            foreach (var nonDestructive in new[] { PowerCompletionAction.Sleep, PowerCompletionAction.Hibernate, PowerCompletionAction.LockPc, PowerCompletionAction.TurnOffDisplays })
            {
                var req = new PowerActionCountdownRequest("Idle", nonDestructive.ToString(), "Quiet", 30, AllowDelay: true, Action: nonDestructive);
                Assert.False(NotificationPolicy.ShouldShowCountdownWindow(store, req));
            }
            foreach (var destructive in new[] { PowerCompletionAction.ShutDown, PowerCompletionAction.Restart, PowerCompletionAction.LogOff })
            {
                var req = new PowerActionCountdownRequest("Idle", destructive.ToString(), "Quiet", 15, AllowDelay: true, Action: destructive);
                Assert.True(NotificationPolicy.ShouldShowCountdownWindow(store, req));
            }

            var runner = new StubRunner();
            var normalizer = new CallerNormalizer(new StubDosResolver());
            var overridesParser = new PowerOverridesParser();
            var planReader = new StubPlanReader();
            using var listener = new PowerBroadcastListener();
            var pollEval = new PollEvaluator(store, new RequestCrossReferencer(normalizer), normalizer);
            using var monitoring = new MonitoringService(
                store, runner, new PowerRequestsParser(), overridesParser, new StubSchemeReader(),
                new StubIdleProvider(), new StubLastWakeProvider(), pollEval, listener);
            var revertAll = new RevertAllService(store, runner);
            var stateExport = new StateExportService(store, configStore);
            var seedLoader = new SeedProfileLoader();
            var seedRecon = new SeedReconciliationService(store, normalizer);
            var inspector = new WindowsPowerSettingsInspector(store, runner, planReader, new StubRegistry());
            var scheduler = new TaskSchedulerService(store, runner);

            fx.RunOnUi(() =>
            {
                var settingsVm = new SettingsViewModel(
                    store, runner, overridesParser, planReader, normalizer, monitoring,
                    revertAll, stateExport, seedLoader, seedRecon, inspector, scheduler, dialogs,
                    configStore, sleepControl, () => throw new NotSupportedException(),
                    () => { }, _ => { }, (_, _) => { });
                var heurVm = new HeuristicViewModel(sleepControl, dialogs, (_, _) => { });

                // 2. HeuristicViewModel.SleepActionChoices includes ShutDown and round-trips cleanly with SettingsViewModel
                Assert.Contains(heurVm.SleepActionChoices, c => c.Value == PowerCompletionAction.ShutDown);
                settingsVm.SharedSleepAction = PowerCompletionAction.ShutDown;
                heurVm.ReloadFromSettings();
                Assert.Equal(PowerCompletionAction.ShutDown, heurVm.SleepAction);
                Assert.Equal(PowerCompletionAction.ShutDown, sleepControl.Settings.Heuristic.SleepAction);

                // 3. HeuristicView Tuning tab: AdaptiveHibernateOnAc sub-toggle, dynamic parent description, and zero clipping at 780x640
                heurVm.AdaptiveHibernate = true;
                heurVm.AdaptiveHibernateOnAc = false;
                Assert.Equal("On battery: learned from your breaks (3h+ away)", heurVm.AdaptiveHibernateDescription);
                heurVm.AdaptiveHibernateOnAc = true;
                Assert.Equal("On battery & AC: learned from your breaks (3h+ away)", heurVm.AdaptiveHibernateDescription);
                Assert.True(sleepControl.Settings.Heuristic.AdaptiveHibernateOnAc);

                var heurView = new HeuristicView { DataContext = heurVm };
                var heurHost = new Window { Width = 780, Height = 640, Content = heurView };
                heurHost.Show();
                heurVm.SelectTuningTabCommand.Execute(null);
                heurHost.UpdateLayout();

                var acRow = Assert.IsType<Controls.SettingRowControl>(heurView.FindControl<Controls.SettingRowControl>("AdaptiveHibernateOnAcRow"));
                Assert.True(acRow.IsVisible);
                var heurScroll = heurView.GetVisualDescendants().OfType<ScrollViewer>().First();
                Assert.True(heurScroll.Extent.Width <= heurScroll.Viewport.Width + 1.5,
                    $"HeuristicView Tuning tab overflows at 780x640: extent={heurScroll.Extent.Width:F1}, viewport={heurScroll.Viewport.Width:F1}");
                heurHost.Close();

                // 4. SettingsView General tab: updated destructive warning copy and zero clipping at 780x640
                var settingsView = new SettingsView { DataContext = settingsVm };
                var settingsHost = new Window { Width = 780, Height = 640, Content = settingsView };
                settingsHost.Show();
                settingsHost.UpdateLayout();
                var textBlocks = settingsView.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty).ToList();
                Assert.Contains(textBlocks, t => t.Contains("Destructive actions (Shut Down, Restart, Log Off) always show a cancelable warning", StringComparison.Ordinal));
                var settingsScroll = settingsView.GetVisualDescendants().OfType<ScrollViewer>().First();
                Assert.True(settingsScroll.Extent.Width <= settingsScroll.Viewport.Width + 1.5,
                    $"SettingsView overflows at 780x640: extent={settingsScroll.Extent.Width:F1}, viewport={settingsScroll.Viewport.Width:F1}");
                settingsHost.Close();
            });
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
        }
    }

    [Fact]
    public void NormalizedLearnedTrust_PlainEnglishActivityScaling_AndSignalTable780x640()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-trust-ui-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-trust-prof-{Guid.NewGuid():N}.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));
            var dialogs = new DialogService(store);
            using var sleepControl = new SleepControlService(configStore, store, new StubTelemetry(), new StubPower(true), () => false, () => [], () => null);

            var originalTheme = fx.App.RequestedThemeVariant;
            try
            {
                fx.RunOnUi(() =>
                {
                    var forbidden = new[] { "E[R]", "WorkP50", "LocalEpisodes", "prior n0=", "p_trust", "ES_CONTINUOUS", "lambda", "SystemSleep", "TTL" };

                    // 1. Healthy Disk I/O displays 100% normalized trust and plain-English max-impact note (no raw decimals)
                    var healthyDisk = new HeuristicSignalRowViewModel
                    {
                        Score = new HeuristicSignalScore(
                            HeuristicBaselineTracker.KeyDiskIo, "Disk I/O", "0.03 MB/s", "floor 0.2 MB/s (edge 2.8 MB/s)",
                            0.0, 0.75, 0.0, SignalReliabilityStatus.Active, false,
                            "0.24 MB/s on average over the last 35s · usually 14.6 MB/s when busy",
                            QuietSampleMinutes: 160, WorkSampleMinutes: 30, WorkAverageText: "14.6 MB/s", EffectiveThresholdText: "4.0 MB/s",
                            LearnedTrust: 1.0, NominalWeight: 0.75, RawReliabilityWeight: 0.75, FeedbackMultiplier: 1.0,
                            ActivityTrustMultiplier: 1.0, ScalingActivities: ActivityFlags.Normal)
                    };
                    Assert.Equal("100%", healthyDisk.WeightText);
                    Assert.Contains("Capped lower than CPU, GPU, or network", healthyDisk.RowToolTipText, StringComparison.Ordinal);
                    Assert.DoesNotContain("0.75", healthyDisk.RowToolTipText, StringComparison.Ordinal);
                    Assert.DoesNotContain("×", healthyDisk.RowToolTipText, StringComparison.Ordinal);
                    Assert.DoesNotContain("scaled for", healthyDisk.ReasonText, StringComparison.OrdinalIgnoreCase);

                    // 2. Disk I/O with lowered feedback displays 93% normalized trust and feedback direction in plain English
                    var loweredDisk = new HeuristicSignalRowViewModel
                    {
                        Score = healthyDisk.Score with { LearnedTrust = 0.93, ReliabilityWeight = 0.70, FeedbackMultiplier = 0.93 }
                    };
                    Assert.Equal("93%", loweredDisk.WeightText);
                    Assert.Contains("sleeps you didn't mind", loweredDisk.RowToolTipText, StringComparison.Ordinal);
                    Assert.Contains("~2 months", loweredDisk.RowToolTipText, StringComparison.Ordinal);
                    Assert.DoesNotContain("0.93", loweredDisk.RowToolTipText, StringComparison.Ordinal);

                    // 3. Live activity scaling keeps Trust stable, adds Notes cue, and explains 30s recovery in tooltip
                    var cases = new (string Key, string Name, double Learned, double ActMult, ActivityFlags Flag, string ExpectedCue, string ExpectedMultStr)[]
                    {
                        (HeuristicBaselineTracker.KeyCpu, "CPU", 1.0, 0.90, ActivityFlags.ListeningAudio, "scaled for audio", "0.90"),
                        (HeuristicBaselineTracker.KeyNetworkDown, "Network Down", 0.97, 0.60, ActivityFlags.WatchingVideo, "scaled for video", "0.60"),
                        (HeuristicBaselineTracker.KeyGpu, "GPU", 1.0, 0.15, ActivityFlags.Gaming, "scaled for gaming", "0.15"),
                        (HeuristicBaselineTracker.KeyNetworkUp, "Network Up", 1.0, 1.05, ActivityFlags.Creating, "boosted for creative work", "1.05")
                    };

                    var heurVm = new HeuristicViewModel(sleepControl, dialogs, (_, _) => { });
                    foreach (var c in cases)
                    {
                        var row = new HeuristicSignalRowViewModel
                        {
                            Score = new HeuristicSignalScore(
                                c.Key, c.Name, "12.0%", "floor 2.0% (edge 6.0%)",
                                0.12, c.Learned * c.ActMult, 0.12, SignalReliabilityStatus.Active, false,
                                "10.0% on average over the last 30s · usually 40.0% when busy",
                                QuietSampleMinutes: 120, WorkSampleMinutes: 25, WorkAverageText: "40.0%", EffectiveThresholdText: "11.0%",
                                LearnedTrust: c.Learned, NominalWeight: 1.0, RawReliabilityWeight: 1.0, FeedbackMultiplier: c.Learned,
                                ActivityTrustMultiplier: c.ActMult, ScalingActivities: c.Flag)
                        };
                        Assert.Equal($"{c.Learned * 100:F0}%", row.WeightText);
                        Assert.EndsWith(c.ExpectedCue, row.ReasonText, StringComparison.Ordinal);
                        Assert.Contains("30s", row.RowToolTipText, StringComparison.Ordinal);
                        Assert.DoesNotContain(c.ExpectedMultStr, row.RowToolTipText, StringComparison.Ordinal);
                        Assert.DoesNotContain("×", row.RowToolTipText, StringComparison.Ordinal);
                        foreach (var bad in forbidden)
                        {
                            Assert.DoesNotContain(bad, row.RowToolTipText, StringComparison.OrdinalIgnoreCase);
                        }
                        heurVm.SignalRows.Add(row);
                    }
                    heurVm.SignalRows.Add(loweredDisk);
                    heurVm.SelectedSubTab = HeuristicSubTab.Activity;

                    var heurView = new HeuristicView { DataContext = heurVm };
                    foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
                    {
                        fx.App.RequestedThemeVariant = variant;
                        var host = new Window { Width = 780, Height = 640, Content = heurView };
                        host.Show();
                        host.UpdateLayout();

                        var signalViewport = Assert.IsType<TableViewport>(heurView.FindControl<TableViewport>("SignalTableViewport"));
                        var signalGrid = Assert.IsType<Grid>(heurView.FindControl<Grid>("SignalTableGrid"));
                        var signalList = Assert.IsType<ListBox>(heurView.FindControl<ListBox>("SignalRowsListBox"));

                        Assert.Equal(ScrollBarVisibility.Disabled, signalViewport.HorizontalScrollBarVisibility);
                        Assert.True(signalViewport.Extent.Width <= signalViewport.Viewport.Width + 0.5,
                            $"SignalTableViewport clips at 780x640 ({variant}): extent={signalViewport.Extent.Width:F1}, viewport={signalViewport.Viewport.Width:F1}");
                        AssertTableColumnsAligned($"HeuristicView@780x640-{variant}", signalGrid, signalList);

                        foreach (var rowGrid in GetRowGrids(signalList))
                        {
                            Assert.True(rowGrid.Bounds.Height <= 38.5, $"Row height exceeded 38px at 780x640: {rowGrid.Bounds.Height:F1}");
                            var notesCell = rowGrid.Children[6];
                            var notesRight = notesCell.TranslatePoint(new Point(notesCell.Bounds.Width, 0), signalViewport)?.X ?? double.MaxValue;
                            Assert.True(notesRight <= signalViewport.Bounds.Width + 0.5,
                                $"Notes column clips horizontally at 780x640 ({variant}): right={notesRight:F1}, viewport={signalViewport.Bounds.Width:F1}");
                            Assert.True(notesCell.Bounds.Width >= 80 - 0.5,
                                $"Notes column squashed below 80px at 780x640 ({variant}): width={notesCell.Bounds.Width:F1}");
                        }

                        host.Content = null;
                        host.Close();
                    }
                });
            }
            finally
            {
                fx.RunOnUi(() => fx.App.RequestedThemeVariant = originalTheme);
            }
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
        }
    }

    [Fact]
    public void GhostWakeTuningTab_DefaultLimit3_AndZeroClippingAt780x640()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-gw-ui-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-gw-prof-{Guid.NewGuid():N}.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));
            var dialogs = new DialogService(store);
            using var sleepControl = new SleepControlService(configStore, store, new StubTelemetry(), new StubPower(true), () => false, () => [], () => null);

            var originalTheme = fx.App.RequestedThemeVariant;
            try
            {
                fx.RunOnUi(() =>
                {
                    var heurVm = new HeuristicViewModel(sleepControl, dialogs, (_, _) => { });
                    Assert.Equal(3, heurVm.RepeatGhostWakeThreshold);
                    heurVm.SelectTuningTabCommand.Execute(null);

                    var heurView = new HeuristicView { DataContext = heurVm };
                    var expander = Assert.IsType<Expander>(heurView.FindControl<Expander>("TechnicalDetailsExpander"));
                    var forbidden = new[] { "E[R]", "WorkP50", "LocalEpisodes", "prior n0=", "p_trust", "ES_CONTINUOUS", "lambda", "SystemSleep", "TTL" };

                    foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
                    {
                        fx.App.RequestedThemeVariant = variant;
                        var host = new Window { Width = 780, Height = 640, Content = heurView };
                        host.Show();
                        host.UpdateLayout();

                        var scroll = heurView.GetVisualDescendants().OfType<ScrollViewer>().First();
                        Assert.True(scroll.Extent.Width <= scroll.Viewport.Width + 1.5,
                            $"HeuristicView Tuning tab overflows at 780x640 ({variant}): extent={scroll.Extent.Width:F1}, viewport={scroll.Viewport.Width:F1}");

                        foreach (var tb in heurView.GetVisualDescendants().OfType<TextBlock>())
                        {
                            if (!tb.IsEffectivelyVisible || string.IsNullOrWhiteSpace(tb.Text)) continue;
                            if (tb.GetVisualAncestors().Contains(expander)) continue;
                            foreach (var bad in forbidden)
                            {
                                Assert.DoesNotContain(bad, tb.Text, StringComparison.OrdinalIgnoreCase);
                            }
                        }

                        host.Content = null;
                        host.Close();
                    }
                });
            }
            finally
            {
                fx.RunOnUi(() => fx.App.RequestedThemeVariant = originalTheme);
            }
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
        }
    }
}
