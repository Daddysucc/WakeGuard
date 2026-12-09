using System.Text.Json;
using System.Text.Json.Serialization;

namespace WakeGuard.Core.Seed;

/// <summary>
/// Discovers and loads an optional external <c>seed.json</c> profile from:
/// (1) <c>%ProgramData%\WakeGuard\seed.json</c>, or (2) <c>seed.json</c> beside the executable,
/// or (3) a user-selected file path.
/// </summary>
public sealed class SeedProfileLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters =
        {
            new JsonStringEnumConverter(),
            new PowerRequestTypeFlagsJsonConverter()
        }
    };

    public static string GetDefaultProgramDataSeedPath(string? programDataDir = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(programDataDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
            : programDataDir;
        return Path.Combine(baseDir, "WakeGuard", "seed.json");
    }

    public static string GetAppDirectorySeedPath(string? appBaseDir = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(appBaseDir)
            ? AppContext.BaseDirectory
            : appBaseDir;
        return Path.Combine(baseDir, "seed.json");
    }

    public SeedProfileLoadResult LoadDefault(string? programDataDir = null, string? appBaseDir = null)
    {
        var candidates = new[]
        {
            GetDefaultProgramDataSeedPath(programDataDir),
            GetAppDirectorySeedPath(appBaseDir)
        };

        foreach (var path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(path))
            {
                return LoadFromFile(path);
            }
        }

        return new SeedProfileLoadResult(null, null, null);
    }

    public SeedProfileLoadResult LoadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new SeedProfileLoadResult(null, null, "No seed file path was specified.");
        }

        try
        {
            if (!File.Exists(path))
            {
                return new SeedProfileLoadResult(null, path, $"Seed file was not found: {path}");
            }

            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new SeedProfileLoadResult(null, path, $"Seed file is empty: {path}");
            }

            var parsed = JsonSerializer.Deserialize<SeedProfile>(json, JsonOptions);
            if (parsed is null)
            {
                return new SeedProfileLoadResult(null, path, $"Seed file did not contain a valid seed profile: {path}");
            }

            var normalized = parsed with
            {
                PowerRequestOverrides = parsed.PowerRequestOverrides ?? [],
                ManagedPowerSettings = parsed.ManagedPowerSettings ?? [],
                ExternalNotes = parsed.ExternalNotes ?? []
            };

            return new SeedProfileLoadResult(normalized, path, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new SeedProfileLoadResult(null, path, $"Failed to read seed profile '{path}': {ex.Message}");
        }
    }

    public static string Serialize(SeedProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return JsonSerializer.Serialize(profile, JsonOptions);
    }
}
