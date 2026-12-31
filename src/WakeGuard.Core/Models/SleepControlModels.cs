namespace WakeGuard.Core.Models;

public enum SleepControlMode
{
    MonitorOnly = 0,
    KeepAwake = 1,
    AutoSleep = 2,
    Heuristic = 3
}

public enum KeepAwakeRuleMatchMode
{
    Any = 0,
    All = 1
}

public enum KeepAwakeTimerKind
{
    Duration = 0,
    TargetDateTime = 1
}

public enum PowerCompletionAction
{
    MonitorOnly = 0,
    SwitchToAutoSleep = 1,
    TurnOffDisplays = 2,
    Sleep = 3,
    Hibernate = 4,
    LockPc = 5,
    ShutDown = 6,
    Restart = 7,
    LogOff = 8,
    SwitchToHeuristic = 9
}

public enum StartupKeepAwakeMode
{
    AlwaysMonitorOnly = 0,
    AutoStartKeepAwake = 1,
    RestoreHeuristic = 2
}

public enum StartupBehavior
{
    ResumeLastMode = 0,
    StartHeuristic = 1,
    StartKeepAwakePreset = 2,
    StartMonitorOnly = 3
}

/// <summary>
/// PC-wide presence, power action, game, and remote-streaming policy shared by Heuristic Auto-Sleep
/// and Auto-Sleep Guard. Legacy fields on <see cref="HeuristicConfig"/> and <see cref="AutoSleepConfig"/>
/// stay mirrored so evaluators and existing tests continue to work seamlessly.
/// </summary>
public sealed class PresenceAndMediaPolicy
{
    public PowerCompletionAction SleepAction { get; set; } = PowerCompletionAction.Sleep;
    public int PreSleepWarningSeconds { get; set; } = 30;
    public int MouseJitterTolerancePx { get; set; } = 12;

    // Games
    public bool EnableGameDetection { get; set; } = true;
    public int UnattendedGameFallbackMinutes { get; set; } = 60;
    public int GameAltTabGraceSeconds { get; set; } = 75;

    // Incoming Host (another device streaming from this PC: RDP, Sunshine, Parsec)
    public bool RespectActiveRdpSession { get; set; } = true;
    public int RdpIdleFallbackMinutes { get; set; } = 0;
    public int StreamIdleFallbackMinutes { get; set; } = 120;
    public int StreamEndedGraceMinutes { get; set; } = 5;

    // Outgoing Client (this PC viewing another PC: Moonlight, Remote Desktop)
    public int StreamClientIdleMinutes { get; set; } = 60;
}

public enum HeuristicSensitivity
{
    Conservative = 0,
    Balanced = 1,
    Responsive = 2
}

public enum HeuristicPhase
{
    Disarmed = 0,
    ActiveUse = 1,
    BackgroundWork = 2,
    QuietObservation = 3,
    DisplayDimmed = 4,
    PreSleepCountdown = 5
}

public enum SignalReliabilityStatus
{
    WarmingUp = 0,
    Active = 1,
    DownWeighted = 2,
    Pruned = 3,
    Unavailable = 4
}

public enum GameDetectionLayer
{
    None = 0,
    ExclusiveFullscreen = 1,
    BorderlessWindowed = 2,
    LibraryPathOrLauncher = 3,
    UserAllowlist = 4,
    KnownGame = 5,
    GameFolder = 6,
    Launcher = 7,
    /// <summary>Not on any list: learned from how you use it (fullscreen, GPU-heavy, played on several days).</summary>
    Learned = 8
}

public sealed record GameDetectionSnapshot(
    bool IsGameDetected,
    bool IsInAltTabGrace,
    GameDetectionLayer MatchedLayer,
    string? ProcessName,
    string? WindowTitle,
    string? MatchedRuleReason,
    bool IsExclusiveOrBorderless,
    int ProcessId = 0);

public sealed record RemoteSessionSnapshot(
    bool IsRdpSessionActive,
    string? SessionProtocol,
    string? ClientName,
    int ActiveRdpSessionCount = 0,
    string? StreamingHost = null,
    bool HasOtherActiveUserSession = false,
    string? OtherActiveUserSessionName = null)
{
    /// <summary>An RDP session or a live remote streaming / remote control session (Sunshine, Parsec, ...).</summary>
    public bool IsRemoteActive => IsRdpSessionActive || !string.IsNullOrWhiteSpace(StreamingHost);

    /// <summary>Readable name of the remote session, e.g. "Remote Desktop (RDP) session (LAPTOP)" or "remote streaming session (Sunshine)".</summary>
    public static string Describe(RemoteSessionSnapshot? s) =>
        s is { IsRdpSessionActive: false, StreamingHost: { Length: > 0 } host }
            ? $"remote streaming session ({host})"
            : $"Remote Desktop (RDP) session{(string.IsNullOrWhiteSpace(s?.ClientName) ? string.Empty : $" ({s!.ClientName})")}";

    /// <summary>
    /// The idle limit (minutes of no input, 0 = none) that applies to this session: Remote Desktop's, or a stream's
    /// when only a streaming host is live (a game stream to a TV or handheld that never lets this PC go otherwise).
    /// </summary>
    public static int IdleLimitMinutes(RemoteSessionSnapshot? s, int rdpMinutes, int streamMinutes) =>
        Math.Clamp(s is { IsRdpSessionActive: false, StreamingHost: { Length: > 0 } } ? streamMinutes : rdpMinutes, 0, 480);
}

public sealed class GameFilterLists
{
    public List<string> Allowlist { get; set; } = [];
    public List<string> IgnoreList { get; set; } = [];
}

public enum MitigationKind
{
    SoftStuckRequest = 0,
    TemporaryRequestOverride = 1,
    SoftGhostWakeAlert = 2,
    TemporaryWakeArmDisable = 3,
    // A scheduled task's "Wake the computer to run this task" turned off for the TTL
    TemporaryWakeTimerDisable = 4
}

public static class MitigationKindExtensions
{
    /// <summary>True for mitigations that change Windows (and so are reverted on expiry, exit and uninstall).</summary>
    public static bool IsSystemChange(this MitigationKind kind) =>
        kind is MitigationKind.TemporaryRequestOverride
            or MitigationKind.TemporaryWakeArmDisable
            or MitigationKind.TemporaryWakeTimerDisable;

    public static bool IsGhostWakeKind(this MitigationKind kind) =>
        kind is MitigationKind.SoftGhostWakeAlert
            or MitigationKind.TemporaryWakeArmDisable
            or MitigationKind.TemporaryWakeTimerDisable;
}

public enum MitigationState
{
    Active = 0,
    Probing = 1,
    Cleared = 2,
    RevertedByUser = 3
}

public enum HeuristicMitigationEventKind
{
    GhostWakeDetected = 0,
    MitigationApplied = 1,
    TemporarySystemMitigationRequested = 2,
    ProbeStarted = 3,
    ProbeRecovered = 4,
    ProbeReMitigated = 5,
    MitigationExpired = 6,
    MitigationBlockedByWolLock = 7
}

public sealed record ExternalRequestInfo(
    string CallerName,
    PowerRequestTypeFlags RequestFlags,
    bool IsExplicitlyAllowed,
    CallerType CallerType = CallerType.Process,
    string? CanonicalKey = null,
    string? RawCallerName = null,
    string? Reason = null,
    bool IsSilentAudioDriverRequest = false,
    bool IsExplicitlyIgnored = false);

public sealed class GhostWakeIncident
{
    public DateTimeOffset WakeTimeUtc { get; set; }
    public string CanonicalWakeSource { get; set; } = string.Empty;
    public string RawWakeSource { get; set; } = string.Empty;
    public string EvidenceSummary { get; set; } = string.Empty;
}

public sealed class TemporaryMitigationRecord
{
    public string MitigationId { get; set; } = string.Empty;
    public MitigationKind Kind { get; set; }
    public MitigationState State { get; set; }
    public string TargetName { get; set; } = string.Empty;
    public string CanonicalKey { get; set; } = string.Empty;
    public string RawTargetName { get; set; } = string.Empty;
    public CallerType CallerType { get; set; } = CallerType.Process;
    public PowerRequestTypeFlags MitigatedRequestFlags { get; set; } = PowerRequestTypeFlags.None;
    public WakeGuard.Core.Services.WakelockRequestScope? RequestScope { get; set; }
    public string? PreviousSystemState { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset ExpiresUtc { get; set; }
    public DateTimeOffset? ProbeStartedUtc { get; set; }
    public DateTimeOffset? ProbeEndsUtc { get; set; }
    public int RepeatCount { get; set; } = 1;
    public string EvidenceSummary { get; set; } = string.Empty;

    /// <summary>
    /// The request types the caller's override already had before this mitigation was applied (None when it had no
    /// override), so reverting restores them instead of deleting the user's own override. Null for records saved
    /// before this was tracked: those revert by removing the override, as before.
    /// </summary>
    public PowerRequestTypeFlags? PreviousOverrideFlags { get; set; }

    /// <summary>
    /// The exact <c>powercfg /devicequery wake_armed</c> name that was disarmed, which can differ from the wake
    /// source name (<see cref="RawTargetName"/>); restoring must use this name.
    /// </summary>
    public string? AppliedTargetName { get; set; }

    /// <summary>Failed automatic reverts so far; the record is kept (and retried) until a revert succeeds.</summary>
    public int RevertFailureCount { get; set; }

    /// <summary>True when TTL expired while the user remained continuously absent overnight and the probe was deferred.</summary>
    public bool ProbeDeferredOvernight { get; set; }

    /// <summary>True once the user has returned interactively after this mitigation was created.</summary>
    public bool HadUserReturnSinceCreation { get; set; }
}

public sealed class HeuristicMitigationStoreState
{
    public List<GhostWakeIncident> GhostWakeIncidents { get; set; } = [];
    public List<TemporaryMitigationRecord> ActiveMitigations { get; set; } = [];
    public HashSet<string> AlwaysAllowedKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DateTimeOffset> AlwaysAllowedAddedUtc { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What Heuristic has learned about each wakelock over time (keyed by canonical caller key): how often it was
    /// judged stuck and how often you undid that judgement. Used to judge repeat offenders faster and to give
    /// wakelocks you vouched for more patience.
    /// </summary>
    public Dictionary<string, WakelockVerdictHistory> WakelockHistory { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class WakelockVerdictHistory
{
    public int StuckVerdicts { get; set; }
    public DateTimeOffset? LastStuckUtc { get; set; }
    public int UserReverts { get; set; }
    public DateTimeOffset? LastUserRevertUtc { get; set; }
}

public sealed record HeuristicMitigationEvent(
    HeuristicMitigationEventKind EventKind,
    TemporaryMitigationRecord? Mitigation,
    GhostWakeIncident? GhostWake,
    string Summary,
    string Evidence);

public enum IdleInputFilter
{
    Off = 0,
    KeyboardOrMouse = 1,
    KeyboardOnly = 2,
    MouseOnly = 3
}

public sealed class KeepAwakeConfig
{
    public bool BlockSleep { get; set; } = true;
    public bool BlockDisplay { get; set; } = true;
    public bool BlockInteractiveShutdown { get; set; } = false;

    public KeepAwakeRuleMatchMode MatchMode { get; set; } = KeepAwakeRuleMatchMode.Any;

    public bool TimerEnabled { get; set; } = false;
    public KeepAwakeTimerKind TimerKind { get; set; } = KeepAwakeTimerKind.Duration;
    public int TimerDurationMinutes { get; set; } = 60;
    public DateTimeOffset? TargetDateTimeLocal { get; set; }

    public bool CpuRuleEnabled { get; set; } = false;
    public int CpuThresholdPercent { get; set; } = 10;
    public int CpuSustainMinutes { get; set; } = 5;

    public bool NetworkRuleEnabled { get; set; } = false;
    public int NetworkThresholdKBps { get; set; } = 100;
    public int NetworkSustainMinutes { get; set; } = 5;
    /// <summary>Empty string monitors all active non-loopback network adapters combined.</summary>
    public string NetworkAdapterName { get; set; } = string.Empty;

    public bool ProcessRuleEnabled { get; set; } = false;
    public string TargetProcessName { get; set; } = string.Empty;

    public bool BatteryRuleEnabled { get; set; } = false;
    public int BatteryThresholdPercent { get; set; } = 20;

    public PowerCompletionAction CompletionAction { get; set; } = PowerCompletionAction.MonitorOnly;

    public StartupKeepAwakeMode StartupMode { get; set; } = StartupKeepAwakeMode.AlwaysMonitorOnly;
    /// <summary>0 means indefinite.</summary>
    public int StartupDurationMinutes { get; set; } = 60;

    public bool AutoStartOnWake { get; set; } = false;
    /// <summary>0 means indefinite.</summary>
    public int WakeDurationMinutes { get; set; } = 60;
}

public sealed class AutoSleepConfig
{
    public IdleInputFilter DisplayIdleFilter { get; set; } = IdleInputFilter.Off;
    public int DisplayIdleMinutes { get; set; } = 5;

    public IdleInputFilter SleepIdleFilter { get; set; } = IdleInputFilter.KeyboardOrMouse;
    public int SleepIdleMinutes { get; set; } = 15;
    public PowerCompletionAction SleepAction { get; set; } = PowerCompletionAction.Sleep;

    public int PreSleepWarningSeconds { get; set; } = 30;
    public int MouseJitterTolerancePx { get; set; } = 12;
    public bool RespectXInputControllers { get; set; } = true;
    public bool PauseDuringAudioPlayback { get; set; } = true;
    public int AudioGraceHoldSeconds { get; set; } = 15;
    public bool PauseDuringFullscreenApp { get; set; } = true;
    public bool RespectActivePowerRequests { get; set; } = true;

    public bool AutoPowerPlanSwitchEnabled { get; set; } = false;
    public string ActivePowerPlanGuid { get; set; } = string.Empty;
    public string IdlePowerPlanGuid { get; set; } = string.Empty;
    public int PowerPlanIdleMinutes { get; set; } = 5;
    public bool RestorePreviousPlanOnDisarm { get; set; } = true;

    public bool EnableGameDetection { get; set; } = true;
    public bool EnableUnattendedGameFallback { get; set; } = true;
    public int UnattendedGameFallbackMinutes { get; set; } = 60;
    public int GameAltTabGraceSeconds { get; set; } = 75;
    public bool RespectActiveRdpSession { get; set; } = true;
    public int RdpIdleFallbackMinutes { get; set; } = 0;
    // As HeuristicConfig.StreamEndedGraceMinutes: after a stream ends, untouched, a game or fullscreen app left on screen
    // stops pausing sleep. 0 = off.
    public int StreamEndedGraceMinutes { get; set; } = 5;
    // As HeuristicConfig.StreamClientIdleMinutes. 0 = off.
    public int StreamClientIdleMinutes { get; set; } = 60;
    // As HeuristicConfig.StreamIdleFallbackMinutes. 0 = hold while connected.
    public int StreamIdleFallbackMinutes { get; set; } = 120;
}

public sealed class HeuristicConfig
{
    public HeuristicSensitivity Sensitivity { get; set; } = HeuristicSensitivity.Conservative;
    public PowerCompletionAction SleepAction { get; set; } = PowerCompletionAction.Sleep;
    public int PreSleepWarningSeconds { get; set; } = 30;
    public bool AllowDisplayOffDuringBackgroundWork { get; set; } = true;
    public bool TurnOffDisplaysBeforeSleep { get; set; } = true;
    public int MouseJitterTolerancePx { get; set; } = 12;
    // Judged alongside the quiet window, so an idle wakelock costs this long at most (half for repeat offenders)
    public int StuckRequestThresholdMinutes { get; set; } = 30;
    public int StuckDisplayRequestThresholdMinutes { get; set; } = 45;
    public bool DownWeightStuckNonAllowedRequests { get; set; } = true;
    public int GhostWakeObservationMinutes { get; set; } = 4;
    public int RepeatGhostWakeThreshold { get; set; } = 3;
    public int RepeatGhostWakeWindowDays { get; set; } = 7;
    public int RepeatGhostWakeWindowHours { get; set; } = 24;
    // Reversible (TTL + re-observation probes), reverted on exit and uninstall; keyboards, mice, shared USB
    // controllers, and Ethernet WoL are never auto-disarmed. Without it a stuck caller is only ignored by
    // WakeGuard, and a non-input ghost-waking device keeps waking the PC.
    public bool EnableTemporarySystemMitigations { get; set; } = true;
    public int MitigationTtlHours { get; set; } = 24;
    public int MitigationProbeWindowMinutes { get; set; } = 15;
    public bool EnableGpuSignal { get; set; } = true;
    public bool EnableDiskIoSignal { get; set; } = true;

    public bool EnableGameDetection { get; set; } = true;
    public int UnattendedGameFallbackMinutes { get; set; } = 60;
    public int GameAltTabGraceSeconds { get; set; } = 75;
    public bool RespectActiveRdpSession { get; set; } = true;
    public int RdpIdleFallbackMinutes { get; set; } = 0;
    // Minutes after a stream of this PC ends, with nobody touching the PC since, before a game or fullscreen app left
    // on screen stops keeping it awake (as if behind the lock screen). 0 = off: they wait for their usual idle limits.
    public int StreamEndedGraceMinutes { get; set; } = 5;
    // Minutes with no input on this PC before a streaming client showing another PC here (Moonlight, Remote Desktop,
    // ...) stops keeping it awake: its download, video, sound, window and wakelocks. 0 = off: it holds while it streams.
    public int StreamClientIdleMinutes { get; set; } = 60;
    // Minutes with no input through a live stream of this PC (Sunshine, Parsec, ...) before the stream stops holding it
    // awake: a stream left open on a TV, phone or handheld that can't let this PC go itself. Remote Desktop keeps
    // RdpIdleFallbackMinutes. Sound playing here (a movie over the stream) still holds through the media rules. 0 = hold
    // while connected.
    public int StreamIdleFallbackMinutes { get; set; } = 120;

    // Use the active plan's own sleep / display-off timeouts (battery values on battery) as the base quiet and display
    // targets; learning, locks, wakelock judgement and low battery still adjust them. A "Never" timer falls back.
    public bool FollowWindowsTimers { get; set; } = false;
    public int CustomQuietMinutesAc { get; set; } = 0;
    public int CustomQuietMinutesBattery { get; set; } = 0;
    public int PostGhostWakeFastSleepMinutes { get; set; } = 2;
    public int LowBatteryForceSleepPercent { get; set; } = 12;
    public bool EnableAdaptiveRoutineLearning { get; set; } = true;

    /// <summary>
    /// Stop letting audio / video hold the PC awake once it has played this long with nobody touching the PC
    /// (the learned length of your "media left playing" breaks once that is well known). On by default, starting at
    /// 4 hours so that films being watched aren't cut off before anything is learned.
    /// </summary>
    public bool EndMediaLeftPlaying { get; set; } = true;

    /// <summary>
    /// On battery: when the action is Sleep and your breaks say you'll probably be gone 3h+, hibernate instead, so the
    /// battery isn't drained. Learns to be more careful if you come back soon after.
    /// </summary>
    public bool AdaptiveHibernate { get; set; } = true;

    /// <summary>
    /// Opt-in (off by default): extend Adaptive Hibernate to AC power / desktops when a long absence (3h+) is predicted
    /// and Windows Hibernate is available. Saves ~0W overnight without waking from sleep, at the cost of slower resume
    /// and potential Wake-on-LAN caveats.
    /// </summary>
    public bool AdaptiveHibernateOnAc { get; set; } = false;

    /// <summary>
    /// On battery-powered laptops: if the lid is closed and battery charge drops rapidly or thermal telemetry rises
    /// while idle ("hot-bag"), bypass heuristic holds and hibernate immediately.
    /// </summary>
    public bool EnableLidClosedHotBagGuard { get; set; } = true;

    /// <summary>
    /// Keep a local log of what Heuristic saw and decided (14 days, never sent anywhere), so its judgement can be
    /// replayed and measured. Off by default: it's for tuning, and writes to disk all day.
    /// </summary>
    public bool KeepDecisionLog { get; set; }
    public int MediaLeftPlayingMinutes { get; set; } = 240;
}

public enum StandbyMode
{
    Unknown = 0,
    ClassicS3 = 1,
    ModernStandbyS0ix = 2
}

public enum MachineArchetype
{
    Auto = 0,
    DesktopGamingWorkstation = 1,
    ModernStandbyLaptop = 2,
    HtpcHomeServer = 3
}

public sealed record SystemPowerCapabilities(
    StandbyMode StandbyMode,
    bool IsModernStandbyS0ix,
    bool SupportsS3,
    bool IsHibernateAvailable,
    bool HasLid,
    bool HasBattery,
    bool AoAcConnectivitySupported = false);

public enum AcpiPlatformRole
{
    Unspecified = 0,
    Desktop = 1,
    Mobile = 2,
    Workstation = 3,
    EnterpriseServer = 4,
    SohoServer = 5,
    AppliancePc = 6,
    PerformanceServer = 7,
    Slate = 8
}

public sealed record GpuAdapterFacts(
    uint VendorId,
    uint Flags,
    ulong DedicatedVideoMemoryBytes,
    bool? WddmSoftwareDevice = null,
    bool? WddmIndirectDisplayDevice = null,
    bool? WddmHybridDiscrete = null,
    bool? WddmHybridIntegrated = null,
    bool? D3d12Uma = null,
    string? Description = null);

public sealed record HardwareProfileSnapshot(
    string CpuName,
    string PrimaryGpuName,
    bool HasDiscreteGpu,
    bool HasBattery,
    bool IsModernStandbyS0ix,
    bool SupportsS3,
    bool IsHibernateAvailable,
    bool HasLid,
    int ActiveDisplayCount,
    bool HasExternalMonitor,
    bool HasInternalPanel,
    bool HasInboundServerActivityOrShares,
    bool HasTvOrAvrDisplay = false,
    AcpiPlatformRole PlatformRole = AcpiPlatformRole.Unspecified,
    IReadOnlyList<int>? ChassisTypes = null,
    int? PcSystemType = null,
    int? OsProductType = null,
    bool? HasActiveDisplayOverride = null)
{
    public bool HasActiveDisplay => HasActiveDisplayOverride ?? (ActiveDisplayCount > 0 || HasExternalMonitor || HasInternalPanel);
}

public sealed class SleepControlSettings
{
    // A fresh install starts managing sleep (Conservative, with a countdown you can cancel) and learning right away
    public SleepControlMode Mode { get; set; } = SleepControlMode.Heuristic;
    public StartupBehavior StartupBehavior { get; set; } = StartupBehavior.ResumeLastMode;
    public PresenceAndMediaPolicy PresenceAndMedia { get; set; } = new();
    public KeepAwakeConfig KeepAwake { get; set; } = new();
    public AutoSleepConfig AutoSleep { get; set; } = new();
    public HeuristicConfig Heuristic { get; set; } = new();
    public GameFilterLists GameFilters { get; set; } = new();
    public int PowerActionCountdownSeconds { get; set; } = 15;
    public MachineArchetype DetectedArchetype { get; set; } = MachineArchetype.Auto;
    public MachineArchetype ArchetypeOverride { get; set; } = MachineArchetype.Auto;

    public void ClampPresenceAndMedia()
    {
        PresenceAndMedia ??= new PresenceAndMediaPolicy();
        var p = PresenceAndMedia;
        p.PreSleepWarningSeconds = Math.Clamp(p.PreSleepWarningSeconds, 0, 120);
        p.MouseJitterTolerancePx = Math.Clamp(p.MouseJitterTolerancePx, 0, 50);
        p.UnattendedGameFallbackMinutes = Math.Clamp(p.UnattendedGameFallbackMinutes, 0, 480);
        p.GameAltTabGraceSeconds = Math.Clamp(p.GameAltTabGraceSeconds, 0, 300);
        p.RdpIdleFallbackMinutes = Math.Clamp(p.RdpIdleFallbackMinutes, 0, 480);
        p.StreamIdleFallbackMinutes = Math.Clamp(p.StreamIdleFallbackMinutes, 0, 480);
        p.StreamEndedGraceMinutes = Math.Clamp(p.StreamEndedGraceMinutes, 0, 60);
        p.StreamClientIdleMinutes = Math.Clamp(p.StreamClientIdleMinutes, 0, 480);
    }

    public void SyncSharedPolicyToModes()
    {
        PresenceAndMedia ??= new PresenceAndMediaPolicy();
        Heuristic ??= new HeuristicConfig();
        AutoSleep ??= new AutoSleepConfig();

        var p = PresenceAndMedia;
        Heuristic.SleepAction = p.SleepAction;
        Heuristic.PreSleepWarningSeconds = p.PreSleepWarningSeconds;
        Heuristic.MouseJitterTolerancePx = p.MouseJitterTolerancePx;
        Heuristic.EnableGameDetection = p.EnableGameDetection;
        Heuristic.UnattendedGameFallbackMinutes = p.UnattendedGameFallbackMinutes;
        Heuristic.GameAltTabGraceSeconds = p.GameAltTabGraceSeconds;
        Heuristic.RespectActiveRdpSession = p.RespectActiveRdpSession;
        Heuristic.RdpIdleFallbackMinutes = p.RdpIdleFallbackMinutes;
        Heuristic.StreamIdleFallbackMinutes = p.StreamIdleFallbackMinutes;
        Heuristic.StreamEndedGraceMinutes = p.StreamEndedGraceMinutes;
        Heuristic.StreamClientIdleMinutes = p.StreamClientIdleMinutes;

        AutoSleep.SleepAction = p.SleepAction;
        AutoSleep.PreSleepWarningSeconds = p.PreSleepWarningSeconds;
        AutoSleep.MouseJitterTolerancePx = p.MouseJitterTolerancePx;
        AutoSleep.EnableGameDetection = p.EnableGameDetection;
        AutoSleep.UnattendedGameFallbackMinutes = p.UnattendedGameFallbackMinutes;
        AutoSleep.GameAltTabGraceSeconds = p.GameAltTabGraceSeconds;
        AutoSleep.RespectActiveRdpSession = p.RespectActiveRdpSession;
        AutoSleep.RdpIdleFallbackMinutes = p.RdpIdleFallbackMinutes;
        AutoSleep.StreamIdleFallbackMinutes = p.StreamIdleFallbackMinutes;
        AutoSleep.StreamEndedGraceMinutes = p.StreamEndedGraceMinutes;
        AutoSleep.StreamClientIdleMinutes = p.StreamClientIdleMinutes;
    }

    public void PullSharedPolicyFromHeuristic()
    {
        PresenceAndMedia ??= new PresenceAndMediaPolicy();
        Heuristic ??= new HeuristicConfig();

        var p = PresenceAndMedia;
        p.SleepAction = Heuristic.SleepAction;
        p.PreSleepWarningSeconds = Heuristic.PreSleepWarningSeconds;
        p.MouseJitterTolerancePx = Heuristic.MouseJitterTolerancePx;
        p.EnableGameDetection = Heuristic.EnableGameDetection;
        p.UnattendedGameFallbackMinutes = Heuristic.UnattendedGameFallbackMinutes;
        p.GameAltTabGraceSeconds = Heuristic.GameAltTabGraceSeconds;
        p.RespectActiveRdpSession = Heuristic.RespectActiveRdpSession;
        p.RdpIdleFallbackMinutes = Heuristic.RdpIdleFallbackMinutes;
        p.StreamIdleFallbackMinutes = Heuristic.StreamIdleFallbackMinutes;
        p.StreamEndedGraceMinutes = Heuristic.StreamEndedGraceMinutes;
        p.StreamClientIdleMinutes = Heuristic.StreamClientIdleMinutes;

        ClampPresenceAndMedia();
        SyncSharedPolicyToModes();
    }

    public void PullSharedPolicyFromAutoSleep()
    {
        PresenceAndMedia ??= new PresenceAndMediaPolicy();
        AutoSleep ??= new AutoSleepConfig();

        var p = PresenceAndMedia;
        p.SleepAction = AutoSleep.SleepAction;
        p.PreSleepWarningSeconds = AutoSleep.PreSleepWarningSeconds;
        p.MouseJitterTolerancePx = AutoSleep.MouseJitterTolerancePx;
        p.EnableGameDetection = AutoSleep.EnableGameDetection;
        p.UnattendedGameFallbackMinutes = AutoSleep.UnattendedGameFallbackMinutes;
        p.GameAltTabGraceSeconds = AutoSleep.GameAltTabGraceSeconds;
        p.RespectActiveRdpSession = AutoSleep.RespectActiveRdpSession;
        p.RdpIdleFallbackMinutes = AutoSleep.RdpIdleFallbackMinutes;
        p.StreamIdleFallbackMinutes = AutoSleep.StreamIdleFallbackMinutes;
        p.StreamEndedGraceMinutes = AutoSleep.StreamEndedGraceMinutes;
        p.StreamClientIdleMinutes = AutoSleep.StreamClientIdleMinutes;

        ClampPresenceAndMedia();
        SyncSharedPolicyToModes();
    }
}

public sealed record SystemTelemetrySnapshot(
    DateTimeOffset SampledUtc,
    double CpuUsagePercent,
    double TotalNetworkKBps,
    IReadOnlyDictionary<string, double> AdapterNetworkKBps,
    bool HasBattery,
    bool IsOnBattery,
    int? BatteryPercent,
    IReadOnlySet<string> RunningProcessNames,
    TimeSpan RawLastInputIdle,
    TimeSpan KeyboardIdle,
    TimeSpan MouseIdle,
    TimeSpan ControllerIdle,
    bool HasConnectedController,
    int CursorX,
    int CursorY,
    double LastCursorDeltaPx,
    bool LastMouseMoveIgnoredAsJitter,
    IReadOnlyList<string> ActiveAudioPlaybackApps,
    double MaxAudioPeakLevel,
    bool IsFullscreenAppActive,
    string? FullscreenAppName,
    string UserNotificationStateText,
    bool HasActiveExternalBlockingRequests,
    IReadOnlyList<string> ActiveExternalRequestCallers,
    Guid? ActivePowerPlanGuid,
    string ActivePowerPlanName,
    double GpuUsagePercent = 0,
    bool IsGpuTelemetryAvailable = false,
    double DiskIoMBps = 0,
    bool IsDiskTelemetryAvailable = false,
    IReadOnlyList<ExternalRequestInfo>? ExternalRequests = null,
    GameDetectionSnapshot? GameDetection = null,
    RemoteSessionSnapshot? RemoteSession = null,
    IReadOnlyList<string>? ActiveMicCaptureApps = null,
    int? ActivePowerPlanSleepTimeoutSeconds = null,
    int? ActivePowerPlanDisplayTimeoutSeconds = null,
    string? TopCpuProcessName = null,
    IReadOnlyList<string>? ActiveWebcamApps = null,
    bool IsSessionLocked = false,
    double GpuVideoDecodePercent = 0,
    string? ForegroundAppName = null,
    DisplayState DisplayPowerState = DisplayState.On,
    IReadOnlyDictionary<string, RequestOwnerActivity>? RequestOwnerActivity = null,
    string? TopNetworkProcessName = null,
    double TopNetworkKBps = 0,
    string? TopDiskProcessName = null,
    double TopDiskKBps = 0,
    double NetworkUploadKBps = 0,
    double NetworkDownloadKBps = 0,
    bool? HasExternalMonitor = null,
    double Gpu3DPercent = 0,
    double GpuComputePercent = 0,
    double GpuVideoEncodePercent = 0,
    string? TopGpuProcessName = null,
    MediaTransportSnapshot? MediaTransport = null,
    bool HasOtherActiveUserSession = false,
    string? OtherActiveUserSessionName = null,
    bool IsBluetoothAudioOutputActive = false,
    SafeIoHoldSnapshot? SafeIoHold = null,
    HumanPresenceSnapshot? HumanPresence = null,
    bool? IsLidClosed = null,
    bool IsBluetoothHeadsetConnected = false,
    double? ThermalCelsius = null,
    DateTimeOffset? ResourceSampledUtc = null);

/// <summary>Multi-label activity flags smoothed independently for Empirical Bayes break/patience modeling.</summary>
[Flags]
public enum ActivityFlags
{
    Normal = 0,
    Gaming = 1 << 0,
    WatchingVideo = 1 << 1,
    ListeningAudio = 1 << 2,
    Creating = 1 << 3,
    Call = 1 << 4,
    Remote = 1 << 5,
    Locked = 1 << 6
}

/// <summary>2-state departure transition tag for break-length prediction.</summary>
public enum DepartureTransitionKind
{
    MidTask = 0,
    CleanExit = 1
}

/// <summary>Windows Human Presence Sensor (HPD) state.</summary>
public enum HumanPresenceState
{
    Unavailable = 0,
    Unknown = 1,
    Present = 2,
    Engaged = 3,
    NotPresent = 4
}

/// <summary>Snapshot from <c>Windows.Devices.Sensors.HumanPresenceSensor</c> when hardware is present.</summary>
public sealed record HumanPresenceSnapshot(
    bool IsAvailable,
    HumanPresenceState State,
    DateTimeOffset? StateChangedUtc = null)
{
    public static HumanPresenceSnapshot Unavailable { get; } = new(false, HumanPresenceState.Unavailable);

    public bool IsPresentOrEngaged => IsAvailable && State is HumanPresenceState.Present or HumanPresenceState.Engaged;

    public bool IsNotPresent => IsAvailable && State == HumanPresenceState.NotPresent;
}

public enum MediaTransportPlaybackStatus
{
    Closed = 0,
    Opened = 1,
    Changing = 2,
    Stopped = 3,
    Playing = 4,
    Paused = 5
}

public enum MediaTransportType
{
    Unknown = 0,
    Music = 1,
    Video = 2,
    Image = 3
}

/// <summary>Snapshot of the active Windows GlobalSystemMediaTransportControls (GSMTC) session.</summary>
public sealed record MediaTransportSnapshot(
    bool HasSession,
    MediaTransportPlaybackStatus PlaybackStatus,
    MediaTransportType MediaType = MediaTransportType.Unknown,
    string? SourceAppId = null,
    string? Title = null,
    TimeSpan? TotalDuration = null,
    TimeSpan? Position = null,
    DateTimeOffset? TimelineLastUpdatedUtc = null)
{
    public static MediaTransportSnapshot Empty { get; } = new(false, MediaTransportPlaybackStatus.Closed);

    public bool IsPlaying => HasSession && PlaybackStatus == MediaTransportPlaybackStatus.Playing;

    public bool IsPaused => HasSession && PlaybackStatus == MediaTransportPlaybackStatus.Paused;

    /// <summary>
    /// Returns the remaining duration for a finite, playing, non-stale media timeline, or <see langword="null"/>
    /// when duration/position is omitted, non-finite (live stream), or stale.
    /// </summary>
    public TimeSpan? TryGetValidRemainingDuration(DateTimeOffset nowUtc, TimeSpan? maxStaleness = null)
    {
        if (!IsPlaying
            || TotalDuration is not { } total
            || Position is not { } pos
            || TimelineLastUpdatedUtc is not { } updated)
        {
            return null;
        }

        if (total < TimeSpan.FromSeconds(10) || total > TimeSpan.FromHours(12))
        {
            return null;
        }

        if (pos < TimeSpan.Zero || pos > total)
        {
            return null;
        }

        var stalenessLimit = maxStaleness ?? TimeSpan.FromMinutes(2);
        if (nowUtc < updated - TimeSpan.FromMinutes(1) || nowUtc - updated > stalenessLimit)
        {
            return null;
        }

        var elapsedSinceUpdate = nowUtc > updated ? nowUtc - updated : TimeSpan.Zero;
        var remaining = total - pos - elapsedSinceUpdate;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }
}

/// <summary>Deterministic OS I/O, session, print-spooler, file-copy, and installer/update holds.</summary>
public sealed record SafeIoHoldSnapshot(
    bool HasRemovableDriveWrite = false,
    string? RemovableDriveLabel = null,
    bool HasInboundSmbOrMediaServerSession = false,
    string? InboundSessionLabel = null,
    bool HasActivePrintSpoolerJobs = false,
    int PrintSpoolerJobCount = 0,
    bool HasActiveExplorerFileCopy = false,
    bool HasActiveInstallerOrUpdate = false,
    string? ActiveInstallerProcessName = null)
{
    public static SafeIoHoldSnapshot Empty { get; } = new();

    public bool HasUncappedSafeIoHold =>
        HasRemovableDriveWrite
        || HasInboundSmbOrMediaServerSession
        || HasActivePrintSpoolerJobs
        || HasActiveExplorerFileCopy;
}

/// <summary>
/// Recent activity of the process(es) behind one power request (keyed by the request's caller key), used to
/// tell a wakelock whose owner is working from one whose owner sits idle. CPU is a percentage of the whole
/// machine; I/O counts reads, writes and other transfers.
/// </summary>
public sealed record RequestOwnerActivity(double CpuPercent, double IoKBps, int ProcessCount);

public sealed record HeuristicSignalScore(
    string SignalKey,
    string DisplayName,
    string CurrentReadingText,
    string BaselineText,
    double ActivityScore,
    double ReliabilityWeight,
    double EffectiveContribution,
    SignalReliabilityStatus Status,
    bool IsRelativeSurge,
    string ReasonText,
    double QuietSampleMinutes = 0,
    double QuietTargetMinutes = 20.0,
    double WorkSampleMinutes = 0,
    string? WorkAverageText = null,
    string? EffectiveThresholdText = null,
    // What this row is, in plain words, and (for rows that aren't one of the learned CPU / GPU / Network / Disk
    // signals) one line per thing behind it: what it is and what's happening to it right now.
    string? Description = null,
    IReadOnlyList<string>? DetailLines = null,
    bool IsUnjudged = false,
    double? LearnedTrust = null,
    double NominalWeight = 1.0,
    double RawReliabilityWeight = 1.0,
    double FeedbackMultiplier = 1.0,
    double ActivityTrustMultiplier = 1.0,
    ActivityFlags ScalingActivities = ActivityFlags.Normal);

/// <summary>Live 3-line plain-English explanation of what is driving WakeGuard right now.</summary>
public sealed record HeuristicNarrativeSummary(
    string YourActivity,
    string BackgroundActivity,
    string YourRoutine);

/// <summary>One plain-English factor explaining how the current wait time was reached.</summary>
public sealed record WaitTimeFactor(
    string Label,
    string ValueText,
    string PlainReason);

/// <summary>Non-math receipt showing the factors that produce the current display-off and sleep targets.</summary>
public sealed record WaitTimeReceipt(
    IReadOnlyList<WaitTimeFactor> Factors,
    string ResultingPlanText);

/// <summary>One timestamped plain-English habit or baseline change for the "What Changed &amp; Why" feed.</summary>
public sealed record LearningChangeEvent
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset AtUtc { get; init; }
    public string CategoryLabel { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string PlainReason { get; init; } = string.Empty;
    public string? ReversibleAdjustmentId { get; init; }
    public bool IsIgnoreAction { get; init; }
}

public enum LockedOverrideKind
{
    IgnoredGame = 0,
    SuppressedAppActivity = 1,
    UndoneWaitShift = 2,
    UndoneWakelockIgnore = 3,
    AlwaysAllowedCaller = 4
}

/// <summary>One active suppression, undone adjustment, or Always Allow pin shown in "Locked &amp; Ignored".</summary>
public sealed record LockedOrIgnoredItem(
    string Key,
    LockedOverrideKind Kind,
    string CategoryLabel,
    string Subject,
    string PlainSummary,
    DateTimeOffset LockedAtUtc);

public sealed record HeuristicEvaluationResult(
    HeuristicPhase Phase,
    bool ShouldHoldSystemAwake,
    bool ShouldTurnOffDisplays,
    bool ShouldTriggerSleepWarning,
    double CompositeWorkScore,
    double HoldThreshold,
    double ReleaseThreshold,
    TimeSpan QuietElapsed,
    TimeSpan QuietTarget,
    TimeSpan? DisplayOffRemaining,
    TimeSpan? SleepRemaining,
    bool IsWarmingUp,
    int BaselineMaturityPercent,
    string PlainEnglishSummary,
    string HoldOrQuietReason,
    string? StuckExternalRequestNote,
    string? AllowedExternalRequestNote,
    IReadOnlyList<HeuristicSignalScore> Signals,
    IReadOnlyList<string> AdaptationEvents,
    IReadOnlyList<TemporaryMitigationRecord>? ActiveMitigations = null,
    IReadOnlyList<GhostWakeIncident>? RecentGhostWakes = null,
    string? PostWakeObservationNote = null,
    IReadOnlyList<HeuristicMitigationEvent>? MitigationEvents = null,
    bool IsUnattendedGameFallbackActive = false,
    string? GameStatusNote = null,
    string? RdpStatusNote = null,
    string? PowerPlanConflictNote = null,
    double SessionExtraPatienceMinutes = 0,
    string? TopWorkProcessHint = null,
    bool IsGhostWakeFastSleepActive = false,
    bool IsLowBatterySafetyOverrideActive = false,
    string? RoutineWindowNote = null,
    bool IsPostJobCooldownActive = false,
    bool IsOsMaintenanceDampened = false,
    string ActivityContextLabel = "Quiet Idle",
    bool IsLearningQuietBaselineNow = false,
    // Per wakelock (keyed by its canonical key): a readable name and what's happening to it, for the dashboard
    IReadOnlyDictionary<string, WakelockNote>? WakelockNotes = null,
    TimeSpan? MediaTimelineHintRemaining = null,
    ActivityFlags ActiveActivities = ActivityFlags.Normal,
    DepartureTransitionKind DepartureTransition = DepartureTransitionKind.MidTask,
    bool IsEmergencyHibernateActive = false,
    string? EmergencyHibernateReason = null,
    string? DecisionReason = null,
    HeuristicNarrativeSummary? Narrative = null,
    WaitTimeReceipt? WaitReceipt = null);

/// <summary>A wakelock described for people: its readable name, a one-line summary, and the full explanation.</summary>
public sealed record WakelockNote(string Name, string Summary, string Full);

public sealed record RuleEvaluationDetail(
    string RuleName,
    bool IsEnabled,
    bool IsSatisfied,
    string CurrentReadingText,
    string ThresholdText,
    string SustainProgressText,
    string HoldingReasonText);

public sealed record KeepAwakeEvaluationResult(
    bool ShouldRelease,
    TimeSpan? RemainingTimer,
    IReadOnlyList<RuleEvaluationDetail> RuleDetails,
    string SummaryStatusText,
    string HoldingExplanationText);

public sealed record AutoSleepEvaluationResult(
    bool ShouldTurnOffDisplays,
    bool ShouldTriggerSleepWarning,
    TimeSpan? DisplayIdleElapsed,
    TimeSpan? DisplayRemaining,
    TimeSpan? SleepIdleElapsed,
    TimeSpan? SleepRemaining,
    string EffectiveInputSourceText,
    string? SuppressedByReason,
    Guid? DesiredPowerPlanGuid,
    string SummaryStatusText,
    bool IsUnattendedGameFallbackActive = false,
    string? GameStatusNote = null,
    string? RdpStatusNote = null,
    string? PowerPlanConflictNote = null,
    double SessionExtraPatienceMinutes = 0,
    string? TopWorkProcessHint = null,
    bool IsGhostWakeFastSleepActive = false,
    bool IsLowBatterySafetyOverrideActive = false,
    string? RoutineWindowNote = null,
    bool IsPostJobCooldownActive = false,
    bool IsOsMaintenanceDampened = false,
    string ActivityContextLabel = "Quiet Idle",
    bool IsLearningQuietBaselineNow = false);
