using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.WatchGrowthFixture;

namespace MFTLib.Tests.Index;

/// <summary>
///     MFTLib issue 953, a canonical watch growth whose file operations fail (docs/watch-lifetime.md, "Growth", steps 3
///     and 6). A second rename that fails moves the renamed-aside file back and skips the refused record, which keeps the
///     old block published; a restore that fails too leaves no canonical file, so the next open cold-scans and sweeps the
///     sibling. A background flush that fails is reported, never thrown.
/// </summary>
[TestClass]
public sealed class FileIndexWatchGrowthStoreFailureTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    // The renames and the flush act on the real canonical block file.
    protected override bool UsesDiskCache => true;

    public TestContext TestContext { get; set; } = null!;

    protected override bool SeedDocuments => false;

    Task<WatchGrowthFixture> OpenAsync(BlockStore store) =>
        WatchGrowthFixture.OpenAsync(CacheDirectoryPath, TreeRoot, UniqueVolumeSerial, store: store,
            directorySource: MemoryTree, cancellationToken: TestContext.CancellationToken);

    static Exception? Failure(string kind, string message) => kind switch
    {
        "none" => null,
        nameof(IOException) => new IOException(message),
        _ => new UnauthorizedAccessException(message)
    };

    [TestMethod]
    [DataRow("none", DisplayName = "the restore puts the old file back")]
    [DataRow(nameof(IOException), DisplayName = "the restore fails with an I/O error")]
    [DataRow(nameof(UnauthorizedAccessException), DisplayName = "the restore fails with an access error")]
    public async Task ASecondRenameThatFails_SkipsTheRecordAndKeepsTheOldBlockPublished(string restoreFailure)
    {
        var store = new FaultingBlockStore(CacheStore);
        var canonicalPath = await GrowWithAFailedSecondRenameAsync(store, restoreFailure);
        if (restoreFailure == "none")
        {
            Assert.IsTrue(CacheStore.Exists(canonicalPath), "the renamed-aside file is back under the canonical name");
            Assert.IsEmpty(CacheFiles("*.retired-*"));
            return;
        }

        Assert.IsFalse(CacheStore.Exists(canonicalPath), "the failed restore leaves no canonical file");
        Assert.HasCount(1, CacheFiles("*.retired-*"));
        await using var reopened = await OpenAsync(CacheStore);
        Assert.AreEqual(BlockOrigin.ProducedByScan, reopened.Index.Status.Block!.Origin,
            "with no canonical file the next open follows its cache mode and scans");
        Assert.IsEmpty(CacheFiles("*.retired-*"), "the next owner sweeps the renamed-aside sibling");
    }

    /// <summary>
    ///     Opens over <paramref name="store" />, makes the growth's second rename fail and its restore fail with
    ///     <paramref name="restoreFailure" />, applies a batch whose middle record needs the growth, asserts what the
    ///     batch did, and disposes the index so its owner lock is free. Returns the canonical path.
    /// </summary>
    async Task<string> GrowWithAFailedSecondRenameAsync(FaultingBlockStore store, string restoreFailure)
    {
        await using var fixture = await OpenAsync(store);
        var canonicalPath = fixture.CanonicalPath;
        store.FailMove = (source, destination) => destination != canonicalPath
            ? null
            : source.Contains(".growing-", StringComparison.Ordinal)
                ? new IOException("the replacement could not take the canonical name")
                : Failure(restoreFailure, "the renamed-aside file could not be moved back");
        var before = fixture.Block;

        var changes = await fixture.ApplyAsync(5000, Create(10, "applied.txt", 4100), Create(100, "far.txt", 4200),
            Create(11, "after.txt", 4300));

        CollectionAssert.AreEqual(new[] { "applied.txt", "after.txt" }, changes.Select(change => change.Entry.Name).ToArray(),
            "the refused record is skipped whole and the batch continues");
        Assert.AreSame(before, fixture.Block, "the old block stays published");
        Assert.AreEqual(SmallCapacities, WatchGrowthPlan.CapacitiesOf(fixture.Block));
        Assert.IsTrue(fixture.Index.Status.Block!.IsCapacityExhausted);
        Assert.AreEqual(5000L, fixture.Block.Header.UsnNextUsn);
        Assert.IsEmpty(fixture.GrowthLines);
        StringAssert.EndsWith(fixture.DiagnosticsLines.Single(line => line.StartsWith("Skipped", StringComparison.Ordinal)),
            "the block could not grow: the replacement could not take the canonical name",
            "the rename's error is the cause; a failed restore is swallowed");
        Assert.IsEmpty(CacheFiles("*.growing-*"), "the unrenamed replacement is deleted");
        Assert.IsNotNull(fixture.Index.Find(Path.Combine(TreeRoot, "after.txt"), TestContext.CancellationToken));
        return canonicalPath;
    }

    [TestMethod]
    [DataRow(false, DisplayName = "the view flush fails")]
    [DataRow(true, DisplayName = "the file flush fails")]
    public async Task AGrowthWhoseBackgroundFlushFails_ReportsTheFailureAndKeepsTheGrownBlock(bool atTheFile)
    {
        await using var fixture = await OpenAsync(CacheStore);
        var index = fixture.Index;
        index.Hooks.WatchGrowthStepReached = (step, _) =>
        {
            if (step == FileIndex.WatchGrowthStep.Published)
            {
                var replacement = index.CurrentBlock!.Block;
                if (atTheFile)
                {
                    replacement.Hooks._flushFile = () => throw new UnauthorizedAccessException("the device refused the flush");
                    return;
                }

                // ERROR_ACCESS_DENIED from FlushViewOfFile on Windows, EIO from msync elsewhere.
                replacement.Hooks._flushViewRange = (_, _) => 5;
                replacement.Hooks._synchronizeViewRange = (_, _, _) => 5;
            }
        };

        var changes = await fixture.ApplyAsync(5000, Create(100, "far.txt", 4200));
        await fixture.Index.GrowthFlushForTest().WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual("far.txt", changes.Single().Entry.Name);
        Assert.HasCount(1, fixture.GrowthLines);
        Assert.IsFalse(fixture.Block.Header.IsComplete);
        Assert.AreEqual(fixture.CanonicalPath, fixture.Block.Path);
        StringAssert.StartsWith(
            fixture.DiagnosticsLines.Single(line => line.StartsWith("Could not flush", StringComparison.Ordinal)),
            $"Could not flush grown block file '{fixture.CanonicalPath}': ");
    }
}
