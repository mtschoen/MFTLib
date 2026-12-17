using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     An enumeration scan grows its block while the walk continues, until the whole tree fits. Both cases read one
///     crowded tree, held in memory and built once for the class because the walk never writes to it; each case owns its cache directory.
///     The class is serial because one case observes every directory read through EnumerationWalkLimit's process-wide
///     hooks.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class FileIndexEnumerationGrowthTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    // Delete-on-close grown blocks keep a directory entry on Windows only.
    protected override bool UsesDiskCache => true;

    /// <summary>
    ///     The root holds sibling directories, so the first plan is the 4096-row minimum: 69,632 slots, whose name pool
    ///     of 1,671,168 bytes (about 1.59 MiB) holds about 3,330 names of 496 to 502 bytes each before it is exhausted,
    ///     while its row capacity easily holds 3500 files.
    /// </summary>
    const int FileCount = 3500;

    // One non-ASCII character stores each name as UTF-16 (about 500 pool bytes) while staying within 255 UTF-16 units
    // and 255 UTF-8 bytes, the Windows and Linux name limits.
    static readonly string NamePadding = ((char)0xE9).ToString() + new string('n', 246);

    static MemoryDirectoryTree? _crowdedTree;

    static string CrowdedTreeRoot => _crowdedTree!.RootPath;

    protected override bool SeedDocuments => false;

    public TestContext TestContext { get; set; } = null!;

    [ClassInitialize]
    public static void BuildCrowdedTree(TestContext context)
    {
        _crowdedTree = MemoryDirectoryTree.CreateUnique();
        var crowded1 = Path.Combine(CrowdedTreeRoot, "crowded1");
        var crowded2 = Path.Combine(CrowdedTreeRoot, "crowded2");
        _crowdedTree.AddDirectory(crowded1);
        _crowdedTree.AddDirectory(crowded2);
        for (var number = 0; number < FileCount; number++)
        {
            var targetDir = number % 2 == 0 ? crowded1 : crowded2;
            _crowdedTree.AddFile(Path.Combine(targetDir, $"{NamePadding}{number}"));
        }
    }

    FileIndexOptions CrowdedTreeOptions(List<string> diagnostics) => SyntheticVolumeFacts.Apply(new FileIndexOptions
    {
        Root = new VolumeKey('T'),
        Producer = ProducerSelection.WalkOnly,
        CacheDirectory = CacheDirectoryPath,
        BlockStore = CacheStore,
        Diagnostics = diagnostics.Add,
        DirectorySource = _crowdedTree
    }, 0x0BADF00D, volume: new VolumeKey('T'), volumeRootDirectory: CrowdedTreeRoot);

    [TestMethod]
    public async Task Open_WithTheCacheDisabled_GrowsAPrivateBlockAndLeavesNoSiblingFile()
    {
        var diagnostics = new List<string>();
        var options = CrowdedTreeOptions(diagnostics) with { CacheMode = CacheMode.Disabled };

        await using var index = await FileIndex.OpenAsync(options, CancellationToken.None);

        Assert.Contains(line => line.Contains("capacity exhausted", StringComparison.OrdinalIgnoreCase), diagnostics);
        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.IsFalse(index.Status.Block!.IsCapacityExhausted);
        Assert.AreEqual((uint)FileCount + 3, index.Status.Block!.LiveRowCount);
        Assert.IsNull(NamePoolIntegrity.Check(index.CurrentBlock!.Block));
        Assert.DoesNotContain(".growing-", index.CurrentBlock.Block.Path, StringComparison.Ordinal);
        Assert.AreEqual(OperatingSystem.IsWindows(), File.Exists(index.CurrentBlock.Block.Path),
            "Windows keeps a delete-on-close grown block's directory entry while it is open; other platforms unlink it at creation");
    }

    /// <summary>
    ///     A canonical growth whose deletion of the exhausted block, or rename of the replacement into its place, fails:
    ///     the scan fails with the store's error, and neither the replacement nor a partial canonical block is left.
    /// </summary>
    [TestMethod]
    [DataRow(true, DisplayName = "deleting the exhausted block fails")]
    [DataRow(false, DisplayName = "renaming the replacement into place fails")]
    public async Task Open_AGrowthWhoseFileOperationFails_FailsTheRootAndLeavesNoBlockFile(bool deleteFails)
    {
        var diagnostics = new List<string>();
        var store = new FaultingBlockStore(CacheStore);
        var failure = new IOException("the cache volume refused the growth");
        var failed = 0;
        bool FailOnce(string path) =>
            path.EndsWith(".mlix", StringComparison.Ordinal) && Interlocked.Exchange(ref failed, 1) == 0;
        if (deleteFails)
        {
            store.FailDelete = path => FailOnce(path) ? failure : null;
        }
        else
        {
            store.FailMove = (_, destination) => FailOnce(destination) ? failure : null;
        }

        await using var index = await FileIndex.OpenAsync(CrowdedTreeOptions(diagnostics) with { BlockStore = store },
            CancellationToken.None);

        Assert.AreEqual(1, failed, "the growth reached the failing file operation");
        Assert.AreEqual(RootState.Failed, index.Status.State);
        StringAssert.Contains(index.Status.Failure!.Message, failure.Message);
        Assert.IsNull(index.CurrentBlock);
        Assert.IsEmpty(CacheFiles().Where(path => !path.EndsWith(".lock", StringComparison.Ordinal)),
            "the replacement and the partial canonical block are both gone");
    }

    [TestMethod]
    public async Task Open_ATreeBeyondTheFirstCapacityPlanProducesACompleteBlockReadingEachDirectoryOnce()
    {
        var observation = new EnumerationReadObservation(TestContext.CancellationToken);
        EnumerationWalkLimit.Hooks._directoryEntered = observation.Enter;
        EnumerationWalkLimit.Hooks._directoryExited = observation.Exit;
        try
        {
            var diagnostics = new List<string>();
            var options = CrowdedTreeOptions(diagnostics);
            var firstPlan = BlockLayout.PlanCapacities(EnumerationProducer.EstimateRowCount(CrowdedTreeRoot, _crowdedTree!), default);

            await using var index = await FileIndex.OpenAsync(options, CancellationToken.None);
            Assert.Contains(line => line.Contains("capacity exhausted", StringComparison.OrdinalIgnoreCase), diagnostics);
            Assert.IsTrue(observation.Visits.Values.All(visits => visits == 1),
                "Growing the block must not read any directory a second time.");
            Assert.AreEqual(RootState.Ready, index.Status.State);
            Assert.IsFalse(index.Status.Block!.IsCapacityExhausted);
            Assert.AreEqual((uint)FileCount + 3, index.Status.Block!.LiveRowCount);
            var block = index.CurrentBlock!.Block;
            Assert.AreEqual(firstPlan.SlotCapacity, block.SlotCapacity);
            Assert.AreEqual(firstPlan.NameEntryCapacity, block.NameEntryCapacity);
            Assert.IsGreaterThanOrEqualTo(2 * firstPlan.NamePoolCapacity, block.NamePoolCapacity);
            Assert.IsNull(NamePoolIntegrity.Check(block));
            var expectedFiles = Enumerable.Range(0, FileCount)
                .Select(number => Path.Combine(CrowdedTreeRoot, number % 2 == 0 ? "crowded1" : "crowded2", $"{NamePadding}{number}"))
                .ToArray();
            foreach (var entry in index.Search(new SearchQuery(null) { IsDirectory = false }, TestContext.CancellationToken))
            {
                Assert.IsTrue(NamePool.TryFindOrdinal(index.CurrentBlock!.Block, entry.Name, TestContext.CancellationToken, out var nameId));
                Assert.AreEqual(entry.Name, NamePool.Read(index.CurrentBlock.Block, nameId).ToString());
            }
            Assert.AreSequenceEqual(
                expectedFiles, [.. index.Search(new SearchQuery(null) { IsDirectory = false }, TestContext.CancellationToken).Select(entry => entry.Path)], SequenceOrder.InAnyOrder);
            Assert.Contains(line => line.Contains(CacheDirectoryPath) &&
                                                  line.Contains("capacity", StringComparison.OrdinalIgnoreCase), diagnostics);
            Assert.Contains(line => line.Contains(
                $"{block.SlotCapacity} slots, {block.NameEntryCapacity} name entries and {block.NamePoolCapacity} name-pool bytes",
                StringComparison.Ordinal), diagnostics);
            Assert.AreEqual(Path.GetFileName(block.Path), Path.GetFileName(CacheFiles().Single(
                path => !path.EndsWith(".lock", StringComparison.Ordinal))));
            Assert.IsEmpty(CacheFiles("*.growing-*"));
        }
        finally
        {
            EnumerationWalkLimit.Hooks.ResetToDefaults();
        }
    }
}
