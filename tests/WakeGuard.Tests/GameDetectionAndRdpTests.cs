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
