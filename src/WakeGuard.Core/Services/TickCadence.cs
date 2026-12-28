using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// How often to sample and evaluate: densely only where it changes a decision. Input is read from Windows' last-input
/// time and counters are averaged over the gap, so nothing is lost between ticks; what a sparse tick loses is short
/// bursts (a job's activity between samples). Those matter only while you're away, when Heuristic and Auto-Sleep are
/// judging whether the PC is idle: replaying real logs with away samples 30 s apart instead of 10 s moved and added
/// sleeps. While you're at the PC nothing is being decided (your input holds it), and the decision log already learns
/// from present samples a minute apart.
/// </summary>
public static class TickCadence
{
    /// <summary>A WakeGuard window is showing live readouts or a pre-sleep warning countdown is imminent.</summary>
    public static readonly TimeSpan LiveUi = TimeSpan.FromSeconds(1);

    /// <summary>Active/away evaluation in tray with displays on (Heuristic / Auto-Sleep).</summary>
    public static readonly TimeSpan Away = TimeSpan.FromSeconds(3);

    /// <summary>Tray evaluation while displays are off.</summary>
    public static readonly TimeSpan DisplayOff = TimeSpan.FromSeconds(5);

    /// <summary>Modes that decide nothing from moment to moment (Keep Awake, Monitor only) in tray.</summary>
    public static readonly TimeSpan Present = TimeSpan.FromSeconds(10);

    /// <summary>Input within this long means you're at the PC (as the decision log counts it).</summary>
    public static readonly TimeSpan PresentWithin = TimeSpan.FromMinutes(1);

    /// <summary>How often <c>powercfg /requests</c> runs while you're at the PC and UI is hidden.</summary>
    public static readonly TimeSpan WakelockScanWhilePresent = TimeSpan.FromSeconds(60);

    /// <summary>How often <c>powercfg /requests</c> runs while a timeout violation is active.</summary>
    public static readonly TimeSpan WakelockScanWhileViolation = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan PreSleepStepUpWindow = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan ResourceStepUpWindow = TimeSpan.FromSeconds(30);

    /// <summary>True when sleep is imminent so GPU/Disk/I/O counters should refresh at live cadence even while hidden in tray.</summary>
    public static bool ShouldStepUp(SleepControlLiveState? state)
    {
        if (state?.HeuristicEval is { } h
            && (h.Phase == HeuristicPhase.PreSleepCountdown
                || (h.SleepRemaining is { } sr && sr <= ResourceStepUpWindow)))
        {
            return true;
        }
        if (state?.AutoSleepEval is { SleepRemaining: { } asr } && asr <= ResourceStepUpWindow)
        {
            return true;
        }
        return state?.KeepAwakeEval is { RemainingTimer: { } kr } && kr <= ResourceStepUpWindow;
    }

    public static TimeSpan WakelockScanInterval(
        TimeSpan inputIdle,
        bool liveUi,
        bool hasActiveViolation,
        int configuredPollSeconds = 30)
    {
        if (hasActiveViolation)
        {
            return WakelockScanWhileViolation;
        }
        if (liveUi)
        {
            return TimeSpan.FromSeconds(Math.Clamp(configuredPollSeconds, 15, 30));
        }
        if (inputIdle >= PresentWithin)
        {
            return TimeSpan.FromSeconds(Math.Clamp(configuredPollSeconds, 20, 30));
        }
        return WakelockScanWhilePresent;
    }

    public static bool ShouldScanWakelocks(
        TimeSpan inputIdle,
        bool liveUi,
        TimeSpan sinceLastScan,
        bool hasActiveViolation = false,
        int configuredPollSeconds = 30) =>
        sinceLastScan >= WakelockScanInterval(inputIdle, liveUi, hasActiveViolation, configuredPollSeconds);

    public static TimeSpan Next(SleepControlLiveState? state, bool liveUi)
    {
        if (liveUi)
        {
            return LiveUi;
        }
        if (state?.HeuristicEval is { } h
            && (h.Phase == HeuristicPhase.PreSleepCountdown
                || (h.SleepRemaining is { } sr && sr <= PreSleepStepUpWindow)))
        {
            return LiveUi;
        }
        if (state?.AutoSleepEval is { SleepRemaining: { } asr } && asr <= PreSleepStepUpWindow)
        {
            return LiveUi;
        }
        if (state?.KeepAwakeEval is { RemainingTimer: { } kr } && kr <= PreSleepStepUpWindow)
        {
            return LiveUi;
        }
        return Next(state?.Mode, state?.Telemetry, liveUi);
    }

    public static TimeSpan Next(SleepControlMode? mode, SystemTelemetrySnapshot? telemetry, bool liveUi)
    {
        if (liveUi)
        {
            return LiveUi;
        }
        if (mode is null || telemetry is null)
        {
            return Away;
        }
        if (mode is not (SleepControlMode.Heuristic or SleepControlMode.AutoSleep))
        {
            return Present;
        }
        if (telemetry.DisplayPowerState == DisplayState.Off)
        {
            return DisplayOff;
        }
        return Away;
    }
}
