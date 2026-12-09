using WakeGuard.Core.Events;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class DayTimelineBuilderTests : IDisposable
{
    private readonly TempDatabaseFixture _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Collapses_Contiguous_Violations_And_Merges_S3_Sleep_Trio_Authoritatively()
    {
        var tz = TimeZoneInfo.Utc;
        var day = new DateOnly(2026, 12, 7);

        var lg = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "lghub_agent.exe",
            CanonicalKey = "PROCESS:lghub_agent.exe",
            Status = EntityStatus.Unblocked,
            DateAddedUtc = new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero),
            FirstSeenUtc = new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero),
            LastSeenUtc = new DateTimeOffset(2026, 12, 7, 11, 35, 0, TimeSpan.Zero)
        });

        var nv = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Driver,
            CanonicalName = "NVIDIA High Definition Audio",
            CanonicalKey = "DRIVER:nvidia high definition audio",
            Status = EntityStatus.Unblocked,
            DateAddedUtc = new DateTimeOffset(2026, 12, 7, 21, 0, 0, TimeSpan.Zero),
            FirstSeenUtc = new DateTimeOffset(2026, 12, 7, 21, 0, 0, TimeSpan.Zero),
            LastSeenUtc = new DateTimeOffset(2026, 12, 7, 22, 15, 0, TimeSpan.Zero)
        });

        var v1 = _db.Store.CreateViolation(new SleepViolation
        {
            ViolationType = ViolationType.SleepBlocked,
            StartedUtc = new DateTimeOffset(2026, 12, 7, 1, 43, 0, TimeSpan.Zero),
            EndedUtc = new DateTimeOffset(2026, 12, 7, 6, 0, 0, TimeSpan.Zero),
            DurationOverTimeoutSec = 15000,
            MaxIdleSec = 16800,
            ActivePlanGuid = PowerBroadcastConstants.SchemeBalanced,
            ActivePlanName = "Balanced",
            ConfiguredTimeoutSec = 1800,
            EndReason = ViolationEndReason.PlanChanged
        });
        _db.Store.UpsertViolationCulprit(v1, lg.Id, PowerRequestTypeFlags.Execution, "G HUB is shutting down");

        var v2 = _db.Store.CreateViolation(new SleepViolation
        {
            ViolationType = ViolationType.SleepBlocked,
            StartedUtc = new DateTimeOffset(2026, 12, 7, 6, 1, 0, TimeSpan.Zero),
            EndedUtc = new DateTimeOffset(2026, 12, 7, 11, 35, 0, TimeSpan.Zero),
            DurationOverTimeoutSec = 19000,
            MaxIdleSec = 20800,
            ActivePlanGuid = PowerBroadcastConstants.SchemeBalanced,
            ActivePlanName = "Balanced",
            ConfiguredTimeoutSec = 1800,
            EndReason = ViolationEndReason.UserActivity
        });
        _db.Store.UpsertViolationCulprit(v2, lg.Id, PowerRequestTypeFlags.Execution, "G HUB is shutting down");

        var v3 = _db.Store.CreateViolation(new SleepViolation
        {
            ViolationType = ViolationType.SleepBlocked,
            StartedUtc = new DateTimeOffset(2026, 12, 7, 21, 5, 0, TimeSpan.Zero),
            EndedUtc = new DateTimeOffset(2026, 12, 7, 22, 15, 0, TimeSpan.Zero),
            DurationOverTimeoutSec = 2400,
            MaxIdleSec = 4200,
            ActivePlanGuid = PowerBroadcastConstants.SchemeBalanced,
            ActivePlanName = "Balanced",
            ConfiguredTimeoutSec = 1800,
            EndReason = ViolationEndReason.RequestCleared
        });
        _db.Store.UpsertViolationCulprit(
            v3, nv.Id, PowerRequestTypeFlags.System,
            "An audio stream is currently in use.",
            "Active audio apps (routed/other endpoint): Wow.exe (silent)");

        // S3 Sleep Trio: KP 42 at 13:59, KP 107 logged 2s later at 13:59:02 (before clock resync),
        // and Power-Troubleshooter 1 reporting authoritative SleepTime 13:59 -> WakeTime 17:33 (3h 34m).
        var sleepStart = new DateTimeOffset(2026, 12, 7, 13, 59, 0, TimeSpan.Zero);
        var wakeEnd = new DateTimeOffset(2026, 12, 7, 17, 33, 0, TimeSpan.Zero);

        var eventFake = new FakeEventLogReader();
        eventFake.Events.AddRange([
            new NormalizedSystemEvent(
                sleepStart,
                SystemEventParser.ProviderKernelPower, 42, TimelineCategory.SleepResume,
                "PC entering sleep (Button or Lid)", "Entered sleep via Button or Lid", 0, "Button or Lid"),
            new NormalizedSystemEvent(
                sleepStart.AddSeconds(2),
                SystemEventParser.ProviderKernelPower, 107, TimelineCategory.SleepResume,
                "PC resumed from sleep", "Hardware woke from sleep state."),
            new NormalizedSystemEvent(
                wakeEnd.AddSeconds(2),
                SystemEventParser.ProviderPowerTroubleshooter, 1, TimelineCategory.SleepResume,
                "Woken by USB device (AMD USB 3.10 Host Controller)", "Slept 3h 34m",
                WakeSource: "USB device (AMD USB 3.10 Host Controller)",
                SleepStartUtc: sleepStart,
                WakeEndUtc: wakeEnd)
        ]);

        var svc = new DayTimelineService(_db.Store, eventFake);
        var result = await svc.LoadDayTimelineAsync(day, tz);

        Assert.Null(result.EventLogWarning);
        // Plain View: 2 collapsed violation rows + 1 merged Sleep row = 3 entries
        Assert.Equal(3, result.Entries.Count);
        // Raw Technical View: 2 collapsed violation rows + 3 raw system events = 5 entries
        Assert.Equal(5, result.RawEntriesList.Count);

        var sleepEntry = result.Entries[1];
        Assert.Equal("Slept 3h 34m", sleepEntry.Headline);
        Assert.Contains("Button or Lid", sleepEntry.Details);
        Assert.Contains("USB device (AMD USB 3.10 Host Controller)", sleepEntry.Details);
        Assert.Equal(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(34), sleepEntry.Duration);
        Assert.Contains("Kernel-Power", sleepEntry.TechnicalDetails);
        Assert.Contains("Power-Troubleshooter", sleepEntry.TechnicalDetails);

        var sleepSeg = Assert.Single(result.BarSegments, s => s.SegmentKind == "Sleep");
        Assert.True(Math.Abs(sleepSeg.StartHour - (13 + 59 / 60.0)) < 0.01);
        Assert.True(Math.Abs(sleepSeg.EndHour - (17 + 33 / 60.0)) < 0.01);
        Assert.Equal(sleepEntry.EntryKey, sleepSeg.LinkedEntryKey);

        var nvEntry = result.Entries[2];
        Assert.Contains("NVIDIA High Definition Audio", nvEntry.Headline);
        Assert.Contains("Active audio: Wow.exe (silent)", nvEntry.Headline);

        var csv = CsvExporter.ExportTimeline(result.Entries, tz);
        Assert.Contains("Slept 3h 34m", csv);
    }

    [Fact]
    public async Task Collapses_Rapid_PowerPlan_Flapping_And_Builds_PoweredOff_Bar_Spans()
    {
        var tz = TimeZoneInfo.Utc;
        var day = new DateOnly(2026, 12, 7);

        var eventFake = new FakeEventLogReader();
        // Leading boot at 06:00 -> PoweredOff from 00:00 -> 06:00
        eventFake.Events.Add(new NormalizedSystemEvent(
            new DateTimeOffset(2026, 12, 7, 6, 0, 0, TimeSpan.Zero),
            SystemEventParser.ProviderKernelGeneral, 12, TimelineCategory.BootShutdown,
            "PC started up", string.Empty));

        // 5 rapid Process Lasso plan switches within 80s (08:00:00 .. 08:01:20)
        var tBase = new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
        {
            var isBalanced = i % 2 == 0;
            var planName = isBalanced ? "Balanced" : "Power saver";
            var planGuid = isBalanced ? PowerBroadcastConstants.SchemeBalanced : PowerBroadcastConstants.SchemePowerSaver;
            eventFake.Events.Add(new NormalizedSystemEvent(
                tBase.AddSeconds(i * 20),
                SystemEventParser.ProviderUserModePowerService, 12, TimelineCategory.PlanChanged,
                $"Process Lasso switched power plan to {planName}", string.Empty,
                ActorProcess: "Process Lasso",
                TargetPowerPlanGuid: planGuid,
                TargetPlanName: planName));
        }

        // Shutdown at 20:00 -> boot at 22:00 -> PoweredOff from 20:00 -> 22:00
        eventFake.Events.Add(new NormalizedSystemEvent(
            new DateTimeOffset(2026, 12, 7, 20, 0, 0, TimeSpan.Zero),
            SystemEventParser.ProviderKernelGeneral, 13, TimelineCategory.BootShutdown,
            "PC shut down", string.Empty));
        eventFake.Events.Add(new NormalizedSystemEvent(
            new DateTimeOffset(2026, 12, 7, 22, 0, 0, TimeSpan.Zero),
            SystemEventParser.ProviderKernelGeneral, 12, TimelineCategory.BootShutdown,
            "PC started up", string.Empty));

        var svc = new DayTimelineService(_db.Store, eventFake);
        var result = await svc.LoadDayTimelineAsync(day, tz);

        // Plain View: Boot (06:00) + 1 collapsed Plan Burst (08:00) + Shutdown (20:00) + Boot (22:00) = 4
        Assert.Equal(4, result.Entries.Count);
        // Raw View: all 8 individual events preserved
        Assert.Equal(8, result.RawEntriesList.Count);

        var burst = result.Entries[1];
        Assert.Equal("Process Lasso switched power plans 5 times (Balanced ↔ Power saver)", burst.Headline);
        Assert.Contains("Switch Count:  5", burst.TechnicalDetails);

        var poweredOffSegs = result.BarSegments.Where(s => s.SegmentKind == "PoweredOff").ToList();
        Assert.Equal(2, poweredOffSegs.Count);
        Assert.True(Math.Abs(poweredOffSegs[0].StartHour - 0.0) < 0.01);
        Assert.True(Math.Abs(poweredOffSegs[0].EndHour - 6.0) < 0.01);
        Assert.True(Math.Abs(poweredOffSegs[1].StartHour - 20.0) < 0.01);
        Assert.True(Math.Abs(poweredOffSegs[1].EndHour - 22.0) < 0.01);
    }

    [Fact]
    public async Task Handles_EventLog_Error_Gracefully_And_Merges_DisplayOff_Snapshots()
    {
        var tz = TimeZoneInfo.Utc;
        var day = new DateOnly(2026, 12, 7);

        _db.Store.InsertPollSnapshot(new PollSnapshot
        {
            CapturedUtc = new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero),
            ActivePlanGuid = PowerBroadcastConstants.SchemeBalanced,
            ActivePlanName = "Balanced",
            DisplayTimeoutSec = 600,
            SleepTimeoutSec = 1800,
            EffectiveIdleSec = 605,
            DisplayState = DisplayState.Off,
            TriggerReason = "DisplayStateChanged"
        });
        _db.Store.InsertPollSnapshot(new PollSnapshot
        {
            CapturedUtc = new DateTimeOffset(2026, 12, 7, 8, 30, 0, TimeSpan.Zero),
            ActivePlanGuid = PowerBroadcastConstants.SchemeBalanced,
            ActivePlanName = "Balanced",
            DisplayTimeoutSec = 600,
            SleepTimeoutSec = 1800,
            EffectiveIdleSec = 2,
            DisplayState = DisplayState.On,
            TriggerReason = "DisplayStateChanged"
        });

        var failingReader = new FakeEventLogReader { ThrowException = new UnauthorizedAccessException("Access denied") };
        var svc = new DayTimelineService(_db.Store, failingReader);
        var result = await svc.LoadDayTimelineAsync(day, tz);

        Assert.NotNull(result.EventLogWarning);
        Assert.Contains("Access denied", result.EventLogWarning);
        Assert.Contains(result.Entries, e => e.Headline.Contains("Display off 08:00 → 08:30 (30m)"));
        Assert.Contains(result.BarSegments, s => s.SegmentKind == "DisplayOff");
    }
}
