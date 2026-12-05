using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A root's published-block facts and its last scan failure are stored apart, so a ready root carries a
///     later scan's failure beside the block it keeps, and only the next publication clears that failure.
/// </summary>
[TestClass]
public sealed class FileIndexReadyRootFailureTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReadyRoot_CarriesALaterScanFailure_BesideTheBlockItKeeps(bool mftUnavailable)
    {
        using var harness = new WatchHarness('T');
        var index = harness.IndexFor('T');
        var ready = harness.RootFor('T');
        Assert.AreEqual(RootState.Ready, ready.State);
        Assert.IsNull(ready.Failure);
        var kept = index.RootEntry(Token).RootBlock;
        Exception producerFailure = mftUnavailable
            ? new MftUnavailableException(MftUnavailableReason.ElevationDeclined, "elevation was declined")
            : new IOException("rescan producer failed");
        harness.FailNextProduction('T', producerFailure);

        var rescan = await RootResultAssertions.FailureAsync<InvalidOperationException>(() => index.RescanAsync(Token));

        Assert.AreSame(producerFailure, rescan.InnerException);
        var failed = harness.RootFor('T');
        Assert.AreEqual(RootState.Ready, failed.State);
        Assert.AreSame(kept, index.RootEntry(Token).RootBlock);
        Assert.AreEqual(mftUnavailable ? RootFailureKind.MftUnavailable : RootFailureKind.ProducerFailed, failed.Failure?.Kind);
        Assert.AreEqual(producerFailure.Message, failed.Failure?.Message);
        Assert.AreEqual(mftUnavailable ? MftUnavailableReason.ElevationDeclined : null, failed.MftUnavailable);
        Assert.AreEqual(ready.Block!.Origin, failed.Block!.Origin);
        Assert.AreEqual(ready.Block.CacheLocation, failed.Block.CacheLocation);
        Assert.AreEqual(ready.Block.SkippedRecordCount, failed.Block.SkippedRecordCount);
        Assert.AreEqual(ready.Block.Generation, failed.Block.Generation);

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.RescanAsync(Token)).Outcome);

        var rescanned = harness.RootFor('T');
        Assert.AreEqual(RootState.Ready, rescanned.State);
        Assert.IsNull(rescanned.Failure);
        Assert.IsNull(rescanned.MftUnavailable);
        Assert.AreEqual(BlockOrigin.ProducedByScan, rescanned.Block!.Origin);
    }
}
