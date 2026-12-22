using System.Globalization;
using System.Text;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

public sealed record ReplayDecisionTrace(
    DateTimeOffset AtUtc,
    HeuristicPhase Phase,
    string DecisionReason);

/// <summary>How a run of Heuristic over a decision log went, beside what really happened when it was recorded.</summary>
public sealed record ReplayReport(
    TimeSpan Covered,
    int Ticks,
    int Sleeps,
    int PrematureSleeps,
    double AwakeWhileAwayMinutes,
    double AsleepMinutes,
    int LoggedSleeps,
    int LoggedPrematureSleeps,
    int LoggedCancels,
    IReadOnlyList<DateTimeOffset> SleepTimesUtc,
    IReadOnlyList<ReplayDecisionTrace>? DecisionReasons = null,
    int EmergencyHibernates = 0,
    HeuristicBaselineState? FinalBaselineState = null,
    double MaxCompositeWorkScore = 0,
    double MaxSingleSignalScore = 0,
    double WorkHoldMinutes = 0,
    DateTimeOffset? FirstWorkHoldUtc = null)
{
    public string Format()
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Replayed {Covered.TotalHours:F1}h ({Ticks} ticks).");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Replay:   {Sleeps} sleeps, {PrematureSleeps} premature (you came back soon after), {AwakeWhileAwayMinutes:F0} min awake while you were away with nothing holding it, {AsleepMinutes:F0} min asleep.");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Recorded: {LoggedSleeps} sleeps, {LoggedPrematureSleeps} premature, {LoggedCancels} countdowns cancelled or delayed.");
        if (DecisionReasons is { Count: > 0 })
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Decisions: {DecisionReasons.Count} transitions; last={DecisionReasons[^1].DecisionReason}");
        }
        return sb.ToString();
    }
}

/// <summary>
/// Replays a <see cref="DecisionLog"/> through a fresh <see cref="HeuristicAutoSleepEvaluator"/> (optionally starting
/// from saved learning) to measure its judgement: when it would have slept, how often you came back within
/// <c>prematureWindow</c> of that (a premature sleep), and how long the PC stayed awake while you were away with
/// nothing worth holding it. The replayed PC sleeps as soon as the countdown would start (no warning prompt) and
/// wakes when the log shows input after that. Ticks are ~10 s apart while you're away, so this is close to, not
/// exactly, what the live 1 s loop does.
/// </summary>
public static class DecisionReplay
{
    public static readonly TimeSpan DefaultPrematureWindow = HeuristicAutoSleepEvaluator.PrematureSleepWindow;
    /// <summary>Away this long with no hold counts as "awake while away".</summary>
    public static readonly TimeSpan AwayFor = TimeSpan.FromMinutes(10);
    /// <summary>A longer gap between ticks means WakeGuard wasn't running or the PC was really off / asleep.</summary>
    private static readonly TimeSpan GapReset = TimeSpan.FromMinutes(3);
    /// <summary>Input this soon after a recorded resume means you woke it yourself.</summary>
    private static readonly TimeSpan WakeInputWindow = TimeSpan.FromMinutes(2);

    public static ReplayReport RunJsonl(
        string jsonlContent,
        HeuristicConfig config,
        HeuristicBaselineState? startingState = null,
        TimeSpan? prematureWindow = null,
        bool isModernStandbyS0ix = false)
    {
        var entries = new List<DecisionLogEntry>();
        foreach (var line in (jsonlContent ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }
            var entry = System.Text.Json.JsonSerializer.Deserialize<DecisionLogEntry>(trimmed, DecisionLog.JsonOptions);
            if (entry is not null)
            {
                entries.Add(entry);
            }
        }
        return Run(entries, config, startingState, prematureWindow, isModernStandbyS0ix);
    }

    public static ReplayReport Run(
        IEnumerable<DecisionLogEntry> entries,
        HeuristicConfig config,
        HeuristicBaselineState? startingState = null,
        TimeSpan? prematureWindow = null,
        bool isModernStandbyS0ix = false)
    {
        var window = prematureWindow ?? DefaultPrematureWindow;
        HeuristicAutoSleepEvaluator? eval = null;
        DateTimeOffset? first = null, prev = null;
        int ticks = 0, sleeps = 0, premature = 0, loggedSleeps = 0, loggedPremature = 0, loggedCancels = 0, emergencyHibernates = 0;
        double awakeAway = 0, asleep = 0, maxCompositeScore = 0, maxSingleSignalScore = 0, workHoldMinutes = 0;
        DateTimeOffset? firstWorkHoldUtc = null;
        var sleepTimes = new List<DateTimeOffset>();
        var decisionTraces = new List<ReplayDecisionTrace>();
        DateTimeOffset? simSleptAt = null;
        DateTimeOffset? loggedSleptAt = null, loggedWokeAt = null;

        foreach (var e in entries.OrderBy(x => x.AtUtc))
        {
            var at = e.AtUtc;
            switch (e.Kind)
            {
                case DecisionLogEntry.Sleep:
                    loggedSleeps++;
                    loggedSleptAt = at;
                    loggedWokeAt = null;
                    continue;
                case DecisionLogEntry.Wake:
                    loggedWokeAt = loggedSleptAt is { } s && at - s <= window ? at : null;
                    loggedSleptAt = null;
                    continue;
                case DecisionLogEntry.Cancel:
                    loggedCancels++;
                    continue;
                case "suspend":
                    eval?.NotifySystemSuspending();
                    continue;
            }
            if (e.Snapshot is not { } snap)
            {
                continue;
            }

            // Recorded: came back within the window of a real sleep, and touched the PC right after it resumed
            if (loggedWokeAt is { } woke)
            {
                if (at - woke <= WakeInputWindow && snap.RawLastInputIdle <= at - woke)
                {
                    loggedPremature++;
                    loggedWokeAt = null;
                }
                else if (at - woke > WakeInputWindow)
                {
                    loggedWokeAt = null;
                }
            }

            first ??= at;
            if (eval is null)
            {
                eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(startingState, at));
                eval.Reset(at);
            }
            var dt = prev is { } p && at - p <= GapReset ? at - p : TimeSpan.Zero;
            if (prev is { } q && at - q > GapReset && simSleptAt is null)
            {
                eval.Reset(at);
            }
            prev = at;

            if (simSleptAt is { } slept)
            {
                // Still asleep until the log shows you touching the PC after the replayed sleep
                if (snap.RawLastInputIdle >= at - slept)
                {
                    continue;
                }
                var back = at - snap.RawLastInputIdle;
                if (back - slept <= window)
                {
                    premature++;
                }
                asleep += (back - slept).TotalMinutes;
                simSleptAt = null;
                eval.Reset(back);
                eval.BeginPostWakeObservation(new LastWakeInfo(back, "HID Keyboard Device", "", "Replay"), back, config);
                dt = TimeSpan.Zero;
            }

            var r = eval.Evaluate(config, snap, at, isModernStandbyS0ix);
            ticks++;
            maxCompositeScore = Math.Max(maxCompositeScore, r.CompositeWorkScore);
            foreach (var sig in r.Signals)
            {
                if (!string.Equals(sig.SignalKey, "ExternalSystemReq", StringComparison.OrdinalIgnoreCase))
                {
                    maxSingleSignalScore = Math.Max(maxSingleSignalScore, sig.ActivityScore);
                }
            }
            if (r.Phase == HeuristicPhase.BackgroundWork)
            {
                firstWorkHoldUtc ??= at;
                workHoldMinutes += dt.TotalMinutes;
            }
            if (!string.IsNullOrWhiteSpace(r.DecisionReason)
                && (decisionTraces.Count == 0
                    || decisionTraces[^1].Phase != r.Phase
                    || !string.Equals(decisionTraces[^1].DecisionReason, r.DecisionReason, StringComparison.Ordinal)))
            {
                decisionTraces.Add(new ReplayDecisionTrace(at, r.Phase, r.DecisionReason));
            }
            if (r.ShouldTurnOffDisplays)
            {
                eval.MarkDisplayTurnedOff(at);
            }
            if (snap.RawLastInputIdle >= AwayFor && !r.ShouldHoldSystemAwake)
            {
                awakeAway += dt.TotalMinutes;
            }
            if (r.Phase == HeuristicPhase.PreSleepCountdown)
            {
                if (r.IsEmergencyHibernateActive)
                {
                    emergencyHibernates++;
                }
                eval.NoteSleepExecuted(at, hibernated: r.IsEmergencyHibernateActive);
                sleeps++;
                sleepTimes.Add(at);
                simSleptAt = at;
            }
        }

        return new ReplayReport(
            first is { } f && prev is { } l ? l - f : TimeSpan.Zero,
            ticks, sleeps, premature, awakeAway, asleep, loggedSleeps, loggedPremature, loggedCancels, sleepTimes,
            decisionTraces, emergencyHibernates, eval?.Tracker.State, maxCompositeScore,
            maxSingleSignalScore, workHoldMinutes, firstWorkHoldUtc);
    }
}
