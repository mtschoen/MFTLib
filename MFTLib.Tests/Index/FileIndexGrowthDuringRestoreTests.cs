using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.WatchGrowthFixture;

namespace MFTLib.Tests.Index;

/// <summary>A watch growth against a failed rescan that is putting the renamed-aside cache file back.</summary>
[TestClass]
public sealed class FileIndexGrowthDuringRestoreTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;
    protected override bool SeedDocuments => false;

    public TestContext TestContext { get; set; } = null!;

    /// <summary>
    ///     Interleaving: a failed rescan is inside the move that restores the canonical file when a batch needs a
    ///     growth. The batch parks and grows only once the file is back. The apply starts on the restoring thread with
    ///     the write gate free, so a growth the production marker did not stop would run before the call returns.
    /// </summary>
    [TestMethod]
    public async Task ABatchThatNeedsAGrowthWhileTheCanonicalFileIsRestored_ParksUntilTheFileIsBack()
    {
        var store = new FaultingBlockStore(CacheStore);
        await using var fixture = await OpenAsync(CacheDirectoryPath, TreeRoot, UniqueVolumeSerial,
            beforeProduce: _ => throw new IOException("the rescan failed"), store: store, directorySource: MemoryTree,
            cancellationToken: TestContext.CancellationToken);
        var before = fixture.RootBlock;
        var index = fixture.Index;
        var canonicalPath = fixture.CanonicalPath;
        var steps = new List<FileIndex.WatchGrowthStep>();
        index.Hooks.WatchGrowthStepReached = (step, _) =>
        {
            lock (steps)
            {
                steps.Add(step);
            }
        };
        Task<IReadOnlyList<FileChange>>? applying = null;
        var parkedDuringRestore = false;
        FileIndex.WatchGrowthStep[] stepsDuringRestore = [];
        store.FailMove = (source, destination) =>
        {
            if (applying is null && destination == canonicalPath &&
                source.Contains(".retired-", StringComparison.Ordinal))
            {
                applying = index.ApplyJournalEntriesAsync(Volume, [Create(100, "far.txt", 4200)],
                    new UsnJournalCursor(JournalIdentifier, 5000));
                parkedDuringRestore = !applying.IsCompleted;
                lock (steps)
                {
                    stepsDuringRestore = [.. steps];
                }
            }

            return null;
        };

        var rescan = await index.RescanAsync(TestContext.CancellationToken);

        Assert.AreEqual(RootOperationOutcome.Failed, rescan.Outcome);
        Assert.IsNotNull(applying, "the failed rescan restored the canonical file");
        Assert.IsEmpty(stepsDuringRestore, "no growth step runs before the canonical file is back");
        Assert.IsTrue(parkedDuringRestore, "the batch parked behind the restore");
        var changes = await applying.WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual("far.txt", changes.Single().Entry.Name);
        Assert.HasCount(1, fixture.GrowthLines);
        Assert.AreSame(before, fixture.RootBlock);
        Assert.AreEqual(canonicalPath, fixture.Block.Path);
        Assert.IsTrue(store.Exists(canonicalPath));
    }
}
