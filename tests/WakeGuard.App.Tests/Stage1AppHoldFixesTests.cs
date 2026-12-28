using WakeGuard.App.Services;

namespace WakeGuard.App.Tests;

public sealed class Stage1AppHoldFixesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void HasActiveExplorerCopyFromSignals_IgnoresHiddenDialog_HoldsActiveCopy_AndDecaysPausedPrompt()
    {
        var lastIo = DateTimeOffset.MinValue;

        // Hidden/cloaked cached OperationStatusWindow must return false even with high I/O
        Assert.False(WindowsSystemHoldProvider.HasActiveExplorerCopyFromSignals(
            hasVisibleUncloakedDialog: false,
            explorerIoKBps: 5000.0,
            T0,
            ref lastIo));
        Assert.Equal(DateTimeOffset.MinValue, lastIo);

        // Visible uncloaked dialog with zero I/O and no prior active transfer returns false
        Assert.False(WindowsSystemHoldProvider.HasActiveExplorerCopyFromSignals(
            hasVisibleUncloakedDialog: true,
            explorerIoKBps: 0.0,
            T0,
            ref lastIo));

        // Visible uncloaked dialog corroborated by real Explorer ReadWrite throughput returns true
        Assert.True(WindowsSystemHoldProvider.HasActiveExplorerCopyFromSignals(
            hasVisibleUncloakedDialog: true,
            explorerIoKBps: 512.0,
            T0.AddSeconds(10),
            ref lastIo));
        Assert.Equal(T0.AddSeconds(10), lastIo);

        // Brief 30s pause at 0 KB/s stays bridged inside 45s grace
        Assert.True(WindowsSystemHoldProvider.HasActiveExplorerCopyFromSignals(
            hasVisibleUncloakedDialog: true,
            explorerIoKBps: 0.0,
            T0.AddSeconds(40),
            ref lastIo));

        // Paused overwrite/error prompt past 45s grace decays to false
        Assert.False(WindowsSystemHoldProvider.HasActiveExplorerCopyFromSignals(
            hasVisibleUncloakedDialog: true,
            explorerIoKBps: 0.0,
            T0.AddSeconds(60),
            ref lastIo));
    }
}
