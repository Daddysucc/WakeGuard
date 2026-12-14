using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.App.Services;

/// <summary>
/// Dependency-free native WinRT COM reader for Windows
/// <c>GlobalSystemMediaTransportControlsSessionManager</c> (GSMTC). Reads active playback status,
/// <c>SourceAppUserModelId</c>, media playback type, and timeline properties without adding WinRT SDK projection packages
/// or background polling loops, degrading cleanly to <see cref="MediaTransportSnapshot.Empty"/> if unavailable.
/// </summary>
internal sealed unsafe class WindowsGsmtcMediaProvider : IMediaTransportProvider, IDisposable
{
    private const string RuntimeClassName = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";
    private const int AsyncStatusStarted = 0;
    private const int AsyncStatusCompleted = 1;
    private const int MaxAsyncWaitMs = 50;

    private const int S_OK = 0;
    private const int S_FALSE = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    [ThreadStatic]
    private static bool _winRtInitialized;

    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-C000-000000000046");
    private static readonly Guid IidSessionManagerStatics = new("2050c4ee-11a0-57de-aed7-c97c70338245");
    private static readonly Guid IidSessionManager = new("cace8eac-e86e-504a-ab31-5ff8ff1bce49");

    private readonly object _gate = new();
    private IntPtr _manager;
    private bool _unavailable;
    private bool _disposed;

    public MediaTransportSnapshot Sample(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            if (_disposed || _unavailable)
            {
                return MediaTransportSnapshot.Empty;
            }

            try
            {
                EnsureWinRtInitialized();
                var manager = EnsureManagerLocked();
                if (manager == IntPtr.Zero)
                {
                    return MediaTransportSnapshot.Empty;
                }

                return ReadSnapshotFromManager(manager, out var comFailed)
                    ?? (comFailed ? RetryAfterResetLocked() : MediaTransportSnapshot.Empty);
            }
            catch
            {
                ReleaseCom(ref _manager);
                return MediaTransportSnapshot.Empty;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            ReleaseCom(ref _manager);
        }
    }

    private MediaTransportSnapshot RetryAfterResetLocked()
    {
        ReleaseCom(ref _manager);
        var manager = EnsureManagerLocked();
        if (manager == IntPtr.Zero)
        {
            return MediaTransportSnapshot.Empty;
        }
        return ReadSnapshotFromManager(manager, out _) ?? MediaTransportSnapshot.Empty;
    }

    private IntPtr EnsureManagerLocked()
    {
        if (_manager != IntPtr.Zero)
        {
            return _manager;
        }

        IntPtr hClassName = IntPtr.Zero;
        IntPtr pStatics = IntPtr.Zero;
        IntPtr pAsyncOp = IntPtr.Zero;
        IntPtr pManagerRaw = IntPtr.Zero;
        try
        {
            fixed (char* pChars = RuntimeClassName)
            {
                if (WindowsCreateString((IntPtr)pChars, RuntimeClassName.Length, out hClassName) != 0 || hClassName == IntPtr.Zero)
                {
                    _unavailable = true;
                    return IntPtr.Zero;
                }
            }

            var iidStatics = IidSessionManagerStatics;
            if (RoGetActivationFactory(hClassName, in iidStatics, out pStatics) != 0 || pStatics == IntPtr.Zero)
            {
                _unavailable = true;
                return IntPtr.Zero;
            }

            // IGlobalSystemMediaTransportControlsSessionManagerStatics::RequestAsync ([6])
            var requestAsyncFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(pStatics, 6);
            if (requestAsyncFn(pStatics, out pAsyncOp) != 0 || pAsyncOp == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            if (!WaitAsyncOperation(pAsyncOp, out pManagerRaw) || pManagerRaw == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var iidMgr = IidSessionManager;
            if (Marshal.QueryInterface(pManagerRaw, in iidMgr, out var pTypedManager) == 0 && pTypedManager != IntPtr.Zero)
            {
                _manager = pTypedManager;
                return _manager;
            }

            _manager = pManagerRaw;
            pManagerRaw = IntPtr.Zero;
            return _manager;
        }
        finally
        {
            ReleaseCom(ref pManagerRaw);
            ReleaseCom(ref pAsyncOp);
            ReleaseCom(ref pStatics);
            if (hClassName != IntPtr.Zero)
            {
                _ = WindowsDeleteString(hClassName);
            }
        }
    }

    private static MediaTransportSnapshot? ReadSnapshotFromManager(IntPtr manager, out bool comFailed)
    {
        comFailed = false;
        IntPtr pSessions = IntPtr.Zero;
        IntPtr pBestSession = IntPtr.Zero;
        MediaTransportSnapshot? pausedCandidate = null;
        try
        {
            // Try GetSessions ([7]) first so a Playing background session wins even if another app had focus
            var getSessionsFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(manager, 7);
            var hr = getSessionsFn(manager, out pSessions);
            if (hr < 0)
            {
                comFailed = true;
                return null;
            }

            if (pSessions != IntPtr.Zero)
            {
                var getSizeFn = (delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)GetVtableSlot(pSessions, 7);
                if (getSizeFn(pSessions, out var count) == 0 && count > 0)
                {
                    var getAtFn = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVtableSlot(pSessions, 6);
                    var limit = Math.Min(count, 16u);
                    for (uint i = 0; i < limit; i++)
                    {
                        IntPtr pSess = IntPtr.Zero;
                        try
                        {
                            if (getAtFn(pSessions, i, out pSess) == 0 && pSess != IntPtr.Zero)
                            {
                                var snap = ReadSession(pSess, includeMediaTitle: false);
                                if (snap is { IsPlaying: true })
                                {
                                    // Re-read Playing session with title/media fallback if needed
                                    return snap.MediaType == MediaTransportType.Unknown
                                        ? ReadSession(pSess, includeMediaTitle: true) ?? snap
                                        : snap;
                                }
                                pausedCandidate ??= snap is { IsPaused: true } ? snap : pausedCandidate;
                            }
                        }
                        finally
                        {
                            ReleaseCom(ref pSess);
                        }
                    }
                }
            }

            if (pausedCandidate is not null)
            {
                return pausedCandidate;
            }

            // Fallback: GetCurrentSession ([6])
            var getCurrentFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(manager, 6);
            if (getCurrentFn(manager, out pBestSession) == 0 && pBestSession != IntPtr.Zero)
            {
                return ReadSession(pBestSession, includeMediaTitle: false) ?? MediaTransportSnapshot.Empty;
            }

            return MediaTransportSnapshot.Empty;
        }
        finally
        {
            ReleaseCom(ref pBestSession);
            ReleaseCom(ref pSessions);
        }
    }

    private static MediaTransportSnapshot? ReadSession(IntPtr session, bool includeMediaTitle)
    {
        IntPtr pPlaybackInfo = IntPtr.Zero;
        IntPtr pPlaybackTypeRef = IntPtr.Zero;
        IntPtr pTimeline = IntPtr.Zero;
        IntPtr pMediaAsync = IntPtr.Zero;
        IntPtr pMediaProps = IntPtr.Zero;
        IntPtr pMediaTypeRef = IntPtr.Zero;
        try
        {
            // GetPlaybackInfo ([9])
            var getPlaybackInfoFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(session, 9);
            if (getPlaybackInfoFn(session, out pPlaybackInfo) != 0 || pPlaybackInfo == IntPtr.Zero)
            {
                return null;
            }

            // get_PlaybackStatus ([7])
            var getStatusFn = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtableSlot(pPlaybackInfo, 7);
            if (getStatusFn(pPlaybackInfo, out var rawStatus) != 0)
            {
                return null;
            }

            var status = Enum.IsDefined(typeof(MediaTransportPlaybackStatus), rawStatus)
                ? (MediaTransportPlaybackStatus)rawStatus
                : MediaTransportPlaybackStatus.Closed;

            // get_PlaybackType ([8]) -> Nullable<MediaPlaybackType> (IReference<MediaPlaybackType>)
            var mediaType = MediaTransportType.Unknown;
            var getTypeRefFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(pPlaybackInfo, 8);
            if (getTypeRefFn(pPlaybackInfo, out pPlaybackTypeRef) == 0 && pPlaybackTypeRef != IntPtr.Zero)
            {
                var getValueFn = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtableSlot(pPlaybackTypeRef, 6);
                if (getValueFn(pPlaybackTypeRef, out var rawType) == 0
                    && Enum.IsDefined(typeof(MediaTransportType), rawType))
                {
                    mediaType = (MediaTransportType)rawType;
                }
            }

            // get_SourceAppUserModelId ([6])
            string? sourceAppId = null;
            var getAppIdFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(session, 6);
            if (getAppIdFn(session, out var hAppId) == 0)
            {
                sourceAppId = ReadAndDeleteHString(hAppId);
            }

            // GetTimelineProperties ([8])
            TimeSpan? totalDuration = null;
            TimeSpan? position = null;
            DateTimeOffset? lastUpdatedUtc = null;
            var getTimelineFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(session, 8);
            if (getTimelineFn(session, out pTimeline) == 0 && pTimeline != IntPtr.Zero)
            {
                var getStartFn = (delegate* unmanaged[Stdcall]<IntPtr, out long, int>)GetVtableSlot(pTimeline, 6);
                var getEndFn = (delegate* unmanaged[Stdcall]<IntPtr, out long, int>)GetVtableSlot(pTimeline, 7);
                var getPosFn = (delegate* unmanaged[Stdcall]<IntPtr, out long, int>)GetVtableSlot(pTimeline, 10);
                var getLastUpdFn = (delegate* unmanaged[Stdcall]<IntPtr, out long, int>)GetVtableSlot(pTimeline, 11);

                if (getStartFn(pTimeline, out var startTicks) == 0
                    && getEndFn(pTimeline, out var endTicks) == 0
                    && getPosFn(pTimeline, out var posTicks) == 0
                    && getLastUpdFn(pTimeline, out var updatedFileTime) == 0
                    && endTicks > startTicks
                    && updatedFileTime > 0)
                {
                    totalDuration = TimeSpan.FromTicks(endTicks - startTicks);
                    position = TimeSpan.FromTicks(Math.Max(0L, posTicks - startTicks));
                    try
                    {
                        lastUpdatedUtc = DateTimeOffset.FromFileTime(updatedFileTime).ToUniversalTime();
                    }
                    catch
                    {
                        lastUpdatedUtc = null;
                    }
                }
            }

            string? title = null;
            if (includeMediaTitle && status == MediaTransportPlaybackStatus.Playing)
            {
                // TryGetMediaPropertiesAsync ([7])
                var tryMediaFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(session, 7);
                if (tryMediaFn(session, out pMediaAsync) == 0
                    && pMediaAsync != IntPtr.Zero
                    && WaitAsyncOperation(pMediaAsync, out pMediaProps)
                    && pMediaProps != IntPtr.Zero)
                {
                    var getTitleFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(pMediaProps, 6);
                    if (getTitleFn(pMediaProps, out var hTitle) == 0)
                    {
                        title = ReadAndDeleteHString(hTitle);
                    }

                    if (mediaType == MediaTransportType.Unknown)
                    {
                        var getMediaTypeRefFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(pMediaProps, 14);
                        if (getMediaTypeRefFn(pMediaProps, out pMediaTypeRef) == 0 && pMediaTypeRef != IntPtr.Zero)
                        {
                            var getValueFn = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtableSlot(pMediaTypeRef, 6);
                            if (getValueFn(pMediaTypeRef, out var rawType) == 0
                                && Enum.IsDefined(typeof(MediaTransportType), rawType))
                            {
                                mediaType = (MediaTransportType)rawType;
                            }
                        }
                    }
                }
            }

            return new MediaTransportSnapshot(
                HasSession: status != MediaTransportPlaybackStatus.Closed,
                PlaybackStatus: status,
                MediaType: mediaType,
                SourceAppId: sourceAppId,
                Title: title,
                TotalDuration: totalDuration,
                Position: position,
                TimelineLastUpdatedUtc: lastUpdatedUtc);
        }
        finally
        {
            ReleaseCom(ref pMediaTypeRef);
            ReleaseCom(ref pMediaProps);
            ReleaseCom(ref pMediaAsync);
            ReleaseCom(ref pTimeline);
            ReleaseCom(ref pPlaybackTypeRef);
            ReleaseCom(ref pPlaybackInfo);
        }
    }

    private static bool WaitAsyncOperation(IntPtr asyncOp, out IntPtr result)
    {
        result = IntPtr.Zero;
        IntPtr pAsyncInfo = IntPtr.Zero;
        try
        {
            var iidAsync = IidAsyncInfo;
            if (Marshal.QueryInterface(asyncOp, in iidAsync, out pAsyncInfo) != 0 || pAsyncInfo == IntPtr.Zero)
            {
                return false;
            }

            var getStatusFn = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtableSlot(pAsyncInfo, 7);
            var deadline = Environment.TickCount64 + MaxAsyncWaitMs;
            while (true)
            {
                if (getStatusFn(pAsyncInfo, out var status) != 0)
                {
                    return false;
                }
                if (status == AsyncStatusCompleted)
                {
                    var getResultsFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(asyncOp, 8);
                    return getResultsFn(asyncOp, out result) == 0 && result != IntPtr.Zero;
                }
                if (status != AsyncStatusStarted || Environment.TickCount64 >= deadline)
                {
                    return false;
                }
                Thread.Sleep(2);
            }
        }
        finally
        {
            if (pAsyncInfo != IntPtr.Zero)
            {
                var closeFn = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtableSlot(pAsyncInfo, 10);
                try { _ = closeFn(pAsyncInfo); } catch { }
                ReleaseCom(ref pAsyncInfo);
            }
        }
    }

    private static IntPtr GetVtableSlot(IntPtr comPtr, int slotIndex)
    {
        var vtable = *(IntPtr**)comPtr;
        return vtable[slotIndex];
    }

    private static string? ReadAndDeleteHString(IntPtr hstring)
    {
        if (hstring == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            var buf = WindowsGetStringRawBuffer(hstring, out var len);
            if (buf == IntPtr.Zero || len == 0)
            {
                return null;
            }
            var text = Marshal.PtrToStringUni(buf, (int)len);
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        finally
        {
            _ = WindowsDeleteString(hstring);
        }
    }

    private static void ReleaseCom(ref IntPtr ptr)
    {
        var p = Interlocked.Exchange(ref ptr, IntPtr.Zero);
        if (p != IntPtr.Zero)
        {
            Marshal.Release(p);
        }
    }

    private static void EnsureWinRtInitialized()
    {
        if (_winRtInitialized)
        {
            return;
        }

        // RO_INIT_MULTITHREADED = 1; S_OK, S_FALSE, or RPC_E_CHANGED_MODE mean this thread already has an apartment.
        var hr = RoInitialize(1);
        if (hr is S_OK or S_FALSE or RpcEChangedMode)
        {
            _winRtInitialized = true;
        }
    }

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll")]
    private static extern int RoInitialize(int initType);

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, in Guid iid, out IntPtr factory);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll")]
    private static extern int WindowsCreateString(IntPtr sourceString, int length, out IntPtr hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll")]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
}
