using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>The watch case whose checkpoint fixture installs the process-wide journal override.</summary>
[TestClass]
[DoNotParallelize]
public sealed class FileIndexPerRootWatchJournalTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task CacheOnlyUnresumable_StartReportsFailedResultWithRescanMessage()
    {
        using var fixture = new CheckpointLossFixture(seedDocuments: false);
        var source = new ScriptedWatchSource();
        await using var index = await fixture.OpenAdoptingAnUnresumableBlockAsync(source, Token);

        var failure = await RootResultAssertions.FailureAsync<InvalidOperationException>(() => index.StartWatchingAsync(Token));

        Assert.Contains("FileIndex.RescanAsync", failure.Message);
        var root = index.Status;
        Assert.AreEqual(failure.Message, root.Watch.FailureMessage);
        Assert.AreEqual(WatchState.Faulted, root.Watch.State);
        Assert.IsEmpty(source.Starts, "the source is never asked to start the root");
    }
}
