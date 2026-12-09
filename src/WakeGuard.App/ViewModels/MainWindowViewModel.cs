using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WakeGuard.App.Services;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.ViewModels;

public enum AppTab
{
    Dashboard = 0,
    Heuristic = 1,
    KeepAwake = 2,
    AutoSleep = 3,
    Blockers = 4,
    Timeline = 5,
    PowerSettings = 6,
    SettingsLog = 7
}

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private const string SidebarCollapsedKey = "sidebar_collapsed";

    private readonly MonitoringService _monitoring;
    private readonly WakeGuardStore _store;
    private readonly SleepControlService _sleepControl;
    private readonly UpdateService? _updateService;
    private readonly UiRuntimePolicy _uiPolicy = new();

    public MainWindowViewModel(
        MonitoringService monitoring,
        WakeGuardStore store,
        DashboardViewModel dashboard,
        KeepAwakeViewModel keepAwake,
        AutoSleepViewModel autoSleep,
        HeuristicViewModel heuristic,
        BlockersViewModel blockers,
        TimelineViewModel timeline,
        PowerSettingsViewModel powerSettings,
        SettingsViewModel settingsLog,
        SleepControlService sleepControl,
        UpdateService? updateService = null)
    {
        _monitoring = monitoring;
        _store = store;
        Dashboard = dashboard;
        KeepAwake = keepAwake;
        AutoSleep = autoSleep;
        Heuristic = heuristic;
        Blockers = blockers;
        Timeline = timeline;
        PowerSettings = powerSettings;
        SettingsLog = settingsLog;
        _sleepControl = sleepControl;
        _updateService = updateService;

        _isSidebarCollapsed = string.Equals(_store.GetAppSetting(SidebarCollapsedKey), "true", StringComparison.OrdinalIgnoreCase);
        AppVersionText = $"v{Program.VersionString}";

        if (_sleepControl.LatestState is { } initialSleep)
        {
            ApplySleepModeHeader(initialSleep.Mode);
        }

        _monitoring.SnapshotUpdated += OnSnapshotUpdated;
        _sleepControl.StateChanged += OnSleepControlStateChanged;
        if (_updateService is not null)
        {
            _updateService.PropertyChanged += OnUpdateServicePropertyChanged;
        }
    }

    public string AppVersionText { get; }

    public DashboardViewModel Dashboard { get; }
    public KeepAwakeViewModel KeepAwake { get; }
    public AutoSleepViewModel AutoSleep { get; }
    public HeuristicViewModel Heuristic { get; }
    public BlockersViewModel Blockers { get; }
    public TimelineViewModel Timeline { get; }
    public PowerSettingsViewModel PowerSettings { get; }
    public SettingsViewModel SettingsLog { get; }

    [ObservableProperty] private AppTab _selectedTab = AppTab.Dashboard;
    [ObservableProperty] private string? _feedbackMessage;
    [ObservableProperty] private bool _isFeedbackError;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private TrayStatusColor _trayColor = TrayStatusColor.Gray;
    [ObservableProperty] private string _headerStatusText = "Initializing...";
    [ObservableProperty] private string _headerModeText = "Monitor Only";
    [ObservableProperty] private SleepControlMode _currentSleepMode = SleepControlMode.MonitorOnly;
    [ObservableProperty] private bool _isSidebarCollapsed;
    [ObservableProperty] private bool _isUpdateBannerDismissed;

    public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackMessage);

    public bool IsUpdateAvailable =>
        _updateService?.Status == UpdateCheckStatus.UpdateAvailable
        && _updateService.AvailableVersion is not null;

    public bool IsUpdateBannerVisible => IsUpdateAvailable && !IsUpdateBannerDismissed;

    public bool IsUpdateBusy =>
        _updateService?.InstallState is UpdateInstallState.Downloading or UpdateInstallState.Installing;

    public string UpdateSidebarPillText =>
        _updateService?.InstallState switch
        {
            UpdateInstallState.Downloading => $"Updating {(int)Math.Clamp(_updateService.DownloadProgress * 100, 0, 100)}%",
            UpdateInstallState.Installing => "Installing...",
            _ => _updateService?.AvailableVersion is { } ver ? $"Update v{ver.ToString(3)}" : "Update"
        };

    public string UpdateBannerText
    {
        get
        {
            if (_updateService?.AvailableVersion is not { } ver)
            {
                return string.Empty;
            }

            return _updateService.InstallState switch
            {
                UpdateInstallState.Downloading =>
                    $"Downloading WakeGuard v{ver.ToString(3)} ({Math.Clamp(_updateService.DownloadProgress * 100, 0, 100):0}%)...",
                UpdateInstallState.Installing =>
                    $"Installing WakeGuard v{ver.ToString(3)} and restarting...",
                UpdateInstallState.Failed =>
                    $"Automatic update to v{ver.ToString(3)} failed. Click Open Releases to download manually.",
                _ => $"WakeGuard v{ver.ToString(3)} is available."
            };
        }
    }

    public string UpdateButtonText =>
        _updateService?.InstallState switch
        {
            UpdateInstallState.Downloading => $"{Math.Clamp(_updateService.DownloadProgress * 100, 0, 100):0}%",
            UpdateInstallState.Installing => "Installing...",
            UpdateInstallState.Failed => "Open Releases",
            _ => "Update & Restart"
        };

    public string UpdateToolTipText =>
        _updateService?.AvailableVersion is { } ver
            ? _updateService.InstallState == UpdateInstallState.Failed
                ? $"Open GitHub Releases to download WakeGuard v{ver.ToString(3)}."
                : $"WakeGuard v{ver.ToString(3)} is ready. Click to view release notes or install."
            : "Check for WakeGuard updates in Settings.";

    partial void OnIsUpdateBannerDismissedChanged(bool value) =>
        OnPropertyChanged(nameof(IsUpdateBannerVisible));

    public string SidebarToggleTooltip => IsSidebarCollapsed
        ? "Expand navigation sidebar"
        : "Collapse navigation sidebar";

    public bool IsDashboardSelected
    {
        get => SelectedTab == AppTab.Dashboard;
        set { if (value) SelectedTab = AppTab.Dashboard; }
    }

    public bool IsHeuristicSelected
    {
        get => SelectedTab == AppTab.Heuristic;
        set { if (value) SelectedTab = AppTab.Heuristic; }
    }

    public bool IsKeepAwakeSelected
    {
        get => SelectedTab == AppTab.KeepAwake;
        set { if (value) SelectedTab = AppTab.KeepAwake; }
    }

    public bool IsAutoSleepSelected
    {
        get => SelectedTab == AppTab.AutoSleep;
        set { if (value) SelectedTab = AppTab.AutoSleep; }
    }

    public bool IsBlockersSelected
    {
        get => SelectedTab == AppTab.Blockers;
        set { if (value) SelectedTab = AppTab.Blockers; }
    }

    public bool IsTimelineSelected
    {
        get => SelectedTab == AppTab.Timeline;
        set { if (value) SelectedTab = AppTab.Timeline; }
    }

    public bool IsPowerSettingsSelected
    {
        get => SelectedTab == AppTab.PowerSettings;
        set { if (value) SelectedTab = AppTab.PowerSettings; }
    }

    public bool IsSettingsLogSelected
    {
        get => SelectedTab == AppTab.SettingsLog;
        set { if (value) SelectedTab = AppTab.SettingsLog; }
    }

    partial void OnFeedbackMessageChanged(string? value) => OnPropertyChanged(nameof(HasFeedback));

    partial void OnIsSidebarCollapsedChanged(bool value)
    {
        OnPropertyChanged(nameof(SidebarToggleTooltip));
        _store.SetAppSetting(SidebarCollapsedKey, value ? "true" : "false", DateTimeOffset.UtcNow);
    }

    partial void OnSelectedTabChanged(AppTab value)
    {
        OnPropertyChanged(nameof(IsDashboardSelected));
        OnPropertyChanged(nameof(IsHeuristicSelected));
        OnPropertyChanged(nameof(IsKeepAwakeSelected));
        OnPropertyChanged(nameof(IsAutoSleepSelected));
        OnPropertyChanged(nameof(IsBlockersSelected));
        OnPropertyChanged(nameof(IsTimelineSelected));
        OnPropertyChanged(nameof(IsPowerSettingsSelected));
        OnPropertyChanged(nameof(IsSettingsLogSelected));

        _sleepControl.PollMediaPreview = _uiPolicy.ShouldRunUiUpdates && value == AppTab.AutoSleep;
        _sleepControl.PollHeuristicPreview = _uiPolicy.ShouldRunUiUpdates && value == AppTab.Heuristic;

        if (value == AppTab.AutoSleep)
        {
            _ = AutoSleep.EnsureLoadedAsync();
        }
        else if (value == AppTab.Blockers)
        {
            Blockers.ReloadFromStore();
        }
        else if (value == AppTab.Timeline)
        {
            _ = Timeline.EnsureLoadedAsync();
        }
        else if (value == AppTab.PowerSettings)
        {
            _ = PowerSettings.EnsureLoadedAsync();
        }
        else if (value == AppTab.SettingsLog)
        {
            _ = SettingsLog.EnsureLoadedAsync();
        }
    }

    public void SetUiWindowVisibility(bool isVisible, bool isMinimized)
    {
        if (!_uiPolicy.UpdateWindowState(isVisible, isMinimized, out _))
        {
            return;
        }

        var active = _uiPolicy.ShouldRunUiUpdates;
        Dashboard.SetUiActive(active);
        Heuristic.SetUiActive(active);
        AutoSleep.SetUiActive(active);
        KeepAwake.SetUiActive(active);

        _sleepControl.PollMediaPreview = active && SelectedTab == AppTab.AutoSleep;
        _sleepControl.PollHeuristicPreview = active && SelectedTab == AppTab.Heuristic;
    }

    [RelayCommand]
    private void SelectTab(AppTab tab) => SelectedTab = tab;

    [RelayCommand]
    private void OpenSettings() => SelectedTab = SelectedTab == AppTab.SettingsLog ? AppTab.Dashboard : AppTab.SettingsLog;

    [RelayCommand]
    private void OpenTimeline() => SelectedTab = AppTab.Timeline;

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    public void NavigateToBlockerEntity(long entityId)
    {
        Blockers.SearchText = string.Empty;
        Blockers.SelectedStatusFilter = "All";
        Blockers.SelectedDateFilter = "All Time";
        Blockers.IsDetailPanelVisible = true;
        Blockers.ReloadFromStore();
        Blockers.SelectedRow = Blockers.FilteredEntities.FirstOrDefault(r => r.Id == entityId)
                               ?? Blockers.SelectedRow;
        SelectedTab = AppTab.Blockers;
    }

    public void ShowFeedback(string? message, bool isError)
    {
        Dispatcher.UIThread.Post(() =>
        {
            FeedbackMessage = message;
            IsFeedbackError = isError;
        });
    }

    [RelayCommand]
    private void DismissFeedback()
    {
        FeedbackMessage = null;
        IsFeedbackError = false;
    }

    [RelayCommand]
    private void OpenUpdateSettings()
    {
        SettingsLog.IsSettingsSelected = true;
        SelectedTab = AppTab.SettingsLog;
    }

    [RelayCommand]
    private void DismissUpdateBanner() => IsUpdateBannerDismissed = true;

    private bool CanInstallUpdate() => IsUpdateAvailable && !IsUpdateBusy;

    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private async Task InstallUpdateAsync()
    {
        if (_updateService is null) return;
        await _updateService.UpdateAsync();
    }

    private void OnUpdateServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UpdateService.AvailableVersion))
        {
            IsUpdateBannerDismissed = false;
        }

        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(IsUpdateBannerVisible));
        OnPropertyChanged(nameof(IsUpdateBusy));
        OnPropertyChanged(nameof(UpdateSidebarPillText));
        OnPropertyChanged(nameof(UpdateBannerText));
        OnPropertyChanged(nameof(UpdateButtonText));
        OnPropertyChanged(nameof(UpdateToolTipText));
        InstallUpdateCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private async Task RefreshNowAsync()
    {
        await _monitoring.TriggerRefreshAsync(forceOverrideRefresh: true);
        Dashboard.RefreshCycleProjection();
    }

    [RelayCommand]
    private void ResumeMonitoring() => _monitoring.Resume();

    [RelayCommand]
    private void SelectSleepMode(string? modeName)
    {
        if (Enum.TryParse<SleepControlMode>(modeName, out var mode))
        {
            _sleepControl.SetMode(mode, ChangeInitiator.User);
        }
    }

    private void OnSnapshotUpdated(object? sender, LiveMonitorSnapshot snapshot)
    {
        Dispatcher.UIThread.Post(() =>
        {
            IsPaused = snapshot.IsPaused;
            TrayColor = snapshot.StatusColor;
            HeaderStatusText = snapshot.StatusLine;

            if (!string.IsNullOrWhiteSpace(snapshot.PollError))
            {
                FeedbackMessage = snapshot.PollError;
                IsFeedbackError = true;
            }

            if (_uiPolicy.ShouldRunUiUpdates)
            {
                Dashboard.ApplySnapshot(snapshot);
                Blockers.UpdateActiveDrifts(snapshot.Evaluation.DriverHardwareDrifts);
            }
        });
    }

    private void OnSleepControlStateChanged(object? sender, SleepControlLiveState live)
    {
        Dispatcher.UIThread.Post(() => ApplySleepModeHeader(live.Mode));
    }

    private void ApplySleepModeHeader(SleepControlMode mode)
    {
        CurrentSleepMode = mode;
        HeaderModeText = mode switch
        {
            SleepControlMode.Heuristic => "Heuristic",
            SleepControlMode.KeepAwake => "Keep Awake",
            SleepControlMode.AutoSleep => "Auto-Sleep",
            _ => "Monitor Only"
        };
    }

    public void Dispose()
    {
        _monitoring.SnapshotUpdated -= OnSnapshotUpdated;
        _sleepControl.StateChanged -= OnSleepControlStateChanged;
        if (_updateService is not null)
        {
            _updateService.PropertyChanged -= OnUpdateServicePropertyChanged;
        }
        Dashboard.Dispose();
        Timeline.Dispose();
        SettingsLog.Dispose();
    }
}
