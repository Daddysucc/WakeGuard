using WakeGuard.Core.Commands;

namespace WakeGuard.Core.Models;

public sealed record PowerPlanSnapshot(
    Guid PlanGuid,
    string Name,
    bool IsActive,
    uint? DisplayTimeoutAcSec,
    uint? SleepTimeoutAcSec,
    uint? HibernateTimeoutAcSec,
    uint? AwayModeAc,
    uint? AwayModeDc,
    uint? RtcWakeAc);

public sealed record WakeDeviceInfo(
    string DeviceName,
    bool IsWakeArmed,
    bool IsManaged,
    string? StoredOriginalValue,
    string SettingKey,
    string? FriendlyHardwareName = null,
    string? Transport = null,
    string? PnpInstanceId = null,
    string? Manufacturer = null);

public sealed record NicWakePropertyInfo(
    string AdapterName,
    string InterfaceDescription,
    string MediaType,
    string AdapterStatus,
    bool IsEthernet,
    string RegistryKeyword,
    string PropertyDisplayName,
    string CurrentValue,
    string? DisplayValue,
    bool IsLocked,
    string? LockReason,
    string SettingKey,
    string? StoredOriginalValue,
    bool IsManaged);

public sealed record WolHealthStatus(
    bool? FastStartupEnabled,
    bool? HibernateEnabled,
    bool HasWarning,
    string Headline,
    string PlainEnglishExplanation,
    string TechnicalDetails);

public sealed record PowerSettingsSnapshot(
    DateTimeOffset CapturedUtc,
    IReadOnlyList<PowerPlanSnapshot> Plans,
    IReadOnlyList<WakeDeviceInfo> WakeDevices,
    IReadOnlyList<NicWakePropertyInfo> NicProperties,
    WolHealthStatus WolHealth,
    IReadOnlyList<string> Warnings);

public sealed record PowerSettingDriftItem(
    string SettingKey,
    Guid PlanGuid,
    string PlanName,
    string PolicyName,
    bool IsAc,
    Guid SettingGuid,
    string DesiredValue,
    string ObservedValue,
    string OriginalValue,
    ProcessCommand FixCommand);
