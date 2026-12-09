using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Seed;

namespace WakeGuard.Tests;

internal static class TestSeedFixtures
{
    public static readonly Guid TestCustomSchemeGuid = new("f90cd050-4abd-4150-8e0f-b0f91f41f82c");

    public static IReadOnlyList<(string Key, string Name, Guid Guid)> FivePlans { get; } =
    [
        ("balanced", "Balanced", PowerBroadcastConstants.SchemeBalanced),
        ("high_perf", "High performance", PowerBroadcastConstants.SchemeHighPerformance),
        ("power_saver", "Power saver", PowerBroadcastConstants.SchemePowerSaver),
        ("ultimate_perf", "Ultimate Performance", PowerBroadcastConstants.SchemeUltimatePerformance),
        ("custom_high", "Custom High Performance", TestCustomSchemeGuid)
    ];

    public static SeedProfile CreatePersonalProfile()
    {
        var overrides = new List<SeedPowerOverride>
        {
            new(
                CallerType.Driver,
                @"NVIDIA High Definition Audio (HDAUDIO\FUNC_01&VEN_10DE&DEV_0001&SUBSYS_00000000&REV_1000\0&0000000&0&0001)",
                PowerRequestTypeFlags.System,
                new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero),
                "Audio stream stayed open to monitor HDMI audio."),
            new(
                CallerType.Process,
                "Antigravity.exe",
                PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System,
                new DateTimeOffset(2026, 12, 5, 13, 26, 0, TimeSpan.Zero),
                "Tray process held DISPLAY + SYSTEM requests."),
            new(
                CallerType.Process,
                "lghub_agent.exe",
                PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode | PowerRequestTypeFlags.Execution,
                new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero),
                "Peripheral agent stayed stuck holding AWAYMODE + EXECUTION after wake.")
        };

        var settings = new List<SeedManagedPowerSetting>();
        foreach (var (planKey, planName, planGuid) in FivePlans)
        {
            settings.Add(new SeedManagedPowerSetting(
                $"power.awaymode.{planKey}.ac",
                ManagedSettingCategory.PowerPlanSetting,
                $"{planGuid:D}|AC|{PowerBroadcastConstants.GuidAwayModePolicy:D}",
                $"Allow Away Mode Policy ({planName}, AC)",
                DesiredValue: "0",
                OriginalValue: "1"));
            settings.Add(new SeedManagedPowerSetting(
                $"power.awaymode.{planKey}.dc",
                ManagedSettingCategory.PowerPlanSetting,
                $"{planGuid:D}|DC|{PowerBroadcastConstants.GuidAwayModePolicy:D}",
                $"Allow Away Mode Policy ({planName}, DC)",
                DesiredValue: "0",
                OriginalValue: "0"));
        }

        foreach (var (planKey, planName, planGuid) in FivePlans)
        {
            var originalRtc = planKey is "high_perf" or "ultimate_perf" or "custom_high" ? "1" : "0";
            settings.Add(new SeedManagedPowerSetting(
                $"power.rtcwake.{planKey}.ac",
                ManagedSettingCategory.PowerPlanSetting,
                $"{planGuid:D}|AC|{PowerBroadcastConstants.GuidRtcWake:D}",
                $"Allow Wake Timers / RTCWAKE ({planName}, AC)",
                DesiredValue: "0",
                OriginalValue: originalRtc));
        }

        settings.Add(new SeedManagedPowerSetting(
            "device.wake.hid_mouse_001", ManagedSettingCategory.DeviceWake,
            "HID-compliant mouse (001)", "Wake armed: HID-compliant mouse (001)", "disabled", "armed"));
        settings.Add(new SeedManagedPowerSetting(
            "device.wake.hid_mouse_004", ManagedSettingCategory.DeviceWake,
            "HID-compliant mouse (004)", "Wake armed: HID-compliant mouse (004)", "disabled", "armed"));

        settings.Add(new SeedManagedPowerSetting(
            "nic.ethernet_2_5gbe.wake_on_pattern", ManagedSettingCategory.NicAdvancedProperty,
            "Realtek Gaming 2.5GbE|*WakeOnPattern", "Ethernet *WakeOnPattern", "0", "1"));
        settings.Add(new SeedManagedPowerSetting(
            "nic.wifi_8852be.wake_on_pattern", ManagedSettingCategory.NicAdvancedProperty,
            "Realtek 8852BE|*WakeOnPattern", "Wi-Fi *WakeOnPattern", "0", "1"));
        settings.Add(new SeedManagedPowerSetting(
            "nic.wifi_8852be.wake_on_magic_packet", ManagedSettingCategory.NicAdvancedProperty,
            "Realtek 8852BE|*WakeOnMagicPacket", "Wi-Fi *WakeOnMagicPacket", "0", "1"));

        const string wolLockReason = "Hard-locked to preserve Wake-on-LAN (Magic Packet) on Ethernet.";
        settings.Add(new SeedManagedPowerSetting(
            "nic.ethernet_2_5gbe.wake_on_magic_packet", ManagedSettingCategory.NicAdvancedProperty,
            "Realtek Gaming 2.5GbE|*WakeOnMagicPacket", "Ethernet *WakeOnMagicPacket", "1", "1", IsLocked: true, LockReason: wolLockReason));
        settings.Add(new SeedManagedPowerSetting(
            "nic.ethernet_2_5gbe.s5_wake_on_lan", ManagedSettingCategory.NicAdvancedProperty,
            "Realtek Gaming 2.5GbE|S5WakeOnLan", "Ethernet S5WakeOnLan", "1", "1", IsLocked: true, LockReason: wolLockReason));

        var notes = new List<SeedExternalNote>
        {
            new("process_lasso", "Process Utility", "External utility plan switching note."),
            new("autopoweroptionsok", "Startup Utility", "Removed external power utility from startup."),
            new("manual_timeouts", "Manual Timeouts", "Display 10 min, sleep 30 min, hibernate never."),
            new("dynamic_lock", "Dynamic Lock", "Dynamic Lock turned off.")
        };

        return new SeedProfile(1, "Test Fixture Profile", overrides, settings, notes);
    }
}
