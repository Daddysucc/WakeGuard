using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// The Signal Health rows beyond CPU / GPU / Network / Disk I/O and Wakelocks: everything else that can keep the PC
/// awake (media, calls, the screen, a game, a remote session, Allowed apps, a recurring job), described in plain
/// words: who, why it counts, and how long until it stops counting. They're built after each decision from facts the
/// evaluation recorded, carry no weight and never change a decision; they only explain it.
/// </summary>
public sealed partial class HeuristicAutoSleepEvaluator
{
    public const string ContextRowPrefix = "Ctx.";

    private sealed record TickFacts(
        HeuristicConfig Config,
        SystemTelemetrySnapshot Telemetry,
        DateTimeOffset NowUtc,
        TimeSpan InputIdle,
        string? VetoReason,
        GameDetectionSnapshot? Game,
        bool GamePastFallback,
        bool GameUnattended,
        bool GameBehindLock,
        bool GameAfterStream,
        double GameFallbackMinutes,
        bool GameFallbackLearned,
        RemoteSessionSnapshot? Remote,
        bool RemoteHolding,
        DateTimeOffset? StreamEndedUtc,
        bool StreamLeftUntouched,
        string? StreamClient,
        bool StreamClientLeft,
        int StreamClientMinutes,
        bool StreamClientLearned,
        IReadOnlyList<string> MediaApps,
        double MediaCutoffMinutes,
        bool MediaCutoffLearned,
        double MediaPatienceMinutes,
        bool MediaLeftPlaying,
        IReadOnlyList<ExternalRequestInfo> Allowed,
        IReadOnlyList<ExternalRequestInfo> DisplayRequests);

    private TickFacts? _tickFacts;
    private readonly Dictionary<string, WakelockNote> _wakelockNotes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Records what's happening to a wakelock for the dashboard (the first note for a wakelock wins) and returns its plain-English description.</summary>
    private string NoteWakelock(ExternalRequestInfo r, SystemTelemetrySnapshot t, string state)
    {
        var key = GetCallerKey(r);
        string? seems = IsAudioDriverRequest(r) ? null : InferRequestActivity(r, t, _tracker);
        var description = DescribeRequest(r, t, state, _tracker, seems, hasPreInferredActivity: true);
        if (_wakelockNotes.ContainsKey(key))
        {
            return description;
        }
        var parts = new List<string>(2);
        if (IsAudioDriverRequest(r))
        {
            parts.Add(t.ActiveAudioPlaybackApps.Count > 0
                ? $"Sound playing from {Names(t.ActiveAudioPlaybackApps)}"
                : r.IsSilentAudioDriverRequest ? "Silent audio stream" : "Audio stream open");
        }
        else if (seems is not null)
        {
            parts.Add(char.ToUpperInvariant(seems[0]) + seems[1..]);
        }
        parts.Add(parts.Count == 0 ? char.ToUpperInvariant(state[0]) + state[1..] : state);
        _wakelockNotes[key] = new WakelockNote(FriendlyRequestName(r), string.Join(" · ", parts), description);
        return description;
    }

    // The recurring job Heuristic is currently waiting for, if any
    private RecurringJob? _jobWait;
    private DateTimeOffset _jobWaitUntilUtc;

    /// <summary>
    /// A program as people know it: its own description when WakeGuard can read it ("msedge" → "Microsoft Edge"),
    /// otherwise its program name without the path or ".exe" ("C:\…\HandBrake.exe" → "HandBrake").
    /// </summary>
    public static string FriendlyAppName(string? process)
    {
        if (string.IsNullOrWhiteSpace(process))
        {
            return "an app";
        }
        var name = process.Trim().Trim('"');
        var slash = name.LastIndexOfAny(['\\', '/']);
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }
        return WakeGuard.Core.Interop.AppDisplayNameResolver.TryGet(process, name) ?? name;
    }

    /// <summary>The program's own description ("VLC media player"), when WakeGuard can read it.</summary>
    private static string? DescriptionOf(string? process)
    {
        if (string.IsNullOrWhiteSpace(process))
        {
            return null;
        }
        var key = HeuristicBaselineTracker.AppKey(process);
        return WakeGuard.Core.Interop.AppDisplayNameResolver.TryGet(process, key);
    }

    // What a program's own description says it is: (words to look for, what to call it). First match wins.
    private static readonly (string[] Words, string Kind)[] DescriptionKinds =
    [
        (["media player", "video player", "music player", " player", "player "], "a media player"),
        (["browser"], "a web browser"),
        (["backup", "imaging", "snapshot"], "a backup tool"),
        (["file sync", "sync service", "sync client", "cloud drive", "onedrive", "dropbox", "google drive", "syncthing", "icloud"], "a file sync tool"),
        (["torrent", "download manager", "downloader"], "a download tool"),
        (["update", "updater", "installer", "setup", "install"], "an installer or updater"),
        (["encoder", "transcod", "render", "converter"], "an encoder or renderer"),
        (["recorder", "capture", "broadcast", "streaming"], "a recording or streaming tool"),
        (["antivirus", "anti-malware", "antimalware", "virus", "malware", "defender"], "a security scan"),
        (["powershell", "command processor", "script host", "python", "node.js", "terminal", "console host"], "a script or command-line tool that's running"),
        (["game client", "game launcher"], "a game launcher"),
        (["meeting", "conferenc", "voice", "chat"], "a chat or meeting app"),
        (["service", "host process", "agent", "daemon", "helper"], "a background service or helper"),
    ];

    /// <summary>
    /// An educated guess at what kind of program it is from its own description ("Macrium Reflect Backup" → "a backup
    /// tool"), or null when the description says nothing useful.
    /// </summary>
    public static string? KindFromDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }
        var d = $" {description.Trim()} ";
        foreach (var (words, kind) in DescriptionKinds)
        {
            if (words.Any(w => d.Contains(w, StringComparison.OrdinalIgnoreCase)))
            {
                return kind;
            }
        }
        return null;
    }

    /// <summary>A video player or browser: on the built-in list, learned from use, or saying so in its own description.</summary>
    private bool IsVideoCapableApp(string? app) =>
        !string.IsNullOrWhiteSpace(app)
        && (VideoPlayerOrBrowserProcesses.Contains(HeuristicBaselineTracker.AppKey(app))
            || _tracker.IsLearnedVideoApp(app)
            || KindFromDescription(DescriptionOf(app)) is "a media player" or "a web browser");

    /// <summary>What a screen-only wakelock with nothing else to go on is inferred to be doing.</summary>
    internal const string DisplayOnlyActivity = "asking only to keep the screen on";

    private static readonly HashSet<string> ScriptHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell", "pwsh", "cmd", "wscript", "cscript", "python", "pythonw", "py", "node", "bash", "wsl", "conhost", "windowsterminal",
    };

    private static readonly HashSet<string> UpdatersAndInstallers = new(StringComparer.OrdinalIgnoreCase)
    {
        "msiexec", "trustedinstaller", "tiworker", "wuauclt", "usoclient", "musnotification", "mousocoreworker", "setup",
        "installer", "update", "updater", "googleupdate", "microsoftedgeupdate", "steamservice", "epicgameslauncher",
    };

    /// <summary>
    /// What a wakelock's owner appears to be doing, worked out from what WakeGuard can see when Windows gives no
    /// reason (or as well as one): sound, video, a call, a game, the app you're on, a download, its own CPU and disk
    /// activity, what it has learned about the app, and what kind of program it is. Null when nothing tells.
    /// </summary>
    public static string? InferRequestActivity(ExternalRequestInfo r, SystemTelemetrySnapshot t, HeuristicBaselineTracker? tracker = null)
    {
        if (r.CallerType == CallerType.Driver)
        {
            if (IsAudioDriverRequest(r))
            {
                return t.ActiveAudioPlaybackApps.Count > 0
                    ? $"audio output for {Names(t.ActiveAudioPlaybackApps)}"
                    : "an audio stream is open but nothing is playing";
            }
            return r.CallerName.Contains("usb", StringComparison.OrdinalIgnoreCase)
                ? "a USB device driver keeping its device active"
                : r.CallerName.Contains("network", StringComparison.OrdinalIgnoreCase) || r.CallerName.Contains("wi-fi", StringComparison.OrdinalIgnoreCase)
                    ? "a network driver keeping a connection up"
                    : null;
        }

        var key = HeuristicBaselineTracker.AppKey(r.CallerName);
        bool Same(string? other) => !string.IsNullOrWhiteSpace(other) && HeuristicBaselineTracker.AppKey(other) == key;
        var found = new List<string>();

        if (t.ActiveWebcamApps?.Any(Same) == true) found.Add("using the webcam (likely a call)");
        else if (t.ActiveMicCaptureApps?.Any(Same) == true) found.Add("using the microphone (likely a call)");
        if (t.GameDetection is { IsGameDetected: true } g && Same(g.ProcessName)) found.Add("a game that's running");
        if (t.ActiveAudioPlaybackApps.Any(Same)) found.Add("playing sound");
        if (t.GpuVideoDecodePercent >= 8.0 && (Same(t.ForegroundAppName) || Same(t.FullscreenAppName))) found.Add("playing video");
        if (t.RemoteSession?.StreamingHost is { } host && Same(host.Replace(", learned", string.Empty, StringComparison.Ordinal))) found.Add("streaming this PC to another device");

        if (t.TopNetworkKBps >= 100.0 && Same(t.TopNetworkProcessName))
        {
            found.Add(t.NetworkDownloadKBps >= 100.0 && t.NetworkDownloadKBps >= 2.0 * t.NetworkUploadKBps
                ? $"downloading ({KeepAwakeRuleEvaluator.FormatThroughput(t.TopNetworkKBps)})"
                : t.NetworkUploadKBps >= 100.0 && t.NetworkUploadKBps >= 2.0 * t.NetworkDownloadKBps
                    ? $"uploading ({KeepAwakeRuleEvaluator.FormatThroughput(t.TopNetworkKBps)})"
                    : $"using the network ({KeepAwakeRuleEvaluator.FormatThroughput(t.TopNetworkKBps)})");
        }
        else if (t.TopDiskKBps >= 100.0 && Same(t.TopDiskProcessName))
        {
            found.Add($"reading or writing data ({KeepAwakeRuleEvaluator.FormatThroughput(t.TopDiskKBps)})");
        }
        else if (t.RequestOwnerActivity is { } owners && owners.TryGetValue(GetCallerKey(r), out var own))
        {
            if (own.IoKBps >= OwnerBusyIoKBps) found.Add($"reading or writing data ({KeepAwakeRuleEvaluator.FormatThroughput(own.IoKBps)})");
            else if (own.CpuPercent >= GetOwnerBusyCpuThreshold()) found.Add($"busy ({own.CpuPercent:0.#}% CPU)");
        }
        else if (t.CpuUsagePercent >= 10.0 && Same(t.TopCpuProcessName))
        {
            found.Add($"the busiest app right now ({t.CpuUsagePercent:0}% CPU overall)");
        }

        if (t.IsFullscreenAppActive && Same(t.FullscreenAppName) && found.Count == 0) found.Add("showing fullscreen");
        else if (Same(t.ForegroundAppName) && found.Count == 0) found.Add("the app you're using right now");

        if (tracker is not null && found.Count < 2)
        {
            if (tracker.IsLearnedStreamingHost(key)) found.Add("an app learned to stream this PC");
            else if (tracker.IsLearnedGame(key)) found.Add("an app learned to be a game");
            else if (tracker.IsLearnedVideoApp(key)) found.Add("an app learned to play video");
            else if (tracker.IsLearnedCreativeApp(key)) found.Add("an app learned to be a creative/dev tool");
            if (tracker.State.RecurringJobs.ContainsKey(key)) found.Add("an app that runs jobs while you're away");
            switch (tracker.GetAppCare(key))
            {
                case AppCareVerdict.Protected: found.Add("learned: you care when it works"); break;
                case AppCareVerdict.Background: found.Add("learned: its background work doesn't matter to you"); break;
            }
        }

        if (found.Count == 0)
        {
            // Known names first, then what the program says it is, then what kind of caller it is
            if (ScriptHosts.Contains(key)) found.Add("a script or command-line tool that's running");
            else if (UpdatersAndInstallers.Contains(key) || key.Contains("update", StringComparison.Ordinal) || key.Contains("setup", StringComparison.Ordinal)) found.Add("an installer or updater");
            else if (r.CallerType == CallerType.Process && KindFromDescription(DescriptionOf(r.CallerName)) is { } kind) found.Add($"{kind} (from its description)");
            else if (r.CallerType == CallerType.Service || key == "svchost") found.Add("a Windows service doing background work");
        }
        if (found.Count == 0)
        {
            var fromFlags = r.RequestFlags == PowerRequestTypeFlags.Display
                ? DisplayOnlyActivity
                : r.RequestFlags.HasFlag(PowerRequestTypeFlags.AwayMode)
                    ? "uses away mode (media serving or recording)"
                    : r.RequestFlags == PowerRequestTypeFlags.Execution
                        ? "keeping itself running in the background"
                        : t.RequestOwnerActivity?.ContainsKey(GetCallerKey(r)) == true
                            ? "idle, with no sign of what it's for (possibly left over by an app that didn't release it)"
                            : null;
            if (fromFlags is not null) found.Add(fromFlags);
        }
        return found.Count == 0 ? null : string.Join(", ", found.Distinct(StringComparer.Ordinal).Take(2));
    }

    private static string Minutes(double minutes) =>
        minutes >= 60 ? $"{(int)(minutes / 60)}h {(int)(minutes % 60)}m" : $"{Math.Max(0, (int)minutes)} min";

    private static HeuristicSignalScore ContextRow(
        string key, string name, string reading, string limit, bool holding, string notes, string description,
        IReadOnlyList<string> details, bool isUnjudged = false) =>
        new(
            SignalKey: ContextRowPrefix + key,
            DisplayName: name,
            CurrentReadingText: reading,
            BaselineText: limit,
            ActivityScore: 0,
            ReliabilityWeight: 0,
            EffectiveContribution: 0,
            Status: holding ? SignalReliabilityStatus.Active : SignalReliabilityStatus.DownWeighted,
            IsRelativeSurge: false,
            ReasonText: notes,
            Description: description,
            DetailLines: details,
            IsUnjudged: isUnjudged);

    private static string Names(IEnumerable<string> apps)
    {
        var names = apps.Select(FriendlyAppName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count == 0 ? "—" : string.Join(", ", names.Take(2)) + (names.Count > 2 ? $" +{names.Count - 2}" : "");
    }

    /// <summary>Plainer notes for the four learned load signals, naming the app behind the load where it's known.</summary>
    private static HeuristicSignalScore DescribeLoadRow(HeuristicSignalScore s, SystemTelemetrySnapshot t)
    {
        if (s.Status == SignalReliabilityStatus.Unavailable)
        {
            return s;
        }
        string? extra = null;
        switch (s.SignalKey)
        {
            case HeuristicBaselineTracker.KeyCpu when t.CpuUsagePercent >= 3.0 && !string.IsNullOrWhiteSpace(t.TopCpuProcessName):
                extra = $"mostly {FriendlyAppName(t.TopCpuProcessName)}";
                break;
            case HeuristicBaselineTracker.KeyNetworkDown:
            case HeuristicBaselineTracker.KeyNetworkUp:
            case HeuristicBaselineTracker.KeyNetwork:
                if (t.TopNetworkKBps >= 100.0 && !string.IsNullOrWhiteSpace(t.TopNetworkProcessName))
                {
                    extra = $"mostly {FriendlyAppName(t.TopNetworkProcessName)}";
                }
                break;
            case HeuristicBaselineTracker.KeyDiskIo when t.TopDiskKBps >= 100.0 && t.DiskIoMBps >= 1.0 && !string.IsNullOrWhiteSpace(t.TopDiskProcessName):
                extra = $"mostly {FriendlyAppName(t.TopDiskProcessName)}";
                break;
        }
        return extra is null || s.ReasonText.Contains("mostly ", StringComparison.Ordinal)
            ? s
            : s with { ReasonText = $"{s.ReasonText} · {extra}" };
    }

    private List<HeuristicSignalScore> BuildContextRows()
    {
        var rows = new List<HeuristicSignalScore>();
        if (_tickFacts is not { } f)
        {
            return rows;
        }
        var t = f.Telemetry;
        var veto = f.VetoReason;
        var atPc = veto is "recent keyboard or mouse input" or "active game controller input";
        var screenCounts = !t.IsSessionLocked && t.DisplayPowerState != DisplayState.Off;
        var visualCutoff = Math.Clamp(f.Config.StuckDisplayRequestThresholdMinutes, 15, 240);
        var untouched = Minutes(f.InputIdle.TotalMinutes);

        // ---- Media: sound and video
        var media = new List<string>();
        var audioStates = new Dictionary<string, (string Name, string State, bool Holding)>(StringComparer.OrdinalIgnoreCase);
        var mediaHolding = false;
        foreach (var app in f.MediaApps)
        {
            string state;
            if (f.MediaLeftPlaying)
            {
                state = $"left playing with nobody touching the PC for {untouched}, so it no longer keeps the PC awake (turn off \"media left playing\" in Heuristic settings to change this)";
            }
            else if (!f.Config.EndMediaLeftPlaying)
            {
                state = "keeps the PC awake for as long as it plays (\"media left playing\" is off)";
                mediaHolding = true;
            }
            else
            {
                var basis = (f.MediaCutoffLearned ? ", learned from your habits" : string.Empty)
                    + (f.MediaPatienceMinutes >= 1 ? $", +{f.MediaPatienceMinutes:0}m after you objected before" : string.Empty);
                state = atPc
                    ? $"keeps the PC awake; if it's left playing with nobody touching the PC for {Minutes(f.MediaCutoffMinutes)}{basis}, it stops counting"
                    : $"keeps the PC awake; untouched for {untouched} of {Minutes(f.MediaCutoffMinutes)}{basis}, then it stops counting";
                mediaHolding = true;
            }
            media.Add($"{FriendlyAppName(app)}: playing sound · {state}");
            audioStates[HeuristicBaselineTracker.AppKey(app)] = (FriendlyAppName(app), state, mediaHolding && !f.MediaLeftPlaying);
        }
        // Video from an app that's also playing sound replaces its sound line: one line per app
        void AddVideo(string app, string what, string how, string visualState)
        {
            if (audioStates.TryGetValue(HeuristicBaselineTracker.AppKey(app), out var audio))
            {
                media.Remove($"{audio.Name}: playing sound · {audio.State}");
                media.Insert(0, $"{FriendlyAppName(app)}: {what} with sound ({how}) · {audio.State}");
                mediaHolding |= audio.Holding || visualState.StartsWith("keeps", StringComparison.Ordinal);
                return;
            }
            media.Insert(0, $"{FriendlyAppName(app)}: {what} ({how}) · {visualState}");
            mediaHolding |= visualState.StartsWith("keeps", StringComparison.Ordinal);
        }
        if (f.MediaApps.Count == 0 && veto is { } v && v.StartsWith("post-audio grace", StringComparison.Ordinal))
        {
            media.Add($"{_lastAudioLabel}: sound just stopped · held for a few more seconds in case it resumes");
            mediaHolding = true;
        }
        var fullscreen = t.IsFullscreenAppActive && !string.IsNullOrWhiteSpace(t.FullscreenAppName) ? t.FullscreenAppName : null;
        var fullscreenIsGame = fullscreen is not null && MatchesGameProcess(fullscreen, f.Game?.ProcessName);
        bool IsVideoApp(string? app) => IsVideoCapableApp(app);
        string HowKnown(string app) => VideoPlayerOrBrowserProcesses.Contains(HeuristicBaselineTracker.AppKey(app))
            ? "a known video player or browser"
            : _tracker.IsLearnedVideoApp(app)
                ? "recognised as a video app from how you use it"
                : $"{KindFromDescription(DescriptionOf(app))}, from its description";
        string VisualState()
        {
            if (f.MediaLeftPlaying) return "left playing with nobody at the PC, so it no longer counts";
            if (!screenCounts) return "doesn't count while the PC is locked or the screen is off";
            if (veto is null) return "not counting right now";
            var counted = _nonGameFullscreenQuietElapsed.TotalMinutes;
            return counted >= visualCutoff
                ? $"nothing else has happened for {visualCutoff} min, so it no longer counts"
                : counted >= 1
                    ? $"keeps the PC awake; with nothing else happening for {Minutes(counted)} of {visualCutoff} min, then it stops counting"
                    : "keeps the PC awake while it's on screen";
        }
        var videoFullscreen = fullscreen is not null && !fullscreenIsGame && (IsVideoApp(fullscreen) || t.GpuVideoDecodePercent >= 12.0);
        if (videoFullscreen)
        {
            AddVideo(fullscreen!, "video fullscreen", IsVideoApp(fullscreen) ? HowKnown(fullscreen!) : $"the graphics card is decoding video, {t.GpuVideoDecodePercent:0}%", VisualState());
        }
        else if (fullscreen is null && t.GpuVideoDecodePercent >= 12.0 && IsVideoApp(t.ForegroundAppName))
        {
            AddVideo(t.ForegroundAppName!, "video playing in the window you're on", $"graphics card decoding video, {t.GpuVideoDecodePercent:0}%; {HowKnown(t.ForegroundAppName!)}", VisualState());
        }
        if (media.Count > 0)
        {
            var mediaNames = f.MediaApps.Concat(videoFullscreen ? [fullscreen!] : []).ToList();
            if (mediaNames.Count == 0 && t.ForegroundAppName is { } fg) mediaNames.Add(fg);
            rows.Add(ContextRow(
                "Media", "Media", Names(mediaNames),
                f.Config.EndMediaLeftPlaying && f.MediaApps.Count > 0 ? $"Left playing: {Minutes(f.MediaCutoffMinutes)}" : "While it plays",
                mediaHolding, media[0] + (media.Count > 1 ? $" (+{media.Count - 1} more; hover for details)" : string.Empty),
                "Sound and video playing. They keep the PC awake while they play; media left playing with nobody touching the PC stops counting after a while (learned from your habits).",
                media));
        }

        // ---- Calls: microphone and webcam
        var mics = t.ActiveMicCaptureApps ?? [];
        var cams = t.ActiveWebcamApps ?? [];
        if (mics.Count > 0 || cams.Count > 0)
        {
            var silentFor = _silentCaptureQuietElapsed.TotalMinutes;
            var cutoff = SilentCaptureCutoff.TotalMinutes;
            var counting = silentFor < cutoff;
            var state = !counting
                ? $"no sound or network traffic for {cutoff:0}+ min (likely left open, not a call), so it no longer counts"
                : silentFor >= 1
                    ? $"no sound or network traffic for {Minutes(silentFor)} of {cutoff:0} min, then it stops counting (an open mic or camera left alone)"
                    : "a call: holds the PC awake for as long as it lasts";
            var lines = cams.Select(a => $"{FriendlyAppName(a)}: using the webcam · {state}")
                .Concat(mics.Where(m => !cams.Contains(m, StringComparer.OrdinalIgnoreCase)).Select(a => $"{FriendlyAppName(a)}: using the microphone · {state}"))
                .ToList();
            rows.Add(ContextRow(
                "Calls", "Calls", Names(cams.Concat(mics)), $"Silent: {cutoff:0}m", counting, lines[0],
                "Apps using your microphone or webcam. A call keeps the PC awake for as long as it lasts; a mic or camera left open with no sound or network traffic stops counting.",
                lines));
        }

        // ---- Screen: presentation mode, other fullscreen apps, screen wakelocks
        var screen = new List<string>();
        var screenHolding = false;
        var screenUnjudged = false;
        if (string.Equals(t.UserNotificationStateText, "PresentationMode", StringComparison.Ordinal))
        {
            var activePresenting = !t.IsSessionLocked;
            screen.Add($"Presentation mode is on{(fullscreen is not null ? $" ({FriendlyAppName(fullscreen)})" : string.Empty)} · " + (activePresenting
                ? "keeps the screen and PC awake while you present"
                : "doesn't count while the PC is locked"));
            screenHolding |= activePresenting;
        }
        else if (fullscreen is not null && !fullscreenIsGame && !videoFullscreen)
        {
            var vs = VisualState();
            screen.Add($"{FriendlyAppName(fullscreen)}: fullscreen · {vs}");
            if (vs.StartsWith("keeps", StringComparison.Ordinal))
                screenHolding = true;
            else if (atPc)
                screenUnjudged = true;
        }
        foreach (var dr in f.DisplayRequests)
        {
            var key = GetCallerKey(dr);
            string state;
            if (HasNonProbingActiveMitigation(key, MitigationKind.SoftStuckRequest, MitigationKind.TemporaryRequestOverride, WakelockRequestScope.DisplayOnly))
            {
                state = "judged stuck: ignored for now, so the screen can turn off (temporary; it ends on its own)";
            }
            else if (veto is not null)
            {
                state = atPc ? "not judged while you're using the PC" : $"not judged while something else keeps the PC awake ({veto})";
                screenUnjudged = true;
            }
            else if (_perCallerDisplayQuietElapsed.TryGetValue(key, out var quiet) && quiet > TimeSpan.Zero)
            {
                double effCutoff;
                if (_displayHorizonCache.TryGetValue(key, out var cachedHorizon))
                {
                    effCutoff = Math.Max(1.0, cachedHorizon);
                }
                else
                {
                    var baseDispCutoff = Math.Clamp(f.Config.StuckDisplayRequestThresholdMinutes, 15, 240);
                    var wlDisp = _tracker.EvaluateWakelockScore(
                        dr, key, WakelockRequestScope.DisplayOnly, quiet.TotalMinutes, baseDispCutoff, 0, quiet.TotalMinutes, f.NowUtc);
                    effCutoff = Math.Max(1.0, wlDisp.EffectiveHorizonMinutes);
                }
                var trackDisp = _tracker.DescribeWakelockTrackRecordPlain(dr.CallerType, key, WakelockRequestScope.DisplayOnly, f.NowUtc);
                state = $"idle for {quiet.TotalMinutes:F0} of {effCutoff:F0} min ({trackDisp}): the screen stays on until released or ignored";
                screenHolding = true;
            }
            else
            {
                state = "keeping the screen on while the PC is busy with other work";
                screenHolding = true;
            }
            screen.Add(NoteWakelock(dr, t, state));
        }
        if (screen.Count > 0)
        {
            var names = new List<string>();
            if (fullscreen is not null && !fullscreenIsGame && !videoFullscreen) names.Add(FriendlyAppName(fullscreen));
            names.AddRange(f.DisplayRequests.Select(FriendlyRequestName));
            if (names.Count == 0) names.Add("Presentation mode");
            var distinctNames = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            rows.Add(ContextRow(
                "Screen", "Screen", string.Join(", ", distinctNames.Take(2)) + (distinctNames.Count > 2 ? $" +{distinctNames.Count - 2}" : string.Empty),
                $"Stuck after {visualCutoff}m idle", screenHolding,
                screen[0] + (screen.Count > 1 ? $" (+{screen.Count - 1} more; hover for details)" : string.Empty),
                "Things keeping the screen on: presentation mode, a fullscreen app, or an app asking Windows to keep the display on. They're respected while something is happening; left alone long enough, they're ignored so your screen can turn off.",
                screen,
                isUnjudged: !screenHolding && screenUnjudged));
        }

        // ---- Game
        if (f.Game is { ProcessName: var gameProcess } game)
        {
            var how = game.MatchedLayer == GameDetectionLayer.Learned
                ? "recognised as a game from how you play it"
                : $"recognised as a game ({FormatGameDetail(game)})";
            var limit = $"{f.GameFallbackMinutes:0} min{(f.GameFallbackLearned ? ", learned from how long you usually leave a game open" : string.Empty)}";
            var state = f.GameBehindLock
                ? "left running behind the lock screen: its graphics no longer keep the PC awake (a download or install still does)"
                : f.GameAfterStream
                    ? "left running after your stream ended, untouched since: its graphics no longer keep the PC awake (a download or install still does)"
                    : f.GameUnattended
                    ? $"no input for {untouched}, past its {limit} idle limit: treated as left on a menu, so its graphics no longer keep the PC awake"
                    : f.GamePastFallback
                        ? $"no input for {untouched}, past its {limit} idle limit, but it's downloading or installing, so the PC stays awake for that"
                        : game.IsInAltTabGrace
                            ? "you've switched away from it briefly (alt-tab grace): still counts as playing"
                            : f.InputIdle < TimeSpan.FromMinutes(1)
                                ? $"you're playing · if it's left with no input for {limit}, it's treated as left on a menu"
                                : $"no input for {untouched} of {limit}, then it's treated as left on a menu";
            var line = $"{FriendlyAppName(gameProcess)}: {how} · {state}";
            rows.Add(ContextRow(
                "Game", "Game", FriendlyAppName(gameProcess), $"Idle limit {f.GameFallbackMinutes:0}m", !f.GameUnattended && !f.GameBehindLock && !f.GameAfterStream, line,
                "A game that's running. It keeps the PC awake while you play; left idle (on a menu, paused) long enough, behind the lock screen, or after the stream you played it through ends, its graphics stop counting.",
                [line]));
        }

        // ---- Remote sessions and streaming hosts
        if (f.Remote is { IsRemoteActive: true } remote)
        {
            var lines = new List<string>();
            var fallback = RemoteSessionSnapshot.IdleLimitMinutes(remote, f.Config.RdpIdleFallbackMinutes, f.Config.StreamIdleFallbackMinutes);
            var state = !f.Config.RespectActiveRdpSession
                ? "remote sessions are set not to keep the PC awake"
                : f.RemoteHolding
                    ? fallback <= 0 ? "keeps the PC awake while connected" : $"keeps the PC awake; with no input for {fallback} min it stops counting"
                    : $"no input for {fallback}+ min, so it no longer counts";
            if (remote.IsRdpSessionActive)
            {
                lines.Add($"Remote Desktop{(string.IsNullOrWhiteSpace(remote.ClientName) ? string.Empty : $" from {remote.ClientName}")}"
                    + (remote.ActiveRdpSessionCount > 1 ? $" ({remote.ActiveRdpSessionCount} sessions)" : string.Empty) + $" · {state}");
            }
            if (!string.IsNullOrWhiteSpace(remote.StreamingHost))
            {
                var learned = remote.StreamingHost.EndsWith(", learned", StringComparison.Ordinal);
                var host = learned ? remote.StreamingHost[..^", learned".Length] : remote.StreamingHost;
                lines.Add($"{FriendlyAppName(host)}: streaming this PC to another device ({(learned ? "recognised as a streaming host from how it sends data" : "a known streaming host")}) · {state}");
            }
            rows.Add(ContextRow(
                "Remote", "Remote", remote.IsRdpSessionActive ? "Remote Desktop" : FriendlyAppName(remote.StreamingHost?.Replace(", learned", string.Empty, StringComparison.Ordinal)),
                fallback <= 0 ? "While connected" : $"Idle limit {fallback}m", f.RemoteHolding, lines[0],
                "Someone using this PC from another device: Remote Desktop, or a game / desktop streaming host. It counts like you sitting at the PC.",
                lines));
        }
        else if (f.StreamEndedUtc is { } streamEnded)
        {
            var grace = Math.Clamp(f.Config.StreamEndedGraceMinutes, 0, 60);
            var ago = KeepAwakeRuleEvaluator.FormatTimeSpanCompact(f.NowUtc - streamEnded);
            var line = grace <= 0
                ? $"Your stream ended {ago} ago, nothing touched since · set not to change anything left on screen"
                : f.StreamLeftUntouched
                    ? $"Your stream ended {ago} ago, nothing touched since · a game or fullscreen app left on screen no longer keeps the PC awake"
                    : $"Your stream ended {ago} ago, nothing touched since · after {grace} min a game or fullscreen app left on screen stops keeping the PC awake";
            rows.Add(ContextRow(
                "Remote", "Remote", "Stream ended", grace <= 0 ? "Off" : $"After {grace}m", false, line,
                "A stream of this PC to another device has ended and nobody has touched the PC since, so you've probably gone back to that device. Touching the PC or streaming again cancels this.",
                [line]));
        }

        // ---- Streaming clients: this PC showing another one's screen
        if (f.StreamClient is { } client)
        {
            var limit = f.StreamClientMinutes;
            var name = StreamingClients.DisplayName(client);
            var how = f.StreamClientLearned ? "recognised from how it streams" : "showing another computer's screen here";
            var clientIdle = KeepAwakeRuleEvaluator.FormatTimeSpanCompact(f.InputIdle);
            var line = limit <= 0
                ? $"{name}: {how} · set to keep this PC awake while it streams"
                : f.StreamClientLeft
                    ? $"{name}: {how} · no input for {clientIdle}, so the stream no longer keeps this PC awake"
                    : $"{name}: {how} · with no input for {limit} min, the stream stops keeping this PC awake";
            rows.Add(ContextRow(
                "StreamClient", "Streaming", name, limit <= 0 ? "Off" : $"Idle limit {limit}m", !f.StreamClientLeft, line,
                "An app showing another computer's screen on this one (Moonlight, Steam Remote Play, Remote Desktop, GeForce NOW, a VNC viewer). Its video, sound and download count as you using this PC, until nobody has touched it for the idle limit.",
                [line]));
        }

        // ---- Allowed apps
        if (f.Allowed.Count > 0)
        {
            const string allowedState = "on your Allowed list, so it's always respected";
            var lines = new List<string>(f.Allowed.Count);
            foreach (var r in f.Allowed)
            {
                lines.Add(NoteWakelock(r, t, allowedState));
            }
            rows.Add(ContextRow(
                "Allowed", "Allowed", Names(f.Allowed.Select(FriendlyRequestName)), "Always respected", true,
                $"{FriendlyRequestName(f.Allowed[0])}: on your Allowed list · keeps the PC awake for as long as it asks" + (f.Allowed.Count > 1 ? $" (+{f.Allowed.Count - 1} more)" : string.Empty),
                "Wakelocks you've chosen to always respect (Allowed in Blockers & Overrides). They're never judged stuck.",
                lines));
        }

        // ---- A recurring job Heuristic is waiting for
        if (_jobWait is { } job && f.NowUtc < _jobWaitUntilUtc)
        {
            var line = $"{FriendlyAppName(job.App)}: usually starts {job.Pattern} (seen {job.Occurrences} times), and you care when it works · sleep waits until {_jobWaitUntilUtc.ToLocalTime():HH:mm} to give it its chance";
            rows.Add(ContextRow(
                "Job", "Scheduled job", FriendlyAppName(job.App), $"Waits until {_jobWaitUntilUtc.ToLocalTime():HH:mm}", true, line,
                "A job that runs at the same time every day, week or month while you're away (a backup, a sync), from an app you care about. Sleep waits for it to start.",
                [line]));
        }

        return rows;
    }
}
