using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class TaskSchedulerServiceTests : IDisposable
{
    private readonly TempDatabaseFixture _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void BuildTaskXml_And_ParseTaskXml_Include_HighestAvailable_Logon_NoLimit_And_Tray()
    {
        var xml = TaskSchedulerService.BuildTaskXml(@"MYPC\Tester", @"C:\Apps\WakeGuard & Tools\WakeGuard.App.exe");

        Assert.Contains("--tray", xml);
        Assert.Contains("HighestAvailable", xml);
        Assert.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", xml);
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml);
        Assert.Contains("LogonTrigger", xml);

        var status = TaskSchedulerService.ParseTaskXml(xml);
        Assert.True(status.Exists);
        Assert.Equal(@"C:\Apps\WakeGuard & Tools\WakeGuard.App.exe", status.RegisteredCommand);
        Assert.Equal("--tray", status.RegisteredArguments);
        Assert.True(status.RunsWithHighestPrivileges);
        Assert.True(status.HasNoTimeLimit);
        Assert.True(status.MatchesExecutable(@"C:\Apps\WakeGuard & Tools\WakeGuard.App.exe"));

        Assert.True(TaskSchedulerService.IsDebugBuildPath(@"C:\Build\WakeGuard\src\WakeGuard.App\bin\Debug\net10.0-windows\WakeGuard.App.exe"));
        Assert.False(TaskSchedulerService.IsDebugBuildPath(@"C:\Apps\WakeGuard\WakeGuard.App.exe"));
    }

    [Fact]
    public async Task Create_And_Delete_Task_Verify_ReadBack_And_Log_To_Store()
    {
        const string exePath = @"C:\Apps\WakeGuard\WakeGuard.App.exe";
        var generatedXml = TaskSchedulerService.BuildTaskXml(@"PC\User", exePath);

        var runner = new FakeProcessRunner();
        // 1. Pre-create QueryStatus (not found)
        runner.EnqueueResponse(new ProcessResult(1, string.Empty, "ERROR: The system cannot find the file specified."));
        // 2. schtasks /create succeeds
        runner.EnqueueResponse(new ProcessResult(0, "SUCCESS", string.Empty));
        // 3. Post-create read-back QueryStatus returns generated XML
        runner.EnqueueResponse(new ProcessResult(0, generatedXml, string.Empty));

        var svc = new TaskSchedulerService(_db.Store, runner);
        var now = new DateTimeOffset(2026, 12, 7, 19, 0, 0, TimeSpan.Zero);

        var createRes = await svc.CreateOrUpdateTaskAsync(exePath, @"PC\User", ChangeInitiator.User, now);
        Assert.True(createRes.Succeeded);
        Assert.True(createRes.Status.Exists);
        Assert.Equal(["/create", "/tn", "WakeGuard", "/xml"], runner.ExecutedCommands[1].Arguments.Take(4));

        var managed = _db.Store.GetManagedSettingByKey(TaskSchedulerService.SettingKey);
        Assert.NotNull(managed);
        Assert.Equal("enabled", managed!.LastObservedValue);

        // 4. Pre-delete QueryStatus (exists)
        runner.EnqueueResponse(new ProcessResult(0, generatedXml, string.Empty));
        // 5. schtasks /delete succeeds
        runner.EnqueueResponse(new ProcessResult(0, "SUCCESS", string.Empty));
        // 6. Post-delete QueryStatus (not found -> verified removed)
        runner.EnqueueResponse(new ProcessResult(1, string.Empty, "ERROR: not found"));

        var delRes = await svc.DeleteTaskAsync(ChangeInitiator.User, now.AddMinutes(1));
        Assert.True(delRes.Succeeded);
        Assert.False(delRes.Status.Exists);
        Assert.Equal("disabled", _db.Store.GetManagedSettingByKey(TaskSchedulerService.SettingKey)!.LastObservedValue);

        var logs = _db.Store.GetChangeLog();
        Assert.Equal(2, logs.Count);
        Assert.Equal(ChangeActionType.ScheduledTaskRemoved, logs[0].ActionType);
        Assert.Equal(ChangeActionType.ScheduledTaskCreated, logs[1].ActionType);
    }

    [Fact]
    public void StartupTaskCli_ParseArgs_HandlesInstallUpgradeAndUninstallFlags()
    {
        Assert.Equal(StartupTaskCliAction.None, StartupTaskCli.ParseArgs(null));
        Assert.Equal(StartupTaskCliAction.None, StartupTaskCli.ParseArgs([]));
        Assert.Equal(StartupTaskCliAction.None, StartupTaskCli.ParseArgs(["--tray", "--register-launcher"]));

        Assert.Equal(StartupTaskCliAction.Install, StartupTaskCli.ParseArgs(["--install-startup-task"]));
        Assert.Equal(StartupTaskCliAction.Install, StartupTaskCli.ParseArgs(["--INSTALL-STARTUP-TASK"]));
        Assert.Equal(StartupTaskCliAction.InstallIfExists, StartupTaskCli.ParseArgs(["--install-startup-task", "--if-exists"]));
        Assert.Equal(StartupTaskCliAction.InstallIfExists, StartupTaskCli.ParseArgs(["--if-exists", "--INSTALL-STARTUP-TASK"]));
        Assert.Equal(StartupTaskCliAction.Uninstall, StartupTaskCli.ParseArgs(["--uninstall-startup-task"]));
    }

    [Fact]
    public async Task StartupTaskCli_ExecuteAsync_RegistersFreshInstall_PreservesUpgradePreference_AndUninstallsCleanly()
    {
        const string oldExePath = @"C:\Program Files\WakeGuardOld\WakeGuard.exe";
        const string newExePath = @"C:\Program Files\WakeGuard\WakeGuard.exe";
        var oldXml = TaskSchedulerService.BuildTaskXml(@"PC\User", oldExePath);
        var newXml = TaskSchedulerService.BuildTaskXml(@"PC\User", newExePath);
        var now = new DateTimeOffset(2026, 12, 14, 20, 0, 0, TimeSpan.Zero);

        // 1. Fresh install: creates task with --tray, HighestAvailable, PT0S, battery flags disabled
        var runner = new FakeProcessRunner();
        runner.EnqueueResponse(new ProcessResult(1, string.Empty, "not found")); // pre-create query
        runner.EnqueueResponse(new ProcessResult(0, "SUCCESS", string.Empty)); // schtasks /create
        runner.EnqueueResponse(new ProcessResult(0, newXml, string.Empty)); // read-back verification

        var svc = new TaskSchedulerService(_db.Store, runner);
        var installRes = await StartupTaskCli.ExecuteAsync(
            StartupTaskCliAction.Install, svc, newExePath, @"PC\User", now);
        Assert.True(installRes.Succeeded);
        Assert.True(installRes.Status.Exists);
        Assert.True(installRes.Status.MatchesExecutable(newExePath));
        Assert.Equal("--tray", installRes.Status.RegisteredArguments);
        Assert.True(installRes.Status.RunsWithHighestPrivileges);
        Assert.True(installRes.Status.HasNoTimeLimit);

        // Read-back matching SettingsViewModel.RefreshTaskSchedulerStatusAsync confirms toggle is Enabled for installed exe
        runner.EnqueueResponse(new ProcessResult(0, newXml, string.Empty));
        var settingsStatus = await svc.QueryStatusAsync();
        Assert.True(settingsStatus.Exists);
        Assert.True(settingsStatus.MatchesExecutable(newExePath));

        // 2. Upgrade preservation when user disabled the task: InstallIfExists must NOT re-create it
        var upgradeDisabledRunner = new FakeProcessRunner();
        upgradeDisabledRunner.EnqueueResponse(new ProcessResult(1, string.Empty, "not found"));
        var upgradeDisabledSvc = new TaskSchedulerService(_db.Store, upgradeDisabledRunner);
        var preserveDisabledRes = await StartupTaskCli.ExecuteAsync(
            StartupTaskCliAction.InstallIfExists, upgradeDisabledSvc, newExePath, @"PC\User", now.AddMinutes(1));
        Assert.True(preserveDisabledRes.Succeeded);
        Assert.False(preserveDisabledRes.Status.Exists);
        Assert.Single(upgradeDisabledRunner.ExecutedCommands); // only /query, never /create

        // 3. Upgrade when task exists at an old path: InstallIfExists refreshes to the new path
        var upgradeRefreshRunner = new FakeProcessRunner();
        upgradeRefreshRunner.EnqueueResponse(new ProcessResult(0, oldXml, string.Empty)); // RefreshTaskIfExistsAsync query
        upgradeRefreshRunner.EnqueueResponse(new ProcessResult(0, oldXml, string.Empty)); // CreateOrUpdateTaskAsync pre-create query
        upgradeRefreshRunner.EnqueueResponse(new ProcessResult(0, "SUCCESS", string.Empty)); // schtasks /create
        upgradeRefreshRunner.EnqueueResponse(new ProcessResult(0, newXml, string.Empty)); // read-back verification
        var upgradeRefreshSvc = new TaskSchedulerService(_db.Store, upgradeRefreshRunner);
        var refreshRes = await StartupTaskCli.ExecuteAsync(
            StartupTaskCliAction.InstallIfExists, upgradeRefreshSvc, newExePath, @"PC\User", now.AddMinutes(2));
        Assert.True(refreshRes.Succeeded);
        Assert.True(refreshRes.Status.MatchesExecutable(newExePath));

        // 4. Upgrade when task already matches: InstallIfExists skips redundant /create
        var upgradeNoopRunner = new FakeProcessRunner();
        upgradeNoopRunner.EnqueueResponse(new ProcessResult(0, newXml, string.Empty));
        var upgradeNoopSvc = new TaskSchedulerService(_db.Store, upgradeNoopRunner);
        var noopRes = await StartupTaskCli.ExecuteAsync(
            StartupTaskCliAction.InstallIfExists, upgradeNoopSvc, newExePath, @"PC\User", now.AddMinutes(3));
        Assert.True(noopRes.Succeeded);
        Assert.Single(upgradeNoopRunner.ExecutedCommands);

        // 5. Uninstall: removes task and is idempotent if already removed
        var uninstallRunner = new FakeProcessRunner();
        uninstallRunner.EnqueueResponse(new ProcessResult(0, newXml, string.Empty)); // pre-delete query
        uninstallRunner.EnqueueResponse(new ProcessResult(0, "SUCCESS", string.Empty)); // schtasks /delete
        uninstallRunner.EnqueueResponse(new ProcessResult(1, string.Empty, "not found")); // post-delete verify
        uninstallRunner.EnqueueResponse(new ProcessResult(1, string.Empty, "not found")); // second uninstall (absent)
        var uninstallSvc = new TaskSchedulerService(_db.Store, uninstallRunner);
        var del1 = await StartupTaskCli.ExecuteAsync(StartupTaskCliAction.Uninstall, uninstallSvc, newExePath, @"PC\User", now.AddMinutes(4));
        var del2 = await StartupTaskCli.ExecuteAsync(StartupTaskCliAction.Uninstall, uninstallSvc, newExePath, @"PC\User", now.AddMinutes(5));
        Assert.True(del1.Succeeded);
        Assert.False(del1.Status.Exists);
        Assert.True(del2.Succeeded);

        // 6. Uninstall without a store (DB unavailable/corrupted) still deletes the task cleanly
        var noDbRunner = new FakeProcessRunner();
        noDbRunner.EnqueueResponse(new ProcessResult(0, newXml, string.Empty));
        noDbRunner.EnqueueResponse(new ProcessResult(0, "SUCCESS", string.Empty));
        noDbRunner.EnqueueResponse(new ProcessResult(1, string.Empty, "not found"));
        var noDbSvc = new TaskSchedulerService(store: null, noDbRunner);
        var noDbDel = await StartupTaskCli.ExecuteAsync(StartupTaskCliAction.Uninstall, noDbSvc, newExePath, @"PC\User", now.AddMinutes(6));
        Assert.True(noDbDel.Succeeded);
        Assert.False(noDbDel.Status.Exists);
        Assert.Contains(noDbRunner.ExecutedCommands, c => c.Arguments.Contains("/delete", StringComparer.OrdinalIgnoreCase));
    }
}
