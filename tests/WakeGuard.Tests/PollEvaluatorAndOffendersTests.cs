using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class PollEvaluatorAndOffendersTests : IDisposable
{
    private readonly TempDatabaseFixture _db = new();
    private readonly CallerNormalizer _normalizer = new(new FakeDosDevicePathResolver());
    private readonly PollEvaluator _evaluator;

    public PollEvaluatorAndOffendersTests()
    {
        _evaluator = new PollEvaluator(
            _db.Store,
            new RequestCrossReferencer(_normalizer),
            _normalizer,
            new PollEvaluatorOptions { GraceBufferSeconds = 60, SnapshotIdleThresholdSeconds = 300, SnapshotRetentionDays = 14 });
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public void OffendersOnly_DoesNotPersist_TransientActiveRequests_Before_TimeoutPlusGrace()
    {
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        var now = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var idle = new IdleSnapshot(TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(120), false, now, null);

        var requests = new List<ParsedPowerRequest>
        {
            new(PowerRequestCategory.Display, CallerType.Process, @"\Device\HarddiskVolume3\Apps\vlc.exe", "Playing video"),
            new(PowerRequestCategory.System, CallerType.Process, @"\Device\HarddiskVolume3\Apps\spotify.exe", "Playing audio")
        };

        var result = _evaluator.EvaluateTick(plan, idle, DisplayState.On, requests, [], now);

        Assert.False(result.IsDisplayViolating);
        Assert.False(result.IsSleepViolating);
        Assert.False(result.WroteSnapshot); // idle < 5 min, no violation, no transition
        Assert.Empty(_db.Store.GetEntitiesOrdered());
        Assert.Empty(_db.Store.GetAllViolations());
        Assert.Empty(_db.Store.GetPollSnapshots());
    }

    [Fact]
    public void Respects_60s_GraceBuffer_And_ZeroNever_Timeouts()
    {
        var t0 = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        var reqs = new List<ParsedPowerRequest>
        {
            new(PowerRequestCategory.Display, CallerType.Process, @"\Device\HarddiskVolume3\Apps\blocker.exe", "Stuck")
        };

        // Exactly at timeout + 60s (660s) -> NOT violating (must be strictly > timeout + grace)
        var atBoundary = new IdleSnapshot(TimeSpan.FromSeconds(660), TimeSpan.FromSeconds(660), false, t0, null);
        var r1 = _evaluator.EvaluateTick(plan, atBoundary, DisplayState.On, reqs, [], t0);
        Assert.False(r1.IsDisplayViolating);
        Assert.Empty(_db.Store.GetEntitiesOrdered());

        // Switch to Bitsum Highest Performance where Display=0, Sleep=0 ("Never") at 4000s idle -> NOT violating
        var neverPlan = new ActivePowerPlanInfo(TestSeedFixtures.TestCustomSchemeGuid, "Custom High Performance", 0, 0);
        var highIdle = new IdleSnapshot(TimeSpan.FromSeconds(4000), TimeSpan.FromSeconds(4000), false, t0.AddMinutes(1), null);
        var r2 = _evaluator.EvaluateTick(neverPlan, highIdle, DisplayState.On, reqs, [], t0.AddMinutes(1));
        Assert.False(r2.IsDisplayViolating);
        Assert.False(r2.IsSleepViolating);
        Assert.Empty(_db.Store.GetEntitiesOrdered());
    }

    [Fact]
    public void PostWake_IdleClamp_Prevents_False_Violation_On_Wol_Wake()
    {
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        var now = new DateTimeOffset(2026, 12, 7, 10, 0, 20, TimeSpan.Zero);
        var resumedAt = now - TimeSpan.FromSeconds(20);
        var idleProvider = new FakeIdleTimeProvider { RawIdle = TimeSpan.FromHours(6) };
        var idle = idleProvider.GetIdleSnapshot(now, resumedAt);

        Assert.True(idle.WasClampedToWake);
        var reqs = new List<ParsedPowerRequest>
        {
            new(PowerRequestCategory.System, CallerType.Process, @"\Device\HarddiskVolume3\Apps\agent.exe", "Post-wake task")
        };

        var res = _evaluator.EvaluateTick(plan, idle, DisplayState.On, reqs, [], now, justResumed: true);
        Assert.False(res.IsDisplayViolating);
        Assert.False(res.IsSleepViolating);
        Assert.True(res.WroteSnapshot);
        Assert.Equal("Resume", res.SnapshotTriggerReason);
        Assert.Empty(_db.Store.GetEntitiesOrdered());
    }

    [Fact]
    public void Promotes_Offenders_Deduplicates_Episode_Count_And_Links_Relational_Culprits()
    {
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        var t0 = new DateTimeOffset(2026, 12, 7, 11, 0, 0, TimeSpan.Zero);
        var reqs = new List<ParsedPowerRequest>
        {
            new(PowerRequestCategory.Display, CallerType.Process, @"\Device\HarddiskVolume3\Apps\Antigravity.exe", "Electron")
        };

        // Tick 1: 665s idle -> DisplayBlocked episode opens
        var idle1 = new IdleSnapshot(TimeSpan.FromSeconds(665), TimeSpan.FromSeconds(665), false, t0, null);
        var r1 = _evaluator.EvaluateTick(plan, idle1, DisplayState.On, reqs, [], t0);
        Assert.True(r1.IsDisplayViolating);
        Assert.False(r1.IsSleepViolating);
        Assert.NotNull(r1.ActiveDisplayViolationId);

        // Tick 2 (same episode, 30s later): 695s idle -> same violation updated, total_violation_count stays 1
        var t1 = t0.AddSeconds(30);
        var idle2 = new IdleSnapshot(TimeSpan.FromSeconds(695), TimeSpan.FromSeconds(695), false, t1, null);
        var r2 = _evaluator.EvaluateTick(plan, idle2, DisplayState.On, reqs, [], t1);
        Assert.Equal(r1.ActiveDisplayViolationId, r2.ActiveDisplayViolationId);

        var entities = _db.Store.GetEntitiesOrdered();
        var entity = Assert.Single(entities);
        Assert.Equal("PROCESS:antigravity.exe", entity.CanonicalKey);
        Assert.Equal(@"C:\Apps\Antigravity.exe", entity.ResolvedPath);
        Assert.Equal(1, entity.TotalViolationCount);
        Assert.Equal(t1, entity.LastViolationUtc);

        // Relational query by entity_id (not JSON scan)
        var entityViolations = _db.Store.GetViolationsForEntity(entity.Id);
        var v = Assert.Single(entityViolations);
        Assert.Equal(ViolationType.DisplayBlocked, v.ViolationType);
        Assert.Equal(95, v.DurationOverTimeoutSec);
        Assert.Equal(695, v.MaxIdleSec);
        Assert.Null(v.EndedUtc);

        // Tick 3: user moves mouse -> closes violation
        var t2 = t1.AddSeconds(30);
        var idle3 = new IdleSnapshot(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), false, t2, null);
        _evaluator.EvaluateTick(plan, idle3, DisplayState.On, reqs, [], t2);

        var closed = Assert.Single(_db.Store.GetViolationsForEntity(entity.Id));
        Assert.Equal(t2, closed.EndedUtc);
        Assert.Equal(ViolationEndReason.UserActivity, closed.EndReason);
    }

    [Fact]
    public void Logs_FailedNoRequest_Violations_And_Prunes_Old_Snapshots()
    {
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        var tOld = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        var tNow = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

        // Old snapshot at >5 min idle (Display already Off, Sleep timeout 1800s -> no violation, trigger IdleOver5Min)
        var oldIdle = new IdleSnapshot(TimeSpan.FromSeconds(400), TimeSpan.FromSeconds(400), false, tOld, null);
        var oldEval = _evaluator.EvaluateTick(plan, oldIdle, DisplayState.Off, [], [], tOld);
        Assert.True(oldEval.WroteSnapshot);
        Assert.Equal("IdleOver5Min", oldEval.SnapshotTriggerReason);

        // Current sleep + display failure with ZERO active requests
        var violIdle = new IdleSnapshot(TimeSpan.FromSeconds(2000), TimeSpan.FromSeconds(2000), false, tNow, null);
        var violEval = _evaluator.EvaluateTick(plan, violIdle, DisplayState.On, [], [], tNow);
        Assert.True(violEval.IsDisplayViolating);
        Assert.True(violEval.IsSleepViolating);
        Assert.Empty(_db.Store.GetEntitiesOrdered()); // no request culprits

        var violations = _db.Store.GetAllViolations();
        Assert.Contains(violations, v => v.ViolationType == ViolationType.DisplayFailedNoRequest);
        Assert.Contains(violations, v => v.ViolationType == ViolationType.SleepFailedNoRequest);

        Assert.Equal(2, _db.Store.GetPollSnapshots().Count);
        var pruned = _evaluator.PruneOldSnapshots(tNow);
        Assert.Equal(1, pruned);
        Assert.Single(_db.Store.GetPollSnapshots());
    }

    [Fact]
    public void Verifies_WalMode_ForeignKeys_ExternalOverrideSync_And_DriftDetection()
    {
        using (var conn = _db.Database.OpenConnection())
        {
            using var walCmd = conn.CreateCommand();
            walCmd.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", Convert.ToString(walCmd.ExecuteScalar())?.ToLowerInvariant());

            using var fkCmd = conn.CreateCommand();
            fkCmd.CommandText = "PRAGMA foreign_keys;";
            Assert.Equal(1L, Convert.ToInt64(fkCmd.ExecuteScalar()));
        }

        var t0 = new DateTimeOffset(2026, 12, 7, 13, 0, 0, TimeSpan.Zero);
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        var idle = new IdleSnapshot(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), false, t0, null);

        // Seed a Blocked managed entity
        var managed = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "Antigravity.exe",
            CanonicalKey = "PROCESS:antigravity.exe",
            Status = EntityStatus.Blocked,
            IsManaged = true,
            DesiredOverrideTypes = PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System,
            LastObservedOverrideTypes = PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System,
            DateAddedUtc = t0,
            FirstSeenUtc = t0,
            LastSeenUtc = t0
        });

        // Live overrides omit Antigravity (drifted!) and include an unmanaged external service
        var liveOverrides = new List<ParsedPowerOverride>
        {
            new(CallerType.Service, "custom_svc", PowerRequestTypeFlags.System)
        };

        _evaluator.EvaluateTick(plan, idle, DisplayState.On, [], liveOverrides, t0);

        var refreshed = _db.Store.GetEntityById(managed.Id)!;
        Assert.True(refreshed.IsDrifted);
        Assert.Equal(PowerRequestTypeFlags.None, refreshed.LastObservedOverrideTypes);

        var external = _db.Store.GetEntityByCanonicalKey("SERVICE:custom_svc");
        Assert.NotNull(external);
        Assert.Equal(EntityStatus.External, external!.Status);
        Assert.False(external.IsManaged);

        var driftLog = _db.Store.GetChangeLogForEntity(managed.Id);
        Assert.Contains(driftLog, l => l.ActionType == ChangeActionType.DriftDetected);
    }
}
