using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NamePool = MFTLib.Tests.TestSupport.SyntheticNamePool;

namespace MFTLib.Tests.Index;

/// <summary>
///     Name chains and entries of a damaged block: the writer refuses to extend a corrupt bucket, exact and writer
///     lookups throw <see cref="InvalidDataException" /> and write a Diagnostics line when a candidate entry fails
///     its read-safety checks (while non-matching tags are still skipped and invalid chain links still end the walk),
///     and a compacting copy refuses to move a corrupt entry or a row past the copied names.
/// </summary>
[TestClass]
public sealed class NamePoolCorruptionTests
{
    const string CasingBase = "abcdefghijklmnop";
    static readonly DateTime ScanMoment = new(2026, 9, 2, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>The spelling of <see cref="CasingBase" /> with letter i upper-cased when bit i of the mask is set.</summary>
    static string Casing(int mask)
    {
        var characters = CasingBase.ToCharArray();
        for (var bit = 0; bit < 13; bit++)
        {
            if ((mask & (1 << bit)) != 0)
            {
                characters[bit] = char.ToUpperInvariant(characters[bit]);
            }
        }

        return new string(characters);
    }

    static (string First, string Second) FindSameBucketNames(uint bucketCount)
    {
        var seen = new Dictionary<ulong, string>();
        for (var index = 0; index < 200_000; index++)
        {
            var name = $"collision-{index}";
            var bucket = NamePool.Hash(name) & (bucketCount - 1);
            if (seen.TryGetValue(bucket, out var earlier))
            {
                return (earlier, name);
            }

            seen.Add(bucket, name);
        }

        throw new InvalidOperationException("No bucket collision found.");
    }

    [TestMethod]
    public void TryGetOrAdd_IntoABucketWhoseHeadIsPastTheEntryCount_RefusesAndWritesNothing()
    {
        using var builder = new SyntheticBlockBuilder();
        var block = builder.OpenForWriting();
        Assert.AreEqual(WriteRefusal.None, NamePool.TryGetOrAdd(block, "alpha", out var alphaId));
        var bucket = (int)(NamePool.Hash("beta") & (block.BucketCount - 1));
        block.Buckets[bucket] = block.NameEntryCount + 7;
        var entryCount = block.NameEntryCount;
        var poolUsed = block.NamePoolUsed;

        Assert.AreEqual(WriteRefusal.NameEntries, NamePool.TryGetOrAdd(block, "beta", out _));

        Assert.AreEqual(entryCount, block.NameEntryCount);
        Assert.AreEqual(poolUsed, block.NamePoolUsed);
        Assert.IsFalse(NamePool.TryFindOrdinal(block, "beta", out _), "the corrupt head hides nothing that was stored");
        Assert.IsTrue(NamePool.TryFindOrdinal(block, "alpha", out var found));
        Assert.AreEqual(alphaId, found);
    }

    [TestMethod]
    public void TryFindOrdinal_PastAnEntryThatReachesBeyondTheUsedPool_SkipsItAndStillFindsOlderNames()
    {
        using var builder = new SyntheticBlockBuilder();
        var block = builder.OpenForWriting();
        var diagnostics = new List<string>();
        block.Diagnostics = diagnostics.Add;
        var (older, newer) = FindSameBucketNames(block.BucketCount);
        Assert.AreNotEqual((ushort)(NamePool.Hash(older) >> 48), (ushort)(NamePool.Hash(newer) >> 48));
        Assert.AreEqual(WriteRefusal.None, NamePool.TryGetOrAdd(block, older, out var olderId));
        Assert.AreEqual(WriteRefusal.None, NamePool.TryGetOrAdd(block, newer, out var newerId));
        Assert.AreEqual(olderId, block.NameEntries[(int)newerId].Next);

        // The newer entry now points at a copy of its own spelling that lies past the published pool: readable bytes
        // that would match, but not bytes the block vouches for.
        var beyond = block.NamePoolUsed + 8;
        System.Text.Encoding.ASCII.GetBytes(newer).CopyTo(block.GetNamePoolBytes(beyond, newer.Length));
        block.NameEntries[(int)newerId].PoolOffsetBytes = beyond;

        var failure = Assert.ThrowsExactly<InvalidDataException>(() => NamePool.TryFindOrdinal(block, newer, out _));
        StringAssert.Contains(failure.Message, block.Path);
        StringAssert.Contains(failure.Message, $"corrupt name entry {newerId}");
        Assert.HasCount(1, diagnostics);
        Assert.AreEqual(failure.Message, diagnostics[0]);

        // A different tag skips the newer entry without reading its pool bytes and still finds the older name.
        Assert.IsTrue(NamePool.TryFindOrdinal(block, older, out var found));
        Assert.AreEqual(olderId, found);
        Assert.HasCount(1, diagnostics);
    }

    [TestMethod]
    public void TryFindOrdinal_WithCorruptSameTagEntryAheadOfTarget_ThrowsAndWritesDiagnostic()
    {
        using var builder = new SyntheticBlockBuilder();
        var block = builder.OpenForWriting();
        var diagnostics = new List<string>();
        block.Diagnostics = diagnostics.Add;
        Assert.AreEqual(WriteRefusal.None, NamePool.TryGetOrAdd(block, Casing(0), out var olderId));
        Assert.AreEqual(WriteRefusal.None, NamePool.TryGetOrAdd(block, Casing(1), out var newerId));
        Assert.AreEqual(olderId, block.NameEntries[(int)newerId].Next);
        block.NameEntries[(int)newerId].LengthAndEncoding = 0;

        var failure = Assert.ThrowsExactly<InvalidDataException>(() => NamePool.TryFindOrdinal(block, Casing(0), out _));

        StringAssert.Contains(failure.Message, block.Path);
        StringAssert.Contains(failure.Message, $"corrupt name entry {newerId}");
        Assert.HasCount(1, diagnostics);
        Assert.AreEqual(failure.Message, diagnostics[0]);
    }

    [TestMethod]
    public void TryGetOrAdd_WithCorruptEntryInShortChain_ThrowsAndWritesDiagnostic()
    {
        using var builder = new SyntheticBlockBuilder();
        var block = builder.OpenForWriting();
        var diagnostics = new List<string>();
        block.Diagnostics = diagnostics.Add;
        Assert.AreEqual(WriteRefusal.None, NamePool.TryGetOrAdd(block, Casing(0), out _));
        Assert.AreEqual(WriteRefusal.None, NamePool.TryGetOrAdd(block, Casing(1), out var newerId));
        block.NameEntries[(int)newerId].LengthAndEncoding = 0;

        var failure = Assert.ThrowsExactly<InvalidDataException>(() => NamePool.TryGetOrAdd(block, Casing(2), out _));

        StringAssert.Contains(failure.Message, block.Path);
        StringAssert.Contains(failure.Message, $"corrupt name entry {newerId}");
        Assert.HasCount(1, diagnostics);
        Assert.AreEqual(failure.Message, diagnostics[0]);
    }

    [TestMethod]
    public void TryGetOrAdd_WithCorruptEntryInLongChain_ThrowsAndWritesDiagnostic()
    {
        using var builder = new SyntheticBlockBuilder(slotCapacity: 256, namePoolCapacity: 8192);
        var block = builder.OpenForWriting();
        var diagnostics = new List<string>();
        block.Diagnostics = diagnostics.Add;
        var ids = new uint[33];
        for (var mask = 0; mask < ids.Length; mask++)
        {
            Assert.AreEqual(WriteRefusal.None, NamePool.TryGetOrAdd(block, Casing(mask), out ids[mask]));
        }

        // Damage the oldest entry so the short walk exceeds LongChainThreshold (32) and triggers BuildOrdinalLookup.
        block.NameEntries[(int)ids[0]].PoolOffsetBytes = block.NamePoolUsed + 8;

        var failure = Assert.ThrowsExactly<InvalidDataException>(() => NamePool.TryGetOrAdd(block, Casing(33), out _));

        StringAssert.Contains(failure.Message, block.Path);
        StringAssert.Contains(failure.Message, $"corrupt name entry {ids[0]}");
        Assert.HasCount(1, diagnostics);
        Assert.AreEqual(failure.Message, diagnostics[0]);
    }

    [TestMethod]
    public void TryFindOrdinal_WithAHeadPastThePublishedEntryCount_FindsNothingAndDoesNotThrow()
    {
        using var builder = new SyntheticBlockBuilder();
        var block = builder.OpenForWriting();
        Assert.AreEqual(WriteRefusal.None, NamePool.TryGetOrAdd(block, "alpha", out var alphaId));
        Assert.IsTrue(NamePool.TryFindOrdinal(block, "alpha", out _));
        block.PublishNameEntryCount(alphaId - 1);

        Assert.IsFalse(NamePool.TryFindOrdinal(block, "alpha", out var nameId));
        Assert.AreEqual(0u, nameId);
    }

    [TestMethod]
    public void TryFindOrdinal_InAChainOf4097SameBucketSpellings_FindsTheOldestAndMissesAnAbsentOne()
    {
        const int chainLength = 4097;
        using var builder = new SyntheticBlockBuilder(slotCapacity: 16384, namePoolCapacity: 1 << 20);
        var block = builder.OpenForWriting();
        var ids = new uint[chainLength];
        for (var mask = 0; mask < chainLength; mask++)
        {
            Assert.AreEqual(WriteRefusal.None, NamePool.TryGetOrAdd(block, Casing(mask), out ids[mask]));
        }

        using var source = new CancellationTokenSource();
        Assert.IsTrue(MFTLib.Index.NamePool.TryFindOrdinal(block, Casing(0), source.Token, out var oldest));
        Assert.AreEqual(ids[0], oldest);
        Assert.IsFalse(MFTLib.Index.NamePool.TryFindOrdinal(block, Casing(chainLength), source.Token, out _));
    }

    [TestMethod]
    public void CopyNames_RefusesAReferencedEntryThatFailsItsReadChecks()
    {
        using var source = TestBlocks.Create(slotCapacity: 16, namePoolCapacity: 1024);
        var writer = new BlockWriter(source);
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(0, "", new RowColumns(0, RowFlags.InUse | RowFlags.Directory, 0, 0, ScanMoment.Ticks, 0)));
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(1, "kept.txt", new RowColumns(0, RowFlags.InUse, 0, 1, ScanMoment.Ticks, 0)));
        var nameId = source.Rows[1].NameId;
        source.NameEntries[(int)nameId].LengthAndEncoding = 0;

        var failure = Assert.Throws<InvalidDataException>(() => NameReferences.Count(source));

        StringAssert.Contains(failure.Message, $"corrupt name entry {nameId}");
        StringAssert.Contains(failure.Message, source.Path);
    }

    [TestMethod]
    public void CopyCompacting_RefusesARowNamingAnEntryPastTheCopiedNames()
    {
        using var source = TestBlocks.Create(slotCapacity: 16, namePoolCapacity: 1024);
        var writer = new BlockWriter(source);
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(0, "", new RowColumns(0, RowFlags.InUse | RowFlags.Directory, 0, 0, ScanMoment.Ticks, 0)));
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(1, "kept.txt", new RowColumns(0, RowFlags.InUse, 0, 1, ScanMoment.Ticks, 0)));
        using var target = TestBlocks.Create(slotCapacity: 16, namePoolCapacity: 1024);
        using var references = NameReferences.Count(source);
        // The count was taken of the intact rows; the damage lands before the copy renames each row.
        FileRow.WriteDescriptorWord(ref source.Rows[1], source.NameEntryCount + 1, RowFlags.InUse);

        var failure = Assert.Throws<InvalidDataException>(() =>
            BlockCopier.CopyCompacting(source, target, references, CancellationToken.None));

        StringAssert.Contains(failure.Message, "copied names");
        Assert.IsFalse(target.Header.IsComplete);
    }
}
