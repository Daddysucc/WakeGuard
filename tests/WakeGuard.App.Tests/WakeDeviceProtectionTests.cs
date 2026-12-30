using WakeGuard.App.Services;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Tests;

public sealed class WakeDeviceProtectionTests
{
    private sealed class FakeRunner(string armedDevicesOutput) : IProcessRunner
    {
        public List<ProcessCommand> Commands { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            if (command.Arguments.Contains("wake_armed"))
            {
                return Task.FromResult(new ProcessResult(0, armedDevicesOutput, string.Empty));
            }
            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
    }

    private sealed class FakeHardwareInspector(Dictionary<string, WakeDeviceHardwareMetadata>? metadata) : INativeHardwareInspector
    {
        public IReadOnlyList<NicWakePropertyInfo>? TryQueryNicWakeProperties() => null;

        public Dictionary<string, WakeDeviceHardwareMetadata>? TryQueryWakeDeviceHardwareNames(
            IReadOnlyCollection<string> powerCfgDeviceNames) => metadata;
    }

    [Theory]
    [InlineData("HID Keyboard Device")]
    [InlineData("HID-compliant mouse (001)")]
    [InlineData("LIGHTSPEED Receiver")]
    [InlineData("Logi Bolt Receiver")]
    [InlineData("AMD USB 3.10 eXtensible Host Controller - 1.10 (Microsoft)")]
    [InlineData("USB Root Hub (USB 3.0)")]
    public async Task ApplyTemporaryDisableDeviceWake_BlocksProtectedDevices_WithoutRunningDisable(string deviceName)
    {
        var runner = new FakeRunner($"{deviceName}\r\nIntel(R) Wireless Bluetooth(R)\r\n");
        var controller = new WindowsSystemMitigationController(runner);

        var res = await controller.ApplyTemporaryDisableDeviceWakeAsync(deviceName);

        Assert.False(res.Succeeded);
        Assert.True(res.BlockedByProtectionGuard);
        Assert.Contains("Power & Wake Devices", res.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, c => c.Arguments.Contains("/devicedisablewake"));
    }

    [Fact]
    public async Task ApplyTemporaryDisableDeviceWake_BlocksGenericName_WhenPnpMetadataIdentifiesHid()
    {
        const string genericName = "Composite Dongle (001)";
        var runner = new FakeRunner($"{genericName}\r\nHID Keyboard Device\r\n");
        var meta = new Dictionary<string, WakeDeviceHardwareMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            [genericName] = new(
                genericName,
                "LIGHTSPEED Receiver",
                "USB",
                @"HID\VID_046D&PID_C547\7&ABCDEF",
                "Logitech",
                "Keyboard")
        };
        var controller = new WindowsSystemMitigationController(runner, new FakeHardwareInspector(meta));

        var res = await controller.ApplyTemporaryDisableDeviceWakeAsync(genericName);

        Assert.False(res.Succeeded);
        Assert.True(res.BlockedByProtectionGuard);
        Assert.DoesNotContain(runner.Commands, c => c.Arguments.Contains("/devicedisablewake"));
    }

    [Fact]
    public async Task ApplyTemporaryDisableDeviceWake_BlocksLastRemainingNonNetworkWakeDevice()
    {
        var runner = new FakeRunner("Intel(R) Wireless Bluetooth(R)\r\nIntel(R) Wi-Fi 6E AX210\r\n");
        var controller = new WindowsSystemMitigationController(runner);

        var res = await controller.ApplyTemporaryDisableDeviceWakeAsync("Intel(R) Wireless Bluetooth(R)");

        Assert.False(res.Succeeded);
        Assert.True(res.BlockedByProtectionGuard);
        Assert.Contains("at least one non-network wake device", res.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, c => c.Arguments.Contains("/devicedisablewake"));
    }

    [Fact]
    public async Task ApplyTemporaryDisableDeviceWake_AllowsNonHidDevice_WhenHidKeyboardRemainsArmed()
    {
        var runner = new FakeRunner("Intel(R) Wireless Bluetooth(R)\r\nHID Keyboard Device\r\n");
        var controller = new WindowsSystemMitigationController(runner);

        var res = await controller.ApplyTemporaryDisableDeviceWakeAsync("Intel(R) Wireless Bluetooth(R)");

        Assert.True(res.Succeeded);
        Assert.False(res.BlockedByProtectionGuard);
        Assert.Contains(runner.Commands, c =>
            c.Arguments.Contains("/devicedisablewake")
            && c.Arguments.Contains("Intel(R) Wireless Bluetooth(R)"));
    }

    [Fact]
    public void ManualPowerSettingsCommand_RemainsUnblockedForHidDevices()
    {
        var cmd = CommandBuilder.BuildSetDeviceWake("HID-compliant mouse (001)", enable: false);
        Assert.Equal("powercfg", cmd.FileName);
        Assert.Equal(["/devicedisablewake", "HID-compliant mouse (001)"], cmd.Arguments);
    }
}
