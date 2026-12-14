using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class GameDetectionAndRdpTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 2, 0, 0, TimeSpan.Zero);

    private static SystemTelemetrySnapshot MakeTelemetry(
        TimeSpan? inputIdle = null,
        double cpu = 2.0,
        double gpu = 2.0,
        double netKBps = 5.0,
        double diskMBps = 0.2,
        IReadOnlyList<string>? audioApps = null,
        bool isFullscreen = false,
        string? fullscreenApp = null,
        IReadOnlyList<ExternalRequestInfo>? externalRequests = null,
        GameDetectionSnapshot? game = null,
        RemoteSessionSnapshot? rdp = null)
    {
        var idle = inputIdle ?? TimeSpan.FromMinutes(10);
        var reqs = externalRequests ?? [];
        var callers = reqs.Select(r => r.CallerName).ToList();
        return new SystemTelemetrySnapshot(
            SampledUtc: T0,
            CpuUsagePercent: cpu,
            TotalNetworkKBps: netKBps,
            AdapterNetworkKBps: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            HasBattery: false,
            IsOnBattery: false,
            BatteryPercent: 100,
            RunningProcessNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            RawLastInputIdle: idle,
            KeyboardIdle: idle,
            MouseIdle: idle,
            ControllerIdle: TimeSpan.MaxValue,
            HasConnectedController: false,
            CursorX: 400,
            CursorY: 300,
            LastCursorDeltaPx: 0,
            LastMouseMoveIgnoredAsJitter: false,
            ActiveAudioPlaybackApps: audioApps ?? [],
            MaxAudioPeakLevel: audioApps is { Count: > 0 } ? 0.25 : 0.0,
            IsFullscreenAppActive: isFullscreen,
            FullscreenAppName: fullscreenApp,
            UserNotificationStateText: isFullscreen ? "RunningD3DFullScreen" : "AcceptsNotifications",
            HasActiveExternalBlockingRequests: callers.Count > 0,
            ActiveExternalRequestCallers: callers,
            ActivePowerPlanGuid: null,
            ActivePowerPlanName: "Balanced",
            GpuUsagePercent: gpu,
            IsGpuTelemetryAvailable: true,
            DiskIoMBps: diskMBps,
            IsDiskTelemetryAvailable: true,
            ExternalRequests: reqs,
            GameDetection: game,
            RemoteSession: rdp);
    }

    [Fact]
    public void GameClassifier_DetectsKnownGameFromGameBar_AndIgnoresArbitraryFullscreenWindows()
    {
        var classifier = new GameDetectionClassifier();
        var rules = GameRules.Create(
            knownGames: [new GameLocation(@"D:\Battle Net\World of Warcraft\_classic_\WowClassic.exe", "Game Bar")],
            gameFolders: null,
            nonGames: null);

        var wowCandidate = new WindowCandidate(
            ProcessId: 4010,
            ProcessName: "WowClassic",
            ExecutablePath: @"D:\Battle Net\World of Warcraft\_classic_\WowClassic.exe",
            ParentProcessName: "explorer",
            WindowTitle: "World of Warcraft",
            WindowClassName: "GxWindowClass",
            IsForeground: false,
            IsVisible: true,
            IsMinimized: false,
            IsCloaked: false,
            CoversMonitorBounds: true,
            IsBorderlessOrPopupStyle: true,
            IsExclusiveFullscreenStyle: true);

        var snap = classifier.Evaluate(
            [wowCandidate],
            new HashSet<int> { 4010 },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "wowclassic" },
            new GameFilterLists(),
            TimeSpan.FromSeconds(5),
            75,
            T0,
            rules);

        Assert.True(snap.IsGameDetected);
        Assert.False(snap.IsInAltTabGrace);
        Assert.Equal(GameDetectionLayer.KnownGame, snap.MatchedLayer);
        Assert.Equal("Known to Game Bar", snap.MatchedRuleReason);
        Assert.Equal("wowclassic", snap.ProcessName);

        // An unknown fullscreen/borderless app NOT in any game source or launcher tree must NOT be blindly flagged
        classifier.Reset();
        var unknownFullscreen = new WindowCandidate(
            ProcessId: 4020,
            ProcessName: "unknown-kiosk",
            ExecutablePath: @"D:\Tools\unknown-kiosk.exe",
            ParentProcessName: "explorer",
            WindowTitle: "Kiosk Viewer",
            WindowClassName: "EngineWindowClass",
            IsForeground: true,
            IsVisible: true,
            IsMinimized: false,
            IsCloaked: false,
            CoversMonitorBounds: true,
            IsBorderlessOrPopupStyle: true,
            IsExclusiveFullscreenStyle: false);

        var unknownSnap = classifier.Evaluate(
            [unknownFullscreen],
            new HashSet<int> { 4020 },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "unknown-kiosk" },
            new GameFilterLists(),
            TimeSpan.FromSeconds(2),
            75,
            T0,
            rules);

        Assert.False(unknownSnap.IsGameDetected);
        Assert.Equal(GameDetectionLayer.None, unknownSnap.MatchedLayer);
    }

    [Fact]
    public void AfterglowLibraries_ParsesSteamVdfEpicManifestsRiotInstalls_AndProcessTreePreventsPidReuse()
    {
        var steamFolders = GameLibraries.ParseSteamLibraryFolders(
            """
            "libraryfolders"
            {
                "0"
                {
                    "path" "C:\\Program Files (x86)\\Steam"
                }
                "1" "D:\\SteamLibrary\\"
            }
            """);
        Assert.Equal(2, steamFolders.Count);
        Assert.Contains(@"C:\Program Files (x86)\Steam\steamapps\common", steamFolders, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(@"D:\SteamLibrary\steamapps\common", steamFolders, StringComparer.OrdinalIgnoreCase);

        var epicGame = GameLibraries.ParseEpicManifest(
            """{ "InstallLocation": "D:\\EpicGames\\Hades", "LaunchExecutable": "Hades.exe", "AppCategories": ["games"] }""");
        Assert.NotNull(epicGame);
        Assert.Equal(@"D:\EpicGames\Hades\Hades.exe", epicGame!.Value.LaunchExecutableFilePath);

        var unrealEditor = GameLibraries.ParseEpicManifest(
            """{ "InstallLocation": "D:\\EpicGames\\UE_5.5", "LaunchExecutable": "UnrealEditor.exe", "AppCategories": ["editors"] }""");
        Assert.Null(unrealEditor);

        var riotFolders = GameLibraries.ParseRiotClientInstalls(
            """{ "associated_client": { "C:/Riot Games/VALORANT/live/": "valorant" } }""");
        Assert.Single(riotFolders);
        Assert.Equal(@"C:\Riot Games\VALORANT\live", riotFolders[0]);

        // Broad folders including Program Files\WindowsApps MUST fail IsSafeGameFolder
        Assert.False(GamePaths.IsSafeGameFolder(@"C:\Program Files\WindowsApps"));
        Assert.False(GamePaths.IsSafeGameFolder(@"C:\Program Files"));
        Assert.False(GamePaths.IsSafeGameFolder(@"C:\Windows"));
        Assert.False(GamePaths.IsSafeGameFolder(@"C:\Users\Alice\Downloads"));
        Assert.True(GamePaths.IsSafeGameFolder(@"D:\SteamLibrary\steamapps\common"));
        Assert.True(GamePaths.IsSafeGameFolder(@"C:\XboxGames"));

        // ProcessTree must reject recycled parent PID whose StartTime is AFTER the child's StartTime
        var tree = new ProcessTree(new Dictionary<int, ProcessEntry>
        {
            [200] = new ProcessEntry(100, "customgame.exe", T0),
            [100] = new ProcessEntry(0, "steam.exe", T0.AddMinutes(5)), // reused PID started AFTER child!
        });
        var rules = GameRules.Create(null, null, null);
        Assert.False(rules.Match(new GameCandidate(200, "customgame.exe", @"D:\Custom\customgame.exe"), () => tree).IsMatched);
    }

    [Fact]
    public void GameClassifier_ExcludesNonGameFullscreenShellBrowserAndMediaPlayers()
    {
        var classifier = new GameDetectionClassifier();
        var candidates = new[]
        {
            new WindowCandidate(101, "explorer", @"C:\Windows\explorer.exe", null, "Desktop", "WorkerW", true, true, false, false, true, true, false),
            new WindowCandidate(102, "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "explorer", "Video Stream", "Chrome_WidgetWin_1", true, true, false, false, true, true, false),
            new WindowCandidate(103, "vlc", @"C:\Program Files\VideoLAN\VLC\vlc.exe", "explorer", "Movie.mkv", "Qt6QWindowIcon", false, true, false, false, true, true, false)
        };

        var snap = classifier.Evaluate(
            candidates,
            new HashSet<int> { 101, 102, 103 },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "explorer", "chrome", "vlc" },
            new GameFilterLists(),
            TimeSpan.FromSeconds(10),
            75,
            T0);

        Assert.False(snap.IsGameDetected);
        Assert.Equal(GameDetectionLayer.None, snap.MatchedLayer);
    }

    [Fact]
    public void GameClassifier_DetectsLayer2LibraryPathAndLauncherChildWithVisibleWindow()
    {
        var classifier = new GameDetectionClassifier();
        var libraryCandidate = new WindowCandidate(
            ProcessId: 5001,
            ProcessName: "strategy-title",
            ExecutablePath: @"D:\GameLibrary\steamapps\common\StrategyTitle\strategy-title.exe",
            ParentProcessName: "explorer",
            WindowTitle: "Strategy Title",
            WindowClassName: "StrategyWnd",
            IsForeground: true,
            IsVisible: true,
            IsMinimized: false,
            IsCloaked: false,
            CoversMonitorBounds: false,
            IsBorderlessOrPopupStyle: false,
            IsExclusiveFullscreenStyle: false);

        var rules = GameRules.Create(
            knownGames: null,
            gameFolders: [new GameLocation(@"D:\GameLibrary\steamapps\common", "Steam")],
            nonGames: null);

        var snap1 = classifier.Evaluate(
            [libraryCandidate],
            new HashSet<int> { 5001 },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "strategy-title" },
            new GameFilterLists(),
            TimeSpan.FromSeconds(5),
            75,
            T0,
            rules);

        Assert.True(snap1.IsGameDetected);
        Assert.Equal(GameDetectionLayer.GameFolder, snap1.MatchedLayer);
        Assert.Equal("Installed in Steam library", snap1.MatchedRuleReason);

        classifier.Reset();
        var launcherChildCandidate = new WindowCandidate(
            ProcessId: 5002,
            ProcessName: "indie-coop",
            ExecutablePath: @"E:\CustomFolder\indie-coop.exe",
            ParentProcessName: "galaxyclient",
            WindowTitle: "Indie Co-op",
            WindowClassName: "CoopWnd",
            IsForeground: true,
            IsVisible: true,
            IsMinimized: false,
            IsCloaked: false,
            CoversMonitorBounds: false,
            IsBorderlessOrPopupStyle: false,
            IsExclusiveFullscreenStyle: false);

        var snap2 = classifier.Evaluate(
            [launcherChildCandidate],
            new HashSet<int> { 5002 },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "indie-coop" },
            new GameFilterLists(),
            TimeSpan.FromSeconds(5),
            75,
            T0,
            rules);

        Assert.True(snap2.IsGameDetected);
        Assert.Equal(GameDetectionLayer.Launcher, snap2.MatchedLayer);
        Assert.Equal("Started by galaxyclient.exe", snap2.MatchedRuleReason);
    }

    [Fact]
    public void GameClassifier_IgnoresBackgroundLauncherWithNoVisibleWindow()
    {
        var classifier = new GameDetectionClassifier();
        var candidates = new[]
        {
            // Launcher itself with a visible window must NOT trigger as a game
            new WindowCandidate(6001, "steam", @"C:\Games\Steam\steam.exe", "explorer", "Steam", "vguiPopupWindow", false, true, false, false, false, false, false),
            // Background game/updater process with no visible window must NOT trigger Layer 2
            new WindowCandidate(6002, "bg-updater", @"D:\steamapps\common\Game\bg-updater.exe", "steam", "Updater", "UpdaterWnd", false, false, false, false, false, false, false)
        };

        var snap = classifier.Evaluate(
            candidates,
            new HashSet<int> { 6001, 6002 },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "steam", "bg-updater" },
            new GameFilterLists(),
            TimeSpan.FromSeconds(5),
            75,
            T0);

        Assert.False(snap.IsGameDetected);
    }

    [Fact]
    public void GameClassifier_UserAllowlistForcesDetectionAndIgnoreListSuppressesFalsePositives()
    {
        var classifier = new GameDetectionClassifier();
        var customApp = new WindowCandidate(
            7001, "custom-engine-tool", @"C:\Tools\custom-engine-tool.exe", "explorer", "My Sandbox Viewport", "CustomWnd",
            true, true, false, false, false, false, false);

        // Allowlist matches windowed app by exe name
        var allowSnap = classifier.Evaluate(
            [customApp],
            new HashSet<int> { 7001 },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "custom-engine-tool" },
            new GameFilterLists { Allowlist = ["custom-engine-tool.exe"] },
            TimeSpan.FromSeconds(5),
            75,
            T0);

        Assert.True(allowSnap.IsGameDetected);
        Assert.Equal(GameDetectionLayer.UserAllowlist, allowSnap.MatchedLayer);

        // Ignore List overrides even Allowlist and Fullscreen
        classifier.Reset();
        var fullscreenMatch = customApp with { CoversMonitorBounds = true, IsBorderlessOrPopupStyle = true };
        var ignoreSnap = classifier.Evaluate(
            [fullscreenMatch],
            new HashSet<int> { 7001 },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "custom-engine-tool" },
            new GameFilterLists { Allowlist = ["custom-engine-tool"], IgnoreList = ["Sandbox Viewport"] },
            TimeSpan.FromSeconds(5),
            75,
            T0);

        Assert.False(ignoreSnap.IsGameDetected);
    }

    [Fact]
    public void GameClassifier_PreservesAltTabGraceWhileRunningAndExpiresAfterWindow()
    {
        var classifier = new GameDetectionClassifier();
        var game = new WindowCandidate(
            8001, "action-title", @"D:\steamapps\common\Action\action-title.exe", "steam", "Action Title", "ActionWnd",
            true, true, false, false, true, true, true);
        var pids = new HashSet<int> { 8001, 9001 };
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "action-title", "notepad" };

        var initial = classifier.Evaluate([game], pids, names, new GameFilterLists(), TimeSpan.FromSeconds(1), 60, T0);
        Assert.True(initial.IsGameDetected);
        Assert.False(initial.IsInAltTabGrace);

        // User Alt-Tabs to a windowed text editor while the game is minimized/backgrounded, still running
        var minimizedGame = game with { IsForeground = false, IsMinimized = true, IsVisible = false };
        var editor = new WindowCandidate(9001, "notepad", @"C:\Windows\System32\notepad.exe", "explorer", "Notes", "Notepad", true, true, false, false, false, false, false);

        var duringGrace = classifier.Evaluate([minimizedGame, editor], pids, names, new GameFilterLists(), TimeSpan.FromSeconds(5), 60, T0.AddSeconds(30));
        Assert.True(duringGrace.IsGameDetected);
        Assert.True(duringGrace.IsInAltTabGrace);
        Assert.Equal("action-title", duringGrace.ProcessName);

        // After 60s Alt-Tab grace window expires
        var afterGrace = classifier.Evaluate([minimizedGame, editor], pids, names, new GameFilterLists(), TimeSpan.FromSeconds(5), 60, T0.AddSeconds(70));
        Assert.False(afterGrace.IsGameDetected);
    }

    [Fact]
    public void Heuristic_HoldsAwakeDuringActiveGameplayAndAltTabGrace()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        var config = new HeuristicConfig { EnableGameDetection = true, UnattendedGameFallbackMinutes = 60 };
        var game = new GameDetectionSnapshot(true, true, GameDetectionLayer.BorderlessWindowed, "sample-game", "Sample", "Borderless (Alt-Tab grace)", true, 4020);
        var telemetry = MakeTelemetry(inputIdle: TimeSpan.FromMinutes(10), cpu: 2.0, gpu: 2.0, game: game);

        var res = eval.Evaluate(config, telemetry, T0.AddMinutes(10));
        Assert.Equal(HeuristicPhase.ActiveUse, res.Phase);
        Assert.False(res.IsUnattendedGameFallbackActive);
        Assert.Contains("sample-game", res.PlainEnglishSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Alt-Tab", res.GameStatusNote, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Heuristic_UnattendedGameMenuFallback_OverridesStaticGpuCeilingAndTriggersCountdown()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        var config = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Balanced, // 10m quiet target
            EnableGameDetection = true,
            UnattendedGameFallbackMinutes = 60,
            EnableGpuSignal = true
        };

        var game = new GameDetectionSnapshot(
            true, false, GameDetectionLayer.ExclusiveFullscreen, "paused-game", "Paused Title Menu", "Exclusive fullscreen", true, 5050);

        // Game has been sitting on a high-GPU 3D pause screen for 61 minutes with zero user input,
        // holding its own looping audio and DISPLAY request, while Disk & Network remain completely quiet.
        var telemetry = MakeTelemetry(
            inputIdle: TimeSpan.FromMinutes(61),
            cpu: 12.0,
            gpu: 68.0, // > 45% HardCeilingGpuPercent!
            netKBps: 5.0,
            diskMBps: 0.2,
            audioApps: ["paused-game.exe"],
            isFullscreen: true,
            fullscreenApp: "paused-game",
            externalRequests: [new ExternalRequestInfo("paused-game.exe", PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System, false)],
            game: game);

        var t = T0;
        HeuristicEvaluationResult? latest = null;
        for (var min = 0; min <= 11; min++)
        {
            latest = eval.Evaluate(config, telemetry with { SampledUtc = t }, t);
            t = t.AddMinutes(1);
        }

        Assert.NotNull(latest);
        Assert.True(latest!.IsUnattendedGameFallbackActive);
        Assert.Equal(HeuristicPhase.PreSleepCountdown, latest.Phase);
        Assert.True(latest.ShouldTriggerSleepWarning);
        Assert.Contains("unattended menu fallback", latest.GameStatusNote, StringComparison.OrdinalIgnoreCase);
        var gpuRow = latest.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyGpu);
        Assert.False(gpuRow.IsRelativeSurge);
        Assert.Equal(0, gpuRow.EffectiveContribution);
    }

    [Fact]
    public void Heuristic_UnattendedGameMenuFallback_StillHoldsWhenNonGameMediaOrDiskNetworkActive()
    {
        var tracker = new HeuristicBaselineTracker(null, T0);
        var eval = new HeuristicAutoSleepEvaluator(tracker);
        eval.Reset(T0);

        var config = new HeuristicConfig
        {
            EnableGameDetection = true,
            UnattendedGameFallbackMinutes = 60
        };
        var game = new GameDetectionSnapshot(true, false, GameDetectionLayer.LibraryPathOrLauncher, "paused-game", "Menu", "Library path", false, 5050);

        // Case 1: Heavy Disk/Network work (e.g., background patch/download) blocks unattended fallback -> BackgroundWork hold
        var activeNet = MakeTelemetry(inputIdle: TimeSpan.FromMinutes(65), netKBps: 3000.0, gpu: 60.0, game: game);
        var netRes = eval.Evaluate(config, activeNet, T0.AddSeconds(20));
        Assert.False(netRes.IsUnattendedGameFallbackActive);
        Assert.Equal(HeuristicPhase.BackgroundWork, netRes.Phase);
        Assert.True(netRes.ShouldHoldSystemAwake);

        // Case 2: Separate non-game audio app playing -> Tier-1 ActiveUse hold
        var separateAudio = MakeTelemetry(inputIdle: TimeSpan.FromMinutes(65), audioApps: ["mediaplayer"], game: game);
        var audioRes = eval.Evaluate(config, separateAudio, T0.AddSeconds(21));
        Assert.False(audioRes.IsUnattendedGameFallbackActive);
        Assert.Equal(HeuristicPhase.ActiveUse, audioRes.Phase);
    }

    [Fact]
    public void AutoSleep_PausesDuringActiveGameAndAllowsSleepAfterUnattendedMenuFallback()
    {
        var evaluator = new AutoSleepEvaluator();
        evaluator.Reset(T0);

        var config = new AutoSleepConfig
        {
            SleepIdleFilter = IdleInputFilter.KeyboardOrMouse,
            SleepIdleMinutes = 15,
            EnableGameDetection = true,
            EnableUnattendedGameFallback = true,
            UnattendedGameFallbackMinutes = 60
        };

        var game = new GameDetectionSnapshot(true, false, GameDetectionLayer.ExclusiveFullscreen, "paused-game", "Menu", "Exclusive fullscreen", true, 6060);

        // At 20m idle (< 60m fallback), active game pauses Auto-Sleep even with >15m input idle
        var activeSnap = MakeTelemetry(inputIdle: TimeSpan.FromMinutes(20), audioApps: ["paused-game.exe"], isFullscreen: true, fullscreenApp: "paused-game", game: game);
        var pausedRes = evaluator.Evaluate(config, activeSnap, T0.AddMinutes(20));
        Assert.False(pausedRes.ShouldTriggerSleepWarning);
        Assert.False(pausedRes.IsUnattendedGameFallbackActive);
        Assert.Contains("Paused: active game", pausedRes.SuppressedByReason, StringComparison.OrdinalIgnoreCase);

        // At 62m idle (>= 60m fallback), unattended menu fallback lifts game's own audio/fullscreen hold -> triggers sleep countdown
        var fallbackSnap = MakeTelemetry(inputIdle: TimeSpan.FromMinutes(62), audioApps: ["paused-game.exe"], isFullscreen: true, fullscreenApp: "paused-game", game: game);
        var fallbackRes = evaluator.Evaluate(config, fallbackSnap, T0.AddMinutes(62));
        Assert.True(fallbackRes.IsUnattendedGameFallbackActive);
        Assert.Null(fallbackRes.SuppressedByReason);
        Assert.True(fallbackRes.ShouldTriggerSleepWarning);
    }

    [Fact]
    public void HeuristicAndAutoSleep_HoldDuringActiveRdpSession_AndReleaseWhenDisconnectedOrIdleFallbackReached()
    {
        var rdpActive = new RemoteSessionSnapshot(true, "RDP", "WORKSTATION-REMOTE", 1);
        var rdpOff = new RemoteSessionSnapshot(false, null, null, 0);

        // 1. Heuristic holds indefinitely when RdpIdleFallbackMinutes == 0, releases after idle fallback when set
        var hTracker = new HeuristicBaselineTracker(null, T0);
        var hEval = new HeuristicAutoSleepEvaluator(hTracker);
        hEval.Reset(T0);
        var hCfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, RespectActiveRdpSession = true, RdpIdleFallbackMinutes = 0 };

        var rdpHoldRes = hEval.Evaluate(hCfg, MakeTelemetry(inputIdle: TimeSpan.FromMinutes(30), rdp: rdpActive), T0.AddMinutes(30));
        Assert.Equal(HeuristicPhase.ActiveUse, rdpHoldRes.Phase);
        Assert.Contains("Remote Desktop (RDP)", rdpHoldRes.PlainEnglishSummary, StringComparison.OrdinalIgnoreCase);

        // Enable 20m RDP idle fallback -> idle 30m allows transition to QuietObservation
        hCfg.RdpIdleFallbackMinutes = 20;
        var rdpFallbackRes = hEval.Evaluate(hCfg, MakeTelemetry(inputIdle: TimeSpan.FromMinutes(30), rdp: rdpActive), T0.AddMinutes(31));
        Assert.Equal(HeuristicPhase.QuietObservation, rdpFallbackRes.Phase);
        Assert.Contains("sleep allowed", rdpFallbackRes.RdpStatusNote, StringComparison.OrdinalIgnoreCase);

        // 2. Auto-Sleep pauses while RDP active and releases once disconnected
        var asEval = new AutoSleepEvaluator();
        asEval.Reset(T0);
        var asCfg = new AutoSleepConfig { SleepIdleMinutes = 15, RespectActiveRdpSession = true, RdpIdleFallbackMinutes = 0 };

        var asPaused = asEval.Evaluate(asCfg, MakeTelemetry(inputIdle: TimeSpan.FromMinutes(25), rdp: rdpActive), T0.AddMinutes(25));
        Assert.False(asPaused.ShouldTriggerSleepWarning);
        Assert.Contains("Remote Desktop (RDP)", asPaused.SuppressedByReason, StringComparison.OrdinalIgnoreCase);

        var asAfterDisconnect = asEval.Evaluate(asCfg, MakeTelemetry(inputIdle: TimeSpan.FromMinutes(45), rdp: rdpOff), T0.AddMinutes(45));
        Assert.Null(asAfterDisconnect.SuppressedByReason);
        Assert.True(asAfterDisconnect.ShouldTriggerSleepWarning);
    }

    [Fact]
    public void RemoteStreamingSession_HoldsLikeRdp_AndIsNamedAsStreaming()
    {
        var streaming = new RemoteSessionSnapshot(false, null, null, 0, StreamingHost: "Sunshine");
        var hEval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        hEval.Reset(T0);
        var hCfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, RespectActiveRdpSession = true, RdpIdleFallbackMinutes = 0 };

        var hold = hEval.Evaluate(hCfg, MakeTelemetry(inputIdle: TimeSpan.FromMinutes(30), rdp: streaming), T0.AddMinutes(30));
        Assert.Equal(HeuristicPhase.ActiveUse, hold.Phase);
        Assert.Contains("remote streaming session (Sunshine)", hold.PlainEnglishSummary, StringComparison.OrdinalIgnoreCase);

        var asEval = new AutoSleepEvaluator();
        asEval.Reset(T0);
        var asCfg = new AutoSleepConfig { SleepIdleMinutes = 15, RespectActiveRdpSession = true, RdpIdleFallbackMinutes = 0 };
        var paused = asEval.Evaluate(asCfg, MakeTelemetry(inputIdle: TimeSpan.FromMinutes(25), rdp: streaming), T0.AddMinutes(25));
        Assert.False(paused.ShouldTriggerSleepWarning);
        Assert.Contains("Sunshine", paused.SuppressedByReason, StringComparison.OrdinalIgnoreCase);
    }

    // A game streamed to another device: you stop streaming at streamStop (its injected input stops with it), and the
    // host's session is seen to end a minute later, once its traffic has gone quiet.
    private static readonly GameDetectionSnapshot StreamedGame = new(
        true, false, GameDetectionLayer.ExclusiveFullscreen, "streamed-game", "Streamed Title", "Exclusive fullscreen", true, 7070);

    private static readonly RemoteSessionSnapshot SunshineLive = new(false, null, null, 0, StreamingHost: "Sunshine");

    private static HeuristicConfig StreamGameConfig() => new()
    {
        Sensitivity = HeuristicSensitivity.Balanced,
        EnableGameDetection = true,
        UnattendedGameFallbackMinutes = 60,
        RespectActiveRdpSession = true,
        EnableGpuSignal = true
    };

    private static SystemTelemetrySnapshot StreamedGameTick(DateTimeOffset now, DateTimeOffset lastInputUtc, bool streaming, double netKBps = 5.0) =>
        MakeTelemetry(
            inputIdle: now - lastInputUtc, cpu: 12.0, gpu: 68.0, netKBps: netKBps,
            audioApps: ["streamed-game.exe"], isFullscreen: true, fullscreenApp: "streamed-game",
            game: StreamedGame, rdp: streaming ? SunshineLive : null) with { SampledUtc = now };

    [Fact]
    public void GameLeftOpenAfterStreamEnds_StopsCountingAsPlayedAfterGrace()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        var cfg = StreamGameConfig();
        var streamStop = T0.AddMinutes(30);

        var during = eval.Evaluate(cfg, StreamedGameTick(T0.AddMinutes(29), T0.AddMinutes(29), streaming: true), T0.AddMinutes(29));
        Assert.Equal(HeuristicPhase.ActiveUse, during.Phase);

        var ended = streamStop.AddMinutes(1);
        HeuristicEvaluationResult res = null!;
        for (var t = ended; t < ended + TimeSpan.FromMinutes(cfg.StreamEndedGraceMinutes); t = t.AddSeconds(30))
        {
            res = eval.Evaluate(cfg, StreamedGameTick(t, streamStop, streaming: false), t);
            Assert.False(res.IsUnattendedGameFallbackActive);
            Assert.Contains("Active gameplay", res.GameStatusNote, StringComparison.Ordinal);
        }

        var t2 = ended + TimeSpan.FromMinutes(cfg.StreamEndedGraceMinutes);
        res = eval.Evaluate(cfg, StreamedGameTick(t2, streamStop, streaming: false), t2);
        Assert.True(res.IsUnattendedGameFallbackActive);
        Assert.Contains("after the stream ended", res.GameStatusNote, StringComparison.Ordinal);
        Assert.False(res.ShouldHoldSystemAwake);

        // Then the normal quiet timer runs out to the sleep countdown, long before the 60m game idle limit
        var warnedAt = t2;
        for (var i = 1; i <= 11 && !res.ShouldTriggerSleepWarning; i++)
        {
            warnedAt = t2.AddMinutes(i);
            res = eval.Evaluate(cfg, StreamedGameTick(warnedAt, streamStop, streaming: false), warnedAt);
        }
        Assert.True(res.ShouldTriggerSleepWarning);
        Assert.True(warnedAt - streamStop < TimeSpan.FromMinutes(20));
    }

    [Fact]
    public void GameLeftOpenAfterStreamEnds_LocalInputOrNewStreamCancels_AndBackgroundWorkStillHolds()
    {
        var cfg = StreamGameConfig();
        var streamStop = T0.AddMinutes(30);
        var ended = streamStop.AddMinutes(1);
        var pastGrace = ended + TimeSpan.FromMinutes(cfg.StreamEndedGraceMinutes) + TimeSpan.FromMinutes(1);

        // Someone sits down at the PC after the stream ends: it's being played locally
        var local = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        local.Reset(T0);
        local.Evaluate(cfg, StreamedGameTick(T0.AddMinutes(29), T0.AddMinutes(29), streaming: true), T0.AddMinutes(29));
        local.Evaluate(cfg, StreamedGameTick(ended, streamStop, streaming: false), ended);
        var touchedAt = ended.AddSeconds(40);
        local.Evaluate(cfg, StreamedGameTick(ended.AddMinutes(1), touchedAt, streaming: false), ended.AddMinutes(1));
        var localRes = local.Evaluate(cfg, StreamedGameTick(pastGrace, touchedAt, streaming: false), pastGrace);
        Assert.False(localRes.IsUnattendedGameFallbackActive);
        Assert.Contains("Active gameplay", localRes.GameStatusNote, StringComparison.Ordinal);

        // You reconnect within the grace: the stream holds again, and its end starts a fresh grace
        var again = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        again.Reset(T0);
        again.Evaluate(cfg, StreamedGameTick(T0.AddMinutes(29), T0.AddMinutes(29), streaming: true), T0.AddMinutes(29));
        again.Evaluate(cfg, StreamedGameTick(ended, streamStop, streaming: false), ended);
        var reconnected = ended.AddMinutes(2);
        var live = again.Evaluate(cfg, StreamedGameTick(reconnected, reconnected, streaming: true), reconnected);
        Assert.Equal(HeuristicPhase.ActiveUse, live.Phase);
        var secondEnd = reconnected.AddMinutes(2);
        var soon = again.Evaluate(cfg, StreamedGameTick(secondEnd.AddMinutes(1), reconnected.AddMinutes(1), streaming: false), secondEnd.AddMinutes(1));
        Assert.False(soon.IsUnattendedGameFallbackActive);

        // A patch downloading while the game sits there still keeps the PC awake
        var patching = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        patching.Reset(T0);
        patching.Evaluate(cfg, StreamedGameTick(T0.AddMinutes(29), T0.AddMinutes(29), streaming: true), T0.AddMinutes(29));
        patching.Evaluate(cfg, StreamedGameTick(ended, streamStop, streaming: false), ended);
        var patchRes = patching.Evaluate(cfg, StreamedGameTick(pastGrace, streamStop, streaming: false, netKBps: 3000.0), pastGrace);
        Assert.False(patchRes.IsUnattendedGameFallbackActive);
        Assert.Contains("holding awake for Disk/Network", patchRes.GameStatusNote, StringComparison.Ordinal);
        Assert.True(patchRes.ShouldHoldSystemAwake);
    }

    [Fact]
    public void FullscreenLauncherLeftOpenAfterStreamEnds_StopsHoldingAfterGrace()
    {
        // Steam Big Picture / Playnite: fullscreen but not a game, normally held for the stuck-display limit (45m)
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        var cfg = StreamGameConfig();
        var streamStop = T0.AddMinutes(30);
        SystemTelemetrySnapshot Launcher(DateTimeOffset now, bool streaming) =>
            MakeTelemetry(inputIdle: now - streamStop, isFullscreen: true, fullscreenApp: "steamwebhelper",
                rdp: streaming ? SunshineLive : null) with { SampledUtc = now };

        eval.Evaluate(cfg, Launcher(streamStop, streaming: true), streamStop);
        var ended = streamStop.AddMinutes(1);
        eval.Evaluate(cfg, Launcher(ended, streaming: false), ended);

        var inGrace = eval.Evaluate(cfg, Launcher(ended.AddMinutes(4), streaming: false), ended.AddMinutes(4));
        Assert.Equal(HeuristicPhase.ActiveUse, inGrace.Phase);
        Assert.Contains(inGrace.Signals, s => s.SignalKey == HeuristicAutoSleepEvaluator.ContextRowPrefix + "Remote" && s.ReasonText.Contains("after 5 min", StringComparison.Ordinal));

        var pastGrace = eval.Evaluate(cfg, Launcher(ended.AddMinutes(5), streaming: false), ended.AddMinutes(5));
        Assert.NotEqual(HeuristicPhase.ActiveUse, pastGrace.Phase);
        Assert.Contains(pastGrace.Signals, s => s.SignalKey == HeuristicAutoSleepEvaluator.ContextRowPrefix + "Remote" && s.ReasonText.Contains("no longer keeps the PC awake", StringComparison.Ordinal));
    }

    [Fact]
    public void StreamEndedGraceOfZero_LeavesTheGameOnItsUsualIdleLimit()
    {
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        var cfg = StreamGameConfig();
        cfg.StreamEndedGraceMinutes = 0;
        var streamStop = T0.AddMinutes(30);

        eval.Evaluate(cfg, StreamedGameTick(streamStop, streamStop, streaming: true), streamStop);
        var ended = streamStop.AddMinutes(1);
        eval.Evaluate(cfg, StreamedGameTick(ended, streamStop, streaming: false), ended);
        var later = ended.AddMinutes(30);
        var res = eval.Evaluate(cfg, StreamedGameTick(later, streamStop, streaming: false), later);
        Assert.False(res.IsUnattendedGameFallbackActive);
        Assert.Contains("Active gameplay", res.GameStatusNote, StringComparison.Ordinal);
    }

    [Fact]
    public void StreamingHostLogState_CountsClientConnectsAndDisconnects()
    {
        var log = new StreamingHostLogState();
        Assert.Null(log.IsConnected);

        log.ObserveLine("[2026-12-12 00:11:00.554]: Info: New streaming session started [active sessions: 1]");
        Assert.Null(log.IsConnected);
        log.ObserveLine("[2026-12-12 00:11:00.584]: Info: CLIENT CONNECTED\r");
        Assert.True(log.IsConnected);
        log.ObserveLine("[2026-12-12 00:11:30.000]: Info: CLIENT CONNECTED");
        log.ObserveLine("[2026-12-12 00:12:46.548]: Info: CLIENT DISCONNECTED");
        Assert.True(log.IsConnected); // one of two clients still on
        log.ObserveLine("[2026-12-12 00:12:50.000]: Info: CLIENT DISCONNECTED");
        Assert.False(log.IsConnected);

        // A disconnect seen without its connect (log read from partway in) never goes below zero
        log.ObserveLine("[2026-12-12 00:13:00.000]: Info: CLIENT DISCONNECTED");
        log.ObserveLine("[2026-12-12 00:14:38.600]: Info: CLIENT CONNECTED");
        Assert.True(log.IsConnected);

        // Other lines mentioning the words don't count
        log.ObserveLine("[2026-12-12 00:15:00.000]: Warning: Display helper IPC: dropping cached connection after CLIENT DISCONNECTED event handling");
        Assert.True(log.IsConnected);

        log.Reset();
        Assert.Null(log.IsConnected);

        Assert.Equal(@"D:\logs\host.log", StreamingHostLogState.ReadLogPathSetting(["# log_path = ignored", "min_log_level = info", @"log_path = ""D:\logs\host.log"""]));
        Assert.Null(StreamingHostLogState.ReadLogPathSetting(["notify_pre_releases = disabled"]));
    }

    [Fact]
    public void StreamingHostDetector_TrustsTheHostsLog_OverTraffic()
    {
        var d = new StreamingHostDetector();
        var t = T0;
        Dictionary<string, double> Rate(double kbps) => new() { ["Sunshine"] = kbps };
        Dictionary<string, bool> Client(bool connected) => new() { ["Sunshine"] = connected };

        // Connected: live at once, and a still desktop (~25 KB/s, under the traffic-only threshold) stays live
        Assert.Equal("Sunshine", d.Update(Rate(25), t, Client(true)));
        for (var i = 0; i < 30; i++)
        {
            Assert.Equal("Sunshine", d.Update(Rate(25), t = t.AddSeconds(5), Client(true)));
        }

        // Disconnected: over at once, even while traffic is still draining
        Assert.Null(d.Update(Rate(900), t = t.AddSeconds(5), Client(false)));
        Assert.Null(d.Update(Rate(900), t = t.AddSeconds(5), Client(false)));

        // "Connected" but nothing going out for two minutes: a client lost without the host logging it
        Assert.Equal("Sunshine", d.Update(Rate(25), t = t.AddSeconds(5), Client(true)));
        Assert.Equal("Sunshine", d.Update(Rate(1), t = t.AddSeconds(5), Client(true)));
        Assert.Equal("Sunshine", d.Update(Rate(1), t = t.AddSeconds(100), Client(true)));
        Assert.Null(d.Update(Rate(1), t = t.AddSeconds(25), Client(true)));

        // No word from the log: traffic decides as before
        Assert.Null(d.Update(Rate(900), t = t.AddSeconds(5)));
        Assert.Equal("Sunshine", d.Update(Rate(900), t.AddSeconds(5)));
    }

    [Fact]
    public void StreamingHostLogState_FollowsSteamRemotePlaySessions()
    {
        var log = new StreamingHostLogState(StreamingHostLogFormat.Steam);
        Assert.Null(log.IsConnected);

        // Lines as Steam writes them to logs\streaming_log.txt
        log.ObserveLine("[2026-12-12 01:40:02] Client version: 1765000000");
        Assert.Null(log.IsConnected);
        log.ObserveLine("[2026-12-12 01:46:53] Streaming started to Laptop at 192.0.2.10:27036, audio channels = 2, MTU = 1468\r");
        Assert.True(log.IsConnected);

        // Capture changes within the session aren't its end
        log.ObserveLine("[2026-12-12 01:47:10] >>> Stopped desktop stream");
        log.ObserveLine("[2026-12-12 01:47:10] >>> Switching video stream from DESKTOP to NONE");
        log.ObserveLine("[2026-12-12 01:47:11] Lost Video Stream");
        log.ObserveLine("[2026-12-12 01:47:12] Game Recording - game stopped");
        Assert.True(log.IsConnected);

        log.ObserveLine("[2026-12-12 01:56:18] Encoding complete");
        Assert.False(log.IsConnected);

        // A session the last run left open (Steam crashed or was killed) is forgotten when Steam starts again
        log.ObserveLine("[2026-12-12 02:00:00] Streaming started to Laptop at 192.0.2.10:27036, audio channels = 2, MTU = 1468");
        Assert.True(log.IsConnected);
        log.ObserveLine("[2026-12-12 03:00:00] Client version: 1765000000");
        Assert.Null(log.IsConnected);

        // Sunshine's markers mean nothing in Steam's log, and the reverse
        log.ObserveLine("[2026-12-12 03:01:00]: Info: CLIENT CONNECTED");
        Assert.Null(log.IsConnected);
        var sunshine = new StreamingHostLogState();
        sunshine.ObserveLine("[2026-12-12 03:01:00] Streaming started to Laptop at 192.0.2.10:27036, audio channels = 2, MTU = 1468");
        Assert.Null(sunshine.IsConnected);
    }

    [Fact]
    public void StreamingHostDetector_JudgesSteamOnlyByItsLog_SoGameDownloadsArentStreams()
    {
        var d = new StreamingHostDetector();
        var t = T0;

        // Steam downloading a game: heavy traffic, no word from the log (or the log says no client)
        for (var i = 0; i < 10; i++)
        {
            Assert.Null(d.Update(new Dictionary<string, double> { ["Steam"] = 40_000 }, t = t.AddSeconds(5)));
            Assert.Null(d.Update(
                new Dictionary<string, double> { ["Steam"] = 40_000 },
                t = t.AddSeconds(5),
                new Dictionary<string, bool> { ["Steam"] = false }));
        }

        // Streaming per the log: live whatever the traffic, and over the moment the log says so
        var connected = new Dictionary<string, bool> { ["Steam"] = true };
        Assert.Equal("Steam", d.Update(new Dictionary<string, double> { ["Steam"] = 0 }, t = t.AddSeconds(5), connected));
        Assert.Equal("Steam", d.Update(new Dictionary<string, double> { ["Steam"] = 0 }, t = t.AddMinutes(10), connected));
        Assert.Null(d.Update(
            new Dictionary<string, double> { ["Steam"] = 0 },
            t = t.AddSeconds(5),
            new Dictionary<string, bool> { ["Steam"] = false }));

        // Steam quitting ends it too
        Assert.Equal("Steam", d.Update(new Dictionary<string, double> { ["Steam"] = 0 }, t = t.AddSeconds(5), connected));
        Assert.Null(d.Update(new Dictionary<string, double>(), t.AddSeconds(5)));

        // The laptop side of Steam Remote Play is a streaming client
        Assert.True(StreamingClients.IsClient("streaming_client.exe"));
        Assert.Equal("Steam Remote Play", StreamingClients.DisplayName("streaming_client"));
        Assert.False(StreamingClients.IsClient("steam"));
    }

    [Fact]
    public void StreamEndTracker_RemembersTheEndUntilLocalInputOrANewStream()
    {
        var tracker = new StreamEndTracker();
        var t = T0;
        tracker.Observe(streamLive: true, TimeSpan.FromSeconds(2), t);
        Assert.Null(tracker.EndedUtc);

        // Ends; the host releasing the client's keys as it disconnects lands inside the tolerance
        tracker.Observe(streamLive: false, TimeSpan.FromSeconds(1), t = t.AddSeconds(5));
        var ended = t;
        Assert.Equal(ended, tracker.EndedUtc);
        tracker.Observe(streamLive: false, TimeSpan.FromSeconds(11), ended.AddSeconds(10));
        Assert.Equal(ended, tracker.EndedUtc);
        Assert.False(tracker.IsLeftUntouched(5, ended.AddMinutes(4)));
        tracker.Observe(streamLive: false, TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1), ended.AddMinutes(5));
        Assert.True(tracker.IsLeftUntouched(5, ended.AddMinutes(5)));
        Assert.False(tracker.IsLeftUntouched(0, ended.AddMinutes(5)));

        // Someone at the PC: forgotten for good
        tracker.Observe(streamLive: false, TimeSpan.FromSeconds(3), ended.AddMinutes(6));
        Assert.Null(tracker.EndedUtc);
        tracker.Observe(streamLive: false, TimeSpan.FromMinutes(10), ended.AddMinutes(16));
        Assert.Null(tracker.EndedUtc);

        // A new stream and its end start over; Reset forgets
        tracker.Observe(streamLive: true, TimeSpan.Zero, ended.AddMinutes(20));
        tracker.Observe(streamLive: false, TimeSpan.Zero, ended.AddMinutes(21));
        Assert.Equal(ended.AddMinutes(21), tracker.EndedUtc);
        tracker.Reset();
        Assert.Null(tracker.EndedUtc);
    }

    [Fact]
    public void StreamEndTracker_CursorMovedByTheHostIsNotSomeoneAtThePc()
    {
        var ended = T0;
        var at = ended.AddSeconds(40);
        var idle = TimeSpan.FromSeconds(70);

        // The host removes its virtual display 40s after the end: Windows moves the cursor onto a real screen, so the
        // cursor check sees "movement", but Windows' own last-input time (no real input) doesn't move
        var cursorMoved = MakeTelemetry(inputIdle: idle) with { MouseIdle = TimeSpan.FromSeconds(1) };
        Assert.Equal(idle, StreamEndTracker.LocalInputIdle(cursorMoved, includeController: true));

        // Real mouse use moves both; jitter moves only Windows' time, which the filtered time ignores
        var realMove = MakeTelemetry(inputIdle: idle) with { MouseIdle = TimeSpan.FromSeconds(1), RawLastInputIdle = TimeSpan.FromSeconds(1) };
        Assert.Equal(TimeSpan.FromSeconds(1), StreamEndTracker.LocalInputIdle(realMove, includeController: true));
        var jitter = MakeTelemetry(inputIdle: idle) with { RawLastInputIdle = TimeSpan.FromSeconds(1) };
        Assert.Equal(idle, StreamEndTracker.LocalInputIdle(jitter, includeController: true));

        // A controller never touches Windows' last-input time, so it counts on its own (when controllers are respected)
        var pad = MakeTelemetry(inputIdle: idle) with { HasConnectedController = true, ControllerIdle = TimeSpan.FromSeconds(2) };
        Assert.Equal(TimeSpan.FromSeconds(2), StreamEndTracker.LocalInputIdle(pad, includeController: true));
        Assert.Equal(idle, StreamEndTracker.LocalInputIdle(pad, includeController: false));

        var tracker = new StreamEndTracker();
        tracker.Observe(streamLive: true, TimeSpan.Zero, ended.AddSeconds(-5));
        tracker.Observe(streamLive: false, TimeSpan.FromSeconds(30), ended);
        tracker.Observe(streamLive: false, StreamEndTracker.LocalInputIdle(cursorMoved, includeController: true), at);
        Assert.Equal(ended, tracker.EndedUtc);
    }

    [Fact]
    public void AutoSleep_GameOrFullscreenLeftAfterStreamEnds_StopsPausingAfterGrace()
    {
        var cfg = new AutoSleepConfig
        {
            SleepIdleFilter = IdleInputFilter.KeyboardOrMouse,
            SleepIdleMinutes = 15,
            EnableGameDetection = true,
            EnableUnattendedGameFallback = true,
            UnattendedGameFallbackMinutes = 60,
            RespectActiveRdpSession = true
        };
        var streamStop = T0.AddMinutes(30);
        var ended = streamStop.AddMinutes(1);
        var grace = TimeSpan.FromMinutes(cfg.StreamEndedGraceMinutes);

        // A game left open: its own audio, fullscreen and wakelock stop pausing sleep after the grace
        var eval = new AutoSleepEvaluator();
        eval.Reset(T0);
        SystemTelemetrySnapshot Game(DateTimeOffset now, DateTimeOffset lastInput, bool streaming) =>
            StreamedGameTick(now, lastInput, streaming) with
            {
                ActiveExternalRequestCallers = ["streamed-game.exe"],
                HasActiveExternalBlockingRequests = true
            };
        var during = eval.Evaluate(cfg, Game(streamStop, streamStop, streaming: true), streamStop);
        Assert.Contains("Sunshine", during.SuppressedByReason, StringComparison.Ordinal);
        eval.Evaluate(cfg, Game(ended, streamStop, streaming: false), ended);
        var inGrace = eval.Evaluate(cfg, Game(ended + grace - TimeSpan.FromSeconds(10), streamStop, streaming: false), ended + grace - TimeSpan.FromSeconds(10));
        Assert.False(inGrace.IsUnattendedGameFallbackActive);
        Assert.Contains("stops pausing sleep after 5m", inGrace.RdpStatusNote, StringComparison.Ordinal);
        var past = eval.Evaluate(cfg, Game(ended + grace, streamStop, streaming: false), ended + grace);
        Assert.True(past.IsUnattendedGameFallbackActive);
        Assert.Null(past.SuppressedByReason);
        Assert.Contains("after the stream ended", past.GameStatusNote, StringComparison.Ordinal);
        var asleep = ended + TimeSpan.FromMinutes(14);
        Assert.True(eval.Evaluate(cfg, Game(asleep, streamStop, streaming: false), asleep).ShouldTriggerSleepWarning);

        // A fullscreen launcher (no game) stops pausing too
        var launcher = new AutoSleepEvaluator();
        launcher.Reset(T0);
        SystemTelemetrySnapshot Launcher(DateTimeOffset now, bool streaming) =>
            MakeTelemetry(inputIdle: now - streamStop, isFullscreen: true, fullscreenApp: "steamwebhelper",
                rdp: streaming ? SunshineLive : null) with { SampledUtc = now };
        launcher.Evaluate(cfg, Launcher(streamStop, streaming: true), streamStop);
        launcher.Evaluate(cfg, Launcher(ended, streaming: false), ended);
        Assert.Contains("fullscreen", launcher.Evaluate(cfg, Launcher(ended.AddMinutes(4), false), ended.AddMinutes(4)).SuppressedByReason, StringComparison.Ordinal);
        Assert.Null(launcher.Evaluate(cfg, Launcher(ended + grace, false), ended + grace).SuppressedByReason);

        // Touching the PC after the stream ends: the game is being played here
        var local = new AutoSleepEvaluator();
        local.Reset(T0);
        local.Evaluate(cfg, Game(streamStop, streamStop, streaming: true), streamStop);
        local.Evaluate(cfg, Game(ended, streamStop, streaming: false), ended);
        var touched = ended.AddSeconds(40);
        local.Evaluate(cfg, Game(ended.AddMinutes(1), touched, streaming: false), ended.AddMinutes(1));
        var localRes = local.Evaluate(cfg, Game(ended + grace + TimeSpan.FromMinutes(1), touched, streaming: false), ended + grace + TimeSpan.FromMinutes(1));
        Assert.False(localRes.IsUnattendedGameFallbackActive);
        Assert.Contains("Paused: active game", localRes.SuppressedByReason, StringComparison.Ordinal);

        // 0 = off: the game waits for its usual idle limit
        var off = new AutoSleepEvaluator();
        off.Reset(T0);
        cfg.StreamEndedGraceMinutes = 0;
        off.Evaluate(cfg, Game(streamStop, streamStop, streaming: true), streamStop);
        off.Evaluate(cfg, Game(ended, streamStop, streaming: false), ended);
        var offRes = off.Evaluate(cfg, Game(ended.AddMinutes(20), streamStop, streaming: false), ended.AddMinutes(20));
        Assert.False(offRes.IsUnattendedGameFallbackActive);
        Assert.Null(offRes.RdpStatusNote);
    }

    // The laptop side: Moonlight streaming another PC fullscreen, with its sound, its own wakelock and a 6 MB/s download
    private static SystemTelemetrySnapshot MoonlightStreaming(TimeSpan inputIdle, double otherDownloadKBps = 0, string? otherDownloader = null) =>
        MakeTelemetry(
            inputIdle: inputIdle, cpu: 6.0, gpu: 30.0, netKBps: 6000.0 + otherDownloadKBps,
            audioApps: ["Moonlight.exe"], isFullscreen: true, fullscreenApp: "Moonlight",
            externalRequests: [new ExternalRequestInfo("Moonlight.exe", PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System, false)]) with
        {
            ForegroundAppName = "Moonlight",
            GpuVideoDecodePercent = 35.0,
            TopNetworkProcessName = otherDownloadKBps > 6000.0 ? otherDownloader : "Moonlight",
            TopNetworkKBps = Math.Max(6000.0, otherDownloadKBps),
            NetworkDownloadKBps = 6000.0 + otherDownloadKBps,
            NetworkUploadKBps = 80.0
        };

    [Fact]
    public void StreamingClientLeftStreaming_StopsKeepingThisPcAwake_AfterTheIdleLimit()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        Assert.Equal(60, cfg.StreamClientIdleMinutes);

        // Being used through the stream (input within the hour): it holds, and says so
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        var watching = eval.Evaluate(cfg, MoonlightStreaming(TimeSpan.FromMinutes(30)), T0.AddMinutes(1));
        Assert.True(watching.ShouldHoldSystemAwake);
        Assert.Contains(watching.Signals, s => s.SignalKey == HeuristicAutoSleepEvaluator.ContextRowPrefix + "StreamClient"
            && s.ReasonText.Contains("with no input for 60 min", StringComparison.Ordinal));

        // Left streaming past the limit: download, video, sound, window and wakelock all stop counting -> countdown
        var t = T0.AddMinutes(2);
        HeuristicEvaluationResult res = null!;
        for (var i = 0; i <= 12 && !(res?.ShouldTriggerSleepWarning ?? false); i++, t = t.AddMinutes(1))
        {
            res = eval.Evaluate(cfg, MoonlightStreaming(TimeSpan.FromMinutes(61 + i)) with { SampledUtc = t }, t);
            Assert.False(res.ShouldHoldSystemAwake);
        }
        Assert.True(res.ShouldTriggerSleepWarning);
        Assert.Contains("Moonlight left streaming", res.GameStatusNote, StringComparison.Ordinal);
        Assert.Equal(0, res.Signals.Single(s => s.SignalKey == HeuristicBaselineTracker.KeyNetworkDown).EffectiveContribution);

        // Another app's big download still keeps it awake
        var dl = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        dl.Reset(T0);
        var download = dl.Evaluate(cfg, MoonlightStreaming(TimeSpan.FromMinutes(70), otherDownloadKBps: 9000, otherDownloader: "steam"), T0.AddMinutes(1));
        Assert.True(download.ShouldHoldSystemAwake);

        // A call through the client (mic in use) still holds; 0 = off holds too
        var call = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        call.Reset(T0);
        var callRes = call.Evaluate(cfg, MoonlightStreaming(TimeSpan.FromMinutes(70)) with { ActiveMicCaptureApps = ["mstsc.exe"] }, T0.AddMinutes(1));
        Assert.True(callRes.ShouldHoldSystemAwake);
        var off = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        off.Reset(T0);
        var offRes = off.Evaluate(new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, StreamClientIdleMinutes = 0 }, MoonlightStreaming(TimeSpan.FromMinutes(70)), T0.AddMinutes(1));
        Assert.True(offRes.ShouldHoldSystemAwake);
    }

    [Fact]
    public void AutoSleep_StreamingClientLeftStreaming_StopsPausingSleep_AfterTheIdleLimit()
    {
        var cfg = new AutoSleepConfig { SleepIdleFilter = IdleInputFilter.KeyboardOrMouse, SleepIdleMinutes = 15 };
        var eval = new AutoSleepEvaluator();
        eval.Reset(T0);

        var watching = eval.Evaluate(cfg, MoonlightStreaming(TimeSpan.FromMinutes(30)) with { ActiveExternalRequestCallers = ["Moonlight.exe"], HasActiveExternalBlockingRequests = true }, T0.AddMinutes(30));
        Assert.NotNull(watching.SuppressedByReason);

        var left = eval.Evaluate(cfg, MoonlightStreaming(TimeSpan.FromMinutes(61)) with { ActiveExternalRequestCallers = ["Moonlight.exe"], HasActiveExternalBlockingRequests = true }, T0.AddMinutes(61));
        Assert.Null(left.SuppressedByReason);
        Assert.True(left.ShouldTriggerSleepWarning);
        Assert.Contains("Moonlight left streaming", left.RdpStatusNote, StringComparison.Ordinal);

        Assert.True(StreamingClients.IsClient("mstsc.exe"));
        Assert.Equal("Remote Desktop", StreamingClients.DisplayName("msrdc"));
        Assert.False(StreamingClients.IsClient("parsecd")); // host and viewer in one: judged as a host
    }

    [Fact]
    public void StreamLeftOpenWithNoInput_StopsHoldingAfterItsOwnIdleLimit_WhileRdpKeepsItsOwn()
    {
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, RdpIdleFallbackMinutes = 0 };
        Assert.Equal(120, cfg.StreamIdleFallbackMinutes);
        var rdp = new RemoteSessionSnapshot(true, "RDP", "LAPTOP", 1);

        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        Assert.Equal(HeuristicPhase.ActiveUse, eval.Evaluate(cfg, MakeTelemetry(inputIdle: TimeSpan.FromMinutes(119), rdp: SunshineLive), T0.AddMinutes(1)).Phase);
        var past = eval.Evaluate(cfg, MakeTelemetry(inputIdle: TimeSpan.FromMinutes(121), rdp: SunshineLive), T0.AddMinutes(2));
        Assert.NotEqual(HeuristicPhase.ActiveUse, past.Phase);
        Assert.Contains("idle past 120m fallback", past.RdpStatusNote, StringComparison.Ordinal);

        // Remote Desktop keeps its own setting (0 = hold while connected)
        var rdpRes = eval.Evaluate(cfg, MakeTelemetry(inputIdle: TimeSpan.FromMinutes(300), rdp: rdp), T0.AddMinutes(3));
        Assert.Equal(HeuristicPhase.ActiveUse, rdpRes.Phase);

        // Auto-Sleep too
        var auto = new AutoSleepEvaluator();
        auto.Reset(T0);
        var asCfg = new AutoSleepConfig { SleepIdleMinutes = 15, RdpIdleFallbackMinutes = 0 };
        Assert.Contains("Sunshine", auto.Evaluate(asCfg, MakeTelemetry(inputIdle: TimeSpan.FromMinutes(100), rdp: SunshineLive), T0.AddMinutes(100)).SuppressedByReason, StringComparison.Ordinal);
        Assert.True(auto.Evaluate(asCfg, MakeTelemetry(inputIdle: TimeSpan.FromMinutes(121), rdp: SunshineLive), T0.AddMinutes(121)).ShouldTriggerSleepWarning);
    }

    [Fact]
    public void HostAndViewerApp_ViewingAnotherPc_IsAClientNotARemoteSession()
    {
        var parsecLive = new RemoteSessionSnapshot(false, null, null, 0, StreamingHost: "Parsec");
        SystemTelemetrySnapshot Viewing(TimeSpan idle) =>
            MakeTelemetry(inputIdle: idle, gpu: 30.0, netKBps: 5000, audioApps: ["parsecd.exe"], isFullscreen: true, fullscreenApp: "parsecd", rdp: parsecLive) with
            {
                ForegroundAppName = "parsecd",
                TopNetworkProcessName = "parsecd",
                TopNetworkKBps = 5000,
                NetworkDownloadKBps = 5000,
                NetworkUploadKBps = 60,
                GpuVideoDecodePercent = 30
            };
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced, RdpIdleFallbackMinutes = 0, StreamIdleFallbackMinutes = 0 };

        // Viewing: not "this PC used remotely", but a streaming client, let go after its idle limit
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        var watching = eval.Evaluate(cfg, Viewing(TimeSpan.FromMinutes(30)), T0.AddMinutes(1));
        Assert.Null(watching.RdpStatusNote);
        Assert.Contains(watching.Signals, s => s.SignalKey == HeuristicAutoSleepEvaluator.ContextRowPrefix + "StreamClient");
        var left = eval.Evaluate(cfg, Viewing(TimeSpan.FromMinutes(61)), T0.AddMinutes(2));
        Assert.False(left.ShouldHoldSystemAwake);
        Assert.Contains("left streaming", left.GameStatusNote, StringComparison.Ordinal);

        // Hosting (the app isn't on screen here, traffic goes out): a remote session, and the decision sticks for the
        // session even if the app comes to the front later
        var host = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        host.Reset(T0);
        var hosting = MakeTelemetry(inputIdle: TimeSpan.FromMinutes(30), rdp: parsecLive) with
        {
            ForegroundAppName = "game", TopNetworkProcessName = "parsecd", TopNetworkKBps = 3000, NetworkDownloadKBps = 40, NetworkUploadKBps = 3000
        };
        Assert.Contains("Parsec", host.Evaluate(cfg, hosting, T0.AddMinutes(1)).RdpStatusNote, StringComparison.Ordinal);
        Assert.Contains("Parsec", host.Evaluate(cfg, Viewing(TimeSpan.FromMinutes(70)), T0.AddMinutes(2)).RdpStatusNote, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownAppThatStreamsLikeAClient_IsRecognisedByBehaviour_ButNeverADownload()
    {
        SystemTelemetrySnapshot CloudGaming(TimeSpan idle, DateTimeOffset now, double diskMBps = 0.2) =>
            MakeTelemetry(inputIdle: idle, gpu: 25.0, netKBps: 8000, diskMBps: diskMBps, audioApps: ["chrome.exe"], isFullscreen: true, fullscreenApp: "chrome") with
            {
                SampledUtc = now,
                ForegroundAppName = "chrome",
                TopNetworkProcessName = "chrome",
                TopNetworkKBps = 8000,
                NetworkDownloadKBps = 8000,
                NetworkUploadKBps = 120,
                GpuVideoDecodePercent = 30,
                IsDiskTelemetryAvailable = true
            };

        var tracker = new StreamingClientTracker();
        Assert.Null(tracker.Observe(CloudGaming(TimeSpan.Zero, T0), null, T0).Client);
        Assert.Null(tracker.Observe(CloudGaming(TimeSpan.Zero, T0.AddMinutes(1)), null, T0.AddMinutes(1)).Client);
        var seen = tracker.Observe(CloudGaming(TimeSpan.Zero, T0.AddMinutes(2)), null, T0.AddMinutes(2));
        Assert.Equal("chrome", seen.Client);
        Assert.True(seen.RecognisedByBehaviour);
        // Off screen: no longer the client
        Assert.Null(tracker.Observe(CloudGaming(TimeSpan.Zero, T0.AddMinutes(3)) with { IsFullscreenAppActive = false, ForegroundAppName = "explorer" }, null, T0.AddMinutes(3)).Client);

        // The same traffic written to disk is a download: never a stream
        var dl = new StreamingClientTracker();
        for (var i = 0; i <= 5; i++)
        {
            Assert.Null(dl.Observe(CloudGaming(TimeSpan.Zero, T0.AddMinutes(i), diskMBps: 7.5), null, T0.AddMinutes(i)).Client);
        }

        // In Heuristic it waits as long as media left playing does (4h by default), not the 60m for named clients
        var cfg = new HeuristicConfig { Sensitivity = HeuristicSensitivity.Balanced };
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(null, T0));
        eval.Reset(T0);
        for (var i = 0; i <= 2; i++)
        {
            eval.Evaluate(cfg, CloudGaming(TimeSpan.FromSeconds(30), T0.AddMinutes(i)), T0.AddMinutes(i));
        }
        var at90 = eval.Evaluate(cfg, CloudGaming(TimeSpan.FromMinutes(90), T0.AddMinutes(3)), T0.AddMinutes(3));
        Assert.True(at90.ShouldHoldSystemAwake);
        Assert.Contains(at90.Signals, s => s.SignalKey == HeuristicAutoSleepEvaluator.ContextRowPrefix + "StreamClient"
            && s.ReasonText.Contains("recognised from how it streams", StringComparison.Ordinal)
            && s.ReasonText.Contains("240 min", StringComparison.Ordinal));
        var at241 = eval.Evaluate(cfg, CloudGaming(TimeSpan.FromMinutes(241), T0.AddMinutes(4)), T0.AddMinutes(4));
        Assert.False(at241.ShouldHoldSystemAwake);
    }

    [Fact]
    public void StreamingHostDetector_NeedsSustainedTraffic_AndRidesOutAStillScreen()
    {
        var d = new StreamingHostDetector();
        var t = T0;
        Dictionary<string, double> Rate(double kbps) => new() { ["Sunshine"] = kbps };

        Assert.Null(d.Update(Rate(2), t));                        // idle host: keep-alives only
        Assert.Null(d.Update(Rate(900), t = t.AddSeconds(5)));    // one burst is not a session
        Assert.Null(d.Update(Rate(3), t = t.AddSeconds(5)));
        Assert.Null(d.Update(Rate(900), t = t.AddSeconds(5)));
        Assert.Equal("Sunshine", d.Update(Rate(1200), t = t.AddSeconds(5)));

        // A still screen sends little; the session survives under a minute of quiet
        Assert.Equal("Sunshine", d.Update(Rate(10), t = t.AddSeconds(5)));
        Assert.Equal("Sunshine", d.Update(Rate(10), t = t.AddSeconds(40)));
        Assert.Equal("Sunshine", d.Update(Rate(80), t = t.AddSeconds(5)));
        Assert.Equal("Sunshine", d.Update(Rate(10), t = t.AddSeconds(5)));
        Assert.Null(d.Update(Rate(10), t = t.AddSeconds(61)));

        // Host process gone ends the session at once
        d.Update(Rate(900), t = t.AddSeconds(5));
        Assert.Equal("Sunshine", d.Update(Rate(900), t = t.AddSeconds(5)));
        Assert.Null(d.Update(new Dictionary<string, double>(), t.AddSeconds(5)));
    }

    [Fact]
    public async Task OverrideManagementService_TwoWaySync_RemovesAlwaysAllowedKeysWhenEntityLeavesAllowed()
    {
        using var db = new TempDatabaseFixture();
        var runner = new FakeProcessRunner();
        var normalizer = new CallerNormalizer(new FakeDosDevicePathResolver());
        var overrides = new OverrideManagementService(db.Store, runner, new PowerOverridesParser(), normalizer);
        var configStore = new SleepControlConfigStore(db.Store);

        var entity = db.Store.UpsertEntity(new RequestEntity
        {
            CallerType = CallerType.Process,
            CanonicalName = "helper-app.exe",
            CanonicalKey = "PROCESS:helper-app.exe",
            Status = EntityStatus.Unblocked,
            DateAddedUtc = T0,
            FirstSeenUtc = T0,
            LastSeenUtc = T0
        });

        await overrides.AllowAsync(entity.Id, ChangeInitiator.User, T0);

        // Seed Heuristic AlwaysAllowedKeys as if user marked it Always Allowed from Heuristic UI
        configStore.SaveHeuristicMitigations(new HeuristicMitigationStoreState
        {
            AlwaysAllowedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "PROCESS:helper-app.exe",
                "helper-app.exe"
            }
        }, T0);

        var events = new List<(string CanonicalKey, string CanonicalName)>();
        overrides.EntityLeftAllowed += (_, args) => events.Add(args);

        // Move away from Allowed via BlockAsync -> must clear SQLite AlwaysAllowedKeys AND raise EntityLeftAllowed
        var blocked = await overrides.BlockAsync(entity.Id, PowerRequestTypeFlags.System, ChangeInitiator.User, T0.AddMinutes(1));
        Assert.True(blocked.Succeeded);
        Assert.Single(events);
        Assert.Equal("PROCESS:helper-app.exe", events[0].CanonicalKey);

        var afterBlock = configStore.LoadHeuristicMitigations();
        Assert.DoesNotContain("PROCESS:helper-app.exe", afterBlock.AlwaysAllowedKeys);
        Assert.DoesNotContain("helper-app.exe", afterBlock.AlwaysAllowedKeys);

        // Repeat with Allowed -> Unblock -> DeleteEntityAsync
        await overrides.AllowAsync(entity.Id, ChangeInitiator.User, T0.AddMinutes(2));
        configStore.SaveHeuristicMitigations(new HeuristicMitigationStoreState
        {
            AlwaysAllowedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PROCESS:helper-app.exe" }
        }, T0.AddMinutes(2));

        await overrides.UnblockAsync(entity.Id, ChangeInitiator.User, T0.AddMinutes(3));
        Assert.DoesNotContain("PROCESS:helper-app.exe", configStore.LoadHeuristicMitigations().AlwaysAllowedKeys);

        await overrides.AllowAsync(entity.Id, ChangeInitiator.User, T0.AddMinutes(4));
        configStore.SaveHeuristicMitigations(new HeuristicMitigationStoreState
        {
            AlwaysAllowedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PROCESS:helper-app.exe" }
        }, T0.AddMinutes(4));

        var deleted = await overrides.DeleteEntityAsync(entity.Id, ChangeInitiator.User, T0.AddMinutes(5));
        Assert.True(deleted.Deleted);
        Assert.DoesNotContain("PROCESS:helper-app.exe", configStore.LoadHeuristicMitigations().AlwaysAllowedKeys);
    }

    [Fact]
    public void GameClassifier_DoesNotFlagWindowsAppsSnippingToolOrNotepadAsGames()
    {
        var classifier = new GameDetectionClassifier();
        // Even if someone tried passing WindowsApps as a game folder, GamePaths.IsSafeGameFolder filters it out!
        var rules = GameRules.Create(
            knownGames: null,
            gameFolders: [new GameLocation(@"C:\Program Files\WindowsApps", "Xbox")],
            nonGames: null);
        var candidates = new[]
        {
            new WindowCandidate(
                ProcessId: 8001,
                ProcessName: "SnippingTool",
                ExecutablePath: @"C:\Program Files\WindowsApps\Microsoft.ScreenSketch_11.2409.25.0_x64__8wekyb3d8bbwe\SnippingTool\SnippingTool.exe",
                ParentProcessName: "explorer",
                WindowTitle: "Snipping Tool",
                WindowClassName: "ApplicationFrameWindow",
                IsForeground: true,
                IsVisible: true,
                IsMinimized: false,
                IsCloaked: false,
                CoversMonitorBounds: false,
                IsBorderlessOrPopupStyle: false,
                IsExclusiveFullscreenStyle: false),
            new WindowCandidate(
                ProcessId: 8002,
                ProcessName: "Notepad",
                ExecutablePath: @"C:\Program Files\WindowsApps\Microsoft.WindowsNotepad_11.2410.20.0_x64__8wekyb3d8bbwe\Notepad\Notepad.exe",
                ParentProcessName: "explorer",
                WindowTitle: "Untitled - Notepad",
                WindowClassName: "Notepad",
                IsForeground: false,
                IsVisible: true,
                IsMinimized: false,
                IsCloaked: false,
                CoversMonitorBounds: false,
                IsBorderlessOrPopupStyle: false,
                IsExclusiveFullscreenStyle: false)
        };

        var snap = classifier.Evaluate(
            candidates,
            new HashSet<int> { 8001, 8002 },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "snippingtool", "notepad" },
            new GameFilterLists(),
            TimeSpan.FromSeconds(5),
            75,
            T0,
            rules);

        Assert.False(snap.IsGameDetected);
        Assert.Equal(GameDetectionLayer.None, snap.MatchedLayer);
    }

    [Fact]
    public void DevicePathMap_ConvertsDriveUncAndVolumeBoundariesAccurately()
    {
        var devices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["C:"] = @"\Device\HarddiskVolume1",
            ["D:"] = @"\Device\HarddiskVolume10",
            ["E:"] = @"\Device\HarddiskVolume3"
        };

        Assert.Equal(@"C:\Games\foo.exe", DevicePathMap.Convert(@"\Device\HarddiskVolume1\Games\foo.exe", devices));
        Assert.Equal(@"D:\Steam\game.exe", DevicePathMap.Convert(@"\Device\HarddiskVolume10\Steam\game.exe", devices));
        Assert.Equal(@"E:\Epic\app.exe", DevicePathMap.Convert(@"\Device\HarddiskVolume3\Epic\app.exe", devices));
        Assert.Equal(@"\\nas\share\game.exe", DevicePathMap.Convert(@"\Device\Mup\nas\share\game.exe", devices));
        Assert.Equal(@"C:\Program Files\app.exe", DevicePathMap.Convert(@"\??\C:\Program Files\app.exe", devices));

        var refreshCount = 0;
        var map = new DevicePathMap(
            () =>
            {
                refreshCount++;
                return refreshCount == 1
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["C:"] = @"\Device\HarddiskVolume1" }
                    : devices;
            },
            () => T0.AddSeconds(refreshCount * 40),
            TimeSpan.FromSeconds(30));

        Assert.Equal(@"C:\a.exe", map.TryConvert(@"\Device\HarddiskVolume1\a.exe"));
        Assert.Equal(@"D:\b.exe", map.TryConvert(@"\Device\HarddiskVolume10\b.exe"));
        Assert.Equal(2, map.LoadCount);
    }

    [Fact]
    public void WindowOcclusionAndStack_DetectCoveredGameAndIgnoreTransparentOverlaysOrShell()
    {
        var gameRect = new ScreenRect(0, 0, 1920, 1080);
        var browserMaximized = new ScreenRect(0, 0, 1920, 1032);
        var halfSnapped = new ScreenRect(960, 0, 1920, 1040);

        Assert.True(WindowOcclusion.IsOccluded(gameRect, [browserMaximized]));
        Assert.False(WindowOcclusion.IsOccluded(gameRect, [halfSnapped]));

        Assert.True(WindowOcclusion.IsSeeThrough(new CoverStyle(IsClickThrough: true)));
        Assert.True(WindowOcclusion.IsSeeThrough(new CoverStyle(IsTopmost: true, IsNoActivate: true)));
        Assert.True(WindowOcclusion.IsSeeThrough(new CoverStyle(IsLayered: true, LayeredAlpha: 100)));
        Assert.False(WindowOcclusion.IsSeeThrough(new CoverStyle(IsLayered: true, LayeredAlpha: 220)));

        var overlay = new MockScreenWindow(1, 2001, 1, "Overlay", new CoverStyle(IsClickThrough: true), browserMaximized, gameRect);
        var shell = new MockScreenWindow(2, 2002, 1, "Shell", default, browserMaximized, gameRect, isShell: true);
        var ownDialog = new MockScreenWindow(3, 5000, 1, "Game Dialog", default, browserMaximized, gameRect);
        var game = new MockScreenWindow(4, 5000, 1, "Game", default, gameRect, gameRect);
        var browser = new MockScreenWindow(5, 3001, 1, "Browser", default, browserMaximized, gameRect);

        var stack = new WindowStack();
        stack.Begin();
        stack.Push(overlay, WindowKey.Of(overlay));
        stack.Push(shell, WindowKey.Of(shell));
        stack.Push(ownDialog, WindowKey.Of(ownDialog));
        Assert.False(stack.IsOccluded(game, (_, k) => k.ProcessId == game.ProcessId));

        stack.Push(browser, WindowKey.Of(browser));
        Assert.True(stack.IsOccluded(game, (_, k) => k.ProcessId == game.ProcessId));
    }

    [Fact]
    public void AfterglowGameDetector_UsesCachesPidReuseProtectionAndOcclusionCleanly()
    {
        var monitor = new ScreenRect(0, 0, 1920, 1080);
        var gameWin = new MockScreenWindow(101, 9001, 1, "Elden Ring", default, monitor, monitor);
        var coverWin = new MockScreenWindow(102, 9002, 1, "Vivaldi", default, new ScreenRect(0, 0, 1920, 1032), monitor);

        var detailsByPid = new Dictionary<int, ProcessDetails>
        {
            [9001] = new("eldenring.exe", @"D:\SteamLibrary\steamapps\common\ELDEN RING\Game\eldenring.exe", T0.AddMinutes(-10)),
            [9002] = new("vivaldi.exe", @"C:\Program Files\Vivaldi\vivaldi.exe", T0.AddMinutes(-30))
        };

        var env = new MockGameEnvironment(detailsByPid);
        var detector = new AfterglowGameDetector(env);
        var rules = GameRules.Create(null, [new GameLocation(@"D:\SteamLibrary\steamapps\common", "Steam")], null);

        // 1. Game visible on top -> detected
        var res1 = detector.Update(rules, isPerMonitor: true, T0, [gameWin]);
        Assert.True(res1.IsMatched);
        Assert.Single(res1.Games);
        Assert.Equal("eldenring.exe", res1.Games[0].ExeFileName);
        Assert.Equal(1, detector.JudgedWindowCount);

        // 2. Same window again -> served from WindowJudgements cache without re-querying process details
        var lookUpsBefore = env.DetailLookupCount;
        var res2 = detector.Update(rules, isPerMonitor: true, T0.AddSeconds(3), [gameWin]);
        Assert.True(res2.IsMatched);
        Assert.Equal(lookUpsBefore, env.DetailLookupCount);

        // 3. Covered by maximized browser -> occluded and dropped cleanly!
        var res3 = detector.Update(rules, isPerMonitor: true, T0.AddSeconds(6), [coverWin, gameWin]);
        Assert.False(res3.IsMatched);
        Assert.Empty(res3.Games);
    }

    private sealed class MockScreenWindow(
        nint handle,
        int processId,
        int threadId,
        string? title,
        CoverStyle coverStyle,
        ScreenRect bounds,
        ScreenRect monitorBounds,
        bool isShell = false) : IScreenWindow
    {
        public nint Handle => handle;
        public int ProcessId => processId;
        public int ThreadId => threadId;
        public int? TryResolveAppProcessId() => processId;
        public string? TryGetTitle() => title;
        public string? TryGetMonitor() => @"\\.\DISPLAY1";
        public bool IsShown() => true;
        public ScreenRect? TryGetBounds() => bounds;
        public ScreenRect? TryGetMonitorBounds() => monitorBounds;
        public CoverStyle GetCoverStyle() => coverStyle;
        public bool IsShellWindow() => isShell;
    }

    private sealed class MockGameEnvironment(IReadOnlyDictionary<int, ProcessDetails> detailsByPid) : IGameEnvironment
    {
        public int DetailLookupCount { get; private set; }
        public IScreenWindow? TryGetForegroundWindow() => null;
        public IEnumerable<IScreenWindow> GetVisibleWindows() => [];
        public IReadOnlyDictionary<int, ProcessEntry>? TryListProcesses() => null;
        public DateTimeOffset? TryGetStartTime(int processId) => detailsByPid.TryGetValue(processId, out var d) ? d.StartTime : null;

        public ProcessDetails GetProcessDetails(int processId)
        {
            DetailLookupCount++;
            return detailsByPid.TryGetValue(processId, out var d) ? d : default;
        }
    }
}
