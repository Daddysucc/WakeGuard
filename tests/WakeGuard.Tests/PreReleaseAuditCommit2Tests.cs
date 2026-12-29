using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class PreReleaseAuditCommit2Tests
{
    private sealed class ActiveTelemetry : ISystemTelemetryProvider
    {
        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx, bool pollXInput, bool includeProcesses, bool pollAudioPlayback,
            bool pollFullscreen, bool pollSystemResources, IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan, bool pollGameDetection = false, GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75, bool pollRemoteSession = false)
        {
            var now = DateTimeOffset.UtcNow;
            return new SystemTelemetrySnapshot(
                now, 25.0, 50.0, new Dictionary<string, double>(),
                HasBattery: false, IsOnBattery: false, BatteryPercent: null,
                new HashSet<string>(), TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.MaxValue,
                false, 0, 0, 0, false, [], 0, false, null, "AcceptsNotifications",
                false, [], activePlan?.SchemeGuid, activePlan?.SchemeName ?? "Balanced",
                GpuUsagePercent: 10.0, IsGpuTelemetryAvailable: true,
                DiskIoMBps: 2.0, IsDiskTelemetryAvailable: true,
                ExternalRequests: activeExternalRequests);
        }

        public IReadOnlyList<string> GetNetworkAdapterNames() => ["Ethernet"];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class TrackingPower : ISystemPowerController
    {
        private readonly object _gate = new();
        public bool IsHeld { get; private set; }
        public string CurrentExecutionStateSummary => IsHeld ? "ES_CONTINUOUS | ES_SYSTEM_REQUIRED" : "ES_CONTINUOUS (None)";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;
        public bool IsHibernateAvailable() => true;

        public PowerCommandResult ApplyKeepAwakeHold(bool s, bool d, bool sh, string r)
        {
            lock (_gate) { IsHeld = s || d; }
            return new(true, "hold");
        }

        public PowerCommandResult ClearKeepAwakeHold()
        {
            lock (_gate) { IsHeld = false; }
            return new(true, "clear");
        }

        public PowerCommandResult TurnOffDisplays() => new(true, "display-off");
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction a) => new(true, $"exec:{a}");
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid g, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "plan"));
        public void Dispose() { }
    }

    private static (string Dir, WakeGuardStore Store, SleepControlConfigStore ConfigStore) CreateTempStores()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg-audit2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var db = new WakeGuardDatabase(Path.Combine(dir, "wg.db"), disablePooling: true);
        db.Initialize();
        var store = new WakeGuardStore(db);
        var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(Path.Combine(dir, "learned-profile.json")));
        return (dir, store, configStore);
    }

    [Fact]
    public async Task SetMode_MonitorOnly_RacingWithTickAsync_NeverLeavesOrphanedHold()
    {
        var (dir, store, configStore) = CreateTempStores();
        try
        {
            var baseUtc = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
            var power = new TrackingPower();
            using var coord = new SleepControlCoordinator(
                configStore, store, new ActiveTelemetry(), power, () => [], () => null, initialNowUtc: baseUtc);

            for (var round = 0; round < 30; round++)
            {
                var t = baseUtc.AddMinutes(round);
                coord.SetMode(round % 2 == 0 ? SleepControlMode.Heuristic : SleepControlMode.KeepAwake, nowOverrideUtc: t);

                using var cts = new CancellationTokenSource();
                var tickLoop = Task.Run(async () =>
                {
                    var i = 0;
                    while (!cts.IsCancellationRequested)
                    {
                        await coord.TickAsync(t.AddSeconds(i++));
                    }
                });

                await Task.Delay(5);
                coord.SetMode(SleepControlMode.MonitorOnly, nowOverrideUtc: t.AddSeconds(30));
                cts.Cancel();
                await tickLoop;

                Assert.Equal(SleepControlMode.MonitorOnly, coord.Settings.Mode);
                Assert.False(power.IsHeld, $"Orphaned Keep Awake hold detected on round {round}");
                Assert.False(coord.IsHoldingWakeLock, $"Coordinator still thinks it holds wake lock on round {round}");
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ConcurrentExportSuspendReset_WithTickAsync_ThrowsNoCollectionErrors()
    {
        var (dir, store, configStore) = CreateTempStores();
        try
        {
            var baseUtc = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
            var s = configStore.Load();
            s.Mode = SleepControlMode.Heuristic;
            configStore.Save(s, baseUtc);

            using var coord = new SleepControlCoordinator(
                configStore, store, new ActiveTelemetry(), new TrackingPower(), () => [], () => null, initialNowUtc: baseUtc);

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            var tickTask = Task.Run(async () =>
            {
                var i = 0;
                while (!cts.IsCancellationRequested)
                {
                    await coord.TickAsync(baseUtc.AddSeconds(i++));
                }
            });
            var exportTask = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var json = coord.ExportLearnedProfileJson(baseUtc);
                    Assert.NotEmpty(json);
                }
            });
            var lifecycleTask = Task.Run(() =>
            {
                var i = 0;
                while (!cts.IsCancellationRequested)
                {
                    var t = baseUtc.AddSeconds(i++);
                    if (i % 3 == 0) coord.NotifySystemSuspending(t);
                    else if (i % 3 == 1) coord.NotifySystemResumed(t);
                    else coord.ResetHeuristicBaseline(t);
                }
            });

            await Task.WhenAll(tickTask, exportTask, lifecycleTask).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
