using System.Diagnostics;
using System.Runtime.InteropServices;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Interop;

public interface IAudioSessionProvider
{
    IReadOnlyList<AudioSessionInfo> GetActiveRenderSessions();

    IReadOnlyList<AudioSessionInfo> GetActiveCaptureSessions() => [];
}

/// <summary>
/// Lightweight, read-only Windows Core Audio (WASAPI) COM interop for enumerating
/// currently active render audio sessions and peak levels without third-party dependencies.
/// All COM references are deterministically released.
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

    public IReadOnlyList<AudioSessionInfo> GetActiveRenderSessions() =>
        EnumerateActiveSessions(ERender);

    public IReadOnlyList<AudioSessionInfo> GetActiveCaptureSessions() =>
        EnumerateActiveSessions(ECapture);

    private static List<AudioSessionInfo> EnumerateActiveSessions(int dataFlow)
    {
        var results = new List<AudioSessionInfo>();
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;

        try
        {
            var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: true)!;
            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;

            var hr = enumerator.EnumAudioEndpoints(dataFlow, DeviceStateActive, out collection);
            if (hr != 0 || collection is null)
            {
                return results;
            }

            if (collection.GetCount(out var deviceCount) != 0)
            {
                return results;
            }

            for (uint i = 0; i < deviceCount; i++)
            {
                IMMDevice? device = null;
                try
                {
                    if (collection.Item(i, out device) != 0 || device is null)
                    {
                        continue;
                    }

                    ReadDeviceSessions(device, results);
                }
                catch (COMException)
                {
                    // Endpoint disconnected or inaccessible; skip cleanly.
                }
                finally
                {
                    ReleaseCom(device);
                }
            }
        }
        catch (COMException)
        {
            // Audio service unavailable or stopped.
        }
        finally
        {
            ReleaseCom(collection);
            ReleaseCom(enumerator);
        }

        return results;
    }

    private static void ReadDeviceSessions(IMMDevice device, List<AudioSessionInfo> results)
    {
        device.GetId(out var endpointId);
        var (friendlyName, instanceId) = ReadEndpointProperties(device, endpointId);
        var endpointMuted = IsEndpointMuted(device);

        object? managerObj = null;
        IAudioSessionManager2? manager = null;
        IAudioSessionEnumerator? sessionEnum = null;

        try
        {
            var hr = device.Activate(in IidIAudioSessionManager2, ClsCtxAll, IntPtr.Zero, out managerObj);
            if (hr != 0 || managerObj is not IAudioSessionManager2 sessionManager)
            {
                return;
            }

            manager = sessionManager;
            if (manager.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum is null)
            {
                return;
            }

            if (sessionEnum.GetCount(out var sessionCount) != 0)
            {
                return;
            }

            for (var s = 0; s < sessionCount; s++)
            {
                IAudioSessionControl? control = null;
                try
                {
                    if (sessionEnum.GetSession(s, out control) != 0 || control is null)
                    {
                        continue;
                    }

                    if (control.GetState(out var state) != 0 || state != AudioSessionStateActive)
                    {
                        continue;
                    }

                    if (control is not IAudioSessionControl2 control2)
                    {
                        continue;
                    }

                    uint pid = 0;
                    var isSystemSounds = control2.IsSystemSoundsSession() == 0;
                    if (!isSystemSounds)
                    {
                        control2.GetProcessId(out pid);
                    }

                    var peak = 0f;
                    if (control is IAudioMeterInformation meter)
                    {
                        try
                        {
                            meter.GetPeakValue(out peak);
                        }
                        catch (COMException)
                        {
                            peak = 0f;
                        }
                    }

                    var sessionMuted = endpointMuted;
                    var sessionVol = 1.0f;
                    if (control is ISimpleAudioVolume simpleVol)
                    {
                        try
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
                        catch (COMException)
                        {
                            // Keep default unmuted state
                        }
                    }

                    var (procName, exePath) = ResolveProcessInfo(pid, isSystemSounds);
                    results.Add(new AudioSessionInfo(
                        pid,
                        procName,
                        exePath,
                        endpointId ?? string.Empty,
                        friendlyName,
                        instanceId,
                        peak,
                        IsMuted: sessionMuted,
                        SessionVolume: sessionVol,
                        IsSystemSounds: isSystemSounds));
                }
                catch (COMException)
                {
                    // Transient session closed mid-enumeration.
                }
                finally
                {
                    ReleaseCom(control);
                }
            }
        }
        finally
        {
            ReleaseCom(sessionEnum);
            ReleaseCom(manager);
            if (!ReferenceEquals(managerObj, manager))
            {
                ReleaseCom(managerObj);
            }
        }
    }

    private static bool IsEndpointMuted(IMMDevice device)
    {
        object? epVolObj = null;
        try
        {
            if (device.Activate(in IidIAudioEndpointVolume, ClsCtxAll, IntPtr.Zero, out epVolObj) == 0
                && epVolObj is IAudioEndpointVolume epVol
                && epVol.GetMute(out var muted) == 0)
            {
                return muted;
            }
        }
        catch (COMException)
        {
            // Ignore on virtual endpoints that don't expose IAudioEndpointVolume
        }
        finally
        {
            ReleaseCom(epVolObj);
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
        int RegisterAudioSessionNotification(IntPtr newNotifications);

        [PreserveSig]
        int UnregisterAudioSessionNotification(IntPtr newNotifications);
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
