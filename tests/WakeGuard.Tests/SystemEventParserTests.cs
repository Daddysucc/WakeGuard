using WakeGuard.Core.Events;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;

namespace WakeGuard.Tests;

public sealed class SystemEventParserTests
{
    private static readonly DateTimeOffset Ts = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("0", 0, "Power button or lid")]
    [InlineData("4", 4, "Requested by an app")]
    [InlineData("7", 7, "Idle timeout")]
    [InlineData("42", 42, "Automatic system sleep")]
    public void Parses_KernelPower_42_Reasons(string xmlReason, int expectedCode, string expectedText)
    {
        var xml = $"""
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <EventData>
                <Data Name="TargetState">4</Data>
                <Data Name="Reason">{xmlReason}</Data>
              </EventData>
            </Event>
            """;

        var parsed = SystemEventParser.Parse(new RawSystemEvent(
            SystemEventParser.ProviderKernelPower, 42, Ts, "The system is entering sleep.", xml));

        Assert.NotNull(parsed);
        Assert.Equal(TimelineCategory.SleepResume, parsed!.Category);
        Assert.Equal(expectedCode, parsed.ReasonCode);
        Assert.Equal(expectedText, parsed.ReasonText);
        Assert.Contains(expectedText, parsed.Summary);
    }

    [Fact]
    public void Parses_PowerTroubleshooter_1_SleepTime_WakeTime_And_Friendly_WakeSource()
    {
        const string xml = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <EventData>
                <Data Name="SleepTime">2026-12-07T21:59:00.0000000Z</Data>
                <Data Name="WakeTime">2026-12-08T01:33:00.0000000Z</Data>
                <Data Name="WakeSourceType">5</Data>
                <Data Name="WakeSourceText">Device -AMD USB 3.10 eXtensible Host Controller - 1.20 (Microsoft)</Data>
              </EventData>
            </Event>
            """;

        var fromXml = SystemEventParser.Parse(new RawSystemEvent(
            SystemEventParser.ProviderPowerTroubleshooter, 1, Ts, null, xml));
        Assert.NotNull(fromXml);
        Assert.Equal("USB device (AMD USB 3.10 Host Controller)", fromXml!.WakeSource);
        Assert.Equal("Woken by USB device (AMD USB 3.10 Host Controller)", fromXml.Summary);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 21, 59, 0, TimeSpan.Zero), fromXml.SleepStartUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 1, 33, 0, TimeSpan.Zero), fromXml.WakeEndUtc);
        Assert.Equal("Slept 3h 34m", fromXml.Details);

        Assert.Equal("Network / Wake-on-LAN", SystemEventParser.TranslateWakeSource("Realtek Gaming 2.5GbE Family Controller"));
        Assert.Equal("Power button", SystemEventParser.TranslateWakeSource("Power Button"));
        Assert.Equal("Scheduled wake timer", SystemEventParser.TranslateWakeSource("Timer - Windows Update"));
    }

    [Theory]
    [InlineData("SessionUnlock", "Screen unlocked")]
    [InlineData("SessionLock", "Screen locked")]
    [InlineData("InputHid", "Display woke from mouse, keyboard, or input")]
    [InlineData("PowerButton", "Display toggled by power button")]
    [InlineData("IdleTimeout", "Display turned off (idle)")]
    public void Parses_KernelPower_566_Tokens_In_Plain_English_Without_BootId_Noise(string reasonToken, string expectedSummary)
    {
        var xml = $"""
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <EventData>
                <Data Name="Reason">{reasonToken}</Data>
                <Data Name="BootId">99</Data>
              </EventData>
            </Event>
            """;

        var parsed = SystemEventParser.Parse(new RawSystemEvent(
            SystemEventParser.ProviderKernelPower, 566, Ts, "The system session has transitioned from 3 to 4 with Reason SessionUnlock.", xml));

        Assert.NotNull(parsed);
        Assert.Equal(TimelineCategory.DisplayTransition, parsed!.Category);
        Assert.Equal(expectedSummary, parsed.Summary);
        Assert.DoesNotContain("BootId", parsed.Details);
        Assert.DoesNotContain("transitioned", parsed.Details);
        Assert.Equal("99", parsed.BootId);
    }

    [Fact]
    public void Parses_KernelPower_566_Extracts_Named_Token_From_Description_And_Hides_Raw_Unmapped_Code()
    {
        var numericXml = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <EventData>
                <Data Name="Reason">15</Data>
              </EventData>
            </Event>
            """;

        var fromDescription = SystemEventParser.Parse(new RawSystemEvent(
            SystemEventParser.ProviderKernelPower, 566, Ts,
            "The system session has transitioned from 1 to 3 with Reason InputHid.", numericXml));

        Assert.NotNull(fromDescription);
        Assert.Equal("Display woke from mouse, keyboard, or input", fromDescription!.Summary);
        Assert.DoesNotContain("from 1 to 3", fromDescription.Details);

        var unmappedXml = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <EventData>
                <Data Name="Reason">20</Data>
              </EventData>
            </Event>
            """;

        var unmapped = SystemEventParser.Parse(new RawSystemEvent(
            SystemEventParser.ProviderKernelPower, 566, Ts,
            "The system session has transitioned from 1 to 3 with Reason 20.", unmappedXml));

        Assert.NotNull(unmapped);
        Assert.Equal("Display or session state changed", unmapped!.Summary);
        Assert.DoesNotContain("Code 20", unmapped.Summary);
        Assert.DoesNotContain("Code 20", unmapped.Details);
        Assert.DoesNotContain("from 1 to 3", unmapped.Summary);
        Assert.DoesNotContain("from 1 to 3", unmapped.Details);
    }

    [Fact]
    public void Parses_UserModePowerService_12_CustomGuid_And_ProcessLasso_FriendlyName()
    {
        var customGuid = new Guid("f90cd050-4abd-4150-8e0f-b0f91f41f82c");
        const string powerCfgListSample = """
            Existing Power Schemes (* Active)
            -----------------------------------
            Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)
            Power Scheme GUID: f90cd050-4abd-4150-8e0f-b0f91f41f82c  (Bitsum Highest Performance) *
            """;

        var parsedMap = PowerPlanNameResolver.ParsePowerCfgListOutput(powerCfgListSample);
        Assert.Equal("Bitsum Highest Performance", parsedMap[customGuid]);

        var xml = $"""
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <EventData>
                <Data Name="ProcessPath">C:\Program Files\Process Lasso\ProcessGovernor.exe</Data>
                <Data Name="SchemeGuid">{customGuid:B}</Data>
              </EventData>
            </Event>
            """;

        var parsed = SystemEventParser.Parse(
            new RawSystemEvent(SystemEventParser.ProviderUserModePowerService, 12, Ts, null, xml),
            g => parsedMap.TryGetValue(g, out var n) ? n : null);

        Assert.NotNull(parsed);
        Assert.Equal(TimelineCategory.PlanChanged, parsed!.Category);
        Assert.Equal("Process Lasso", parsed.ActorProcess);
        Assert.Equal("Bitsum Highest Performance", parsed.TargetPlanName);
        Assert.Equal("Process Lasso switched power plan to Bitsum Highest Performance", parsed.Summary);
        Assert.Equal(@"C:\Program Files\Process Lasso\ProcessGovernor.exe", parsed.FullActorPath);
    }

    [Fact]
    public void Parses_KernelGeneral_12_13_And_User32_1074_StartMenu_Cleanly()
    {
        var boot = SystemEventParser.Parse(new RawSystemEvent(
            SystemEventParser.ProviderKernelGeneral, 12, Ts, "Started", null));
        Assert.Equal(TimelineCategory.BootShutdown, boot!.Category);
        Assert.Equal("PC started up", boot.Summary);

        var shutdown = SystemEventParser.Parse(new RawSystemEvent(
            SystemEventParser.ProviderKernelGeneral, 13, Ts, "Shutting down", null));
        Assert.Equal(TimelineCategory.BootShutdown, shutdown!.Category);
        Assert.Equal("PC shut down", shutdown.Summary);

        const string xmlStartMenuShutdown = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <EventData>
                <Data Name="param1">C:\Windows\SystemApps\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\StartMenuExperienceHost.exe</Data>
                <Data Name="param3">Other (Unplanned)</Data>
                <Data Name="param5">power off</Data>
              </EventData>
            </Event>
            """;
        var u1074 = SystemEventParser.Parse(new RawSystemEvent(
            SystemEventParser.ProviderUser32, 1074, Ts, "Reason Code: 0x0", xmlStartMenuShutdown));
        Assert.Equal("Shut down from Start Menu", u1074!.Summary);
        Assert.DoesNotContain("Other (Unplanned)", u1074.Details);
        Assert.DoesNotContain("0x0", u1074.Details);
    }

    [Fact]
    public void BuildXPathQuery_Scopes_To_Utc_Bounds_And_Target_Providers()
    {
        var start = new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);
        var end = start.AddDays(1);

        var xpath = WindowsEventLogReader.BuildXPathQuery(start, end);
        Assert.Contains("2026-12-07T08:00:00.000Z", xpath);
        Assert.Contains("2026-12-08T08:00:00.000Z", xpath);
        Assert.Contains("Microsoft-Windows-Kernel-Power", xpath);
        Assert.Contains("Microsoft-Windows-UserModePowerService", xpath);
        Assert.Contains("User32", xpath);
    }
}
