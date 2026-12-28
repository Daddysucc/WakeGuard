using System.Numerics;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>Helpers for enumerating and formatting single-label components of <see cref="ActivityFlags"/>.</summary>
public static class ActivityFlagsHelper
{
    public static readonly IReadOnlyList<ActivityFlags> AllSingleFlags =
    [
        ActivityFlags.Gaming,
        ActivityFlags.WatchingVideo,
        ActivityFlags.ListeningAudio,
        ActivityFlags.Creating,
        ActivityFlags.Call,
        ActivityFlags.Remote,
        ActivityFlags.Locked
    ];

    /// <summary>Interactive user-presence flags whose continuation suppresses app/session CleanExit tags.</summary>
    public const ActivityFlags InteractivePresenceFlags =
        ActivityFlags.Call | ActivityFlags.Gaming | ActivityFlags.WatchingVideo | ActivityFlags.Remote;

    public static IEnumerable<ActivityFlags> EnumerateActiveFlags(ActivityFlags flags)
    {
        if (flags == ActivityFlags.Normal)
        {
            yield return ActivityFlags.Normal;
            yield break;
        }

        foreach (var single in AllSingleFlags)
        {
            if ((flags & single) != 0)
            {
                yield return single;
            }
        }
    }

    public static int CountActiveFlags(ActivityFlags flags) =>
        flags == ActivityFlags.Normal ? 1 : BitOperations.PopCount((uint)flags);

    public static string FormatFlags(ActivityFlags flags)
    {
        if (flags == ActivityFlags.Normal)
        {
            return "Normal";
        }

        return string.Join(" + ", EnumerateActiveFlags(flags).Select(f => f.ToString()));
    }
}

/// <summary>
/// Multi-label <see cref="ActivityFlags"/> classifier with independent per-flag persistence/hysteresis (~30s)
/// so brief state flickers do not whipsaw wait targets. Zero global keystroke hooks.
/// </summary>
public sealed class ActivityClassifier
{
    public static readonly TimeSpan DefaultHysteresisDuration = TimeSpan.FromSeconds(30);

    public static readonly IReadOnlySet<string> KnownCreativeProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "devenv", "code", "rider64", "idea64", "pycharm64", "clion64", "webstorm64", "cursor", "windsurf",
        "blender", "photoshop", "afterfx", "adobe premiere pro", "premiere", "resolve", "davinciresolve",
        "obs64", "handbrake", "ffmpeg", "unity", "unrealeditor", "godot", "kicad", "fusion360",
        "ableton live", "fl64", "reaper", "audacity", "gimp", "krita", "figma",
        "docker", "dockerd", "vmmem", "vmmemwsl", "msbuild", "dotnet", "cargo", "rustc", "clang",
        "python", "node", "lmstudio", "ollama", "llama-server"
    };

    private sealed class FlagState
    {
        public bool IsActive;
        public TimeSpan PendingOn;
        public TimeSpan PendingOff;
    }

    private readonly TimeSpan _hysteresis;
    private readonly FlagState[] _states;

    public ActivityClassifier(TimeSpan? hysteresisDuration = null)
    {
        _hysteresis = hysteresisDuration is { } h && h > TimeSpan.Zero ? h : DefaultHysteresisDuration;
        var count = ActivityFlagsHelper.AllSingleFlags.Count;
        _states = new FlagState[count];
        for (var i = 0; i < count; i++)
        {
            _states[i] = new FlagState();
        }
    }

    public ActivityFlags RawFlags { get; private set; } = ActivityFlags.Normal;
    public ActivityFlags ActiveFlags { get; private set; } = ActivityFlags.Normal;

    public void Reset()
    {
        for (var i = 0; i < _states.Length; i++)
        {
            var state = _states[i];
            state.IsActive = false;
            state.PendingOn = TimeSpan.Zero;
            state.PendingOff = TimeSpan.Zero;
        }
        RawFlags = ActivityFlags.Normal;
        ActiveFlags = ActivityFlags.Normal;
    }

    /// <summary>Clears pending transition timers (e.g. on a clock jump / missed resume) without dropping active flags.</summary>
    public void ResetPendingTimers()
    {
        for (var i = 0; i < _states.Length; i++)
        {
            _states[i].PendingOn = TimeSpan.Zero;
            _states[i].PendingOff = TimeSpan.Zero;
        }
    }

    public void Prime(ActivityFlags flags)
    {
        var singleFlags = ActivityFlagsHelper.AllSingleFlags;
        for (var i = 0; i < _states.Length; i++)
        {
            var state = _states[i];
            state.IsActive = (flags & singleFlags[i]) != 0;
            state.PendingOn = TimeSpan.Zero;
            state.PendingOff = TimeSpan.Zero;
        }
        RawFlags = flags;
        ActiveFlags = flags;
    }

    public ActivityFlags Update(ActivityFlags rawFlags, TimeSpan elapsed)
    {
        RawFlags = rawFlags;
        var dt = elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero;
        var next = ActivityFlags.Normal;
        var singleFlags = ActivityFlagsHelper.AllSingleFlags;

        for (var i = 0; i < singleFlags.Count; i++)
        {
            var flag = singleFlags[i];
            var st = _states[i];
            var rawOn = (rawFlags & flag) != 0;

            if (!st.IsActive)
            {
                st.PendingOff = TimeSpan.Zero;
                if (rawOn)
                {
                    st.PendingOn += dt;
                    if (st.PendingOn >= _hysteresis)
                    {
                        st.IsActive = true;
                        st.PendingOn = TimeSpan.Zero;
                    }
                }
                else
                {
                    st.PendingOn = TimeSpan.Zero;
                }
            }
            else
            {
                st.PendingOn = TimeSpan.Zero;
                if (!rawOn)
                {
                    st.PendingOff += dt;
                    if (st.PendingOff >= _hysteresis)
                    {
                        st.IsActive = false;
                        st.PendingOff = TimeSpan.Zero;
                    }
                }
                else
                {
                    st.PendingOff = TimeSpan.Zero;
                }
            }

            if (st.IsActive)
            {
                next |= flag;
            }
        }

        ActiveFlags = next;
        return next;
    }

    public static bool IsKnownCreativeProcess(string? app) =>
        IsKnownCreativeKey(HeuristicBaselineTracker.AppKey(app));

    private static bool IsKnownCreativeKey(string normalizedKey) =>
        normalizedKey.Length > 0 && KnownCreativeProcesses.Contains(normalizedKey);

    /// <summary>Computes instantaneous multi-label <see cref="ActivityFlags"/> from passive telemetry and resolved context.</summary>
    public static ActivityFlags ComputeRawFlags(
        SystemTelemetrySnapshot telemetry,
        GameDetectionSnapshot? game,
        bool rdpWithinHold,
        RemoteSessionSnapshot? remoteSession,
        bool streamClientActive,
        bool hasNonGameAudio,
        MediaTransportSnapshot? gsmtc,
        bool isPausedGsmtcForeground,
        bool isOsMaintenance,
        bool isSilentCaptureExpired,
        bool isLearnedVideo,
        bool isLearnedCreative,
        bool isListedVideoOrBrowser,
        bool isCreativeSuppressed = false)
    {
        var flags = ActivityFlags.Normal;
        var fgKey = HeuristicBaselineTracker.AppKey(telemetry.IsFullscreenAppActive && !string.IsNullOrWhiteSpace(telemetry.FullscreenAppName)
            ? telemetry.FullscreenAppName
            : telemetry.ForegroundAppName);
        var topCpuKey = HeuristicBaselineTracker.AppKey(telemetry.TopCpuProcessName);
        var topGpuKey = HeuristicBaselineTracker.AppKey(telemetry.TopGpuProcessName);
        var topDiskKey = HeuristicBaselineTracker.AppKey(telemetry.TopDiskProcessName);

        var isCreativeApp = !isCreativeSuppressed
            && (IsKnownCreativeKey(fgKey)
                || isLearnedCreative
                || IsKnownCreativeKey(topCpuKey)
                || IsKnownCreativeKey(topGpuKey)
                || IsKnownCreativeKey(topDiskKey));

        var activeController = telemetry.HasConnectedController && telemetry.ControllerIdle < TimeSpan.FromMinutes(2);
        var threeDOrTotalGpu = Math.Max(telemetry.Gpu3DPercent, telemetry.GpuUsagePercent);
        var rawGaming = game is not null
            || activeController
            || (telemetry.IsFullscreenAppActive
                && !isListedVideoOrBrowser
                && !isCreativeApp
                && telemetry.IsGpuTelemetryAvailable
                && threeDOrTotalGpu >= 35.0
                && telemetry.GpuVideoDecodePercent < 15.0);
        if (rawGaming)
        {
            flags |= ActivityFlags.Gaming;
        }

        var canWatchVideo = !telemetry.IsSessionLocked
            && telemetry.DisplayPowerState != DisplayState.Off
            && !isPausedGsmtcForeground;
        var gsmtcPlaying = gsmtc is { IsPlaying: true };
        var rawWatchingVideo = canWatchVideo && (
            (gsmtcPlaying && gsmtc!.MediaType == MediaTransportType.Video)
            || (gsmtcPlaying && (telemetry.GpuVideoDecodePercent >= 5.0 || (telemetry.IsFullscreenAppActive && !rawGaming)))
            || (telemetry.GpuVideoDecodePercent >= 8.0 && !rawGaming)
            || (telemetry.IsFullscreenAppActive && !rawGaming && (isListedVideoOrBrowser || isLearnedVideo)
                && (hasNonGameAudio || gsmtcPlaying || telemetry.GpuVideoDecodePercent >= 4.0)));
        if (rawWatchingVideo)
        {
            flags |= ActivityFlags.WatchingVideo;
        }

        var rawListeningAudio = !rawWatchingVideo
            && telemetry.GpuVideoDecodePercent < 5.0
            && (hasNonGameAudio || (gsmtcPlaying && gsmtc!.MediaType != MediaTransportType.Video));
        if (rawListeningAudio)
        {
            flags |= ActivityFlags.ListeningAudio;
        }

        var rawRemote = rdpWithinHold || remoteSession is { IsRemoteActive: true } || streamClientActive;
        if (rawRemote)
        {
            flags |= ActivityFlags.Remote;
        }

        var minIdle = telemetry.KeyboardIdle < telemetry.MouseIdle ? telemetry.KeyboardIdle : telemetry.MouseIdle;
        if (telemetry.HasConnectedController && telemetry.ControllerIdle < minIdle)
        {
            minIdle = telemetry.ControllerIdle;
        }
        var activeCreativeCpuFloor = Math.Clamp(120.0 / Math.Clamp(Environment.ProcessorCount, 4, 64), 4.0, 15.0);
        var hasComputeWork = telemetry.GpuComputePercent >= 12.0;
        var hasEncodeWork = telemetry.GpuVideoEncodePercent >= 12.0 && !rawRemote;
        var hasCreativeActivityCorroboration = minIdle < TimeSpan.FromMinutes(2)
            || hasComputeWork
            || hasEncodeWork
            || telemetry.CpuUsagePercent >= activeCreativeCpuFloor
            || telemetry.DiskIoMBps >= 4.0;
        var hasHeavyWorkWithoutGame = !rawGaming && (telemetry.CpuUsagePercent >= 25.0 || telemetry.DiskIoMBps >= 15.0);
        var rawCreating = !isOsMaintenance
            && (hasComputeWork
                || hasEncodeWork
                || (!rawGaming && isCreativeApp && hasCreativeActivityCorroboration)
                || (rawGaming && (hasComputeWork || ((IsKnownCreativeKey(topCpuKey) || IsKnownCreativeKey(topGpuKey)) && (telemetry.CpuUsagePercent >= activeCreativeCpuFloor || telemetry.DiskIoMBps >= 4.0))))
                || hasHeavyWorkWithoutGame);
        if (rawCreating)
        {
            flags |= ActivityFlags.Creating;
        }

        var hasCapture = (telemetry.ActiveMicCaptureApps?.Count ?? 0) > 0
            || (telemetry.ActiveWebcamApps?.Count ?? 0) > 0;
        if (hasCapture && !isSilentCaptureExpired)
        {
            flags |= ActivityFlags.Call;
        }

        if (telemetry.IsSessionLocked)
        {
            flags |= ActivityFlags.Locked;
        }

        return flags;
    }
}
