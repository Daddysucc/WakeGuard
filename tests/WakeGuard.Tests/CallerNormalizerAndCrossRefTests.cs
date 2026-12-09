using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class CallerNormalizerAndCrossRefTests
{
    private readonly CallerNormalizer _normalizer = new(new FakeDosDevicePathResolver());

    [Fact]
    public void Normalizes_NtProcessPath_To_BareExe_And_Resolves_Win32Path()
    {
        var fromNt = _normalizer.Normalize(
            CallerType.Process,
            @"\Device\HarddiskVolume3\Users\Example\AppData\Local\Programs\antigravity\Antigravity.exe");
        var fromBare = _normalizer.Normalize(CallerType.Process, "antigravity.exe");

        Assert.Equal("Antigravity.exe", fromNt.CanonicalName);
        Assert.Equal(fromNt.CanonicalKey, fromBare.CanonicalKey);
        Assert.Equal(@"C:\Users\Example\AppData\Local\Programs\antigravity\Antigravity.exe", fromNt.ResolvedWin32Path);
        Assert.Null(fromBare.ResolvedWin32Path);
    }

    [Fact]
    public void Aggregates_Drivers_By_FriendlyName_Preserving_Nested_Parentheses()
    {
        var drv1 = _normalizer.Normalize(
            CallerType.Driver,
            @"Realtek (R) Audio & Mic (HDAUDIO\FUNC_01&VEN_10EC(REV_1)\4&1111)");
        var drv2 = _normalizer.Normalize(
            CallerType.Driver,
            @"Realtek (R) Audio & Mic (HDAUDIO\FUNC_01&VEN_10EC(REV_1)\4&2222)");

        Assert.Equal("Realtek (R) Audio & Mic", drv1.CanonicalName);
        Assert.Equal(drv1.CanonicalKey, drv2.CanonicalKey);
        Assert.Equal(@"HDAUDIO\FUNC_01&VEN_10EC(REV_1)\4&1111", drv1.HardwareInstanceId);
        Assert.Equal(@"HDAUDIO\FUNC_01&VEN_10EC(REV_1)\4&2222", drv2.HardwareInstanceId);
    }

    [Fact]
    public void CrossReferencer_Classifies_SampleA_SampleB_Against_SampleC()
    {
        var reqParser = new PowerRequestsParser();
        var ovParser = new PowerOverridesParser();
        var crossRef = new RequestCrossReferencer(_normalizer);

        var overrides = ovParser.Parse(SampleFixtures.SampleC);

        var evalA = crossRef.Evaluate(reqParser.Parse(SampleFixtures.SampleA), overrides);
        Assert.All(evalA, e => Assert.Equal(RequestClassification.Ignored, e.Classification));

        var evalB = crossRef.Evaluate(reqParser.Parse(SampleFixtures.SampleB), overrides);
        Assert.Equal(RequestClassification.Ignored, evalB[0].Classification);  // NVIDIA audio overridden for SYSTEM
        Assert.Equal(RequestClassification.Blocking, evalB[1].Classification); // dllhost SYSTEM blocking
        Assert.Equal(RequestClassification.Blocking, evalB[2].Classification); // dllhost EXECUTION blocking
    }

    [Fact]
    public void CrossReferencer_Marks_Driver_With_New_HardwareId_As_Blocking_And_NonOverridable_As_Blocking()
    {
        var crossRef = new RequestCrossReferencer(_normalizer);

        var requests = new List<ParsedPowerRequest>
        {
            new(PowerRequestCategory.System, CallerType.Driver,
                @"NVIDIA High Definition Audio (HDAUDIO\FUNC_01&VEN_10DE&DEV_00A5\5&NEW_ID)",
                "Audio stream"),
            new(PowerRequestCategory.PerfBoost, CallerType.Process,
                @"\Device\HarddiskVolume3\Apps\Antigravity.exe",
                "Boost")
        };

        var overrides = new List<ParsedPowerOverride>
        {
            new(CallerType.Driver,
                @"NVIDIA High Definition Audio (HDAUDIO\FUNC_01&VEN_10DE&DEV_00A5\5&OLD_ID)",
                PowerRequestTypeFlags.System),
            new(CallerType.Process, "Antigravity.exe", PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System | PowerRequestTypeFlags.PerfBoost)
        };

        var evaluated = crossRef.Evaluate(requests, overrides);
        Assert.Equal(RequestClassification.Blocking, evaluated[0].Classification);
        Assert.Equal(RequestClassification.Blocking, evaluated[1].Classification);
    }
}
