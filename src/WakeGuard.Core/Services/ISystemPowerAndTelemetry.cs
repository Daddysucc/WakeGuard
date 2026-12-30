using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

public sealed record PowerCommandResult(
    bool Succeeded,
    string CommandText,
    int? ExitCode = null,
    string? ErrorMessage = null,
    PowerRequestTypeFlags? PreviousOverrideFlags = null,
    string? AppliedTarget = null,
    bool BlockedByProtectionGuard = false);

public interface IGameDetectionProvider
{
    GameDetectionSnapshot Sample(
        GameFilterLists filters,
        TimeSpan recentInputIdle,
        int altTabGraceSeconds,
        DateTimeOffset nowUtc);
}

public interface IRemoteSessionProvider
{
    RemoteSessionSnapshot Sample();
}

public interface IWebcamUsageProvider
{
    IReadOnlyList<string> GetActiveWebcamApps();
}

public interface IMediaTransportProvider
{
    MediaTransportSnapshot Sample(DateTimeOffset nowUtc);
}

public interface ISystemHoldProvider
{
    SafeIoHoldSnapshot Sample(DateTimeOffset nowUtc);
}

public interface IHumanPresenceProvider
{
    HumanPresenceSnapshot Sample(DateTimeOffset nowUtc);
}

public interface IHardwareProfileProvider
{
    HardwareProfileSnapshot Probe();
}

public interface ISystemTelemetryProvider
{
    SystemTelemetrySnapshot Sample(
        int mouseJitterTolerancePx,
        bool pollXInput,
        bool includeProcesses,
        bool pollAudioPlayback,
        bool pollFullscreen,
        bool pollSystemResources,
        IReadOnlyList<ExternalRequestInfo> activeExternalRequests,
        ActivePowerPlanInfo? activePlan,
        bool pollGameDetection = false,
        GameFilterLists? gameFilters = null,
        int gameAltTabGraceSeconds = 75,
        bool pollRemoteSession = false);

    IReadOnlyList<string> GetNetworkAdapterNames();

    IReadOnlyList<string> GetRunningProcessNames();

    void NotifySystemResumed() { }
}

public interface ISystemPowerController : IDisposable
{
    string CurrentExecutionStateSummary { get; }
    bool IsShutdownBlockActive { get; }
    string? ShutdownBlockReason { get; }

    PowerCommandResult ApplyKeepAwakeHold(
        bool blockSleep,
        bool blockDisplay,
        bool blockInteractiveShutdown,
        string reason);

    PowerCommandResult ClearKeepAwakeHold();

    PowerCommandResult TurnOffDisplays();

    PowerCommandResult ExecutePowerAction(PowerCompletionAction action);

    Task<PowerCommandResult> SetActivePowerPlanAsync(Guid schemeGuid, CancellationToken ct = default);

    bool IsHibernateAvailable() => true;

    bool IsModernStandbyS0ix() => false;

    SystemPowerCapabilities GetPowerCapabilities() => new(
        StandbyMode: IsModernStandbyS0ix() ? StandbyMode.ModernStandbyS0ix : StandbyMode.ClassicS3,
        IsModernStandbyS0ix: IsModernStandbyS0ix(),
        SupportsS3: !IsModernStandbyS0ix(),
        IsHibernateAvailable: IsHibernateAvailable(),
        HasLid: false,
        HasBattery: false);
}

public interface ISystemMitigationController
{
    /// <summary>
    /// Adds <paramref name="flags"/> to the caller's override, keeping any request types it already overrides.
    /// The result's <see cref="PowerCommandResult.PreviousOverrideFlags"/> holds the types it had before.
    /// </summary>
    Task<PowerCommandResult> ApplyTemporaryRequestOverrideAsync(
        CallerType callerType,
        string rawCallerName,
        PowerRequestTypeFlags flags,
        CancellationToken ct = default);

    /// <summary>
    /// Restores the caller's override to <paramref name="previousFlags"/>: removes it when None, otherwise sets it
    /// back to exactly those request types.
    /// </summary>
    Task<PowerCommandResult> RemoveTemporaryRequestOverrideAsync(
        CallerType callerType,
        string rawCallerName,
        PowerRequestTypeFlags previousFlags,
        CancellationToken ct = default);

    /// <summary>The result's <see cref="PowerCommandResult.AppliedTarget"/> is the exact device name disarmed.</summary>
    Task<PowerCommandResult> ApplyTemporaryDisableDeviceWakeAsync(
        string deviceName,
        CancellationToken ct = default);

    Task<PowerCommandResult> RestoreDeviceWakeAsync(
        string deviceName,
        CancellationToken ct = default);

    /// <summary>
    /// Turns off "Wake the computer to run this task" for the scheduled task at <paramref name="taskPath"/> (its full
    /// folder and name). Fails, leaving it alone, when the task is protected or isn't set to wake the PC.
    /// </summary>
    Task<PowerCommandResult> ApplyTemporaryDisableTaskWakeAsync(
        string taskPath,
        CancellationToken ct = default) =>
        Task.FromResult(new PowerCommandResult(false, string.Empty, null, "Disabling task wake timers is not supported here."));

    /// <summary>Turns "Wake the computer to run this task" back on. A task that no longer exists counts as restored.</summary>
    Task<PowerCommandResult> RestoreTaskWakeAsync(
        string taskPath,
        CancellationToken ct = default) =>
        Task.FromResult(new PowerCommandResult(false, string.Empty, null, "Restoring task wake timers is not supported here."));
}
