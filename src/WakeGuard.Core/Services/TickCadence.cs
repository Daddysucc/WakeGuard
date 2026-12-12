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
    /// <summary>A WakeGuard window is showing live readouts.</summary>
    public static readonly TimeSpan LiveUi = TimeSpan.FromSeconds(1);

    /// <summary>You're away and the PC is being judged.</summary>
    public static readonly TimeSpan Away = TimeSpan.FromSeconds(5);

    /// <summary>You're at the PC, or the mode decides nothing from moment to moment (Keep Awake, Monitor only).</summary>
    public static readonly TimeSpan Present = TimeSpan.FromSeconds(30);

    /// <summary>Input within this long means you're at the PC (as the decision log counts it).</summary>
    public static readonly TimeSpan PresentWithin = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How often the wakelock scan (<c>powercfg /requests</c>, a process start of about 6 ms CPU each time) runs while
    /// you're at the PC: nothing is decided from wakelocks while your input holds the PC awake.
    /// </summary>
    public static readonly TimeSpan WakelockScanWhilePresent = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Whether a timed wakelock scan should run: at the configured interval while you're away or a window shows live
    /// readouts, and at most every <see cref="WakelockScanWhilePresent"/> while you're at the PC. The timer keeps the
    /// configured interval, so scanning picks up again within one interval of you leaving.
    /// </summary>
    public static bool ShouldScanWakelocks(TimeSpan inputIdle, bool liveUi, TimeSpan sinceLastScan) =>
        liveUi || inputIdle >= PresentWithin || sinceLastScan >= WakelockScanWhilePresent;

    public static TimeSpan Next(SleepControlLiveState? state, bool liveUi) =>
        Next(state?.Mode, state?.Telemetry, liveUi);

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

        var t = telemetry;
        var inputIdle = t.RawLastInputIdle;
        if (t.HasConnectedController && t.ControllerIdle < inputIdle)
        {
            inputIdle = t.ControllerIdle;
        }
        return inputIdle < PresentWithin ? Present : Away;
    }
}
