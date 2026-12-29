using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using WakeGuard.App.Controls;
using WakeGuard.App.Services;
using WakeGuard.App.ViewModels;
using WakeGuard.App.Views;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;

namespace WakeGuard.App.Tests;

public sealed class AvaloniaHeadlessFixture
{
    private static readonly object InitGate = new();
    private static bool _initialized;

    public AvaloniaHeadlessFixture()
    {
        lock (InitGate)
        {
            if (!_initialized && Application.Current is null)
            {
                _initialized = true;
                AppBuilder
                    .Configure<App>()
                    .UseHeadless(new AvaloniaHeadlessPlatformOptions
                    {
                        UseHeadlessDrawing = true
                    })
                    .SetupWithoutStarting();
            }
        }
    }

    public App App => Assert.IsType<App>(Application.Current);

    public T RunOnUi<T>(Func<T> func) =>
        Dispatcher.UIThread.CheckAccess() ? func() : Dispatcher.UIThread.Invoke(func);

    public void RunOnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Invoke(action);
        }
    }
}

[CollectionDefinition("AvaloniaHeadless")]
public sealed class AvaloniaHeadlessCollection : ICollectionFixture<AvaloniaHeadlessFixture>
{
}

[Collection("AvaloniaHeadless")]
public sealed class StartupSmokeTests(AvaloniaHeadlessFixture fx)
{
    [Fact]
    public void App_And_AfterglowTheme_MaterializeAllResources_WithoutThrowing()
    {
        fx.RunOnUi(() =>
        {
            var app = fx.App;
            var keys = new HashSet<object>();
            CollectKeys(app.Resources, keys);

            Assert.NotEmpty(keys);

            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                foreach (var key in keys)
                {
                    var found = app.TryGetResource(key, variant, out var value);
                    Assert.True(found, $"Missing resource key '{key}' for theme variant '{variant}'.");
                    Assert.NotNull(value);
                }
            }
        });
    }

    [Fact]
    public void MainWindow_And_Phase1Controls_And_Views_Instantiate_WithoutThrowing()
    {
        fx.RunOnUi(() =>
        {
            var mainWindow = new MainWindow();
            Assert.True(mainWindow.ShowInTaskbar);
            Assert.NotNull(mainWindow.Icon);
            Assert.True(mainWindow.CanResize);
            Assert.Equal(SizeToContent.Manual, mainWindow.SizeToContent);
            Assert.True(mainWindow.Width >= mainWindow.MinWidth && mainWindow.MinWidth >= 700);
            Assert.True(mainWindow.Height >= mainWindow.MinHeight && mainWindow.MinHeight >= 500);

            mainWindow.Show();
            mainWindow.Close();

            var settingsWindow = new SettingsWindow();
            Assert.True(settingsWindow.MinWidth >= 980);
            Assert.True(settingsWindow.MinHeight >= 600);
            settingsWindow.Show();
            settingsWindow.Close();

            var viewsAndControls = new object[]
            {
                new DashboardView(),
                new SettingRowControl(),
                new ModeSwitcherControl(),
                new TechnicalDetailsDrawer(),
                new AlertDialog("Smoke Test", "Dialog check", isError: false),
                new HeuristicView(),
                new KeepAwakeView(),
                new AutoSleepView(),
                new BlockersView(),
                new TimelineView(),
                new PowerSettingsView(),
                new PresenceMediaView(),
                new SettingsView(),
                new ChangeLogView(),
                new AwakeHistoryChart()
            };

            Assert.All(viewsAndControls, item => Assert.NotNull(item));
            Assert.IsType<AlertDialog>(viewsAndControls[4]);
            ((AlertDialog)viewsAndControls[4]).Close();
        });
    }

    [Fact]
    public void AppIconAsset_And_TrayIcons_LoadCleanly()
    {
        fx.RunOnUi(() =>
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://WakeGuard.App/Assets/WakeGuard.ico"));
            var appIcon = new WindowIcon(iconStream);
            Assert.NotNull(appIcon);

            foreach (var color in Enum.GetValues<TrayStatusColor>())
            {
                var statusIcon = WakeGuardIconRenderer.CreateTrayWindowIcon(color);
                Assert.NotNull(statusIcon);
            }
        });
    }

    [Fact]
    public void TrayIconService_RegistersOnApplication_And_DisposesCleanly()
    {
        fx.RunOnUi(() =>
        {
            using (var tray = new TrayIconService(fx.App))
            {
                var icons = TrayIcon.GetIcons(fx.App);
                Assert.NotNull(icons);
                var registered = Assert.Single(icons);
                Assert.True(registered.IsVisible);
                Assert.NotNull(registered.Icon);
                Assert.NotNull(registered.Menu);

                tray.UpdateSleepControlState(SleepControlMode.Heuristic, "WakeGuard (Heuristic) — Active");
                tray.UpdateStatus(TrayStatusColor.Amber, "Monitor Only — 1 blocker", isPaused: true);
            }

            var remaining = TrayIcon.GetIcons(fx.App);
            Assert.True(remaining is null || remaining.Count == 0);
        });
    }

    [Theory]
    [InlineData(false, WindowCloseReason.WindowClosing, true, true)]
    [InlineData(false, WindowCloseReason.Undefined, true, true)]
    [InlineData(true, WindowCloseReason.WindowClosing, true, false)]
    [InlineData(false, WindowCloseReason.WindowClosing, false, false)]
    [InlineData(false, WindowCloseReason.OSShutdown, true, false)]
    [InlineData(false, WindowCloseReason.ApplicationShutdown, true, false)]
    [InlineData(false, WindowCloseReason.OwnerWindowClosing, true, false)]
    public void MainWindow_CloseToTrayPolicy_RespectsExplicitExitAndOsShutdown(
        bool allowExplicitExit,
        WindowCloseReason reason,
        bool minimizeToTrayEnabled,
        bool expectedHideToTray)
    {
        var actual = MainWindow.ShouldHideToTrayOnClose(allowExplicitExit, reason, minimizeToTrayEnabled);
        Assert.Equal(expectedHideToTray, actual);
    }

    [Theory]
    [InlineData("floor 2.0% (edge 6.0%)", "2.0% / 6.0%")]
    [InlineData("floor 0.1 MB/s (edge 1.2 MB/s)", "0.1 MB/s / 1.2 MB/s")]
    [InlineData("Stuck cutoff 45m", "Stuck cutoff 45m")]
    [InlineData("N/A", "N/A")]
    [InlineData("", "N/A")]
    public void HeuristicSignalRowViewModel_FormatFloorEdge_ProducesConciseFormat(string input, string expected)
    {
        Assert.Equal(expected, HeuristicSignalRowViewModel.FormatFloorEdge(input));
    }

    [Fact]
    public void Phase2Views_MeasureAndArrange_At980x660_WithoutThrowing()
    {
        fx.RunOnUi(() =>
        {
            foreach (UserControl view in new UserControl[] { new HeuristicView(), new KeepAwakeView(), new AutoSleepView() })
            {
                if (view is HeuristicView hv)
                {
                    Assert.NotNull(hv);
                }
                var host = new Window
                {
                    Width = 980,
                    Height = 660,
                    Content = view
                };
                host.Show();
                host.UpdateLayout();
                host.Close();
            }
        });
    }

    [Theory]
    [InlineData(null, "*WakeOnPattern", "Wake on Pattern Match")]
    [InlineData("", "*WakeOnMagicPacket", "Wake on Magic Packet")]
    [InlineData("   ", "S5WakeOnLan", "Shutdown Wake-On-Lan (S5)")]
    [InlineData("Wake on Magic Packet", "*WakeOnMagicPacket", "Wake on Magic Packet")]
    [InlineData(null, "*CustomWake", "CustomWake")]
    [InlineData("", "", "Wake Property")]
    public void NicPropertyRowViewModel_FormatPropertyDisplayName_HandlesBlankAndKeywords(
        string? displayName,
        string? keyword,
        string expected)
    {
        Assert.Equal(expected, NicPropertyRowViewModel.FormatPropertyDisplayName(displayName, keyword));
    }

    [Fact]
    public void BlockerEntityRowViewModel_FormatRequestTypeBadges_SplitsCleanly()
    {
        var badges = BlockerEntityRowViewModel.FormatRequestTypeBadges(
            PowerRequestTypeFlags.Display | PowerRequestTypeFlags.System | PowerRequestTypeFlags.AwayMode);
        Assert.Equal(["DISPLAY", "SYSTEM", "AWAYMODE"], badges);
        Assert.Empty(BlockerEntityRowViewModel.FormatRequestTypeBadges(PowerRequestTypeFlags.None));
    }

    [Fact]
    public void Phase3Views_MeasureAndArrange_At980x660_WithoutThrowing()
    {
        fx.RunOnUi(() =>
        {
            foreach (UserControl view in new UserControl[]
            {
                new BlockersView(),
                new TimelineView(),
                new PowerSettingsView(),
                new SettingsView()
            })
            {
                var host = new Window
                {
                    Width = 980,
                    Height = 660,
                    Content = view
                };
                host.Show();
                host.UpdateLayout();
                host.Close();
            }
        });
    }

    [Theory]
    [InlineData(false, false, false, "Not Loaded", false, false)]
    [InlineData(false, true, false, "Checking...", false, false)]
    [InlineData(true, true, true, "Checking...", false, false)]
    [InlineData(true, false, false, "Healthy", true, false)]
    [InlineData(true, false, true, "Notice", false, true)]
    public void PowerSettingsViewModel_EvaluateWolHealthStatus_DoesNotShowHealthyBeforeLoaded(
        bool isLoaded,
        bool isLoading,
        bool hasWarning,
        string expectedLabel,
        bool expectedOk,
        bool expectedWarn)
    {
        var (label, isOk, isWarn) = PowerSettingsViewModel.EvaluateWolHealthStatus(isLoaded, isLoading, hasWarning);
        Assert.Equal(expectedLabel, label);
        Assert.Equal(expectedOk, isOk);
        Assert.Equal(expectedWarn, isWarn);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("Details in Technical Details", false)]
    [InlineData("details in technical details", false)]
    [InlineData("Monitors turned off after 10 min idle.", true)]
    public void TimelineEntryRowViewModel_IsMeaningfulDetail_CollapsesTautologicalPlaceholder(
        string? details,
        bool expected)
    {
        Assert.Equal(expected, TimelineEntryRowViewModel.IsMeaningfulDetail(details));
    }

    [Fact]
    public void AfterglowGameDetector_Win32KernelPathAndWindowEnumeration_WorkLiveWithoutThrowing()
    {
        var (kernelPath, dosPath) = WindowsGameDetectionProvider.ProbeProcessPathByKernel(Environment.ProcessId);
        Assert.False(string.IsNullOrWhiteSpace(kernelPath));
        Assert.StartsWith(@"\Device\", kernelPath, StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
        {
            Assert.Equal(Environment.ProcessPath, dosPath, ignoreCase: true);
        }

        var sources = WindowsGameSources.Load();
        Assert.NotNull(sources.KnownGames);
        Assert.NotNull(sources.GameFolders);

        var detector = new WindowsGameDetectionProvider();
        var snap = detector.Sample(new GameFilterLists(), TimeSpan.FromSeconds(5), 75, DateTimeOffset.UtcNow);
        Assert.NotNull(snap);
    }

    [Fact]
    public void HeuristicSignalRowViewModel_ShowsLearningConfidence_WithoutAProgressTarget()
    {
        var fresh = new HeuristicSignalRowViewModel
        {
            Score = new HeuristicSignalScore(
                "Cpu", "CPU", "9.5%", "floor 2.0% (edge 6.0%)", 0.75, 1.0, 0.75,
                SignalReliabilityStatus.Active, false, "45s avg 11.4% · Work 11.0% · learning quiet level",
                QuietSampleMinutes: 0, QuietTargetMinutes: 20.0, WorkSampleMinutes: 12.0,
                WorkAverageText: "11.0%", EffectiveThresholdText: "13.2%")
        };
        // No "Warm NN%" bar to fill: a learning signal is simply Active, with its confidence in the tooltip.
        Assert.Equal("Active", fresh.ShortStatusText);
        Assert.Contains("0% confidence", fresh.RowToolTipText, StringComparison.Ordinal);
        Assert.DoesNotContain("/ 20 min", fresh.RowToolTipText, StringComparison.Ordinal);
        Assert.Contains("11.0%", fresh.RowToolTipText, StringComparison.Ordinal);
        Assert.Contains("13.2%", fresh.RowToolTipText, StringComparison.Ordinal);

        var partial = new HeuristicSignalRowViewModel
        {
            Score = fresh.Score with { QuietSampleMinutes = 20.0 }
        };
        Assert.Contains("95% confidence", partial.RowToolTipText, StringComparison.Ordinal);
    }

    [Fact]
    public void Program_ResolveExecutableFilePath_PrefersDirectExeOverDotnetHost()
    {
        const string baseDir = @"C:\Apps\WakeGuard\";
        const string portableExe = @"C:\Downloads\WakeGuard.win-x64.exe";
        const string dotnetHost = @"C:\Program Files\dotnet\dotnet.exe";

        Assert.Equal(
            portableExe,
            Program.ResolveExecutableFilePath(baseDir, "WakeGuard.App", portableExe, p => p == portableExe));

        Assert.Equal(
            @"C:\Apps\WakeGuard\WakeGuard.App.exe",
            Program.ResolveExecutableFilePath(baseDir, "WakeGuard.App", dotnetHost, _ => true));
    }

    [Fact]
    public void UpdateHandoff_ParsesPreviousPidAndCleansUpLeftoverFiles()
    {
        Assert.Equal(4321, UpdateHandoff.TryParsePreviousVersionProcessId(["--tray", "--previous-version", "4321"]));
        Assert.Null(UpdateHandoff.TryParsePreviousVersionProcessId(["--tray"]));
        Assert.Null(UpdateHandoff.TryParsePreviousVersionProcessId(["--previous-version", "notanumber"]));

        var installerArgs = UpdateHandoff.GetInstallerArguments(4321);
        Assert.Contains("/SILENT", installerArgs, StringComparison.Ordinal);
        Assert.Contains("/UPDATE=1", installerArgs, StringComparison.Ordinal);
        Assert.Contains("/UPDATEPID=4321", installerArgs, StringComparison.Ordinal);

        var tempDir = Path.Combine(Path.GetTempPath(), $"wakeguard-handoff-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var exePath = Path.Combine(tempDir, "WakeGuard.App.exe");
            var oldPath = UpdateHandoff.GetBackupExecutablePath(exePath);
            var newPath = UpdateHandoff.GetNewExecutablePath(exePath);
            File.WriteAllText(exePath, "current");
            File.WriteAllText(oldPath, "old");
            File.WriteAllText(newPath, "new");

            UpdateHandoff.CleanUp(exePath);

            Assert.True(File.Exists(exePath));
            Assert.False(File.Exists(oldPath));
            Assert.False(File.Exists(newPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void NetworkConnectionOwners_SeparatesDedicatedMediaPortsFromSmbPort445()
    {
        Assert.Null(NetworkConnectionOwners.ClassifyDedicatedMediaPort(445));
        Assert.NotNull(NetworkConnectionOwners.ClassifySmbPort(445));
        Assert.NotNull(NetworkConnectionOwners.ClassifyInboundServerPort(445));

        foreach (var mediaPort in new[] { 32400, 8096, 8920 })
        {
            Assert.NotNull(NetworkConnectionOwners.ClassifyDedicatedMediaPort(mediaPort));
            Assert.Null(NetworkConnectionOwners.ClassifySmbPort(mediaPort));
            Assert.NotNull(NetworkConnectionOwners.ClassifyInboundServerPort(mediaPort));
        }

        Assert.Null(NetworkConnectionOwners.ClassifyDedicatedMediaPort(443));
        Assert.Null(NetworkConnectionOwners.ClassifyInboundServerPort(443));
    }

    [Fact]
    public void StartupTaskCliHandler_Uninstall_SucceedsWhenDatabaseInitializationFails()
    {
        const string exePath = @"C:\Program Files\WakeGuard\WakeGuard.exe";
        var existingXml = WakeGuard.Core.Services.TaskSchedulerService.BuildTaskXml(@"PC\User", exePath);
        var runner = new StubProcessRunner(
            new ProcessResult(0, existingXml, string.Empty),
            new ProcessResult(0, "SUCCESS", string.Empty),
            new ProcessResult(1, string.Empty, "not found"));

        var exitCode = StartupTaskCliHandler.Run(
            WakeGuard.Core.Services.StartupTaskCliAction.Uninstall,
            exePath,
            storeFactory: () => throw new InvalidOperationException("Simulated corrupt/locked SQLite database"),
            processRunner: runner,
            userIdResolver: () => @"PC\User");

        Assert.Equal(0, exitCode);
        Assert.Contains(runner.ExecutedCommands, c => c.Arguments.Any(a => string.Equals(a, "/delete", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void WindowsHardwareProfileProvider_ReadWmiPlatformFacts_DoesNotDeadlockFromMtaThreadUnderAvaloniaHeadless()
    {
        _ = fx.App;

        (IReadOnlyList<int>? ChassisTypes, int? PcSystemType, int? OsProductType) facts = default;
        Exception? error = null;
        using var done = new ManualResetEventSlim(false);
        var mtaThread = new Thread(() =>
        {
            try
            {
                facts = WindowsHardwareProfileProvider.ReadWmiPlatformFacts();
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                done.Set();
            }
        })
        {
            IsBackground = true
        };
        if (OperatingSystem.IsWindows())
        {
            mtaThread.SetApartmentState(ApartmentState.MTA);
        }
        mtaThread.Start();

        Assert.True(done.Wait(TimeSpan.FromSeconds(8)));
        Assert.Null(error);
        Assert.Contains(facts.OsProductType, new int?[] { 1, 2, 3 });
    }

    [Fact]
    public void WindowsSystemPowerController_DisposeOffUiThread_DoesNotDeadlockUnderAvaloniaHeadless()
    {
        _ = fx.App;

        Exception? error = null;
        using var done = new ManualResetEventSlim(false);
        var mtaThread = new Thread(() =>
        {
            try
            {
                using var controller = new WindowsSystemPowerController(new ProcessRunner());
                controller.ClearKeepAwakeHold();
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                done.Set();
            }
        })
        {
            IsBackground = true
        };
        if (OperatingSystem.IsWindows())
        {
            mtaThread.SetApartmentState(ApartmentState.MTA);
        }
        mtaThread.Start();

        Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
        Assert.Null(error);
    }

    private sealed class StubProcessRunner(params ProcessResult[] responses) : IProcessRunner
    {
        private readonly Queue<ProcessResult> _queue = new(responses);
        public List<ProcessCommand> ExecutedCommands { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default)
        {
            ExecutedCommands.Add(command);
            return Task.FromResult(_queue.Count > 0 ? _queue.Dequeue() : new ProcessResult(0, string.Empty, string.Empty));
        }
    }

    private static void CollectKeys(IResourceDictionary dict, HashSet<object> keys)
    {
        foreach (var key in dict.Keys)
        {
            keys.Add(key);
        }

        foreach (var themeDict in dict.ThemeDictionaries.Values)
        {
            if (themeDict is IResourceDictionary typedThemeDict)
            {
                CollectKeys(typedThemeDict, keys);
            }
        }

        foreach (var merged in dict.MergedDictionaries)
        {
            if (merged is IResourceDictionary mergedDict)
            {
                CollectKeys(mergedDict, keys);
            }
        }
    }
}
