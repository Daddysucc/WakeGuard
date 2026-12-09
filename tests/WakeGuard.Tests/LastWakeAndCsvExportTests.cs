using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class LastWakeAndCsvExportTests : IDisposable
{
    private readonly TempDatabaseFixture _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void LastWakeParser_Parses_PowerCfg_WakeSource_And_ZeroCount()
    {
        const string wolSample = """
            Wake History Count - 1
            Wake History [0]
              Wake Source Count - 1
              Wake Source [0]
                Type: Device
                Instance Path: PCI\VEN_10EC&DEV_0001&SUBSYS_00000000&REV_01\0&00000000&0&0000
                Friendly Name: Realtek Gaming 2.5GbE Family Controller
                Description: Realtek Gaming 2.5GbE Family Controller
                Manufacturer: Realtek
            """;

        var parsed = LastWakeParser.ParsePowerCfgLastWake(wolSample);
        Assert.Equal("Realtek Gaming 2.5GbE Family Controller", parsed.WakeSource);
        Assert.Contains("Device", parsed.Details);

        const string emptySample = """
            Wake History Count - 0
            Wake Source Count - 0
            """;
        var noneParsed = LastWakeParser.ParsePowerCfgLastWake(emptySample);
        Assert.Equal("None recorded", noneParsed.WakeSource);
    }

    [Fact]
    public void CsvExporter_Escapes_Commas_And_Quotes_Properly()
    {
        var now = new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero);
        var entities = new[]
        {
            new RequestEntity
            {
                CallerType = CallerType.Process,
                CanonicalName = "Antigravity.exe",
                Status = EntityStatus.Blocked,
                DesiredOverrideTypes = PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System,
                LastViolationUtc = now,
                TotalViolationCount = 2,
                UserNote = "Contains, comma and \"quotes\""
            }
        };

        var csv = CsvExporter.ExportEntities(entities);
        Assert.Contains("\"DISPLAY,SYSTEM\"", csv);
        Assert.Contains("\"Contains, comma and \"\"quotes\"\"\"", csv);
    }

    [Fact]
    public async Task AddManualOverride_And_UpdateEntityNote_Work_EndToEnd()
    {
        var now = new DateTimeOffset(2026, 12, 7, 18, 30, 0, TimeSpan.Zero);
        var runner = new FakeProcessRunner();
        var normalizer = new CallerNormalizer(new FakeDosDevicePathResolver());
        var svc = new OverrideManagementService(_db.Store, runner, new PowerOverridesParser(), normalizer);

        var res = await svc.AddManualOverrideAsync(
            CallerType.Process,
            "my_app.exe",
            PowerRequestTypeFlags.System | PowerRequestTypeFlags.Execution,
            "Initial note",
            ChangeInitiator.User,
            now);

        Assert.True(res.Succeeded);
        Assert.Equal(EntityStatus.Blocked, res.Entity!.Status);
        Assert.Equal("Initial note", res.Entity.UserNote);

        _db.Store.UpdateEntityNote(res.Entity.Id, "Updated note", now.AddMinutes(1));
        var refreshed = _db.Store.GetEntityById(res.Entity.Id)!;
        Assert.Equal("Updated note", refreshed.UserNote);
    }
}
