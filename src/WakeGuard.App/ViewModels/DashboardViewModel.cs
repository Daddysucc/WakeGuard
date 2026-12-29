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
    public PowerRequestTypeFlags BlockingFlags { get; init; }
    public bool IsDisplayViolating { get; init; }
    public bool IsActiveUseUnjudged { get; init; }
    public string? MitigationId { get; init; }
    internal const PowerRequestTypeFlags SystemSleepHoldMask =
        PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode | PowerRequestTypeFlags.Execution;

    public bool IsBlocking => Classification == RequestClassification.Blocking;
    public bool IsSleepHolding => Classification == RequestClassification.Blocking
                                  && (BlockingFlags & SystemSleepHoldMask) != 0;
    public bool IsSleepHoldingAlert => IsSleepHolding && !IsActiveUseUnjudged;
    public bool IsScreenHolding => Classification == RequestClassification.Blocking && !IsSleepHolding;
    public bool IsScreenViolating => IsScreenHolding && IsDisplayViolating;
    public bool IsWakeGuardHold => Classification == RequestClassification.WakeGuardHold;
    public bool IsTemporarilyOverridden => Classification == RequestClassification.TemporarilyOverridden;
    public bool IsOverridden => Classification == RequestClassification.Ignored;
    public bool IsIgnored => IsOverridden;
    public bool IsNeutralHighlight => (IsScreenHolding && !IsDisplayViolating) || IsWakeGuardHold;
    public string StatusText => Classification switch
    {
        RequestClassification.Blocking when IsSleepHolding && IsActiveUseUnjudged => "Sleep Lock",
        RequestClassification.Blocking when IsSleepHolding => "Holding Sleep",
        RequestClassification.Blocking when IsDisplayViolating => "Display Held",
        RequestClassification.Blocking => "Keeping Screen On",
        RequestClassification.TemporarilyOverridden => "Temp Overridden",
        RequestClassification.WakeGuardHold => "WakeGuard Hold",
        _ => "Overridden"
    };
    public string StatusToolTip => IsActiveUseUnjudged
        ? "Power lock present — WakeGuard doesn't judge or block on it while you're actively using the PC."
        : PlainEnglishTooltips.ExplainLiveClassification(Classification, IsScreenHolding, IsDisplayViolating);
    public bool CanOverride => IsTemporarilyOverridden
        ? !string.IsNullOrWhiteSpace(MitigationId)
        : (OverridableFlags != PowerRequestTypeFlags.None && !IsWakeGuardHold);
    public string ActionLabel => IsBlocking
        ? "Override"
        : IsTemporarilyOverridden ? "Undo" : "Restore";
    public string ActionToolTip => IsBlocking
        ? "Add a Windows override so this request no longer prevents display-off or sleep."
        : IsTemporarilyOverridden
            ? "Undo this temporary Heuristic override so the caller's request applies again."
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
    private volatile bool _isUiActive = true;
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

        _sleepControl.StateChanged += (_, live) =>
        {
            if (!_isUiActive) return;
            Dispatcher.UIThread.Post(() => ApplySleepControlState(live));
        };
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
    [ObservableProperty] private bool _isStatusPillBad;
    [ObservableProperty] private bool _isStatusPillWarn;
    [ObservableProperty] private bool _isStatusPillAccent;
    [ObservableProperty] private bool _isStatusPillOk;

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
        void ApplyState()
        {
            if (_isUiActive)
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

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyState();
        }
        else
        {
            Dispatcher.UIThread.Post(ApplyState);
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

        UpdateRightNowStatusHeader(snapshot);

        ActivePlanText = snapshot.ActivePlan.SchemeName;
        UpdatePlanChip();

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

    private void UpdateRightNowStatusHeader(LiveMonitorSnapshot snapshot)
    {
        var totalRequests = snapshot.Evaluation.EvaluatedRequests.Count;
        var callerCount = snapshot.Evaluation.EvaluatedRequests
            .Select(r => r.Identity.CanonicalKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        var sleepHoldingKeys = snapshot.Evaluation.EvaluatedRequests
            .Where(r => r.Classification == RequestClassification.Blocking
                        && (PowerRequestTypeHelper.ToFlag(r.Request.Category) & ActiveRequestRowViewModel.SystemSleepHoldMask) != 0)
            .Select(r => r.Identity.CanonicalKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sleepHoldingCount = snapshot.Evaluation.EvaluatedRequests.Count(r =>
            r.Classification == RequestClassification.Blocking && sleepHoldingKeys.Contains(r.Identity.CanonicalKey));
        var sleepHoldingCallerCount = sleepHoldingKeys.Count;
        var screenOnlyKeys = snapshot.Evaluation.EvaluatedRequests
            .Where(r => r.Classification == RequestClassification.Blocking && !sleepHoldingKeys.Contains(r.Identity.CanonicalKey))
            .Select(r => r.Identity.CanonicalKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var screenOnlyCount = snapshot.Evaluation.EvaluatedRequests.Count(r =>
            r.Classification == RequestClassification.Blocking && screenOnlyKeys.Contains(r.Identity.CanonicalKey));
        var screenOnlyCallerCount = screenOnlyKeys.Count;
        var tempOverriddenCount = snapshot.Evaluation.EvaluatedRequests.Count(r => r.Classification == RequestClassification.TemporarilyOverridden);
        var overriddenCount = snapshot.Evaluation.EvaluatedRequests.Count(r => r.Classification == RequestClassification.Ignored);
        var isOwnHoldActive = snapshot.Evaluation.EvaluatedRequests.Any(r => r.Classification == RequestClassification.WakeGuardHold);
        var isHeuristicActiveUse = _latestLive is { Mode: SleepControlMode.Heuristic, HeuristicEval.Phase: HeuristicPhase.ActiveUse };

        StatusColor = snapshot.StatusColor;
        IsStatusPillBad = false;
        IsStatusPillWarn = false;
        IsStatusPillAccent = false;
        IsStatusPillOk = false;
        if (snapshot.IsPaused)
        {
            StatusBannerText = "Monitoring Paused";
            StatusPillText = "Paused";
            StatusSubtext = "Monitoring is paused from the tray menu.";
        }
        else if (sleepHoldingCount > 0 && isHeuristicActiveUse)
        {
            // Reserve bright red "Holding Sleep" strictly for when the PC is actually away / blocking sleep
            StatusColor = TrayStatusColor.Green;
            StatusBannerText = "In Use";
            StatusPillText = $"{sleepHoldingCount} {(sleepHoldingCount == 1 ? "Sleep Lock" : "Sleep Locks")}";
            StatusSubtext = $"{sleepHoldingCallerCount} {(sleepHoldingCallerCount == 1 ? "caller" : "callers")} · judged once idle";
        }
        else if (sleepHoldingCount > 0)
        {
            StatusColor = TrayStatusColor.Red;
            IsStatusPillBad = true;
            StatusBannerText = $"Sleep Held by {sleepHoldingCallerCount} {(sleepHoldingCallerCount == 1 ? "Caller" : "Callers")}";
            StatusPillText = $"{sleepHoldingCount} Holding Sleep";
            StatusSubtext = screenOnlyCount > 0
                ? $"{callerCount} callers · {sleepHoldingCount} holding sleep · {screenOnlyCount} keeping screen on"
                : $"{callerCount} {(callerCount == 1 ? "caller" : "callers")} · {totalRequests} {(totalRequests == 1 ? "request" : "requests")} · {sleepHoldingCount} holding sleep";
        }
        else if (screenOnlyCount > 0 && snapshot.Evaluation.IsDisplayViolating)
        {
            StatusColor = TrayStatusColor.Amber;
            IsStatusPillWarn = true;
            StatusBannerText = $"Display Held Past Timeout by {screenOnlyCallerCount} {(screenOnlyCallerCount == 1 ? "Caller" : "Callers")}";
            StatusPillText = $"{screenOnlyCount} Display Held";
            StatusSubtext = $"{screenOnlyCallerCount} {(screenOnlyCallerCount == 1 ? "caller" : "callers")} keeping screen on past display timeout · 0 holding sleep";
        }
        else if (screenOnlyCount > 0)
        {
            StatusColor = TrayStatusColor.Green;
            IsStatusPillAccent = true;
            StatusBannerText = "Ready to Sleep";
            StatusPillText = $"{screenOnlyCount} Keeping Screen On";
            StatusSubtext = $"{screenOnlyCallerCount} {(screenOnlyCallerCount == 1 ? "caller" : "callers")} keeping screen on while you're active · 0 holding sleep";
        }
        else if (isOwnHoldActive)
        {
            StatusColor = TrayStatusColor.Green;
            IsStatusPillAccent = true;
            StatusBannerText = "Kept Awake by WakeGuard";
            StatusPillText = "WakeGuard Hold";
            var otherOverridden = overriddenCount + tempOverriddenCount;
            StatusSubtext = otherOverridden > 0
                ? $"WakeGuard is holding the PC awake on purpose · {otherOverridden} other {(otherOverridden == 1 ? "request" : "requests")} overridden"
                : "WakeGuard is holding the PC awake on purpose; no other requests are holding sleep";
        }
        else if (tempOverriddenCount + overriddenCount > 0)
        {
            var ovTotal = tempOverriddenCount + overriddenCount;
            StatusColor = TrayStatusColor.Green;
            // Muted neutral/slate pill (IsStatusPillOk stays false) so bright green is reserved for active/clear states
            StatusBannerText = "Ready to Sleep";
            StatusPillText = tempOverriddenCount > 0 && overriddenCount == 0
                ? $"{tempOverriddenCount} Temp Overridden"
                : $"{ovTotal} Overridden";
            StatusSubtext = $"{callerCount} {(callerCount == 1 ? "caller" : "callers")} · {totalRequests} {(totalRequests == 1 ? "request" : "requests")} · 0 holding sleep (all overridden)";
        }
        else
        {
            StatusColor = TrayStatusColor.Green;
            IsStatusPillOk = true;
            StatusBannerText = "Ready to Sleep";
            StatusPillText = "All Clear";
            StatusSubtext = "No active power requests holding sleep";
        }

        if (CurrentMode == SleepControlMode.MonitorOnly)
        {
            HeadlineText = sleepHoldingCount > 0 ? "Holding Sleep" : "Watching";
            HeadlineDetailText = sleepHoldingCount > 0 ? $"{StatusBannerText}. {StatusSubtext}." : "WakeGuard logs what keeps the PC awake but leaves sleep to Windows.";
        }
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
        UpdatePlanChip();
        if (_latest is { } poll)
        {
            UpdateRightNowStatusHeader(poll);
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
                items.AddRange(BuildCompactHomeBullets(h, live.Telemetry, narrated));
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
    /// Compact single-line summary bullets for the Home card (max 3): skips duplicate "You" (already in top header),
    /// skips Screen/Wakelocks when live caller rows already list them, and combines Network Down+Up into one crisp line.
    /// </summary>
    public static IReadOnlyList<StatusItem> BuildCompactHomeBullets(
        HeuristicEvaluationResult h,
        SystemTelemetrySnapshot? t,
        NarratedStatus narrated)
    {
        var result = new List<StatusItem>(3);
        var hasExternalRequests = t is { ExternalRequests.Count: > 0 };

        foreach (var item in narrated.Items)
        {
            if (item.Title is "You" or "Wakelocks" or "Network Down" or "Network Up" or "Learning")
            {
                continue;
            }
            if (item.Title == "Screen" && hasExternalRequests && !item.Text.Contains("Presentation mode", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (item.Title is "Media" or "Calls" or "Game" or "Remote" or "Streaming" or "Allowed" or "Scheduled job")
            {
                result.Add(item);
                if (result.Count >= 3) return result;
            }
        }

        // Concise combined live resource spikes
        if (t is not null && result.Count < 3)
        {
            var netDownSignal = h.Signals.FirstOrDefault(s => s.SignalKey == HeuristicBaselineTracker.KeyNetworkDown);
            var netUpSignal = h.Signals.FirstOrDefault(s => s.SignalKey == HeuristicBaselineTracker.KeyNetworkUp);
            var netBusy = (netDownSignal is { EffectiveContribution: >= 0.3 } or { IsRelativeSurge: true })
                          || (netUpSignal is { EffectiveContribution: >= 0.3 } or { IsRelativeSurge: true });
            if (netBusy)
            {
                var down = t.NetworkDownloadKBps;
                var up = t.NetworkUploadKBps;
                var parts = new List<string>(2);
                if (down >= 10.0) parts.Add($"{KeepAwakeRuleEvaluator.FormatThroughput(down)} down");
                if (up >= 10.0) parts.Add($"{KeepAwakeRuleEvaluator.FormatThroughput(up)} up");
                var app = !string.IsNullOrWhiteSpace(t.TopNetworkProcessName) && t.TopNetworkKBps >= 50.0
                    ? $" ({HeuristicAutoSleepEvaluator.FriendlyAppName(t.TopNetworkProcessName)})"
                    : string.Empty;
                var text = parts.Count > 0 ? string.Join(" · ", parts) + app : $"Active traffic{app}";
                var tip = string.Join(Environment.NewLine, new[] { netDownSignal?.ReasonText, netUpSignal?.ReasonText }.Where(x => !string.IsNullOrWhiteSpace(x)));
                result.Add(new StatusItem("Network", text, tip, (netDownSignal?.EffectiveContribution ?? 0) >= h.HoldThreshold || (netUpSignal?.EffectiveContribution ?? 0) >= h.HoldThreshold));
                if (result.Count >= 3) return result;
            }

            foreach (var key in new[] { HeuristicBaselineTracker.KeyCpu, HeuristicBaselineTracker.KeyGpu, HeuristicBaselineTracker.KeyDiskIo })
            {
                if (result.Count >= 3) break;
                var sig = h.Signals.FirstOrDefault(s => s.SignalKey == key);
                if (sig is null || sig.Status == SignalReliabilityStatus.Unavailable || (sig.EffectiveContribution < 0.3 && !sig.IsRelativeSurge))
                    continue;
                var topProc = key switch
                {
                    HeuristicBaselineTracker.KeyCpu => t.TopCpuProcessName,
                    HeuristicBaselineTracker.KeyGpu => t.TopGpuProcessName,
                    HeuristicBaselineTracker.KeyDiskIo => t.TopDiskProcessName,
                    _ => null
                };
                var app = !string.IsNullOrWhiteSpace(topProc) ? $" ({HeuristicAutoSleepEvaluator.FriendlyAppName(topProc)})" : string.Empty;
                result.Add(new StatusItem(sig.DisplayName, $"{sig.CurrentReadingText}{app}", sig.ReasonText, sig.EffectiveContribution >= h.HoldThreshold || sig.IsRelativeSurge));
            }
        }

        // Fill remaining slots with Fixes / Wake-ups / Sleep timing
        foreach (var item in narrated.Items)
        {
            if (result.Count >= 3) break;
            if (item.Title is "Fixes" or "Wake-ups" or "Battery" or "Woke by itself" or "Work done")
            {
                result.Add(item);
            }
        }

        return result;
    }

    /// <summary>
    /// What a request row says: concise single-line plain English, with the full explanation in the tooltip.
    /// </summary>
    private (string Name, string Reason, string? ToolTip) DescribeRequestRow(
        ExternalRequestInfo info, string windowsReason, bool isOwnHold)
    {
        var cleanCaller = BlockerEntityRowViewModel.FormatCleanCallerName(info.CallerName);
        var friendly = HeuristicAutoSleepEvaluator.FriendlyRequestName(info);
        // "Microsoft Edge (msedge.exe)", "Audio output (Legacy Kernel Caller)"; plain names stay clean without NT paths
        var plain = info.CallerType == CallerType.Process
            ? System.IO.Path.GetFileNameWithoutExtension(cleanCaller)
            : cleanCaller;
        var name = !string.Equals(friendly, plain, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(friendly, cleanCaller, StringComparison.OrdinalIgnoreCase)
            ? $"{friendly} ({cleanCaller})"
            : cleanCaller;
        if (isOwnHold)
        {
            var own = $"WakeGuard itself, {_ownHoldReason}";
            return (name, own, own);
        }
        var live = _latestLive;
        var isAudioReq = HeuristicAutoSleepEvaluator.IsAudioDriverRequest(info)
                         || windowsReason.Contains("audio stream is currently in use", StringComparison.OrdinalIgnoreCase);
        if (isAudioReq)
        {
            var playing = live?.Telemetry?.ActiveAudioPlaybackApps;
            var shortAudio = playing is { Count: > 0 }
                ? $"Playing audio from {HeuristicAutoSleepEvaluator.FriendlyAppName(playing[0])}"
                : "Audio stream open, no sound playing";
            if (live is { Mode: SleepControlMode.Heuristic, HeuristicEval.Phase: HeuristicPhase.ActiveUse })
            {
                shortAudio += " · judged once idle";
            }
            var fullAudio = live is { Mode: SleepControlMode.Heuristic, HeuristicEval.WakelockNotes: { } audioNotes }
                            && audioNotes.TryGetValue(info.CanonicalKey ?? info.CallerName, out var aNote)
                ? aNote.Full
                : shortAudio;
            return (name, shortAudio, fullAudio);
        }
        if (live is { Mode: SleepControlMode.Heuristic, HeuristicEval.WakelockNotes: { } notes }
            && notes.TryGetValue(info.CanonicalKey ?? info.CallerName, out var note))
        {
            var compact = note.Summary
                .Replace("not judged while you're using the PC", "judged once idle", StringComparison.OrdinalIgnoreCase)
                .Replace("An audio stream is currently in use. · ", string.Empty, StringComparison.OrdinalIgnoreCase);
            return (name, compact, note.Full);
        }
        var seems = live?.Telemetry is { } tm ? HeuristicAutoSleepEvaluator.InferRequestActivity(info, tm) : null;
        if (!string.IsNullOrWhiteSpace(windowsReason))
        {
            var cleanWin = windowsReason.Trim().TrimEnd('.');
            var text = seems is null ? cleanWin : $"{cleanWin} · {char.ToUpperInvariant(seems[0])}{seems[1..]}";
            return (name, text, text);
        }
        var guess = seems is null ? "No reason given" : $"No reason given · {char.ToUpperInvariant(seems[0])}{seems[1..]}";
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
        var activeMitigations = _sleepControl.GetActiveRequestMitigations();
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
            var isTempOverridden = !isBlocking && group.Any(x => x.Classification == RequestClassification.TemporarilyOverridden);
            var isOwnHold = !isBlocking && !isTempOverridden && group.Any(x => x.Classification == RequestClassification.WakeGuardHold);
            // Hide WakeGuard's own self-hold row when the user is simply active at the PC in Heuristic mode
            if (isOwnHold && _latestLive is { Mode: SleepControlMode.Heuristic, HeuristicEval.Phase: HeuristicPhase.ActiveUse })
            {
                continue;
            }
            var mitigationId = isTempOverridden
                ? activeMitigations.FirstOrDefault(m =>
                    string.Equals(m.CanonicalKey, first.Identity.CanonicalKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(m.TargetName, first.Identity.CanonicalName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(m.RawTargetName, first.Request.RawCallerName, StringComparison.OrdinalIgnoreCase))?.MitigationId
                : null;

            var reason = string.Join(" | ", group
                .Select(g => g.Request.Reason)
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Distinct(StringComparer.Ordinal));

            eval.AudioAttributions.TryGetValue(first.Request.RawCallerName, out var audioAttr);
            var described = DescribeRequestRow(
                new ExternalRequestInfo(
                    first.Identity.CanonicalName, allFlags, false, first.Identity.CallerType, first.Identity.CanonicalKey,
                    first.Request.RawCallerName, string.IsNullOrWhiteSpace(reason) ? null : reason),
                reason,
                isOwnHold);

            desired.Add(new ActiveRequestRowViewModel
            {
                CallerType = first.Identity.CallerType,
                CallerTypeText = first.Identity.CallerType.ToPowerCfgToken(),
                DisplayName = described.Name,
                OverrideName = first.Identity.CanonicalName,
                RawCallerName = first.Request.RawCallerName,
                CanonicalKey = first.Identity.CanonicalKey,
                RequestFlags = allFlags,
                BlockingFlags = blockingFlags,
                IsDisplayViolating = eval.IsDisplayViolating,
                IsActiveUseUnjudged = isBlocking
                    && (blockingFlags & ActiveRequestRowViewModel.SystemSleepHoldMask) != 0
                    && _latestLive is { Mode: SleepControlMode.Heuristic, HeuristicEval.Phase: HeuristicPhase.ActiveUse },
                MitigationId = mitigationId,
                OverridableFlags = overridableFlags,
                RequestTypesText = PowerRequestTypeHelper.FormatFlags(allFlags).Replace(",", ", "),
                RequestTypesToolTip = PlainEnglishTooltips.ExplainRequestFlags(allFlags),
                ReasonText = described.Reason,
                ReasonToolTip = described.ToolTip,
                AudioAttributionText = audioAttr?.Summary,
                AudioAttribution = audioAttr,
                Classification = isBlocking ? RequestClassification.Blocking
                    : isTempOverridden ? RequestClassification.TemporarilyOverridden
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
                || cur.BlockingFlags != next.BlockingFlags
                || cur.IsDisplayViolating != next.IsDisplayViolating
                || cur.IsActiveUseUnjudged != next.IsActiveUseUnjudged
                || !string.Equals(cur.MitigationId, next.MitigationId, StringComparison.OrdinalIgnoreCase)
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
                fallback?.HoldThreshold ?? 0.45,
                fallback?.ReleaseThreshold ?? 0.27);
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
            DisplayCountdownText = "Held";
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
                     && (PowerRequestTypeHelper.ToFlag(r.Request.Category) & ActiveRequestRowViewModel.SystemSleepHoldMask) != 0))
        {
            SleepCountdownText = "Held";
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
            if (row.IsTemporarilyOverridden)
            {
                if (string.IsNullOrWhiteSpace(row.MitigationId))
                {
                    _notifyFeedback($"Temporary override ID unavailable for '{row.DisplayName}'.", true);
                    return;
                }

                var undone = await _sleepControl.UndoHeuristicMitigationAsync(row.MitigationId);
                if (!undone)
                {
                    _notifyFeedback($"Temporary override for '{row.DisplayName}' was already cleared.", true);
                    return;
                }

                _notifyFeedback($"Reverted temporary Heuristic override for {row.DisplayName}.", false);
            }
            else if (row.IsBlocking)
            {
                if (!row.CanOverride)
                {
                    _notifyFeedback($"'{row.DisplayName}' only holds non-overridable request types ({row.RequestTypesText}).", true);
                    return;
                }

                var targetName = row.CallerType == CallerType.Driver ? row.RawCallerName : row.OverrideName ?? row.DisplayName;
                var cmd = CommandBuilder.BuildSetOverride(row.CallerType, targetName, row.OverridableFlags);
                if (!await _dialogService.ConfirmWriteCommandsAsync(
                        $"Override {row.DisplayName}",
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
                        $"Restore {row.DisplayName}",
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

    private void UpdatePlanChip()
    {
        var live = _latestLive;
        var plan = _latest?.ActivePlan;
        var mode = live?.Mode ?? CurrentMode;

        string primaryLine;
        string chipText;
        if (live is not null && mode == SleepControlMode.Heuristic)
        {
            var profile = live.Settings.Heuristic.Sensitivity.ToString();
            if (live.Settings.Heuristic.FollowWindowsTimers && plan is { IsSleepTimeoutNever: false })
            {
                var winSleep = FormatTimeout(false, plan.SleepTimeoutSeconds);
                chipText = $"Heuristic · {profile} · Windows timers ({winSleep})";
                primaryLine = $"WakeGuard Heuristic ({profile}) following Windows sleep timer ({winSleep})";
            }
            else
            {
                var onBattery = live.Telemetry?.IsOnBattery == true;
                var hCfg = live.Settings.Heuristic;
                var customMin = onBattery ? hCfg.CustomQuietMinutesBattery : hCfg.CustomQuietMinutesAc;
                var fallbackMin = customMin > 0
                    ? Math.Clamp(customMin, 1, 240)
                    : hCfg.Sensitivity switch
                    {
                        HeuristicSensitivity.Conservative => onBattery ? 10 : 15,
                        HeuristicSensitivity.Responsive => onBattery ? 4 : 5,
                        _ => onBattery ? 7 : 10
                    };
                var target = live.HeuristicEval is { QuietTarget: var qt } && qt > TimeSpan.Zero
                    ? qt
                    : TimeSpan.FromMinutes(fallbackMin);
                chipText = $"Heuristic · {profile} · ~{FormatChipDuration(target)} target";
                primaryLine = $"WakeGuard Heuristic ({profile}) · ~{FormatChipDuration(target)} quiet target";
            }
        }
        else if (live is not null && mode == SleepControlMode.AutoSleep)
        {
            var disp = live.Settings.AutoSleep.DisplayIdleFilter != IdleInputFilter.Off ? $"{live.Settings.AutoSleep.DisplayIdleMinutes}m" : "off";
            var slp = live.Settings.AutoSleep.SleepIdleFilter != IdleInputFilter.Off ? $"{live.Settings.AutoSleep.SleepIdleMinutes}m" : "off";
            chipText = $"Auto-Sleep · screen {disp} · sleep {slp}";
            primaryLine = $"WakeGuard Auto-Sleep Guard · screen {disp} · sleep {slp}";
        }
        else if (live is not null && mode == SleepControlMode.KeepAwake)
        {
            chipText = live.KeepAwakeEval?.RemainingTimer is { } rem
                ? $"Keep Awake · {FormatChipDuration(rem)} left"
                : "Keep Awake · Until stopped";
            primaryLine = chipText;
        }
        else if (plan is not null)
        {
            chipText = $"Monitor Only · {plan.SchemeName} · screen {FormatTimeout(plan.IsDisplayTimeoutNever, plan.DisplayTimeoutSeconds)} · sleep {FormatTimeout(plan.IsSleepTimeoutNever, plan.SleepTimeoutSeconds)}";
            primaryLine = "Monitor Only (Windows controls sleep timers)";
        }
        else
        {
            chipText = "Monitor Only";
            primaryLine = "Monitor Only";
        }

        PlanChipText = chipText;

        if (plan is not null)
        {
            var dispText = plan.IsDisplayTimeoutNever ? "Never" : $"{plan.DisplayTimeoutSeconds / 60}m";
            var sleepText = plan.IsSleepTimeoutNever ? "Never" : $"{plan.SleepTimeoutSeconds / 60}m";
            var winLine = $"Windows power plan: {plan.SchemeName} · screen {dispText} · sleep {sleepText}";
            if (live is not null && mode == SleepControlMode.Heuristic && live.Settings.Heuristic.FollowWindowsTimers && plan.IsSleepTimeoutNever)
            {
                ActivePlanTooltip = $"{primaryLine}\n{winLine}\nWindows sleep timer is Never — using WakeGuard profile target.";
            }
            else
            {
                ActivePlanTooltip = $"{primaryLine}\n{winLine}";
            }
        }
        else
        {
            ActivePlanTooltip = primaryLine;
        }
    }

    private static string FormatChipDuration(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        if (span.TotalHours >= 1)
        {
            var h = (int)span.TotalHours;
            var m = span.Minutes;
            return m > 0 ? $"{h}h {m}m" : $"{h}h";
        }
        var mins = Math.Max(1, (int)Math.Round(span.TotalMinutes));
        return $"{mins}m";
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
