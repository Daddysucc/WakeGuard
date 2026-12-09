using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Storage;

namespace WakeGuard.Core.Services;

public sealed record SettingApplyResult(
    bool Succeeded,
    ManagedSetting Setting,
    string? ErrorMessage = null);

/// <summary>
/// Applies and reverts managed power plan settings, wake-armed devices, and NIC properties
/// while enforcing <see cref="WolLockGuard"/> and logging every action to <c>change_log</c>.
/// </summary>
public sealed class PowerSettingService
{
    private readonly WakeGuardStore _store;
    private readonly IProcessRunner _runner;

    public PowerSettingService(WakeGuardStore store, IProcessRunner runner)
    {
        _store = store;
        _runner = runner;
    }

    public async Task<SettingApplyResult> ApplySettingAsync(
        string settingKey,
        string targetValue,
        ChangeInitiator initiator,
        DateTimeOffset nowUtc,
        Func<ManagedSetting, CancellationToken, Task<string?>>? readBackVerifier = null,
        CancellationToken cancellationToken = default,
        bool skipActivate = false)
    {
        var setting = _store.GetManagedSettingByKey(settingKey)
                      ?? throw new KeyNotFoundException($"Managed setting '{settingKey}' was not found.");

        return await ApplySettingCoreAsync(setting, targetValue, initiator, nowUtc, readBackVerifier, cancellationToken, skipActivate)
            .ConfigureAwait(false);
    }

    public async Task<SettingApplyResult> UpsertAndApplySettingAsync(
        ManagedSetting setting,
        string targetValue,
        ChangeInitiator initiator,
        DateTimeOffset nowUtc,
        Func<ManagedSetting, CancellationToken, Task<string?>>? readBackVerifier = null,
        CancellationToken cancellationToken = default,
        bool skipActivate = false)
    {
        ArgumentNullException.ThrowIfNull(setting);

        // Check lock BEFORE creating/modifying DB rows or running commands.
        try
        {
            WolLockGuard.EnsureNotLocked(setting);
        }
        catch (WolLockedException ex)
        {
            _store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = nowUtc,
                ActionType = ChangeActionType.BlockedByLock,
                SettingKey = setting.SettingKey,
                TargetDescription = setting.DisplayName,
                PreviousValue = setting.LastObservedValue ?? setting.OriginalValue,
                NewValue = targetValue,
                Succeeded = false,
                ErrorMessage = ex.Message,
                Initiator = initiator
            });
            throw;
        }

        var existing = _store.GetManagedSettingByKey(setting.SettingKey);
        var toUse = existing ?? _store.UpsertManagedSetting(setting);
        return await ApplySettingCoreAsync(toUse, targetValue, initiator, nowUtc, readBackVerifier, cancellationToken, skipActivate)
            .ConfigureAwait(false);
    }

    private async Task<SettingApplyResult> ApplySettingCoreAsync(
        ManagedSetting setting,
        string targetValue,
        ChangeInitiator initiator,
        DateTimeOffset nowUtc,
        Func<ManagedSetting, CancellationToken, Task<string?>>? readBackVerifier,
        CancellationToken cancellationToken,
        bool skipActivate)
    {

        try
        {
            WolLockGuard.EnsureNotLocked(setting);
        }
        catch (WolLockedException ex)
        {
            _store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = nowUtc,
                ActionType = ChangeActionType.BlockedByLock,
                SettingKey = setting.SettingKey,
                TargetDescription = setting.DisplayName,
                PreviousValue = setting.LastObservedValue ?? setting.OriginalValue,
                NewValue = targetValue,
                Succeeded = false,
                ErrorMessage = ex.Message,
                Initiator = initiator
            });
            throw;
        }

        var command = BuildCommandForSetting(setting, targetValue);
        var cmdLog = CommandBuilder.FormatForLog(command);
        var prevValue = setting.LastObservedValue ?? setting.OriginalValue;

        var runResult = await _runner.RunAsync(command, cancellationToken).ConfigureAwait(false);
        if (!runResult.IsSuccess)
        {
            var err = string.IsNullOrWhiteSpace(runResult.StandardError)
                ? $"Command exited with code {runResult.ExitCode}."
                : runResult.StandardError.Trim();

            _store.AppendChangeLog(new ChangeLogEntry
            {
                TimestampUtc = nowUtc,
                ActionType = MapActionType(setting.Category, isRevert: false),
                SettingKey = setting.SettingKey,
                TargetDescription = setting.DisplayName,
                PreviousValue = prevValue,
                NewValue = targetValue,
                CommandExecuted = cmdLog,
                ExitCode = runResult.ExitCode,
                Succeeded = false,
                ErrorMessage = err,
                Initiator = initiator
            });
            return new SettingApplyResult(false, setting, err);
        }

        if (setting.Category == ManagedSettingCategory.PowerPlanSetting && !skipActivate)
        {
            var activateRes = await _runner.RunAsync(CommandBuilder.BuildActivateCurrentScheme(), cancellationToken)
                .ConfigureAwait(false);
            if (!activateRes.IsSuccess)
            {
                var err = string.IsNullOrWhiteSpace(activateRes.StandardError)
                    ? $"powercfg /setactive SCHEME_CURRENT exited with code {activateRes.ExitCode}."
                    : activateRes.StandardError.Trim();
                _store.AppendChangeLog(new ChangeLogEntry
                {
                    TimestampUtc = nowUtc,
                    ActionType = MapActionType(setting.Category, isRevert: false),
                    SettingKey = setting.SettingKey,
                    TargetDescription = setting.DisplayName,
                    PreviousValue = prevValue,
                    NewValue = targetValue,
                    CommandExecuted = $"{cmdLog}; {CommandBuilder.FormatForLog(CommandBuilder.BuildActivateCurrentScheme())}",
                    ExitCode = activateRes.ExitCode,
                    Succeeded = false,
                    ErrorMessage = err,
                    Initiator = initiator
                });
                return new SettingApplyResult(false, setting, err);
            }
        }

        string? verifiedValue = targetValue;
        if (readBackVerifier is not null)
        {
            verifiedValue = await readBackVerifier(setting, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(verifiedValue?.Trim(), targetValue.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                var verifyErr = $"Read-back verification failed for '{setting.SettingKey}': expected '{targetValue}', observed '{verifiedValue ?? "<null>"}'.";
                _store.AppendChangeLog(new ChangeLogEntry
                {
                    TimestampUtc = nowUtc,
                    ActionType = MapActionType(setting.Category, isRevert: false),
                    SettingKey = setting.SettingKey,
                    TargetDescription = setting.DisplayName,
                    PreviousValue = prevValue,
                    NewValue = targetValue,
                    CommandExecuted = cmdLog,
                    ExitCode = runResult.ExitCode,
                    Succeeded = false,
                    ErrorMessage = verifyErr,
                    Initiator = initiator
                });
                return new SettingApplyResult(false, setting, verifyErr);
            }
        }

        setting.LastObservedValue = verifiedValue;
        setting.LastCheckedUtc = nowUtc;
        setting.UpdatedUtc = nowUtc;
        var saved = _store.UpsertManagedSetting(setting);

        _store.AppendChangeLog(new ChangeLogEntry
        {
            TimestampUtc = nowUtc,
            ActionType = initiator == ChangeInitiator.RevertAll
                ? MapActionType(setting.Category, isRevert: true)
                : MapActionType(setting.Category, isRevert: false),
            SettingKey = saved.SettingKey,
            TargetDescription = saved.DisplayName,
            PreviousValue = prevValue,
            NewValue = targetValue,
            CommandExecuted = cmdLog,
            ExitCode = runResult.ExitCode,
            Succeeded = true,
            Initiator = initiator
        });

        return new SettingApplyResult(true, saved);
    }

    public static ProcessCommand BuildCommandForSetting(ManagedSetting setting, string targetValue)
    {
        WolLockGuard.EnsureNotLocked(setting);

        return setting.Category switch
        {
            ManagedSettingCategory.PowerPlanSetting => BuildPowerPlanCommand(setting.ScopeId, targetValue),
            ManagedSettingCategory.DeviceWake => BuildDeviceWakeCommand(setting.ScopeId, targetValue),
            ManagedSettingCategory.NicAdvancedProperty => BuildNicCommand(setting.ScopeId, targetValue),
            _ => throw new NotSupportedException($"Managed setting category '{setting.Category}' is not supported by command execution.")
        };
    }

    private static ProcessCommand BuildPowerPlanCommand(string scopeId, string targetValue)
    {
        var parts = scopeId.Split('|');
        Guid planGuid;
        bool isAc;
        Guid subgroupGuid;
        Guid settingGuid;

        if (parts.Length == 3)
        {
            planGuid = Guid.Parse(parts[0]);
            isAc = string.Equals(parts[1], "AC", StringComparison.OrdinalIgnoreCase);
            settingGuid = Guid.Parse(parts[2]);
            subgroupGuid = settingGuid == PowerBroadcastConstants.GuidVideoIdle
                ? PowerBroadcastConstants.GuidVideoSubgroup
                : PowerBroadcastConstants.GuidSleepSubgroup;
        }
        else if (parts.Length == 4)
        {
            planGuid = Guid.Parse(parts[0]);
            isAc = string.Equals(parts[1], "AC", StringComparison.OrdinalIgnoreCase);
            subgroupGuid = Guid.Parse(parts[2]);
            settingGuid = Guid.Parse(parts[3]);
        }
        else
        {
            throw new FormatException($"Invalid PowerPlanSetting ScopeId '{scopeId}'.");
        }

        var numericValue = uint.Parse(targetValue.Trim());
        return CommandBuilder.BuildSetPowerSettingValue(planGuid, subgroupGuid, settingGuid, numericValue, isAc);
    }

    private static ProcessCommand BuildDeviceWakeCommand(string deviceName, string targetValue)
    {
        var enable = targetValue.Trim().ToLowerInvariant() switch
        {
            "armed" or "enable" or "enabled" or "1" or "true" => true,
            "disabled" or "disable" or "0" or "false" => false,
            _ => throw new FormatException($"Unrecognized DeviceWake target value '{targetValue}'.")
        };
        return CommandBuilder.BuildSetDeviceWake(deviceName, enable);
    }

    private static ProcessCommand BuildNicCommand(string scopeId, string targetValue)
    {
        var parts = scopeId.Split('|', 2);
        if (parts.Length != 2)
        {
            throw new FormatException($"Invalid NicAdvancedProperty ScopeId '{scopeId}'.");
        }

        return CommandBuilder.BuildSetNicAdvancedProperty(parts[0], parts[1], targetValue);
    }

    private static ChangeActionType MapActionType(ManagedSettingCategory category, bool isRevert) =>
        category switch
        {
            ManagedSettingCategory.PowerPlanSetting => isRevert ? ChangeActionType.PowerSettingReverted : ChangeActionType.PowerSettingChanged,
            ManagedSettingCategory.DeviceWake => ChangeActionType.DeviceWakeChanged,
            ManagedSettingCategory.NicAdvancedProperty => ChangeActionType.NicPropertyChanged,
            ManagedSettingCategory.ScheduledTask => isRevert ? ChangeActionType.ScheduledTaskRemoved : ChangeActionType.ScheduledTaskCreated,
            _ => ChangeActionType.PowerSettingChanged
        };
}
