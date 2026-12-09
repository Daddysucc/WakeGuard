using System.Text;
using System.Text.Json;

namespace WakeGuard.Core.Services;

/// <summary>
/// Compares executable and folder paths the way Windows does: ignoring case, the direction of
/// slashes, repeated and trailing slashes, surrounding quotes, and the <c>\\?\</c> prefix.
/// </summary>
public static class GamePaths
{
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var trimmed = path.Trim().Trim('"').Trim();
        if (trimmed.Length == 0)
            return null;

        var builder = new StringBuilder(trimmed.Length);
        foreach (var c in trimmed)
        {
            var separator = c is '/' or '\\';
            if (separator && builder.Length > 1 && builder[^1] == '\\')
                continue;

            builder.Append(separator ? '\\' : c);
        }

        var normalized = builder.ToString();
        if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal))
            normalized = normalized[4..];

        normalized = normalized.TrimEnd('\\');
        return normalized.Length > 0 ? normalized : null;
    }

    public static bool IsInFolder(string? path, string? folder)
    {
        var normalizedPath = Normalize(path);
        var normalizedFolder = Normalize(folder);
        if (normalizedPath is null || normalizedFolder is null)
            return false;

        return normalizedPath.Length > normalizedFolder.Length + 1
            && normalizedPath.StartsWith(normalizedFolder, StringComparison.OrdinalIgnoreCase)
            && normalizedPath[normalizedFolder.Length] == '\\';
    }

    public static string? GetFileName(string? pathOrName)
    {
        var normalized = Normalize(pathOrName);
        if (normalized is null)
            return null;

        var separator = normalized.LastIndexOf('\\');
        var name = separator >= 0 ? normalized[(separator + 1)..] : normalized;
        return name.Length > 0 ? name : null;
    }

    internal static bool IsPath(string normalized) =>
        normalized.Contains('\\') || normalized.Contains(':');

    private static readonly string[][] BroadFolders =
    [
        .. new[]
        {
            "Program Files",
            @"Program Files\Common Files",
            @"Program Files\WindowsApps",
            "Program Files (x86)",
            @"Program Files (x86)\Common Files",
            "ProgramData",
            "Users",
            @"Users\*",
            @"Users\*\AppData",
            @"Users\*\AppData\Local",
            @"Users\*\AppData\Local\Programs",
            @"Users\*\AppData\LocalLow",
            @"Users\*\AppData\Roaming",
            @"Users\*\Desktop",
            @"Users\*\Documents",
            @"Users\*\Downloads",
        }.Select(f => f.Split('\\')),
    ];

    public static bool IsSafeGameFolder(string? folder)
    {
        var normalized = Normalize(folder);
        if (normalized is null)
            return false;

        string[] segments;
        if (
            normalized.Length > 3
            && char.IsAsciiLetter(normalized[0])
            && normalized[1] == ':'
            && normalized[2] == '\\'
        )
        {
            segments = normalized[3..].Split('\\');
        }
        else if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = normalized[2..].Split('\\');
            if (parts.Length < 3 || parts[0] is "." or "?")
                return false;

            segments = parts[2..];
        }
        else
        {
            return false;
        }

        if (segments.Any(s => s.Trim().Length == 0 || s.Trim() is "." or ".."))
            return false;

        if (string.Equals(segments[0], "Windows", StringComparison.OrdinalIgnoreCase))
            return false;

        return !BroadFolders.Any(pattern =>
            pattern.Length == segments.Length
            && pattern
                .Zip(segments)
                .All(p =>
                    p.First == "*"
                    || string.Equals(p.First, p.Second, StringComparison.OrdinalIgnoreCase)
                )
        );
    }
}

/// <summary>
/// Microsoft Store apps' windows are frames owned by <c>ApplicationFrameHost.exe</c>, with the
/// app's own window (a <c>Windows.UI.Core.CoreWindow</c>, owned by the app's process) inside.
/// </summary>
public static class UwpWindows
{
    public const string FrameClassName = "ApplicationFrameWindow";
    public const string CoreWindowClassName = "Windows.UI.Core.CoreWindow";

    public static bool IsFrame(string? className) =>
        string.Equals(className, FrameClassName, StringComparison.OrdinalIgnoreCase);

    public static int? ResolveAppProcessId(
        int frameProcessId,
        IEnumerable<(string? ClassName, int ProcessId)>? children
    )
    {
        if (children is null)
            return null;

        foreach (var (className, processId) in children)
        {
            if (processId <= 0 || processId == frameProcessId)
                continue;

            if (string.Equals(className, CoreWindowClassName, StringComparison.OrdinalIgnoreCase))
                return processId;
        }

        return null;
    }
}

public readonly record struct EpicGame(string InstallLocation, string? LaunchExecutableFilePath);

/// <summary>
/// Reads where game stores install their games, from the files they keep (Steam, Epic, Riot, Xbox).
/// </summary>
public static class GameLibraries
{
    public static IReadOnlyList<string> ParseSteamLibraryFolders(string? vdf)
    {
        if (string.IsNullOrWhiteSpace(vdf))
            return [];

        try
        {
            var root = KeyValuesParser.Parse(vdf);
            if (root is null)
                return [];

            var libraries = root.FirstOrDefault(e =>
                e.Key.Equals("libraryfolders", StringComparison.OrdinalIgnoreCase)
            ).Children;
            if (libraries is null)
                return [];

            var folders = new List<string>();
            foreach (var library in libraries)
            {
                if (!library.Key.All(char.IsAsciiDigit) || library.Key.Length == 0)
                    continue;

                var path =
                    library.Value
                    ?? library
                        .Children?.FirstOrDefault(e =>
                            e.Key.Equals("path", StringComparison.OrdinalIgnoreCase)
                        )
                        .Value;

                if (GamePaths.Normalize(path) is { } normalized)
                    folders.Add(normalized + @"\steamapps\common");
            }

            return Distinct(folders);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }
    }

    public static EpicGame? ParseEpicManifest(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var document = JsonDocument.Parse(
                json,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                }
            );

            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (
                root.TryGetProperty("AppCategories", out var categories)
                && categories.ValueKind == JsonValueKind.Array
                && !categories
                    .EnumerateArray()
                    .Any(c =>
                        c.ValueKind == JsonValueKind.String
                        && string.Equals(c.GetString(), "games", StringComparison.OrdinalIgnoreCase)
                    )
            )
            {
                return null;
            }

            return ToEpicGame(
                GetString(root, "InstallLocation"),
                GetString(root, "LaunchExecutable")
            );
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    public static IReadOnlyList<EpicGame> ParseEpicInstallations(string? jsonl)
    {
        if (string.IsNullOrWhiteSpace(jsonl))
            return [];

        var games = new List<EpicGame>();

        foreach (var line in jsonl.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            if (ParseEpicInstallation(line) is { } game)
                games.Add(game);
        }

        return games.DistinctBy(g => g.InstallLocation, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static readonly string[] InstallLocationNames =
    [
        "InstallLocation",
        "installLocation",
        "install_location",
        "InstallPath",
        "installPath",
        "install_path",
        "dir",
    ];

    private static readonly string[] LaunchExecutableNames =
    [
        "LaunchExecutable",
        "launchExecutable",
        "launch_executable",
        "Executable",
        "executable",
    ];

    private static readonly string[] CategoriesNames =
    [
        "AppCategories",
        "appCategories",
        "app_categories",
        "categories",
    ];

    private static EpicGame? ParseEpicInstallation(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, JsonOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (
                FindProperty(root, CategoriesNames) is { ValueKind: JsonValueKind.Array } categories
                && !categories
                    .EnumerateArray()
                    .Any(c =>
                        c.ValueKind == JsonValueKind.String
                        && string.Equals(c.GetString(), "games", StringComparison.OrdinalIgnoreCase)
                    )
            )
            {
                return null;
            }

            return ToEpicGame(
                FindString(root, InstallLocationNames),
                FindString(root, LaunchExecutableNames)
            );
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static JsonElement? FindProperty(JsonElement element, string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value))
                return value;
        }

        return null;
    }

    private static string? FindString(JsonElement element, string[] names) =>
        FindProperty(element, names) is { ValueKind: JsonValueKind.String } value
            ? value.GetString()
            : null;

    private static EpicGame? ToEpicGame(string? installLocation, string? launchExecutable)
    {
        var folder = GamePaths.Normalize(installLocation);
        if (folder is null || !GamePaths.IsPath(folder))
            return null;

        var executable = GamePaths.Normalize(launchExecutable);
        var executableFilePath =
            executable is null ? null
            : GamePaths.IsPath(executable) && executable.Contains(':') ? executable
            : folder + @"\" + executable.TrimStart('\\');

        return new EpicGame(folder, executableFilePath);
    }

    private static JsonDocumentOptions JsonOptions { get; } =
        new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    public static IReadOnlyList<string> ParseRiotClientInstalls(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            using var document = JsonDocument.Parse(
                json,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                }
            );

            if (
                document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("associated_client", out var clients)
                || clients.ValueKind != JsonValueKind.Object
            )
            {
                return [];
            }

            var folders = new List<string>();
            foreach (var client in clients.EnumerateObject())
            {
                if (GamePaths.Normalize(client.Name) is { } folder && GamePaths.IsPath(folder))
                    folders.Add(folder);
            }

            return Distinct(folders);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }
    }

    public static IReadOnlyList<string> GetFallbackFolders(IEnumerable<string?>? driveRoots) =>
        driveRoots is null
            ? []
            : Distinct(
                driveRoots
                    .Select(GamePaths.Normalize)
                    .OfType<string>()
                    .Select(root => root + @"\XboxGames")
            );

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyList<string> Distinct(IEnumerable<string> paths) =>
        paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private readonly record struct KeyValue(
        string Key,
        string? Value,
        IReadOnlyList<KeyValue>? Children
    );

    private sealed class KeyValuesParser(string text)
    {
        private const int MaxDepth = 64;
        private int _position;

        public static IReadOnlyList<KeyValue>? Parse(string text)
        {
            var parser = new KeyValuesParser(text);
            var entries = parser.ParseEntries(0);
            return entries is not null && parser.NextToken(out _) is TokenKind.End ? entries : null;
        }

        private enum TokenKind
        {
            End,
            String,
            Open,
            Close,
            Invalid,
        }

        private List<KeyValue>? ParseEntries(int depth)
        {
            if (depth > MaxDepth)
                return null;

            var entries = new List<KeyValue>();
            while (true)
            {
                var position = _position;
                var kind = NextToken(out var key);

                if (kind is TokenKind.End or TokenKind.Close)
                {
                    _position = position;
                    return entries;
                }

                if (kind is not TokenKind.String)
                    return null;

                switch (NextToken(out var value))
                {
                    case TokenKind.String:
                        entries.Add(new KeyValue(key!, value, null));
                        break;
                    case TokenKind.Open:
                        var children = ParseEntries(depth + 1);
                        if (children is null || NextToken(out _) is not TokenKind.Close)
                            return null;

                        entries.Add(new KeyValue(key!, null, children));
                        break;
                    default:
                        return null;
                }
            }
        }

        private TokenKind NextToken(out string? token)
        {
            token = null;

            while (_position < text.Length)
            {
                if (char.IsWhiteSpace(text[_position]))
                {
                    _position++;
                }
                else if (
                    text[_position] == '/'
                    && _position + 1 < text.Length
                    && text[_position + 1] == '/'
                )
                {
                    while (_position < text.Length && text[_position] != '\n')
                        _position++;
                }
                else
                {
                    break;
                }
            }

            if (_position >= text.Length)
                return TokenKind.End;

            var c = text[_position];
            if (c == '{')
            {
                _position++;
                return TokenKind.Open;
            }

            if (c == '}')
            {
                _position++;
                return TokenKind.Close;
            }

            var builder = new StringBuilder();

            if (c == '"')
            {
                _position++;
                while (_position < text.Length)
                {
                    var current = text[_position++];
                    if (current == '"')
                    {
                        token = builder.ToString();
                        return TokenKind.String;
                    }

                    if (current == '\\' && _position < text.Length)
                    {
                        var escaped = text[_position++];
                        builder.Append(
                            escaped switch
                            {
                                'n' => '\n',
                                't' => '\t',
                                _ => escaped,
                            }
                        );
                    }
                    else
                    {
                        builder.Append(current);
                    }
                }

                return TokenKind.Invalid;
            }

            while (
                _position < text.Length
                && !char.IsWhiteSpace(text[_position])
                && text[_position] is not ('{' or '}' or '"')
            )
            {
                builder.Append(text[_position++]);
            }

            token = builder.ToString();
            return TokenKind.String;
        }
    }
}
