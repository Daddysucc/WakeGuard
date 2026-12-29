using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WakeGuard.App.Services;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.ViewModels;

public sealed class PowerPlanRowViewModel
{
    public required PowerPlanSnapshot Plan { get; init; }
    public Guid PlanGuid => Plan.PlanGuid;
    public string Name => Plan.Name;
    public string ActiveBadgeText => Plan.IsActive ? "Active" : "";
    public bool IsActive => Plan.IsActive;
    public string DisplayTimeoutText => FormatTimeout(Plan.DisplayTimeoutAcSec);
    public string SleepTimeoutText => FormatTimeout(Plan.SleepTimeoutAcSec);
    public string HibernateTimeoutText => FormatTimeout(Plan.HibernateTimeoutAcSec);

    public string AwayModeAcText => FormatBinaryPolicy(Plan.AwayModeAc, "Disabled", "Allowed");
    public string AwayModeDcText => FormatBinaryPolicy(Plan.AwayModeDc, "Disabled", "Allowed");
    public string RtcWakeAcText => FormatBinaryPolicy(Plan.RtcWakeAc, "Disabled", "Enabled");

    public required string OriginalSummary { get; init; }
    public required bool IsDrifted { get; init; }
    public required string DriftBadgeText { get; init; }
    public required string DriftToolTip { get; init; }
    public required bool CanApplyRecommended { get; init; }
    public required bool CanRevert { get; init; }

    public string NameToolTip =>
        $"{Plan.Name}\nGUID: {Plan.PlanGuid:D}\nDisplay off: {DisplayTimeoutText} · Sleep: {SleepTimeoutText} · Hibernate: {HibernateTimeoutText}";

    public string TechnicalDetails =>
        $"Power Plan:     {Plan.Name}{(Plan.IsActive ? " (Active)" : "")}\r\n" +
        $"Plan GUID:      {Plan.PlanGuid:D}\r\n" +
        $"Display Off AC: {DisplayTimeoutText} ({Plan.DisplayTimeoutAcSec?.ToString() ?? "?"} s)\r\n" +
        $"Sleep AC:       {SleepTimeoutText} ({Plan.SleepTimeoutAcSec?.ToString() ?? "?"} s)\r\n" +
        $"Hibernate AC:   {HibernateTimeoutText} ({Plan.HibernateTimeoutAcSec?.ToString() ?? "?"} s)\r\n" +
        $"Away Mode AC:   {AwayModeAcText} ({Plan.AwayModeAc?.ToString() ?? "?"}) (GUID {PowerBroadcastConstants.GuidAwayModePolicy:D})\r\n" +
        $"Away Mode DC:   {AwayModeDcText} ({Plan.AwayModeDc?.ToString() ?? "?"}) (GUID {PowerBroadcastConstants.GuidAwayModePolicy:D})\r\n" +
        $"Wake Timers AC: {RtcWakeAcText} ({Plan.RtcWakeAc?.ToString() ?? "?"}) (GUID {PowerBroadcastConstants.GuidRtcWake:D})\r\n" +
        $"Originals:      {OriginalSummary}\r\n" +
        $"Apply Cmds:\r\n" +
        $"  {CommandBuilder.FormatForLog(CommandBuilder.BuildSetPowerSettingValue(Plan.PlanGuid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidAwayModePolicy, 0, true))}\r\n" +
        $"  {CommandBuilder.FormatForLog(CommandBuilder.BuildSetPowerSettingValue(Plan.PlanGuid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidAwayModePolicy, 0, false))}\r\n" +
        $"  {CommandBuilder.FormatForLog(CommandBuilder.BuildSetPowerSettingValue(Plan.PlanGuid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidRtcWake, 0, true))}\r\n" +
        $"  {CommandBuilder.FormatForLog(CommandBuilder.BuildActivateCurrentScheme())}";

    private static string FormatTimeout(uint? seconds) =>
        seconds switch
        {
            null => "Unknown",
            0 => "Never",
            < 60 => $"{seconds} s",
            _ when seconds % 60 == 0 => $"{seconds / 60} min",
            _ => $"{seconds / 60}m {seconds % 60}s"
        };

    private static string FormatBinaryPolicy(uint? value, string zeroText, string oneText) =>
        value switch
        {
            null => "Unknown",
            0 => zeroText,
            1 => oneText,
            _ => $"Value ({value})"
        };
}

public sealed class WakeDeviceRowViewModel
{
    public required WakeDeviceInfo Device { get; init; }
    public string DeviceName => Device.DeviceName;
    public string PrimaryName => string.IsNullOrWhiteSpace(Device.FriendlyHardwareName)
        ? Device.DeviceName
        : Device.FriendlyHardwareName!;
    public string SecondarySubtitle => string.IsNullOrWhiteSpace(Device.FriendlyHardwareName)
        ? string.Empty
        : string.IsNullOrWhiteSpace(Device.Transport)
            ? Device.DeviceName
            : $"{Device.DeviceName} · {Device.Transport}";
    public bool HasSecondarySubtitle => !string.IsNullOrWhiteSpace(SecondarySubtitle);
    public string DeviceToolTip => HasSecondarySubtitle
        ? $"{PrimaryName}\nWindows ID: {Device.DeviceName}" +
          (string.IsNullOrWhiteSpace(Device.Transport) ? "" : $"\nConnection: {Device.Transport}") +
          (string.IsNullOrWhiteSpace(Device.Manufacturer) ? "" : $"\nManufacturer: {Device.Manufacturer}")
        : Device.DeviceName;
    public string SettingKey => Device.SettingKey;
    public bool IsWakeArmed => Device.IsWakeArmed;
    public string CurrentStateText => Device.IsWakeArmed ? "Wake Armed" : "Disabled";
    public string OriginalStateText => string.IsNullOrWhiteSpace(Device.StoredOriginalValue) ? "—" : Device.StoredOriginalValue!;
    public string ToggleLabel => Device.IsWakeArmed ? "Disable Wake" : "Enable Wake";
    public bool CanRevert => !string.IsNullOrWhiteSpace(Device.StoredOriginalValue)
                             && !string.Equals(Device.StoredOriginalValue, Device.IsWakeArmed ? "armed" : "disabled", StringComparison.OrdinalIgnoreCase);

    public string ActionToolTip => Device.IsWakeArmed
        ? "Prevent this hardware device from waking the PC from sleep."
        : "Allow this hardware device to wake the PC from sleep.";

    public string TechnicalDetails =>
        $"Device:         {PrimaryName}\r\n" +
        $"PowerCfg Name:  {Device.DeviceName}\r\n" +
        (string.IsNullOrWhiteSpace(Device.Transport) ? "" : $"Transport:      {Device.Transport}\r\n") +
        (string.IsNullOrWhiteSpace(Device.Manufacturer) ? "" : $"Manufacturer:   {Device.Manufacturer}\r\n") +
        (string.IsNullOrWhiteSpace(Device.PnpInstanceId) ? "" : $"PnP Instance:   {Device.PnpInstanceId}\r\n") +
        $"Setting Key:    {Device.SettingKey}\r\n" +
        $"Live State:     {(Device.IsWakeArmed ? "armed (in powercfg /devicequery wake_armed)" : "disabled")}\r\n" +
        $"Original State: {OriginalStateText}\r\n" +
        $"Toggle Cmd:     {CommandBuilder.FormatForLog(CommandBuilder.BuildSetDeviceWake(Device.DeviceName, !Device.IsWakeArmed))}";
}

public sealed class NicPropertyRowViewModel
{
    public required NicWakePropertyInfo Property { get; init; }
    public string AdapterName => Property.AdapterName;
    public string AdapterTypeText => Property.IsEthernet ? "Ethernet" : "Wi-Fi / Other";
    public string PropertyDisplayName => FormatPropertyDisplayName(Property.PropertyDisplayName, Property.RegistryKeyword);
    public bool ShowKeywordSubtitle =>
        !string.IsNullOrWhiteSpace(Property.RegistryKeyword)
        && !string.Equals(PropertyDisplayName, Property.RegistryKeyword, StringComparison.OrdinalIgnoreCase);
    public string RegistryKeyword => Property.RegistryKeyword;

    public static string FormatPropertyDisplayName(string? displayName, string? registryKeyword)
    {
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            return displayName.Trim();
        }

        var key = (registryKeyword ?? string.Empty).Trim();
        if (key.Length == 0)
        {
            return "Wake Property";
        }

        return key.ToUpperInvariant() switch
        {
            "*WAKEONMAGICPACKET" => "Wake on Magic Packet",
            "*WAKEONPATTERN" => "Wake on Pattern Match",
            "S5WAKEONLAN" => "Shutdown Wake-On-Lan (S5)",
            "WAKEONLINK" or "*WAKEONLINK" => "Wake on Link Settings",
            "*PMARPOFFLOAD" => "ARP Offload",
            "*PMNSOFFLOAD" => "NS Offload",
            "ENABLEPME" => "Enable PME",
            _ => key.TrimStart('*')
        };
    }
    public string SettingKey => Property.SettingKey;
    public string CurrentValueText => string.IsNullOrWhiteSpace(Property.DisplayValue)
        ? Property.CurrentValue
        : Property.DisplayValue;
    public string OriginalValueText => string.IsNullOrWhiteSpace(Property.StoredOriginalValue)
        ? "—"
        : Property.StoredOriginalValue!;
    public bool IsLocked => Property.IsLocked;
    public bool CanModify => !Property.IsLocked;
    public string LockBadgeText => Property.IsLocked ? "LOCKED" : "";
    public string ActionLabel => Property.IsLocked
        ? "Locked"
        : string.Equals(Property.CurrentValue.Trim(), "0", StringComparison.OrdinalIgnoreCase)
            ? "Enable"
            : "Disable";
    public bool CanRevert => !Property.IsLocked
                             && !string.IsNullOrWhiteSpace(Property.StoredOriginalValue)
                             && !string.Equals(Property.StoredOriginalValue.Trim(), Property.CurrentValue.Trim(), StringComparison.OrdinalIgnoreCase);

    public string RowToolTip => Property.IsLocked
        ? "Protected by Wake-on-LAN hard lock: Ethernet Magic Packet and S5 Wake-on-LAN cannot be changed."
        : $"{Property.PropertyDisplayName} ({Property.RegistryKeyword}) on {Property.AdapterName}.";

    public string TechnicalDetails =>
        $"Adapter Name:   {Property.AdapterName}\r\n" +
        $"Description:    {Property.InterfaceDescription}\r\n" +
        $"Media Type:     {Property.MediaType}\r\n" +
        $"Adapter Status: {Property.AdapterStatus}\r\n" +
        $"Keyword:        {Property.RegistryKeyword} ({Property.PropertyDisplayName})\r\n" +
        $"Current Value:  {(string.IsNullOrWhiteSpace(Property.DisplayValue) ? Property.CurrentValue : $"{Property.DisplayValue} ({Property.CurrentValue})")}\r\n" +
        $"Original Value: {OriginalValueText}\r\n" +
        $"Lock Status:    {(Property.IsLocked ? $"LOCKED — {Property.LockReason}" : "Modifiable")}\r\n" +
        $"Setting Key:    {Property.SettingKey}\r\n" +
        (Property.IsLocked
            ? "Command:        Blocked by WolLockGuard (read-only)"
            : $"Query Cmd:      powershell Get-NetAdapterAdvancedProperty -Name '{Property.AdapterName}' -RegistryKeyword '{Property.RegistryKeyword}'");
}

public sealed partial class PowerSettingsViewModel : ObservableObject
{
    private readonly WakeGuardStore _store;
    private readonly IPowerSettingsInspector _inspector;
    private readonly PowerSettingService _settingService;
    private readonly IPowerPlanValueReader _planValueReader;
    private readonly IProcessRunner _runner;
    private readonly DialogService _dialogService;
    private readonly Action<string?, bool> _showFeedback;

    private bool _hasLoadedOnce;
    private IReadOnlyList<PowerSettingDriftItem> _currentDrifts = [];
    private PowerSettingsSnapshot? _latestSnapshot;

    public PowerSettingsViewModel(
        WakeGuardStore store,
        IPowerSettingsInspector inspector,
        PowerSettingService settingService,
        IPowerPlanValueReader planValueReader,
        IProcessRunner runner,
        DialogService dialogService,
        Action<string?, bool> showFeedback)
    {
        _store = store;
        _inspector = inspector;
        _settingService = settingService;
        _planValueReader = planValueReader;
        _runner = runner;
        _dialogService = dialogService;
        _showFeedback = showFeedback;
    }

    public ObservableCollection<PowerPlanRowViewModel> PowerPlans { get; } = [];
    public ObservableCollection<WakeDeviceRowViewModel> WakeDevices { get; } = [];
    public ObservableCollection<NicPropertyRowViewModel> NicProperties { get; } = [];
    public ObservableCollection<ExternalNote> ExternalNotes { get; } = [];

    [ObservableProperty] private bool _isLoaded;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _lastRefreshedText = "Not loaded yet (queries run automatically when opened)";
    [ObservableProperty] private string _wolHealthHeadline = "Checking Wake-on-LAN health...";
    [ObservableProperty] private string _wolHealthExplanation = string.Empty;
    [ObservableProperty] private bool _hasWolHealthWarning;
    [ObservableProperty] private int _driftedPlanCount;
    [ObservableProperty] private bool _hasDriftedPlans;
    [ObservableProperty] private bool _hasExternalNotes;
    [ObservableProperty] private string? _queryWarningsText;
    [ObservableProperty] private bool _hasQueryWarnings;
    [ObservableProperty] private bool _isDetailPanelVisible;
    [ObservableProperty] private string _selectedTechnicalDetails =
        "Select any power plan, wake device, network adapter row, or click the Wake-on-LAN health card to inspect raw GUIDs, commands, and registry paths.";

    public string DetailToggleLabel => IsDetailPanelVisible ? "Hide Details" : "Details";
    public string WolHealthStatusLabel => EvaluateWolHealthStatus(IsLoaded, IsLoading, HasWolHealthWarning).Label;
    public bool IsWolHealthOk => EvaluateWolHealthStatus(IsLoaded, IsLoading, HasWolHealthWarning).IsOk;
    public bool IsWolHealthWarn => EvaluateWolHealthStatus(IsLoaded, IsLoading, HasWolHealthWarning).IsWarn;
    public bool HasSelectedTechnicalDetails => !string.IsNullOrWhiteSpace(SelectedTechnicalDetails);

    public static (string Label, bool IsOk, bool IsWarn) EvaluateWolHealthStatus(
        bool isLoaded,
        bool isLoading,
        bool hasWarning)
    {
        if (isLoading)
        {
            return ("Checking...", false, false);
        }

        if (!isLoaded)
        {
            return ("Not Loaded", false, false);
        }

        return hasWarning
            ? ("Notice", false, true)
            : ("Healthy", true, false);
    }

    partial void OnIsLoadedChanged(bool value) => NotifyWolStatusProperties();
    partial void OnIsLoadingChanged(bool value) => NotifyWolStatusProperties();
    partial void OnHasWolHealthWarningChanged(bool value) => NotifyWolStatusProperties();
    partial void OnSelectedTechnicalDetailsChanged(string value) => OnPropertyChanged(nameof(HasSelectedTechnicalDetails));
    partial void OnIsDetailPanelVisibleChanged(bool value) => OnPropertyChanged(nameof(DetailToggleLabel));

    private void NotifyWolStatusProperties()
    {
        OnPropertyChanged(nameof(WolHealthStatusLabel));
        OnPropertyChanged(nameof(IsWolHealthOk));
        OnPropertyChanged(nameof(IsWolHealthWarn));
    }

    public Task EnsureLoadedAsync() =>
        _hasLoadedOnce ? Task.CompletedTask : RefreshAsync();

    [RelayCommand]
    private void ToggleDetailPanel() => IsDetailPanelVisible = !IsDetailPanelVisible;

    [RelayCommand]
    private void CloseDetailPanel() => IsDetailPanelVisible = false;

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

    [RelayCommand]
    private void InspectWolHealth()
    {
        if (_latestSnapshot is { } snap)
        {
            SelectedTechnicalDetails =
                $"Wake-on-LAN Health Check\r\n" +
                $"Status: {snap.WolHealth.Headline}\r\n\r\n" +
                $"{snap.WolHealth.TechnicalDetails}";
            IsDetailPanelVisible = true;
        }
    }

    [RelayCommand]
    private void SelectPlan(PowerPlanRowViewModel? row)
    {
        if (row is not null)
        {
            SelectedTechnicalDetails = row.TechnicalDetails;
        }
    }

    [RelayCommand]
    private void SelectWakeDevice(WakeDeviceRowViewModel? row)
    {
        if (row is not null)
        {
            SelectedTechnicalDetails = row.TechnicalDetails;
        }
    }

    [RelayCommand]
    private void SelectNicProperty(NicPropertyRowViewModel? row)
    {
        if (row is not null)
        {
            SelectedTechnicalDetails = row.TechnicalDetails;
        }
    }

    [RelayCommand]
    private async Task CopyTechnicalDetailsAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedTechnicalDetails))
        {
            return;
        }

        if (await _dialogService.CopyToClipboardAsync(SelectedTechnicalDetails))
        {
            _showFeedback("Technical details copied to clipboard.", false);
        }
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsLoading)
        {
            return;
        }

        IsLoading = true;
        if (!IsLoaded)
        {
            LastRefreshedText = "Querying Windows power plans, wake devices, and adapters...";
            WolHealthHeadline = "Checking Wake-on-LAN health...";
        }

        try
        {
            var snapshot = await Task.Run(() => _inspector.InspectAsync()).ConfigureAwait(true);
            ApplySnapshot(snapshot);
            _hasLoadedOnce = true;
        }
        catch (Exception ex)
        {
            if (!IsLoaded)
            {
                LastRefreshedText = "Query failed — click Refresh to retry";
                WolHealthHeadline = "Wake-on-LAN check failed";
            }
            _showFeedback($"Power Settings query failed: {ex.Message}", true);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ApplySnapshot(PowerSettingsSnapshot snapshot)
    {
        _latestSnapshot = snapshot;
        IsLoaded = true;
        LastRefreshedText = $"Last queried: {DisplayFormatHelper.FormatLocalTimestamp(snapshot.CapturedUtc)}";

        WolHealthHeadline = snapshot.WolHealth.Headline;
        WolHealthExplanation = snapshot.WolHealth.PlainEnglishExplanation;
        HasWolHealthWarning = snapshot.WolHealth.HasWarning;

        HasQueryWarnings = snapshot.Warnings.Count > 0;
        QueryWarningsText = HasQueryWarnings ? string.Join(" ", snapshot.Warnings) : null;

        var managedSettings = _store.GetAllManagedSettings();
        _currentDrifts = PowerSettingsDriftAnalyzer.AnalyzePlanDrift(snapshot.Plans, managedSettings);
        DriftedPlanCount = _currentDrifts.Select(d => d.PlanGuid).Distinct().Count();
        HasDriftedPlans = _currentDrifts.Count > 0;

        var managedPlanSettings = managedSettings
            .Where(s => s.Category == ManagedSettingCategory.PowerPlanSetting)
            .ToList();

        PowerPlans.Clear();
        foreach (var plan in snapshot.Plans)
        {
            var planDrifts = _currentDrifts.Where(d => d.PlanGuid == plan.PlanGuid).ToList();
            var driftNames = string.Join(", ", planDrifts.Select(d => d.PolicyName));

            var awayAcSetting = FindPlanSetting(managedPlanSettings, plan.PlanGuid, true, PowerBroadcastConstants.GuidAwayModePolicy);
            var awayDcSetting = FindPlanSetting(managedPlanSettings, plan.PlanGuid, false, PowerBroadcastConstants.GuidAwayModePolicy);
            var rtcAcSetting = FindPlanSetting(managedPlanSettings, plan.PlanGuid, true, PowerBroadcastConstants.GuidRtcWake);

            var originals = new List<string>();
            if (awayAcSetting is not null) originals.Add($"Away AC={awayAcSetting.OriginalValue}");
            if (awayDcSetting is not null) originals.Add($"Away DC={awayDcSetting.OriginalValue}");
            if (rtcAcSetting is not null) originals.Add($"RTC AC={rtcAcSetting.OriginalValue}");

            var canApply = plan.AwayModeAc != 0 || plan.AwayModeDc != 0 || plan.RtcWakeAc != 0;
            var canRevert = HasRevertibleOriginal(awayAcSetting, plan.AwayModeAc)
                            || HasRevertibleOriginal(awayDcSetting, plan.AwayModeDc)
                            || HasRevertibleOriginal(rtcAcSetting, plan.RtcWakeAc);

            PowerPlans.Add(new PowerPlanRowViewModel
            {
                Plan = plan,
                OriginalSummary = originals.Count > 0 ? string.Join(", ", originals) : "Not stored yet",
                IsDrifted = planDrifts.Count > 0,
                DriftBadgeText = planDrifts.Count > 0 ? "Drifted" : "OK",
                DriftToolTip = planDrifts.Count > 0
                    ? $"Drifted from managed policy: {driftNames}. Click Re-apply to drifted plans to restore."
                    : "Matches managed Away Mode and Wake Timer policies (or not yet managed).",
                CanApplyRecommended = canApply,
                CanRevert = canRevert
            });
        }

        WakeDevices.Clear();
        foreach (var dev in snapshot.WakeDevices)
        {
            WakeDevices.Add(new WakeDeviceRowViewModel { Device = dev });
        }

        NicProperties.Clear();
        foreach (var nic in snapshot.NicProperties)
        {
            NicProperties.Add(new NicPropertyRowViewModel { Property = nic });
        }

        var notes = _store.GetAllExternalNotes();
        ExternalNotes.Clear();
        foreach (var n in notes)
        {
            ExternalNotes.Add(n);
        }
        HasExternalNotes = ExternalNotes.Count > 0;
    }

    [RelayCommand]
    private async Task ReapplyDriftedPlansAsync()
    {
        if (_currentDrifts.Count == 0)
        {
            _showFeedback("All power plans match managed settings.", false);
            return;
        }

        var previewLines = _currentDrifts.Select(d => CommandBuilder.FormatForLog(d.FixCommand)).ToList();
        previewLines.Add(CommandBuilder.FormatForLog(CommandBuilder.BuildActivateCurrentScheme()));

        if (!await _dialogService.ConfirmWriteCommandsAsync(
                $"Re-apply to {DriftedPlanCount} Drifted Plan(s)",
                "Apply managed Away Mode and Wake Timer policies back to all drifted power plans:",
                previewLines,
                isStandardBlockOrUnblock: false,
                confirmButtonText: "Re-apply"))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var applied = 0;
        var errors = new List<string>();
        foreach (var drift in _currentDrifts)
        {
            var setting = new ManagedSetting
            {
                SettingKey = drift.SettingKey,
                Category = ManagedSettingCategory.PowerPlanSetting,
                ScopeId = $"{drift.PlanGuid:D}|{(drift.IsAc ? "AC" : "DC")}|{PowerBroadcastConstants.GuidSleepSubgroup:D}|{drift.SettingGuid:D}",
                DisplayName = $"{drift.PolicyName} ({drift.PlanName})",
                OriginalValue = drift.OriginalValue,
                DesiredValue = drift.DesiredValue,
                LastObservedValue = drift.ObservedValue,
                IsManaged = true,
                UpdatedUtc = now
            };

            var res = await _settingService.UpsertAndApplySettingAsync(
                setting,
                drift.DesiredValue,
                ChangeInitiator.User,
                now,
                skipActivate: true);
            if (res.Succeeded) applied++;
            else errors.Add(res.ErrorMessage ?? drift.SettingKey);
        }

        await _runner.RunAsync(CommandBuilder.BuildActivateCurrentScheme());
        await RefreshAsync();

        if (errors.Count > 0)
        {
            _showFeedback($"Re-applied {DisplayFormatHelper.Pluralize(applied, "item")} with {DisplayFormatHelper.Pluralize(errors.Count, "error")}: {errors[0]}", true);
        }
        else
        {
            _showFeedback($"Re-applied {DisplayFormatHelper.Pluralize(applied, "drifted policy setting")} and refreshed active scheme.", false);
        }
    }

    [RelayCommand]
    private async Task DisableAwayModeAllPlansAsync()
    {
        if (PowerPlans.Count == 0) return;

        var ops = new List<(PowerPlanRowViewModel Row, bool IsAc, string Orig, ProcessCommand Cmd)>();
        foreach (var row in PowerPlans)
        {
            ops.Add((row, true, (row.Plan.AwayModeAc ?? 1).ToString(),
                CommandBuilder.BuildSetPowerSettingValue(row.PlanGuid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidAwayModePolicy, 0, true)));
            ops.Add((row, false, (row.Plan.AwayModeDc ?? 0).ToString(),
                CommandBuilder.BuildSetPowerSettingValue(row.PlanGuid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidAwayModePolicy, 0, false)));
        }

        await ExecutePlanBatchAsync(
            "Disable Allow Away Mode Policy on All Plans",
            "Sets Allow Away Mode Policy = 0 on AC and DC for every Windows power plan (prevents apps from using Away Mode instead of sleeping):",
            ops,
            PowerBroadcastConstants.GuidAwayModePolicy,
            "Allow Away Mode Policy",
            targetValue: "0");
    }

    [RelayCommand]
    private async Task DisableRtcWakeAllPlansAsync()
    {
        if (PowerPlans.Count == 0) return;

        var ops = PowerPlans.Select(row => (
            Row: row,
            IsAc: true,
            Orig: (row.Plan.RtcWakeAc ?? 1).ToString(),
            Cmd: CommandBuilder.BuildSetPowerSettingValue(row.PlanGuid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidRtcWake, 0, true)
        )).ToList();

        await ExecutePlanBatchAsync(
            "Disable Wake Timers (AC) on All Plans",
            "Sets Allow Wake Timers (RTCWAKE) = 0 on AC for every Windows power plan so scheduled tasks/timers cannot unexpectedly wake the PC:",
            ops,
            PowerBroadcastConstants.GuidRtcWake,
            "Allow Wake Timers / RTCWAKE",
            targetValue: "0");
    }

    [RelayCommand]
    private async Task ApplyRecommendedToPlanAsync(PowerPlanRowViewModel? row)
    {
        if (row is null) return;

        var ops = new List<(PowerPlanRowViewModel Row, bool IsAc, string Orig, ProcessCommand Cmd)>
        {
            (row, true, (row.Plan.AwayModeAc ?? 1).ToString(), CommandBuilder.BuildSetPowerSettingValue(row.PlanGuid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidAwayModePolicy, 0, true)),
            (row, false, (row.Plan.AwayModeDc ?? 0).ToString(), CommandBuilder.BuildSetPowerSettingValue(row.PlanGuid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidAwayModePolicy, 0, false)),
            (row, true, (row.Plan.RtcWakeAc ?? 1).ToString(), CommandBuilder.BuildSetPowerSettingValue(row.PlanGuid, PowerBroadcastConstants.GuidSleepSubgroup, PowerBroadcastConstants.GuidRtcWake, 0, true))
        };

        var cmds = ops.Select(o => CommandBuilder.FormatForLog(o.Cmd)).ToList();
        cmds.Add(CommandBuilder.FormatForLog(CommandBuilder.BuildActivateCurrentScheme()));

        if (!await _dialogService.ConfirmWriteCommandsAsync(
                $"Apply Sleep Policies to {row.Name}",
                $"Disable Away Mode (AC & DC) and Wake Timers (AC) on '{row.Name}':",
                cmds,
                isStandardBlockOrUnblock: false,
                confirmButtonText: "Apply"))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var okCount = 0;
        foreach (var (r, isAc, orig, cmd) in ops)
        {
            var isAway = cmd.Arguments[3].Equals(PowerBroadcastConstants.GuidAwayModePolicy.ToString("D"), StringComparison.OrdinalIgnoreCase);
            var sg = isAway ? PowerBroadcastConstants.GuidAwayModePolicy : PowerBroadcastConstants.GuidRtcWake;
            var key = isAway
                ? $"power.awaymode.{r.PlanGuid:N}.{(isAc ? "ac" : "dc")}"
                : $"power.rtcwake.{r.PlanGuid:N}.ac";

            var setting = new ManagedSetting
            {
                SettingKey = key,
                Category = ManagedSettingCategory.PowerPlanSetting,
                ScopeId = $"{r.PlanGuid:D}|{(isAc ? "AC" : "DC")}|{PowerBroadcastConstants.GuidSleepSubgroup:D}|{sg:D}",
                DisplayName = $"{(isAway ? "Allow Away Mode Policy" : "Allow Wake Timers / RTCWAKE")} ({r.Name}, {(isAc ? "AC" : "DC")})",
                OriginalValue = orig,
                DesiredValue = "0",
                LastObservedValue = orig,
                IsManaged = true,
                UpdatedUtc = now
            };

            var res = await _settingService.UpsertAndApplySettingAsync(
                setting, "0", ChangeInitiator.User, now,
                readBackVerifier: VerifyPowerPlanValueAsync,
                skipActivate: true);
            if (res.Succeeded) okCount++;
        }

        await _runner.RunAsync(CommandBuilder.BuildActivateCurrentScheme());
        await RefreshAsync();
        _showFeedback($"Applied policies to '{row.Name}' ({okCount}/{ops.Count} verified).", okCount != ops.Count);
    }

    [RelayCommand]
    private async Task RevertPlanAsync(PowerPlanRowViewModel? row)
    {
        if (row is null) return;

        var managedPlanSettings = _store.GetAllManagedSettings()
            .Where(s => s.Category == ManagedSettingCategory.PowerPlanSetting)
            .ToList();

        var targets = new List<ManagedSetting>();
        void TryAdd(Guid settingGuid, bool isAc, uint? liveVal)
        {
            var m = FindPlanSetting(managedPlanSettings, row.PlanGuid, isAc, settingGuid);
            if (m is not null && HasRevertibleOriginal(m, liveVal))
            {
                targets.Add(m);
            }
        }

        TryAdd(PowerBroadcastConstants.GuidAwayModePolicy, true, row.Plan.AwayModeAc);
        TryAdd(PowerBroadcastConstants.GuidAwayModePolicy, false, row.Plan.AwayModeDc);
        TryAdd(PowerBroadcastConstants.GuidRtcWake, true, row.Plan.RtcWakeAc);

        if (targets.Count == 0)
        {
            _showFeedback($"No revertible original values stored for '{row.Name}'.", false);
            return;
        }

        var cmds = targets.Select(t => CommandBuilder.FormatForLog(PowerSettingService.BuildCommandForSetting(t, t.OriginalValue))).ToList();
        cmds.Add(CommandBuilder.FormatForLog(CommandBuilder.BuildActivateCurrentScheme()));

        if (!await _dialogService.ConfirmWriteCommandsAsync(
                $"Revert {row.Name}",
                $"Restore stored original policy values for '{row.Name}':",
                cmds,
                isStandardBlockOrUnblock: false,
                confirmButtonText: "Revert"))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var reverted = 0;
        foreach (var target in targets)
        {
            var res = await _settingService.ApplySettingAsync(
                target.SettingKey, target.OriginalValue, ChangeInitiator.User, now,
                readBackVerifier: VerifyPowerPlanValueAsync,
                skipActivate: true);
            if (res.Succeeded) reverted++;
        }

        await _runner.RunAsync(CommandBuilder.BuildActivateCurrentScheme());
        await RefreshAsync();
        _showFeedback($"Reverted {reverted}/{targets.Count} setting(s) on '{row.Name}'.", reverted != targets.Count);
    }

    [RelayCommand]
    private async Task ToggleDeviceWakeAsync(WakeDeviceRowViewModel? row)
    {
        if (row is null) return;

        var targetVal = row.Device.IsWakeArmed ? "disabled" : "armed";
        var originalVal = row.Device.IsWakeArmed ? "armed" : "disabled";
        var cmd = CommandBuilder.BuildSetDeviceWake(row.DeviceName, enable: !row.Device.IsWakeArmed);

        if (!await _dialogService.ConfirmWriteCommandsAsync(
                $"{row.ToggleLabel}: {row.DeviceName}",
                row.ActionToolTip,
                [CommandBuilder.FormatForLog(cmd)],
                isStandardBlockOrUnblock: false,
                confirmButtonText: row.ToggleLabel))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var setting = new ManagedSetting
        {
            SettingKey = row.SettingKey,
            Category = ManagedSettingCategory.DeviceWake,
            ScopeId = row.DeviceName,
            DisplayName = $"Wake armed: {row.DeviceName}",
            OriginalValue = row.Device.StoredOriginalValue ?? originalVal,
            DesiredValue = targetVal,
            LastObservedValue = originalVal,
            IsManaged = true,
            UpdatedUtc = now
        };

        var res = await _settingService.UpsertAndApplySettingAsync(
            setting, targetVal, ChangeInitiator.User, now,
            readBackVerifier: VerifyDeviceWakeAsync);
        await RefreshAsync();
        _showFeedback(res.Succeeded
            ? $"Updated wake permission for '{row.DeviceName}' to {targetVal}."
            : res.ErrorMessage ?? "Device wake change failed.",
            !res.Succeeded);
    }

    [RelayCommand]
    private async Task RevertDeviceWakeAsync(WakeDeviceRowViewModel? row)
    {
        if (row is null || !row.CanRevert || string.IsNullOrWhiteSpace(row.Device.StoredOriginalValue)) return;

        var orig = row.Device.StoredOriginalValue;
        var enable = string.Equals(orig, "armed", StringComparison.OrdinalIgnoreCase);
        var cmd = CommandBuilder.BuildSetDeviceWake(row.DeviceName, enable);

        if (!await _dialogService.ConfirmWriteCommandsAsync(
                $"Revert Wake Setting: {row.DeviceName}",
                $"Restore stored original wake state ('{orig}') for '{row.DeviceName}':",
                [CommandBuilder.FormatForLog(cmd)],
                isStandardBlockOrUnblock: false,
                confirmButtonText: "Revert"))
        {
            return;
        }

        var res = await _settingService.ApplySettingAsync(
            row.SettingKey, orig, ChangeInitiator.User, DateTimeOffset.UtcNow,
            readBackVerifier: VerifyDeviceWakeAsync);
        await RefreshAsync();
        _showFeedback(res.Succeeded
            ? $"Reverted wake setting for '{row.DeviceName}' to '{orig}'."
            : res.ErrorMessage ?? "Device wake revert failed.",
            !res.Succeeded);
    }

    [RelayCommand]
    private async Task ToggleNicPropertyAsync(NicPropertyRowViewModel? row)
    {
        if (row is null) return;

        if (row.IsLocked)
        {
            _showFeedback(WolLockGuard.DefaultLockReason, true);
            return;
        }

        var currentlyZero = string.Equals(row.Property.CurrentValue.Trim(), "0", StringComparison.OrdinalIgnoreCase);
        var targetVal = currentlyZero ? "1" : "0";
        var cmd = CommandBuilder.BuildSetNicAdvancedProperty(
            row.AdapterName,
            row.RegistryKeyword,
            targetVal,
            row.Property.InterfaceDescription,
            row.Property.MediaType);

        if (!await _dialogService.ConfirmWriteCommandsAsync(
                $"{row.ActionLabel} {row.PropertyDisplayName}",
                $"Set '{row.RegistryKeyword}' on '{row.AdapterName}' from '{row.Property.CurrentValue}' to '{targetVal}':",
                [CommandBuilder.FormatForLog(cmd)],
                isStandardBlockOrUnblock: false,
                confirmButtonText: row.ActionLabel))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var setting = new ManagedSetting
        {
            SettingKey = row.SettingKey,
            Category = ManagedSettingCategory.NicAdvancedProperty,
            ScopeId = $"{row.AdapterName}|{row.RegistryKeyword}",
            DisplayName = $"{row.AdapterName} {row.RegistryKeyword}",
            OriginalValue = row.Property.StoredOriginalValue ?? row.Property.CurrentValue,
            DesiredValue = targetVal,
            LastObservedValue = row.Property.CurrentValue,
            IsLocked = false,
            IsManaged = true,
            UpdatedUtc = now
        };

        var res = await _settingService.UpsertAndApplySettingAsync(
            setting, targetVal, ChangeInitiator.User, now,
            readBackVerifier: VerifyNicValueAsync);
        await RefreshAsync();
        _showFeedback(res.Succeeded
            ? $"Set {row.AdapterName} {row.RegistryKeyword} = {targetVal}."
            : res.ErrorMessage ?? "Network adapter update failed.",
            !res.Succeeded);
    }

    [RelayCommand]
    private async Task RevertNicPropertyAsync(NicPropertyRowViewModel? row)
    {
        if (row is null || !row.CanRevert || string.IsNullOrWhiteSpace(row.Property.StoredOriginalValue)) return;

        var orig = row.Property.StoredOriginalValue;
        var cmd = CommandBuilder.BuildSetNicAdvancedProperty(
            row.AdapterName,
            row.RegistryKeyword,
            orig,
            row.Property.InterfaceDescription,
            row.Property.MediaType);

        if (!await _dialogService.ConfirmWriteCommandsAsync(
                $"Revert {row.PropertyDisplayName}",
                $"Restore stored original value ('{orig}') for {row.RegistryKeyword} on '{row.AdapterName}':",
                [CommandBuilder.FormatForLog(cmd)],
                isStandardBlockOrUnblock: false,
                confirmButtonText: "Revert"))
        {
            return;
        }

        var res = await _settingService.ApplySettingAsync(
            row.SettingKey, orig, ChangeInitiator.User, DateTimeOffset.UtcNow,
            readBackVerifier: VerifyNicValueAsync);
        await RefreshAsync();
        _showFeedback(res.Succeeded
            ? $"Reverted {row.AdapterName} {row.RegistryKeyword} to {orig}."
            : res.ErrorMessage ?? "Network adapter revert failed.",
            !res.Succeeded);
    }

    private async Task ExecutePlanBatchAsync(
        string dialogTitle,
        string dialogDesc,
        IReadOnlyList<(PowerPlanRowViewModel Row, bool IsAc, string Orig, ProcessCommand Cmd)> ops,
        Guid settingGuid,
        string policyDisplayName,
        string targetValue)
    {
        var previewLines = ops.Select(o => CommandBuilder.FormatForLog(o.Cmd)).ToList();
        previewLines.Add(CommandBuilder.FormatForLog(CommandBuilder.BuildActivateCurrentScheme()));

        if (!await _dialogService.ConfirmWriteCommandsAsync(
                dialogTitle,
                dialogDesc,
                previewLines,
                isStandardBlockOrUnblock: false,
                confirmButtonText: "Apply All"))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var succeeded = 0;
        var errors = new List<string>();
        var isAway = settingGuid == PowerBroadcastConstants.GuidAwayModePolicy;

        foreach (var (row, isAc, orig, _) in ops)
        {
            var key = isAway
                ? $"power.awaymode.{row.PlanGuid:N}.{(isAc ? "ac" : "dc")}"
                : $"power.rtcwake.{row.PlanGuid:N}.ac";

            var setting = new ManagedSetting
            {
                SettingKey = key,
                Category = ManagedSettingCategory.PowerPlanSetting,
                ScopeId = $"{row.PlanGuid:D}|{(isAc ? "AC" : "DC")}|{PowerBroadcastConstants.GuidSleepSubgroup:D}|{settingGuid:D}",
                DisplayName = $"{policyDisplayName} ({row.Name}, {(isAc ? "AC" : "DC")})",
                OriginalValue = orig,
                DesiredValue = targetValue,
                LastObservedValue = orig,
                IsManaged = true,
                UpdatedUtc = now
            };

            var res = await _settingService.UpsertAndApplySettingAsync(
                setting, targetValue, ChangeInitiator.User, now,
                readBackVerifier: VerifyPowerPlanValueAsync,
                skipActivate: true);
            if (res.Succeeded) succeeded++;
            else errors.Add(res.ErrorMessage ?? row.Name);
        }

        await _runner.RunAsync(CommandBuilder.BuildActivateCurrentScheme());
        await RefreshAsync();

        if (errors.Count > 0)
        {
            _showFeedback($"Applied {succeeded}/{ops.Count} settings; error: {errors[0]}", true);
        }
        else
        {
            _showFeedback($"Updated '{policyDisplayName}' across {DisplayFormatHelper.Pluralize(PowerPlans.Count, "power plan")}.", false);
        }
    }

    private Task<string?> VerifyPowerPlanValueAsync(ManagedSetting setting, CancellationToken ct)
    {
        if (!PowerSettingsDriftAnalyzer.TryParseScope(setting.ScopeId, out var planGuid, out var isAc, out var settingGuid))
        {
            return Task.FromResult<string?>(null);
        }

        var val = isAc
            ? _planValueReader.ReadAcValue(planGuid, PowerBroadcastConstants.GuidSleepSubgroup, settingGuid)
            : _planValueReader.ReadDcValue(planGuid, PowerBroadcastConstants.GuidSleepSubgroup, settingGuid);

        return Task.FromResult(val?.ToString());
    }

    private async Task<string?> VerifyDeviceWakeAsync(ManagedSetting setting, CancellationToken ct)
    {
        var res = await _runner.RunAsync(CommandBuilder.BuildQueryWakeArmedDevices(), ct).ConfigureAwait(false);
        if (!res.IsSuccess) return null;

        var armed = WindowsPowerSettingsInspector.ParseWakeArmedDevices(res.StandardOutput);
        return armed.Any(d => string.Equals(d.Trim(), setting.ScopeId.Trim(), StringComparison.OrdinalIgnoreCase))
            ? "armed"
            : "disabled";
    }

    private async Task<string?> VerifyNicValueAsync(ManagedSetting setting, CancellationToken ct)
    {
        var parts = setting.ScopeId.Split('|', 2);
        if (parts.Length != 2) return null;

        var items = await WindowsPowerSettingsInspector
            .QueryNicWakePropertiesWithFallbackAsync(_runner, ct)
            .ConfigureAwait(false);
        if (items is null) return null;
        var match = items.FirstOrDefault(n =>
            string.Equals(n.RegistryKeyword.Trim(), parts[1].Trim(), StringComparison.OrdinalIgnoreCase)
            && (string.Equals(n.AdapterName, parts[0], StringComparison.OrdinalIgnoreCase)
                || string.Equals(n.InterfaceDescription, parts[0], StringComparison.OrdinalIgnoreCase)
                || n.AdapterName.Contains(parts[0], StringComparison.OrdinalIgnoreCase)
                || n.InterfaceDescription.Contains(parts[0], StringComparison.OrdinalIgnoreCase)));

        return match?.CurrentValue;
    }

    private static ManagedSetting? FindPlanSetting(
        IReadOnlyList<ManagedSetting> settings,
        Guid planGuid,
        bool isAc,
        Guid settingGuid) =>
        settings.FirstOrDefault(s =>
            PowerSettingsDriftAnalyzer.TryParseScope(s.ScopeId, out var pg, out var ac, out var sg)
            && pg == planGuid
            && ac == isAc
            && sg == settingGuid);

    private static bool HasRevertibleOriginal(ManagedSetting? setting, uint? liveValue)
    {
        if (setting is null || liveValue is null || !uint.TryParse(setting.OriginalValue.Trim(), out var orig))
        {
            return false;
        }
        return orig != liveValue.Value;
    }
}
