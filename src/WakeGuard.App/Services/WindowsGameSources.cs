using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Port of Afterglow's read-only store &amp; Game Bar scanner: collects known game paths and safe
/// store library folders from Windows Game Bar, Steam, Epic Games, GOG, EA, Ubisoft, Riot, and Xbox.
/// </summary>
public static class WindowsGameSources
{
    public const string GameBar = "Game Bar";
    public const string Steam = "Steam";
    public const string Epic = "Epic Games";
    public const string Gog = "GOG";
    public const string Ea = "EA";
    public const string Ubisoft = "Ubisoft";
    public const string Riot = "Riot Games";
    public const string Xbox = "Xbox";

    private const long MaxFileSize = 4 * 1024 * 1024;
    private const int MaxEpicManifests = 2000;

    public static GameSourceData Load()
    {
        var knownGames = new List<GameLocation>();
        var gameFolders = new List<GameLocation>();

        Read(nameof(ReadGameBar), () => knownGames.AddRange(ReadGameBar()));
        Read(nameof(ReadSteam), () => gameFolders.AddRange(ReadSteam()));
        Read(
            nameof(ReadEpic),
            () =>
            {
                foreach (var game in ReadEpic())
                {
                    gameFolders.Add(new GameLocation(game.InstallLocation, Epic));
                    if (game.LaunchExecutableFilePath is { } executable)
                        knownGames.Add(new GameLocation(executable, Epic));
                }
            }
        );
        Read(
            nameof(ReadGog),
            () =>
            {
                var (executables, folders) = ReadGog();
                knownGames.AddRange(executables);
                gameFolders.AddRange(folders);
            }
        );
        Read(nameof(ReadEa), () => gameFolders.AddRange(ReadEa()));
        Read(nameof(ReadUbisoft), () => gameFolders.AddRange(ReadUbisoft()));
        Read(nameof(ReadRiot), () => gameFolders.AddRange(ReadRiot()));
        Read(nameof(ReadXbox), () => gameFolders.AddRange(ReadXbox()));

        return new GameSourceData(
            knownGames.DistinctBy(g => g.Path, StringComparer.OrdinalIgnoreCase).ToArray(),
            gameFolders.DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray()
        );
    }

    private static void Read(string source, Action read)
    {
        try
        {
            read();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"Failed to read game source {source}: {ex.Message}");
        }
    }

    private static IEnumerable<GameLocation> ReadGameBar()
    {
        using var children = Registry.CurrentUser.OpenSubKey(
            @"System\GameConfigStore\Children",
            false
        );
        if (children is null)
            return [];

        var games = new List<GameLocation>();
        foreach (var name in children.GetSubKeyNames())
        {
            try
            {
                using var child = children.OpenSubKey(name, false);
                if (child?.GetValue("MatchedExeFullPath") is string path)
                    games.Add(new GameLocation(path, GameBar));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // One unreadable entry doesn't spoil the others
            }
        }

        return games;
    }

    private static IEnumerable<GameLocation> ReadSteam()
    {
        var steamFolders = new[]
        {
            TryGetRegistryString(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
            TryGetRegistryString(
                Registry.LocalMachine,
                @"SOFTWARE\WOW6432Node\Valve\Steam",
                "InstallPath"
            ),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Steam"
            ),
        }
            .Select(GamePaths.Normalize)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var folders = new List<GameLocation>();
        foreach (var steamFolder in steamFolders)
        {
            var libraries = GameLibraries.ParseSteamLibraryFolders(
                TryReadText(Path.Combine(steamFolder, "steamapps", "libraryfolders.vdf"))
            );

            folders.Add(new GameLocation(steamFolder + @"\steamapps\common", Steam));
            folders.AddRange(libraries.Select(l => new GameLocation(l, Steam)));
        }

        return folders;
    }

    private static IEnumerable<EpicGame> ReadEpic()
    {
        var dataFolders = new[]
        {
            TryGetRegistryString(
                Registry.CurrentUser,
                @"Software\Epic Games\EpicGamesLauncher",
                "AppDataPath"
            ),
            TryGetRegistryString(
                Registry.LocalMachine,
                @"SOFTWARE\WOW6432Node\Epic Games\EpicGamesLauncher",
                "AppDataPath"
            ),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Epic",
                "EpicGamesLauncher",
                "Data"
            ),
        }
            .Select(GamePaths.Normalize)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var games = new List<EpicGame>();

        foreach (var dataFolder in dataFolders)
        {
            var manifests = Path.Combine(dataFolder, "Manifests");
            if (!Directory.Exists(manifests))
                continue;

            foreach (
                var file in Directory
                    .EnumerateFiles(manifests, "*.item", SearchOption.TopDirectoryOnly)
                    .Take(MaxEpicManifests)
            )
            {
                if (GameLibraries.ParseEpicManifest(TryReadText(file)) is { } game)
                    games.Add(game);
            }
        }

        games.AddRange(
            GameLibraries.ParseEpicInstallations(
                TryReadText(
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "com.epicgames.eglv2",
                        "installations.jsonl"
                    )
                )
            )
        );

        return games;
    }

    private static (
        IReadOnlyList<GameLocation> Executables,
        IReadOnlyList<GameLocation> Folders
    ) ReadGog()
    {
        var executables = new List<GameLocation>();
        var folders = new List<GameLocation>();

        using var baseKey = RegistryKey.OpenBaseKey(
            RegistryHive.LocalMachine,
            RegistryView.Registry64
        );
        using var games =
            baseKey.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games", false)
            ?? baseKey.OpenSubKey(@"SOFTWARE\GOG.com\Games", false);

        if (games is null)
            return (executables, folders);

        foreach (var name in games.GetSubKeyNames())
        {
            try
            {
                using var game = games.OpenSubKey(name, false);
                if (game?.GetValue("exe") is string executable)
                    executables.Add(new GameLocation(executable, Gog));
                if (game?.GetValue("path") is string folder)
                    folders.Add(new GameLocation(folder, Gog));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Ignore unreadable entry
            }
        }

        return (executables, folders);
    }

    private static IEnumerable<GameLocation> ReadEa() =>
        ReadInstallFolders(
            [@"SOFTWARE\EA Games", @"SOFTWARE\WOW6432Node\EA Games"],
            "Install Dir",
            Ea,
            isFirstKeyOnly: false
        );

    private static IEnumerable<GameLocation> ReadUbisoft() =>
        ReadInstallFolders(
            [
                @"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs",
                @"SOFTWARE\Ubisoft\Launcher\Installs",
            ],
            "InstallDir",
            Ubisoft,
            isFirstKeyOnly: true
        );

    private static IReadOnlyList<GameLocation> ReadInstallFolders(
        string[] keyPaths,
        string valueName,
        string source,
        bool isFirstKeyOnly
    )
    {
        var folders = new List<GameLocation>();

        using var baseKey = RegistryKey.OpenBaseKey(
            RegistryHive.LocalMachine,
            RegistryView.Registry64
        );

        foreach (var keyPath in keyPaths)
        {
            using var games = TryOpenSubKey(baseKey, keyPath);
            if (games is null)
                continue;

            foreach (var name in games.GetSubKeyNames())
            {
                try
                {
                    using var game = games.OpenSubKey(name, false);
                    if (
                        GamePaths.Normalize(game?.GetValue(valueName) as string) is { } folder
                        && GamePaths.IsSafeGameFolder(folder)
                    )
                    {
                        folders.Add(new GameLocation(folder, source));
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Ignore unreadable entry
                }
            }

            if (isFirstKeyOnly)
                break;
        }

        return folders;
    }

    private static RegistryKey? TryOpenSubKey(RegistryKey key, string path)
    {
        try
        {
            return key.OpenSubKey(path, false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static IEnumerable<GameLocation> ReadRiot() =>
        GameLibraries
            .ParseRiotClientInstalls(
                TryReadText(
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                        "Riot Games",
                        "RiotClientInstalls.json"
                    )
                )
            )
            .Select(f => new GameLocation(f, Riot));

    private static IEnumerable<GameLocation> ReadXbox() =>
        GameLibraries
            .GetFallbackFolders(
                DriveInfo
                    .GetDrives()
                    .Where(d => d.DriveType == DriveType.Fixed)
                    .Select(d => d.RootDirectory.FullName)
            )
            .Select(f => new GameLocation(f, Xbox));

    private static string? TryGetRegistryString(RegistryKey hive, string keyPath, string valueName)
    {
        try
        {
            using var key = hive.OpenSubKey(keyPath, false);
            return key?.GetValue(valueName) as string;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static string? TryReadText(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MaxFileSize)
                return null;

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }
}
