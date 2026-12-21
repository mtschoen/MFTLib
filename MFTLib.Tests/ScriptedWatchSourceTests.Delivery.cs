using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class ScriptedWatchSourceTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Publish_ObservesCallerCancellationBeforeThePumpAdvances(bool isMarker)
    {
        var source = new ScriptedWatchSource();
        var watch = await StartAsync(source, Target('T'));
        using var cancellation = new CancellationTokenSource();
        var entry = JournalEntries.CreateSynthetic(20, 150, "a.txt");
        var published = isMarker
            ? watch.PublishCaughtUpAsync(cancellation.Token)
            : watch.PublishBatchAsync([entry], new SyntheticJournalCursor(7, 200), cancellation.Token);

        await cancellation.CancelAsync();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => published).WaitAsync(Token);
    }

    [TestMethod]
    public async Task PublishBatchAsync_CompletesOnlyOnceThePumpAsksForTheNextItem()
    {
        var source = new ScriptedWatchSource();
        var watch = await StartAsync(source, Target('T'));
        await using var enumerator = Read(watch, Token);
        var entry = JournalEntries.CreateSynthetic(20, 150, "a.txt");

        var published = watch.PublishBatchAsync([entry], new SyntheticJournalCursor(7, 200), TestContext.CancellationToken);
        Assert.IsTrue(await enumerator.MoveNextAsync());

        var batch = (JournalBatch)enumerator.Current;
        Assert.AreSame(entry.FileName, batch.Entries.Single().FileName);
        Assert.AreEqual(new UsnJournalCursor(7UL, 200L), batch.Cursor);
        Assert.IsFalse(published.IsCompleted, "the pump has not finished with the batch yet");

        var next = enumerator.MoveNextAsync().AsTask();
        await published.WaitAsync(Token);

        var queuedCaughtUp = watch.QueueCaughtUp();
        Assert.IsTrue(await next.WaitAsync(Token));
        Assert.IsInstanceOfType<VolumeCaughtUp>(enumerator.Current);
        Assert.IsFalse(queuedCaughtUp.IsCompleted);
    }

    [TestMethod]
    [DataRow("open", false)]
    [DataRow("end", false)]
    [DataRow("fail-drive", false)]
    [DataRow("lose-channel", false)]
    [DataRow("dispose", false)]
    [DataRow("end", true)]
    [DataRow("fail-drive", true)]
    [DataRow("lose-channel", true)]
    [DataRow("dispose", true)]
    [DataRow("cancel-pending", false)]
    [DataRow("cancel-pending", true)]
    [DataRow("cancel-suspended", false)]
    [DataRow("cancel-suspended", true)]
    [DataRow("fail-on-cancellation", false)]
    [DataRow("fail-on-cancellation", true)]
    [DataRow("abandon", false)]
    [DataRow("abandon", true)]
    public async Task QueueBatch_ReturnsWithoutWaitingForThePump(string closeMode, bool isMarker)
    {
        var source = new ScriptedWatchSource();
        var watch = await StartAsync(source, Target('T'));

        switch (closeMode)
        {
            case "open":
                break;
            case "end":
                watch.End();
                break;
            case "fail-drive":
                watch.FailVolume(new IOException("volume failed"));
                break;
            case "lose-channel":
                watch.LoseChannel(new IOException("channel lost"));
                break;
            case "dispose":
                await watch.DisposeWatchAsync();
                break;
            default:
                await EndReadAsync(watch, closeMode);
                Assert.AreEqual(0, watch.DisposeCount, "the read ended without the watch being disposed");
                break;
        }

        var entry = JournalEntries.CreateSynthetic(21, 250, "b.txt");
        var cursor = new SyntheticJournalCursor(7, 300);

        if (closeMode == "open")
        {
            var queued = watch.QueueBatchAsync([entry], cursor);
            Assert.IsFalse(queued.IsCompleted);
            return;
        }

        if (isMarker)
        {
            Assert.ThrowsExactly<InvalidOperationException>(watch.QueueCaughtUp);
            Assert.ThrowsExactly<InvalidOperationException>(() => watch.PublishCaughtUpAsync(TestContext.CancellationToken));
        }
        else
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => watch.QueueBatchAsync([entry], cursor));
            Assert.ThrowsExactly<InvalidOperationException>(() => watch.PublishBatchAsync([entry], cursor, TestContext.CancellationToken));
        }
    }

    [TestMethod]
    [DataRow("cancel", false)]
    [DataRow("cancel", true)]
    [DataRow("fail-on-cancellation", false)]
    [DataRow("fail-on-cancellation", true)]
    [DataRow("abandon", false)]
    [DataRow("abandon", true)]
    [DataRow("fault", false)]
    [DataRow("fault", true)]
    public async Task Teardown_SettlesUnreadReceipts(string teardownMode, bool unreadIsMarker)
    {
        var source = new ScriptedWatchSource();
        var watch = await StartAsync(source, Target('T'));
        using var cancellation = new CancellationTokenSource();
        var enumerator = Read(watch, cancellation.Token);

        var batchEntry = JournalEntries.CreateSynthetic(21, 250, "b.txt");
        var batchCursor = new SyntheticJournalCursor(7, 300);

        Task yieldedTask;
        Task unreadTask;
        if (unreadIsMarker)
        {
            yieldedTask = watch.QueueBatchAsync([batchEntry], batchCursor);
            unreadTask = watch.QueueCaughtUp();
        }
        else
        {
            yieldedTask = watch.QueueCaughtUp();
            unreadTask = watch.QueueBatchAsync([batchEntry], batchCursor);
        }

        Assert.IsTrue(await enumerator.MoveNextAsync());
        var fault = new IOException("channel lost");
        switch (teardownMode)
        {
            case "fault":
                watch.LoseChannel(fault);
                break;
            case "fail-on-cancellation":
                watch.FailOnCancellation(new IOException("pipe closed under the read"));
                await cancellation.CancelAsync();
                break;
            case "cancel":
                await cancellation.CancelAsync();
                break;
        }

        await enumerator.DisposeAsync();
        await watch.ReadEnded.WaitAsync(Token);

        Assert.AreEqual(0, watch.DisposeCount, "the read ended without the watch being disposed");
        Assert.IsTrue(yieldedTask.IsCompletedSuccessfully, "the yielded item completes successfully");
        if (teardownMode == "fault")
        {
            Assert.IsTrue(unreadTask.IsFaulted, "the unread item is settled as faulted");
            Assert.AreSame(fault, unreadTask.Exception?.InnerException);
        }
        else
        {
            Assert.IsTrue(unreadTask.IsCanceled, "the unread item is settled as cancelled");
        }

        AssertDeliveryRejected(watch);
        await watch.DisposeWatchAsync();
        Assert.IsTrue(yieldedTask.IsCompletedSuccessfully, "disposal does not settle a receipt again");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Teardown_SettlesEveryReceiptWhenDisposalOverlapsTheReader(bool overlapReaderDrain)
    {
        const int markerCount = 10_000;
        var source = new ScriptedWatchSource();
        var watch = await StartAsync(source, Target('T'));
        using var cancellation = new CancellationTokenSource();
        var enumerator = Read(watch, cancellation.Token);
        var receipts = Enumerable.Range(0, markerCount).Select(_ => watch.QueueCaughtUp()).ToArray();
        Assert.IsTrue(await enumerator.MoveNextAsync());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var reader = EndReadOnReleaseAsync(release.Task, enumerator, overlapReaderDrain ? cancellation : null);
        var disposer = DisposeOnReleaseAsync(release.Task, watch);
        release.SetResult();

        await reader.WaitAsync(Token);
        await watch.ReadEnded.WaitAsync(Token);
        Assert.AreEqual(markerCount, receipts.Count(receipt => receipt.IsCompleted),
            "every accepted receipt settles before the read ends");
        await disposer.WaitAsync(Token);
        Assert.IsTrue(receipts[0].IsCompletedSuccessfully, "the item the pump took completes successfully");
        Assert.IsTrue(receipts.All(receipt => receipt.IsCompletedSuccessfully || receipt.IsCanceled),
            "an unread receipt settles as cancelled, never as a fault");
        AssertDeliveryRejected(watch);
    }

    [TestMethod]
    public async Task ReadEnded_WaitsForADisposalDrainThatDequeuedAnUnreadItem()
    {
        var source = new ScriptedWatchSource();
        var watch = await StartAsync(source, Target('T'));
        var enumerator = Read(watch, Token);
        var yielded = watch.QueueCaughtUp();
        var unread = watch.QueueCaughtUp();
        Assert.IsTrue(await enumerator.MoveNextAsync());
        var gate = new TestGate();
        watch.BeforeSettleUnread = () =>
        {
            gate.MarkEntered();
            gate.WaitForRelease(TestContext.CancellationToken);
        };

        var disposer = Task.Run(() => watch.DisposeWatchAsync().AsTask(), Token);
        try
        {
            await gate.Entered.WaitAsync(Token);
            await enumerator.DisposeAsync();

            Assert.IsTrue(yielded.IsCompletedSuccessfully, "the yielded item completes when the reader moves on");
            Assert.IsFalse(unread.IsCompleted, "disposal holds the unread item it dequeued");
            Assert.IsFalse(watch.ReadEnded.IsCompleted, "the read has not ended while a dequeued item is unsettled");
        }
        finally
        {
            gate.Release();
        }

        await disposer.WaitAsync(Token);
        Assert.IsFalse(await watch.ReadEnded.WaitAsync(Token));
        Assert.IsTrue(unread.IsCanceled, "the unread item settles as cancelled");
    }

    static async Task EndReadOnReleaseAsync(Task release, IAsyncEnumerator<WatchStreamItem> enumerator,
        CancellationTokenSource? cancelInsteadOfReading)
    {
        await release;
        if (cancelInsteadOfReading is not null)
        {
            await cancelInsteadOfReading.CancelAsync();
        }
        else
        {
            while (await enumerator.MoveNextAsync())
            {
            }
        }

        await enumerator.DisposeAsync();
    }

    static async Task DisposeOnReleaseAsync(Task release, ScriptedVolumeWatch watch)
    {
        await release;
        await watch.DisposeWatchAsync();
    }

    void AssertDeliveryRejected(ScriptedVolumeWatch watch)
    {
        var entry = JournalEntries.CreateSynthetic(22, 260, "c.txt");
        var cursor = new SyntheticJournalCursor(7, 400);
        Assert.ThrowsExactly<InvalidOperationException>(() => watch.QueueBatchAsync([entry], cursor));
        Assert.ThrowsExactly<InvalidOperationException>(() => watch.PublishBatchAsync([entry], cursor, TestContext.CancellationToken));
        Assert.ThrowsExactly<InvalidOperationException>(watch.QueueCaughtUp);
        Assert.ThrowsExactly<InvalidOperationException>(() => watch.PublishCaughtUpAsync(TestContext.CancellationToken));
    }

    async Task EndReadAsync(ScriptedVolumeWatch watch, string mode)
    {
        using var cancellation = new CancellationTokenSource();
        var enumerator = Read(watch, cancellation.Token);
        switch (mode)
        {
            case "cancel-pending":
                {
                    var pending = enumerator.MoveNextAsync().AsTask();
                    await cancellation.CancelAsync();
                    await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => pending);
                    break;
                }
            case "fail-on-cancellation":
                {
                    watch.FailOnCancellation(new IOException("pipe closed under the read"));
                    var pending = enumerator.MoveNextAsync().AsTask();
                    await cancellation.CancelAsync();
                    await Assert.ThrowsExactlyAsync<IOException>(() => pending);
                    break;
                }
            case "cancel-suspended":
                _ = watch.QueueCaughtUp();
                Assert.IsTrue(await enumerator.MoveNextAsync());
                await cancellation.CancelAsync();
                break;
            case "abandon":
                _ = watch.QueueCaughtUp();
                Assert.IsTrue(await enumerator.MoveNextAsync());
                break;
        }

        await enumerator.DisposeAsync();
        await watch.ReadEnded.WaitAsync(Token);
    }
}
