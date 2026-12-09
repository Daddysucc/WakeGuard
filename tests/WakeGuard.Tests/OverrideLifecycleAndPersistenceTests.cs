using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class OverrideLifecycleAndPersistenceTests : IDisposable
{
    private readonly TempDatabaseFixture _db = new();
    private readonly FakeProcessRunner _runner = new();
    private readonly CallerNormalizer _normalizer = new(new FakeDosDevicePathResolver());
    private readonly OverrideManagementService _service;

    public OverrideLifecycleAndPersistenceTests()
    {
        _service = new OverrideManagementService(
            _db.Store,
            _runner,
            new PowerOverridesParser(),
            _normalizer);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Block_Unblock_Allow_Transitions_Keep_History_And_Verify_ReadBack()
    {
        var now = new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);
        var entity = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "Antigravity.exe",
            CanonicalKey = "PROCESS:antigravity.exe",
            Status = EntityStatus.Unblocked,
            DateAddedUtc = now,
            FirstSeenUtc = now,
            LastSeenUtc = now,
            TotalViolationCount = 3
        });

        var blocked = await _service.BlockAsync(
            entity.Id,
            PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System,
            ChangeInitiator.User,
            now);

        Assert.True(blocked.Succeeded);
        Assert.Equal(EntityStatus.Blocked, blocked.Entity!.Status);
        Assert.Equal(PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System, blocked.Entity.LastObservedOverrideTypes);

        // Unblock MUST remove override in Windows AND retain entity + history
        var unblocked = await _service.UnblockAsync(entity.Id, ChangeInitiator.User, now.AddMinutes(1));
        Assert.True(unblocked.Succeeded);
        Assert.Equal(EntityStatus.Unblocked, unblocked.Entity!.Status);
        Assert.Equal(PowerRequestTypeFlags.None, unblocked.Entity.LastObservedOverrideTypes);
        Assert.Equal(3, unblocked.Entity.TotalViolationCount);

        // Allow sets Allowed without deleting entity
        var allowed = await _service.AllowAsync(entity.Id, ChangeInitiator.User, now.AddMinutes(2));
        Assert.True(allowed.Succeeded);
        Assert.Equal(EntityStatus.Allowed, allowed.Entity!.Status);

        var log = _db.Store.GetChangeLogForEntity(entity.Id);
        Assert.Equal(3, log.Count);
        Assert.Equal(ChangeActionType.EntityStatusChanged, log[0].ActionType);
        Assert.Equal(ChangeActionType.OverrideRemoved, log[1].ActionType);
        Assert.Equal(ChangeActionType.OverrideAdded, log[2].ActionType);
    }

    [Fact]
    public async Task BlockAsync_Fails_When_ReadBack_Verification_Fails_And_Rejects_NonOverridable()
    {
        var now = new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);
        var entity = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "foo.exe",
            CanonicalKey = "PROCESS:foo.exe",
            Status = EntityStatus.Unblocked,
            DateAddedUtc = now,
            FirstSeenUtc = now,
            LastSeenUtc = now
        });

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _service.BlockAsync(entity.Id, PowerRequestTypeFlags.PerfBoost, ChangeInitiator.User, now));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _service.BlockAsync(entity.Id, PowerRequestTypeFlags.ActiveLockScreen, ChangeInitiator.User, now));

        _runner.SimulateReadBackDrop = true;
        var res = await _service.BlockAsync(entity.Id, PowerRequestTypeFlags.System, ChangeInitiator.User, now);
        Assert.False(res.Succeeded);
        Assert.Contains("Read-back verification failed", res.ErrorMessage);
    }

    [Fact]
    public async Task DeleteEntity_Rejects_While_Override_Active_And_Preserves_AuditLog_After_Unblock()
    {
        var now = new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);
        var entity = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "lghub_agent.exe",
            CanonicalKey = "PROCESS:lghub_agent.exe",
            Status = EntityStatus.Unblocked,
            DateAddedUtc = now,
            FirstSeenUtc = now,
            LastSeenUtc = now
        });

        await _service.BlockAsync(
            entity.Id,
            PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode | PowerRequestTypeFlags.Execution,
            ChangeInitiator.User,
            now);

        var rejected = await _service.DeleteEntityAsync(entity.Id, ChangeInitiator.User, now.AddMinutes(1));
        Assert.False(rejected.Deleted);
        Assert.NotNull(_db.Store.GetEntityById(entity.Id));

        await _service.UnblockAsync(entity.Id, ChangeInitiator.User, now.AddMinutes(2));
        var deleted = await _service.DeleteEntityAsync(entity.Id, ChangeInitiator.User, now.AddMinutes(3));
        Assert.True(deleted.Deleted);
        Assert.Null(_db.Store.GetEntityById(entity.Id));

        // Append-only change_log rows remain even after entity deletion (entity_id set null)
        var allLogs = _db.Store.GetChangeLog();
        Assert.Equal(3, allLogs.Count);
        Assert.Equal(ChangeActionType.EntityDeleted, allLogs[0].ActionType);
    }

    [Fact]
    public async Task DriverHardwareIdDrift_Detected_And_Updated_With_StaleId_Removal()
    {
        var now = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        const string oldRaw = @"NVIDIA High Definition Audio (HDAUDIO\FUNC_01&VEN_10DE\OLD_1)";
        const string newRaw = @"NVIDIA High Definition Audio (HDAUDIO\FUNC_01&VEN_10DE\NEW_2)";

        var entity = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Driver,
            CanonicalName = "NVIDIA High Definition Audio",
            CanonicalKey = "DRIVER:nvidia high definition audio",
            Status = EntityStatus.Blocked,
            IsManaged = true,
            DesiredOverrideTypes = PowerRequestTypeFlags.System,
            LastObservedOverrideTypes = PowerRequestTypeFlags.System,
            DateAddedUtc = now,
            FirstSeenUtc = now,
            LastSeenUtc = now
        });
        _db.Store.UpsertEntityInstance(entity.Id, oldRaw, @"HDAUDIO\FUNC_01&VEN_10DE\OLD_1", null, true, now);
        _runner.SeedOverride(CallerType.Driver, oldRaw, PowerRequestTypeFlags.System);

        var crossRef = new RequestCrossReferencer(_normalizer);
        var liveOverrides = await _service.QueryLiveOverridesAsync();
        var evaluated = crossRef.Evaluate(
            [new ParsedPowerRequest(PowerRequestCategory.System, CallerType.Driver, newRaw, "Audio stream")],
            liveOverrides);

        var drift = _service.DetectDriverHardwareIdDrift(entity, evaluated, liveOverrides);
        Assert.NotNull(drift);
        Assert.Single(drift!.NewBlockingRawNames, newRaw);
        Assert.Single(drift.StaleOverriddenRawNames, oldRaw);

        var updated = await _service.UpdateDriverBlockAsync(
            entity.Id,
            newRaw,
            removeStaleIds: true,
            ChangeInitiator.User,
            now.AddMinutes(1));

        Assert.True(updated.Succeeded);
        Assert.False(updated.Entity!.IsDrifted);

        var liveAfter = await _service.QueryLiveOverridesAsync();
        var onlyOverride = Assert.Single(liveAfter);
        Assert.Equal(newRaw, onlyOverride.RawCallerName);
    }

    [Fact]
    public void StateExport_And_Idempotent_Import_RoundTrip()
    {
        var now = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero);
        var e = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "Antigravity.exe",
            CanonicalKey = "PROCESS:antigravity.exe",
            Status = EntityStatus.Blocked,
            IsManaged = true,
            DesiredOverrideTypes = PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System,
            UserNote = "Tray blocker",
            DateAddedUtc = now,
            FirstSeenUtc = now,
            LastSeenUtc = now
        });
        _db.Store.UpsertEntityInstance(e.Id, "Antigravity.exe", null, @"C:\Antigravity.exe", true, now);
        _db.Store.SetAppSetting("grace_seconds", "60", now);

        var exporter = new StateExportService(_db.Store);
        var json = exporter.ExportToJson(now);

        using var targetDb = new TempDatabaseFixture();
        var importer = new StateExportService(targetDb.Store);
        var first = importer.ImportFromJson(json, now);
        var second = importer.ImportFromJson(json, now);

        Assert.Equal(1, first.EntitiesImported);
        Assert.Equal(1, second.EntitiesImported);
        var importedEntity = Assert.Single(targetDb.Store.GetEntitiesOrdered());
        Assert.Equal("Tray blocker", importedEntity.UserNote);
        Assert.Equal("60", targetDb.Store.GetAppSetting("grace_seconds"));
    }

    [Fact]
    public void AdoptExternalAsManaged_Promotes_External_To_Blocked_Without_Running_Commands()
    {
        var now = new DateTimeOffset(2026, 12, 7, 19, 0, 0, TimeSpan.Zero);
        var entity = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "ext_app.exe",
            CanonicalKey = "PROCESS:ext_app.exe",
            Status = EntityStatus.External,
            IsManaged = false,
            LastObservedOverrideTypes = PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System,
            DateAddedUtc = now,
            FirstSeenUtc = now,
            LastSeenUtc = now
        });

        var res = _service.AdoptExternalAsManaged(entity.Id, ChangeInitiator.User, now.AddMinutes(1));

        Assert.True(res.Succeeded);
        Assert.Equal(EntityStatus.Blocked, res.Entity!.Status);
        Assert.True(res.Entity.IsManaged);
        Assert.False(res.Entity.IsDrifted);
        Assert.Equal(PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System, res.Entity.DesiredOverrideTypes);
        Assert.Empty(_runner.ExecutedCommands);

        var log = Assert.Single(_db.Store.GetChangeLogForEntity(entity.Id));
        Assert.Equal(ChangeActionType.EntityStatusChanged, log.ActionType);
    }
}
