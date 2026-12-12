namespace WakeGuard.Core.Services;

/// <summary>Which host's log a <see cref="StreamingHostLogState"/> reads.</summary>
public enum StreamingHostLogFormat
{
    /// <summary>Sunshine, Apollo, Vibepollo: one log per run; "[...]: Info: CLIENT CONNECTED" / "CLIENT DISCONNECTED".</summary>
    Sunshine,

    /// <summary>
    /// Steam Remote Play (logs\streaming_log.txt, kept across runs): "Streaming started to &lt;client&gt; at ..." begins a
    /// session, "Encoding complete" ends it, and "Client version: ..." marks Steam starting, which forgets any session
    /// the previous run left open. ">>> Stopped desktop stream" and "Lost Video Stream" are capture changes within a
    /// session, not its end. One client at a time.
    /// </summary>
    Steam
}

/// <summary>
/// Follows a streaming host's log for the lines it writes the moment a client connects or disconnects. That beats
/// judging a stream by its traffic: a still desktop streams under the traffic threshold, a disconnect shows at once
/// instead of after a minute of quiet, and Steam (whose downloads look like streaming) can be followed at all. Feed it
/// one log file from its start; a new file needs <see cref="Reset"/>.
/// </summary>
public sealed class StreamingHostLogState(StreamingHostLogFormat format = StreamingHostLogFormat.Sunshine)
{
    private const string ConnectedMarker = ": CLIENT CONNECTED";
    private const string DisconnectedMarker = ": CLIENT DISCONNECTED";
    private const string SteamStartedMarker = "] Streaming started to ";
    private const string SteamEndedMarker = "] Encoding complete";
    private const string SteamLaunchMarker = "] Client version: ";

    public StreamingHostLogFormat Format { get; } = format;

    /// <summary>Clients connected, per the log so far.</summary>
    public int ConnectedClients { get; private set; }

    /// <summary>Whether the log has shown any connect or disconnect (if not, it can't be relied on: logging may be turned down).</summary>
    public bool SawClientEvents { get; private set; }

    /// <summary>Whether a client is connected, or null when the log hasn't said either way.</summary>
    public bool? IsConnected => SawClientEvents ? ConnectedClients > 0 : null;

    public void Reset()
    {
        ConnectedClients = 0;
        SawClientEvents = false;
    }

    public void ObserveLine(string line)
    {
        var trimmed = line.AsSpan().TrimEnd();
        if (Format == StreamingHostLogFormat.Steam)
        {
            if (trimmed.Contains(SteamLaunchMarker, StringComparison.Ordinal))
            {
                Reset();
            }
            else if (trimmed.Contains(SteamStartedMarker, StringComparison.Ordinal))
            {
                SawClientEvents = true;
                ConnectedClients = 1;
            }
            else if (trimmed.EndsWith(SteamEndedMarker, StringComparison.Ordinal))
            {
                SawClientEvents = true;
                ConnectedClients = 0;
            }
            return;
        }

        if (trimmed.EndsWith(DisconnectedMarker, StringComparison.Ordinal))
        {
            SawClientEvents = true;
            ConnectedClients = Math.Max(0, ConnectedClients - 1);
        }
        else if (trimmed.EndsWith(ConnectedMarker, StringComparison.Ordinal))
        {
            SawClientEvents = true;
            ConnectedClients++;
        }
    }

    /// <summary>The <c>log_path</c> setting from a host's sunshine.conf lines, if one is set.</summary>
    public static string? ReadLogPathSetting(IEnumerable<string> confLines)
    {
        foreach (var raw in confLines)
        {
            var line = raw.Trim();
            if (line.StartsWith('#'))
            {
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq <= 0 || !string.Equals(line[..eq].Trim(), "log_path", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var value = line[(eq + 1)..].Trim().Trim('"');
            return value.Length > 0 ? value : null;
        }
        return null;
    }
}
