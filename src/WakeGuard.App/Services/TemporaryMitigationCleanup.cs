using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Services;

/// <summary>
/// Puts back every temporary system change Heuristic made (request overrides, disarmed wake devices) without starting
/// the app. The uninstaller runs it, so removing WakeGuard never leaves a caller overridden or a device unable to
/// wake the PC, even if the app was killed rather than closed (closing normally already reverts them).
/// </summary>
internal static class TemporaryMitigationCleanup
{
    public const string RevertArg = "--revert-temporary-mitigations";

    public static bool IsRequested(string[] args) =>
        args.Any(a => string.Equals(a, RevertArg, StringComparison.OrdinalIgnoreCase));

    public static int Run()
    {
        try
        {
            var db = new WakeGuardDatabase();
            db.Initialize();
            var configStore = new SleepControlConfigStore(new WakeGuardStore(db));
            var controller = new WindowsSystemMitigationController(new ProcessRunner());
            return Run(configStore, controller, DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("TemporaryMitigationCleanup.Run", ex);
            return 1;
        }
    }

    internal static int Run(
        SleepControlConfigStore configStore,
        ISystemMitigationController controller,
        DateTimeOffset nowUtc)
    {
        var state = configStore.LoadHeuristicMitigations();

        var failures = 0;
        for (var i = state.ActiveMitigations.Count - 1; i >= 0; i--)
        {
            var m = state.ActiveMitigations[i];
            PowerCommandResult? res;
            try
            {
                res = m.Kind switch
                {
                    MitigationKind.TemporaryRequestOverride => controller
                        .RemoveTemporaryRequestOverrideAsync(m.CallerType, m.RawTargetName, m.PreviousOverrideFlags ?? PowerRequestTypeFlags.None)
                        .GetAwaiter().GetResult(),
                    MitigationKind.TemporaryWakeArmDisable => controller
                        .RestoreDeviceWakeAsync(string.IsNullOrWhiteSpace(m.AppliedTargetName) ? m.RawTargetName : m.AppliedTargetName)
                        .GetAwaiter().GetResult(),
                    MitigationKind.TemporaryWakeTimerDisable when WakeTimerSource.TryGetTaskPath(m.RawTargetName) is { } task => controller
                        .RestoreTaskWakeAsync(task)
                        .GetAwaiter().GetResult(),
                    _ => null
                };
            }
            catch (Exception ex)
            {
                failures++;
                CrashLogger.LogException($"TemporaryMitigationCleanup.Run({m.Kind}:{m.RawTargetName})", ex);
                continue;
            }

            if (res is { Succeeded: false })
            {
                failures++;
                continue;
            }

            state.ActiveMitigations.RemoveAt(i);
        }

        configStore.SaveHeuristicMitigations(state, nowUtc);
        return failures == 0 ? 0 : 1;
    }
}
