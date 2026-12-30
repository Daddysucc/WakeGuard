using WakeGuard.Core.Commands;
using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Parsing;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Executes strictly reversible, opt-in system mitigations (temporary request overrides
/// and non-Ethernet, non-HID wake-arm disables) behind <see cref="ISystemMitigationController"/>.
/// Always enforces <see cref="WolLockGuard"/> and <see cref="WakeDeviceProtectionGuard"/> so Ethernet
/// Wake-on-LAN, HID input devices, shared USB host controllers/hubs, and the last remaining user wake
/// device are never auto-disarmed.
/// </summary>
public sealed class WindowsSystemMitigationController : ISystemMitigationController
{
    private readonly IProcessRunner _runner;
    private readonly INativeHardwareInspector? _hardwareInspector;
    private readonly IOverrideRegistryReader? _overrideRegistryReader;

    public WindowsSystemMitigationController(
        IProcessRunner runner,
        INativeHardwareInspector? hardwareInspector = null,
        IOverrideRegistryReader? overrideRegistryReader = null)
    {
        _runner = runner;
        _hardwareInspector = hardwareInspector;
        _overrideRegistryReader = overrideRegistryReader;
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

        // powercfg /requestsoverride replaces a caller's whole override, so merge with what's there already
        // (e.g. the user's own DISPLAY override) and remember it, so reverting can put it back.
        var previous = await QueryExistingOverrideFlagsAsync(callerType, rawCallerName.Trim(), ct).ConfigureAwait(false);
        if (previous is null)
        {
            return new PowerCommandResult(false, "powercfg /requestsoverride", null,
                "Could not read the current overrides, so the temporary override was not applied (it could overwrite one of yours).");
        }

        var merged = previous.Value | filtered;
        if (merged == previous.Value)
        {
            // Already overridden for these types: nothing to change, and nothing to undo later
            return new PowerCommandResult(true, "(already overridden)", 0, null, previous.Value);
        }

        var cmd = CommandBuilder.BuildSetOverride(callerType, rawCallerName.Trim(), merged);
        var cmdText = CommandBuilder.FormatForLog(cmd);
        ProcessResult res;
        try
        {
            res = await _runner.RunAsync(cmd, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PowerCommandResult(false, cmdText, null, ex.Message, previous.Value);
        }
        return new PowerCommandResult(
            res.IsSuccess,
            cmdText,
            res.ExitCode,
            res.IsSuccess ? null : res.StandardError.Trim(),
            previous.Value);
    }

    public async Task<PowerCommandResult> RemoveTemporaryRequestOverrideAsync(
        CallerType callerType,
        string rawCallerName,
        PowerRequestTypeFlags previousFlags,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawCallerName))
        {
            return new PowerCommandResult(false, string.Empty, null, "Caller name was empty.");
        }

        var restore = PowerRequestTypeHelper.FilterOverridable(previousFlags);
        var cmd = restore == PowerRequestTypeFlags.None
            ? CommandBuilder.BuildRemoveOverride(callerType, rawCallerName.Trim())
            : CommandBuilder.BuildSetOverride(callerType, rawCallerName.Trim(), restore);
        var cmdText = CommandBuilder.FormatForLog(cmd);
        ProcessResult res;
        try
        {
            res = await _runner.RunAsync(cmd, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PowerCommandResult(false, cmdText, null, ex.Message);
        }
        return new PowerCommandResult(
            res.IsSuccess,
            cmdText,
            res.ExitCode,
            res.IsSuccess ? null : res.StandardError.Trim());
    }

    /// <summary>The caller's current override types (None when it has none), or null if they couldn't be read.</summary>
    private async Task<PowerRequestTypeFlags?> QueryExistingOverrideFlagsAsync(
        CallerType callerType,
        string rawCallerName,
        CancellationToken ct)
    {
        if (_overrideRegistryReader is not null)
        {
            try
            {
                return _overrideRegistryReader.ReadOverrides()
                    .Where(o => o.CallerType == callerType
                                && string.Equals(o.RawCallerName.Trim(), rawCallerName, StringComparison.OrdinalIgnoreCase))
                    .Aggregate(PowerRequestTypeFlags.None, (acc, o) => acc | o.RequestTypes);
            }
            catch
            {
                // Fall back to powercfg parsing below
            }
        }

        try
        {
            var res = await _runner.RunAsync(CommandBuilder.BuildQueryOverrides(), ct).ConfigureAwait(false);
            if (!res.IsSuccess)
            {
                return null;
            }

            var parser = new PowerOverridesParser();
            var parsed = parser.Parse(res.StandardOutput);
            // Fail closed on unmapped localized section headers so we never overwrite a user's existing override mask.
            if (parser.HasUnrecognizedHeader(res.StandardOutput))
            {
                return null;
            }

            return parsed
                .Where(o => o.CallerType == callerType
                            && string.Equals(o.RawCallerName.Trim(), rawCallerName, StringComparison.OrdinalIgnoreCase))
                .Aggregate(PowerRequestTypeFlags.None, (acc, o) => acc | o.RequestTypes);
        }
        catch
        {
            return null;
        }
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

        // Layer-2 protection before querying: HID input devices and shared USB controllers/hubs are never auto-disarmed.
        if (WakeDeviceProtectionGuard.IsProtectedWakeDevice(trimmed))
        {
            return new PowerCommandResult(
                false,
                string.Empty,
                null,
                WakeDeviceProtectionGuard.ProtectedInputSkipNote,
                BlockedByProtectionGuard: true);
        }

        // Cross-reference against live `powercfg /devicequery wake_armed` so non-device strings never run an invalid powercfg command
        var armedDevices = await QueryWakeArmedDevicesAsync(ct).ConfigureAwait(false);
        var resolvedTarget = ResolveWakeArmedDeviceName(trimmed, armedDevices);
        if (resolvedTarget is null)
        {
            return new PowerCommandResult(false, "powercfg /devicequery wake_armed", null, $"Device '{trimmed}' is not in currently wake-armed hardware list.");
        }

        if (WolLockGuard.IsEthernetAdapter(resolvedTarget))
        {
            return new PowerCommandResult(false, string.Empty, null, WolLockGuard.DefaultLockReason);
        }

        Dictionary<string, WakeDeviceHardwareMetadata>? metadataMap = null;
        if (_hardwareInspector is not null && armedDevices.Count > 0)
        {
            try
            {
                metadataMap = _hardwareInspector.TryQueryWakeDeviceHardwareNames(armedDevices);
            }
            catch
            {
                metadataMap = null;
            }
        }

        WakeDeviceHardwareMetadata? meta = null;
        metadataMap?.TryGetValue(resolvedTarget, out meta);

        if (WakeDeviceProtectionGuard.IsProtectedWakeDevice(resolvedTarget, meta?.FriendlyHardwareName, meta?.PnpInstanceId, meta?.DeviceClass, meta?.ClassGuid))
        {
            return new PowerCommandResult(
                false,
                string.Empty,
                null,
                WakeDeviceProtectionGuard.ProtectedInputSkipNote,
                BlockedByProtectionGuard: true);
        }

        if (WakeDeviceProtectionGuard.WouldViolateLastWakeDeviceFloor(resolvedTarget, armedDevices, metadataMap))
        {
            return new PowerCommandResult(
                false,
                string.Empty,
                null,
                WakeDeviceProtectionGuard.LastWakeDeviceFloorSkipNote,
                BlockedByProtectionGuard: true);
        }

        var cmd = CommandBuilder.BuildSetDeviceWake(resolvedTarget, enable: false);
        var cmdText = CommandBuilder.FormatForLog(cmd);
        ProcessResult res;
        try
        {
            res = await _runner.RunAsync(cmd, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PowerCommandResult(false, cmdText, null, ex.Message, AppliedTarget: resolvedTarget);
        }
        return new PowerCommandResult(
            res.IsSuccess,
            cmdText,
            res.ExitCode,
            res.IsSuccess ? null : res.StandardError.Trim(),
            AppliedTarget: resolvedTarget);
    }

    public Task<PowerCommandResult> ApplyTemporaryDisableTaskWakeAsync(string taskPath, CancellationToken ct = default) =>
        SetTaskWakeToRunAsync(taskPath, wake: false, ct);

    public Task<PowerCommandResult> RestoreTaskWakeAsync(string taskPath, CancellationToken ct = default) =>
        SetTaskWakeToRunAsync(taskPath, wake: true, ct);

    /// <summary>
    /// Flips a scheduled task's "Wake the computer to run this task". Windows protects some of its own tasks (e.g.
    /// UpdateOrchestrator); those fail with access denied and are left alone.
    /// </summary>
    private async Task<PowerCommandResult> SetTaskWakeToRunAsync(string taskPath, bool wake, CancellationToken ct)
    {
        if (WakeTimerSource.SplitTaskPath(taskPath) is not { } parts)
        {
            return new PowerCommandResult(false, string.Empty, null, "The scheduled task behind this wake timer is unknown.");
        }

        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        var desired = wake ? "$true" : "$false";
        var script = string.Join("\n",
            "$ErrorActionPreference = 'Stop'",
            "$ProgressPreference = 'SilentlyContinue'",
            $"$t = Get-ScheduledTask -TaskPath {Quote(parts.Folder)} -TaskName {Quote(parts.Name)} -ErrorAction SilentlyContinue",
            "if ($null -eq $t) { 'MISSING'; exit 0 }",
            $"if ([bool]$t.Settings.WakeToRun -eq {desired}) {{ 'UNCHANGED'; exit 0 }}",
            $"$t.Settings.WakeToRun = {desired}",
            "Set-ScheduledTask -InputObject $t | Out-Null",
            "'CHANGED'");
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        var cmd = new ProcessCommand("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded]);
        var cmdText = $"Set-ScheduledTask '{taskPath}' WakeToRun={(wake ? "True" : "False")}";

        ProcessResult res;
        try
        {
            res = await _runner.RunAsync(cmd, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new PowerCommandResult(false, cmdText, null, ex.Message);
        }

        var output = res.StandardOutput.Trim();
        if (!res.IsSuccess)
        {
            var err = string.IsNullOrWhiteSpace(res.StandardError) ? $"PowerShell exited with code {res.ExitCode}." : res.StandardError.Trim();
            if (err.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) || err.Contains("0x80070005", StringComparison.OrdinalIgnoreCase))
            {
                err = $"Windows protects the scheduled task '{taskPath}', so it can't be stopped from waking the PC.";
            }
            return new PowerCommandResult(false, cmdText, res.ExitCode, err);
        }

        if (output.EndsWith("MISSING", StringComparison.Ordinal))
        {
            // Gone: nothing to disarm, and nothing left to restore
            return wake
                ? new PowerCommandResult(true, cmdText, 0, null, AppliedTarget: taskPath)
                : new PowerCommandResult(false, cmdText, 0, $"Scheduled task '{taskPath}' no longer exists.");
        }

        if (!wake && output.EndsWith("UNCHANGED", StringComparison.Ordinal))
        {
            // Not set to wake the PC, so it isn't what woke it (or Windows re-set it); don't claim a fix
            return new PowerCommandResult(false, cmdText, 0, $"Scheduled task '{taskPath}' isn't set to wake the PC.");
        }

        return new PowerCommandResult(true, cmdText, 0, null, AppliedTarget: taskPath);
    }

    public static bool IsKeyboard(string deviceName) =>
        deviceName.Contains("keyboard", StringComparison.OrdinalIgnoreCase);

    private async Task<List<string>> QueryWakeArmedDevicesAsync(CancellationToken ct)
    {
        try
        {
            var res = await _runner.RunAsync(CommandBuilder.BuildQueryWakeArmedDevices(), ct).ConfigureAwait(false);
            if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.StandardOutput))
            {
                return [];
            }

            return WindowsPowerSettingsInspector.ParseWakeArmedDevices(res.StandardOutput).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static string? ResolveWakeArmedDeviceName(string candidateName, IReadOnlyList<string> armedDevices)
    {
        if (armedDevices.Count == 0)
        {
            return null;
        }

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
        ProcessResult res;
        try
        {
            res = await _runner.RunAsync(cmd, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PowerCommandResult(false, cmdText, null, ex.Message);
        }
        return new PowerCommandResult(
            res.IsSuccess,
            cmdText,
            res.ExitCode,
            res.IsSuccess ? null : res.StandardError.Trim());
    }
}
