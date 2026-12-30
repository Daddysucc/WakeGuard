using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using WakeGuard.App.Services;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Tests;

public sealed class FinalAuditTelemetryTests
{
    [Fact]
    public void TryReadActiveDisplayPathTech_ReadsTargetAvailableAtOffset60_NotStatusFlagsAt64()
    {
        Assert.Equal(60, WindowsSystemTelemetryProvider.DisplayConfigTargetAvailableOffset);

        const int techHdmi = 5;
        var entry = new byte[WindowsSystemTelemetryProvider.DisplayConfigPathStride];

        // Active path with targetAvailable=0 (offset 60) and statusFlags=1 (offset 64):
        // previously misread statusFlags and treated a disconnected target as available.
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(WindowsSystemTelemetryProvider.DisplayConfigOutputTechOffset, 4), techHdmi);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(60, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(64, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(WindowsSystemTelemetryProvider.DisplayConfigFlagsOffset, 4), WindowsSystemTelemetryProvider.DisplayConfigPathActiveFlag);
        Assert.False(WindowsSystemTelemetryProvider.TryReadActiveDisplayPathTech(entry, out _));

        // Active path with targetAvailable=1 (offset 60) and statusFlags=0 (offset 64):
        // previously dropped because statusFlags was 0.
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(60, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(64, 4), 0);
        Assert.True(WindowsSystemTelemetryProvider.TryReadActiveDisplayPathTech(entry, out var tech));
        Assert.Equal(techHdmi, tech);

        // Inactive path (flags=0) must be excluded even when targetAvailable=1.
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(WindowsSystemTelemetryProvider.DisplayConfigFlagsOffset, 4), 0);
        Assert.False(WindowsSystemTelemetryProvider.TryReadActiveDisplayPathTech(entry, out _));

        // Truncated entry must fail cleanly.
        Assert.False(WindowsSystemTelemetryProvider.TryReadActiveDisplayPathTech(entry.AsSpan(0, 40), out _));
    }

    [Fact]
    public void ShouldTriggerThermalResourceRefresh_SuppressesPollingDuringBackoff()
    {
        var interval = TimeSpan.FromSeconds(30);
        var t0 = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var retryAfter = t0.AddMinutes(5);

        // Even with MinValue or stale lastThermalTicks, active backoff blocks 1 Hz resource refresh storms.
        Assert.False(WindowsSystemTelemetryProvider.ShouldTriggerThermalResourceRefresh(
            DateTimeOffset.MinValue.Ticks, retryAfter.Ticks, t0.AddSeconds(1), interval));
        Assert.False(WindowsSystemTelemetryProvider.ShouldTriggerThermalResourceRefresh(
            t0.AddMinutes(-1).Ticks, retryAfter.Ticks, t0.AddSeconds(45), interval));

        // Once backoff expires, polling resumes.
        Assert.True(WindowsSystemTelemetryProvider.ShouldTriggerThermalResourceRefresh(
            t0.AddMinutes(-1).Ticks, retryAfter.Ticks, retryAfter, interval));

        // Outside backoff, standard 30s interval is respected.
        Assert.False(WindowsSystemTelemetryProvider.ShouldTriggerThermalResourceRefresh(
            t0.Ticks, DateTimeOffset.MinValue.Ticks, t0.AddSeconds(1), interval));
        Assert.True(WindowsSystemTelemetryProvider.ShouldTriggerThermalResourceRefresh(
            t0.Ticks, DateTimeOffset.MinValue.Ticks, t0.AddSeconds(30), interval));
    }

    [Fact]
    public void NotifySystemResumed_AndShortSampleIntervals_ResetSplitNetworkAndResourceTimestamp()
    {
        using var provider = new WindowsSystemTelemetryProvider(new StubAudioSessionProvider([]));

        var first = provider.Sample(
            mouseJitterTolerancePx: 4,
            pollXInput: false,
            includeProcesses: false,
            pollAudioPlayback: false,
            pollFullscreen: false,
            pollSystemResources: false,
            activeExternalRequests: [],
            activePlan: null);
        Assert.Equal(0.0, first.TotalNetworkKBps);
        Assert.Equal(0.0, first.NetworkUploadKBps);
        Assert.Equal(0.0, first.NetworkDownloadKBps);

        // Immediate second sample (<50ms on fast hosts, or live traffic if >50ms elapsed) stays synced with TotalNetworkKBps.
        var rapid = provider.Sample(
            mouseJitterTolerancePx: 4,
            pollXInput: false,
            includeProcesses: false,
            pollAudioPlayback: false,
            pollFullscreen: false,
            pollSystemResources: false,
            activeExternalRequests: [],
            activePlan: null);
        if (rapid.TotalNetworkKBps == 0.0)
        {
            Assert.Equal(0.0, rapid.NetworkUploadKBps);
            Assert.Equal(0.0, rapid.NetworkDownloadKBps);
        }

        // NotifySystemResumed resets both split network rates and ResourceSampledUtc.
        provider.NotifySystemResumed();
        var afterResume = provider.Sample(
            mouseJitterTolerancePx: 4,
            pollXInput: false,
            includeProcesses: false,
            pollAudioPlayback: false,
            pollFullscreen: false,
            pollSystemResources: false,
            activeExternalRequests: [],
            activePlan: null);
        Assert.Equal(0.0, afterResume.TotalNetworkKBps);
        Assert.Equal(0.0, afterResume.NetworkUploadKBps);
        Assert.Equal(0.0, afterResume.NetworkDownloadKBps);
        Assert.Null(afterResume.ResourceSampledUtc);
    }

    [Fact]
    public void GpuAndAudioPeakNormalization_RejectsNonFiniteAndClampsRange()
    {
        Assert.False(WindowsSystemTelemetryProvider.IsValidGpuUtilizationSample(double.NaN));
        Assert.False(WindowsSystemTelemetryProvider.IsValidGpuUtilizationSample(double.PositiveInfinity));
        Assert.False(WindowsSystemTelemetryProvider.IsValidGpuUtilizationSample(double.NegativeInfinity));
        Assert.False(WindowsSystemTelemetryProvider.IsValidGpuUtilizationSample(0.0));
        Assert.False(WindowsSystemTelemetryProvider.IsValidGpuUtilizationSample(-3.5));
        Assert.True(WindowsSystemTelemetryProvider.IsValidGpuUtilizationSample(0.1));
        Assert.True(WindowsSystemTelemetryProvider.IsValidGpuUtilizationSample(62.5));

        Assert.Equal(0.0, WindowsSystemTelemetryProvider.NormalizeAudioPeakLevel(float.NaN));
        Assert.Equal(0.0, WindowsSystemTelemetryProvider.NormalizeAudioPeakLevel(float.PositiveInfinity));
        Assert.Equal(0.0, WindowsSystemTelemetryProvider.NormalizeAudioPeakLevel(float.NegativeInfinity));
        Assert.Equal(0.0, WindowsSystemTelemetryProvider.NormalizeAudioPeakLevel(-0.25f));
        Assert.Equal(1.0, WindowsSystemTelemetryProvider.NormalizeAudioPeakLevel(1.75f));
        Assert.Equal(0.42, WindowsSystemTelemetryProvider.NormalizeAudioPeakLevel(0.42f), 4);

        Assert.Equal(0f, WasapiAudioSessionProvider.NormalizePeakValue(float.NaN));
        Assert.Equal(0f, WasapiAudioSessionProvider.NormalizePeakValue(float.PositiveInfinity));
        Assert.Equal(0f, WasapiAudioSessionProvider.NormalizePeakValue(float.NegativeInfinity));
        Assert.Equal(0f, WasapiAudioSessionProvider.NormalizePeakValue(-0.1f));
        Assert.Equal(1f, WasapiAudioSessionProvider.NormalizePeakValue(2.5f));
        Assert.Equal(0.75f, WasapiAudioSessionProvider.NormalizePeakValue(0.75f), 4);
    }

    [Fact]
    public void ResolveRunningProcessNamesFallback_PreservesLastGoodOnEmptyOrNull()
    {
        string[] lastGood = ["explorer", "notepad", "WakeGuard.App"];

        Assert.Same(lastGood, WindowsSystemTelemetryProvider.ResolveRunningProcessNamesFallback(null, lastGood));
        Assert.Same(lastGood, WindowsSystemTelemetryProvider.ResolveRunningProcessNamesFallback([], lastGood));

        string[] fresh = ["explorer", "code"];
        Assert.Same(fresh, WindowsSystemTelemetryProvider.ResolveRunningProcessNamesFallback(fresh, lastGood));
    }

    [Fact]
    public async Task MonitoringService_Dispose_UnsubscribesPowerListenerAndGuardsPostDisposeRefresh()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wakeguard_mon_{Guid.NewGuid():N}.db");
        try
        {
            var db = new WakeGuardDatabase(dbPath);
            db.Initialize();
            var store = new WakeGuardStore(db);
            using var listener = new PowerBroadcastListener();
            var normalizer = new CallerNormalizer();
            var crossRef = new RequestCrossReferencer(normalizer);
            var evaluator = new PollEvaluator(store, crossRef, normalizer);

            var service = new MonitoringService(
                store,
                new StubProcessRunner(),
                new PowerRequestsParser(),
                new PowerOverridesParser(),
                new StubPowerSchemeReader(),
                new StubIdleTimeProvider(),
                new StubLastWakeProvider(),
                evaluator,
                listener);

            service.Dispose();
            service.Dispose(); // idempotent

            // Calling TriggerRefreshAsync after Dispose must complete cleanly without ObjectDisposedException.
            await service.TriggerRefreshAsync(forceOverrideRefresh: true);

            // Confirm all PowerBroadcastListener event subscriptions were detached.
            var listenerType = typeof(PowerBroadcastListener);
            foreach (var fieldName in new[]
                     {
                         "ActivePowerSchemeChanged",
                         "DisplayStateChanged",
                         "SystemSuspending",
                         "SessionEnding",
                         "SystemResumed"
                     })
            {
                var field = listenerType.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(field);
                Assert.Null(field!.GetValue(listener));
            }
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }

    private sealed class StubAudioSessionProvider(IReadOnlyList<AudioSessionInfo> render) : IAudioSessionProvider
    {
        public IReadOnlyList<AudioSessionInfo> GetActiveRenderSessions() => render;
    }

    private sealed class StubProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    private sealed class StubPowerSchemeReader : IPowerSchemeReader
    {
        public ActivePowerPlanInfo ReadActivePlan() =>
            new(Guid.Empty, "Balanced", 600, 1800);
    }

    private sealed class StubIdleTimeProvider : IIdleTimeProvider
    {
        public IdleSnapshot GetIdleSnapshot(DateTimeOffset nowUtc, DateTimeOffset? lastResumeUtc) =>
            new(TimeSpan.Zero, TimeSpan.Zero, false, nowUtc, lastResumeUtc);
    }

    private sealed class StubLastWakeProvider : ILastWakeSourceProvider
    {
        public Task<LastWakeInfo> GetLastWakeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new LastWakeInfo(null, "Unknown", string.Empty, "Stub"));
    }
}
