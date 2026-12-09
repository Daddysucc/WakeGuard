using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Strictly passive, anti-cheat-safe Windows game detector ported verbatim from Afterglow's
/// <c>GameDetectionService</c>, <c>ScreenWindows</c>, <c>ProcessSnapshot</c>, and <c>GameDetector</c>:
/// <list type="bullet">
/// <item>Enumerates visible non-tool top-level windows front-to-back with true <c>WindowStack</c> occlusion checks.</item>
/// <item>Resolves UWP <c>ApplicationFrameWindow</c> inner <c>CoreWindow</c> process IDs cleanly.</item>
/// <item>Reads process paths and start times via <c>PROCESS_QUERY_LIMITED_INFORMATION</c> and falls back
/// to <c>NtQuerySystemInformation(SystemProcessIdInformation)</c> + <c>DevicePathMap</c> without opening
/// anti-cheat-protected processes (e.g. Vanguard, EAC, BattlEye).</item>
/// <item>Lazily walks launcher ancestor trees with start-time PID-reuse protection via <c>WindowJudgements</c>
/// and <c>GameProcessCache</c>, plus WakeGuard's Allowlist, Ignore List, and Alt-Tab grace window.</item>
/// </list>
/// </summary>
public sealed class WindowsGameDetectionProvider : IGameDetectionProvider
{
    private const uint ProcessQueryLimitedInformation = 0x00001000;
    private const uint StillActive = 259;
    private const uint Th32csSnapProcess = 0x00000002;
    private const uint GaRootOwner = 3;
    private const uint LwaColorKey = 0x1;
    private const uint LwaAlpha = 0x2;
    private const int DwmwaExtendedFrameBounds = 9;
    private const int DwmwaCloaked = 14;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const int WsCaption = 0x00C00000;
    private const int WsThickFrame = 0x00040000;
    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsExTopmost = 0x00000008;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExLayered = 0x00080000;
    private const int WsExNoActivate = 0x08000000;
    private const int MinShownSize = 64;

    private static readonly IReadOnlySet<string> AfterglowSystemWindowClasses =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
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
            "XamlExplorerHostIslandWindow"
        };

    private readonly Win32GameEnvironment _environment = new();
    private readonly AfterglowGameDetector _detector;
    private readonly WindowStack _allowlistStack = new();

    private DateTimeOffset _lastPollUtc = DateTimeOffset.MinValue;
    private GameDetectionSnapshot _cachedResult = GameDetectionClassifier.None;
    private GameDetectionSnapshot? _lastMatchedGame;
    private DateTimeOffset _lastMatchedUtc;

    private GameSourceData _sources = GameSourceData.Empty;
    private DateTimeOffset? _sourcesLoadedAt;
    private int _isLoadingSources;

    private GameRules _rules = GameRules.Empty;
    private GameSourceData? _rulesSources;
    private string _rulesIgnoreSig = string.Empty;
    private GameRules? _lastEvaluatedRules;
    private string _lastAllowlistSig = string.Empty;

    public WindowsGameDetectionProvider()
    {
        _detector = new AfterglowGameDetector(_environment);
    }

    public static (string? KernelPath, string? DosPath) ProbeProcessPathByKernel(int processId)
    {
        var kernelPath = TryGetKernelImagePath(processId);
        var dosPath = kernelPath is not null
            ? DevicePathMap.Convert(kernelPath, GetDriveDevices())
            : null;
        return (kernelPath, dosPath);
    }

    public GameDetectionSnapshot Sample(
        GameFilterLists filters,
        TimeSpan recentInputIdle,
        int altTabGraceSeconds,
        DateTimeOffset nowUtc)
    {
        try
        {
            var effectiveFilters = filters ?? new GameFilterLists();
            var rules = GetRules(effectiveFilters);
            var allowSig = string.Join("|", effectiveFilters.Allowlist);
            var filtersOrRulesChanged = !ReferenceEquals(rules, _lastEvaluatedRules)
                || !string.Equals(allowSig, _lastAllowlistSig, StringComparison.Ordinal);

            if (!filtersOrRulesChanged && nowUtc - _lastPollUtc < TimeSpan.FromSeconds(3))
            {
                // Still evaluate Alt-Tab grace expiry smoothly between 3s polls when idle moves past grace window
                if (_cachedResult.IsInAltTabGrace && !IsWithinGraceWindow(recentInputIdle, altTabGraceSeconds, nowUtc))
                {
                    _lastMatchedGame = null;
                    _cachedResult = GameDetectionClassifier.None;
                }
                return _cachedResult;
            }

            _lastPollUtc = nowUtc;
            _lastEvaluatedRules = rules;
            _lastAllowlistSig = allowSig;
            var prevJudgedCount = _detector.JudgedWindowCount;
            var visibleWindows = GetVisibleScreenWindows();

            var afterglowResult = _detector.Update(
                rules,
                isPerMonitor: true,
                nowUtc,
                visibleWindows);

            if (GameSourceSchedule.IsDue(_sourcesLoadedAt, _detector.JudgedWindowCount != prevJudgedCount, nowUtc))
            {
                RefreshSources(nowUtc);
            }

            var matched = ResolveDetection(
                afterglowResult,
                visibleWindows,
                effectiveFilters);

            if (matched is not null)
            {
                _lastMatchedGame = matched;
                _lastMatchedUtc = nowUtc;
                _cachedResult = matched;
                return matched;
            }

            var graceResult = EvaluateAltTabGrace(
                effectiveFilters.IgnoreList,
                recentInputIdle,
                altTabGraceSeconds,
                nowUtc);
            _cachedResult = graceResult;
            return graceResult;
        }
        catch
        {
            return GameDetectionClassifier.None;
        }
    }

    private GameDetectionSnapshot? ResolveDetection(
        AfterglowGameDetectionResult afterglowResult,
        IReadOnlyList<Win32ScreenWindow> visibleWindows,
        GameFilterLists filters)
    {
        var allowlist = filters.Allowlist;
        var ignorelist = filters.IgnoreList;

        // 1. User Allowlist (checked against visible, non-occluded, non-ignored windows)
        if (allowlist.Count > 0)
        {
            var allowMatch = FindAllowlistMatch(visibleWindows, allowlist, ignorelist);
            if (allowMatch is not null)
            {
                return allowMatch;
            }
        }

        // 2. Afterglow GameDetector shown non-occluded games (filtered against title/proc IgnoreList)
        foreach (var game in afterglowResult.Games)
        {
            var procNorm = GameDetectionClassifier.NormalizeProcessName(game.ExeFileName);
            if (string.IsNullOrWhiteSpace(procNorm))
            {
                continue;
            }

            if (MatchesRuleList(procNorm, game.Title, ignorelist))
            {
                continue;
            }

            var (layer, reason) = game.Kind switch
            {
                GameMatchKind.KnownGame => (
                    GameDetectionLayer.KnownGame,
                    string.IsNullOrWhiteSpace(game.Detail) ? "Known game" : $"Known to {game.Detail}"
                ),
                GameMatchKind.GameFolder => (
                    GameDetectionLayer.GameFolder,
                    string.IsNullOrWhiteSpace(game.Detail) ? "Game library" : $"Installed in {game.Detail} library"
                ),
                GameMatchKind.Launcher => (
                    GameDetectionLayer.Launcher,
                    string.IsNullOrWhiteSpace(game.Detail) ? "Game launcher" : $"Started by {game.Detail}"
                ),
                _ => (GameDetectionLayer.None, string.Empty)
            };

            if (layer == GameDetectionLayer.None)
            {
                continue;
            }

            return new GameDetectionSnapshot(
                IsGameDetected: true,
                IsInAltTabGrace: false,
                MatchedLayer: layer,
                ProcessName: procNorm,
                WindowTitle: string.IsNullOrWhiteSpace(game.Title) ? null : game.Title.Trim(),
                MatchedRuleReason: reason,
                IsExclusiveOrBorderless: game.IsExclusiveOrBorderless,
                ProcessId: game.ProcessId);
        }

        return null;
    }

    private GameDetectionSnapshot? FindAllowlistMatch(
        IReadOnlyList<Win32ScreenWindow> visibleWindows,
        IReadOnlyList<string> allowlist,
        IReadOnlyList<string> ignorelist)
    {
        _allowlistStack.Begin();
        try
        {
            foreach (var win in visibleWindows)
            {
                var key = WindowKey.Of(win);
                try
                {
                    if (!win.IsShown() || win.TryGetMonitor() is null)
                    {
                        continue;
                    }

                    var resolvedPid = win.TryResolveAppProcessId();
                    if (resolvedPid is not (> 0 and var appPid))
                    {
                        continue;
                    }

                    var title = win.TryGetTitle();
                    var details = _environment.GetProcessDetails(appPid);
                    var procNorm = GameDetectionClassifier.NormalizeProcessName(details.FileName);
                    if (string.IsNullOrWhiteSpace(procNorm))
                    {
                        continue;
                    }

                    if (MatchesRuleList(procNorm, title, ignorelist))
                    {
                        continue;
                    }

                    if (MatchesRuleList(procNorm, title, allowlist)
                        && !_allowlistStack.IsOccluded(win, (_, k) => k.ProcessId == key.ProcessId))
                    {
                        return new GameDetectionSnapshot(
                            IsGameDetected: true,
                            IsInAltTabGrace: false,
                            MatchedLayer: GameDetectionLayer.UserAllowlist,
                            ProcessName: procNorm,
                            WindowTitle: string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
                            MatchedRuleReason: $"User Allowlist ({procNorm})",
                            IsExclusiveOrBorderless: win.IsExclusiveOrBorderless(),
                            ProcessId: appPid);
                    }
                }
                finally
                {
                    _allowlistStack.Push(win, key);
                }
            }
        }
        finally
        {
            _allowlistStack.Clear();
        }

        return null;
    }

    private GameDetectionSnapshot EvaluateAltTabGrace(
        IReadOnlyList<string> ignorelist,
        TimeSpan recentInputIdle,
        int altTabGraceSeconds,
        DateTimeOffset nowUtc)
    {
        if (_lastMatchedGame is null || altTabGraceSeconds <= 0)
        {
            _lastMatchedGame = null;
            return GameDetectionClassifier.None;
        }

        if (!IsWithinGraceWindow(recentInputIdle, altTabGraceSeconds, nowUtc))
        {
            _lastMatchedGame = null;
            return GameDetectionClassifier.None;
        }

        if (MatchesRuleList(_lastMatchedGame.ProcessName, _lastMatchedGame.WindowTitle, ignorelist))
        {
            _lastMatchedGame = null;
            return GameDetectionClassifier.None;
        }

        if (!IsProcessStillAlive(_lastMatchedGame.ProcessId, _lastMatchedGame.ProcessName))
        {
            _lastMatchedGame = null;
            return GameDetectionClassifier.None;
        }

        return _lastMatchedGame with
        {
            IsInAltTabGrace = true,
            MatchedRuleReason = $"{_lastMatchedGame.MatchedRuleReason} (Alt-Tab grace)"
        };
    }

    private bool IsWithinGraceWindow(TimeSpan recentInputIdle, int altTabGraceSeconds, DateTimeOffset nowUtc)
    {
        var clampedGrace = Math.Clamp(altTabGraceSeconds, 0, 300);
        if (clampedGrace <= 0)
        {
            return false;
        }

        var elapsed = nowUtc - _lastMatchedUtc;
        var activeGraceInputWindow = TimeSpan.FromSeconds(Math.Max(clampedGrace, 90));
        return elapsed >= TimeSpan.Zero
            && elapsed <= TimeSpan.FromSeconds(clampedGrace)
            && recentInputIdle <= activeGraceInputWindow;
    }

    private bool IsProcessStillAlive(int pid, string? expectedProcName)
    {
        if (pid <= 0)
        {
            return false;
        }

        // First verify live process exit status when OpenProcess succeeds so zombie handles
        // held by launchers after a game exits do not extend Alt-Tab grace falsely.
        var hProcess = IntPtr.Zero;
        try
        {
            hProcess = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
            if (hProcess != IntPtr.Zero)
            {
                if (!GetExitCodeProcess(hProcess, out var exitCode) || exitCode != StillActive)
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(expectedProcName))
                {
                    return true;
                }

                var path = TryQueryFullProcessImageName(hProcess);
                var normOpen = GameDetectionClassifier.NormalizeProcessName(GamePaths.GetFileName(path));
                return string.IsNullOrWhiteSpace(normOpen)
                    || string.Equals(normOpen, expectedProcName, StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // Fall through to kernel fallback
        }
        finally
        {
            if (hProcess != IntPtr.Zero)
            {
                _ = CloseHandle(hProcess);
            }
        }

        // Anti-cheat protected process (OpenProcess refused): confirm via NtQuerySystemInformation(88)
        var details = _environment.GetProcessDetails(pid);
        if (!details.IsKnown)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(expectedProcName))
        {
            return true;
        }

        var norm = GameDetectionClassifier.NormalizeProcessName(details.FileName);
        return string.Equals(norm, expectedProcName, StringComparison.OrdinalIgnoreCase);
    }

    private GameRules GetRules(GameFilterLists filters)
    {
        var sources = Volatile.Read(ref _sources);
        var ignoreList = filters.IgnoreList;
        var ignoreSig = string.Join("|", ignoreList);

        if (ReferenceEquals(sources, _rulesSources)
            && string.Equals(ignoreSig, _rulesIgnoreSig, StringComparison.Ordinal))
        {
            return _rules;
        }

        var expandedIgnore = ignoreList
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(entry =>
            {
                var trimmed = entry.Trim();
                return trimmed.Contains('\\') || trimmed.Contains(':') || trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? trimmed
                    : trimmed + ".exe";
            })
            .ToArray();

        _rules = GameRules.Create(sources.KnownGames, sources.GameFolders, expandedIgnore);
        _rulesSources = sources;
        _rulesIgnoreSig = ignoreSig;
        return _rules;
    }

    private void RefreshSources(DateTimeOffset nowUtc)
    {
        if (Interlocked.Exchange(ref _isLoadingSources, 1) != 0)
        {
            return;
        }

        _sourcesLoadedAt = nowUtc;
        _ = Task.Run(() =>
        {
            try
            {
                var sources = WindowsGameSources.Load();
                if (!sources.IsSameAs(Volatile.Read(ref _sources)))
                {
                    Volatile.Write(ref _sources, sources);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"Failed to read game sources: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _isLoadingSources, 0);
            }
        });
    }

    private static bool MatchesRuleList(string? procName, string? windowTitle, IReadOnlyList<string> rules)
    {
        if (rules.Count == 0)
        {
            return false;
        }

        var procNorm = GameDetectionClassifier.NormalizeProcessName(procName);
        var procWithExe = string.IsNullOrEmpty(procNorm) ? string.Empty : procNorm + ".exe";
        var title = windowTitle ?? string.Empty;

        foreach (var rawRule in rules)
        {
            var rule = rawRule.Trim();
            if (string.IsNullOrEmpty(rule))
            {
                continue;
            }

            var ruleProc = GameDetectionClassifier.NormalizeProcessName(rule);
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

    private static IReadOnlyList<Win32ScreenWindow> GetVisibleScreenWindows()
    {
        var result = new List<Win32ScreenWindow>(32);
        var currentPid = Environment.ProcessId;

        EnumWindows((hwnd, _) =>
        {
            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd))
            {
                return true;
            }

            var threadId = (int)GetWindowThreadProcessId(hwnd, out var rawPid);
            var processId = (int)rawPid;
            if (processId <= 0 || processId == currentPid)
            {
                return true;
            }

            if (IsToolWindow(hwnd))
            {
                return true;
            }

            result.Add(new Win32ScreenWindow(hwnd, processId, threadId));
            return true;
        }, IntPtr.Zero);

        return result;
    }

    private sealed class Win32GameEnvironment : IGameEnvironment
    {
        private readonly DevicePathMap _devicePaths = new(
            GetDriveDevices,
            () => DateTimeOffset.UtcNow,
            TimeSpan.FromSeconds(30));

        public IScreenWindow? TryGetForegroundWindow()
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
            {
                return null;
            }

            var threadId = (int)GetWindowThreadProcessId(hwnd, out var rawPid);
            var pid = (int)rawPid;
            if (pid <= 0 || pid == Environment.ProcessId)
            {
                return null;
            }

            var win = new Win32ScreenWindow(hwnd, pid, threadId);
            return win.IsShellWindow() ? null : win;
        }

        public IEnumerable<IScreenWindow> GetVisibleWindows() => GetVisibleScreenWindows();

        public ProcessDetails GetProcessDetails(int processId)
        {
            string? path = null;
            DateTimeOffset? startTime = null;

            // 1. Limited query (fast when allowed; anti-cheat processes often refuse OpenProcess)
            var hProcess = IntPtr.Zero;
            try
            {
                hProcess = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
                if (hProcess != IntPtr.Zero)
                {
                    path = TryQueryFullProcessImageName(hProcess);
                    startTime = TryGetProcessStartTime(hProcess);
                }
            }
            catch
            {
                // Protected or exited process
            }
            finally
            {
                if (hProcess != IntPtr.Zero)
                {
                    _ = CloseHandle(hProcess);
                }
            }

            // 2. Anti-cheat-safe kernel fallback via NtQuerySystemInformation(SystemProcessIdInformation)
            // without opening a handle to the target process.
            string? exeFileName = null;
            if (path is null && TryGetKernelImagePath(processId) is { } imagePath)
            {
                path = _devicePaths.TryConvert(imagePath);
                if (path is null)
                {
                    exeFileName = GamePaths.GetFileName(imagePath);
                }
            }

            return new ProcessDetails(exeFileName, path, startTime);
        }

        public IReadOnlyDictionary<int, ProcessEntry>? TryListProcesses()
        {
            var snap = IntPtr.Zero;
            try
            {
                snap = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
                if (snap == IntPtr.Zero || snap == new IntPtr(-1))
                {
                    return null;
                }

                var processes = new Dictionary<int, ProcessEntry>(256);
                var entry = new PROCESSENTRY32W { DwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (!Process32First(snap, ref entry))
                {
                    return processes;
                }

                do
                {
                    var pid = (int)entry.Th32ProcessID;
                    var parentPid = (int)entry.Th32ParentProcessID;
                    var fileName = entry.SzExeFile ?? string.Empty;
                    processes[pid] = new ProcessEntry(parentPid, fileName);
                }
                while (Process32Next(snap, ref entry));

                return processes;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (snap != IntPtr.Zero && snap != new IntPtr(-1))
                {
                    _ = CloseHandle(snap);
                }
            }
        }

        public DateTimeOffset? TryGetStartTime(int processId)
        {
            var hProcess = IntPtr.Zero;
            try
            {
                hProcess = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
                return hProcess != IntPtr.Zero ? TryGetProcessStartTime(hProcess) : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hProcess != IntPtr.Zero)
                {
                    _ = CloseHandle(hProcess);
                }
            }
        }
    }

    private sealed class Win32ScreenWindow(nint handle, int processId, int threadId) : IScreenWindow
    {
        private string? _cachedClassName;
        private bool _hasClassName;

        public nint Handle => handle;

        public int ProcessId => processId;

        public int ThreadId => threadId;

        public int? TryResolveAppProcessId() =>
            UwpWindows.IsFrame(TryGetClassName())
                ? UwpWindows.ResolveAppProcessId(processId, CollectChildWindows(handle))
                : processId;

        public string? TryGetTitle()
        {
            var length = GetWindowTextLength(handle);
            if (length <= 0)
            {
                return null;
            }

            var buf = new StringBuilder(length + 1);
            return GetWindowText(handle, buf, buf.Capacity) > 0 ? buf.ToString() : null;
        }

        public string? TryGetMonitor()
        {
            var hMon = MonitorFromWindow(handle, 0);
            if (hMon == IntPtr.Zero)
            {
                return null;
            }

            return TryGetMonitorInfoEx(hMon, out var mi) && !string.IsNullOrWhiteSpace(mi.SzDevice)
                ? mi.SzDevice
                : null;
        }

        public ScreenRect? TryGetBounds() =>
            TryGetWindowRectWithDwm(handle, out var rect)
                ? new ScreenRect(rect.Left, rect.Top, rect.Right, rect.Bottom)
                : null;

        public ScreenRect? TryGetMonitorBounds()
        {
            var hMon = MonitorFromWindow(handle, 0);
            if (hMon == IntPtr.Zero || !TryGetMonitorInfoEx(hMon, out var mi))
            {
                return null;
            }

            var mr = mi.RcMonitor;
            return new ScreenRect(mr.Left, mr.Top, mr.Right, mr.Bottom);
        }

        public CoverStyle GetCoverStyle()
        {
            var exStyle = GetExtendedStyle(handle);
            var isClickThrough = (exStyle & WsExTransparent) != 0;
            var isLayered = (exStyle & WsExLayered) != 0;
            var isTopmost = (exStyle & WsExTopmost) != 0;
            var isNoActivate = (exStyle & WsExNoActivate) != 0;

            if (!isLayered || isClickThrough)
            {
                return new CoverStyle(isClickThrough, isLayered, isTopmost, isNoActivate);
            }

            if (!TryGetLayeredAttributes(handle, out var alpha, out var isColorKeyed))
            {
                return new CoverStyle(isClickThrough, true, isTopmost, isNoActivate, null, false);
            }

            return new CoverStyle(isClickThrough, true, isTopmost, isNoActivate, alpha, isColorKeyed);
        }

        public bool IsShellWindow() =>
            TryGetClassName() is { } cls && AfterglowSystemWindowClasses.Contains(cls);

        public nint GetRootOwnerHandle()
        {
            var owner = GetAncestor(handle, GaRootOwner);
            return owner != IntPtr.Zero ? owner : handle;
        }

        public bool IsShown() =>
            IsWindow(handle)
            && IsWindowVisible(handle)
            && !IsIconic(handle)
            && !IsCloaked(handle)
            && GetWindowRect(handle, out var rect)
            && (rect.Right - rect.Left) >= MinShownSize
            && (rect.Bottom - rect.Top) >= MinShownSize;

        public bool IsExclusiveOrBorderless()
        {
            if (TryGetBounds() is not { IsEmpty: false } bounds || TryGetMonitorBounds() is not { IsEmpty: false } monitor)
            {
                return false;
            }

            const int tol = 2;
            var coversMonitor = bounds.Left <= monitor.Left + tol
                && bounds.Top <= monitor.Top + tol
                && bounds.Right >= monitor.Right - tol
                && bounds.Bottom >= monitor.Bottom - tol
                && bounds.Width >= monitor.Width - 4
                && bounds.Height >= monitor.Height - 4;
            if (!coversMonitor)
            {
                return false;
            }

            var style = GetWindowStyle(handle);
            var exStyle = GetExtendedStyle(handle);
            var hasNoCaptionOrFrame = (style & WsCaption) == 0 && (style & WsThickFrame) == 0;
            var isExclusive = hasNoCaptionOrFrame && (style & WsPopup) != 0 && (exStyle & WsExTopmost) != 0;
            var isBorderless = hasNoCaptionOrFrame || (style & WsCaption) == 0;
            return isExclusive || isBorderless;
        }

        private string? TryGetClassName()
        {
            if (_hasClassName)
            {
                return _cachedClassName;
            }

            _hasClassName = true;
            var buf = new StringBuilder(256);
            _cachedClassName = GetClassName(handle, buf, buf.Capacity) > 0 ? buf.ToString() : null;
            return _cachedClassName;
        }
    }

    private static IReadOnlyList<(string? ClassName, int ProcessId)> CollectChildWindows(nint frameHwnd)
    {
        var children = new List<(string? ClassName, int ProcessId)>(4);
        var buf = new StringBuilder(128);
        EnumChildWindows(frameHwnd, (childHwnd, lParam) =>
        {
            _ = GetWindowThreadProcessId(childHwnd, out var childPid);
            buf.Clear();
            var className = GetClassName(childHwnd, buf, buf.Capacity) > 0 ? buf.ToString() : null;
            children.Add((className, (int)childPid));
            return children.Count < 64;
        }, IntPtr.Zero);
        return children;
    }

    private static string? TryGetKernelImagePath(int processId)
    {
        if (processId <= 0)
        {
            return null;
        }

        const int systemProcessIdInformation = 88;
        const int statusInfoLengthMismatch = unchecked((int)0xC0000004);
        var bufferSize = 1024;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(bufferSize);
            try
            {
                var info = new SystemProcessIdInformation
                {
                    ProcessId = processId,
                    ImageName = new UnicodeString
                    {
                        Length = 0,
                        MaximumLength = (ushort)bufferSize,
                        Buffer = buffer
                    }
                };

                var status = NtQuerySystemInformation(
                    systemProcessIdInformation,
                    ref info,
                    Marshal.SizeOf<SystemProcessIdInformation>(),
                    out _);

                if (status == statusInfoLengthMismatch && info.ImageName.MaximumLength > bufferSize)
                {
                    bufferSize = info.ImageName.MaximumLength;
                    continue;
                }

                if (status != 0 || info.ImageName.Length == 0)
                {
                    return null;
                }

                var imagePath = Marshal.PtrToStringUni(buffer, info.ImageName.Length / 2);
                return string.IsNullOrWhiteSpace(imagePath) ? null : imagePath;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return null;
    }

    private static IReadOnlyDictionary<string, string> GetDriveDevices()
    {
        var devices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new char[1024];

        foreach (var root in Environment.GetLogicalDrives())
        {
            if (root.Length < 2 || root[1] != ':')
            {
                continue;
            }

            var drive = root[..2];
            try
            {
                var length = QueryDosDevice(drive, buffer, buffer.Length);
                if (length == 0)
                {
                    continue;
                }

                var target = new string(buffer, 0, (int)length).Split('\0')[0];
                if (target.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
                {
                    devices[drive] = target;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                break;
            }
        }

        return devices;
    }

    private static string? TryQueryFullProcessImageName(IntPtr hProcess)
    {
        var buf = new char[1024];
        var size = buf.Length;
        return QueryFullProcessImageName(hProcess, 0, buf, ref size) && size > 0
            ? new string(buf, 0, size)
            : null;
    }

    private static DateTimeOffset? TryGetProcessStartTime(IntPtr hProcess) =>
        GetProcessTimes(hProcess, out var creationTime, out _, out _, out _) && creationTime > 0
            ? DateTimeOffset.FromFileTime(creationTime)
            : null;

    private static bool TryGetMonitorInfoEx(IntPtr hMon, out MONITORINFOEXW info)
    {
        info = new MONITORINFOEXW
        {
            CbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>(),
            SzDevice = string.Empty
        };
        return GetMonitorInfo(hMon, ref info);
    }

    private static bool TryGetWindowRectWithDwm(nint hwnd, out RECT rect)
    {
        try
        {
            if (DwmGetWindowAttributeRect(hwnd, DwmwaExtendedFrameBounds, out rect, Marshal.SizeOf<RECT>()) == 0
                && rect.Right > rect.Left
                && rect.Bottom > rect.Top)
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }

        return GetWindowRect(hwnd, out rect) && rect.Right > rect.Left && rect.Bottom > rect.Top;
    }

    private static bool IsCloaked(nint hwnd)
    {
        try
        {
            return DwmGetWindowAttributeInt(hwnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0
                && cloaked != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool IsToolWindow(nint hwnd) =>
        (GetExtendedStyle(hwnd) & WsExToolWindow) != 0;

    private static long GetWindowStyle(nint hwnd) =>
        IntPtr.Size == 8
            ? (long)GetWindowLongPtr(hwnd, GwlStyle)
            : GetWindowLong32(hwnd, GwlStyle);

    private static long GetExtendedStyle(nint hwnd) =>
        IntPtr.Size == 8
            ? (long)GetWindowLongPtr(hwnd, GwlExStyle)
            : GetWindowLong32(hwnd, GwlExStyle);

    private static bool TryGetLayeredAttributes(nint hwnd, out byte? alpha, out bool isColorKeyed)
    {
        alpha = null;
        isColorKeyed = false;
        try
        {
            if (!GetLayeredWindowAttributes(hwnd, out _, out var rawAlpha, out var flags))
            {
                return false;
            }

            alpha = (flags & LwaAlpha) != 0 ? rawAlpha : (byte)255;
            isColorKeyed = (flags & LwaColorKey) != 0;
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public uint CbSize;
        public RECT RcMonitor;
        public RECT RcWork;
        public uint DwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string SzDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint DwSize;
        public uint CntUsage;
        public uint Th32ProcessID;
        public IntPtr Th32DefaultHeapID;
        public uint Th32ModuleID;
        public uint CntThreads;
        public uint Th32ParentProcessID;
        public int PcPriClassBase;
        public uint DwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string SzExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemProcessIdInformation
    {
        public nint ProcessId;
        public UnicodeString ImageName;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumChildWindows(nint hWndParent, EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFOEXW lpmi);

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetLayeredWindowAttributes(
        nint hwnd,
        out uint pcrKey,
        out byte pbAlpha,
        out uint pdwFlags);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextLengthW")]
    private static extern int GetWindowTextLength(nint hWnd);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")]
    private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
    private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetWindowAttributeInt(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetWindowAttributeRect(nint hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(nint hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(
        nint hProcess,
        out long lpCreationTime,
        out long lpExitTime,
        out long lpKernelTime,
        out long lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageName(nint hProcess, int dwFlags, [Out] char[] lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryDosDeviceW")]
    private static extern uint QueryDosDevice(string lpDeviceName, [Out] char[] lpTargetPath, int ucchMax);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass,
        ref SystemProcessIdInformation systemInformation,
        int systemInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
    private static extern bool Process32First(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
    private static extern bool Process32Next(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);
}
