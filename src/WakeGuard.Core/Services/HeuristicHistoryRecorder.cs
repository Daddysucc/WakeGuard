using WakeGuard.Core.Models;
using WakeGuard.Core.Storage;

namespace WakeGuard.Core.Services;

/// <summary>
/// Keeps the per-minute history behind the dashboard chart: the heuristic's score, the thresholds it is held
/// against, and what drove it. Samples are folded in memory (highest score of the minute wins) and written
/// when the minute rolls over, and also every <see cref="FlushInterval"/> while <see cref="KeepLiveEdgeCurrent"/>
/// (a window shows the chart), so its live edge keeps up.
/// </summary>
public sealed class HeuristicHistoryRecorder
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    public static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    private readonly WakeGuardStore _store;
    private HeuristicHistoryPoint? _pending;
    private DateTimeOffset _lastFlushUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPruneUtc = DateTimeOffset.MinValue;

    private volatile bool _keepLiveEdgeCurrent = true;

    public HeuristicHistoryRecorder(WakeGuardStore store) => _store = store;

    /// <summary>Whether the minute in progress is written every <see cref="FlushInterval"/>, not only once it ends.</summary>
    public bool KeepLiveEdgeCurrent
    {
        get => _keepLiveEdgeCurrent;
        set => _keepLiveEdgeCurrent = value;
    }

    public void ClearPending()
    {
        _pending = null;
        _lastFlushUtc = DateTimeOffset.MinValue;
    }

    public void Observe(HeuristicEvaluationResult eval, bool isHolding, DateTimeOffset nowUtc)
    {
        var minute = new DateTimeOffset(nowUtc.UtcTicks - nowUtc.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
        var sample = new HeuristicHistoryPoint(
            minute,
            Math.Max(0, eval.CompositeWorkScore),
            eval.HoldThreshold,
            eval.ReleaseThreshold,
            eval.Phase,
            isHolding,
            DescribeDriver(eval));

        if (_pending is { } pending && pending.MinuteUtc != minute)
        {
            Write(pending);
            _pending = null;
        }

        _pending = _pending is null || sample.Score >= _pending.Score
            ? sample with { IsHolding = isHolding || (_pending?.IsHolding ?? false) }
            : _pending with { IsHolding = _pending.IsHolding || isHolding, HoldThreshold = eval.HoldThreshold, ReleaseThreshold = eval.ReleaseThreshold };

        if (_keepLiveEdgeCurrent && nowUtc - _lastFlushUtc >= FlushInterval)
        {
            Write(_pending);
            _lastFlushUtc = nowUtc;
        }

        if (nowUtc - _lastPruneUtc >= PruneInterval)
        {
            _lastPruneUtc = nowUtc;
            _store.PruneHeuristicHistoryOlderThan(nowUtc - Retention);
        }
    }

    /// <summary>A short, plain description of what the heuristic is reacting to, for chart hover text.</summary>
    public static string DescribeDriver(HeuristicEvaluationResult eval)
    {
        var reason = eval.HoldOrQuietReason?.Trim() ?? string.Empty;
        var text = eval.Phase switch
        {
            HeuristicPhase.ActiveUse => string.IsNullOrEmpty(reason) ? "You were using the PC" : Capitalize(reason),
            HeuristicPhase.BackgroundWork when !string.IsNullOrWhiteSpace(eval.TopWorkProcessHint) =>
                $"Background work: {reason} ({eval.TopWorkProcessHint})",
            HeuristicPhase.BackgroundWork => $"Background work: {reason}",
            _ when !string.IsNullOrWhiteSpace(eval.StuckExternalRequestNote) => eval.StuckExternalRequestNote!,
            _ => string.IsNullOrEmpty(reason) ? eval.ActivityContextLabel : $"{eval.ActivityContextLabel}: {reason}"
        };

        return text.Length > 160 ? text[..157] + "..." : text;
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private void Write(HeuristicHistoryPoint point) => _store.RecordHeuristicSample(point);
}
