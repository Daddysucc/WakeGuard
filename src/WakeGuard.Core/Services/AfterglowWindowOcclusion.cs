using System.IO;
using System.Linq;

namespace WakeGuard.Core.Services;

/// <summary>
/// Rectangle in physical screen pixels. Coordinates may be negative on multi-monitor setups.
/// Ported from <c>Afterglow.Core.ScreenRect</c>.
/// </summary>
public readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;

    public int CenterX => Left + Width / 2;

    public int CenterY => Top + Height / 2;

    public bool IsEmpty => Right <= Left || Bottom <= Top;

    public long Area => IsEmpty ? 0 : (long)Width * Height;

    public ScreenRect Intersect(ScreenRect other) =>
        new(
            Math.Max(Left, other.Left),
            Math.Max(Top, other.Top),
            Math.Min(Right, other.Right),
            Math.Min(Bottom, other.Bottom)
        );
}

/// <summary>
/// Turns kernel device paths (<c>\Device\HarddiskVolume3\Games\game.exe</c>), which Windows
/// hands out for any process without opening it, into ordinary drive or UNC paths.
/// Ported from <c>Afterglow.Core.DevicePathMap</c>.
/// </summary>
public sealed class DevicePathMap(
    Func<IReadOnlyDictionary<string, string>> loadDriveDevices,
    Func<DateTimeOffset> getNow,
    TimeSpan minRefreshInterval
)
{
    private const string DevicePrefix = @"\Device\";
    private const string NetworkDevice = @"\Device\Mup";

    private readonly object _lock = new();
    private IReadOnlyDictionary<string, string>? _driveDevices;
    private DateTimeOffset _loadedAt;

    public int LoadCount { get; private set; }

    public string? TryConvert(string? kernelPath)
    {
        if (string.IsNullOrWhiteSpace(kernelPath))
            return null;

        lock (_lock)
        {
            var now = getNow();

            if (_driveDevices is null)
                Load(now);

            if (Convert(kernelPath, _driveDevices) is { } path)
                return path;

            if (IsOnUnknownDevice(kernelPath) && (now - _loadedAt).Duration() >= minRefreshInterval)
            {
                Load(now);
                return Convert(kernelPath, _driveDevices);
            }

            return null;
        }
    }

    private void Load(DateTimeOffset now)
    {
        LoadCount++;
        _loadedAt = now;

        try
        {
            _driveDevices = loadDriveDevices();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _driveDevices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static bool IsOnUnknownDevice(string kernelPath) =>
        kernelPath.StartsWith(DevicePrefix, StringComparison.OrdinalIgnoreCase)
        && !IsOnDevice(kernelPath, NetworkDevice);

    public static string? Convert(
        string? kernelPath,
        IReadOnlyDictionary<string, string>? driveDevices
    )
    {
        if (string.IsNullOrWhiteSpace(kernelPath))
            return null;

        var path = kernelPath.Trim();

        foreach (var prefix in new[] { @"\??\", @"\\?\" })
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal))
            {
                path = path[prefix.Length..];
                break;
            }
        }

        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\')
            return path;

        if (!path.StartsWith(DevicePrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        if (IsOnDevice(path, NetworkDevice))
            return @"\\" + path[(NetworkDevice.Length + 1)..];

        if (driveDevices is null)
            return null;

        var match = driveDevices
            .Where(d => IsDriveLetter(d.Key) && IsOnDevice(path, d.Value))
            .OrderByDescending(d => d.Value.TrimEnd('\\').Length)
            .Select(d => (Drive: d.Key, Device: d.Value.TrimEnd('\\')))
            .FirstOrDefault();

        return match.Drive is null
            ? null
            : char.ToUpperInvariant(match.Drive[0]) + ":" + path[match.Device.Length..];
    }

    private static bool IsOnDevice(string path, string device)
    {
        device = device.TrimEnd('\\');
        return device.Length > 0
            && path.Length > device.Length + 1
            && path.StartsWith(device, StringComparison.OrdinalIgnoreCase)
            && path[device.Length] == '\\';
    }

    private static bool IsDriveLetter(string drive) =>
        drive.Length >= 2 && char.IsAsciiLetter(drive[0]) && drive[1] == ':';
}

/// <summary>
/// Extended window attributes that determine whether a window may let what's below it show through.
/// Ported from <c>Afterglow.Core.CoverStyle</c>.
/// </summary>
public readonly record struct CoverStyle(
    bool IsClickThrough = false,
    bool IsLayered = false,
    bool IsTopmost = false,
    bool IsNoActivate = false,
    byte? LayeredAlpha = null,
    bool IsColorKeyed = false
);

/// <summary>
/// How much of a window other non-transparent windows cover (e.g. a game behind a maximized browser).
/// Ported from <c>Afterglow.Core.WindowOcclusion</c>.
/// </summary>
public static class WindowOcclusion
{
    public const double OccludedFraction = 0.75;

    public static double GetCoveredFraction(ScreenRect target, IEnumerable<ScreenRect> covers)
    {
        var area = target.Area;
        if (area <= 0)
            return 0;

        var clipped = covers.Select(target.Intersect).Where(c => !c.IsEmpty).ToArray();
        if (clipped.Length == 0)
            return 0;

        var xs = clipped
            .SelectMany(c => new[] { c.Left, c.Right })
            .Append(target.Left)
            .Append(target.Right)
            .Distinct()
            .Order()
            .ToArray();

        var ys = clipped
            .SelectMany(c => new[] { c.Top, c.Bottom })
            .Append(target.Top)
            .Append(target.Bottom)
            .Distinct()
            .Order()
            .ToArray();

        long covered = 0;
        for (var i = 0; i < xs.Length - 1; i++)
        {
            for (var j = 0; j < ys.Length - 1; j++)
            {
                var (left, right, top, bottom) = (xs[i], xs[i + 1], ys[j], ys[j + 1]);
                if (
                    clipped.Any(c =>
                        c.Left <= left && c.Right >= right && c.Top <= top && c.Bottom >= bottom
                    )
                )
                {
                    covered += (long)(right - left) * (bottom - top);
                }
            }
        }

        return (double)covered / area;
    }

    public static bool IsOccluded(ScreenRect target, IEnumerable<ScreenRect> covers)
    {
        var area = target.Area;
        if (area <= 0)
            return false;

        var clipped = new List<ScreenRect>();
        foreach (var cover in covers)
        {
            var part = target.Intersect(cover);
            if (part.IsEmpty)
                continue;

            if (part.Area >= area * OccludedFraction)
                return true;

            clipped.Add(part);
        }

        return clipped.Count > 1 && GetCoveredFraction(target, clipped) >= OccludedFraction;
    }

    public static bool IsSeeThrough(CoverStyle style)
    {
        if (style.IsClickThrough || (style.IsTopmost && style.IsNoActivate))
            return true;

        if (!style.IsLayered)
            return false;

        if (style.LayeredAlpha is not { } alpha)
            return style.IsTopmost;

        return style.IsColorKeyed || alpha < 128;
    }
}

/// <summary>
/// Passive process metadata retrieved without reading memory, with anti-cheat-safe file name fallback.
/// Ported from <c>Afterglow.Core.ProcessDetails</c>.
/// </summary>
public readonly record struct ProcessDetails(
    string? ExeFileName,
    string? ExecutableFilePath,
    DateTimeOffset? StartTime
)
{
    public string? FileName =>
        GamePaths.GetFileName(ExeFileName) ?? GamePaths.GetFileName(ExecutableFilePath);

    public bool IsKnown => FileName is not null;

    public bool IsSameProcessAs(ProcessDetails other)
    {
        var name = FileName;
        var otherName = other.FileName;
        var isSameName =
            name is not null
            && otherName is not null
            && string.Equals(name, otherName, StringComparison.OrdinalIgnoreCase);

        if (StartTime is { } startTime && other.StartTime is { } otherStartTime)
            return startTime == otherStartTime && (isSameName || name is null || otherName is null);

        return isSameName;
    }
}

/// <summary>
/// Caches whether each PID is a game until rules change or PID reuse is detected.
/// Ported from <c>Afterglow.Core.GameProcessCache</c>.
/// </summary>
public sealed class GameProcessCache
{
    private const int MaxEntries = 512;

    private readonly Dictionary<int, (ProcessDetails Details, GameMatch Match)> _entries = [];
    private GameRules? _rules;

    public int Count => _entries.Count;

    public bool TryGet(GameRules rules, int processId, ProcessDetails current, out GameMatch match)
    {
        match = GameMatch.None;

        if (!ReferenceEquals(rules, _rules))
        {
            _entries.Clear();
            _rules = rules;
            return false;
        }

        if (!_entries.TryGetValue(processId, out var entry))
            return false;

        if (!entry.Details.IsSameProcessAs(current))
        {
            _entries.Remove(processId);
            return false;
        }

        match = entry.Match;
        return true;
    }

    public void Set(GameRules rules, int processId, ProcessDetails details, GameMatch match)
    {
        if (!ReferenceEquals(rules, _rules))
        {
            _entries.Clear();
            _rules = rules;
        }

        if (_entries.Count >= MaxEntries && !_entries.ContainsKey(processId))
            _entries.Clear();

        _entries[processId] = (details, match);
    }

    public void Clear()
    {
        _entries.Clear();
        _rules = null;
    }
}

/// <summary>
/// Stable identifier for a window instance (handle + owning process &amp; thread).
/// Ported from <c>Afterglow.Core.WindowKey</c>.
/// </summary>
public readonly record struct WindowKey(nint Handle, int ProcessId, int ThreadId)
{
    public static WindowKey Of(IScreenWindow window) =>
        new(window.Handle, window.ProcessId, window.ThreadId);
}

public interface IScreenWindow
{
    nint Handle { get; }

    int ProcessId { get; }

    int ThreadId { get; }

    int? TryResolveAppProcessId();

    string? TryGetTitle();

    string? TryGetMonitor();

    bool IsShown();

    ScreenRect? TryGetBounds();

    ScreenRect? TryGetMonitorBounds();

    CoverStyle GetCoverStyle();

    bool IsShellWindow();

    nint GetRootOwnerHandle() => Handle;

    bool IsExclusiveOrBorderless() => false;
}

public interface IProcessDetailsSource
{
    ProcessDetails GetProcessDetails(int processId);
}

public interface IGameEnvironment : IProcessDetailsSource
{
    IScreenWindow? TryGetForegroundWindow();

    IEnumerable<IScreenWindow> GetVisibleWindows();

    IReadOnlyDictionary<int, ProcessEntry>? TryListProcesses();

    DateTimeOffset? TryGetStartTime(int processId);
}

/// <summary>
/// Caches per-window judgements and throttles retries for unresolved transient windows (such as starting UWP frames).
/// Ported from <c>Afterglow.Core.WindowJudgements&lt;T&gt;</c>.
/// </summary>
public sealed class WindowJudgements<T>
    where T : struct
{
    public const int MaxQuickAttempts = 3;

    public static TimeSpan RetryInterval { get; } = TimeSpan.FromSeconds(10);

    private readonly Dictionary<WindowKey, T> _judged = [];
    private readonly Dictionary<WindowKey, (int Attempts, DateTimeOffset RetryAt)> _unresolved = [];

    public int Count => _judged.Count;

    public int JudgedCount { get; private set; }

    public bool TryGet(WindowKey key, out T judgement) => _judged.TryGetValue(key, out judgement);

    public T? Judge(WindowKey key, DateTimeOffset now, Func<T?> tryJudge)
    {
        if (_judged.TryGetValue(key, out var judged))
            return judged;

        _unresolved.TryGetValue(key, out var unresolved);
        if (unresolved.Attempts > 0 && now < unresolved.RetryAt)
            return null;

        if (tryJudge() is not { } judgement)
        {
            var attempts = unresolved.Attempts + 1;
            _unresolved[key] = (attempts, attempts >= MaxQuickAttempts ? now + RetryInterval : now);
            return null;
        }

        _unresolved.Remove(key);
        _judged[key] = judgement;
        JudgedCount++;
        return judgement;
    }

    public void Prune(IReadOnlySet<WindowKey> seen)
    {
        foreach (var key in _judged.Keys.ToArray())
        {
            if (!seen.Contains(key))
                _judged.Remove(key);
        }

        foreach (var key in _unresolved.Keys.ToArray())
        {
            if (!seen.Contains(key))
                _unresolved.Remove(key);
        }
    }

    public void Trim(int maxCount)
    {
        if (_judged.Count > maxCount)
            _judged.Clear();

        if (_unresolved.Count > maxCount)
            _unresolved.Clear();
    }

    public void Clear()
    {
        _judged.Clear();
        _unresolved.Clear();
    }
}

/// <summary>
/// Tracks visible top-level windows front-to-back within a single update to determine whether
/// windows behind browsers/apps are occluded.
/// Ported from <c>Afterglow.Core.WindowStack</c>.
/// </summary>
public sealed class WindowStack
{
    private readonly Dictionary<WindowKey, bool> _shellWindows = [];
    private readonly List<(IScreenWindow Window, WindowKey Key)> _above = [];
    private readonly Dictionary<WindowKey, Cover> _covers = [];

    public void Begin()
    {
        _above.Clear();
        _covers.Clear();
    }

    public void Push(IScreenWindow window, WindowKey key) => _above.Add((window, key));

    public bool IsOccluded(IScreenWindow window, Func<IScreenWindow, WindowKey, bool> isPassedOver)
    {
        if (_above.Count == 0 || window.TryGetBounds() is not { IsEmpty: false } bounds)
            return false;

        var target = window.TryGetMonitorBounds() is { } monitor
            ? bounds.Intersect(monitor)
            : bounds;

        if (target.IsEmpty)
            return false;

        return WindowOcclusion.IsOccluded(target, GetCovers(target, isPassedOver));
    }

    private IEnumerable<ScreenRect> GetCovers(
        ScreenRect target,
        Func<IScreenWindow, WindowKey, bool> isPassedOver
    )
    {
        foreach (var (window, key) in _above)
        {
            if (isPassedOver(window, key))
                continue;

            if (!_covers.TryGetValue(key, out var cover))
            {
                cover = new Cover(window.TryGetBounds());
                _covers[key] = cover;
            }

            if (cover.Bounds is not { } rect || target.Intersect(rect).IsEmpty)
                continue;

            cover.CanCover ??= CanCover(window, key);
            if (cover.CanCover.Value)
                yield return rect;
        }
    }

    private bool CanCover(IScreenWindow window, WindowKey key)
    {
        if (!_shellWindows.TryGetValue(key, out var isShell))
        {
            isShell = window.IsShellWindow();
            _shellWindows[key] = isShell;
        }

        return !isShell
            && !WindowOcclusion.IsSeeThrough(window.GetCoverStyle())
            && window.IsShown();
    }

    public void Finish(IReadOnlySet<WindowKey> seen)
    {
        _above.Clear();
        _covers.Clear();

        foreach (var key in _shellWindows.Keys.ToArray())
        {
            if (!seen.Contains(key))
                _shellWindows.Remove(key);
        }
    }

    public void Clear()
    {
        _above.Clear();
        _covers.Clear();
        _shellWindows.Clear();
    }

    private sealed class Cover(ScreenRect? bounds)
    {
        public ScreenRect? Bounds { get; } = bounds;

        public bool? CanCover { get; set; }
    }
}

public sealed record AfterglowGameDetection(
    int ProcessId,
    string? Title,
    string ExeFileName,
    string? ExecutableFilePath,
    GameMatchKind Kind,
    string? Detail,
    DateTimeOffset LastSeen,
    bool IsExclusiveOrBorderless = false
)
{
    public string Key => ExecutableFilePath ?? ExeFileName;
}

public sealed record AfterglowGameDetectionResult(
    bool IsMatched,
    IReadOnlyCollection<string>? Monitors,
    IReadOnlyList<AfterglowGameDetection> Games
)
{
    public static AfterglowGameDetectionResult None { get; } = new(false, null, []);
}

/// <summary>
/// Full Afterglow <c>GameDetector</c> port with <see cref="WindowStack"/> occlusion,
/// <see cref="WindowJudgements{T}"/> caching, <see cref="GameProcessCache"/> PID-reuse checks,
/// and lazy <see cref="SharedProcessTree"/> lookup.
/// </summary>
public sealed class AfterglowGameDetector(IGameEnvironment environment)
{
    private const int MaxCachedWindows = 256;

    public const int MaxQuickAttempts = WindowJudgements<Judgement>.MaxQuickAttempts;
    public static TimeSpan RetryInterval => WindowJudgements<Judgement>.RetryInterval;

    private readonly GameProcessCache _processCache = new();
    private readonly WindowJudgements<Judgement> _judgements = new();
    private readonly WindowStack _stack = new();

    private SharedProcessTree? _processTree;
    private GameRules? _rules;
    private bool? _isPerMonitor;

    private (IScreenWindow Window, WindowKey Key, AfterglowGameDetection Detection)? _focusedGame;
    private Dictionary<WindowKey, AfterglowGameDetection> _shownGames = [];

    public int CachedWindowCount => _judgements.Count;

    public int JudgedWindowCount => _judgements.JudgedCount;

    public AfterglowGameDetectionResult Update(
        GameRules rules,
        bool isPerMonitor,
        DateTimeOffset now,
        IEnumerable<IScreenWindow>? visibleWindows = null
    )
    {
        _processTree = null;

        var isRulesChanged = !ReferenceEquals(rules, _rules);
        if (isRulesChanged)
        {
            _judgements.Clear();
            _rules = rules;
        }

        if (_isPerMonitor != isPerMonitor)
        {
            _focusedGame = null;
            _shownGames = [];
            _isPerMonitor = isPerMonitor;
        }

        return isPerMonitor
            ? UpdateShownGames(rules, visibleWindows ?? environment.GetVisibleWindows(), now)
            : UpdateFocusedGame(rules, isRulesChanged, now);
    }

    public void Reset()
    {
        _judgements.Clear();
        _stack.Clear();
        _processCache.Clear();
        _processTree = null;
        _focusedGame = null;
        _shownGames = [];
        _rules = null;
        _isPerMonitor = null;
    }

    private AfterglowGameDetectionResult UpdateFocusedGame(
        GameRules rules,
        bool isRulesChanged,
        DateTimeOffset now
    )
    {
        var window = environment.TryGetForegroundWindow();

        if (window is null)
        {
            if (_focusedGame is { } focused)
            {
                if (!focused.Window.IsShown())
                    _focusedGame = null;
                else if (isRulesChanged && Judge(rules, focused.Window, now) is not { IsGame: true })
                    _focusedGame = null;
            }
        }
        else
        {
            var key = WindowKey.Of(window);
            var judgement = Judge(rules, window, now);

            if (judgement is { IsGame: true } game)
            {
                if (_focusedGame is { } focused && focused.Key == key)
                {
                    _focusedGame = focused with
                    {
                        Detection = Refresh(window, focused.Detection, now),
                    };
                }
                else
                {
                    var detection = game.ToDetection(
                        window.TryGetTitle(),
                        now,
                        window.IsExclusiveOrBorderless());
                    _focusedGame = (window, key, detection);
                }
            }
            else
            {
                _focusedGame = null;
            }

            _judgements.Trim(MaxCachedWindows);
        }

        return _focusedGame is { } current
            ? new AfterglowGameDetectionResult(true, null, [current.Detection])
            : AfterglowGameDetectionResult.None;
    }

    private AfterglowGameDetectionResult UpdateShownGames(
        GameRules rules,
        IEnumerable<IScreenWindow> windows,
        DateTimeOffset now
    )
    {
        var seen = new HashSet<WindowKey>();
        var shownGames = new Dictionary<WindowKey, AfterglowGameDetection>();
        var monitors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _stack.Begin();

        foreach (var window in windows)
        {
            var key = WindowKey.Of(window);
            seen.Add(key);

            var shown = TryGetShownGame(rules, window, key, now);
            _stack.Push(window, key);

            if (shown is not { } found)
                continue;

            var (game, monitor) = found;
            monitors.Add(monitor);

            if (_shownGames.TryGetValue(key, out var detection))
            {
                detection = Refresh(window, detection, now);
            }
            else
            {
                detection = game.ToDetection(
                    window.TryGetTitle(),
                    now,
                    window.IsExclusiveOrBorderless());
            }

            shownGames[key] = detection;
        }

        _shownGames = shownGames;

        _judgements.Prune(seen);
        _stack.Finish(seen);

        return monitors.Count > 0
            ? new AfterglowGameDetectionResult(true, monitors, shownGames.Values.ToArray())
            : AfterglowGameDetectionResult.None;
    }

    private (Judgement Game, string Monitor)? TryGetShownGame(
        GameRules rules,
        IScreenWindow window,
        WindowKey key,
        DateTimeOffset now
    )
    {
        bool? isShown = null;
        if (!_judgements.TryGet(key, out var judgement))
        {
            isShown = window.IsShown();
            if (!isShown.Value || Judge(rules, window, now) is not { } judged)
                return null;

            judgement = judged;
        }

        if (judgement is not { IsGame: true } game)
            return null;

        if (!(isShown ?? window.IsShown()) || window.TryGetMonitor() is not { } monitor)
            return null;

        if (_stack.IsOccluded(window, (_, k) => IsPassedOver(k, key)))
            return null;

        return (game, monitor);
    }

    private bool IsPassedOver(WindowKey key, WindowKey gameKey) =>
        key.ProcessId == gameKey.ProcessId || (_judgements.TryGet(key, out var j) && j.IsGame);

    private static AfterglowGameDetection Refresh(
        IScreenWindow window,
        AfterglowGameDetection detection,
        DateTimeOffset now
    )
    {
        detection = detection with { LastSeen = now };

        if (
            detection.Title is null
            && window.TryGetTitle() is { } title
            && !string.IsNullOrWhiteSpace(title)
        )
        {
            detection = detection with { Title = title };
        }

        return detection;
    }

    private Judgement? Judge(GameRules rules, IScreenWindow window, DateTimeOffset now) =>
        _judgements.Judge(WindowKey.Of(window), now, () => TryJudge(rules, window));

    private Judgement? TryJudge(GameRules rules, IScreenWindow window)
    {
        if (window.TryResolveAppProcessId() is not (> 0 and var processId))
            return null;

        var details = environment.GetProcessDetails(processId);
        if (!details.IsKnown)
            return null;

        if (!_processCache.TryGet(rules, processId, details, out var match))
        {
            var processTree = _processTree ??= new SharedProcessTree(environment);
            match = rules.Match(
                new GameCandidate(processId, details.ExeFileName, details.ExecutableFilePath),
                () => processTree.TryGet(processId)
            );

            _processCache.Set(rules, processId, details, match);
        }

        return new Judgement(match, details, processId);
    }

    private sealed class SharedProcessTree(IGameEnvironment environment)
    {
        private const int MaxAncestors = 32;

        private readonly HashSet<int> _timedProcessIds = [];
        private Dictionary<int, ProcessEntry>? _processes;
        private bool _isListed;

        public ProcessTree? TryGet(int processId)
        {
            if (!_isListed)
            {
                _isListed = true;
                if (environment.TryListProcesses() is { } processes)
                    _processes = new Dictionary<int, ProcessEntry>(processes);
            }

            if (_processes is null)
                return null;

            var current = processId;
            for (var depth = 0; depth <= MaxAncestors && current > 0; depth++)
            {
                if (!_timedProcessIds.Add(current))
                    break;

                if (!_processes.TryGetValue(current, out var entry))
                    break;

                if (entry.StartTime is null && environment.TryGetStartTime(current) is { } time)
                    _processes[current] = entry with { StartTime = time };

                current = entry.ParentProcessId;
            }

            return new ProcessTree(_processes);
        }
    }

    private readonly record struct Judgement(GameMatch Match, ProcessDetails Details, int ResolvedProcessId)
    {
        public bool IsGame => Match.IsMatched;

        public AfterglowGameDetection ToDetection(
            string? title,
            DateTimeOffset now,
            bool isExclusiveOrBorderless
        ) =>
            new(
                ResolvedProcessId,
                string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
                Details.FileName!,
                GamePaths.Normalize(Details.ExecutableFilePath),
                Match.Kind,
                Match.Detail,
                now,
                isExclusiveOrBorderless
            );
    }
}
