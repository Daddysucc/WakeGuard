using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class TimestampOrderingTests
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
            bool pollRemoteSession = false) => CreateSnapshot(T0);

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

    private sealed class NoopMitigationController : ISystemMitigationController
    {
        public Task<PowerCommandResult> ApplyTemporaryRequestOverrideAsync(CallerType callerType, string rawCallerName, PowerRequestTypeFlags flags, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "ok"));
        public Task<PowerCommandResult> RemoveTemporaryRequestOverrideAsync(CallerType callerType, string rawCallerName, PowerRequestTypeFlags previousFlags, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "ok"));
        public Task<PowerCommandResult> ApplyTemporaryDisableDeviceWakeAsync(string deviceName, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "ok", AppliedTarget: deviceName));
        public Task<PowerCommandResult> RestoreDeviceWakeAsync(string deviceName, CancellationToken ct = default) =>
            Task.FromResult(new PowerCommandResult(true, "ok"));
    }

    private static SystemTelemetrySnapshot CreateSnapshot(DateTimeOffset atUtc) =>
        new(
            SampledUtc: atUtc,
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

    private static (string Dir, WakeGuardStore Store, SleepControlConfigStore Config) CreateEnv()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg-ts-order-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var db = new WakeGuardDatabase(Path.Combine(dir, "wg.db"), disablePooling: true);
        db.Initialize();
        var store = new WakeGuardStore(db);
        var config = new SleepControlConfigStore(store, new UserLearnedProfileStore(Path.Combine(dir, "learned-profile.json")));
        return (dir, store, config);
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    [Fact]
    public void NoteLearningChange_And_LearnedAdjustments_SortNewestFirst_AndTrimOldestByTimestamp()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);

        // Insert out of chronological order
        tracker.NoteLearningChange("Habit", "Mid", "reason", T0.AddMinutes(20));
        tracker.NoteLearningChange("Habit", "Newest", "reason", T0.AddMinutes(30));
        tracker.NoteLearningChange("Habit", "Oldest", "reason", T0.AddMinutes(10));
        tracker.NoteLearningChange("Habit", "TieA", "reason", T0.AddMinutes(30));

        var changes = tracker.GetRecentLearningChanges();
        Assert.Equal(["TieA", "Newest", "Mid", "Oldest"], changes.Select(c => c.Title).ToArray());

        // Fill past MaxLearningChangeEvents with an older late-arriving event; it must be evicted instead of newer entries
        var capTracker = new HeuristicBaselineTracker(null, T0);
        for (var i = 1; i <= HeuristicBaselineTracker.MaxLearningChangeEvents; i++)
        {
            capTracker.NoteLearningChange("Habit", $"Event-{i:00}", "reason", T0.AddMinutes(i * 10));
        }
        capTracker.NoteLearningChange("Habit", "Ancient", "reason", T0.AddMinutes(-500));

        var cappedChanges = capTracker.GetRecentLearningChanges();
        Assert.Equal(HeuristicBaselineTracker.MaxLearningChangeEvents, cappedChanges.Count);
        Assert.DoesNotContain(cappedChanges, c => c.Title == "Ancient");
        Assert.Equal($"Event-{HeuristicBaselineTracker.MaxLearningChangeEvents:00}", cappedChanges[0].Title);
        Assert.Equal("Event-01", cappedChanges[^1].Title);

        // LearnedAdjustments: out-of-order normalize + cap-trim evicts oldest AtUtc
        var state = new HeuristicBaselineState();
        for (var i = 1; i <= HeuristicBaselineTracker.MaxLearnedAdjustments; i++)
        {
            state.LearnedAdjustments.Add(new LearnedAdjustment
            {
                Id = $"adj-{i:00}",
                AtUtc = T0.AddMinutes(i * 10),
                Kind = LearnedAdjustmentKind.MediaPatience,
                Subject = "media",
                Description = $"Adj {i:00}"
            });
        }
        state.LearnedAdjustments.Add(new LearnedAdjustment
        {
            Id = "adj-ancient",
            AtUtc = T0.AddMinutes(-100),
            Kind = LearnedAdjustmentKind.MediaPatience,
            Subject = "media",
            Description = "Ancient"
        });
        state.EnsureRoutinesNormalized();

        var adjTracker = new HeuristicBaselineTracker(state, T0);
        var adjs = adjTracker.GetLearnedAdjustments();
        Assert.Equal(HeuristicBaselineTracker.MaxLearnedAdjustments, adjs.Count);
        Assert.DoesNotContain(adjs, a => a.Id == "adj-ancient");
        Assert.Equal($"adj-{HeuristicBaselineTracker.MaxLearnedAdjustments:00}", adjs[0].Id);
        Assert.Equal("adj-01", adjs[^1].Id);
    }

    [Fact]
    public void RecordSleepLambdaOutcome_UsesSleepStartForDaypart_AndStampsEventWithRecordedAtUtc()
    {
        // Construct a sleepStartUtc in a different local hour/daypart than recordedAtUtc
        var sleepStartUtc = T0;
        var recordedAtUtc = T0.AddHours(6);
        var expectedDaypart = HeuristicBaselineTracker.GetDaypartIndex(sleepStartUtc);
        var expectedLabel = expectedDaypart switch
        {
            0 => "overnight",
            1 => "morning",
            2 => "afternoon",
            _ => "evening"
        };

        var tracker = new HeuristicBaselineTracker(null, T0);
        tracker.RecordSleepLambdaOutcome(sleepStartUtc, prematureOrCancelled: true, regretWeight: 1.0, recordedAtUtc: recordedAtUtc);

        var ev = Assert.Single(tracker.GetRecentLearningChanges());
        Assert.Equal(recordedAtUtc, ev.AtUtc);
        Assert.Contains(expectedLabel, ev.Title, StringComparison.OrdinalIgnoreCase);
        Assert.True(tracker.State.AdaptiveLambdaOffsetByDaypart[expectedDaypart] < 0.0);
        Assert.Equal(0.0, tracker.State.AdaptiveLambdaOffsetByDaypart[HeuristicBaselineTracker.GetDaypartIndex(recordedAtUtc)]);
    }

    [Fact]
    public void RestoreLockedItem_And_GetLockedOrIgnoredItemsFromBaseline_StaySortedNewestFirst()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var state = tracker.State;

        var adjOld = new LearnedAdjustment
        {
            Id = "a-old",
            AtUtc = T0,
            Kind = LearnedAdjustmentKind.MediaPatience,
            Subject = "media",
            Description = "Old media adjustment"
        };
        var adjMid = new LearnedAdjustment
        {
            Id = "a-mid",
            AtUtc = T0.AddMinutes(15),
            Kind = LearnedAdjustmentKind.SignalTrust,
            Subject = HeuristicBaselineTracker.KeyCpu,
            Description = "Mid CPU trust adjustment",
            BeforeValue = 1.0
        };
        var adjNew = new LearnedAdjustment
        {
            Id = "a-new",
            AtUtc = T0.AddMinutes(30),
            Kind = LearnedAdjustmentKind.HibernateCaution,
            Subject = "hibernate",
            Description = "New hibernate adjustment"
        };
        state.Signals[HeuristicBaselineTracker.KeyCpu] = new SignalBaselineRecord
        {
            SignalKey = HeuristicBaselineTracker.KeyCpu,
            FeedbackMultiplier = 1.2,
            LastFeedbackUtc = T0.AddMinutes(15),
            LastUpdatedUtc = T0.AddMinutes(15)
        };
        foreach (var a in new[] { adjNew, adjOld, adjMid })
        {
            state.LearnedAdjustments.Add(a);
            state.RecentLearningChanges.Add(new LearningChangeEvent
            {
                Id = $"adj:{a.Id}",
                AtUtc = a.AtUtc,
                CategoryLabel = "Habit",
                Title = a.Description,
                PlainReason = a.Description + ".",
                ReversibleAdjustmentId = a.Id
            });
        }
        state.EnsureRoutinesNormalized();

        Assert.Equal(["a-new", "a-mid", "a-old"], tracker.GetRecentLearningChanges().Select(e => e.ReversibleAdjustmentId ?? string.Empty).ToArray());

        // Undo mid, add an out-of-order older event, then restore mid: both lists remain strictly newest-first
        Assert.NotEmpty(tracker.UndoLearnedAdjustment("a-mid", T0.AddMinutes(40)));
        tracker.NoteLearningChange("Habit", "Backdated", "reason", T0.AddMinutes(5));

        var lockedKey = HeuristicBaselineTracker.BuildLockedWaitKey(LearnedAdjustmentKind.SignalTrust, HeuristicBaselineTracker.KeyCpu);
        var (restored, _, _, fromSnap) = tracker.RestoreLockedItemInBaselineDetailed(lockedKey, T0.AddMinutes(45));
        Assert.True(restored);
        Assert.True(fromSnap);

        var recent = tracker.GetRecentLearningChanges();
        Assert.Equal(
            [T0.AddMinutes(30), T0.AddMinutes(15), T0.AddMinutes(5), T0],
            recent.Select(e => e.AtUtc).ToArray());

        // Baseline locked list sorted descending by LockedAtUtc (default timestamps fall to MinValue at bottom)
        var lockedTracker = new HeuristicBaselineTracker(null, T0);
        lockedTracker.State.LearnedAppKinds["app-old"] = new LearnedAppKindRecord
        {
            SuppressedKinds = ActivityFlags.Creating,
            LastSeenUtc = default
        };
        lockedTracker.State.UndoneAdjustments.Add(new UndoneAdjustmentRecord
        {
            Key = "wait:old",
            Kind = LearnedAdjustmentKind.MediaPatience,
            Subject = "media",
            PlainSummary = "Old undo",
            UndoneAtUtc = T0.AddMinutes(10)
        });
        lockedTracker.State.UndoneAdjustments.Add(new UndoneAdjustmentRecord
        {
            Key = "wait:new",
            Kind = LearnedAdjustmentKind.HibernateCaution,
            Subject = "hibernate",
            PlainSummary = "New undo",
            UndoneAtUtc = T0.AddMinutes(50)
        });

        var lockedItems = lockedTracker.GetLockedOrIgnoredItemsFromBaseline();
        Assert.Equal(["wait:new", "wait:old", HeuristicBaselineTracker.BuildLockedAppActivityKey("app-old", ActivityFlags.Creating)], lockedItems.Select(i => i.Key).ToArray());
        Assert.Equal(DateTimeOffset.MinValue, lockedItems[^1].LockedAtUtc);
    }

    [Fact]
    public async Task AlwaysAllowedAddedUtc_PersistsAcrossReload_LegacyStaysMinValue_AndClearsOnRemoveOrReset()
    {
        var (dir, store, config) = CreateEnv();
        try
        {
            // Seed a legacy AlwaysAllowed key with no AlwaysAllowedAddedUtc entry and an active mitigation to pin
            var legacyState = new HeuristicMitigationStoreState();
            legacyState.AlwaysAllowedKeys.Add("PROCESS:legacy.exe");
            legacyState.ActiveMitigations.Add(new TemporaryMitigationRecord
            {
                MitigationId = "mit-pin",
                Kind = MitigationKind.SoftStuckRequest,
                State = MitigationState.Active,
                TargetName = "pinned.exe",
                CanonicalKey = "PROCESS:pinned.exe",
                RawTargetName = "pinned.exe",
                CreatedUtc = T0,
                ExpiresUtc = T0.AddHours(6)
            });
            config.SaveHeuristicMitigations(legacyState, T0);

            var reloadedLegacy = config.LoadHeuristicMitigations();
            Assert.Contains("PROCESS:legacy.exe", reloadedLegacy.AlwaysAllowedKeys);
            Assert.DoesNotContain("PROCESS:legacy.exe", reloadedLegacy.AlwaysAllowedAddedUtc.Keys);

            using var coord = new SleepControlCoordinator(
                config, store, new StubTelemetry(), new StubPower(), () => [], () => null,
                mitigationController: new NoopMitigationController(),
                initialNowUtc: T0);

            // Legacy entry reports MinValue (not UtcNow)
            var legacyKey = HeuristicBaselineTracker.BuildAlwaysAllowKey("PROCESS:legacy.exe");
            var pinnedKey = HeuristicBaselineTracker.BuildAlwaysAllowKey("PROCESS:pinned.exe");
            var legacyItem = Assert.Single(coord.GetLockedOrIgnoredItems(), i => i.Key == legacyKey);
            Assert.Equal(DateTimeOffset.MinValue, legacyItem.LockedAtUtc);

            // Pin the active mitigation target at T0+10m and save an undone item at T0+5m
            var pinTime = T0.AddMinutes(10);
            Assert.True(await coord.AlwaysAllowHeuristicTargetAsync("mit-pin", pinTime));

            var baseline = config.LoadHeuristicBaseline() ?? new HeuristicBaselineTracker(null, T0).State;
            baseline.UndoneAdjustments.Add(new UndoneAdjustmentRecord
            {
                Key = "wait:mid",
                Kind = LearnedAdjustmentKind.MediaPatience,
                Subject = "media",
                PlainSummary = "Mid undo",
                UndoneAtUtc = T0.AddMinutes(5)
            });
            config.SaveHeuristicBaseline(baseline, T0.AddMinutes(12));
            await coord.ReloadFromStoreAsync(T0.AddMinutes(12));

            var items = coord.GetLockedOrIgnoredItems();
            Assert.Equal(
                [pinnedKey, "wait:mid", legacyKey],
                items.Select(i => i.Key).ToArray());
            Assert.Equal(pinTime, items[0].LockedAtUtc);
            Assert.Equal(DateTimeOffset.MinValue, items[2].LockedAtUtc);

            // Remove clears AlwaysAllowedAddedUtc too
            Assert.True(coord.RemoveAlwaysAllowedKey("PROCESS:pinned.exe", "pinned.exe", T0.AddMinutes(15)));
            Assert.DoesNotContain("PROCESS:pinned.exe", config.LoadHeuristicMitigations().AlwaysAllowedAddedUtc.Keys);

            // ResetLearning clears remaining AlwaysAllowed keys and timestamps
            await coord.ResetLearningAsync(T0.AddMinutes(20));
            var afterReset = config.LoadHeuristicMitigations();
            Assert.Empty(afterReset.AlwaysAllowedKeys);
            Assert.Empty(afterReset.AlwaysAllowedAddedUtc);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task ActiveTemporaryMitigations_OrderByCreatedUtcDescThenExpiresUtcDesc()
    {
        var (dir, store, config) = CreateEnv();
        try
        {
            var mitState = new HeuristicMitigationStoreState();
            mitState.ActiveMitigations.AddRange(
            [
                new TemporaryMitigationRecord
                {
                    MitigationId = "old",
                    Kind = MitigationKind.SoftStuckRequest,
                    State = MitigationState.Active,
                    TargetName = "old.exe",
                    CanonicalKey = "PROCESS:old.exe",
                    RawTargetName = "old.exe",
                    CreatedUtc = T0.AddMinutes(1),
                    ExpiresUtc = T0.AddHours(6)
                },
                new TemporaryMitigationRecord
                {
                    MitigationId = "tie-sooner",
                    Kind = MitigationKind.SoftStuckRequest,
                    State = MitigationState.Active,
                    TargetName = "sooner.exe",
                    CanonicalKey = "PROCESS:sooner.exe",
                    RawTargetName = "sooner.exe",
                    CreatedUtc = T0.AddMinutes(10),
                    ExpiresUtc = T0.AddHours(2)
                },
                new TemporaryMitigationRecord
                {
                    MitigationId = "tie-later",
                    Kind = MitigationKind.SoftStuckRequest,
                    State = MitigationState.Active,
                    TargetName = "later.exe",
                    CanonicalKey = "PROCESS:later.exe",
                    RawTargetName = "later.exe",
                    CreatedUtc = T0.AddMinutes(10),
                    ExpiresUtc = T0.AddHours(4)
                }
            ]);
            config.SaveHeuristicMitigations(mitState, T0.AddMinutes(15));

            using var coord = new SleepControlCoordinator(
                config, store, new StubTelemetry(), new StubPower(), () => [], () => null,
                mitigationController: new NoopMitigationController(),
                initialNowUtc: T0.AddMinutes(15));
            await coord.ReloadFromStoreAsync(T0.AddMinutes(15));

            Assert.Equal(
                ["tie-later", "tie-sooner", "old"],
                coord.GetActiveTemporaryMitigations().Select(m => m.MitigationId).ToArray());

            var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0), mitState);
            var res = eval.Evaluate(new HeuristicConfig(), CreateSnapshot(T0.AddMinutes(15)), T0.AddMinutes(15));
            Assert.Equal(
                ["tie-later", "tie-sooner", "old"],
                res.ActiveMitigations!.Select(m => m.MitigationId).ToArray());
        }
        finally
        {
            TryDelete(dir);
        }
    }
}
