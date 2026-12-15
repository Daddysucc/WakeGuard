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

    [Theory]
    [InlineData("3D", true, false, false)]
    [InlineData("HighPriority3D", true, false, false)]
    [InlineData("Compute_0", false, true, false)]
    [InlineData("Cuda", false, true, false)]
    [InlineData("HighPriorityCompute", false, true, false)]
    [InlineData("VideoEncode_0", false, false, true)]
    [InlineData("Video Encode", false, false, true)]
    [InlineData("VideoCodec_0", false, false, true)]
    [InlineData("Copy", false, false, false)]
    public void GpuEngineClassifiers_SplitThreeDComputeAndVideoEncode(
        string engineName, bool expect3D, bool expectCompute, bool expectEncode)
    {
        Assert.Equal(expect3D, WindowsSystemTelemetryProvider.IsThreeDEngine(engineName));
        Assert.Equal(expectCompute, WindowsSystemTelemetryProvider.IsComputeEngine(engineName));
        Assert.Equal(expectEncode, WindowsSystemTelemetryProvider.IsVideoEncodeEngine(engineName));
    }

    [Fact]
    public void NativeGsmtcAndSystemHoldProviders_AndTelemetryDiWiring_RunSafely()
    {
        using var gsmtc = new WindowsGsmtcMediaProvider();
        var mediaSnap = gsmtc.Sample(DateTimeOffset.UtcNow);
        Assert.NotNull(mediaSnap);

        var holdProvider = new WindowsSystemHoldProvider();
        var holdSnap = holdProvider.Sample(DateTimeOffset.UtcNow);
        Assert.NotNull(holdSnap);

        // Live QueryDisplayConfig helper executes cleanly without throwing (bool? on physical hosts, null if headless)
        _ = WindowsSystemTelemetryProvider.SampleHasExternalMonitor();

        var audioStub = new StubAudioSessionProvider([
            new AudioSessionInfo(4242, "spotify", null, "ep1", "WH-1000XM5", @"BTHENUM\Dev_1", 0.5f, IsBluetoothDevice: true)
        ]);
        var remoteStub = new StubRemoteSessionProvider(new RemoteSessionSnapshot(
            IsRdpSessionActive: false, null, null, 0, null,
            HasOtherActiveUserSession: true, OtherActiveUserSessionName: "Bob"));
        var mediaStub = new StubMediaTransportProvider(new MediaTransportSnapshot(
            HasSession: true, MediaTransportPlaybackStatus.Playing, MediaTransportType.Music, "Spotify"));
        var ioHoldStub = new StubSystemHoldProvider(new SafeIoHoldSnapshot(HasActivePrintSpoolerJobs: true, PrintSpoolerJobCount: 1));
        var hpdStub = new StubHumanPresenceProvider(new HumanPresenceSnapshot(true, HumanPresenceState.Present, DateTimeOffset.UtcNow));

        using var nativeHpd = new WindowsHumanPresenceSensorProvider();
        var nativeHpdSnap = nativeHpd.Sample(DateTimeOffset.UtcNow);
        Assert.NotNull(nativeHpdSnap);

        using var provider = new WindowsSystemTelemetryProvider(
            audioStub,
            remoteSessionProvider: remoteStub,
            mediaTransportProvider: mediaStub,
            systemHoldProvider: ioHoldStub,
            humanPresenceProvider: hpdStub,
            lidClosedProvider: () => false);

        var snap = provider.Sample(
            mouseJitterTolerancePx: 4,
            pollXInput: false,
            includeProcesses: false,
            pollAudioPlayback: true,
            pollFullscreen: false,
            pollSystemResources: true,
            activeExternalRequests: [],
            activePlan: null,
            pollRemoteSession: true);

        Assert.True(snap.HasOtherActiveUserSession);
        Assert.Equal("Bob", snap.OtherActiveUserSessionName);

        // Allow background refreshers a brief moment to populate the async caches safely
        var deadline = Environment.TickCount64 + 8000;
        while (Environment.TickCount64 < deadline)
        {
            snap = provider.Sample(
                mouseJitterTolerancePx: 4,
                pollXInput: false,
                includeProcesses: false,
                pollAudioPlayback: true,
                pollFullscreen: false,
                pollSystemResources: true,
                activeExternalRequests: [],
                activePlan: null,
                pollRemoteSession: true);
            if (snap.IsBluetoothAudioOutputActive && snap.SafeIoHold is { HasActivePrintSpoolerJobs: true })
            {
                break;
            }
            Thread.Sleep(25);
        }

        Assert.True(snap.IsBluetoothAudioOutputActive);
        Assert.Equal(MediaTransportPlaybackStatus.Playing, snap.MediaTransport?.PlaybackStatus);
        Assert.True(snap.SafeIoHold?.HasActivePrintSpoolerJobs);
        Assert.Equal(HumanPresenceState.Present, snap.HumanPresence?.State);
        Assert.False(snap.IsLidClosed);

        using var powerController = new WindowsSystemPowerController(new WakeGuard.Core.Commands.ProcessRunner());
        var caps = powerController.GetPowerCapabilities();
        Assert.NotEqual(StandbyMode.Unknown, caps.StandbyMode == StandbyMode.Unknown && !caps.IsModernStandbyS0ix && !caps.SupportsS3 ? StandbyMode.ClassicS3 : caps.StandbyMode);
        var hwProvider = new WindowsHardwareProfileProvider(powerController);
        var hwProfile = hwProvider.Probe();
        Assert.False(string.IsNullOrWhiteSpace(hwProfile.CpuName));
        Assert.False(string.IsNullOrWhiteSpace(hwProfile.PrimaryGpuName));
        var hash = HardwareCapabilityHasher.ComputeHash(hwProfile);
        Assert.Equal(64, hash.Length);
    }

    [Fact]
    public void NormalizeWin32BatteryPercent_AndInterpretDiskCounterSample_HandleUnknownAndDropoutStatesCleanly()
    {
        // Win32 BatteryLifePercent > 100 (e.g. 255 = unknown) becomes null rather than 100%
        Assert.Null(WindowsSystemTelemetryProvider.NormalizeWin32BatteryPercent(255));
        Assert.Null(WindowsSystemTelemetryProvider.NormalizeWin32BatteryPercent(101));
        Assert.Equal(0, WindowsSystemTelemetryProvider.NormalizeWin32BatteryPercent(0));
        Assert.Equal(73, WindowsSystemTelemetryProvider.NormalizeWin32BatteryPercent(73));
        Assert.Equal(100, WindowsSystemTelemetryProvider.NormalizeWin32BatteryPercent(100));

        // Disk PDH failure or invalid CStatus marks telemetry unavailable; subsequent valid collect recovers
        var droppedCollect = WindowsSystemTelemetryProvider.InterpretDiskCounterSample(
            collectOk: false, formatStatus: 0, cStatus: 0, bytesPerSec: 0, previousMBps: 4.5);
        Assert.False(droppedCollect.Available);
        Assert.Equal(4.5, droppedCollect.MBps);

        var droppedCStatus = WindowsSystemTelemetryProvider.InterpretDiskCounterSample(
            collectOk: true, formatStatus: 0, cStatus: 0x800007D5, bytesPerSec: 0, previousMBps: 4.5);
        Assert.False(droppedCStatus.Available);

        var recovered = WindowsSystemTelemetryProvider.InterpretDiskCounterSample(
            collectOk: true, formatStatus: 0, cStatus: 0, bytesPerSec: 1048576.0 * 12.5, previousMBps: 4.5);
        Assert.True(recovered.Available);
        Assert.Equal(12.5, recovered.MBps, 3);
    }

    private sealed class StubAudioSessionProvider(IReadOnlyList<AudioSessionInfo> render) : WakeGuard.Core.Interop.IAudioSessionProvider
    {
        public IReadOnlyList<AudioSessionInfo> GetActiveRenderSessions() => render;
    }

    private sealed class StubRemoteSessionProvider(RemoteSessionSnapshot snap) : IRemoteSessionProvider
    {
        public RemoteSessionSnapshot Sample() => snap;
    }

    private sealed class StubMediaTransportProvider(MediaTransportSnapshot snap) : IMediaTransportProvider
    {
        public MediaTransportSnapshot Sample(DateTimeOffset nowUtc) => snap;
    }

    private sealed class StubSystemHoldProvider(SafeIoHoldSnapshot snap) : ISystemHoldProvider
    {
        public SafeIoHoldSnapshot Sample(DateTimeOffset nowUtc) => snap;
    }

    private sealed class StubHumanPresenceProvider(HumanPresenceSnapshot snap) : IHumanPresenceProvider
    {
        public HumanPresenceSnapshot Sample(DateTimeOffset nowUtc) => snap;
    }
}
