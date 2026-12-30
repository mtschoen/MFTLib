using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BrokerSessionTests
{
    [TestMethod]
    public async Task ConnectAsync_AfterTheProcessEndedRefusesNamingTheReasonAndNeverRelaunches()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var launches = 0;
        await using var session = CreateSession(_ =>
        {
            Interlocked.Increment(ref launches);
            return Task.FromResult(brokerProcess);
        });
        var first = await session.ConnectAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        Assert.IsFalse(session.Ended.IsCompleted);

        handle.Crash();
        var reason = await first.Ended.WaitAsync(TestContext.CancellationToken);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.ConnectAsync(CancellationToken.None));
        Assert.Contains(reason, refusal.Message);
        Assert.AreEqual(reason, await session.Ended.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(1, launches);
    }

    [TestMethod]
    public async Task ConnectAsync_ProcessEndedBeforeTheLaunchReturnedRefusesAndEndsOnce()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var launches = 0;
        var crash = handle.Crash;
        await using var session = CreateSession(async cancellationToken =>
        {
            Interlocked.Increment(ref launches);
            crash();
            await brokerProcess.Ended.WaitAsync(cancellationToken);
            return brokerProcess;
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.ConnectAsync(CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.ConnectAsync(CancellationToken.None));

        var expected = await brokerProcess.Ended.WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(expected, await session.Ended.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(1, launches);
    }

    [TestMethod]
    public async Task CreateIndexSource_AfterTheProcessEndedRefusesNamingTheReason_Issue1779()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        await using var session = CreateSession(_ => Task.FromResult(brokerProcess));
        await session.ConnectAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        handle.Crash();
        var reason = await brokerProcess.Ended.WaitAsync(TestContext.CancellationToken);

        var refusal = Assert.Throws<InvalidOperationException>(() => session.CreateIndexSource());

        Assert.Contains(reason, refusal.Message);
    }

    [TestMethod]
    public async Task Ended_KeepsTheProcessReasonAfterTheEndedSessionIsDisposed()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var session = CreateSession(_ => Task.FromResult(brokerProcess));
        var process = await session.ConnectAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        handle.Crash();
        var reason = await process.Ended.WaitAsync(TestContext.CancellationToken);

        await session.DisposeAsync();

        Assert.AreEqual(reason, await session.Ended.WaitAsync(TestContext.CancellationToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            session.ConnectAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task Ended_ContinuationCallingBackIntoTheSessionCompletesWhenTheProcessEndsOnItsOwn()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        await using var session = CreateSession(_ => Task.FromResult(brokerProcess));
        await session.ConnectAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        var callback = CallBackIntoSessionOnEndedAsync(session);

        handle.Crash();
        var (beforeDispose, afterDispose) = await callback.WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(typeof(BrokerEndedException), beforeDispose.GetType());
        Assert.Contains(await brokerProcess.Ended.WaitAsync(TestContext.CancellationToken), beforeDispose.Message);
        Assert.IsInstanceOfType<ObjectDisposedException>(afterDispose);
    }

    [TestMethod]
    public async Task Ended_StaysIncompleteWhenTheOwnerDisposesALiveSession()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        var session = CreateSession(_ => Task.FromResult(brokerProcess));
        await session.ConnectAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        await session.DisposeAsync();

        Assert.IsTrue(brokerProcess.Ended.IsCompleted, "disposal ends the process it owns");
        Assert.IsFalse(session.Ended.IsCompleted, "disposal is not a broker end");
        var refusal = await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            session.ConnectAsync(CancellationToken.None));
        Assert.AreEqual(typeof(BrokerSession).FullName, refusal.ObjectName);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            session.GrowUsnJournalAsync('C', new UsnJournalSettings { MaximumSize = 2, AllocationDelta = 1 }, CancellationToken.None));
    }

    // A continuation on Ended that calls back into the session: it must complete, so it was not run
    // under the session's gate by the thread that completed Ended.
    static async Task<(InvalidOperationException BeforeDispose, InvalidOperationException AfterDispose)>
        CallBackIntoSessionOnEndedAsync(BrokerSession session)
    {
        await session.Ended.ConfigureAwait(false);
        var beforeDispose = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.ConnectAsync(CancellationToken.None)).ConfigureAwait(false);
        await session.DisposeAsync().ConfigureAwait(false);
        var afterDispose = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.ConnectAsync(CancellationToken.None)).ConfigureAwait(false);
        return (beforeDispose, afterDispose);
    }

    // Another thread reaches every member that takes the session's gate; it can only return while no
    // event handler is running under that gate.
    static Task ReachEveryGatedMemberAsync(BrokerSession session) =>
        Task.Run(() =>
        {
            _ = session.ConnectAsync(CancellationToken.None);
            _ = session.Ended.IsCompleted;
            _ = session.Ended;
        });
}
