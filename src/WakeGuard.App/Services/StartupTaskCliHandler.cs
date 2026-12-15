using System.Security.Principal;
using WakeGuard.Core.Commands;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Services;

/// <summary>
/// Executes silent, headless Task Scheduler registration/removal CLI flags
/// (<c>--install-startup-task</c>, <c>--install-startup-task --if-exists</c>, and
/// <c>--uninstall-startup-task</c>) using the exact same <see cref="TaskSchedulerService"/>
/// backing the Settings toggle.
/// </summary>
internal static class StartupTaskCliHandler
{
    public static StartupTaskCliAction Parse(string[]? args) => StartupTaskCli.ParseArgs(args);

    public static int Run(StartupTaskCliAction action, string executableFilePath) =>
        Run(action, executableFilePath, storeFactory: null, processRunner: null, userIdResolver: null);

    internal static int Run(
        StartupTaskCliAction action,
        string executableFilePath,
        Func<WakeGuardStore?>? storeFactory,
        IProcessRunner? processRunner,
        Func<string>? userIdResolver)
    {
        if (action == StartupTaskCliAction.None)
        {
            return 0;
        }

        try
        {
            var store = TryOpenStore(action, storeFactory);
            var scheduler = new TaskSchedulerService(store, processRunner ?? new ProcessRunner());
            var userId = userIdResolver is not null ? userIdResolver() : ResolveCurrentUserId();

            var result = StartupTaskCli.ExecuteAsync(
                    action,
                    scheduler,
                    executableFilePath,
                    userId,
                    DateTimeOffset.UtcNow)
                .GetAwaiter()
                .GetResult();

            if (!result.Succeeded)
            {
                CrashLogger.LogMessage(
                    "StartupTaskCliHandler.Run",
                    result.ErrorMessage ?? $"Startup task action {action} failed.");
                return 1;
            }

            return 0;
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("StartupTaskCliHandler.Run", ex);
            return 1;
        }
    }

    private static WakeGuardStore? TryOpenStore(StartupTaskCliAction action, Func<WakeGuardStore?>? storeFactory)
    {
        try
        {
            if (storeFactory is not null)
            {
                return storeFactory();
            }

            var db = new WakeGuardDatabase();
            db.Initialize();
            return new WakeGuardStore(db);
        }
        catch (Exception ex) when (action == StartupTaskCliAction.Uninstall)
        {
            // Never block scheduled-task removal on a missing, locked, or corrupted DB during uninstall.
            CrashLogger.LogException("StartupTaskCliHandler.TryOpenStore(Uninstall)", ex);
            return null;
        }
    }

    private static string ResolveCurrentUserId()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!string.IsNullOrWhiteSpace(identity.Name))
            {
                return identity.Name;
            }

            if (!string.IsNullOrWhiteSpace(identity.User?.Value))
            {
                return identity.User.Value;
            }
        }
        catch
        {
            // Fall through to environment identity
        }

        return string.IsNullOrWhiteSpace(Environment.UserDomainName)
            ? Environment.UserName
            : $@"{Environment.UserDomainName}\{Environment.UserName}";
    }
}
