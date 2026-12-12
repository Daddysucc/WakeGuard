namespace WakeGuard.Core.Services;

/// <summary>
/// Follows a Sunshine-family host's log (Sunshine, Apollo, Vibepollo) for the lines it writes the moment a client
/// connects or disconnects ("[...]: Info: CLIENT CONNECTED" / "CLIENT DISCONNECTED"). That beats judging a stream by
/// its traffic: a still desktop streams under the traffic threshold, and a disconnect shows at once instead of after a
/// minute of quiet. Feed it one log file from its start; a new file needs <see cref="Reset"/>.
/// </summary>
public sealed class StreamingHostLogState
{
    private const string ConnectedMarker = ": CLIENT CONNECTED";
    private const string DisconnectedMarker = ": CLIENT DISCONNECTED";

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
