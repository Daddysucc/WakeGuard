using WakeGuard.Core.Models;
using WakeGuard.Core.Seed;

namespace WakeGuard.Tests;

public sealed class SeedProfileLoaderTests : IDisposable
{
    private readonly string _tempRoot;

    public SeedProfileLoaderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wakeguard-seed-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure
        }
    }

    [Fact]
    public void LoadDefault_Returns_NotFound_When_No_Seed_Files_Exist()
    {
        var loader = new SeedProfileLoader();
        var res = loader.LoadDefault(
            programDataDir: Path.Combine(_tempRoot, "progdata"),
            appBaseDir: Path.Combine(_tempRoot, "appdir"));

        Assert.False(res.Found);
        Assert.Null(res.Profile);
        Assert.Null(res.SourcePath);
        Assert.Null(res.ErrorMessage);
    }

    [Fact]
    public void LoadDefault_Prefers_ProgramData_Over_AppDirectory()
    {
        var progData = Path.Combine(_tempRoot, "progdata");
        var appDir = Path.Combine(_tempRoot, "appdir");
        Directory.CreateDirectory(Path.Combine(progData, "WakeGuard"));
        Directory.CreateDirectory(appDir);

        var p1 = new SeedProfile(1, "ProgramDataProfile", [], [], []);
        var p2 = new SeedProfile(1, "AppDirProfile", [], [], []);

        var progSeedPath = Path.Combine(progData, "WakeGuard", "seed.json");
        var appSeedPath = Path.Combine(appDir, "seed.json");
        File.WriteAllText(progSeedPath, SeedProfileLoader.Serialize(p1));
        File.WriteAllText(appSeedPath, SeedProfileLoader.Serialize(p2));

        var loader = new SeedProfileLoader();
        var loaded1 = loader.LoadDefault(progData, appDir);
        Assert.True(loaded1.Found);
        Assert.Equal("ProgramDataProfile", loaded1.Profile!.ProfileName);
        Assert.Equal(progSeedPath, loaded1.SourcePath);

        // Removing ProgramData falls back to app directory
        File.Delete(progSeedPath);
        var loaded2 = loader.LoadDefault(progData, appDir);
        Assert.True(loaded2.Found);
        Assert.Equal("AppDirProfile", loaded2.Profile!.ProfileName);
        Assert.Equal(appSeedPath, loaded2.SourcePath);
    }

    [Fact]
    public void LoadFromFile_Handles_Malformed_And_Missing_Files_Gracefully()
    {
        var loader = new SeedProfileLoader();

        var missing = loader.LoadFromFile(Path.Combine(_tempRoot, "does-not-exist.json"));
        Assert.False(missing.Found);
        Assert.NotNull(missing.ErrorMessage);

        var badPath = Path.Combine(_tempRoot, "bad.json");
        File.WriteAllText(badPath, "{ invalid json !!!");
        var bad = loader.LoadFromFile(badPath);
        Assert.False(bad.Found);
        Assert.NotNull(bad.ErrorMessage);
    }

    [Fact]
    public void SeedExampleJson_In_Repo_Root_Loads_Cleanly()
    {
        // Locate seed.example.json upward from test output directory
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? examplePath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "seed.example.json");
            if (File.Exists(candidate))
            {
                examplePath = candidate;
                break;
            }
            dir = dir.Parent;
        }

        Assert.NotNull(examplePath);
        var loader = new SeedProfileLoader();
        var res = loader.LoadFromFile(examplePath!);

        Assert.True(res.Found, res.ErrorMessage);
        Assert.NotNull(res.Profile);
        Assert.Equal(2, res.Profile!.PowerRequestOverrides.Count);
        Assert.Equal(PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System, res.Profile.PowerRequestOverrides[0].RequestTypes);
        Assert.Equal(2, res.Profile.ManagedPowerSettings.Count(s => s.IsLocked));
    }
}
