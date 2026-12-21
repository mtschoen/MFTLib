using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A rescan clears a root failure kind once the root scans again, and keeps a producer failure as
///     ProducerFailed.
/// </summary>
public sealed partial class FileIndexProducerSelectionTests
{
    [TestMethod]
    public async Task RescanAsync_CacheDeclinedRoot_ScansItAndClearsTheFailureKind()
    {
        var invocationCount = 0;
        Task<MftBlockProduceResult> Producer(MftBlockProduceRequest request, CancellationToken _)
        {
            invocationCount++;
            return Task.FromResult(new MftBlockProduceResult(SeededBlocks.Build(request, journalIdentifier: 7, nextUsn: 4096, moment: FixedMoment), 0));
        }

        await using var index = await FileIndex.OpenAsync(Fixture.WithTree(new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            MftSource = new MftIndexSource(Producer),
            CacheMode = CacheMode.ExistingOnly
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, 0x0BADF00D))), TestContext.CancellationToken);
        Assert.AreEqual(0, invocationCount, "a cache-only open must never attempt a scan");
        Assert.AreEqual(RootState.Failed, index.Status.State);
        Assert.AreEqual(RootFailureKind.CacheDeclined, index.Status.Failure?.Kind);

        await index.RescanAsync(TestContext.CancellationToken);

        Assert.AreEqual(1, invocationCount);
        var status = index.Status;
        Assert.AreEqual(RootState.Ready, status.State);
        Assert.IsNull(status.Failure);
        Assert.IsNull(status.Failure);
        Assert.AreEqual(BlockOrigin.ProducedByScan, status.Block!.Origin);
        Assert.AreEqual(ProducerKind.Mft, index.HeaderOf().ProducerKind);
        Assert.IsFalse(status.Watch.IsSupported, "the source offers no watch source");
        Assert.AreEqual(4096L, index.RootEntry(TestContext.CancellationToken).RootBlock.Block.Header.UsnNextUsn);
    }

    [TestMethod]
    public async Task RescanAsync_CacheDeclinedRootWhoseScanFails_StaysFailedAsProducerFailed()
    {
        await using var index = await FileIndex.OpenAsync(Fixture.WithTree(new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            MftSource = new MftIndexSource((_, _) => throw new UnauthorizedAccessException("elevation declined")),
            CacheMode = CacheMode.ExistingOnly
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, 0x0BADF00D))), TestContext.CancellationToken);
        Assert.AreEqual(RootFailureKind.CacheDeclined, index.Status.Failure?.Kind);

        await RootResultAssertions.FailureAsync<InvalidOperationException>(
            () => index.RescanAsync(TestContext.CancellationToken));

        var status = index.Status;
        Assert.AreEqual(RootState.Failed, status.State);
        Assert.AreEqual(RootFailureKind.ProducerFailed, status.Failure?.Kind);
        Assert.AreEqual("elevation declined", status.Failure?.Message);
    }

    [TestMethod]
    public async Task RescanAsync_ProducerFailedRoot_ScansItAndClearsTheFailureKind()
    {
        var invocationCount = 0;
        Task<MftBlockProduceResult> Producer(MftBlockProduceRequest request, CancellationToken _)
        {
            if (++invocationCount == 1)
            {
                throw new UnauthorizedAccessException("elevation declined");
            }

            return Task.FromResult(new MftBlockProduceResult(SeededBlocks.Build(request, journalIdentifier: 7, nextUsn: 4096, moment: FixedMoment), 0));
        }

        await using var index = await FileIndex.OpenAsync(Fixture.WithTree(new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            MftSource = new MftIndexSource(Producer)
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), TreeRoot, 0x0BADF00D))), TestContext.CancellationToken);
        Assert.AreEqual(RootState.Failed, index.Status.State);
        Assert.AreEqual(RootFailureKind.ProducerFailed, index.Status.Failure?.Kind);

        await index.RescanAsync(TestContext.CancellationToken);

        Assert.AreEqual(2, invocationCount);
        var status = index.Status;
        Assert.AreEqual(RootState.Ready, status.State);
        Assert.IsNull(status.Failure);
        Assert.IsNull(status.Failure);
        Assert.AreEqual(BlockOrigin.ProducedByScan, status.Block!.Origin);
    }
}
