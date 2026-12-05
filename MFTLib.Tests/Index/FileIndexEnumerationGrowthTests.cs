using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>An enumeration scan grows its block while the walk continues, until the whole tree fits.</summary>
[TestClass]
[DoNotParallelize]
public sealed class FileIndexEnumerationGrowthTests : IndexTreeTestBase
{
    /// <summary>
    ///     The root holds sibling directories, so the first plan is the 4096-row minimum: 69,632 slots, whose name pool
    ///     of 1,671,168 bytes (about 1.59 MiB) holds about 3,330 names of 496 to 502 bytes each before it is exhausted,
    ///     while its row capacity easily holds 3500 files.
    /// </summary>
    const int FileCount = 3500;

    protected override bool SeedDocuments => false;

    [TestInitialize]
    public void Initialize()
    {
        var crowded1 = Path.Combine(TreeRoot, "crowded1");
        var crowded2 = Path.Combine(TreeRoot, "crowded2");
        Directory.CreateDirectory(crowded1);
        Directory.CreateDirectory(crowded2);
        // One non-ASCII character stores each name as UTF-16 (about 500 pool bytes) while staying within 255 UTF-16 units
        // and 255 UTF-8 bytes, the Windows and Linux name limits.
        var padding = ((char)0xE9).ToString() + new string('n', 246);
        Parallel.For(0, FileCount, number =>
        {
            var targetDir = number % 2 == 0 ? crowded1 : crowded2;
            File.WriteAllBytes(Path.Combine(targetDir, $"{padding}{number}"), []);
        });
    }

    [TestMethod]
    public async Task Open_ATreeBeyondTheFirstCapacityPlanProducesACompleteBlockReadingEachDirectoryOnce()
    {
        var observation = new EnumerationReadObservation();
        EnumerationWalkLimit.Hooks._directoryEntered = observation.Enter;
        EnumerationWalkLimit.Hooks._directoryExited = observation.Exit;
        try
        {
            var diagnostics = new List<string>();
            var options = Fixture.Options() with { Diagnostics = diagnostics.Add };
            var firstPlan = BlockLayout.PlanCapacities(EnumerationProducer.EstimateRowCount(TreeRoot), default);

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
            var expectedFiles = Directory.GetFiles(Path.Combine(TreeRoot, "crowded1"))
                .Concat(Directory.GetFiles(Path.Combine(TreeRoot, "crowded2")))
                .ToArray();
            foreach (var entry in index.Search(new SearchQuery(null, IsDirectory: false), TestContext.CancellationToken))
            {
                Assert.IsTrue(NamePool.TryFindOrdinal(index.CurrentBlock!.Block, entry.Name, out var nameId));
                Assert.AreEqual(entry.Name, NamePool.Read(index.CurrentBlock.Block, nameId).ToString());
            }
            Assert.AreSequenceEqual(
                expectedFiles, [.. index.Search(new SearchQuery(null, IsDirectory: false), TestContext.CancellationToken).Select(entry => entry.Path)], SequenceOrder.InAnyOrder);
            Assert.Contains(line => line.Contains(Fixture.CacheDirectory) &&
                                                  line.Contains("capacity", StringComparison.OrdinalIgnoreCase), diagnostics);
            Assert.Contains(line => line.Contains(
                $"{block.SlotCapacity} slots, {block.NameEntryCapacity} name entries and {block.NamePoolCapacity} name-pool bytes",
                StringComparison.Ordinal), diagnostics);
            Assert.AreEqual(Path.GetFileName(block.Path), Path.GetFileName(Directory.GetFiles(Fixture.CacheDirectory).Single(
                path => !path.EndsWith(".lock", StringComparison.Ordinal))));
            Assert.IsEmpty(Directory.GetFiles(Fixture.CacheDirectory, "*.growing-*"));
        }
        finally
        {
            EnumerationWalkLimit.Hooks.ResetToDefaults();
        }
    }

    [TestMethod]
    public async Task Open_WithTheCacheDisabled_GrowsAPrivateBlockAndLeavesNoSiblingFile()
    {
        var diagnostics = new List<string>();
        var options = Fixture.Options() with { Diagnostics = diagnostics.Add, CacheMode = CacheMode.Disabled };

        await using var index = await FileIndex.OpenAsync(options, CancellationToken.None);

        Assert.Contains(line => line.Contains("capacity exhausted", StringComparison.OrdinalIgnoreCase), diagnostics);
        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.IsFalse(index.Status.Block!.IsCapacityExhausted);
        Assert.AreEqual((uint)FileCount + 3, index.Status.Block!.LiveRowCount);
        Assert.IsNull(NamePoolIntegrity.Check(index.CurrentBlock!.Block));
        Assert.DoesNotContain(".growing-", index.CurrentBlock.Block.Path, StringComparison.Ordinal);
    }

    public TestContext TestContext { get; set; } = null!;
}
