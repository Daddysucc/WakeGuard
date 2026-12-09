using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Attributes active audio <c>[DRIVER]</c> power requests to active WASAPI render sessions.
/// Strictly invoked on demand only when an audio-related <c>[DRIVER]</c> request is present.
/// </summary>
public sealed class AudioAttributionService
{
    private static readonly string[] AudioDriverKeywords =
    [
        "HDAUDIO", "MMDEVAPI", "USBAUDIO", "AUDIO", "SOUND", "SPEAKER", "HEADSET", "REALTEK", "SONAR"
    ];

    private static readonly string[] AudioReasonKeywords =
    [
        "audio", "sound", "stream"
    ];

    private readonly IAudioSessionProvider _sessionProvider;

    public AudioAttributionService(IAudioSessionProvider sessionProvider)
    {
        _sessionProvider = sessionProvider;
    }

    public static bool IsAudioDriverRequest(ParsedPowerRequest request)
    {
        if (request.CallerType != CallerType.Driver)
        {
            return false;
        }

        foreach (var kw in AudioDriverKeywords)
        {
            if (request.RawCallerName.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(request.Reason))
        {
            foreach (var kw in AudioReasonKeywords)
            {
                if (request.Reason.Contains(kw, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns a map keyed by <see cref="ParsedPowerRequest.RawCallerName"/> for every active
    /// audio <c>[DRIVER]</c> request. Returns empty without touching WASAPI if none are present.
    /// </summary>
    public IReadOnlyDictionary<string, AudioDriverAttribution> AttributeAudioDrivers(
        IReadOnlyList<EvaluatedPowerRequest> evaluatedRequests)
    {
        var audioDrivers = evaluatedRequests
            .Where(r => IsAudioDriverRequest(r.Request))
            .GroupBy(r => r.Request.RawCallerName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (audioDrivers.Count == 0)
        {
            return new Dictionary<string, AudioDriverAttribution>(StringComparer.OrdinalIgnoreCase);
        }

        IReadOnlyList<AudioSessionInfo> activeSessions;
        try
        {
            activeSessions = _sessionProvider.GetActiveRenderSessions();
        }
        catch
        {
            activeSessions = [];
        }

        var result = new Dictionary<string, AudioDriverAttribution>(StringComparer.OrdinalIgnoreCase);
        foreach (var drv in audioDrivers)
        {
            var matched = MatchSessionsForDriver(drv.Identity, activeSessions);
            var summary = FormatSummary(matched);
            result[drv.Request.RawCallerName] = new AudioDriverAttribution(
                drv.Request.RawCallerName,
                matched,
                summary);
        }

        return result;
    }

    public static IReadOnlyList<AttributedAudioSession> MatchSessionsForDriver(
        NormalizedCallerIdentity driverIdentity,
        IReadOnlyList<AudioSessionInfo> activeSessions)
    {
        if (activeSessions.Count == 0)
        {
            return [];
        }

        var directMatches = new List<AttributedAudioSession>();
        foreach (var s in activeSessions)
        {
            var matchesInstance = !string.IsNullOrWhiteSpace(driverIdentity.HardwareInstanceId)
                                  && !string.IsNullOrWhiteSpace(s.EndpointDeviceInstanceId)
                                  && (s.EndpointDeviceInstanceId.Contains(driverIdentity.HardwareInstanceId, StringComparison.OrdinalIgnoreCase)
                                      || driverIdentity.HardwareInstanceId.Contains(s.EndpointDeviceInstanceId, StringComparison.OrdinalIgnoreCase));

            var matchesFriendly = !string.IsNullOrWhiteSpace(driverIdentity.CanonicalName)
                                  && !string.IsNullOrWhiteSpace(s.EndpointFriendlyName)
                                  && (s.EndpointFriendlyName.Contains(driverIdentity.CanonicalName, StringComparison.OrdinalIgnoreCase)
                                      || driverIdentity.CanonicalName.Contains(s.EndpointFriendlyName, StringComparison.OrdinalIgnoreCase));

            if (matchesInstance || matchesFriendly)
            {
                directMatches.Add(new AttributedAudioSession(s, IsDirectEndpointMatch: true));
            }
        }

        if (directMatches.Count > 0)
        {
            return DeduplicateSessions(directMatches);
        }

        // Virtual audio router fallback (e.g., audio mixer software routing to HDMI audio)
        var routed = activeSessions
            .Select(s => new AttributedAudioSession(s, IsDirectEndpointMatch: false))
            .ToList();
        return DeduplicateSessions(routed);
    }

    public static string FormatSummary(IReadOnlyList<AttributedAudioSession> sessions)
    {
        if (sessions.Count == 0)
        {
            return "Active audio apps: none detected";
        }

        var hasDirect = sessions.Any(s => s.IsDirectEndpointMatch);
        var prefix = hasDirect
            ? "Active audio apps: "
            : "Active audio apps (routed/other endpoint): ";

        var items = sessions.Select(s =>
        {
            var activity = s.Session.Activity == AudioSessionActivity.Playing ? "playing" : "silent";
            return hasDirect
                ? $"{s.Session.ProcessName} ({activity})"
                : $"{s.Session.ProcessName} ({activity}, via {s.Session.EndpointFriendlyName})";
        });

        return prefix + string.Join(", ", items);
    }

    private static IReadOnlyList<AttributedAudioSession> DeduplicateSessions(List<AttributedAudioSession> list)
    {
        return list
            .GroupBy(s => (s.Session.ProcessName.ToUpperInvariant(), s.Session.EndpointId, s.IsDirectEndpointMatch))
            .Select(g =>
            {
                var best = g.OrderByDescending(x => x.Session.PeakLevel).First();
                return best;
            })
            .ToList();
    }
}
