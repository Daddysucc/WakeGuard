using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class SettingsChangeLogTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 4, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Tracker_CoalescesKeystrokes_AndKeepsTheValueFromBeforeTheBurst()
    {
        var tracker = new SettingsChangeTracker();
        var s = new SleepControlSettings();

        var before = SettingsChangeTracker.Flatten(s);
        s.Heuristic.StuckRequestThresholdMinutes = 4; // typing "45": "4" first
        var mid = SettingsChangeTracker.Flatten(s);
        tracker.Record(before, mid, T0);
        s.Heuristic.StuckRequestThresholdMinutes = 45;
        tracker.Record(mid, SettingsChangeTracker.Flatten(s), T0.AddSeconds(1));

        Assert.Empty(tracker.TakeSettled(T0.AddSeconds(3))); // still editing

        var change = Assert.Single(tracker.TakeSettled(T0.AddSeconds(7)));
        Assert.Equal("Heuristic.StuckRequestThresholdMinutes", change.Path);
        Assert.Equal("30", change.Old);
        Assert.Equal("45", change.New);
        Assert.False(tracker.HasPending);
    }

    [Fact]
    public void Tracker_EditBackToTheStartingValue_LogsNothing()
    {
        var tracker = new SettingsChangeTracker();
        var s = new SleepControlSettings();
        var before = SettingsChangeTracker.Flatten(s);
        s.Heuristic.EnableGpuSignal = false;
        var mid = SettingsChangeTracker.Flatten(s);
        tracker.Record(before, mid, T0);
        s.Heuristic.EnableGpuSignal = true;
        tracker.Record(mid, SettingsChangeTracker.Flatten(s), T0.AddSeconds(1));

        Assert.Empty(tracker.TakeSettled(T0.AddMinutes(1), force: true));
    }

    [Fact]
    public void Tracker_ReadableNamesAndValues()
    {
        var s = new SleepControlSettings();
        s.GameFilters.Allowlist = ["steam", "eldenring"];
        var flat = SettingsChangeTracker.Flatten(s);

        Assert.Equal("Conservative", flat["Heuristic.Sensitivity"]);
        Assert.Equal("steam, eldenring", flat["GameFilters.Allowlist"]);
        Assert.Equal("Heuristic › Stuck request threshold minutes", SettingsChangeTracker.FriendlyName("Heuristic.StuckRequestThresholdMinutes"));
        Assert.Equal("Heuristic › Enable GPU signal", SettingsChangeTracker.FriendlyName("Heuristic.EnableGpuSignal"));
    }
}
