using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class ReversibleRestoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class StubTelemetry : ISystemTelemetryProvider
    {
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
            bool pollRemoteSession = false) =>
            new(
                SampledUtc: T0,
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

        public IReadOnlyList<string> GetNetworkAdapterNames() => [];
        public IReadOnlyList<string> GetRunningProcessNames() => [];
    }

    private sealed class StubPower : ISystemPowerController
    {
        public string CurrentExecutionStateSummary => "ES_CONTINUOUS";
        public bool IsShutdownBlockActive => false;
        public string? ShutdownBlockReason => null;
        public PowerCommandResult ApplyKeepAwakeHold(bool blockSleep, bool blockDisplay, bool blockInteractiveShutdown, string reason) => new(true, "noop");
        public PowerCommandResult ClearKeepAwakeHold() => new(true, "noop");
        public PowerCommandResult TurnOffDisplays() => new(true, "noop");
        public PowerCommandResult ExecutePowerAction(PowerCompletionAction action) => new(true, "noop");
        public Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default) => Task.FromResult(new PowerCommandResult(true, "noop"));
        public bool IsHibernateAvailable() => true;
        public void Dispose() { }
    }

    private sealed class RecordingMitigationController(List<string> calls) : ISystemMitigationController
    {
        public Task<PowerCommandResult> ApplyTemporaryRequestOverrideAsync(CallerType callerType, string rawCallerName, PowerRequestTypeFlags flags, CancellationToken ct = default)
        {
            calls.Add($"apply-override:{rawCallerName}");
            return Task.FromResult(new PowerCommandResult(true, "ok"));
        }

        public Task<PowerCommandResult> RemoveTemporaryRequestOverrideAsync(CallerType callerType, string rawCallerName, PowerRequestTypeFlags previousFlags, CancellationToken ct = default)
        {
            calls.Add($"remove-override:{rawCallerName}");
            return Task.FromResult(new PowerCommandResult(true, "ok"));
        }

        public Task<PowerCommandResult> ApplyTemporaryDisableDeviceWakeAsync(string deviceName, CancellationToken ct = default)
        {
            calls.Add($"disable-device:{deviceName}");
            return Task.FromResult(new PowerCommandResult(true, "ok", AppliedTarget: deviceName));
        }

        public Task<PowerCommandResult> RestoreDeviceWakeAsync(string deviceName, CancellationToken ct = default)
        {
            calls.Add($"restore-device:{deviceName}");
            return Task.FromResult(new PowerCommandResult(true, "ok"));
        }
    }

    private static (string Dir, WakeGuardStore Store, SleepControlConfigStore Config, UserLearnedProfileStore ProfileStore) CreateEnv()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg-revrestore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var db = new WakeGuardDatabase(Path.Combine(dir, "wg.db"), disablePooling: true);
        db.Initialize();
        var store = new WakeGuardStore(db);
        var profileStore = new UserLearnedProfileStore(Path.Combine(dir, "learned-profile.json"));
        var config = new SleepControlConfigStore(store, profileStore);
        return (dir, store, config, profileStore);
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    private static void SeedThreeRecentEvents(HeuristicBaselineState state)
    {
        // Oldest: T0 (AppSleepPatience)
        state.AppHabits["code"] = new AppHabitRecord
        {
            PatienceMinutes = 15.0,
            PatienceUpdatedUtc = T0,
            LastUpdatedUtc = T0
        };
        var adjOld = new LearnedAdjustment
        {
            Id = "adj-old",
            AtUtc = T0,
            Kind = LearnedAdjustmentKind.AppSleepPatience,
            Subject = "code",
            Description = "Waited 15 min longer for code",
            BeforeValue = 0.0,
            BeforeUpdatedUtc = default
        };

        // Middle: T0+10m (SignalTrust Cpu)
        state.Signals[HeuristicBaselineTracker.KeyCpu] = new SignalBaselineRecord
        {
            SignalKey = HeuristicBaselineTracker.KeyCpu,
            FeedbackMultiplier = 1.30,
            LastFeedbackUtc = T0.AddMinutes(10),
            LastUpdatedUtc = T0.AddMinutes(10)
        };
        var adjMid = new LearnedAdjustment
        {
            Id = "adj-mid",
            AtUtc = T0.AddMinutes(10),
            Kind = LearnedAdjustmentKind.SignalTrust,
            Subject = HeuristicBaselineTracker.KeyCpu,
            Description = "Trusting CPU activity more (×1.30)",
            BeforeValue = 1.0,
            BeforeUpdatedUtc = default
        };

        // Newest: T0+20m (MediaPatience)
        state.MediaPatienceMinutes = 12.0;
        state.MediaPatienceUpdatedUtc = T0.AddMinutes(20);
        var adjNew = new LearnedAdjustment
        {
            Id = "adj-new",
            AtUtc = T0.AddMinutes(20),
            Kind = LearnedAdjustmentKind.MediaPatience,
            Subject = "media",
            Description = "Added 12 min media patience",
            BeforeValue = 0.0,
            BeforeUpdatedUtc = default
        };

        foreach (var a in new[] { adjOld, adjMid, adjNew })
        {
            state.LearnedAdjustments.Add(a);
            state.RecentLearningChanges.Add(MakeChangeEvent(a));
        }
    }

    private static LearningChangeEvent MakeChangeEvent(LearnedAdjustment a) => new()
    {
        Id = $"adj:{a.Id}",
        AtUtc = a.AtUtc,
        CategoryLabel = "Habit",
        Title = a.Description,
        PlainReason = a.Description + ".",
        ReversibleAdjustmentId = a.Id
    };

    [Fact]
    public async Task UndoThenImmediateRestore_RestoresLearnedValue_AndReinsertsRecentInChronologicalOrder()
    {
        var (dir, store, config, _) = CreateEnv();
        try
        {
            var mitigationCalls = new List<string>();
            using var coord = new SleepControlCoordinator(
                config, store, new StubTelemetry(), new StubPower(), () => [], () => null,
                mitigationController: new RecordingMitigationController(mitigationCalls),
                initialNowUtc: T0.AddMinutes(30));

            var baseline = new HeuristicBaselineTracker(null, T0).State;
            SeedThreeRecentEvents(baseline);
            config.SaveHeuristicBaseline(baseline, T0.AddMinutes(25));
            await coord.ReloadFromStoreAsync(T0.AddMinutes(25));

            // Undo middle entry (T0+10m SignalTrust Cpu)
            Assert.True(await coord.UndoLearnedAdjustmentAsync("adj-mid", T0.AddMinutes(30)));
            Assert.Equal(["adj-new", "adj-old"], coord.GetRecentLearningChanges().Select(e => e.ReversibleAdjustmentId ?? string.Empty).ToArray());
            Assert.Equal(1.0, config.LoadHeuristicBaseline()!.Signals[HeuristicBaselineTracker.KeyCpu].FeedbackMultiplier, 4);
            var lockedKey = HeuristicBaselineTracker.BuildLockedWaitKey(LearnedAdjustmentKind.SignalTrust, HeuristicBaselineTracker.KeyCpu);
            Assert.Contains(coord.GetLockedOrIgnoredItems(), i => i.Key == lockedKey);

            mitigationCalls.Clear();

            // Immediate Restore puts it back at index 1 (between adj-new and adj-old) and restores learned value
            Assert.True(await coord.RestoreLockedItemAsync(lockedKey, T0.AddMinutes(31)));
            Assert.Empty(mitigationCalls);
            Assert.Equal(["adj-new", "adj-mid", "adj-old"], coord.GetRecentLearningChanges().Select(e => e.ReversibleAdjustmentId ?? string.Empty).ToArray());
            Assert.DoesNotContain(coord.GetLockedOrIgnoredItems(), i => i.Key == lockedKey);
            var reloaded = config.LoadHeuristicBaseline();
            Assert.NotNull(reloaded);
            Assert.True(reloaded!.Signals[HeuristicBaselineTracker.KeyCpu].FeedbackMultiplier > 1.29);

            var restoreLog = Assert.Single(store.GetChangeLog(50), e => e.SettingKey == $"restored:{lockedKey}");
            Assert.Contains("previous learned state", restoreLog.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Recent", restoreLog.ErrorMessage, StringComparison.Ordinal);

            // Snapshot is consumed (no lingering UndoneAdjustments entry)
            Assert.Empty(reloaded.UndoneAdjustments);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void UndoThenDelayedRestore_AppliesForwardTimeDecayAcrossSignalPatienceAppActivityAndWakelock()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        SeedThreeRecentEvents(tracker.State);

        // AppActivity (Gaming)
        tracker.State.LearnedAppKinds["mygame"] = new LearnedAppKindRecord
        {
            GameMinutes = 120.0,
            GameDays = 5,
            LastGameDay = 20261201,
            LastSeenUtc = T0
        };
        var adjGame = new LearnedAdjustment
        {
            Id = "adj-game",
            AtUtc = T0.AddMinutes(5),
            Kind = LearnedAdjustmentKind.AppActivity,
            Subject = "mygame",
            AppActivityKind = ActivityFlags.Gaming,
            Description = "Recognized mygame as a game",
            BeforeAppKind = null
        };
        tracker.State.LearnedAdjustments.Add(adjGame);
        tracker.State.RecentLearningChanges.Add(MakeChangeEvent(adjGame));

        // WakelockAutoIgnore
        var postKey = HeuristicBaselineTracker.BuildWakelockPosteriorKey(CallerType.Process, "PROCESS:noisy.exe", WakelockRequestScope.SystemSleep);
        tracker.State.WakelockPosteriors[postKey] = new WakelockPosteriorRecord
        {
            CallerKey = "PROCESS:noisy.exe",
            CallerName = "noisy.exe",
            CallerClass = CallerType.Process,
            Scope = WakelockRequestScope.SystemSleep,
            Alpha = 1.5,
            Beta = 8.5,
            AutoIgnoreAdjustmentEmitted = true,
            LastUpdatedUtc = T0
        };
        var adjWl = new LearnedAdjustment
        {
            Id = "adj-wl",
            AtUtc = T0.AddMinutes(15),
            Kind = LearnedAdjustmentKind.WakelockAutoIgnore,
            Subject = postKey,
            WakelockCanonicalKey = "PROCESS:noisy.exe",
            Description = "Started ignoring silent lock from noisy"
        };
        tracker.State.LearnedAdjustments.Add(adjWl);
        tracker.State.RecentLearningChanges.Add(MakeChangeEvent(adjWl));

        // Undo all four at T0+30m
        var undoAt = T0.AddMinutes(30);
        Assert.NotEmpty(tracker.UndoLearnedAdjustment("adj-mid", undoAt));
        Assert.NotEmpty(tracker.UndoLearnedAdjustment("adj-old", undoAt));
        Assert.NotEmpty(tracker.UndoLearnedAdjustment("adj-game", undoAt));
        Assert.NotEmpty(tracker.UndoLearnedAdjustment("adj-wl", undoAt));

        // Restore 60 days later -> forward decay MUST apply
        var restoreAt = T0.AddDays(60);

        var (sigOk, _, _, sigSnap) = tracker.RestoreLockedItemInBaselineDetailed(
            HeuristicBaselineTracker.BuildLockedWaitKey(LearnedAdjustmentKind.SignalTrust, HeuristicBaselineTracker.KeyCpu),
            restoreAt);
        Assert.True(sigOk && sigSnap);
        var restoredCpu = tracker.GetFeedbackMultiplier(HeuristicBaselineTracker.KeyCpu, restoreAt);
        Assert.InRange(restoredCpu, 1.08, 1.13); // ~1.0 + 0.30 * e^(-60/60) ≈ 1.110

        var (patOk, _, _, patSnap) = tracker.RestoreLockedItemInBaselineDetailed(
            HeuristicBaselineTracker.BuildLockedWaitKey(LearnedAdjustmentKind.AppSleepPatience, "code"),
            restoreAt);
        Assert.True(patOk && patSnap);
        var restoredPatience = tracker.State.AppHabits["code"].PatienceMinutes;
        Assert.InRange(restoredPatience, 1.8, 2.3); // 15 * e^(-60/30) ≈ 2.03

        var (gameOk, gameSnap) = tracker.RestoreGameLearningDetailed("mygame", restoreAt);
        Assert.True(gameOk && gameSnap);
        var restoredGameMin = tracker.State.LearnedAppKinds["mygame"].GameMinutes;
        Assert.InRange(restoredGameMin, 28.0, 35.0); // 120 * e^(-60/45) ≈ 31.6
        Assert.Null(tracker.State.LearnedAppKinds["mygame"].RestoreSnapshots);

        var (wlOk, _, _, wlSnap) = tracker.RestoreLockedItemInBaselineDetailed($"wakelock:{postKey}", restoreAt);
        Assert.True(wlOk && wlSnap);
        var restoredWp = tracker.State.WakelockPosteriors[postKey];
        Assert.False(restoredWp.AutoIgnoreSuppressedByUndo);
        Assert.Null(restoredWp.RestoreSnapshot);
        Assert.True(restoredWp.Beta < 8.5 && restoredWp.Beta > WakelockPosteriorRecord.PriorBeta);
    }

    [Fact]
    public async Task Snapshot_RoundTripsAcrossRestart_AndConsumedSnapshotIsCleared()
    {
        var (dir, store, config, _) = CreateEnv();
        try
        {
            // Session 1: seed & undo, persist to learned-profile.json
            using (var coord1 = new SleepControlCoordinator(
                config, store, new StubTelemetry(), new StubPower(), () => [], () => null,
                initialNowUtc: T0.AddMinutes(30)))
            {
                var baseline = new HeuristicBaselineTracker(null, T0).State;
                SeedThreeRecentEvents(baseline);
                config.SaveHeuristicBaseline(baseline, T0.AddMinutes(25));
                await coord1.ReloadFromStoreAsync(T0.AddMinutes(25));
                Assert.True(await coord1.UndoLearnedAdjustmentAsync("adj-mid", T0.AddMinutes(30)));
            }

            // Session 2: fresh coordinator loads learned-profile.json from disk and restores
            using (var coord2 = new SleepControlCoordinator(
                config, store, new StubTelemetry(), new StubPower(), () => [], () => null,
                initialNowUtc: T0.AddMinutes(35)))
            {
                var lockedKey = HeuristicBaselineTracker.BuildLockedWaitKey(LearnedAdjustmentKind.SignalTrust, HeuristicBaselineTracker.KeyCpu);
                Assert.Contains(coord2.GetLockedOrIgnoredItems(), i => i.Key == lockedKey);
                Assert.True(await coord2.RestoreLockedItemAsync(lockedKey, T0.AddMinutes(35)));
                Assert.Equal(["adj-new", "adj-mid", "adj-old"], coord2.GetRecentLearningChanges().Select(e => e.ReversibleAdjustmentId ?? string.Empty).ToArray());
                Assert.True(config.LoadHeuristicBaseline()!.Signals[HeuristicBaselineTracker.KeyCpu].FeedbackMultiplier > 1.29);
            }

            // Re-loaded profile has no lingering lock or snapshot
            var afterReload = config.LoadHeuristicBaseline()!;
            Assert.Empty(afterReload.UndoneAdjustments);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task LegacyLockWithoutSnapshot_FallsBackGracefully_AndExecutesZeroOsCommands_AndResetClearsSnapshots()
    {
        var (dir, store, config, _) = CreateEnv();
        try
        {
            var mitigationCalls = new List<string>();
            using var coord = new SleepControlCoordinator(
                config, store, new StubTelemetry(), new StubPower(), () => [], () => null,
                mitigationController: new RecordingMitigationController(mitigationCalls),
                initialNowUtc: T0);

            var baseline = new HeuristicBaselineTracker(null, T0).State;
            var legacyKey = HeuristicBaselineTracker.BuildLockedWaitKey(LearnedAdjustmentKind.MediaPatience, "media");
            baseline.UndoneAdjustments.Add(new UndoneAdjustmentRecord
            {
                Key = legacyKey,
                Kind = LearnedAdjustmentKind.MediaPatience,
                Subject = "media",
                PlainSummary = "Media patience adjustment undone",
                UndoneAtUtc = T0,
                RestoreSnapshot = null
            });

            var postKey = HeuristicBaselineTracker.BuildWakelockPosteriorKey(CallerType.Driver, "DRIVER:legacy", WakelockRequestScope.SystemSleep);
            baseline.WakelockPosteriors[postKey] = new WakelockPosteriorRecord
            {
                CallerKey = "DRIVER:legacy",
                CallerName = "legacy",
                CallerClass = CallerType.Driver,
                Scope = WakelockRequestScope.SystemSleep,
                Beta = 4.0,
                AutoIgnoreSuppressedByUndo = true,
                RestoreSnapshot = null,
                LastUpdatedUtc = T0
            };

            config.SaveHeuristicBaseline(baseline, T0);
            await coord.ReloadFromStoreAsync(T0);

            // Legacy wait lock restores gracefully without fabricating a Recent entry
            Assert.True(await coord.RestoreLockedItemAsync(legacyKey, T0.AddMinutes(5)));
            Assert.Empty(coord.GetRecentLearningChanges());
            Assert.Empty(mitigationCalls);
            var legacyLog = Assert.Single(store.GetChangeLog(50), e => e.SettingKey == $"restored:{legacyKey}");
            Assert.Contains("fresh learning", legacyLog.ErrorMessage, StringComparison.OrdinalIgnoreCase);

            // Legacy wakelock lock restores gracefully with zero OS calls
            Assert.True(await coord.RestoreLockedItemAsync($"wakelock:{postKey}", T0.AddMinutes(6)));
            Assert.Empty(mitigationCalls);

            // Undo with snapshot followed by Reset Learning clears all snapshots cleanly
            var freshState = new HeuristicBaselineTracker(null, T0).State;
            SeedThreeRecentEvents(freshState);
            config.SaveHeuristicBaseline(freshState, T0.AddMinutes(25));
            await coord.ReloadFromStoreAsync(T0.AddMinutes(25));
            Assert.True(await coord.UndoLearnedAdjustmentAsync("adj-mid", T0.AddMinutes(30)));
            Assert.NotEmpty(coord.GetLockedOrIgnoredItems());

            await coord.ResetLearningAsync(T0.AddMinutes(31));
            Assert.Empty(coord.GetLockedOrIgnoredItems());
            Assert.Empty(coord.GetRecentLearningChanges());
            Assert.Empty(config.LoadHeuristicBaseline()!.UndoneAdjustments);
        }
        finally
        {
            TryDelete(dir);
        }
    }
}
