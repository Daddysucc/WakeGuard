using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Seed;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class SeedReconciliationAndWolLockTests : IDisposable
{
    private readonly TempDatabaseFixture _db = new();
    private readonly CallerNormalizer _normalizer = new(new FakeDosDevicePathResolver());

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Preview_Detects_Found_Missing_And_Drifted_And_Import_Is_Idempotent()
    {
        var profile = TestSeedFixtures.CreatePersonalProfile();
        Assert.Equal(3, profile.PowerRequestOverrides.Count);
        Assert.Equal(4, profile.ExternalNotes.Count);
        Assert.Equal(22, profile.ManagedPowerSettings.Count);
        Assert.Equal(2, profile.ManagedPowerSettings.Count(s => s.IsLocked));

        var ovParser = new PowerOverridesParser();
        var sampleCOverrides = ovParser.Parse(SampleFixtures.SampleC);

        var svc = new SeedReconciliationService(_db.Store, _normalizer);
        var liveSettings = new Dictionary<string, string?>
        {
            ["nic.ethernet_2_5gbe.wake_on_magic_packet"] = "1",
            ["nic.ethernet_2_5gbe.s5_wake_on_lan"] = "1",
            ["power.awaymode.balanced.ac"] = "1"
        };

        var report1 = svc.Preview(profile, sampleCOverrides, liveSettings);
        Assert.All(report1.Overrides, o => Assert.Equal(ReconciliationState.Found, o.State));
        Assert.Contains(report1.Settings, s => s.Seed.SettingKey == "nic.ethernet_2_5gbe.wake_on_magic_packet" && s.State == ReconciliationState.Found);
        Assert.Contains(report1.Settings, s => s.Seed.SettingKey == "power.awaymode.balanced.ac" && s.State == ReconciliationState.Drifted);
        Assert.Contains(report1.Settings, s => s.Seed.SettingKey == "device.wake.hid_mouse_001" && s.State == ReconciliationState.Missing);

        var driftedOverrides = new List<ParsedPowerOverride>
        {
            new(CallerType.Process, "Antigravity.exe", PowerRequestTypeFlags.Display),
            new(CallerType.Driver, @"NVIDIA High Definition Audio (HDAUDIO\FUNC_01&VEN_10DE\DIFFERENT_ID)", PowerRequestTypeFlags.System)
        };
        var report2 = svc.Preview(profile, driftedOverrides);
        Assert.Equal(ReconciliationState.Drifted, report2.Overrides.Single(o => o.Seed.ExactRawName == "Antigravity.exe").State);
        Assert.Equal(ReconciliationState.Drifted, report2.Overrides.Single(o => o.Seed.CallerType == CallerType.Driver).State);
        Assert.Equal(ReconciliationState.Missing, report2.Overrides.Single(o => o.Seed.ExactRawName == "lghub_agent.exe").State);

        var now = new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero);
        var firstImport = svc.ApplyImport(report1, now);
        var secondImport = svc.ApplyImport(report1, now.AddMinutes(1));

        Assert.Equal(3, firstImport.EntitiesImported);
        Assert.Equal(22, firstImport.SettingsImported);
        Assert.Equal(4, firstImport.NotesImported);
        Assert.False(firstImport.AlreadyImported);

        Assert.True(secondImport.AlreadyImported);
        Assert.Equal(3, _db.Store.GetEntitiesOrdered().Count);
        Assert.Equal(22, _db.Store.GetAllManagedSettings().Count);
        Assert.Equal(4, _db.Store.GetAllExternalNotes().Count);
    }

    [Fact]
    public async Task WolLockGuard_Blocks_Any_Ethernet_Adapter_WoL_Generically()
    {
        // Generic Ethernet adapters (diverse vendors and custom adapter names with 802.3 media type)
        Assert.True(WolLockGuard.IsLockedNicProperty("Realtek Gaming 2.5GbE Family Controller", "*WakeOnMagicPacket"));
        Assert.True(WolLockGuard.IsLockedNicProperty("Intel(R) Ethernet Connection (17) I219-V", "*WakeOnMagicPacket"));
        Assert.True(WolLockGuard.IsLockedNicProperty("Killer E3100G 2.5 Gigabit", "*WakeOnMagicPacket"));
        Assert.True(WolLockGuard.IsLockedNicProperty("Home Wired", "*WakeOnMagicPacket", "PCIe Network Adapter", "802.3"));
        Assert.True(WolLockGuard.IsLockedNicProperty("Ethernet", "S5WakeOnLan"));
        Assert.True(WolLockGuard.IsLockedNicProperty("Wi-Fi", "S5WakeOnLan"));

        // Modifiable properties
        Assert.False(WolLockGuard.IsLockedNicProperty("Intel(R) Ethernet Connection I219-V", "*WakeOnPattern"));
        Assert.False(WolLockGuard.IsLockedNicProperty("Home Wired", "*WakeOnPattern", "PCIe Network Adapter", "802.3"));
        Assert.False(WolLockGuard.IsLockedNicProperty("MediaTek Wi-Fi 6E", "*WakeOnMagicPacket", mediaType: "Native 802.11"));
        Assert.False(WolLockGuard.IsLockedNicProperty("Realtek 8852BE WiFi 6 PCI-E NIC", "*WakeOnMagicPacket"));
        Assert.False(WolLockGuard.IsLockedNicProperty("Realtek 8852BE WiFi 6 PCI-E NIC", "*WakeOnPattern"));

        var svc = new SeedReconciliationService(_db.Store, _normalizer);
        var now = new DateTimeOffset(2026, 12, 7, 16, 10, 0, TimeSpan.Zero);
        svc.ApplyImport(svc.Preview(TestSeedFixtures.CreatePersonalProfile(), []), now);

        var runner = new FakeProcessRunner();
        var settingSvc = new PowerSettingService(_db.Store, runner);

        await Assert.ThrowsAsync<WolLockedException>(() =>
            settingSvc.ApplySettingAsync("nic.ethernet_2_5gbe.wake_on_magic_packet", "0", ChangeInitiator.User, now));
        await Assert.ThrowsAsync<WolLockedException>(() =>
            settingSvc.ApplySettingAsync("nic.ethernet_2_5gbe.s5_wake_on_lan", "0", ChangeInitiator.User, now));
        Assert.Empty(runner.ExecutedCommands);

        var logs = _db.Store.GetChangeLog();
        Assert.Equal(2, logs.Count(l => l.ActionType == ChangeActionType.BlockedByLock && !l.Succeeded));

        var wifiRes = await settingSvc.ApplySettingAsync("nic.wifi_8852be.wake_on_magic_packet", "0", ChangeInitiator.User, now);
        var ethPatternRes = await settingSvc.ApplySettingAsync("nic.ethernet_2_5gbe.wake_on_pattern", "0", ChangeInitiator.User, now);
        Assert.True(wifiRes.Succeeded);
        Assert.True(ethPatternRes.Succeeded);
        Assert.Equal(2, runner.ExecutedCommands.Count);
    }
}
