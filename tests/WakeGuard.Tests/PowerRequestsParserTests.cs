using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;

namespace WakeGuard.Tests;

public sealed class PowerRequestsParserTests
{
    private readonly PowerRequestsParser _parser = new();

    [Fact]
    public void Parses_SampleA_Accurately()
    {
        var results = _parser.Parse(SampleFixtures.SampleA);

        Assert.Equal(3, results.Count);

        Assert.Equal(PowerRequestCategory.Display, results[0].Category);
        Assert.Equal(CallerType.Process, results[0].CallerType);
        Assert.Equal(@"\Device\HarddiskVolume3\Users\Example\AppData\Local\Programs\antigravity\Antigravity.exe", results[0].RawCallerName);
        Assert.Equal("Electron", results[0].Reason);

        Assert.Equal(PowerRequestCategory.AwayMode, results[1].Category);
        Assert.Equal(CallerType.Process, results[1].CallerType);
        Assert.Equal(@"\Device\HarddiskVolume3\Program Files\LGHUB\lghub_agent.exe", results[1].RawCallerName);
        Assert.Equal("G HUB is shutting down", results[1].Reason);

        Assert.Equal(PowerRequestCategory.Execution, results[2].Category);
        Assert.Equal(CallerType.Process, results[2].CallerType);
        Assert.Equal(@"\Device\HarddiskVolume3\Program Files\LGHUB\lghub_agent.exe", results[2].RawCallerName);
        Assert.Equal("G HUB is shutting down", results[2].Reason);
    }

    [Fact]
    public void Parses_SampleB_WithDriverAndProcessInSameSection()
    {
        var results = _parser.Parse(SampleFixtures.SampleB);

        Assert.Equal(3, results.Count);

        Assert.Equal(PowerRequestCategory.System, results[0].Category);
        Assert.Equal(CallerType.Driver, results[0].CallerType);
        Assert.Equal(@"NVIDIA High Definition Audio (HDAUDIO\FUNC_01&VEN_10DE&DEV_0001&SUBSYS_00000000&REV_1000\0&0000000&0&0001)", results[0].RawCallerName);
        Assert.Equal("An audio stream is currently in use.", results[0].Reason);

        Assert.Equal(PowerRequestCategory.System, results[1].Category);
        Assert.Equal(CallerType.Process, results[1].CallerType);
        Assert.Equal(@"\Device\HarddiskVolume3\Windows\System32\dllhost.exe", results[1].RawCallerName);
        Assert.Equal("A file delete operation is in progress.", results[1].Reason);

        Assert.Equal(PowerRequestCategory.Execution, results[2].Category);
        Assert.Equal(CallerType.Process, results[2].CallerType);
        Assert.Equal(@"\Device\HarddiskVolume3\Windows\System32\dllhost.exe", results[2].RawCallerName);
    }

    [Fact]
    public void Handles_MissingReasonLines_Services_PerfBoost_And_ActiveLockScreen()
    {
        const string input = """
            DISPLAY:
            None.

            SYSTEM:
            [SERVICE] \Device\HarddiskVolume3\Windows\System32\svchost.exe (wuauserv)
            [DRIVER] Realtek (R) Audio & Mic (USB\VID_0BDA&PID_4014(REV_01)\6&1234)
            [PROCESS] \Device\HarddiskVolume3\App\no_reason.exe

            PERFBOOST:
            [PROCESS] \Device\HarddiskVolume3\Games\game.exe
            High performance boost

            ACTIVELOCKSCREEN:
            [PROCESS] \Device\HarddiskVolume3\Windows\System32\LockApp.exe
            """;

        var results = _parser.Parse(input);
        Assert.Equal(5, results.Count);

        Assert.Equal(CallerType.Service, results[0].CallerType);
        Assert.Null(results[0].Reason);

        Assert.Equal(CallerType.Driver, results[1].CallerType);
        Assert.Equal(@"Realtek (R) Audio & Mic (USB\VID_0BDA&PID_4014(REV_01)\6&1234)", results[1].RawCallerName);
        Assert.Null(results[1].Reason);

        Assert.Equal(CallerType.Process, results[2].CallerType);
        Assert.Null(results[2].Reason);

        Assert.Equal(PowerRequestCategory.PerfBoost, results[3].Category);
        Assert.Equal("High performance boost", results[3].Reason);

        Assert.Equal(PowerRequestCategory.ActiveLockScreen, results[4].Category);
        Assert.Null(results[4].Reason);
    }

    [Fact]
    public void Handles_Empty_Or_AllNone_Output()
    {
        Assert.Empty(_parser.Parse(null));
        Assert.Empty(_parser.Parse(string.Empty));
        Assert.Empty(_parser.Parse("DISPLAY:\nNone.\nSYSTEM:\nNone.\n"));
    }
}
