using WakeGuard.Core.Models;

namespace WakeGuard.Core.Services;

/// <summary>
/// Remembers when a remote stream of this PC (Sunshine, Parsec, ...) ended, until someone touches the PC itself or a
/// new stream starts. The stream's own input stops with it, so any input after the end is someone at the PC. Once
/// the stream has been over a while with nobody touching the PC, you've gone back to the other device: a game or
/// fullscreen app left on screen is then treated as if it were behind the lock screen.
/// </summary>
public sealed class StreamEndTracker
{
    /// <summary>
    /// Input this soon after the end is seen is ignored: idle time and the clock aren't sampled together, and the host
    /// releases the client's held keys and controller as it disconnects.
    /// </summary>
    public static readonly TimeSpan InputTolerance = TimeSpan.FromSeconds(15);

    private bool _wasLive;

    /// <summary>When the last stream ended, while nobody has touched the PC since; otherwise null.</summary>
    public DateTimeOffset? EndedUtc { get; private set; }

    public void Reset()
    {
        _wasLive = false;
        EndedUtc = null;
    }

    public void Observe(bool streamLive, TimeSpan inputIdle, DateTimeOffset nowUtc)
    {
        if (streamLive)
        {
            _wasLive = true;
            EndedUtc = null;
            return;
        }
        if (_wasLive)
        {
            _wasLive = false;
            EndedUtc = nowUtc;
        }
        if (EndedUtc is { } ended && inputIdle + InputTolerance < nowUtc - ended)
        {
            EndedUtc = null;
        }
    }

    /// <summary>
    /// How long since someone last touched the PC itself, for judging whether anyone has since the stream ended.
    /// Keyboard and mouse count only when Windows' own last-input time agrees: the host removing its virtual display
    /// moves the cursor onto a real screen, which the cursor-distance check alone would take for someone moving the
    /// mouse. (Jitter under the tolerance still doesn't count, as the filtered times already ignore it.) Controllers
    /// don't touch Windows' last-input time, so their own idle time is used as is.
    /// </summary>
    public static TimeSpan LocalInputIdle(SystemTelemetrySnapshot t, bool includeController)
    {
        var keyboardOrMouse = t.KeyboardIdle < t.MouseIdle ? t.KeyboardIdle : t.MouseIdle;
        if (t.RawLastInputIdle > keyboardOrMouse)
        {
            keyboardOrMouse = t.RawLastInputIdle;
        }
        return includeController && t.HasConnectedController && t.ControllerIdle < keyboardOrMouse
            ? t.ControllerIdle
            : keyboardOrMouse;
    }

    /// <summary>Whether the stream ended at least <paramref name="graceMinutes"/> ago with nobody touching the PC since (0 = never).</summary>
    public bool IsLeftUntouched(int graceMinutes, DateTimeOffset nowUtc)
    {
        var grace = Math.Clamp(graceMinutes, 0, 60);
        return grace > 0 && EndedUtc is { } ended && nowUtc - ended >= TimeSpan.FromMinutes(grace);
    }
}
