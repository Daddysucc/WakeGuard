using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;

namespace WakeGuard.Tests;

public sealed class PowerOverridesParserTests
{
    private readonly PowerOverridesParser _parser = new();

    [Fact]
    public void Parses_SampleC_Including_Execution_And_Driver_Parentheses()
    {
        var overrides = _parser.Parse(SampleFixtures.SampleC);

        Assert.Equal(3, overrides.Count);

        Assert.Equal(CallerType.Process, overrides[0].CallerType);
        Assert.Equal("Antigravity.exe", overrides[0].RawCallerName);
        Assert.Equal(PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System, overrides[0].RequestTypes);

        Assert.Equal(CallerType.Process, overrides[1].CallerType);
        Assert.Equal("lghub_agent.exe", overrides[1].RawCallerName);
        Assert.Equal(
            PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode | PowerRequestTypeFlags.Execution,
            overrides[1].RequestTypes);

        Assert.Equal(CallerType.Driver, overrides[2].CallerType);
        Assert.Equal(
            @"NVIDIA High Definition Audio (HDAUDIO\FUNC_01&VEN_10DE&DEV_0001&SUBSYS_00000000&REV_1000\0&0000000&0&0001)",
            overrides[2].RawCallerName);
        Assert.Equal(PowerRequestTypeFlags.System, overrides[2].RequestTypes);
    }

    [Fact]
    public void Parses_Driver_With_Spaces_Ampersand_And_Nested_Parentheses()
    {
        const string input = """
            [SERVICE]
            wuauserv SYSTEM EXECUTION

            [DRIVER]
            Realtek (R) Audio & DSP (HDAUDIO\FUNC_01&VEN_10EC(REV_2)\4&abc&0&0001) DISPLAY SYSTEM AWAYMODE
            """;

        var overrides = _parser.Parse(input);
        Assert.Equal(2, overrides.Count);

        Assert.Equal(CallerType.Service, overrides[0].CallerType);
        Assert.Equal("wuauserv", overrides[0].RawCallerName);
        Assert.Equal(PowerRequestTypeFlags.System | PowerRequestTypeFlags.Execution, overrides[0].RequestTypes);

        Assert.Equal(CallerType.Driver, overrides[1].CallerType);
        Assert.Equal(@"Realtek (R) Audio & DSP (HDAUDIO\FUNC_01&VEN_10EC(REV_2)\4&abc&0&0001)", overrides[1].RawCallerName);
        Assert.Equal(
            PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode,
            overrides[1].RequestTypes);
    }

    [Fact]
    public void RegistryBitmask_And_CrossChecker_Detect_Discrepancies()
    {
        Assert.Equal(
            PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode | PowerRequestTypeFlags.Execution,
            WindowsOverrideRegistryReader.DecodeRegistryBitmask(0x0F));
        Assert.Equal(PowerRequestTypeFlags.System | PowerRequestTypeFlags.Execution,
            WindowsOverrideRegistryReader.DecodeRegistryBitmask(0x0A));

        var cfg = _parser.Parse(SampleFixtures.SampleC);
        var regReader = new FakeOverrideRegistryReader();
        regReader.Overrides.AddRange([
            new ParsedPowerOverride(CallerType.Process, "Antigravity.exe", PowerRequestTypeFlags.Display), // mismatch
            new ParsedPowerOverride(CallerType.Process, "lghub_agent.exe", PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode | PowerRequestTypeFlags.Execution),
            new ParsedPowerOverride(CallerType.Service, "extra_reg_svc", PowerRequestTypeFlags.System) // only in registry
        ]);

        var check = OverrideCrossChecker.Compare(cfg, regReader.ReadOverrides());
        Assert.False(check.IsConsistent);
        Assert.Contains(check.Discrepancies, d => d.RawCallerName == "Antigravity.exe" && d.Kind == OverrideDiscrepancyKind.FlagMismatch);
        Assert.Contains(check.Discrepancies, d => d.CallerType == CallerType.Driver && d.Kind == OverrideDiscrepancyKind.OnlyInPowerCfg);
        Assert.Contains(check.Discrepancies, d => d.RawCallerName == "extra_reg_svc" && d.Kind == OverrideDiscrepancyKind.OnlyInRegistry);
    }
}
