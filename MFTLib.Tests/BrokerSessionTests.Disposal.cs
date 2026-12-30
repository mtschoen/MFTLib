using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// DisposeAsync: before first use, after a launch, while a launch is in flight and from a user-interface context.
public partial class BrokerSessionTests
{
    [TestMethod]
    public async Task DisposeAsync_DisposesTheProcessEndsTheSessionAndIsIdempotent()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var session = CreateSession(_ => Task.FromResult(brokerProcess));
        var process = await session.ConnectAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        Assert.IsFalse(session.Ended.IsCompleted);

        await session.DisposeAsync();
        await session.DisposeAsync();

        Assert.IsTrue(process.Ended.IsCompleted);
        Assert.IsFalse(session.Ended.IsCompleted, "disposing a live process is not a broker end");
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            session.ConnectAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task DisposeAsync_BeforeFirstUseNeverLaunches()
    {
        var launches = 0;
        var session = CreateSession(_ =>
        {
            Interlocked.Increment(ref launches);
            return new TaskCompletionSource<BrokerProcess>().Task;
        });

        await session.DisposeAsync();
        await session.DisposeAsync();

        Assert.AreEqual(0, launches);
        Assert.IsFalse(session.Ended.IsCompleted, "disposal is not a broker end");
        Assert.IsFalse(session.Ended.IsCompleted);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            session.ConnectAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task CreateIndexSource_AfterDisposalThrowsWithoutLaunching_Issue1779()
    {
        var launches = 0;
        var session = CreateSession(_ =>
        {
            Interlocked.Increment(ref launches);
            return new TaskCompletionSource<BrokerProcess>().Task;
        });
        Assert.IsNotNull(session.CreateIndexSource());

        await session.DisposeAsync();

        var refusal = Assert.ThrowsExactly<ObjectDisposedException>(() => session.CreateIndexSource());
        Assert.AreEqual(typeof(BrokerSession).FullName, refusal.ObjectName);
        Assert.AreEqual(0, launches);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisposeAsync_ReclaimsAProcessThatArrivesAfterDisposalBegan(bool callerCancelled)
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var launch = new LaunchGate();
        var session = CreateSession(launch.LaunchAsync);
        using var cancellation = new CancellationTokenSource();
        var connecting = session.ConnectAsync(cancellation.Token);
        await launch.Entered.WaitAsync(TestContext.CancellationToken);
        if (callerCancelled)
        {
            await cancellation.CancelAsync();
        }

        var first = session.DisposeAsync().AsTask();
        var second = session.DisposeAsync().AsTask();
        await launch.StopRequested.WaitAsync(TestContext.CancellationToken);
        Assert.IsFalse(first.IsCompleted, "disposal waits for the in-flight launch so no process leaks");

        // The launcher returns despite cancellation, as one that already started a process does.
        launch.Complete(brokerProcess);

        await Assert.ThrowsAsync<OperationCanceledException>(() => connecting);
        await Task.WhenAll(first, second).WaitAsync(TestContext.CancellationToken);
        Assert.IsTrue(brokerProcess.Ended.IsCompleted);
        Assert.IsFalse(session.Ended.IsCompleted, "reclaiming a late process is not a broker end");
        Assert.AreEqual(1, launch.Count);
    }

    [TestMethod]
    public async Task DisposeAsync_WithAFailingInFlightLaunchCompletesWithoutThrowing()
    {
        var launch = new LaunchGate();
        var session = CreateSession(launch.LaunchAsync);
        var connecting = session.ConnectAsync(CancellationToken.None);
        await launch.Entered.WaitAsync(TestContext.CancellationToken);

        var disposal = session.DisposeAsync().AsTask();
        await launch.StopRequested.WaitAsync(TestContext.CancellationToken);
        launch.Fail(new IOException("launch failed"));

        await disposal.WaitAsync(TestContext.CancellationToken);
        await Assert.ThrowsAsync<IOException>(() => connecting);
    }

    [TestMethod]
    public async Task DisposeAsync_RightAfterAUseOnAUserInterfaceContextNeverRunsTheLauncher()
    {
        using var userInterface = new SingleThreadSynchronizationContext();
        var launchScheduler = new QueuedTaskScheduler();
        var launches = 0;
        var connectingRaised = 0;
        var session = new BrokerSession(_ =>
        {
            Interlocked.Increment(ref launches);
            return Task.FromException<BrokerProcess>(new InvalidOperationException("the UAC prompt was declined"));
        }, launchScheduler);
        session.Connecting += () => Interlocked.Increment(ref connectingRaised);

        // A use immediately followed by disposal, both from the user interface thread, before the launch starts.
        var (use, disposal) = await userInterface.RunAsync(() =>
            (session.ConnectAsync(CancellationToken.None), session.DisposeAsync().AsTask())).WaitAsync(TestContext.CancellationToken);
        Assert.IsFalse(session.Ended.IsCompleted, "disposal is not a broker end");
        launchScheduler.RunPending();
        await disposal.WaitAsync(TestContext.CancellationToken);
        var failure = await Assert.ThrowsAsync<Exception>(() => use).WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(0, launches, "the launcher ran after disposal ended the session");
        Assert.AreEqual(0, connectingRaised, "Connecting was raised after disposal ended the session");
        Assert.IsInstanceOfType<OperationCanceledException>(failure);
    }
}
