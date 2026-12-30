using System.Runtime.CompilerServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
[DoNotParallelize]
public class WatchFailureObservationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task BrokerFailure_DoesNotLeaveUnobservedInternalTasks(
        bool caughtUpFirst, bool requestLateWaits)
    {
        var marker = $"watch-failure-{Guid.NewGuid():N}";
        var count = await CountUnobservedAsync(marker,
            () => RunIndexScenario(marker, caughtUpFirst, requestLateWaits, TestContext.CancellationToken));
        Assert.AreEqual(0, count, "A library-owned watch notification task was unobserved.");
    }

    [TestMethod]
    public async Task BrokerReader_ReportsFailureWithoutAnUnobservedTask()
    {
        var marker = $"broker-only-{Guid.NewGuid():N}";
        Assert.AreEqual(0, await CountUnobservedAsync(marker,
            () => RunBrokerScenario(marker, TestContext.CancellationToken)));
    }

    [TestMethod]
    public async Task CollectionProbe_DetectsAnAbandonedFaultedTask()
    {
        var marker = $"collection-control-{Guid.NewGuid():N}";
        Assert.AreEqual(1, await CountUnobservedAsync(marker,
            () => CreateAbandonedTask(marker)));
    }

    // No completed async test-helper task may keep the source or index rooted in this frame.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference[] RunIndexScenario(string marker, bool caughtUpFirst, bool requestLateWaits,
        CancellationToken token)
    {
        return Task.Run(() => RunIndexScenarioAsync(marker, caughtUpFirst, requestLateWaits, token))
            .GetAwaiter().GetResult();
    }

    // The failure is a Stalled frame, the one channel-loss frame that carries its own text, so the
    // marker reaches the fault the index announces.
    static async Task<WeakReference[]> RunIndexScenarioAsync(
        string marker, bool caughtUpFirst, bool requestLateWaits, CancellationToken token)
    {
        await using var broker = new ScriptedBroker(cancellationToken: token);
        var process = broker.Process;
        var source = new BrokerIndexWatchSource(_ => Task.FromResult(process));
        using var harness = new WatchHarness(source, 'T');
        var index = harness.Index;
        var announced = new TaskCompletionSource<WatchFault>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFault(WatchChange change)
        {
            if (change.Fault is { } announcedFault)
            {
                announced.TrySetResult(announcedFault);
            }
        }

        index.WatchChanged += OnFault;
        try
        {
            // The scripted host answers the channel open and reads StartWatch before the start can return.
            var starting = index.StartWatchingAsync(token);
            await using var host = await broker.AcceptChannelAsync();
            Assert.AreEqual(BrokerFrameKind.StartWatch, (await HostChannelHarness.ReadFrameAsync(cancellationToken: token, stream: host))?.Kind);
            await starting;
            if (caughtUpFirst)
            {
                await HostChannelHarness.WriteFrameAsync(cancellationToken: token, stream: host, frame: new CaughtUpFrame());
                await index.WaitForCatchUpAsync(token);
                Assert.AreEqual(WatchState.CaughtUp, index.Status.Watch.State);
            }

            await HostChannelHarness.WriteFrameAsync(cancellationToken: token, stream: host, frame: new StalledFrame(marker));
            var fault = await announced.Task.WaitAsync(token);
            Assert.AreEqual(WatchFaultKind.Channel, fault.Kind);
            Assert.AreEqual(new VolumeKey('T'), fault.Root);
            Assert.AreEqual(marker, fault.Exception.Message);
            var status = index.Status;
            Assert.AreEqual(WatchState.Faulted, status.Watch.State);
            Assert.AreEqual(marker, status.Watch.FailureMessage);

            if (requestLateWaits)
            {
                var late = await RootResultAssertions.FailureAsync<BrokerChannelLostException>(
                    () => index.WaitForCatchUpAsync(token));
                Assert.AreSame(fault.Exception, late);
                var lateSingle = await index.WaitForCatchUpAsync(token);
                Assert.AreEqual(RootOperationOutcome.Failed, lateSingle.Outcome);
                Assert.AreSame(fault.Exception, lateSingle.Exception);
            }

            var stopped = await RootResultAssertions.FailureAsync<BrokerChannelLostException>(
                () => index.StopWatchingAsync(token));
            Assert.AreSame(fault.Exception, stopped);
            return [new WeakReference(index), new WeakReference(source)];
        }
        finally
        {
            index.WatchChanged -= OnFault;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference[] RunBrokerScenario(string marker, CancellationToken token)
    {
        return Task.Run(() => RunBrokerScenarioAsync(marker, token)).GetAwaiter().GetResult();
    }

    static async Task<WeakReference[]> RunBrokerScenarioAsync(string marker, CancellationToken token)
    {
        await using var broker = new ScriptedBroker(cancellationToken: token);
        var process = broker.Process;
        var source = new BrokerIndexWatchSource(_ => Task.FromResult(process));
        var starting = source.StartAsync(new IndexWatchTarget('T', new UsnJournalCursor(7, 100)), CancellationToken.None);
        await using var host = await broker.AcceptChannelAsync();
        Assert.AreEqual(BrokerFrameKind.StartWatch, (await HostChannelHarness.ReadFrameAsync(cancellationToken: token, stream: host))?.Kind);
        await using var handle = await starting;
        var reader = handle.ReadAsync(CancellationToken.None).GetAsyncEnumerator(CancellationToken.None);
        await using var _ = reader.ConfigureAwait(false);
        var first = reader.MoveNextAsync().AsTask();
        await HostChannelHarness.WriteFrameAsync(cancellationToken: token, stream: host, frame: new ErrorFrame(0, marker));

        var failure = await Assert.ThrowsAsync<VolumeWatchFaultException>(
            () => first);
        Assert.IsNull(failure.InnerException);
        Assert.AreEqual(marker, failure.Message);
        return [new WeakReference(source)];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference[] CreateAbandonedTask(string marker)
    {
        var task = Task.FromException(new InvalidOperationException(marker));
        return [new WeakReference(task)];
    }

    static async Task<int> CountUnobservedAsync(string marker, Func<WeakReference[]> runScenario)
    {
        var counter = new UnobservedCounter();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs arguments)
        {
            if (arguments.Exception.Flatten().InnerExceptions.Any(exception => exception.Message == marker))
            {
                counter.Increment();
                arguments.SetObserved();
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var references = runScenario();
            var collectedPasses = 0;
            for (var attempt = 0; attempt < 400; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                collectedPasses = references.Any(reference => reference.IsAlive) ? 0 : collectedPasses + 1;
                if (collectedPasses == 3)
                {
                    return counter.Value;
                }

                await Task.Yield();
            }

            Assert.Fail("Scenario objects remained rooted; the collection assertion would be inconclusive.");
            return counter.Value;
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    sealed class UnobservedCounter
    {
        int _count;

        public void Increment() => Interlocked.Increment(ref _count);

        public int Value => Volatile.Read(ref _count);
    }
}
