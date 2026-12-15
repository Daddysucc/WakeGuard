using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Dependency-free native WinRT COM reader for Windows
/// <c>Windows.Devices.Sensors.HumanPresenceSensor</c>. Probes <c>GetDefaultAsync()</c>
/// asynchronously off the caller/worker thread; latches unavailable with zero polling overhead when hardware is absent.
/// </summary>
internal sealed class WindowsHumanPresenceSensorProvider : IHumanPresenceProvider, IDisposable
{
    private const string RuntimeClassName = "Windows.Devices.Sensors.HumanPresenceSensor";
    private const int AsyncStatusStarted = 0;
    private const int AsyncStatusCompleted = 1;
    private const int StartupProbeTimeoutMs = 2500;
    private const int StartupProbePollIntervalMs = 25;
    private const int MaxTimeoutRetries = 2;

    private const int ProbeNotStarted = 0;
    private const int ProbeProbing = 1;
    private const int ProbeAvailable = 2;
    private const int ProbeUnavailable = 3;

    private const int S_OK = 0;
    private const int S_FALSE = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    [ThreadStatic]
    private static bool _winRtInitialized;

    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-C000-000000000046");
    private static readonly Guid IidSensorStatics = new("2ae89842-dba9-56b2-9f27-eac69d621004");
    private static readonly Guid IidSensor = new("2116788b-e389-5cc3-9a97-cb17be1008bd");
    private static readonly Guid IidReading = new("83533bf5-a85a-5d50-8be4-6072d745a3bb");

    private readonly object _gate = new();
    private IntPtr _sensor;
    private int _probeState = ProbeNotStarted;
    private int _timeoutRetries;
    private int _disposed;
    private HumanPresenceState _lastState = HumanPresenceState.Unavailable;
    private DateTimeOffset? _stateChangedUtc;

    public HumanPresenceSnapshot Sample(DateTimeOffset nowUtc)
    {
        // Lock-free fast-path when disposed, confirmed unavailable, or background probe is still running
        if (Volatile.Read(ref _disposed) != 0)
        {
            return HumanPresenceSnapshot.Unavailable;
        }

        var state = Volatile.Read(ref _probeState);
        if (state is ProbeUnavailable or ProbeProbing)
        {
            return HumanPresenceSnapshot.Unavailable;
        }

        if (state == ProbeNotStarted)
        {
            if (Interlocked.CompareExchange(ref _probeState, ProbeProbing, ProbeNotStarted) == ProbeNotStarted)
            {
                _ = Task.Run(RunStartupProbeAsync);
            }
            return HumanPresenceSnapshot.Unavailable;
        }

        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0
                || Volatile.Read(ref _probeState) != ProbeAvailable
                || _sensor == IntPtr.Zero)
            {
                return HumanPresenceSnapshot.Unavailable;
            }

            try
            {
                EnsureWinRtInitialized();
                var readingState = ReadPresenceState(_sensor, out var comFailed);
                if (comFailed)
                {
                    ReleaseCom(ref _sensor);
                    _lastState = HumanPresenceState.Unavailable;
                    _stateChangedUtc = null;
                    Volatile.Write(ref _probeState, ProbeNotStarted);
                    return HumanPresenceSnapshot.Unavailable;
                }

                if (readingState != _lastState)
                {
                    _lastState = readingState;
                    _stateChangedUtc = nowUtc;
                }
                return new HumanPresenceSnapshot(true, readingState, _stateChangedUtc);
            }
            catch
            {
                ReleaseCom(ref _sensor);
                _lastState = HumanPresenceState.Unavailable;
                _stateChangedUtc = null;
                Volatile.Write(ref _probeState, ProbeUnavailable);
                return HumanPresenceSnapshot.Unavailable;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            ReleaseCom(ref _sensor);
            _lastState = HumanPresenceState.Unavailable;
            _stateChangedUtc = null;
            Volatile.Write(ref _probeState, ProbeUnavailable);
        }
    }

    private async Task RunStartupProbeAsync()
    {
        IntPtr pAsyncOp = IntPtr.Zero;
        IntPtr pAsyncInfo = IntPtr.Zero;
        IntPtr pSensorRaw = IntPtr.Zero;
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (!StartGetDefaultAsync(out pAsyncOp, out var permanentFailure))
            {
                Volatile.Write(ref _probeState, permanentFailure ? ProbeUnavailable : ProbeNotStarted);
                return;
            }

            var iidInfo = IidAsyncInfo;
            if (Marshal.QueryInterface(pAsyncOp, in iidInfo, out pAsyncInfo) != 0 || pAsyncInfo == IntPtr.Zero)
            {
                Volatile.Write(ref _probeState, ProbeUnavailable);
                return;
            }

            var deadlineMs = Environment.TickCount64 + StartupProbeTimeoutMs;
            var status = AsyncStatusStarted;
            while (Volatile.Read(ref _disposed) == 0)
            {
                if (GetAsyncStatus(pAsyncInfo, out status) != 0)
                {
                    CloseAsyncInfo(pAsyncInfo);
                    Volatile.Write(ref _probeState, ProbeUnavailable);
                    return;
                }
                if (status != AsyncStatusStarted)
                {
                    break;
                }
                if (Environment.TickCount64 >= deadlineMs)
                {
                    break;
                }
                await Task.Delay(StartupProbePollIntervalMs).ConfigureAwait(false);
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                CancelAndCloseAsyncInfo(pAsyncInfo);
                return;
            }

            if (status == AsyncStatusStarted)
            {
                CancelAndCloseAsyncInfo(pAsyncInfo);
                var retries = Interlocked.Increment(ref _timeoutRetries);
                Volatile.Write(ref _probeState, retries > MaxTimeoutRetries ? ProbeUnavailable : ProbeNotStarted);
                return;
            }

            if (status != AsyncStatusCompleted)
            {
                CloseAsyncInfo(pAsyncInfo);
                Volatile.Write(ref _probeState, ProbeUnavailable);
                return;
            }

            if (!TryGetAsyncResult(pAsyncOp, out pSensorRaw) || pSensorRaw == IntPtr.Zero)
            {
                CloseAsyncInfo(pAsyncInfo);
                Volatile.Write(ref _probeState, ProbeUnavailable);
                return;
            }

            CloseAsyncInfo(pAsyncInfo);

            var pFinalSensor = QueryTypedSensor(pSensorRaw);
            if (pFinalSensor != pSensorRaw)
            {
                ReleaseCom(ref pSensorRaw);
            }
            else
            {
                pSensorRaw = IntPtr.Zero;
            }

            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    ReleaseCom(ref pFinalSensor);
                    return;
                }

                ReleaseCom(ref _sensor);
                _sensor = pFinalSensor;
                _timeoutRetries = 0;
                Volatile.Write(ref _probeState, ProbeAvailable);
            }
        }
        catch
        {
            Volatile.Write(ref _probeState, ProbeUnavailable);
        }
        finally
        {
            ReleaseCom(ref pSensorRaw);
            ReleaseCom(ref pAsyncInfo);
            ReleaseCom(ref pAsyncOp);
        }
    }

    private static unsafe bool StartGetDefaultAsync(out IntPtr pAsyncOp, out bool permanentFailure)
    {
        pAsyncOp = IntPtr.Zero;
        permanentFailure = true;
        IntPtr hClassName = IntPtr.Zero;
        IntPtr pStatics = IntPtr.Zero;
        try
        {
            EnsureWinRtInitialized();
            fixed (char* pChars = RuntimeClassName)
            {
                if (WindowsCreateString((IntPtr)pChars, RuntimeClassName.Length, out hClassName) != 0 || hClassName == IntPtr.Zero)
                {
                    return false;
                }
            }

            var iidStatics = IidSensorStatics;
            if (RoGetActivationFactory(hClassName, in iidStatics, out pStatics) != 0 || pStatics == IntPtr.Zero)
            {
                return false;
            }

            // IHumanPresenceSensorStatics::GetDefaultAsync ([8])
            var getDefaultAsyncFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(pStatics, 8);
            if (getDefaultAsyncFn(pStatics, out pAsyncOp) != 0 || pAsyncOp == IntPtr.Zero)
            {
                pAsyncOp = IntPtr.Zero;
                return false;
            }

            permanentFailure = false;
            return true;
        }
        finally
        {
            ReleaseCom(ref pStatics);
            if (hClassName != IntPtr.Zero)
            {
                _ = WindowsDeleteString(hClassName);
            }
        }
    }

    private static IntPtr QueryTypedSensor(IntPtr pSensorRaw)
    {
        var iidSensor = IidSensor;
        if (Marshal.QueryInterface(pSensorRaw, in iidSensor, out var pTypedSensor) == 0 && pTypedSensor != IntPtr.Zero)
        {
            return pTypedSensor;
        }
        return pSensorRaw;
    }

    private static unsafe int GetAsyncStatus(IntPtr pAsyncInfo, out int status)
    {
        var getStatusFn = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtableSlot(pAsyncInfo, 7);
        return getStatusFn(pAsyncInfo, out status);
    }

    private static unsafe bool TryGetAsyncResult(IntPtr pAsyncOp, out IntPtr result)
    {
        var getResultsFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(pAsyncOp, 8);
        return getResultsFn(pAsyncOp, out result) == 0;
    }

    private static unsafe void CancelAndCloseAsyncInfo(IntPtr pAsyncInfo)
    {
        if (pAsyncInfo == IntPtr.Zero)
        {
            return;
        }
        try
        {
            var cancelFn = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtableSlot(pAsyncInfo, 9);
            _ = cancelFn(pAsyncInfo);
        }
        catch { }
        CloseAsyncInfo(pAsyncInfo);
    }

    private static unsafe void CloseAsyncInfo(IntPtr pAsyncInfo)
    {
        if (pAsyncInfo == IntPtr.Zero)
        {
            return;
        }
        try
        {
            var closeFn = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtableSlot(pAsyncInfo, 10);
            _ = closeFn(pAsyncInfo);
        }
        catch { }
    }

    private static unsafe HumanPresenceState ReadPresenceState(IntPtr sensor, out bool comFailed)
    {
        comFailed = false;
        IntPtr pReadingRaw = IntPtr.Zero;
        IntPtr pReading = IntPtr.Zero;
        try
        {
            // IHumanPresenceSensor::GetCurrentReading ([9])
            var getReadingFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(sensor, 9);
            var hr = getReadingFn(sensor, out pReadingRaw);
            if (hr < 0)
            {
                comFailed = true;
                return HumanPresenceState.Unknown;
            }
            if (pReadingRaw == IntPtr.Zero)
            {
                return HumanPresenceState.Unknown;
            }

            var iidReading = IidReading;
            if (Marshal.QueryInterface(pReadingRaw, in iidReading, out pReading) != 0 || pReading == IntPtr.Zero)
            {
                pReading = pReadingRaw;
                pReadingRaw = IntPtr.Zero;
            }

            // IHumanPresenceSensorReading::get_Presence ([7]), get_Engagement ([8])
            var getPresenceFn = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtableSlot(pReading, 7);
            var getEngagementFn = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtableSlot(pReading, 8);
            var presence = 0;
            var engagement = 0;
            if (getPresenceFn(pReading, out presence) != 0)
            {
                return HumanPresenceState.Unknown;
            }
            _ = getEngagementFn(pReading, out engagement);

            // Engagement=1 (Engaged), Presence=1 (Present), Presence=2 (NotPresent)
            if (presence == 1 && engagement == 1)
            {
                return HumanPresenceState.Engaged;
            }
            if (presence == 1)
            {
                return HumanPresenceState.Present;
            }
            if (presence == 2)
            {
                return HumanPresenceState.NotPresent;
            }
            return HumanPresenceState.Unknown;
        }
        finally
        {
            ReleaseCom(ref pReading);
            ReleaseCom(ref pReadingRaw);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe IntPtr GetVtableSlot(IntPtr comPtr, int index)
    {
        var vtable = *(IntPtr**)comPtr;
        return vtable[index];
    }

    private static void EnsureWinRtInitialized()
    {
        if (_winRtInitialized)
        {
            return;
        }

        var hr = RoInitialize(1); // RO_INIT_MULTITHREADED
        if (hr is S_OK or S_FALSE or RpcEChangedMode)
        {
            _winRtInitialized = true;
        }
    }

    private static void ReleaseCom(ref IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            Marshal.Release(ptr);
            ptr = IntPtr.Zero;
        }
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsCreateString(IntPtr sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, in Guid iid, out IntPtr factory);
}
