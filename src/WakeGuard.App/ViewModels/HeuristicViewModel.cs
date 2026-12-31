using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WakeGuard.App.Services;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.ViewModels;

public enum HeuristicSubTab
{
    Overview = 0,
    Activity = 1,
    Tuning = 2
}

public sealed class HeuristicSignalRowViewModel : ObservableObject
{
    private HeuristicSignalScore _score = null!;

    /// <summary>Replaced on every refresh; raises a change for every derived property so the row updates in place.</summary>
    public required HeuristicSignalScore Score
    {
        get => _score;
        set
        {
            _score = value;
            OnPropertyChanged(string.Empty);
        }
    }
    public string DisplayName => Score.DisplayName;
    public string CurrentReadingText => Score.CurrentReadingText;
    public string BaselineText => Score.BaselineText;
    public string FloorEdgeText => FormatFloorEdge(Score.BaselineText);
    /// <summary>Media, calls, screen, game, remote, Allowed, scheduled job: rows that explain, with no weight or score.</summary>
    public bool IsContextRow => Score.SignalKey.StartsWith(HeuristicAutoSleepEvaluator.ContextRowPrefix, StringComparison.Ordinal);
    public bool IsUnjudged => Score.IsUnjudged;
    public string WeightText
    {
        get
        {
            if (IsContextRow || Score.IsUnjudged)
            {
                return "—";
            }
            var raw = Score.LearnedTrust ?? Score.ReliabilityWeight;
            var safe = double.IsFinite(raw) ? Math.Clamp(raw, 0.0, 1.0) : 0.0;
            return $"{safe * 100:F0}%";
        }
    }
    public bool HasLiveActivityScaling =>
        IsLearnedLoadSignal(Score.SignalKey)
        && !Score.IsUnjudged
        && Score.Status is not (SignalReliabilityStatus.Unavailable or SignalReliabilityStatus.Pruned)
        && Math.Abs(Score.ActivityTrustMultiplier - 1.0) >= 0.005;
    public string ScoreText => IsContextRow || Score.IsUnjudged ? "—" : Score.IsRelativeSurge ? $"{Score.ActivityScore * 100:F0}%*" : $"{Score.ActivityScore * 100:F0}%";
    public string StatusText => Score.IsUnjudged
        ? "Not judged while you're using the PC"
        : !IsLearnedLoadSignal(Score.SignalKey)
            ? Score.Status == SignalReliabilityStatus.Active ? "Keeping the PC awake" : "Present, not keeping the PC awake"
            : Score.Status switch
            {
                SignalReliabilityStatus.WarmingUp => "Learning",
                SignalReliabilityStatus.Active => "Active",
                SignalReliabilityStatus.DownWeighted => "Reduced",
                SignalReliabilityStatus.Pruned => "Ignored (noisy)",
                SignalReliabilityStatus.Unavailable => "Off",
                _ => Score.Status.ToString()
            };
    public string ShortStatusText
    {
        get
        {
            if (Score.IsUnjudged)
            {
                return "Unjudged";
            }
            if (!IsLearnedLoadSignal(Score.SignalKey))
            {
                return Score.Status == SignalReliabilityStatus.Active ? "Holding" : "Ignored";
            }
            return Score.Status switch
            {
                SignalReliabilityStatus.Active => "Active",
                SignalReliabilityStatus.DownWeighted => "Reduced",
                SignalReliabilityStatus.Pruned => "Ignored",
                SignalReliabilityStatus.Unavailable => "Off",
                _ => StatusText
            };
        }
    }
    public bool IsStatusOk => !Score.IsUnjudged && Score.Status == SignalReliabilityStatus.Active;
    public bool IsStatusAccent => !Score.IsUnjudged && Score.Status == SignalReliabilityStatus.WarmingUp;
    public bool IsStatusWarn => !Score.IsUnjudged && Score.Status == SignalReliabilityStatus.DownWeighted;
    public bool IsStatusBad => !Score.IsUnjudged && Score.Status == SignalReliabilityStatus.Pruned;
    public string ReasonText
    {
        get
        {
            if (Score.IsUnjudged && Score.SignalKey == HeuristicAutoSleepEvaluator.ContextRowPrefix + "Screen")
            {
                var who = string.IsNullOrWhiteSpace(Score.CurrentReadingText) ? "App" : Score.CurrentReadingText;
                return $"{who} · keeping screen on · judged once idle";
            }
            if (Score.IsUnjudged && Score.SignalKey == "ExternalSystemReq")
            {
                if (!string.IsNullOrWhiteSpace(Score.ReasonText))
                {
                    return Score.ReasonText
                        .Replace("not judged while you're using the PC", "judged once idle", StringComparison.OrdinalIgnoreCase);
                }
                var who = string.IsNullOrWhiteSpace(Score.CurrentReadingText) ? "Power lock" : Score.CurrentReadingText;
                return $"{who} · power lock · judged once idle";
            }
            if (string.IsNullOrWhiteSpace(Score.ReasonText))
            {
                return string.Empty;
            }
            var text = Score.ReasonText
                .Replace("Overridden (TTL)", "Temporarily ignored", StringComparison.Ordinal)
                .Replace(" (score ", " (", StringComparison.Ordinal)
                .Replace("not judged while you're using the PC", "judged once idle", StringComparison.OrdinalIgnoreCase);

            if (IsLearnedLoadSignal(Score.SignalKey))
            {
                text = CompactLoadNote(text);
                if (HasLiveActivityScaling)
                {
                    var cue = FormatActivityScalingCue(Score.ScalingActivities, Score.ActivityTrustMultiplier);
                    text = string.IsNullOrWhiteSpace(text) ? cue : $"{text} · {cue}";
                }
            }
            return text;
        }
    }

    private static ActivityFlags PickPrimaryScalingActivity(ActivityFlags activities, bool isBoost)
    {
        if (isBoost)
        {
            if ((activities & ActivityFlags.Creating) != 0) return ActivityFlags.Creating;
            if ((activities & ActivityFlags.Remote) != 0) return ActivityFlags.Remote;
            if ((activities & ActivityFlags.ListeningAudio) != 0) return ActivityFlags.ListeningAudio;
            if ((activities & ActivityFlags.WatchingVideo) != 0) return ActivityFlags.WatchingVideo;
            if ((activities & ActivityFlags.Gaming) != 0) return ActivityFlags.Gaming;
            if ((activities & ActivityFlags.Call) != 0) return ActivityFlags.Call;
            if ((activities & ActivityFlags.Locked) != 0) return ActivityFlags.Locked;
        }
        else
        {
            if ((activities & ActivityFlags.WatchingVideo) != 0) return ActivityFlags.WatchingVideo;
            if ((activities & ActivityFlags.Gaming) != 0) return ActivityFlags.Gaming;
            if ((activities & ActivityFlags.ListeningAudio) != 0) return ActivityFlags.ListeningAudio;
            if ((activities & ActivityFlags.Call) != 0) return ActivityFlags.Call;
            if ((activities & ActivityFlags.Remote) != 0) return ActivityFlags.Remote;
            if ((activities & ActivityFlags.Locked) != 0) return ActivityFlags.Locked;
            if ((activities & ActivityFlags.Creating) != 0) return ActivityFlags.Creating;
        }
        return ActivityFlags.Normal;
    }

    private static string FormatActivityScalingCue(ActivityFlags activities, double multiplier)
    {
        var isBoost = multiplier > 1.0;
        return PickPrimaryScalingActivity(activities, isBoost) switch
        {
            ActivityFlags.Creating => isBoost ? "boosted for creative work" : "scaled for creative work",
            ActivityFlags.ListeningAudio => isBoost ? "boosted for audio" : "scaled for audio",
            ActivityFlags.WatchingVideo => isBoost ? "boosted for video" : "scaled for video",
            ActivityFlags.Gaming => isBoost ? "boosted for gaming" : "scaled for gaming",
            ActivityFlags.Call => isBoost ? "boosted for call" : "scaled for call",
            ActivityFlags.Remote => isBoost ? "boosted for remote" : "scaled for remote",
            ActivityFlags.Locked => isBoost ? "boosted while locked" : "scaled while locked",
            _ => isBoost ? "boosted for activity" : "scaled for activity"
        };
    }

    private static string FormatActivityScalingExplanation(ActivityFlags activities, double multiplier)
    {
        var isBoost = multiplier > 1.0;
        return PickPrimaryScalingActivity(activities, isBoost) switch
        {
            ActivityFlags.ListeningAudio => isBoost
                ? "Live Activity: Temporarily boosted while listening to audio; returns to normal 30s after audio stops."
                : "Live Activity: Temporarily scaled down while listening to audio; returns to normal 30s after audio stops.",
            ActivityFlags.WatchingVideo => isBoost
                ? "Live Activity: Temporarily boosted while watching video; returns to normal 30s after playback stops."
                : "Live Activity: Temporarily scaled down while watching video; returns to normal 30s after playback stops.",
            ActivityFlags.Gaming => isBoost
                ? "Live Activity: Temporarily boosted while gaming; returns to normal 30s after gaming stops."
                : "Live Activity: Temporarily scaled down while gaming; returns to normal 30s after gaming stops.",
            ActivityFlags.Creating => isBoost
                ? "Live Activity: Temporarily boosted while doing creative work; returns to normal 30s after it ends."
                : "Live Activity: Temporarily scaled down while doing creative work; returns to normal 30s after it ends.",
            ActivityFlags.Call => isBoost
                ? "Live Activity: Temporarily boosted during an active call; returns to normal 30s after the call ends."
                : "Live Activity: Temporarily scaled down during an active call; returns to normal 30s after the call ends.",
            ActivityFlags.Remote => isBoost
                ? "Live Activity: Temporarily boosted during a remote session; returns to normal 30s after it ends."
                : "Live Activity: Temporarily scaled down during a remote session; returns to normal 30s after it ends.",
            ActivityFlags.Locked => isBoost
                ? "Live Activity: Temporarily boosted while the PC is locked; returns to normal 30s after unlock."
                : "Live Activity: Temporarily scaled down while the PC is locked; returns to normal 30s after unlock.",
            _ => isBoost
                ? "Live Activity: Temporarily boosted for current activity; returns to normal 30s after it ends."
                : "Live Activity: Temporarily scaled down for current activity; returns to normal 30s after it ends."
        };
    }

    private static string CompactLoadNote(string raw)
    {
        var parts = raw.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var formatted = new List<string>(parts.Length);
        foreach (var p in parts)
        {
            const string avgMarker = " on average over the last ";
            var avgIdx = p.IndexOf(avgMarker, StringComparison.OrdinalIgnoreCase);
            if (avgIdx > 0)
            {
                var val = p[..avgIdx].Trim();
                var win = p[(avgIdx + avgMarker.Length)..].Trim();
                formatted.Add($"{win} avg {val}");
                continue;
            }
            if (p.StartsWith("usually ", StringComparison.OrdinalIgnoreCase) && p.EndsWith(" when busy", StringComparison.OrdinalIgnoreCase))
            {
                var workVal = p["usually ".Length..^" when busy".Length].Trim();
                formatted.Add($"busy ~{workVal}");
                continue;
            }
            if (p.StartsWith("mostly ", StringComparison.OrdinalIgnoreCase))
            {
                formatted.Add(p["mostly ".Length..].Trim());
                continue;
            }
            if (p.Equals("still learning its idle level", StringComparison.OrdinalIgnoreCase))
            {
                formatted.Add("learning idle");
                continue;
            }
            formatted.Add(p);
        }
        return string.Join(" · ", formatted);
    }

    public string RowToolTipText
    {
        get
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"{DisplayName} — {StatusText}");
            if (!string.IsNullOrWhiteSpace(Score.Description))
            {
                sb.AppendLine(Score.Description);
            }

            // Anything that isn't one of the learned load signals (wakelocks, and whatever is added later) has no
            // quiet floor or work highs to show: describe what's behind it and what's happening instead.
            if (!IsLearnedLoadSignal(Score.SignalKey))
            {
                if (Score.DetailLines is { Count: > 0 } lines)
                {
                    sb.Append(string.Join(Environment.NewLine, lines.Select(l => "• " + l)));
                }
                else
                {
                    sb.AppendLine($"Now: {CurrentReadingText} · Limit: {FloorEdgeText}");
                    sb.Append($"Notes: {ReasonText}");
                }
                return sb.ToString();
            }

            sb.AppendLine($"Live Reading: {CurrentReadingText} · Quiet Floor/Edge: {FloorEdgeText}");
            if (!string.IsNullOrWhiteSpace(Score.EffectiveThresholdText))
            {
                sb.AppendLine($"Hold Edge: {Score.EffectiveThresholdText} · Trust: {WeightText} · Impact: {ScoreText}");
            }
            if (Score.LearnedTrust.HasValue)
            {
                var trustSummary = Score.Status switch
                {
                    SignalReliabilityStatus.Unavailable => "Signal unavailable",
                    SignalReliabilityStatus.Pruned => "Paused due to noisy idle chatter",
                    SignalReliabilityStatus.DownWeighted => "Reduced due to recent idle chatter",
                    _ => "Healthy"
                };
                if (Math.Abs(Score.FeedbackMultiplier - 1.0) >= 0.015)
                {
                    trustSummary += Score.FeedbackMultiplier < 1.0
                        ? "; lowered slightly from sleeps you didn't mind (drifts back over ~2 months)"
                        : "; boosted from sleeps you objected to (drifts back over ~2 months)";
                }
                sb.AppendLine($"Trust: {trustSummary}");
                if (Score.NominalWeight < 0.99 || string.Equals(Score.SignalKey, HeuristicBaselineTracker.KeyDiskIo, StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("Max Impact: Capped lower than CPU, GPU, or network so routine disk bursts don't over-hold sleep.");
                }
                if (HasLiveActivityScaling)
                {
                    sb.AppendLine(FormatActivityScalingExplanation(Score.ScalingActivities, Score.ActivityTrustMultiplier));
                }
            }
            sb.AppendLine($"Quiet Baseline: learned from {Score.QuietSampleMinutes:F0} min idle, {HeuristicBaselineTracker.LearningConfidence(Score.QuietSampleMinutes) * 100:F0}% confidence (keeps adapting; saved across reboots)");
            if (Score.WorkSampleMinutes >= 1.0 && !string.IsNullOrWhiteSpace(Score.WorkAverageText))
            {
                sb.AppendLine($"Active Work Highs: {Score.WorkAverageText} typical ({Score.WorkSampleMinutes:F0}m active observed)");
            }
            else
            {
                sb.AppendLine("Active Work Highs: Gathering during active PC use");
            }
            sb.Append($"Notes: {ReasonText}");
            return sb.ToString();
        }
    }

    /// <summary>CPU, GPU, Network and Disk I/O: the signals with a learned quiet floor and work highs.</summary>
    public static bool IsLearnedLoadSignal(string signalKey) =>
        signalKey is HeuristicBaselineTracker.KeyCpu or HeuristicBaselineTracker.KeyGpu
            or HeuristicBaselineTracker.KeyNetworkDown or HeuristicBaselineTracker.KeyNetworkUp
            or HeuristicBaselineTracker.KeyNetwork or HeuristicBaselineTracker.KeyDiskIo;

    public static string FormatFloorEdge(string? baselineText)
    {
        if (string.IsNullOrWhiteSpace(baselineText))
        {
            return "N/A";
        }

        const string prefix = "floor ";
        const string middle = " (edge ";
        if (baselineText.StartsWith(prefix, StringComparison.Ordinal)
            && baselineText.EndsWith(')')
            && baselineText.IndexOf(middle, StringComparison.Ordinal) is var midIdx and > 0)
        {
            var floor = baselineText[prefix.Length..midIdx];
            var edgeStart = midIdx + middle.Length;
            var edge = baselineText[edgeStart..^1];
            return $"{floor} / {edge}";
        }

        return baselineText;
    }
}

/// <summary>One lesson in the "Learned from you" list. Lessons never change once recorded.</summary>
public sealed class LearnedAdjustmentRowViewModel(LearnedAdjustment adjustment)
{
    public string Id => adjustment.Id;
    public string Description => adjustment.Description + ".";
    public string WhenText => DisplayFormatHelper.FormatLocalTimestamp(adjustment.AtUtc);
    public string KindText => adjustment.Kind switch
    {
        LearnedAdjustmentKind.SignalTrust => "Signal trust",
        LearnedAdjustmentKind.AppCare => "App",
        LearnedAdjustmentKind.AppSleepPatience => "Wait before sleep",
        LearnedAdjustmentKind.AppDisplayPatience => "Wait before screen off",
        LearnedAdjustmentKind.ActivityDisplayPatience => "Wait before screen off",
        LearnedAdjustmentKind.MediaPatience => "Media",
        LearnedAdjustmentKind.HibernateCaution => "Hibernate caution",
        LearnedAdjustmentKind.AppActivity => "Recognized app",
        LearnedAdjustmentKind.WakelockAutoIgnore => "Ignored power lock",
        _ => adjustment.Kind.ToString()
    };
}

/// <summary>One timestamped plain-English entry in the "What Changed &amp; Why" feed.</summary>
public sealed partial class LearningChangeRowViewModel(LearningChangeEvent evt, InlineConfirmCoordinator? confirm = null) : ObservableObject
{
    private readonly InlineConfirmCoordinator? _confirm = confirm;
    public string Id => evt.Id;
    public string CategoryLabel => string.IsNullOrWhiteSpace(evt.CategoryLabel) ? "Habit update" : evt.CategoryLabel;
    public string Title => evt.Title;
    public string PlainReason => evt.PlainReason;
    public string WhenText => DisplayFormatHelper.FormatLocalTimestamp(evt.AtUtc);
    public string? ReversibleAdjustmentId => evt.ReversibleAdjustmentId;
    public bool CanUndo => !string.IsNullOrWhiteSpace(evt.ReversibleAdjustmentId);
    public string ConfirmKey => $"learn:{ReversibleAdjustmentId ?? Id}";
    public string ActionLabel => evt.IsIgnoreAction ? "Ignore" : "Undo";
    public bool IsConfirmArmed => _confirm?.IsArmed(ConfirmKey) == true;
    public string DisplayActionLabel => IsConfirmArmed ? InlineConfirmCoordinator.ConfirmLabel : ActionLabel;
    public string ActionToolTip => IsConfirmArmed
        ? "Click again within 3 seconds to confirm"
        : evt.IsIgnoreAction
            ? "Stop recognizing this app automatically"
            : "Put back how WakeGuard behaved before this change";

    public void RefreshConfirmState()
    {
        OnPropertyChanged(nameof(IsConfirmArmed));
        OnPropertyChanged(nameof(DisplayActionLabel));
        OnPropertyChanged(nameof(ActionToolTip));
    }
}

/// <summary>One active suppression, undone adjustment, ignored game, or Always Allow pin in "Locked &amp; Ignored".</summary>
public sealed class LockedOrIgnoredRowViewModel(LockedOrIgnoredItem item) : ObservableObject
{
    private LockedOrIgnoredItem _item = item;

    public string Key => _item.Key;
    public string CategoryLabel => _item.CategoryLabel;
    public string Subject => _item.Subject;
    public string PlainSummary => _item.PlainSummary;
    public string WhenText => _item.LockedAtUtc == default || _item.LockedAtUtc == DateTimeOffset.MinValue
        ? "Earlier"
        : DisplayFormatHelper.FormatLocalTimestamp(_item.LockedAtUtc);

    public void UpdateFrom(LockedOrIgnoredItem item)
    {
        if (_item == item)
        {
            return;
        }
        _item = item;
        OnPropertyChanged(string.Empty);
    }
}

public sealed class HeuristicMitigationRowViewModel : ObservableObject
{
    private TemporaryMitigationRecord _record = null!;
    private readonly InlineConfirmCoordinator? _confirm;

    public HeuristicMitigationRowViewModel(InlineConfirmCoordinator? confirm = null)
    {
        _confirm = confirm;
    }

    public required TemporaryMitigationRecord Record
    {
        get => _record;
        set
        {
            _record = value;
            OnPropertyChanged(string.Empty);
        }
    }
    public string MitigationId => Record.MitigationId;
    public string TargetName => Record.TargetName;
    public string AlwaysAllowConfirmKey => $"mit-allow:{MitigationId}";
    public string UndoConfirmKey => $"mit-undo:{MitigationId}";
    public bool IsAlwaysAllowArmed => _confirm?.IsArmed(AlwaysAllowConfirmKey) == true;
    public bool IsUndoArmed => _confirm?.IsArmed(UndoConfirmKey) == true;
    public string AlwaysAllowLabel => IsAlwaysAllowArmed ? InlineConfirmCoordinator.ConfirmLabel : "Always Allow";
    public string UndoLabel => IsUndoArmed ? InlineConfirmCoordinator.ConfirmLabel : "Undo";

    public void RefreshConfirmState()
    {
        OnPropertyChanged(nameof(IsAlwaysAllowArmed));
        OnPropertyChanged(nameof(IsUndoArmed));
        OnPropertyChanged(nameof(AlwaysAllowLabel));
        OnPropertyChanged(nameof(UndoLabel));
    }

    public string KindBadgeText => Record.Kind switch
    {
        MitigationKind.SoftStuckRequest => "Soft Stuck-Hold Ignore",
        MitigationKind.TemporaryRequestOverride => "Temp Request Override",
        MitigationKind.SoftGhostWakeAlert => "Repeat Ghost-Wake Alert",
        MitigationKind.TemporaryWakeArmDisable => "Temp Wake-Arm Disable",
        MitigationKind.TemporaryWakeTimerDisable => "Temp Wake-Timer Disable",
        _ => Record.Kind.ToString()
    };
    public string StateBadgeText => Record.State == MitigationState.Probing ? "Re-checking Now" : "Active (Reversible)";
    public string RemainingText
    {
        get
        {
            var now = DateTimeOffset.UtcNow;
            if (Record.State == MitigationState.Probing && Record.ProbeEndsUtc.HasValue)
            {
                return $"Re-check remaining: {DisplayFormatHelper.FormatMitigationRemaining(Record.ProbeEndsUtc.Value - now)}";
            }
            return $"Time remaining: {DisplayFormatHelper.FormatMitigationRemaining(Record.ExpiresUtc - now)} (seen {Record.RepeatCount}×)";
        }
    }
    public string EvidenceSummary => SanitizeEvidenceSummary(Record.EvidenceSummary);

    public static string SanitizeEvidenceSummary(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }
        var cleaned = raw
            .Replace(" (SystemSleep)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(" (DisplayOnly)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(", 0m of it while you were away", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("TTL", "expiry", StringComparison.Ordinal);
        cleaned = System.Text.RegularExpressions.Regex.Replace(
            cleaned,
            @"silent audio-driver stream: held with nothing playing for (\d+m)",
            "Silent audio stream holding sleep with nothing playing ($1 total)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return cleaned;
    }
}

/// <summary>One recent unintended wakeup formatted with local human-readable timestamp.</summary>
public sealed class GhostWakeRowViewModel(GhostWakeIncident incident)
{
    public GhostWakeIncident Incident { get; } = incident;
    public string CanonicalWakeSource => Incident.CanonicalWakeSource;
    public DateTimeOffset WakeTimeUtc => Incident.WakeTimeUtc;
    public string WhenLocalText => DisplayFormatHelper.FormatLocalTimestamp(Incident.WakeTimeUtc);
    public string EvidenceSummary => Incident.EvidenceSummary;
}

public sealed partial class HeuristicViewModel : ObservableObject
{
    private readonly SleepControlService _sleepControl;
    private readonly DialogService _dialogService;
    private readonly Action<string?, bool> _showFeedback;
    private readonly Action? _openGeneralSettings;
    private readonly Action? _openPresenceMediaSettings;
    private readonly Action? _onCrossViewStateMutated;
    private readonly InlineConfirmCoordinator _inlineConfirm = new();
    private bool _isLoadingFromService;
    private volatile bool _isUiActive = true;

    public InlineConfirmCoordinator InlineConfirm => _inlineConfirm;

    public HeuristicViewModel(
        SleepControlService sleepControl,
        DialogService dialogService,
        Action<string?, bool> showFeedback,
        Action? openGeneralSettings = null,
        Action? onCrossViewStateMutated = null,
        Action? openPresenceMediaSettings = null)
    {
        _sleepControl = sleepControl;
        _dialogService = dialogService;
        _showFeedback = showFeedback;
        _openGeneralSettings = openGeneralSettings;
        _openPresenceMediaSettings = openPresenceMediaSettings;
        _onCrossViewStateMutated = onCrossViewStateMutated;

        _inlineConfirm.ArmedKeyChanged += (_, _) =>
        {
            foreach (var r in LearningChanges) r.RefreshConfirmState();
            foreach (var m in ActiveMitigations) m.RefreshConfirmState();
        };
        ActiveMitigations.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ActiveMitigationCount));
            OnPropertyChanged(nameof(ActivityTabLabel));
        };

        SensitivityChoices =
        [
            new(HeuristicSensitivity.Conservative, "Conservative (15m quiet, patient — Recommended)"),
            new(HeuristicSensitivity.Balanced, "Balanced (10m quiet)"),
            new(HeuristicSensitivity.Responsive, "Responsive (5m quiet, earlier sleep)")
        ];

        SleepActionChoices =
        [
            new(PowerCompletionAction.Sleep, "Put PC to Sleep"),
            new(PowerCompletionAction.Hibernate, "Hibernate PC"),
            new(PowerCompletionAction.TurnOffDisplays, "Turn Off Displays Only"),
            new(PowerCompletionAction.LockPc, "Lock PC"),
            new(PowerCompletionAction.ShutDown, "Shut Down PC")
        ];

        LoadFromSettings(_sleepControl.Settings);

        _sleepControl.StateChanged += (_, live) =>
        {
            if (!_isUiActive) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_isUiActive)
                {
                    ApplyLiveState(live);
                }
            });
        };

        if (_sleepControl.LatestState is { } initial)
        {
            ApplyLiveState(initial);
        }
    }

    public void SetUiActive(bool isActive)
    {
        if (_isUiActive == isActive)
        {
            return;
        }

        _isUiActive = isActive;
        if (!isActive)
        {
            return;
        }

        void Hydrate()
        {
            if (!_isUiActive)
            {
                return;
            }
            LoadFromSettings(_sleepControl.Settings);
            if (_sleepControl.LatestState is { } latest)
            {
                ApplyLiveState(latest);
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Hydrate();
        }
        else
        {
            Dispatcher.UIThread.Post(Hydrate);
        }
    }

    public IReadOnlyList<EnumChoice<HeuristicSensitivity>> SensitivityChoices { get; }
    public IReadOnlyList<EnumChoice<PowerCompletionAction>> SleepActionChoices { get; }
    public ObservableCollection<HeuristicSignalRowViewModel> SignalRows { get; } = [];
    public ObservableCollection<HeuristicMitigationRowViewModel> ActiveMitigations { get; } = [];
    public ObservableCollection<GhostWakeRowViewModel> RecentGhostWakes { get; } = [];
    public ObservableCollection<LearnedAdjustmentRowViewModel> LearnedFromYou { get; } = [];
    public ObservableCollection<LearningChangeRowViewModel> LearningChanges { get; } = [];
    public ObservableCollection<LockedOrIgnoredRowViewModel> LockedOrIgnoredItems { get; } = [];
    public ObservableCollection<WaitTimeFactor> WaitTimeFactors { get; } = [];
    [ObservableProperty] private bool _hasLearnedFromYou;
    [ObservableProperty] private bool _hasLearningChanges;
    [ObservableProperty] private bool _hasNoLearningChanges = true;
    [ObservableProperty] private bool _isLockedTabSelected;
    [ObservableProperty] private HeuristicSubTab _selectedSubTab = HeuristicSubTab.Overview;
    public bool IsOverviewTabSelected => SelectedSubTab == HeuristicSubTab.Overview;
    public bool IsActivityTabSelected => SelectedSubTab == HeuristicSubTab.Activity;
    public bool IsTuningTabSelected => SelectedSubTab == HeuristicSubTab.Tuning;
    public int ActiveMitigationCount => ActiveMitigations.Count;
    public string ActivityTabLabel => ActiveMitigations.Count > 0 ? $"Activity & Locks ({ActiveMitigations.Count})" : "Activity & Locks";

    partial void OnSelectedSubTabChanged(HeuristicSubTab value)
    {
        _inlineConfirm.Disarm();
        OnPropertyChanged(nameof(IsOverviewTabSelected));
        OnPropertyChanged(nameof(IsActivityTabSelected));
        OnPropertyChanged(nameof(IsTuningTabSelected));
    }

    [RelayCommand]
    private void SelectOverviewTab() => SelectedSubTab = HeuristicSubTab.Overview;

    [RelayCommand]
    private void SelectActivityTab() => SelectedSubTab = HeuristicSubTab.Activity;

    [RelayCommand]
    private void SelectTuningTab() => SelectedSubTab = HeuristicSubTab.Tuning;
    [ObservableProperty] private bool _hasLockedOrIgnored;
    [ObservableProperty] private bool _hasNoLockedOrIgnored = true;
    [ObservableProperty] private int _lockedOrIgnoredCount;
    public bool IsRecentTabSelected => !IsLockedTabSelected;
    public string LockedTabLabel => $"Locked & Ignored ({LockedOrIgnoredCount})";
    public bool ShowRecentEmptyState => IsRecentTabSelected && HasNoLearningChanges;
    public bool ShowRecentList => IsRecentTabSelected && HasLearningChanges;
    public bool ShowLockedEmptyState => IsLockedTabSelected && HasNoLockedOrIgnored;
    public bool ShowLockedList => IsLockedTabSelected && HasLockedOrIgnored;

    partial void OnIsLockedTabSelectedChanged(bool value)
    {
        _inlineConfirm.Disarm();
        OnPropertyChanged(nameof(IsRecentTabSelected));
        OnPropertyChanged(nameof(ShowRecentEmptyState));
        OnPropertyChanged(nameof(ShowRecentList));
        OnPropertyChanged(nameof(ShowLockedEmptyState));
        OnPropertyChanged(nameof(ShowLockedList));
    }

    partial void OnLockedOrIgnoredCountChanged(int value) => OnPropertyChanged(nameof(LockedTabLabel));

    [RelayCommand]
    private void SelectRecentChangesTab() => IsLockedTabSelected = false;

    [RelayCommand]
    private void SelectLockedIgnoredTab() => IsLockedTabSelected = true;

    public void DisarmInlineConfirm() => _inlineConfirm.Disarm();
    [ObservableProperty] private string _narrativeYourActivityText = "Turn on Heuristic Auto-Sleep to see live plain-English explanations of what WakeGuard notices.";
    [ObservableProperty] private string _narrativeBackgroundActivityText = "No background jobs are being tracked while another mode is active.";
    [ObservableProperty] private string _narrativeYourRoutineText = "Your learned schedule will appear here once Heuristic Auto-Sleep is active.";
    [ObservableProperty] private string _waitReceiptPlanText = "Select Heuristic Auto-Sleep to build a sleep plan.";
    [ObservableProperty] private string _learningConfidencePlainText = "Still learning your habits";
    [ObservableProperty] private string _learningConfidencePlainDetailText = "Refines automatically as you step away";

    [ObservableProperty] private SleepControlMode _currentMode;
    [ObservableProperty] private string _modeBannerTitle = "Heuristic Auto-Sleep — Inactive";
    [ObservableProperty] private string _modeBannerSubtitle = "Select Heuristic Auto-Sleep above for hands-off adaptive hold & auto-sleep decisions.";
    [ObservableProperty] private string _executionStateBadge = "ES_CONTINUOUS (None)";
    [ObservableProperty] private string _phaseBadgeText = "Disarmed";

    [ObservableProperty] private HeuristicSensitivity _sensitivity = HeuristicSensitivity.Conservative;
    [ObservableProperty] private PowerCompletionAction _sleepAction = PowerCompletionAction.Sleep;
    [ObservableProperty] private int _preSleepWarningSeconds = 30;
    [ObservableProperty] private bool _followWindowsTimers;
    [ObservableProperty] private int _customQuietMinutesAc;
    [ObservableProperty] private int _customQuietMinutesBattery;
    [ObservableProperty] private int _lowBatteryForceSleepPercent = 12;
    [ObservableProperty] private bool _allowDisplayOffDuringBackgroundWork = true;
    [ObservableProperty] private bool _turnOffDisplaysBeforeSleep = true;
    [ObservableProperty] private int _mouseJitterTolerancePx = 12;

    [ObservableProperty] private bool _downWeightStuckNonAllowedRequests = true;
    [ObservableProperty] private int _stuckRequestThresholdMinutes = 30;
    [ObservableProperty] private int _stuckDisplayRequestThresholdMinutes = 45;
    [ObservableProperty] private int _ghostWakeObservationMinutes = 4;
    [ObservableProperty] private int _repeatGhostWakeThreshold = 3;
    [ObservableProperty] private int _postGhostWakeFastSleepMinutes = 2;
    [ObservableProperty] private bool _enableTemporarySystemMitigations = true;
    [ObservableProperty] private int _mitigationTtlHours = 24;
    [ObservableProperty] private bool _enableGpuSignal = true;
    [ObservableProperty] private bool _enableDiskIoSignal = true;
    [ObservableProperty] private bool _enableAdaptiveRoutineLearning = true;
    [ObservableProperty] private bool _restoreHeuristicOnStartup;

    [ObservableProperty] private bool _enableGameDetection = true;
    [ObservableProperty] private int _unattendedGameFallbackMinutes = 60;
    [ObservableProperty] private bool _endMediaLeftPlaying = true;
    [ObservableProperty] private bool _adaptiveHibernate = true;
    [ObservableProperty] private bool _adaptiveHibernateOnAc = false;

    public string AdaptiveHibernateDescription => AdaptiveHibernateOnAc
        ? "On battery & AC: learned from your breaks (3h+ away)"
        : "On battery: learned from your breaks (3h+ away)";
    [ObservableProperty] private bool _keepDecisionLog;
    [ObservableProperty] private int _mediaLeftPlayingMinutes = 240;
    [ObservableProperty] private int _gameAltTabGraceSeconds = 75;
    [ObservableProperty] private bool _respectActiveRdpSession = true;
    [ObservableProperty] private int _rdpIdleFallbackMinutes = 0;
    [ObservableProperty] private int _streamEndedGraceMinutes = 5;
    [ObservableProperty] private int _streamClientIdleMinutes = 60;
    [ObservableProperty] private int _streamIdleFallbackMinutes = 120;
    [ObservableProperty] private string _gameAllowlistText = string.Empty;
    [ObservableProperty] private string _gameIgnoreListText = string.Empty;
    private string _lastSavedFilterSignature = string.Empty;

    [ObservableProperty] private int _baselineMaturityPercent;
    [ObservableProperty] private string _baselineStatusText = "Warming up baseline (0%)";
    [ObservableProperty] private string _baselineHeadlineText = "Warming up (0%)";
    [ObservableProperty] private string _baselineDetailText = "Learns after 5m idle · Saved across reboots";
    [ObservableProperty] private string _signalHealthSubtitleText = "Quiet floor learns after 5m idle (saved across reboots) · Active work highs & routine learning now.";
    [ObservableProperty] private string _compositeScoreText = "0.00";
    [ObservableProperty] private string _compositeScoreValueText = "0.00";
    [ObservableProperty] private string _compositeThresholdsText = "Hold ≥ 0.65 · Release ≤ 0.35";
    [ObservableProperty] private string _quietWindowText = "0s / 15m";
    [ObservableProperty] private bool _hasSessionPatience;
    [ObservableProperty] private string _sessionPatienceDetailText = string.Empty;
    [ObservableProperty] private string _decisionReasonText = string.Empty;
    [ObservableProperty] private bool _hasDecisionReason;
    [ObservableProperty] private string _sevenDayOutcomesText = "0 premature sleeps · 0m awake while away";
    [ObservableProperty] private string _sevenDayOutcomesDetailText = "Last 7 days (0 sleeps recorded)";
    [ObservableProperty] private string _learningConfidenceText = "Still learning (0/6 local breaks)";
    [ObservableProperty] private string _learningConfidenceDetailText = "Normal breaks (prior n0=6)";

    [ObservableProperty] private bool _hasAllowedRequestBanner;
    [ObservableProperty] private string _allowedRequestBannerText = string.Empty;
    [ObservableProperty] private bool _hasStuckRequestBanner;
    [ObservableProperty] private string _stuckRequestBannerText = string.Empty;
    [ObservableProperty] private bool _hasPostWakeBanner;
    [ObservableProperty] private string _postWakeBannerText = string.Empty;
    [ObservableProperty] private bool _hasGameStatusBanner;
    [ObservableProperty] private string _gameStatusBannerText = string.Empty;
    [ObservableProperty] private bool _hasRdpStatusBanner;
    [ObservableProperty] private string _rdpStatusBannerText = string.Empty;
    [ObservableProperty] private bool _hasPowerPlanConflictBanner;
    [ObservableProperty] private string _powerPlanConflictBannerText = string.Empty;
    [ObservableProperty] private bool _hasRoutineStatusBanner;
    [ObservableProperty] private string _routineStatusBannerText = string.Empty;
    [ObservableProperty] private bool _hasHibernateWarningBanner;
    [ObservableProperty] private string _hibernateWarningBannerText = string.Empty;
    [ObservableProperty] private string _liveGameSummaryText = "No active game detected";
    [ObservableProperty] private string _liveRdpSummaryText = "Local console / No active RDP session";
    [ObservableProperty] private string _sharedPolicySummaryText = "Action: Sleep · Warning: 30s · Jitter: 12px · Games: On · Remote: On";
    [ObservableProperty] private bool _hasActiveMitigations;
    [ObservableProperty] private bool _hasRecentGhostWakes;

    [ObservableProperty] private bool _isDetailPanelVisible;
    [ObservableProperty] private string _selectedTechnicalDetails = "Technical details will populate on the next telemetry sample.";

    public bool IsMonitorOnlySelected => CurrentMode == SleepControlMode.MonitorOnly;
    public bool IsKeepAwakeSelected => CurrentMode == SleepControlMode.KeepAwake;
    public bool IsAutoSleepSelected => CurrentMode == SleepControlMode.AutoSleep;
    public bool IsHeuristicSelected => CurrentMode == SleepControlMode.Heuristic;
    public string DetailToggleLabel => IsDetailPanelVisible ? "Hide Details" : "Technical Details";
    public bool HasAnySituationalBanner =>
        HasAllowedRequestBanner
        || HasStuckRequestBanner
        || HasPostWakeBanner
        || HasGameStatusBanner
        || HasRdpStatusBanner
        || HasPowerPlanConflictBanner
        || HasRoutineStatusBanner
        || HasHibernateWarningBanner;
    public bool IsPhaseOk => CurrentMode == SleepControlMode.Heuristic && PhaseBadgeText is "Active Use" or "Quiet Window";
    public bool IsPhaseAccent => CurrentMode == SleepControlMode.Heuristic && PhaseBadgeText is "Background Work (Hold)" or "Displays Off (Quiet)";
    public bool IsPhaseWarn => CurrentMode != SleepControlMode.Heuristic || PhaseBadgeText == "Pre-Sleep Countdown";

    partial void OnIsDetailPanelVisibleChanged(bool value) => OnPropertyChanged(nameof(DetailToggleLabel));
    partial void OnSensitivityChanged(HeuristicSensitivity value) => Persist();
    partial void OnSleepActionChanged(PowerCompletionAction value)
    {
        UpdateHibernateWarningBanner();
        Persist();
    }
    partial void OnPreSleepWarningSecondsChanged(int value) => Persist();
    partial void OnFollowWindowsTimersChanged(bool value) => Persist();
    partial void OnCustomQuietMinutesAcChanged(int value) => Persist();
    partial void OnCustomQuietMinutesBatteryChanged(int value) => Persist();
    partial void OnLowBatteryForceSleepPercentChanged(int value) => Persist();
    partial void OnAllowDisplayOffDuringBackgroundWorkChanged(bool value) => Persist();
    partial void OnTurnOffDisplaysBeforeSleepChanged(bool value) => Persist();
    partial void OnMouseJitterTolerancePxChanged(int value) => Persist();
    partial void OnDownWeightStuckNonAllowedRequestsChanged(bool value) => Persist();
    partial void OnStuckRequestThresholdMinutesChanged(int value) => Persist();
    partial void OnStuckDisplayRequestThresholdMinutesChanged(int value) => Persist();
    partial void OnGhostWakeObservationMinutesChanged(int value) => Persist();
    partial void OnRepeatGhostWakeThresholdChanged(int value) => Persist();
    partial void OnPostGhostWakeFastSleepMinutesChanged(int value) => Persist();
    partial void OnEnableTemporarySystemMitigationsChanged(bool value) => Persist();
    partial void OnMitigationTtlHoursChanged(int value) => Persist();
    partial void OnEnableGpuSignalChanged(bool value) => Persist();
    partial void OnEnableDiskIoSignalChanged(bool value) => Persist();
    partial void OnEnableAdaptiveRoutineLearningChanged(bool value) => Persist();
    partial void OnEnableGameDetectionChanged(bool value) => Persist();
    partial void OnUnattendedGameFallbackMinutesChanged(int value) => Persist();
    partial void OnEndMediaLeftPlayingChanged(bool value) => Persist();
    partial void OnAdaptiveHibernateChanged(bool value)
    {
        Persist();
        UpdateHibernateWarningBanner();
    }

    partial void OnAdaptiveHibernateOnAcChanged(bool value)
    {
        OnPropertyChanged(nameof(AdaptiveHibernateDescription));
        Persist();
        UpdateHibernateWarningBanner();
    }
    partial void OnKeepDecisionLogChanged(bool value) => Persist();
    partial void OnMediaLeftPlayingMinutesChanged(int value) => Persist();
    partial void OnGameAltTabGraceSecondsChanged(int value) => Persist();
    partial void OnRespectActiveRdpSessionChanged(bool value) => Persist();
    partial void OnRdpIdleFallbackMinutesChanged(int value) => Persist();
    partial void OnStreamEndedGraceMinutesChanged(int value) => Persist();
    partial void OnStreamClientIdleMinutesChanged(int value) => Persist();
    partial void OnStreamIdleFallbackMinutesChanged(int value) => Persist();

    partial void OnRestoreHeuristicOnStartupChanged(bool value)
    {
        if (_isLoadingFromService) return;
        _sleepControl.UpdateSettings(s =>
        {
            s.KeepAwake.StartupMode = value
                ? StartupKeepAwakeMode.RestoreHeuristic
                : StartupKeepAwakeMode.AlwaysMonitorOnly;
        });
    }

    [RelayCommand]
    private void SelectMonitorOnly() => _sleepControl.SetMode(SleepControlMode.MonitorOnly, ChangeInitiator.User);

    [RelayCommand]
    private void SelectKeepAwake() => _sleepControl.SetMode(SleepControlMode.KeepAwake, ChangeInitiator.User);

    [RelayCommand]
    private void SelectAutoSleep() => _sleepControl.SetMode(SleepControlMode.AutoSleep, ChangeInitiator.User);

    [RelayCommand]
    private void SelectHeuristic() => _sleepControl.SetMode(SleepControlMode.Heuristic, ChangeInitiator.User);

    [RelayCommand]
    private void SelectMode(string? modeName)
    {
        if (Enum.TryParse<SleepControlMode>(modeName, out var mode))
        {
            _sleepControl.SetMode(mode, ChangeInitiator.User);
        }
    }

    [RelayCommand]
    private void ToggleGpuSignal() => EnableGpuSignal = !EnableGpuSignal;

    [RelayCommand]
    private void ToggleDiskIoSignal() => EnableDiskIoSignal = !EnableDiskIoSignal;

    [RelayCommand]
    private void CloseDetails() => IsDetailPanelVisible = false;

    [RelayCommand]
    private void OpenGeneralSettings() => _openGeneralSettings?.Invoke();

    [RelayCommand]
    private void OpenPresenceMediaSettings() => (_openPresenceMediaSettings ?? _openGeneralSettings)?.Invoke();

    [RelayCommand]
    private void Delay15Min()
    {
        _sleepControl.DelayHeuristic(15);
        _showFeedback("Delayed Heuristic Auto-Sleep by +15 minutes and increased session patience.", false);
    }

    [RelayCommand]
    private void ResetBaseline()
    {
        _sleepControl.ResetHeuristicBaseline();
        _showFeedback("Reset Heuristic learned rolling baselines and restored all signal weights.", false);
    }

    [RelayCommand]
    private void ToggleDetails() => IsDetailPanelVisible = !IsDetailPanelVisible;

    [RelayCommand]
    private async Task CopyTechnicalDetailsAsync()
    {
        if (await _dialogService.CopyToClipboardAsync(SelectedTechnicalDetails ?? string.Empty))
        {
            _showFeedback("Copied Heuristic Technical Details to clipboard.", false);
        }
    }

    [RelayCommand]
    private async Task UndoMitigationAsync(string? mitigationId)
    {
        if (string.IsNullOrWhiteSpace(mitigationId)) return;
        if (!_inlineConfirm.ArmOrConfirm($"mit-undo:{mitigationId}")) return;
        if (await _sleepControl.UndoHeuristicMitigationAsync(mitigationId))
        {
            _onCrossViewStateMutated?.Invoke();
            _showFeedback("Reverted temporary mitigation and restored prior behavior.", false);
        }
    }

    [RelayCommand]
    private async Task UndoLearnedAdjustmentAsync(string? adjustmentId)
    {
        if (string.IsNullOrWhiteSpace(adjustmentId)) return;
        if (!_inlineConfirm.ArmOrConfirm($"learn:{adjustmentId}")) return;
        if (await _sleepControl.UndoLearnedAdjustmentAsync(adjustmentId))
        {
            RefreshLockedAndLearningLists();
            _onCrossViewStateMutated?.Invoke();
            _showFeedback("Updated — you can review or restore it anytime under Locked & Ignored.", false);
        }
    }

    [RelayCommand]
    private async Task RestoreLockedItemAsync(string? lockedKey)
    {
        if (string.IsNullOrWhiteSpace(lockedKey)) return;
        if (await _sleepControl.RestoreLockedItemAsync(lockedKey))
        {
            RefreshLockedAndLearningLists();
            _onCrossViewStateMutated?.Invoke();
            _showFeedback("Restored item — returned to Recent and resumed learning.", false);
        }
    }

    [RelayCommand]
    private async Task ProbeMitigationNowAsync(string? mitigationId)
    {
        if (string.IsNullOrWhiteSpace(mitigationId)) return;
        _inlineConfirm.Disarm();
        if (await _sleepControl.ProbeHeuristicMitigationNowAsync(mitigationId))
        {
            _showFeedback("Started manual re-check for this target.", false);
        }
    }

    [RelayCommand]
    private async Task AlwaysAllowMitigationAsync(string? mitigationId)
    {
        if (string.IsNullOrWhiteSpace(mitigationId)) return;
        if (!_inlineConfirm.ArmOrConfirm($"mit-allow:{mitigationId}")) return;
        if (await _sleepControl.AlwaysAllowHeuristicTargetAsync(mitigationId))
        {
            RefreshLockedAndLearningLists();
            _onCrossViewStateMutated?.Invoke();
            _showFeedback("Marked target Always Allowed; Heuristic will no longer auto-ignore it.", false);
        }
    }

    public void RefreshActiveMitigationsAndWakeups()
    {
        CollectionSync.Sync(
            ActiveMitigations, _sleepControl.GetActiveTemporaryMitigations(),
            m => m.MitigationId, r => r.MitigationId,
            m => new HeuristicMitigationRowViewModel(_inlineConfirm) { Record = m },
            (r, m) => r.Record = m);
        CollectionSync.Sync(
            RecentGhostWakes, _sleepControl.GetRecentGhostWakes(),
            g => $"{g.WakeTimeUtc.UtcTicks}|{g.CanonicalWakeSource}",
            r => $"{r.WakeTimeUtc.UtcTicks}|{r.CanonicalWakeSource}",
            g => new GhostWakeRowViewModel(g),
            (_, _) => { });
        HasActiveMitigations = ActiveMitigations.Count > 0;
        HasRecentGhostWakes = RecentGhostWakes.Count > 0;
    }

    public void RefreshLockedAndLearningLists()
    {
        CollectionSync.Sync(
            LearnedFromYou, _sleepControl.GetLearnedAdjustments(),
            a => a.Id, r => r.Id,
            a => new LearnedAdjustmentRowViewModel(a),
            (_, _) => { });
        HasLearnedFromYou = LearnedFromYou.Count > 0;

        CollectionSync.Sync(
            LearningChanges, _sleepControl.GetRecentLearningChanges(),
            e => e.Id, r => r.Id,
            e => new LearningChangeRowViewModel(e, _inlineConfirm),
            (_, _) => { });
        HasLearningChanges = LearningChanges.Count > 0;
        HasNoLearningChanges = LearningChanges.Count == 0;

        CollectionSync.Sync(
            LockedOrIgnoredItems, _sleepControl.GetLockedOrIgnoredItems(),
            i => i.Key, r => r.Key,
            i => new LockedOrIgnoredRowViewModel(i),
            (r, i) => r.UpdateFrom(i));
        LockedOrIgnoredCount = LockedOrIgnoredItems.Count;
        HasLockedOrIgnored = LockedOrIgnoredCount > 0;
        HasNoLockedOrIgnored = !HasLockedOrIgnored;

        OnPropertyChanged(nameof(ShowRecentEmptyState));
        OnPropertyChanged(nameof(ShowRecentList));
        OnPropertyChanged(nameof(ShowLockedEmptyState));
        OnPropertyChanged(nameof(ShowLockedList));
    }

    [RelayCommand]
    private void ApplyGameLists()
    {
        var allow = ParseListText(GameAllowlistText);
        var ignore = ParseListText(GameIgnoreListText);
        _sleepControl.UpdateSettings(s =>
        {
            s.GameFilters ??= new GameFilterLists();
            s.GameFilters.Allowlist = allow;
            s.GameFilters.IgnoreList = ignore;
        });

        GameAllowlistText = string.Join(", ", allow);
        GameIgnoreListText = string.Join(", ", ignore);
        _lastSavedFilterSignature = BuildFilterSignature(_sleepControl.Settings.GameFilters);
        _showFeedback($"Updated game filter lists (Allowlist: {allow.Count}, Ignore List: {ignore.Count}).", false);
    }

    public void ReloadFromSettings() => LoadFromSettings(_sleepControl.Settings);

    private void LoadFromSettings(SleepControlSettings s)
    {
        _isLoadingFromService = true;
        try
        {
            var h = s.Heuristic;
            var p = s.PresenceAndMedia ?? new PresenceAndMediaPolicy();
            CurrentMode = s.Mode;
            Sensitivity = h.Sensitivity;
            SleepAction = p.SleepAction;
            PreSleepWarningSeconds = Math.Clamp(p.PreSleepWarningSeconds, 0, 120);
            FollowWindowsTimers = h.FollowWindowsTimers;
            CustomQuietMinutesAc = Math.Clamp(h.CustomQuietMinutesAc, 0, 240);
            CustomQuietMinutesBattery = Math.Clamp(h.CustomQuietMinutesBattery, 0, 240);
            LowBatteryForceSleepPercent = h.LowBatteryForceSleepPercent <= 0 ? 0 : Math.Clamp(h.LowBatteryForceSleepPercent, 5, 40);
            AllowDisplayOffDuringBackgroundWork = h.AllowDisplayOffDuringBackgroundWork;
            TurnOffDisplaysBeforeSleep = h.TurnOffDisplaysBeforeSleep;
            MouseJitterTolerancePx = Math.Clamp(p.MouseJitterTolerancePx, 0, 50);
            DownWeightStuckNonAllowedRequests = h.DownWeightStuckNonAllowedRequests;
            StuckRequestThresholdMinutes = Math.Clamp(h.StuckRequestThresholdMinutes, 5, 240);
            StuckDisplayRequestThresholdMinutes = Math.Clamp(h.StuckDisplayRequestThresholdMinutes, 15, 240);
            GhostWakeObservationMinutes = Math.Clamp(h.GhostWakeObservationMinutes, 1, 15);
            RepeatGhostWakeThreshold = Math.Clamp(h.RepeatGhostWakeThreshold, 2, 10);
            PostGhostWakeFastSleepMinutes = Math.Clamp(h.PostGhostWakeFastSleepMinutes, 0, 15);
            EnableTemporarySystemMitigations = h.EnableTemporarySystemMitigations;
            MitigationTtlHours = Math.Clamp(h.MitigationTtlHours, 1, 168);
            EnableGpuSignal = h.EnableGpuSignal;
            EnableDiskIoSignal = h.EnableDiskIoSignal;
            EnableAdaptiveRoutineLearning = h.EnableAdaptiveRoutineLearning;
            EnableGameDetection = p.EnableGameDetection;
            UnattendedGameFallbackMinutes = Math.Clamp(p.UnattendedGameFallbackMinutes, 0, 480);
            EndMediaLeftPlaying = h.EndMediaLeftPlaying;
            AdaptiveHibernate = h.AdaptiveHibernate;
            AdaptiveHibernateOnAc = h.AdaptiveHibernateOnAc;
            OnPropertyChanged(nameof(AdaptiveHibernateDescription));
            KeepDecisionLog = h.KeepDecisionLog;
            MediaLeftPlayingMinutes = Math.Clamp(h.MediaLeftPlayingMinutes, 30, 480);
            GameAltTabGraceSeconds = Math.Clamp(p.GameAltTabGraceSeconds, 0, 300);
            RespectActiveRdpSession = p.RespectActiveRdpSession;
            RdpIdleFallbackMinutes = Math.Clamp(p.RdpIdleFallbackMinutes, 0, 480);
            StreamEndedGraceMinutes = Math.Clamp(p.StreamEndedGraceMinutes, 0, 60);
            StreamClientIdleMinutes = Math.Clamp(p.StreamClientIdleMinutes, 0, 480);
            StreamIdleFallbackMinutes = Math.Clamp(p.StreamIdleFallbackMinutes, 0, 480);
            SharedPolicySummaryText = FormatSharedPolicySummary(p);
            GameAllowlistText = string.Join(", ", s.GameFilters?.Allowlist ?? []);
            GameIgnoreListText = string.Join(", ", s.GameFilters?.IgnoreList ?? []);
            _lastSavedFilterSignature = BuildFilterSignature(s.GameFilters);
            RestoreHeuristicOnStartup = s.StartupBehavior == StartupBehavior.StartHeuristic;
            UpdateHibernateWarningBanner();
        }
        finally
        {
            _isLoadingFromService = false;
        }
    }

    private void Persist()
    {
        if (_isLoadingFromService)
        {
            return;
        }

        _sleepControl.UpdateSettings(s =>
        {
            var h = s.Heuristic;
            h.Sensitivity = Sensitivity;
            h.FollowWindowsTimers = FollowWindowsTimers;
            h.CustomQuietMinutesAc = Math.Clamp(CustomQuietMinutesAc, 0, 240);
            h.CustomQuietMinutesBattery = Math.Clamp(CustomQuietMinutesBattery, 0, 240);
            h.LowBatteryForceSleepPercent = LowBatteryForceSleepPercent <= 0 ? 0 : Math.Clamp(LowBatteryForceSleepPercent, 5, 40);
            h.AllowDisplayOffDuringBackgroundWork = AllowDisplayOffDuringBackgroundWork;
            h.TurnOffDisplaysBeforeSleep = TurnOffDisplaysBeforeSleep;
            h.DownWeightStuckNonAllowedRequests = DownWeightStuckNonAllowedRequests;
            h.StuckRequestThresholdMinutes = Math.Clamp(StuckRequestThresholdMinutes, 5, 240);
            h.StuckDisplayRequestThresholdMinutes = Math.Clamp(StuckDisplayRequestThresholdMinutes, 15, 240);
            h.GhostWakeObservationMinutes = Math.Clamp(GhostWakeObservationMinutes, 1, 15);
            h.RepeatGhostWakeThreshold = Math.Clamp(RepeatGhostWakeThreshold, 2, 10);
            h.PostGhostWakeFastSleepMinutes = Math.Clamp(PostGhostWakeFastSleepMinutes, 0, 15);
            h.EnableTemporarySystemMitigations = EnableTemporarySystemMitigations;
            h.MitigationTtlHours = Math.Clamp(MitigationTtlHours, 1, 168);
            h.EnableGpuSignal = EnableGpuSignal;
            h.EnableDiskIoSignal = EnableDiskIoSignal;
            h.EnableAdaptiveRoutineLearning = EnableAdaptiveRoutineLearning;
            h.EndMediaLeftPlaying = EndMediaLeftPlaying;
            h.AdaptiveHibernate = AdaptiveHibernate;
            h.AdaptiveHibernateOnAc = AdaptiveHibernateOnAc;
            h.KeepDecisionLog = KeepDecisionLog;
            h.MediaLeftPlayingMinutes = Math.Clamp(MediaLeftPlayingMinutes, 30, 480);
        });
    }

    private static string FormatSharedPolicySummary(PresenceAndMediaPolicy p) =>
        $"Action: {KeepAwakeViewModel.FormatPowerActionLabel(p.SleepAction)} · Warning: {p.PreSleepWarningSeconds}s · Jitter: {p.MouseJitterTolerancePx}px · " +
        $"Games: {(p.EnableGameDetection ? "On" : "Off")} · Remote Desktop: {(p.RespectActiveRdpSession ? "On" : "Off")}";

    private void ApplyLiveState(SleepControlLiveState live)
    {
        if (CurrentMode != live.Mode)
        {
            CurrentMode = live.Mode;
            OnPropertyChanged(nameof(IsMonitorOnlySelected));
            OnPropertyChanged(nameof(IsKeepAwakeSelected));
            OnPropertyChanged(nameof(IsAutoSleepSelected));
            OnPropertyChanged(nameof(IsHeuristicSelected));
        }

        var shared = live.Settings.PresenceAndMedia ?? new PresenceAndMediaPolicy();
        var summary = FormatSharedPolicySummary(shared);
        if (!string.Equals(SharedPolicySummaryText, summary, StringComparison.Ordinal))
        {
            SharedPolicySummaryText = summary;
        }
        if (SleepAction != shared.SleepAction || EnableGameDetection != shared.EnableGameDetection || RespectActiveRdpSession != shared.RespectActiveRdpSession)
        {
            _isLoadingFromService = true;
            try
            {
                SleepAction = shared.SleepAction;
                EnableGameDetection = shared.EnableGameDetection;
                RespectActiveRdpSession = shared.RespectActiveRdpSession;
                UpdateHibernateWarningBanner();
            }
            finally
            {
                _isLoadingFromService = false;
            }
        }

        var expectedRestore = live.Settings.StartupBehavior == StartupBehavior.StartHeuristic;
        if (RestoreHeuristicOnStartup != expectedRestore)
        {
            _isLoadingFromService = true;
            RestoreHeuristicOnStartup = expectedRestore;
            _isLoadingFromService = false;
        }

        ExecutionStateBadge = live.ExecutionStateSummary;
        SelectedTechnicalDetails = live.HeuristicTechnicalDetails;

        var game = live.Telemetry.GameDetection;
        LiveGameSummaryText = game is { IsGameDetected: true }
            ? $"Game detected: {game.ProcessName} ({HeuristicAutoSleepEvaluator.FormatGameDetail(game)})"
            : EnableGameDetection
                ? "No active game detected"
                : "Game detection disabled";

        var rdp = live.Telemetry.RemoteSession;
        LiveRdpSummaryText = rdp is { IsRdpSessionActive: true }
            ? $"Active RDP session{(string.IsNullOrWhiteSpace(rdp.ClientName) ? string.Empty : $" ({rdp.ClientName})")}"
            : RespectActiveRdpSession
                ? "Local console / No active RDP session"
                : "RDP awareness disabled";

        var currentFilterSig = BuildFilterSignature(live.Settings.GameFilters);
        if (!string.Equals(currentFilterSig, _lastSavedFilterSignature, StringComparison.Ordinal))
        {
            GameAllowlistText = string.Join(", ", live.Settings.GameFilters?.Allowlist ?? []);
            GameIgnoreListText = string.Join(", ", live.Settings.GameFilters?.IgnoreList ?? []);
            _lastSavedFilterSignature = currentFilterSig;
        }

        if (live.SevenDayOutcomes is { } outcomes)
        {
            SevenDayOutcomesText = $"{outcomes.PrematureSleeps} premature {(outcomes.PrematureSleeps == 1 ? "sleep" : "sleeps")} · {outcomes.AwakeWhileAwayMinutes:F0}m awake while away";
            SevenDayOutcomesDetailText = $"Last {outcomes.Days} days ({outcomes.Sleeps} {(outcomes.Sleeps == 1 ? "sleep" : "sleeps")} recorded)";
        }

        if (live.LearningConfidence is { } confidence)
        {
            LearningConfidenceText = confidence.Label;
            LearningConfidenceDetailText = confidence.Detail;
            LearningConfidencePlainText = string.IsNullOrWhiteSpace(confidence.PlainEnglishLabel)
                ? (confidence.IsStillLearning ? $"Still learning ({confidence.LocalBreakCount} of {confidence.TargetBreakCount} breaks)" : $"Well calibrated ({confidence.LocalBreakCount} breaks learned)")
                : confidence.PlainEnglishLabel;
            LearningConfidencePlainDetailText = string.IsNullOrWhiteSpace(confidence.PlainEnglishDetail)
                ? "Refines automatically as you step away"
                : confidence.PlainEnglishDetail;
        }

        if (live.HeuristicEval is { } eval)
        {
            PhaseBadgeText = FormatPhase(eval.Phase);
            ModeBannerTitle = "Heuristic Auto-Sleep Active (Autopilot)";
            ModeBannerSubtitle = eval.PlainEnglishSummary;
            DecisionReasonText = eval.DecisionReason ?? string.Empty;
            HasDecisionReason = !string.IsNullOrWhiteSpace(DecisionReasonText);
            BaselineMaturityPercent = eval.BaselineMaturityPercent;
            BaselineStatusText = eval.IsWarmingUp
                ? "Still learning this PC's quiet levels — adapts quickly at first, then keeps adjusting"
                : "Tuned to this PC's quiet levels — keeps adjusting as your background load changes";
            BaselineHeadlineText = eval.IsWarmingUp ? "Learning your PC" : "Tuned to your PC";
            BaselineDetailText = eval.IsLearningQuietBaselineNow
                ? $"Learning quiet levels now · {eval.ActivityContextLabel}"
                : $"Learns whenever the PC sits idle · {eval.ActivityContextLabel}";
            SignalHealthSubtitleText = eval.IsLearningQuietBaselineNow
                ? "Learning quiet levels from idle telemetry now (saved across reboots) · Noisy signals auto-prune."
                : "Quiet levels learn whenever the PC sits idle (saved across reboots) · Noisy signals auto-prune.";
            CompositeScoreText = $"{eval.CompositeWorkScore:F2} (hold ≥ {eval.HoldThreshold:F2} / release ≤ {eval.ReleaseThreshold:F2})";
            CompositeScoreValueText = $"{eval.CompositeWorkScore:F2}";
            CompositeThresholdsText = $"Hold ≥ {eval.HoldThreshold:F2} · Release ≤ {eval.ReleaseThreshold:F2}";
            QuietWindowText = eval.Phase == HeuristicPhase.BackgroundWork
                ? "Paused during background work"
                : $"{KeepAwakeRuleEvaluator.FormatTimeSpanCompact(eval.QuietElapsed)} / {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(eval.QuietTarget)}";
            HasSessionPatience = eval.SessionExtraPatienceMinutes >= 0.5;
            SessionPatienceDetailText = HasSessionPatience
                ? $"+{eval.SessionExtraPatienceMinutes:F0}m session patience (decays over active use)"
                : string.Empty;

            HasAllowedRequestBanner = !string.IsNullOrWhiteSpace(eval.AllowedExternalRequestNote);
            AllowedRequestBannerText = eval.AllowedExternalRequestNote ?? string.Empty;

            HasStuckRequestBanner = !string.IsNullOrWhiteSpace(eval.StuckExternalRequestNote);
            StuckRequestBannerText = eval.StuckExternalRequestNote ?? string.Empty;

            HasPostWakeBanner = !string.IsNullOrWhiteSpace(eval.PostWakeObservationNote);
            PostWakeBannerText = eval.PostWakeObservationNote ?? string.Empty;

            HasGameStatusBanner = !string.IsNullOrWhiteSpace(eval.GameStatusNote);
            GameStatusBannerText = eval.GameStatusNote ?? string.Empty;

            HasRdpStatusBanner = !string.IsNullOrWhiteSpace(eval.RdpStatusNote);
            RdpStatusBannerText = eval.RdpStatusNote ?? string.Empty;

            HasPowerPlanConflictBanner = !string.IsNullOrWhiteSpace(eval.PowerPlanConflictNote);
            PowerPlanConflictBannerText = eval.PowerPlanConflictNote ?? string.Empty;

            var routineParts = new List<string>();
            if (eval.IsPostJobCooldownActive)
                routineParts.Add("Post-job cooldown active (sleeping sooner after completed workload)");
            if (eval.IsOsMaintenanceDampened)
                routineParts.Add("OS background maintenance dampened (10m cap)");
            HasRoutineStatusBanner = routineParts.Count > 0;
            RoutineStatusBannerText = string.Join(" · ", routineParts);

            if (eval.Narrative is { } narrative)
            {
                NarrativeYourActivityText = narrative.YourActivity;
                NarrativeBackgroundActivityText = narrative.BackgroundActivity;
                NarrativeYourRoutineText = narrative.YourRoutine;
            }
            else
            {
                NarrativeYourActivityText = eval.PlainEnglishSummary;
                NarrativeBackgroundActivityText = eval.HoldOrQuietReason;
                NarrativeYourRoutineText = eval.RoutineWindowNote ?? "Using your starting wait times while WakeGuard learns your routine.";
            }

            if (eval.WaitReceipt is { } receipt)
            {
                CollectionSync.Sync(
                    WaitTimeFactors, receipt.Factors,
                    f => $"{f.Label}|{f.ValueText}|{f.PlainReason}",
                    f => $"{f.Label}|{f.ValueText}|{f.PlainReason}",
                    f => f,
                    (_, _) => { });
                WaitReceiptPlanText = receipt.ResultingPlanText;
            }
            else
            {
                WaitTimeFactors.Clear();
                WaitReceiptPlanText = $"Sleep at {KeepAwakeRuleEvaluator.FormatTimeSpanCompact(eval.QuietTarget)}";
            }

            // Update rows in place (not Clear + Add) so tooltips stay open across refreshes
            CollectionSync.Sync(
                SignalRows, eval.Signals,
                s => s.SignalKey, r => r.Score.SignalKey,
                s => new HeuristicSignalRowViewModel { Score = s },
                (r, s) => r.Score = s);
            CollectionSync.Sync(
                ActiveMitigations, eval.ActiveMitigations ?? [],
                m => m.MitigationId, r => r.MitigationId,
                m => new HeuristicMitigationRowViewModel(_inlineConfirm) { Record = m },
                (r, m) => r.Record = m);
            CollectionSync.Sync(
                RecentGhostWakes, eval.RecentGhostWakes ?? [],
                g => $"{g.WakeTimeUtc.UtcTicks}|{g.CanonicalWakeSource}",
                r => $"{r.WakeTimeUtc.UtcTicks}|{r.CanonicalWakeSource}",
                g => new GhostWakeRowViewModel(g),
                (_, _) => { });

            HasActiveMitigations = ActiveMitigations.Count > 0;
            HasRecentGhostWakes = RecentGhostWakes.Count > 0;
        }
        else
        {
            SignalRows.Clear();
            ActiveMitigations.Clear();
            RecentGhostWakes.Clear();
            PhaseBadgeText = live.Mode == SleepControlMode.MonitorOnly ? "Monitor Only" : $"In {live.Mode}";
            ModeBannerTitle = live.Mode == SleepControlMode.MonitorOnly
                ? "Heuristic Auto-Sleep Disarmed (Monitor Only)"
                : $"Paused — {live.Mode} Mode Is Active";
            ModeBannerSubtitle = "Activating Heuristic Auto-Sleep automatically turns off manual Keep Awake and Auto-Sleep Guard rules so modes never overlap.";
            BaselineHeadlineText = "Paused";
            BaselineDetailText = "Paused while another mode is active";
            SignalHealthSubtitleText = "Quiet levels learn whenever the PC sits idle (saved across reboots) · Noisy signals auto-prune.";
            CompositeScoreValueText = "—";
            CompositeThresholdsText = "Paused";
            QuietWindowText = "Inactive";
            HasSessionPatience = false;
            SessionPatienceDetailText = string.Empty;
            DecisionReasonText = string.Empty;
            HasDecisionReason = false;
            HasAllowedRequestBanner = false;
            HasStuckRequestBanner = false;
            HasPostWakeBanner = false;
            HasGameStatusBanner = false;
            HasRdpStatusBanner = false;
            HasPowerPlanConflictBanner = false;
            PowerPlanConflictBannerText = string.Empty;
            HasRoutineStatusBanner = false;
            RoutineStatusBannerText = string.Empty;
            HasActiveMitigations = false;
            HasRecentGhostWakes = false;
            NarrativeYourActivityText = "Heuristic Auto-Sleep is paused while another mode is active.";
            NarrativeBackgroundActivityText = "Background holds and power locks aren't judged right now.";
            NarrativeYourRoutineText = "Your learned schedule is saved and ready whenever you switch back.";
            WaitTimeFactors.Clear();
            WaitReceiptPlanText = "Switch to Heuristic Auto-Sleep to see your live wait-time plan.";
        }

        // Lessons and Locked & Ignored items stay listed (and reversible) while Heuristic is paused
        RefreshLockedAndLearningLists();

        UpdateHibernateWarningBanner();
        OnPropertyChanged(nameof(HasAnySituationalBanner));
        OnPropertyChanged(nameof(IsPhaseOk));
        OnPropertyChanged(nameof(IsPhaseAccent));
        OnPropertyChanged(nameof(IsPhaseWarn));
    }

    private void UpdateHibernateWarningBanner()
    {
        var showWarn = (SleepAction == PowerCompletionAction.Hibernate
                        || (AdaptiveHibernate && AdaptiveHibernateOnAc))
                       && !_sleepControl.IsHibernateAvailable;
        HasHibernateWarningBanner = showWarn;
        HibernateWarningBannerText = showWarn
            ? "Hibernate is disabled in Windows — Heuristic will automatically fall back to Sleep unless you enable Hibernate in Windows Power Options."
            : string.Empty;
        OnPropertyChanged(nameof(HasAnySituationalBanner));
    }

    private static List<string> ParseListText(string? raw) =>
        GameDetectionClassifier.NormalizeFilterEntries(
            (raw ?? string.Empty).Split([',', '\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries));

    private static string BuildFilterSignature(GameFilterLists? filters) =>
        filters is null
            ? "|"
            : $"{string.Join(",", filters.Allowlist)}|{string.Join(",", filters.IgnoreList)}";

    private static string FormatPhase(HeuristicPhase phase) =>
        phase switch
        {
            HeuristicPhase.ActiveUse => "Active Use",
            HeuristicPhase.BackgroundWork => "Background Work (Hold)",
            HeuristicPhase.QuietObservation => "Quiet Window",
            HeuristicPhase.DisplayDimmed => "Displays Off (Quiet)",
            HeuristicPhase.PreSleepCountdown => "Pre-Sleep Countdown",
            _ => "Disarmed"
        };
}
