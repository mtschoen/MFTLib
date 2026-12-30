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

    [TestMethod]
    public async Task DisposedCreator_CallbackTargetsAreCollectableWhileASiblingKeepsTheScan_Issue1787()
    {
        using var fixture = new SharedScanFixture();

        var (survivor, diagnostics, progress) =
            await OpenSiblingThenDisposeCreatorAsync(fixture, TestContext.CancellationToken);
        await using var sibling = survivor;
        // The first resumption can run on top of the helper's own frames, which still reference what it opened.
        // Each yield leaves that stack; a target the scan holds survives every attempt.
        for (var attempt = 0; attempt < 10 && (IsReachable(diagnostics) || IsReachable(progress)); attempt++)
        {
            await Task.Yield();
            CollectGarbage();
        }

        Assert.IsFalse(IsReachable(diagnostics), "the shared scan must not keep the creator's Diagnostics target");
        Assert.IsFalse(IsReachable(progress), "the shared scan must not keep the creator's ScanProgress target");
        Assert.AreEqual(1, fixture.ProductionCount, "the sibling attached to the creator's scan");
        Assert.AreEqual(1, fixture.Registry.LiveScanCount);
    }

    // Not inlined for the same reason as ObserveChangeThenDisposeAsync: no test local may hold the creator's callbacks.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<(FileIndex Survivor, WeakReference<CallbackTarget> Diagnostics, WeakReference<CallbackTarget> Progress)>
        OpenSiblingThenDisposeCreatorAsync(SharedScanFixture fixture, CancellationToken cancellationToken)
    {
        var diagnostics = new CallbackTarget();
        var progress = new CallbackTarget();
        var creator = await FileIndex.OpenAsync(fixture.Options(fixture.Volume) with
        {
            Diagnostics = diagnostics.Receive,
            ScanProgress = progress
        }, cancellationToken);
        var survivor = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), cancellationToken);
        await creator.DisposeAsync();
        return (survivor, new WeakReference<CallbackTarget>(diagnostics), new WeakReference<CallbackTarget>(progress));
    }

    // Its own frame, so the strong reference a successful read produces dies with it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool IsReachable(WeakReference<CallbackTarget> reference) => reference.TryGetTarget(out _);

    sealed class CallbackTarget : IProgress<IndexScanProgress>
    {
        int _received;

        public void Receive(string message) => Interlocked.Increment(ref _received);

        public void Report(IndexScanProgress value) => Interlocked.Increment(ref _received);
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
