using WakeGuard.Core.Services;

namespace WakeGuard.Tests;

public sealed class IoAttributionTests
{
    // Real case: playing World of Warcraft. NVDisplay.Container writes ~2.4 MB/s to its driver with no network
    // connection, while the disk does 0.4 MB/s and WoW streams game traffic over its connection.
    private static readonly ProcessIoSample NvidiaHelper = new(3496, "NVDisplay.Container", ReadWriteKBps: 2450, OtherKBps: 10, HasNetworkConnection: false);
    private static readonly ProcessIoSample Wow = new(9100, "Wow", ReadWriteKBps: 30, OtherKBps: 110, HasNetworkConnection: true);
    private static readonly ProcessIoSample Defender = new(2200, "MsMpEng", ReadWriteKBps: 300, OtherKBps: 0, HasNetworkConnection: false);

    [Fact]
    public void Network_GoesToTheAppWithAConnection_NotTheBusiestCounters()
    {
        var io = new IoAttribution();

        var r = io.Attribute([NvidiaHelper, Wow, Defender], diskKBps: 400);

        Assert.Equal("Wow", r.TopNetworkName);
        Assert.Equal(140, r.TopNetworkKBps);
    }

    [Fact]
    public void AnAppMovingMoreThanTheWholeDisk_StopsCountingAsDisk_AfterTwoSamplesInARow()
    {
        var io = new IoAttribution();

        // First impossible sample could be a write-cache burst: still counted
        var first = io.Attribute([NvidiaHelper, Defender], diskKBps: 400);
        Assert.Equal("NVDisplay.Container", first.TopDiskName);
        Assert.False(io.IsNotDisk("NVDisplay.Container"));

        // Second in a row: it can't be disk I/O, so the real disk user shows
        var second = io.Attribute([NvidiaHelper, Defender], diskKBps: 400);
        Assert.Equal("MsMpEng", second.TopDiskName);
        Assert.True(io.IsNotDisk("NVDisplay.Container"));

        // And it stays excluded even when the disk happens to be busy enough to explain it
        var third = io.Attribute([NvidiaHelper, Defender], diskKBps: 20_000);
        Assert.Equal("MsMpEng", third.TopDiskName);
        Assert.Contains("NVDisplay.Container", io.NotDiskApps);
    }

    [Fact]
    public void ABurstFollowedByAPlausibleSample_IsForgiven()
    {
        var io = new IoAttribution();
        var copy = new ProcessIoSample(500, "robocopy", ReadWriteKBps: 80_000, OtherKBps: 0, HasNetworkConnection: false);

        io.Attribute([copy], diskKBps: 10_000);   // cache absorbed a burst: one strike
        io.Attribute([copy], diskKBps: 90_000);   // the disk caught up: strike cleared
        io.Attribute([copy], diskKBps: 10_000);   // one strike again, not two in a row

        Assert.False(io.IsNotDisk("robocopy"));
        Assert.Equal("robocopy", io.Attribute([copy], diskKBps: 90_000).TopDiskName);
    }

    [Fact]
    public void SmallRates_AreNeverJudged_AndNothingIsAttributedBelowTheFloor()
    {
        var io = new IoAttribution();
        var trickle = new ProcessIoSample(77, "Agent", ReadWriteKBps: 60, OtherKBps: 30, HasNetworkConnection: true);

        for (var i = 0; i < 5; i++)
        {
            var r = io.Attribute([trickle], diskKBps: 0);
            Assert.Null(r.TopNetworkName);
            Assert.Null(r.TopDiskName);
        }
        Assert.False(io.IsNotDisk("Agent"));
    }

    [Fact]
    public void YouTubeInTheBrowser_IsTheNetworkApp_WhileTheDriverHelperIsExcludedFromDisk()
    {
        // Real case: watching YouTube in Vivaldi; the driver helper is busy with the GPU decoding video
        var io = new IoAttribution();
        var vivaldi = new ProcessIoSample(8800, "vivaldi", ReadWriteKBps: 900, OtherKBps: 3900, HasNetworkConnection: true);

        io.Attribute([NvidiaHelper, vivaldi], diskKBps: 1000);
        var r = io.Attribute([NvidiaHelper, vivaldi], diskKBps: 1000);

        Assert.Equal("vivaldi", r.TopNetworkName);
        Assert.Equal("vivaldi", r.TopDiskName); // its cache writes are the real disk traffic now
    }

    [Fact]
    public void WakelockOwners_CountOnlyIoThatCanBeDiskOrNetwork()
    {
        var io = new IoAttribution();

        // Connected: socket traffic lands in "other", so everything counts
        Assert.Equal(140, io.OwnerIoKBps(Wow));
        // Not connected: "other" is driver calls, only reads and writes count
        Assert.Equal(300, io.OwnerIoKBps(Defender with { OtherKBps = 5000 }));
        // Shown not to be disk: its reads and writes don't count either
        io.Attribute([NvidiaHelper], diskKBps: 100);
        io.Attribute([NvidiaHelper], diskKBps: 100);
        Assert.Equal(0, io.OwnerIoKBps(NvidiaHelper));
    }
}
