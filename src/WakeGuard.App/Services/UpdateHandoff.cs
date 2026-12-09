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
