using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class PhaseAStateIsolationAndPortabilityTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ObserveQuietSample_IsInvariantAcrossSensitivityMultipliers()
    {
        var conservativeTracker = new HeuristicBaselineTracker(null, T0);
        var balancedTracker = new HeuristicBaselineTracker(null, T0);
        var responsiveTracker = new HeuristicBaselineTracker(null, T0);
        var cEvents = new List<string>();
        var bEvents = new List<string>();
        var rEvents = new List<string>();

        // Readings sitting above Conservative's 2.2x margin (but identical across profiles)
        for (var i = 1; i <= 25; i++)
        {
            var at = T0.AddMinutes(i * 2);
            conservativeTracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, 15.0, 2.2, 2.0, false, at, cEvents);
            balancedTracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, 15.0, 2.5, 2.0, false, at, bEvents);
            responsiveTracker.ObserveQuietSample(HeuristicBaselineTracker.KeyCpu, 15.0, 2.8, 2.0, false, at, rEvents);
        }

        var cRec = conservativeTracker.GetRecord(HeuristicBaselineTracker.KeyCpu);
        var bRec = balancedTracker.GetRecord(HeuristicBaselineTracker.KeyCpu);
        var rRec = responsiveTracker.GetRecord(HeuristicBaselineTracker.KeyCpu);

        Assert.Equal(bRec.MedianP50, cRec.MedianP50, 6);
        Assert.Equal(bRec.MedianP50, rRec.MedianP50, 6);
        Assert.Equal(bRec.UpperP85, cRec.UpperP85, 6);
        Assert.Equal(bRec.UpperP85, rRec.UpperP85, 6);
        Assert.Equal(bRec.IsPruned, cRec.IsPruned);
        Assert.Equal(bRec.IsPruned, rRec.IsPruned);
        Assert.Equal(bRec.ReliabilityWeight, cRec.ReliabilityWeight, 6);
        Assert.Equal(bRec.ReliabilityWeight, rRec.ReliabilityWeight, 6);
    }

    [Fact]
    public void LegacyInternalContextSignals_FoldLosslesslyIntoUnifiedAcAndBatteryStores()
    {
        var legacy = new HeuristicBaselineState
        {
            SchemaVersion = 2,
            Signals = new Dictionary<string, SignalBaselineRecord>(StringComparer.OrdinalIgnoreCase),
            BatterySignals = new Dictionary<string, SignalBaselineRecord>(StringComparer.OrdinalIgnoreCase),
            ContextSignals = new Dictionary<string, SignalBaselineRecord>(StringComparer.OrdinalIgnoreCase)
            {
                ["Ac:Internal:Cpu"] = new SignalBaselineRecord
                {
                    SignalKey = HeuristicBaselineTracker.KeyCpu,
                    MedianP50 = 4.2,
                    UpperP85 = 8.4,
                    MadSpread = 1.1,
                    QuietSampleMinutes = 42.0
                },
                ["Battery:Internal:Gpu"] = new SignalBaselineRecord
                {
                    SignalKey = HeuristicBaselineTracker.KeyGpu,
                    MedianP50 = 1.8,
                    UpperP85 = 5.2,
                    MadSpread = 0.7,
                    QuietSampleMinutes = 31.0
                }
            }
        };

        var tracker = new HeuristicBaselineTracker(legacy, T0);
        var acCpu = tracker.GetRecord(HeuristicBaselineTracker.KeyCpu, BaselinePowerContext.Ac, PhysicalDisplayContext.ExternalMonitorConnected);
        var batGpu = tracker.GetRecord(HeuristicBaselineTracker.KeyGpu, BaselinePowerContext.Battery, PhysicalDisplayContext.ExternalMonitorConnected);

        Assert.Equal(4.2, acCpu.MedianP50, 3);
        Assert.Equal(42.0, acCpu.QuietSampleMinutes, 3);
        Assert.Equal(1.8, batGpu.MedianP50, 3);
        Assert.Equal(31.0, batGpu.QuietSampleMinutes, 3);
    }

    [Fact]
    public void UserLearnedProfileStore_RecoversFromBak_CreatesCorruptCopy_AndHandlesNonFiniteJson()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wg_phaseA_bak_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var profilePath = Path.Combine(dir, "learned-profile.json");
        var logs = new List<string>();
        try
        {
            var store = new UserLearnedProfileStore(profilePath, (msg, _) => logs.Add(msg));

            var v1 = new HeuristicBaselineTracker(null, T0);
            v1.GetRecord(HeuristicBaselineTracker.KeyCpu).MedianP50 = 6.5;
            v1.GetRecord(HeuristicBaselineTracker.KeyCpu).QuietSampleMinutes = 25.0;
            store.Save(v1.State, T0);

            // Second save populates .bak with v1
            v1.GetRecord(HeuristicBaselineTracker.KeyCpu).MedianP50 = 7.2;
            store.Save(v1.State, T0.AddMinutes(5));
            Assert.True(File.Exists(store.BackupFilePath));

            // Corrupt primary file
            File.WriteAllText(profilePath, "{ invalid json !!!");

            var recovered = store.Load(T0.AddMinutes(10));
            Assert.NotNull(recovered);
            Assert.Equal(6.5, recovered!.Signals[HeuristicBaselineTracker.KeyCpu].MedianP50, 3);
            Assert.True(File.Exists(store.CorruptBackupFilePath));
            Assert.NotEmpty(logs);

            // Named floating-point literal NaN must sanitize cleanly rather than wiping baseline
            File.WriteAllText(profilePath, """
                {
                  "SchemaVersion": 2,
                  "Signals": {
                    "Cpu": { "SignalKey": "Cpu", "MedianP50": "NaN", "UpperP85": 7.0, "MadSpread": 1.0, "QuietSampleMinutes": 20.0 }
                  }
                }
                """);
            var sanitized = store.Load(T0.AddMinutes(15));
            Assert.NotNull(sanitized);
            Assert.True(double.IsFinite(sanitized!.Signals["Cpu"].MedianP50));
            Assert.Equal(20.0, sanitized.Signals["Cpu"].QuietSampleMinutes, 3);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void LearnedProfileImport_PreservesLocalOutcomes_WhileFullStateRestoreReplacesThem()
    {
        using var srcDb = new TempDatabaseFixture();
        using var dstDb = new TempDatabaseFixture();
        var dir = Path.Combine(Path.GetTempPath(), $"wg_phaseA_export_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var srcProfile = new UserLearnedProfileStore(Path.Combine(dir, "src.json"));
            var dstProfile = new UserLearnedProfileStore(Path.Combine(dir, "dst.json"));
            var srcConfig = new SleepControlConfigStore(srcDb.Store, srcProfile);
            var dstConfig = new SleepControlConfigStore(dstDb.Store, dstProfile);

            var srcTracker = new HeuristicBaselineTracker(null, T0);
            srcTracker.GetRecord(HeuristicBaselineTracker.KeyCpu).MedianP50 = 5.5;
            srcTracker.RecordSleepTriggered(T0);
            srcTracker.RecordSleepTriggered(T0);
            srcTracker.RecordPrematureSleep(T0);
            srcConfig.SaveHeuristicBaseline(srcTracker.State, T0);

            var dstTracker = new HeuristicBaselineTracker(null, T0);
            dstTracker.RecordSleepTriggered(T0);
            dstTracker.RecordAwakeWhileAway(T0, 18.0);
            dstConfig.SaveHeuristicBaseline(dstTracker.State, T0);

            // 1. Portable Import Learned Profile strips outcomes from export and preserves local RecentDailyOutcomes
            var portableJson = srcConfig.ExportLearnedProfileJson(srcTracker.State, T0);
            var portableImported = dstConfig.ImportLearnedProfileJson(portableJson, T0.AddMinutes(1));
            Assert.Equal(5.5, portableImported.Baseline.Signals[HeuristicBaselineTracker.KeyCpu].MedianP50, 3);
            var localSummary = new HeuristicBaselineTracker(portableImported.Baseline, T0.AddMinutes(1)).GetSevenDayOutcomeSummary(T0.AddMinutes(1));
            Assert.Equal(1, localSummary.Sleeps);
            Assert.Equal(18.0, localSummary.AwakeWhileAwayMinutes, 2);

            // 2. Full StateExportService restore includes LearnedProfile WITH its RecentDailyOutcomes
            var fullJson = new StateExportService(srcDb.Store, srcConfig).ExportToJson(T0);
            var fullResult = new StateExportService(dstDb.Store, dstConfig).ImportFromJson(fullJson, T0.AddMinutes(2));
            Assert.True(fullResult.LearnedProfileImported);

            var restored = dstConfig.LoadHeuristicBaseline();
            Assert.NotNull(restored);
            var restoredSummary = new HeuristicBaselineTracker(restored, T0.AddMinutes(2)).GetSevenDayOutcomeSummary(T0.AddMinutes(2));
            Assert.Equal(2, restoredSummary.Sleeps);
            Assert.Equal(1, restoredSummary.PrematureSleeps);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void GetSevenDayOutcomeSummary_UsesLocalCalendarDate()
    {
        // Construct a timestamp whose local calendar date differs from UTC (safe across all zones)
        var tz = TimeZoneInfo.FindSystemTimeZoneById(TimeZoneInfo.Local.Id);
        var localNoon = new DateTimeOffset(2026, 12, 16, 12, 0, 0, tz.GetUtcOffset(new DateTime(2026, 12, 16, 12, 0, 0)));
        var tracker = new HeuristicBaselineTracker(null, localNoon);
        tracker.RecordSleepTriggered(localNoon);

        var expectedKey = localNoon.ToLocalTime().Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains(tracker.State.RecentDailyOutcomes, b => b.DayKey == expectedKey && b.Sleeps == 1);
    }

    [Fact]
    public void GetLearningConfidence_ShowsGlobalProgressWhenSwitchingToUnvisitedActivity()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        for (var i = 0; i < 10; i++)
        {
            tracker.RecordAway(
                new RecordedAway(T0.AddHours(-20 + i), TimeSpan.FromMinutes(15), AwayContext.Normal, Activities: ActivityFlags.Normal),
                T0.AddHours(-20 + i).AddMinutes(15));
        }

        var gamingConf = tracker.GetLearningConfidence(ActivityFlags.Gaming, T0);
        Assert.Equal(0, gamingConf.LocalBreakCount);
        Assert.Equal(10, gamingConf.TotalLearnedBreakCount);
        Assert.Contains("10 total breaks", gamingConf.Label, StringComparison.Ordinal);
        Assert.DoesNotContain("Still learning (0/8 local breaks)", gamingConf.Label, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalizationParsers_HandleGermanFrenchSpanishJapaneseAndUnknownTags()
    {
        var reqParser = new PowerRequestsParser();

        const string germanRequests = """
            DISPLAY:
            Keine.

            SYSTEM:
            [PROZESS] \Device\HarddiskVolume3\Apps\player.exe
            Audiostream aktiv.
            [TREIBER] Realtek High Definition Audio (HDAUDIO\FUNC_01)
            Audio stream in use.
            """;
        var de = reqParser.Parse(germanRequests);
        Assert.Equal(2, de.Count);
        Assert.Equal(CallerType.Process, de[0].CallerType);
        Assert.Equal(CallerType.Driver, de[1].CallerType);

        const string japaneseRequests = """
            DISPLAY:
            なし。

            SYSTEM:
            [プロセス] C:\Apps\work.exe
            Working
            """;
        var jp = reqParser.Parse(japaneseRequests);
        Assert.Single(jp);
        Assert.Equal(CallerType.Process, jp[0].CallerType);

        const string unknownTagRequests = """
            SYSTEM:
            [PROSES] \Device\HarddiskVolume3\Apps\custom.exe
            Active
            [PEMACU] Realtek Audio (USB\VID_1234&PID_5678)
            Audio
            """;
        var unk = reqParser.Parse(unknownTagRequests);
        Assert.Equal(2, unk.Count);
        Assert.Equal(CallerType.Process, unk[0].CallerType);
        Assert.Equal(CallerType.Driver, unk[1].CallerType);

        const string localizedPowerCfgL = """
            GUID des Energieschemas: 381b4222-f694-41f0-9685-ff5bb260df2e  (Ausbalanciert) *
            GUID des Energieschemas: a1841308-3541-4fab-bc81-f71556f20b4a  (Energiesparmodus)
            """;
        var plans = WindowsPowerSettingsInspector.ParsePowerPlanList(localizedPowerCfgL);
        Assert.Equal(2, plans.Count);
        Assert.Equal(PowerBroadcastConstants.SchemeBalanced, plans[0].PlanGuid);
        Assert.True(plans[0].IsActive);
        Assert.Equal(PowerBroadcastConstants.SchemePowerSaver, plans[1].PlanGuid);

        var resolverMap = PowerPlanNameResolver.ParsePowerCfgListOutput(localizedPowerCfgL);
        Assert.Equal("Energiesparmodus", resolverMap[PowerBroadcastConstants.SchemePowerSaver]);

        Assert.Empty(WindowsPowerSettingsInspector.ParseWakeArmedDevices("KEINE\r\n"));
        Assert.Empty(WindowsPowerSettingsInspector.ParseWakeArmedDevices("AUCUN\r\n"));
        Assert.Empty(WindowsPowerSettingsInspector.ParseWakeArmedDevices("NINGUNO\r\n"));
        Assert.Empty(WindowsPowerSettingsInspector.ParseWakeArmedDevices("なし\r\n"));
    }

    [Fact]
    public void UserLearnedProfileStore_GetDefaultProfilePath_AcceptsExplicitRoots()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"wg_phaseA_roots_{Guid.NewGuid():N}");
        var progData = Path.Combine(tempRoot, "ProgramData");
        var localApp = Path.Combine(tempRoot, "LocalAppData");
        try
        {
            var resolved = UserLearnedProfileStore.GetDefaultProfilePath("S-1-5-21-9999", progData, localApp);
            Assert.StartsWith(progData, resolved, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(Path.Combine("WakeGuard", "Profiles", "S-1-5-21-9999", "learned-profile.json"), resolved);
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public void StateExportService_ImportingLegacyV111ExportWithSqliteBaselineBlob_MigratesAndOverwritesSeededProfile()
    {
        using var dstDb = new TempDatabaseFixture();
        var dir = Path.Combine(Path.GetTempPath(), $"wg_phaseA_legacy_import_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var dstProfile = new UserLearnedProfileStore(Path.Combine(dir, "learned-profile.json"));
            var dstConfig = new SleepControlConfigStore(dstDb.Store, dstProfile);

            // Simulate v1.2.0 having already written a fresh empty profile on startup
            var seeded = new HeuristicBaselineTracker(null, T0);
            dstConfig.SaveHeuristicBaseline(seeded.State, T0);

            var legacyBaselineJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                SchemaVersion = 1,
                Signals = new Dictionary<string, object>
                {
                    ["Cpu"] = new
                    {
                        SignalKey = "Cpu",
                        MedianP50 = 4.5,
                        UpperP85 = 8.0,
                        MadSpread = 1.2,
                        QuietSampleMinutes = 420.0
                    }
                }
            });

            var legacyExportJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                SchemaVersion = 1,
                ExportedUtc = T0,
                Entities = Array.Empty<object>(),
                ManagedSettings = Array.Empty<object>(),
                ExternalNotes = Array.Empty<object>(),
                AppSettings = new Dictionary<string, string>
                {
                    [SleepControlConfigStore.HeuristicBaselineKey] = legacyBaselineJson
                }
            });

            var result = new StateExportService(dstDb.Store, dstConfig).ImportFromJson(legacyExportJson, T0.AddMinutes(5));
            Assert.True(result.LearnedProfileImported);

            var loaded = dstConfig.LoadHeuristicBaseline();
            Assert.NotNull(loaded);
            Assert.Equal(420.0, loaded!.Signals[HeuristicBaselineTracker.KeyCpu].QuietSampleMinutes, 3);
            Assert.Equal(4.5, loaded.Signals[HeuristicBaselineTracker.KeyCpu].MedianP50, 3);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
