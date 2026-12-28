using System.Text.Json;
using System.Text.Json.Serialization;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;
using WakeGuard.Core.Storage;
using Xunit.Abstractions;

namespace WakeGuard.Tests;

public sealed class LiveDecisionLogReplayDiagnosticTests(ITestOutputHelper output)
{
    private const string DecisionLogDir = @"C:\ProgramData\WakeGuard\decision-log";
    private const string ProfilePath = @"C:\ProgramData\WakeGuard\Profiles\S-1-5-21-1260640322-3659539251-2453261739-1001\learned-profile.json";
    private static readonly JsonSerializerOptions ProfileJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void CaptureLiveDecisionLogReplay()
    {
        var outputPath = Environment.GetEnvironmentVariable("WAKEGUARD_REPLAY_OUTPUT");
        if (string.IsNullOrWhiteSpace(outputPath) || !Directory.Exists(DecisionLogDir))
        {
            return;
        }

        var entries = DecisionLog.Read(DecisionLogDir)
            .OrderBy(e => e.AtUtc)
            .ToList();

        var maxUtcRaw = Environment.GetEnvironmentVariable("WAKEGUARD_REPLAY_MAX_UTC");
        if (!string.IsNullOrWhiteSpace(maxUtcRaw) && DateTimeOffset.TryParse(maxUtcRaw, out var maxUtc))
        {
            entries = entries.Where(e => e.AtUtc <= maxUtc).ToList();
        }

        var cfg = new HeuristicConfig
        {
            Sensitivity = HeuristicSensitivity.Balanced,
            SleepAction = PowerCompletionAction.Sleep,
            PreSleepWarningSeconds = 30,
            FollowWindowsTimers = false,
            EnableAdaptiveRoutineLearning = true,
            EnableGpuSignal = true,
            EnableDiskIoSignal = true,
            EnableGameDetection = true,
            RespectActiveRdpSession = true,
            EndMediaLeftPlaying = true,
            EnableLidClosedHotBagGuard = true,
            AllowDisplayOffDuringBackgroundWork = true,
            TurnOffDisplaysBeforeSleep = true
        };

        var maskedEntries = MaskPhantomExplorerCopies(entries);

        var cold = RunDetailed(entries, cfg, null, "cold");
        var coldMasked = RunDetailed(maskedEntries, cfg, null, "cold_explorer_masked");

        HeuristicBaselineState? seededState = null;
        if (File.Exists(ProfilePath))
        {
            var raw = File.ReadAllText(ProfilePath);
            seededState = JsonSerializer.Deserialize<HeuristicBaselineState>(raw, ProfileJsonOptions);
            if (seededState is not null)
            {
                seededState = LearnedProfileMigrator.MigrateToCurrent(
                    seededState,
                    entries.FirstOrDefault()?.AtUtc ?? DateTimeOffset.UtcNow);
            }
        }

        var seeded = seededState is not null ? RunDetailed(entries, cfg, seededState, "seeded") : null;
        var seededMasked = seededState is not null ? RunDetailed(maskedEntries, cfg, seededState, "seeded_explorer_masked") : null;

        var liveStats = AnalyzeLiveEntries(entries);

        var payload = new
        {
            CapturedUtc = DateTimeOffset.UtcNow,
            Stage = Environment.GetEnvironmentVariable("WAKEGUARD_REPLAY_STAGE") ?? "unknown",
            EntryCount = entries.Count,
            FirstEntryUtc = entries.FirstOrDefault()?.AtUtc,
            MaxEntryUtc = entries.LastOrDefault()?.AtUtc,
            Live = liveStats,
            Cold = cold,
            ColdExplorerMasked = coldMasked,
            Seeded = seeded,
            SeededExplorerMasked = seededMasked
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllText(outputPath, json);
        output.WriteLine(json);
    }

    private static List<DecisionLogEntry> MaskPhantomExplorerCopies(IReadOnlyList<DecisionLogEntry> entries)
    {
        var masked = new List<DecisionLogEntry>(entries.Count);
        foreach (var e in entries)
        {
            if (e.Snapshot is { SafeIoHold.HasActiveExplorerFileCopy: true } snap && snap.DiskIoMBps < 1.0)
            {
                masked.Add(e with
                {
                    Snapshot = snap with
                    {
                        SafeIoHold = snap.SafeIoHold with { HasActiveExplorerFileCopy = false }
                    }
                });
            }
            else
            {
                masked.Add(e);
            }
        }
        return masked;
    }

    private static object AnalyzeLiveEntries(IReadOnlyList<DecisionLogEntry> entries)
    {
        int ticks = 0, awayTicks = 0, explorerCopyHold = 0, backgroundWork = 0, wakelockHold = 0, ghostWakeFast = 0, postJobSnap = 0;
        int wowUnfocusedGpuTicks = 0, sleeps = 0, wakes = 0, cancels = 0;
        foreach (var e in entries)
        {
            if (e.Kind == DecisionLogEntry.Sleep) { sleeps++; continue; }
            if (e.Kind == DecisionLogEntry.Wake) { wakes++; continue; }
            if (e.Kind == DecisionLogEntry.Cancel) { cancels++; continue; }
            if (e.Snapshot is null) continue;
            ticks++;
            if (e.Snapshot.RawLastInputIdle >= TimeSpan.FromMinutes(10)) awayTicks++;
            if (e.Snapshot.TopGpuProcessName?.Equals("Wow", StringComparison.OrdinalIgnoreCase) == true
                && e.Snapshot.ForegroundAppName?.Equals("Wow", StringComparison.OrdinalIgnoreCase) != true
                && Math.Max(e.Snapshot.Gpu3DPercent, e.Snapshot.GpuUsagePercent) >= 20)
            {
                wowUnfocusedGpuTicks++;
            }
            var reason = e.Decision?.DecisionReason ?? string.Empty;
            if (reason.Contains("Explorer file copy", StringComparison.OrdinalIgnoreCase)) explorerCopyHold++;
            if (e.Decision?.Phase == HeuristicPhase.BackgroundWork) backgroundWork++;
            if (reason.Contains("Wakelock", StringComparison.OrdinalIgnoreCase)) wakelockHold++;
            if (reason.Contains("Ghost wake", StringComparison.OrdinalIgnoreCase)) ghostWakeFast++;
            if (reason.Contains("Post-job snap", StringComparison.OrdinalIgnoreCase)) postJobSnap++;
        }
        return new
        {
            Ticks = ticks,
            AwayTicks = awayTicks,
            RecordedSleeps = sleeps,
            RecordedWakes = wakes,
            RecordedCancels = cancels,
            ExplorerCopyHoldTicks = explorerCopyHold,
            BackgroundWorkTicks = backgroundWork,
            WakelockHoldTicks = wakelockHold,
            GhostWakeFastSleepTicks = ghostWakeFast,
            PostJobSnapTicks = postJobSnap,
            WowUnfocusedGpuTicks = wowUnfocusedGpuTicks
        };
    }

    private static object RunDetailed(
        IReadOnlyList<DecisionLogEntry> entries,
        HeuristicConfig cfg,
        HeuristicBaselineState? initialState,
        string label)
    {
        HeuristicBaselineState? cloned = null;
        if (initialState is not null)
        {
            var raw = JsonSerializer.Serialize(initialState, ProfileJsonOptions);
            cloned = JsonSerializer.Deserialize<HeuristicBaselineState>(raw, ProfileJsonOptions);
        }

        var report = DecisionReplay.Run(entries, cfg, cloned, isModernStandbyS0ix: false);
        var traces = report.DecisionReasons ?? [];
        var explorerCopyTraces = traces.Count(t => t.DecisionReason.Contains("Explorer file copy", StringComparison.OrdinalIgnoreCase));
        var wowBgWorkTraces = traces.Count(t => t.DecisionReason.Contains("Wow", StringComparison.OrdinalIgnoreCase) && t.Phase == HeuristicPhase.BackgroundWork);
        var wowFallbackTraces = traces.Count(t => t.DecisionReason.Contains("Wow", StringComparison.OrdinalIgnoreCase) && t.DecisionReason.Contains("fallback", StringComparison.OrdinalIgnoreCase));
        var wakelockHoldTraces = traces.Count(t => t.DecisionReason.Contains("Wakelock", StringComparison.OrdinalIgnoreCase));
        var ghostWakeTraces = traces.Count(t => t.DecisionReason.Contains("Ghost wake", StringComparison.OrdinalIgnoreCase));
        var postJobSnapTraces = traces.Count(t => t.DecisionReason.Contains("Post-job snap", StringComparison.OrdinalIgnoreCase));

        var final = report.FinalBaselineState;
        double gpuWorkP50 = 0, gpuWorkMin = 0, normalAway = 0, mediaAway = 0, gameAway = 0, lockedAway = 0;
        var recurringJobs = new List<string>();
        if (final is not null)
        {
            if (final.Signals.TryGetValue(HeuristicBaselineTracker.KeyGpu, out var gpuRec))
            {
                gpuWorkP50 = Math.Round(gpuRec.WorkP50, 2);
                gpuWorkMin = Math.Round(gpuRec.WorkSampleMinutes, 2);
            }
            if (final.Routine is { } r)
            {
                normalAway = Math.Round(r.AwayCounts.Sum(), 2);
                mediaAway = Math.Round(r.MediaAwayCounts.Sum(), 2);
                gameAway = Math.Round(r.GameAwayCounts.Sum(), 2);
                lockedAway = Math.Round(r.LockedAwayCounts.Sum(), 2);
            }
            recurringJobs = final.RecurringJobs
                .OrderByDescending(kv => kv.Value.StartsUtc?.Count ?? 0)
                .Select(kv => $"{kv.Key}:{kv.Value.StartsUtc?.Count ?? 0}")
                .ToList();
        }

        // Per-tick reason breakdown matching DecisionReplay.Run sleep/wake simulation
        var eval = new HeuristicAutoSleepEvaluator(new HeuristicBaselineTracker(
            initialState is null
                ? null
                : JsonSerializer.Deserialize<HeuristicBaselineState>(
                    JsonSerializer.Serialize(initialState, ProfileJsonOptions),
                    ProfileJsonOptions),
            entries.FirstOrDefault()?.AtUtc ?? DateTimeOffset.UtcNow));
        DateTimeOffset? prev = null;
        var asleep = false;
        int tickExplorerHold = 0, tickWowBg = 0, tickWowFallback = 0, tickSilentAudioHold = 0, tickGhostWake = 0, tickPostJobSnap = 0;
        var postJobApps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            if (e.Kind == DecisionLogEntry.Sleep || e.Kind == "suspend")
            {
                eval.NotifySystemSuspending();
                asleep = true;
                continue;
            }
            if (e.Kind == DecisionLogEntry.Wake)
            {
                if (asleep)
                {
                    eval.Reset(e.AtUtc);
                    asleep = false;
                }
                prev = e.AtUtc;
                continue;
            }
            if (e.Snapshot is not { } snap) continue;
            if (prev is null)
            {
                eval.Reset(e.AtUtc);
            }
            if (asleep)
            {
                var inputIdle = snap.KeyboardIdle < snap.MouseIdle ? snap.KeyboardIdle : snap.MouseIdle;
                var gap = prev.HasValue ? e.AtUtc - prev.Value : TimeSpan.Zero;
                if (inputIdle < TimeSpan.FromSeconds(15) || gap > TimeSpan.FromMinutes(3))
                {
                    eval.Reset(e.AtUtc);
                    asleep = false;
                }
                else
                {
                    prev = e.AtUtc;
                    continue;
                }
            }
            prev = e.AtUtc;
            var res = eval.Evaluate(cfg, snap, e.AtUtc);
            var dr = res.DecisionReason ?? string.Empty;
            if (dr.Contains("Explorer file copy", StringComparison.OrdinalIgnoreCase)) tickExplorerHold++;
            if (snap.TopGpuProcessName?.Equals("Wow", StringComparison.OrdinalIgnoreCase) == true)
            {
                if (res.Phase == HeuristicPhase.BackgroundWork) tickWowBg++;
                if (res.IsUnattendedGameFallbackActive) tickWowFallback++;
            }
            if (res.Phase == HeuristicPhase.BackgroundWork && dr.Contains("Wakelock", StringComparison.OrdinalIgnoreCase)) tickSilentAudioHold++;
            if (res.IsGhostWakeFastSleepActive) tickGhostWake++;
            if (res.IsPostJobCooldownActive)
            {
                tickPostJobSnap++;
                var app = res.TopWorkProcessHint ?? "unknown";
                postJobApps[app] = postJobApps.GetValueOrDefault(app) + 1;
            }
            if (res.ShouldTriggerSleepWarning)
            {
                eval.NoteSleepExecuted(e.AtUtc);
                asleep = true;
            }
        }

        return new
        {
            Label = label,
            CoveredHours = Math.Round(report.Covered.TotalHours, 2),
            report.Ticks,
            report.Sleeps,
            report.PrematureSleeps,
            AwakeWhileAwayMinutes = Math.Round(report.AwakeWhileAwayMinutes, 2),
            AsleepMinutes = Math.Round(report.AsleepMinutes, 2),
            WorkHoldMinutes = Math.Round(report.WorkHoldMinutes, 2),
            report.EmergencyHibernates,
            MaxCompositeWorkScore = Math.Round(report.MaxCompositeWorkScore, 3),
            GpuWorkP50 = gpuWorkP50,
            GpuWorkSampleMinutes = gpuWorkMin,
            NormalAwayEpisodes = normalAway,
            MediaAwayEpisodes = mediaAway,
            GameAwayEpisodes = gameAway,
            LockedAwayEpisodes = lockedAway,
            RecurringJobCount = recurringJobs.Count,
            RecurringJobs = recurringJobs,
            TraceCounts = new
            {
                ExplorerCopy = explorerCopyTraces,
                WowBackgroundWork = wowBgWorkTraces,
                WowFallback = wowFallbackTraces,
                WakelockHold = wakelockHoldTraces,
                GhostWake = ghostWakeTraces,
                PostJobSnap = postJobSnapTraces
            },
            ContinuousTickCounts = new
            {
                ExplorerCopyHold = tickExplorerHold,
                WowBackgroundWork = tickWowBg,
                WowFallback = tickWowFallback,
                WakelockBackgroundWork = tickSilentAudioHold,
                GhostWakeFastSleep = tickGhostWake,
                PostJobSnap = tickPostJobSnap,
                PostJobSnapApps = postJobApps
            }
        };
    }
}
