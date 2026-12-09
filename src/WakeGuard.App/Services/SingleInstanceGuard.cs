using System.Threading;

namespace WakeGuard.App.Services;

/// <summary>
/// Enforces single-instance execution via a named mutex and notifies the primary
/// instance to restore its window when a second instance is launched.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\WakeGuard_SingleInstance_Mutex_v1";
    private const string ActivateEventName = @"Local\WakeGuard_Activate_Event_v1";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activateEvent;
    private RegisteredWaitHandle? _registeredWait;
    private bool _disposed;

    private SingleInstanceGuard(Mutex mutex, EventWaitHandle activateEvent, bool isPrimary)
    {
        _mutex = mutex;
        _activateEvent = activateEvent;
        IsPrimaryInstance = isPrimary;
    }

    public bool IsPrimaryInstance { get; }

    public static SingleInstanceGuard Acquire()
    {
        var mutex = new Mutex(initiallyOwned: false, MutexName);
        var hasHandle = false;
        try
        {
            hasHandle = mutex.WaitOne(0, exitContext: false);
        }
        catch (AbandonedMutexException)
        {
            // Previous instance terminated unexpectedly; this instance now owns the mutex.
            hasHandle = true;
        }

        var activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        return new SingleInstanceGuard(mutex, activateEvent, hasHandle);
    }

    public void SignalPrimaryToActivate()
    {
        try
        {
            _activateEvent.Set();
        }
        catch
        {
            // Ignore if primary is shutting down
        }
    }

    public void StartListening(Action onActivateRequested)
    {
        if (!IsPrimaryInstance || _registeredWait is not null)
        {
            return;
        }

        _registeredWait = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, timedOut) =>
            {
                if (!timedOut && !_disposed)
                {
                    onActivateRequested();
                }
            },
            state: null,
            millisecondsTimeOutInterval: -1,
            executeOnlyOnce: false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _registeredWait?.Unregister(null);
        _registeredWait = null;

        if (IsPrimaryInstance)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }

        _activateEvent.Dispose();
        _mutex.Dispose();
    }
}
