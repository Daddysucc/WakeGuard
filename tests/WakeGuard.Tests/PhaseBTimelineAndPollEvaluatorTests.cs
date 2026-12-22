using WakeGuard.Core.Events;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class PhaseBTimelineAndPollEvaluatorTests : IDisposable
{
    private readonly TempDatabaseFixture _db = new();
    private readonly CallerNormalizer _normalizer = new(new FakeDosDevicePathResolver());

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task OpenViolation_ClosedAtPreBootSnapshot_And_PowerActionSleepToColdBoot_ProducesNoFalseSleepBlockedSpan()
    {
        var tz = TimeZoneInfo.Utc;
        var day = new DateOnly(2026, 12, 18);
        var violStart = new DateTimeOffset(2026, 12, 18, 2, 17, 0, TimeSpan.Zero);
        var sleepActionUtc = new DateTimeOffset(2026, 12, 18, 3, 13, 45, TimeSpan.Zero);
        var coldBootUtc = new DateTimeOffset(2026, 12, 18, 16, 1, 1, TimeSpan.Zero);
        var postBootPollUtc = coldBootUtc.AddSeconds(20);

        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        var evaluator = new PollEvaluator(_db.Store, new RequestCrossReferencer(_normalizer), _normalizer);

        // Seed pre-sleep violation + snapshot at 03:13:45
        var vId = _db.Store.CreateViolation(new SleepViolation
        {
            ViolationType = ViolationType.SleepBlocked,
            StartedUtc = violStart,
            DurationOverTimeoutSec = 1560,
            MaxIdleSec = 3360,
            ActivePlanGuid = plan.SchemeGuid,
            ActivePlanName = plan.SchemeName,
            ConfiguredTimeoutSec = 1800
        });
        _db.Store.InsertPollSnapshot(new PollSnapshot
        {
            CapturedUtc = sleepActionUtc,
            ActivePlanGuid = plan.SchemeGuid,
            ActivePlanName = plan.SchemeName,
            DisplayTimeoutSec = 600,
            SleepTimeoutSec = 1800,
            EffectiveIdleSec = 3360,
            DisplayState = DisplayState.Off,
            IsSleepViolating = true,
            TriggerReason = "Violation"
        });

        // First poll after cold boot (no KP 107 resume event) must clamp open violation to <= 03:13:45
        var postBootIdle = new IdleSnapshot(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15), false, postBootPollUtc, null);
        evaluator.EvaluateTick(plan, postBootIdle, DisplayState.On, [], [], postBootPollUtc, systemBootUtc: coldBootUtc);

        var closed = Assert.Single(_db.Store.GetAllViolations(), v => v.Id == vId);
        Assert.Equal(sleepActionUtc, closed.EndedUtc);
        Assert.Equal(ViolationEndReason.SystemOffline, closed.EndReason);

        // Timeline pairs PowerActionExecuted: Sleep (03:13:45) with KG 12 cold boot (16:01:01)
        _db.Store.AppendChangeLog(new ChangeLogEntry
        {
            TimestampUtc = sleepActionUtc,
            ActionType = ChangeActionType.PowerActionExecuted,
            TargetDescription = "Heuristic Auto-Sleep action: Sleep",
            NewValue = "Sleep",
            Succeeded = true,
            Initiator = ChangeInitiator.System
        });

        var eventFake = new FakeEventLogReader();
        eventFake.Events.Add(new NormalizedSystemEvent(
            coldBootUtc,
            SystemEventParser.ProviderKernelGeneral, 12, TimelineCategory.BootShutdown,
            "PC started up", string.Empty));

        var timelineSvc = new DayTimelineService(_db.Store, eventFake);
        var result = await timelineSvc.LoadDayTimelineAsync(day, tz);

        Assert.Contains(result.BarSegments, s => s.SegmentKind == "Sleep"
            && Math.Abs(s.StartHour - (3 + 13 / 60.0 + 45 / 3600.0)) < 0.02
            && Math.Abs(s.EndHour - (16 + 1 / 60.0 + 1 / 3600.0)) < 0.02);

        // Zero SleepBlocked span may cover 03:13:45 -> 16:01:01
        Assert.DoesNotContain(result.BarSegments, s => s.SegmentKind == "SleepBlocked" && s.EndHour > 3.25);
        Assert.Contains(result.Entries, e => e.Category == TimelineCategory.SleepBlocked && e.EndUtc <= sleepActionUtc);
    }

    [Fact]
    public void PreBootEarlyEvents_Within60sOfKernelGeneral12_StillRenderPoweredOff_AndClipDisplayBlocked()
    {
        var tz = TimeZoneInfo.Utc;
        var day = new DateOnly(2026, 12, 18);
        var kp566Utc = new DateTimeOffset(2026, 12, 18, 0, 28, 8, 500, TimeSpan.Zero);
        var bootUtc = new DateTimeOffset(2026, 12, 18, 0, 28, 9, 100, TimeSpan.Zero);

        var violations = new List<SleepViolation>
        {
            new()
            {
                Id = 1,
                ViolationType = ViolationType.DisplayBlocked,
                StartedUtc = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero),
                EndedUtc = bootUtc,
                DurationOverTimeoutSec = 1680,
                MaxIdleSec = 2280,
                ActivePlanGuid = PowerBroadcastConstants.SchemeBalanced,
                ActivePlanName = "Balanced",
                ConfiguredTimeoutSec = 600,
                EndReason = ViolationEndReason.SystemOffline
            }
        };

        var events = new List<NormalizedSystemEvent>
        {
            new(kp566Utc, SystemEventParser.ProviderKernelPower, 566, TimelineCategory.DisplayTransition, "Display or session state changed", string.Empty),
            new(bootUtc, SystemEventParser.ProviderKernelGeneral, 12, TimelineCategory.BootShutdown, "PC started up", string.Empty)
        };

        var result = DayTimelineService.BuildTimeline(day, tz, [], violations, events, bootUtc.AddHours(1));

        var offSeg = Assert.Single(result.BarSegments, s => s.SegmentKind == "PoweredOff");
        Assert.True(offSeg.StartHour < 0.001);
        Assert.True(Math.Abs(offSeg.EndHour - (28 / 60.0 + 9.1 / 3600.0)) < 0.01);
        Assert.DoesNotContain(result.BarSegments, s => s.SegmentKind == "DisplayBlocked");
        Assert.DoesNotContain(result.Entries, e => e.Category == TimelineCategory.DisplayBlocked);
    }

    [Fact]
    public void ModernStandby_KP506_To_KP507_And_KP41_EventLog6008_ParsedAndIncludedInXPath()
    {
        var start = new DateTimeOffset(2026, 12, 18, 1, 0, 0, TimeSpan.Zero);
        var wake = start.AddHours(2).AddMinutes(15);

        var xpath = WindowsEventLogReader.BuildXPathQuery(start, start.AddDays(1));
        Assert.Contains("EventID=41", xpath);
        Assert.Contains("EventID=506", xpath);
        Assert.Contains("EventID=507", xpath);
        Assert.Contains("EventLog", xpath);
        Assert.Contains("EventID=6008", xpath);

        var e506 = SystemEventParser.Parse(new RawSystemEvent(
            SystemEventParser.ProviderKernelPower, 506, start, "Entering connected standby",
            "<Event><EventData><Data Name=\"Reason\">4</Data></EventData></Event>"));
        var e507 = SystemEventParser.Parse(new RawSystemEvent(
            SystemEventParser.ProviderKernelPower, 507, wake, "Exiting connected standby",
            "<Event><EventData><Data Name=\"Reason\">2</Data></EventData></Event>"));
        var e41 = SystemEventParser.Parse(new RawSystemEvent(
            SystemEventParser.ProviderKernelPower, 41, wake.AddMinutes(5), "Rebooted without cleanly shutting down", null));
        var e6008 = SystemEventParser.Parse(new RawSystemEvent(
            SystemEventParser.ProviderEventLog, 6008, wake.AddMinutes(6), "Unexpected shutdown", null));

        Assert.NotNull(e506);
        Assert.NotNull(e507);
        Assert.Equal("Laptop lid", e507!.WakeSource);
        Assert.NotNull(e41);
        Assert.Equal(TimelineCategory.BootShutdown, e41!.Category);
        Assert.NotNull(e6008);
        Assert.Equal(TimelineCategory.BootShutdown, e6008!.Category);

        var result = DayTimelineService.BuildTimeline(
            new DateOnly(2026, 12, 18),
            TimeZoneInfo.Utc,
            [],
            [],
            [e506!, e507, e41, e6008],
            wake.AddHours(1));

        var sleepEntry = Assert.Single(result.Entries, e => e.Headline == "Slept 2h 15m");
        Assert.Contains("Modern Standby (S0ix)", sleepEntry.Details);
        Assert.Contains("Laptop lid", sleepEntry.Details);
        Assert.Single(result.BarSegments, s => s.SegmentKind == "Sleep");
    }

    [Fact]
    public void PollEvaluator_CoalescesUnchangedSnapshots_Writes15MinHeartbeat_UpdatesLastSeenThrottled_AndMitigatesCallers()
    {
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        var t0 = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        var evaluator = new PollEvaluator(_db.Store, new RequestCrossReferencer(_normalizer), _normalizer);

        var tracked = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "vlc.exe",
            CanonicalKey = "PROCESS:vlc.exe",
            Status = EntityStatus.Unblocked,
            DateAddedUtc = t0.AddDays(-7),
            FirstSeenUtc = t0.AddDays(-7),
            LastSeenUtc = t0.AddDays(-7),
            LastViolationUtc = t0.AddDays(-7)
        });

        var reqs = new List<ParsedPowerRequest>
        {
            new(PowerRequestCategory.System, CallerType.Process, @"\Device\HarddiskVolume3\Apps\vlc.exe", "Playing")
        };
        var idleOver5m = new IdleSnapshot(TimeSpan.FromSeconds(400), TimeSpan.FromSeconds(400), false, t0, null);

        // First tick writes initial snapshot and updates LastSeenUtc on tracked entity
        var r1 = evaluator.EvaluateTick(plan, idleOver5m, DisplayState.On, reqs, [], t0);
        Assert.True(r1.WroteSnapshot);
        Assert.Equal(t0, _db.Store.GetEntityById(tracked.Id)!.LastSeenUtc);

        // Unchanged tick 2 minutes later: coalesced (no snapshot write) AND LastSeenUtc throttled (5m)
        var t2 = t0.AddMinutes(2);
        var r2 = evaluator.EvaluateTick(plan, idleOver5m with { CapturedUtc = t2 }, DisplayState.On, reqs, [], t2);
        Assert.False(r2.WroteSnapshot);
        Assert.Equal(t0, _db.Store.GetEntityById(tracked.Id)!.LastSeenUtc);

        // Tick 6 minutes later: LastSeenUtc updates, snapshot still coalesced
        var t6 = t0.AddMinutes(6);
        var r3 = evaluator.EvaluateTick(plan, idleOver5m with { CapturedUtc = t6 }, DisplayState.On, reqs, [], t6);
        Assert.False(r3.WroteSnapshot);
        Assert.Equal(t6, _db.Store.GetEntityById(tracked.Id)!.LastSeenUtc);

        // Tick 16 minutes later: 15m heartbeat writes snapshot
        var t16 = t0.AddMinutes(16);
        var r4 = evaluator.EvaluateTick(plan, idleOver5m with { CapturedUtc = t16 }, DisplayState.On, reqs, [], t16);
        Assert.True(r4.WroteSnapshot);

        // Mitigated caller is reclassified to TemporarilyOverridden and does not open a sleep violation past timeout
        var mitigatedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PROCESS:vlc.exe" };
        var t35 = t0.AddMinutes(35);
        var highIdle = new IdleSnapshot(TimeSpan.FromSeconds(2400), TimeSpan.FromSeconds(2400), false, t35, null);
        var r5 = evaluator.EvaluateTick(plan, highIdle, DisplayState.On, reqs, [], t35, activeMitigatedKeys: mitigatedKeys);
        var evaluatedReq = Assert.Single(r5.EvaluatedRequests);
        Assert.Equal(RequestClassification.TemporarilyOverridden, evaluatedReq.Classification);
        Assert.DoesNotContain(_db.Store.GetOpenViolations(), v => v.ViolationType == ViolationType.SleepBlocked);
    }

    [Fact]
    public async Task SleepControlCoordinator_CooperativeSuspend_Records7DayOutcomeOnce_AndClosesOpenViolations()
    {
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-phaseB-prof-{Guid.NewGuid():N}.json");
        try
        {
            var profileStore = new UserLearnedProfileStore(profilePath);
            var configStore = new SleepControlConfigStore(_db.Store, profileStore);
            var t0 = new DateTimeOffset(2026, 12, 18, 2, 0, 0, TimeSpan.Zero);

            configStore.Save(new SleepControlSettings
            {
                Mode = SleepControlMode.Heuristic,
                Heuristic = new HeuristicConfig
                {
                    Sensitivity = HeuristicSensitivity.Responsive,
                    FollowWindowsTimers = false,
                    CustomQuietMinutesAc = 5,
                    CustomQuietMinutesBattery = 4,
                    PreSleepWarningSeconds = 30
                }
            }, t0);

            _db.Store.CreateViolation(new SleepViolation
            {
                ViolationType = ViolationType.SleepBlocked,
                StartedUtc = t0.AddMinutes(-20),
                DurationOverTimeoutSec = 600,
                MaxIdleSec = 2400,
                ActivePlanGuid = PowerBroadcastConstants.SchemeBalanced,
                ActivePlanName = "Balanced",
                ConfiguredTimeoutSec = 1800
            });

            var telemetry = new QuietFakeTelemetry(t0);
            var power = new NoOpPowerController();
            using var coordinator = new SleepControlCoordinator(
                configStore,
                _db.Store,
                telemetry,
                power,
                () => [],
                () => new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800),
                initialNowUtc: t0);

            // Walk into late QuietObservation (>= 50% of 5m target)
            for (var m = 0; m <= 3; m++)
            {
                var at = t0.AddMinutes(m);
                telemetry.Now = at;
                telemetry.Idle = TimeSpan.FromMinutes(2 + m);
                await coordinator.TickAsync(at);
            }

            var suspendAt = t0.AddMinutes(3).AddSeconds(5);
            coordinator.NotifySystemSuspending(suspendAt);

            Assert.Empty(_db.Store.GetOpenViolations());
            var saved = profileStore.Load();
            Assert.NotNull(saved);
            var todayKey = suspendAt.ToLocalTime().Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var outcome = saved!.RecentDailyOutcomes.FirstOrDefault(o => o.DayKey == todayKey);
            Assert.NotNull(outcome);
            Assert.Equal(1, outcome!.Sleeps);

            // Second suspend notification within 2 minutes must not double-count
            coordinator.NotifySystemSuspending(suspendAt.AddSeconds(30));
            var savedAgain = profileStore.Load();
            var outcomeAgain = savedAgain!.RecentDailyOutcomes.FirstOrDefault(o => o.DayKey == todayKey);
            Assert.Equal(1, outcomeAgain!.Sleeps);
        }
        finally
        {
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
            try { if (File.Exists(profilePath + ".bak")) File.Delete(profilePath + ".bak"); } catch { }
        }
    }

    private sealed class QuietFakeTelemetry(DateTimeOffset now) : ISystemTelemetryProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public TimeSpan Idle { get; set; } = TimeSpan.FromMinutes(2);

        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx, bool pollXInput, bool includeProcesses, bool pollAudioPlayback,
            bool pollFullscreen, bool pollSystemResources, IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan, bool pollGameDetection = false, GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75, bool pollRemoteSession = false) =>
            new(
                SampledUtc: Now,
                CpuUsagePercent: 1.0,
                TotalNetworkKBps: 0.0,
                AdapterNetworkKBps: new Dictionary<string, double>(),
                HasBattery: false,
                IsOnBattery: false,
                BatteryPercent: null,
                RunningProcessNames: new HashSet<string>(),
                RawLastInputIdle: Idle,
                KeyboardIdle: Idle,
                MouseIdle: Idle,
                ControllerIdle: TimeSpan.MaxValue,
                HasConnectedController: false,
                CursorX: 0,
                CursorY: 0,
                LastCursorDeltaPx: 0,
                LastMouseMoveIgnoredAsJitter: false,
                ActiveAudioPlaybackApps: [],
                MaxAudioPeakLevel: 0,
                IsFullscreenAppActive: false,
                FullscreenAppName: null,
                UserNotificationStateText: "AcceptsNotifications",
                HasActiveExternalBlockingRequests: false,
                ActiveExternalRequestCallers: [],
                ActivePowerPlanGuid: activePlan?.SchemeGuid,
                ActivePowerPlanName: activePlan?.SchemeName ?? "Balanced",
                DisplayPowerState: DisplayState.On);

        public IReadOnlyList<string> GetNetworkAdapterNames() => [];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class NoOpPowerController : ISystemPowerController
    {
        public string CurrentExecutionStateSummary => "ES_CONTINUOUS";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;
        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason) => new(true, "noop");
        public PowerCommandResult ClearKeepAwakeHold() => new(true, "noop");
        public PowerCommandResult TurnOffDisplays() => new(true, "noop");
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action) => new(true, "noop");
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) => Task.FromResult(new PowerCommandResult(true, "noop"));
        public void Dispose() { }
    }

    [Fact]
    public void GetLocalDayUtcBounds_MidnightDstSpringForwardAndFallBack_NeverThrowsAndMeetsContiguously()
    {
        // Spring forward at 00:00 -> 01:00 (00:00 is invalid); fall back at 01:00 -> 00:00 (00:00 is ambiguous)
        var springTransition = TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0), month: 3, day: 15);
        var fallTransition = TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 1, 0, 0), month: 11, day: 1);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2020, 1, 1),
            new DateTime(2030, 12, 31),
            TimeSpan.FromHours(1),
            springTransition,
            fallTransition);
        var midnightDstTz = TimeZoneInfo.CreateCustomTimeZone(
            "MidnightDST",
            TimeSpan.FromHours(-3),
            "Midnight DST",
            "Midnight Standard Time",
            "Midnight Daylight Time",
            [rule]);

        var prevSpring = DayTimelineService.GetLocalDayUtcBounds(new DateOnly(2026, 3, 14), midnightDstTz);
        var springDay = DayTimelineService.GetLocalDayUtcBounds(new DateOnly(2026, 3, 15), midnightDstTz);
        var prevFall = DayTimelineService.GetLocalDayUtcBounds(new DateOnly(2026, 10, 31), midnightDstTz);
        var fallDay = DayTimelineService.GetLocalDayUtcBounds(new DateOnly(2026, 11, 1), midnightDstTz);

        Assert.Equal(prevSpring.EndUtc, springDay.StartUtc);
        Assert.Equal(TimeSpan.FromHours(23), springDay.EndUtc - springDay.StartUtc);
        Assert.Equal(prevFall.EndUtc, fallDay.StartUtc);
        Assert.Equal(TimeSpan.FromHours(25), fallDay.EndUtc - fallDay.StartUtc);
    }
}
