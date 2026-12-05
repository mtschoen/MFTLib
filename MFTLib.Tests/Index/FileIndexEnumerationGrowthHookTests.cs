using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>The growth case that observes every directory read through EnumerationWalkLimit's process-wide hooks.</summary>
[TestClass]
[DoNotParallelize]
public sealed class FileIndexEnumerationGrowthHookTests : FileIndexEnumerationGrowthTestBase
{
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
}
