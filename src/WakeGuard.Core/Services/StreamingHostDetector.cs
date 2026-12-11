namespace WakeGuard.Core.Services;

/// <summary>
/// Decides whether a remote streaming / remote control host (Sunshine, Parsec, RustDesk, ...) is serving a live session.
/// These hosts run all the time, so a running process proves nothing: a session is live when the host process moves
/// real traffic (a video stream is hundreds of KB/s or more; an idle host only sends keep-alives). Starting needs two
/// busy samples in a row; ending needs a minute of near silence, so a still screen doesn't drop the session.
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
        ["VirtualDesktop.Streamer"] = "Virtual Desktop",
        ["tvnserver"] = "TightVNC",
        ["winvnc"] = "VNC",
        ["vncserver"] = "RealVNC"
    };

    public const double StartKBps = 250.0;
    public const double StayKBps = 30.0;
    public const int StartSamples = 2;
    public static readonly TimeSpan EndAfter = TimeSpan.FromSeconds(60);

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
    /// running, which ends their session at once. Returns the display name of the busiest live session, if any.
    /// </summary>
    public string? Update(IReadOnlyDictionary<string, double> kbpsByHost, DateTimeOffset nowUtc)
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
}
