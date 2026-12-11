using WakeGuard.Core.Commands;

namespace WakeGuard.Tests;

public sealed class ProcessRunnerTimeoutTests
{
    [Fact]
    public async Task RunAsync_HungCommand_IsKilledAndThrowsTimeout()
    {
        // ping -n 30 takes ~29s; the runner must give up after its timeout instead of waiting.
        var runner = new ProcessRunner(TimeSpan.FromSeconds(1));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutException>(() =>
            runner.RunAsync(new ProcessCommand("ping", ["-n", "30", "127.0.0.1"])));

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task RunAsync_CallerCancellation_StillSurfacesAsCancellation()
    {
        var runner = new ProcessRunner(TimeSpan.FromSeconds(60));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync(new ProcessCommand("ping", ["-n", "30", "127.0.0.1"]), cts.Token));
    }
}
