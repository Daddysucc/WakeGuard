namespace WakeGuard.Core.Models;

public enum AudioSessionActivity
{
    Silent = 0,
    Playing = 1
}

public sealed record AudioSessionInfo(
    uint ProcessId,
    string ProcessName,
    string? ExecutablePath,
    string EndpointId,
    string EndpointFriendlyName,
    string? EndpointDeviceInstanceId,
    float PeakLevel,
    bool IsMuted = false,
    float SessionVolume = 1.0f,
    bool IsSystemSounds = false,
    bool IsBluetoothDevice = false)
{
    public const float PlayingPeakThreshold = 0.002f;

    public AudioSessionActivity Activity =>
        !IsMuted && SessionVolume > 0.001f && PeakLevel > PlayingPeakThreshold
            ? AudioSessionActivity.Playing
            : AudioSessionActivity.Silent;
}

public sealed record AttributedAudioSession(
    AudioSessionInfo Session,
    bool IsDirectEndpointMatch);

public sealed record AudioDriverAttribution(
    string DriverRawCallerName,
    IReadOnlyList<AttributedAudioSession> Sessions,
    string Summary);
