using System.Xml.Linq;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Storage;

namespace WakeGuard.Core.Services;

public sealed record ScheduledTaskStatus(
    bool Exists,
    string? RegisteredCommand,
    string? RegisteredArguments,
    bool RunsWithHighestPrivileges,
    bool HasNoTimeLimit)
{
    public bool MatchesExecutable(string? exePath)
    {
        if (!Exists || string.IsNullOrWhiteSpace(RegisteredCommand) || string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        return string.Equals(
            RegisteredCommand.Trim().Trim('"'),
            exePath.Trim().Trim('"'),
            StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record ScheduledTaskOperationResult(
    bool Succeeded,
    ScheduledTaskStatus Status,
    string? ErrorMessage = null);

public interface ITaskSchedulerService
{
    Task<ScheduledTaskStatus> QueryStatusAsync(CancellationToken cancellationToken = default);
    Task<ScheduledTaskOperationResult> CreateOrUpdateTaskAsync(string targetExePath, string userId, ChangeInitiator initiator, DateTimeOffset nowUtc, CancellationToken cancellationToken = default);
    Task<ScheduledTaskOperationResult> RefreshTaskIfExistsAsync(string targetExePath, string userId, ChangeInitiator initiator, DateTimeOffset nowUtc, CancellationToken cancellationToken = default);
    Task<ScheduledTaskOperationResult> DeleteTaskAsync(ChangeInitiator initiator, DateTimeOffset nowUtc, CancellationToken cancellationToken = default);
}

public enum StartupTaskCliAction
{
    None = 0,
    Install = 1,
    InstallIfExists = 2,
    Uninstall = 3
}

public static class StartupTaskCli
{
    public const string InstallArg = "--install-startup-task";
    public const string UninstallArg = "--uninstall-startup-task";
    public const string IfExistsArg = "--if-exists";

    public static StartupTaskCliAction ParseArgs(string[]? args)
    {
        if (args is null || args.Length == 0)
        {
            return StartupTaskCliAction.None;
        }

        var hasInstall = false;
        var hasIfExists = false;
        var hasUninstall = false;

        foreach (var arg in args)
        {
            if (string.Equals(arg, UninstallArg, StringComparison.OrdinalIgnoreCase))
            {
                hasUninstall = true;
            }
            else if (string.Equals(arg, InstallArg, StringComparison.OrdinalIgnoreCase))
            {
                hasInstall = true;
            }
            else if (string.Equals(arg, IfExistsArg, StringComparison.OrdinalIgnoreCase))
            {
                hasIfExists = true;
            }
        }

        if (hasUninstall)
        {
            return StartupTaskCliAction.Uninstall;
        }

        if (hasInstall)
        {
            return hasIfExists ? StartupTaskCliAction.InstallIfExists : StartupTaskCliAction.Install;
        }

        return StartupTaskCliAction.None;
    }

    public static Task<ScheduledTaskOperationResult> ExecuteAsync(
        StartupTaskCliAction action,
        ITaskSchedulerService scheduler,
        string targetExePath,
        string userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scheduler);

        return action switch
        {
            StartupTaskCliAction.Install => scheduler.CreateOrUpdateTaskAsync(targetExePath, userId, ChangeInitiator.System, nowUtc, cancellationToken),
            StartupTaskCliAction.InstallIfExists => scheduler.RefreshTaskIfExistsAsync(targetExePath, userId, ChangeInitiator.System, nowUtc, cancellationToken),
            StartupTaskCliAction.Uninstall => scheduler.DeleteTaskAsync(ChangeInitiator.System, nowUtc, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unsupported startup task CLI action.")
        };
    }
}

/// <summary>
/// Manages the Windows Task Scheduler <c>WakeGuard</c> logon task (highest privileges,
/// unlimited execution time, <c>--tray</c> argument) via <c>schtasks.exe</c> XML import.
/// </summary>
public sealed class TaskSchedulerService : ITaskSchedulerService
{
    public const string TaskName = "WakeGuard";
    public const string LauncherTaskName = "WakeGuard Launcher";
    public const string SettingKey = "task.startup.wakeguard";
    private const string TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private readonly WakeGuardStore? _store;
    private readonly IProcessRunner _runner;

    public TaskSchedulerService(WakeGuardStore? store, IProcessRunner runner)
    {
        _store = store;
        _runner = runner;
    }

    public static bool IsDebugBuildPath(string? exePath) =>
        !string.IsNullOrWhiteSpace(exePath)
        && exePath.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase);

    public async Task<ScheduledTaskStatus> QueryStatusAsync(CancellationToken cancellationToken = default)
    {
        var result = await _runner.RunAsync(CommandBuilder.BuildQueryScheduledTaskXml(TaskName), cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return new ScheduledTaskStatus(false, null, null, false, false);
        }

        return ParseTaskXml(result.StandardOutput);
    }

    public async Task<ScheduledTaskOperationResult> CreateOrUpdateTaskAsync(
        string targetExePath,
        string userId,
        ChangeInitiator initiator,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetExePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var prevStatus = await QueryStatusAsync(cancellationToken).ConfigureAwait(false);
        var prevVal = prevStatus.Exists ? $"{prevStatus.RegisteredCommand} {prevStatus.RegisteredArguments}".Trim() : "not configured";

        var tempXmlPath = Path.Combine(Path.GetTempPath(), $"wakeguard-task-{Guid.NewGuid():N}.xml");
        try
        {
            var xml = BuildTaskXml(userId, targetExePath);
            await File.WriteAllTextAsync(tempXmlPath, xml, System.Text.Encoding.Unicode, cancellationToken).ConfigureAwait(false);

            var cmd = CommandBuilder.BuildCreateScheduledTaskFromXml(TaskName, tempXmlPath);
            var cmdLog = CommandBuilder.FormatForLog(cmd);
            var runRes = await _runner.RunAsync(cmd, cancellationToken).ConfigureAwait(false);

            if (!runRes.IsSuccess)
            {
                var err = string.IsNullOrWhiteSpace(runRes.StandardError)
                    ? $"schtasks exited with code {runRes.ExitCode}."
                    : runRes.StandardError.Trim();
                _store?.AppendChangeLog(new ChangeLogEntry
                {
                    TimestampUtc = nowUtc,
                    ActionType = ChangeActionType.ScheduledTaskCreated,
                    SettingKey = SettingKey,
                    TargetDescription = "Start with Windows (Task Scheduler)",
                    PreviousValue = prevVal,
                    NewValue = $"{targetExePath} --tray",
                    CommandExecuted = cmdLog,
                    ExitCode = runRes.ExitCode,
                    Succeeded = false,
                    ErrorMessage = err,
                    Initiator = initiator
                });
                return new ScheduledTaskOperationResult(false, prevStatus, err);
            }

            var verifiedStatus = await QueryStatusAsync(cancellationToken).ConfigureAwait(false);
            if (!verifiedStatus.Exists || !verifiedStatus.MatchesExecutable(targetExePath) || !verifiedStatus.RunsWithHighestPrivileges)
            {
                const string verifyErr = "Read-back verification failed: scheduled task could not be verified after creation.";
                _store?.AppendChangeLog(new ChangeLogEntry
                {
                    TimestampUtc = nowUtc,
                    ActionType = ChangeActionType.ScheduledTaskCreated,
                    SettingKey = SettingKey,
                    TargetDescription = "Start with Windows (Task Scheduler)",
                    PreviousValue = prevVal,
                    NewValue = $"{targetExePath} --tray",
                    CommandExecuted = cmdLog,
                    ExitCode = runRes.ExitCode,
                    Succeeded = false,
                    ErrorMessage = verifyErr,
                    Initiator = initiator
                });
                return new ScheduledTaskOperationResult(false, verifiedStatus, verifyErr);
            }

            _store?.UpsertManagedSetting(new ManagedSetting
            {
                SettingKey = SettingKey,
                Category = ManagedSettingCategory.ScheduledTask,
                ScopeId = TaskName,
                DisplayName = "Start with Windows (Task Scheduler --tray)",
                OriginalValue = prevStatus.Exists ? prevVal : "disabled",
                DesiredValue = "enabled",
                LastObservedValue = "enabled",
                IsLocked = false,
                IsManaged = true,
                LastCheckedUtc = nowUtc,
                UpdatedUtc = nowUtc
            });

            _store?.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = nowUtc,
                ActionType = ChangeActionType.ScheduledTaskCreated,
                SettingKey = SettingKey,
                TargetDescription = "Start with Windows (Task Scheduler)",
                PreviousValue = prevVal,
                NewValue = $"{targetExePath} --tray",
                CommandExecuted = cmdLog,
                ExitCode = runRes.ExitCode,
                Succeeded = true,
                Initiator = initiator
            });

            return new ScheduledTaskOperationResult(true, verifiedStatus);
        }
        finally
        {
            try
            {
                if (File.Exists(tempXmlPath))
                {
                    File.Delete(tempXmlPath);
                }
            }
            catch
            {
                // Best effort temp file cleanup
            }
        }
    }

    public async Task<ScheduledTaskOperationResult> DeleteTaskAsync(
        ChangeInitiator initiator,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        var prevStatus = await QueryStatusAsync(cancellationToken).ConfigureAwait(false);
        var prevVal = prevStatus.Exists ? $"{prevStatus.RegisteredCommand} {prevStatus.RegisteredArguments}".Trim() : "not configured";

        if (!prevStatus.Exists)
        {
            return new ScheduledTaskOperationResult(true, prevStatus);
        }

        var cmd = CommandBuilder.BuildDeleteScheduledTask(TaskName);
        var cmdLog = CommandBuilder.FormatForLog(cmd);
        var runRes = await _runner.RunAsync(cmd, cancellationToken).ConfigureAwait(false);

        if (!runRes.IsSuccess)
        {
            var err = string.IsNullOrWhiteSpace(runRes.StandardError)
                ? $"schtasks exited with code {runRes.ExitCode}."
                : runRes.StandardError.Trim();
            _store?.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = nowUtc,
                ActionType = ChangeActionType.ScheduledTaskRemoved,
                SettingKey = SettingKey,
                TargetDescription = "Remove Start with Windows Task",
                PreviousValue = prevVal,
                NewValue = "disabled",
                CommandExecuted = cmdLog,
                ExitCode = runRes.ExitCode,
                Succeeded = false,
                ErrorMessage = err,
                Initiator = initiator
            });
            return new ScheduledTaskOperationResult(false, prevStatus, err);
        }

        var verifiedStatus = await QueryStatusAsync(cancellationToken).ConfigureAwait(false);
        if (verifiedStatus.Exists)
        {
            const string verifyErr = "Read-back verification failed: scheduled task still exists after deletion.";
            _store?.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = nowUtc,
                ActionType = ChangeActionType.ScheduledTaskRemoved,
                SettingKey = SettingKey,
                TargetDescription = "Remove Start with Windows Task",
                PreviousValue = prevVal,
                NewValue = "disabled",
                CommandExecuted = cmdLog,
                ExitCode = runRes.ExitCode,
                Succeeded = false,
                ErrorMessage = verifyErr,
                Initiator = initiator
            });
            return new ScheduledTaskOperationResult(false, verifiedStatus, verifyErr);
        }

        var existing = _store?.GetManagedSettingByKey(SettingKey);
        if (existing is not null)
        {
            existing.LastObservedValue = "disabled";
            existing.DesiredValue = "disabled";
            existing.LastCheckedUtc = nowUtc;
            existing.UpdatedUtc = nowUtc;
            _store?.UpsertManagedSetting(existing);
        }

        _store?.AppendChangeLog(new ChangeLogEntry
        {
            TimestampUtc = nowUtc,
            ActionType = ChangeActionType.ScheduledTaskRemoved,
            SettingKey = SettingKey,
            TargetDescription = "Remove Start with Windows Task",
            PreviousValue = prevVal,
            NewValue = "disabled",
            CommandExecuted = cmdLog,
            ExitCode = runRes.ExitCode,
            Succeeded = true,
            Initiator = initiator
        });

        return new ScheduledTaskOperationResult(true, verifiedStatus);
    }

    public async Task<ScheduledTaskOperationResult> RefreshTaskIfExistsAsync(
        string targetExePath,
        string userId,
        ChangeInitiator initiator,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetExePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var existing = await QueryStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!existing.Exists)
        {
            return new ScheduledTaskOperationResult(true, existing);
        }

        if (existing.MatchesExecutable(targetExePath)
            && existing.RunsWithHighestPrivileges
            && existing.HasNoTimeLimit
            && string.Equals(existing.RegisteredArguments, "--tray", StringComparison.OrdinalIgnoreCase))
        {
            return new ScheduledTaskOperationResult(true, existing);
        }

        return await CreateOrUpdateTaskAsync(targetExePath, userId, initiator, nowUtc, cancellationToken)
            .ConfigureAwait(false);
    }

    public static string BuildTaskXml(string userId, string targetExePath) =>
        BuildTaskXml(
            userId,
            targetExePath,
            arguments: "--tray",
            includeLogonTrigger: true,
            description: "Launches WakeGuard minimized to the system tray at user logon with administrator privileges.");

    /// <summary>
    /// The on-demand (no trigger) task that lets an unelevated launch of WakeGuard start the elevated app
    /// without a UAC prompt: registering a highest-privileges task needs one elevation (the installer, or
    /// the first elevated run), and running it afterwards does not.
    /// </summary>
    public static string BuildLauncherTaskXml(string userId, string targetExePath) =>
        BuildTaskXml(
            userId,
            targetExePath,
            arguments: null,
            includeLogonTrigger: false,
            description: "Starts WakeGuard with administrator privileges when it is opened from the Start menu or a shortcut, without a UAC prompt.");

    public static string BuildTaskXml(
        string userId,
        string targetExePath,
        string? arguments,
        bool includeLogonTrigger,
        string description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetExePath);

        XNamespace ns = TaskNamespace;
        var exec = new XElement(ns + "Exec", new XElement(ns + "Command", targetExePath.Trim()));
        if (!string.IsNullOrWhiteSpace(arguments))
        {
            exec.Add(new XElement(ns + "Arguments", arguments.Trim()));
        }

        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-16", null),
            new XElement(ns + "Task",
                new XAttribute("version", "1.2"),
                new XElement(ns + "RegistrationInfo",
                    new XElement(ns + "Description", description)),
                includeLogonTrigger
                    ? new XElement(ns + "Triggers",
                        new XElement(ns + "LogonTrigger",
                            new XElement(ns + "Enabled", "true"),
                            new XElement(ns + "UserId", userId.Trim())))
                    : null,
                new XElement(ns + "Principals",
                    new XElement(ns + "Principal",
                        new XAttribute("id", "Author"),
                        new XElement(ns + "UserId", userId.Trim()),
                        new XElement(ns + "LogonType", "InteractiveToken"),
                        new XElement(ns + "RunLevel", "HighestAvailable"))),
                new XElement(ns + "Settings",
                    new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                    new XElement(ns + "StopIfGoingOnBatteries", "false"),
                    new XElement(ns + "AllowHardTerminate", "true"),
                    new XElement(ns + "StartWhenAvailable", "true"),
                    new XElement(ns + "RunOnlyIfNetworkAvailable", "false"),
                    new XElement(ns + "IdleSettings",
                        new XElement(ns + "StopOnIdleEnd", "false"),
                        new XElement(ns + "RestartOnIdle", "false")),
                    new XElement(ns + "AllowStartOnDemand", "true"),
                    new XElement(ns + "Enabled", "true"),
                    new XElement(ns + "Hidden", "false"),
                    new XElement(ns + "RunOnlyIfIdle", "false"),
                    new XElement(ns + "WakeToRun", "false"),
                    new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                    // 5 = normal process priority. Task Scheduler's default (7) would run WakeGuard at
                    // below-normal CPU priority with low I/O and memory priority.
                    new XElement(ns + "Priority", "5")),
                new XElement(ns + "Actions",
                    new XAttribute("Context", "Author"),
                    exec)));

        using var writer = new StringWriter();
        doc.Save(writer);
        return writer.ToString();
    }

    public static ScheduledTaskStatus ParseTaskXml(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return new ScheduledTaskStatus(false, null, null, false, false);
        }

        try
        {
            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root is null)
            {
                return new ScheduledTaskStatus(false, null, null, false, false);
            }

            XNamespace ns = root.Name.Namespace;
            var exec = root.Element(ns + "Actions")?.Element(ns + "Exec");
            var command = exec?.Element(ns + "Command")?.Value.Trim();
            var args = exec?.Element(ns + "Arguments")?.Value.Trim();
            var runLevel = root.Element(ns + "Principals")?.Element(ns + "Principal")?.Element(ns + "RunLevel")?.Value.Trim();
            var timeLimit = root.Element(ns + "Settings")?.Element(ns + "ExecutionTimeLimit")?.Value.Trim();

            return new ScheduledTaskStatus(
                Exists: true,
                RegisteredCommand: command,
                RegisteredArguments: args,
                RunsWithHighestPrivileges: string.Equals(runLevel, "HighestAvailable", StringComparison.OrdinalIgnoreCase),
                HasNoTimeLimit: string.Equals(timeLimit, "PT0S", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return new ScheduledTaskStatus(false, null, null, false, false);
        }
    }
}
