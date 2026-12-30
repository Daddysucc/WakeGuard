using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WakeGuard.App.Services;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.ViewModels;

public sealed record EnumChoice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record DurationPresetChoice(int Minutes, string Label)
{
    public override string ToString() => Label;
}

public sealed record NetworkAdapterChoice(string AdapterName, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class KeepAwakeViewModel : ObservableObject
{
    private readonly SleepControlService _sleepControl;
    private readonly DialogService _dialogService;
    private readonly Action<string?, bool> _showFeedback;
    private readonly Action? _openGeneralSettings;
    private bool _isLoadingFromService;
    private volatile bool _isUiActive = true;

    public KeepAwakeViewModel(
        SleepControlService sleepControl,
        DialogService dialogService,
        Action<string?, bool> showFeedback,
        Action? openGeneralSettings = null)
    {
        _sleepControl = sleepControl;
        _dialogService = dialogService;
        _showFeedback = showFeedback;
        _openGeneralSettings = openGeneralSettings;

        CompletionActionChoices =
        [
            new(PowerCompletionAction.MonitorOnly, "Return to Monitor Only"),
            new(PowerCompletionAction.SwitchToAutoSleep, "Switch to Auto-Sleep Guard"),
            new(PowerCompletionAction.SwitchToHeuristic, "Return to Heuristic Auto-Sleep"),
            new(PowerCompletionAction.TurnOffDisplays, "Turn Off Displays"),
            new(PowerCompletionAction.Sleep, "Put PC to Sleep"),
            new(PowerCompletionAction.Hibernate, "Hibernate PC"),
            new(PowerCompletionAction.LockPc, "Lock PC"),
            new(PowerCompletionAction.ShutDown, "Shut Down PC"),
            new(PowerCompletionAction.Restart, "Restart PC"),
            new(PowerCompletionAction.LogOff, "Sign Out (Log Off)")
        ];

        PresetDurationChoices =
        [
            new(0, "Indefinite (no timer)"),
            new(15, "15 minutes"),
            new(30, "30 minutes"),
            new(60, "1 hour"),
            new(120, "2 hours"),
            new(240, "4 hours"),
            new(480, "8 hours")
        ];

        LoadFromSettings(_sleepControl.Settings);
        RefreshNetworkAdapters();
        RefreshProcesses();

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

    public IReadOnlyList<EnumChoice<PowerCompletionAction>> CompletionActionChoices { get; }
    public IReadOnlyList<DurationPresetChoice> PresetDurationChoices { get; }
    public ObservableCollection<NetworkAdapterChoice> NetworkAdapters { get; } = [];
    public ObservableCollection<string> ProcessNames { get; } = [];
    public ObservableCollection<RuleEvaluationDetail> LiveRuleDetails { get; } = [];

    [ObservableProperty] private SleepControlMode _currentMode;
    [ObservableProperty] private string _modeBannerTitle = "Monitor Only — Passive Tracking";
    [ObservableProperty] private string _modeBannerSubtitle = "Temporary session Keep Awake is off. Persistent Windows overrides are managed separately in Blockers & Overrides.";
    [ObservableProperty] private string _holdingBannerText = "Keep Awake is currently off.";
    [ObservableProperty] private bool _showHoldingWarningBanner;

    [ObservableProperty] private bool _blockSleep;
    [ObservableProperty] private bool _blockDisplay;
    [ObservableProperty] private bool _blockInteractiveShutdown;

    [ObservableProperty] private bool _matchAnyRule = true;
    [ObservableProperty] private bool _matchAllRules;

    [ObservableProperty] private bool _timerEnabled;
    [ObservableProperty] private bool _useDurationTimer = true;
    [ObservableProperty] private bool _useDateTimeTimer;
    [ObservableProperty] private int _timerDurationMinutes = 60;
    [ObservableProperty] private DateTime _targetDate = DateTime.Today;
    [ObservableProperty] private string _targetTimeText = DateTime.Now.AddHours(1).ToString("HH:mm");

    [ObservableProperty] private bool _cpuRuleEnabled;
    [ObservableProperty] private int _cpuThresholdPercent = 10;
    [ObservableProperty] private int _cpuSustainMinutes = 5;
    [ObservableProperty] private double _liveCpuPercent;
    [ObservableProperty] private string _liveCpuText = "0.0%";

    [ObservableProperty] private bool _networkRuleEnabled;
    [ObservableProperty] private int _networkThresholdKBps = 100;
    [ObservableProperty] private int _networkSustainMinutes = 5;
    [ObservableProperty] private string _selectedNetworkAdapter = string.Empty;
    [ObservableProperty] private string _liveNetworkText = "0 KB/s";

    [ObservableProperty] private bool _processRuleEnabled;
    [ObservableProperty] private string _targetProcessName = string.Empty;

    [ObservableProperty] private bool _batteryRuleEnabled;
    [ObservableProperty] private int _batteryThresholdPercent = 20;
    [ObservableProperty] private string _liveBatteryText = "Checking power source...";

    [ObservableProperty] private PowerCompletionAction _completionAction = PowerCompletionAction.MonitorOnly;

    [ObservableProperty] private bool _alwaysMonitorOnlyOnStartup = true;
    [ObservableProperty] private bool _autoStartOnLaunch;
    [ObservableProperty] private bool _restoreHeuristicOnLaunch;
    [ObservableProperty] private int _startupDurationMinutes = 60;
    [ObservableProperty] private bool _autoStartOnWake;
    [ObservableProperty] private int _wakeDurationMinutes = 60;

    [ObservableProperty] private bool _isDetailPanelVisible;
    [ObservableProperty] private string _technicalDetailsText = "Technical details will populate on next sample.";
    [ObservableProperty] private string _executionStateBadge = "ES_CONTINUOUS (None)";

    public string HoldStatusPillText => FormatHoldStatusPill(ExecutionStateBadge);

    partial void OnExecutionStateBadgeChanged(string value) =>
        OnPropertyChanged(nameof(HoldStatusPillText));

    public static string FormatHoldStatusPill(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "No hold active";
        }
        var hasDisplay = raw.Contains("ES_DISPLAY_REQUIRED", StringComparison.OrdinalIgnoreCase);
        var hasSystem = raw.Contains("ES_SYSTEM_REQUIRED", StringComparison.OrdinalIgnoreCase)
                        || raw.Contains("ES_AWAYMODE_REQUIRED", StringComparison.OrdinalIgnoreCase);
        if (hasDisplay && hasSystem) return "Holding display & system";
        if (hasDisplay) return "Holding display";
        if (hasSystem) return "Holding system";
        return "No hold active";
    }

    public static string FormatPowerActionLabel(PowerCompletionAction action) => action switch
    {
        PowerCompletionAction.MonitorOnly => "Monitor Only",
        PowerCompletionAction.SwitchToAutoSleep => "Auto-Sleep Guard",
        PowerCompletionAction.SwitchToHeuristic => "Heuristic",
        PowerCompletionAction.TurnOffDisplays => "Turn off displays",
        PowerCompletionAction.Sleep => "Sleep",
        PowerCompletionAction.Hibernate => "Hibernate",
        PowerCompletionAction.LockPc => "Lock PC",
        PowerCompletionAction.ShutDown => "Shut down",
        PowerCompletionAction.Restart => "Restart",
        PowerCompletionAction.LogOff => "Sign out",
        _ => "Power action"
    };

    public static bool TryParseLocalTimeOfDay(string? input, out TimeSpan tod)
    {
        tod = default;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }
        var trimmed = input.Trim();
        string[] exactFormats = ["t", "h:mm tt", "h:mmtt", "hh:mm tt", "hh:mmtt", "H:mm", "HH:mm"];
        if (DateTime.TryParseExact(trimmed, exactFormats, CultureInfo.CurrentCulture, DateTimeStyles.NoCurrentDateDefault, out var exactLocal)
            || DateTime.TryParseExact(trimmed, exactFormats, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out exactLocal))
        {
            tod = exactLocal.TimeOfDay;
            return true;
        }
        if (TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out tod)
            && tod >= TimeSpan.Zero && tod < TimeSpan.FromDays(1))
        {
            return true;
        }
        if (DateTime.TryParse(trimmed, CultureInfo.CurrentCulture, DateTimeStyles.NoCurrentDateDefault, out var localDt))
        {
            tod = localDt.TimeOfDay;
            return true;
        }
        return false;
    }

    public bool IsMonitorOnlySelected => CurrentMode == SleepControlMode.MonitorOnly;
    public bool IsKeepAwakeSelected => CurrentMode == SleepControlMode.KeepAwake;
    public bool IsAutoSleepSelected => CurrentMode == SleepControlMode.AutoSleep;
    public bool IsHeuristicSelected => CurrentMode == SleepControlMode.Heuristic;
    // Settings can be prepared while another mode runs; they only take effect once this mode is selected.
    public bool AreManualRulesEnabled => true;
    public string DetailToggleLabel => IsDetailPanelVisible ? "Hide Details" : "Technical Details";

    public bool IsOtherModeActive => CurrentMode is SleepControlMode.Heuristic or SleepControlMode.AutoSleep;
    public string OtherModeBannerText => CurrentMode switch
    {
        SleepControlMode.Heuristic => "Heuristic Auto-Sleep is running. You can set up Keep Awake here; it takes over when you switch to it.",
        SleepControlMode.AutoSleep => "Auto-Sleep Guard is active. Switching to Keep Awake will automatically disarm it.",
        _ => string.Empty
    };
    public bool ShowSessionStatusBanner => CurrentMode == SleepControlMode.KeepAwake && !ShowHoldingWarningBanner;
    public string ModeStatusPillText => CurrentMode switch
    {
        SleepControlMode.KeepAwake => "Active",
        SleepControlMode.Heuristic => "Paused (Heuristic)",
        SleepControlMode.AutoSleep => "Disarmed (Auto-Sleep)",
        _ => "Off"
    };
    public bool IsHibernateAvailable => _sleepControl.IsHibernateAvailable;
    public string HibernateQuickActionTooltip => IsHibernateAvailable
        ? "Release Keep Awake holds and hibernate the PC after a cancelable countdown."
        : "Hibernate is unavailable on this PC because Windows Hibernate is disabled or unsupported by this hardware.";

    public static DateTimeOffset RollForwardTargetIfPast(DateTimeOffset targetLocal, DateTimeOffset nowLocal)
    {
        var localNow = nowLocal.ToLocalTime();
        var localTarget = targetLocal.ToLocalTime();
        if (localTarget >= localNow)
        {
            return localTarget;
        }

        var todayCandidate = localNow.Date + localTarget.TimeOfDay;
        var todayOffset = TimeZoneInfo.Local.GetUtcOffset(todayCandidate);
        var rolled = new DateTimeOffset(todayCandidate, todayOffset);
        if (rolled <= localNow)
        {
            var tomorrowCandidate = localNow.Date.AddDays(1) + localTarget.TimeOfDay;
            rolled = new DateTimeOffset(tomorrowCandidate, TimeZoneInfo.Local.GetUtcOffset(tomorrowCandidate));
        }

        return rolled;
    }

    public bool IsStatusOk => CurrentMode == SleepControlMode.KeepAwake;
    public bool IsStatusWarn => CurrentMode is SleepControlMode.Heuristic or SleepControlMode.AutoSleep;
    public bool IsPreset15Active => TimerEnabled && UseDurationTimer && TimerDurationMinutes == 15;
    public bool IsPreset30Active => TimerEnabled && UseDurationTimer && TimerDurationMinutes == 30;
    public bool IsPreset60Active => TimerEnabled && UseDurationTimer && TimerDurationMinutes == 60;
    public bool IsPreset120Active => TimerEnabled && UseDurationTimer && TimerDurationMinutes == 120;
    public bool IsPreset240Active => TimerEnabled && UseDurationTimer && TimerDurationMinutes == 240;
    public bool IsPreset480Active => TimerEnabled && UseDurationTimer && TimerDurationMinutes == 480;

    partial void OnIsDetailPanelVisibleChanged(bool value) => OnPropertyChanged(nameof(DetailToggleLabel));

    partial void OnBlockSleepChanged(bool value) => PersistIfReady();
    partial void OnBlockDisplayChanged(bool value) => PersistIfReady();
    partial void OnBlockInteractiveShutdownChanged(bool value) => PersistIfReady();

    partial void OnMatchAnyRuleChanged(bool value)
    {
        if (_isLoadingFromService) return;
        if (value) MatchAllRules = false;
        PersistIfReady();
    }

    partial void OnMatchAllRulesChanged(bool value)
    {
        if (_isLoadingFromService) return;
        if (value) MatchAnyRule = false;
        PersistIfReady();
    }

    partial void OnTimerEnabledChanged(bool value)
    {
        NotifyPresetSelectionChanged();
        PersistIfReady(resetTimer: true);
    }

    partial void OnUseDurationTimerChanged(bool value)
    {
        if (_isLoadingFromService) return;
        if (value) UseDateTimeTimer = false;
        NotifyPresetSelectionChanged();
        PersistIfReady(resetTimer: true);
    }

    partial void OnUseDateTimeTimerChanged(bool value)
    {
        if (_isLoadingFromService) return;
        if (value)
        {
            UseDurationTimer = false;
            if (TryParseLocalTimeOfDay(TargetTimeText, out var tod))
            {
                var candidate = new DateTimeOffset(TargetDate.Date + tod, TimeZoneInfo.Local.GetUtcOffset(TargetDate.Date + tod));
                var rolled = RollForwardTargetIfPast(candidate, DateTimeOffset.Now);
                if (rolled != candidate)
                {
                    _isLoadingFromService = true;
                    try
                    {
                        TargetDate = rolled.Date;
                        TargetTimeText = rolled.ToString("t", CultureInfo.CurrentCulture);
                    }
                    finally
                    {
                        _isLoadingFromService = false;
                    }
                }
            }
        }
        NotifyPresetSelectionChanged();
        PersistIfReady(resetTimer: true);
    }

    partial void OnTimerDurationMinutesChanged(int value)
    {
        NotifyPresetSelectionChanged();
        PersistIfReady(resetTimer: true);
    }
    partial void OnTargetDateChanged(DateTime value) => PersistIfReady(resetTimer: true);
    partial void OnTargetTimeTextChanged(string value)
    {
        if (_isLoadingFromService) return;
        CommitTargetTimeInternal(value);
    }

    partial void OnCpuRuleEnabledChanged(bool value) => PersistIfReady();
    partial void OnCpuThresholdPercentChanged(int value) => PersistIfReady();
    partial void OnCpuSustainMinutesChanged(int value) => PersistIfReady();

    partial void OnNetworkRuleEnabledChanged(bool value) => PersistIfReady();
    partial void OnNetworkThresholdKBpsChanged(int value) => PersistIfReady();
    partial void OnNetworkSustainMinutesChanged(int value) => PersistIfReady();
    partial void OnSelectedNetworkAdapterChanged(string value) => PersistIfReady();

    partial void OnProcessRuleEnabledChanged(bool value) => PersistIfReady();
    partial void OnTargetProcessNameChanged(string value) => PersistIfReady();

    partial void OnBatteryRuleEnabledChanged(bool value) => PersistIfReady();
    partial void OnBatteryThresholdPercentChanged(int value) => PersistIfReady();

    partial void OnCompletionActionChanged(PowerCompletionAction value) => PersistIfReady();

    partial void OnAlwaysMonitorOnlyOnStartupChanged(bool value)
    {
        if (_isLoadingFromService) return;
        if (value)
        {
            AutoStartOnLaunch = false;
            RestoreHeuristicOnLaunch = false;
        }
        PersistIfReady();
    }

    partial void OnAutoStartOnLaunchChanged(bool value)
    {
        if (_isLoadingFromService) return;
        if (value)
        {
            AlwaysMonitorOnlyOnStartup = false;
            RestoreHeuristicOnLaunch = false;
        }
        PersistIfReady();
    }

    partial void OnRestoreHeuristicOnLaunchChanged(bool value)
    {
        if (_isLoadingFromService) return;
        if (value)
        {
            AlwaysMonitorOnlyOnStartup = false;
            AutoStartOnLaunch = false;
        }
        PersistIfReady();
    }

    partial void OnStartupDurationMinutesChanged(int value) => PersistIfReady();
    partial void OnAutoStartOnWakeChanged(bool value) => PersistIfReady();
    partial void OnWakeDurationMinutesChanged(int value) => PersistIfReady();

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
    private void SelectMatchAny() => MatchAnyRule = true;

    [RelayCommand]
    private void SelectMatchAll() => MatchAllRules = true;

    [RelayCommand]
    private void CloseDetails() => IsDetailPanelVisible = false;

    [RelayCommand]
    private void OpenGeneralSettings() => _openGeneralSettings?.Invoke();

    [RelayCommand]
    private void CommitTargetTime(string? text) => CommitTargetTimeInternal(text ?? TargetTimeText);

    [RelayCommand]
    private void CommitTargetProcess(string? text)
    {
        var trimmed = (text ?? TargetProcessName)?.Trim() ?? string.Empty;
        if (!string.Equals(TargetProcessName, trimmed, StringComparison.Ordinal))
        {
            TargetProcessName = trimmed;
            return;
        }
        PersistIfReady();
    }

    private void CommitTargetTimeInternal(string? raw)
    {
        if (!TryParseLocalTimeOfDay(raw, out var tod))
        {
            return;
        }

        var candidate = new DateTimeOffset(TargetDate.Date + tod, TimeZoneInfo.Local.GetUtcOffset(TargetDate.Date + tod));
        var rolled = RollForwardTargetIfPast(candidate, DateTimeOffset.Now);
        _isLoadingFromService = true;
        try
        {
            TargetDate = rolled.Date;
            TargetTimeText = rolled.ToString("t", CultureInfo.CurrentCulture);
        }
        finally
        {
            _isLoadingFromService = false;
        }

        PersistIfReady(resetTimer: true);
    }

    [RelayCommand]
    private void ApplyTimerPreset(string minutesStr)
    {
        if (!int.TryParse(minutesStr, out var mins)) return;
        _isLoadingFromService = true;
        TimerDurationMinutes = Math.Max(1, mins);
        TimerEnabled = true;
        UseDurationTimer = true;
        UseDateTimeTimer = false;
        _isLoadingFromService = false;

        PersistIfReady(resetTimer: true);
        if (CurrentMode != SleepControlMode.KeepAwake)
        {
            _sleepControl.StartKeepAwake(mins, ChangeInitiator.User);
        }
    }

    [RelayCommand]
    private void ExtendTimer15Min()
    {
        _sleepControl.ExtendKeepAwakeTimer(15);
        _showFeedback("Extended Keep Awake timer by +15 minutes.", false);
    }

    public void ReloadFromSettings() => LoadFromSettings(_sleepControl.Settings);

    [RelayCommand]
    private void RefreshNetworkAdapters()
    {
        var wasLoading = _isLoadingFromService;
        _isLoadingFromService = true;
        try
        {
            var current = SelectedNetworkAdapter ?? string.Empty;
            var adapters = _sleepControl.GetNetworkAdapterNames();
            NetworkAdapters.Clear();
            NetworkAdapters.Add(new NetworkAdapterChoice(string.Empty, "All active adapters (combined)"));
            foreach (var a in adapters)
            {
                NetworkAdapters.Add(new NetworkAdapterChoice(a, a));
            }

            if (!string.IsNullOrEmpty(current) && !NetworkAdapters.Any(n => string.Equals(n.AdapterName, current, StringComparison.OrdinalIgnoreCase)))
            {
                NetworkAdapters.Add(new NetworkAdapterChoice(current, current));
            }

            SelectedNetworkAdapter = current;
        }
        finally
        {
            _isLoadingFromService = wasLoading;
        }
    }

    [RelayCommand]
    private void RefreshProcesses()
    {
        var wasLoading = _isLoadingFromService;
        _isLoadingFromService = true;
        try
        {
            var current = TargetProcessName;
            var procs = _sleepControl.GetRunningProcessNames();
            ProcessNames.Clear();
            foreach (var p in procs)
            {
                ProcessNames.Add(p);
            }
            TargetProcessName = current;
        }
        finally
        {
            _isLoadingFromService = wasLoading;
        }
    }

    [RelayCommand]
    private void ToggleDetails() => IsDetailPanelVisible = !IsDetailPanelVisible;

    [RelayCommand]
    private async Task CopyTechnicalDetailsAsync()
    {
        if (await _dialogService.CopyToClipboardAsync(TechnicalDetailsText))
        {
            _showFeedback("Copied Keep Awake Technical Details to clipboard.", false);
        }
    }

    [RelayCommand]
    private async Task ExecuteQuickActionAsync(string actionName)
    {
        if (!Enum.TryParse<PowerCompletionAction>(actionName, out var action))
        {
            return;
        }

        var ok = await _sleepControl.ExecuteQuickPowerActionAsync(action, ChangeInitiator.User);
        if (!ok)
        {
            _showFeedback($"Power action '{FormatPowerActionLabel(action)}' was cancelled or failed.", true);
        }
    }

    private void LoadFromSettings(SleepControlSettings s)
    {
        _isLoadingFromService = true;
        try
        {
            var ka = s.KeepAwake;
            CurrentMode = s.Mode;
            BlockSleep = ka.BlockSleep;
            BlockDisplay = ka.BlockDisplay;
            BlockInteractiveShutdown = ka.BlockInteractiveShutdown;
            MatchAnyRule = ka.MatchMode == KeepAwakeRuleMatchMode.Any;
            MatchAllRules = ka.MatchMode == KeepAwakeRuleMatchMode.All;
            TimerEnabled = ka.TimerEnabled;
            UseDurationTimer = ka.TimerKind == KeepAwakeTimerKind.Duration;
            UseDateTimeTimer = ka.TimerKind == KeepAwakeTimerKind.TargetDateTime;
            TimerDurationMinutes = Math.Max(1, ka.TimerDurationMinutes);
            var rawTarget = ka.TargetDateTimeLocal?.ToLocalTime() ?? DateTimeOffset.Now.AddHours(1);
            var targetLocal = RollForwardTargetIfPast(rawTarget, DateTimeOffset.Now);
            TargetDate = targetLocal.Date;
            TargetTimeText = targetLocal.ToString("t", CultureInfo.CurrentCulture);

            CpuRuleEnabled = ka.CpuRuleEnabled;
            CpuThresholdPercent = ka.CpuThresholdPercent;
            CpuSustainMinutes = ka.CpuSustainMinutes;

            NetworkRuleEnabled = ka.NetworkRuleEnabled;
            NetworkThresholdKBps = ka.NetworkThresholdKBps;
            NetworkSustainMinutes = ka.NetworkSustainMinutes;
            SelectedNetworkAdapter = ka.NetworkAdapterName ?? string.Empty;

            ProcessRuleEnabled = ka.ProcessRuleEnabled;
            TargetProcessName = ka.TargetProcessName ?? string.Empty;

            BatteryRuleEnabled = ka.BatteryRuleEnabled;
            BatteryThresholdPercent = ka.BatteryThresholdPercent;

            CompletionAction = ka.CompletionAction;
            AlwaysMonitorOnlyOnStartup = ka.StartupMode == StartupKeepAwakeMode.AlwaysMonitorOnly;
            AutoStartOnLaunch = ka.StartupMode == StartupKeepAwakeMode.AutoStartKeepAwake;
            RestoreHeuristicOnLaunch = ka.StartupMode == StartupKeepAwakeMode.RestoreHeuristic;
            StartupDurationMinutes = ka.StartupDurationMinutes;
            AutoStartOnWake = ka.AutoStartOnWake;
            WakeDurationMinutes = ka.WakeDurationMinutes;
        }
        finally
        {
            _isLoadingFromService = false;
        }
    }

    private void PersistIfReady(bool resetTimer = false)
    {
        if (_isLoadingFromService)
        {
            return;
        }

        DateTimeOffset? parsedTarget = null;
        if (TryParseLocalTimeOfDay(TargetTimeText, out var tod))
        {
            parsedTarget = new DateTimeOffset(TargetDate.Date + tod, TimeZoneInfo.Local.GetUtcOffset(TargetDate.Date + tod));
        }

        _sleepControl.UpdateSettings(s =>
        {
            var ka = s.KeepAwake;
            ka.BlockSleep = BlockSleep;
            ka.BlockDisplay = BlockDisplay;
            ka.BlockInteractiveShutdown = BlockInteractiveShutdown;
            ka.MatchMode = MatchAllRules ? KeepAwakeRuleMatchMode.All : KeepAwakeRuleMatchMode.Any;
            ka.TimerEnabled = TimerEnabled;
            ka.TimerKind = UseDateTimeTimer ? KeepAwakeTimerKind.TargetDateTime : KeepAwakeTimerKind.Duration;
            ka.TimerDurationMinutes = Math.Clamp(TimerDurationMinutes, 1, 10080);
            if (UseDateTimeTimer && parsedTarget is { } validTarget)
            {
                ka.TargetDateTimeLocal = validTarget;
            }
            ka.CpuRuleEnabled = CpuRuleEnabled;
            ka.CpuThresholdPercent = Math.Clamp(CpuThresholdPercent, 1, 99);
            ka.CpuSustainMinutes = Math.Clamp(CpuSustainMinutes, 1, 240);
            ka.NetworkRuleEnabled = NetworkRuleEnabled;
            ka.NetworkThresholdKBps = Math.Clamp(NetworkThresholdKBps, 1, 1000000);
            ka.NetworkSustainMinutes = Math.Clamp(NetworkSustainMinutes, 1, 240);
            ka.NetworkAdapterName = SelectedNetworkAdapter ?? string.Empty;
            ka.ProcessRuleEnabled = ProcessRuleEnabled;
            ka.TargetProcessName = TargetProcessName?.Trim() ?? string.Empty;
            ka.BatteryRuleEnabled = BatteryRuleEnabled;
            ka.BatteryThresholdPercent = Math.Clamp(BatteryThresholdPercent, 5, 95);
            ka.CompletionAction = CompletionAction;
            ka.AutoStartOnWake = AutoStartOnWake;
            ka.WakeDurationMinutes = Math.Max(0, WakeDurationMinutes);
        }, resetKeepAwakeTimerIfRunning: resetTimer);
    }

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

        ExecutionStateBadge = live.ExecutionStateSummary;
        LiveCpuPercent = live.Telemetry.CpuUsagePercent;
        LiveCpuText = $"{live.Telemetry.CpuUsagePercent:F1}%";

        var netVal = string.IsNullOrWhiteSpace(SelectedNetworkAdapter)
            ? live.Telemetry.TotalNetworkKBps
            : live.Telemetry.AdapterNetworkKBps.TryGetValue(SelectedNetworkAdapter, out var av) ? av : 0.0;
        LiveNetworkText = KeepAwakeRuleEvaluator.FormatThroughput(netVal);

        var liveBatPct = live.Telemetry.BatteryPercent is int pct ? $"{pct}%" : "Unknown";
        LiveBatteryText = !live.Telemetry.HasBattery
            ? "Desktop / No battery detected (rule safe)"
            : live.Telemetry.IsOnBattery
                ? $"On Battery: {liveBatPct}"
                : $"AC Power Connected ({liveBatPct})";

        LiveRuleDetails.Clear();
        if (live.KeepAwakeEval is { } eval)
        {
            foreach (var d in eval.RuleDetails)
            {
                LiveRuleDetails.Add(d);
            }

            ModeBannerTitle = "Keep Awake Active — Session Hold Engaged";
            ModeBannerSubtitle = eval.SummaryStatusText;
            HoldingBannerText = eval.HoldingExplanationText;
            ShowHoldingWarningBanner = MatchAllRules
                && eval.RuleDetails.Any(r => r.IsSatisfied)
                && eval.RuleDetails.Any(r => !r.IsSatisfied);
        }
        else if (live.Mode == SleepControlMode.Heuristic)
        {
            ModeBannerTitle = "Heuristic Auto-Sleep is running";
            ModeBannerSubtitle = live.HeuristicEval?.PlainEnglishSummary ?? "Adaptive Heuristic Auto-Sleep is running.";
            HoldingBannerText = "Heuristic Auto-Sleep is currently active on the Heuristic tab — manual Keep Awake rules below are disabled to prevent overlap.";
            ShowHoldingWarningBanner = false;
        }
        else if (live.Mode == SleepControlMode.AutoSleep)
        {
            ModeBannerTitle = "Auto-Sleep Guard Armed (Separate Tab)";
            ModeBannerSubtitle = live.AutoSleepEval?.SummaryStatusText ?? "Watching input & media playback.";
            HoldingBannerText = "Auto-Sleep Guard is active on the Auto-Sleep tab. Starting Keep Awake automatically disarms Auto-Sleep.";
            ShowHoldingWarningBanner = false;
        }
        else
        {
            ModeBannerTitle = "Monitor Only — Passive Tracking";
            ModeBannerSubtitle = "Temporary session Keep Awake is off. Persistent Windows overrides live in Blockers & Overrides.";
            HoldingBannerText = "Keep Awake is not active. Click Keep Awake above or a timer preset below to start a temporary session.";
            ShowHoldingWarningBanner = false;
        }

        OnPropertyChanged(nameof(IsOtherModeActive));
        OnPropertyChanged(nameof(OtherModeBannerText));
        OnPropertyChanged(nameof(ShowSessionStatusBanner));
        OnPropertyChanged(nameof(ModeStatusPillText));
        OnPropertyChanged(nameof(IsStatusOk));
        OnPropertyChanged(nameof(IsStatusWarn));
        NotifyPresetSelectionChanged();

        TechnicalDetailsText = live.KeepAwakeTechnicalDetails;
    }

    private void NotifyPresetSelectionChanged()
    {
        OnPropertyChanged(nameof(IsPreset15Active));
        OnPropertyChanged(nameof(IsPreset30Active));
        OnPropertyChanged(nameof(IsPreset60Active));
        OnPropertyChanged(nameof(IsPreset120Active));
        OnPropertyChanged(nameof(IsPreset240Active));
        OnPropertyChanged(nameof(IsPreset480Active));
    }
}
