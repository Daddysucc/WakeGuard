using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace WakeGuard.App.Services;

/// <summary>
/// Manages safe in-place replacement of the running WakeGuard executable during automatic updates,
/// handing off execution to the new binary and cleaning up leftover files on startup.
/// </summary>
internal static class UpdateHandoff
{
    public const string PreviousVersionArgument = "--previous-version";

    internal static string GetNewExecutablePath(string executableFilePath) => executableFilePath + ".new";

    internal static string GetBackupExecutablePath(string executableFilePath) => executableFilePath + ".old";

    // Where the installer is downloaded to (and removed from, once the new version has started)
    internal static string InstallerDirPath { get; } = Path.Combine(Path.GetTempPath(), "WakeGuard-Update");

    // Installs without asking anything (only showing its progress), waits for this process to exit,
    // and starts the new version afterwards (see Installer\Installer.iss)
    internal static string GetInstallerArguments(int processId) =>
        "/SILENT /SUPPRESSMSGBOXES /NORESTART /SP- /UPDATE=1 "
        + $"/UPDATEPID={processId.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Starts the downloaded installer, which waits for this process to exit, installs the update
    /// over the existing installation, and starts the new version. WakeGuard already runs elevated,
    /// so no administrator prompt is shown. If the installer can't be started, this app carries on.
    /// </summary>
    public static void StartInstaller(
        string installerPath,
        int currentProcessId,
        Action releaseInstance,
        Func<bool> tryReacquireInstance)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installerPath);
        ArgumentNullException.ThrowIfNull(releaseInstance);
        ArgumentNullException.ThrowIfNull(tryReacquireInstance);

        if (!File.Exists(installerPath))
        {
            throw new FileNotFoundException("Downloaded installer was not found.", installerPath);
        }

        // The installer won't replace files while WakeGuard holds its single-instance mutex
        releaseInstance();

        try
        {
            // Normally WakeGuard is elevated and the installer starts silently. If elevation was refused at startup,
            // go through the shell so Windows shows its admin prompt instead of failing with "requires elevation".
            using var installer = Process.Start(new ProcessStartInfo(installerPath, GetInstallerArguments(currentProcessId))
            {
                UseShellExecute = !ElevationLauncher.IsElevated,
                WorkingDirectory = Path.GetDirectoryName(installerPath) ?? string.Empty
            });

            if (installer is null)
            {
                throw new InvalidOperationException("Update installer failed to launch.");
            }
        }
        catch
        {
            tryReacquireInstance();
            throw;
        }
    }

    internal static int? TryParsePreviousVersionProcessId(string[]? args)
    {
        if (args is null || args.Length == 0)
        {
            return null;
        }

        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], PreviousVersionArgument, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
                && pid > 0)
            {
                return pid;
            }
        }

        return null;
    }

    public static void CleanUp(string executableFilePath)
    {
        if (string.IsNullOrWhiteSpace(executableFilePath))
        {
            return;
        }

        TryDelete(GetBackupExecutablePath(executableFilePath));
        TryDelete(GetNewExecutablePath(executableFilePath));

        try
        {
            if (Directory.Exists(InstallerDirPath))
            {
                Directory.Delete(InstallerDirPath, recursive: true);
            }
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("UpdateHandoff.CleanUpInstaller", ex);
        }
    }

    public static void ReplaceExecutable(
        string executableFilePath,
        string newExecutableFilePath,
        int currentProcessId,
        Action releaseInstance,
        Func<bool> tryReacquireInstance)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executableFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(newExecutableFilePath);
        ArgumentNullException.ThrowIfNull(releaseInstance);
        ArgumentNullException.ThrowIfNull(tryReacquireInstance);

        if (!File.Exists(executableFilePath))
        {
            throw new FileNotFoundException("Current executable file was not found.", executableFilePath);
        }

        if (!File.Exists(newExecutableFilePath))
        {
            throw new FileNotFoundException("Downloaded update executable was not found.", newExecutableFilePath);
        }

        var backupPath = GetBackupExecutablePath(executableFilePath);
        TryDelete(backupPath);
        File.Move(executableFilePath, backupPath);

        try
        {
            File.Move(newExecutableFilePath, executableFilePath);
        }
        catch
        {
            try
            {
                if (!File.Exists(executableFilePath) && File.Exists(backupPath))
                {
                    File.Move(backupPath, executableFilePath);
                }
            }
            catch (Exception rollbackEx)
            {
                CrashLogger.LogException("UpdateHandoff.RollbackMove", rollbackEx);
            }

            throw;
        }

        releaseInstance();

        try
        {
            using var started = Process.Start(new ProcessStartInfo(executableFilePath)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(executableFilePath) ?? string.Empty,
                ArgumentList =
                {
                    PreviousVersionArgument,
                    currentProcessId.ToString(CultureInfo.InvariantCulture)
                }
            });

            if (started is null)
            {
                throw new InvalidOperationException("Updated executable failed to launch.");
            }
        }
        catch
        {
            try
            {
                if (File.Exists(executableFilePath))
                {
                    File.Move(executableFilePath, newExecutableFilePath, overwrite: true);
                }

                if (File.Exists(backupPath))
                {
                    File.Move(backupPath, executableFilePath);
                }
            }
            catch (Exception rollbackEx)
            {
                CrashLogger.LogException("UpdateHandoff.RollbackLaunch", rollbackEx);
            }
            finally
            {
                tryReacquireInstance();
            }

            throw;
        }
    }

    private static void TryDelete(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("UpdateHandoff.TryDelete", ex);
        }
    }
}
