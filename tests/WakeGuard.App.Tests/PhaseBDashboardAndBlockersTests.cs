using System.IO;
using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Events;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Tests;

[Collection("AvaloniaHeadless")]
public sealed class PhaseBDashboardAndBlockersTests(AvaloniaHeadlessFixture fx)
{
    [Fact]
    public async Task Dashboard_PlanChipText_ShowsHeuristicProfileAndTarget_WhenFollowWindowsTimersOff()
    {
        using var ctx = new PhaseBTestContext();
        ctx.ConfigStore.Save(new SleepControlSettings
        {
            Mode = SleepControlMode.Heuristic,
            Heuristic = new HeuristicConfig
            {
                Sensitivity = HeuristicSensitivity.Responsive,
                FollowWindowsTimers = false,
                CustomQuietMinutesAc = 0
            }
        }, DateTimeOffset.UtcNow);
        await ctx.SleepControl.ReloadFromStoreAsync();
        await ctx.SleepControl.TickAsync(DateTimeOffset.UtcNow);

        DashboardViewModel? vm = null;
        fx.RunOnUi(() =>
        {
            vm = new DashboardViewModel(
                ctx.Monitoring,
                ctx.OverrideService,
                ctx.Store,
                ctx.Dialogs,
                ctx.SleepControl,
                ctx.TimelineService,
                () => { },
                (_, _) => { });
            vm.ApplySnapshot(CreateSnapshot(
                new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800),
                [],
                isDisplayViolating: false,
                isSleepViolating: false,
                TrayStatusColor.Green,
                "Ready to sleep"));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        });

        Assert.StartsWith("Heuristic · Responsive", vm!.PlanChipText);
        Assert.DoesNotContain("Balanced", vm.PlanChipText);
        Assert.Contains("Balanced", vm.ActivePlanTooltip);
        Assert.Contains("10m", vm.ActivePlanTooltip);
        Assert.Contains("30m", vm.ActivePlanTooltip);
        fx.RunOnUi(vm.Dispose);
    }

    [Fact]
    public void DashboardAndTray_DisplayOnlyRequestWhileActive_IsGreenKeepingScreenOn_AndEscalatesOnViolation()
    {
        using var ctx = new PhaseBTestContext();
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        var displayReq = new EvaluatedPowerRequest(
            new ParsedPowerRequest(PowerRequestCategory.Display, CallerType.Process, @"\Device\HarddiskVolume3\Apps\vivaldi.exe", "Video Wake Lock"),
            new NormalizedCallerIdentity(CallerType.Process, "vivaldi.exe", "PROCESS:vivaldi.exe", @"\Device\HarddiskVolume3\Apps\vivaldi.exe", "vivaldi.exe", @"C:\Apps\vivaldi.exe"),
            RequestClassification.Blocking,
            PowerRequestTypeFlags.None);
        var sleepReq = new EvaluatedPowerRequest(
            new ParsedPowerRequest(PowerRequestCategory.System, CallerType.Driver, "Realtek Audio", "Audio stream"),
            new NormalizedCallerIdentity(CallerType.Driver, "Realtek Audio", "DRIVER:realtek audio", "Realtek Audio", "Realtek Audio", null),
            RequestClassification.Blocking,
            PowerRequestTypeFlags.None);
        var mitigatedReq = sleepReq with { Classification = RequestClassification.TemporarilyOverridden };

        // 1. DISPLAY-only while user is active -> Green ("Keeping Screen On")
        var activeDisplayEval = new PollEvaluationResult([displayReq], false, false, null, null, false, null, [], new Dictionary<string, AudioDriverAttribution>());
        var activeBanner = MonitoringService.ComputeBannerStatus(activeDisplayEval);
        Assert.Equal(TrayStatusColor.Green, activeBanner.Color);
        Assert.Contains("screen kept on", activeBanner.Line, StringComparison.OrdinalIgnoreCase);

        // 2. DISPLAY-only past display timeout -> Amber ("Display Held")
        var violDisplayEval = activeDisplayEval with { IsDisplayViolating = true };
        var violBanner = MonitoringService.ComputeBannerStatus(violDisplayEval);
        Assert.Equal(TrayStatusColor.Amber, violBanner.Color);

        // 3. SYSTEM request holding sleep -> Red ("Holding sleep")
        var sleepEval = new PollEvaluationResult([sleepReq], false, false, null, null, false, null, [], new Dictionary<string, AudioDriverAttribution>());
        var sleepBanner = MonitoringService.ComputeBannerStatus(sleepEval);
        Assert.Equal(TrayStatusColor.Red, sleepBanner.Color);
        Assert.StartsWith("Holding sleep:", sleepBanner.Line);

        // 4. Mitigated caller -> Green ("overridden")
        var mitEval = new PollEvaluationResult([mitigatedReq], false, false, null, null, false, null, [], new Dictionary<string, AudioDriverAttribution>());
        var mitBanner = MonitoringService.ComputeBannerStatus(mitEval);
        Assert.Equal(TrayStatusColor.Green, mitBanner.Color);
        Assert.Contains("overridden", mitBanner.Line, StringComparison.OrdinalIgnoreCase);

        DashboardViewModel? vm = null;
        fx.RunOnUi(() =>
        {
            vm = new DashboardViewModel(
                ctx.Monitoring,
                ctx.OverrideService,
                ctx.Store,
                ctx.Dialogs,
                ctx.SleepControl,
                ctx.TimelineService,
                () => { },
                (_, _) => { });

            vm.ApplySnapshot(CreateSnapshot(plan, activeDisplayEval.EvaluatedRequests, false, false, activeBanner.Color, activeBanner.Line));
            Assert.Equal(TrayStatusColor.Green, vm.StatusColor);
            Assert.True(vm.IsStatusPillAccent);
            Assert.False(vm.IsStatusPillOk);
            Assert.Equal("1 Keeping Screen On", vm.StatusPillText);
            Assert.Equal("Keeping Screen On", Assert.Single(vm.ActiveRequests).StatusText);
            Assert.True(Assert.Single(vm.ActiveRequests).IsScreenHolding);
            Assert.True(Assert.Single(vm.ActiveRequests).IsNeutralHighlight);
            Assert.False(Assert.Single(vm.ActiveRequests).IsSleepHolding);

            vm.ApplySnapshot(CreateSnapshot(plan, violDisplayEval.EvaluatedRequests, true, false, violBanner.Color, violBanner.Line));
            Assert.Equal(TrayStatusColor.Amber, vm.StatusColor);
            Assert.True(vm.IsStatusPillWarn);
            Assert.Equal("1 Display Held", vm.StatusPillText);
            Assert.Equal("Display Held", Assert.Single(vm.ActiveRequests).StatusText);

            vm.ApplySnapshot(CreateSnapshot(plan, mitEval.EvaluatedRequests, false, false, mitBanner.Color, mitBanner.Line));
            Assert.Equal(TrayStatusColor.Green, vm.StatusColor);
            Assert.False(vm.IsStatusPillOk);
            Assert.False(vm.IsStatusPillAccent);
            Assert.False(vm.IsStatusPillWarn);
            Assert.False(vm.IsStatusPillBad);
            Assert.Equal("1 Temp Overridden", vm.StatusPillText);
            Assert.Equal("Temp Overridden", Assert.Single(vm.ActiveRequests).StatusText);
            Assert.False(Assert.Single(vm.ActiveRequests).IsNeutralHighlight);
            Assert.Equal("Undo", Assert.Single(vm.ActiveRequests).ActionLabel);

            vm.Dispose();
        });
    }

    [Fact]
    public void BlockersViewModel_DisplaysLiveLastSeenUtc_AndUnifiedOverrideVocabulary()
    {
        using var ctx = new PhaseBTestContext();
        var weekAgo = new DateTimeOffset(2026, 12, 11, 8, 15, 0, TimeSpan.Zero);
        var today = new DateTimeOffset(2026, 12, 18, 14, 42, 0, TimeSpan.Zero);

        var overridden = ctx.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "vivaldi.exe",
            CanonicalKey = "PROCESS:vivaldi.exe",
            Status = EntityStatus.Blocked,
            DateAddedUtc = weekAgo,
            FirstSeenUtc = weekAgo,
            LastSeenUtc = today,
            LastViolationUtc = weekAgo
        });
        var allowed = ctx.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Driver,
            CanonicalName = "Realtek Audio",
            CanonicalKey = "DRIVER:realtek audio",
            Status = EntityStatus.Unblocked,
            DateAddedUtc = weekAgo,
            FirstSeenUtc = weekAgo,
            LastSeenUtc = weekAgo,
            LastViolationUtc = weekAgo
        });

        BlockersViewModel? vm = null;
        fx.RunOnUi(() =>
        {
            vm = new BlockersViewModel(ctx.Store, ctx.OverrideService, ctx.Monitoring, ctx.Dialogs, (_, _) => { });
        });

        var ovRow = Assert.Single(vm!.FilteredEntities, r => r.Id == overridden.Id);
        Assert.Equal(DisplayFormatHelper.FormatLocalTimestamp(today), ovRow.LastOccurrenceText);
        Assert.Equal("Overridden", ovRow.StatusBadgeText);
        Assert.Equal("Restore", ovRow.ToggleLabel);

        var alRow = Assert.Single(vm.FilteredEntities, r => r.Id == allowed.Id);
        Assert.Equal("Allowed", alRow.StatusBadgeText);
        Assert.Equal("Override", alRow.ToggleLabel);
    }

    [Fact]
    public void BlockersViewModel_CleansNtPathNames_AndShowsActiveTempOverriddenBadge()
    {
        using var ctx = new PhaseBTestContext();
        var now = DateTimeOffset.UtcNow;
        var ntSvc = ctx.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Service,
            CanonicalName = @"\Device\HarddiskVolume3\Windows\System32\svchost.exe (defragsvc)",
            CanonicalKey = "SERVICE:defragsvc",
            Status = EntityStatus.Unblocked,
            DateAddedUtc = now,
            FirstSeenUtc = now,
            LastSeenUtc = now
        });

        var mitigations = new List<TemporaryMitigationRecord>
        {
            new()
            {
                MitigationId = "sr_1",
                Kind = MitigationKind.TemporaryRequestOverride,
                State = MitigationState.Active,
                TargetName = ntSvc.CanonicalName,
                CanonicalKey = ntSvc.CanonicalKey,
                RawTargetName = ntSvc.CanonicalName,
                CallerType = CallerType.Service,
                CreatedUtc = now,
                ExpiresUtc = now.AddHours(12),
                EvidenceSummary = "Idle lock"
            }
        };

        BlockersViewModel? vm = null;
        fx.RunOnUi(() =>
        {
            vm = new BlockersViewModel(ctx.Store, ctx.OverrideService, ctx.Monitoring, ctx.Dialogs, (_, _) => { }, () => mitigations);
        });

        var row = Assert.Single(vm!.FilteredEntities, r => r.Id == ntSvc.Id);
        Assert.Equal("svchost.exe (defragsvc)", row.DisplayName);
        Assert.Contains(@"\Device\HarddiskVolume3", row.NameToolTip);
        Assert.Equal("Temp Overridden", row.StatusBadgeText);
        Assert.False(row.IsStatusOk);
        Assert.False(row.IsStatusWarn);
        Assert.False(row.IsStatusAccent);
    }

    private static LiveMonitorSnapshot CreateSnapshot(
        ActivePowerPlanInfo plan,
        IReadOnlyList<EvaluatedPowerRequest> requests,
        bool isDisplayViolating,
        bool isSleepViolating,
        TrayStatusColor color,
        string statusLine) =>
        new(
            DateTimeOffset.UtcNow,
            plan,
            new IdleSnapshot(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), false, DateTimeOffset.UtcNow, null),
            DisplayState.On,
            new LastWakeInfo(null, "Unknown", string.Empty, "Test"),
            new PollEvaluationResult(requests, isDisplayViolating, isSleepViolating, null, null, false, null, [], new Dictionary<string, AudioDriverAttribution>()),
            [],
            color,
            statusLine,
            IsPaused: false,
            PauseUntilUtc: null,
            PollError: null);

    private sealed class PhaseBTestContext : IDisposable
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"wg-phaseB-ui-{Guid.NewGuid():N}.db");
        private readonly string _profilePath = Path.Combine(Path.GetTempPath(), $"wg-phaseB-ui-prof-{Guid.NewGuid():N}.json");
        private readonly PowerBroadcastListener _listener = new();

        public WakeGuardStore Store { get; }
        public SleepControlConfigStore ConfigStore { get; }
        public SleepControlService SleepControl { get; }
        public MonitoringService Monitoring { get; }
        public OverrideManagementService OverrideService { get; }
        public DialogService Dialogs { get; }
        public DayTimelineService TimelineService { get; }

        public PhaseBTestContext()
        {
            var db = new WakeGuardDatabase(_dbPath, disablePooling: true);
            db.Initialize();
            Store = new WakeGuardStore(db);
            ConfigStore = new SleepControlConfigStore(Store, new UserLearnedProfileStore(_profilePath));
            var runner = new FakeRunner();
            var reqParser = new PowerRequestsParser();
            var ovParser = new PowerOverridesParser();
            var normalizer = new CallerNormalizer(new FakeDosResolver());
            var xref = new RequestCrossReferencer(normalizer);
            var eval = new PollEvaluator(Store, xref, normalizer);

            OverrideService = new OverrideManagementService(Store, runner, ovParser, normalizer);
            Dialogs = new DialogService(Store);
            TimelineService = new DayTimelineService(Store, new FakeEventReader());
            Monitoring = new MonitoringService(
                Store, runner, reqParser, ovParser, new FakeSchemeReader(),
                new FakeIdleProvider(), new FakeLastWakeProvider(), eval, _listener);
            SleepControl = new SleepControlService(
                ConfigStore, Store, new FakeTelemetry(), new FakePowerController(),
                () => false, () => [], () => new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800));
        }

        public void Dispose()
        {
            SleepControl.Dispose();
            Monitoring.Dispose();
            _listener.Dispose();
            try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
            try { if (File.Exists(_dbPath + "-wal")) File.Delete(_dbPath + "-wal"); } catch { }
            try { if (File.Exists(_dbPath + "-shm")) File.Delete(_dbPath + "-shm"); } catch { }
            try { if (File.Exists(_profilePath)) File.Delete(_profilePath); } catch { }
            try { if (File.Exists(_profilePath + ".bak")) File.Delete(_profilePath + ".bak"); } catch { }
        }
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    private sealed class FakeDosResolver : IDosDevicePathResolver
    {
        public string? ResolveNtPath(string ntPath) => ntPath;
    }

    private sealed class FakeEventReader : IEventLogReader
    {
        public Task<IReadOnlyList<NormalizedSystemEvent>> ReadSystemEventsAsync(DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NormalizedSystemEvent>>([]);
    }

    private sealed class FakeSchemeReader : IPowerSchemeReader
    {
        public ActivePowerPlanInfo ReadActivePlan() => new(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
    }

    private sealed class FakeIdleProvider : IIdleTimeProvider
    {
        public IdleSnapshot GetIdleSnapshot(DateTimeOffset nowUtc, DateTimeOffset? lastWakeUtc) =>
            new(TimeSpan.Zero, TimeSpan.Zero, false, nowUtc, lastWakeUtc);
    }

    private sealed class FakeLastWakeProvider : ILastWakeSourceProvider
    {
        public Task<LastWakeInfo> GetLastWakeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new LastWakeInfo(null, "Unknown", string.Empty, "Test"));
    }

    private sealed class FakeTelemetry : ISystemTelemetryProvider
    {
        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx, bool pollXInput, bool includeProcesses, bool pollAudioPlayback,
            bool pollFullscreen, bool pollSystemResources, IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan, bool pollGameDetection = false, GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75, bool pollRemoteSession = false) =>
            new(
                SampledUtc: DateTimeOffset.UtcNow,
                CpuUsagePercent: 1.0,
                TotalNetworkKBps: 0.0,
                AdapterNetworkKBps: new Dictionary<string, double>(),
                HasBattery: false,
                IsOnBattery: false,
                BatteryPercent: null,
                RunningProcessNames: new HashSet<string>(),
                RawLastInputIdle: TimeSpan.Zero,
                KeyboardIdle: TimeSpan.Zero,
                MouseIdle: TimeSpan.Zero,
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
                ActivePowerPlanName: activePlan?.SchemeName ?? "Balanced");

        public IReadOnlyList<string> GetNetworkAdapterNames() => [];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class FakePowerController : ISystemPowerController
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
}
