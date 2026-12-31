using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.LinkBlocks;

namespace MFTLib.Tests.Index;

/// <summary>A seeded random sequence of link changes and growths, checked against a set of names per file.</summary>
[TestClass]
public sealed class LinkRegionModelTests
{
    const uint BucketStride = 1024;
    const uint Files = 2 * BucketStride + 20;

    readonly record struct Name(uint Folder, string Text);

    [TestMethod]
    [DataRow(1)]
    [DataRow(20261231)]
    [DataRow(777)]
    public void RandomAddsAndRemoves_MatchTheModel(int seed)
    {
        var random = new Random(seed);
        // Few files in three groups that share buckets, so chains hold several files and grow long.
        var records = Enumerable.Range(0, 18).Select(index => FirstFile + (uint)(index % 6) + (uint)(index / 6) * BucketStride).ToArray();
        var model = records.ToDictionary(record => record, record => new HashSet<Name> { new(FolderA, $"file-{record}") });
        var block = Create(Files, linkCapacity: 8);
        try
        {
            for (var step = 0; step < 3000; step++)
            {
                var record = records[random.Next(records.Length)];
                var name = random.Next(8) == 0
                    ? new Name(FolderA, $"file-{record}")
                    : new Name(random.Next(2) == 0 ? FolderA : FolderB, $"link-{random.Next(12)}");
                block = Toggle(block, model, record, name);
                if (step % 100 == 0)
                {
                    AssertMatches(block, model);
                }
            }

            AssertMatches(block, model);
        }
        finally
        {
            block.Dispose();
        }
    }

    // Removes the name when the file has it and adds it when it does not, as the journal rules will.
    static BlockFile Toggle(BlockFile block, Dictionary<uint, HashSet<Name>> model, uint record, Name name)
    {
        var writer = new BlockWriter(block);
        var exists = writer.TryFindFileRow(record, name.Folder, name.Text, out var row);
        Assert.AreEqual(model[record].Contains(name), exists);
        if (exists)
        {
            Accept(writer.MarkTombstone(row));
            model[record].Remove(name);
            return block;
        }

        model[record].Add(name);
        var columns = FileColumns with { ParentRow = name.Folder };
        if (writer.TryAddLinkRow(record, name.Text, columns, out _) is var refusal && refusal != WriteRefusal.None)
        {
            Assert.AreEqual(WriteRefusal.Links, refusal);
            block = Grow(block);
            Accept(new BlockWriter(block).TryAddLinkRow(record, name.Text, columns, out _));
        }

        return block;
    }

    static BlockFile Grow(BlockFile source)
    {
        using var references = NameReferences.Count(source);
        var plan = WatchGrowthPlan.Plan(WatchGrowthPlan.CapacitiesOf(source), source.RowCount, WriteRefusal.Links, 0,
            references.Usage);
        var target = TestBlocks.Create(producer: ProducerKind.Mft, slotCapacity: plan.Capacities.SlotCapacity,
            namePoolCapacity: plan.Capacities.NamePoolCapacity, rootRow: Root, linkCapacity: plan.Capacities.LinkCapacity);
        BlockCopier.CopyCompacting(source, target, references, CancellationToken.None);
        source.Dispose();
        return target;
    }

    static void AssertMatches(BlockFile block, Dictionary<uint, HashSet<Name>> model)
    {
        AssertSound(block);
        var writer = new BlockWriter(block);
        foreach (var (record, names) in model)
        {
            var rows = writer.LinksOf(record);
            Assert.AreEqual(rows.Count != 0, block.IsFlagged(record));
            if (block.RowAt(record).IsLive)
            {
                rows.Add(record);
            }

            CollectionAssert.AreEquivalent(names.ToList(),
                rows.Select(row => new Name(block.RowAt(row).ParentRow, block.NameOf(row))).ToList());
        }

        var untouched = Files - (uint)model.Count + 3;
        Assert.AreEqual(untouched + (uint)model.Values.Sum(names => names.Count),
            BlockHeader.ReadLiveCounts(in block.Header).LiveRowCount);
    }
}
