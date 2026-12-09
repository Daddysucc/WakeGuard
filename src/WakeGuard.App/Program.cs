using System.Runtime.InteropServices;
using Avalonia;
using WakeGuard.App.Services;

namespace WakeGuard.App;

public static partial class Program
{
    private const string AppUserModelId = "WakeGuard.Desktop.App";

    internal static SingleInstanceGuard? Instance { get; private set; }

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
        TrySetAppUserModelId();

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
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("Program.Main", ex);
            return 1;
        }
        finally
        {
            Instance?.Dispose();
            Instance = null;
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
