using System.Diagnostics;
using System.Runtime.InteropServices;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Interop;

public interface IAudioSessionProvider
{
    IReadOnlyList<AudioSessionInfo> GetActiveRenderSessions();

    IReadOnlyList<AudioSessionInfo> GetActiveCaptureSessions() => [];

    bool HasConnectedBluetoothAudioEndpoint() => false;
}

/// <summary>
/// Lightweight, read-only Windows Core Audio (WASAPI) COM interop for enumerating
/// currently active render audio sessions and peak levels without third-party dependencies.
/// Devices and their sessions are kept between samples and listed again only when Windows reports a change (see
/// <c>Endpoint</c>), so a sample costs a few calls per known session rather than a full listing.
/// </summary>
public sealed partial class WasapiAudioSessionProvider : IAudioSessionProvider
{
    private const int ERender = 0;
    private const int ECapture = 1;
    private const uint DeviceStateActive = 0x00000001;
    private const uint StgmRead = 0;
    private const uint ClsCtxAll = 0x17;
    private const int AudioSessionStateActive = 1;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private static readonly PropertyKey PkeyDeviceFriendlyName = new(
        new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    private static readonly PropertyKey PkeyDeviceInstanceId = new(
        new Guid("78C34FC8-104A-4ACA-9EA4-524D52996E57"), 256);

    private const int AudioSessionStateExpired = 2;

    /// <summary>
    /// How often everything is listed afresh even though Windows reports no change: a safety net for a missed
    /// notification or a restarted audio service, and it lets go of sessions whose apps have closed. A listing costs a
    /// few milliseconds, so this bounds a missed new session to two minutes for next to nothing.
    /// </summary>
    private const long RelistEveryMs = 2 * 60 * 1000;

    /// <summary>How often each known session is asked for its state, in case a state notification went missing.</summary>
    private const long StatePollEveryMs = 30 * 1000;

    /// <summary>How soon to list everything afresh after a call into a session fails.</summary>
    private const long RelistAfterFailureMs = 30 * 1000;

    public IReadOnlyList<AudioSessionInfo> GetActiveRenderSessions() =>
        EnumerateActiveSessions(ERender);

    public IReadOnlyList<AudioSessionInfo> GetActiveCaptureSessions() =>
        EnumerateActiveSessions(ECapture);

    public bool HasConnectedBluetoothAudioEndpoint()
    {
        lock (Gate)
        {
            foreach (var endpoint in Endpoints.Values)
            {
                if (IsBluetoothEndpoint(endpoint.InstanceId, endpoint.FriendlyName))
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// What's kept per audio device between samples: listing devices and their sessions is the costly part of a
    /// sample (about 10 ms with many virtual devices), so it's done only when Windows reports that a device or session
    /// appeared, and every <see cref="RelistEveryMs"/> regardless. A sample then just asks each known session whether
    /// it's playing. Guarded by <see cref="Gate"/>.
    /// </summary>
    private sealed class Endpoint
    {
        public required int DataFlow { get; init; }
        public required string FriendlyName { get; init; }
        public string? InstanceId { get; init; }
        public IAudioSessionManager2? Manager { get; init; }
        public object? ManagerObject { get; init; }
        public IAudioEndpointVolume? Volume { get; init; }
        public object? VolumeObject { get; init; }
        public SessionWatcher? Watcher { get; set; }
        public List<Session>? Sessions { get; set; }

        public void ReleaseSessions()
        {
            if (Sessions is null)
            {
                return;
            }
            foreach (var session in Sessions)
            {
                session.Release();
            }
            Sessions = null;
        }

        public void Release()
        {
            if (Watcher is not null && Manager is not null)
            {
                try
                {
                    Manager.UnregisterSessionNotification(Watcher);
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException)
                {
                    // The audio service is gone; nothing left to unregister from
                }
            }
            Watcher = null;
            ReleaseSessions();
            ReleaseCom(Manager);
            if (!ReferenceEquals(ManagerObject, Manager))
            {
                ReleaseCom(ManagerObject);
            }
            ReleaseCom(Volume);
            if (!ReferenceEquals(VolumeObject, Volume))
            {
                ReleaseCom(VolumeObject);
            }
        }
    }

    /// <summary>
    /// One audio session as listed, with what never changes for it read once. Windows tells it when the session starts
    /// or stops playing (on an audio service thread, so it only records the state), which means a sample makes no calls
    /// at all for the many sessions that sit idle.
    /// </summary>
    [ComVisible(true)]
    private sealed class Session : IAudioSessionEvents
    {
        private volatile int _state = -1;
        private volatile bool _disconnected;

        public required IAudioSessionControl Control { get; init; }
        public IAudioMeterInformation? Meter { get; init; }
        public ISimpleAudioVolume? SimpleVolume { get; init; }
        public required uint ProcessId { get; init; }
        public required bool IsSystemSounds { get; init; }
        public string? ProcessName { get; set; }
        public string? ExecutablePath { get; set; }

        /// <summary>Whether Windows reports state changes; if not, the state is asked for every sample.</summary>
        public bool Watched { get; set; }

        public int State
        {
            get => _state;
            set => _state = value;
        }

        /// <summary>The device went away, the audio service stopped, or similar.</summary>
        public bool Disconnected => _disconnected;

        /// <summary>Expired, disconnected or no longer answering: skipped until the next listing drops it.</summary>
        public bool Gone { get; set; }

        public void Release()
        {
            if (Watched)
            {
                try
                {
                    Control.UnregisterAudioSessionNotification(this);
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException)
                {
                    // The audio service is gone; nothing left to unregister from
                }
                Watched = false;
            }
            ReleaseCom(Control);
        }

        public int OnStateChanged(int newState)
        {
            _state = newState;
            return 0;
        }

        public int OnSessionDisconnected(int disconnectReason)
        {
            _disconnected = true;
            return 0;
        }

        public int OnDisplayNameChanged(IntPtr newDisplayName, IntPtr eventContext) => 0;

        public int OnIconPathChanged(IntPtr newIconPath, IntPtr eventContext) => 0;

        public int OnSimpleVolumeChanged(float newVolume, int newMute, IntPtr eventContext) => 0;

        public int OnChannelVolumeChanged(uint channelCount, IntPtr newChannelVolumes, uint changedChannel, IntPtr eventContext) => 0;

        public int OnGroupingParamChanged(IntPtr newGroupingParam, IntPtr eventContext) => 0;
    }

    /// <summary>
    /// Told by Windows when a session appears on a device. Runs on an audio service thread, so it only raises a flag
    /// for the next sample to act on.
    /// </summary>
    [ComVisible(true)]
    private sealed class SessionWatcher : IAudioSessionNotification
    {
        private volatile bool _sessionCreated;

        public bool SessionCreated
        {
            get => _sessionCreated;
            set => _sessionCreated = value;
        }

        public int OnSessionCreated(IntPtr newSession)
        {
            _sessionCreated = true;
            return 0;
        }
    }

    /// <summary>Told by Windows when an audio device is added, removed, enabled or disabled; raises a flag only.</summary>
    [ComVisible(true)]
    private sealed class DeviceWatcher : IMMNotificationClient
    {
        public int OnDeviceStateChanged(IntPtr deviceId, uint newState) => MarkDevicesChanged();

        public int OnDeviceAdded(IntPtr deviceId) => MarkDevicesChanged();

        public int OnDeviceRemoved(IntPtr deviceId) => MarkDevicesChanged();

        public int OnDefaultDeviceChanged(int dataFlow, int role, IntPtr defaultDeviceId) => 0;

        public int OnPropertyValueChanged(IntPtr deviceId, PropertyKey key) => 0;

        private static int MarkDevicesChanged()
        {
            Interlocked.Or(ref _devicesChanged, (1 << ERender) | (1 << ECapture));
            return 0;
        }
    }

    private static readonly object Gate = new();
    private static IMMDeviceEnumerator? _enumerator;
    private static DeviceWatcher? _deviceWatcher;
    private static readonly Dictionary<string, Endpoint> Endpoints = new(StringComparer.Ordinal);

    /// <summary>When each kind of device (render, capture) is next listed afresh; 0 = never listed yet.</summary>
    private static readonly long[] NextRelistMs = new long[2];

    /// <summary>When each kind of device next has every session's state asked for directly.</summary>
    private static readonly long[] NextStatePollMs = new long[2];

    /// <summary>One bit per kind of device, set by <see cref="DeviceWatcher"/>.</summary>
    private static int _devicesChanged;

    private static List<AudioSessionInfo> EnumerateActiveSessions(int dataFlow)
    {
        var results = new List<AudioSessionInfo>();
        lock (Gate)
        {
            try
            {
                if (_enumerator is null)
                {
                    var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: true)!;
                    _enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
                    var watcher = new DeviceWatcher();
                    if (_enumerator.RegisterEndpointNotificationCallback(watcher) == 0)
                    {
                        _deviceWatcher = watcher;
                    }
                }

                var nowMs = Environment.TickCount64;
                var flowBit = 1 << dataFlow;
                // Cleared before listing, so a change that lands while listing is picked up next time
                var devicesChanged = (Interlocked.And(ref _devicesChanged, ~flowBit) & flowBit) != 0;
                if (nowMs >= NextRelistMs[dataFlow] || _deviceWatcher is null)
                {
                    ReleaseEndpoints(dataFlow);
                    NextRelistMs[dataFlow] = nowMs + RelistEveryMs;
                    devicesChanged = true;
                }
                if (devicesChanged)
                {
                    ListDevices(dataFlow);
                }

                // Session states come from Windows' notifications; asking every session directly now and then
                // covers a notification that never arrives
                var pollStates = nowMs >= NextStatePollMs[dataFlow];
                if (pollStates)
                {
                    NextStatePollMs[dataFlow] = nowMs + StatePollEveryMs;
                }

                List<string>? failed = null;
                foreach (var (endpointId, endpoint) in Endpoints)
                {
                    if (endpoint.DataFlow != dataFlow)
                    {
                        continue;
                    }
                    try
                    {
                        ReadDeviceSessions(endpoint, endpointId, results, nowMs, pollStates);
                    }
                    catch (COMException)
                    {
                        // Endpoint disconnected or inaccessible: open it afresh next time
                        (failed ??= []).Add(endpointId);
                    }
                }
                if (failed is not null)
                {
                    foreach (var endpointId in failed)
                    {
                        if (Endpoints.Remove(endpointId, out var stale))
                        {
                            stale.Release();
                        }
                    }
                    Interlocked.Or(ref _devicesChanged, flowBit);
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException)
            {
                // Audio service unavailable, stopped or restarted: start over next time
                ReleaseAll();
            }
        }

        return results;
    }

    /// <summary>Lists the connected devices of one kind, opening new ones and letting go of ones that are gone.</summary>
    private static void ListDevices(int dataFlow)
    {
        IMMDeviceCollection? collection = null;
        try
        {
            var hr = _enumerator!.EnumAudioEndpoints(dataFlow, DeviceStateActive, out collection);
            if (hr != 0)
            {
                // Audio service unavailable: start over from a new enumerator next time
                throw new COMException("Listing audio devices failed", hr);
            }
            if (collection is null || collection.GetCount(out var deviceCount) != 0)
            {
                return;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (uint i = 0; i < deviceCount; i++)
            {
                IMMDevice? device = null;
                string? endpointId = null;
                try
                {
                    if (collection.Item(i, out device) != 0 || device is null || device.GetId(out endpointId) != 0 || endpointId is null)
                    {
                        continue;
                    }
                    seen.Add(endpointId);
                    if (!Endpoints.ContainsKey(endpointId))
                    {
                        Endpoints[endpointId] = OpenEndpoint(device, endpointId, dataFlow);
                    }
                }
                catch (COMException)
                {
                    // Device vanished while being opened; the removal notification lists again
                }
                finally
                {
                    ReleaseCom(device);
                }
            }

            // Devices of this kind that are gone
            foreach (var gone in Endpoints.Where(kv => kv.Value.DataFlow == dataFlow && !seen.Contains(kv.Key)).ToList())
            {
                gone.Value.Release();
                Endpoints.Remove(gone.Key);
            }
        }
        finally
        {
            ReleaseCom(collection);
        }
    }

    private static void ReleaseEndpoints(int dataFlow)
    {
        foreach (var kv in Endpoints.Where(kv => kv.Value.DataFlow == dataFlow).ToList())
        {
            kv.Value.Release();
            Endpoints.Remove(kv.Key);
        }
    }

    private static void ReleaseAll()
    {
        foreach (var endpoint in Endpoints.Values)
        {
            endpoint.Release();
        }
        Endpoints.Clear();
        if (_enumerator is not null && _deviceWatcher is not null)
        {
            try
            {
                _enumerator.UnregisterEndpointNotificationCallback(_deviceWatcher);
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException)
            {
                // The audio service is gone; nothing left to unregister from
            }
        }
        _deviceWatcher = null;
        ReleaseCom(_enumerator);
        _enumerator = null;
        Array.Clear(NextRelistMs);
        Array.Clear(NextStatePollMs);
    }

    private static Endpoint OpenEndpoint(IMMDevice device, string endpointId, int dataFlow)
    {
        var (friendlyName, instanceId) = ReadEndpointProperties(device, endpointId);

        object? volumeObj = null;
        try
        {
            if (device.Activate(in IidIAudioEndpointVolume, ClsCtxAll, IntPtr.Zero, out volumeObj) != 0)
            {
                volumeObj = null;
            }
        }
        catch (COMException)
        {
            // Virtual endpoints may not expose IAudioEndpointVolume
            volumeObj = null;
        }

        object? managerObj = null;
        if (device.Activate(in IidIAudioSessionManager2, ClsCtxAll, IntPtr.Zero, out managerObj) != 0)
        {
            managerObj = null;
        }

        return new Endpoint
        {
            DataFlow = dataFlow,
            FriendlyName = friendlyName,
            InstanceId = instanceId,
            ManagerObject = managerObj,
            Manager = managerObj as IAudioSessionManager2,
            VolumeObject = volumeObj,
            Volume = volumeObj as IAudioEndpointVolume
        };
    }

    /// <summary>
    /// Lists a device's sessions afresh, letting go of the previous listing. Registers for new-session notifications
    /// first: Windows sends them only to a client that has listed sessions since registering.
    /// </summary>
    private static void ListSessions(Endpoint endpoint, IAudioSessionManager2 manager)
    {
        if (endpoint.Watcher is null)
        {
            var watcher = new SessionWatcher();
            if (manager.RegisterSessionNotification(watcher) == 0)
            {
                endpoint.Watcher = watcher;
            }
        }
        else
        {
            // Lowered before listing, so a session that appears while listing is listed next time
            endpoint.Watcher.SessionCreated = false;
        }

        endpoint.ReleaseSessions();
        var sessions = new List<Session>();
        endpoint.Sessions = sessions;

        IAudioSessionEnumerator? sessionEnum = null;
        try
        {
            if (manager.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum is null
                || sessionEnum.GetCount(out var sessionCount) != 0)
            {
                return;
            }

            for (var s = 0; s < sessionCount; s++)
            {
                IAudioSessionControl? control = null;
                Session? session = null;
                try
                {
                    if (sessionEnum.GetSession(s, out control) != 0 || control is null)
                    {
                        continue;
                    }
                    if (control is not IAudioSessionControl2 control2)
                    {
                        ReleaseCom(control);
                        continue;
                    }

                    uint pid = 0;
                    var isSystemSounds = control2.IsSystemSoundsSession() == 0;
                    if (!isSystemSounds)
                    {
                        control2.GetProcessId(out pid);
                    }
                    session = new Session
                    {
                        Control = control,
                        Meter = control as IAudioMeterInformation,
                        SimpleVolume = control as ISimpleAudioVolume,
                        ProcessId = pid,
                        IsSystemSounds = isSystemSounds
                    };
                    // Registered before reading the state, so no change between the two is missed
                    session.Watched = control.RegisterAudioSessionNotification(session) == 0;
                    if (control.GetState(out var state) == 0)
                    {
                        session.State = state;
                    }
                    sessions.Add(session);
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException)
                {
                    // Session closed mid-listing
                    if (session is not null)
                    {
                        session.Release();
                    }
                    else
                    {
                        ReleaseCom(control);
                    }
                }
            }
        }
        finally
        {
            ReleaseCom(sessionEnum);
        }
    }

    private static void ReadDeviceSessions(Endpoint endpoint, string endpointId, List<AudioSessionInfo> results, long nowMs, bool pollStates)
    {
        if (endpoint.Manager is not { } manager)
        {
            return;
        }
        if (endpoint.Sessions is null || endpoint.Watcher is null || endpoint.Watcher.SessionCreated)
        {
            ListSessions(endpoint, manager);
        }

        bool? endpointMuted = null;
        foreach (var session in endpoint.Sessions!)
        {
            if (session.Gone)
            {
                continue;
            }

            if (pollStates || !session.Watched)
            {
                if (session.Control.GetState(out var polled) != 0)
                {
                    // Not answering: the audio service may have restarted, so list everything again soon
                    session.Gone = true;
                    NextRelistMs[endpoint.DataFlow] = Math.Min(NextRelistMs[endpoint.DataFlow], nowMs + RelistAfterFailureMs);
                    continue;
                }
                session.State = polled;
            }
            if (session.Disconnected)
            {
                session.Gone = true;
                NextRelistMs[endpoint.DataFlow] = Math.Min(NextRelistMs[endpoint.DataFlow], nowMs + RelistAfterFailureMs);
                continue;
            }

            var state = session.State;
            if (state == AudioSessionStateExpired)
            {
                session.Gone = true;
                continue;
            }
            if (state != AudioSessionStateActive)
            {
                continue;
            }

            endpointMuted ??= endpoint.Volume is { } volume && volume.GetMute(out var endpointMute) == 0 && endpointMute;

            var peak = 0f;
            if (session.Meter is { } meter && meter.GetPeakValue(out peak) != 0)
            {
                peak = 0f;
            }
            else
            {
                peak = NormalizePeakValue(peak);
            }

            var sessionMuted = endpointMuted.Value;
            var sessionVol = 1.0f;
            if (session.SimpleVolume is { } simpleVol)
            {
                if (simpleVol.GetMute(out var muted) == 0 && muted)
                {
                    sessionMuted = true;
                }
                if (simpleVol.GetMasterVolume(out var vol) == 0)
                {
                    sessionVol = vol;
                }
            }

            if (session.ProcessName is null)
            {
                (session.ProcessName, session.ExecutablePath) = ResolveProcessInfo(session.ProcessId, session.IsSystemSounds);
            }
            results.Add(new AudioSessionInfo(
                session.ProcessId,
                session.ProcessName,
                session.ExecutablePath,
                endpointId,
                endpoint.FriendlyName,
                endpoint.InstanceId,
                peak,
                IsMuted: sessionMuted,
                SessionVolume: sessionVol,
                IsSystemSounds: session.IsSystemSounds,
                IsBluetoothDevice: IsBluetoothEndpoint(endpoint.InstanceId, endpoint.FriendlyName)));
        }
    }

    public static float NormalizePeakValue(float rawPeak) =>
        float.IsFinite(rawPeak) ? Math.Clamp(rawPeak, 0f, 1f) : 0f;

    public static bool IsBluetoothEndpoint(string? instanceId, string? friendlyName)
    {
        if (!string.IsNullOrWhiteSpace(instanceId)
            && (instanceId.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase)
                || instanceId.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase)
                || instanceId.Contains("BTHLE", StringComparison.OrdinalIgnoreCase)
                || instanceId.Contains("BLUETOOTH", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(instanceId) && !string.IsNullOrWhiteSpace(friendlyName))
        {
            return friendlyName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)
                || friendlyName.Contains("Hands-Free AG Audio", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static (string FriendlyName, string? InstanceId) ReadEndpointProperties(IMMDevice device, string? fallbackId)
    {
        IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(StgmRead, out store) != 0 || store is null)
            {
                return (fallbackId ?? "Audio Device", null);
            }

            var friendly = ReadStringProperty(store, in PkeyDeviceFriendlyName) ?? fallbackId ?? "Audio Device";
            var instanceId = ReadStringProperty(store, in PkeyDeviceInstanceId);
            return (friendly, instanceId);
        }
        catch (COMException)
        {
            return (fallbackId ?? "Audio Device", null);
        }
        finally
        {
            ReleaseCom(store);
        }
    }

    private static string? ReadStringProperty(IPropertyStore store, in PropertyKey key)
    {
        var pv = new PropVariant();
        try
        {
            if (store.GetValue(in key, out pv) != 0)
            {
                return null;
            }

            if (pv.vt == 31 && pv.ptrVal != IntPtr.Zero) // VT_LPWSTR
            {
                return Marshal.PtrToStringUni(pv.ptrVal);
            }

            return null;
        }
        finally
        {
            PropVariantClear(ref pv);
        }
    }

    private static (string ProcessName, string? ExecutablePath) ResolveProcessInfo(uint pid, bool isSystemSounds)
    {
        if (isSystemSounds || pid == 0)
        {
            return ("System Sounds", null);
        }

        string? exePath = null;
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle != IntPtr.Zero)
        {
            try
            {
                var buffer = new char[1024];
                var size = (uint)buffer.Length;
                if (QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0)
                {
                    exePath = new string(buffer, 0, (int)size);
                }
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            return (Path.GetFileName(exePath), exePath);
        }

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return ($"{proc.ProcessName}.exe", null);
        }
        catch
        {
            return ($"PID {pid}", null);
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            Marshal.FinalReleaseComObject(obj);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        uint dwFlags,
        [Out] char[] lpExeName,
        ref uint lpdwSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr hObject);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey
    {
        public readonly Guid fmtid;
        public readonly uint pid;

        public PropertyKey(Guid fmtid, uint pid)
        {
            this.fmtid = fmtid;
            this.pid = pid;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr ptrVal;
        public IntPtr ptrVal2;
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection? ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? ppDevice);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
    }

    [ComImport]
    [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        [PreserveSig]
        int OnDeviceStateChanged(IntPtr pwstrDeviceId, uint dwNewState);

        [PreserveSig]
        int OnDeviceAdded(IntPtr pwstrDeviceId);

        [PreserveSig]
        int OnDeviceRemoved(IntPtr pwstrDeviceId);

        [PreserveSig]
        int OnDefaultDeviceChanged(int flow, int role, IntPtr pwstrDefaultDeviceId);

        [PreserveSig]
        int OnPropertyValueChanged(IntPtr pwstrDeviceId, PropertyKey key);
    }

    [ComImport]
    [Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionNotification
    {
        [PreserveSig]
        int OnSessionCreated(IntPtr newSession);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint pcDevices);

        [PreserveSig]
        int Item(uint nDevice, out IMMDevice? ppDevice);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(
            in Guid iid,
            uint dwClsCtx,
            IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);

        [PreserveSig]
        int OpenPropertyStore(uint stgmAccess, out IPropertyStore? ppProperties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? ppstrId);
    }

    [ComImport]
    [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint cProps);

        [PreserveSig]
        int GetAt(uint iProp, out PropertyKey pkey);

        [PreserveSig]
        int GetValue(in PropertyKey key, out PropVariant pv);
    }

    [ComImport]
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig]
        int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IntPtr sessionControl);

        [PreserveSig]
        int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out IntPtr audioVolume);

        [PreserveSig]
        int GetSessionEnumerator(out IAudioSessionEnumerator? sessionEnum);

        [PreserveSig]
        int RegisterSessionNotification(IAudioSessionNotification sessionNotification);

        [PreserveSig]
        int UnregisterSessionNotification(IAudioSessionNotification sessionNotification);
    }

    [ComImport]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig]
        int GetCount(out int sessionCount);

        [PreserveSig]
        int GetSession(int sessionCount, out IAudioSessionControl? session);
    }

    [ComImport]
    [Guid("24918ACC-64B3-37C1-8CA9-74A66E9957A8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEvents
    {
        [PreserveSig]
        int OnDisplayNameChanged(IntPtr newDisplayName, IntPtr eventContext);

        [PreserveSig]
        int OnIconPathChanged(IntPtr newIconPath, IntPtr eventContext);

        [PreserveSig]
        int OnSimpleVolumeChanged(float newVolume, int newMute, IntPtr eventContext);

        [PreserveSig]
        int OnChannelVolumeChanged(uint channelCount, IntPtr newChannelVolumes, uint changedChannel, IntPtr eventContext);

        [PreserveSig]
        int OnGroupingParamChanged(IntPtr newGroupingParam, IntPtr eventContext);

        [PreserveSig]
        int OnStateChanged(int newState);

        [PreserveSig]
        int OnSessionDisconnected(int disconnectReason);
    }

    [ComImport]
    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig]
        int GetState(out int pRetVal);

        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, in Guid eventContext);

        [PreserveSig]
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, in Guid eventContext);

        [PreserveSig]
        int GetGroupingParam(out Guid pRetVal);

        [PreserveSig]
        int SetGroupingParam(in Guid @override, in Guid eventContext);

        [PreserveSig]
        int RegisterAudioSessionNotification(IAudioSessionEvents newNotifications);

        [PreserveSig]
        int UnregisterAudioSessionNotification(IAudioSessionEvents newNotifications);
    }

    [ComImport]
    [Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig]
        int GetState(out int pRetVal);

        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, in Guid eventContext);

        [PreserveSig]
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, in Guid eventContext);

        [PreserveSig]
        int GetGroupingParam(out Guid pRetVal);

        [PreserveSig]
        int SetGroupingParam(in Guid @override, in Guid eventContext);

        [PreserveSig]
        int RegisterAudioSessionNotification(IntPtr newNotifications);

        [PreserveSig]
        int UnregisterAudioSessionNotification(IntPtr newNotifications);

        [PreserveSig]
        int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

        [PreserveSig]
        int GetProcessId(out uint pRetVal);

        [PreserveSig]
        int IsSystemSoundsSession();
    }

    [ComImport]
    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig]
        int GetPeakValue(out float pfPeak);
    }

    [ComImport]
    [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig]
        int SetMasterVolume(float fLevel, in Guid eventContext);

        [PreserveSig]
        int GetMasterVolume(out float pfLevel);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, in Guid eventContext);

        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig]
        int RegisterControlChangeNotify(IntPtr pNotify);

        [PreserveSig]
        int UnregisterControlChangeNotify(IntPtr pNotify);

        [PreserveSig]
        int GetChannelCount(out uint pnChannelCount);

        [PreserveSig]
        int SetMasterVolumeLevel(float fLevelDb, in Guid pguidEventContext);

        [PreserveSig]
        int SetMasterVolumeLevelScalar(float fLevel, in Guid pguidEventContext);

        [PreserveSig]
        int GetMasterVolumeLevel(out float pfLevelDb);

        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float pfLevel);

        [PreserveSig]
        int SetChannelVolumeLevel(uint nChannel, float fLevelDb, in Guid pguidEventContext);

        [PreserveSig]
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, in Guid pguidEventContext);

        [PreserveSig]
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDb);

        [PreserveSig]
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, in Guid pguidEventContext);

        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }
}
