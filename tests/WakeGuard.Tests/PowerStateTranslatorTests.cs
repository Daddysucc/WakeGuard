using WakeGuard.Core.Events;

namespace WakeGuard.Tests;

public sealed class PowerStateTranslatorTests
{
    [Theory]
    [InlineData("S0", "Active / awake (S0)")]
    [InlineData("S1", "Light standby (S1)")]
    [InlineData("S2", "Low-power standby (S2)")]
    [InlineData("S3", "Standard sleep — sleep to RAM (S3)")]
    [InlineData("S4", "Hibernate — saved to disk and powered off (S4)")]
    [InlineData("S5", "Powered off / shut down (S5)")]
    [InlineData("S0ix", "Modern Standby (low-power idle)")]
    [InlineData("Away Mode", "Away Mode (screen and audio off while PC stays running)")]
    [InlineData("D0", "Device fully powered on (D0)")]
    [InlineData("D1", "Device low-power standby (D1)")]
    [InlineData("D2", "Device low-power standby (D2)")]
    [InlineData("D3", "Device powered off (D3)")]
    [InlineData("D3Cold", "Device powered off (D3Cold)")]
    [InlineData("S7", "System power state S7")]
    [InlineData("D4", "Device power state D4")]
    public void TranslatePowerState_Maps_Known_And_Generic_States(string raw, string expected)
    {
        Assert.Equal(expected, PowerStateTranslator.TranslatePowerState(raw));
    }

    [Theory]
    [InlineData(4, "standard sleep (sleep to RAM)")]
    [InlineData(5, "hibernate (saved to disk and powered off)")]
    [InlineData(6, "shut down")]
    [InlineData(99, "sleep")]
    [InlineData(null, "sleep")]
    public void TranslateTargetSleepState_Maps_Targets_And_Fallback(int? target, string expected)
    {
        Assert.Equal(expected, PowerStateTranslator.TranslateTargetSleepState(target));
    }

    [Theory]
    [InlineData("15", "Display woke from mouse, keyboard, or input", "")]
    [InlineData("32", "Display state changed by an app or driver", "")]
    [InlineData("35", "Screen locked", "")]
    [InlineData("36", "Screen unlocked", "")]
    [InlineData("50", "Display turned off (idle)", "")]
    [InlineData("20", "Display or session state changed", "Details in Technical Details")]
    public void TranslateKernelPower566_Maps_Numeric_Codes_And_Unmapped_Fallback(
        string xmlReason,
        string expectedSummary,
        string expectedDetails)
    {
        var result = PowerStateTranslator.TranslateKernelPower566(xmlReason, null);
        Assert.Equal(expectedSummary, result.Summary);
        Assert.Equal(expectedDetails, result.Details);
    }

    [Fact]
    public void TranslateKernelPower566_Prefers_Named_Description_Token_Over_Numeric_Xml()
    {
        var result = PowerStateTranslator.TranslateKernelPower566(
            "35",
            "The system session has transitioned from 1 to 3 with Reason SessionUnlock.");

        Assert.Equal("Screen unlocked", result.Summary);
        Assert.Equal(string.Empty, result.Details);
        Assert.Equal("SessionUnlock", result.NormalizedReasonName);
    }

    [Fact]
    public void TranslateShutdownEvent_Strips_Generic_Unplanned_And_Hex_Noise()
    {
        var startMenu = PowerStateTranslator.TranslateShutdownEvent(
            "Start Menu",
            @"C:\Windows\explorer.exe",
            "Other (Unplanned) (0x0)",
            "power off");
        Assert.Equal("Shut down from Start Menu", startMenu.Summary);
        Assert.Equal(string.Empty, startMenu.Details);

        var windowsUpdate = PowerStateTranslator.TranslateShutdownEvent(
            "Windows Update",
            @"C:\Windows\servicing\TrustedInstaller.exe",
            "Operating System: Service Pack (Planned) (0x80020010)",
            "restart");
        Assert.Equal("Restarted for Windows Update", windowsUpdate.Summary);
        Assert.DoesNotContain("0x80020010", windowsUpdate.Details);
        Assert.Contains("Service Pack", windowsUpdate.Details);

        var genericProc = PowerStateTranslator.TranslateShutdownEvent(
            "SetupHelper",
            @"C:\Tools\SetupHelper.exe",
            "No title for this reason could be found",
            "restart");
        Assert.Equal("PC restarted (by SetupHelper)", genericProc.Summary);
        Assert.Equal(string.Empty, genericProc.Details);
    }

    [Theory]
    [InlineData("Device - Generic Ethernet Controller", null, "Network / Wake-on-LAN")]
    [InlineData("Device - Wi-Fi Adapter", null, "Network / Wake-on-LAN")]
    [InlineData("Device - USB Root Hub (USB 3.0) eXtensible Host Controller - 1.20 (Microsoft)", null, "USB device (USB Root Hub (USB 3.0) Host Controller)")]
    [InlineData("Device - HID-compliant mouse", null, "Mouse or keyboard")]
    [InlineData("Power Button", null, "Power button")]
    [InlineData("Device -ACPI Wake Alarm Timer", null, "Scheduled wake timer")]
    [InlineData("Unknown", "6", "Network / Wake-on-LAN")]
    [InlineData("Unknown", "1", "Power button")]
    public void TranslateWakeSource_Translates_Generic_Hardware_Without_Personal_Strings(
        string? rawSource,
        string? wakeTypeCode,
        string expected)
    {
        Assert.Equal(expected, PowerStateTranslator.TranslateWakeSource(rawSource, wakeTypeCode));
    }
}
