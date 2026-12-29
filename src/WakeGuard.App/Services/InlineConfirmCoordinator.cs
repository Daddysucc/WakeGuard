using Avalonia.Threading;

namespace WakeGuard.App.Services;

/// <summary>
/// Tracks a single armed inline 2-step confirmation key with a 3-second auto-disarm timeout.
/// First click arms the key (returns false); second click within the timeout confirms (returns true).
/// Clicking a different key or losing focus disarms the previous one cleanly.
/// </summary>
public sealed class InlineConfirmCoordinator : IDisposable
{
    public const string ConfirmLabel = "Confirm?";

    private readonly TimeSpan _timeout;
    private DispatcherTimer? _timer;
    private bool _disposed;

    public InlineConfirmCoordinator(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(3);
    }

    public string? ArmedKey { get; private set; }

    public event EventHandler? ArmedKeyChanged;

    public bool IsArmed(string? key) =>
        !string.IsNullOrEmpty(key) && string.Equals(ArmedKey, key, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns <c>true</c> if <paramref name="key"/> was already armed (execute now and disarm).
    /// Returns <c>false</c> when arming <paramref name="key"/> for the first time.
    /// </summary>
    public bool ArmOrConfirm(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        if (IsArmed(key))
        {
            Disarm();
            return true;
        }

        ArmedKey = key;
        RestartTimer();
        ArmedKeyChanged?.Invoke(this, EventArgs.Empty);
        return false;
    }

    public void Disarm(string? onlyIfKey = null)
    {
        if (ArmedKey is null)
        {
            return;
        }

        if (onlyIfKey is not null && !string.Equals(ArmedKey, onlyIfKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        StopTimer();
        ArmedKey = null;
        ArmedKeyChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Deterministic timeout trigger for headless unit tests without sleeping 3 seconds.</summary>
    public void TickTimeoutForTest() => Disarm();

    private void RestartTimer()
    {
        StopTimer();
        if (_disposed)
        {
            return;
        }

        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                _timer = new DispatcherTimer { Interval = _timeout };
                _timer.Tick += OnTimerTick;
                _timer.Start();
            }
        }
        catch
        {
            // Headless tests without an active Dispatcher loop rely on Disarm / TickTimeoutForTest.
        }
    }

    private void StopTimer()
    {
        if (_timer is { } t)
        {
            t.Stop();
            t.Tick -= OnTimerTick;
            _timer = null;
        }
    }

    private void OnTimerTick(object? sender, EventArgs e) => Disarm();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        StopTimer();
    }
}
