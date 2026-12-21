using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BrokerSessionTests
{
    [TestMethod]
    public async Task Events_ArriveInOrderAroundTheLauncher()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var order = new List<string>();
        await using var session = CreateSession(_ =>
        {
            lock (order)
            {
                order.Add("launch");
            }

            return Task.FromResult(brokerProcess);
        });
        session.Connecting += () =>
        {
            lock (order)
            {
                order.Add("connecting");
            }
        };
        session.Connected += () =>
        {
            lock (order)
            {
                order.Add("connected");
            }
        };

        await session.ConnectAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        await session.ConnectAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        Assert.AreSequenceEqual(["connecting", "launch", "connected"], order);
    }

    [TestMethod]
    public async Task Events_AreRaisedOutsideAnyGateTheSessionHolds()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var launch = new LaunchGate();
        var session = CreateSession(launch.LaunchAsync);
        var connectingEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectedEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnecting = new TaskCompletionSource();
        var releaseConnected = new TaskCompletionSource();
        // Each handler parks on the launching thread until the test has probed the session, so a handler
        // running under the gate would leave the probe waiting for it.
        session.Connecting += () =>
        {
            connectingEntered.TrySetResult();
            releaseConnecting.Task.Wait(TestContext.CancellationToken);
        };
        session.Connected += () =>
        {
            connectedEntered.TrySetResult();
            releaseConnected.Task.Wait(TestContext.CancellationToken);
        };
        var connecting = session.ConnectAsync(CancellationToken.None);

        await connectingEntered.Task.WaitAsync(TestContext.CancellationToken);
        await ReachEveryGatedMemberAsync(session).WaitAsync(TestContext.CancellationToken);
        releaseConnecting.SetResult();
        await launch.Entered.WaitAsync(TestContext.CancellationToken);
        launch.Complete(brokerProcess);
        await connectedEntered.Task.WaitAsync(TestContext.CancellationToken);
        await ReachEveryGatedMemberAsync(session).WaitAsync(TestContext.CancellationToken);
        releaseConnected.SetResult();

        Assert.AreSame(brokerProcess, await connecting.WaitAsync(TestContext.CancellationToken));
        await session.DisposeAsync();
    }

    [TestMethod]
    public async Task ConnectAsync_FromAUserInterfaceContextLaunchesOffThatThreadAndContext()
    {
        using var userInterface = new SingleThreadSynchronizationContext();
        var launcherThread = 0;
        SynchronizationContext? launcherContext = null;
        SynchronizationContext? connectingContext = null;
        var session = CreateSession(_ =>
        {
            launcherThread = Environment.CurrentManagedThreadId;
            launcherContext = SynchronizationContext.Current;
            return Task.FromException<BrokerProcess>(new InvalidOperationException("the UAC prompt was declined"));
        });
        session.Connecting += () => connectingContext = SynchronizationContext.Current;

        var connecting = await userInterface.RunAsync(() => session.ConnectAsync(CancellationToken.None))
            .WaitAsync(TestContext.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => connecting)
            .WaitAsync(TestContext.CancellationToken);
        await session.DisposeAsync();

        Assert.AreNotEqual(userInterface.ThreadId, launcherThread, "the blocking launcher ran on the caller's thread");
        Assert.AreNotSame(userInterface, launcherContext, "the launcher ran on the caller's synchronization context");
        Assert.AreNotSame(userInterface, connectingContext, "Connecting ran on the caller's synchronization context");
    }

    [TestMethod]
    public async Task Connecting_SubscriberThatStartsDisposalStopsTheLaunchBeforeTheLauncherRuns()
    {
        var launches = 0;
        Task? disposal = null;
        var session = CreateSession(_ =>
        {
            Interlocked.Increment(ref launches);
            return Task.FromException<BrokerProcess>(new InvalidOperationException("the UAC prompt was declined"));
        });
        session.Connecting += () => disposal = session.DisposeAsync().AsTask();

        var failure = await Assert.ThrowsAsync<Exception>(() =>
            session.ConnectAsync(CancellationToken.None)).WaitAsync(TestContext.CancellationToken);
        await disposal!.WaitAsync(TestContext.CancellationToken);

        Assert.IsFalse(session.Ended.IsCompleted, "disposal is not a broker end");
        Assert.AreEqual(0, launches, "the launcher ran after a Connecting subscriber disposed the session");
        Assert.IsInstanceOfType<OperationCanceledException>(failure);
    }

    [TestMethod]
    public async Task Connecting_ThrowingSubscriberFailsThatAttemptWithoutLaunchingAndTheSessionStaysUsable()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var launches = 0;
        await using var session = CreateSession(_ =>
        {
            Interlocked.Increment(ref launches);
            return Task.FromResult(brokerProcess);
        });
        var subscriberCalls = 0;
        session.Connecting += () =>
        {
            if (Interlocked.Increment(ref subscriberCalls) == 1)
            {
                throw new FormatException("bad subscriber");
            }
        };

        await Assert.ThrowsAsync<FormatException>(() =>
            session.ConnectAsync(CancellationToken.None));
        Assert.AreEqual(0, launches);

        Assert.AreSame(brokerProcess, await session.ConnectAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(1, launches);
    }

    [TestMethod]
    public async Task Connected_ThrowingSubscriberFailsThatAttemptButTheSessionKeepsTheLaunchedProcess()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var launches = 0;
        var later = 0;
        var session = CreateSession(_ =>
        {
            Interlocked.Increment(ref launches);
            return Task.FromResult(brokerProcess);
        });
        session.Connected += () => throw new FormatException("bad subscriber");
        session.Connected += () => Interlocked.Increment(ref later);

        await Assert.ThrowsAsync<FormatException>(() =>
            session.ConnectAsync(CancellationToken.None));

        Assert.AreEqual(1, later, "a throwing subscriber must not hide the event from the others");
        Assert.AreSame(brokerProcess, await session.ConnectAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(1, launches);
        await session.DisposeAsync();
        Assert.IsTrue(brokerProcess.Ended.IsCompleted, "the process the failed attempt launched is still owned");
    }
}
