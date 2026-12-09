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
}
