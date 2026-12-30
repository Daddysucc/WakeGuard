using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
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

namespace WakeGuard.App;

public partial class App : Application
{
    private PowerBroadcastListener? _powerListener;
    private TrayIconService? _trayIcon;
    private MonitoringService? _monitoring;
    private SleepControlService? _sleepControl;
    private UpdateService? _updateService;
    private MainWindowViewModel? _mainViewModel;
    private MainWindow? _mainWindow;
    private SettingsWindow? _settingsWindow;
    private OverrideManagementService? _overrideService;
    private DialogService? _dialogService;
    private readonly List<PowerActionCountdownWindow> _openCountdownWindows = [];
    private readonly List<ToastNotificationWindow> _openToastWindows = [];
    private bool _disposed;
    private bool _exiting;

    public override void Initialize()
    {
        try
        {
            AvaloniaXamlLoader.Load(this);
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("App.Initialize", ex);
            throw;
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        desktop.ShutdownRequested += (_, _) => DisposeServices();

        try
        {
            // Show apps by their own names ("Microsoft Edge", not "msedge")
            WakeGuard.Core.Interop.AppDisplayNameResolver.Enable();
            var db = new WakeGuardDatabase();
            db.Initialize();
            var store = new WakeGuardStore(db);
            var userProfileStore = new UserLearnedProfileStore(
                diagnosticLogger: (msg, ex) =>
                {
                    if (ex is not null)
                        CrashLogger.LogException(msg, ex);
                    else
                        CrashLogger.LogMessage("UserLearnedProfileStore", msg);
                });
            var configStore = new SleepControlConfigStore(store, userProfileStore);

            ApplyThemePreference(configStore.LoadThemePreference());

            var runner = new ProcessRunner();
            var requestsParser = new PowerRequestsParser();
            var overridesParser = new PowerOverridesParser();
            var pathResolver = new Win32DosDevicePathResolver();
            var normalizer = new CallerNormalizer(pathResolver);
            var crossReferencer = new RequestCrossReferencer(normalizer);
            var schemeReader = new Win32PowerSchemeReader();
            var idleProvider = new Win32IdleTimeProvider();
            var lastWakeProvider = new WindowsLastWakeSourceProvider(runner);
            var audioProvider = new WasapiAudioSessionProvider();
            var audioAttribution = new AudioAttributionService(audioProvider);
            var evaluator = new PollEvaluator(store, crossReferencer, normalizer, audioAttribution: audioAttribution);

            var overrideRegistryReader = new WindowsOverrideRegistryReader();
            _overrideService = new OverrideManagementService(store, runner, overridesParser, normalizer, overrideRegistryReader);
            _dialogService = new DialogService(store);
            _updateService = new UpdateService(store, ExitApplication);

            _powerListener = new PowerBroadcastListener();
            _powerListener.QueryEndSession += (_, _) =>
            {
                // Shutdown may still be cancelled (or Restart Manager may only be probing):
                // save learning non-destructively without closing violations or exiting.
                _sleepControl?.SaveLearningNow();
            };
            _powerListener.SessionEnding += (_, _) =>
            {
                // Confirmed WM_ENDSESSION (wParam != 0): Windows can end the process before the posted exit runs
                try { store.CloseAllOpenViolations(DateTimeOffset.UtcNow, ViolationEndReason.AppShutdown); } catch { }
                _sleepControl?.SaveLearningNow();
                Dispatcher.UIThread.Post(ExitApplication);
            };
            _powerListener.Start();

            _monitoring = new MonitoringService(
                store,
                runner,
                requestsParser,
                overridesParser,
                schemeReader,
                idleProvider,
                lastWakeProvider,
                evaluator,
                _powerListener,
                overrideRegistryReader: overrideRegistryReader);

            var gameDetectionProvider = new WindowsGameDetectionProvider();
            var remoteSessionProvider = new WindowsRemoteSessionProvider();
            var telemetryProvider = new WindowsSystemTelemetryProvider(
                audioProvider,
                gameDetectionProvider,
                remoteSessionProvider,
                displayStateProvider: () => _powerListener.CurrentDisplayState,
                lidClosedProvider: () => _powerListener.IsLidClosed);
            var powerController = new WindowsSystemPowerController(runner);
            powerController.InitializeOnUiThread();
            var mitigationController = new WindowsSystemMitigationController(runner, new WindowsNativeHardwareInspector(), overrideRegistryReader);
            var hardwareProfileProvider = new WindowsHardwareProfileProvider(powerController);

            MainWindowViewModel? vmRef = null;
            BlockersViewModel? blockersVmRef = null;
            TimelineViewModel? timelineVmRef = null;
            SettingsViewModel? settingsVmRef = null;

            _sleepControl = new SleepControlService(
                configStore,
                store,
                telemetryProvider,
                powerController,
                () => _monitoring.GetActiveExternalBlockingCallers().Count > 0,
                () => _monitoring.GetActiveExternalRequests(),
                () => _monitoring.GetLatestActivePlan(),
                request =>
                {
                    if (_exiting || _disposed)
                    {
                        return Task.FromResult(CountdownOutcome.Cancelled);
                    }

                    if (!NotificationPolicy.ShouldShowCountdownWindow(store, request))
                    {
                        return Task.FromResult(CountdownOutcome.Confirmed);
                    }

                    var tcs = new TaskCompletionSource<CountdownOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_exiting || _disposed)
                        {
                            tcs.TrySetResult(CountdownOutcome.Cancelled);
                            return;
                        }

                        try
                        {
                            var win = new PowerActionCountdownWindow(request)
                            {
                                Topmost = true,
                                ShowActivated = !request.AllowDelay || NotificationPolicy.IsDestructivePowerAction(request),
                                WindowStartupLocation = WindowStartupLocation.CenterScreen
                            };
                            _openCountdownWindows.Add(win);
                            win.Closed += (_, _) =>
                            {
                                _openCountdownWindows.Remove(win);
                                tcs.TrySetResult(win.Outcome);
                            };
                            win.Show();
                        }
                        catch (Exception ex)
                        {
                            CrashLogger.LogException("CountdownPrompter", ex);
                            tcs.TrySetResult(CountdownOutcome.Cancelled);
                        }
                    });
                    return tcs.Task;
                },
                () => Dispatcher.UIThread.Post(() =>
                {
                    blockersVmRef?.ReloadFromStore();
                    timelineVmRef?.RefreshRecentGhostWakes();
                    settingsVmRef?.ReloadChangeLog();
                }),
                mitigationController: mitigationController,
                lastWakeProvider: () => _monitoring.GetLatestWakeInfo(),
                freshExternalRequestsRefresher: ct => _monitoring.RefreshActiveExternalRequestsNowAsync(ct),
                hardwareProfileProvider: hardwareProfileProvider,
                onMitigationsChanged: () => _ = _monitoring?.TriggerRefreshAsync(forceOverrideRefresh: true));

            _overrideService.EntityLeftAllowed += (_, args) =>
                Dispatcher.UIThread.Post(() =>
                {
                    _monitoring?.InvalidateExternalRequestsCache();
                    _sleepControl?.RemoveAlwaysAllowedKey(args.CanonicalKey, args.CanonicalName);
                });

            _monitoring.SetSelfKeepAwakeProvider(() => _sleepControl.IsHoldingWakeLock);
            _monitoring.SetActiveMitigationsProvider(() => _sleepControl.GetActiveRequestMitigations());
            _monitoring.SetToastWorthinessFilter(key => _sleepControl?.IsWakelockWorthAlerting(key) ?? true);
            _powerListener.SystemSuspending += (_, _) => _sleepControl?.NotifySystemSuspending();
            _powerListener.SystemResumed += async (_, _) =>
            {
                if (_exiting || _disposed)
                {
                    return;
                }

                try
                {
                    _sleepControl?.NotifySystemWakeDetected();
                    var resumedAt = DateTimeOffset.UtcNow;
                    if (_monitoring is not { } monitoring)
                    {
                        return;
                    }

                    var wakeInfo = await monitoring.RefreshLastWakeAsync(resumedAt);
                    if (_exiting || _disposed)
                    {
                        return;
                    }

                    _ = monitoring.TriggerRefreshAsync(forceOverrideRefresh: false);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_exiting || _disposed)
                        {
                            return;
                        }
                        _sleepControl?.NotifySystemResumed(wakeInfo);
                    });
                }
                catch (Exception ex)
                {
                    CrashLogger.LogException("App.SystemResumed", ex);
                }
            };

            var planNameResolver = new PowerPlanNameResolver(runner);
            var timelineService = new DayTimelineService(store, new WindowsEventLogReader(planNameResolver));

            var dashboardVm = new DashboardViewModel(
                _monitoring,
                _overrideService,
                store,
                _dialogService,
                _sleepControl,
                timelineService,
                () => vmRef?.OpenTimelineCommand.Execute(null),
                (msg, err) => vmRef?.ShowFeedback(msg, err));

            KeepAwakeViewModel? keepAwakeVmRef = null;
            AutoSleepViewModel? autoSleepVmRef = null;
            HeuristicViewModel? heuristicVmRef = null;
            PowerSettingsViewModel? powerSettingsVmRef = null;

            var blockersVm = new BlockersViewModel(
                store,
                _overrideService,
                _monitoring,
                _dialogService,
                (msg, err) => vmRef?.ShowFeedback(msg, err),
                () => _sleepControl.GetActiveRequestMitigations(),
                () => _sleepControl.GetAlwaysAllowedCallerKeys(),
                key => _sleepControl.RestoreLockedItemAsync(key),
                () =>
                {
                    settingsVmRef?.ReloadChangeLogAndSettingsFromStore();
                    heuristicVmRef?.RefreshLockedAndLearningLists();
                    heuristicVmRef?.RefreshActiveMitigationsAndWakeups();
                },
                () => _sleepControl.GetActiveTemporaryMitigations(),
                id => _sleepControl.ProbeHeuristicMitigationNowAsync(id),
                id => _sleepControl.AlwaysAllowHeuristicTargetAsync(id),
                id => _sleepControl.UndoHeuristicMitigationAsync(id));
            blockersVmRef = blockersVm;

            var timelineVm = new TimelineViewModel(
                timelineService,
                _dialogService,
                entityId => vmRef?.NavigateToBlockerEntity(entityId),
                (msg, err) => vmRef?.ShowFeedback(msg, err),
                () => _sleepControl.GetRecentGhostWakes());
            timelineVmRef = timelineVm;

            var planValueReader = new Win32PowerPlanValueReader();
            var powerInspector = new WindowsPowerSettingsInspector(store, runner, planValueReader, new WindowsRegistryValueReader());
            var settingService = new PowerSettingService(store, runner);
            var schedulerService = new TaskSchedulerService(store, runner);
            var revertAllService = new RevertAllService(store, runner);
            var stateExportService = new StateExportService(store, configStore);
            var seedLoader = new SeedProfileLoader();
            var seedReconciliation = new SeedReconciliationService(store, normalizer);

            var powerSettingsVm = new PowerSettingsViewModel(
                store,
                powerInspector,
                settingService,
                planValueReader,
                runner,
                _dialogService,
                (msg, err) => vmRef?.ShowFeedback(msg, err));
            powerSettingsVmRef = powerSettingsVm;

            OnboardingDialog CreateOnboarding() => new(new OnboardingViewModel(
                store,
                runner,
                overridesParser,
                normalizer,
                seedLoader,
                seedReconciliation,
                powerInspector,
                schedulerService,
                _dialogService));

            var factoryResetService = new FactoryResetService(store, configStore, _sleepControl.Coordinator, revertAllService);
            var settingsVm = new SettingsViewModel(
                store,
                runner,
                overridesParser,
                planValueReader,
                normalizer,
                _monitoring,
                revertAllService,
                stateExportService,
                seedLoader,
                seedReconciliation,
                powerInspector,
                schedulerService,
                _dialogService,
                configStore,
                _sleepControl,
                CreateOnboarding,
                () =>
                {
                    blockersVm.ReloadFromStore();
                    keepAwakeVmRef?.ReloadFromSettings();
                    autoSleepVmRef?.ReloadFromSettings();
                    heuristicVmRef?.ReloadFromSettings();
                    heuristicVmRef?.RefreshLockedAndLearningLists();
                    _ = powerSettingsVm.RefreshAsync();
                },
                ApplyThemePreference,
                (msg, err) => vmRef?.ShowFeedback(msg, err),
                _updateService,
                factoryResetService);
            settingsVmRef = settingsVm;

            Action openGeneral = () => vmRef?.SelectTabCommand.Execute(AppTab.General);
            Action openPresenceMedia = () => vmRef?.SelectTabCommand.Execute(AppTab.PresenceMedia);
            var keepAwakeVm = new KeepAwakeViewModel(_sleepControl, _dialogService, (msg, err) => vmRef?.ShowFeedback(msg, err), openGeneral);
            var autoSleepVm = new AutoSleepViewModel(_sleepControl, runner, _dialogService, (msg, err) => vmRef?.ShowFeedback(msg, err), openGeneral, openPresenceMedia);
            var heuristicVm = new HeuristicViewModel(
                _sleepControl,
                _dialogService,
                (msg, err) => vmRef?.ShowFeedback(msg, err),
                openGeneral,
                () =>
                {
                    settingsVmRef?.ReloadChangeLogAndSettingsFromStore();
                    blockersVmRef?.ReloadFromStore();
                },
                openPresenceMedia);
            keepAwakeVmRef = keepAwakeVm;
            autoSleepVmRef = autoSleepVm;
            heuristicVmRef = heuristicVm;

            _mainViewModel = new MainWindowViewModel(
                _monitoring,
                store,
                dashboardVm,
                keepAwakeVm,
                autoSleepVm,
                heuristicVm,
                blockersVm,
                timelineVm,
                powerSettingsVm,
                settingsVm,
                _sleepControl,
                _updateService);
            vmRef = _mainViewModel;

            _mainWindow = new MainWindow(_mainViewModel, store, _dialogService);
            _dialogService.PrimaryWindow = _mainWindow;
            _dialogService.PassiveNoticeSink = (msg, isErr) => _mainViewModel?.ShowFeedback(msg, isErr);
            desktop.MainWindow = _mainWindow;

            var settingsStore = store;
            _mainViewModel.SettingsWindowRequested += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (_exiting || _mainViewModel is null) return;
                if (_settingsWindow is null)
                {
                    _settingsWindow = new SettingsWindow(_mainViewModel, settingsStore);
                    if (_dialogService is not null) _dialogService.SettingsWindow = _settingsWindow;
                }

                _settingsWindow.ShowAndActivate();
            });

            _trayIcon = new TrayIconService(this);
            _trayIcon.OpenRequested += (_, _) => Dispatcher.UIThread.Post(() => _mainWindow?.RestoreAndActivate());
            _trayIcon.PauseRequested += (_, duration) => _monitoring.Pause(duration);
            _trayIcon.ResumeMonitoringRequested += (_, _) => _monitoring.Resume();
            _trayIcon.KeepAwakeRequested += (_, mins) => Dispatcher.UIThread.Post(() =>
            {
                if (_sleepControl is null) return;
                if (mins is < 0 or null)
                    _sleepControl.SetMode(SleepControlMode.MonitorOnly, ChangeInitiator.User, "Stopped Keep Awake from system tray");
                else
                    _sleepControl.StartKeepAwake(mins, ChangeInitiator.User);
            });
            _trayIcon.AutoSleepToggleRequested += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (_sleepControl is null) return;
                var next = _sleepControl.Settings.Mode == SleepControlMode.AutoSleep
                    ? SleepControlMode.MonitorOnly
                    : SleepControlMode.AutoSleep;
                _sleepControl.SetMode(next, ChangeInitiator.User, "Toggled Auto-Sleep Guard from system tray");
            });
            _trayIcon.HeuristicToggleRequested += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (_sleepControl is null) return;
                var next = _sleepControl.Settings.Mode == SleepControlMode.Heuristic
                    ? SleepControlMode.MonitorOnly
                    : SleepControlMode.Heuristic;
                _sleepControl.SetMode(next, ChangeInitiator.User, "Toggled Heuristic Auto-Sleep from system tray");
            });
            _trayIcon.TurnOffDisplaysRequested += (_, _) => Dispatcher.UIThread.Post(() =>
                _ = _sleepControl?.ExecuteQuickPowerActionAsync(PowerCompletionAction.TurnOffDisplays, ChangeInitiator.User));
            _trayIcon.ExitRequested += (_, _) => Dispatcher.UIThread.Post(ExitApplication);

            _trayIcon.UpdateSleepControlState(
                _sleepControl.Settings.Mode,
                $"WakeGuard ({_sleepControl.Settings.Mode}) — Starting...");

            _sleepControl.StateChanged += (_, live) => Dispatcher.UIThread.Post(() =>
            {
                var summary = live.Mode switch
                {
                    SleepControlMode.KeepAwake => $"WakeGuard (Keep Awake) — {live.KeepAwakeEval?.SummaryStatusText}",
                    SleepControlMode.AutoSleep => $"WakeGuard (Auto-Sleep) — {live.AutoSleepEval?.SummaryStatusText}",
                    SleepControlMode.Heuristic when live.HeuristicEval is { } h => $"WakeGuard — {HeuristicStatusNarrator.Narrate(h, live.Telemetry).TitleLine}",
                    SleepControlMode.Heuristic => "WakeGuard (Heuristic) — starting",
                    _ => null
                };
                _trayIcon?.UpdateSleepControlState(live.Mode, summary);
            });
            _sleepControl.StartLoop();

            _monitoring.SnapshotUpdated += (_, snap) =>
                Dispatcher.UIThread.Post(() => _trayIcon?.UpdateStatus(snap.StatusColor, snap.StatusLine, snap.IsPaused));
            _monitoring.ToastAlertRequested += (_, alert) => ShowOffenderToast(alert, store);

            Program.ListenForActivation(() => Dispatcher.UIThread.Post(() => _mainWindow?.RestoreAndActivate()));

            var args = desktop.Args ?? [];
            var startInTray = args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));
            if (!startInTray)
            {
                _mainWindow.Show();
            }
            // Hands-free by default: never auto-pop OnboardingDialog on first run; Setup Wizard stays available manually in Settings.
            _ = NotificationPolicy.ShouldAutoShowOnboardingOnStartup();

            _monitoring.Start();
            _updateService.Start();
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("App.OnFrameworkInitializationCompleted", ex);
            var startInTrayOnError = desktop.Args?.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase)) ?? false;
            if (startInTrayOnError)
            {
                ExitApplication(1);
            }
            else
            {
                try
                {
                    var alert = new AlertDialog(
                        "WakeGuard Startup Error",
                        $"WakeGuard failed to initialize:\n\n{ex.Message}\n\nDetails logged to:\n{CrashLogger.LogFilePath}",
                        isError: true)
                    {
                        WindowStartupLocation = WindowStartupLocation.CenterScreen,
                        Topmost = true
                    };
                    alert.Closed += (_, _) => ExitApplication(1);
                    alert.Show();
                }
                catch (Exception alertEx)
                {
                    CrashLogger.LogException("App.StartupAlertDialog", alertEx);
                    ExitApplication(1);
                }
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    public void ApplyThemePreference(AppThemePreference preference)
    {
        RequestedThemeVariant = preference switch
        {
            AppThemePreference.Light => ThemeVariant.Light,
            AppThemePreference.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
    }

    private void ShowOffenderToast(OffenderToastAlert alert, WakeGuardStore store)
    {
        if (_exiting || _disposed || !NotificationPolicy.IsToastNotificationsEnabled(store))
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_exiting || _disposed)
            {
                return;
            }

            var req = alert.Request;
            var headline = alert.IsDisplayViolation && alert.IsSleepViolation
                ? "Display & Sleep Blocked Past Timeout"
                : alert.IsDisplayViolation
                    ? "Display Turn-Off Blocked Past Timeout"
                    : "System Sleep Blocked Past Timeout";

            var callerLine = $"{req.Identity.CallerType.ToPowerCfgToken()}: {req.Identity.CanonicalName}";
            var details = string.IsNullOrWhiteSpace(req.Request.Reason)
                ? $"Request: {req.Request.Category.ToString().ToUpperInvariant()}"
                : $"{req.Request.Category.ToString().ToUpperInvariant()} — {req.Request.Reason}";

            var toast = new ToastNotificationWindow(
                headline,
                callerLine,
                details,
                alert.AudioAttribution?.Summary,
                showOffenderActions: true,
                autoCloseAfter: TimeSpan.FromSeconds(18));

            _openToastWindows.Add(toast);
            toast.Closed += async (_, _) =>
            {
                _openToastWindows.Remove(toast);
                if (_exiting || _disposed)
                {
                    return;
                }
                await HandleToastActionAsync(toast.SelectedAction, alert, store);
            };
            toast.Show();
        });
    }

    private async Task HandleToastActionAsync(ToastAction action, OffenderToastAlert alert, WakeGuardStore store)
    {
        if (_exiting || _disposed || _overrideService is null || _monitoring is null || _dialogService is null || _mainViewModel is null)
        {
            return;
        }

        var req = alert.Request;
        var now = DateTimeOffset.UtcNow;

        try
        {
            switch (action)
            {
                case ToastAction.IgnoreOnce:
                    _monitoring.IgnoreOnce(req.Identity.CanonicalKey);
                    break;

                case ToastAction.Allow:
                {
                    var entity = store.GetEntityByCanonicalKey(req.Identity.CanonicalKey);
                    if (entity is not null)
                    {
                        await _overrideService.AllowAsync(entity.Id, ChangeInitiator.User, now);
                        _mainViewModel.Blockers.ReloadFromStore();
                    }
                    break;
                }

                case ToastAction.Block:
                {
                    var reqFlag = PowerRequestTypeHelper.FilterOverridable(PowerRequestTypeHelper.ToFlag(req.Request.Category));
                    if (reqFlag == PowerRequestTypeFlags.None)
                    {
                        _mainViewModel.ShowFeedback($"Cannot override {req.Request.Category} for {req.Identity.CanonicalName}.", true);
                        return;
                    }

                    var targetName = req.Identity.CallerType == CallerType.Driver
                        ? req.Request.RawCallerName
                        : req.Identity.CanonicalName;

                    var cmd = CommandBuilder.BuildSetOverride(req.Identity.CallerType, targetName, reqFlag);
                    if (!await _dialogService.ConfirmWriteCommandsAsync(
                            $"Block {req.Identity.CanonicalName}",
                            $"Apply Windows power request override for {req.Identity.CallerType.ToPowerCfgToken()} '{targetName}':",
                            [CommandBuilder.FormatForLog(cmd)],
                            isStandardBlockOrUnblock: true))
                    {
                        return;
                    }

                    var res = await _overrideService.AddManualOverrideAsync(
                        req.Identity.CallerType,
                        targetName,
                        reqFlag,
                        userNote: null,
                        ChangeInitiator.User,
                        now);

                    if (!res.Succeeded)
                    {
                        _mainViewModel.ShowFeedback(res.ErrorMessage ?? "Block failed.", true);
                        return;
                    }

                    _mainViewModel.ShowFeedback($"Verified override applied for {req.Identity.CanonicalName}.", false);
                    _mainViewModel.Blockers.ReloadFromStore();
                    await _monitoring.TriggerRefreshAsync(forceOverrideRefresh: true);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _mainViewModel.ShowFeedback($"Toast action failed: {ex.Message}", true);
        }
    }

    private void ExitApplication() => ExitApplication(0);

    private void ExitApplication(int exitCode)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ExitApplication(exitCode));
            return;
        }

        if (_exiting) return;
        _exiting = true;

        // Close open countdown/toast windows BEFORE DisposeServices() so any background tick
        // waiting on a countdown prompt cancels immediately instead of stalling exit.
        CloseTransientWindows();

        try
        {
            _mainWindow?.AllowExplicitExit();
            _settingsWindow?.AllowClose();
        }
        catch
        {
        }

        DisposeServices();

        try
        {
            _settingsWindow?.Close();
        }
        catch
        {
        }

        try
        {
            _mainWindow?.Close();
        }
        catch
        {
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown(exitCode);
        }
    }

    private void CloseTransientWindows()
    {
        foreach (var win in _openCountdownWindows.ToArray())
        {
            try { win.Close(); } catch { }
        }
        _openCountdownWindows.Clear();

        foreach (var toast in _openToastWindows.ToArray())
        {
            try { toast.Close(); } catch { }
        }
        _openToastWindows.Clear();
    }

    private void DisposeServices()
    {
        if (_disposed) return;
        _disposed = true;

        _updateService?.Dispose();
        _sleepControl?.Dispose();
        _monitoring?.Dispose();
        _trayIcon?.Dispose();
        _powerListener?.Dispose();
        _mainViewModel?.Dispose();
        Program.ReleaseInstance();
    }
}
