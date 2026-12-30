using System.Globalization;
using System.IO;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.VisualTree;
using WakeGuard.App.Controls;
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
public sealed class FinalAuditUiBindingsTests(AvaloniaHeadlessFixture fx)
{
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
                SampledUtc: DateTimeOffset.UtcNow,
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

        public IReadOnlyList<string> GetNetworkAdapterNames() => ["Ethernet"];
        public IReadOnlyList<string> GetRunningProcessNames() => ["setup.exe"];
    }

    private sealed class StubPowerController : ISystemPowerController
    {
        public bool HibernateAvailable { get; set; } = true;
        public string CurrentExecutionStateSummary => "ES_CONTINUOUS (None)";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;
        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason) =>
            new(true, "hold");
        public PowerCommandResult ClearKeepAwakeHold() => new(true, "clear");
        public PowerCommandResult TurnOffDisplays() => new(true, "display-off");
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action) => new(true, action.ToString());
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "plan"));
        public bool IsHibernateAvailable() => HibernateAvailable;
        public void Dispose() { }
    }

    private sealed class StubRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    private static (WakeGuardStore Store, SleepControlConfigStore ConfigStore, SleepControlService SleepControl, StubPowerController Power, Action Cleanup) CreateHarness()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-final-ui-{Guid.NewGuid():N}.db");
        var profPath = Path.Combine(Path.GetTempPath(), $"wg-final-ui-prof-{Guid.NewGuid():N}.json");
        var db = new WakeGuardDatabase(dbPath, disablePooling: true);
        db.Initialize();
        var store = new WakeGuardStore(db);
        var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profPath));
        var power = new StubPowerController();
        var sleepControl = new SleepControlService(
            configStore,
            store,
            new StubTelemetry(),
            power,
            () => false,
            () => [],
            () => new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800));

        void Cleanup()
        {
            sleepControl.Dispose();
            try { File.Delete(dbPath); } catch { }
            try { File.Delete(dbPath + "-wal"); } catch { }
            try { File.Delete(dbPath + "-shm"); } catch { }
            try { File.Delete(profPath); } catch { }
            try { File.Delete(profPath + ".bak"); } catch { }
        }

        return (store, configStore, sleepControl, power, Cleanup);
    }

    [Fact]
    public async Task KeepAwake_TargetProcessAndTargetTime_DoNotPersistMidTyping_AndRollForward12HourLocale()
    {
        var (store, configStore, sleepControl, _, cleanup) = CreateHarness();
        var prevCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var futureTarget = DateTimeOffset.Now.AddHours(3);
            configStore.Save(new SleepControlSettings
            {
                Mode = SleepControlMode.KeepAwake,
                KeepAwake = new KeepAwakeConfig
                {
                    TimerEnabled = true,
                    TimerKind = KeepAwakeTimerKind.Duration,
                    TargetDateTimeLocal = futureTarget,
                    ProcessRuleEnabled = true,
                    TargetProcessName = "setup.exe"
                }
            }, DateTimeOffset.UtcNow);
            await sleepControl.ReloadFromStoreAsync();

            fx.RunOnUi(() =>
            {
                var vm = new KeepAwakeViewModel(sleepControl, new DialogService(store), (_, _) => { });
                var view = new KeepAwakeView { DataContext = vm };
                var host = new Window { Width = 1000, Height = 760, Content = view };
                host.Show();
                host.UpdateLayout();

                // P1-22: typing into TargetProcessAutoCompleteBox must NOT push partial text to VM/settings
                var procBox = Assert.IsType<AutoCompleteBox>(view.FindControl<AutoCompleteBox>("TargetProcessAutoCompleteBox"));
                procBox.Text = "s";
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.Equal("setup.exe", vm.TargetProcessName);
                Assert.Equal("setup.exe", sleepControl.Settings.KeepAwake.TargetProcessName);

                // Committing via command updates VM and persists cleanly
                vm.CommitTargetProcessCommand.Execute("encoder.exe");
                Assert.Equal("encoder.exe", vm.TargetProcessName);
                Assert.Equal("encoder.exe", sleepControl.Settings.KeepAwake.TargetProcessName);

                // P1-22: partial/invalid TargetTimeBox text must NOT persist or clear TargetDateTimeLocal
                vm.UseDateTimeTimer = true;
                var savedBefore = sleepControl.Settings.KeepAwake.TargetDateTimeLocal;
                var timeBox = Assert.IsType<TextBox>(view.FindControl<TextBox>("TargetTimeBox"));
                timeBox.Text = "10:3";
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.Equal(savedBefore, sleepControl.Settings.KeepAwake.TargetDateTimeLocal);

                // Even if VM receives unparseable text directly, TargetDateTimeLocal is preserved
                vm.TargetTimeText = "2";
                Assert.Equal(savedBefore, sleepControl.Settings.KeepAwake.TargetDateTimeLocal);

                // P1-23: 12-hour AM/PM time in the past rolls forward when toggling UseDateTimeTimer
                var pastLocal = DateTimeOffset.Now.AddMinutes(-30);
                vm.UseDurationTimer = true;
                vm.TargetDate = pastLocal.Date;
                vm.TargetTimeText = pastLocal.ToString("t", CultureInfo.CurrentCulture);
                vm.UseDateTimeTimer = true;
                Assert.NotNull(sleepControl.Settings.KeepAwake.TargetDateTimeLocal);
                Assert.True(
                    sleepControl.Settings.KeepAwake.TargetDateTimeLocal!.Value > DateTimeOffset.Now.AddMinutes(-1),
                    $"Expected rolled-forward target > now, got {sleepControl.Settings.KeepAwake.TargetDateTimeLocal:O}");

                // CommitTargetTimeCommand also rolls forward past 12-hour strings
                vm.CommitTargetTimeCommand.Execute(pastLocal.ToString("t", CultureInfo.CurrentCulture));
                Assert.True(sleepControl.Settings.KeepAwake.TargetDateTimeLocal!.Value > DateTimeOffset.Now.AddMinutes(-1));

                host.Close();
            });
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
            cleanup();
        }
    }

    [Fact]
    public void Views_PreserveHardInvariants_AndAvoidClippingWithDrawerOrMinWidth()
    {
        var (store, configStore, sleepControl, _, cleanup) = CreateHarness();
        try
        {
            fx.RunOnUi(() =>
            {
                // Hard invariants on MainWindow & SettingsWindow
                var main = new MainWindow();
                Assert.Equal(Avalonia.Controls.SizeToContent.Manual, main.SizeToContent);
                Assert.Equal(780, main.MinWidth);
                Assert.Equal(640, main.MinHeight);
                main.Close();

                var settingsWin = new SettingsWindow();
                Assert.Equal(Avalonia.Controls.SizeToContent.Manual, settingsWin.SizeToContent);
                Assert.Equal(1000, settingsWin.MinWidth);
                Assert.Equal(620, settingsWin.MinHeight);
                settingsWin.Close();

                // P1-24: DashboardView PlanChipText is bounded and ellipsized
                var dashView = new DashboardView();
                var dHost = new Window { Width = 780, Height = 640, Content = dashView };
                dHost.Show();
                dHost.UpdateLayout();
                var planChipTb = Assert.IsType<TextBlock>(dashView.FindControl<TextBlock>("PlanChipTextBlock"));
                Assert.Equal(1, planChipTb.MaxLines);
                Assert.Equal(TextTrimming.CharacterEllipsis, planChipTb.TextTrimming);
                var planChipBorder = Assert.IsType<Border>(planChipTb.Parent);
                Assert.True(double.IsFinite(planChipBorder.MaxWidth) && planChipBorder.MaxWidth <= 360);
                dHost.Close();

                // P1-24: BlockersView Status column wide enough for longest badge + D/S pills without clipping
                var blockersView = new BlockersView();
                var bHost = new Window { Width = 1000, Height = 760, Content = blockersView };
                bHost.Show();
                bHost.UpdateLayout();
                var bHeaderGrid = blockersView.GetVisualDescendants().OfType<Grid>()
                    .First(g => g.ColumnDefinitions.Count == 7 && g.Children.OfType<TextBlock>().Any(t => t.Text == "Status"));
                Assert.True(bHeaderGrid.ColumnDefinitions[2].Width.Value >= 180,
                    $"Blockers status column width {bHeaderGrid.ColumnDefinitions[2].Width.Value} is too narrow for Temp Overridden + D/S badges.");
                bHost.Close();

                // P1-24: PowerSettingsView header spans full width when TechnicalDetailsDrawer is open at SettingsWindow MinWidth (748px inner)
                var runner = new StubRunner();
                var dialogs = new DialogService(store);
                var inspector = new WindowsPowerSettingsInspector(store, runner, new Win32PowerPlanValueReader(), new WindowsRegistryValueReader());
                var powerVm = new PowerSettingsViewModel(store, inspector, new PowerSettingService(store, runner), new Win32PowerPlanValueReader(), runner, dialogs, (_, _) => { })
                {
                    IsDetailPanelVisible = true,
                    IsLoaded = true
                };
                var pView = new PowerSettingsView { DataContext = powerVm };
                var pHost = new Window { Width = 792, Height = 620, Content = pView };
                pHost.Show();
                pHost.UpdateLayout();
                var pTitle = pView.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Power Settings & Wake Devices");
                var pHeaderStack = Assert.IsType<StackPanel>(pTitle.Parent);
                Assert.True(pHeaderStack.Bounds.Width >= 200, $"PowerSettingsView header stack squeezed to {pHeaderStack.Bounds.Width}px with drawer open.");
                Assert.True(pTitle.Bounds.Width >= 200, $"PowerSettingsView title squeezed to {pTitle.Bounds.Width}px with drawer open.");
                pHost.Close();

                // P1-24: ChangeLogView header spans full width when TechnicalDetailsDrawer is open at SettingsWindow MinWidth (748px inner)
                var overridesParser = new PowerOverridesParser();
                var normalizer = new CallerNormalizer(new Win32DosDevicePathResolver());
                var monitoring = new MonitoringService(
                    store, runner, new PowerRequestsParser(), overridesParser,
                    new Win32PowerSchemeReader(), new Win32IdleTimeProvider(),
                    new WindowsLastWakeSourceProvider(runner),
                    new PollEvaluator(store, new RequestCrossReferencer(normalizer), normalizer),
                    new PowerBroadcastListener());
                var settingsVm = new SettingsViewModel(
                    store, runner, overridesParser, new Win32PowerPlanValueReader(), normalizer, monitoring,
                    new RevertAllService(store, runner), new StateExportService(store, configStore),
                    new SeedProfileLoader(), new SeedReconciliationService(store, normalizer), inspector,
                    new TaskSchedulerService(store, runner), dialogs, configStore, sleepControl,
                    () => throw new NotSupportedException(), () => { }, _ => { }, (_, _) => { })
                {
                    IsDetailPanelVisible = true
                };
                var cView = new ChangeLogView { DataContext = settingsVm };
                var cHost = new Window { Width = 792, Height = 620, Content = cView };
                cHost.Show();
                cHost.UpdateLayout();
                var cTitle = cView.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Change Log");
                var cHeaderStack = Assert.IsType<StackPanel>(cTitle.Parent);
                Assert.True(cHeaderStack.Bounds.Width >= 200, $"ChangeLogView header stack squeezed to {cHeaderStack.Bounds.Width}px with drawer open.");
                Assert.True(cTitle.Bounds.Width >= 90, $"ChangeLogView title squeezed to {cTitle.Bounds.Width}px with drawer open.");
                cHost.Close();
                monitoring.Dispose();
            });
        }
        finally
        {
            cleanup();
        }
    }

    [Fact]
    public async Task PlainEnglishCopy_OutsideTechnicalDetails_OmitsRawJargonFlagsAndEnums()
    {
        var (store, configStore, sleepControl, power, cleanup) = CreateHarness();
        try
        {
            power.HibernateAvailable = false;
            configStore.Save(new SleepControlSettings
            {
                Mode = SleepControlMode.Heuristic,
                PresenceAndMedia = new PresenceAndMediaPolicy
                {
                    SleepAction = PowerCompletionAction.TurnOffDisplays,
                    RespectActiveRdpSession = true
                },
                Heuristic = new HeuristicConfig
                {
                    AdaptiveHibernate = true,
                    AdaptiveHibernateOnAc = true
                }
            }, DateTimeOffset.UtcNow);
            await sleepControl.ReloadFromStoreAsync();

            string? lastFeedback = null;
            fx.RunOnUi(() =>
            {
                var dialogs = new DialogService(store);
                var autoVm = new AutoSleepViewModel(sleepControl, new StubRunner(), dialogs, (_, _) => { });
                var heuristicVm = new HeuristicViewModel(sleepControl, dialogs, (_, _) => { });
                var keepVm = new KeepAwakeViewModel(sleepControl, dialogs, (msg, _) => lastFeedback = msg);

                // Shared policy summary uses plain English instead of raw enum names
                Assert.Contains("Turn off displays", autoVm.SharedPolicySummaryText);
                Assert.DoesNotContain("TurnOffDisplays", autoVm.SharedPolicySummaryText);
                Assert.Contains("Remote Desktop", autoVm.SharedPolicySummaryText);
                Assert.Contains("Turn off displays", heuristicVm.SharedPolicySummaryText);
                Assert.DoesNotContain("TurnOffDisplays", heuristicVm.SharedPolicySummaryText);

                // Hibernate warning omits hiberfil.sys and powercfg CLI flags
                Assert.False(string.IsNullOrWhiteSpace(heuristicVm.HibernateWarningBannerText));
                Assert.DoesNotContain("hiberfil.sys", heuristicVm.HibernateWarningBannerText, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("powercfg", heuristicVm.HibernateWarningBannerText, StringComparison.OrdinalIgnoreCase);

                // Quick action label formatting uses plain English
                Assert.Equal("Turn off displays", KeepAwakeViewModel.FormatPowerActionLabel(PowerCompletionAction.TurnOffDisplays));
                Assert.Equal("Lock PC", KeepAwakeViewModel.FormatPowerActionLabel(PowerCompletionAction.LockPc));
                Assert.Equal("Shut down", KeepAwakeViewModel.FormatPowerActionLabel(PowerCompletionAction.ShutDown));
                Assert.Equal("Sign out", KeepAwakeViewModel.FormatPowerActionLabel(PowerCompletionAction.LogOff));
                _ = lastFeedback;

                // XAML visible labels omit WASAPI / powercfg / RegistryKeyword
                var autoView = new AutoSleepView();
                var aHost = new Window { Width = 1000, Height = 760, Content = autoView };
                aHost.Show();
                aHost.UpdateLayout();
                var autoTexts = string.Join("\n", autoView.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
                Assert.DoesNotContain("WASAPI", autoTexts, StringComparison.OrdinalIgnoreCase);
                aHost.Close();

                var blockersView = new BlockersView();
                var blHost = new Window { Width = 1000, Height = 760, Content = blockersView };
                blHost.Show();
                blHost.UpdateLayout();
                var blockersTexts = string.Join("\n", blockersView.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
                Assert.DoesNotContain("powercfg", blockersTexts, StringComparison.OrdinalIgnoreCase);
                blHost.Close();

                var presenceView = new PresenceMediaView();
                var prHost = new Window { Width = 1000, Height = 760, Content = presenceView };
                prHost.Show();
                prHost.UpdateLayout();
                var presenceTexts = string.Join("\n", presenceView.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
                Assert.DoesNotContain("powercfg", presenceTexts, StringComparison.OrdinalIgnoreCase);
                prHost.Close();

                // PowerSettingsView main NIC row omits raw RegistryKeyword TextBlock
                var runner = new StubRunner();
                var inspector = new WindowsPowerSettingsInspector(store, runner, new Win32PowerPlanValueReader(), new WindowsRegistryValueReader());
                var powerVm = new PowerSettingsViewModel(store, inspector, new PowerSettingService(store, runner), new Win32PowerPlanValueReader(), runner, dialogs, (_, _) => { });
                powerVm.NicProperties.Add(new NicPropertyRowViewModel
                {
                    Property = new NicWakePropertyInfo(
                        AdapterName: "Ethernet",
                        InterfaceDescription: "Intel I225-V",
                        MediaType: "Ethernet",
                        AdapterStatus: "Up",
                        IsEthernet: true,
                        RegistryKeyword: "*WakeOnMagicPacket",
                        PropertyDisplayName: "Wake on Magic Packet",
                        CurrentValue: "1",
                        DisplayValue: "Enabled",
                        IsLocked: true,
                        LockReason: "Locked",
                        SettingKey: "nic.eth.magic",
                        StoredOriginalValue: null,
                        IsManaged: false)
                });
                powerVm.IsLoaded = true;
                var pView = new PowerSettingsView { DataContext = powerVm };
                var pHost = new Window { Width = 1000, Height = 760, Content = pView };
                pHost.Show();
                pHost.UpdateLayout();
                var nicRowTexts = pView.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
                Assert.Contains("Wake on Magic Packet", nicRowTexts);
                Assert.DoesNotContain("*WakeOnMagicPacket", nicRowTexts);
                pHost.Close();
            });
        }
        finally
        {
            cleanup();
        }
    }
}
