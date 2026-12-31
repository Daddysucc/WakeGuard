using System.Globalization;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

public sealed partial class HeuristicBaselineTracker
{
    public const double WakelockHoldScoreThreshold = 0.20;
    public const double DefaultDisplayRegretLambda = 0.28;
    private const double LambdaMemoryDays = 30.0;
    private const double WakelockSpecificMemoryDays = 30.0;
    private const double WakelockGenericBucketMemoryDays = 3.0;
    private const double WakelockPriorHorizonShapeScale = 0.9036020036098448; // (0.40 / 0.60)^(1/4)
    private const string LegacyKernelCallerName = "Legacy Kernel Caller";

    private static readonly HashSet<string> AmbientBrowserOrShellApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "vivaldi", "chrome", "msedge", "firefox", "brave", "opera", "arc", "waterfox", "explorer"
    };

    // ------------------------------------------------------------------------------------------------------------
    // 1. Daypart-isolated bounded adaptive lambda (overnight sleeps never drift daytime sensitivity)
    // ------------------------------------------------------------------------------------------------------------

    public static (double Base, double Min, double Max) GetSleepLambdaBounds(HeuristicSensitivity sensitivity) =>
        sensitivity switch
        {
            HeuristicSensitivity.Conservative => (0.215, 0.14, 0.30),
            HeuristicSensitivity.Balanced => (0.23, 0.15, 0.32),
            HeuristicSensitivity.Responsive => (0.28, 0.18, 0.38),
            _ => (0.23, 0.15, 0.32)
        };

    public static int GetDaypartIndex(DateTimeOffset utcTime) =>
        Math.Clamp(utcTime.ToLocalTime().Hour / 6, 0, 3);

    public double GetEffectiveSleepLambda(HeuristicSensitivity sensitivity, DateTimeOffset nowUtc)
    {
        _state.EnsureRoutinesNormalized();
        var (baseLambda, minLambda, maxLambda) = GetSleepLambdaBounds(sensitivity);
        var dp = GetDaypartIndex(nowUtc);
        var decay = 1.0;
        if (_state.LastLambdaUpdatedUtc != default && nowUtc > _state.LastLambdaUpdatedUtc)
        {
            var days = (nowUtc - _state.LastLambdaUpdatedUtc).TotalDays;
            if (days > 0.01)
            {
                decay = Math.Exp(-days / LambdaMemoryDays);
            }
        }
        var offset = _state.AdaptiveLambdaOffsetByDaypart[dp] * decay;
        return Math.Clamp(baseLambda + offset, minLambda, maxLambda);
    }

    public void RecordSleepLambdaOutcome(
        DateTimeOffset sleepStartUtc,
        bool prematureOrCancelled,
        double regretWeight = 1.0,
        DateTimeOffset? recordedAtUtc = null)
    {
        var eventAtUtc = recordedAtUtc ?? sleepStartUtc;
        _state.EnsureRoutinesNormalized();
        DecayLambdaOffsetsIfNeeded(eventAtUtc);
        var dp = GetDaypartIndex(sleepStartUtc);
        var current = _state.AdaptiveLambdaOffsetByDaypart[dp];
        if (prematureOrCancelled)
        {
            var safeWeight = double.IsFinite(regretWeight) ? regretWeight : 1.0;
            var scale = Math.Clamp(safeWeight, 0.1, 1.0);
            var next = Math.Clamp(current - 0.025 * scale, -0.10, 0.025);
            _state.AdaptiveLambdaOffsetByDaypart[dp] = next;
            if (next < current - 0.005)
            {
                var recentSleepNudge = false;
                lock (_learnedGate)
                {
                    recentSleepNudge = _state.RecentLearningChanges is { Count: > 0 } changes
                        && changes.Any(c => (eventAtUtc - c.AtUtc).Duration() <= TimeSpan.FromSeconds(10)
                                            && c.CategoryLabel == "Wait time");
                }
                if (!recentSleepNudge)
                {
                    var dpLabel = dp switch
                    {
                        0 => "overnight",
                        1 => "morning",
                        2 => "afternoon",
                        _ => "evening"
                    };
                    NoteLearningChange(
                        "Wait time",
                        $"Added extra patience for {dpLabel} breaks",
                        $"You came back soon after a sleep or cancelled a countdown, so WakeGuard will wait slightly longer during {dpLabel} hours.",
                        eventAtUtc);
                }
            }
        }
        else
        {
            _state.AdaptiveLambdaOffsetByDaypart[dp] = Math.Clamp(current + 0.003, -0.10, 0.025);
        }
        if (_state.LastLambdaUpdatedUtc == default || eventAtUtc > _state.LastLambdaUpdatedUtc)
        {
            _state.LastLambdaUpdatedUtc = eventAtUtc;
        }
        _state.LastSavedUtc = eventAtUtc;
    }

    private void DecayLambdaOffsetsIfNeeded(DateTimeOffset nowUtc)
    {
        if (_state.LastLambdaUpdatedUtc == default || nowUtc <= _state.LastLambdaUpdatedUtc)
        {
            return;
        }
        var days = (nowUtc - _state.LastLambdaUpdatedUtc).TotalDays;
        if (days <= 0.01)
        {
            return;
        }
        var decay = Math.Exp(-days / LambdaMemoryDays);
        for (var i = 0; i < 4; i++)
        {
            _state.AdaptiveLambdaOffsetByDaypart[i] *= decay;
        }
        _state.LastLambdaUpdatedUtc = nowUtc;
    }

    // ------------------------------------------------------------------------------------------------------------
    // 2. Ambient-app weight cap & unified posterior S(tau | context)
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Discounts high-share / high-entropy all-day ambient apps (e.g. always-open browsers, explorer)
    /// so they refine rather than overpower the 24h x 7d schedule posterior.
    /// </summary>
    public double GetAmbientAppDiscount(string? app, DateTimeOffset nowUtc)
    {
        var key = AppKey(app);
        if (key.Length == 0 || IsSelfProcess(key))
        {
            return 1.0;
        }
        if (string.Equals(key, "explorer", StringComparison.OrdinalIgnoreCase))
        {
            return 0.35;
        }

        _state.EnsureRoutinesNormalized();
        var isKnownAmbient = AmbientBrowserOrShellApps.Contains(key);
        if (!_state.AppHabits.TryGetValue(key, out var targetRec) || targetRec is null)
        {
            return isKnownAmbient ? 0.65 : 1.0;
        }

        static double DecayedRawCount(double[]? counts, DateTimeOffset lastUtc, DateTimeOffset now, double memoryDays)
        {
            if (counts is null || counts.Length == 0)
            {
                return 0.0;
            }
            var rawSum = 0.0;
            for (var i = 0; i < counts.Length; i++)
            {
                var c = counts[i];
                if (double.IsFinite(c) && c > 0.0)
                {
                    rawSum += c;
                }
            }
            if (rawSum <= 0.0)
            {
                return 0.0;
            }
            var decay = 1.0;
            if (lastUtc != default && now > lastUtc)
            {
                decay = Math.Exp(-(now - lastUtc).TotalDays / Math.Max(1.0, memoryDays));
            }
            return rawSum * decay;
        }

        var appN = DecayedRawCount(targetRec.AwayCounts, targetRec.LastUpdatedUtc, nowUtc, AppHabitMemoryDays);
        if (appN < 10.0)
        {
            return isKnownAmbient ? 0.65 : 1.0;
        }

        var totalN = appN;
        foreach (var (k, rec) in _state.AppHabits)
        {
            if (rec is null || IsSelfProcess(k) || string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) continue;
            totalN += DecayedRawCount(rec.AwayCounts, rec.LastUpdatedUtc, nowUtc, AppHabitMemoryDays);
        }

        if (totalN < 20.0)
        {
            return isKnownAmbient ? 0.65 : 1.0;
        }

        var appEntropy = 0.0;
        var targetCounts = targetRec.AwayCounts;
        if (targetCounts is not null && targetCounts.Length > 0)
        {
            var rawSum = 0.0;
            for (var i = 0; i < targetCounts.Length; i++)
            {
                var c = targetCounts[i];
                if (double.IsFinite(c) && c > 0.0) rawSum += c;
            }
            if (rawSum > 0.0)
            {
                var invSum = 1.0 / rawSum;
                var h = 0.0;
                var len = Math.Min(targetCounts.Length, AwayBuckets.Count);
                for (var i = 0; i < len; i++)
                {
                    var c = targetCounts[i];
                    if (double.IsFinite(c) && c > 0.0)
                    {
                        var p = c * invSum;
                        if (p > 1e-12) h -= p * Math.Log(p);
                    }
                }
                appEntropy = h / Math.Log(AwayBuckets.Count);
            }
        }

        var share = appN / Math.Max(20.0, totalN);
        var sharePenalty = 1.25 * Math.Max(0.0, share - 0.22);
        var entropyPenalty = appEntropy > 0.68 && share > 0.18 ? 0.25 * (appEntropy - 0.68) / 0.32 : 0.0;
        var ambientPenalty = isKnownAmbient ? 0.25 : 0.0;
        return Math.Clamp(1.0 - sharePenalty - entropyPenalty - ambientPenalty, 0.18, 1.0);
    }

    /// <summary>
    /// Builds one unified 22-bucket posterior break distribution combining Activity Empirical-Bayes,
    /// 24h x 7d Schedule + continuous presence tilt, ambient-capped App residual, and single-pass
    /// DepartureTransition / Locked survival scaling, evaluated via Expected-Regret stopping.
    /// </summary>
    public UnifiedAwayPosterior BuildUnifiedAwayPosterior(
        ActivityFlags activeActivities,
        DateTimeOffset absenceStartUtc,
        DepartureTransitionKind departureTransition,
        bool isSessionLocked,
        HeuristicSensitivity sensitivity,
        double sleepLookAheadMinutes,
        double displayLookAheadMinutes,
        double sleepMinMinutes,
        double sleepMaxMinutes,
        double displayMinMinutes,
        double displayMaxMinutes,
        string? app = null)
    {
        _state.EnsureRoutinesNormalized();
        var nb = AwayBuckets.Count;
        var scratch = new double[nb];
        Span<double> maxActSurv = stackalloc double[nb];
        Span<double> bestActDist = stackalloc double[nb];
        Span<double> flagDist = stackalloc double[nb];
        var anyFlag = false;
        var dominantActLabel = "Normal";
        var bestActPriorSleep = 0.0;
        var activeCount = 0;
        var maxLocalActN = 0.0;

        foreach (var flag in ActivityFlagsHelper.EnumerateActiveFlags(activeActivities))
        {
            if (isSessionLocked && flag == ActivityFlags.Locked)
            {
                // Locked handled explicitly below via AwayContext.Locked schedule
                continue;
            }
            activeCount++;
            var prior = ActivityPriors.Get(flag, _state.Archetype);
            var actN = 0.0;
            if (_state.ActivityAwayHabits.TryGetValue(FlagKey(flag), out var actRec) && actRec is not null)
            {
                actN = ReadDecayedDistribution(actRec.AwayCounts, actRec.LastUpdatedUtc, absenceStartUtc, ActivityAwayMemoryDays, scratch);
            }
            if (actN > maxLocalActN) maxLocalActN = actN;
            if (actN > 0.0)
            {
                var wAct = actN / (actN + prior.PriorStrengthN0);
                for (var i = 0; i < nb; i++)
                {
                    flagDist[i] = wAct * scratch[i] + (1.0 - wAct) * prior.PriorAwayDistribution[i];
                }
            }
            else
            {
                prior.PriorAwayDistribution.AsSpan(0, nb).CopyTo(flagDist);
            }
            NormalizeInPlace(flagDist);

            if (!anyFlag)
            {
                anyFlag = true;
                flagDist.CopyTo(bestActDist);
                for (var i = 0; i < nb; i++) maxActSurv[i] = Survival(flagDist, AwayBuckets.Upper(i));
                dominantActLabel = FlagKey(flag);
                bestActPriorSleep = prior.DefaultSleepWaitMinutes;
            }
            else
            {
                for (var i = 0; i < nb; i++)
                {
                    var s = Survival(flagDist, AwayBuckets.Upper(i));
                    if (s > maxActSurv[i]) maxActSurv[i] = s;
                }
                if (prior.DefaultSleepWaitMinutes > bestActPriorSleep)
                {
                    bestActPriorSleep = prior.DefaultSleepWaitMinutes;
                    dominantActLabel = FlagKey(flag);
                }
            }
        }

        if (!anyFlag)
        {
            var normalPrior = ActivityPriors.Get(isSessionLocked ? ActivityFlags.Locked : ActivityFlags.Normal, _state.Archetype);
            normalPrior.PriorAwayDistribution.AsSpan(0, nb).CopyTo(bestActDist);
            NormalizeInPlace(bestActDist);
            dominantActLabel = isSessionLocked ? nameof(ActivityFlags.Locked) : nameof(ActivityFlags.Normal);
        }
        else if (activeCount > 1)
        {
            // Convert monotonic survival envelope back into valid PMF
            var prevS = 1.0;
            for (var i = 0; i < nb; i++)
            {
                var curS = Math.Clamp(Math.Min(prevS, maxActSurv[i]), 0.0, 1.0);
                bestActDist[i] = Math.Max(0.0, prevS - curS);
                prevS = curS;
            }
            if (prevS > 0.0) bestActDist[nb - 1] += prevS;
            NormalizeInPlace(bestActDist);
        }

        // Combine in Dirichlet conjugate pseudo-count space: Activity + Schedule + ambient-capped App residual.
        var isProtective = (activeActivities & (ActivityFlags.Gaming | ActivityFlags.WatchingVideo | ActivityFlags.Call | ActivityFlags.Remote | ActivityFlags.Creating)) != 0;
        var n0Act = 6.0 + Math.Min(12.0, maxLocalActN);
        Span<double> alpha = stackalloc double[nb];
        for (var i = 0; i < nb; i++) alpha[i] = n0Act * bestActDist[i];

        // 2. 24h x 7d Schedule posterior pseudo-counts + continuous hourly routine tilt
        var localTimeN = 0.0;
        var nTimeEff = 0.0;
        var routineBand = LearnedRoutineBand.Learning;
        var routineObservedHours = 0.0;
        var routineMultiplier = 1.0;
        var contextLabel = dominantActLabel;
        var awayCtx = isSessionLocked
            ? AwayContext.Locked
            : (activeActivities & ActivityFlags.Gaming) != 0
                ? AwayContext.GameOpen
                : (activeActivities & (ActivityFlags.WatchingVideo | ActivityFlags.ListeningAudio)) != 0
                    ? AwayContext.Media
                    : AwayContext.Normal;

        if (!IsRoutineDriftGuardActive(absenceStartUtc))
        {
            var local = absenceStartUtc.ToLocalTime();
            var timeSnap = AwayDistribution(RoutineDay(local), local.Hour, awayCtx, app: null);
            localTimeN = Math.Max(timeSnap.LocalEpisodes, timeSnap.DayOfWeekLocalEpisodes);
            if (timeSnap.EffectiveEpisodes > 0 && timeSnap.Distribution.Length == nb && timeSnap.Distribution.Sum() > 0)
            {
                var timeWeightScale = isProtective ? 0.65 : 1.25;
                nTimeEff = timeWeightScale * Math.Max(localTimeN, 0.5 * Math.Min(24.0, timeSnap.EffectiveEpisodes));
                for (var i = 0; i < nb; i++)
                {
                    alpha[i] += nTimeEff * timeSnap.Distribution[i];
                }
                if (nTimeEff / (n0Act + nTimeEff) >= 0.30) contextLabel = timeSnap.Label;
            }

            var routine = EvaluateRoutine(absenceStartUtc);
            routineBand = routine.Band;
            routineObservedHours = routine.TotalObservedHours;
            routineMultiplier = routine.QuietTargetMultiplier;
        }

        // 3. Ambient-capped App Residual pseudo-counts
        var appKey = AppKey(app);
        var ambientDiscount = GetAmbientAppDiscount(appKey, absenceStartUtc);
        var nAppEff = 0.0;
        var wAppEff = 0.0;
        if (appKey.Length > 0 && !IsSelfProcess(appKey) && _state.AppHabits.TryGetValue(appKey, out var appRec) && appRec is not null)
        {
            var appN = ReadDecayedDistribution(appRec.AwayCounts, appRec.LastUpdatedUtc, absenceStartUtc, AppHabitMemoryDays, scratch);
            if (appN > 0)
            {
                var maxAppPseudo = (localTimeN >= 6.0 && ambientDiscount < 0.75)
                    ? 0.40 * Math.Max(2.0, nTimeEff)
                    : 0.45 * (n0Act + nTimeEff);
                nAppEff = Math.Min(maxAppPseudo, appN * ambientDiscount);
                wAppEff = nAppEff / (n0Act + nTimeEff + nAppEff);
                for (var i = 0; i < nb; i++)
                {
                    alpha[i] += nAppEff * scratch[i];
                }
                if (wAppEff >= 0.20) contextLabel = $"{contextLabel} ({appKey})";
            }
        }

        // Normalize Dirichlet posterior into probability distribution
        var dist = new double[nb];
        alpha.CopyTo(dist);
        NormalizeInPlace(dist);

        // Apply continuous hourly routine presence tilt (PeakActive beta>0 shifts mass to shorter breaks -> higher E[R] -> waits longer;
        // QuietOffHours beta<0 shifts mass to longer absences -> lower E[R] -> sleeps sooner).
        if (routineBand != LearnedRoutineBand.Learning)
        {
            var betaRoutine = Math.Clamp(Math.Log(Math.Clamp(routineMultiplier, 0.55, 1.65)), -0.50, 0.50);
            for (var i = 0; i < nb; i++)
            {
                var mid = Math.Sqrt(AwayBuckets.Lower(i) * AwayBuckets.Upper(i));
                var z = Math.Clamp(Math.Log(mid / 20.0) / Math.Log(4.0), -1.25, 1.25);
                dist[i] *= Math.Exp(-betaRoutine * z * 1.15);
            }
            NormalizeInPlace(dist);
        }

        // 4. Single-pass bimodal walk-away tail mixture (fades smoothly to 0 as empirical localTimeN matures)
        // plus mature CleanExit upward duration rescaling.
        var depMult = GetDepartureTransitionModifier(departureTransition, absenceStartUtc);
        var localScheduleTrust = localTimeN / (localTimeN + 6.0);
        var baseWalkAwayPrior = 0.35;
        var cleanWalkAwayBoost = (!isSessionLocked && departureTransition == DepartureTransitionKind.CleanExit && depMult < 0.999)
            ? (1.0 - depMult) * (0.10 / 0.35)
            : 0.0;
        var effWalkAway = (1.0 - localScheduleTrust) * Math.Clamp(baseWalkAwayPrior + cleanWalkAwayBoost, 0.0, 0.65);
        if (effWalkAway > 1e-4)
        {
            for (var i = 0; i < nb; i++) dist[i] *= (1.0 - effWalkAway);
            // Buckets 15, 16, 17 cover [180m, 450m)
            dist[15] += effWalkAway / 3.0;
            dist[16] += effWalkAway / 3.0;
            dist[17] += effWalkAway / 3.0;
            NormalizeInPlace(dist);
        }
        if (!isSessionLocked && departureTransition == DepartureTransitionKind.CleanExit && depMult < 0.999 && localScheduleTrust > 0.01)
        {
            var matureScale = 1.0 + localScheduleTrust * (1.0 / depMult - 1.0);
            dist = RescaleDistribution(dist, matureScale);
        }

        var sleepLambda = GetEffectiveSleepLambda(sensitivity, absenceStartUtc);
        var tauSleep = Math.Max(6.0, sleepLookAheadMinutes / 1.35);
        var tauDisplay = Math.Max(2.5, displayLookAheadMinutes / 1.15);

        var sleepTarget = SolveExpectedRegretStoppingTarget(dist, tauSleep, sleepLambda, sleepMinMinutes, sleepMaxMinutes);
        var displayCeiling = Math.Clamp(Math.Min(displayMaxMinutes, sleepTarget - 1.0), 1.0, Math.Max(1.0, displayMaxMinutes));
        var displayTarget = SolveExpectedRegretStoppingTarget(dist, tauDisplay, DefaultDisplayRegretLambda, Math.Min(displayMinMinutes, displayCeiling), displayCeiling);

        var nonLockedActivities = activeActivities & ~ActivityFlags.Locked;
        var routineEvidence = routineBand != LearnedRoutineBand.Learning ? Math.Min(5.0, routineObservedHours / 8.0) : 0.0;
        var actEvidence = nonLockedActivities != ActivityFlags.Normal ? Math.Max(2.2, maxLocalActN) : maxLocalActN;
        var depEvidence = (!isSessionLocked && departureTransition == DepartureTransitionKind.CleanExit) ? 5.0 : 0.0;
        var appEvidence = wAppEff * FullConfidenceAwayEpisodes;
        var confidence = Math.Clamp(
            (localTimeN + actEvidence + routineEvidence + depEvidence + appEvidence) / FullConfidenceAwayEpisodes,
            0.0,
            1.0);

        var summary = string.Create(
            CultureInfo.InvariantCulture,
            $"Unified posterior ({contextLabel}): E[R] <= {sleepLambda:0.00} -> wait {sleepTarget:0.#}m (display {displayTarget:0.#}m)");

        var plainSummary = BuildPlainEnglishPosteriorSummary(contextLabel, localTimeN, routineBand, sleepTarget, isSessionLocked, departureTransition);

        return new UnifiedAwayPosterior(
            dist,
            sleepTarget,
            displayTarget,
            sleepLambda,
            confidence,
            localTimeN,
            wAppEff,
            ambientDiscount,
            depMult,
            contextLabel,
            summary,
            plainSummary);
    }

    private static string BuildPlainEnglishPosteriorSummary(
        string contextLabel,
        double localTimeEpisodes,
        LearnedRoutineBand routineBand,
        double sleepTarget,
        bool isSessionLocked,
        DepartureTransitionKind departureTransition)
    {
        var waitText = $"{sleepTarget:0} min";
        if (isSessionLocked)
        {
            return localTimeEpisodes < 3.0
                ? $"PC is locked (still learning your locked breaks around {contextLabel}) — sleeping after {waitText}."
                : $"When you lock your PC around {contextLabel}, WakeGuard typically sleeps after {waitText}.";
        }
        if (localTimeEpisodes < 3.0)
        {
            var count = Math.Max(0, (int)Math.Round(localTimeEpisodes));
            return count == 0
                ? $"Still learning {contextLabel} (no breaks recorded yet) — using your usual pattern ({waitText} wait)."
                : $"Still learning {contextLabel} ({count} {(count == 1 ? "break" : "breaks")} recorded) — leaning on your usual pattern ({waitText} wait).";
        }
        if (routineBand == LearnedRoutineBand.PeakActive)
        {
            return $"Around {contextLabel}, you usually return quickly — WakeGuard is being extra patient ({waitText} wait).";
        }
        if (routineBand == LearnedRoutineBand.QuietOffHours)
        {
            return $"Around {contextLabel}, you're usually away for a long stretch — sleeping sooner ({waitText} wait).";
        }
        if (departureTransition == DepartureTransitionKind.CleanExit)
        {
            return $"You stepped away after wrapping up around {contextLabel} — aiming to sleep after {waitText}.";
        }
        return $"Based on your usual breaks around {contextLabel}, aiming to sleep after {waitText}.";
    }

    /// <summary>Plain-English label for a Windows power-request caller class and subsystem.</summary>
    public static string DescribeWakelockCallerClassPlain(CallerType callerClass, string? callerName, string? reason = null)
    {
        var name = callerName ?? string.Empty;
        var why = reason ?? string.Empty;
        return callerClass switch
        {
            CallerType.Service => "Windows service",
            CallerType.Driver when IsGenericSharedWakelockCaller(callerClass, name) => "Windows kernel component",
            CallerType.Driver when name.Contains("audio", StringComparison.OrdinalIgnoreCase)
                                   || name.Contains("sonar", StringComparison.OrdinalIgnoreCase)
                                   || name.Contains("mic", StringComparison.OrdinalIgnoreCase)
                                   || name.Contains("realtek", StringComparison.OrdinalIgnoreCase)
                                   || name.Contains("sound", StringComparison.OrdinalIgnoreCase)
                                   || why.Contains("audio", StringComparison.OrdinalIgnoreCase) => "audio driver",
            CallerType.Driver when name.Contains("srvnet", StringComparison.OrdinalIgnoreCase)
                                   || name.Contains("smb", StringComparison.OrdinalIgnoreCase)
                                   || name.Contains("network", StringComparison.OrdinalIgnoreCase) => "network file-share driver",
            CallerType.Driver => "device driver",
            _ => "app"
        };
    }

    /// <summary>Plain-English description of what a Windows power request is trying to keep awake.</summary>
    public static string DescribeWakelockRequestScopePlain(PowerRequestTypeFlags flags)
    {
        if ((flags & PowerRequestTypeFlags.System) != 0 && (flags & PowerRequestTypeFlags.Display) != 0)
            return "keeping the PC and screen awake";
        if ((flags & PowerRequestTypeFlags.AwayMode) != 0)
            return "keeping the PC running in the background";
        if ((flags & PowerRequestTypeFlags.System) != 0)
            return "keeping the PC awake";
        if ((flags & PowerRequestTypeFlags.Execution) != 0)
            return "reporting ongoing background work";
        if ((flags & PowerRequestTypeFlags.Display) != 0 || (flags & PowerRequestTypeFlags.ActiveLockScreen) != 0)
            return "keeping only the screen on";
        return "holding a power lock";
    }

    /// <summary>Plain-English track record of a caller's uncorroborated holds (zero alpha/beta/p_trust jargon).</summary>
    public string DescribeWakelockTrackRecordPlain(
        CallerType callerClass,
        string callerKey,
        WakelockRequestScope scope,
        DateTimeOffset nowUtc)
    {
        var rec = GetWakelockPosterior(callerClass, callerKey, scope);
        if (rec is null)
        {
            return "new request being observed";
        }
        if (rec.AutoIgnoreSuppressedByUndo)
        {
            return "you chose to keep respecting this lock";
        }
        if (rec.RegretCount > 0 && rec.LastUserRevertUtc is { } rev && nowUtc - rev <= TimeSpan.FromDays(14))
        {
            return "you recently reverted an ignore for this lock, so WakeGuard is being extra patient";
        }
        var totalEvidence = Math.Max(0.0, (rec.Alpha - WakelockPosteriorRecord.PriorAlpha) + (rec.Beta - WakelockPosteriorRecord.PriorBeta));
        if (totalEvidence < 0.75)
        {
            return "still learning whether this lock tends to stay silent";
        }
        var pTrustRaw = rec.Alpha / Math.Max(1e-6, rec.Alpha + rec.Beta);
        if (pTrustRaw >= 0.70)
        {
            return "usually resumes real work after short pauses";
        }
        if (pTrustRaw <= 0.30)
        {
            var n = Math.Max(1, rec.UncorroboratedOverrideCount);
            return n == 1
                ? "has stayed silent on a previous hold"
                : $"has stayed silent on {n} previous holds";
        }
        return "mixed track record so far";
    }

    /// <summary>
    /// Computes conditional expected regret E[R(T - t) | T > t] for kernel R(Delta) = exp(-Delta / tau)
    /// using 4-point midpoint quadrature in log-time across surviving histogram buckets.
    /// </summary>
    public static double ComputeExpectedRegret(double[] dist, double elapsedMinutes, double horizonTauMinutes)
    {
        var t = double.IsFinite(elapsedMinutes) ? Math.Max(0.0, elapsedMinutes) : 0.0;
        var tau = double.IsFinite(horizonTauMinutes) ? Math.Max(0.5, horizonTauMinutes) : 0.5;
        var invTau = 1.0 / tau;
        var lnT = t > 0.0 ? Math.Log(t) : double.NegativeInfinity;
        var nb = Math.Min(dist.Length, AwayBuckets.Count);
        var survivalTotal = 0.0;
        var numerator = 0.0;
        for (var i = 0; i < nb; i++)
        {
            var p = dist[i];
            if (p <= 0.0) continue;
            var hi = AwayBuckets.Upper(i);
            if (hi <= t) continue;
            var lo = AwayBuckets.Lower(i);
            double frac;
            double avgR = 0.0;
            if (t <= lo)
            {
                frac = 1.0;
                for (var q = 0; q < 4; q++)
                {
                    var u = AwayBuckets.FullBucketQuadPoint(i, q);
                    avgR += Math.Exp(-(u - t) * invTau);
                }
            }
            else
            {
                var lnA = lnT;
                var lnB = AwayBuckets.LogUpper(i);
                frac = (lnB - lnA) * AwayBuckets.InvLogWidth(i);
                var dLn = (lnB - lnA) * 0.25;
                for (var q = 0; q < 4; q++)
                {
                    var u = Math.Exp(lnA + (q + 0.5) * dLn);
                    avgR += Math.Exp(-(u - t) * invTau);
                }
            }
            var pSurv = p * frac;
            if (pSurv <= 0.0) continue;
            avgR *= 0.25;

            survivalTotal += pSurv;
            numerator += pSurv * avgR;
        }
        return survivalTotal <= 1e-9 ? 0.0 : Math.Clamp(numerator / survivalTotal, 0.0, 1.0);
    }

    public static double SolveExpectedRegretStoppingTarget(
        double[] dist,
        double horizonTauMinutes,
        double lambda,
        double minMinutes,
        double maxMinutes)
    {
        var safeMin = double.IsFinite(minMinutes) ? minMinutes : 0.5;
        var safeMax = double.IsFinite(maxMinutes) ? Math.Min(maxMinutes, AwayBuckets.MaxRecordedMinutes * 2.0) : AwayBuckets.MaxRecordedMinutes;
        var lo = Math.Clamp(safeMin, 0.5, AwayBuckets.MaxRecordedMinutes * 2.0);
        var hi = Math.Max(lo, safeMax);
        // Horizon-safe stopping: earliest t in [lo, hi] such that E[R] <= lambda holds for all s in [t, hi],
        // so WakeGuard never sleeps right before an upcoming return peak.
        var maxSteps = (int)Math.Floor((hi - lo) / 0.25 + 1e-9);
        for (var k = maxSteps; k >= 0; k--)
        {
            var s = lo + k * 0.25;
            if (s > hi) continue;
            if (ComputeExpectedRegret(dist, s, horizonTauMinutes) > lambda)
            {
                return Math.Min(hi, s + 0.25);
            }
        }
        return lo;
    }

    public static double EstimatePosteriorMedianRemaining(double[] dist, double awaySoFarMinutes)
    {
        var soFar = Math.Max(AwayBuckets.Edges[0], awaySoFarMinutes);
        var sNow = Survival(dist, soFar);
        if (sNow <= 1e-6)
        {
            return 0.0;
        }
        for (var m = 1.0; soFar + m <= AwayBuckets.MaxRecordedMinutes; m *= 1.05)
        {
            if (Survival(dist, soFar + m) / sNow <= 0.5)
            {
                return m;
            }
        }
        return Math.Max(0.0, AwayBuckets.MaxRecordedMinutes - soFar);
    }

    private static double[] RescaleDistribution(double[] dist, double scale)
    {
        var nb = dist.Length;
        var s = Math.Clamp(scale, 0.25, 2.0);
        var res = new double[nb];
        var prev = 1.0;
        for (var i = 0; i < nb; i++)
        {
            var cur = Math.Clamp(Math.Min(prev, Survival(dist, AwayBuckets.Upper(i) / s)), 0.0, 1.0);
            res[i] = Math.Max(0.0, prev - cur);
            prev = cur;
        }
        if (prev > 0.0) res[nb - 1] += prev;
        NormalizeInPlace(res);
        return res;
    }

    private static void NormalizeInPlace(Span<double> arr)
    {
        var sum = 0.0;
        for (var i = 0; i < arr.Length; i++)
        {
            if (double.IsFinite(arr[i]) && arr[i] > 0) sum += arr[i];
            else arr[i] = 0.0;
        }
        if (sum <= 0.0)
        {
            var uni = 1.0 / Math.Max(1, arr.Length);
            for (var i = 0; i < arr.Length; i++) arr[i] = uni;
            return;
        }
        var inv = 1.0 / sum;
        for (var i = 0; i < arr.Length; i++) arr[i] *= inv;
    }

    // ------------------------------------------------------------------------------------------------------------
    // 3. Universal Adaptive Bayesian Wakelock Scoring: Score = p_trust(caller, scope) * S_caller(t_silent)
    // ------------------------------------------------------------------------------------------------------------

    public static string BuildWakelockPosteriorKey(CallerType callerClass, string callerKey, WakelockRequestScope scope) =>
        $"{callerClass.ToPowerCfgToken()}:{(callerKey ?? string.Empty).Trim()}:{scope}";

    public static bool IsGenericSharedWakelockCaller(CallerType callerClass, string? callerName)
    {
        if (callerClass != CallerType.Driver)
        {
            return false;
        }
        var trimmed = callerName?.Trim() ?? string.Empty;
        return trimmed.Length == 0 || string.Equals(trimmed, LegacyKernelCallerName, StringComparison.OrdinalIgnoreCase);
    }

    public WakelockPosteriorRecord? GetWakelockPosterior(CallerType callerClass, string callerKey, WakelockRequestScope scope)
    {
        _state.EnsureRoutinesNormalized();
        var key = BuildWakelockPosteriorKey(callerClass, callerKey, scope);
        return _state.WakelockPosteriors.TryGetValue(key, out var rec) ? rec : null;
    }

    private WakelockPosteriorRecord EnsureWakelockPosterior(
        ExternalRequestInfo req,
        string callerKey,
        WakelockRequestScope scope,
        DateTimeOffset nowUtc)
    {
        _state.EnsureRoutinesNormalized();
        var key = BuildWakelockPosteriorKey(req.CallerType, callerKey, scope);
        if (!_state.WakelockPosteriors.TryGetValue(key, out var rec))
        {
            rec = new WakelockPosteriorRecord
            {
                CallerKey = callerKey,
                CallerName = req.CallerName,
                CallerClass = req.CallerType,
                Scope = scope,
                Alpha = WakelockPosteriorRecord.PriorAlpha,
                Beta = WakelockPosteriorRecord.PriorBeta,
                LastUpdatedUtc = nowUtc
            };
            _state.WakelockPosteriors[key] = rec;
        }
        else
        {
            ApplyWakelockDecay(rec, nowUtc);
        }
        return rec;
    }

    private static void ApplyWakelockDecay(WakelockPosteriorRecord rec, DateTimeOffset nowUtc)
    {
        if (rec.LastUpdatedUtc == default || nowUtc <= rec.LastUpdatedUtc)
        {
            return;
        }
        var days = (nowUtc - rec.LastUpdatedUtc).TotalDays;
        if (days <= 0.001)
        {
            return;
        }
        var memDays = IsGenericSharedWakelockCaller(rec.CallerClass, rec.CallerName)
            ? WakelockGenericBucketMemoryDays
            : WakelockSpecificMemoryDays;
        var decay = Math.Exp(-days / memDays);
        rec.Alpha = WakelockPosteriorRecord.PriorAlpha + (rec.Alpha - WakelockPosteriorRecord.PriorAlpha) * decay;
        rec.Beta = WakelockPosteriorRecord.PriorBeta + (rec.Beta - WakelockPosteriorRecord.PriorBeta) * decay;
        if (rec.SilentGapCounts is not null)
        {
            for (var i = 0; i < rec.SilentGapCounts.Length; i++)
            {
                rec.SilentGapCounts[i] *= decay;
            }
        }
        rec.LastUpdatedUtc = nowUtc;
    }

    public void SeedWakelockPosteriorFromLegacyHistory(
        ExternalRequestInfo req,
        string callerKey,
        WakelockRequestScope scope,
        int stuckVerdicts,
        int userReverts,
        DateTimeOffset nowUtc,
        DateTimeOffset? lastUserRevertUtc = null)
    {
        if (stuckVerdicts <= 0 && userReverts <= 0)
        {
            return;
        }
        var rec = EnsureWakelockPosterior(req, callerKey, scope, nowUtc);
        if (rec.LegacyHistorySeeded)
        {
            return;
        }
        rec.LegacyHistorySeeded = true;
        if (userReverts > 0)
        {
            rec.Alpha += 2.5 * userReverts;
            if (lastUserRevertUtc is { } rev)
            {
                rec.LastUserRevertUtc = rev;
            }
        }
        if (stuckVerdicts > 0)
        {
            rec.Beta += 1.95 * stuckVerdicts;
        }
        rec.LastUpdatedUtc = nowUtc;
    }

    public WakelockScoreEvaluation EvaluateWakelockScore(
        ExternalRequestInfo req,
        string callerKey,
        WakelockRequestScope scope,
        double silentMinutes,
        double priorHorizonMinutes,
        int idleRenewals,
        double cumulativeSilentMinutes,
        DateTimeOffset nowUtc)
    {
        _state.EnsureRoutinesNormalized();
        var key = BuildWakelockPosteriorKey(req.CallerType, callerKey, scope);
        double alpha = WakelockPosteriorRecord.PriorAlpha;
        double beta = WakelockPosteriorRecord.PriorBeta;
        double[]? gapCounts = null;
        bool suppressedByUndo = false;
        double decay = 1.0;

        if (_state.WakelockPosteriors.TryGetValue(key, out var rec))
        {
            suppressedByUndo = rec.AutoIgnoreSuppressedByUndo;
            if (rec.LastUpdatedUtc != default && nowUtc > rec.LastUpdatedUtc)
            {
                var memDays = IsGenericSharedWakelockCaller(rec.CallerClass, rec.CallerName)
                    ? WakelockGenericBucketMemoryDays
                    : WakelockSpecificMemoryDays;
                decay = Math.Exp(-(nowUtc - rec.LastUpdatedUtc).TotalDays / memDays);
            }
            alpha = WakelockPosteriorRecord.PriorAlpha + (rec.Alpha - WakelockPosteriorRecord.PriorAlpha) * decay;
            beta = WakelockPosteriorRecord.PriorBeta + (rec.Beta - WakelockPosteriorRecord.PriorBeta) * decay;
            gapCounts = rec.SilentGapCounts;
        }

        var pTrustRaw = alpha / Math.Max(1e-6, alpha + beta);
        // Zero-floor mapping: neutral (1.5, 1.5) -> 0.50; chronic silent offenders (pTrustRaw <= 0.15) -> 0.00;
        // high-trust disciplined callers (pTrustRaw >= 0.85) -> 1.00.
        var pTrust = suppressedByUndo
            ? Math.Max(0.60, pTrustRaw)
            : Math.Clamp((pTrustRaw - 0.15) / 0.70, 0.0, 1.0);

        silentMinutes = double.IsFinite(silentMinutes) ? Math.Max(0.0, silentMinutes) : 0.0;
        priorHorizonMinutes = double.IsFinite(priorHorizonMinutes) && priorHorizonMinutes > 0.0 ? priorHorizonMinutes : 30.0;
        var effHorizon = Math.Clamp(priorHorizonMinutes, 2.0, 240.0);
        if (idleRenewals >= 3 && cumulativeSilentMinutes >= 15.0)
        {
            effHorizon = Math.Min(effHorizon, 12.0);
        }
        // Closed-form survival inversion when the user recently vouched for this caller (Undo):
        // guarantees pTrust * S_0(t) crosses WakelockHoldScoreThreshold at exact 2.0 * effHorizon.
        var userVouched = rec?.LastUserRevertUtc is { } revUtc
            && nowUtc >= revUtc
            && (nowUtc - revUtc) <= TimeSpan.FromDays(14);
        if (userVouched && pTrust > WakelockHoldScoreThreshold)
        {
            var crossFactor = WakelockPriorHorizonShapeScale * Math.Pow(Math.Max(0.01, pTrust / WakelockHoldScoreThreshold - 1.0), 0.25);
            effHorizon = Math.Min(240.0, (2.0 * effHorizon) / Math.Max(0.25, crossFactor));
        }

        var gapN = 0.0;
        var rawGapSum = 0.0;
        if (gapCounts is not null)
        {
            for (var i = 0; i < gapCounts.Length; i++)
            {
                var g = gapCounts[i];
                if (double.IsFinite(g) && g > 0.0)
                {
                    rawGapSum += g;
                }
            }
            gapN = rawGapSum * decay;
        }
        var invRawGapSum = rawGapSum > 0.0 ? 1.0 / rawGapSum : 0.0;
        var wGap = gapN > 0.0 ? gapN / (gapN + 4.0) : 0.0;
        var invScale = 1.0 / Math.Max(0.5, effHorizon * WakelockPriorHorizonShapeScale);
        var gapLen = gapCounts is not null ? Math.Min(WakelockGapBuckets.Count, gapCounts.Length) : 0;

        double SurvivalAt(double tMin)
        {
            var t = Math.Max(0.0, tMin);
            var ratio = t * invScale;
            var r2 = ratio * ratio;
            var s0 = 1.0 / (1.0 + r2 * r2);
            if (gapN <= 0.0 || gapCounts is null || rawGapSum <= 0.0)
            {
                return s0;
            }
            var empSurv = 0.0;
            for (var i = 0; i < gapLen; i++)
            {
                var g = gapCounts[i];
                if (double.IsFinite(g) && g > 0.0)
                {
                    empSurv += (g * invRawGapSum) * WakelockGapBuckets.FractionAbove(i, t);
                }
            }
            return Math.Clamp(wGap * empSurv + (1.0 - wGap) * s0, 0.0, 1.0);
        }

        var survival = SurvivalAt(silentMinutes);
        var score = Math.Clamp(pTrust * survival, 0.0, 1.0);
        var isAutoIgnoredAtZero = pTrust < WakelockHoldScoreThreshold;

        var remMin = 0.0;
        if (score >= WakelockHoldScoreThreshold)
        {
            // SurvivalAt is monotonically non-increasing in t; binary-search k in [1, 960] (d = k * 0.25)
            // for the smallest k where pTrust * SurvivalAt(silentMinutes + d) < threshold.
            const int maxK = 960;
            if (pTrust * SurvivalAt(silentMinutes + maxK * 0.25) >= WakelockHoldScoreThreshold)
            {
                remMin = maxK * 0.25;
            }
            else
            {
                var loK = 1;
                var hiK = maxK;
                while (loK < hiK)
                {
                    var midK = loK + ((hiK - loK) >> 1);
                    if (pTrust * SurvivalAt(silentMinutes + midK * 0.25) < WakelockHoldScoreThreshold)
                    {
                        hiK = midK;
                    }
                    else
                    {
                        loK = midK + 1;
                    }
                }
                remMin = loK * 0.25;
            }
        }

        return new WakelockScoreEvaluation(score, pTrust, survival, remMin, isAutoIgnoredAtZero, effHorizon);
    }

    public void RecordWakelockWorkResumedAfterSilentGap(
        ExternalRequestInfo req,
        string callerKey,
        WakelockRequestScope scope,
        double silentGapMinutes,
        DateTimeOffset nowUtc)
    {
        if (!double.IsFinite(silentGapMinutes) || silentGapMinutes is < 0.25 or > 120.0)
        {
            return;
        }
        var rec = EnsureWakelockPosterior(req, callerKey, scope, nowUtc);
        var bucket = WakelockGapBuckets.IndexOf(silentGapMinutes);
        if (bucket >= 0 && bucket < rec.SilentGapCounts.Length)
        {
            rec.SilentGapCounts[bucket] += 1.0;
        }
        rec.Alpha += 0.45;
        rec.LastUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
    }

    public void RecordWakelockStuckVerdict(
        ExternalRequestInfo req,
        string callerKey,
        WakelockRequestScope scope,
        DateTimeOffset nowUtc)
    {
        var rec = EnsureWakelockPosterior(req, callerKey, scope, nowUtc);
        rec.Beta = Math.Min(20.0, rec.Beta + 1.95);
        rec.LastStuckVerdictUtc = nowUtc;
        rec.LastUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
    }

    public void RecordWakelockUserRevert(
        ExternalRequestInfo req,
        string callerKey,
        WakelockRequestScope scope,
        DateTimeOffset nowUtc)
    {
        var rec = EnsureWakelockPosterior(req, callerKey, scope, nowUtc);
        rec.Beta = WakelockPosteriorRecord.PriorBeta;
        rec.Alpha = Math.Max(rec.Alpha, 3.0);
        rec.LastUserRevertUtc = nowUtc;
        rec.RegretCount++;
        rec.AutoIgnoreAdjustmentEmitted = false;
        rec.LastUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
    }

    public void RecordWakelockSilentOverrideClean(
        ExternalRequestInfo req,
        string callerKey,
        WakelockRequestScope scope,
        DateTimeOffset nowUtc)
    {
        var rec = EnsureWakelockPosterior(req, callerKey, scope, nowUtc);
        if (rec.AutoIgnoreSuppressedByUndo)
        {
            return;
        }
        var beforeSnapshot = CopyWakelockPosterior(rec);
        var alreadyCounted = rec.LastStuckVerdictUtc is { } sv && (nowUtc - sv).Duration() <= TimeSpan.FromHours(2);
        rec.Beta = Math.Min(20.0, rec.Beta + (alreadyCounted ? 0.25 : 1.95));
        rec.UncorroboratedOverrideCount++;
        rec.LastUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;

        var evalAtZero = EvaluateWakelockScore(req, callerKey, scope, 0.0, 45.0, 0, 0.0, nowUtc);
        if (evalAtZero.IsAutoIgnoredAtZero && !rec.AutoIgnoreAdjustmentEmitted)
        {
            rec.AutoIgnoreAdjustmentEmitted = true;
            var posteriorKey = BuildWakelockPosteriorKey(req.CallerType, callerKey, scope);
            var scopeText = scope == WakelockRequestScope.DisplayOnly ? "display lock" : "wakelock";
            NoteLearned(new LearnedAdjustment
            {
                AtUtc = nowUtc,
                Kind = LearnedAdjustmentKind.WakelockAutoIgnore,
                Subject = posteriorKey,
                WakelockCanonicalKey = callerKey,
                BeforeWakelockPosterior = beforeSnapshot,
                Description = $"Automatically ignored {req.CallerName}'s {scopeText} after {rec.UncorroboratedOverrideCount} silent holds with zero objections"
            });
        }
    }

    public void RecordWakelockRegret(
        ExternalRequestInfo req,
        string callerKey,
        WakelockRequestScope scope,
        double regretWeight,
        DateTimeOffset nowUtc)
    {
        var rec = EnsureWakelockPosterior(req, callerKey, scope, nowUtc);
        var recoveryMult = IsGenericSharedWakelockCaller(req.CallerType, req.CallerName) ? 1.5 : 1.0;
        var safeWeight = double.IsFinite(regretWeight) ? regretWeight : 1.0;
        rec.Alpha += 4.0 * recoveryMult * Math.Clamp(safeWeight, 0.2, 1.0);
        rec.Beta = Math.Max(WakelockPosteriorRecord.PriorBeta, rec.Beta * 0.60);
        rec.RegretCount++;
        rec.AutoIgnoreAdjustmentEmitted = false;
        rec.LastUpdatedUtc = nowUtc;
        _state.LastSavedUtc = nowUtc;
    }

    private static WakelockPosteriorRecord CopyWakelockPosterior(WakelockPosteriorRecord src) => new()
    {
        CallerKey = src.CallerKey,
        CallerName = src.CallerName,
        CallerClass = src.CallerClass,
        Scope = src.Scope,
        Alpha = src.Alpha,
        Beta = src.Beta,
        SilentGapCounts = src.SilentGapCounts is { Length: > 0 } arr ? (double[])arr.Clone() : new double[WakelockGapBuckets.Count],
        UncorroboratedOverrideCount = src.UncorroboratedOverrideCount,
        RegretCount = src.RegretCount,
        AutoIgnoreSuppressedByUndo = src.AutoIgnoreSuppressedByUndo,
        AutoIgnoreAdjustmentEmitted = src.AutoIgnoreAdjustmentEmitted,
        LegacyHistorySeeded = src.LegacyHistorySeeded,
        LastUserRevertUtc = src.LastUserRevertUtc,
        LastStuckVerdictUtc = src.LastStuckVerdictUtc,
        LastUpdatedUtc = src.LastUpdatedUtc
    };
}
