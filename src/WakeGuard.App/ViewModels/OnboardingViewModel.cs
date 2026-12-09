using System.Collections.ObjectModel;
using System.Security.Principal;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WakeGuard.App.Services;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Seed;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.ViewModels;

public sealed partial class OnboardingDiscoveredOverrideItem : ObservableObject
{
    public required ParsedPowerOverride Override { get; init; }
    public string CallerTypeText => Override.CallerType.ToPowerCfgToken();
    public string CallerName => Override.RawCallerName;
    public string RequestTypesText => PowerRequestTypeHelper.FormatFlags(Override.RequestTypes).Replace(",", ", ");
    [ObservableProperty] private bool _adoptAsManaged = true;
}

public sealed class OnboardingSeedOverridePreviewRow
{
    public required SeedOverrideReconciliationItem Item { get; init; }
    public string CallerTypeText => Item.Seed.CallerType.ToPowerCfgToken();
    public string Name => Item.Seed.ExactRawName;
    public string TypesText => PowerRequestTypeHelper.FormatFlags(Item.Seed.RequestTypes).Replace(",", ", ");
    public string StateText => Item.State.ToString();
    public string Note => Item.Seed.Note;
}

public sealed class OnboardingSeedSettingPreviewRow
{
    public required SeedSettingReconciliationItem Item { get; init; }
    public string DisplayName => Item.Seed.DisplayName;
    public string TransitionText => $"Orig: {Item.Seed.OriginalValue} → Desired: {Item.Seed.DesiredValue}";
    public string ObservedText => Item.ObservedValue ?? "Not queried";
    public string StateText => Item.Seed.IsLocked ? "LOCKED" : Item.State.ToString();
}

public sealed partial class OnboardingViewModel : ObservableObject
{
    private readonly WakeGuardStore _store;
    private readonly IProcessRunner _runner;
    private readonly PowerOverridesParser _overridesParser;
    private readonly CallerNormalizer _normalizer;
    private readonly SeedProfileLoader _seedLoader;
    private readonly SeedReconciliationService _reconciliation;
    private readonly IPowerSettingsInspector _inspector;
    private readonly ITaskSchedulerService _scheduler;
    private readonly DialogService _dialogService;

    private IReadOnlyList<ParsedPowerOverride> _liveOverrides = [];
    private PowerSettingsSnapshot? _livePowerSnapshot;
    private SeedReconciliationReport? _currentSeedReport;

    public OnboardingViewModel(
        WakeGuardStore store,
        IProcessRunner runner,
        PowerOverridesParser overridesParser,
        CallerNormalizer normalizer,
        SeedProfileLoader seedLoader,
        SeedReconciliationService reconciliation,
        IPowerSettingsInspector inspector,
        ITaskSchedulerService scheduler,
        DialogService dialogService)
    {
        _store = store;
        _runner = runner;
        _overridesParser = overridesParser;
        _normalizer = normalizer;
        _seedLoader = seedLoader;
        _reconciliation = reconciliation;
        _inspector = inspector;
        _scheduler = scheduler;
        _dialogService = dialogService;

        TargetExecutablePath = Environment.ProcessPath ?? string.Empty;
        IsDebugBuildWarningVisible = TaskSchedulerService.IsDebugBuildPath(TargetExecutablePath);
    }

    public ObservableCollection<OnboardingSeedOverridePreviewRow> SeedOverrides { get; } = [];
    public ObservableCollection<OnboardingSeedSettingPreviewRow> SeedSettings { get; } = [];
    public ObservableCollection<SeedExternalNote> SeedNotes { get; } = [];
    public ObservableCollection<OnboardingDiscoveredOverrideItem> DiscoveredOverrides { get; } = [];

    [ObservableProperty] private bool _isDiscovering;
    [ObservableProperty] private bool _hasSeedProfile;
    [ObservableProperty] private string _seedSourceLabel = "No optional seed.json detected — running dynamic discovery.";
    [ObservableProperty] private string? _seedLoadError;
    [ObservableProperty] private string _reconciliationSummaryText = string.Empty;
    [ObservableProperty] private bool _enableStartWithWindows = true;
    [ObservableProperty] private string _targetExecutablePath = string.Empty;
    [ObservableProperty] private bool _isDebugBuildWarningVisible;
    [ObservableProperty] private string _taskStatusText = "Checking Windows Task Scheduler...";
    [ObservableProperty] private string _statusBannerText = "Running read-only discovery...";

    public bool ShowGenericDiscovery => !HasSeedProfile;
    public bool HasDiscoveredOverrides => DiscoveredOverrides.Count > 0;
    public bool HasSeedNotes => SeedNotes.Count > 0;

    public event EventHandler<bool>? RequestClose;

    partial void OnHasSeedProfileChanged(bool value) => OnPropertyChanged(nameof(ShowGenericDiscovery));

    public async Task InitializeAsync()
    {
        if (IsDiscovering) return;
        IsDiscovering = true;
        StatusBannerText = "Querying Windows overrides, power plans, and scheduled tasks (read-only)...";

        try
        {
            var ovRes = await _runner.RunAsync(CommandBuilder.BuildQueryOverrides()).ConfigureAwait(true);
            _liveOverrides = ovRes.IsSuccess ? _overridesParser.Parse(ovRes.StandardOutput) : [];

            _livePowerSnapshot = await Task.Run(() => _inspector.InspectAsync()).ConfigureAwait(true);

            var taskStatus = await _scheduler.QueryStatusAsync().ConfigureAwait(true);
            TaskStatusText = taskStatus.Exists
                ? $"Currently registered: {taskStatus.RegisteredCommand} {taskStatus.RegisteredArguments}"
                : "Not currently registered in Windows Task Scheduler.";

            DiscoveredOverrides.Clear();
            foreach (var ov in _liveOverrides)
            {
                DiscoveredOverrides.Add(new OnboardingDiscoveredOverrideItem { Override = ov, AdoptAsManaged = true });
            }
            OnPropertyChanged(nameof(HasDiscoveredOverrides));

            var seedResult = _seedLoader.LoadDefault();
            ApplyLoadedSeedResult(seedResult);

            StatusBannerText = HasSeedProfile
                ? "Read-only discovery complete. Review the seed profile preview below before importing."
                : "Read-only discovery complete. Select which existing overrides WakeGuard should manage.";
        }
        catch (Exception ex)
        {
            StatusBannerText = $"Discovery warning: {ex.Message}";
        }
        finally
        {
            IsDiscovering = false;
        }
    }

    [RelayCommand]
    private async Task LoadSeedFileAsync()
    {
        var path = await _dialogService.PickOpenJsonFileAsync("Select WakeGuard seed.json Profile");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var result = _seedLoader.LoadFromFile(path);
        ApplyLoadedSeedResult(result);
    }

    [RelayCommand]
    private void ClearLoadedSeed()
    {
        _currentSeedReport = null;
        HasSeedProfile = false;
        SeedLoadError = null;
        SeedOverrides.Clear();
        SeedSettings.Clear();
        SeedNotes.Clear();
        OnPropertyChanged(nameof(HasSeedNotes));
        SeedSourceLabel = "Using generic dynamic discovery (no seed profile selected).";
        ReconciliationSummaryText = $"{DiscoveredOverrides.Count} live Windows override(s) discovered.";
    }

    private void ApplyLoadedSeedResult(SeedProfileLoadResult result)
    {
        SeedLoadError = result.ErrorMessage;
        SeedOverrides.Clear();
        SeedSettings.Clear();
        SeedNotes.Clear();

        if (!result.Found || result.Profile is null)
        {
            _currentSeedReport = null;
            HasSeedProfile = false;
            SeedSourceLabel = result.ErrorMessage is not null
                ? $"Could not load seed file ({result.SourcePath})."
                : "No optional seed.json detected — choose existing Windows overrides below or import a seed file.";
            ReconciliationSummaryText = $"{DiscoveredOverrides.Count} live Windows override(s) discovered.";
            OnPropertyChanged(nameof(HasSeedNotes));
            return;
        }

        HasSeedProfile = true;
        var profile = result.Profile;
        SeedSourceLabel = string.IsNullOrWhiteSpace(profile.ProfileName)
            ? $"Loaded seed profile: {result.SourcePath}"
            : $"Loaded '{profile.ProfileName}' from: {result.SourcePath}";

        var liveLookup = _livePowerSnapshot is not null
            ? WindowsPowerSettingsInspector.BuildLiveSettingLookup(_livePowerSnapshot, profile.ManagedPowerSettings)
            : new Dictionary<string, string?>();

        var report = _reconciliation.Preview(profile, _liveOverrides, liveLookup);
        _currentSeedReport = report;

        foreach (var ov in report.Overrides)
        {
            SeedOverrides.Add(new OnboardingSeedOverridePreviewRow { Item = ov });
        }
        foreach (var s in report.Settings)
        {
            SeedSettings.Add(new OnboardingSeedSettingPreviewRow { Item = s });
        }
        foreach (var note in report.ExternalNotes)
        {
            SeedNotes.Add(note);
        }
        OnPropertyChanged(nameof(HasSeedNotes));

        ReconciliationSummaryText =
            $"Reconciled against live Windows state: {report.FoundCount} Found · {report.DriftedCount} Drifted · {report.MissingCount} Missing. " +
            "Missing/Drifted items will be marked for one-click Re-apply without modifying Windows automatically.";
    }

    [RelayCommand]
    private async Task CompleteSetupAsync()
    {
        var now = DateTimeOffset.UtcNow;

        if (HasSeedProfile && _currentSeedReport is not null)
        {
            _reconciliation.ApplyImport(_currentSeedReport, now, ChangeInitiator.SetupDialog);
        }
        else
        {
            foreach (var item in DiscoveredOverrides)
            {
                var identity = _normalizer.Normalize(item.Override.CallerType, item.Override.RawCallerName);
                var existing = _store.GetEntityByCanonicalKey(identity.CanonicalKey, includeInstances: false);
                var entity = new RequestEntity
                {
                    Id = existing?.Id ?? 0,
                    CallerType = identity.CallerType,
                    CanonicalName = identity.CanonicalName,
                    CanonicalKey = identity.CanonicalKey,
                    ResolvedPath = existing?.ResolvedPath ?? identity.ResolvedWin32Path,
                    Status = item.AdoptAsManaged ? EntityStatus.Blocked : EntityStatus.External,
                    IsManaged = item.AdoptAsManaged,
                    IsDrifted = false,
                    DesiredOverrideTypes = item.AdoptAsManaged ? item.Override.RequestTypes : PowerRequestTypeFlags.None,
                    LastObservedOverrideTypes = item.Override.RequestTypes,
                    ObservedRequestTypes = existing?.ObservedRequestTypes ?? PowerRequestTypeFlags.None,
                    LastReason = existing?.LastReason,
                    UserNote = existing?.UserNote,
                    DateAddedUtc = existing?.DateAddedUtc ?? now,
                    FirstSeenUtc = existing?.FirstSeenUtc ?? now,
                    LastSeenUtc = now,
                    LastViolationUtc = existing?.LastViolationUtc,
                    TotalViolationCount = existing?.TotalViolationCount ?? 0
                };

                var saved = _store.UpsertEntity(entity);
                _store.UpsertEntityInstance(
                    saved.Id,
                    item.Override.RawCallerName,
                    identity.HardwareInstanceId,
                    identity.ResolvedWin32Path,
                    isOverrideActive: true,
                    observedUtc: now,
                    incrementSeenCount: existing is null);

                if (existing is null && item.AdoptAsManaged)
                {
                    _store.AppendChangeLog(new ChangeLogEntry
                    {
                        TimestampUtc = now,
                        ActionType = ChangeActionType.OverrideAdded,
                        EntityId = saved.Id,
                        TargetDescription = $"Adopted existing override ({saved.CallerType}: {saved.CanonicalName})",
                        NewValue = PowerRequestTypeHelper.FormatFlags(saved.DesiredOverrideTypes),
                        Succeeded = true,
                        Initiator = ChangeInitiator.SetupDialog
                    });
                }
            }
        }

        if (EnableStartWithWindows && !string.IsNullOrWhiteSpace(TargetExecutablePath))
        {
            var status = await _scheduler.QueryStatusAsync().ConfigureAwait(true);
            if (!status.Exists || !status.MatchesExecutable(TargetExecutablePath))
            {
                var userId = WindowsIdentity.GetCurrent().Name;
                var extraWarning = IsDebugBuildWarningVisible
                    ? "You are registering a Debug build under \\bin\\Debug\\. Consider publishing a Release build first if you want this task to stay permanent."
                    : null;

                var previewCmd = $"schtasks /create /tn \"{TaskSchedulerService.TaskName}\" /xml \"<TempTaskXml: {TargetExecutablePath} --tray>\" /f";
                if (await _dialogService.ConfirmWriteCommandsAsync(
                        "Register Start with Windows Scheduled Task",
                        $"Create Windows Task Scheduler logon task '{TaskSchedulerService.TaskName}' running with highest privileges for:\n{TargetExecutablePath} --tray",
                        [previewCmd],
                        isStandardBlockOrUnblock: false,
                        extraWarning: extraWarning,
                        confirmButtonText: "Register Task"))
                {
                    var res = await _scheduler.CreateOrUpdateTaskAsync(
                        TargetExecutablePath, userId, ChangeInitiator.SetupDialog, now).ConfigureAwait(true);
                    if (!res.Succeeded)
                    {
                        SeedLoadError = res.ErrorMessage ?? "Failed to create scheduled task.";
                        return;
                    }
                }
            }
        }

        _store.SetAppSetting("setup_completed", "true", now);
        RequestClose?.Invoke(this, true);
    }

    [RelayCommand]
    private void SkipSetup()
    {
        _store.SetAppSetting("setup_completed", "true", DateTimeOffset.UtcNow);
        RequestClose?.Invoke(this, false);
    }
}
