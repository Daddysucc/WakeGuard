using System.IO;
using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;
using WakeGuard.App.Views;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Tests;

[Collection("AvaloniaHeadless")]
public sealed class PhaseABindingGuardsUiTests(AvaloniaHeadlessFixture fx)
{
    [Fact]
    public async Task AutoSleepAndKeepAwakeViews_HydrationAndRefresh_EmitZeroSpuriousSettingsWrites()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wg-phaseA-ui-{Guid.NewGuid():N}.db");
        var profilePath = Path.Combine(Path.GetTempPath(), $"wg-phaseA-prof-{Guid.NewGuid():N}.json");
        try
        {
            var db = new WakeGuardDatabase(dbPath, disablePooling: true);
            db.Initialize();
            var store = new WakeGuardStore(db);
            var configStore = new SleepControlConfigStore(store, new UserLearnedProfileStore(profilePath));

            var savedTarget = new DateTimeOffset(2026, 12, 20, 22, 30, 0, TimeSpan.Zero);
            var initialSettings = new SleepControlSettings
            {
                Mode = SleepControlMode.MonitorOnly,
                KeepAwake = new KeepAwakeConfig
                {
                    TimerEnabled = false,
                    TimerKind = KeepAwakeTimerKind.Duration,
                    TargetDateTimeLocal = savedTarget,
                    NetworkAdapterName = "Ethernet",
                    TargetProcessName = "ffmpeg.exe"
                },
                AutoSleep = new AutoSleepConfig
                {
                    AutoPowerPlanSwitchEnabled = false,
                    ActivePowerPlanGuid = string.Empty,
                    IdlePowerPlanGuid = string.Empty
                }
            };
            configStore.Save(initialSettings, DateTimeOffset.UtcNow);
            var rawBefore = store.GetAppSetting(SleepControlConfigStore.SettingsKey);

            var telemetry = new FakeTelemetry();
            var power = new FakePowerController();
            using var sleepControl = new SleepControlService(
                configStore,
                store,
                telemetry,
                power,
                () => false,
                () => [],
                () => new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Ausbalanciert", 600, 1800));
            var dialogs = new DialogService(store);

            const string germanPlans = """
                GUID des Energieschemas: 381b4222-f694-41f0-9685-ff5bb260df2e  (Ausbalanciert) *
                GUID des Energieschemas: a1841308-3541-4fab-bc81-f71556f20b4a  (Energiesparmodus)
                GUID des Energieschemas: 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c  (Höchstleistung)
                """;
            var runner = new FakeRunner(germanPlans);

            AutoSleepViewModel? autoVm = null;
            KeepAwakeViewModel? keepVm = null;
            fx.RunOnUi(() =>
            {
                autoVm = new AutoSleepViewModel(sleepControl, runner, dialogs, (_, _) => { });
                keepVm = new KeepAwakeViewModel(sleepControl, dialogs, (_, _) => { });
                _ = new AutoSleepView { DataContext = autoVm };
                _ = new KeepAwakeView { DataContext = keepVm };
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            });

            await autoVm!.EnsureLoadedAsync();
            fx.RunOnUi(() =>
            {
                keepVm!.RefreshNetworkAdaptersCommand.Execute(null);
                keepVm.RefreshProcessesCommand.Execute(null);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            });

            Assert.Equal(PowerBroadcastConstants.SchemeBalanced.ToString("D"), autoVm.SelectedActivePlanGuid);
            Assert.Equal(PowerBroadcastConstants.SchemePowerSaver.ToString("D"), autoVm.SelectedIdlePlanGuid);
            Assert.Equal("Ethernet", keepVm!.SelectedNetworkAdapter);
            Assert.Equal("ffmpeg.exe", keepVm.TargetProcessName);
            Assert.Equal(rawBefore, store.GetAppSetting(SleepControlConfigStore.SettingsKey));
            Assert.DoesNotContain(store.GetChangeLog(50), e => e.ActionType == ChangeActionType.SettingChanged);

            // Editing an unrelated KeepAwake setting while UseDateTimeTimer == false must NOT overwrite TargetDateTimeLocal
            fx.RunOnUi(() =>
            {
                keepVm.BlockSleep = true;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            });
            var persisted = configStore.Load();
            Assert.Equal(savedTarget, persisted.KeepAwake.TargetDateTimeLocal);
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(dbPath + "-wal")) File.Delete(dbPath + "-wal"); } catch { }
            try { if (File.Exists(dbPath + "-shm")) File.Delete(dbPath + "-shm"); } catch { }
            try { if (File.Exists(profilePath)) File.Delete(profilePath); } catch { }
            try { if (File.Exists(profilePath + ".bak")) File.Delete(profilePath + ".bak"); } catch { }
        }
    }

    [Fact]
    public void NormalizeBatteryStatus_ExcludesDesktopUsbUps()
    {
        // Desktop USB-UPS: systemHasNonUpsBattery = false -> treated as desktop without battery
        var ups = WindowsSystemTelemetryProvider.NormalizeBatteryStatus(
            systemHasNonUpsBattery: false, acLineStatus: 0, batteryFlag: 1, rawPercent: 92);
        Assert.False(ups.HasBattery);
        Assert.False(ups.IsOnBattery);
        Assert.Null(ups.BatteryPercent);

        // Laptop on battery
        var laptop = WindowsSystemTelemetryProvider.NormalizeBatteryStatus(
            systemHasNonUpsBattery: true, acLineStatus: 0, batteryFlag: 1, rawPercent: 64);
        Assert.True(laptop.HasBattery);
        Assert.True(laptop.IsOnBattery);
        Assert.Equal(64, laptop.BatteryPercent);
    }

    private sealed class FakeRunner(string powerCfgLOutput) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult(0, powerCfgLOutput, string.Empty));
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
                CpuUsagePercent: 2.0,
                TotalNetworkKBps: 5.0,
                AdapterNetworkKBps: new Dictionary<string, double>(),
                HasBattery: false,
                IsOnBattery: false,
                BatteryPercent: null,
                RunningProcessNames: new HashSet<string>(["ffmpeg", "explorer"]),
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

        public IReadOnlyList<string> GetNetworkAdapterNames() => ["Ethernet", "Wi-Fi"];
        public IReadOnlyList<string> GetRunningProcessNames() => ["explorer", "ffmpeg"];
    }

    private sealed class FakePowerController : ISystemPowerController
    {
        public string CurrentExecutionStateSummary => "ES_CONTINUOUS (None)";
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
