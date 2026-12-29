using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WakeGuard.App.Services;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.ViewModels;

public sealed class TimelineEntryRowViewModel
{
    public required TimelineEntry Entry { get; init; }
    public required string TimeSpanText { get; init; }
    public required string CategoryBadgeText { get; init; }
    public required string CategoryToolTip { get; init; }
    public required TimelineCategory Category { get; init; }
    public required string Headline { get; init; }
    public required string Details { get; init; }
    public bool HasDetails => IsMeaningfulDetail(Details);
    public string DurationText { get; init; } = "—";
    public string? CulpritName => Entry.CulpritName;
    public long? CulpritEntityId => Entry.CulpritEntityId;
    public bool CanNavigateToCulprit => Entry.CulpritEntityId.HasValue;
    public bool HasCulpritText => !CanNavigateToCulprit && !string.IsNullOrWhiteSpace(Entry.CulpritName);
    public string? AudioSessionsSummary => Entry.AudioSessionsSummary;
    public bool HasAudioSummary => !string.IsNullOrWhiteSpace(AudioSessionsSummary);
    public string SourceText => Entry.EventId is { } id ? $"{Entry.SourceKind} ({id})" : Entry.SourceKind;
    public string FullSummaryTooltip => HasDetails ? $"{Headline}\n\n{Details}" : Headline;
    public string TechnicalDetails => Entry.TechnicalDetails ?? FullSummaryTooltip;
    public string? EntryKey => Entry.EntryKey;
    public bool IsStatusBad => Category is TimelineCategory.DisplayBlocked or TimelineCategory.SleepBlocked;
    public bool IsStatusAccent => Category == TimelineCategory.SleepResume;
    public bool IsStatusOk => Category == TimelineCategory.DisplayTransition;
    public bool IsStatusWarn => Category is TimelineCategory.PlanChanged or TimelineCategory.BootShutdown;

    public static bool IsMeaningfulDetail(string? details) =>
        !string.IsNullOrWhiteSpace(details)
        && !string.Equals(details.Trim(), "Details in Technical Details", StringComparison.OrdinalIgnoreCase);
}

public sealed partial class TimelineViewModel : ObservableObject, IDisposable
{
    private readonly DayTimelineService _timelineService;
    private readonly DialogService _dialogService;
    private readonly Action<long> _onNavigateToEntity;
    private readonly Action<string?, bool> _notifyFeedback;
    private readonly Func<IReadOnlyList<GhostWakeIncident>>? _getRecentGhostWakes;

    private CancellationTokenSource? _loadCts;
    private IReadOnlyList<TimelineEntry> _plainEntries = [];
    private IReadOnlyList<TimelineEntry> _rawEntries = [];
    private bool _hasLoadedOnce;

    public TimelineViewModel(
        DayTimelineService timelineService,
        DialogService dialogService,
        Action<long> onNavigateToEntity,
        Action<string?, bool> notifyFeedback,
        Func<IReadOnlyList<GhostWakeIncident>>? getRecentGhostWakes = null)
    {
        _timelineService = timelineService;
        _dialogService = dialogService;
        _onNavigateToEntity = onNavigateToEntity;
        _notifyFeedback = notifyFeedback;
        _getRecentGhostWakes = getRecentGhostWakes;

        RefreshRecentGhostWakes();
    }

    public ObservableCollection<TimelineEntryRowViewModel> FilteredEntries { get; } = [];
    public ObservableCollection<GhostWakeRowViewModel> RecentGhostWakes { get; } = [];
    public IReadOnlyList<TimelineBarSegment> BarSegments { get; private set; } = [];

    [ObservableProperty] private DateTime _selectedDate = DateTime.Today;
    [ObservableProperty] private string _selectedFilter = "All";
    [ObservableProperty] private bool _isTechnicalView;
    [ObservableProperty] private bool _isDetailPanelVisible;
    [ObservableProperty] private TimelineEntryRowViewModel? _selectedEntry;
    [ObservableProperty] private string _selectedTechnicalDetails = string.Empty;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _eventLogWarning;
    [ObservableProperty] private bool _hasNoEntries = true;
    [ObservableProperty] private bool _hasRecentGhostWakes;
    [ObservableProperty] private string _daySummaryText = "Select Sleep Timeline to load today's events.";

    public void RefreshRecentGhostWakes()
    {
        var items = _getRecentGhostWakes?.Invoke() ?? [];
        CollectionSync.Sync(
            RecentGhostWakes, items,
            g => $"{g.WakeTimeUtc.UtcTicks}|{g.CanonicalWakeSource}",
            r => $"{r.WakeTimeUtc.UtcTicks}|{r.CanonicalWakeSource}",
            g => new GhostWakeRowViewModel(g),
            (_, _) => { });
        HasRecentGhostWakes = RecentGhostWakes.Count > 0;
    }

    public string DetailPanelToggleLabel => IsDetailPanelVisible ? "Hide Details" : "Details";
    public bool HasSelectedEntry => SelectedEntry is not null;

    public bool IsFilterAll
    {
        get => SelectedFilter == "All";
        set { if (value) SelectedFilter = "All"; }
    }

    public bool IsFilterViolations
    {
        get => SelectedFilter == "Violations Only";
        set { if (value) SelectedFilter = "Violations Only"; }
    }

    public bool IsFilterSleepWake
    {
        get => SelectedFilter == "Sleep / Wake";
        set { if (value) SelectedFilter = "Sleep / Wake"; }
    }

    public bool IsFilterDisplay
    {
        get => SelectedFilter == "Display";
        set { if (value) SelectedFilter = "Display"; }
    }

    public bool IsFilterPlan
    {
        get => SelectedFilter == "Power Plan";
        set { if (value) SelectedFilter = "Power Plan"; }
    }

    public bool IsFilterBoot
    {
        get => SelectedFilter == "Boot / Shutdown";
        set { if (value) SelectedFilter = "Boot / Shutdown"; }
    }

    public event EventHandler? BarSegmentsUpdated;
    public event EventHandler<TimelineEntryRowViewModel>? ScrollToEntryRequested;

    partial void OnSelectedDateChanged(DateTime value)
    {
        _ = LoadSelectedDayAsync();
    }

    partial void OnSelectedFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterViolations));
        OnPropertyChanged(nameof(IsFilterSleepWake));
        OnPropertyChanged(nameof(IsFilterDisplay));
        OnPropertyChanged(nameof(IsFilterPlan));
        OnPropertyChanged(nameof(IsFilterBoot));
        ApplyFilter();
    }

    partial void OnIsTechnicalViewChanged(bool value)
    {
        UpdateDaySummary();
        ApplyFilter();
    }

    partial void OnIsDetailPanelVisibleChanged(bool value) =>
        OnPropertyChanged(nameof(DetailPanelToggleLabel));

    partial void OnSelectedEntryChanged(TimelineEntryRowViewModel? value)
    {
        SelectedTechnicalDetails = value?.TechnicalDetails ?? string.Empty;
        OnPropertyChanged(nameof(HasSelectedEntry));
    }

    public Task EnsureLoadedAsync() =>
        _hasLoadedOnce ? Task.CompletedTask : LoadSelectedDayAsync();

    [RelayCommand]
    private void PrevDay() => SelectedDate = SelectedDate.AddDays(-1);

    [RelayCommand]
    private void NextDay() => SelectedDate = SelectedDate.AddDays(1);

    [RelayCommand]
    private void Today()
    {
        if (SelectedDate.Date == DateTime.Today)
        {
            _ = LoadSelectedDayAsync();
        }
        else
        {
            SelectedDate = DateTime.Today;
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadSelectedDayAsync();

    [RelayCommand]
    private void ToggleDetailPanel() => IsDetailPanelVisible = !IsDetailPanelVisible;

    [RelayCommand]
    private void CloseDetailPanel() => IsDetailPanelVisible = false;

    [RelayCommand]
    private void SelectFilter(string? filter)
    {
        if (!string.IsNullOrWhiteSpace(filter))
        {
            SelectedFilter = filter;
        }
    }

    [RelayCommand]
    private void ToggleTechnicalView() => IsTechnicalView = !IsTechnicalView;

    [RelayCommand]
    private async Task CopyTechnicalDetailsAsync()
    {
        if (!string.IsNullOrWhiteSpace(SelectedTechnicalDetails)
            && await _dialogService.CopyToClipboardAsync(SelectedTechnicalDetails))
        {
            _notifyFeedback("Copied timeline technical details to clipboard.", false);
        }
    }

    [RelayCommand]
    private void NavigateToCulprit(TimelineEntryRowViewModel? row)
    {
        if (row?.CulpritEntityId is { } entityId)
        {
            _onNavigateToEntity(entityId);
        }
    }

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        var path = await _dialogService.PickSaveFileAsync(
            "Export Sleep Timeline to CSV",
            $"wakeguard_timeline_{SelectedDate:yyyyMMdd}.csv",
            "csv",
            "CSV files");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var csv = CsvExporter.ExportTimeline(FilteredEntries.Select(r => r.Entry), TimeZoneInfo.Local);
        await File.WriteAllTextAsync(path, csv);
        _notifyFeedback($"Exported {FilteredEntries.Count} timeline row(s) to {Path.GetFileName(path)}.", false);
    }

    public void SelectByBarSegment(TimelineBarSegment segment)
    {
        if (string.IsNullOrWhiteSpace(segment.LinkedEntryKey))
        {
            return;
        }

        // If the target entry is currently filtered out, switch to All or Technical View as needed
        var match = FilteredEntries.FirstOrDefault(e => string.Equals(e.EntryKey, segment.LinkedEntryKey, StringComparison.Ordinal));
        if (match is null && SelectedFilter != "All")
        {
            SelectedFilter = "All";
            match = FilteredEntries.FirstOrDefault(e => string.Equals(e.EntryKey, segment.LinkedEntryKey, StringComparison.Ordinal));
        }

        if (match is null && IsTechnicalView)
        {
            IsTechnicalView = false;
            match = FilteredEntries.FirstOrDefault(e => string.Equals(e.EntryKey, segment.LinkedEntryKey, StringComparison.Ordinal));
        }

        if (match is not null)
        {
            SelectedEntry = match;
            IsDetailPanelVisible = true;
            ScrollToEntryRequested?.Invoke(this, match);
        }
    }

    public async Task LoadSelectedDayAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        _hasLoadedOnce = true;
        IsLoading = true;
        EventLogWarning = null;

        try
        {
            var dateOnly = DateOnly.FromDateTime(SelectedDate);
            var result = await _timelineService.LoadDayTimelineAsync(dateOnly, TimeZoneInfo.Local, cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            _plainEntries = result.Entries;
            _rawEntries = result.RawEntriesList;
            BarSegments = result.BarSegments;
            EventLogWarning = result.EventLogWarning;

            UpdateDaySummary();
            ApplyFilter();
            RefreshRecentGhostWakes();
            BarSegmentsUpdated?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer date selection or refresh
        }
        catch (Exception ex)
        {
            EventLogWarning = $"Failed to load timeline: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsLoading = false;
            }
        }
    }

    private void UpdateDaySummary()
    {
        var activeSource = IsTechnicalView ? _rawEntries : _plainEntries;
        var dateOnly = DateOnly.FromDateTime(SelectedDate);
        var violCount = activeSource.Count(e => e.Category is TimelineCategory.DisplayBlocked or TimelineCategory.SleepBlocked);
        DaySummaryText = $"{DisplayFormatHelper.FormatLocalDate(dateOnly)} · {DisplayFormatHelper.Pluralize(activeSource.Count, "event")} · {DisplayFormatHelper.Pluralize(violCount, "violation span")}";
    }

    private void ApplyFilter()
    {
        var prevKey = SelectedEntry?.EntryKey;
        FilteredEntries.Clear();
        var tz = TimeZoneInfo.Local;
        var sourceList = (IsTechnicalView ? _rawEntries : _plainEntries)
            .OrderByDescending(e => e.StartUtc)
            .ThenByDescending(e => e.EndUtc ?? e.StartUtc);

        foreach (var entry in sourceList)
        {
            var matches = SelectedFilter switch
            {
                "Violations Only" => entry.Category is TimelineCategory.DisplayBlocked or TimelineCategory.SleepBlocked,
                "Sleep / Wake" => entry.Category == TimelineCategory.SleepResume,
                "Display" => entry.Category is TimelineCategory.DisplayTransition or TimelineCategory.DisplayBlocked,
                "Power Plan" => entry.Category == TimelineCategory.PlanChanged,
                "Boot / Shutdown" => entry.Category == TimelineCategory.BootShutdown,
                _ => true
            };

            if (!matches)
            {
                continue;
            }

            var startLocal = TimeZoneInfo.ConvertTime(entry.StartUtc, tz);
            var timeText = entry.EndUtc is { } end
                ? $"{startLocal:HH:mm} → {TimeZoneInfo.ConvertTime(end, tz):HH:mm}"
                : startLocal.ToString("HH:mm:ss");

            FilteredEntries.Add(new TimelineEntryRowViewModel
            {
                Entry = entry,
                TimeSpanText = timeText,
                CategoryBadgeText = FormatCategoryLabel(entry.Category),
                CategoryToolTip = ExplainCategory(entry.Category),
                Category = entry.Category,
                Headline = entry.Headline,
                Details = entry.Details,
                DurationText = entry.Duration is { } d ? DayTimelineService.FormatCompactDuration(d) : "—"
            });
        }

        HasNoEntries = FilteredEntries.Count == 0;
        SelectedEntry = prevKey is not null
            ? FilteredEntries.FirstOrDefault(e => string.Equals(e.EntryKey, prevKey, StringComparison.Ordinal))
              ?? FilteredEntries.FirstOrDefault()
            : FilteredEntries.FirstOrDefault();
    }

    private static string FormatCategoryLabel(TimelineCategory category) =>
        category switch
        {
            TimelineCategory.DisplayBlocked => "Display Blocked",
            TimelineCategory.SleepBlocked => "Sleep Blocked",
            TimelineCategory.DisplayTransition => "Display",
            TimelineCategory.SleepResume => "Sleep / Wake",
            TimelineCategory.PlanChanged => "Power Plan",
            TimelineCategory.BootShutdown => "Boot / Shutdown",
            _ => category.ToString()
        };

    private static string ExplainCategory(TimelineCategory category) =>
        category switch
        {
            TimelineCategory.DisplayBlocked => "Monitors stayed on past your Display timeout because an app or driver held a DISPLAY request.",
            TimelineCategory.SleepBlocked => "PC stayed awake past your Sleep timeout because a request kept Windows from sleeping.",
            TimelineCategory.DisplayTransition => "Screen lock, unlock, or monitor wake/sleep state transition.",
            TimelineCategory.SleepResume => "PC entered standard sleep (sleep to RAM) or woke back up (including wake source).",
            TimelineCategory.PlanChanged => "Active Windows power plan changed (by Windows or a third-party power utility).",
            TimelineCategory.BootShutdown => "PC startup, shutdown, or restart event.",
            _ => string.Empty
        };

    public void Dispose()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
    }
}
