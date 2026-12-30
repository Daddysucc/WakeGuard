using System.IO;
using WakeGuard.App.Services;
using WakeGuard.App.Views;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Tests;

public sealed class FinalAuditShellNonUiTests
{
    private const int WmQueryEndSession = 0x0011;
    private const int WmEndSession = 0x0016;

    private static (string TempDir, WakeGuardDatabase Db, WakeGuardStore Store, SleepControlConfigStore ConfigStore) CreateTempStore()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wakeguard-shell-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "wakeguard.db");
        var db = new WakeGuardDatabase(dbPath, disablePooling: true);
        db.Initialize();
        var store = new WakeGuardStore(db);
        var configStore = new SleepControlConfigStore(store);
        return (tempDir, db, store, configStore);
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    private sealed class ThrowingMitigationController : ISystemMitigationController
    {
        public List<string> RestoredDevices { get; } = [];
        public int RemoveOverrideCalls { get; private set; }

        public Task<PowerCommandResult> ApplyTemporaryRequestOverrideAsync(
            CallerType callerType,
            string rawCallerName,
            PowerRequestTypeFlags flags,
            CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "noop"));

        public Task<PowerCommandResult> RemoveTemporaryRequestOverrideAsync(
            CallerType callerType,
            string rawCallerName,
            PowerRequestTypeFlags previousFlags,
            CancellationToken ct = default)
        {
            RemoveOverrideCalls++;
            throw new TimeoutException("powercfg.exe timed out");
        }

        public Task<PowerCommandResult> ApplyTemporaryDisableDeviceWakeAsync(
            string deviceName,
            CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "noop"));

        public Task<PowerCommandResult> RestoreDeviceWakeAsync(
            string deviceName,
            CancellationToken ct = default)
        {
            RestoredDevices.Add(deviceName);
            return Task.FromResult(new PowerCommandResult(true, $"powercfg /devicedisablewake \"{deviceName}\""));
        }
    }

    private sealed class BlockingTelemetryProvider : ISystemTelemetryProvider
    {
        private readonly ManualResetEventSlim _entered = new(false);
        private readonly ManualResetEventSlim _release = new(false);
        private int _sampleCalls;

        public int SampleCalls => Volatile.Read(ref _sampleCalls);

        public bool WaitUntilEntered(TimeSpan timeout) => _entered.Wait(timeout);
        public void Release() => _release.Set();

        public SystemTelemetrySnapshot Sample(
            int mouseJitterTolerancePx,
            bool pollXInput,
            bool includeProcesses,
            bool pollAudioPlayback,
            bool pollFullscreen,
            bool pollSystemResources,
            IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
            ActivePowerPlanInfo? activePlan,
            bool pollGameDetection = false,
            GameFilterLists? gameFilters = null,
            int gameAltTabGraceSeconds = 75,
            bool pollRemoteSession = false)
        {
            Interlocked.Increment(ref _sampleCalls);
            _entered.Set();
            _release.Wait(TimeSpan.FromSeconds(5));

            return new SystemTelemetrySnapshot(
                SampledUtc: DateTimeOffset.UtcNow,
                CpuUsagePercent: 1,
                TotalNetworkKBps: 0,
                AdapterNetworkKBps: new Dictionary<string, double>(),
                HasBattery: false,
                IsOnBattery: false,
                BatteryPercent: null,
                RunningProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                RawLastInputIdle: TimeSpan.FromMinutes(1),
                KeyboardIdle: TimeSpan.FromMinutes(1),
                MouseIdle: TimeSpan.FromMinutes(1),
                ControllerIdle: TimeSpan.FromMinutes(1),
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
                ActivePowerPlanGuid: null,
                ActivePowerPlanName: "Balanced");
        }

        public IReadOnlyList<string> GetNetworkAdapterNames() => [];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class FakePowerController : ISystemPowerController
    {
        public string CurrentExecutionStateSummary => "ES_CONTINUOUS";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;

        public PowerCommandResult ApplyKeepAwakeHold(
            bool blockSleep,
            bool blockDisplay,
            bool blockInteractiveShutdown,
            string reason) => new(true, "noop");

        public PowerCommandResult ClearKeepAwakeHold() => new(true, "noop");
        public PowerCommandResult TurnOffDisplays() => new(true, "noop");
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action) => new(true, "noop");
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "noop"));
        public void Dispose() { }
    }

    [Fact]
    public void PowerBroadcastListener_SplitsQueryEndSessionFromConfirmedEndSession()
    {
        using var listener = new PowerBroadcastListener();
        var queryCount = 0;
        var endingCount = 0;
        listener.QueryEndSession += (_, _) => queryCount++;
        listener.SessionEnding += (_, _) => endingCount++;

        // WM_QUERYENDSESSION alone (e.g. cancelled shutdown or Restart Manager probe) must NOT raise SessionEnding.
        listener.ProcessMessageForTest(WmQueryEndSession, IntPtr.Zero, IntPtr.Zero);
        Assert.Equal(1, queryCount);
        Assert.Equal(0, endingCount);

        // WM_ENDSESSION with wParam == 0 indicates shutdown was cancelled.
        listener.ProcessMessageForTest(WmEndSession, IntPtr.Zero, IntPtr.Zero);
        Assert.Equal(1, queryCount);
        Assert.Equal(0, endingCount);

        // Confirmed WM_ENDSESSION (wParam != 0) raises SessionEnding.
        listener.ProcessMessageForTest(WmEndSession, new IntPtr(1), IntPtr.Zero);
        Assert.Equal(1, queryCount);
        Assert.Equal(1, endingCount);
    }

    [Fact]
    public void TemporaryMitigationCleanup_ContinuesAfterThrowingItemAndPersistsRemaining()
    {
        var (tempDir, _, _, configStore) = CreateTempStore();
        try
        {
            var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
            configStore.SaveHeuristicMitigations(new HeuristicMitigationStoreState
            {
                ActiveMitigations =
                [
                    new TemporaryMitigationRecord
                    {
                        MitigationId = "m-device",
                        Kind = MitigationKind.TemporaryWakeArmDisable,
                        State = MitigationState.Active,
                        TargetName = "Mouse Device",
                        RawTargetName = "Mouse Device",
                        AppliedTargetName = "Mouse Device",
                        CreatedUtc = now,
                        ExpiresUtc = now.AddHours(1)
                    },
                    new TemporaryMitigationRecord
                    {
                        MitigationId = "m-override",
                        Kind = MitigationKind.TemporaryRequestOverride,
                        State = MitigationState.Active,
                        TargetName = "throwing.exe",
                        RawTargetName = "throwing.exe",
                        CallerType = CallerType.Process,
                        PreviousOverrideFlags = PowerRequestTypeFlags.None,
                        CreatedUtc = now,
                        ExpiresUtc = now.AddHours(1)
                    }
                ]
            }, now);

            var controller = new ThrowingMitigationController();
            var exitCode = TemporaryMitigationCleanup.Run(configStore, controller, now.AddMinutes(5));

            Assert.Equal(1, exitCode);
            Assert.Equal(1, controller.RemoveOverrideCalls);
            Assert.Equal(["Mouse Device"], controller.RestoredDevices);

            var persisted = configStore.LoadHeuristicMitigations();
            var remaining = Assert.Single(persisted.ActiveMitigations);
            Assert.Equal("m-override", remaining.MitigationId);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task SleepControlService_DisposeDrainsImmediateTickAndIgnoresPostDisposeCallbacks()
    {
        var (tempDir, _, store, configStore) = CreateTempStore();
        try
        {
            var telemetry = new BlockingTelemetryProvider();
            var power = new FakePowerController();
            var service = new SleepControlService(
                configStore,
                store,
                telemetry,
                power,
                () => false,
                () => [],
                () => null);

            service.SetMode(SleepControlMode.KeepAwake, ChangeInitiator.User, "test");
            Assert.True(telemetry.WaitUntilEntered(TimeSpan.FromSeconds(5)));

            var disposeTask = Task.Run(() => service.Dispose());
            telemetry.Release();
            var completed = await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(disposeTask, completed);
            await disposeTask;
            Assert.Equal(0, service.PendingImmediateTickCount);

            var callsAfterDispose = telemetry.SampleCalls;
            service.NotifySystemSuspending();
            service.NotifySystemWakeDetected();
            service.NotifySystemResumed();
            service.SaveLearningNow();
            service.LiveUiActive = true;

            Assert.Equal(0, service.PendingImmediateTickCount);
            Assert.Equal(callsAfterDispose, telemetry.SampleCalls);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

}

[Collection("AvaloniaHeadless")]
public sealed class FinalAuditShellUiTests(AvaloniaHeadlessFixture fx)
{
    [Fact]
    public void PowerActionCountdownWindow_ClosingProgrammaticallyCancelsOutcome()
    {
        fx.RunOnUi(() =>
        {
            var req = new PowerActionCountdownRequest(
                Headline: "WakeGuard — Sleep PC",
                ActionLabel: "Sleep PC",
                Reason: "Shutdown test",
                CountdownSeconds: 30,
                AllowDelay: true,
                Action: PowerCompletionAction.Sleep);

            var win = new PowerActionCountdownWindow(req);
            CountdownOutcome? reported = null;
            win.ResultReady += (_, outcome) => reported = outcome;
            win.Show();
            win.Close();

            Assert.Equal(CountdownOutcome.Cancelled, win.Outcome);
            Assert.Equal(CountdownOutcome.Cancelled, reported);
        });
    }
}
