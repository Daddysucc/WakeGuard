using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Tests;

public sealed class WakeDeviceProtectionTests
{
    private sealed class FakeRunner(string armedDevicesOutput, string overridesOutput = "") : IProcessRunner
    {
        public List<ProcessCommand> Commands { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            if (command.Arguments.Contains("wake_armed"))
            {
                return Task.FromResult(new ProcessResult(0, armedDevicesOutput, string.Empty));
            }
            if (command.Arguments.Contains("/requestsoverride") && command.Arguments.Count == 1)
            {
                return Task.FromResult(new ProcessResult(0, overridesOutput, string.Empty));
            }
            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
    }

    private sealed class FakeOverrideRegistryReader(IReadOnlyList<ParsedPowerOverride> overrides) : IOverrideRegistryReader
    {
        public IReadOnlyList<ParsedPowerOverride> ReadOverrides() => overrides;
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

    [Fact]
    public async Task ApplyTemporaryDisableDeviceWake_BlocksLocalizedHidAndUsb_ViaClassGuid()
    {
        const string localizedDevice = "USB-Stammhub";
        var runner = new FakeRunner($"{localizedDevice}\r\nHID-Tastatur\r\n");
        var meta = new Dictionary<string, WakeDeviceHardwareMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            [localizedDevice] = new(localizedDevice, null, "USB", @"USB\ROOT_HUB30\4&1234", null, null, WakeDeviceProtectionGuard.UsbClassGuid),
            ["HID-Tastatur"] = new("HID-Tastatur", null, "USB", @"HID\VID_1234&PID_5678", null, null, WakeDeviceProtectionGuard.KeyboardClassGuid)
        };
        var controller = new WindowsSystemMitigationController(runner, new FakeHardwareInspector(meta));

        var res = await controller.ApplyTemporaryDisableDeviceWakeAsync(localizedDevice);

        Assert.False(res.Succeeded);
        Assert.True(res.BlockedByProtectionGuard);
        Assert.DoesNotContain(runner.Commands, c => c.Arguments.Contains("/devicedisablewake"));
    }

    [Fact]
    public async Task ApplyTemporaryRequestOverride_FailsClosedOnUnmappedLocaleHeader()
    {
        var runner = new FakeRunner(
            armedDevicesOutput: "",
            overridesOutput: "[BİLİNMEYEN]\r\nfoo.exe DISPLAY\r\n");
        var controller = new WindowsSystemMitigationController(runner);

        var res = await controller.ApplyTemporaryRequestOverrideAsync(
            CallerType.Process, "foo.exe", PowerRequestTypeFlags.System);

        Assert.False(res.Succeeded);
        Assert.DoesNotContain(runner.Commands, c => c.Arguments.Contains("SYSTEM") && c.Arguments.Count > 1);
    }

    [Fact]
    public async Task ApplyTemporaryRequestOverride_UsesLocaleIndependentRegistryReader_AndMergesExistingFlags()
    {
        var runner = new FakeRunner(armedDevicesOutput: "");
        var reg = new FakeOverrideRegistryReader([
            new ParsedPowerOverride(CallerType.Process, "foo.exe", PowerRequestTypeFlags.Display)
        ]);
        var controller = new WindowsSystemMitigationController(runner, overrideRegistryReader: reg);

        var res = await controller.ApplyTemporaryRequestOverrideAsync(
            CallerType.Process, "foo.exe", PowerRequestTypeFlags.System);

        Assert.True(res.Succeeded);
        Assert.Equal(PowerRequestTypeFlags.Display, res.PreviousOverrideFlags);
        Assert.Contains(runner.Commands, c =>
            c.Arguments.Contains("SYSTEM") && c.Arguments.Contains("DISPLAY"));
    }

    [Fact]
    public async Task ApplyTemporaryDisableDeviceWake_HandlesDottedNoneOutputCleanly()
    {
        var runner = new FakeRunner("NONE.\r\n");
        var controller = new WindowsSystemMitigationController(runner);

        var res = await controller.ApplyTemporaryDisableDeviceWakeAsync("NONE.");

        Assert.False(res.Succeeded);
        Assert.DoesNotContain(runner.Commands, c => c.Arguments.Contains("/devicedisablewake"));
    }

    [Fact]
    public void HeuristicSignalRowViewModel_NonFiniteTrust_RendersZeroPercentNotNaN()
    {
        var row = new HeuristicSignalRowViewModel
        {
            Score = new HeuristicSignalScore(
                HeuristicBaselineTracker.KeyCpu, "CPU", "1.0%", "floor 1.0% (edge 2.0%)",
                0.0, double.NaN, 0.0, SignalReliabilityStatus.Active, false, "idle",
                LearnedTrust: double.NaN)
        };

        Assert.Equal("0%", row.WeightText);
        Assert.DoesNotContain("NaN", row.WeightText, StringComparison.OrdinalIgnoreCase);
    }
}
