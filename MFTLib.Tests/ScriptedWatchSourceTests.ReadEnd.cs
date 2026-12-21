using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class ScriptedWatchSourceTests
{
    [TestMethod]
    public async Task ReadEnded_ReportsFalseWhenTheReadEndsNormally()
    {
        var source = new ScriptedWatchSource();
        var watch = await StartAsync(source, Target('T'));
        await using var enumerator = Read(watch, Token);

        watch.End();

        Assert.IsFalse(await enumerator.MoveNextAsync());
        Assert.IsFalse(await watch.ReadEnded.WaitAsync(Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReadEnded_ReportsTrueWhenCancellationEndedTheRead(bool disposeWhileSuspended)
    {
        var source = new ScriptedWatchSource();
        var watch = await StartAsync(source, Target('T'));
        using var cancellation = new CancellationTokenSource();
        var enumerator = Read(watch, cancellation.Token);

        if (disposeWhileSuspended)
        {
            _ = watch.QueueCaughtUp();
            Assert.IsTrue(await enumerator.MoveNextAsync());
            await cancellation.CancelAsync();
            await enumerator.DisposeAsync();
        }
        else
        {
            var pending = enumerator.MoveNextAsync().AsTask();
            await cancellation.CancelAsync();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => pending);
            await enumerator.DisposeAsync();
        }

        Assert.IsTrue(await watch.ReadEnded.WaitAsync(Token));
    }

    [TestMethod]
    public async Task FailOnCancellation_ReplacesTheCancellationWithTheScriptedFailure()
    {
        var source = new ScriptedWatchSource();
        var watch = await StartAsync(source, Target('T'));
        var failure = new IOException("pipe closed under the read");
        watch.FailOnCancellation(failure);
        using var cancellation = new CancellationTokenSource();
        await using var enumerator = Read(watch, cancellation.Token);
        var pending = enumerator.MoveNextAsync().AsTask();

        await cancellation.CancelAsync();

        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<IOException>(() => pending));
        Assert.IsTrue(await watch.ReadEnded.WaitAsync(Token));
    }

    [TestMethod]
    public async Task FailVolume_MakesTheReadThrowAVolumeWatchFaultPreservingTheCause()
    {
        var source = new ScriptedWatchSource();
        var watch = await StartAsync(source, Target('T'));
        await using var enumerator = Read(watch, Token);
        var inner = new InvalidOperationException("journal deleted");

        watch.FailVolume(inner);

        var fault = await Assert.ThrowsExactlyAsync<VolumeWatchFaultException>(async () => await enumerator.MoveNextAsync());
        Assert.AreEqual(inner.Message, fault.Message);
        Assert.AreSame(inner, fault.InnerException);
        Assert.IsFalse(await watch.ReadEnded.WaitAsync(Token));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LoseChannel_MakesTheReadThrowTheScriptedException(bool isCanceledException)
    {
        var source = new ScriptedWatchSource();
        var watch = await StartAsync(source, Target('T'));
        if (isCanceledException)
        {
            watch.FailOnCancellation(new InvalidOperationException("armed cancellation failure"));
        }

        await using var enumerator = Read(watch, Token);
        Exception failure = isCanceledException
            ? new OperationCanceledException("channel cancelled externally")
            : new IOException("pipe broken");

        watch.LoseChannel(failure);

        Exception thrown = isCanceledException
            ? await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync())
            : await Assert.ThrowsExactlyAsync<IOException>(async () => await enumerator.MoveNextAsync());
        Assert.AreSame(failure, thrown);
        if (isCanceledException)
        {
            Assert.IsFalse(await watch.ReadEnded.WaitAsync(Token));
        }
    }

    [TestMethod]
    public void WatchFor_ThrowsWhenNoWatchWasHandedOutForTheVolume()
    {
        var source = new ScriptedWatchSource();

        Assert.ThrowsExactly<InvalidOperationException>(() => source.WatchFor('T'));
    }

    [TestMethod]
    public void TestGate_WaitSynchronously_EndsWhenTheTokenIsCancelledBeforeTheTaskCompletes()
    {
        var pending = new TaskCompletionSource().Task;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => TestGate.WaitSynchronously(pending, cancellation.Token));
        TestGate.WaitSynchronously(Task.CompletedTask, cancellation.Token);
    }
}
