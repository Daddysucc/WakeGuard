namespace WakeGuard.Core.Services;

/// <summary>
/// Decides whether a remote streaming / remote control host (Sunshine, Parsec, RustDesk, ...) is serving a live session.
/// These hosts run all the time, so a running process proves nothing: a session is live when the host process moves
/// real traffic (a video stream is hundreds of KB/s or more; an idle host only sends keep-alives). Starting needs two
/// busy samples in a row; ending needs a minute of near silence, so a still screen doesn't drop the session.
/// A host that says in its own log whether a client is connected (Sunshine, Apollo, Vibepollo) is taken at its word
/// instead: a still desktop streams under <see cref="StayKBps"/>, and a disconnect shows at once.
/// </summary>
public sealed class StreamingHostDetector
{
    /// <summary>Process image names (no extension) of known hosts, mapped to a display name.</summary>
    public static readonly IReadOnlyDictionary<string, string> KnownHosts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["sunshine"] = "Sunshine",
        ["apollo"] = "Apollo",
        ["parsecd"] = "Parsec",
        ["rustdesk"] = "RustDesk",
        ["AnyDesk"] = "AnyDesk",
        ["TeamViewer"] = "TeamViewer",
        ["TeamViewer_Service"] = "TeamViewer",
        ["remoting_host"] = "Chrome Remote Desktop",
        ["SRServer"] = "Splashtop",
        ["nvstreamer"] = "GeForce GameStream",
        ["steam"] = "Steam",
        ["VirtualDesktop.Streamer"] = "Virtual Desktop",
        ["tvnserver"] = "TightVNC",
        ["winvnc"] = "VNC",
        ["vncserver"] = "RealVNC"
    };

    /// <summary>Maps a streaming-host display name (e.g. "Chrome Remote Desktop") back to its process name so learned hosts match process telemetry.</summary>
    public static string ResolveProcessNameOrInput(string displayOrProcessName)
    {
        var trimmed = displayOrProcessName.Trim();
        foreach (var (procName, displayName) in KnownHosts)
        {
            if (string.Equals(displayName, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return procName;
            }
        }
        return trimmed;
    }

    /// <summary>
    /// Hosts judged only by their own log, never by traffic: Steam moves far more data downloading games than streaming
    /// them. With no word from the log they never count as streaming. (A missed end is still released by the stream
    /// idle limit.)
    /// </summary>
    public static readonly IReadOnlySet<string> LogOnlyHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Steam" };

    public const double StartKBps = 250.0;
    public const double StayKBps = 30.0;
    public const int StartSamples = 2;
    public static readonly TimeSpan EndAfter = TimeSpan.FromSeconds(60);

    // With a client connected per the host's log, only next to no traffic (no video or audio going out at all) for this
    // long ends the session: a client lost without the host logging it
    public const double ConnectedFloorKBps = 5.0;
    public static readonly TimeSpan ConnectedQuietEndAfter = TimeSpan.FromMinutes(2);

    private sealed class HostState
    {
        public int BusySamples;
        public bool Active;
        public DateTimeOffset? QuietSinceUtc;
        public double LastKBps;
    }

    private readonly Dictionary<string, HostState> _hosts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Feeds one sample: I/O rate per running host (display name → KB/s). Hosts missing from the sample are no longer
    /// running, which ends their session at once. <paramref name="connectedByHost"/> holds, for hosts whose log says
    /// so, whether a client is connected. Returns the display name of the busiest live session, if any.
    /// </summary>
    public string? Update(
        IReadOnlyDictionary<string, double> kbpsByHost,
        DateTimeOffset nowUtc,
        IReadOnlyDictionary<string, bool>? connectedByHost = null)
    {
        foreach (var gone in _hosts.Keys.Where(k => !kbpsByHost.ContainsKey(k)).ToList())
        {
            _hosts.Remove(gone);
        }

        foreach (var (host, kbps) in kbpsByHost)
        {
            if (!_hosts.TryGetValue(host, out var st))
            {
                _hosts[host] = st = new HostState();
            }
            st.LastKBps = kbps;

            if (LogOnlyHosts.Contains(host))
            {
                st.BusySamples = 0;
                st.QuietSinceUtc = null;
                st.Active = connectedByHost is not null && connectedByHost.TryGetValue(host, out var logSays) && logSays;
                continue;
            }
            if (connectedByHost is not null && connectedByHost.TryGetValue(host, out var connected))
            {
                UpdateFromLog(st, connected, kbps, nowUtc);
                continue;
            }

            if (!st.Active)
            {
                st.BusySamples = kbps >= StartKBps ? st.BusySamples + 1 : 0;
                if (st.BusySamples >= StartSamples)
                {
                    st.Active = true;
                    st.QuietSinceUtc = null;
                }
                continue;
            }

            if (kbps >= StayKBps)
            {
                st.QuietSinceUtc = null;
            }
            else
            {
                st.QuietSinceUtc ??= nowUtc;
                if (nowUtc - st.QuietSinceUtc.Value >= EndAfter)
                {
                    st.Active = false;
                    st.BusySamples = 0;
                    st.QuietSinceUtc = null;
                }
            }
        }

        return _hosts.Where(kv => kv.Value.Active).OrderByDescending(kv => kv.Value.LastKBps).Select(kv => kv.Key).FirstOrDefault();
    }

    private static void UpdateFromLog(HostState st, bool connected, double kbps, DateTimeOffset nowUtc)
    {
        st.BusySamples = 0;
        if (!connected)
        {
            st.Active = false;
            st.QuietSinceUtc = null;
            return;
        }
        if (kbps >= ConnectedFloorKBps)
        {
            st.Active = true;
            st.QuietSinceUtc = null;
            return;
        }
        st.QuietSinceUtc ??= nowUtc;
        if (nowUtc - st.QuietSinceUtc.Value >= ConnectedQuietEndAfter)
        {
            st.Active = false;
        }
    }
}
