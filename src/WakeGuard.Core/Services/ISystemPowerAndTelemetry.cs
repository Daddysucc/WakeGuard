using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

public sealed record PowerCommandResult(
    bool Succeeded,
    string CommandText,
    int? ExitCode = null,
    string? ErrorMessage = null);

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
}

public interface ISystemMitigationController
{
    Task<PowerCommandResult> ApplyTemporaryRequestOverrideAsync(
        CallerType callerType,
        string rawCallerName,
        PowerRequestTypeFlags flags,
        CancellationToken ct = default);

    Task<PowerCommandResult> RemoveTemporaryRequestOverrideAsync(
        CallerType callerType,
        string rawCallerName,
        CancellationToken ct = default);

    Task<PowerCommandResult> ApplyTemporaryDisableDeviceWakeAsync(
        string deviceName,
        CancellationToken ct = default);

    Task<PowerCommandResult> RestoreDeviceWakeAsync(
        string deviceName,
        CancellationToken ct = default);
}
