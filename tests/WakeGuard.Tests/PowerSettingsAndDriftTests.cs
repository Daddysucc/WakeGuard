using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class PowerSettingsAndDriftTests : IDisposable
{
    private readonly TempDatabaseFixture _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Inspector_Parses_Plans_WakeDevices_NicJson_And_WolHealth()
    {
        const string powerCfgL = """
            Existing Power Schemes (* Active)
            -----------------------------------
            Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)
            Power Scheme GUID: 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c  (High performance) *
            Power Scheme GUID: f90cd050-4abd-4150-8e0f-b0f91f41f82c  (Custom Performance)
            """;

        var plans = WindowsPowerSettingsInspector.ParsePowerPlanList(powerCfgL);
        Assert.Equal(3, plans.Count);
        Assert.Equal("Balanced", plans[0].Name);
        Assert.False(plans[0].IsActive);
        Assert.Equal("High performance", plans[1].Name);
        Assert.True(plans[1].IsActive);
        Assert.Equal("Custom Performance", plans[2].Name);

        const string wakeArmed = """
            HID-compliant mouse (001)
            PCI Express Root Port

            """;
        var devices = WindowsPowerSettingsInspector.ParseWakeArmedDevices(wakeArmed);
        Assert.Equal(["HID-compliant mouse (001)", "PCI Express Root Port"], devices);
        Assert.Empty(WindowsPowerSettingsInspector.ParseWakeArmedDevices("NONE\r\n"));

        // Single-object JSON from PowerShell ConvertTo-Json (when only 1 adapter has properties)
        const string singleNicJson = """
            {
              "Name": "Office LAN",
              "InterfaceDescription": "Intel(R) Ethernet Controller I225-V",
              "MediaType": "802.3",
              "Status": "Up",
              "Properties": {
                "RegistryKeyword": "*WakeOnMagicPacket",
                "DisplayName": "Wake on Magic Packet",
                "RegistryValue": "1",
                "DisplayValue": "Enabled"
              }
            }
            """;
        var parsedSingle = WindowsPowerSettingsInspector.ParseNicWakePropertiesJson(singleNicJson);
        Assert.Single(parsedSingle);
        Assert.True(parsedSingle[0].IsEthernet);
        Assert.True(parsedSingle[0].IsLocked);

        // WoL Health checks
        var fastStartupWarn = WindowsPowerSettingsInspector.EvaluateWolHealth(1, 0);
        Assert.True(fastStartupWarn.HasWarning);
        Assert.Contains("Fast Startup", fastStartupWarn.Headline);

        var hibernateWarn = WindowsPowerSettingsInspector.EvaluateWolHealth(0, 1);
        Assert.True(hibernateWarn.HasWarning);
        Assert.Contains("Hibernate", hibernateWarn.Headline);

        var healthy = WindowsPowerSettingsInspector.EvaluateWolHealth(0, 0);
        Assert.False(healthy.HasWarning);
    }

    [Fact]
    public void MultiPlan_Drift_Analyzer_Flags_ThirdParty_And_BuiltIn_Drifted_Plans()
    {
        var customGuid = Guid.NewGuid();
        var plans = new List<PowerPlanSnapshot>
        {
            new(PowerBroadcastConstants.SchemeBalanced, "Balanced", true, 600, 1800, 0, AwayModeAc: 0, AwayModeDc: 0, RtcWakeAc: 0),
            new(PowerBroadcastConstants.SchemeHighPerformance, "High performance", false, 600, 0, 0, AwayModeAc: 1, AwayModeDc: 0, RtcWakeAc: 0),
            new(customGuid, "Vendor Gaming Plan", false, 0, 0, 0, AwayModeAc: 0, AwayModeDc: 0, RtcWakeAc: 1)
        };

        // Even if only Balanced is explicitly seeded, global policy check catches High Performance (AwayModeAc=1) and Vendor Gaming Plan (RtcWakeAc=1)
        var managedSettings = new List<ManagedSetting>
        {
            new()
            {
                SettingKey = "power.awaymode.balanced.ac",
                Category = ManagedSettingCategory.PowerPlanSetting,
                ScopeId = $"{PowerBroadcastConstants.SchemeBalanced:D}|AC|{PowerBroadcastConstants.GuidAwayModePolicy:D}",
                DisplayName = "Away Balanced AC",
                DesiredValue = "0",
                OriginalValue = "1",
                IsManaged = true
            },
            new()
            {
                SettingKey = "power.rtcwake.balanced.ac",
                Category = ManagedSettingCategory.PowerPlanSetting,
                ScopeId = $"{PowerBroadcastConstants.SchemeBalanced:D}|AC|{PowerBroadcastConstants.GuidRtcWake:D}",
                DisplayName = "RTC Balanced AC",
                DesiredValue = "0",
                OriginalValue = "0",
                IsManaged = true
            }
        };

        var drifts = PowerSettingsDriftAnalyzer.AnalyzePlanDrift(plans, managedSettings);
        Assert.Equal(2, drifts.Count);

        var awayDrift = Assert.Single(drifts, d => d.PlanGuid == PowerBroadcastConstants.SchemeHighPerformance);
        Assert.Equal("1", awayDrift.ObservedValue);
        Assert.Equal("0", awayDrift.DesiredValue);
        Assert.Equal(["/setacvalueindex", PowerBroadcastConstants.SchemeHighPerformance.ToString("D"), PowerBroadcastConstants.GuidSleepSubgroup.ToString("D"), PowerBroadcastConstants.GuidAwayModePolicy.ToString("D"), "0"], awayDrift.FixCommand.Arguments);

        var rtcDrift = Assert.Single(drifts, d => d.PlanGuid == customGuid);
        Assert.Equal("1", rtcDrift.ObservedValue);
        Assert.Equal(PowerBroadcastConstants.GuidRtcWake, rtcDrift.SettingGuid);
    }

    [Fact]
    public void BuildSetNicAdvancedProperty_Enforces_Generic_Ethernet_Lock_Using_MediaType()
    {
        Assert.Throws<WolLockedException>(() =>
            CommandBuilder.BuildSetNicAdvancedProperty("Custom NIC 1", "*WakeOnMagicPacket", "0", "Wired Network Card", "802.3"));

        var wifiCmd = CommandBuilder.BuildSetNicAdvancedProperty("Custom NIC 2", "*WakeOnMagicPacket", "0", "Wireless Card", "Native 802.11");
        Assert.Equal("powershell.exe", wifiCmd.FileName);
    }

    [Fact]
    public async Task BuildLiveSettingLookup_Matches_Plans_Disabled_Mice_And_Nics()
    {
        var runner = new FakeProcessRunner();
        runner.EnqueueResponse(new ProcessResult(0, """
            Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced) *
            """, string.Empty));
        runner.EnqueueResponse(new ProcessResult(0, "HID-compliant mouse (002)\r\n", string.Empty));
        runner.EnqueueResponse(new ProcessResult(0, """
            [
              {
                "Name": "Ethernet",
                "InterfaceDescription": "Realtek Gaming 2.5GbE Family Controller",
                "MediaType": "802.3",
                "Status": "Up",
                "Properties": [
                  { "RegistryKeyword": "*WakeOnPattern", "DisplayName": "Wake on Pattern Match", "RegistryValue": "0", "DisplayValue": "Disabled" },
                  { "RegistryKeyword": "*WakeOnMagicPacket", "DisplayName": "Wake on Magic Packet", "RegistryValue": "1", "DisplayValue": "Enabled" }
                ]
              }
            ]
            """, string.Empty));

        var inspector = new WindowsPowerSettingsInspector(
            _db.Store,
            runner,
            new FakePowerPlanValueReader(),
            new FakeRegistryValueReader { Values = { ["HiberbootEnabled"] = 0, ["HibernateEnabled"] = 0 } });

        var snap = await inspector.InspectAsync();
        var seed = TestSeedFixtures.CreatePersonalProfile();
        var lookup = WindowsPowerSettingsInspector.BuildLiveSettingLookup(snap, seed.ManagedPowerSettings);

        Assert.Equal("0", lookup["power.awaymode.balanced.ac"]);
        // HID mouse 001 is absent from wake_armed without query failure -> "disabled"
        Assert.Equal("disabled", lookup["device.wake.hid_mouse_001"]);
        Assert.Equal("0", lookup["nic.ethernet_2_5gbe.wake_on_pattern"]);
        Assert.Equal("1", lookup["nic.ethernet_2_5gbe.wake_on_magic_packet"]);
    }

    private sealed class FakePowerPlanValueReader : IPowerPlanValueReader
    {
        public uint? ReadAcValue(Guid planGuid, Guid subgroupGuid, Guid settingGuid) => 0;
        public uint? ReadDcValue(Guid planGuid, Guid subgroupGuid, Guid settingGuid) => 0;
    }

    private sealed class FakeRegistryValueReader : IRegistryValueReader
    {
        public Dictionary<string, int> Values { get; } = [];
        public int? ReadLocalMachineDword(string subKeyPath, string valueName) =>
            Values.TryGetValue(valueName, out var val) ? val : null;
    }
}
