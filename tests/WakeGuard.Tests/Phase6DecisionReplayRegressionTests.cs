using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;
using Xunit.Abstractions;

namespace WakeGuard.Tests;

public sealed class Phase6DecisionReplayRegressionTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 20, 0, 0, TimeSpan.Zero); // Wednesday evening UTC

    private static HeuristicConfig BalancedConfig(
        PowerCompletionAction sleepAction = PowerCompletionAction.Sleep,
        int preSleepWarningSeconds = 30) => new()
    {
        Sensitivity = HeuristicSensitivity.Balanced,
        SleepAction = sleepAction,
        PreSleepWarningSeconds = preSleepWarningSeconds,
        FollowWindowsTimers = false,
        EnableAdaptiveRoutineLearning = true,
        EnableGpuSignal = true,
        EnableDiskIoSignal = true,
        EnableGameDetection = true,
        RespectActiveRdpSession = true,
        EndMediaLeftPlaying = true,
        EnableLidClosedHotBagGuard = true,
        AllowDisplayOffDuringBackgroundWork = true,
        TurnOffDisplaysBeforeSleep = true
    };

    private static SystemTelemetrySnapshot Snap(
        DateTimeOffset at,
        TimeSpan idle,
        double cpu = 2.0,
        double gpu = 2.0,
        double gpu3D = 0.0,
        double gpuCompute = 0.0,
        double gpuEncode = 0.0,
        double gpuDecode = 0.0,
        double disk = 0.5,
        double netDown = 10.0,
        double netUp = 3.0,
        string? foregroundApp = "explorer",
        string? topCpu = null,
        string? topGpu = null,
        string? topNet = null,
        string? topDisk = null,
        GameDetectionSnapshot? game = null,
        MediaTransportSnapshot? media = null,
        IReadOnlyList<string>? audio = null,
        IReadOnlyList<ExternalRequestInfo>? externalRequests = null,
        bool isLocked = false,
        bool hasBattery = false,
        bool isOnBattery = false,
        int? batteryPercent = 100,
        bool? isLidClosed = false,
        double? thermalCelsius = null,
        string userNotificationState = "AcceptsNotifications",
        bool hasOtherActiveUser = false,
        string? otherUser = null,
        DisplayState displayState = DisplayState.On)
    {
        return new SystemTelemetrySnapshot(
            SampledUtc: at,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: netDown + netUp,
            AdapterNetworkKBps: new Dictionary<string, double> { ["Ethernet"] = netDown + netUp },
            HasBattery: hasBattery,
            IsOnBattery: isOnBattery,
            BatteryPercent: batteryPercent,
            RunningProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            RawLastInputIdle: idle,
            KeyboardIdle: idle,
            MouseIdle: idle,
            ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false,
            CursorX: 100,
            CursorY: 100,
            LastCursorDeltaPx: 25,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: audio ?? [],
            MaxAudioPeakLevel: audio is { Count: > 0 } ? 0.35 : 0.0,
            IsFullscreenAppActive: false,
            FullscreenAppName: null,
            UserNotificationStateText: userNotificationState,
            HasActiveExternalBlockingRequests: externalRequests is { Count: > 0 },
            ActiveExternalRequestCallers: externalRequests?.Select(r => r.CallerName).ToList() ?? [],
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: disk,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: externalRequests ?? [],
            GameDetection: game,
            RemoteSession: new RemoteSessionSnapshot(
                false, null, null,
                HasOtherActiveUserSession: hasOtherActiveUser,
                OtherActiveUserSessionName: otherUser),
            IsSessionLocked: isLocked,
            ForegroundAppName: foregroundApp,
            TopCpuProcessName: topCpu,
            TopNetworkProcessName: topNet,
            TopNetworkKBps: topNet is null ? 0 : netDown + netUp,
            TopDiskProcessName: topDisk,
            TopDiskKBps: topDisk is null ? 0 : disk * 1024,
            NetworkUploadKBps: netUp,
            NetworkDownloadKBps: netDown,
            GpuVideoDecodePercent: gpuDecode,
            Gpu3DPercent: gpu3D,
            GpuComputePercent: gpuCompute,
            GpuVideoEncodePercent: gpuEncode,
            TopGpuProcessName: topGpu,
            MediaTransport: media,
            IsLidClosed: isLidClosed,
            ThermalCelsius: thermalCelsius,
            HasOtherActiveUserSession: hasOtherActiveUser,
            OtherActiveUserSessionName: otherUser,
            DisplayPowerState: displayState);
    }

    private static HeuristicBaselineState CreateWarmState(DateTimeOffset at)
    {
        var tracker = new HeuristicBaselineTracker(null, at);
        var notes = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            var t = at.AddMinutes(-40 + i);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, 3.0, 2.0, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyGpu, 2.5, 2.0, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkDown, 12.0, 2.0, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyNetworkUp, 4.0, 2.0, 1.0, false, t, notes);
            tracker.ObserveQuietSample(HeuristicBaselineTracker.KeyDiskIo, 0.8, 2.0, 1.0, false, t, notes);
        }
        return tracker.State;
    }

    [Fact]
    public void Scenario1_ActiveGamingFollowedByWalkAway_KeepsUnattendedWorkP50Clean()
    {
        var entries = new List<DecisionLogEntry>();
        var gameSnap = new GameDetectionSnapshot(true, true, GameDetectionLayer.LibraryPathOrLauncher, "cyberpunk2077", null, null, true);

        // 25 min active gaming
        for (var s = 0; s < 25 * 60; s += 30)
        {
            var at = T0.AddSeconds(s);
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(
                at, TimeSpan.FromSeconds(4), cpu: 72.0, gpu: 88.0, gpu3D: 85.0,
                foregroundApp: "cyberpunk2077", topCpu: "cyberpunk2077", topGpu: "cyberpunk2077", game: gameSnap)));
        }

        // Game exited -> 45 min quiet walk-away -> return
        var leave = T0.AddMinutes(25);
        for (var s = 0; s < 45 * 60; s += 10)
        {
            var at = leave.AddSeconds(s);
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(
                at, TimeSpan.FromSeconds(s), cpu: 2.5, gpu: 2.0, foregroundApp: "explorer")));
        }
        var back = leave.AddMinutes(45);
        for (var s = 10; s <= 180; s += 10)
        {
            var at = back.AddSeconds(s);
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(at, TimeSpan.FromSeconds(2))));
        }

        var report = DecisionReplay.Run(entries, BalancedConfig(), CreateWarmState(T0));
        output.WriteLine($"S1 Gaming->WalkAway: Sleeps={report.Sleeps}, Premature={report.PrematureSleeps}, AwakeWhileAway={report.AwakeWhileAwayMinutes:F1}m");

        Assert.Equal(1, report.Sleeps);
        Assert.Equal(0, report.PrematureSleeps);
        Assert.InRange(report.AwakeWhileAwayMinutes, 0.0, 25.0);
        // Active gaming (25m) must never feed unattended WorkP50 (at most <= 1.0m trailing EMA decay tail, well below 15m warmup)
        Assert.True(report.FinalBaselineState!.Signals[HeuristicBaselineTracker.KeyCpu].WorkSampleMinutes <= 1.0);
        Assert.True(report.FinalBaselineState!.Signals[HeuristicBaselineTracker.KeyGpu].WorkSampleMinutes <= 1.0);
    }

    [Fact]
    public void Scenario2_SingleSleepObjection_ConcurrentOsHostsWebViewAgentVivaldi_EnforcesExclusionParentRollupAndProportionalBlame()
    {
        var tree = new Dictionary<int, ProcessTreeNode>
        {
            [100] = new(100, 1, "explorer"),
            [200] = new(200, 100, "vivaldi"),
            [201] = new(201, 200, "msedgewebview2"),
            [300] = new(300, 100, "battle.net"),
            [301] = new(301, 300, "agent")
        };
        var webViewOwner = ParentProcessAttribution.ResolveOwnerProcessName(201, tree);
        var agentOwner = ParentProcessAttribution.ResolveOwnerProcessName(301, tree);
        Assert.Equal("vivaldi", webViewOwner);
        Assert.Equal("battle.net", agentOwner);

        var entries = new List<DecisionLogEntry>();
        // User leaves; during early absence, OS hosts (svchost, msmpeng) + parent-attributed vivaldi & battle.net work concurrently
        for (var s = 0; s < 180; s += 10)
        {
            var at = T0.AddSeconds(s);
            var idle = TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(s);
            var osCpu = s % 20 == 0 ? "svchost" : "msmpeng";
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(
                at, idle,
                cpu: 42.0, disk: 25.0, netDown: 450.0,
                topCpu: osCpu, topNet: webViewOwner, topDisk: agentOwner,
                externalRequests: [new ExternalRequestInfo("msmpeng", PowerRequestTypeFlags.System, false, CanonicalKey: "process:msmpeng")])));
        }

        // Everything goes quiet until sleep, then user returns 2 minutes after sleep (single sleep objection)
        var quietStart = T0.AddMinutes(3);
        for (var s = 0; s < 30 * 60; s += 10)
        {
            var at = quietStart.AddSeconds(s);
            var idle = TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(s);
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(at, idle, cpu: 2.0, disk: 0.5, netDown: 10.0)));
        }

        var cfg = BalancedConfig();
        var probe = DecisionReplay.Run(entries, cfg, CreateWarmState(T0));
        Assert.NotEmpty(probe.SleepTimesUtc);
        var sleptAt = probe.SleepTimesUtc[0];

        var withObjection = entries.Where(e => e.AtUtc < sleptAt.AddMinutes(2)).ToList();
        var wakeAt = sleptAt.AddMinutes(2);
        // Active input for > 2m so PrematureSleepCheck completes cleanly inside the replay
        for (var s = 5; s <= 180; s += 10)
        {
            var at = wakeAt.AddSeconds(s);
            withObjection.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(at, TimeSpan.FromSeconds(1))));
        }

        var report = DecisionReplay.Run(withObjection, cfg, CreateWarmState(T0));
        output.WriteLine($"S2 ConcurrentObjection: Sleeps={report.Sleeps}, Premature={report.PrematureSleeps}, AwakeWhileAway={report.AwakeWhileAwayMinutes:F1}m");

        Assert.Equal(1, report.Sleeps);
        Assert.InRange(report.PrematureSleeps, 0, 1);
        Assert.Equal(1, report.PrematureSleeps);
        Assert.InRange(report.AwakeWhileAwayMinutes, 0.0, 20.0);

        var finalTracker = new HeuristicBaselineTracker(report.FinalBaselineState, wakeAt);
        Assert.NotEqual(AppCareVerdict.Protected, finalTracker.GetAppCare("svchost"));
        Assert.NotEqual(AppCareVerdict.Protected, finalTracker.GetAppCare("msmpeng"));
        Assert.Equal(0.0, report.FinalBaselineState!.AppCare.GetValueOrDefault("svchost")?.Care ?? 0.0);
        Assert.Equal(0.0, report.FinalBaselineState!.AppCare.GetValueOrDefault("msmpeng")?.Care ?? 0.0);

        var vivaldiCare = report.FinalBaselineState.AppCare["vivaldi"].Care;
        var bnetCare = report.FinalBaselineState.AppCare["battle.net"].Care;
        Assert.True(vivaldiCare > 0.0 && bnetCare > 0.0, "Both user apps should receive proportional blame.");
        Assert.True(vivaldiCare + bnetCare <= 1.0 + 1e-6, $"Single objection budget must stay <= 1.0 (was {vivaldiCare + bnetCare}).");
    }

    [Fact]
    public void Scenario3_FocusingWakeGuardBeforeLeaving_ZeroSelfObservationPollution()
    {
        var entries = new List<DecisionLogEntry>();
        var cfg = BalancedConfig();

        // User focuses WakeGuard right before leaving, sleeps, wakes after 3m, then focuses WakeGuard again and takes 40m break
        for (var s = 0; s < 30; s += 10)
        {
            var at = T0.AddSeconds(s);
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(at, TimeSpan.FromSeconds(2), foregroundApp: "WakeGuard")));
        }
        var leave1 = T0.AddSeconds(30);
        for (var s = 0; s < 25 * 60; s += 10)
        {
            var at = leave1.AddSeconds(s);
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(
                at, TimeSpan.FromSeconds(s + 10), foregroundApp: "WakeGuard.App", topCpu: "WakeGuard")));
        }

        var probe = DecisionReplay.Run(entries, cfg, CreateWarmState(T0));
        var slept1 = probe.SleepTimesUtc[0];

        var full = entries.Where(e => e.AtUtc < slept1.AddMinutes(3)).ToList();
        var wake1 = slept1.AddMinutes(3);
        for (var s = 5; s <= 180; s += 10)
        {
            var at = wake1.AddSeconds(s);
            full.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(at, TimeSpan.FromSeconds(1), foregroundApp: "WakeGuard")));
        }
        var leave2 = wake1.AddMinutes(4);
        for (var s = 0; s < 40 * 60; s += 10)
        {
            var at = leave2.AddSeconds(s);
            full.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(at, TimeSpan.FromSeconds(s + 10), foregroundApp: "WakeGuard")));
        }
        var back2 = leave2.AddMinutes(40);
        for (var s = 10; s <= 180; s += 10)
        {
            var at = back2.AddSeconds(s);
            full.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(at, TimeSpan.FromSeconds(2), foregroundApp: "WakeGuard")));
        }

        var report = DecisionReplay.Run(full, cfg, CreateWarmState(T0));
        output.WriteLine($"S3 SelfExclusion: Sleeps={report.Sleeps}, Premature={report.PrematureSleeps}, AwakeWhileAway={report.AwakeWhileAwayMinutes:F1}m");

        Assert.InRange(report.PrematureSleeps, 0, 1);
        Assert.InRange(report.AwakeWhileAwayMinutes, 0.0, 25.0);
        Assert.False(report.FinalBaselineState!.AppHabits.ContainsKey("wakeguard"));
        Assert.False(report.FinalBaselineState!.AppHabits.ContainsKey("wakeguard.app"));
        Assert.False(report.FinalBaselineState!.AppCare.ContainsKey("wakeguard"));
        Assert.False(report.FinalBaselineState!.LearnedAppKinds.ContainsKey("wakeguard"));

        var tracker = new HeuristicBaselineTracker(report.FinalBaselineState, back2);
        Assert.DoesNotContain("wakeguard", tracker.FormatLearnedHabitsReport(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Scenario4_LowVarianceIdleCpuMicroNoise_DeadbandPreventsFalseNearHoldScores()
    {
        var warmState = CreateWarmState(T0);
        warmState.Signals[HeuristicBaselineTracker.KeyCpu] = new SignalBaselineRecord
        {
            SignalKey = HeuristicBaselineTracker.KeyCpu,
            MedianP50 = 4.7,
            UpperP85 = 5.1,
            MadSpread = 0.2,
            QuietSampleMinutes = 120.0,
            ReliabilityWeight = 1.0,
            LastUpdatedUtc = T0
        };

        var entries = new List<DecisionLogEntry>();
        for (var s = 0; s < 45 * 60; s += 10)
        {
            var at = T0.AddSeconds(s);
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(
                at, TimeSpan.FromSeconds(s + 15), cpu: 8.2, gpu: 2.0, disk: 0.4, netDown: 8.0, netUp: 2.0)));
        }

        var report = DecisionReplay.Run(entries, BalancedConfig(), warmState);
        output.WriteLine($"S4 CpuMicroNoise: Sleeps={report.Sleeps}, Premature={report.PrematureSleeps}, AwakeWhileAway={report.AwakeWhileAwayMinutes:F1}m, MaxScore={report.MaxCompositeWorkScore:F3}");

        Assert.Equal(1, report.Sleeps);
        Assert.Equal(0, report.PrematureSleeps);
        Assert.InRange(report.AwakeWhileAwayMinutes, 0.0, 20.0);
        Assert.True(report.MaxCompositeWorkScore < 0.45, $"Deadband must prevent false near-Hold scores (got {report.MaxCompositeWorkScore:F3}).");
    }

    [Fact]
    public void Scenario5_UnattendedGpuComputeVideoEncodeWithBriefPauses_HoldsAndSnapsOnCompletion()
    {
        var entries = new List<DecisionLogEntry>();
        var t = T0;

        // Walked away (idle >= 1m) while HandBrake runs GPU VideoEncode 74% for 10 min with two 30s pauses (< 50s burst bridge)
        void AddSpan(TimeSpan dur, double encodePct, double cpuPct = 4.0)
        {
            for (var s = 0; s < (int)dur.TotalSeconds; s += 10)
            {
                var at = t.AddSeconds(s);
                var idle = (at - T0) + TimeSpan.FromMinutes(2);
                entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(
                    at, idle,
                    cpu: cpuPct, gpu: encodePct, gpu3D: 2.0, gpuEncode: encodePct,
                    topGpu: encodePct > 0 ? "handbrake" : null, foregroundApp: "handbrake")));
            }
            t = t.Add(dur);
        }

        AddSpan(TimeSpan.FromMinutes(4), encodePct: 74.0);
        AddSpan(TimeSpan.FromSeconds(30), encodePct: 0.0); // Pause 1 bridged
        AddSpan(TimeSpan.FromMinutes(3), encodePct: 74.0);
        AddSpan(TimeSpan.FromSeconds(30), encodePct: 0.0); // Pause 2 bridged
        AddSpan(TimeSpan.FromMinutes(3), encodePct: 74.0);
        var jobFinishedAt = t;
        AddSpan(TimeSpan.FromMinutes(15), encodePct: 0.0, cpuPct: 2.0);

        var report = DecisionReplay.Run(entries, BalancedConfig(), CreateWarmState(T0));
        output.WriteLine($"S5 GpuEncodeSnap: Sleeps={report.Sleeps}, Premature={report.PrematureSleeps}, AwakeWhileAway={report.AwakeWhileAwayMinutes:F1}m");

        Assert.Equal(1, report.Sleeps);
        Assert.Equal(0, report.PrematureSleeps);
        Assert.InRange(report.AwakeWhileAwayMinutes, 0.0, 6.0);
        Assert.True(report.SleepTimesUtc[0] >= jobFinishedAt, "Must not sleep during job or 30s pauses.");
        Assert.True((report.SleepTimesUtc[0] - jobFinishedAt).TotalMinutes <= 5.5, "Must snap cleanly after job finishes.");
        Assert.Contains(report.DecisionReasons!, d => d.DecisionReason.StartsWith("Hold:", StringComparison.Ordinal) && d.DecisionReason.Contains("GPU Encode 74%", StringComparison.Ordinal));
        Assert.Contains(report.DecisionReasons!, d => d.DecisionReason.StartsWith("Post-job snap:", StringComparison.Ordinal));
    }

    [Fact]
    public void Scenario6_PausedGsmtcMediaTab_NoFalseMediaHold()
    {
        var entries = new List<DecisionLogEntry>();
        var pausedMedia = new MediaTransportSnapshot(
            HasSession: true,
            PlaybackStatus: MediaTransportPlaybackStatus.Paused,
            MediaType: MediaTransportType.Video,
            SourceAppId: "chrome.exe",
            Title: "Tutorial Video",
            TotalDuration: TimeSpan.FromMinutes(45),
            Position: TimeSpan.FromMinutes(10),
            TimelineLastUpdatedUtc: T0);

        for (var s = 0; s < 40 * 60; s += 10)
        {
            var at = T0.AddSeconds(s);
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(
                at, TimeSpan.FromSeconds(s + 20),
                foregroundApp: "chrome",
                media: pausedMedia with { TimelineLastUpdatedUtc = at })));
        }

        var report = DecisionReplay.Run(entries, BalancedConfig(), CreateWarmState(T0));
        output.WriteLine($"S6 PausedGsmtc: Sleeps={report.Sleeps}, Premature={report.PrematureSleeps}, AwakeWhileAway={report.AwakeWhileAwayMinutes:F1}m");

        Assert.Equal(1, report.Sleeps);
        Assert.Equal(0, report.PrematureSleeps);
        Assert.InRange(report.AwakeWhileAwayMinutes, 0.0, 20.0);
        Assert.DoesNotContain(report.DecisionReasons!, d => d.DecisionReason.Contains("WatchingVideo", StringComparison.Ordinal) && d.DecisionReason.StartsWith("Veto:", StringComparison.Ordinal));
    }

    [Fact]
    public void Scenario7_QuickWakeDisplayRecoveryWhileReading_AdaptsDisplayPatienceWithoutInflatingSleepWait()
    {
        var entries = new List<DecisionLogEntry>();
        var cfg = BalancedConfig();

        // User reading obsidian until WakeGuard triggers display-off, then hits keyboard 5s later (<= 15s)
        var t = T0;
        for (var s = 0; s < 10 * 60; s += 10)
        {
            var at = t.AddSeconds(s);
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(
                at, TimeSpan.FromSeconds(s + 5), foregroundApp: "obsidian")));
        }

        var probe = DecisionReplay.Run(entries, cfg, CreateWarmState(T0), isModernStandbyS0ix: false);
        var displayOffTrace = probe.DecisionReasons!.FirstOrDefault(d => d.Phase == HeuristicPhase.DisplayDimmed);
        Assert.NotNull(displayOffTrace);

        // Trim right after display-off tick, then quick-wake 5s later and keep reading for 2m
        var quickWakeEntries = entries.Where(e => e.AtUtc <= displayOffTrace.AtUtc).ToList();
        var wakeTick = displayOffTrace.AtUtc.AddSeconds(10);
        quickWakeEntries.Add(new DecisionLogEntry(wakeTick, DecisionLogEntry.Tick, Snap(
            wakeTick, TimeSpan.FromSeconds(5), foregroundApp: "obsidian", displayState: DisplayState.On)));
        for (var s = 20; s <= 120; s += 10)
        {
            var at = displayOffTrace.AtUtc.AddSeconds(s);
            quickWakeEntries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(
                at, TimeSpan.FromSeconds(2), foregroundApp: "obsidian", displayState: DisplayState.On)));
        }

        var report = DecisionReplay.Run(quickWakeEntries, cfg, CreateWarmState(T0), isModernStandbyS0ix: false);
        output.WriteLine($"S7 QuickWake: Sleeps={report.Sleeps}, Premature={report.PrematureSleeps}, AwakeWhileAway={report.AwakeWhileAwayMinutes:F1}m");

        Assert.Equal(0, report.Sleeps);
        Assert.Equal(0, report.PrematureSleeps);
        Assert.Equal(0.0, report.AwakeWhileAwayMinutes);
        var state = report.FinalBaselineState!;
        Assert.True(state.AppHabits["obsidian"].DisplayPatienceMinutes > 0.0, "App display patience must increase.");
        Assert.True(state.ActivityAwayHabits[nameof(ActivityFlags.Normal)].DisplayPatienceMinutes > 0.0, "Activity display patience must increase.");
        Assert.Equal(0.0, state.AppHabits["obsidian"].PatienceMinutes);
        Assert.DoesNotContain(state.LearnedAdjustments, a => a.Kind == LearnedAdjustmentKind.AppSleepPatience);
    }

    [Fact]
    public void Scenario8_OvernightRightCensoredAbsence_AndTrueLocalNIsolationAcrossEmptyWeekdayBuckets()
    {
        var warmState = CreateWarmState(T0);
        var saturdaySeedTracker = new HeuristicBaselineTracker(warmState, T0.AddDays(-4));
        var saturdayBase = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero); // Saturday
        for (var i = 0; i < 25; i++)
        {
            var start = saturdayBase.AddMinutes(i);
            saturdaySeedTracker.RecordAway(new RecordedAway(start, TimeSpan.FromMinutes(18), AwayContext.Normal), start.AddMinutes(18));
        }

        // Wednesday 20:00 UTC -> 26h (>= MaxRecordedMinutes 1440m) absence -> return Thursday 22:00 UTC + 3m active input
        var entries = new List<DecisionLogEntry>();
        for (var s = 0; s < 30; s += 10)
        {
            var at = T0.AddSeconds(s);
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(at, TimeSpan.FromSeconds(2), foregroundApp: "notepad")));
        }

        var leave = T0.AddSeconds(30);
        // Sample first 45 min after departure (sleeps ~15m in) and wake 26h later
        for (var s = 0; s < 45 * 60; s += 10)
        {
            var at = leave.AddSeconds(s);
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(at, TimeSpan.FromSeconds(s + 15), foregroundApp: "notepad")));
        }

        var wake = leave.AddHours(26);
        for (var s = 10; s <= 210; s += 10)
        {
            var at = wake.AddSeconds(s);
            entries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(at, TimeSpan.FromSeconds(2), foregroundApp: "notepad")));
        }

        var report = DecisionReplay.Run(entries, BalancedConfig(), warmState);
        output.WriteLine($"S8 CensoredOvernight: Sleeps={report.Sleeps}, Premature={report.PrematureSleeps}, AwakeWhileAway={report.AwakeWhileAwayMinutes:F1}m");

        Assert.Equal(1, report.Sleeps);
        Assert.Equal(0, report.PrematureSleeps);
        Assert.InRange(report.AwakeWhileAwayMinutes, 0.0, 20.0);

        var finalTracker = new HeuristicBaselineTracker(report.FinalBaselineState, wake.AddMinutes(4));
        var topBucketIdx = AwayBuckets.Count - 1;
        // At least one top-bucket right-censored observation was recorded in ActivityAwayHabits[Normal]
        Assert.True(report.FinalBaselineState!.ActivityAwayHabits[nameof(ActivityFlags.Normal)].AwayCounts[topBucketIdx] > 0.0,
            "Overnight >= 1440m break must be recorded as right-censored in the top bucket.");

        // Untouched Wednesday 10:00 bucket must NOT inherit Saturday's 25 breaks!
        var wedMorning = finalTracker.GetAwayDistribution(DayOfWeek.Wednesday, 10, AwayContext.Normal);
        Assert.Equal(0.0, wedMorning.LocalEpisodes);
        Assert.Equal(0.0, wedMorning.DayOfWeekLocalEpisodes);
    }

    [Fact]
    public void Scenario9_LidClosedRapidBatteryDrainOnS0ixLaptop_AndMultiUserActiveSessionVeto()
    {
        // 9A: S0ix laptop with lid closed on battery + CPU 65% holding awake, battery drops 80% -> 76% within 4 minutes -> emergency hibernate
        var hotBagEntries = new List<DecisionLogEntry>();
        for (var s = 0; s < 5 * 60; s += 10)
        {
            var at = T0.AddSeconds(s);
            var bat = 80 - (s / 60); // 80 -> 76 over 4m
            hotBagEntries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(
                at,
                idle: TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(s),
                cpu: 65.0,
                hasBattery: true,
                isOnBattery: true,
                batteryPercent: bat,
                isLocked: true,
                isLidClosed: true,
                thermalCelsius: 74.0)));
        }

        var hotBagReport = DecisionReplay.Run(
            hotBagEntries,
            BalancedConfig(PowerCompletionAction.Sleep),
            CreateWarmState(T0),
            isModernStandbyS0ix: true);
        output.WriteLine($"S9A S0ixHotBag: Sleeps={hotBagReport.Sleeps}, EmergencyHibernates={hotBagReport.EmergencyHibernates}, Premature={hotBagReport.PrematureSleeps}, AwakeWhileAway={hotBagReport.AwakeWhileAwayMinutes:F1}m");

        Assert.True(hotBagReport.EmergencyHibernates >= 1);
        Assert.True(hotBagReport.Sleeps >= 1);
        Assert.Equal(0, hotBagReport.PrematureSleeps);
        Assert.InRange(hotBagReport.AwakeWhileAwayMinutes, 0.0, 5.0);
        Assert.Contains(hotBagReport.DecisionReasons!, d => d.DecisionReason.StartsWith("Emergency: Hot-bag", StringComparison.Ordinal));

        // 9B: Multi-user active Windows session must veto sleep indefinitely
        var multiUserEntries = new List<DecisionLogEntry>();
        for (var s = 0; s < 45 * 60; s += 10)
        {
            var at = T0.AddSeconds(s);
            multiUserEntries.Add(new DecisionLogEntry(at, DecisionLogEntry.Tick, Snap(
                at,
                idle: TimeSpan.FromSeconds(s + 30),
                hasOtherActiveUser: true,
                otherUser: "Bob")));
        }

        var multiUserReport = DecisionReplay.Run(multiUserEntries, BalancedConfig(), CreateWarmState(T0));
        output.WriteLine($"S9B MultiUserVeto: Sleeps={multiUserReport.Sleeps}, Premature={multiUserReport.PrematureSleeps}, AwakeWhileAway={multiUserReport.AwakeWhileAwayMinutes:F1}m");

        Assert.Equal(0, multiUserReport.Sleeps);
        Assert.Equal(0, multiUserReport.PrematureSleeps);
        Assert.Equal(0.0, multiUserReport.AwakeWhileAwayMinutes);
        Assert.Contains(multiUserReport.DecisionReasons!, d => d.DecisionReason == "Veto: Other user session (Bob)");
    }

    [Fact]
    public void StructuredDecisionReason_CoversKeyFormats_AndRoundTripsThroughDecisionLog()
    {
        var tracker = new HeuristicBaselineTracker(CreateWarmState(T0), T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);
        var cfg = BalancedConfig();

        // 1. Presentation mode veto
        var pres = eval.Evaluate(cfg, Snap(T0.AddSeconds(5), TimeSpan.FromMinutes(10), userNotificationState: "PresentationMode"), T0.AddSeconds(5));
        Assert.Equal("Veto: Presentation mode", pres.DecisionReason);

        // 2. Hold: Creating (GPU Compute 74%) — first latch Creating via active foreground Blender
        for (var s = 10; s <= 40; s += 10)
        {
            eval.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromSeconds(2), foregroundApp: "blender", cpu: 30, gpu: 40, gpuCompute: 40), T0.AddSeconds(s));
        }
        var holdEval = eval.Evaluate(
            cfg,
            Snap(T0.AddSeconds(140), TimeSpan.FromMinutes(2), foregroundApp: "blender", cpu: 15, gpu: 74, gpuCompute: 74, topGpu: "blender"),
            T0.AddSeconds(140));
        Assert.Equal("Hold: Creating (GPU Compute 74%)", holdEval.DecisionReason);

        // 3. DecisionLog JSONL round-trip preserves DecisionReason & reads legacy lines without it
        var dir = Path.Combine(Path.GetTempPath(), $"wg_phase6_declog_{Guid.NewGuid():N}");
        try
        {
            var log = new DecisionLog(dir);
            Assert.True(log.ObserveTick(Snap(T0.AddSeconds(140), TimeSpan.FromMinutes(2), gpuCompute: 74), holdEval, T0.AddSeconds(140)));
            var entries = DecisionLog.Read(dir).ToList();
            var entry = Assert.Single(entries);
            Assert.Equal("Hold: Creating (GPU Compute 74%)", entry.Decision!.DecisionReason);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }

        // 4. Display off countdown format with [local n=..., prior=...]
        var tracker2 = new HeuristicBaselineTracker(CreateWarmState(T0), T0);
        for (var i = 0; i < 5; i++)
        {
            var awayAt = T0.AddDays(-1).AddMinutes(i * 30);
            tracker2.RecordAway(
                new RecordedAway(awayAt, TimeSpan.FromMinutes(20), AwayContext.Media, Activities: ActivityFlags.WatchingVideo),
                awayAt.AddMinutes(20));
        }
        var eval2 = new HeuristicAutoSleepEvaluator(tracker2);
        eval2.Reset(T0);
        // Latch WatchingVideo while at PC, then step away (10s later so 30s hysteresis stays latched)
        for (var s = 10; s <= 40; s += 10)
        {
            eval2.Evaluate(cfg, Snap(T0.AddSeconds(s), TimeSpan.FromSeconds(2), foregroundApp: "vlc", audio: ["vlc"], gpuDecode: 18), T0.AddSeconds(s));
        }
        var dispEval = eval2.Evaluate(cfg, Snap(T0.AddSeconds(50), TimeSpan.FromMinutes(2), foregroundApp: "vlc", gpuDecode: 0), T0.AddSeconds(50));
        Assert.NotNull(dispEval.DecisionReason);
        Assert.StartsWith("Display off in ", dispEval.DecisionReason, StringComparison.Ordinal);
        Assert.Contains("WatchingVideo [local n=", dispEval.DecisionReason, StringComparison.Ordinal);
        Assert.Contains(", prior=7]", dispEval.DecisionReason, StringComparison.Ordinal);
    }

    [Fact]
    public void SevenDayOutcomes_AndLearningConfidence_PruneOldDays_StripFromExport_AndIsolateLocalN()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        tracker.RecordSleepTriggered(T0.AddDays(-10)); // Outside 7d window -> pruned
        tracker.RecordPrematureSleep(T0.AddDays(-10));
        tracker.RecordAwakeWhileAway(T0.AddDays(-10), 40.0);

        tracker.RecordSleepTriggered(T0.AddDays(-2));
        tracker.RecordSleepTriggered(T0);
        tracker.RecordPrematureSleep(T0);
        tracker.RecordAwakeWhileAway(T0, 12.5);

        var summary = tracker.GetSevenDayOutcomeSummary(T0);
        Assert.Equal(7, summary.Days);
        Assert.Equal(2, summary.Sleeps);
        Assert.Equal(1, summary.PrematureSleeps);
        Assert.Equal(12.5, summary.AwakeWhileAwayMinutes, precision: 2);

        // Portable JSON export strips transient RecentDailyOutcomes
        var exportedJson = UserLearnedProfileStore.ExportToJson(tracker.State, T0);
        var imported = UserLearnedProfileStore.ImportFromJson(exportedJson, T0);
        Assert.Empty(imported.Baseline.RecentDailyOutcomes);

        // LearningConfidenceInfo uses true local activity breaks (n0=8 for Gaming)
        for (var i = 0; i < 3; i++)
        {
            var awayAt = T0.AddMinutes(-30 + i);
            tracker.RecordAway(
                new RecordedAway(awayAt, TimeSpan.FromMinutes(15), AwayContext.GameOpen, Activities: ActivityFlags.Gaming),
                awayAt.AddMinutes(15));
        }
        var conf = tracker.GetLearningConfidence(ActivityFlags.Gaming, T0);
        Assert.True(conf.IsStillLearning);
        Assert.Equal(3, conf.LocalBreakCount);
        Assert.Equal(8, conf.TargetBreakCount);
        Assert.Equal("Still learning (3/8 local breaks)", conf.Label);
    }
}
