using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;
using WakeGuard.App.Views;
using WakeGuard.Core.Commands;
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

                var grid = Assert.IsType<Grid>(changeLogView.FindControl<Grid>("ChangeLogTableGrid"));
                Assert.True(grid.Bounds.Width >= 936 - 0.5, $"ChangeLogTableGrid width {grid.Bounds.Width} should be >= 936.");

                settingsVm.IsDetailPanelVisible = true;
                host.UpdateLayout();
                Assert.True(grid.Bounds.Width >= 936 - 0.5, $"ChangeLogTableGrid width with drawer open {grid.Bounds.Width} should remain >= 936.");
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

                Assert.True(TimeSpan.TryParse(keepVm!.TargetTimeText, out var parsedTod));
                var displayedTarget = new DateTimeOffset(keepVm.TargetDate.Date + parsedTod, TimeZoneInfo.Local.GetUtcOffset(keepVm.TargetDate.Date + parsedTod));
                Assert.True(displayedTarget >= DateTimeOffset.Now.AddMinutes(-1), "Past TargetDateTimeLocal must roll forward.");
                kHost.Close();

                // 4. SettingsView Incoming Host & Outgoing Client headers rendered
                var settingsView = new SettingsView { DataContext = settingsVm };
                var sHost = new Window { Width = 1000, Height = 760, Content = settingsView };
                sHost.Show();
                sHost.UpdateLayout();
                var incoming = Assert.IsType<TextBlock>(settingsView.FindControl<TextBlock>("IncomingHostGroupHeader"));
                var outgoing = Assert.IsType<TextBlock>(settingsView.FindControl<TextBlock>("OutgoingClientGroupHeader"));
                Assert.Contains("Incoming Host", incoming.Text);
                Assert.Contains("Outgoing Client", outgoing.Text);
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
}
