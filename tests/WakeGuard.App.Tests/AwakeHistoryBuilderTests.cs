using WakeGuard.App.Controls;
using WakeGuard.App.Services;
using WakeGuard.Core.Models;
using Xunit;

namespace WakeGuard.App.Tests;

public sealed class AwakeHistoryBuilderTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateOnly Yesterday = new(2026, 12, 9);
    private static readonly DateOnly Today = new(2026, 12, 10);

    private static TimelineBarSegment Seg(double start, double end, string kind) =>
        new(start, end, false, TimelineCategory.DisplayTransition, kind, kind);

    [Fact]
    public void SleepAcrossMidnight_IsOneSpan_WithoutAFalseWakeAtMidnight()
    {
        var start = new DateTimeOffset(2026, 12, 9, 18, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var days = new List<(DateOnly, IReadOnlyList<TimelineBarSegment>)>
        {
            (Yesterday, [Seg(23, 24, "Sleep")]),
            (Today, [Seg(0, 7, "Sleep")])
        };

        var data = AwakeHistoryBuilder.Build(start, end, [], days, Utc, 0.65, 0.35);

        var asleep = Assert.Single(data.States, s => s.Kind == ChartStateKind.Asleep);
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 23, 0, 0, TimeSpan.Zero), asleep.StartUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 7, 0, 0, TimeSpan.Zero), asleep.EndUtc);
        Assert.Equal(["Slept", "Woke"], data.Markers.Select(m => m.Title));
    }

    [Fact]
    public void Phases_BecomeStates_AndSleepWinsOverEverythingElse()
    {
        var start = new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
        var end = start.AddHours(1);
        var history = new List<HeuristicHistoryPoint>();
        for (var m = 0; m < 20; m++)
        {
            history.Add(new HeuristicHistoryPoint(start.AddMinutes(m), 0.9, 0.65, 0.35, HeuristicPhase.ActiveUse, true, "Keyboard input"));
        }

        for (var m = 20; m < 40; m++)
        {
            history.Add(new HeuristicHistoryPoint(start.AddMinutes(m), 0.7, 0.65, 0.35, HeuristicPhase.BackgroundWork, true, "Background work"));
        }

        var days = new List<(DateOnly, IReadOnlyList<TimelineBarSegment>)> { (Today, [Seg(8.75, 10, "Sleep")]) };

        var data = AwakeHistoryBuilder.Build(start, end, history, days, Utc, 0.65, 0.35);

        Assert.Equal(
            [ChartStateKind.YouActive, ChartStateKind.BackgroundWork, ChartStateKind.Awake, ChartStateKind.Asleep],
            data.States.Select(s => s.Kind));
        Assert.Equal(start.AddMinutes(45), data.States[^1].StartUtc);
        Assert.Equal(40, data.Points.Count);
        Assert.Equal(0.65, data.HoldThreshold, 3);
    }

    [Fact]
    public void OneMinuteBlips_FoldIntoTheirNeighbours()
    {
        var start = new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
        var history = Enumerable.Range(0, 10)
            .Select(m => new HeuristicHistoryPoint(start.AddMinutes(m), 0.9, 0.65, 0.35,
                m == 5 ? HeuristicPhase.QuietObservation : HeuristicPhase.ActiveUse, true, null))
            .ToList();

        var data = AwakeHistoryBuilder.Build(start, start.AddMinutes(10), history, [], Utc, 0.65, 0.35);

        var only = Assert.Single(data.States);
        Assert.Equal(ChartStateKind.YouActive, only.Kind);
    }

    [Fact]
    public void GameTime_IsItsOwnState_AndScreenOffSpansAreKept()
    {
        var start = new DateTimeOffset(2026, 12, 10, 20, 0, 0, TimeSpan.Zero);
        var history = Enumerable.Range(0, 30)
            .Select(m => new HeuristicHistoryPoint(start.AddMinutes(m), 1.0, 0.65, 0.35, HeuristicPhase.ActiveUse, true,
                m < 15 ? "Active game (eldenring.exe)" : "Keyboard input"))
            .ToList();
        var days = new List<(DateOnly, IReadOnlyList<TimelineBarSegment>)> { (Today, [Seg(20.75, 21, "DisplayOff")]) };

        var data = AwakeHistoryBuilder.Build(start, start.AddHours(1), history, days, Utc, 0.65, 0.35);

        Assert.Equal(ChartStateKind.Gaming, data.States[0].Kind);
        Assert.Equal(ChartStateKind.YouActive, data.States[1].Kind);
        var off = Assert.Single(data.ScreenOff!);
        Assert.Equal(start.AddMinutes(45), off.StartUtc);
        Assert.Equal(start.AddHours(1), off.EndUtc);
    }

    [Fact]
    public void TransitionMarkers_DeduplicateAbortedBlipsAndConsecutiveSameLabels()
    {
        var dec28 = new DateOnly(2026, 12, 28);
        var start = new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddHours(24);
        var days = new List<(DateOnly, IReadOnlyList<TimelineBarSegment>)>
        {
            (dec28,
            [
                Seg(0.16, 0.17, "Sleep"),       // < 2m aborted blip at ~00:10
                Seg(0.17, 5.16, "DisplayOff"),  // awake screen-off stretch
                Seg(5.16, 7.55, "Sleep"),       // real sleep
                Seg(10.4, 13.2, "Sleep")
            ])
        };

        var data = AwakeHistoryBuilder.Build(start, end, [], days, Utc, 0.45, 0.27);
        Assert.Equal(["Slept", "Woke", "Slept", "Woke"], data.Markers.Select(m => m.Title));

        var manual = AwakeHistoryBuilder.DeduplicateMarkers(
        [
            new ChartMarker(start.AddMinutes(10), "Slept", "blip"),
            new ChartMarker(start.AddHours(5).AddMinutes(10), "Slept", "real"),
            new ChartMarker(start.AddHours(7).AddMinutes(33), "Woke", "wake"),
            new ChartMarker(start.AddHours(7).AddMinutes(34), "Slept", "bounce"),
            new ChartMarker(start.AddHours(10), "Woke", "extra")
        ]);
        for (var i = 1; i < manual.Count; i++)
        {
            Assert.NotEqual(manual[i - 1].Title, manual[i].Title);
        }
    }

    [Fact]
    public void RibbonStates_CoalesceSub3MinSliversIn24h_AndPreserveIn6h_AndOverlayScreenOff()
    {
        var dec28 = new DateOnly(2026, 12, 28);
        var start = new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
        var history = new List<HeuristicHistoryPoint>();
        for (var m = 0; m < 10; m++)
        {
            history.Add(new HeuristicHistoryPoint(start.AddMinutes(m), 0.7, 0.45, 0.27, HeuristicPhase.ActiveUse, true, "Keyboard"));
        }
        // 2-minute quiet sliver surrounded by active use
        history.Add(new HeuristicHistoryPoint(start.AddMinutes(10), 0.1, 0.45, 0.27, HeuristicPhase.QuietObservation, false, null));
        history.Add(new HeuristicHistoryPoint(start.AddMinutes(11), 0.1, 0.45, 0.27, HeuristicPhase.QuietObservation, false, null));
        for (var m = 12; m < 25; m++)
        {
            history.Add(new HeuristicHistoryPoint(start.AddMinutes(m), 0.7, 0.45, 0.27, HeuristicPhase.ActiveUse, true, "Keyboard"));
        }
        var days = new List<(DateOnly, IReadOnlyList<TimelineBarSegment>)> { (dec28, [Seg(1.0, 2.0, "DisplayOff")]) };

        var d24 = AwakeHistoryBuilder.Build(start, start.AddHours(24), history, days, Utc, 0.45, 0.27);
        Assert.DoesNotContain(d24.RibbonStates!, s => s.Kind == ChartStateKind.Idle && (s.EndUtc - s.StartUtc) < TimeSpan.FromMinutes(3));
        Assert.Contains(d24.RibbonStates!, s => s.Kind == ChartStateKind.ScreenOff);

        var d6 = AwakeHistoryBuilder.Build(start, start.AddHours(6), history, days, Utc, 0.45, 0.27);
        Assert.Contains(d6.RibbonStates!, s => s.Kind == ChartStateKind.Idle && (s.EndUtc - s.StartUtc) == TimeSpan.FromMinutes(2));
    }
}
