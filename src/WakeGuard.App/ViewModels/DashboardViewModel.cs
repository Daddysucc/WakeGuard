using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WakeGuard.App.Controls;
using WakeGuard.App.Services;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.ViewModels;

public sealed class ActiveRequestRowViewModel : ActiveRequestRowViewModelLike
{
    public required CallerType CallerType { get; init; }
    public required string CallerTypeText { get; init; }
    public string CallerTypeLabel => CallerType switch
    {
        CallerType.Process => "Process",
        CallerType.Service => "Service",
        CallerType.Driver => "Driver",
        _ => CallerTypeText
    };
    public required string DisplayName { get; init; }
    /// <summary>The name Windows overrides are keyed on (DisplayName may be friendlier).</summary>
    public string? OverrideName { get; init; }
    public required string RawCallerName { get; init; }
    public required string CanonicalKey { get; init; }
    public required PowerRequestTypeFlags RequestFlags { get; init; }
    public required PowerRequestTypeFlags OverridableFlags { get; init; }
    public required string RequestTypesText { get; init; }
    public IReadOnlyList<string> RequestTypeBadges => string.IsNullOrWhiteSpace(RequestTypesText)
        ? []
        : RequestTypesText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    public required string RequestTypesToolTip { get; init; }
    public required string ReasonText { get; init; }
    /// <summary>The full explanation behind <see cref="ReasonText"/> (what it is, what it keeps on, what's happening).</summary>
    public string? ReasonToolTip { get; init; }
    public string? AudioAttributionText { get; init; }
    public AudioDriverAttribution? AudioAttribution { get; init; }
    public bool HasAudioAttribution => !string.IsNullOrWhiteSpace(AudioAttributionText);
    public required RequestClassification Classification { get; init; }
    public string StatusText => Classification switch
    {
        RequestClassification.Blocking => "Blocking",
        RequestClassification.WakeGuardHold => "WakeGuard hold",
        _ => "Ignored"
    };
    public string StatusToolTip => PlainEnglishTooltips.ExplainLiveClassification(Classification);
    public bool IsBlocking => Classification == RequestClassification.Blocking;
    public bool IsWakeGuardHold => Classification == RequestClassification.WakeGuardHold;
    public bool IsIgnored => Classification == RequestClassification.Ignored;
    public bool CanOverride => OverridableFlags != PowerRequestTypeFlags.None && !IsWakeGuardHold;
    public string ActionLabel => IsBlocking ? "Ignore" : "Unblock";
    public string ActionToolTip => IsBlocking
        ? "Add a Windows override so this request no longer prevents display-off or sleep."
        : "Remove the Windows override so this request takes effect again.";
    public bool IsProcess => CallerType == CallerType.Process;
    public string? ResolvedWin32Path { get; init; }
    public Bitmap? ExeIcon { get; init; }
    public string TooltipPath => string.IsNullOrWhiteSpace(ResolvedWin32Path)
        ? $"{DisplayName}\n{RawCallerName}"
        : $"{DisplayName}\n{ResolvedWin32Path}";
}

public sealed partial class DashboardViewModel : ObservableObject, IDisposable
{
    private readonly MonitoringService _monitoring;
    private readonly OverrideManagementService _overrideService;
    private readonly WakeGuardStore _store;
    private readonly DialogService _dialogService;
    private readonly SleepControlService _sleepControl;
    private readonly DayTimelineService _timelineService;
    private readonly Action _openTimelineAction;
    private readonly Action<string?, bool> _notifyFeedback;
    private readonly DispatcherTimer _countdownTimer;

    private LiveMonitorSnapshot? _latest;
    private IReadOnlyList<ParsedPowerOverride> _latestOverrides = [];
    private IReadOnlyList<TimelineBarSegment> _latestBarSegments = [];
    private bool _isUiActive = true;
    private int _lastProjectedMinute = -1;
    private DateOnly _lastProjectedDate;
    private bool _isLoadingCycle;
    private (DateOnly Date, IReadOnlyList<TimelineBarSegment> Segments) _yesterdaySegments = (default, []);
    private DateTimeOffset _lastSegmentsLoadUtc = DateTimeOffset.MinValue;

    public DashboardViewModel(
        MonitoringService monitoring,
        OverrideManagementService overrideService,
        WakeGuardStore store,
        DialogService dialogService,
        SleepControlService sleepControl,
        DayTimelineService timelineService,
        Action openTimelineAction,
        Action<string?, bool> notifyFeedback)
    {
        _monitoring = monitoring;
        _overrideService = overrideService;
        _store = store;
        _dialogService = dialogService;
        _sleepControl = sleepControl;
        _timelineService = timelineService;
        _openTimelineAction = openTimelineAction;
        _notifyFeedback = notifyFeedback;

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += (_, _) => OnUiSecondTick();
        _countdownTimer.Start();

        _sleepControl.StateChanged += (_, live) => Dispatcher.UIThread.Post(() => ApplySleepControlState(live));
        if (_sleepControl.LatestState is { } initialSleep)
        {
            ApplySleepControlState(initialSleep);
        }

        UpdateClockText(force: true);
        _ = RefreshHistoryAsync();
    }

    public ObservableCollection<ActiveRequestRowViewModel> ActiveRequests { get; } = [];

    /// <summary>What's happening right now, in plain words: who or what keeps the PC awake, what no longer counts, when it sleeps.</summary>
    public ObservableCollection<StatusItem> WhatsHappening { get; } = [];
    public bool HasWhatsHappening => WhatsHappening.Count > 0;

    private SleepControlLiveState? _latestLive;
    private string _ownHoldReason = "keeping the PC awake on purpose";

    [ObservableProperty] private string _statusBannerText = "Initializing WakeGuard...";
    [ObservableProperty] private string _statusSubtext = "Running initial Windows power request inspection";
    [ObservableProperty] private string _statusPillText = "Checking";
    [ObservableProperty] private TrayStatusColor _statusColor = TrayStatusColor.Gray;

    [ObservableProperty] private string _effectiveIdleText = "00:00";
    [ObservableProperty] private string _idleClampHint = string.Empty;
    [ObservableProperty] private string _activePlanText = "—";
    [ObservableProperty] private string _activePlanTooltip = "Active Windows power plan";
    [ObservableProperty] private string _displayCountdownText = "—";
    [ObservableProperty] private string _sleepCountdownText = "—";
    [ObservableProperty] private string _displayStateText = "On";
    [ObservableProperty] private string _lastWakeText = "Checking...";
    [ObservableProperty] private string _lastWakeShortText = "Checking...";
    [ObservableProperty] private string _lastWakeTooltip = "Last wake event details";
    [ObservableProperty] private string _lastUpdatedText = "—";

    [ObservableProperty] private string _clockText = DateTime.Now.ToString("HH:mm");
    [ObservableProperty] private AwakeHistoryData? _historyData;
    [ObservableProperty] private int _historyRangeHours = 24;
    [ObservableProperty] private string _headlineText = "Starting";
    [ObservableProperty] private string _headlineModeText = string.Empty;
    [ObservableProperty] private string _headlineDetailText = "Reading Windows power requests...";
    [ObservableProperty] private string _planChipText = "—";

    [ObservableProperty] private SleepControlMode _currentMode = SleepControlMode.MonitorOnly;
    [ObservableProperty] private int? _activeKeepAwakePresetMinutes;
    [ObservableProperty] private string? _manualOverrideNotice;

    [ObservableProperty] private ActiveRequestRowViewModel? _selectedRequest;
    [ObservableProperty] private bool _isDetailPanelVisible;
    [ObservableProperty] private string _selectedTechnicalDetails = string.Empty;

    public bool HasActiveRequests => ActiveRequests.Count > 0;
    public bool HasSelectedRequest => SelectedRequest is not null;
    public bool HasManualOverrideNotice => !string.IsNullOrWhiteSpace(ManualOverrideNotice);
    public bool IsHeuristicMode => CurrentMode == SleepControlMode.Heuristic;
    public bool IsRange24Hours => HistoryRangeHours == 24;
    public bool IsRange6Hours => HistoryRangeHours == 6;
    public string HistoryTitleText => $"Last {HistoryRangeHours} hours";

    partial void OnHistoryRangeHoursChanged(int value)
    {
        OnPropertyChanged(nameof(IsRange24Hours));
        OnPropertyChanged(nameof(IsRange6Hours));
        OnPropertyChanged(nameof(HistoryTitleText));
        RebuildHistory();
    }

    [RelayCommand]
    private void SetHistoryRange(string? hours)
    {
        if (int.TryParse(hours, out var h) && h is 6 or 24)
        {
            HistoryRangeHours = h;
        }
    }
    public bool IsKeepAwakeMode => CurrentMode == SleepControlMode.KeepAwake;
    public bool IsAutoSleepMode => CurrentMode == SleepControlMode.AutoSleep;
    public bool IsMonitorOnlyMode => CurrentMode == SleepControlMode.MonitorOnly;

    public bool IsPreset15MinActive => IsKeepAwakeMode && ActiveKeepAwakePresetMinutes == 15;
    public bool IsPreset60MinActive => IsKeepAwakeMode && ActiveKeepAwakePresetMinutes == 60;
    public bool IsPreset180MinActive => IsKeepAwakeMode && ActiveKeepAwakePresetMinutes == 180;
    public bool IsPresetIndefiniteActive => IsKeepAwakeMode && ActiveKeepAwakePresetMinutes == 0;

    public string DetailPanelToggleLabel => IsDetailPanelVisible ? "Hide Details" : "Show Details";

    partial void OnIsDetailPanelVisibleChanged(bool value) =>
        OnPropertyChanged(nameof(DetailPanelToggleLabel));

    partial void OnManualOverrideNoticeChanged(string? value) =>
        OnPropertyChanged(nameof(HasManualOverrideNotice));

    partial void OnSelectedRequestChanged(ActiveRequestRowViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedRequest));
        UpdateTechnicalDetailsText(value);
    }

    partial void OnCurrentModeChanged(SleepControlMode value)
    {
        OnPropertyChanged(nameof(IsHeuristicMode));
        OnPropertyChanged(nameof(IsKeepAwakeMode));
        OnPropertyChanged(nameof(IsAutoSleepMode));
        OnPropertyChanged(nameof(IsMonitorOnlyMode));
        NotifyPresetProperties();
    }

    public void SetUiActive(bool isActive)
    {
        if (_isUiActive == isActive)
        {
            return;
        }

        _isUiActive = isActive;
        if (isActive)
        {
            _countdownTimer.Start();
            if (_monitoring.LatestSnapshot is { } latest)
            {
                ApplySnapshot(latest);
            }
            if (_sleepControl.LatestState is { } liveSleep)
            {
                ApplySleepControlState(liveSleep);
            }
            UpdateClockText(force: true);
            _ = RefreshHistoryAsync();
        }
        else
        {
            _countdownTimer.Stop();
        }
    }

    public void RefreshHistory() => _ = RefreshHistoryAsync();

    [RelayCommand]
    private void OpenTimeline() => _openTimelineAction();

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
            _notifyFeedback("Copied live request technical details to clipboard.", false);
        }
    }

    [RelayCommand]
    private void SelectQuickMode(string? modeName)
    {
        if (!Enum.TryParse<SleepControlMode>(modeName, out var mode))
        {
            return;
        }

        _sleepControl.SetMode(mode, ChangeInitiator.User);
    }

    [RelayCommand]
    private void QuickKeepAwake(string? minutesStr)
    {
        if (!int.TryParse(minutesStr, out var mins))
        {
            return;
        }

        if (CurrentMode == SleepControlMode.KeepAwake && ActiveKeepAwakePresetMinutes == mins)
        {
            _sleepControl.SetMode(SleepControlMode.MonitorOnly, ChangeInitiator.User, "Stopped Keep Awake from Dashboard chip");
            ActiveKeepAwakePresetMinutes = null;
        }
        else
        {
            ActiveKeepAwakePresetMinutes = mins;
            _sleepControl.StartKeepAwake(mins, ChangeInitiator.User);
        }

        NotifyPresetProperties();
    }

    public void ApplySnapshot(LiveMonitorSnapshot snapshot)
    {
        _latest = snapshot;
        _latestOverrides = snapshot.LiveOverrides;

        var totalRequests = snapshot.Evaluation.EvaluatedRequests.Count;
        var callerCount = snapshot.Evaluation.EvaluatedRequests
            .Select(r => r.Identity.CanonicalKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        var blockingCount = snapshot.Evaluation.EvaluatedRequests.Count(r => r.Classification == RequestClassification.Blocking);
        var blockingCallerCount = snapshot.Evaluation.EvaluatedRequests
            .Where(r => r.Classification == RequestClassification.Blocking)
            .Select(r => r.Identity.CanonicalKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        var ignoredCount = snapshot.Evaluation.EvaluatedRequests.Count(r => r.Classification == RequestClassification.Ignored);
        var isOwnHoldActive = snapshot.Evaluation.EvaluatedRequests.Any(r => r.Classification == RequestClassification.WakeGuardHold);

        StatusColor = snapshot.StatusColor;
        if (snapshot.IsPaused)
        {
            StatusBannerText = "Monitoring Paused";
            StatusPillText = "Paused";
            StatusSubtext = "Monitoring is paused from the tray menu.";
        }
        else if (blockingCount > 0)
        {
            StatusBannerText = $"Sleep Blocked by {blockingCallerCount} {(blockingCallerCount == 1 ? "Caller" : "Callers")}";
            StatusPillText = $"{blockingCount} Blocking";
            StatusSubtext = $"{callerCount} {(callerCount == 1 ? "caller" : "callers")} · {totalRequests} {(totalRequests == 1 ? "request" : "requests")} · {blockingCount} blocking";
        }
        else if (isOwnHoldActive)
        {
            StatusBannerText = "Kept Awake by WakeGuard";
            StatusPillText = "WakeGuard hold";
            StatusSubtext = ignoredCount > 0
                ? $"WakeGuard is holding the PC awake on purpose · {ignoredCount} other {(ignoredCount == 1 ? "request" : "requests")} ignored"
                : "WakeGuard is holding the PC awake on purpose; no other requests are blocking";
        }
        else if (totalRequests > 0)
        {
            StatusBannerText = "Ready to Sleep";
            StatusPillText = $"{totalRequests} Ignored";
            StatusSubtext = $"{callerCount} {(callerCount == 1 ? "caller" : "callers")} · {totalRequests} {(totalRequests == 1 ? "request" : "requests")} · 0 blocking (all overridden)";
        }
        else
        {
            StatusBannerText = "Ready to Sleep";
            StatusPillText = "All Clear";
            StatusSubtext = "No active power requests blocking display or sleep";
        }

        ActivePlanText = snapshot.ActivePlan.SchemeName;
        PlanChipText = $"{snapshot.ActivePlan.SchemeName} · screen {FormatTimeout(snapshot.ActivePlan.IsDisplayTimeoutNever, snapshot.ActivePlan.DisplayTimeoutSeconds)} · sleep {FormatTimeout(snapshot.ActivePlan.IsSleepTimeoutNever, snapshot.ActivePlan.SleepTimeoutSeconds)}";
        if (CurrentMode == SleepControlMode.MonitorOnly)
        {
            HeadlineText = blockingCount > 0 ? "Blocked" : "Watching";
            HeadlineDetailText = blockingCount > 0 ? $"{StatusBannerText}. {StatusSubtext}." : "WakeGuard logs what keeps the PC awake but leaves sleep to Windows.";
        }
        var dispText = snapshot.ActivePlan.IsDisplayTimeoutNever ? "Never" : $"{snapshot.ActivePlan.DisplayTimeoutSeconds / 60}m";
        var sleepText = snapshot.ActivePlan.IsSleepTimeoutNever ? "Never" : $"{snapshot.ActivePlan.SleepTimeoutSeconds / 60}m";
        ActivePlanTooltip = $"Active Windows power plan: {snapshot.ActivePlan.SchemeName}\nAC Display Off: {dispText} · AC Sleep: {sleepText}";

        DisplayStateText = snapshot.DisplayState.ToString();
        LastWakeText = snapshot.LastWake.WakeTimeUtc is { } wt
            ? $"{snapshot.LastWake.WakeSource} ({wt.ToLocalTime():g})"
            : snapshot.LastWake.WakeSource;
        LastWakeShortText = snapshot.LastWake.WakeTimeUtc is { } wtShort
            ? $"{snapshot.LastWake.WakeSource} · {wtShort.ToLocalTime():MMM d, HH:mm}"
            : snapshot.LastWake.WakeSource;
        LastWakeTooltip = string.IsNullOrWhiteSpace(snapshot.LastWake.Details)
            ? $"What last woke your PC from sleep: {LastWakeText}"
            : $"What last woke your PC from sleep:\n{LastWakeText}\n\n{snapshot.LastWake.Details}";
        LastUpdatedText = $"Updated {snapshot.CapturedUtc.ToLocalTime():HH:mm}";

        var prevKey = SelectedRequest?.CanonicalKey;
        SyncActiveRequestRows(snapshot.Evaluation);
        OnPropertyChanged(nameof(HasActiveRequests));
        UpdateLiveCountdowns();

        SelectedRequest = prevKey is not null
            ? ActiveRequests.FirstOrDefault(r => string.Equals(r.CanonicalKey, prevKey, StringComparison.OrdinalIgnoreCase))
              ?? ActiveRequests.FirstOrDefault()
            : ActiveRequests.FirstOrDefault();
        UpdateTechnicalDetailsText(SelectedRequest);
    }

    private void ApplySleepControlState(SleepControlLiveState live)
    {
        if (!_isUiActive)
        {
            return;
        }

        CurrentMode = live.Mode;
        _latestLive = live;
        UpdateHeadline(live);
        if (_latest is { } poll)
        {
            // Re-describe the request rows with what the latest evaluation knows about each of them
            SyncActiveRequestRows(poll.Evaluation);
            OnPropertyChanged(nameof(HasActiveRequests));
        }
        ManualOverrideNotice = UiRuntimePolicy.GetManualOverridePrecedenceNotice(live.Mode);

        if (live.Mode == SleepControlMode.KeepAwake)
        {
            ActiveKeepAwakePresetMinutes = live.Settings.KeepAwake.TimerEnabled
                ? live.Settings.KeepAwake.TimerDurationMinutes
                : 0;
        }
        else
        {
            ActiveKeepAwakePresetMinutes = null;
        }
        NotifyPresetProperties();
    }

    /// <summary>
    /// The dashboard headline, in Afterglow's manner: a short word for the state ("Working", "Quiet", "Kept awake"),
    /// the mode beside it, and one plain sentence saying why.
    /// </summary>
    private void UpdateHeadline(SleepControlLiveState live)
    {
        HeadlineModeText = live.Mode switch
        {
            SleepControlMode.Heuristic => "Heuristic",
            SleepControlMode.KeepAwake => "Keep Awake",
            SleepControlMode.AutoSleep => "Auto-Sleep Guard",
            _ => "Monitor only"
        };

        var items = new List<StatusItem>();
        switch (live.Mode)
        {
            case SleepControlMode.Heuristic when live.HeuristicEval is { } h:
                var narrated = HeuristicStatusNarrator.Narrate(h, live.Telemetry);
                HeadlineText = narrated.Headline;
                HeadlineDetailText = narrated.Detail;
                items.AddRange(narrated.Items);
                _ownHoldReason = $"keeping the PC awake on purpose: {narrated.Detail}";
                break;
            case SleepControlMode.KeepAwake:
                HeadlineText = "Kept awake";
                HeadlineDetailText = live.KeepAwakeEval?.SummaryStatusText ?? "WakeGuard is keeping the PC awake.";
                if (live.KeepAwakeEval is { } ka)
                {
                    items.Add(new StatusItem("Keep Awake", ka.SummaryStatusText, ka.HoldingExplanationText, true));
                    if (ka.RemainingTimer is { } left)
                    {
                        items.Add(new StatusItem("Timer", $"{HeuristicStatusNarrator.Duration(left)} left, then the PC can sleep again", null, true));
                    }
                    foreach (var rule in ka.RuleDetails.Where(r => r.IsEnabled))
                    {
                        items.Add(new StatusItem(
                            rule.RuleName,
                            $"{rule.CurrentReadingText} (releases at {rule.ThresholdText}) · {rule.HoldingReasonText}",
                            string.IsNullOrWhiteSpace(rule.SustainProgressText) ? null : rule.SustainProgressText,
                            !rule.IsSatisfied));
                    }
                }
                _ownHoldReason = "Keep Awake is on, so WakeGuard keeps the PC awake";
                break;
            case SleepControlMode.AutoSleep:
                HeadlineText = "Guarding";
                HeadlineDetailText = live.AutoSleepEval?.SummaryStatusText ?? "Auto-Sleep Guard is watching for idle time.";
                if (live.AutoSleepEval is { } a)
                {
                    if (!string.IsNullOrWhiteSpace(a.SuppressedByReason))
                    {
                        items.Add(new StatusItem("Holding", $"Not counting idle time: {a.SuppressedByReason}", null, true));
                    }
                    items.Add(new StatusItem("Idle input", a.EffectiveInputSourceText, null, false));
                    var timing = string.Join(" · ", new[]
                    {
                        a.DisplayRemaining is { } dr ? $"screen off in {HeuristicStatusNarrator.Duration(dr)}" : null,
                        a.SleepRemaining is { } sr ? $"sleep in {HeuristicStatusNarrator.Duration(sr)}" : null,
                    }.Where(x => x is not null));
                    if (timing.Length > 0)
                    {
                        items.Add(new StatusItem("Sleep", char.ToUpperInvariant(timing[0]) + timing[1..], null, false));
                    }
                    if (!string.IsNullOrWhiteSpace(a.GameStatusNote)) items.Add(new StatusItem("Game", a.GameStatusNote, null, true));
                    if (!string.IsNullOrWhiteSpace(a.RdpStatusNote)) items.Add(new StatusItem("Remote", a.RdpStatusNote, null, true));
                    if (!string.IsNullOrWhiteSpace(a.PowerPlanConflictNote)) items.Add(new StatusItem("Windows timer", a.PowerPlanConflictNote, null, false));
                }
                _ownHoldReason = "Auto-Sleep Guard is holding the PC awake while something above is in use";
                break;
            case SleepControlMode.MonitorOnly:
                HeadlineText = "Watching";
                HeadlineDetailText = "WakeGuard logs what keeps the PC awake but leaves sleep to Windows.";
                items.Add(new StatusItem("Windows", $"Windows' own timers decide when to sleep ({PlanChipText})", null, false));
                if (_latest is { } snap && snap.Evaluation.EvaluatedRequests.Any(r => r.Classification == RequestClassification.Blocking))
                {
                    var names = snap.Evaluation.EvaluatedRequests
                        .Where(r => r.Classification == RequestClassification.Blocking)
                        .Select(r => HeuristicAutoSleepEvaluator.FriendlyRequestName(new ExternalRequestInfo(r.Identity.CanonicalName, PowerRequestTypeFlags.System, false, r.Identity.CallerType, r.Identity.CanonicalKey, r.Request.RawCallerName, r.Request.Reason)))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    items.Add(new StatusItem("Blocked", $"Windows can't sleep while {string.Join(", ", names.Take(3))}{(names.Count > 3 ? $" +{names.Count - 3}" : string.Empty)} {(names.Count == 1 ? "asks" : "ask")} it to stay awake (listed below)", null, true));
                }
                _ownHoldReason = "keeping the PC awake on purpose";
                break;
        }
        SyncStatusItems(items);
    }

    /// <summary>Updates the list in place (same titles in the same order) so open tooltips survive the 1 s refresh.</summary>
    private void SyncStatusItems(IReadOnlyList<StatusItem> items)
    {
        if (WhatsHappening.Count == items.Count
            && WhatsHappening.Select(i => i.Title).SequenceEqual(items.Select(i => i.Title), StringComparer.Ordinal))
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (WhatsHappening[i] != items[i])
                {
                    WhatsHappening[i] = items[i];
                }
            }
        }
        else
        {
            WhatsHappening.Clear();
            foreach (var item in items)
            {
                WhatsHappening.Add(item);
            }
        }
        OnPropertyChanged(nameof(HasWhatsHappening));
    }

    /// <summary>
    /// What a request row says: Heuristic's note on it when there is one; otherwise Windows' reason, plus what
    /// WakeGuard can tell it's doing (or a best guess when Windows gave no reason).
    /// </summary>
    private (string Name, string Reason, string? ToolTip) DescribeRequestRow(
        ExternalRequestInfo info, string windowsReason, bool isOwnHold)
    {
        var friendly = HeuristicAutoSleepEvaluator.FriendlyRequestName(info);
        // "Microsoft Edge (msedge.exe)", "Audio output (Legacy Kernel Caller)"; plain names stay as Windows gives them
        var plain = info.CallerType == CallerType.Process
            ? System.IO.Path.GetFileNameWithoutExtension(info.CallerName.Trim())
            : info.CallerName.Trim();
        var name = !string.Equals(friendly, plain, StringComparison.OrdinalIgnoreCase)
            ? $"{friendly} ({info.CallerName})"
            : info.CallerName;
        if (isOwnHold)
        {
            var own = $"WakeGuard itself, {_ownHoldReason}";
            return (name, own, own);
        }
        var live = _latestLive;
        if (live is { Mode: SleepControlMode.Heuristic, HeuristicEval.WakelockNotes: { } notes }
            && notes.TryGetValue(info.CanonicalKey ?? info.CallerName, out var note))
        {
            return (name, note.Summary, note.Full);
        }
        var seems = live?.Telemetry is { } t ? HeuristicAutoSleepEvaluator.InferRequestActivity(info, t) : null;
        if (!string.IsNullOrWhiteSpace(windowsReason))
        {
            var text = seems is null ? windowsReason : $"{windowsReason} · {char.ToUpperInvariant(seems[0])}{seems[1..]}";
            return (name, text, text);
        }
        var guess = seems is null ? "No reason given" : $"No reason given · what WakeGuard can see: {seems}";
        return (name, guess, guess);
    }

    private void NotifyPresetProperties()
    {
        OnPropertyChanged(nameof(IsPreset15MinActive));
        OnPropertyChanged(nameof(IsPreset60MinActive));
        OnPropertyChanged(nameof(IsPreset180MinActive));
        OnPropertyChanged(nameof(IsPresetIndefiniteActive));
    }

    private void UpdateTechnicalDetailsText(ActiveRequestRowViewModel? row)
    {
        SelectedTechnicalDetails = row is null
            ? string.Empty
            : PlainEnglishTooltips.BuildDashboardTechnicalDetails(row, _latestOverrides);
    }

    private void SyncActiveRequestRows(PollEvaluationResult eval)
    {
        var desired = new List<ActiveRequestRowViewModel>();
        foreach (var group in eval.EvaluatedRequests
                     .GroupBy(r => (r.Identity.CanonicalKey, r.Request.RawCallerName.ToUpperInvariant())))
        {
            var first = group.First();
            var allFlags = group.Aggregate(
                PowerRequestTypeFlags.None,
                (acc, x) => acc | PowerRequestTypeHelper.ToFlag(x.Request.Category));
            var blockingFlags = group
                .Where(x => x.Classification == RequestClassification.Blocking)
                .Aggregate(PowerRequestTypeFlags.None, (acc, x) => acc | PowerRequestTypeHelper.ToFlag(x.Request.Category));

            var effectiveFlags = blockingFlags != PowerRequestTypeFlags.None ? blockingFlags : allFlags;
            var overridableFlags = PowerRequestTypeHelper.FilterOverridable(effectiveFlags);
            var isBlocking = group.Any(x => x.Classification == RequestClassification.Blocking);
            var isOwnHold = !isBlocking && group.Any(x => x.Classification == RequestClassification.WakeGuardHold);

            var reason = string.Join(" | ", group
                .Select(g => g.Request.Reason)
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Distinct(StringComparer.Ordinal));

            eval.AudioAttributions.TryGetValue(first.Request.RawCallerName, out var audioAttr);
            var isBlockingRow = group.Any(x => x.Classification == RequestClassification.Blocking);
            var isOwnHoldRow = !isBlockingRow && group.Any(x => x.Classification == RequestClassification.WakeGuardHold);
            var described = DescribeRequestRow(
                new ExternalRequestInfo(
                    first.Identity.CanonicalName, allFlags, false, first.Identity.CallerType, first.Identity.CanonicalKey,
                    first.Request.RawCallerName, string.IsNullOrWhiteSpace(reason) ? null : reason),
                reason,
                isOwnHoldRow);

            desired.Add(new ActiveRequestRowViewModel
            {
                CallerType = first.Identity.CallerType,
                CallerTypeText = first.Identity.CallerType.ToPowerCfgToken(),
                DisplayName = described.Name,
                OverrideName = first.Identity.CanonicalName,
                RawCallerName = first.Request.RawCallerName,
                CanonicalKey = first.Identity.CanonicalKey,
                RequestFlags = allFlags,
                OverridableFlags = overridableFlags,
                RequestTypesText = PowerRequestTypeHelper.FormatFlags(allFlags).Replace(",", ", "),
                RequestTypesToolTip = PlainEnglishTooltips.ExplainRequestFlags(allFlags),
                ReasonText = described.Reason,
                ReasonToolTip = described.ToolTip,
                AudioAttributionText = audioAttr?.Summary,
                AudioAttribution = audioAttr,
                Classification = isBlocking ? RequestClassification.Blocking
                    : isOwnHold ? RequestClassification.WakeGuardHold
                    : RequestClassification.Ignored,
                ResolvedWin32Path = first.Identity.ResolvedWin32Path,
                ExeIcon = first.Identity.CallerType == CallerType.Process
                    ? ShellIconHelper.GetSmallExeIcon(first.Identity.ResolvedWin32Path)
                    : null
            });
        }

        // Update in place when row slots align to avoid full UI visual tree rebuilds every poll
        var minLen = Math.Min(ActiveRequests.Count, desired.Count);
        for (var i = 0; i < minLen; i++)
        {
            var cur = ActiveRequests[i];
            var next = desired[i];
            if (!string.Equals(cur.CanonicalKey, next.CanonicalKey, StringComparison.OrdinalIgnoreCase)
                || cur.Classification != next.Classification
                || !string.Equals(cur.RequestTypesText, next.RequestTypesText, StringComparison.Ordinal)
                || !string.Equals(cur.ReasonText, next.ReasonText, StringComparison.Ordinal)
                || !string.Equals(cur.ReasonToolTip, next.ReasonToolTip, StringComparison.Ordinal)
                || !string.Equals(cur.DisplayName, next.DisplayName, StringComparison.Ordinal)
                || !string.Equals(cur.AudioAttributionText, next.AudioAttributionText, StringComparison.Ordinal))
            {
                ActiveRequests[i] = next;
            }
        }

        while (ActiveRequests.Count > desired.Count)
        {
            ActiveRequests.RemoveAt(ActiveRequests.Count - 1);
        }

        for (var i = ActiveRequests.Count; i < desired.Count; i++)
        {
            ActiveRequests.Add(desired[i]);
        }
    }

    private void OnUiSecondTick()
    {
        if (!_isUiActive)
        {
            return;
        }

        UpdateLiveCountdowns();
        if (UpdateClockText(force: false))
        {
            // Redraw the history chart once per minute rollover (reload segments at midnight / every 5 min)
            var today = DateOnly.FromDateTime(DateTime.Now);
            if (today != _lastProjectedDate || DateTimeOffset.UtcNow - _lastSegmentsLoadUtc > TimeSpan.FromMinutes(5))
            {
                _ = RefreshHistoryAsync();
            }
            else
            {
                RebuildHistory();
            }
        }
    }

    private bool UpdateClockText(bool force)
    {
        var now = DateTime.Now;
        var minuteKey = now.Hour * 60 + now.Minute;
        if (!force && minuteKey == _lastProjectedMinute)
        {
            return false;
        }

        _lastProjectedMinute = minuteKey;
        ClockText = now.ToString("HH:mm");
        return true;
    }

    private static string FormatTimeout(bool never, uint seconds) =>
        never ? "never" : seconds < 3600 ? $"{seconds / 60} min" : $"{seconds / 3600.0:0.#} h";

    private async Task RefreshHistoryAsync()
    {
        if (_isLoadingCycle)
        {
            return;
        }

        _isLoadingCycle = true;
        try
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            _lastProjectedDate = today;
            var res = await _timelineService.LoadDayTimelineAsync(today, TimeZoneInfo.Local);
            _latestBarSegments = res.BarSegments;
            var yesterday = today.AddDays(-1);
            if (_yesterdaySegments.Date != yesterday)
            {
                var prev = await _timelineService.LoadDayTimelineAsync(yesterday, TimeZoneInfo.Local);
                _yesterdaySegments = (yesterday, prev.BarSegments);
            }

            _lastSegmentsLoadUtc = DateTimeOffset.UtcNow;
            RebuildHistory();
        }
        catch
        {
            RebuildHistory();
        }
        finally
        {
            _isLoadingCycle = false;
        }
    }

    private void RebuildHistory()
    {
        try
        {
            var end = DateTimeOffset.UtcNow;
            var start = end.AddHours(-HistoryRangeHours);
            var history = _store.GetHeuristicHistory(start, end);
            var fallback = _sleepControl.LatestState?.HeuristicEval;
            var today = DateOnly.FromDateTime(DateTime.Now);
            var days = new List<(DateOnly, IReadOnlyList<TimelineBarSegment>)> { (today, _latestBarSegments) };
            if (_yesterdaySegments.Date == today.AddDays(-1))
            {
                days.Add((_yesterdaySegments.Date, _yesterdaySegments.Segments));
            }

            HistoryData = AwakeHistoryBuilder.Build(
                start, end, history, days, TimeZoneInfo.Local,
                fallback?.HoldThreshold ?? 0.65,
                fallback?.ReleaseThreshold ?? 0.35);
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("DashboardHistory", ex);
        }
    }

    private void UpdateLiveCountdowns()
    {
        if (_latest is null)
        {
            return;
        }

        var elapsedSincePoll = _latest.IsPaused
            ? TimeSpan.Zero
            : DateTimeOffset.UtcNow - _latest.CapturedUtc;
        if (elapsedSincePoll < TimeSpan.Zero)
        {
            elapsedSincePoll = TimeSpan.Zero;
        }

        var currentIdle = _latest.Idle.EffectiveIdleTime + elapsedSincePoll;
        EffectiveIdleText = FormatDuration(currentIdle);
        IdleClampHint = _latest.Idle.WasClampedToWake ? "clamped to wake" : string.Empty;

        if (_latest.ActivePlan.IsDisplayTimeoutNever)
        {
            DisplayCountdownText = "Never";
        }
        else if (_latest.DisplayState == DisplayState.Off)
        {
            DisplayCountdownText = "Off";
        }
        else if (_latest.Evaluation.EvaluatedRequests.Any(r => r.Classification == RequestClassification.Blocking && r.Request.Category == PowerRequestCategory.Display))
        {
            DisplayCountdownText = "Blocked";
        }
        else
        {
            var rem = TimeSpan.FromSeconds(_latest.ActivePlan.DisplayTimeoutSeconds) - currentIdle;
            DisplayCountdownText = rem <= TimeSpan.Zero ? "Due" : FormatDuration(rem);
        }

        if (_latest.ActivePlan.IsSleepTimeoutNever)
        {
            SleepCountdownText = "Never";
        }
        else if (_latest.Evaluation.EvaluatedRequests.Any(r =>
                     r.Classification == RequestClassification.Blocking
                     && (PowerRequestTypeHelper.ToFlag(r.Request.Category) & PowerRequestTypeHelper.SleepBlockingMask) != 0))
        {
            SleepCountdownText = "Blocked";
        }
        else
        {
            var rem = TimeSpan.FromSeconds(_latest.ActivePlan.SleepTimeoutSeconds) - currentIdle;
            SleepCountdownText = rem <= TimeSpan.Zero ? "Due" : FormatDuration(rem);
        }
    }

    [RelayCommand]
    private async Task ToggleBlockRequestAsync(ActiveRequestRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;

        try
        {
            if (row.IsBlocking)
            {
                if (!row.CanOverride)
                {
                    _notifyFeedback($"'{row.DisplayName}' only holds non-overridable request types ({row.RequestTypesText}).", true);
                    return;
                }

                var targetName = row.CallerType == CallerType.Driver ? row.RawCallerName : row.OverrideName ?? row.DisplayName;
                var cmd = CommandBuilder.BuildSetOverride(row.CallerType, targetName, row.OverridableFlags);
                if (!await _dialogService.ConfirmWriteCommandsAsync(
                        $"Ignore {row.DisplayName}",
                        $"Add Windows power request override for {row.CallerType.ToPowerCfgToken()} '{targetName}':",
                        [CommandBuilder.FormatForLog(cmd)],
                        isStandardBlockOrUnblock: true))
                {
                    return;
                }

                var res = await _overrideService.AddManualOverrideAsync(
                    row.CallerType,
                    targetName,
                    row.OverridableFlags,
                    userNote: null,
                    ChangeInitiator.User,
                    now);

                if (!res.Succeeded)
                {
                    _notifyFeedback(res.ErrorMessage ?? "Failed to add override.", true);
                    return;
                }

                _notifyFeedback($"Verified override applied for {row.DisplayName} ({PowerRequestTypeHelper.FormatFlags(row.OverridableFlags)}).", false);
            }
            else
            {
                var entity = _store.GetEntityByCanonicalKey(row.CanonicalKey, includeInstances: true);
                var isExternal = entity?.Status == EntityStatus.External;
                var targetName = row.CallerType == CallerType.Driver ? row.RawCallerName : row.OverrideName ?? row.DisplayName;
                var cmd = CommandBuilder.BuildRemoveOverride(row.CallerType, targetName);

                if (!await _dialogService.ConfirmWriteCommandsAsync(
                        $"Unblock {row.DisplayName}",
                        $"Remove Windows power request override for {row.CallerType.ToPowerCfgToken()} '{targetName}':",
                        [CommandBuilder.FormatForLog(cmd)],
                        isStandardBlockOrUnblock: true,
                        isExternalOverride: isExternal))
                {
                    return;
                }

                if (entity is null)
                {
                    _notifyFeedback($"Entity for '{row.DisplayName}' not found in store.", true);
                    return;
                }

                var res = await _overrideService.UnblockAsync(entity.Id, ChangeInitiator.User, now);
                if (!res.Succeeded)
                {
                    _notifyFeedback(res.ErrorMessage ?? "Failed to remove override.", true);
                    return;
                }

                _notifyFeedback($"Verified override removed for {row.DisplayName}.", false);
            }

            await _monitoring.TriggerRefreshAsync(forceOverrideRefresh: true);
            await RefreshHistoryAsync();
        }
        catch (Exception ex)
        {
            _notifyFeedback($"Operation failed: {ex.Message}", true);
        }
    }

    [RelayCommand]
    private void OpenFileLocation(ActiveRequestRowViewModel? row)
    {
        if (row?.ResolvedWin32Path is null || !ShellIconHelper.OpenFileLocation(row.ResolvedWin32Path))
        {
            _notifyFeedback("Executable path is unavailable or could not be opened in Explorer.", true);
        }
    }

    [RelayCommand]
    private async Task CopyCallerNameAsync(ActiveRequestRowViewModel? row)
    {
        if (row is not null)
        {
            _ = await _dialogService.CopyToClipboardAsync(row.RawCallerName);
        }
    }

    private static string FormatDuration(TimeSpan span)
    {
        if (span.TotalHours >= 1)
        {
            return $"{(int)span.TotalHours:D2}:{span.Minutes:D2}:{span.Seconds:D2}";
        }
        return $"{span.Minutes:D2}:{span.Seconds:D2}";
    }

    public void Dispose() => _countdownTimer.Stop();
}
