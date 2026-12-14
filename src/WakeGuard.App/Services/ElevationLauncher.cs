using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Makes WakeGuard always run elevated without a UAC prompt on every start.
/// <para>
/// The executable is manifested <c>asInvoker</c>. When it starts unelevated (Start menu, shortcut, the installer's
/// "Launch WakeGuard"), it runs the on-demand <see cref="TaskSchedulerService.LauncherTaskName"/> task, which is
/// registered with highest privileges for this user, and exits; Task Scheduler starts the elevated copy with no
/// prompt. Registering that task needs one elevation, done by the installer (<c>--register-launcher</c>) or, failing
/// that, by the first elevated run after a single UAC prompt.
/// </para>
/// <para>
/// The task is only registered for installed copies (Program Files, writable only by administrators): a
/// highest-privileges task pointing at an executable in a user-writable folder would let any program running as this
/// user replace it and gain administrator rights silently. Portable copies ask for elevation with UAC instead.
/// </para>
/// </summary>
internal static partial class ElevationLauncher
{
    public const string RegisterLauncherArg = "--register-launcher";
    public const string UnregisterLauncherArg = "--unregister-launcher";

    /// <summary>Passed by the elevation fallback, so an elevated start that still isn't elevated can't loop.</summary>
    private const string ElevatedRelayArg = "--elevated-relay";

    private const int ErrorCancelled = 1223;
    private const int AsfwAny = -1;

    public static bool IsElevated => Environment.IsPrivilegedProcess;

    /// <summary>
    /// Called at the very start of <c>Main</c>, before the single-instance guard: an unelevated process can't open
    /// the mutex the elevated instance created, so it must hand off before touching it.
    /// </summary>
    /// <returns>An exit code when this process should exit now, or null to carry on starting the app.</returns>
    public static int? HandleStartup(string[] args, string exePath, bool isInstalled)
    {
        if (HasArg(args, RegisterLauncherArg))
        {
            return IsElevated && TryRegisterLauncherTask(exePath, isInstalled, out _) ? 0 : 1;
        }

        if (HasArg(args, UnregisterLauncherArg))
        {
            return RunSchtasks(CommandBuilder.BuildDeleteScheduledTask(TaskSchedulerService.LauncherTaskName), out _) == 0 ? 0 : 1;
        }

        if (IsElevated || HasArg(args, ElevatedRelayArg))
        {
            // Already elevated, or elevation was requested and refused by policy: start normally
            return null;
        }

        // Let the elevated copy that Task Scheduler (or UAC) starts bring its window to the front
        _ = AllowSetForegroundWindow(AsfwAny);

        // The launcher task can't pass arguments through, so only use it for plain launches
        if (args.Length == 0 && TryRunLauncherTask(exePath, isInstalled))
        {
            return 0;
        }

        return RelaunchWithUac(exePath, args);
    }

    /// <summary>
    /// Registers (or repairs) the launcher task for the current user. Only for installed copies.
    /// </summary>
    public static bool TryRegisterLauncherTask(string exePath, bool isInstalled, out string? error)
    {
        error = null;
        if (!IsElevated)
        {
            error = "Registering the launcher task needs administrator rights.";
            return false;
        }

        if (!isInstalled || TaskSchedulerService.IsDebugBuildPath(exePath))
        {
            error = "Only installed copies of WakeGuard register the launcher task.";
            return false;
        }

        var userSid = WindowsIdentity.GetCurrent().User?.Value;
        if (string.IsNullOrWhiteSpace(userSid))
        {
            error = "Could not determine the current user.";
            return false;
        }

        var existing = QueryLauncherTask();
        if (existing.MatchesExecutable(exePath) && existing.RunsWithHighestPrivileges)
        {
            return true;
        }

        var xmlPath = Path.Combine(Path.GetTempPath(), $"wakeguard-launcher-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(xmlPath, TaskSchedulerService.BuildLauncherTaskXml(userSid, exePath), System.Text.Encoding.Unicode);
            var exit = RunSchtasks(
                CommandBuilder.BuildCreateScheduledTaskFromXml(TaskSchedulerService.LauncherTaskName, xmlPath),
                out var stderr);
            if (exit != 0)
            {
                error = string.IsNullOrWhiteSpace(stderr) ? $"schtasks exited with code {exit}." : stderr.Trim();
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            try { File.Delete(xmlPath); } catch { }
        }
    }

    /// <summary>
    /// For the elevated instance: makes sure the launcher task exists and points at this executable (e.g. after the
    /// install folder changed), so the next unelevated launch needs no UAC prompt. Runs in the background.
    /// </summary>
    public static void EnsureLauncherTaskInBackground(string exePath, bool isInstalled)
    {
        if (!IsElevated || !isInstalled)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            if (!TryRegisterLauncherTask(exePath, isInstalled, out var error) && error is not null)
            {
                CrashLogger.LogMessage("ElevationLauncher", $"Could not register the launcher task: {error}");
            }
        });
    }

    private static bool TryRunLauncherTask(string exePath, bool isInstalled)
    {
        // Only hand off to a task that starts this same executable (a portable copy must not start the installed one)
        var status = QueryLauncherTask();
        if (status.Exists && (!status.MatchesExecutable(exePath) || !status.RunsWithHighestPrivileges))
        {
            return false;
        }

        // If the task couldn't be read (it's missing, or this unelevated token isn't allowed to read its
        // definition), a portable copy goes straight to UAC; the installed copy, which registered the task,
        // still tries to run it, and falls back to UAC if that fails too.
        if (!status.Exists && !isInstalled)
        {
            return false;
        }

        return RunSchtasks(CommandBuilder.BuildRunScheduledTask(TaskSchedulerService.LauncherTaskName), out _) == 0;
    }

    private static ScheduledTaskStatus QueryLauncherTask()
    {
        var exit = RunSchtasks(
            CommandBuilder.BuildQueryScheduledTaskXml(TaskSchedulerService.LauncherTaskName),
            out _,
            out var stdout);
        return exit == 0
            ? TaskSchedulerService.ParseTaskXml(stdout)
            : new ScheduledTaskStatus(false, null, null, false, false);
    }

    private static int RelaunchWithUac(string exePath, string[] args)
    {
        var startInfo = new ProcessStartInfo(exePath)
        {
            UseShellExecute = true,
            Verb = "runas"
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }
        startInfo.ArgumentList.Add(ElevatedRelayArg);

        try
        {
            using var _ = Process.Start(startInfo);
            return 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            CrashLogger.LogMessage("ElevationLauncher.RelaunchWithUac", "Elevation prompt cancelled by user.");
            if (NotificationPolicy.ShouldShowNativeUacCancelDialog(args))
            {
                _ = MessageBoxW(
                    IntPtr.Zero,
                    "WakeGuard needs administrator rights to read and change Windows power requests, so it was not started.\n\n" +
                    "Open WakeGuard again and choose Yes when Windows asks for permission.",
                    "WakeGuard",
                    0x00000030 /* MB_ICONWARNING */);
            }
            return 1;
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("ElevationLauncher.RelaunchWithUac", ex);
            return 1;
        }
    }

    private static int RunSchtasks(ProcessCommand command, out string stderr) =>
        RunSchtasks(command, out stderr, out _);

    private static int RunSchtasks(ProcessCommand command, out string stderr, out string stdout)
    {
        stderr = string.Empty;
        stdout = string.Empty;
        try
        {
            var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in command.Arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return -1;
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(15000))
            {
                try { process.Kill(); } catch { }
                return -1;
            }

            stdout = stdoutTask.GetAwaiter().GetResult();
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static bool HasArg(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
