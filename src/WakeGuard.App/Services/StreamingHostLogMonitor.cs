using System.Text;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Reads whether a client is connected from a Sunshine-family host's own log (Sunshine, Apollo, Vibepollo all write
/// "CLIENT CONNECTED" / "CLIENT DISCONNECTED"). The log is found beside the host's program: config\sunshine.log
/// (Sunshine), the newest config\logs\sunshine-*.log (Apollo / Vibepollo), or sunshine.conf's log_path. Read-only,
/// shared with the host writing it, and only what was added since the last look. Gives null whenever the log can't
/// be found or trusted (not written since the host started, logging turned down), so traffic decides instead.
/// One instance per host process; called from one background refresher at a time.
/// </summary>
internal sealed class StreamingHostLogMonitor
{
    /// <summary>Display names (see <see cref="StreamingHostDetector.KnownHosts"/>) of hosts that write this log.</summary>
    public static bool WritesClientLog(string displayName) =>
        displayName is "Sunshine" or "Apollo";

    private static readonly TimeSpan FindEvery = TimeSpan.FromSeconds(30);
    private const int MaxFirstReadBytes = 4 * 1024 * 1024;

    private readonly StreamingHostLogState _state = new();
    private readonly StringBuilder _partialLine = new();
    private string? _exePath;
    private string? _logPath;
    private long _position;
    private DateTimeOffset _lastFindUtc = DateTimeOffset.MinValue;

    public bool? IsClientConnected(string exePath, DateTime? processStartUtc, DateTimeOffset nowUtc)
    {
        try
        {
            if (!string.Equals(exePath, _exePath, StringComparison.OrdinalIgnoreCase) || nowUtc - _lastFindUtc >= FindEvery)
            {
                _exePath = exePath;
                _lastFindUtc = nowUtc;
                var found = FindLog(exePath);
                if (!string.Equals(found, _logPath, StringComparison.OrdinalIgnoreCase))
                {
                    StartOver(found);
                }
            }
            if (_logPath is null)
            {
                return null;
            }

            var info = new FileInfo(_logPath);
            if (!info.Exists)
            {
                StartOver(null);
                return null;
            }
            // A log from before this run of the host says nothing about now (a crash can leave a client "connected");
            // this run's log is created or rewritten as it starts, so it's always written after the start
            if (processStartUtc is { } started && info.LastWriteTimeUtc < started)
            {
                return null;
            }

            ReadNewLines(info);
            return _state.IsConnected;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private void StartOver(string? logPath)
    {
        _logPath = logPath;
        _position = 0;
        _partialLine.Clear();
        _state.Reset();
    }

    private void ReadNewLines(FileInfo info)
    {
        using var fs = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = fs.Length;
        if (length < _position)
        {
            // Rewritten from the start (the host restarted onto the same file)
            StartOver(info.FullName);
        }
        if (length == _position)
        {
            return;
        }
        if (_position == 0 && length > MaxFirstReadBytes)
        {
            _position = length - MaxFirstReadBytes;
        }

        fs.Seek(_position, SeekOrigin.Begin);
        var buffer = new byte[(int)Math.Min(length - _position, MaxFirstReadBytes)];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = fs.Read(buffer, read, buffer.Length - read);
            if (n == 0)
            {
                break;
            }
            read += n;
        }
        _position += read;

        _partialLine.Append(Encoding.UTF8.GetString(buffer, 0, read));
        var text = _partialLine.ToString();
        var lastBreak = text.LastIndexOf('\n');
        if (lastBreak < 0)
        {
            return;
        }
        foreach (var line in text[..lastBreak].Split('\n'))
        {
            _state.ObserveLine(line);
        }
        _partialLine.Clear().Append(text, lastBreak + 1, text.Length - lastBreak - 1);
    }

    private static string? FindLog(string exePath)
    {
        var dir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(dir))
        {
            return null;
        }
        var configDir = Path.Combine(dir, "config");

        var conf = Path.Combine(configDir, "sunshine.conf");
        if (File.Exists(conf) && StreamingHostLogState.ReadLogPathSetting(File.ReadLines(conf)) is { } setting)
        {
            var configured = Path.IsPathRooted(setting) ? setting : Path.Combine(configDir, setting);
            return File.Exists(configured) ? configured : null;
        }

        var candidates = new List<FileInfo>();
        var single = new FileInfo(Path.Combine(configDir, "sunshine.log"));
        if (single.Exists)
        {
            candidates.Add(single);
        }
        var logsDir = new DirectoryInfo(Path.Combine(configDir, "logs"));
        if (logsDir.Exists)
        {
            candidates.AddRange(logsDir.EnumerateFiles("sunshine*.log"));
        }
        return candidates.OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
    }
}
