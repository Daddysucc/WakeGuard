using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Apps that show another computer's screen on this one: game streaming (Moonlight, GeForce NOW) and remote desktop
/// viewers. While one streams, everything it does looks like use: fullscreen video, sound, a wakelock and a download
/// far bigger than any media stream. Left streaming with nobody at this PC, none of that is anyone using it.
/// (Apps that are host and viewer in one, such as Parsec, AnyDesk or TeamViewer, are judged as hosts instead.)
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
        ["vncviewer"] = "VNC Viewer",
        ["tvnviewer"] = "TightVNC Viewer"
    };

    // A stream's download share of all traffic for it to count as the stream itself (anything else is other work)
    private const double StreamShareOfTraffic = 0.8;
    private const double MinStreamKBps = 250.0;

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

    /// <summary>Whether the client is receiving most of this PC's network traffic, so the traffic is the stream itself.</summary>
    public static bool CarriesMostTraffic(SystemTelemetrySnapshot t, string client) =>
        IsSame(t.TopNetworkProcessName, client)
        && t.TopNetworkKBps >= StreamShareOfTraffic * t.TotalNetworkKBps;

    /// <summary>Whether what's on screen is the client: the fullscreen app, or the app in front.</summary>
    public static bool IsOnScreen(SystemTelemetrySnapshot t, string client) =>
        IsSame(t.IsFullscreenAppActive && !string.IsNullOrWhiteSpace(t.FullscreenAppName) ? t.FullscreenAppName : t.ForegroundAppName, client);
}
