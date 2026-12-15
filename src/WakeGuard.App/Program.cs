using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using WakeGuard.App.Services;
using WakeGuard.Core.Services;

namespace WakeGuard.App;

public static partial class Program
{
    private const string AppUserModelId = "WakeGuard.Desktop.App";

    public static string DisplayName { get; } = "WakeGuard";
    public static string AssetPrefix { get; } = "WakeGuard";

    public static Version Version { get; } = NormalizeVersion(Assembly.GetExecutingAssembly().GetName().Version);
    public static string VersionString { get; } = Version.ToString(3);
    public static bool IsDevelopmentBuild { get; } = Version.Major is <= 0 or >= 999;

    public static string ProjectUrl { get; } = "https://github.com/Daddysucc/WakeGuard";
    public static string ProjectReleasesUrl { get; } = $"{ProjectUrl}/releases";
    public static string LatestReleaseApiUrl { get; } = "https://api.github.com/repos/Daddysucc/WakeGuard/releases/latest";

    public static string GetChangelogUrl(Version version) =>
        $"https://raw.githubusercontent.com/Daddysucc/WakeGuard/v{version.ToString(3)}/Changelog.md";

    public static string ExecutableDirPath { get; } = AppContext.BaseDirectory;

    public static string ExecutableFilePath { get; } =
        ResolveExecutableFilePath(ExecutableDirPath, "WakeGuard.App", Environment.ProcessPath, File.Exists);

    /// <summary>
    /// Copies installed by the installer have a <c>.installed</c> marker next to the executable and
    /// update through the installer; portable copies replace their own executable in place.
    /// </summary>
    public static bool IsInstalled =>
        File.Exists(Path.Combine(Path.GetDirectoryName(ExecutableFilePath) ?? ExecutableDirPath, ".installed"));

    internal static SingleInstanceGuard? Instance { get; private set; }
    private static Action? _onActivationRequested;

    internal static string ResolveExecutableFilePath(
        string baseDirPath,
        string appName,
        string? processPath,
        Func<string, bool> fileExists)
    {
        if (!string.IsNullOrWhiteSpace(processPath)
            && !string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase)
            && fileExists(processPath))
        {
            return processPath;
        }

        return Path.Combine(baseDirPath, appName + ".exe");
    }

    internal static void ListenForActivation(Action onActivationRequested)
    {
        _onActivationRequested = onActivationRequested;
        Instance?.StartListening(onActivationRequested);
    }

    internal static void ReleaseInstance()
    {
        Instance?.Dispose();
        Instance = null;
    }

    internal static bool TryReacquireInstance()
    {
        if (Instance is not null)
        {
            return true;
        }

        var guard = SingleInstanceGuard.Acquire();
        if (!guard.IsPrimaryInstance)
        {
            guard.Dispose();
            return false;
        }

        Instance = guard;
        if (_onActivationRequested is not null)
        {
            Instance.StartListening(_onActivationRequested);
        }

        return true;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder
            .Configure<App>()
            .UsePlatformDetect()
            .With(
                new Win32PlatformOptions
                {
                    // Redirection surface + Software rendering matches Afterglow's minimal idle CPU/RAM profile
                    // (avoids continuous WinUI Composition ticks waking dwm.exe while idle in the tray).
                    CompositionMode = [Win32CompositionMode.RedirectionSurface],
                    RenderingMode = [Win32RenderingMode.Software]
                })
            .LogToTrace();

    [STAThread]
    public static int Main(string[] args)
    {
        CrashLogger.RegisterGlobalHandlers();

        // The uninstaller asks for any temporary system changes to be put back, without starting the app
        if (TemporaryMitigationCleanup.IsRequested(args))
        {
            return TemporaryMitigationCleanup.Run();
        }

        // The installer/uninstaller registers or removes the logon task silently without starting the UI
        var startupTaskAction = StartupTaskCliHandler.Parse(args);
        if (startupTaskAction != StartupTaskCliAction.None)
        {
            return StartupTaskCliHandler.Run(startupTaskAction, ExecutableFilePath);
        }

        // Unelevated starts hand off to the elevated copy (via the launcher task, so without a UAC prompt) and exit
        if (ElevationLauncher.HandleStartup(args, ExecutableFilePath, IsInstalled) is { } handoffExitCode)
        {
            return handoffExitCode;
        }

        TrySetAppUserModelId();

        if (UpdateHandoff.TryParsePreviousVersionProcessId(args) is { } previousPid)
        {
            WaitForPreviousVersionToExit(previousPid);
        }

        Instance = SingleInstanceGuard.Acquire();
        if (!Instance.IsPrimaryInstance)
        {
            Instance.SignalPrimaryToActivate();
            Instance.Dispose();
            Instance = null;
            return 0;
        }

        try
        {
            UpdateHandoff.CleanUp(ExecutableFilePath);
            ElevationLauncher.EnsureLauncherTaskInBackground(ExecutableFilePath, IsInstalled);
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("Program.Main", ex);
            return 1;
        }
        finally
        {
            ReleaseInstance();
        }
    }

    private static Version NormalizeVersion(Version? version)
    {
        if (version is null)
        {
            return new Version(1, 0, 0);
        }

        return new Version(version.Major, Math.Max(version.Minor, 0), Math.Max(version.Build, 0));
    }

    private static void WaitForPreviousVersionToExit(int processId)
    {
        try
        {
            using var previous = Process.GetProcessById(processId);
            using var current = Process.GetCurrentProcess();
            if (string.Equals(previous.ProcessName, current.ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                previous.WaitForExit(TimeSpan.FromSeconds(30));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // Previous process already exited
        }
    }

    private static void TrySetAppUserModelId()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            _ = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        }
        catch
        {
            // Best-effort Windows shell taskbar / Task Manager grouping identity
        }
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetCurrentProcessExplicitAppUserModelID(string appId);
}
