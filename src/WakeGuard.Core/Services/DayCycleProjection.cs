using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

public enum DayCycleState
{
    Future = 0,
    Sleeping = 1,
    QuietOrDisplayOff = 2,
    Active = 3,
    Blocked = 4
}

public sealed record DayCycleSample(
    double HourFraction,
    double Level,
    DayCycleState State,
    bool IsFuture);

public sealed record DayCycleTransitionMarker(
    double HourFraction,
    string Label,
    string TimeText,
    DayCycleState TargetState,
    string? TooltipText = null);

public sealed record DayCycleGhostWakeMarker(
    double HourFraction,
    string SourceName,
    string TimeText);

public sealed record DayCyclePhaseSegment(
    double StartFraction,
    double EndFraction,
    DayCycleState State,
    string Label);

public sealed record DayCycleProjectionResult(
    DateOnly LocalDate,
    double NowFraction,
    bool HasHistory,
    string SummaryText,
    IReadOnlyList<DayCycleSample> Samples,
    IReadOnlyList<DayCycleTransitionMarker> Transitions,
    IReadOnlyList<DayCycleGhostWakeMarker> GhostWakes,
    IReadOnlyList<DayCyclePhaseSegment> PhaseSegments);

/// <summary>
/// Pure projection building the Dashboard 24-hour Sleep/Wake &amp; Activity cycle curve,
/// transition markers, ghost-wake indicators, and contiguous phase summary segments.
/// </summary>
public static class DayCycleProjector
{
    private const int SampleSteps = 144; // 10-minute intervals across 24 hours

    public static DayCycleProjectionResult Build(
        DateOnly localDate,
        IReadOnlyList<TimelineBarSegment> barSegments,
        IReadOnlyList<GhostWakeIncident> ghostWakes,
        DateTimeOffset nowLocal)
    {
        var todayLocal = DateOnly.FromDateTime(nowLocal.DateTime);
        var isToday = localDate == todayLocal;
        var isFutureDate = localDate > todayLocal;
        var nowFraction = isToday
            ? Math.Clamp(nowLocal.TimeOfDay.TotalHours / 24.0, 0.0, 1.0)
            : isFutureDate ? 0.0 : 1.0;

        var spanSegments = barSegments.Where(s => !s.IsMarker).ToList();
        var markers = barSegments.Where(s => s.IsMarker).ToList();

        var localGhostWakes = ghostWakes
            .Select(g => (Incident: g, LocalTime: g.WakeTimeUtc.ToOffset(nowLocal.Offset)))
            .Where(x => DateOnly.FromDateTime(x.LocalTime.DateTime) == localDate)
            .OrderBy(x => x.LocalTime)
            .Select(x =>
            {
                var frac = Math.Clamp(x.LocalTime.TimeOfDay.TotalHours / 24.0, 0.0, 1.0);
                return new DayCycleGhostWakeMarker(
                    frac,
                    string.IsNullOrWhiteSpace(x.Incident.RawWakeSource) ? "Unknown wake" : x.Incident.RawWakeSource,
                    x.LocalTime.ToString("HH:mm"));
            })
            .ToList();

        var samples = new List<DayCycleSample>(SampleSteps + 1);
        for (var i = 0; i <= SampleSteps; i++)
        {
            var fraction = (double)i / SampleSteps;
            var hour = fraction * 24.0;
            var isFuture = isFutureDate || (isToday && fraction > nowFraction + (1.0 / (SampleSteps * 2.0)));

            var state = isFuture
                ? DayCycleState.Future
                : ResolveStateAtHour(hour, spanSegments);

            samples.Add(new DayCycleSample(fraction, LevelForState(state), state, isFuture));
        }

        var transitionMarkers = ExtractTransitions(spanSegments, markers, nowFraction, isFutureDate);
        var phaseSegments = BuildPhaseSegments(samples);

        var hasHistory = barSegments.Count > 0 || localGhostWakes.Count > 0;
        var summaryText = !hasHistory
            ? isToday
                ? "No sleep or power-blocker transitions recorded yet today"
                : $"No events recorded for {localDate:yyyy-MM-dd}"
            : isToday
                ? "Today's sleep, quiet, and activity cycle"
                : $"{localDate:ddd MMM d} — 24-hour sleep & activity cycle";

        return new DayCycleProjectionResult(
            LocalDate: localDate,
            NowFraction: nowFraction,
            HasHistory: hasHistory,
            SummaryText: summaryText,
            Samples: samples,
            Transitions: transitionMarkers,
            GhostWakes: localGhostWakes,
            PhaseSegments: phaseSegments);
    }

    private static DayCycleState ResolveStateAtHour(double hour, IReadOnlyList<TimelineBarSegment> spans)
    {
        var matched = DayCycleState.Active;
        var highestPriority = 0;

        foreach (var seg in spans)
        {
            if (hour < seg.StartHour || hour > seg.EndHour)
            {
                continue;
            }

            var (state, priority) = MapSegmentKind(seg.SegmentKind, seg.Category);
            if (priority >= highestPriority)
            {
                highestPriority = priority;
                matched = state;
            }
        }

        return matched;
    }

    private static (DayCycleState State, int Priority) MapSegmentKind(string kind, TimelineCategory category)
    {
        if (kind.Contains("Blocked", StringComparison.OrdinalIgnoreCase)
            || category is TimelineCategory.DisplayBlocked or TimelineCategory.SleepBlocked)
        {
            return (DayCycleState.Blocked, 4);
        }

        if (kind.Contains("Sleep", StringComparison.OrdinalIgnoreCase)
            || kind.Contains("PoweredOff", StringComparison.OrdinalIgnoreCase)
            || category == TimelineCategory.SleepResume)
        {
            return (DayCycleState.Sleeping, 3);
        }

        if (kind.Contains("DisplayOff", StringComparison.OrdinalIgnoreCase)
            || kind.Contains("Dimmed", StringComparison.OrdinalIgnoreCase)
            || category == TimelineCategory.DisplayTransition)
        {
            return (DayCycleState.QuietOrDisplayOff, 2);
        }

        return (DayCycleState.Active, 1);
    }

    private static double LevelForState(DayCycleState state) =>
        state switch
        {
            DayCycleState.Sleeping => 0.14,
            DayCycleState.QuietOrDisplayOff => 0.42,
            DayCycleState.Active => 0.72,
            DayCycleState.Blocked => 0.94,
            _ => 0.50
        };

    private static List<DayCycleTransitionMarker> ExtractTransitions(
        IReadOnlyList<TimelineBarSegment> spans,
        IReadOnlyList<TimelineBarSegment> markers,
        double maxFraction,
        bool isFutureDate)
    {
        if (isFutureDate)
        {
            return [];
        }

        var raw = new List<DayCycleTransitionMarker>();

        foreach (var s in spans)
        {
            if (s.SegmentKind.Contains("Sleep", StringComparison.OrdinalIgnoreCase)
                || s.SegmentKind.Contains("PoweredOff", StringComparison.OrdinalIgnoreCase))
            {
                var startFrac = Math.Clamp(s.StartHour / 24.0, 0.0, 1.0);
                var endFrac = Math.Clamp(s.EndHour / 24.0, 0.0, 1.0);
                var timeText = FormatHour(s.StartHour);
                if (startFrac > 0.005 && startFrac <= maxFraction)
                {
                    raw.Add(new DayCycleTransitionMarker(startFrac, "Sleep", timeText, DayCycleState.Sleeping, $"Sleep · {timeText}"));
                }
                if (endFrac < 0.995 && endFrac <= maxFraction)
                {
                    var endText = FormatHour(s.EndHour);
                    raw.Add(new DayCycleTransitionMarker(endFrac, "Wake", endText, DayCycleState.Active, $"Wake · {endText}"));
                }
            }
            else if (s.SegmentKind.Contains("DisplayOff", StringComparison.OrdinalIgnoreCase))
            {
                var startFrac = Math.Clamp(s.StartHour / 24.0, 0.0, 1.0);
                if (startFrac > 0.005 && startFrac <= maxFraction)
                {
                    var timeText = FormatHour(s.StartHour);
                    raw.Add(new DayCycleTransitionMarker(startFrac, "Display Off", timeText, DayCycleState.QuietOrDisplayOff, $"Display Off · {timeText}"));
                }
            }
        }

        if (raw.Count == 0)
        {
            foreach (var m in markers.Take(4))
            {
                var frac = Math.Clamp(m.StartHour / 24.0, 0.0, 1.0);
                if (frac <= maxFraction)
                {
                    var timeText = FormatHour(m.StartHour);
                    var label = FormatMarkerShortLabel(m);
                    var tip = string.IsNullOrWhiteSpace(m.TooltipText) ? $"{label} · {timeText}" : m.TooltipText;
                    raw.Add(new DayCycleTransitionMarker(frac, label, timeText, DayCycleState.Active, tip));
                }
            }
        }

        // Deduplicate closely spaced labels (minimum ~8% spacing so guide captions never overlap)
        var filtered = new List<DayCycleTransitionMarker>(6);
        foreach (var item in raw.OrderBy(r => r.HourFraction))
        {
            if (filtered.Count >= 6)
            {
                break;
            }

            if (filtered.Any(existing => Math.Abs(existing.HourFraction - item.HourFraction) < 0.085))
            {
                continue;
            }

            filtered.Add(item);
        }

        return filtered;
    }

    private static List<DayCyclePhaseSegment> BuildPhaseSegments(IReadOnlyList<DayCycleSample> samples)
    {
        if (samples.Count < 2)
        {
            return [];
        }

        var segments = new List<DayCyclePhaseSegment>();
        var currentState = samples[0].State;
        var startFraction = samples[0].HourFraction;

        for (var i = 1; i < samples.Count; i++)
        {
            var s = samples[i];
            if (s.State != currentState)
            {
                segments.Add(new DayCyclePhaseSegment(startFraction, s.HourFraction, currentState, LabelForState(currentState)));
                currentState = s.State;
                startFraction = s.HourFraction;
            }
        }

        segments.Add(new DayCyclePhaseSegment(startFraction, 1.0, currentState, LabelForState(currentState)));
        return segments;
    }

    private static string LabelForState(DayCycleState state) =>
        state switch
        {
            DayCycleState.Sleeping => "Sleep",
            DayCycleState.QuietOrDisplayOff => "Quiet / Display Off",
            DayCycleState.Active => "Awake",
            DayCycleState.Blocked => "Blocked",
            _ => "Upcoming"
        };

    private static string FormatMarkerShortLabel(TimelineBarSegment m)
    {
        var tip = m.TooltipText ?? string.Empty;
        if (tip.Contains("restart", StringComparison.OrdinalIgnoreCase)
            || tip.Contains("reboot", StringComparison.OrdinalIgnoreCase))
        {
            return "Restart";
        }
        if (tip.Contains("shut", StringComparison.OrdinalIgnoreCase)
            || tip.Contains("power off", StringComparison.OrdinalIgnoreCase))
        {
            return "Shutdown";
        }
        if (tip.Contains("boot", StringComparison.OrdinalIgnoreCase)
            || tip.Contains("startup", StringComparison.OrdinalIgnoreCase)
            || tip.Contains("started", StringComparison.OrdinalIgnoreCase))
        {
            return "Boot";
        }
        if (tip.Contains("wake", StringComparison.OrdinalIgnoreCase)
            || tip.Contains("resumed", StringComparison.OrdinalIgnoreCase))
        {
            return "Wake";
        }
        if (tip.Contains("sleep", StringComparison.OrdinalIgnoreCase))
        {
            return "Sleep";
        }
        if (tip.Contains("plan", StringComparison.OrdinalIgnoreCase)
            || m.Category == TimelineCategory.PlanChanged)
        {
            return "Plan Change";
        }
        if (m.Category == TimelineCategory.DisplayTransition)
        {
            return "Display";
        }
        if (m.Category == TimelineCategory.BootShutdown)
        {
            return "Power Event";
        }
        return !string.Equals(m.SegmentKind, "Marker", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(m.SegmentKind)
            ? m.SegmentKind
            : "Event";
    }

    private static string FormatHour(double hour)
    {
        var totalMin = (int)Math.Round(Math.Clamp(hour, 0.0, 24.0) * 60.0);
        if (totalMin >= 24 * 60)
        {
            return "24:00";
        }
        return $"{totalMin / 60:00}:{totalMin % 60:00}";
    }
}
