using System.Collections.Concurrent;
using WakeGuard.App.Services;
using WakeGuard.Core.Commands;

namespace WakeGuard.App.Tests;

public sealed class PreReleaseAuditAppCommit2Tests
{
    private sealed class NoopRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    [Fact]
    public async Task ExecutionStateWorker_RunsOnSingleNonUiThread_CoalescesAndClearsOnDisposeWithoutDeadlock()
    {
        var workerThreadIds = new ConcurrentBag<int>();
        var workerThreadNames = new ConcurrentBag<string?>();
        var calls = new ConcurrentQueue<uint>();
        var callerThreadIds = new ConcurrentDictionary<int, byte>();

        var controller = new WindowsSystemPowerController(
            new NoopRunner(),
            hibernateProbe: null,
            setExecutionState: flags =>
            {
                workerThreadIds.Add(Environment.CurrentManagedThreadId);
                workerThreadNames.Add(Thread.CurrentThread.Name);
                calls.Enqueue(flags);
                return (1u, 0);
            },
            isUiThread: () => false,
            postToUiThread: _ => { });

        // Rapid concurrent calls from multiple ThreadPool threads while "UI thread" is never pumped
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            callerThreadIds[Environment.CurrentManagedThreadId] = 0;
            for (var j = 0; j < 20; j++)
            {
                if ((i + j) % 2 == 0)
                {
                    controller.ApplyKeepAwakeHold(blockSleep: true, blockDisplay: false, blockInteractiveShutdown: false, "stress");
                }
                else
                {
                    controller.ClearKeepAwakeHold();
                }
            }
        })).ToArray();

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        controller.Dispose();

        // Post-dispose ApplyKeepAwakeHold must be rejected without invoking worker again
        var countAfterDispose = calls.Count;
        var postRes = controller.ApplyKeepAwakeHold(true, false, false, "late");
        Assert.False(postRes.Succeeded);
        Assert.Equal(countAfterDispose, calls.Count);

        // Every SetThreadExecutionState call ran on the exact same dedicated worker thread (never a caller thread)
        var uniqueThreads = workerThreadIds.Distinct().ToList();
        Assert.Single(uniqueThreads);
        Assert.Equal("WakeGuard.PowerHold", Assert.Single(workerThreadNames.Distinct()));
        Assert.DoesNotContain(uniqueThreads[0], callerThreadIds.Keys);
        // Last call on dispose must be ES_CONTINUOUS (0x80000000)
        Assert.Equal(0x80000000u, calls.Last());
    }

    [Fact]
    public void ShutdownBlock_OffUiThread_NeverRunsOnCaller_AndDropsSupersededAndPostDisposeCreates()
    {
        var callerThread = Environment.CurrentManagedThreadId;
        var postedActions = new Queue<Action>();
        var createCalls = new List<(int ThreadId, string Reason)>();
        var destroyCalls = new List<int>();

        var controller = new WindowsSystemPowerController(
            new NoopRunner(),
            hibernateProbe: null,
            setExecutionState: _ => (1u, 0),
            isUiThread: () => false,
            postToUiThread: a => postedActions.Enqueue(a),
            createShutdownBlock: (_, reason) =>
            {
                createCalls.Add((Environment.CurrentManagedThreadId, reason));
                return true;
            },
            destroyShutdownBlock: _ =>
            {
                destroyCalls.Add(Environment.CurrentManagedThreadId);
                return true;
            });

        // 1. Enable then immediately clear from background thread BEFORE UI pumps
        controller.ApplyKeepAwakeHold(true, false, blockInteractiveShutdown: true, "First hold");
        Assert.Empty(createCalls); // never called on caller thread
        Assert.False(controller.IsShutdownBlockActive); // not yet executed on UI thread

        controller.ClearKeepAwakeHold();
        Assert.Empty(destroyCalls);

        // Pump UI queue: superseded create MUST be dropped; destroy runs cleanly
        while (postedActions.Count > 0)
        {
            postedActions.Dequeue().Invoke();
        }
        Assert.Empty(createCalls);
        Assert.Single(destroyCalls);
        Assert.False(controller.IsShutdownBlockActive);

        // 2. Enable then Dispose before UI pumps: post-dispose create MUST be dropped
        controller.ApplyKeepAwakeHold(true, false, blockInteractiveShutdown: true, "Before dispose");
        controller.Dispose();
        while (postedActions.Count > 0)
        {
            postedActions.Dequeue().Invoke();
        }
        Assert.Empty(createCalls);
        Assert.False(controller.IsShutdownBlockActive);
        _ = callerThread;
    }
}
