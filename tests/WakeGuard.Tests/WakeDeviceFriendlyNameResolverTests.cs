using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class WakeDeviceFriendlyNameResolverTests : IDisposable
{
    private readonly TempDatabaseFixture _db = new();

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("HID Keyboard Device (001)", "HID Keyboard Device")]
    [InlineData("HID-compliant mouse (004)", "HID-compliant mouse")]
    [InlineData("Realtek Gaming 2.5GbE Family Controller", "Realtek Gaming 2.5GbE Family Controller")]
    [InlineData("HID Keyboard Device", "HID Keyboard Device")]
    public void ExtractBaseDeviceName_Strips_Trailing_ThreeDigit_Index_Only(string raw, string expected)
    {
        Assert.Equal(expected, WakeDeviceFriendlyNameResolver.ExtractBaseDeviceName(raw));
    }

    [Fact]
    public void ResolveBestHardwareName_Skips_Generic_Windows_Labels_For_Parent_Product()
    {
        var bluetoothKeyboard = WakeDeviceFriendlyNameResolver.ResolveBestHardwareName(
            "HID Keyboard Device (001)",
            [
                "HID Keyboard Device",
                "Bluetooth Low Energy GATT compliant HID device",
                "Bluetooth LE Service {00001812-0000-1000-8000-00805f9b34fb}",
                "Keychron K10 Version 2",
                "Microsoft Bluetooth LE Enumerator"
            ]);
        Assert.Equal("Keychron K10 Version 2", bluetoothKeyboard);

        var usbReceiver = WakeDeviceFriendlyNameResolver.ResolveBestHardwareName(
            "HID-compliant mouse (001)",
            [
                "HID-compliant mouse",
                "USB Input Device",
                "USB Receiver",
                "LIGHTSPEED Receiver",
                "USB Root Hub (USB 3.0)"
            ]);
        Assert.Equal("LIGHTSPEED Receiver", usbReceiver);

        var virtualKeyboard = WakeDeviceFriendlyNameResolver.ResolveBestHardwareName(
            "HID Keyboard Device (003)",
            [
                "HID Keyboard Device",
                "Logitech G HUB Virtual Keyboard",
                "Logitech G HUB Virtual Bus Enumerator"
            ]);
        Assert.Equal("Logitech G HUB Virtual Keyboard", virtualKeyboard);

        // Falls back cleanly to null when only generic labels and generic manufacturer exist
        var genericOnly = WakeDeviceFriendlyNameResolver.ResolveBestHardwareName(
            "HID-compliant mouse (002)",
            ["HID-compliant mouse", "USB Input Device"],
            manufacturer: "(Standard system devices)");
        Assert.Null(genericOnly);
    }

    [Theory]
    [InlineData(@"HID\{00001812}\9&1", new[] { @"BTHLE\Dev_abc" }, "Bluetooth LE")]
    [InlineData(@"HID\VID_046D&PID_C54D\8&1", new[] { @"USB\VID_046D&PID_C54D\123" }, "USB")]
    [InlineData(@"HID\VID_046D&PID_C232\2&1", new[] { @"LGHUBDEVICE\VID_046D\1", @"ROOT\SYSTEM\0001" }, "Virtual")]
    [InlineData(@"PCI\VEN_10EC&DEV_8125\6&1", new string[0], "PCI")]
    public void InferTransport_Identifies_Bus_Type(string instanceId, string[] ancestors, string expected)
    {
        Assert.Equal(expected, WakeDeviceFriendlyNameResolver.InferTransport(instanceId, ancestors));
    }

    [Fact]
    public async Task Inspector_Enriches_WakeDevices_From_Pnp_Json_Array_Or_SingleObject()
    {
        var runner = new FakeProcessRunner();
        runner.EnqueueResponse(new ProcessResult(0, """
            Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced) *
            """, string.Empty));
        runner.EnqueueResponse(new ProcessResult(0, "HID Keyboard Device (001)\r\nHID Keyboard Device (002)\r\n", string.Empty));
        runner.EnqueueResponse(new ProcessResult(0, "[]", string.Empty));
        runner.EnqueueResponse(new ProcessResult(0, """
            [
              {
                "PowerCfgName": "HID Keyboard Device (001)",
                "InstanceId": "HID\\{00001812}\\A&1",
                "Manufacturer": "Microsoft",
                "AncestorIds": ["HID\\{00001812}\\A&1", "BTHLE\\Dev_123"],
                "AncestorNames": ["HID Keyboard Device", "Bluetooth Low Energy GATT compliant HID device", "Wireless Mechanical Keyboard"]
              },
              {
                "PowerCfgName": "HID Keyboard Device (002)",
                "InstanceId": "HID\\VID_1234&PID_5678\\8&1",
                "Manufacturer": "Logitech",
                "AncestorIds": ["HID\\VID_1234\\8&1", "USB\\VID_1234\\123"],
                "AncestorNames": ["HID Keyboard Device", "USB Input Device", "Wireless Gaming Receiver"]
              }
            ]
            """, string.Empty));

        var inspector = new WindowsPowerSettingsInspector(
            _db.Store,
            runner,
            new StubPlanValueReader(),
            new StubRegistryReader());

        var snap = await inspector.InspectAsync();
        Assert.Equal(2, snap.WakeDevices.Count);

        var dev1 = snap.WakeDevices.Single(d => d.DeviceName == "HID Keyboard Device (001)");
        Assert.Equal("Wireless Mechanical Keyboard", dev1.FriendlyHardwareName);
        Assert.Equal("Bluetooth LE", dev1.Transport);
        Assert.Null(dev1.Manufacturer); // Microsoft stripped as generic

        var dev2 = snap.WakeDevices.Single(d => d.DeviceName == "HID Keyboard Device (002)");
        Assert.Equal("Wireless Gaming Receiver", dev2.FriendlyHardwareName);
        Assert.Equal("USB", dev2.Transport);
        Assert.Equal("Logitech", dev2.Manufacturer);
    }

    private sealed class StubPlanValueReader : IPowerPlanValueReader
    {
        public uint? ReadAcValue(Guid planGuid, Guid subgroupGuid, Guid settingGuid) => 0;
        public uint? ReadDcValue(Guid planGuid, Guid subgroupGuid, Guid settingGuid) => 0;
    }

    private sealed class StubRegistryReader : IRegistryValueReader
    {
        public int? ReadLocalMachineDword(string subKeyPath, string valueName) => 0;
    }
}
