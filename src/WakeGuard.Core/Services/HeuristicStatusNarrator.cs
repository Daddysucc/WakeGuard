using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>One line of the dashboard's "what's happening" list.</summary>
public sealed record StatusItem(string Title, string Text, string? ToolTip, bool Holding);

/// <summary>Heuristic's state told plainly: a headline word, one sentence, a short title line and the full list.</summary>
public sealed record NarratedStatus(string Headline, string Detail, string TitleLine, IReadOnlyList<StatusItem> Items);

/// <summary>
/// Turns a Heuristic evaluation into what the dashboard says: who or what is keeping the PC awake and why, what
/// isn't counting any more, and when the screen will turn off and the PC will sleep. Built only from the evaluation
/// (and the telemetry it saw), so it says exactly what the decision was based on.
/// </summary>
public static class HeuristicStatusNarrator
{
    private const string WakelockKey = "ExternalSystemReq";

    public static string HeadlineFor(HeuristicPhase phase) => phase switch
    {
        HeuristicPhase.ActiveUse => "In use",
        HeuristicPhase.BackgroundWork => "Working",
        HeuristicPhase.QuietObservation => "Quiet",
        HeuristicPhase.DisplayDimmed => "Display off",
        HeuristicPhase.PreSleepCountdown => "Sleeping soon",
        _ => "Standing by",
    };

    public static string Duration(TimeSpan span)
    {
        if (span <= TimeSpan.FromSeconds(59))
        {
            return span <= TimeSpan.Zero ? "now" : "under a minute";
        }
        var minutes = (int)Math.Round(span.TotalMinutes);
        return minutes >= 60 ? $"{minutes / 60}h {minutes % 60}m" : $"{minutes} min";
    }

    private static bool IsLoad(string key) =>
        key is HeuristicBaselineTracker.KeyCpu or HeuristicBaselineTracker.KeyGpu
            or HeuristicBaselineTracker.KeyNetworkDown or HeuristicBaselineTracker.KeyNetworkUp
            or HeuristicBaselineTracker.KeyNetwork or HeuristicBaselineTracker.KeyDiskIo;

    private static string ToolTipFor(HeuristicSignalScore s)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(s.Description)) lines.Add(s.Description);
        if (s.DetailLines is { Count: > 0 } d) lines.AddRange(d.Select(l => "• " + l));
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>The part of a row's note before its first " · ": "Spotify: playing sound".</summary>
    private static string Lead(string note)
    {
        var cut = note.IndexOf(" · ", StringComparison.Ordinal);
        var lead = cut > 0 ? note[..cut] : note;
        var more = lead.IndexOf(" (+", StringComparison.Ordinal);
        return more > 0 ? lead[..more] : lead;
    }

    public static NarratedStatus Narrate(HeuristicEvaluationResult h, SystemTelemetrySnapshot? t = null)
    {
        var items = new List<StatusItem>();
        var headline = HeadlineFor(h.Phase);

        // ---- You
        var keyboardMouseIdle = t is null ? (TimeSpan?)null : (t.KeyboardIdle < t.MouseIdle ? t.KeyboardIdle : t.MouseIdle);
        var atPc = keyboardMouseIdle is { } kmi && kmi < TimeSpan.FromSeconds(15);
        var onController = t is { HasConnectedController: true } && t.ControllerIdle < TimeSpan.FromSeconds(20);
        if (atPc || onController)
        {
            items.Add(new StatusItem(
                "You",
                $"{(onController && !atPc ? "Playing with a controller" : "Using the PC")} · it won't sleep while you're here; once you leave and nothing else needs it, it sleeps after about {Duration(h.QuietTarget)}",
                "Keyboard, mouse or controller input in the last few seconds.",
                true));
        }
        else if (keyboardMouseIdle is { } away && away >= TimeSpan.FromMinutes(1))
        {
            items.Add(new StatusItem("You", $"Away for {Duration(away)} (no keyboard or mouse input)", null, false));
        }

        // ---- Everything that keeps (or no longer keeps) the PC awake
        var context = h.Signals.Where(s => s.SignalKey.StartsWith(HeuristicAutoSleepEvaluator.ContextRowPrefix, StringComparison.Ordinal)).ToList();
        foreach (var row in context)
        {
            items.Add(new StatusItem(row.DisplayName, row.ReasonText, ToolTipFor(row), row.Status == SignalReliabilityStatus.Active));
        }
        var wakelocks = h.Signals.FirstOrDefault(s => s.SignalKey == WakelockKey);
        if (wakelocks is not null)
        {
            items.Add(new StatusItem("Wakelocks", wakelocks.ReasonText, ToolTipFor(wakelocks), wakelocks.Status == SignalReliabilityStatus.Active));
        }
        var working = h.Signals
            .Where(s => IsLoad(s.SignalKey) && s.Status != SignalReliabilityStatus.Unavailable
                        && (s.EffectiveContribution >= 0.3 || s.IsRelativeSurge))
            .OrderByDescending(s => s.EffectiveContribution)
            .ToList();
        foreach (var s in working)
        {
            items.Add(new StatusItem(
                s.DisplayName,
                s.ReasonText,
                $"{s.DisplayName} is busy enough to count as work ({s.EffectiveContribution:0.00} toward the {h.HoldThreshold:0.00} needed to hold the PC awake).",
                s.EffectiveContribution >= h.HoldThreshold || s.IsRelativeSurge));
        }

        // ---- When the screen turns off and the PC sleeps
        var screenHeld = context.Any(r => r.SignalKey == HeuristicAutoSleepEvaluator.ContextRowPrefix + "Screen" && r.Status == SignalReliabilityStatus.Active);
        string timing;
        switch (h.Phase)
        {
            case HeuristicPhase.ActiveUse:
                timing = atPc || onController
                    ? string.Empty
                    : $"Waits while the above keeps the PC awake, then sleeps after about {Duration(h.QuietTarget)} of quiet";
                break;
            case HeuristicPhase.BackgroundWork:
                timing = $"Waits for the work to finish, then sleeps after about {Duration(h.QuietTarget)} of quiet";
                break;
            case HeuristicPhase.QuietObservation:
                timing = (screenHeld ? "Screen kept on (see Screen) · " : h.DisplayOffRemaining is { } d && d > TimeSpan.Zero ? $"Screen off in {Duration(d)} · " : string.Empty)
                    + (h.SleepRemaining is { } sr ? $"sleep in {Duration(sr)}" : "sleep once it's been quiet long enough");
                break;
            case HeuristicPhase.DisplayDimmed:
                timing = h.SleepRemaining is { } dr ? $"Screen is off · sleep in {Duration(dr)}" : "Screen is off";
                break;
            case HeuristicPhase.PreSleepCountdown:
                timing = "Going to sleep now (a warning lets you cancel)";
                break;
            default:
                timing = string.Empty;
                break;
        }
        if (timing.Length > 0)
        {
            timing = char.ToUpperInvariant(timing[0]) + timing[1..];
            var why = new List<string>();
            if (!string.IsNullOrWhiteSpace(h.RoutineWindowNote)) why.Add(h.RoutineWindowNote);
            if (h.SessionExtraPatienceMinutes >= 1) why.Add($"waiting {h.SessionExtraPatienceMinutes:0} min longer this session because you came back soon after it last slept or cancelled");
            items.Add(new StatusItem("Sleep", timing, why.Count > 0 ? string.Join(Environment.NewLine, why) : $"Sleeps after about {Duration(h.QuietTarget)} with nothing keeping the PC awake.", false));
        }

        // ---- Everything else worth knowing
        if (h.IsLowBatterySafetyOverrideActive)
            items.Add(new StatusItem("Battery", "Low battery: sleeping sooner to save it (sound, calls, games and remote sessions still keep it awake)", null, false));
        if (h.IsGhostWakeFastSleepActive)
            items.Add(new StatusItem("Woke by itself", "The PC woke without you, so it goes back to sleep quickly", null, false));
        if (!string.IsNullOrWhiteSpace(h.PostWakeObservationNote))
            items.Add(new StatusItem("Just woke", h.PostWakeObservationNote, null, false));
        if (h.SessionExtraPatienceMinutes >= 1 && h.Phase is HeuristicPhase.ActiveUse or HeuristicPhase.BackgroundWork)
            items.Add(new StatusItem("Patience", $"Waiting {h.SessionExtraPatienceMinutes:0} min longer than usual this session (you came back soon after it last slept, or cancelled)", null, false));
        if (h.IsPostJobCooldownActive)
            items.Add(new StatusItem("Work done", "A long job just finished, so it sleeps a little sooner", null, false));
        if (h.IsOsMaintenanceDampened)
            items.Add(new StatusItem("Windows", "Windows' background maintenance is running; it only holds the PC awake for up to 10 min", null, false));
        if (!string.IsNullOrWhiteSpace(h.PowerPlanConflictNote))
            items.Add(new StatusItem("Windows timer", h.PowerPlanConflictNote, null, false));
        if (h.ActiveMitigations is { Count: > 0 } mits)
        {
            var names = mits.Select(m => HeuristicAutoSleepEvaluator.FriendlyAppName(m.TargetName)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            items.Add(new StatusItem(
                "Fixes",
                $"{mits.Count} temporary {(mits.Count == 1 ? "fix" : "fixes")} for {string.Join(", ", names.Take(2))}{(names.Count > 2 ? $" +{names.Count - 2}" : string.Empty)} (stuck wakelocks or wake-ups); they end on their own",
                string.Join(Environment.NewLine, mits.Select(m => $"• {m.TargetName}: {m.EvidenceSummary} (ends {m.ExpiresUtc.ToLocalTime():g})")),
                false));
        }
        if (h.RecentGhostWakes is { Count: > 0 } ghosts && ghosts.Count >= 2)
            items.Add(new StatusItem("Wake-ups", $"Woke by itself {ghosts.Count} times recently; WakeGuard is watching what wakes it", null, false));
        if (h.IsLearningQuietBaselineNow)
            items.Add(new StatusItem("Learning", "Measuring this PC's idle levels while it sits quiet", null, false));

        // ---- The headline sentence and the short title line
        var firstHolding = context.FirstOrDefault(r => r.Status == SignalReliabilityStatus.Active);
        string detail, title;
        switch (h.Phase)
        {
            case HeuristicPhase.ActiveUse when atPc || onController:
                var also = firstHolding is not null ? $" {Lead(firstHolding.ReasonText)}." : string.Empty;
                detail = $"You're using the PC.{also} Once you leave and nothing else needs it, it sleeps after about {Duration(h.QuietTarget)}.";
                title = $"{headline} — you're at the PC";
                break;
            case HeuristicPhase.ActiveUse:
                var holder = firstHolding ?? (wakelocks is { Status: SignalReliabilityStatus.Active } ? wakelocks : null);
                detail = holder is not null
                    ? $"{Lead(holder.ReasonText)}, so the PC stays awake."
                    : h.PlainEnglishSummary;
                title = holder is not null ? $"{headline} — {holder.DisplayName}: {holder.CurrentReadingText}" : $"{headline} — {h.HoldOrQuietReason}";
                break;
            case HeuristicPhase.BackgroundWork:
                var drivers = working.Select(s => $"{s.DisplayName} ({s.CurrentReadingText}{MostlyOf(s.ReasonText)})").Take(2).ToList();
                var busyLock = wakelocks is { Status: SignalReliabilityStatus.Active } && wakelocks.ReasonText.Contains("working", StringComparison.Ordinal)
                    ? Lead(wakelocks.ReasonText) : null;
                detail = drivers.Count > 0
                    ? $"Staying awake for work while you're away: {string.Join(", ", drivers)}."
                    : busyLock is not null ? $"Staying awake while {busyLock}." : h.PlainEnglishSummary;
                title = $"{headline} — {(drivers.Count > 0 ? drivers[0] : busyLock ?? "background work")}";
                break;
            case HeuristicPhase.QuietObservation:
                var waitingOn = wakelocks is { Status: SignalReliabilityStatus.Active } && wakelocks.ReasonText.Contains("idle for", StringComparison.Ordinal)
                    ? wakelocks : null;
                var quietHolder = firstHolding ?? waitingOn;
                detail = quietHolder is not null
                    ? $"Nothing is busy. {Lead(quietHolder.ReasonText)}. {timing}."
                    : $"Nothing needs the PC right now. {timing}.";
                title = $"{headline} — {(h.SleepRemaining is { } qs ? $"sleep in {Duration(qs)}" : "waiting")}";
                break;
            case HeuristicPhase.DisplayDimmed:
                detail = firstHolding is not null
                    ? $"Nothing is busy. {Lead(firstHolding.ReasonText)}. {timing}."
                    : $"Nothing needs the PC. {timing}.";
                title = $"{headline} — {(h.SleepRemaining is { } ds ? $"sleep in {Duration(ds)}" : "waiting")}";
                break;
            case HeuristicPhase.PreSleepCountdown:
                detail = "Nothing needs the PC, so it's going to sleep now. Touch the mouse or keyboard, or cancel the warning, to stop it.";
                title = $"{headline} — going to sleep";
                break;
            default:
                detail = h.PlainEnglishSummary;
                title = headline;
                break;
        }
        if (h.IsLowBatterySafetyOverrideActive && h.Phase is not HeuristicPhase.ActiveUse)
        {
            detail += " Battery is low, so it sleeps sooner.";
        }

        return new NarratedStatus(headline, detail, title, items);
    }

    private static string MostlyOf(string reason)
    {
        var i = reason.IndexOf("mostly ", StringComparison.Ordinal);
        if (i < 0) return string.Empty;
        var rest = reason[(i + "mostly ".Length)..];
        var end = rest.IndexOf(" · ", StringComparison.Ordinal);
        return $", {(end > 0 ? rest[..end] : rest)}";
    }
}
