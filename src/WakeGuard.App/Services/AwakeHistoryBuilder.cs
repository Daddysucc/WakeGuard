using WakeGuard.App.Controls;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Turns stored history into the dashboard chart's data for a rolling window ending now: the heuristic's
/// per-minute score, a strip of what the PC was doing (asleep, you using it, background work, idle, blocked), and
/// guides for each sleep and wake. Sleep spans come from the same day timelines the Timeline page shows.
/// </summary>
public static class AwakeHistoryBuilder
{
    public static AwakeHistoryData Build(
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        IReadOnlyList<HeuristicHistoryPoint> history,
        IReadOnlyList<(DateOnly LocalDate, IReadOnlyList<TimelineBarSegment> Segments)> days,
        TimeZoneInfo zone,
        double fallbackHoldThreshold,
        double fallbackReleaseThreshold)
    {
        var latestValid = history.Count > 0
            && history[^1].HoldThreshold <= 0.525
            && history[^1].ReleaseThreshold < history[^1].HoldThreshold;
        var hold = latestValid ? history[^1].HoldThreshold : fallbackHoldThreshold;
        var release = latestValid ? history[^1].ReleaseThreshold : fallbackReleaseThreshold;
        var useNormalized = hold <= 0.525;

        var points = history
            .Where(p => p.MinuteUtc >= startUtc && p.MinuteUtc <= endUtc)
            .OrderBy(p => p.MinuteUtc)
            .Select(p => new ChartScorePoint(
                p.MinuteUtc,
                useNormalized ? NormalizeScoreForChart(p.Score, p.HoldThreshold, hold) : p.Score,
                p.IsHolding,
                p.Phase,
                p.Label))
            .ToList();

        var spans = new List<(DateTimeOffset Start, DateTimeOffset End, string Kind, string Tip)>();
        foreach (var (date, segments) in days)
        {
            var (dayStartUtc, dayEndUtc) = DayTimelineService.GetLocalDayUtcBounds(date, zone);
            foreach (var seg in segments.Where(s => !s.IsMarker))
            {
                var start = FromDayHour(dayStartUtc, dayEndUtc, seg.StartHour);
                var end = FromDayHour(dayStartUtc, dayEndUtc, seg.EndHour);
                if (end <= startUtc || start >= endUtc || end <= start) continue;
                spans.Add((start < startUtc ? startUtc : start, end > endUtc ? endUtc : end, seg.SegmentKind, seg.TooltipText));
            }
        }

        spans = MergeAcrossMidnight(spans);

        // Per-minute state: what the heuristic saw, overridden by blocked spans, then by sleep / power-off
        var minutes = Math.Max(1, (int)Math.Ceiling((endUtc - startUtc).TotalMinutes));
        var kinds = new ChartStateKind[minutes];
        var tips = new string?[minutes];
        Array.Fill(kinds, ChartStateKind.Awake);

        foreach (var p in points)
        {
            var i = Index(p.TimeUtc);
            if (i < 0 || i >= minutes) continue;
            kinds[i] = p.Phase switch
            {
                HeuristicPhase.ActiveUse when IsGame(p.Label) => ChartStateKind.Gaming,
                HeuristicPhase.ActiveUse => ChartStateKind.YouActive,
                HeuristicPhase.BackgroundWork => ChartStateKind.BackgroundWork,
                HeuristicPhase.Disarmed => ChartStateKind.Awake,
                _ => ChartStateKind.Idle
            };
        }

        foreach (var s in spans.Where(s => s.Kind == "SleepBlocked"))
        {
            Fill(s.Start, s.End, ChartStateKind.Blocked, s.Tip, onlyIfAwake: true);
        }

        foreach (var s in spans.Where(s => s.Kind is "Sleep" or "PoweredOff"))
        {
            Fill(s.Start, s.End, s.Kind == "Sleep" ? ChartStateKind.Asleep : ChartStateKind.PoweredOff, s.Tip, onlyIfAwake: false);
        }

        var states = new List<ChartStateSpan>();
        var runStart = 0;
        for (var i = 1; i <= minutes; i++)
        {
            if (i < minutes && kinds[i] == kinds[runStart] && tips[i] == tips[runStart]) continue;
            states.Add(new ChartStateSpan(
                startUtc.AddMinutes(runStart),
                i == minutes ? endUtc : startUtc.AddMinutes(i),
                kinds[runStart],
                tips[runStart] ?? Describe(kinds[runStart])));
            runStart = i;
        }

        var markers = new List<ChartMarker>();
        foreach (var s in spans.Where(s => s.Kind is "Sleep" or "PoweredOff").OrderBy(s => s.Start))
        {
            var what = s.Kind == "Sleep" ? "Slept" : "Shut down";
            if (s.Start > startUtc) markers.Add(new ChartMarker(s.Start, what, s.Tip));
            if (s.End < endUtc) markers.Add(new ChartMarker(s.End, "Woke", s.Tip));
        }

        var screenOff = spans
            .Where(s => s.Kind == "DisplayOff")
            .Select(s => new ChartStateSpan(s.Start, s.End, ChartStateKind.Idle, "Screen off"))
            .ToList();

        return new AwakeHistoryData(startUtc, endUtc, points, hold, release, Merge(states), markers, screenOff);

        int Index(DateTimeOffset t) => (int)Math.Floor((t - startUtc).TotalMinutes);

        void Fill(DateTimeOffset s, DateTimeOffset e, ChartStateKind kind, string tip, bool onlyIfAwake)
        {
            var a = Math.Max(0, Index(s));
            var b = Math.Min(minutes, (int)Math.Ceiling((e - startUtc).TotalMinutes));
            for (var i = a; i < b; i++)
            {
                if (onlyIfAwake && kinds[i] is ChartStateKind.Asleep or ChartStateKind.PoweredOff) continue;
                kinds[i] = kind;
                tips[i] = tip;
            }
        }
    }

    /// <summary>
    /// Each day's timeline stops its spans at midnight, so one night of sleep arrives as two spans. Joins
    /// spans of the same kind that touch, so there is no false "woke at 00:00".
    /// </summary>
    private static List<(DateTimeOffset Start, DateTimeOffset End, string Kind, string Tip)> MergeAcrossMidnight(
        List<(DateTimeOffset Start, DateTimeOffset End, string Kind, string Tip)> spans)
    {
        var merged = new List<(DateTimeOffset Start, DateTimeOffset End, string Kind, string Tip)>();
        foreach (var s in spans.OrderBy(s => s.Start))
        {
            var i = merged.FindLastIndex(m => m.Kind == s.Kind);
            if (i >= 0 && s.Start <= merged[i].End.AddMinutes(1) && s.End > merged[i].End)
            {
                merged[i] = merged[i] with { End = s.End };
                continue;
            }

            if (i >= 0 && s.Start >= merged[i].Start && s.End <= merged[i].End)
            {
                continue;
            }

            merged.Add(s);
        }

        return merged;
    }

    /// <summary>
    /// Folds blips shorter than two minutes into their neighbours so the strip reads as a few clear spans,
    /// except sleep, power-off and blocked spans, which are always kept.
    /// </summary>
    private static List<ChartStateSpan> Merge(List<ChartStateSpan> spans)
    {
        var result = new List<ChartStateSpan>();
        foreach (var s in spans)
        {
            var isShortAwakeBlip = (s.EndUtc - s.StartUtc) < TimeSpan.FromMinutes(2)
                                   && s.Kind is ChartStateKind.YouActive or ChartStateKind.Gaming or ChartStateKind.BackgroundWork or ChartStateKind.Idle or ChartStateKind.Awake;
            if (result.Count > 0 && (isShortAwakeBlip || result[^1].Kind == s.Kind)
                && result[^1].Kind is not (ChartStateKind.Asleep or ChartStateKind.PoweredOff or ChartStateKind.Blocked))
            {
                result[^1] = result[^1] with { EndUtc = s.EndUtc };
                continue;
            }

            result.Add(s);
        }

        return result;
    }

    private static bool IsGame(string? label) =>
        label is not null && label.StartsWith("Active game", StringComparison.OrdinalIgnoreCase);

    private static string Describe(ChartStateKind kind) => kind switch
    {
        ChartStateKind.Gaming => "You were playing a game",
        ChartStateKind.YouActive => "You were using the PC",
        ChartStateKind.BackgroundWork => "Background work kept the PC awake",
        ChartStateKind.Idle => "Idle: WakeGuard was waiting out the quiet period",
        ChartStateKind.Blocked => "Sleep was blocked past your timeout",
        ChartStateKind.Asleep => "Asleep",
        ChartStateKind.PoweredOff => "Shut down",
        _ => "Awake (Heuristic mode was not running)"
    };

    public static double NormalizeScoreForChart(double rawScore, double recordedHoldThreshold, double targetHoldThreshold)
    {
        if (!double.IsFinite(rawScore) || rawScore <= 0.0)
        {
            return 0.0;
        }

        if (rawScore <= 1.0 && recordedHoldThreshold <= 0.525)
        {
            return Math.Clamp(rawScore, 0.0, 1.0);
        }

        var oldHold = recordedHoldThreshold > 0.05 ? recordedHoldThreshold : 0.65;
        var newHold = targetHoldThreshold > 0.05 && targetHoldThreshold <= 0.525 ? targetHoldThreshold : 0.45;
        if (rawScore <= oldHold)
        {
            return Math.Clamp((rawScore / oldHold) * newHold, 0.0, 1.0);
        }

        var excess = rawScore - oldHold;
        return Math.Clamp(newHold + (1.0 - newHold) * (excess / (excess + Math.Max(0.5, oldHold))), 0.0, 1.0);
    }

    private static DateTimeOffset FromDayHour(DateTimeOffset dayStartUtc, DateTimeOffset dayEndUtc, double hours)
    {
        var spanTicks = (dayEndUtc - dayStartUtc).Ticks;
        if (spanTicks <= 0)
        {
            spanTicks = TimeSpan.FromHours(24).Ticks;
        }
        var fraction = Math.Clamp(hours / 24.0, 0.0, 1.0);
        return dayStartUtc + TimeSpan.FromTicks((long)Math.Round(fraction * spanTicks));
    }
}
