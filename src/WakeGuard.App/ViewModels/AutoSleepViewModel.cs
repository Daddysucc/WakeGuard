using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WakeGuard.App.Services;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Services;

namespace WakeGuard.App.ViewModels;

public sealed record PowerPlanOption(string GuidString, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed partial class AutoSleepViewModel : ObservableObject
{
    private readonly SleepControlService _sleepControl;
    private readonly IProcessRunner _runner;
    private readonly DialogService _dialogService;
    private readonly Action<string?, bool> _showFeedback;
    private readonly Action? _openGeneralSettings;
    private bool _isLoadingFromService;
    private volatile bool _isUiActive = true;

    public AutoSleepViewModel(
        SleepControlService sleepControl,
        IProcessRunner runner,
        DialogService dialogService,
        Action<string?, bool> showFeedback,
        Action? openGeneralSettings = null)
    {
        _sleepControl = sleepControl;
        _runner = runner;
        _dialogService = dialogService;
        _showFeedback = showFeedback;
        _openGeneralSettings = openGeneralSettings;

        InputFilterChoices =
        [
            new(IdleInputFilter.Off, "Off (Disabled)"),
            new(IdleInputFilter.KeyboardOrMouse, "Keyboard or Mouse"),
            new(IdleInputFilter.KeyboardOnly, "Keyboard only"),
            new(IdleInputFilter.MouseOnly, "Mouse only")
        ];

        SleepActionChoices =
        [
            new(PowerCompletionAction.Sleep, "Put PC to Sleep"),
            new(PowerCompletionAction.Hibernate, "Hibernate PC"),
            new(PowerCompletionAction.TurnOffDisplays, "Turn Off Displays Only"),
            new(PowerCompletionAction.LockPc, "Lock PC"),
            new(PowerCompletionAction.ShutDown, "Shut Down PC")
        ];

        LoadFromSettings(_sleepControl.Settings);

        _sleepControl.StateChanged += (_, live) =>
        {
            if (!_isUiActive) return;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_isUiActive)
                {
                    ApplyLiveState(live);
                }
            });
        };

        if (_sleepControl.LatestState is { } initial)
        {
            ApplyLiveState(initial);
        }
    }

    public void SetUiActive(bool isActive)
    {
        if (_isUiActive == isActive)
        {
            return;
        }

        _isUiActive = isActive;
        if (!isActive)
        {
            return;
        }

        void Hydrate()
        {
            if (!_isUiActive)
            {
                return;
            }
            LoadFromSettings(_sleepControl.Settings);
            if (_sleepControl.LatestState is { } latest)
            {
                ApplyLiveState(latest);
            }
        }

        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Hydrate();
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(Hydrate);
        }
    }

    public IReadOnlyList<EnumChoice<IdleInputFilter>> InputFilterChoices { get; }
    public IReadOnlyList<EnumChoice<PowerCompletionAction>> SleepActionChoices { get; }
    public ObservableCollection<PowerPlanOption> AvailablePowerPlans { get; } = [];

    [ObservableProperty] private SleepControlMode _currentMode;
    [ObservableProperty] private string _modeBannerTitle = "Auto-Sleep Guard Disarmed";
    [ObservableProperty] private string _modeBannerSubtitle = "Select Auto-Sleep Guard above to arm idle display-off, sleep, and media-safe protections.";

    [ObservableProperty] private IdleInputFilter _displayIdleFilter = IdleInputFilter.Off;
    [ObservableProperty] private int _displayIdleMinutes = 5;
    [ObservableProperty] private string _liveDisplayCountdownText = "Display timer off";

    [ObservableProperty] private IdleInputFilter _sleepIdleFilter = IdleInputFilter.KeyboardOrMouse;
    [ObservableProperty] private int _sleepIdleMinutes = 15;
    [ObservableProperty] private PowerCompletionAction _sleepAction = PowerCompletionAction.Sleep;
    [ObservableProperty] private int _preSleepWarningSeconds = 30;
    [ObservableProperty] private string _liveSleepCountdownText = "Armed countdown appears here";

    [ObservableProperty] private bool _pauseDuringAudioPlayback = true;
    [ObservableProperty] private int _audioGraceHoldSeconds = 15;
    [ObservableProperty] private bool _pauseDuringFullscreenApp = true;
    [ObservableProperty] private bool _respectActivePowerRequests = true;

    [ObservableProperty] private int _mouseJitterTolerancePx = 12;
    [ObservableProperty] private bool _respectXInputControllers = true;

    [ObservableProperty] private bool _enableGameDetection = true;
    [ObservableProperty] private bool _enableUnattendedGameFallback = true;
    [ObservableProperty] private int _unattendedGameFallbackMinutes = 60;
    [ObservableProperty] private int _gameAltTabGraceSeconds = 75;
    [ObservableProperty] private bool _respectActiveRdpSession = true;
    [ObservableProperty] private int _rdpIdleFallbackMinutes = 0;
    [ObservableProperty] private int _streamEndedGraceMinutes = 5;
    [ObservableProperty] private int _streamClientIdleMinutes = 60;
    [ObservableProperty] private int _streamIdleFallbackMinutes = 120;

    [ObservableProperty] private string _liveMediaStatusText = "No active audio/fullscreen hold";
    [ObservableProperty] private string _liveInputStatusText = "Keyboard idle: 0s | Mouse idle: 0s";
    [ObservableProperty] private string _liveControllerStatusText = "No XInput controller detected";
    [ObservableProperty] private string _liveGameAndRdpStatusText = "No game or active RDP session detected";
    [ObservableProperty] private string _sharedPolicySummaryText = "Action: Sleep · Warning: 30s · Jitter: 12px · Games: On · Remote: On";

    [ObservableProperty] private bool _autoPowerPlanSwitchEnabled;
    [ObservableProperty] private string _selectedActivePlanGuid = string.Empty;
    [ObservableProperty] private string _selectedIdlePlanGuid = string.Empty;
    [ObservableProperty] private int _powerPlanIdleMinutes = 5;
    [ObservableProperty] private bool _restorePreviousPlanOnDisarm = true;

    [ObservableProperty] private bool _isDetailPanelVisible;
    [ObservableProperty] private string _technicalDetailsText = "Technical details will populate on next sample.";

    public bool IsMonitorOnlySelected => CurrentMode == SleepControlMode.MonitorOnly;
    public bool IsKeepAwakeSelected => CurrentMode == SleepControlMode.KeepAwake;
    public bool IsAutoSleepSelected => CurrentMode == SleepControlMode.AutoSleep;
    public bool IsHeuristicSelected => CurrentMode == SleepControlMode.Heuristic;
    // Settings can be prepared while another mode runs; they only take effect once this mode is selected.
    public bool AreManualRulesEnabled => true;
    public string DetailToggleLabel => IsDetailPanelVisible ? "Hide Details" : "Technical Details";

    public bool IsOtherModeActive => CurrentMode is SleepControlMode.Heuristic or SleepControlMode.KeepAwake;
    public string OtherModeBannerText => CurrentMode switch
    {
        SleepControlMode.Heuristic => "Heuristic Auto-Sleep is running. You can set up Auto-Sleep Guard here; it takes over when you switch to it.",
        SleepControlMode.KeepAwake => "Keep Awake is active. Switching to Auto-Sleep Guard will release the Keep Awake hold.",
        _ => string.Empty
    };
    public string StatusChipText => CurrentMode switch
    {
        SleepControlMode.AutoSleep => "Armed",
        SleepControlMode.Heuristic => "Paused (Heuristic)",
        SleepControlMode.KeepAwake => "Disarmed (Keep Awake)",
        _ => "Disarmed"
    };
    public bool IsStatusOk => CurrentMode == SleepControlMode.AutoSleep;
    public bool IsStatusWarn => CurrentMode is SleepControlMode.Heuristic or SleepControlMode.KeepAwake;

    partial void OnIsDetailPanelVisibleChanged(bool value) => OnPropertyChanged(nameof(DetailToggleLabel));

    partial void OnDisplayIdleFilterChanged(IdleInputFilter value) => Persist();
    partial void OnDisplayIdleMinutesChanged(int value) => Persist();
    partial void OnSleepIdleFilterChanged(IdleInputFilter value) => Persist();
    partial void OnSleepIdleMinutesChanged(int value) => Persist();
    partial void OnSleepActionChanged(PowerCompletionAction value) => Persist();
    partial void OnPreSleepWarningSecondsChanged(int value) => Persist();

    partial void OnPauseDuringAudioPlaybackChanged(bool value) => Persist();
    partial void OnAudioGraceHoldSecondsChanged(int value) => Persist();
    partial void OnPauseDuringFullscreenAppChanged(bool value) => Persist();
    partial void OnRespectActivePowerRequestsChanged(bool value) => Persist();

    partial void OnMouseJitterTolerancePxChanged(int value) => Persist();
    partial void OnRespectXInputControllersChanged(bool value) => Persist();
    partial void OnEnableGameDetectionChanged(bool value) => Persist();
    partial void OnEnableUnattendedGameFallbackChanged(bool value) => Persist();
    partial void OnUnattendedGameFallbackMinutesChanged(int value) => Persist();
    partial void OnGameAltTabGraceSecondsChanged(int value) => Persist();
    partial void OnRespectActiveRdpSessionChanged(bool value) => Persist();
    partial void OnRdpIdleFallbackMinutesChanged(int value) => Persist();
    partial void OnStreamEndedGraceMinutesChanged(int value) => Persist();
    partial void OnStreamClientIdleMinutesChanged(int value) => Persist();
    partial void OnStreamIdleFallbackMinutesChanged(int value) => Persist();

    partial void OnAutoPowerPlanSwitchEnabledChanged(bool value) => Persist();
    partial void OnSelectedActivePlanGuidChanged(string value) => Persist();
    partial void OnSelectedIdlePlanGuidChanged(string value) => Persist();
    partial void OnPowerPlanIdleMinutesChanged(int value) => Persist();
    partial void OnRestorePreviousPlanOnDisarmChanged(bool value) => Persist();

    public void ReloadFromSettings() => LoadFromSettings(_sleepControl.Settings);

    public async Task EnsureLoadedAsync()
    {
        if (AvailablePowerPlans.Count == 0)
        {
            await RefreshPowerPlansAsync();
        }
    }

    [RelayCommand]
    private void SelectMonitorOnly() => _sleepControl.SetMode(SleepControlMode.MonitorOnly, ChangeInitiator.User);

    [RelayCommand]
    private void SelectKeepAwake() => _sleepControl.SetMode(SleepControlMode.KeepAwake, ChangeInitiator.User);

    [RelayCommand]
    private void SelectAutoSleep() => _sleepControl.SetMode(SleepControlMode.AutoSleep, ChangeInitiator.User);

    [RelayCommand]
    private void SelectHeuristic() => _sleepControl.SetMode(SleepControlMode.Heuristic, ChangeInitiator.User);

    [RelayCommand]
    private void SelectMode(string? modeName)
    {
        if (Enum.TryParse<SleepControlMode>(modeName, out var mode))
        {
            _sleepControl.SetMode(mode, ChangeInitiator.User);
        }
    }

    [RelayCommand]
    private void CloseDetails() => IsDetailPanelVisible = false;

    [RelayCommand]
    private void OpenGeneralSettings() => _openGeneralSettings?.Invoke();

    [RelayCommand]
    private void Delay15Min()
    {
        _sleepControl.DelayAutoSleep(15);
        _showFeedback("Delayed Auto-Sleep sleep action by +15 minutes.", false);
    }

    [RelayCommand]
    private void ToggleDetails() => IsDetailPanelVisible = !IsDetailPanelVisible;

    [RelayCommand]
    private async Task CopyTechnicalDetailsAsync()
    {
        if (await _dialogService.CopyToClipboardAsync(TechnicalDetailsText))
        {
            _showFeedback("Copied Auto-Sleep Technical Details to clipboard.", false);
        }
    }

    [RelayCommand]
    private async Task RefreshPowerPlansAsync()
    {
        try
        {
            IReadOnlyList<(Guid PlanGuid, string Name, bool IsActive)> plans = [];
            if (_runner is ProcessRunner)
            {
                plans = Win32PowerSchemeReader.TryEnumeratePowerSchemes();
            }
            if (plans.Count == 0)
            {
                var res = await _runner.RunAsync(CommandBuilder.BuildListPowerPlans());
                if (res.IsSuccess)
                {
                    plans = WindowsPowerSettingsInspector.ParsePowerPlanList(res.StandardOutput);
                }
            }
            if (plans.Count == 0 && _runner is not ProcessRunner)
            {
                plans = Win32PowerSchemeReader.TryEnumeratePowerSchemes();
            }
            if (plans.Count == 0)
            {
                return;
            }

            var wasLoading = _isLoadingFromService;
            _isLoadingFromService = true;
            try
            {
                var prevActive = SelectedActivePlanGuid;
                var prevIdle = SelectedIdlePlanGuid;

                AvailablePowerPlans.Clear();
                foreach (var p in plans)
                {
                    AvailablePowerPlans.Add(new PowerPlanOption(p.PlanGuid.ToString("D"), p.Name));
                }

                if (!string.IsNullOrWhiteSpace(prevActive))
                {
                    SelectedActivePlanGuid = prevActive;
                }
                else
                {
                    var firstMatch = plans.FirstOrDefault(p => p.IsActive);
                    var chosen = firstMatch.PlanGuid != Guid.Empty ? firstMatch.PlanGuid : plans[0].PlanGuid;
                    SelectedActivePlanGuid = chosen.ToString("D");
                }

                if (!string.IsNullOrWhiteSpace(prevIdle))
                {
                    SelectedIdlePlanGuid = prevIdle;
                }
                else
                {
                    var powerSaver = plans.FirstOrDefault(p => p.PlanGuid == PowerBroadcastConstants.SchemePowerSaver);
                    var chosen = powerSaver.PlanGuid != Guid.Empty ? powerSaver.PlanGuid : plans[^1].PlanGuid;
                    SelectedIdlePlanGuid = chosen.ToString("D");
                }
            }
            finally
            {
                _isLoadingFromService = wasLoading;
            }
        }
        catch (Exception ex)
        {
            _showFeedback($"Could not list power plans: {ex.Message}", true);
        }
    }

    [RelayCommand]
    private void OpenPowerOptions() => LaunchUtility("control.exe", "powercfg.cpl");

    [RelayCommand]
    private void OpenDisplaySettings() => LaunchUtility("ms-settings:display", null, useShell: true);

    [RelayCommand]
    private void OpenTaskManager() => LaunchUtility("taskmgr.exe", null);

    private void LaunchUtility(string fileName, string? args, bool useShell = false)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args ?? string.Empty,
                UseShellExecute = useShell || args is null
            });
        }
        catch (Exception ex)
        {
            _showFeedback($"Could not open utility ({fileName}): {ex.Message}", true);
        }
    }

    private void LoadFromSettings(SleepControlSettings s)
    {
        _isLoadingFromService = true;
        try
        {
            var a = s.AutoSleep;
            var p = s.PresenceAndMedia ?? new PresenceAndMediaPolicy();
            CurrentMode = s.Mode;
            DisplayIdleFilter = a.DisplayIdleFilter;
            DisplayIdleMinutes = Math.Clamp(a.DisplayIdleMinutes, 1, 1440);
            SleepIdleFilter = a.SleepIdleFilter;
            SleepIdleMinutes = Math.Clamp(a.SleepIdleMinutes, 1, 1440);
            SleepAction = p.SleepAction;
            PreSleepWarningSeconds = Math.Clamp(p.PreSleepWarningSeconds, 0, 120);

            PauseDuringAudioPlayback = a.PauseDuringAudioPlayback;
            AudioGraceHoldSeconds = Math.Clamp(a.AudioGraceHoldSeconds, 0, 120);
            PauseDuringFullscreenApp = a.PauseDuringFullscreenApp;
            RespectActivePowerRequests = a.RespectActivePowerRequests;

            MouseJitterTolerancePx = Math.Clamp(p.MouseJitterTolerancePx, 0, 50);
            RespectXInputControllers = a.RespectXInputControllers;
            EnableGameDetection = p.EnableGameDetection;
            EnableUnattendedGameFallback = a.EnableUnattendedGameFallback;
            UnattendedGameFallbackMinutes = Math.Clamp(p.UnattendedGameFallbackMinutes, 0, 480);
            GameAltTabGraceSeconds = Math.Clamp(p.GameAltTabGraceSeconds, 0, 300);
            RespectActiveRdpSession = p.RespectActiveRdpSession;
            RdpIdleFallbackMinutes = Math.Clamp(p.RdpIdleFallbackMinutes, 0, 480);
            StreamEndedGraceMinutes = Math.Clamp(p.StreamEndedGraceMinutes, 0, 60);
            StreamClientIdleMinutes = Math.Clamp(p.StreamClientIdleMinutes, 0, 480);
            StreamIdleFallbackMinutes = Math.Clamp(p.StreamIdleFallbackMinutes, 0, 480);
            SharedPolicySummaryText = FormatSharedPolicySummary(p);

            AutoPowerPlanSwitchEnabled = a.AutoPowerPlanSwitchEnabled;
            SelectedActivePlanGuid = a.ActivePowerPlanGuid ?? string.Empty;
            SelectedIdlePlanGuid = a.IdlePowerPlanGuid ?? string.Empty;
            PowerPlanIdleMinutes = Math.Clamp(a.PowerPlanIdleMinutes, 1, 240);
            RestorePreviousPlanOnDisarm = a.RestorePreviousPlanOnDisarm;
        }
        finally
        {
            _isLoadingFromService = false;
        }
    }

    private void Persist()
    {
        if (_isLoadingFromService)
        {
            return;
        }

        _sleepControl.UpdateSettings(s =>
        {
            var a = s.AutoSleep;
            a.DisplayIdleFilter = DisplayIdleFilter;
            a.DisplayIdleMinutes = Math.Clamp(DisplayIdleMinutes, 1, 1440);
            a.SleepIdleFilter = SleepIdleFilter;
            a.SleepIdleMinutes = Math.Clamp(SleepIdleMinutes, 1, 1440);
            a.PauseDuringAudioPlayback = PauseDuringAudioPlayback;
            a.AudioGraceHoldSeconds = Math.Clamp(AudioGraceHoldSeconds, 0, 120);
            a.PauseDuringFullscreenApp = PauseDuringFullscreenApp;
            a.RespectActivePowerRequests = RespectActivePowerRequests;
            a.RespectXInputControllers = RespectXInputControllers;
            a.EnableUnattendedGameFallback = EnableUnattendedGameFallback;
            a.AutoPowerPlanSwitchEnabled = AutoPowerPlanSwitchEnabled;
            a.ActivePowerPlanGuid = SelectedActivePlanGuid ?? string.Empty;
            a.IdlePowerPlanGuid = SelectedIdlePlanGuid ?? string.Empty;
            a.PowerPlanIdleMinutes = Math.Clamp(PowerPlanIdleMinutes, 1, 240);
            a.RestorePreviousPlanOnDisarm = RestorePreviousPlanOnDisarm;
        });
    }

    private static string FormatSharedPolicySummary(PresenceAndMediaPolicy p) =>
        $"Action: {p.SleepAction} · Warning: {p.PreSleepWarningSeconds}s · Jitter: {p.MouseJitterTolerancePx}px · " +
        $"Games: {(p.EnableGameDetection ? "On" : "Off")} · Host RDP: {(p.RespectActiveRdpSession ? "On" : "Off")}";

    private void ApplyLiveState(SleepControlLiveState live)
    {
        if (CurrentMode != live.Mode)
        {
            CurrentMode = live.Mode;
            OnPropertyChanged(nameof(IsMonitorOnlySelected));
            OnPropertyChanged(nameof(IsKeepAwakeSelected));
            OnPropertyChanged(nameof(IsAutoSleepSelected));
            OnPropertyChanged(nameof(IsHeuristicSelected));
            OnPropertyChanged(nameof(AreManualRulesEnabled));
        }

        var shared = live.Settings.PresenceAndMedia ?? new PresenceAndMediaPolicy();
        var summary = FormatSharedPolicySummary(shared);
        if (!string.Equals(SharedPolicySummaryText, summary, StringComparison.Ordinal))
        {
            SharedPolicySummaryText = summary;
        }
        if (SleepAction != shared.SleepAction)
        {
            _isLoadingFromService = true;
            SleepAction = shared.SleepAction;
            _isLoadingFromService = false;
        }

        var t = live.Telemetry;
        LiveInputStatusText =
            $"Keyboard idle: {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(t.KeyboardIdle)} | " +
            $"Mouse idle: {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(t.MouseIdle)} | " +
            $"Last move: {t.LastCursorDeltaPx:F1}px" +
            (t.LastMouseMoveIgnoredAsJitter ? " (ignored as jitter)" : string.Empty);

        LiveControllerStatusText = t.HasConnectedController
            ? $"Connected — idle {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(t.ControllerIdle)}"
            : "No active XInput controller detected";

        var gameRdpParts = new List<string>();
        if (t.GameDetection is { IsGameDetected: true } g)
        {
            gameRdpParts.Add($"Game: {g.ProcessName} ({HeuristicAutoSleepEvaluator.FormatGameDetail(g)})");
        }
        if (t.RemoteSession is { IsRdpSessionActive: true } r)
        {
            gameRdpParts.Add($"RDP: Active{(string.IsNullOrWhiteSpace(r.ClientName) ? string.Empty : $" ({r.ClientName})")}");
        }
        LiveGameAndRdpStatusText = gameRdpParts.Count > 0
            ? string.Join(" | ", gameRdpParts)
            : "No game or active RDP session detected";

        var mediaParts = new List<string>();
        if (t.ActiveAudioPlaybackApps.Count > 0)
            mediaParts.Add($"Audio: {string.Join(", ", t.ActiveAudioPlaybackApps)}");
        if (t.IsFullscreenAppActive)
            mediaParts.Add($"Fullscreen: {t.FullscreenAppName ?? t.UserNotificationStateText}");
        if (t.ActiveExternalRequestCallers.Count > 0)
            mediaParts.Add($"Power Requests: {string.Join(", ", t.ActiveExternalRequestCallers.Take(3))}");

        LiveMediaStatusText = mediaParts.Count > 0
            ? string.Join(" | ", mediaParts)
            : "Idle check clear — no audio playback, fullscreen video, or active power requests";

        if (live.AutoSleepEval is { } eval)
        {
            ModeBannerTitle = "Auto-Sleep Guard Armed";
            ModeBannerSubtitle = eval.SummaryStatusText;
            LiveDisplayCountdownText = eval.DisplayRemaining.HasValue
                ? $"Display off in {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(eval.DisplayRemaining.Value)}"
                : "Display timer off";
            LiveSleepCountdownText = eval.SleepRemaining.HasValue
                ? $"{SleepAction} in {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(eval.SleepRemaining.Value)}"
                : "Sleep timer off";
        }
        else if (live.Mode == SleepControlMode.Heuristic)
        {
            ModeBannerTitle = "Heuristic Auto-Sleep is running";
            ModeBannerSubtitle = "Heuristic Auto-Sleep is currently active on the Heuristic tab — manual Auto-Sleep Guard rules below are disabled to prevent overlap.";
            LiveDisplayCountdownText = "Disarmed while Heuristic is active";
            LiveSleepCountdownText = "Disarmed while Heuristic is active";
        }
        else if (live.Mode == SleepControlMode.KeepAwake)
        {
            ModeBannerTitle = "Keep Awake Active (Separate Tab)";
            ModeBannerSubtitle = live.KeepAwakeEval?.SummaryStatusText ?? "Session Keep Awake is holding sleep.";
            LiveDisplayCountdownText = "Disarmed while Keep Awake is active";
            LiveSleepCountdownText = "Disarmed while Keep Awake is active";
        }
        else
        {
            ModeBannerTitle = "Monitor Only — Auto-Sleep Guard Disarmed";
            ModeBannerSubtitle = "Arm Auto-Sleep Guard above to enforce custom display-off, sleep, and media-safe idle rules.";
            LiveDisplayCountdownText = "Disarmed";
            LiveSleepCountdownText = "Disarmed";
        }

        OnPropertyChanged(nameof(IsOtherModeActive));
        OnPropertyChanged(nameof(OtherModeBannerText));
        OnPropertyChanged(nameof(StatusChipText));
        OnPropertyChanged(nameof(IsStatusOk));
        OnPropertyChanged(nameof(IsStatusWarn));

        TechnicalDetailsText = live.AutoSleepTechnicalDetails;
    }
}
