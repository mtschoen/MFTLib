using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A rescan that holds a private block takes the canonical slot once it is free, and releases the owner
///     lock when production or publication stops early.
/// </summary>
public sealed partial class FileIndexOwnerLockTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RescanAsync_PrivateTakeover_ChangesCacheSlotOnlyAfterPublication(bool cancel)
    {
        var first = await FileIndex.OpenAsync(Options(), CancellationToken.None);
        try
        {
            var progress = new BlockOnFirstArmedReport();
            await using var second = await FileIndex.OpenAsync(Options(progress: progress), CancellationToken.None);
            var before = second.Status;
            var rowCountBefore = second.HeaderOf().RowCount;
            Assert.AreEqual(CacheLocation.PrivateFallback, before.Block!.CacheLocation);
            await first.DisposeAsync();

            using var cancellation = new CancellationTokenSource();
            progress.Armed = true;
            var rescan = second.RescanAsync(cancellation.Token);
            try
            {
                await progress.Reported.WaitAsync(TestContext.CancellationToken);
                Assert.AreEqual(CacheLocation.PrivateFallback, second.Status.Block!.CacheLocation);
                Assert.AreEqual(rowCountBefore, second.HeaderOf().RowCount);
            }
            finally
            {
                if (cancel)
                {
                    await cancellation.CancelAsync();
                }

                progress.Release();
                if (cancel)
                {
                    await CancellationAssertions.ThrowsCancellationAsync(() => rescan);
                }
                else
                {
                    await rescan;
                }
            }

            Assert.AreEqual(cancel ? CacheLocation.PrivateFallback : CacheLocation.OwnedCanonical,
                second.Status.Block!.CacheLocation);
            Assert.AreEqual(CacheLocation.PrivateFallback, before.Block.CacheLocation);
            Assert.AreEqual(RootState.Ready, second.Status.State);
            Assert.IsNotNull(second.Find(Path.Combine(TreeRoot, "Documents", "readme.md"), TestContext.CancellationToken));

            if (cancel)
            {
                progress.Armed = false;
                await second.RescanAsync(CancellationToken.None);
                Assert.AreEqual(CacheLocation.OwnedCanonical, second.Status.Block!.CacheLocation);
            }
        }
        finally
        {
            await first.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task RescanAsync_PrivateTakeoverCancelledDuringProduction_ReleasesCanonicalOwnerLock()
    {
        var progress = new BlockOnFirstArmedReport();
        await using var second = await OpenPrivateAfterFirstOwnerDisposesAsync(() => Options(), () => Options(progress: progress));
        using var cancellation = new CancellationTokenSource();
        progress.Armed = true;
        var rescan = second.RescanAsync(cancellation.Token);
        try
        {
            await progress.Reported.WaitAsync(TestContext.CancellationToken);
        }
        finally
        {
            await cancellation.CancelAsync();
            progress.Release();
        }

        await CancellationAssertions.ThrowsCancellationAsync(() => rescan);
        AssertPrivateBlockIntactWithCanonicalRestored(second);
        await AssertCanonicalSlotIsFreeAsync(cacheOnly => Options(cacheOnly: cacheOnly));
    }

    [TestMethod]
    public async Task RescanAsync_PrivateTakeoverCancelledDuringPublication_ReleasesCanonicalOwnerLock()
    {
        var producerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producerReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var secondSource = new MftIndexSource(async (request, cancellationToken) =>
        {
            var result = ProduceSeededBlock(request);
            if (Interlocked.Increment(ref calls) == 2)
            {
                producerEntered.TrySetResult();
                await gateHeld.Task.WaitAsync(cancellationToken);
                producerReturned.TrySetResult();
            }

            return result;
        });

        await using var second = await OpenPrivateAfterFirstOwnerDisposesAsync(
            () => MftOptions(NewSeededMftSource()), () => MftOptions(secondSource));
        using var cancellation = new CancellationTokenSource();
        var rescan = second.RescanAsync(cancellation.Token);
        await producerEntered.Task.WaitAsync(TestContext.CancellationToken);
        await second.WaitForRootWriteGateForTest(TestContext.CancellationToken);
        gateHeld.TrySetResult();
        try
        {
            await producerReturned.Task.WaitAsync(TestContext.CancellationToken);
            await cancellation.CancelAsync();
            await CancellationAssertions.ThrowsCancellationAsync(() => rescan);
        }
        finally
        {
            second.ReleaseRootWriteGateForTest();
        }

        AssertPrivateBlockIntactWithCanonicalRestored(second);
        await AssertCanonicalSlotIsFreeAsync(cacheOnly => MftOptions(NewSeededMftSource(), cacheOnly));
    }

    [TestMethod]
    public async Task RescanAsync_PrivateTakeoverProducerFails_ReleasesCanonicalOwnerLock()
    {
        var producerFailure = new IOException("Synthetic private-takeover production failure");
        var calls = 0;
        var secondSource = new MftIndexSource((request, _) =>
            Interlocked.Increment(ref calls) == 1 ? Task.FromResult(ProduceSeededBlock(request)) : throw producerFailure);

        await using var second = await OpenPrivateAfterFirstOwnerDisposesAsync(
            () => MftOptions(NewSeededMftSource()), () => MftOptions(secondSource));
        var failure = await RootResultAssertions.FailureAsync<InvalidOperationException>(
            () => second.RescanAsync(TestContext.CancellationToken));
        Assert.AreSame(producerFailure, failure.InnerException);

        AssertPrivateBlockIntactWithCanonicalRestored(second);
        await AssertCanonicalSlotIsFreeAsync(cacheOnly => MftOptions(NewSeededMftSource(), cacheOnly));
    }

    [TestMethod]
    public async Task RescanAsync_PrivateTakeoverSetupFails_ReleasesCanonicalOwnerLock()
    {
        var faultingStore = new FaultingBlockStore(CacheStore);
        var setupFailure = new IOException("Synthetic rename-aside failure");
        await using var second = await OpenPrivateAfterFirstOwnerDisposesAsync(
            () => Options(), () => Options() with { BlockStore = faultingStore });
        faultingStore.FailMove = (_, _) => setupFailure;
        var failure = await RootResultAssertions.FailureAsync<IOException>(
            () => second.RescanAsync(TestContext.CancellationToken));
        Assert.AreSame(setupFailure, failure);

        AssertPrivateBlockIntactWithCanonicalRestored(second);
        await AssertCanonicalSlotIsFreeAsync(cacheOnly => Options(cacheOnly: cacheOnly));
    }
}
