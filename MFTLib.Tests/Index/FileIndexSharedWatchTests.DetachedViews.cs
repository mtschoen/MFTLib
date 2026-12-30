using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

public sealed partial class FileIndexSharedWatchTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisposedView_IsCollectableWhileASiblingKeepsTheWatch_Issue1775(bool handlerThrows)
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var requester = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await requester.StartWatchingAsync(CancellationToken.None);
        var watch = watches.Watches.Single();

        var disposed = await ObserveChangeThenDisposeAsync(fixture, watch, handlerThrows, TestContext.CancellationToken);
        // The pump holds the last batch it routed until it reads the next one.
        await watch.Queue(CreationBatch(41, 5002));
        CollectGarbage();

        Assert.IsFalse(disposed.TryGetTarget(out _), "the running watch must not keep a disposed view's index reachable");
        Assert.IsTrue(requester.Status.Watch.IsRequested);
        Assert.HasCount(1, watches.Watches, "the same watch generation still runs");
        await requester.StopWatchingAsync(CancellationToken.None);
    }

    [TestMethod]
    public async Task SubscriberFault_IsAnnouncedOncePerWatchGenerationPerView_Issue1775()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var first = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var second = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        var firstFaults = new ConcurrentQueue<WatchFault>();
        var secondFaults = new ConcurrentQueue<WatchFault>();
        first.OnWatchFault(firstFaults.Enqueue);
        second.OnWatchFault(secondFaults.Enqueue);
        first.Changed += _ => throw new InvalidOperationException("synthetic first subscriber failure");
        second.Changed += _ => throw new InvalidOperationException("synthetic second subscriber failure");

        await first.StartWatchingAsync(CancellationToken.None);
        await watches.Watches[0].Queue(CreationBatch(40, 5001));
        await watches.Watches[0].Queue(CreationBatch(41, 5002));
        Assert.HasCount(1, firstFaults);
        Assert.HasCount(1, secondFaults);

        await first.StopWatchingAsync(CancellationToken.None);
        await first.StartWatchingAsync(CancellationToken.None);
        await watches.Watches[1].Queue(CreationBatch(42, 5003));
        Assert.HasCount(2, firstFaults);
        Assert.HasCount(2, secondFaults);
        await first.StopWatchingAsync(CancellationToken.None);
    }

    // Not inlined, and separate from the test, so no local of the test's own frame holds the disposed index.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<WeakReference<FileIndex>> ObserveChangeThenDisposeAsync(SharedScanFixture fixture,
        ScriptedVolumeWatch watch, bool handlerThrows, CancellationToken cancellationToken)
    {
        var index = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), cancellationToken);
        var changes = 0;
        var faults = 0;
        index.OnWatchFault(_ => Interlocked.Increment(ref faults));
        index.Changed += _ =>
        {
            Interlocked.Increment(ref changes);
            if (handlerThrows)
            {
                throw new InvalidOperationException("synthetic subscriber failure");
            }
        };

        await watch.Queue(CreationBatch(40, 5001));
        Assert.AreEqual(1, changes);
        Assert.AreEqual(handlerThrows ? 1 : 0, faults);
        await index.DisposeAsync();
        return new WeakReference<FileIndex>(index);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CollectGarbage()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
