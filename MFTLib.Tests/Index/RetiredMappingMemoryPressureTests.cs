using System.Collections.Concurrent;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     MFTLib issue 1638: a growth reports the size of the mapping it retired to the garbage collector as memory pressure,
///     and the mapping's release takes the same size back once, whichever path releases it.
/// </summary>
[TestClass]
public sealed class RetiredMappingMemoryPressureTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    protected override bool SeedDocuments => false;

    public TestContext TestContext { get; set; } = null!;

    Task<WatchGrowthFixture> OpenAsync() =>
        WatchGrowthFixture.OpenAsync(CacheDirectoryPath, TreeRoot, UniqueVolumeSerial, store: CacheStore,
            directorySource: MemoryTree, cancellationToken: TestContext.CancellationToken);

    /// <summary>Opens an index, runs <paramref name="scenario" /> on it with its pressure recorded, and disposes it.</summary>
    async Task<(long Bytes, ConcurrentQueue<long> Pressure)> RunToDisposalAsync(
        Func<WatchGrowthFixture, ConcurrentQueue<long>, Task> scenario)
    {
        await using var fixture = await OpenAsync();
        var bytes = fixture.Block.Length;
        var pressure = RecordPressure(fixture);
        await scenario(fixture, pressure);
        return (bytes, pressure);
    }

    /// <summary>Records what the current mapping's release state adds and, negated, what it removes.</summary>
    static ConcurrentQueue<long> RecordPressure(WatchGrowthFixture fixture)
    {
        var pressure = new ConcurrentQueue<long>();
        var hooks = fixture.CurrentRelease().Hooks;
        hooks._addMemoryPressure = pressure.Enqueue;
        hooks._removeMemoryPressure = bytes => pressure.Enqueue(-bytes);
        return pressure;
    }

    [TestMethod]
    public async Task ARetiredMappingTheFinalizerReleases_AddsItsSizeAndRemovesItOnce()
    {
        var (bytes, pressure) = await RunToDisposalAsync(async (fixture, recorded) =>
        {
            await fixture.GrowAsync();
            Finalization.CollectAndFinalize();
            Assert.HasCount(2, recorded, "the finalizer released the mapping before the disposal");
        });

        CollectionAssert.AreEqual(new[] { bytes, -bytes }, pressure);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "disposal")]
    [DataRow(true, DisplayName = "disposal after a rescan retired the lineage")]
    public async Task ARetiredMappingTheDisposalReleases_RemovesItsSizeOnce(bool rescans)
    {
        // What it holds, no collection can release before the disposal does.
        var held = new List<object>();
        var (bytes, pressure) = await RunToDisposalAsync(async (fixture, recorded) =>
        {
            held.Add(fixture.RootBlock.Mapped.Current);
            await fixture.GrowAsync();
            if (rescans)
            {
                await fixture.Index.RescanAsync(TestContext.CancellationToken);
            }

            Assert.HasCount(1, recorded, "nothing released the mapping before the disposal");
        });
        Assert.HasCount(1, held);
        held.Clear();
        Finalization.CollectAndFinalize();

        CollectionAssert.AreEqual(new[] { bytes, -bytes }, pressure);
    }

    [TestMethod]
    public async Task ARetiredMappingReleasedAfterARescan_RemovesItsSizeOnceWhileTheIndexStaysOpen()
    {
        await using var fixture = await OpenAsync();
        var bytes = fixture.Block.Length;
        var pressure = RecordPressure(fixture);
        await fixture.GrowAsync();
        await fixture.Index.RescanAsync(TestContext.CancellationToken);

        Finalization.CollectAndFinalize();

        CollectionAssert.AreEqual(new[] { bytes, -bytes }, pressure);
    }

    [TestMethod]
    public async Task AMappingNoGrowthRetired_ReportsNothing()
    {
        var (_, pressure) = await RunToDisposalAsync(async (fixture, _) =>
        {
            await fixture.ApplyAsync(5000, WatchGrowthFixture.Create(10, "fits.txt", 4100));
            await fixture.Index.RescanAsync(TestContext.CancellationToken);
        });

        Assert.IsEmpty(pressure);
    }

    /// <summary>
    ///     Adding the pressure can itself start the collection that releases the mapping. The size is taken back all the same,
    ///     and it is added with the write gate free, so that collection holds up no journal batch.
    /// </summary>
    [TestMethod]
    public async Task AReleaseWhileThePressureIsAdded_StillBalances()
    {
        await using var fixture = await OpenAsync();
        var bytes = fixture.Block.Length;
        var index = fixture.Index;
        var release = fixture.CurrentRelease();
        var pressure = RecordPressure(fixture);
        var gateWasFree = false;
        release.Hooks._addMemoryPressure = added =>
        {
            pressure.Enqueue(added);
            gateWasFree = TakeAndReturnTheWriteGateAsync(index).IsCompletedSuccessfully;
            release.ReleaseUnborrowed();
        };

        await fixture.GrowAsync();

        Assert.IsTrue(release.IsReleaseComplete);
        Assert.IsTrue(gateWasFree, "the pressure was added under the write gate");
        CollectionAssert.AreEqual(new[] { bytes, -bytes }, pressure);
    }
    /// <summary>Completes at once only when the gate is free; a wait that started always hands the gate back.</summary>
    static async Task TakeAndReturnTheWriteGateAsync(FileIndex index)
    {
        await index.WaitForRootWriteGateForTest(CancellationToken.None);
        index.ReleaseRootWriteGateForTest();
    }
}
