using System.Runtime.CompilerServices;

namespace WakeGuard.Core.Services;

public readonly record struct ProcessEntry(
    int ParentProcessId,
    string ExeFileName,
    DateTimeOffset? StartTime = null
);

public sealed class ProcessTree(IReadOnlyDictionary<int, ProcessEntry> processes)
{
    private const int MaxDepth = 32;

    public static ProcessTree Empty { get; } = new(new Dictionary<int, ProcessEntry>());

    public bool TryGet(int processId, out ProcessEntry entry) =>
        processes.TryGetValue(processId, out entry);

    public IEnumerable<ProcessEntry> GetAncestors(int processId)
    {
        if (!processes.TryGetValue(processId, out var current))
            yield break;

        var seen = new HashSet<int> { processId };

        for (var depth = 0; depth < MaxDepth; depth++)
        {
            var parentId = current.ParentProcessId;

            if (parentId <= 0 || !seen.Add(parentId))
                yield break;

            if (!processes.TryGetValue(parentId, out var parent))
                yield break;

            if (parent.StartTime > current.StartTime)
                yield break;

            yield return parent;
            current = parent;
        }
    }
}

public readonly record struct GameCandidate(
    int ProcessId,
    string? ExeFileName,
    string? ExecutableFilePath
);

public readonly record struct GameLocation(string Path, string Source);

public sealed record GameSourceData(
    IReadOnlyList<GameLocation> KnownGames,
    IReadOnlyList<GameLocation> GameFolders
)
{
    public static GameSourceData Empty { get; } = new([], []);

    public bool IsSameAs(GameSourceData other) =>
        KnownGames.SequenceEqual(other.KnownGames) && GameFolders.SequenceEqual(other.GameFolders);
}

public static class GameSourceSchedule
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    public static bool IsDue(
        DateTimeOffset? loadedAt,
        bool isNewWindowJudged,
        DateTimeOffset now
    ) => loadedAt is not { } at || (isNewWindowJudged && (now - at).Duration() >= RefreshInterval);
}

public enum GameMatchKind
{
    None,
    KnownGame,
    GameFolder,
    Launcher,
}

public readonly record struct GameMatch(GameMatchKind Kind, string? Detail = null)
{
    public bool IsMatched => Kind != GameMatchKind.None;

    public static GameMatch None { get; } = new(GameMatchKind.None);
}

/// <summary>
/// Port of Afterglow's game-matching rules: rejects built-in non-games & user ignore lists,
/// matches authoritative Game Bar / store executables, safe game-library folders, and game
/// launcher ancestor trees with PID-reuse protection.
/// </summary>
public sealed class GameRules
{
    public static IReadOnlySet<string> BuiltInNonGames { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // Browsers
            "chrome.exe",
            "msedge.exe",
            "firefox.exe",
            "vivaldi.exe",
            "brave.exe",
            "opera.exe",
            "opera_gx.exe",
            // Windows shell, inbox utilities, and WakeGuard
            "explorer.exe",
            "cmd.exe",
            "conhost.exe",
            "powershell.exe",
            "pwsh.exe",
            "WindowsTerminal.exe",
            "OpenConsole.exe",
            "ApplicationFrameHost.exe",
            "WakeGuard.App.exe",
            // Embedded web views (launchers' storefronts) and installers
            "msedgewebview2.exe",
            "msiexec.exe",
            // Launchers themselves
            "steam.exe",
            "EpicGamesLauncher.exe",
            "Battle.net.exe",
            "EADesktop.exe",
            "EABackgroundService.exe",
            "Origin.exe",
            "upc.exe",
            "UbisoftConnect.exe",
            "GalaxyClient.exe",
            "RiotClientServices.exe",
            "RiotClientUx.exe",
            "RiotClientUxRender.exe",
            "XboxPcApp.exe",
            // Third-party launchers and mod managers
            "Playnite.DesktopApp.exe",
            "Playnite.FullscreenApp.exe",
            "ModOrganizer.exe",
            "BsgLauncher.exe",
            "RSI Launcher.exe",
            "HYP.exe",
            // Launcher helpers and game clients' lobbies
            "steamwebhelper.exe",
            "GameOverlayUI.exe",
            "EpicWebHelper.exe",
            "Battle.net Helper.exe",
            "EALocalHostSvc.exe",
            "UplayWebCore.exe",
            "GalaxyClient Helper.exe",
            "LeagueClient.exe",
            "LeagueClientUx.exe",
            "LeagueClientUxRender.exe",
            // Anti-cheat services
            "BEService.exe",
            "EasyAntiCheat.exe",
            "EasyAntiCheat_EOS.exe",
            // Crash reporters
            "steamerrorreporter.exe",
            "steamerrorreporter64.exe",
            "CrashReportClient.exe",
            "UnityCrashHandler32.exe",
            "UnityCrashHandler64.exe",
            "crashpad_handler.exe",
            "BsSndRpt.exe",
            "BsSndRpt64.exe",
            "WerFault.exe",
            "RiotClientCrashHandler.exe",
            // Tools sold on Steam
            "wallpaper32.exe",
            "wallpaper64.exe",
            "LosslessScaling.exe",
            "obs64.exe",
            "obs32.exe",
            "blender.exe",
            "Aseprite.exe",
            "ShareX.exe",
            "Soundpad.exe",
            "BorderlessGaming.exe",
            "BongoCat.exe",
        };

    public static IReadOnlySet<string> Launchers { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "steam.exe",
            "EpicGamesLauncher.exe",
            "Battle.net.exe",
            "EADesktop.exe",
            "EABackgroundService.exe",
            "Origin.exe",
            "upc.exe",
            "UbisoftConnect.exe",
            "GalaxyClient.exe",
            "RiotClientServices.exe",
            "Playnite.DesktopApp.exe",
            "Playnite.FullscreenApp.exe",
            "BsgLauncher.exe",
            "RSI Launcher.exe",
            "HYP.exe",
            "BEService.exe",
        };

    private readonly Dictionary<string, string> _knownGamePaths;
    private readonly Dictionary<string, string> _knownGameNames;
    private readonly IReadOnlyList<GameLocation> _gameFolders;
    private readonly NonGameList _nonGames;

    private GameRules(
        Dictionary<string, string> knownGamePaths,
        Dictionary<string, string> knownGameNames,
        IReadOnlyList<GameLocation> gameFolders,
        NonGameList nonGames
    )
    {
        _knownGamePaths = knownGamePaths;
        _knownGameNames = knownGameNames;
        _gameFolders = gameFolders;
        _nonGames = nonGames;
    }

    public static GameRules Empty { get; } = Create(null, null, null);

    public static GameRules Create(
        IEnumerable<GameLocation>? knownGames,
        IEnumerable<GameLocation>? gameFolders,
        IEnumerable<string?>? nonGames
    )
    {
        var knownGamePaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var knownGameNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, source) in Normalize(knownGames))
        {
            knownGamePaths.TryAdd(path, source);

            if (GamePaths.GetFileName(path) is { } name && !BuiltInNonGames.Contains(name))
                knownGameNames.TryAdd(name, source);
        }

        return new GameRules(
            knownGamePaths,
            knownGameNames,
            Normalize(gameFolders)
                .Where(f => GamePaths.IsSafeGameFolder(f.Path))
                .DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            NonGameList.Create(nonGames)
        );
    }

    public GameMatch Match(GameCandidate candidate, Func<ProcessTree?>? getProcessTree = null)
    {
        var path = GamePaths.Normalize(candidate.ExecutableFilePath);
        var name = GamePaths.GetFileName(candidate.ExeFileName) ?? GamePaths.GetFileName(path);

        if (path is null && name is null)
            return GameMatch.None;

        if (IsNonGame(path, name))
            return GameMatch.None;

        if (path is not null)
        {
            if (_knownGamePaths.TryGetValue(path, out var source))
                return new GameMatch(GameMatchKind.KnownGame, source);

            foreach (var folder in _gameFolders)
            {
                if (GamePaths.IsInFolder(path, folder.Path))
                    return new GameMatch(GameMatchKind.GameFolder, folder.Source);
            }
        }
        else if (_knownGameNames.TryGetValue(name!, out var source))
        {
            return new GameMatch(GameMatchKind.KnownGame, source);
        }

        if (getProcessTree?.Invoke() is { } tree)
        {
            foreach (var ancestor in tree.GetAncestors(candidate.ProcessId))
            {
                if (Launchers.Contains(ancestor.ExeFileName))
                    return new GameMatch(GameMatchKind.Launcher, ancestor.ExeFileName);
            }
        }

        return GameMatch.None;
    }

    private bool IsNonGame(string? path, string? name) =>
        (name is not null && BuiltInNonGames.Contains(name)) || _nonGames.Contains(path, name);

    private static IEnumerable<GameLocation> Normalize(IEnumerable<GameLocation>? locations) =>
        locations is null
            ? []
            : locations
                .Select(l => (Path: GamePaths.Normalize(l.Path), l.Source))
                .Where(l => l.Path is not null && GamePaths.IsPath(l.Path))
                .Select(l => new GameLocation(
                    l.Path!,
                    string.IsNullOrWhiteSpace(l.Source) ? "Unknown" : l.Source.Trim()
                ));
}

public sealed class NonGameList
{
    private static readonly ConditionalWeakTable<IReadOnlyList<string>, NonGameList> Cache = [];

    private readonly HashSet<string> _paths;
    private readonly HashSet<string> _names;
    private readonly HashSet<string> _pathFileNames;

    private NonGameList(HashSet<string> paths, HashSet<string> names)
    {
        _paths = paths;
        _names = names;
        _pathFileNames = new HashSet<string>(
            paths.Select(GamePaths.GetFileName).OfType<string>(),
            StringComparer.OrdinalIgnoreCase
        );
    }

    public static NonGameList Empty { get; } = Create(null);

    public static NonGameList Create(IEnumerable<string?>? entries)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries?.Select(GamePaths.Normalize).OfType<string>() ?? [])
        {
            if (GamePaths.IsPath(entry))
                paths.Add(entry);
            else
                names.Add(entry);
        }

        return new NonGameList(paths, names);
    }

    public static NonGameList Of(IReadOnlyList<string>? entries) =>
        entries is null ? Empty : Cache.GetValue(entries, e => Create(e));

    public bool Contains(string? executableFilePath, string? exeFileName)
    {
        var path = GamePaths.Normalize(executableFilePath);
        var name = GamePaths.GetFileName(exeFileName) ?? GamePaths.GetFileName(path);

        if (name is not null && _names.Contains(name))
            return true;

        if (path is not null)
            return _paths.Contains(path);

        return name is not null && _pathFileNames.Contains(name);
    }
}
