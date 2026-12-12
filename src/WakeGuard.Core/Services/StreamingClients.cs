using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Apps that show another computer's screen on this one: game streaming (Moonlight, GeForce NOW) and remote desktop
/// viewers. While one streams, everything it does looks like use: fullscreen video, sound, a wakelock and a download
/// far bigger than any media stream. Left streaming with nobody at this PC, none of that is anyone using it.
/// Apps that are host and viewer in one (Parsec, AnyDesk, ...) are told apart by which way the traffic flows, and
/// viewers no list knows by how they behave (see <see cref="StreamingClientTracker"/>).
/// </summary>
public static class StreamingClients
{
    /// <summary>Process image names (no extension) of known viewers, mapped to a display name.</summary>
    public static readonly IReadOnlyDictionary<string, string> Known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Moonlight"] = "Moonlight",
        ["mstsc"] = "Remote Desktop",
        ["msrdc"] = "Remote Desktop",
        ["GeForceNOW"] = "GeForce NOW",
        ["streaming_client"] = "Steam Remote Play",
        ["vncviewer"] = "VNC Viewer",
        ["tvnviewer"] = "TightVNC Viewer"
    };

    /// <summary>
    /// Streaming hosts (display names, see <see cref="StreamingHostDetector.KnownHosts"/>) that are also the viewer, one
    /// app for both ends, with their process names.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> ViewerCapableHosts = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["Parsec"] = ["parsecd"],
        ["RustDesk"] = ["rustdesk"],
        ["AnyDesk"] = ["AnyDesk"],
        ["TeamViewer"] = ["TeamViewer"]
    };

    // A stream's download share of all traffic for it to count as the stream itself (anything else is other work)
    private const double StreamShareOfTraffic = 0.8;
    private const double MinStreamKBps = 250.0;
    // A download writes what it receives to disk; a stream only shows it. Disk this busy means a download.
    private const double DownloadDiskShare = 0.5;

    public static bool IsClient(string? processName) =>
        Known.ContainsKey(GameDetectionClassifier.NormalizeProcessName(processName));

    /// <summary>Whether <paramref name="processName"/> is the client <paramref name="client"/>.</summary>
    public static bool IsSame(string? processName, string client) =>
        string.Equals(GameDetectionClassifier.NormalizeProcessName(processName), GameDetectionClassifier.NormalizeProcessName(client), StringComparison.OrdinalIgnoreCase);

    public static string DisplayName(string client) =>
        Known.TryGetValue(GameDetectionClassifier.NormalizeProcessName(client), out var name) ? name : client;

    /// <summary>
    /// The known client this PC is streaming through right now (on screen, carrying most of the traffic, or playing
    /// its sound), as a normalized process name; null if none.
    /// </summary>
    public static string? FindActive(SystemTelemetrySnapshot t)
    {
        string? Check(string? name) => IsClient(name) ? GameDetectionClassifier.NormalizeProcessName(name) : null;

        return (t.IsFullscreenAppActive ? Check(t.FullscreenAppName) : null)
            ?? Check(t.ForegroundAppName)
            ?? (t.TopNetworkKBps >= MinStreamKBps ? Check(t.TopNetworkProcessName) : null)
            ?? t.ActiveAudioPlaybackApps.Select(Check).FirstOrDefault(c => c is not null);
    }

    /// <summary>
    /// Whether the client is receiving most of this PC's network traffic, so the traffic is the stream itself, and the
    /// disk isn't busy enough for it to be a download (one running in the same app, or anywhere else).
    /// </summary>
    public static bool CarriesMostTraffic(SystemTelemetrySnapshot t, string client) =>
        IsSame(t.TopNetworkProcessName, client)
        && t.TopNetworkKBps >= StreamShareOfTraffic * t.TotalNetworkKBps
        && !LooksLikeDownload(t);

    /// <summary>Whether the disk is busy enough, for the traffic coming in, that something is downloading to it.</summary>
    public static bool LooksLikeDownload(SystemTelemetrySnapshot t) =>
        t.IsDiskTelemetryAvailable && t.DiskIoMBps * 1024.0 >= DownloadDiskShare * t.TopNetworkKBps;

    /// <summary>Whether what's on screen is the client: the fullscreen app, or the app in front.</summary>
    public static bool IsOnScreen(SystemTelemetrySnapshot t, string client) =>
        IsSame(t.IsFullscreenAppActive && !string.IsNullOrWhiteSpace(t.FullscreenAppName) ? t.FullscreenAppName : t.ForegroundAppName, client);
}

/// <summary>What <see cref="StreamingClientTracker"/> found this tick.</summary>
/// <param name="RemoteSession">The remote session, without a host this PC is only viewing through.</param>
/// <param name="Client">The streaming client (normalized process name), if one is streaming here.</param>
/// <param name="RecognisedByBehaviour">Whether the client was recognised by how it streams rather than known by name.</param>
public sealed record StreamingClientObservation(RemoteSessionSnapshot? RemoteSession, string? Client, bool RecognisedByBehaviour);

/// <summary>
/// Finds the streaming client this PC is showing another one through, beyond the named list:
/// <list type="bullet">
/// <item>A host-and-viewer app (Parsec, AnyDesk, ...) whose session starts with it on screen and traffic coming in
/// is viewing, not being viewed: it's taken out of the remote session (or this PC would count as being used from
/// elsewhere for as long as it's connected) and judged as a client. Decided once per session, so it can't flip.</item>
/// <item>An app no list knows that streams like one for <see cref="BehaviourSustain"/>: on screen, receiving nearly all
/// the traffic at more than any video stream needs, decoding video, sending little and writing nothing to disk (a
/// download writes). Cloud gaming in a browser, a new game-streaming app. It stays the client while on screen.</item>
/// </list>
/// Stateful: one per evaluator.
/// </summary>
public sealed class StreamingClientTracker
{
    public static readonly TimeSpan BehaviourSustain = TimeSpan.FromMinutes(2);

    // Above any film or video service (4K is ~25 Mbit/s, about 3 MB/s); game streams run 4–20 MB/s
    public const double BehaviourMinKBps = 3500.0;
    private const double ViewerMinDownloadKBps = 250.0;

    private string? _decidedHost;
    private bool _decidedViewing;
    private string? _candidate;
    private DateTimeOffset _candidateSinceUtc;
    private string? _behaviourClient;

    public void Reset()
    {
        _decidedHost = null;
        _decidedViewing = false;
        _candidate = null;
        _behaviourClient = null;
    }

    public StreamingClientObservation Observe(SystemTelemetrySnapshot t, RemoteSessionSnapshot? remote, DateTimeOffset nowUtc)
    {
        string? viewer = null;
        var host = remote?.StreamingHost;
        if (string.IsNullOrWhiteSpace(host) || !StreamingClients.ViewerCapableHosts.TryGetValue(host, out var processes))
        {
            _decidedHost = null;
        }
        else
        {
            if (!string.Equals(_decidedHost, host, StringComparison.OrdinalIgnoreCase))
            {
                _decidedHost = host;
                _decidedViewing = processes.Any(p => StreamingClients.IsOnScreen(t, p))
                    && t.NetworkDownloadKBps >= ViewerMinDownloadKBps
                    && t.NetworkDownloadKBps >= 1.5 * t.NetworkUploadKBps;
            }
            if (_decidedViewing)
            {
                viewer = GameDetectionClassifier.NormalizeProcessName(processes.FirstOrDefault(p => StreamingClients.IsOnScreen(t, p)) ?? processes[0]);
                remote = remote! with { StreamingHost = null };
            }
        }

        UpdateBehaviour(t, nowUtc);
        var known = StreamingClients.FindActive(t);
        var client = viewer ?? known ?? _behaviourClient;
        return new StreamingClientObservation(remote, client, viewer is null && known is null && client is not null);
    }

    private void UpdateBehaviour(SystemTelemetrySnapshot t, DateTimeOffset nowUtc)
    {
        var onScreen = t.IsFullscreenAppActive && !string.IsNullOrWhiteSpace(t.FullscreenAppName) ? t.FullscreenAppName : t.ForegroundAppName;
        if (_behaviourClient is not null && !StreamingClients.IsSame(onScreen, _behaviourClient))
        {
            _behaviourClient = null;
        }

        var streamsLikeAClient = !string.IsNullOrWhiteSpace(onScreen)
            && !StreamingClients.IsClient(onScreen)
            && StreamingClients.IsSame(t.TopNetworkProcessName, onScreen)
            && t.TopNetworkKBps >= BehaviourMinKBps
            && t.NetworkDownloadKBps >= 4.0 * t.NetworkUploadKBps
            && t.GpuVideoDecodePercent >= 12.0
            && t.IsDiskTelemetryAvailable
            && !StreamingClients.LooksLikeDownload(t);
        if (!streamsLikeAClient)
        {
            _candidate = null;
            return;
        }
        if (_candidate is null || !StreamingClients.IsSame(onScreen, _candidate))
        {
            _candidate = onScreen;
            _candidateSinceUtc = nowUtc;
        }
        else if (nowUtc - _candidateSinceUtc >= BehaviourSustain)
        {
            _behaviourClient = GameDetectionClassifier.NormalizeProcessName(onScreen);
        }
    }
}
