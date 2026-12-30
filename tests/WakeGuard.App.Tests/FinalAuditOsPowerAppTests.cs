using System.ComponentModel;
using WakeGuard.App.Services;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;

namespace WakeGuard.App.Tests;

public sealed class FinalAuditOsPowerAppTests
{
    [Fact]
    public async Task MitigationController_ApplyAndRemoveOverride_ReturnFailure_WhenRunnerThrows()
    {
        var runner = new DelegateProcessRunner(_ => throw new TimeoutException("powercfg hung"));
        var regReader = new StubOverrideRegistryReader([]);
        var controller = new WindowsSystemMitigationController(runner, overrideRegistryReader: regReader);

        var applyRes = await controller.ApplyTemporaryRequestOverrideAsync(
            CallerType.Process,
            "SampleApp.exe",
            PowerRequestTypeFlags.System);
        Assert.False(applyRes.Succeeded);
        Assert.Contains("powercfg hung", applyRes.ErrorMessage);
        Assert.Equal(PowerRequestTypeFlags.None, applyRes.PreviousOverrideFlags);

        var removeRes = await controller.RemoveTemporaryRequestOverrideAsync(
            CallerType.Process,
            "SampleApp.exe",
            PowerRequestTypeFlags.None);
        Assert.False(removeRes.Succeeded);
        Assert.Contains("powercfg hung", removeRes.ErrorMessage);
    }

    [Fact]
    public async Task MitigationController_DisableAndRestoreDeviceWake_ReturnFailure_WhenRunnerThrows()
    {
        const string deviceName = "PCIe Capture Card";
        var runner = new DelegateProcessRunner(cmd =>
        {
            if (cmd.Arguments.SequenceEqual(["/devicequery", "wake_armed"]))
            {
                return new ProcessResult(0, $"{deviceName}\r\nHID Keyboard Device\r\n", string.Empty);
            }

            if (cmd.Arguments.FirstOrDefault() == "/devicedisablewake")
            {
                throw new Win32Exception(2, "powercfg.exe not found");
            }

            if (cmd.Arguments.FirstOrDefault() == "/deviceenablewake")
            {
                throw new TimeoutException("powercfg enable timed out");
            }

            return new ProcessResult(0, string.Empty, string.Empty);
        });

        var controller = new WindowsSystemMitigationController(runner);

        var disableRes = await controller.ApplyTemporaryDisableDeviceWakeAsync(deviceName);
        Assert.False(disableRes.Succeeded);
        Assert.Equal(deviceName, disableRes.AppliedTarget);
        Assert.Contains("powercfg.exe not found", disableRes.ErrorMessage);

        var restoreRes = await controller.RestoreDeviceWakeAsync(deviceName);
        Assert.False(restoreRes.Succeeded);
        Assert.Contains("powercfg enable timed out", restoreRes.ErrorMessage);
    }

    [Theory]
    [InlineData(PowerCompletionAction.ShutDown, "shutdown.exe /s /t 0")]
    [InlineData(PowerCompletionAction.Restart, "shutdown.exe /r /t 0")]
    public void PowerController_ExecutePowerAction_ShutDownAndRestart_ReturnFailure_WhenRunnerThrows(
        PowerCompletionAction action,
        string expectedCommand)
    {
        var runner = new DelegateProcessRunner(_ => throw new TimeoutException("shutdown.exe timed out"));
        using var controller = new WindowsSystemPowerController(
            runner,
            hibernateProbe: () => (true, true, true),
            setExecutionState: _ => (1u, 0),
            isUiThread: () => true);

        var result = controller.ExecutePowerAction(action);

        Assert.False(result.Succeeded);
        Assert.Equal(expectedCommand, result.CommandText);
        Assert.Null(result.ExitCode);
        Assert.Contains("shutdown.exe timed out", result.ErrorMessage);
    }

    [Fact]
    public void PowerController_Dispose_DestroysActiveShutdownBlock_OnUiThread()
    {
        var createCalls = 0;
        var destroyCalls = 0;

        using (var controller = new WindowsSystemPowerController(
            new DelegateProcessRunner(_ => new ProcessResult(0, string.Empty, string.Empty)),
            hibernateProbe: () => (true, true, true),
            setExecutionState: _ => (1u, 0),
            isUiThread: () => true,
            createShutdownBlock: (_, _) =>
            {
                createCalls++;
                return true;
            },
            destroyShutdownBlock: _ =>
            {
                destroyCalls++;
                return true;
            }))
        {
            var hold = controller.ApplyKeepAwakeHold(
                blockSleep: true,
                blockDisplay: false,
                blockInteractiveShutdown: true,
                reason: "Active task");
            Assert.True(hold.Succeeded);
            Assert.True(controller.IsShutdownBlockActive);
            Assert.Equal(1, createCalls);

            controller.Dispose();

            Assert.Equal(1, destroyCalls);
            Assert.False(controller.IsShutdownBlockActive);
            Assert.Null(controller.ShutdownBlockReason);
        }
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
