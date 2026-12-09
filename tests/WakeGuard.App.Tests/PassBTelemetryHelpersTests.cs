using System.IO;
using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;
using WakeGuard.Core.Events;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Tests;

public sealed class PassBTelemetryHelpersTests
{
    private sealed class FakeEventLogReader(IReadOnlyList<NormalizedSystemEvent> events) : IEventLogReader
    {
        public Task<IReadOnlyList<NormalizedSystemEvent>> ReadSystemEventsAsync(
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(events);
    }

    [Fact]
    public async Task TimelineViewModel_SortsFilteredEntriesNewestFirst()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wakeguard_tl_{Guid.NewGuid():N}.db");
        try
        {
            var db = new WakeGuardDatabase(dbPath);
            db.Initialize();
            var store = new WakeGuardStore(db);

            var localDate = DateOnly.FromDateTime(DateTime.Today);
            var earlyLocal = new DateTime(localDate.Year, localDate.Month, localDate.Day, 1, 14, 25, DateTimeKind.Local);
            var lateLocal = new DateTime(localDate.Year, localDate.Month, localDate.Day, 14, 15, 14, DateTimeKind.Local);

            var reader = new FakeEventLogReader([
                new NormalizedSystemEvent(new DateTimeOffset(earlyLocal), "User32", 1074, TimelineCategory.BootShutdown, "Early Shutdown", "Details"),
                new NormalizedSystemEvent(new DateTimeOffset(lateLocal), "UserModePowerService", 12, TimelineCategory.PlanChanged, "Late Plan Change", "Details")
            ]);

            using var vm = new TimelineViewModel(
                new DayTimelineService(store, reader),
                new DialogService(store),
                _ => { },
                (_, _) => { });

            await vm.LoadSelectedDayAsync();

            Assert.Equal(2, vm.FilteredEntries.Count);
            Assert.Equal("14:15:14", vm.FilteredEntries[0].TimeSpanText);
            Assert.Equal("01:14:25", vm.FilteredEntries[1].TimeSpanText);
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }

    [Theory]
    [InlineData("VideoDecode", true)]
    [InlineData("VideoDecode_0", true)]
    [InlineData("VideoDecode_1", true)]
    [InlineData("Video Decode", true)]
    [InlineData("Video Decode 0", true)]
    [InlineData("3D", false)]
    [InlineData("Copy", false)]
    [InlineData("VideoEncode", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsVideoDecodeEngine_MatchesIndexedAndSpacedEngines_RejectsOthers(string? engineName, bool expected)
    {
        Assert.Equal(expected, WindowsSystemTelemetryProvider.IsVideoDecodeEngine(engineName));
    }

    [Fact]
    public void IsActiveWebcamEntry_FiltersPreBootAndCrashedNonPackagedEntries()
    {
        var boot = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero).ToFileTime();
        var beforeBoot = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero).ToFileTime();
        var afterBoot = new DateTimeOffset(2026, 12, 8, 11, 0, 0, TimeSpan.Zero).ToFileTime();

        // Pre-boot stale entry -> false even if stop == 0 and process name matches
        Assert.False(WindowsWebcamUsageProvider.IsActiveWebcamEntry(beforeBoot, 0, boot, isNonPackaged: true, "zoom", _ => true));

        // Crashed/exited non-packaged process (not running) with stop == 0 -> false
        Assert.False(WindowsWebcamUsageProvider.IsActiveWebcamEntry(afterBoot, 0, boot, isNonPackaged: true, "zoom", _ => false));

        // Closed properly (stop != 0) -> false
        Assert.False(WindowsWebcamUsageProvider.IsActiveWebcamEntry(afterBoot, afterBoot + 1000, boot, isNonPackaged: true, "zoom", _ => true));

        // Active running non-packaged process after boot -> true
        Assert.True(WindowsWebcamUsageProvider.IsActiveWebcamEntry(afterBoot, 0, boot, isNonPackaged: true, "zoom", p => p == "zoom"));

        // Active packaged UWP app after boot (process-independent) -> true
        Assert.True(WindowsWebcamUsageProvider.IsActiveWebcamEntry(afterBoot, 0, boot, isNonPackaged: false, "WindowsCamera", _ => false));
    }
}
