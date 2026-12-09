using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

public sealed record WindowCandidate(
    int ProcessId,
    string ProcessName,
    string? ExecutablePath,
    string? ParentProcessName,
    string WindowTitle,
    string WindowClassName,
    bool IsForeground,
    bool IsVisible,
    bool IsMinimized,
    bool IsCloaked,
    bool CoversMonitorBounds,
    bool IsBorderlessOrPopupStyle,
    bool IsExclusiveFullscreenStyle);

/// <summary>
/// Passive game classifier powered by Afterglow's <see cref="GameRules"/> (Game Bar, Steam, Epic,
/// GOG, EA, Ubisoft, Riot, Xbox libraries, and launcher ancestor trees) plus WakeGuard's user
/// Allowlist, Ignore List, and Alt-Tab grace window.
/// </summary>
public sealed class GameDetectionClassifier
{
    public static IReadOnlySet<string> ExcludedWindowClasses { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "ImmersiveLauncher",
        "ImmersiveSwitchList",
        "MultitaskingViewFrame",
        "ForegroundStaging",
        "ApplicationManager_DesktopShellWindow",
        "XamlExplorerHostIslandWindow",
        "Windows.UI.Core.CoreWindow"
    };

    private GameDetectionSnapshot? _lastMatchedGame;
    private DateTimeOffset _lastMatchedUtc;

    public static GameDetectionSnapshot None { get; } = new(
        IsGameDetected: false,
        IsInAltTabGrace: false,
        MatchedLayer: GameDetectionLayer.None,
        ProcessName: null,
        WindowTitle: null,
        MatchedRuleReason: null,
        IsExclusiveOrBorderless: false,
        ProcessId: 0);

    public void Reset()
    {
        _lastMatchedGame = null;
        _lastMatchedUtc = default;
    }

    public GameDetectionSnapshot Evaluate(
        IReadOnlyList<WindowCandidate> candidates,
        IReadOnlySet<int> runningProcessIds,
        IReadOnlySet<string> runningProcessNames,
        GameFilterLists? filters,
        TimeSpan recentInputIdle,
        int altTabGraceSeconds,
        DateTimeOffset nowUtc,
        GameRules? rules = null,
        ProcessTree? processTree = null)
    {
        var allowlist = filters?.Allowlist ?? [];
        var ignorelist = filters?.IgnoreList ?? [];
        var effectiveRules = rules ?? GameRules.Empty;

        // Order foreground windows first so focused games win ties.
        var ordered = candidates
            .Where(c => c.IsVisible && !c.IsMinimized && !c.IsCloaked)
            .OrderByDescending(c => c.IsForeground);

        GameDetectionSnapshot? match = null;
        foreach (var candidate in ordered)
        {
            var classified = ClassifyCandidate(candidate, allowlist, ignorelist, effectiveRules, processTree);
            if (classified is not null)
            {
                match = classified;
                break;
            }
        }

        if (match is not null)
        {
            _lastMatchedGame = match;
            _lastMatchedUtc = nowUtc;
            return match;
        }

        // Alt-Tab grace window when a previously detected game stays running in the background.
        var clampedGrace = Math.Clamp(altTabGraceSeconds, 0, 300);
        if (_lastMatchedGame is not null && clampedGrace > 0)
        {
            var procName = NormalizeProcessName(_lastMatchedGame.ProcessName);
            var stillRunning = (_lastMatchedGame.ProcessId > 0 && runningProcessIds.Contains(_lastMatchedGame.ProcessId))
                || (!string.IsNullOrEmpty(procName) && (runningProcessNames.Contains(procName) || runningProcessNames.Contains(procName + ".exe")));

            var elapsed = nowUtc - _lastMatchedUtc;
            var activeGraceInputWindow = TimeSpan.FromSeconds(Math.Max(clampedGrace, 90));

            if (stillRunning
                && elapsed >= TimeSpan.Zero
                && elapsed <= TimeSpan.FromSeconds(clampedGrace)
                && recentInputIdle <= activeGraceInputWindow)
            {
                if (MatchesRuleList(_lastMatchedGame.ProcessName, _lastMatchedGame.WindowTitle, ignorelist))
                {
                    _lastMatchedGame = null;
                    return None;
                }

                return _lastMatchedGame with
                {
                    IsInAltTabGrace = true,
                    MatchedRuleReason = $"{_lastMatchedGame.MatchedRuleReason} (Alt-Tab grace)"
                };
            }
        }

        _lastMatchedGame = null;
        return None;
    }

    private static GameDetectionSnapshot? ClassifyCandidate(
        WindowCandidate c,
        IReadOnlyList<string> allowlist,
        IReadOnlyList<string> ignorelist,
        GameRules rules,
        ProcessTree? processTree)
    {
        var procNorm = NormalizeProcessName(c.ProcessName);
        if (string.IsNullOrWhiteSpace(procNorm))
        {
            return null;
        }

        if (ExcludedWindowClasses.Contains(c.WindowClassName))
        {
            return null;
        }

        // User Ignore List always overrides all layers
        if (MatchesRuleList(procNorm, c.WindowTitle, ignorelist))
        {
            return null;
        }

        // User Allowlist matches any visible non-cloaked window
        if (MatchesRuleList(procNorm, c.WindowTitle, allowlist))
        {
            return new GameDetectionSnapshot(
                IsGameDetected: true,
                IsInAltTabGrace: false,
                MatchedLayer: GameDetectionLayer.UserAllowlist,
                ProcessName: procNorm,
                WindowTitle: NullIfBlank(c.WindowTitle),
                MatchedRuleReason: $"User Allowlist ({procNorm})",
                IsExclusiveOrBorderless: c.CoversMonitorBounds && (c.IsExclusiveFullscreenStyle || c.IsBorderlessOrPopupStyle),
                ProcessId: c.ProcessId);
        }

        var exeName = procNorm + ".exe";
        var effectiveTree = processTree ?? BuildSyntheticParentTree(c);
        var ruleMatch = rules.Match(
            new GameCandidate(c.ProcessId, exeName, c.ExecutablePath),
            () => effectiveTree);

        if (!ruleMatch.IsMatched)
        {
            return null;
        }

        var (layer, reason) = ruleMatch.Kind switch
        {
            GameMatchKind.KnownGame => (
                GameDetectionLayer.KnownGame,
                string.IsNullOrWhiteSpace(ruleMatch.Detail) ? "Known game" : $"Known to {ruleMatch.Detail}"
            ),
            GameMatchKind.GameFolder => (
                GameDetectionLayer.GameFolder,
                string.IsNullOrWhiteSpace(ruleMatch.Detail) ? "Game library" : $"Installed in {ruleMatch.Detail} library"
            ),
            GameMatchKind.Launcher => (
                GameDetectionLayer.Launcher,
                string.IsNullOrWhiteSpace(ruleMatch.Detail) ? "Game launcher" : $"Started by {ruleMatch.Detail}"
            ),
            _ => (GameDetectionLayer.None, string.Empty)
        };

        if (layer == GameDetectionLayer.None)
        {
            return null;
        }

        return new GameDetectionSnapshot(
            IsGameDetected: true,
            IsInAltTabGrace: false,
            MatchedLayer: layer,
            ProcessName: procNorm,
            WindowTitle: NullIfBlank(c.WindowTitle),
            MatchedRuleReason: reason,
            IsExclusiveOrBorderless: c.CoversMonitorBounds && (c.IsExclusiveFullscreenStyle || c.IsBorderlessOrPopupStyle),
            ProcessId: c.ProcessId);
    }

    private static ProcessTree? BuildSyntheticParentTree(WindowCandidate c)
    {
        if (string.IsNullOrWhiteSpace(c.ParentProcessName) || c.ProcessId <= 0)
        {
            return null;
        }

        var parentExe = GamePaths.GetFileName(c.ParentProcessName);
        if (string.IsNullOrWhiteSpace(parentExe))
        {
            return null;
        }

        if (!parentExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            parentExe += ".exe";
        }

        var parentPid = c.ProcessId == 999_999 ? 999_998 : 999_999;
        var map = new Dictionary<int, ProcessEntry>
        {
            [c.ProcessId] = new ProcessEntry(parentPid, c.ProcessName + ".exe"),
            [parentPid] = new ProcessEntry(0, parentExe),
        };
        return new ProcessTree(map);
    }

    public static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var trimmed = Path.GetFileName(name.Trim());
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        return trimmed.Trim().ToLowerInvariant();
    }

    public static List<string> NormalizeFilterEntries(IEnumerable<string>? rawEntries)
    {
        if (rawEntries is null)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var raw in rawEntries)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !trimmed.Contains(' '))
            {
                trimmed = trimmed[..^4].Trim();
            }

            trimmed = trimmed.ToLowerInvariant();
            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private static bool MatchesRuleList(string? procName, string? windowTitle, IReadOnlyList<string> rules)
    {
        if (rules.Count == 0)
        {
            return false;
        }

        var procNorm = NormalizeProcessName(procName);
        var procWithExe = string.IsNullOrEmpty(procNorm) ? string.Empty : procNorm + ".exe";
        var title = windowTitle ?? string.Empty;

        foreach (var rawRule in rules)
        {
            var rule = rawRule.Trim();
            if (string.IsNullOrEmpty(rule))
            {
                continue;
            }

            var ruleProc = NormalizeProcessName(rule);
            if (!string.IsNullOrEmpty(procNorm)
                && (string.Equals(procNorm, ruleProc, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(procWithExe, rule, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (title.Contains(rule, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
