using System.ComponentModel;
using System.Globalization;
using System.Collections.ObjectModel;
using System.IO;
using System.Security.Principal;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WakeGuard.App.Services;
using WakeGuard.App.Views;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Seed;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.ViewModels;

public sealed class ChangeLogRowViewModel : ObservableObject
{
    private readonly InlineConfirmCoordinator? _confirm;

    public ChangeLogRowViewModel(InlineConfirmCoordinator? confirm = null)
    {
        _confirm = confirm;
    }

    public required ChangeLogEntry Entry { get; init; }
    public long Id => Entry.Id;
    public string TimestampText => DisplayFormatHelper.FormatLocalTimestamp(Entry.TimestampUtc);
    public string ActionText => FormatActionLabel(Entry.ActionType);
    public string TargetDescription => Entry.TargetDescription;
    public string CommandText => string.IsNullOrWhiteSpace(Entry.CommandExecuted) ? "—" : Entry.CommandExecuted!;
    public string TransitionText => FormatTransition(Entry.PreviousValue, Entry.NewValue);
    public bool Succeeded => Entry.Succeeded;
    public bool IsBlockedByLock => Entry.ActionType == ChangeActionType.BlockedByLock;
    public bool IsRestored { get; init; }
    public string? ReversibleKey =>
        Entry.SettingKey is not null && Entry.SettingKey.StartsWith("rev:", StringComparison.OrdinalIgnoreCase)
            ? Entry.SettingKey["rev:".Length..]
            : null;
    public bool CanUndo => !IsRestored && !string.IsNullOrWhiteSpace(ReversibleKey);
    public string UndoConfirmKey => $"cl-undo:{Id}";
    public bool IsUndoArmed => CanUndo && _confirm?.IsArmed(UndoConfirmKey) == true;
    public string UndoButtonText => IsUndoArmed ? InlineConfirmCoordinator.ConfirmLabel : "Undo";
    public string UndoToolTip => IsUndoArmed
        ? "Click again within 3 seconds to restore"
        : "Restore automatic learning for this item";

    public void RefreshConfirmState()
    {
        OnPropertyChanged(nameof(IsUndoArmed));
        OnPropertyChanged(nameof(UndoButtonText));
        OnPropertyChanged(nameof(UndoToolTip));
    }

    public bool IsStatusOk => Succeeded && !IsBlockedByLock && !IsRestored;
    public bool IsStatusWarn => IsBlockedByLock && !IsRestored;
    public bool IsStatusBad => !Succeeded && !IsBlockedByLock && !IsRestored;
    public string ResultBadgeText => IsRestored
        ? "Restored"
        : IsBlockedByLock
            ? "Locked"
            : Entry.Succeeded
                ? (string.IsNullOrWhiteSpace(Entry.CommandExecuted) ? "Recorded" : "Verified")
                : "Failed";
    public string InitiatorText => FormatInitiator(Entry.Initiator);

    public string ResultToolTip => !Entry.Succeeded && !string.IsNullOrWhiteSpace(Entry.ErrorMessage)
        ? Entry.ErrorMessage!
        : Entry.Succeeded
            ? "Command succeeded and passed verification."
            : "Operation failed.";

    public string TechnicalDetails
    {
        get
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Log Entry ID:   #{Entry.Id}");
            sb.AppendLine($"Timestamp:      {Entry.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz} ({Entry.TimestampUtc:O})");
            sb.AppendLine($"Action:         {Entry.ActionType} ({ActionText})");
            sb.AppendLine($"Initiator:      {Entry.Initiator}");
            sb.AppendLine($"Target:         {Entry.TargetDescription}");
            if (Entry.EntityId is { } eid) sb.AppendLine($"Entity ID:      {eid}");
            if (!string.IsNullOrWhiteSpace(Entry.SettingKey)) sb.AppendLine($"Setting Key:    {Entry.SettingKey}");
            sb.AppendLine($"Previous Value: {Entry.PreviousValue ?? "(none)"}");
            sb.AppendLine($"New Value:      {Entry.NewValue ?? "(none)"}");
            sb.AppendLine($"Command:        {Entry.CommandExecuted ?? "(internal store update)"}");
            if (Entry.ExitCode is { } code) sb.AppendLine($"Exit Code:      {code}");
            sb.AppendLine($"Succeeded:      {Entry.Succeeded}");
            if (!string.IsNullOrWhiteSpace(Entry.ErrorMessage))
            {
                sb.AppendLine($"Error/Details:  {Entry.ErrorMessage}");
            }
            return sb.ToString().TrimEnd();
        }
    }

    public static string FormatTransition(string? prev, string? next)
    {
        var p = HumanizeTransitionValue(prev);
        var n = HumanizeTransitionValue(next);
        return p == n ? n : $"{p} → {n}";
    }

    public static string HumanizeTransitionValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "None";
        }
        var s = value.Trim();
        if (string.Equals(s, "none", StringComparison.OrdinalIgnoreCase)
            || string.Equals(s, "NoOverride", StringComparison.OrdinalIgnoreCase))
        {
            return "None";
        }

        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bNoOverride\b", "None", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bTemporaryRequestOverride\b", "Temporary override", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bSoftStuckRequest\b", "Soft lock ignore", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bSoftGhostWakeAlert\b", "Ghost wake alert", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bTemporaryWakeArmDisable\b", "Temp wake-arm disable", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bTemporaryWakeTimerDisable\b", "Temp wake-timer disable", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bMonitorOnly\b", "Monitor Only", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bKeepAwake\b", "Keep Awake", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bAutoSleep\b", "Auto-Sleep Guard", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bTurnOffDisplays\b", "Turn off displays", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bLockPc\b", "Lock PC", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\bShutDown\b", "Shut down", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\(TTL\s+([^)]+)\)", "($1)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return s;
    }

    public static string FormatActionLabel(ChangeActionType action) =>
        action switch
        {
            ChangeActionType.OverrideAdded => "Override Added",
            ChangeActionType.OverrideUpdated => "Override Updated",
            ChangeActionType.OverrideRemoved => "Override Removed",
            ChangeActionType.PowerSettingChanged => "Power Plan Changed",
            ChangeActionType.PowerSettingReverted => "Power Plan Reverted",
            ChangeActionType.DeviceWakeChanged => "Device Wake",
            ChangeActionType.NicPropertyChanged => "Adapter Wake",
            ChangeActionType.ScheduledTaskCreated => "Startup Added",
            ChangeActionType.ScheduledTaskRemoved => "Startup Removed",
            ChangeActionType.DriftDetected => "Drift Detected",
            ChangeActionType.BlockedByLock => "WoL Locked",
            ChangeActionType.SeedImported => "Seed Imported",
            ChangeActionType.EntityDeleted => "Entity Deleted",
            ChangeActionType.EntityStatusChanged => "Status Changed",
            ChangeActionType.KeepAwakeStarted => "Keep Awake On",
            ChangeActionType.KeepAwakeStopped => "Keep Awake Off",
            ChangeActionType.KeepAwakeCompleted => "Keep Awake Done",
            ChangeActionType.AutoSleepArmed => "Auto-Sleep On",
            ChangeActionType.AutoSleepDisarmed => "Auto-Sleep Off",
            ChangeActionType.PowerActionExecuted => "Power Action",
            ChangeActionType.PowerActionCancelled => "Sleep Cancelled",
            ChangeActionType.HeuristicArmed => "Heuristic On",
            ChangeActionType.HeuristicDisarmed => "Heuristic Off",
            ChangeActionType.HeuristicAdapted => "Habit Updated",
            ChangeActionType.HeuristicGhostWakeDetected => "Ghost Wake",
            ChangeActionType.HeuristicMitigationApplied => "Mitigation Applied",
            ChangeActionType.HeuristicProbeCompleted => "Re-check Done",
            ChangeActionType.HeuristicMitigationExpired => "Mitigation Expired",
            ChangeActionType.HeuristicMitigationReverted => "Mitigation Reverted",
            ChangeActionType.SettingChanged => "Setting Changed",
            _ => action.ToString()
        };

    private static string FormatInitiator(ChangeInitiator initiator) =>
        initiator switch
        {
            ChangeInitiator.User => "User",
            ChangeInitiator.SetupDialog => "Setup Wizard",
            ChangeInitiator.SeedImport => "Seed Import",
            ChangeInitiator.RevertAll => "Revert All",
            ChangeInitiator.DriftMonitor => "Drift Monitor",
            ChangeInitiator.System => "System",
            _ => initiator.ToString()
        };
}

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly WakeGuardStore _store;
    private readonly IProcessRunner _runner;
    private readonly PowerOverridesParser _overridesParser;
    private readonly IPowerPlanValueReader _planValueReader;
    private readonly CallerNormalizer _normalizer;
    private readonly MonitoringService _monitoring;
    private readonly RevertAllService _revertAllService;
    private readonly StateExportService _stateExportService;
    private readonly SeedProfileLoader _seedLoader;
    private readonly SeedReconciliationService _seedReconciliation;
    private readonly IPowerSettingsInspector _inspector;
    private readonly ITaskSchedulerService _scheduler;
    private readonly DialogService _dialogService;
    private readonly Func<OnboardingDialog> _createOnboardingDialog;
    private readonly Action _onStateMutated;
    private readonly Action<AppThemePreference> _onThemeChanged;
    private readonly SleepControlConfigStore _configStore;
    private readonly SleepControlService _sleepControl;
    private readonly Action<string?, bool> _showFeedback;
    private readonly UpdateService? _updateService;
    private readonly FactoryResetService? _factoryResetService;
    private readonly InlineConfirmCoordinator _inlineConfirm = new();

    public InlineConfirmCoordinator InlineConfirm => _inlineConfirm;

    private bool _hasLoadedOnce;
    private bool _isSuppressingSettingSaves;
    private bool _disposed;

    public SettingsViewModel(
        WakeGuardStore store,
        IProcessRunner runner,
        PowerOverridesParser overridesParser,
        IPowerPlanValueReader planValueReader,
        CallerNormalizer normalizer,
        MonitoringService monitoring,
        RevertAllService revertAllService,
        StateExportService stateExportService,
        SeedProfileLoader seedLoader,
        SeedReconciliationService seedReconciliation,
        IPowerSettingsInspector inspector,
        ITaskSchedulerService scheduler,
        DialogService dialogService,
        SleepControlConfigStore configStore,
        SleepControlService sleepControl,
        Func<OnboardingDialog> createOnboardingDialog,
        Action onStateMutated,
        Action<AppThemePreference> onThemeChanged,
        Action<string?, bool> showFeedback,
        UpdateService? updateService = null,
        FactoryResetService? factoryResetService = null)
    {
        _store = store;
        _runner = runner;
        _overridesParser = overridesParser;
        _planValueReader = planValueReader;
        _normalizer = normalizer;
        _monitoring = monitoring;
        _revertAllService = revertAllService;
        _stateExportService = stateExportService;
        _seedLoader = seedLoader;
        _seedReconciliation = seedReconciliation;
        _inspector = inspector;
        _scheduler = scheduler;
        _dialogService = dialogService;
        _configStore = configStore;
        _sleepControl = sleepControl;
        _createOnboardingDialog = createOnboardingDialog;
        _onStateMutated = onStateMutated;
        _onThemeChanged = onThemeChanged;
        _showFeedback = showFeedback;
        _updateService = updateService;
        _factoryResetService = factoryResetService ?? new FactoryResetService(store, configStore, sleepControl.Coordinator, revertAllService);

        _inlineConfirm.ArmedKeyChanged += (_, _) =>
        {
            foreach (var r in ChangeLogEntries) r.RefreshConfirmState();
        };

        if (_updateService is not null)
        {
            _updateService.PropertyChanged += OnUpdateServicePropertyChanged;
        }

        CurrentExecutablePath = Environment.ProcessPath ?? string.Empty;
        IsDebugExecutable = TaskSchedulerService.IsDebugBuildPath(CurrentExecutablePath);

        ThemeChoices =
        [
            new(AppThemePreference.System, "System (Follow Windows)"),
            new(AppThemePreference.Light, "Light"),
            new(AppThemePreference.Dark, "Dark")
        ];
        SelectedTheme = _configStore.LoadThemePreference();

        ArchetypeChoices =
        [
            new(MachineArchetype.Auto, "Auto (Use Detected)"),
            new(MachineArchetype.DesktopGamingWorkstation, "Desktop / Gaming Workstation"),
            new(MachineArchetype.ModernStandbyLaptop, "Modern Standby Laptop"),
            new(MachineArchetype.HtpcHomeServer, "HTPC / Home Server")
        ];

        StartupBehaviorChoices =
        [
            new(StartupBehavior.ResumeLastMode, "Resume last active mode (Recommended)"),
            new(StartupBehavior.StartHeuristic, "Start in Heuristic Auto-Sleep"),
            new(StartupBehavior.StartKeepAwakePreset, "Start in Keep Awake (for preset duration)"),
            new(StartupBehavior.StartMonitorOnly, "Start in Monitor Only")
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

        SleepActionChoices =
        [
            new(PowerCompletionAction.Sleep, "Put PC to Sleep"),
            new(PowerCompletionAction.Hibernate, "Hibernate PC"),
            new(PowerCompletionAction.TurnOffDisplays, "Turn Off Displays Only"),
            new(PowerCompletionAction.LockPc, "Lock PC"),
            new(PowerCompletionAction.ShutDown, "Shut Down PC")
        ];

        _isSuppressingSettingSaves = true;
        try
        {
            _selectedArchetypeOverride = _sleepControl.Settings.ArchetypeOverride;
            HydrateSharedPolicyFromSettings(_sleepControl.Settings);
        }
        finally
        {
            _isSuppressingSettingSaves = false;
        }
    }

    public IReadOnlyList<EnumChoice<AppThemePreference>> ThemeChoices { get; }
    public IReadOnlyList<EnumChoice<MachineArchetype>> ArchetypeChoices { get; }
    public IReadOnlyList<EnumChoice<StartupBehavior>> StartupBehaviorChoices { get; }
    public IReadOnlyList<DurationPresetChoice> PresetDurationChoices { get; }
    public IReadOnlyList<EnumChoice<PowerCompletionAction>> SleepActionChoices { get; }
    public ObservableCollection<ChangeLogRowViewModel> ChangeLogEntries { get; } = [];

    [ObservableProperty] private ChangeLogRowViewModel? _selectedChangeLogEntry;
    [ObservableProperty] private bool _isChangeLogSelected = true;
    [ObservableProperty] private bool _isDetailPanelVisible;
    [ObservableProperty] private string _selectedTechnicalDetails =
        "Select any Change Log entry to inspect its full before/after values, executed command, exit code, and verification result.";

    // App Settings (persisted in app_settings)
    [ObservableProperty] private string _pollIntervalSecondsText = "30";
    [ObservableProperty] private string _graceBufferSecondsText = "60";
    [ObservableProperty] private string _snapshotRetentionDaysText = "14";
    [ObservableProperty] private bool _minimizeToTray = true;
    [ObservableProperty] private bool _toastNotificationsEnabled;
    [ObservableProperty] private bool _preSleepCountdownPopupEnabled;
    [ObservableProperty] private bool _skipBlockUnblockConfirmation;
    [ObservableProperty] private AppThemePreference _selectedTheme = AppThemePreference.System;
    [ObservableProperty] private MachineArchetype _selectedArchetypeOverride = MachineArchetype.Auto;
    [ObservableProperty] private string _gameAllowlistText = string.Empty;

    // Unified Launch Startup Behavior (AP-5)
    [ObservableProperty] private StartupBehavior _selectedStartupBehavior = StartupBehavior.ResumeLastMode;
    [ObservableProperty] private int _keepAwakeStartupDurationMinutes = 60;
    public bool IsKeepAwakeStartupPresetSelected => SelectedStartupBehavior == StartupBehavior.StartKeepAwakePreset;

    // Shared Presence, Games & Remote Streaming Policy (AP-5)
    [ObservableProperty] private PowerCompletionAction _sharedSleepAction = PowerCompletionAction.Sleep;
    [ObservableProperty] private int _preSleepWarningSeconds = 30;
    [ObservableProperty] private int _mouseJitterTolerancePx = 12;
    [ObservableProperty] private bool _enableGameDetection = true;
    [ObservableProperty] private int _unattendedGameFallbackMinutes = 60;
    [ObservableProperty] private int _gameAltTabGraceSeconds = 75;
    [ObservableProperty] private bool _respectActiveRdpSession = true;
    [ObservableProperty] private int _rdpIdleFallbackMinutes;
    [ObservableProperty] private int _streamIdleFallbackMinutes = 120;
    [ObservableProperty] private int _streamEndedGraceMinutes = 5;
    [ObservableProperty] private int _streamClientIdleMinutes = 60;
    public bool IsHibernateUnavailableWarningVisible =>
        SharedSleepAction == PowerCompletionAction.Hibernate && !_sleepControl.IsHibernateAvailable;

    public string DetectedArchetypeDescription
    {
        get
        {
            var detectedLabel = MachineArchetypeDetector.FormatLabel(_sleepControl.DetectedArchetype == MachineArchetype.Auto
                ? _sleepControl.EffectiveArchetype
                : _sleepControl.DetectedArchetype);
            var standbyLabel = _sleepControl.IsModernStandbyS0ix ? "Modern Standby S0ix" : "Classic S3";
            return $"Detected automatically at startup: {detectedLabel} ({standbyLabel}). Override only if you prefer a different starting preset.";
        }
    }
    [ObservableProperty] private string _gameIgnoreListText = string.Empty;

    // Task Scheduler state
    [ObservableProperty] private bool _isStartWithWindowsEnabled;
    [ObservableProperty] private string _scheduledTaskStatusText = "Checking Task Scheduler...";
    [ObservableProperty] private string _currentExecutablePath = string.Empty;
    [ObservableProperty] private bool _isDebugExecutable;

    public bool IsSettingsSelected
    {
        get => !IsChangeLogSelected;
        set => IsChangeLogSelected = !value;
    }

    public string DetailToggleLabel => IsDetailPanelVisible ? "Hide Details" : "Details";
    public bool HasSelectedChangeLogEntry => SelectedChangeLogEntry is not null;

    // ---- GitHub Auto-Update ----

    public int UpdateCheckFrequencyIndex
    {
        get => _updateService is null || !_updateService.IsAutoCheckEnabled
            ? 0
            : (int)_updateService.CheckFrequency + 1;
        set
        {
            if (_updateService is null || value < 0)
            {
                return;
            }

            if (value == 0)
            {
                _updateService.IsAutoCheckEnabled = false;
            }
            else if (Enum.IsDefined((UpdateCheckFrequency)(value - 1)))
            {
                _updateService.CheckFrequency = (UpdateCheckFrequency)(value - 1);
                _updateService.IsAutoCheckEnabled = true;
            }

            OnPropertyChanged();
            NotifyUpdatePropertiesChanged();
        }
    }

    public string VersionAndLastCheckText
    {
        get
        {
            var lastChecked = _updateService?.LastCheckedUtc is { } at
                ? $"Last checked {DisplayFormatHelper.FormatLocalTimestamp(at)}"
                : "Never checked";
            return $"Version {Program.VersionString} \u00B7 {lastChecked}";
        }
    }

    public bool IsUpdateAvailable =>
        _updateService?.Status == UpdateCheckStatus.UpdateAvailable
        && _updateService.AvailableVersion is not null;

    public bool IsUpdateBusy =>
        _updateService?.InstallState is UpdateInstallState.Downloading or UpdateInstallState.Installing;

    public bool IsUpdateFailed => _updateService?.InstallState == UpdateInstallState.Failed;

    public double UpdateProgressPercent =>
        Math.Clamp((_updateService?.DownloadProgress ?? 0d) * 100d, 0d, 100d);

    public string UpdateStatusText
    {
        get
        {
            if (!UpdateService.IsSupported)
            {
                return "Automatic updates are disabled on development builds.";
            }

            if (_updateService is null)
            {
                return "Automatic update checks are ready.";
            }

            return _updateService.Status switch
            {
                UpdateCheckStatus.Checking => "Checking GitHub Releases for updates...",
                UpdateCheckStatus.UpToDate => $"WakeGuard v{Program.VersionString} is up to date.",
                UpdateCheckStatus.UpdateAvailable when _updateService.AvailableVersion is { } ver =>
                    _updateService.InstallState switch
                    {
                        UpdateInstallState.Downloading => $"Downloading WakeGuard v{ver.ToString(3)} ({UpdateProgressPercent:0}%)...",
                        UpdateInstallState.Installing => $"Installing WakeGuard v{ver.ToString(3)} and restarting...",
                        UpdateInstallState.Failed => !string.IsNullOrWhiteSpace(_updateService.LastErrorMessage)
                            ? $"Update failed: {_updateService.LastErrorMessage}"
                            : $"Automatic install failed for v{ver.ToString(3)}. Use Open GitHub Releases to download manually.",
                        _ => $"WakeGuard v{ver.ToString(3)} is available."
                    },
                UpdateCheckStatus.Failed => !string.IsNullOrWhiteSpace(_updateService.LastErrorMessage)
                    ? $"Update check failed: {_updateService.LastErrorMessage}"
                    : "Could not reach GitHub Releases.",
                _ => _updateService.IsAutoCheckEnabled
                    ? "Automatic update checks are enabled."
                    : "Automatic checks are off. Click Check Now anytime."
            };
        }
    }

    public string UpdateActionButtonText =>
        _updateService?.InstallState switch
        {
            UpdateInstallState.Downloading => $"Downloading... {UpdateProgressPercent:0}%",
            UpdateInstallState.Installing => "Installing...",
            UpdateInstallState.Failed => "Open GitHub Releases",
            _ => _updateService?.AvailableVersion is { } ver
                ? $"Update to v{ver.ToString(3)} & Restart"
                : "Update & Restart"
        };

    public string UpdateReleaseNotesText => _updateService?.ReleaseNotesText ?? string.Empty;
    public bool HasUpdateReleaseNotes => !string.IsNullOrWhiteSpace(UpdateReleaseNotesText);

    private bool CanCheckForUpdates() =>
        UpdateService.IsSupported
        && _updateService is not null
        && _updateService.Status != UpdateCheckStatus.Checking
        && !IsUpdateBusy;

    private bool CanInstallUpdate() =>
        _updateService is not null
        && IsUpdateAvailable
        && !IsUpdateBusy;

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private async Task CheckForUpdatesAsync()
    {
        if (_updateService is null) return;
        await _updateService.CheckNowAsync().ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private async Task InstallUpdateAsync()
    {
        if (_updateService is null) return;
        await _updateService.UpdateAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void OpenReleasesPage()
    {
        if (_updateService is not null)
        {
            _updateService.OpenReleasePage();
        }
    }

    private void OnUpdateServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        NotifyUpdatePropertiesChanged();
    }

    private void NotifyUpdatePropertiesChanged()
    {
        OnPropertyChanged(nameof(UpdateCheckFrequencyIndex));
        OnPropertyChanged(nameof(VersionAndLastCheckText));
        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(IsUpdateBusy));
        OnPropertyChanged(nameof(IsUpdateFailed));
        OnPropertyChanged(nameof(UpdateProgressPercent));
        OnPropertyChanged(nameof(UpdateStatusText));
        OnPropertyChanged(nameof(UpdateActionButtonText));
        OnPropertyChanged(nameof(UpdateReleaseNotesText));
        OnPropertyChanged(nameof(HasUpdateReleaseNotes));
        CheckForUpdatesCommand.NotifyCanExecuteChanged();
        InstallUpdateCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_updateService is not null)
        {
            _updateService.PropertyChanged -= OnUpdateServicePropertyChanged;
        }
    }

    partial void OnIsChangeLogSelectedChanged(bool value) => OnPropertyChanged(nameof(IsSettingsSelected));
    partial void OnIsDetailPanelVisibleChanged(bool value) => OnPropertyChanged(nameof(DetailToggleLabel));

    partial void OnSelectedChangeLogEntryChanged(ChangeLogRowViewModel? value)
    {
        if (value is not null)
        {
            SelectedTechnicalDetails = value.TechnicalDetails;
        }
        OnPropertyChanged(nameof(HasSelectedChangeLogEntry));
    }

    /// <summary>Records an app-level setting edit (the sleep-control settings are logged by the coordinator).</summary>
    private void LogAppSettingChange(string key, string label, string? previous, string? next)
    {
        if (string.Equals(previous, next, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            _store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                ActionType = ChangeActionType.SettingChanged,
                SettingKey = key,
                TargetDescription = label,
                PreviousValue = previous,
                NewValue = next,
                Succeeded = true,
                Initiator = ChangeInitiator.User
            });
            ReloadChangeLog();
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("SettingsChangeLog", ex);
        }
    }

    private void SaveLoggedAppSetting(string key, string label, string value, DateTimeOffset nowUtc)
    {
        var previous = _store.GetAppSetting(key);
        _store.SetAppSetting(key, value, nowUtc);
        LogAppSettingChange(key, label, previous, value);
    }

    partial void OnMinimizeToTrayChanged(bool value)
    {
        if (_isSuppressingSettingSaves) return;
        SaveLoggedAppSetting("minimize_to_tray", "App › Minimize to tray", value ? "true" : "false", DateTimeOffset.UtcNow);
        _showFeedback($"Minimize to tray {(value ? "enabled" : "disabled")}.", false);
    }

    partial void OnToastNotificationsEnabledChanged(bool value)
    {
        if (_isSuppressingSettingSaves) return;
        SaveLoggedAppSetting(NotificationPolicy.ToastNotificationsEnabledKey, "App › Toast notifications", value ? "true" : "false", DateTimeOffset.UtcNow);
        _monitoring.ReloadRuntimeSettings();
        _showFeedback($"In-app alert toast popups {(value ? "enabled" : "disabled")}.", false);
    }

    partial void OnPreSleepCountdownPopupEnabledChanged(bool value)
    {
        if (_isSuppressingSettingSaves) return;
        SaveLoggedAppSetting(NotificationPolicy.PreSleepCountdownPopupEnabledKey, "App › Pre-sleep countdown popup", value ? "true" : "false", DateTimeOffset.UtcNow);
        _showFeedback($"Optional pre-sleep countdown popup {(value ? "enabled" : "disabled")}.", false);
    }

    partial void OnSkipBlockUnblockConfirmationChanged(bool value)
    {
        if (_isSuppressingSettingSaves) return;
        SaveLoggedAppSetting(DialogService.SkipBlockUnblockConfirmKey, "App › Skip block/unblock confirmation", value ? "true" : "false", DateTimeOffset.UtcNow);
        _showFeedback(
            value
                ? "Confirmation prompt skipped for standard managed Block/Unblock actions."
                : "Confirmation prompt re-enabled for all Block/Unblock actions.",
            false);
    }

    partial void OnSelectedThemeChanged(AppThemePreference value)
    {
        if (_isSuppressingSettingSaves) return;
        var previousTheme = _configStore.LoadThemePreference();
        _configStore.SaveThemePreference(value, DateTimeOffset.UtcNow);
        LogAppSettingChange(SleepControlConfigStore.ThemeSettingKey, "App › Theme", previousTheme.ToString(), value.ToString());
        _onThemeChanged(value);
        _showFeedback($"Theme switched to {value}.", false);
    }

    partial void OnSelectedArchetypeOverrideChanged(MachineArchetype value)
    {
        if (_isSuppressingSettingSaves) return;
        _sleepControl.SetArchetypeOverride(value);
        OnPropertyChanged(nameof(DetectedArchetypeDescription));
        ReloadChangeLog();
        _showFeedback($"Machine profile set to {MachineArchetypeDetector.FormatLabel(value)}.", false);
    }

    partial void OnSelectedStartupBehaviorChanged(StartupBehavior value)
    {
        OnPropertyChanged(nameof(IsKeepAwakeStartupPresetSelected));
        if (_isSuppressingSettingSaves) return;
        PersistSharedPolicy();
    }

    partial void OnKeepAwakeStartupDurationMinutesChanged(int value) => PersistSharedPolicy();

    partial void OnSharedSleepActionChanged(PowerCompletionAction value)
    {
        OnPropertyChanged(nameof(IsHibernateUnavailableWarningVisible));
        PersistSharedPolicy();
    }

    partial void OnPreSleepWarningSecondsChanged(int value) => PersistSharedPolicy();
    partial void OnMouseJitterTolerancePxChanged(int value) => PersistSharedPolicy();
    partial void OnEnableGameDetectionChanged(bool value) => PersistSharedPolicy();
    partial void OnUnattendedGameFallbackMinutesChanged(int value) => PersistSharedPolicy();
    partial void OnGameAltTabGraceSecondsChanged(int value) => PersistSharedPolicy();
    partial void OnRespectActiveRdpSessionChanged(bool value) => PersistSharedPolicy();
    partial void OnRdpIdleFallbackMinutesChanged(int value) => PersistSharedPolicy();
    partial void OnStreamIdleFallbackMinutesChanged(int value) => PersistSharedPolicy();
    partial void OnStreamEndedGraceMinutesChanged(int value) => PersistSharedPolicy();
    partial void OnStreamClientIdleMinutesChanged(int value) => PersistSharedPolicy();

    private void HydrateSharedPolicyFromSettings(SleepControlSettings s)
    {
        SelectedStartupBehavior = s.StartupBehavior;
        KeepAwakeStartupDurationMinutes = Math.Max(0, s.KeepAwake.StartupDurationMinutes);
        OnPropertyChanged(nameof(IsKeepAwakeStartupPresetSelected));

        var p = s.PresenceAndMedia ?? new PresenceAndMediaPolicy();
        SharedSleepAction = p.SleepAction;
        PreSleepWarningSeconds = Math.Clamp(p.PreSleepWarningSeconds, 0, 120);
        MouseJitterTolerancePx = Math.Clamp(p.MouseJitterTolerancePx, 0, 50);
        EnableGameDetection = p.EnableGameDetection;
        UnattendedGameFallbackMinutes = Math.Clamp(p.UnattendedGameFallbackMinutes, 0, 480);
        GameAltTabGraceSeconds = Math.Clamp(p.GameAltTabGraceSeconds, 0, 300);
        RespectActiveRdpSession = p.RespectActiveRdpSession;
        RdpIdleFallbackMinutes = Math.Clamp(p.RdpIdleFallbackMinutes, 0, 480);
        StreamIdleFallbackMinutes = Math.Clamp(p.StreamIdleFallbackMinutes, 0, 480);
        StreamEndedGraceMinutes = Math.Clamp(p.StreamEndedGraceMinutes, 0, 60);
        StreamClientIdleMinutes = Math.Clamp(p.StreamClientIdleMinutes, 0, 480);
        OnPropertyChanged(nameof(IsHibernateUnavailableWarningVisible));
    }

    private void PersistSharedPolicy()
    {
        if (_isSuppressingSettingSaves) return;
        _sleepControl.UpdateSettings(s =>
        {
            s.StartupBehavior = SelectedStartupBehavior;
            s.KeepAwake.StartupDurationMinutes = Math.Max(0, KeepAwakeStartupDurationMinutes);
            s.PresenceAndMedia ??= new PresenceAndMediaPolicy();
            var p = s.PresenceAndMedia;
            p.SleepAction = SharedSleepAction;
            p.PreSleepWarningSeconds = Math.Clamp(PreSleepWarningSeconds, 0, 120);
            p.MouseJitterTolerancePx = Math.Clamp(MouseJitterTolerancePx, 0, 50);
            p.EnableGameDetection = EnableGameDetection;
            p.UnattendedGameFallbackMinutes = Math.Clamp(UnattendedGameFallbackMinutes, 0, 480);
            p.GameAltTabGraceSeconds = Math.Clamp(GameAltTabGraceSeconds, 0, 300);
            p.RespectActiveRdpSession = RespectActiveRdpSession;
            p.RdpIdleFallbackMinutes = Math.Clamp(RdpIdleFallbackMinutes, 0, 480);
            p.StreamIdleFallbackMinutes = Math.Clamp(StreamIdleFallbackMinutes, 0, 480);
            p.StreamEndedGraceMinutes = Math.Clamp(StreamEndedGraceMinutes, 0, 60);
            p.StreamClientIdleMinutes = Math.Clamp(StreamClientIdleMinutes, 0, 480);
        });
    }

    [RelayCommand]
    private void ApplyGameLists()
    {
        var allow = GameDetectionClassifier.NormalizeFilterEntries(
            (GameAllowlistText ?? string.Empty).Split([',', '\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries));
        var ignore = GameDetectionClassifier.NormalizeFilterEntries(
            (GameIgnoreListText ?? string.Empty).Split([',', '\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries));
        _sleepControl.SyncGameIgnoreList(allow, ignore);

        GameAllowlistText = string.Join(", ", allow);
        GameIgnoreListText = string.Join(", ", ignore);
        ReloadChangeLog();
        _onStateMutated();
        _showFeedback($"Updated game filter lists (Allowlist: {allow.Count}, Ignore List: {ignore.Count}).", false);
    }

    public void DisarmInlineConfirm() => _inlineConfirm.Disarm();

    [RelayCommand]
    private async Task UndoChangeLogRowAsync(ChangeLogRowViewModel? row)
    {
        if (row is null || !row.CanUndo || string.IsNullOrWhiteSpace(row.ReversibleKey))
        {
            return;
        }
        if (!_inlineConfirm.ArmOrConfirm(row.UndoConfirmKey))
        {
            return;
        }
        if (await _sleepControl.RestoreLockedItemAsync(row.ReversibleKey))
        {
            ReloadChangeLogAndSettingsFromStore();
            _onStateMutated();
            _showFeedback($"Restored {row.TargetDescription} — WakeGuard resumed learning for it.", false);
        }
    }

    [RelayCommand]
    private async Task ResetLearningAsync()
    {
        var (confirmed, _) = await _dialogService.ConfirmDestructiveActionAsync(
            "Reset Learning",
            "Erase everything WakeGuard learned?",
            "This erases learned baselines, your 24h × 7d routine, wakelock trust history, active temporary mitigations, and learned overrides, then restarts with fresh cold-start priors.",
            confirmButtonText: "Reset Learning",
            isDestructive: false,
            detailsNote: "Kept intact: app settings, sensitivity profile, manual game lists, persistent Windows overrides, Timeline, and Change Log.");
        if (!confirmed)
        {
            return;
        }

        await _sleepControl.ResetLearningAsync().ConfigureAwait(true);
        ReloadChangeLogAndSettingsFromStore();
        _onStateMutated();
        _showFeedback("Reset Learning complete — baselines and routines returned to cold-start priors.", false);
    }

    [RelayCommand]
    private async Task ResetEverythingAsync()
    {
        var (confirmed, revertOsChanges) = await _dialogService.ConfirmDestructiveActionAsync(
            "Reset Everything",
            "Factory reset WakeGuard?",
            "This clears all learned profiles, backups, app settings, manual game lists, Timeline history, Change Log entries, and decision logs back to just-installed defaults.",
            confirmButtonText: "Reset Everything",
            isDestructive: true,
            detailsNote: "Active temporary mitigations are reverted first before any state is wiped.",
            checkboxLabel: "Also revert Windows power overrides & wake-device changes applied by WakeGuard",
            checkboxDefault: true);
        if (!confirmed)
        {
            return;
        }

        var result = await _factoryResetService!.ExecuteAsync(
            revertOsChanges: revertOsChanges,
            readBackVerifier: VerifyRevertStepAsync).ConfigureAwait(true);

        _onThemeChanged(AppThemePreference.System);
        await RefreshAllAsync().ConfigureAwait(true);
        _onStateMutated();
        await _monitoring.TriggerRefreshAsync(forceOverrideRefresh: true);

        if (result.OsRevertErrors > 0)
        {
            _showFeedback(
                $"Factory reset finished with {DisplayFormatHelper.Pluralize(result.OsRevertErrors, "OS revert error")}: {result.Errors.FirstOrDefault()}",
                true);
        }
        else
        {
            var revertedSummary = revertOsChanges
                ? $" Reverted {DisplayFormatHelper.Pluralize(result.PersistentOsChangesReverted, "Windows change")}."
                : string.Empty;
            _showFeedback($"WakeGuard reset to fresh defaults.{revertedSummary}", false);
        }
    }

    public async Task EnsureLoadedAsync()
    {
        if (!_hasLoadedOnce)
        {
            await RefreshAllAsync().ConfigureAwait(true);
            _hasLoadedOnce = true;
        }
        else
        {
            ReloadChangeLogAndSettingsFromStore();
        }
    }

    [RelayCommand]
    private void SelectChangeLogSection() => IsChangeLogSelected = true;

    [RelayCommand]
    private void SelectSettingsSection() => IsChangeLogSelected = false;

    [RelayCommand]
    private void ToggleDetailPanel() => IsDetailPanelVisible = !IsDetailPanelVisible;

    [RelayCommand]
    private void CloseDetailPanel() => IsDetailPanelVisible = false;

    [RelayCommand]
    private async Task CopyTechnicalDetailsAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedTechnicalDetails)) return;
        if (await _dialogService.CopyToClipboardAsync(SelectedTechnicalDetails))
        {
            _showFeedback("Technical details copied to clipboard.", false);
        }
    }

    [RelayCommand]
    public async Task RefreshAllAsync()
    {
        ReloadChangeLogAndSettingsFromStore();
        await RefreshTaskSchedulerStatusAsync().ConfigureAwait(true);
    }

    public void ReloadChangeLogAndSettingsFromStore()
    {
        ReloadChangeLog();
        ReloadSettingsFromStore();
    }

    /// <summary>Refreshes only the log list, so a new entry never discards settings text you haven't applied yet.</summary>
    public void ReloadChangeLog()
    {
        var previousSelectedId = SelectedChangeLogEntry?.Id;
        var entries = _store.GetChangeLog(limit: 500);

        // Compute which reversible keys have already been restored by a later entry (append-only state tracking)
        var maxRestoredIdByKey = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            if (e.SettingKey is not null && e.SettingKey.StartsWith("restored:", StringComparison.OrdinalIgnoreCase))
            {
                var rKey = e.SettingKey["restored:".Length..];
                if (!maxRestoredIdByKey.TryGetValue(rKey, out var prevMax) || e.Id > prevMax)
                {
                    maxRestoredIdByKey[rKey] = e.Id;
                }
            }
        }
        var activeLockedKeys = new HashSet<string>(
            _sleepControl.GetLockedOrIgnoredItems().Select(i => i.Key),
            StringComparer.OrdinalIgnoreCase);

        ChangeLogEntries.Clear();
        foreach (var e in entries.OrderByDescending(e => e.TimestampUtc).ThenByDescending(e => e.Id))
        {
            var isRestored = false;
            if (e.SettingKey is not null && e.SettingKey.StartsWith("rev:", StringComparison.OrdinalIgnoreCase))
            {
                var rKey = e.SettingKey["rev:".Length..];
                isRestored = (maxRestoredIdByKey.TryGetValue(rKey, out var restoredId) && restoredId > e.Id)
                             || !activeLockedKeys.Contains(rKey);
            }
            ChangeLogEntries.Add(new ChangeLogRowViewModel(_inlineConfirm) { Entry = e, IsRestored = isRestored });
        }

        if (previousSelectedId is { } pid)
        {
            SelectedChangeLogEntry = ChangeLogEntries.FirstOrDefault(r => r.Id == pid) ?? ChangeLogEntries.FirstOrDefault();
        }
        else
        {
            SelectedChangeLogEntry = ChangeLogEntries.FirstOrDefault();
        }
    }

    private void ReloadSettingsFromStore()
    {
        _isSuppressingSettingSaves = true;
        try
        {
            PollIntervalSecondsText = _store.GetAppSetting("poll_interval_seconds") ?? "30";
            GraceBufferSecondsText = _store.GetAppSetting("grace_buffer_seconds") ?? "60";
            SnapshotRetentionDaysText = _store.GetAppSetting("snapshot_retention_days") ?? "14";
            MinimizeToTray = !string.Equals(_store.GetAppSetting("minimize_to_tray"), "false", StringComparison.OrdinalIgnoreCase);
            ToastNotificationsEnabled = NotificationPolicy.IsToastNotificationsEnabled(_store);
            PreSleepCountdownPopupEnabled = NotificationPolicy.IsPreSleepCountdownPopupEnabled(_store);
            SkipBlockUnblockConfirmation = string.Equals(_store.GetAppSetting(DialogService.SkipBlockUnblockConfirmKey), "true", StringComparison.OrdinalIgnoreCase);
            SelectedTheme = _configStore.LoadThemePreference();
            SelectedArchetypeOverride = _sleepControl.Settings.ArchetypeOverride;
            HydrateSharedPolicyFromSettings(_sleepControl.Settings);
            OnPropertyChanged(nameof(DetectedArchetypeDescription));
            GameAllowlistText = string.Join(", ", _sleepControl.Settings.GameFilters?.Allowlist ?? []);
            GameIgnoreListText = string.Join(", ", _sleepControl.Settings.GameFilters?.IgnoreList ?? []);
        }
        finally
        {
            _isSuppressingSettingSaves = false;
        }
    }

    private async Task RefreshTaskSchedulerStatusAsync()
    {
        try
        {
            var status = await _scheduler.QueryStatusAsync().ConfigureAwait(true);
            IsStartWithWindowsEnabled = status.Exists;
            if (!status.Exists)
            {
                ScheduledTaskStatusText = "Disabled — No scheduled task registered.";
            }
            else
            {
                var priv = status.RunsWithHighestPrivileges ? "Highest privileges" : "Standard user";
                var limit = status.HasNoTimeLimit ? "No time limit" : "Limited runtime";
                var match = status.MatchesExecutable(CurrentExecutablePath) ? "Matches current exe" : "Different exe path";
                ScheduledTaskStatusText = $"Enabled — {status.RegisteredCommand} {status.RegisteredArguments} ({priv}, {limit}, {match})";
            }
        }
        catch (Exception ex)
        {
            ScheduledTaskStatusText = $"Status check failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void SaveTimingSettings()
    {
        if (!int.TryParse(PollIntervalSecondsText.Trim(), out var pollSec) || pollSec < 5 || pollSec > 300)
        {
            _showFeedback("Poll interval must be a whole number between 5 and 300 seconds.", true);
            return;
        }

        if (!int.TryParse(GraceBufferSecondsText.Trim(), out var graceSec) || graceSec < 0 || graceSec > 600)
        {
            _showFeedback("Grace buffer must be a whole number between 0 and 600 seconds.", true);
            return;
        }

        if (!int.TryParse(SnapshotRetentionDaysText.Trim(), out var retentionDays) || retentionDays < 1 || retentionDays > 365)
        {
            _showFeedback("History retention must be a whole number between 1 and 365 days.", true);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        SaveLoggedAppSetting("poll_interval_seconds", "Monitoring › Poll interval seconds", pollSec.ToString(), now);
        SaveLoggedAppSetting("grace_buffer_seconds", "Monitoring › Grace buffer seconds", graceSec.ToString(), now);
        SaveLoggedAppSetting("snapshot_retention_days", "Monitoring › History retention days", retentionDays.ToString(), now);
        _monitoring.ReloadRuntimeSettings();
        _showFeedback($"Saved monitoring timing settings (poll {pollSec} s, grace {graceSec} s, retain {retentionDays} d).", false);
    }

    [RelayCommand]
    private async Task ToggleStartWithWindowsAsync()
    {
        if (string.IsNullOrWhiteSpace(CurrentExecutablePath))
        {
            _showFeedback("Could not determine the current executable path.", true);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var current = await _scheduler.QueryStatusAsync().ConfigureAwait(true);

        if (current.Exists)
        {
            var delCmd = CommandBuilder.BuildDeleteScheduledTask(TaskSchedulerService.TaskName);
            if (!await _dialogService.ConfirmWriteCommandsAsync(
                    "Disable Start with Windows",
                    $"Remove the Windows Task Scheduler logon task '{TaskSchedulerService.TaskName}':",
                    [CommandBuilder.FormatForLog(delCmd)],
                    isStandardBlockOrUnblock: false,
                    confirmButtonText: "Remove Task"))
            {
                OnPropertyChanged(nameof(IsStartWithWindowsEnabled));
                return;
            }

            var delRes = await _scheduler.DeleteTaskAsync(ChangeInitiator.User, now).ConfigureAwait(true);
            await RefreshAllAsync();
            _showFeedback(delRes.Succeeded
                ? "Removed 'Start with Windows' scheduled task."
                : delRes.ErrorMessage ?? "Failed to remove scheduled task.",
                !delRes.Succeeded);
            return;
        }

        var userId = WindowsIdentity.GetCurrent().Name;
        var extraWarning = IsDebugExecutable
            ? "This executable is running from a bin\\Debug folder. Consider registering a Release build instead so the task path stays stable."
            : null;
        var previewCmd = $"schtasks /create /tn \"{TaskSchedulerService.TaskName}\" /xml \"<TempTaskXml: {CurrentExecutablePath} --tray>\" /f";

        if (!await _dialogService.ConfirmWriteCommandsAsync(
                "Enable Start with Windows",
                $"Create Windows Task Scheduler logon task '{TaskSchedulerService.TaskName}' (Run with highest privileges, no time limit, --tray):",
                [previewCmd],
                isStandardBlockOrUnblock: false,
                extraWarning: extraWarning,
                confirmButtonText: "Create Task"))
        {
            OnPropertyChanged(nameof(IsStartWithWindowsEnabled));
            return;
        }

        var createRes = await _scheduler.CreateOrUpdateTaskAsync(CurrentExecutablePath, userId, ChangeInitiator.User, now)
            .ConfigureAwait(true);
        await RefreshAllAsync();
        _showFeedback(createRes.Succeeded
            ? $"Enabled 'Start with Windows' for {CurrentExecutablePath} --tray."
            : createRes.ErrorMessage ?? "Failed to create scheduled task.",
            !createRes.Succeeded);
    }

    [RelayCommand]
    private async Task RevertAllManagedChangesAsync()
    {
        var plan = _revertAllService.PreviewRevertAll();
        if (plan.Steps.Count == 0)
        {
            var note = plan.SkippedLockedKeys.Count > 0
                ? $" Locked Ethernet Wake-on-LAN settings ({string.Join(", ", plan.SkippedLockedKeys)}) were preserved."
                : string.Empty;
            _showFeedback($"No revertible WakeGuard-managed changes are currently active.{note}", false);
            return;
        }

        var commands = plan.Steps.Select(s => CommandBuilder.FormatForLog(s.Command)).ToList();
        if (plan.Steps.Any(s => s.ActionType == ChangeActionType.PowerSettingReverted))
        {
            commands.Add(CommandBuilder.FormatForLog(CommandBuilder.BuildActivateCurrentScheme()));
        }

        var warning = plan.SkippedLockedKeys.Count > 0
            ? $"Locked Ethernet Wake-on-LAN settings ({string.Join(", ", plan.SkippedLockedKeys)}) will NOT be touched."
            : "Locked Ethernet Wake-on-LAN settings (*WakeOnMagicPacket and S5WakeOnLan) are never modified.";

        if (!await _dialogService.ConfirmWriteCommandsAsync(
                $"Revert All Managed Changes ({DisplayFormatHelper.Pluralize(plan.Steps.Count, "step")})",
                "Execute every managed revert below in strict reverse chronological order with read-back verification:",
                commands,
                isStandardBlockOrUnblock: false,
                extraWarning: warning,
                confirmButtonText: "Revert All"))
        {
            return;
        }

        var result = await _revertAllService.ExecuteRevertAllAsync(
            DateTimeOffset.UtcNow,
            readBackVerifier: VerifyRevertStepAsync).ConfigureAwait(true);

        await RefreshAllAsync();
        _onStateMutated();
        await _monitoring.TriggerRefreshAsync(forceOverrideRefresh: true);

        if (result.FailedCount > 0)
        {
            _showFeedback(
                $"Revert All completed with errors: {result.SucceededCount}/{result.TotalPlanned} succeeded, {result.FailedCount} failed ({result.Errors.FirstOrDefault()}).",
                true);
        }
        else
        {
            _showFeedback(
                $"Revert All verified: reverted {DisplayFormatHelper.Pluralize(result.SucceededCount, "change")} in reverse order (locked WoL settings untouched).",
                false);
        }
    }

    private async Task<(bool Verified, string? ObservedValue)> VerifyRevertStepAsync(RevertStep step, CancellationToken ct)
    {
        switch (step.ActionType)
        {
            case ChangeActionType.OverrideRemoved when step.EntityId is { } eid:
            {
                var ovRes = await _runner.RunAsync(CommandBuilder.BuildQueryOverrides(), ct).ConfigureAwait(false);
                if (!ovRes.IsSuccess) return (false, "powercfg /requestsoverride failed");
                var live = _overridesParser.Parse(ovRes.StandardOutput);
                var targetName = step.Command.Arguments.Count >= 3 ? step.Command.Arguments[2] : string.Empty;
                var stillExists = live.Any(o => string.Equals(o.RawCallerName.Trim(), targetName.Trim(), StringComparison.OrdinalIgnoreCase));
                return (!stillExists, stillExists ? "still present" : "removed");
            }

            case ChangeActionType.PowerSettingReverted when !string.IsNullOrWhiteSpace(step.SettingKey):
            {
                var setting = _store.GetManagedSettingByKey(step.SettingKey);
                if (setting is null || !PowerSettingsDriftAnalyzer.TryParseScope(setting.ScopeId, out var planGuid, out var isAc, out var sg))
                {
                    return (true, step.NewValue);
                }
                var live = isAc
                    ? _planValueReader.ReadAcValue(planGuid, PowerBroadcastConstants.GuidSleepSubgroup, sg)
                    : _planValueReader.ReadDcValue(planGuid, PowerBroadcastConstants.GuidSleepSubgroup, sg);
                var obs = live?.ToString();
                return (string.Equals(obs, step.NewValue?.Trim(), StringComparison.OrdinalIgnoreCase), obs);
            }

            case ChangeActionType.DeviceWakeChanged when !string.IsNullOrWhiteSpace(step.SettingKey):
            {
                var setting = _store.GetManagedSettingByKey(step.SettingKey);
                if (setting is null) return (true, step.NewValue);
                var res = await _runner.RunAsync(CommandBuilder.BuildQueryWakeArmedDevices(), ct).ConfigureAwait(false);
                if (!res.IsSuccess) return (false, "devicequery failed");
                var armed = WindowsPowerSettingsInspector.ParseWakeArmedDevices(res.StandardOutput);
                var obs = armed.Any(d => string.Equals(d.Trim(), setting.ScopeId.Trim(), StringComparison.OrdinalIgnoreCase))
                    ? "armed"
                    : "disabled";
                return (string.Equals(obs, step.NewValue?.Trim(), StringComparison.OrdinalIgnoreCase), obs);
            }

            case ChangeActionType.NicPropertyChanged when !string.IsNullOrWhiteSpace(step.SettingKey):
            {
                var setting = _store.GetManagedSettingByKey(step.SettingKey);
                if (setting is null) return (true, step.NewValue);
                var parts = setting.ScopeId.Split('|', 2);
                if (parts.Length != 2) return (true, step.NewValue);
                var nics = await WindowsPowerSettingsInspector
                    .QueryNicWakePropertiesWithFallbackAsync(_runner, ct)
                    .ConfigureAwait(false);
                if (nics is null) return (false, "NIC wake property query failed");
                var match = nics.FirstOrDefault(n =>
                    string.Equals(n.RegistryKeyword.Trim(), parts[1].Trim(), StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(n.AdapterName, parts[0], StringComparison.OrdinalIgnoreCase)
                        || string.Equals(n.InterfaceDescription, parts[0], StringComparison.OrdinalIgnoreCase)
                        || n.AdapterName.Contains(parts[0], StringComparison.OrdinalIgnoreCase)
                        || n.InterfaceDescription.Contains(parts[0], StringComparison.OrdinalIgnoreCase)));
                return (string.Equals(match?.CurrentValue?.Trim(), step.NewValue?.Trim(), StringComparison.OrdinalIgnoreCase), match?.CurrentValue);
            }

            case ChangeActionType.ScheduledTaskRemoved:
            {
                var status = await _scheduler.QueryStatusAsync(ct).ConfigureAwait(false);
                return (!status.Exists, status.Exists ? "still exists" : "removed");
            }

            default:
                return (true, step.NewValue);
        }
    }

    [RelayCommand]
    private async Task ExportStateJsonAsync()
    {
        var path = await _dialogService.PickSaveFileAsync(
            "Export WakeGuard Managed State",
            $"wakeguard-state-{DateTime.Now:yyyyMMdd-HHmm}.json",
            "json",
            "JSON files");
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            var json = _stateExportService.ExportToJson(DateTimeOffset.UtcNow);
            await File.WriteAllTextAsync(path, json);
            _showFeedback($"Exported WakeGuard managed state to {path}", false);
        }
        catch (Exception ex)
        {
            _showFeedback($"Export failed: {ex.Message}", true);
        }
    }

    [RelayCommand]
    private async Task ImportStateJsonAsync()
    {
        var path = await _dialogService.PickOpenJsonFileAsync("Import WakeGuard State Backup JSON");
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            var json = await File.ReadAllTextAsync(path);
            var res = _stateExportService.ImportFromJson(json, DateTimeOffset.UtcNow);
            await _sleepControl.ReloadFromStoreAsync().ConfigureAwait(true);
            ReloadChangeLogAndSettingsFromStore();
            _monitoring.ReloadRuntimeSettings();
            _onStateMutated();
            _showFeedback(
                $"Imported {DisplayFormatHelper.Pluralize(res.EntitiesImported, "entity", "entities")}, {DisplayFormatHelper.Pluralize(res.ManagedSettingsImported, "setting")}, {DisplayFormatHelper.Pluralize(res.ExternalNotesImported, "note")}" +
                (res.LearnedProfileImported ? ", and learned profile." : "."),
                false);
        }
        catch (Exception ex)
        {
            _showFeedback($"Import failed: {ex.Message}", true);
        }
    }

    [RelayCommand]
    private async Task ExportLearnedProfileJsonAsync()
    {
        var path = await _dialogService.PickSaveFileAsync(
            "Export WakeGuard Learned Profile",
            $"wakeguard-learned-profile-{DateTime.Now:yyyyMMdd-HHmm}.json",
            "json",
            "JSON files");
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            var json = _sleepControl.ExportLearnedProfileJson();
            await File.WriteAllTextAsync(path, json);
            _showFeedback($"Exported WakeGuard learned profile to {path}", false);
        }
        catch (Exception ex)
        {
            _showFeedback($"Learned profile export failed: {ex.Message}", true);
        }
    }

    [RelayCommand]
    private async Task ImportLearnedProfileJsonAsync()
    {
        var path = await _dialogService.PickOpenJsonFileAsync("Import WakeGuard Learned Profile JSON");
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            var json = await File.ReadAllTextAsync(path);
            var res = await _sleepControl.ImportLearnedProfileJsonAsync(json).ConfigureAwait(true);
            ReloadChangeLogAndSettingsFromStore();
            _onStateMutated();
            _showFeedback(
                $"Imported learned profile (schema v{res.SourceSchemaVersion} → v{res.MigratedToVersion}, pruned {DisplayFormatHelper.Pluralize(res.PrunedEntries, "stale app entry", "stale app entries")}).",
                false);
        }
        catch (Exception ex)
        {
            _showFeedback($"Learned profile import failed: {ex.Message}", true);
        }
    }

    [RelayCommand]
    private async Task ImportSeedFileAsync()
    {
        var path = await _dialogService.PickOpenJsonFileAsync("Import WakeGuard seed.json Profile");
        if (string.IsNullOrWhiteSpace(path)) return;

        var loaded = _seedLoader.LoadFromFile(path);
        if (!loaded.Found || loaded.Profile is null)
        {
            _showFeedback(loaded.ErrorMessage ?? "Could not read seed file.", true);
            return;
        }

        var ovRes = await _runner.RunAsync(CommandBuilder.BuildQueryOverrides()).ConfigureAwait(true);
        var liveOv = ovRes.IsSuccess ? _overridesParser.Parse(ovRes.StandardOutput) : [];
        var snap = await Task.Run(() => _inspector.InspectAsync()).ConfigureAwait(true);
        var lookup = WindowsPowerSettingsInspector.BuildLiveSettingLookup(snap, loaded.Profile.ManagedPowerSettings);
        var report = _seedReconciliation.Preview(loaded.Profile, liveOv, lookup);

        var summary =
            $"Seed '{loaded.Profile.ProfileName ?? Path.GetFileName(path)}' reconciled against Windows:\n" +
            $"- {report.Overrides.Count} override(s), {report.Settings.Count} power/wake setting(s), {report.ExternalNotes.Count} note(s)\n" +
            $"- Status: {report.FoundCount} Found, {report.DriftedCount} Drifted, {report.MissingCount} Missing\n\n" +
            "Import into WakeGuard SQLite? (Windows settings are not modified until you click Re-apply.)";

        if (!await _dialogService.ConfirmWriteCommandsAsync(
                "Import External Seed Profile",
                summary,
                [$"# Read-only SQLite import from {path}"],
                isStandardBlockOrUnblock: false,
                confirmButtonText: "Import Seed"))
        {
            return;
        }

        var imported = _seedReconciliation.ApplyImport(report, DateTimeOffset.UtcNow, ChangeInitiator.SeedImport);
        ReloadChangeLogAndSettingsFromStore();
        _onStateMutated();
        _showFeedback(
            imported.AlreadyImported
                ? "Seed profile matched existing managed records (reconciliation status refreshed)."
                : $"Imported {imported.EntitiesImported} entity(ies), {imported.SettingsImported} setting(s), {imported.NotesImported} note(s).",
            false);
    }

    [RelayCommand]
    private async Task RunOnboardingWizardAsync()
    {
        var dlg = _createOnboardingDialog();
        if (_dialogService.PrimaryWindow is { IsVisible: true } owner)
        {
            await dlg.ShowDialog<bool>(owner);
        }
        else
        {
            dlg.Show();
        }
        await RefreshAllAsync();
        _onStateMutated();
    }
}
