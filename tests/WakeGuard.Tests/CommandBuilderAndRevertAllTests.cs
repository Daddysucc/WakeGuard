using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Seed;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class CommandBuilderAndRevertAllTests : IDisposable
{
    private readonly TempDatabaseFixture _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void CommandBuilder_Produces_Exact_Discrete_ArgumentList_Tokens()
    {
        const string driverRaw = @"NVIDIA High Definition Audio (HDAUDIO\FUNC_01&VEN_10DE&DEV_0001&SUBSYS_00000000&REV_1000\0&0000000&0&0001)";
        var setCmd = CommandBuilder.BuildSetOverride(
            CallerType.Driver,
            driverRaw,
            PowerRequestTypeFlags.Execution | PowerRequestTypeFlags.System);

        Assert.Equal("powercfg", setCmd.FileName);
        Assert.Equal(["/requestsoverride", "DRIVER", driverRaw, "SYSTEM", "EXECUTION"], setCmd.Arguments);

        var remCmd = CommandBuilder.BuildRemoveOverride(CallerType.Process, "Antigravity.exe");
        Assert.Equal(["/requestsoverride", "PROCESS", "Antigravity.exe"], remCmd.Arguments);

        Assert.Throws<ArgumentException>(() =>
            CommandBuilder.BuildSetOverride(CallerType.Process, "foo.exe", PowerRequestTypeFlags.PerfBoost));
        Assert.Throws<ArgumentException>(() =>
            CommandBuilder.BuildSetOverride(CallerType.Process, "foo.exe", PowerRequestTypeFlags.ActiveLockScreen));
        Assert.Throws<WolLockedException>(() =>
            CommandBuilder.BuildSetNicAdvancedProperty("Realtek Gaming 2.5GbE", "*WakeOnMagicPacket", "0"));
    }

    [Fact]
    public async Task RevertAll_Executes_In_Strict_Reverse_Order_And_Skips_Locked_Wol_Settings()
    {
        var now = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var normalizer = new CallerNormalizer(new FakeDosDevicePathResolver());
        var seedSvc = new SeedReconciliationService(_db.Store, normalizer);
        seedSvc.ApplyImport(seedSvc.Preview(TestSeedFixtures.CreatePersonalProfile(), []), now);

        var runner = new FakeProcessRunner();
        var overrideSvc = new OverrideManagementService(_db.Store, runner, new PowerOverridesParser(), normalizer);
        var settingSvc = new PowerSettingService(_db.Store, runner);

        // Step 1 (earliest): Change Allow Away Mode Balanced AC (1 -> 0) and verify powercfg /setactive SCHEME_CURRENT is emitted
        await settingSvc.ApplySettingAsync("power.awaymode.balanced.ac", "0", ChangeInitiator.User, now.AddSeconds(1));
        Assert.Equal(2, runner.ExecutedCommands.Count);
        Assert.Equal(["/setactive", "SCHEME_CURRENT"], runner.ExecutedCommands[1].Arguments);

        // Step 2: Block Antigravity.exe
        var entity = _db.Store.GetEntityByCanonicalKey("PROCESS:antigravity.exe")!;
        await overrideSvc.BlockAsync(entity.Id, PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System, ChangeInitiator.User, now.AddSeconds(2));

        // Step 3: Change Ethernet *WakeOnPattern (1 -> 0)
        await settingSvc.ApplySettingAsync("nic.ethernet_2_5gbe.wake_on_pattern", "0", ChangeInitiator.User, now.AddSeconds(3));

        // Step 4 (latest): Create Start with Windows scheduled task
        _db.Store.AppendChangeLog(new ChangeLogEntry
        {
            TimestampUtc = now.AddSeconds(3.5),
            ActionType = ChangeActionType.ScheduledTaskCreated,
            SettingKey = TaskSchedulerService.SettingKey,
            TargetDescription = "Start with Windows",
            PreviousValue = "not configured",
            NewValue = @"C:\Apps\WakeGuard.App.exe --tray",
            Succeeded = true,
            Initiator = ChangeInitiator.User
        });

        // Also inject a hypothetical succeeded log entry referencing a locked WoL key to verify planner skips it
        _db.Store.AppendChangeLog(new ChangeLogEntry
        {
            TimestampUtc = now.AddSeconds(4),
            ActionType = ChangeActionType.NicPropertyChanged,
            SettingKey = "nic.ethernet_2_5gbe.wake_on_magic_packet",
            TargetDescription = "Locked WoL",
            PreviousValue = "1",
            NewValue = "0",
            Succeeded = true,
            Initiator = ChangeInitiator.User
        });

        runner.ExecutedCommands.Clear();
        var revertSvc = new RevertAllService(_db.Store, runner);
        var plan = revertSvc.PreviewRevertAll();

        Assert.Single(plan.SkippedLockedKeys, "nic.ethernet_2_5gbe.wake_on_magic_packet");
        Assert.Equal(4, plan.Steps.Count);
        Assert.Equal("task:wakeguard", plan.Steps[0].TargetKey);
        Assert.Equal("setting:nic.ethernet_2_5gbe.wake_on_pattern", plan.Steps[1].TargetKey);
        Assert.Equal($"entity:{entity.Id}", plan.Steps[2].TargetKey);
        Assert.Equal("setting:power.awaymode.balanced.ac", plan.Steps[3].TargetKey);

        var execResult = await revertSvc.ExecuteRevertAllAsync(
            now.AddMinutes(1),
            readBackVerifier: (_, _) => Task.FromResult((true, (string?)"verified")));

        Assert.Equal(4, execResult.SucceededCount);
        Assert.Equal(0, execResult.FailedCount);
        // 4 revert commands + 1 powercfg /setactive SCHEME_CURRENT after PowerSettingReverted
        Assert.Equal(5, runner.ExecutedCommands.Count);

        Assert.Equal("schtasks", runner.ExecutedCommands[0].FileName);
        Assert.Equal(["/delete", "/tn", "WakeGuard", "/f"], runner.ExecutedCommands[0].Arguments);
        Assert.Equal("powershell.exe", runner.ExecutedCommands[1].FileName);
        Assert.Contains("-RegistryValue '1'", runner.ExecutedCommands[1].Arguments[3]);
        Assert.Equal(["/requestsoverride", "PROCESS", "Antigravity.exe"], runner.ExecutedCommands[2].Arguments);
        Assert.Equal("/setacvalueindex", runner.ExecutedCommands[3].Arguments[0]);
        Assert.Equal("1", runner.ExecutedCommands[3].Arguments[4]);
        Assert.Equal(["/setactive", "SCHEME_CURRENT"], runner.ExecutedCommands[4].Arguments);

        // Entity should now be Unblocked (not deleted)
        var afterEntity = _db.Store.GetEntityById(entity.Id)!;
        Assert.Equal(EntityStatus.Unblocked, afterEntity.Status);
    }

    [Fact]
    public async Task RevertAll_Fails_Step_When_ReadBack_Verification_Fails()
    {
        var now = new DateTimeOffset(2026, 12, 7, 17, 10, 0, TimeSpan.Zero);
        var normalizer = new CallerNormalizer(new FakeDosDevicePathResolver());
        var seedSvc = new SeedReconciliationService(_db.Store, normalizer);
        seedSvc.ApplyImport(seedSvc.Preview(TestSeedFixtures.CreatePersonalProfile(), []), now);

        var runner = new FakeProcessRunner();
        var settingSvc = new PowerSettingService(_db.Store, runner);
        await settingSvc.ApplySettingAsync("nic.ethernet_2_5gbe.wake_on_pattern", "0", ChangeInitiator.User, now);

        var revertSvc = new RevertAllService(_db.Store, runner);
        var result = await revertSvc.ExecuteRevertAllAsync(
            now.AddMinutes(1),
            readBackVerifier: (_, _) => Task.FromResult((false, (string?)"0")));

        Assert.Equal(0, result.SucceededCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Single(result.Errors);
    }
}
