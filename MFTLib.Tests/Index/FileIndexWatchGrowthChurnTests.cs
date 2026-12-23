using System.Globalization;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     MFTLib issue 1638: what one block lineage retains under sustained churn. A replaced mapping is released once a
///     collection finds no reader on it, so what a long watch retains does not follow its number of growths. Every
///     checkpoint is measured after a collection, and each test writes its checkpoint table to the test output. The run parameters <c>ChurnLiveFiles</c>, <c>ChurnChanges</c> and <c>ChurnCheckpointEvery</c>
///     raise the scale for a measurement, <c>ChurnDistinctSeedNames</c> makes the seed files repeat names and
///     <c>ChurnFiles</c> confines the churn to that many of them; the defaults keep the suite fast.
/// </summary>
[TestClass]
public sealed class FileIndexWatchGrowthChurnTests : IndexTreeTestBase
{
    const int DefaultLiveFiles = 2000;
    const long DefaultChanges = 300_000;

    /// <summary>Enough name changes for about thirty growths of the default block, far past the bound if they accumulated.</summary>
    const long SustainedChanges = 2_000_000;

    protected override bool UsesMemoryTree => true;

    protected override bool SeedDocuments => false;

    public TestContext TestContext { get; set; } = null!;

    long Parameter(string name, long fallback) =>
        TestContext.Properties.TryGetValue(name, out var value) && value is string text
            ? long.Parse(text, CultureInfo.InvariantCulture)
            : fallback;

    int LiveFiles => (int)Parameter("ChurnLiveFiles", DefaultLiveFiles);

    int DistinctSeedNames => (int)Parameter("ChurnDistinctSeedNames", LiveFiles);

    int ChurningFiles => (int)Parameter("ChurnFiles", LiveFiles);

    /// <summary>The volume plan a scan of this many records gets, so every region starts at its production size.</summary>
    BlockCapacities Capacities()
    {
        var capacities = BlockLayout.PlanCapacities((uint)LiveFiles + 16, default);
        // A scan that runs out of name entries retries with one per slot.
        return capacities.NameEntryCapacity > (uint)DistinctSeedNames
            ? capacities
            : capacities with { NameEntryCapacity = capacities.SlotCapacity };
    }

    async Task<IReadOnlyList<ChurnCheckpoint>> RunAsync(ChurnShape shape, long defaultChanges = DefaultChanges)
    {
        var liveFiles = LiveFiles;
        var changes = Parameter("ChurnChanges", defaultChanges);
        var every = Parameter("ChurnCheckpointEvery", changes / 10);
        var capacities = Capacities();
        await using var harness = await WatchChurnHarness.OpenAsync(CacheDirectoryPath, CacheStore, MemoryTree,
            TreeRoot, UniqueVolumeSerial, liveFiles, DistinctSeedNames, ChurningFiles,
            capacities, TestContext.CancellationToken);
        var initialBytes = harness.CurrentBlockBytes;

        var checkpoints = await harness.RunAsync(shape, changes, every, TestContext.CancellationToken);

        TestContext.WriteLine(FormattableString.Invariant(
            $"{shape}: {liveFiles} live files, initial block {initialBytes} bytes, {capacities}"));
        foreach (var checkpoint in checkpoints)
        {
            TestContext.WriteLine(FormattableString.Invariant(
                $"after {checkpoint.NameChanges} changes, refused by {checkpoint.Refusals}: {checkpoint}"));
        }

        return checkpoints;
    }

    [TestMethod]
    public async Task ModificationsAlone_NeverGrowTheBlock()
    {
        var last = (await RunAsync(ChurnShape.Modify))[^1];

        Assert.AreEqual(0, last.Growths);
        Assert.AreEqual(0L, last.RetiredBytes);
    }

    /// <summary>
    ///     With only new files arriving, every name is referenced and every growth enlarges at least one region: the
    ///     slots by a quarter or more, or a name or delta region by doubling. The capacities stay proportional to the row
    ///     count, so the growths are logarithmic in the changes.
    /// </summary>
    [TestMethod]
    public async Task CreateOnly_GrowsLogarithmically()
    {
        var checkpoints = await RunAsync(ChurnShape.Create);

        var initial = Capacities();
        foreach (var checkpoint in checkpoints)
        {
            var grown = checkpoint.Capacities;
            var enlargements = Steps(initial.SlotCapacity, grown.SlotCapacity, 1.25)
                               + Steps(initial.NameEntryCapacity, grown.NameEntryCapacity, 2)
                               + Steps(initial.NamePoolCapacity, grown.NamePoolCapacity, 2)
                               + Steps(initial.DeltaCapacity, grown.DeltaCapacity, 2);
            Assert.IsLessThanOrEqualTo(enlargements, checkpoint.Growths, checkpoint.ToString());
            AssertRetainsAFewBlocks(checkpoint);
        }
    }

    static void AssertRetainsAFewBlocks(ChurnCheckpoint checkpoint) =>
        Assert.IsLessThanOrEqualTo(8 * checkpoint.BlockBytes, checkpoint.RetiredBytes, checkpoint.ToString());

    /// <summary>How many multiplications by <paramref name="factor" /> take a capacity from one value to another.</summary>
    static int Steps(uint from, uint to, double factor) => (int)Math.Ceiling(Math.Log((double)to / from, factor));

    /// <summary>
    ///     Name churn over a steady file count stops enlarging the block, yet keeps growing it: each later growth is a
    ///     same-size copy, and nothing bounds how many there are. What they retain is bounded all the same, because a
    ///     replaced mapping that no reader holds goes with its renamed-aside file at the next collection.
    /// </summary>
    [TestMethod]
    [DataRow(ChurnShape.CreateThenDelete)]
    [DataRow(ChurnShape.RenameToNewNames)]
    [DataRow(ChurnShape.RenameBetweenTwoNames)]
    public async Task SteadyNameChurn_KeepsTheBlockSizeAndRetainsNoReplacedBlock(ChurnShape shape)
    {
        var checkpoints = await RunAsync(shape, SustainedChanges);

        var settled = checkpoints[checkpoints.Count / 2];
        var last = checkpoints[^1];
        Assert.AreEqual(settled.Capacities, last.Capacities, "the regions have stopped growing");
        Assert.IsGreaterThan(settled.Growths, last.Growths, "the block kept growing at the same size");
        foreach (var checkpoint in checkpoints)
        {
            AssertRetainsAFewBlocks(checkpoint);
        }

        Assert.AreEqual(0L, last.RetiredBytes, "no reader held a replaced mapping");
        Assert.AreEqual(0, last.RetiredFiles, "a released mapping's renamed-aside file is deleted");
    }
}
