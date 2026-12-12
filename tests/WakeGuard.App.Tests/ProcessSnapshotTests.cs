using WakeGuard.App.Services;
using Xunit;

namespace WakeGuard.App.Tests;

public sealed class ProcessSnapshotTests
{
    /// <summary>
    /// The snapshot's layout isn't documented: this catches a Windows version that changes it (WakeGuard itself would
    /// notice and fall back to asking each process, but slower).
    /// </summary>
    [Fact]
    public void Snapshot_AgreesWithWindowsPerProcessCounters()
    {
        var snapshot = new Dictionary<int, ProcessCounters>();
        Assert.True(ProcessSnapshot.TryReadChecked(snapshot));

        var mine = snapshot[Environment.ProcessId];
        Assert.Equal(System.Diagnostics.Process.GetCurrentProcess().ProcessName, mine.Name, ignoreCase: true);
        Assert.True(mine.CpuMs > 0);
        Assert.True(snapshot.Count > 10);
        Assert.DoesNotContain(snapshot.Values, p => p.Name is "System" or "Registry" or "Memory Compression");
    }
}
