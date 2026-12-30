using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class FinalAuditOsPowerTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private readonly TempDatabaseFixture _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task OverrideManagementService_Unblock_FailsClosed_WhenQueryOverridesFails()
    {
        var normalizer = new CallerNormalizer(new FakeDosDevicePathResolver());
        var entity = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "TestApp.exe",
            CanonicalKey = "PROCESS:testapp.exe",
            Status = EntityStatus.Blocked,
            IsManaged = true,
            DesiredOverrideTypes = PowerRequestTypeFlags.System,
            LastObservedOverrideTypes = PowerRequestTypeFlags.System,
            DateAddedUtc = FixedNow,
            FirstSeenUtc = FixedNow,
            LastSeenUtc = FixedNow
        });

        var queryCount = 0;
        var runner = new DelegateProcessRunner(cmd =>
        {
            if (cmd.Arguments.SequenceEqual(["/requestsoverride"]))
            {
                queryCount++;
                return queryCount == 1
                    ? new ProcessResult(0, "[PROCESS]\r\nTestApp.exe SYSTEM\r\n", string.Empty)
                    : new ProcessResult(1, string.Empty, "Access denied");
            }

            return new ProcessResult(0, string.Empty, string.Empty);
        });

        var svc = new OverrideManagementService(_db.Store, runner, new PowerOverridesParser(), normalizer);
        var res = await svc.UnblockAsync(entity.Id, ChangeInitiator.User, FixedNow);

        Assert.False(res.Succeeded);
        Assert.Equal(EntityStatus.Blocked, _db.Store.GetEntityById(entity.Id)!.Status);
    }

    [Fact]
    public async Task OverrideManagementService_Allow_FailsClosed_WhenLocalizedHeaderUnrecognized()
    {
        var normalizer = new CallerNormalizer(new FakeDosDevicePathResolver());
        var entity = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "TestApp.exe",
            CanonicalKey = "PROCESS:testapp.exe",
            Status = EntityStatus.Blocked,
            IsManaged = true,
            DesiredOverrideTypes = PowerRequestTypeFlags.System,
            LastObservedOverrideTypes = PowerRequestTypeFlags.System,
            DateAddedUtc = FixedNow,
            FirstSeenUtc = FixedNow,
            LastSeenUtc = FixedNow
        });

        var runner = new DelegateProcessRunner(_ =>
            new ProcessResult(0, "[UNMAPPED_TAG]\r\nTestApp.exe SYSTEM\r\n", string.Empty));

        var svc = new OverrideManagementService(_db.Store, runner, new PowerOverridesParser(), normalizer);
        var res = await svc.AllowAsync(entity.Id, ChangeInitiator.User, FixedNow);

        Assert.False(res.Succeeded);
        Assert.Equal(EntityStatus.Blocked, _db.Store.GetEntityById(entity.Id)!.Status);
    }

    [Fact]
    public async Task OverrideManagementService_Delete_FailsClosed_WhenQueryOverridesThrows()
    {
        var normalizer = new CallerNormalizer(new FakeDosDevicePathResolver());
        var entity = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "TestApp.exe",
            CanonicalKey = "PROCESS:testapp.exe",
            Status = EntityStatus.Blocked,
            IsManaged = true,
            DesiredOverrideTypes = PowerRequestTypeFlags.System,
            LastObservedOverrideTypes = PowerRequestTypeFlags.System,
            DateAddedUtc = FixedNow,
            FirstSeenUtc = FixedNow,
            LastSeenUtc = FixedNow
        });

        var runner = new DelegateProcessRunner(_ => throw new TimeoutException("powercfg hung"));
        var svc = new OverrideManagementService(_db.Store, runner, new PowerOverridesParser(), normalizer);
        var res = await svc.DeleteEntityAsync(entity.Id, ChangeInitiator.User, FixedNow);

        Assert.False(res.Deleted);
        Assert.NotNull(_db.Store.GetEntityById(entity.Id));
    }

    [Fact]
    public async Task OverrideManagementService_FallsBackToRegistryReader_WhenLocalizedHeaderUnrecognized()
    {
        var normalizer = new CallerNormalizer(new FakeDosDevicePathResolver());
        var entity = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "TestApp.exe",
            CanonicalKey = "PROCESS:testapp.exe",
            Status = EntityStatus.Blocked,
            IsManaged = true,
            DesiredOverrideTypes = PowerRequestTypeFlags.System,
            LastObservedOverrideTypes = PowerRequestTypeFlags.System,
            DateAddedUtc = FixedNow,
            FirstSeenUtc = FixedNow,
            LastSeenUtc = FixedNow
        });

        var runner = new DelegateProcessRunner(_ =>
            new ProcessResult(0, "[UNMAPPED_TAG]\r\nTestApp.exe SYSTEM\r\n", string.Empty));
        var regReader = new StubOverrideRegistryReader([
            new ParsedPowerOverride(CallerType.Process, "TestApp.exe", PowerRequestTypeFlags.System)
        ]);

        var svc = new OverrideManagementService(_db.Store, runner, new PowerOverridesParser(), normalizer, regReader);
        var res = await svc.DeleteEntityAsync(entity.Id, ChangeInitiator.User, FixedNow);

        Assert.False(res.Deleted);
        Assert.Contains("TestApp.exe", res.ErrorMessage);
        Assert.NotNull(_db.Store.GetEntityById(entity.Id));
    }

    [Fact]
    public async Task RevertAllService_MultiInstanceDriver_KeepsEntityBlockedAndRemainingInstance_OnPartialFailure()
    {
        const string inst1 = @"Realtek Audio (HDAUDIO\FUNC_01&VEN_10EC\INST_1)";
        const string inst2 = @"Realtek Audio (HDAUDIO\FUNC_01&VEN_10EC\INST_2)";

        var entity = _db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Driver,
            CanonicalName = "Realtek Audio",
            CanonicalKey = "DRIVER:realtek audio",
            Status = EntityStatus.Blocked,
            IsManaged = true,
            DesiredOverrideTypes = PowerRequestTypeFlags.System,
            LastObservedOverrideTypes = PowerRequestTypeFlags.System,
            DateAddedUtc = FixedNow,
            FirstSeenUtc = FixedNow,
            LastSeenUtc = FixedNow
        });
        _db.Store.UpsertEntityInstance(entity.Id, inst1, @"HDAUDIO\FUNC_01&VEN_10EC\INST_1", null, isOverrideActive: true, FixedNow);
        _db.Store.UpsertEntityInstance(entity.Id, inst2, @"HDAUDIO\FUNC_01&VEN_10EC\INST_2", null, isOverrideActive: true, FixedNow);

        _db.Store.AppendChangeLog(new ChangeLogEntry
        {
            TimestampUtc = FixedNow,
            ActionType = ChangeActionType.OverrideAdded,
            EntityId = entity.Id,
            TargetDescription = $"DRIVER: {inst1}",
            NewValue = "SYSTEM",
            Succeeded = true,
            Initiator = ChangeInitiator.User
        });

        var failInst2 = true;
        var runner = new DelegateProcessRunner(cmd =>
        {
            if (cmd.Arguments.Count >= 3 && cmd.Arguments[2] == inst2 && failInst2)
            {
                return new ProcessResult(1, string.Empty, "Access denied");
            }
            return new ProcessResult(0, string.Empty, string.Empty);
        });

        var revertSvc = new RevertAllService(_db.Store, runner);
        var first = await revertSvc.ExecuteRevertAllAsync(FixedNow.AddMinutes(1));

        Assert.Equal(2, first.TotalPlanned);
        Assert.Equal(1, first.SucceededCount);
        Assert.Equal(1, first.FailedCount);

        var afterFirst = _db.Store.GetEntityById(entity.Id, includeInstances: true)!;
        Assert.Equal(EntityStatus.Blocked, afterFirst.Status);
        Assert.False(afterFirst.Instances.Single(i => i.RawCallerName == inst1).IsOverrideActive);
        Assert.True(afterFirst.Instances.Single(i => i.RawCallerName == inst2).IsOverrideActive);

        // Retry only plans the failed second instance, then marks entity Unblocked once it succeeds.
        failInst2 = false;
        var retryPlan = revertSvc.PreviewRevertAll();
        var onlyStep = Assert.Single(retryPlan.Steps);
        Assert.Equal(inst2, onlyStep.Command.Arguments[2]);

        var second = await revertSvc.ExecuteRevertAllAsync(FixedNow.AddMinutes(2));
        Assert.Equal(1, second.SucceededCount);
        Assert.Equal(0, second.FailedCount);

        var afterSecond = _db.Store.GetEntityById(entity.Id, includeInstances: true)!;
        Assert.Equal(EntityStatus.Unblocked, afterSecond.Status);
        Assert.Equal(PowerRequestTypeFlags.None, afterSecond.LastObservedOverrideTypes);
    }

    [Fact]
    public async Task RevertAllService_ContinuesAfterThrowingStep_AndActivatesPowerScheme()
    {
        var planGuid = PowerBroadcastConstants.SchemeBalanced;
        var settingGuid = PowerBroadcastConstants.GuidAwayModePolicy;

        _db.Store.UpsertManagedSetting(new ManagedSetting
        {
            SettingKey = "power.awaymode.balanced.ac",
            Category = ManagedSettingCategory.PowerPlanSetting,
            ScopeId = $"{planGuid:D}|AC|{settingGuid:D}",
            DisplayName = "Away Mode AC",
            OriginalValue = "1",
            DesiredValue = "0",
            LastObservedValue = "0",
            IsManaged = true,
            UpdatedUtc = FixedNow
        });

        _db.Store.AppendChangeLog(new ChangeLogEntry
        {
            TimestampUtc = FixedNow,
            ActionType = ChangeActionType.PowerSettingChanged,
            SettingKey = "power.awaymode.balanced.ac",
            TargetDescription = "Away Mode AC",
            PreviousValue = "1",
            NewValue = "0",
            Succeeded = true,
            Initiator = ChangeInitiator.User
        });

        _db.Store.AppendChangeLog(new ChangeLogEntry
        {
            TimestampUtc = FixedNow.AddSeconds(1),
            ActionType = ChangeActionType.ScheduledTaskCreated,
            SettingKey = TaskSchedulerService.SettingKey,
            TargetDescription = "Start with Windows",
            PreviousValue = "disabled",
            NewValue = "enabled",
            Succeeded = true,
            Initiator = ChangeInitiator.User
        });

        var commands = new List<ProcessCommand>();
        var runner = new DelegateProcessRunner(cmd =>
        {
            commands.Add(cmd);
            if (cmd.FileName == "schtasks")
            {
                throw new TimeoutException("schtasks timed out");
            }
            return new ProcessResult(0, string.Empty, string.Empty);
        });

        var revertSvc = new RevertAllService(_db.Store, runner);
        var res = await revertSvc.ExecuteRevertAllAsync(FixedNow.AddMinutes(1));

        Assert.Equal(2, res.TotalPlanned);
        Assert.Equal(1, res.SucceededCount);
        Assert.Equal(1, res.FailedCount);
        Assert.Contains(commands, c => c.FileName == "powercfg" && c.Arguments.FirstOrDefault() == "/setacvalueindex");
        Assert.Contains(commands, c => c.FileName == "powercfg" && c.Arguments.SequenceEqual(["/setactive", "SCHEME_CURRENT"]));
    }

    [Theory]
    [InlineData("Windows führt die geplante Aufgabe \"NT TASK\\Vendor\\Sync\" aus.", "\\Vendor\\Sync")]
    [InlineData("Windows va exécuter la tâche planifiée « NT TASK\\Vendor\\Nightly Backup » qui a demandé la sortie de veille.", "\\Vendor\\Nightly Backup")]
    [InlineData("タスク 「NT TASK\\OEM\\Check」 によりスリープ解除", "\\OEM\\Check")]
    [InlineData("NT TASK\\Microsoft\\Windows\\UpdateOrchestrator\\Reboot_AC", "\\Microsoft\\Windows\\UpdateOrchestrator\\Reboot_AC")]
    [InlineData("Gerät - USB-Root-Hub (USB 3.0)", null)]
    public void WakeTimerSource_ExtractsNtTask_WithoutEnglishScheduledTaskPhrase(string text, string? expected)
    {
        Assert.Equal(expected, WakeTimerSource.TryExtractTaskPath(text));
    }

    [Fact]
    public void LastWakeParser_ParsesLocalizedDevice_WakeTimer_AndZeroCount()
    {
        const string germanDevice = """
            Aktivierungsverlaufsanzahl - 1
            Aktivierungsverlauf [0]
              Aktivierungsquellenanzahl - 1
              Aktivierungsquelle [0]
                Typ: Gerät
                Instanzpfad: USB\VID_046D&PID_C547\0000
                Anzeigename: Logitech LIGHTSPEED Receiver
                Beschreibung: USB-Eingabegerät
            """;
        var devInfo = LastWakeParser.ParsePowerCfgLastWake(germanDevice);
        Assert.Equal("Logitech LIGHTSPEED Receiver", devInfo.WakeSource);
        Assert.Contains("Gerät", devInfo.Details);

        const string unknownLocaleTimer = """
            Herægniscount - 1
            Herægnis [0]
              Quellcount - 1
              Quelle [0]
                Kategorie: Zaytgeber
                Eigner: [PROCESS] \Device\HarddiskVolume3\Windows\System32\svchost.exe
                Kommentar: Blubb 'NT TASK\Vendor\Nightly Sync' aktiviert.
            """;
        var timerInfo = LastWakeParser.ParsePowerCfgLastWake(unknownLocaleTimer);
        Assert.Equal("Zaytgeber", timerInfo.WakeSource);
        Assert.Equal(@"\Vendor\Nightly Sync", WakeTimerSource.TryExtractTaskPath(timerInfo.Details));

        const string germanZero = """
            Aktivierungsverlaufsanzahl - 0
            Aktivierungsquellenanzahl - 0
            """;
        var zeroInfo = LastWakeParser.ParsePowerCfgLastWake(germanZero);
        Assert.Equal("None recorded", zeroInfo.WakeSource);
    }

    private sealed class DelegateProcessRunner(Func<ProcessCommand, ProcessResult> handler) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(command));
    }

    private sealed class StubOverrideRegistryReader(IReadOnlyList<ParsedPowerOverride> overrides) : IOverrideRegistryReader
    {
        public IReadOnlyList<ParsedPowerOverride> ReadOverrides() => overrides;
    }
}
