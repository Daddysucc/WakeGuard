using WakeGuard.Core.Commands;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Executes strictly reversible, opt-in system mitigations (temporary request overrides
/// and non-Ethernet wake-arm disables) behind <see cref="ISystemMitigationController"/>.
/// Always enforces <see cref="WolLockGuard"/> so Ethernet Wake-on-LAN devices are never touched.
/// </summary>
public sealed class WindowsSystemMitigationController : ISystemMitigationController
{
    private readonly IProcessRunner _runner;

    public WindowsSystemMitigationController(IProcessRunner runner)
    {
        _runner = runner;
    }

    public async Task<PowerCommandResult> ApplyTemporaryRequestOverrideAsync(
        CallerType callerType,
        string rawCallerName,
        PowerRequestTypeFlags flags,
        CancellationToken ct = default)
    {
        var filtered = PowerRequestTypeHelper.FilterOverridable(flags);
        if (filtered == PowerRequestTypeFlags.None || string.IsNullOrWhiteSpace(rawCallerName))
        {
            return new PowerCommandResult(false, string.Empty, null, "No overridable request types or caller name.");
        }

        var cmd = CommandBuilder.BuildSetOverride(callerType, rawCallerName.Trim(), filtered);
        var cmdText = CommandBuilder.FormatForLog(cmd);
        var res = await _runner.RunAsync(cmd, ct).ConfigureAwait(false);
        return new PowerCommandResult(
            res.IsSuccess,
            cmdText,
            res.ExitCode,
            res.IsSuccess ? null : res.StandardError.Trim());
    }

    public async Task<PowerCommandResult> RemoveTemporaryRequestOverrideAsync(
        CallerType callerType,
        string rawCallerName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawCallerName))
        {
            return new PowerCommandResult(false, string.Empty, null, "Caller name was empty.");
        }

        var cmd = CommandBuilder.BuildRemoveOverride(callerType, rawCallerName.Trim());
        var cmdText = CommandBuilder.FormatForLog(cmd);
        var res = await _runner.RunAsync(cmd, ct).ConfigureAwait(false);
        return new PowerCommandResult(
            res.IsSuccess,
            cmdText,
            res.ExitCode,
            res.IsSuccess ? null : res.StandardError.Trim());
    }

    public async Task<PowerCommandResult> ApplyTemporaryDisableDeviceWakeAsync(
        string deviceName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return new PowerCommandResult(false, string.Empty, null, "Device name was empty.");
        }

        var trimmed = deviceName.Trim();
        if (WolLockGuard.IsEthernetAdapter(trimmed))
        {
            return new PowerCommandResult(false, string.Empty, null, WolLockGuard.DefaultLockReason);
        }

        if (trimmed.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Unknown wake source", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("None recorded", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("Power Button", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("Wake Timer", StringComparison.OrdinalIgnoreCase))
        {
            return new PowerCommandResult(false, string.Empty, null, $"'{trimmed}' is not a wake-armed hardware device; using soft alert only.");
        }

        // Cross-reference against live `powercfg /devicequery wake_armed` so non-device strings never run an invalid powercfg command
        var resolvedTarget = await ResolveWakeArmedDeviceNameAsync(trimmed, ct).ConfigureAwait(false);
        if (resolvedTarget is null)
        {
            return new PowerCommandResult(false, "powercfg /devicequery wake_armed", null, $"Device '{trimmed}' is not in currently wake-armed hardware list.");
        }

        if (WolLockGuard.IsEthernetAdapter(resolvedTarget))
        {
            return new PowerCommandResult(false, string.Empty, null, WolLockGuard.DefaultLockReason);
        }

        var cmd = CommandBuilder.BuildSetDeviceWake(resolvedTarget, enable: false);
        var cmdText = CommandBuilder.FormatForLog(cmd);
        var res = await _runner.RunAsync(cmd, ct).ConfigureAwait(false);
        return new PowerCommandResult(
            res.IsSuccess,
            cmdText,
            res.ExitCode,
            res.IsSuccess ? null : res.StandardError.Trim());
    }

    private async Task<string?> ResolveWakeArmedDeviceNameAsync(string candidateName, CancellationToken ct)
    {
        try
        {
            var res = await _runner.RunAsync(CommandBuilder.BuildQueryWakeArmedDevices(), ct).ConfigureAwait(false);
            if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.StandardOutput))
            {
                return null;
            }

            var armedDevices = res.StandardOutput
                .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(l => !l.Equals("NONE", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var exact = armedDevices.FirstOrDefault(d => string.Equals(d, candidateName, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }

            var partial = armedDevices
                .Where(d => d.Contains(candidateName, StringComparison.OrdinalIgnoreCase)
                            || candidateName.Contains(d, StringComparison.OrdinalIgnoreCase))
                .ToList();
            return partial.Count == 1 ? partial[0] : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<PowerCommandResult> RestoreDeviceWakeAsync(
        string deviceName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return new PowerCommandResult(false, string.Empty, null, "Device name was empty.");
        }

        if (WolLockGuard.IsEthernetAdapter(deviceName))
        {
            return new PowerCommandResult(true, string.Empty);
        }

        var cmd = CommandBuilder.BuildSetDeviceWake(deviceName.Trim(), enable: true);
        var cmdText = CommandBuilder.FormatForLog(cmd);
        var res = await _runner.RunAsync(cmd, ct).ConfigureAwait(false);
        return new PowerCommandResult(
            res.IsSuccess,
            cmdText,
            res.ExitCode,
            res.IsSuccess ? null : res.StandardError.Trim());
    }
}
