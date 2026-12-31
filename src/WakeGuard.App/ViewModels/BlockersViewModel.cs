using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WakeGuard.App.Services;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.ViewModels;

public sealed class BlockerEntityRowViewModel : ObservableObject
{
    public required RequestEntity Entity { get; set; }
    public long Id => Entity.Id;
    public CallerType CallerType => Entity.CallerType;
    public string CallerTypeText => Entity.CallerType.ToPowerCfgToken();
    public string CallerTypeLabel => Entity.CallerType switch
    {
        CallerType.Process => "Process",
        CallerType.Driver => "Driver",
        CallerType.Service => "Service",
        _ => CallerTypeText
    };
    public string CanonicalName => Entity.CanonicalName;
    public string DisplayName => FormatCleanCallerName(Entity.CanonicalName);
    public string CanonicalKey => Entity.CanonicalKey;
    public EntityStatus Status => Entity.Status;
    public bool IsDrifted => Entity.IsDrifted;
    public bool IsExternal => Entity.Status == EntityStatus.External;
    public bool HasActiveTempMitigation { get; set; }
    public DateTimeOffset? TempMitigationExpiresUtc { get; set; }
    public bool IsHeuristicAlwaysAllowed { get; set; }
    public bool ShowClearAlwaysAllow => Entity.Status == EntityStatus.Allowed || IsHeuristicAlwaysAllowed;
    public bool ShowUnblock => (Entity.Status == EntityStatus.Blocked && !Entity.IsDrifted) || Entity.Status == EntityStatus.External;
    public string StatusBadgeText => Entity.IsDrifted
        ? "Drifted"
        : HasActiveTempMitigation && Entity.Status != EntityStatus.Blocked
            ? "Temp Overridden"
            : IsHeuristicAlwaysAllowed && Entity.Status != EntityStatus.Blocked
                ? "Always Allowed"
                : Entity.Status switch
                {
                    EntityStatus.Blocked => "Overridden",
                    EntityStatus.External => "Overridden (OS)",
                    EntityStatus.Unblocked => "Allowed",
                    EntityStatus.Allowed => "Always Allowed",
                    _ => Entity.Status.ToString()
                };
    public string StatusToolTip => HasActiveTempMitigation && Entity.Status != EntityStatus.Blocked
        ? TempMitigationExpiresUtc is { } exp
            ? $"Temporarily overridden by Heuristic Auto-Sleep until {DisplayFormatHelper.FormatLocalTimestamp(exp)}."
            : "Temporarily overridden by Heuristic Auto-Sleep."
        : IsHeuristicAlwaysAllowed && Entity.Status != EntityStatus.Blocked
            ? "Pinned Always Allowed — Heuristic will never auto-ignore this caller's power lock."
            : PlainEnglishTooltips.ExplainEntityStatus(Entity.Status, Entity.IsDrifted);
    // Muted neutral styling for overridden states (reserve bright green for active/clear)
    public bool IsStatusOk => false;
    public bool IsStatusWarn => Entity.IsDrifted || Entity.Status == EntityStatus.External;
    public bool IsStatusAccent => (Entity.Status == EntityStatus.Allowed || IsHeuristicAlwaysAllowed) && !HasActiveTempMitigation && Entity.Status != EntityStatus.Blocked;

    public static string FormatCleanCallerName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }
        var trimmed = raw.Trim();
        // Preserve trailing service suffix like " (defragsvc)"
        var suffix = string.Empty;
        if (trimmed.EndsWith(')'))
        {
            var openIdx = trimmed.LastIndexOf(" (", StringComparison.Ordinal);
            if (openIdx > 0 && (trimmed[..openIdx].Contains('\\') || trimmed[..openIdx].Contains('/')))
            {
                suffix = trimmed[openIdx..];
                trimmed = trimmed[..openIdx].Trim();
            }
        }
        var lastSep = trimmed.LastIndexOfAny(['\\', '/']);
        if (lastSep >= 0 && lastSep + 1 < trimmed.Length)
        {
            return trimmed[(lastSep + 1)..] + suffix;
        }
        return trimmed + suffix;
    }
    public string ToggleLabel => ShowUnblock ? "Restore" : "Override";
    public string ActionToolTip => ShowUnblock
        ? "Remove the Windows override for this item (keeps historical logs)."
        : "Apply a Windows override so this item cannot keep your display or PC awake.";
    public bool IsBlocked => Entity.Status == EntityStatus.Blocked;
    public bool HasDriverHardwareIdDrift { get; set; }
    public string? NewDriverHardwareRawName { get; set; }
    public bool HasDisplayViolation { get; set; }
    public bool HasSleepViolation { get; set; }
    public DateTimeOffset LastOccurrenceUtc =>
        Entity.LastSeenUtc != default
            ? Entity.LastSeenUtc
            : (Entity.LastViolationUtc ?? Entity.DateAddedUtc);
    public string LastOccurrenceText => DisplayFormatHelper.FormatLocalTimestamp(LastOccurrenceUtc);
    public string LastSeenToolTip =>
        Entity.LastViolationUtc is { } lv
            ? $"Last seen: {DisplayFormatHelper.FormatLocalTimestamp(LastOccurrenceUtc)}\nLast timeout violation: {DisplayFormatHelper.FormatLocalTimestamp(lv)}"
            : $"Last seen: {DisplayFormatHelper.FormatLocalTimestamp(LastOccurrenceUtc)}";
    public int TotalViolations => Entity.TotalViolationCount;
    public PowerRequestTypeFlags EffectiveFlags =>
        Entity.DesiredOverrideTypes != PowerRequestTypeFlags.None
            ? Entity.DesiredOverrideTypes
            : Entity.LastObservedOverrideTypes != PowerRequestTypeFlags.None
                ? Entity.LastObservedOverrideTypes
                : Entity.ObservedRequestTypes;
    public IReadOnlyList<string> RequestTypeBadges => FormatRequestTypeBadges(EffectiveFlags);
    public bool HasRequestTypeBadges => RequestTypeBadges.Count > 0;
    public string RequestTypesText =>
        EffectiveFlags == PowerRequestTypeFlags.None
            ? "—"
            : PowerRequestTypeHelper.FormatFlags(EffectiveFlags).Replace(",", ", ");

    public static IReadOnlyList<string> FormatRequestTypeBadges(PowerRequestTypeFlags flags) =>
        flags == PowerRequestTypeFlags.None
            ? []
            : PowerRequestTypeHelper.FormatFlags(flags)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    public string RequestTypesToolTip => PlainEnglishTooltips.ExplainRequestFlags(EffectiveFlags);
    public string? ResolvedPath => Entity.ResolvedPath;
    public bool HasResolvedPath => !string.IsNullOrWhiteSpace(Entity.ResolvedPath);
    public string NameToolTip => HasResolvedPath
        ? $"{DisplayName}\n{ResolvedPath}"
        : !string.Equals(DisplayName, CanonicalName, StringComparison.Ordinal)
            ? $"{DisplayName}\n{CanonicalName}"
            : CanonicalName;
    public bool IsProcess => Entity.CallerType == CallerType.Process;
    public Bitmap? ExeIcon => IsProcess ? ShellIconHelper.GetSmallExeIcon(Entity.ResolvedPath) : null;

    /// <summary>Takes fresh data from a reload while keeping this row (and its controls and tooltips) alive.</summary>
    public void UpdateFrom(BlockerEntityRowViewModel fresh)
    {
        Entity = fresh.Entity;
        HasDriverHardwareIdDrift = fresh.HasDriverHardwareIdDrift;
        NewDriverHardwareRawName = fresh.NewDriverHardwareRawName;
        HasDisplayViolation = fresh.HasDisplayViolation;
        HasSleepViolation = fresh.HasSleepViolation;
        HasActiveTempMitigation = fresh.HasActiveTempMitigation;
        TempMitigationExpiresUtc = fresh.TempMitigationExpiresUtc;
        IsHeuristicAlwaysAllowed = fresh.IsHeuristicAlwaysAllowed;
        OnPropertyChanged(string.Empty);
    }
}

public sealed class EntityViolationHistoryItem
{
    public required string TimestampText { get; init; }
    public required string KindText { get; init; }
    public required string DurationText { get; init; }
    public required string PlanName { get; init; }
    public required string RequestTypes { get; init; }
    public string? Reason { get; init; }
    public bool HasReason => !string.IsNullOrWhiteSpace(Reason);
    public string? AudioSessionsSummary { get; init; }
    public bool HasAudioSummary => !string.IsNullOrWhiteSpace(AudioSessionsSummary);
}

public sealed class EntityChangeHistoryItem
{
    public required string TimestampText { get; init; }
    public required string ActionText { get; init; }
    public required string TransitionText { get; init; }
    public required string InitiatorText { get; init; }
    public required bool Succeeded { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed partial class BlockersViewModel : ObservableObject
{
    private readonly WakeGuardStore _store;
    private readonly OverrideManagementService _overrideService;
    private readonly MonitoringService _monitoring;
    private readonly DialogService _dialogService;
    private readonly Action<string?, bool> _notifyFeedback;
    private readonly Func<IReadOnlyList<TemporaryMitigationRecord>>? _getActiveMitigations;
    private readonly Func<IReadOnlySet<string>>? _getAlwaysAllowedKeys;
    private readonly Func<string, Task<bool>>? _restoreAlwaysAllowed;
    private readonly Action? _onCrossViewMutated;
    private readonly Func<IReadOnlyList<TemporaryMitigationRecord>>? _getActiveTemporaryMitigations;
    private readonly Func<string, Task<bool>>? _probeMitigationNow;
    private readonly Func<string, Task<bool>>? _alwaysAllowMitigation;
    private readonly Func<string, Task<bool>>? _undoMitigation;
    private readonly InlineConfirmCoordinator _inlineConfirm = new();

    private List<BlockerEntityRowViewModel> _allRows = [];
    private IReadOnlyDictionary<long, DriverHardwareIdDrift> _activeDrifts = new Dictionary<long, DriverHardwareIdDrift>();
    private static readonly TimeSpan PollReloadInterval = TimeSpan.FromSeconds(15);
    private DateTimeOffset _lastPollReloadUtc = DateTimeOffset.MinValue;

    public InlineConfirmCoordinator InlineConfirm => _inlineConfirm;

    public BlockersViewModel(
        WakeGuardStore store,
        OverrideManagementService overrideService,
        MonitoringService monitoring,
        DialogService dialogService,
        Action<string?, bool> notifyFeedback,
        Func<IReadOnlyList<TemporaryMitigationRecord>>? getActiveMitigations = null,
        Func<IReadOnlySet<string>>? getAlwaysAllowedKeys = null,
        Func<string, Task<bool>>? restoreAlwaysAllowed = null,
        Action? onCrossViewMutated = null,
        Func<IReadOnlyList<TemporaryMitigationRecord>>? getActiveTemporaryMitigations = null,
        Func<string, Task<bool>>? probeMitigationNow = null,
        Func<string, Task<bool>>? alwaysAllowMitigation = null,
        Func<string, Task<bool>>? undoMitigation = null)
    {
        _store = store;
        _overrideService = overrideService;
        _monitoring = monitoring;
        _dialogService = dialogService;
        _notifyFeedback = notifyFeedback;
        _getActiveMitigations = getActiveMitigations;
        _getAlwaysAllowedKeys = getAlwaysAllowedKeys;
        _restoreAlwaysAllowed = restoreAlwaysAllowed;
        _onCrossViewMutated = onCrossViewMutated;
        _getActiveTemporaryMitigations = getActiveTemporaryMitigations;
        _probeMitigationNow = probeMitigationNow;
        _alwaysAllowMitigation = alwaysAllowMitigation;
        _undoMitigation = undoMitigation;

        _inlineConfirm.ArmedKeyChanged += (_, _) =>
        {
            foreach (var r in ActiveMitigations) r.RefreshConfirmState();
        };

        ReloadFromStore();
    }

    public ObservableCollection<BlockerEntityRowViewModel> FilteredEntities { get; } = [];
    public ObservableCollection<HeuristicMitigationRowViewModel> ActiveMitigations { get; } = [];
    public ObservableCollection<RequestEntityInstance> SelectedInstances { get; } = [];
    public ObservableCollection<EntityViolationHistoryItem> SelectedViolations { get; } = [];
    public ObservableCollection<EntityChangeHistoryItem> SelectedChangeLog { get; } = [];

    public IReadOnlyList<string> StatusFilterOptions { get; } =
        ["All", "Overridden", "Allowed", "Always Allowed", "Drifted", "Overridden (OS)"];

    public IReadOnlyList<string> DateFilterOptions { get; } =
        ["All Time", "Last 24 Hours", "Last 7 Days", "Last 30 Days"];

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _selectedStatusFilter = "All";
    [ObservableProperty] private string _selectedDateFilter = "All Time";
    [ObservableProperty] private BlockerEntityRowViewModel? _selectedRow;
    [ObservableProperty] private string _selectedNoteDraft = string.Empty;
    [ObservableProperty] private string _selectedDateAddedText = string.Empty;
    [ObservableProperty] private string _selectedResolvedPath = string.Empty;
    [ObservableProperty] private bool _isDetailPanelVisible;
    [ObservableProperty] private bool _hasNoViolations = true;
    [ObservableProperty] private bool _hasNoChangeLog = true;
    [ObservableProperty] private bool _hasActiveMitigations;
    [ObservableProperty] private string _selectedTechnicalDetails = string.Empty;

    public string DetailPanelToggleLabel => IsDetailPanelVisible ? "Hide Details" : "Details";

    public void DisarmInlineConfirm() => _inlineConfirm.Disarm();

    public void RefreshActiveMitigations()
    {
        var items = (_getActiveTemporaryMitigations ?? _getActiveMitigations)?.Invoke() ?? [];
        CollectionSync.Sync(
            ActiveMitigations, items,
            m => m.MitigationId, r => r.MitigationId,
            m => new HeuristicMitigationRowViewModel(_inlineConfirm) { Record = m },
            (r, m) => r.Record = m);
        HasActiveMitigations = ActiveMitigations.Count > 0;
    }

    [RelayCommand]
    private async Task ProbeMitigationNowAsync(string? mitigationId)
    {
        if (string.IsNullOrWhiteSpace(mitigationId) || _probeMitigationNow is null) return;
        _inlineConfirm.Disarm();
        if (await _probeMitigationNow(mitigationId))
        {
            ReloadFromStore();
            _onCrossViewMutated?.Invoke();
            _notifyFeedback("Started manual re-check for this target.", false);
        }
    }

    [RelayCommand]
    private async Task AlwaysAllowMitigationAsync(string? mitigationId)
    {
        if (string.IsNullOrWhiteSpace(mitigationId) || _alwaysAllowMitigation is null) return;
        if (!_inlineConfirm.ArmOrConfirm($"mit-allow:{mitigationId}")) return;
        if (await _alwaysAllowMitigation(mitigationId))
        {
            ReloadFromStore();
            _onCrossViewMutated?.Invoke();
            _notifyFeedback("Marked target Always Allowed; Heuristic will no longer auto-ignore it.", false);
        }
    }

    [RelayCommand]
    private async Task UndoMitigationAsync(string? mitigationId)
    {
        if (string.IsNullOrWhiteSpace(mitigationId) || _undoMitigation is null) return;
        if (!_inlineConfirm.ArmOrConfirm($"mit-undo:{mitigationId}")) return;
        if (await _undoMitigation(mitigationId))
        {
            ReloadFromStore();
            _onCrossViewMutated?.Invoke();
            _notifyFeedback("Reverted temporary mitigation and restored prior behavior.", false);
        }
    }

    partial void OnSearchTextChanged(string value) => ApplyFilters();
    partial void OnSelectedStatusFilterChanged(string value) => ApplyFilters();
    partial void OnSelectedDateFilterChanged(string value) => ApplyFilters();
    partial void OnSelectedRowChanged(BlockerEntityRowViewModel? value) => LoadDetailPanel(value);

    partial void OnIsDetailPanelVisibleChanged(bool value) =>
        OnPropertyChanged(nameof(DetailPanelToggleLabel));

    [RelayCommand]
    private void ToggleDetailPanel() => IsDetailPanelVisible = !IsDetailPanelVisible;

    [RelayCommand]
    private void CloseDetailPanel() => IsDetailPanelVisible = false;

    [RelayCommand]
    private async Task CopyTechnicalDetailsAsync()
    {
        if (!string.IsNullOrWhiteSpace(SelectedTechnicalDetails)
            && await _dialogService.CopyToClipboardAsync(SelectedTechnicalDetails))
        {
            _notifyFeedback("Copied blocker technical details to clipboard.", false);
        }
    }

    public void UpdateActiveDrifts(IReadOnlyList<DriverHardwareIdDrift> drifts)
    {
        var next = drifts.ToDictionary(d => d.EntityId);
        var driftsChanged = next.Count != _activeDrifts.Count || next.Keys.Any(id => !_activeDrifts.ContainsKey(id));
        _activeDrifts = next;

        // Called on every poll. Reloading reads every entity and up to 1000 violations on the UI thread,
        // so between drift changes only pick up new data every so often.
        var now = DateTimeOffset.UtcNow;
        if (!driftsChanged && now - _lastPollReloadUtc < PollReloadInterval)
        {
            return;
        }

        _lastPollReloadUtc = now;
        ReloadFromStore(refreshSelectedDetails: false);
    }

    /// <param name="refreshSelectedDetails">
    /// Reload the detail panel of the selected row even though the selection did not change. Background
    /// refreshes pass false so the panel (and any tooltip in it) is not rebuilt every poll.
    /// </param>
    public void ReloadFromStore(bool refreshSelectedDetails = true)
    {
        var previousSelectedId = SelectedRow?.Id;
        var entities = _store.GetEntitiesOrdered(includeInstances: true);

        var violations = _store.GetAllViolations(limit: 1000);
        var badgeMap = new Dictionary<long, (bool HasDisplay, bool HasSleep)>();
        foreach (var v in violations)
        {
            var isDisp = v.ViolationType is ViolationType.DisplayBlocked or ViolationType.DisplayFailedNoRequest;
            var isSlp = v.ViolationType is ViolationType.SleepBlocked or ViolationType.SleepFailedNoRequest;
            foreach (var c in v.Culprits)
            {
                badgeMap.TryGetValue(c.EntityId, out var cur);
                badgeMap[c.EntityId] = (cur.HasDisplay || isDisp, cur.HasSleep || isSlp);
            }
        }

        var activeMitigations = _getActiveMitigations?.Invoke() ?? [];
        var alwaysAllowedKeys = _getAlwaysAllowedKeys?.Invoke();
        RefreshActiveMitigations();
        _allRows = entities
            .Select(e =>
            {
                badgeMap.TryGetValue(e.Id, out var badges);
                _activeDrifts.TryGetValue(e.Id, out var hwDrift);
                var mit = activeMitigations.FirstOrDefault(m =>
                    string.Equals(m.CanonicalKey, e.CanonicalKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(m.TargetName, e.CanonicalName, StringComparison.OrdinalIgnoreCase));
                var cleanName = BlockerEntityRowViewModel.FormatCleanCallerName(e.CanonicalName);
                var isAlways = e.Status == EntityStatus.Allowed
                    || (alwaysAllowedKeys is not null && (
                        alwaysAllowedKeys.Contains(e.CanonicalKey)
                        || alwaysAllowedKeys.Contains(e.CanonicalName)
                        || alwaysAllowedKeys.Contains(cleanName)));
                return new BlockerEntityRowViewModel
                {
                    Entity = e,
                    HasDisplayViolation = badges.HasDisplay || (e.ObservedRequestTypes & PowerRequestTypeFlags.Display) != 0,
                    HasSleepViolation = badges.HasSleep || (e.ObservedRequestTypes & (PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode | PowerRequestTypeFlags.Execution)) != 0,
                    HasDriverHardwareIdDrift = hwDrift is not null,
                    NewDriverHardwareRawName = hwDrift?.NewBlockingRawNames.FirstOrDefault(),
                    HasActiveTempMitigation = mit is not null,
                    TempMitigationExpiresUtc = mit?.ExpiresUtc,
                    IsHeuristicAlwaysAllowed = isAlways
                };
            })
            .OrderByDescending(r => r.LastOccurrenceUtc)
            .ThenByDescending(r => r.Id)
            .ToList();

        ApplyFilters();

        var selectionBefore = SelectedRow;
        if (previousSelectedId is { } prevId)
        {
            SelectedRow = FilteredEntities.FirstOrDefault(r => r.Id == prevId)
                          ?? FilteredEntities.FirstOrDefault();
        }
        else if (SelectedRow is null && FilteredEntities.Count > 0)
        {
            SelectedRow = FilteredEntities[0];
        }

        // Rows are updated in place, so the selection often keeps the same instance and the change
        // handler does not fire; reload the panel ourselves after an explicit refresh.
        if (refreshSelectedDetails && SelectedRow is not null && ReferenceEquals(SelectedRow, selectionBefore))
        {
            LoadDetailPanel(SelectedRow);
        }
    }

    private void ApplyFilters()
    {
        var cutoff = SelectedDateFilter switch
        {
            "Last 24 Hours" => DateTimeOffset.UtcNow.AddHours(-24),
            "Last 7 Days" => DateTimeOffset.UtcNow.AddDays(-7),
            "Last 30 Days" => DateTimeOffset.UtcNow.AddDays(-30),
            _ => (DateTimeOffset?)null
        };

        var filtered = new List<BlockerEntityRowViewModel>(_allRows.Count);
        foreach (var row in _allRows)
        {
            if (!string.IsNullOrWhiteSpace(SearchText))
            {
                var q = SearchText.Trim();
                var matches = row.CanonicalName.Contains(q, StringComparison.OrdinalIgnoreCase)
                              || (row.Entity.UserNote?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                              || (row.ResolvedPath?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                              || row.Entity.Instances.Any(i => i.RawCallerName.Contains(q, StringComparison.OrdinalIgnoreCase));
                if (!matches)
                {
                    continue;
                }
            }

            if (SelectedStatusFilter != "All")
            {
                var statusMatch = SelectedStatusFilter switch
                {
                    "Drifted" => row.IsDrifted,
                    "Overridden" or "Blocked" => row.Status == EntityStatus.Blocked || row.HasActiveTempMitigation,
                    "Allowed" or "Unblocked" => row.Status == EntityStatus.Unblocked,
                    "Always Allowed" => row.Status == EntityStatus.Allowed || row.IsHeuristicAlwaysAllowed,
                    "Overridden (OS)" or "External" => row.Status == EntityStatus.External,
                    _ => true
                };
                if (!statusMatch)
                {
                    continue;
                }
            }

            if (cutoff is { } minUtc && row.LastOccurrenceUtc < minUtc)
            {
                continue;
            }

            filtered.Add(row);
        }

        CollectionSync.Sync(
            FilteredEntities,
            filtered,
            r => r.Id.ToString(CultureInfo.InvariantCulture),
            r => r.Id.ToString(CultureInfo.InvariantCulture),
            r => r,
            (existing, fresh) =>
            {
                if (!ReferenceEquals(existing, fresh))
                {
                    existing.UpdateFrom(fresh);
                }
            });
    }

    private void LoadDetailPanel(BlockerEntityRowViewModel? row)
    {
        SelectedInstances.Clear();
        SelectedViolations.Clear();
        SelectedChangeLog.Clear();

        if (row is null)
        {
            SelectedNoteDraft = string.Empty;
            SelectedDateAddedText = string.Empty;
            SelectedResolvedPath = string.Empty;
            SelectedTechnicalDetails = string.Empty;
            HasNoViolations = true;
            HasNoChangeLog = true;
            return;
        }

        SelectedNoteDraft = row.Entity.UserNote ?? string.Empty;
        SelectedDateAddedText = DisplayFormatHelper.FormatLocalTimestamp(row.Entity.DateAddedUtc);
        SelectedResolvedPath = row.Entity.ResolvedPath ?? string.Empty;

        var rawTarget = ResolvePrimaryRawName(row.Entity);
        var effectiveOverridable = PowerRequestTypeHelper.FilterOverridable(row.EffectiveFlags);
        var setCmd = effectiveOverridable != PowerRequestTypeFlags.None
            ? CommandBuilder.FormatForLog(CommandBuilder.BuildSetOverride(row.CallerType, rawTarget, effectiveOverridable))
            : $"powercfg /requestsoverride {row.CallerTypeText} \"{rawTarget}\" <DISPLAY|SYSTEM|AWAYMODE|EXECUTION>";
        var remCmd = CommandBuilder.FormatForLog(CommandBuilder.BuildRemoveOverride(row.CallerType, rawTarget));
        var regPath = PlainEnglishTooltips.BuildRegistryCrossCheckPath(row.CallerType);

        SelectedTechnicalDetails =
            $"Entity ID:      #{row.Id}\n" +
            $"Canonical Key:  {row.CanonicalKey}\n" +
            $"Managed:        {row.Entity.IsManaged} · Drifted: {row.IsDrifted}\n" +
            $"Desired Types:  {(row.Entity.DesiredOverrideTypes == PowerRequestTypeFlags.None ? "None" : PowerRequestTypeHelper.FormatFlags(row.Entity.DesiredOverrideTypes))}\n" +
            $"Observed Ovrd:  {(row.Entity.LastObservedOverrideTypes == PowerRequestTypeFlags.None ? "None" : PowerRequestTypeHelper.FormatFlags(row.Entity.LastObservedOverrideTypes))}\n" +
            $"Registry Key:   {regPath}\n" +
            $"Apply Command:  {setCmd}\n" +
            $"Remove Command: {remCmd}";

        foreach (var inst in row.Entity.Instances)
        {
            SelectedInstances.Add(inst);
        }

        foreach (var v in _store.GetViolationsForEntity(row.Id))
        {
            var culprit = v.Culprits.FirstOrDefault();
            var kind = v.ViolationType is ViolationType.DisplayBlocked or ViolationType.DisplayFailedNoRequest
                ? "Display Off Blocked"
                : "System Sleep Blocked";

            SelectedViolations.Add(new EntityViolationHistoryItem
            {
                TimestampText = DisplayFormatHelper.FormatLocalTimestamp(v.StartedUtc),
                KindText = kind,
                DurationText = $"+{v.DurationOverTimeoutSec}s over {v.ConfiguredTimeoutSec}s",
                PlanName = v.ActivePlanName,
                RequestTypes = culprit is not null
                    ? PowerRequestTypeHelper.FormatFlags(culprit.RequestTypes).Replace(",", ", ")
                    : "—",
                Reason = culprit?.Reason,
                AudioSessionsSummary = culprit?.AudioSessionsSummary
            });
        }

        foreach (var log in _store.GetChangeLogForEntity(row.Id)
                     .OrderByDescending(l => l.TimestampUtc)
                     .ThenByDescending(l => l.Id))
        {
            var prev = string.IsNullOrWhiteSpace(log.PreviousValue) ? "none" : log.PreviousValue;
            var next = string.IsNullOrWhiteSpace(log.NewValue) ? "none" : log.NewValue;
            SelectedChangeLog.Add(new EntityChangeHistoryItem
            {
                TimestampText = DisplayFormatHelper.FormatLocalTimestamp(log.TimestampUtc),
                ActionText = log.ActionType.ToString(),
                TransitionText = $"{prev} → {next}",
                InitiatorText = log.Initiator.ToString(),
                Succeeded = log.Succeeded,
                ErrorMessage = log.ErrorMessage
            });
        }

        HasNoViolations = SelectedViolations.Count == 0;
        HasNoChangeLog = SelectedChangeLog.Count == 0;
    }

    [RelayCommand]
    private async Task ToggleEntityAsync(BlockerEntityRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;

        try
        {
            if (row.ShowUnblock)
            {
                var rawTarget = ResolvePrimaryRawName(row.Entity);
                var cmd = CommandBuilder.BuildRemoveOverride(row.CallerType, rawTarget);
                if (!await _dialogService.ConfirmWriteCommandsAsync(
                        $"Restore {row.CanonicalName}",
                        "Remove Windows power request override while preserving historical records:",
                        [CommandBuilder.FormatForLog(cmd)],
                        isStandardBlockOrUnblock: true,
                        isExternalOverride: row.IsExternal))
                {
                    return;
                }

                var res = await _overrideService.UnblockAsync(row.Id, ChangeInitiator.User, now);
                if (!res.Succeeded)
                {
                    _notifyFeedback(res.ErrorMessage ?? "Restore failed.", true);
                    return;
                }
                _notifyFeedback($"Verified override removed for {row.CanonicalName}.", false);
            }
            else
            {
                var flags = PowerRequestTypeHelper.FilterOverridable(
                    row.Entity.DesiredOverrideTypes != PowerRequestTypeFlags.None
                        ? row.Entity.DesiredOverrideTypes
                        : row.Entity.ObservedRequestTypes);

                if (flags == PowerRequestTypeFlags.None)
                {
                    var picked = await _dialogService.PromptEditRequestTypesAsync(
                        $"Select override types for {row.CanonicalName}",
                        PowerRequestTypeFlags.System);
                    if (picked is null)
                    {
                        return;
                    }
                    flags = picked.Value;
                }

                var rawTarget = ResolvePrimaryRawName(row.Entity);
                var cmd = CommandBuilder.BuildSetOverride(row.CallerType, rawTarget, flags);
                if (!await _dialogService.ConfirmWriteCommandsAsync(
                        $"Override {row.CanonicalName}",
                        "Apply Windows power request override:",
                        [CommandBuilder.FormatForLog(cmd)],
                        isStandardBlockOrUnblock: true))
                {
                    return;
                }

                var res = await _overrideService.BlockAsync(row.Id, flags, ChangeInitiator.User, now);
                if (!res.Succeeded)
                {
                    _notifyFeedback(res.ErrorMessage ?? "Override failed.", true);
                    return;
                }
                _notifyFeedback($"Verified override active for {row.CanonicalName} ({PowerRequestTypeHelper.FormatFlags(flags)}).", false);
            }

            ReloadFromStore();
            await _monitoring.TriggerRefreshAsync(forceOverrideRefresh: true);
        }
        catch (Exception ex)
        {
            _notifyFeedback($"Failed to toggle override: {ex.Message}", true);
        }
    }

    [RelayCommand]
    private void AdoptExternal(BlockerEntityRowViewModel? row)
    {
        if (row is null || !row.IsExternal)
        {
            return;
        }

        try
        {
            var res = _overrideService.AdoptExternalAsManaged(row.Id, ChangeInitiator.User, DateTimeOffset.UtcNow);
            if (!res.Succeeded)
            {
                _notifyFeedback(res.ErrorMessage ?? "Failed to adopt external override.", true);
                return;
            }

            _notifyFeedback($"Adopted '{row.CanonicalName}' as a WakeGuard-managed Overridden entry.", false);
            ReloadFromStore();
        }
        catch (Exception ex)
        {
            _notifyFeedback($"Failed to adopt override: {ex.Message}", true);
        }
    }

    [RelayCommand]
    private async Task EditRequestTypesAsync(BlockerEntityRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        var preChecked = PowerRequestTypeHelper.FilterOverridable(
            row.Entity.DesiredOverrideTypes | row.Entity.ObservedRequestTypes | row.Entity.LastObservedOverrideTypes);

        var selected = await _dialogService.PromptEditRequestTypesAsync(
            $"{row.CallerTypeText}: {row.CanonicalName}",
            preChecked == PowerRequestTypeFlags.None ? PowerRequestTypeFlags.System : preChecked);
        if (selected is null)
        {
            return;
        }

        var rawTarget = ResolvePrimaryRawName(row.Entity);
        var cmd = CommandBuilder.BuildSetOverride(row.CallerType, rawTarget, selected.Value);
        if (!await _dialogService.ConfirmWriteCommandsAsync(
                $"Update Override for {row.CanonicalName}",
                "Apply updated request types to Windows:",
                [CommandBuilder.FormatForLog(cmd)],
                isStandardBlockOrUnblock: true,
                isExternalOverride: row.IsExternal))
        {
            return;
        }

        var res = await _overrideService.BlockAsync(row.Id, selected.Value, ChangeInitiator.User, DateTimeOffset.UtcNow);
        if (!res.Succeeded)
        {
            _notifyFeedback(res.ErrorMessage ?? "Failed to update request types.", true);
            return;
        }

        _notifyFeedback($"Verified override updated for {row.CanonicalName} ({PowerRequestTypeHelper.FormatFlags(selected.Value)}).", false);
        ReloadFromStore();
        await _monitoring.TriggerRefreshAsync(forceOverrideRefresh: true);
    }

    [RelayCommand]
    private async Task ReapplyDriftedAsync(BlockerEntityRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        var flags = PowerRequestTypeHelper.FilterOverridable(row.Entity.DesiredOverrideTypes);
        if (flags == PowerRequestTypeFlags.None)
        {
            await EditRequestTypesAsync(row);
            return;
        }

        var rawTarget = ResolvePrimaryRawName(row.Entity);
        var cmd = CommandBuilder.BuildSetOverride(row.CallerType, rawTarget, flags);
        if (!await _dialogService.ConfirmWriteCommandsAsync(
                $"Re-apply Override for {row.CanonicalName}",
                "This managed override drifted or was removed externally. Re-apply it now?",
                [CommandBuilder.FormatForLog(cmd)],
                isStandardBlockOrUnblock: true))
        {
            return;
        }

        var res = await _overrideService.BlockAsync(row.Id, flags, ChangeInitiator.User, DateTimeOffset.UtcNow);
        if (!res.Succeeded)
        {
            _notifyFeedback(res.ErrorMessage ?? "Re-apply failed.", true);
            return;
        }

        _notifyFeedback($"Verified override re-applied for {row.CanonicalName}.", false);
        ReloadFromStore();
        await _monitoring.TriggerRefreshAsync(forceOverrideRefresh: true);
    }

    [RelayCommand]
    private async Task UpdateDriverBlockAsync(BlockerEntityRowViewModel? row)
    {
        if (row is null || row.NewDriverHardwareRawName is null)
        {
            return;
        }

        var flags = row.Entity.DesiredOverrideTypes != PowerRequestTypeFlags.None
            ? row.Entity.DesiredOverrideTypes
            : PowerRequestTypeFlags.System;

        var addCmd = CommandBuilder.BuildSetOverride(CallerType.Driver, row.NewDriverHardwareRawName, flags);
        if (!await _dialogService.ConfirmWriteCommandsAsync(
                $"Update Driver Block for {row.CanonicalName}",
                "Apply override to the newly detected hardware instance ID and remove stale IDs:",
                [CommandBuilder.FormatForLog(addCmd)],
                isStandardBlockOrUnblock: false))
        {
            return;
        }

        var res = await _overrideService.UpdateDriverBlockAsync(
            row.Id,
            row.NewDriverHardwareRawName,
            removeStaleIds: true,
            ChangeInitiator.User,
            DateTimeOffset.UtcNow);

        if (!res.Succeeded)
        {
            _notifyFeedback(res.ErrorMessage ?? "Update driver block failed.", true);
            return;
        }

        _notifyFeedback($"Driver override updated to new hardware ID for {row.CanonicalName}.", false);
        ReloadFromStore();
        await _monitoring.TriggerRefreshAsync(forceOverrideRefresh: true);
    }

    [RelayCommand]
    private async Task MarkAllowedAsync(BlockerEntityRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        if (row.IsBlocked || row.IsExternal)
        {
            var rawTarget = ResolvePrimaryRawName(row.Entity);
            var cmd = CommandBuilder.BuildRemoveOverride(row.CallerType, rawTarget);
            if (!await _dialogService.ConfirmWriteCommandsAsync(
                    $"Allow {row.CanonicalName}",
                    "Marking as Allowed will remove its active override and suppress future alerts:",
                    [CommandBuilder.FormatForLog(cmd)],
                    isStandardBlockOrUnblock: false,
                    isExternalOverride: row.IsExternal))
            {
                return;
            }
        }

        var res = await _overrideService.AllowAsync(row.Id, ChangeInitiator.User, DateTimeOffset.UtcNow);
        if (!res.Succeeded)
        {
            _notifyFeedback(res.ErrorMessage ?? "Allow failed.", true);
            return;
        }

        _notifyFeedback($"{row.CanonicalName} marked as Allowed.", false);
        ReloadFromStore();
        _onCrossViewMutated?.Invoke();
        await _monitoring.TriggerRefreshAsync(forceOverrideRefresh: true);
    }

    [RelayCommand]
    private async Task ClearAlwaysAllowAsync(BlockerEntityRowViewModel? row)
    {
        if (row is null || !row.ShowClearAlwaysAllow)
        {
            return;
        }

        if (_restoreAlwaysAllowed is not null)
        {
            await _restoreAlwaysAllowed(HeuristicBaselineTracker.BuildAlwaysAllowKey(row.CanonicalKey));
        }

        var fresh = _store.GetEntityByCanonicalKey(row.CanonicalKey, includeInstances: false);
        if (fresh is not null && fresh.Status == EntityStatus.Allowed)
        {
            fresh.Status = EntityStatus.Unblocked;
            fresh.IsManaged = false;
            _store.UpsertEntity(fresh);
            _store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                ActionType = ChangeActionType.EntityStatusChanged,
                EntityId = fresh.Id,
                SettingKey = $"restored:{HeuristicBaselineTracker.BuildAlwaysAllowKey(row.CanonicalKey)}",
                TargetDescription = $"Restored {row.DisplayName}",
                PreviousValue = "Always Allowed",
                NewValue = "Allowed",
                Succeeded = true,
                Initiator = ChangeInitiator.User
            });
        }

        _notifyFeedback($"Cleared Always Allowed for {row.DisplayName} — Heuristic resumed normal scoring.", false);
        ReloadFromStore();
        _onCrossViewMutated?.Invoke();
        await _monitoring.TriggerRefreshAsync(forceOverrideRefresh: true);
    }

    [RelayCommand]
    private async Task DeleteEntityAsync(BlockerEntityRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        var res = await _overrideService.DeleteEntityAsync(row.Id, ChangeInitiator.User, DateTimeOffset.UtcNow);
        if (!res.Deleted)
        {
            _notifyFeedback(res.ErrorMessage ?? "Cannot delete entity.", true);
            return;
        }

        _notifyFeedback($"Deleted '{row.CanonicalName}' from WakeGuard.", false);
        ReloadFromStore();
    }

    [RelayCommand]
    private async Task AddManualOverrideAsync()
    {
        var input = await _dialogService.PromptAddManualOverrideAsync();
        if (input is null)
        {
            return;
        }

        var cmd = CommandBuilder.BuildSetOverride(input.CallerType, input.ExactCallerName, input.Flags);
        if (!await _dialogService.ConfirmWriteCommandsAsync(
                "Add Manual Override",
                $"Apply override for {input.CallerType.ToPowerCfgToken()} '{input.ExactCallerName}':",
                [CommandBuilder.FormatForLog(cmd)],
                isStandardBlockOrUnblock: false))
        {
            return;
        }

        var res = await _overrideService.AddManualOverrideAsync(
            input.CallerType,
            input.ExactCallerName,
            input.Flags,
            input.Note,
            ChangeInitiator.User,
            DateTimeOffset.UtcNow);

        if (!res.Succeeded)
        {
            _notifyFeedback(res.ErrorMessage ?? "Failed to add manual override.", true);
            return;
        }

        _notifyFeedback($"Verified manual override added for {input.ExactCallerName}.", false);
        ReloadFromStore();
        await _monitoring.TriggerRefreshAsync(forceOverrideRefresh: true);
    }

    [RelayCommand]
    private void SaveSelectedNote()
    {
        if (SelectedRow is null)
        {
            return;
        }

        _store.UpdateEntityNote(SelectedRow.Id, SelectedNoteDraft, DateTimeOffset.UtcNow);
        _notifyFeedback($"Saved note for {SelectedRow.CanonicalName}.", false);
        ReloadFromStore();
    }

    [RelayCommand]
    private void OpenSelectedFileLocation()
    {
        if (SelectedRow?.ResolvedPath is null || !ShellIconHelper.OpenFileLocation(SelectedRow.ResolvedPath))
        {
            _notifyFeedback("Executable path is unavailable or could not be opened in Explorer.", true);
        }
    }

    [RelayCommand]
    private void OpenRowFileLocation(BlockerEntityRowViewModel? row)
    {
        if (row?.ResolvedPath is null || !ShellIconHelper.OpenFileLocation(row.ResolvedPath))
        {
            _notifyFeedback("Executable path is unavailable or could not be opened in Explorer.", true);
        }
    }

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        var path = await _dialogService.PickSaveFileAsync(
            "Export Blockers & Overrides to CSV",
            $"wakeguard_blockers_{DateTime.Now:yyyyMMdd_HHmm}.csv",
            "csv",
            "CSV files");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var csv = CsvExporter.ExportEntities(FilteredEntities.Select(r => r.Entity));
        await File.WriteAllTextAsync(path, csv);
        _notifyFeedback($"Exported {FilteredEntities.Count} row(s) to {Path.GetFileName(path)}.", false);
    }

    private static string ResolvePrimaryRawName(RequestEntity entity)
    {
        if (entity.CallerType != CallerType.Driver)
        {
            return entity.CanonicalName;
        }

        return entity.Instances.FirstOrDefault(i => i.IsOverrideActive)?.RawCallerName
               ?? entity.Instances.FirstOrDefault()?.RawCallerName
               ?? entity.CanonicalName;
    }
}
