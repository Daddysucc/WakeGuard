using WakeGuard.Core.Interop;
using WakeGuard.Core.Models;
using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class AudioAttributionTests : IDisposable
{
    private readonly TempDatabaseFixture _db = new();
    private readonly CallerNormalizer _normalizer = new(new FakeDosDevicePathResolver());

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Never_Invokes_AudioSessionProvider_When_No_Audio_Driver_Request_Is_Active()
    {
        var audioFake = new FakeAudioSessionProvider();
        var svc = new AudioAttributionService(audioFake);
        var crossRef = new RequestCrossReferencer(_normalizer);

        var evaluated = crossRef.Evaluate(
            [
                new ParsedPowerRequest(PowerRequestCategory.Display, CallerType.Process, @"\Device\HarddiskVolume3\Apps\Antigravity.exe", "Electron"),
                new ParsedPowerRequest(PowerRequestCategory.System, CallerType.Driver, @"USB Root Hub (USB\ROOT_HUB30\4&1234)", "USB device active")
            ],
            []);

        var result = svc.AttributeAudioDrivers(evaluated);
        Assert.Empty(result);
        Assert.Equal(0, audioFake.CallCount);
    }

    [Fact]
    public void Matches_Direct_Endpoint_By_InstanceId_Or_FriendlyName_And_Distinguishes_Playing_Vs_Silent()
    {
        var audioFake = new FakeAudioSessionProvider();
        audioFake.Sessions.AddRange([
            new AudioSessionInfo(
                1234,
                "chrome.exe",
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                "ep-hdmi",
                "NVIDIA High Definition Audio (HDMI)",
                @"HDAUDIO\FUNC_01&VEN_10DE&DEV_0001&SUBSYS_00000000&REV_1000\0&0000000&0&0001",
                PeakLevel: 0.00005f), // <= 0.0001f -> Silent
            new AudioSessionInfo(
                0,
                "System Sounds",
                null,
                "ep-hdmi",
                "NVIDIA High Definition Audio (HDMI)",
                @"HDAUDIO\FUNC_01&VEN_10DE&DEV_0001&SUBSYS_00000000&REV_1000\0&0000000&0&0001",
                PeakLevel: 0.25f), // > 0.0001f -> Playing
            new AudioSessionInfo(
                5678,
                "Spotify.exe",
                null,
                "ep-other",
                "Realtek USB Audio",
                @"USB\VID_0BDA",
                PeakLevel: 0.5f)
        ]);

        var svc = new AudioAttributionService(audioFake);
        var crossRef = new RequestCrossReferencer(_normalizer);

        const string nvidiaRaw = @"NVIDIA High Definition Audio (HDAUDIO\FUNC_01&VEN_10DE&DEV_0001&SUBSYS_00000000&REV_1000\0&0000000&0&0001)";
        var evaluated = crossRef.Evaluate(
            [new ParsedPowerRequest(PowerRequestCategory.System, CallerType.Driver, nvidiaRaw, "An audio stream is currently in use.")],
            []);

        var map = svc.AttributeAudioDrivers(evaluated);
        Assert.Equal(1, audioFake.CallCount);
        Assert.True(map.TryGetValue(nvidiaRaw, out var attribution));
        Assert.Equal(2, attribution!.Sessions.Count);
        Assert.All(attribution.Sessions, s => Assert.True(s.IsDirectEndpointMatch));
        Assert.Equal("Active audio apps: chrome.exe (silent), System Sounds (playing)", attribution.Summary);
    }

    [Fact]
    public void Falls_Back_To_Routed_Other_Endpoint_For_Virtual_Audio_And_Persists_On_Violation()
    {
        var audioFake = new FakeAudioSessionProvider();
        audioFake.Sessions.Add(new AudioSessionInfo(
            4242,
            "SteelSeriesSonar.exe",
            @"C:\Program Files\SteelSeries\GG\apps\sonar\SteelSeriesSonar.exe",
            "ep-sonar",
            "SteelSeries Sonar - Gaming",
            @"ROOT\MEDIA\0001",
            PeakLevel: 0f));

        var audioSvc = new AudioAttributionService(audioFake);
        var evaluator = new PollEvaluator(
            _db.Store,
            new RequestCrossReferencer(_normalizer),
            _normalizer,
            new PollEvaluatorOptions { GraceBufferSeconds = 60 },
            audioSvc);

        const string nvidiaRaw = @"NVIDIA High Definition Audio (HDAUDIO\FUNC_01&VEN_10DE&DEV_0001&SUBSYS_00000000&REV_1000\0&0000000&0&0001)";
        var plan = new ActivePowerPlanInfo(PowerBroadcastConstants.SchemeBalanced, "Balanced", 600, 1800);
        var now = new DateTimeOffset(2026, 12, 7, 19, 0, 0, TimeSpan.Zero);
        var idle = new IdleSnapshot(TimeSpan.FromSeconds(1900), TimeSpan.FromSeconds(1900), false, now, null);

        var res = evaluator.EvaluateTick(
            plan,
            idle,
            DisplayState.Off,
            [new ParsedPowerRequest(PowerRequestCategory.System, CallerType.Driver, nvidiaRaw, "An audio stream is currently in use.")],
            [],
            now);

        Assert.True(res.IsSleepViolating);
        Assert.True(res.AudioAttributions.TryGetValue(nvidiaRaw, out var attr));
        Assert.Contains("routed/other endpoint", attr!.Summary);
        Assert.Contains("SteelSeriesSonar.exe (silent", attr.Summary);

        var entity = _db.Store.GetEntityByCanonicalKey("DRIVER:nvidia high definition audio")!;
        var violations = _db.Store.GetViolationsForEntity(entity.Id);
        var v = Assert.Single(violations);
        var culprit = Assert.Single(v.Culprits);
        Assert.Equal(attr.Summary, culprit.AudioSessionsSummary);
    }
}
