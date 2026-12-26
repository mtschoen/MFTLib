using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class FileIndexSharedDisposalTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Dispose_BeforeCapturedBatchDelivery_DropsOnlyTheClosedViewsDelivery()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, CancellationToken.None));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None));
        await volume.StartWatchingAsync(CancellationToken.None);
        await source.StartWatchingAsync(CancellationToken.None);
        var held = new TestGate();
        var volumeChanges = 0;
        var sourceChanges = 0;
        volume.Changed += _ => Interlocked.Increment(ref volumeChanges);
        source.Changed += _ => Interlocked.Increment(ref sourceChanges);
        volume.Hooks.BeforeWatchChanged = () =>
        {
            held.MarkEntered();
            held.WaitForRelease(TestContext.CancellationToken);
        };
        var delivery = watches.Watches.Single().Queue(new JournalBatch(
            [SharedScanFixture.Record(40, 30, "new.txt", UsnReason.FileCreate)], new UsnJournalCursor(7, 5001), []));
        try
        {
            await held.Entered;
            await volume.DisposeAsync().AsTask();
        }
        finally
        {
            held.Release();
        }
        await delivery;
        Assert.AreEqual(0, volumeChanges);
        Assert.AreEqual(1, sourceChanges);
    }

    [TestMethod]
    public async Task Dispose_CancelsOnlyItsOwnQueries()
    {
        using var fixture = new SharedScanFixture();
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, CancellationToken.None));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None));
        var firstGate = new TestGate();
        var secondGate = new TestGate();
        volume.Hooks.ReaderAdmitted = () =>
        {
            firstGate.MarkEntered();
            firstGate.WaitForRelease(TestContext.CancellationToken);
        };
        source.Hooks.ReaderAdmitted = () =>
        {
            secondGate.MarkEntered();
            secondGate.WaitForRelease(TestContext.CancellationToken);
        };
        var first = QueryOnWorkerAsync(volume);
        var second = QueryOnWorkerAsync(source);
        try
        {
            await Task.WhenAll(firstGate.Entered, secondGate.Entered);
            var disposal = volume.DisposeAsync().AsTask();
            Assert.IsTrue(volume.DisposalToken.IsCancellationRequested);
            Assert.IsFalse(source.DisposalToken.IsCancellationRequested);
            firstGate.Release();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => first);
            await disposal;
            Assert.IsFalse(second.IsCompleted);
        }
        finally
        {
            firstGate.Release();
            secondGate.Release();
        }
        Assert.IsNotEmpty(await second);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DisposeOrder_EitherWay_KeepsTheOtherViewServing(bool volumeViewFirst)
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, CancellationToken.None));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None));
        await volume.StartWatchingAsync(CancellationToken.None);
        await source.StartWatchingAsync(CancellationToken.None);
        await source.WaitForCatchUpAsync(CancellationToken.None);
        var first = volumeViewFirst ? volume : source;
        var second = volumeViewFirst ? source : volume;
        var mapped = second.CurrentBlock!.Mapped;

        await first.DisposeAsync();

        Assert.AreEqual(RootState.Ready, second.Status.State);
        Assert.IsNotNull(second.Find(Path.Combine(fixture.SourcePath, "a.txt"), CancellationToken.None));
        Assert.IsNotEmpty(second.Search(new SearchQuery("a.txt"), CancellationToken.None));
        Assert.AreEqual(WatchState.CaughtUp, second.Status.Watch.State);
        Assert.IsFalse(mapped.IsReleased);
        await second.DisposeAsync();
        Assert.IsTrue(mapped.ReleaseState.IsReleaseComplete);
        Assert.AreEqual(0, fixture.Registry.LiveScanCount);
        var reopened = cleanup.Add(await fixture.OpenAsync(fixture.Volume, CancellationToken.None));
        Assert.AreEqual(CacheLocation.OwnedCanonical, reopened.Status.Block!.CacheLocation);
        GC.KeepAlive(mapped);
    }

    [TestMethod]
    public async Task Dispose_NotLast_DoesNotWaitForAnotherViewsBorrow()
    {
        using var fixture = new SharedScanFixture();
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, CancellationToken.None));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None));
        using var rows = source.Enumerate(new SearchQuery(null), CancellationToken.None).GetEnumerator();
        Assert.IsTrue(rows.MoveNext());

        await volume.DisposeAsync().AsTask();

        Assert.IsTrue(rows.MoveNext());
        Assert.AreEqual(RootState.Ready, source.Status.State);
    }

    [TestMethod]
    public async Task Dispose_Last_UnmapsAfterItsBorrowsDrain()
    {
        using var fixture = new SharedScanFixture();
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, CancellationToken.None));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None));
        var mapped = source.CurrentBlock!.Mapped;
        await volume.DisposeAsync();
        var rows = source.Enumerate(new SearchQuery(null), CancellationToken.None).GetEnumerator();
        Task disposal;
        try
        {
            Assert.IsTrue(rows.MoveNext());
            disposal = source.DisposeAsync().AsTask();
            Assert.IsFalse(disposal.IsCompleted);
            Assert.IsFalse(mapped.ReleaseState.IsReleaseComplete);
        }
        finally
        {
            rows.Dispose();
        }
        await disposal;
        Assert.IsTrue(mapped.ReleaseState.IsReleaseComplete);
        GC.KeepAlive(mapped);
    }

    [TestMethod]
    public async Task Dispose_HandlesOfTheDisposedView_ThrowWhileTheOtherViewsRead()
    {
        using var fixture = new SharedScanFixture();
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, CancellationToken.None));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None));
        var first = volume.Find(Path.Combine(fixture.SourcePath, "a.txt"), CancellationToken.None)!.Value;
        var second = source.Find(Path.Combine(fixture.SourcePath, "a.txt"), CancellationToken.None)!.Value;

        await volume.DisposeAsync();

        Assert.IsTrue(first.IsDisposed);
        Assert.ThrowsExactly<ObjectDisposedException>(() => first.Name);
        Assert.AreEqual("a.txt", second.Name);
    }

    [TestMethod]
    public async Task Dispose_WaitsForADeliveryInsideItsHandler_AndNoHandlerRunsAfter()
    {
        using var fixture = new SharedScanFixture();
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, CancellationToken.None));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None));
        var gate = new TestGate();
        var delivered = 0;
        volume.Changed += _ =>
        {
            Interlocked.Increment(ref delivered);
            gate.MarkEntered();
            gate.WaitForRelease(TestContext.CancellationToken);
        };
        var batch = SharedScanFixture.ApplyAsync(volume, SharedScanFixture.Record(40, 30, "new.txt", UsnReason.FileCreate));
        await gate.Entered;
        var disposal = volume.DisposeAsync().AsTask();
        try
        {
            Assert.IsFalse(disposal.IsCompleted);
        }
        finally
        {
            gate.Release();
            await batch;
            await disposal;
        }
        await SharedScanFixture.ApplyAsync(source, SharedScanFixture.Record(41, 30, "later.txt", UsnReason.FileCreate));
        Assert.AreEqual(1, delivered);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Reopen_RacingTheLastDetach_OwnsTheCanonicalSlot(bool cancelIntermediateReopen)
    {
        using var fixture = new SharedScanFixture(diskCache: true);
        await using var cleanup = new IndexDisposalScope();
        var index = cleanup.Add(await fixture.OpenAsync(fixture.Volume, CancellationToken.None));
        var current = index.CurrentBlock!;
        var canonicalPath = current.Block.Path;
        var gate = new TestGate();
        current.ReleaseState.Hooks._releaseStarted = () =>
        {
            gate.MarkEntered();
            gate.WaitForRelease(TestContext.CancellationToken);
        };
        var disposal = DisposeOnWorkerAsync(index);
        Task<FileIndex> reopening;
        try
        {
            await gate.Entered.WaitAsync(TestContext.CancellationToken);
            using var contender = fixture.CacheStore.TryAcquireOwner(canonicalPath);
            Assert.IsNull(contender, "The owner lock must remain held while the mapping is being released.");

            if (cancelIntermediateReopen)
            {
                using var cancellation = new CancellationTokenSource();
                var intermediate = fixture.OpenAsync(fixture.Volume, cancellation.Token);
                Assert.IsFalse(intermediate.IsCompleted);
                await cancellation.CancelAsync();
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => intermediate);
            }

            reopening = fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
            Assert.IsFalse(reopening.IsCompleted);
        }
        finally
        {
            gate.Release();
            await disposal.WaitAsync(TestContext.CancellationToken);
        }
        // The block scopes the reopened index: it must close before the final check that the lock is free.
        {
            await using var reopened = await reopening;
            Assert.AreEqual(CacheLocation.OwnedCanonical, reopened.Status.Block!.CacheLocation);
            Assert.AreEqual(1, fixture.ProductionCount);
        }

        using var ownerAfterDisposal = fixture.CacheStore.TryAcquireOwner(canonicalPath);
        Assert.IsNotNull(ownerAfterDisposal);
    }

    [TestMethod]
    public async Task Dispose_TwiceAndConcurrently_IsIdempotent()
    {
        using var fixture = new SharedScanFixture();
        await using var cleanup = new IndexDisposalScope();
        var index = cleanup.Add(await fixture.OpenAsync(fixture.Volume, CancellationToken.None));
        var rows = index.Enumerate(new SearchQuery(null), CancellationToken.None).GetEnumerator();
        Task first;
        Task second;
        try
        {
            Assert.IsTrue(rows.MoveNext());
            first = index.DisposeAsync().AsTask();
            second = index.DisposeAsync().AsTask();
            Assert.IsFalse(first.IsCompleted);
            Assert.IsFalse(second.IsCompleted);
        }
        finally
        {
            rows.Dispose();
        }
        await Task.WhenAll(first, second);
        Assert.AreEqual(0, fixture.Registry.LiveScanCount);
    }

    static Task DisposeOnWorkerAsync(FileIndex index) => Task.Run(async () => await index.DisposeAsync(), CancellationToken.None);

    static Task<IReadOnlyList<FileEntry>> QueryOnWorkerAsync(FileIndex index) => Task.Run(() => index.Search(new SearchQuery(null), CancellationToken.None), CancellationToken.None);
}
