using MFTLib.Index;
using MFTLib.Tests.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SampleProgram.Direct;

namespace MFTLib.Tests;

[TestClass]
public class DirectDuplicateNameSieveTests
{
    static readonly DateTime Moment = new(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc);
    const int UniqueNameCount = 20_000;

    static async Task<FileIndex> OpenIndexAsync(SyntheticBlockBuilder builder)
    {
        var index = await FileIndex.OpenAsync(builder.Apply(new FileIndexOptions { CacheMode = CacheMode.ExistingOnly }).WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey(builder.Drive), builder.DirectoryPath,
                builder.VolumeSerial, ProducerKind.Enumeration)), CancellationToken.None);
        Assert.AreEqual(RootState.Ready, index.Status.State, index.Status.Failure?.Message);

        return index;
    }

    static uint AddRoot(SyntheticBlockBuilder builder) => builder.AddRoot(builder.DirectoryPath);

    static void AddFile(SyntheticBlockBuilder builder, uint root, string name, long size,
        RowFlags flags = RowFlags.InUse)
    {
        builder.AddRow(name, root, flags, size, Moment, sequenceNumber: 0);
    }

    [TestMethod]
    public async Task Find_RepeatedNamesIncludeEveryMemberAndIgnoreCase()
    {
        using var builder = new SyntheticBlockBuilder();
        var root = AddRoot(builder);
        AddFile(builder, root, "readme.txt", 1);
        AddFile(builder, root, "README.TXT", 2);
        AddFile(builder, root, "readme.txt", 3);
        AddFile(builder, root, "unique.txt", 4);
        builder.Complete(Moment);
        await using var index = await OpenIndexAsync(builder);
        var groups = DuplicateNameSieve.Find(index, CancellationToken.None);
        Assert.HasCount(1, groups);
        Assert.AreEqual("readme.txt", groups[0].Name);
        Assert.AreSequenceEqual([1, 2, 3], [.. groups[0].Entries.Select(entry => entry.Size)], SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task Find_OnARootThatSettledOffline_FindsNoGroupsInsteadOfFailing()
    {
        using var builder = new SyntheticBlockBuilder();
        var root = AddRoot(builder);
        AddFile(builder, root, "readme.txt", 1);
        AddFile(builder, root, "readme.txt", 2);
        builder.Complete(Moment);
        await using var index = await FileIndex.OpenAsync(
            builder.Apply(new FileIndexOptions { CacheMode = CacheMode.ExistingOnly, StatedRootPresence = false })
                .WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey(builder.Drive), builder.DirectoryPath,
                    builder.VolumeSerial, ProducerKind.Enumeration)), CancellationToken.None);
        Assert.IsNull(index.Status.Block);

        var groups = DuplicateNameSieve.Find(index, CancellationToken.None);

        Assert.IsEmpty(groups);
    }

    [TestMethod]
    public async Task Find_DirectoriesDeletedFreedAndEmptyNamesNeverGroup()
    {
        using var builder = new SyntheticBlockBuilder();
        var root = AddRoot(builder);
        foreach (var flags in new[] { RowFlags.InUse | RowFlags.Directory, RowFlags.InUse | RowFlags.Tombstone, RowFlags.None })
        {
            AddFile(builder, root, flags.ToString(), 1, flags);
            AddFile(builder, root, flags.ToString(), 2, flags);
        }

        AddFile(builder, root, string.Empty, 1);
        AddFile(builder, root, string.Empty, 2);
        AddFile(builder, root, "live.txt", 1);
        AddFile(builder, root, "live.txt", 2, RowFlags.InUse | RowFlags.Tombstone);
        builder.Complete(Moment);
        await using var index = await OpenIndexAsync(builder);
        Assert.IsEmpty(DuplicateNameSieve.Find(index, CancellationToken.None));
    }

    [TestMethod]
    public async Task Find_TwentyThousandUniqueNames_ProducesNoGroupsAndMaterializesAtMostOnePercentOfNames()
    {
        using var builder = BuildLargeBlock(includeDuplicates: false);
        await using var index = await OpenIndexAsync(builder);
        var materializedCount = 0;
        var groups = DuplicateNameSieve.Find(index, CancellationToken.None, nameMaterializedForTest: count => materializedCount = count);
        Assert.IsEmpty(groups);
        Assert.IsLessThanOrEqualTo(200, materializedCount,
            $"{materializedCount} names were materialized; the hash passes should leave at most one percent of 20000 unique names as candidates.");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(UniqueNameCount)]
    public async Task Find_TrueDuplicatesSurviveEveryRefinementPassUnderCollisions(int uniqueNameCount)
    {
        using var builder = BuildLargeBlock(includeDuplicates: true, uniqueNameCount: uniqueNameCount);
        await using var index = await OpenIndexAsync(builder);
        var groups = DuplicateNameSieve.Find(index, CancellationToken.None);
        Assert.HasCount(2, groups);
        var byName = groups.ToDictionary(group => group.Name);
        Assert.AreSequenceEqual([1, 2], [.. byName["dup-a.bin"].Entries.Select(entry => entry.Size)], SequenceOrder.InAnyOrder);
        Assert.AreSequenceEqual([3, 4, 5], [.. byName["dup-b.bin"].Entries.Select(entry => entry.Size)], SequenceOrder.InAnyOrder);
    }

    static SyntheticBlockBuilder BuildLargeBlock(bool includeDuplicates, int uniqueNameCount = UniqueNameCount)
    {
        var builder = new SyntheticBlockBuilder('U', slotCapacity: (uint)uniqueNameCount + 20,
            namePoolCapacity: (uint)uniqueNameCount * 40 + 4096);
        var root = AddRoot(builder);
        for (var row = 0; row < uniqueNameCount; row++)
        {
            AddFile(builder, root, $"unique-{row}.bin", row);
        }

        if (includeDuplicates)
        {
            AddFile(builder, root, "dup-a.bin", 1);
            AddFile(builder, root, "dup-a.bin", 2);
            AddFile(builder, root, "dup-b.bin", 3);
            AddFile(builder, root, "dup-b.bin", 4);
            AddFile(builder, root, "dup-b.bin", 5);
            // One root, five duplicate members, and two unique colliding names.
            var buckets = SieveBitmap.ComputeBucketCount(uniqueNameCount + 8);
            var collision = FindCollidingNames(buckets);
            AddFile(builder, root, collision.First, 6);
            AddFile(builder, root, collision.Second, 7);
        }

        builder.Complete(Moment);
        return builder;
    }

    static (string First, string Second) FindCollidingNames(int bucketCount)
    {
        var bitmap = new SieveBitmap(bucketCount, 0);
        var firstNameByBucket = new Dictionary<int, string>();
        for (var candidate = 0; candidate <= bucketCount; candidate++)
        {
            var name = $"collision-{candidate}.bin";
            var hash = string.GetHashCode(name, StringComparison.OrdinalIgnoreCase);
            var bucket = bitmap.BucketIndexFor(hash);
            if (firstNameByBucket.TryGetValue(bucket, out var first))
            {
                Assert.IsFalse(StringComparer.OrdinalIgnoreCase.Equals(first, name));
                return (first, name);
            }

            firstNameByBucket.Add(bucket, name);
        }

        throw new AssertFailedException("More distinct names than buckets must produce a collision.");
    }

    [TestMethod]
    public async Task Find_NameAcrossTwoDirectoriesIsOneGroupInEnumerationOrder()
    {
        using var builder = new SyntheticBlockBuilder('Z');
        var root = AddRoot(builder);
        var firstDirectory = builder.AddRow("first", root, RowFlags.InUse | RowFlags.Directory, 0, Moment, sequenceNumber: 0);
        var secondDirectory = builder.AddRow("second", root, RowFlags.InUse | RowFlags.Directory, 0, Moment, sequenceNumber: 0);
        AddFile(builder, firstDirectory, "shared.txt", 1);
        AddFile(builder, secondDirectory, "SHARED.TXT", 2);
        builder.Complete(Moment);
        await using var index = await OpenIndexAsync(builder);
        var groups = DuplicateNameSieve.Find(index, CancellationToken.None);
        Assert.HasCount(1, groups);
        var expected = index.Enumerate(new SearchQuery(null) { IsDirectory = false }, TestContext.CancellationToken).Select(entry => entry.RecordKey).ToArray();
        Assert.AreSequenceEqual(expected, [.. groups[0].Entries.Select(entry => entry.RecordKey)]);
    }

    [TestMethod]
    public async Task Find_CancelledTokenThrows()
    {
        using var builder = new SyntheticBlockBuilder();
        AddRoot(builder);
        builder.Complete(Moment);
        await using var index = await OpenIndexAsync(builder);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var token = cancellation.Token;
        AssertCancelled(index, token);
    }

    static void AssertCancelled(FileIndex index, CancellationToken token)
    {
        Assert.ThrowsExactly<OperationCanceledException>(() => DuplicateNameSieve.Find(index, token));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task Find_CancellationDuringResultAssembly_StopsBeforeMoreWorkOrReturn(int cancelAfter)
    {
        using var builder = new SyntheticBlockBuilder();
        var root = AddRoot(builder);
        foreach (var name in new[] { "first.txt", "second.txt" })
        {
            AddFile(builder, root, name, 1);
            AddFile(builder, root, name, 2);
        }

        builder.Complete(Moment);
        await using var index = await OpenIndexAsync(builder);
        AssertAssemblyCancelled(index, cancelAfter);
    }

    static void AssertAssemblyCancelled(FileIndex index, int cancelAfter)
    {
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        Action cancel = cancellation.Cancel;
        var assembled = 0;
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            DuplicateNameSieve.Find(index, token, resultAssembledForTest: completed =>
            {
                assembled = completed;
                if (completed == cancelAfter)
                {
                    cancel();
                }
            }));
        Assert.AreEqual(cancelAfter, assembled);
        Assert.AreEqual(0, index.CurrentBlock!.ReleaseState.Hooks.OutstandingBorrowCount);
    }

    [TestMethod]
    public void MayRepeat_IsFalseBeforeRecordingAndAfterOneAndTrueAfterTwo()
    {
        var bitmap = new SieveBitmap(SieveBitmap.ComputeBucketCount(1000), 0);
        Assert.IsFalse(bitmap.MayRepeat(12345));
        bitmap.Record(12345);
        Assert.IsFalse(bitmap.MayRepeat(12345));
        bitmap.Record(12345);
        Assert.IsTrue(bitmap.MayRepeat(12345));
        bitmap.CompletePass();
        Assert.IsTrue(bitmap.MayRepeat(12345));
    }

    [TestMethod]
    public void MayRepeat_ReturnsFalseForAHashNeverRecorded()
    {
        Assert.IsFalse(new SieveBitmap(SieveBitmap.ComputeBucketCount(8), 0).MayRepeat(999));
    }

    [TestMethod]
    public void MayRepeat_TreatsTwoDistinctHashesInTheSameBucketAsCandidates()
    {
        var bitmap = new SieveBitmap(SieveBitmap.MinimumBucketCount, 0);
        var secondHash = Enumerable.Range(2, 4_999_998)
            .First(hash => bitmap.BucketIndexFor(hash) == bitmap.BucketIndexFor(1));
        bitmap.Record(1);
        bitmap.Record(secondHash);
        Assert.IsTrue(bitmap.MayRepeat(1));
        Assert.IsTrue(bitmap.MayRepeat(secondHash));
    }

    [TestMethod]
    public void BucketIndexFor_DifferentSeedsScatterCollidingPairsIndependently()
    {
        var seedZero = new SieveBitmap(SieveBitmap.MinimumBucketCount, 0);
        var seedOne = new SieveBitmap(SieveBitmap.MinimumBucketCount, 1);
        var firstHashByBucket = new Dictionary<int, int>();
        var pairs = new List<(int First, int Second)>();
        for (var candidate = 0; candidate < 400_000 && pairs.Count < 500; candidate++)
        {
            var bucket = seedZero.BucketIndexFor(candidate);
            if (firstHashByBucket.TryGetValue(bucket, out var first))
            {
                pairs.Add((first, candidate));
            }
            else
            {
                firstHashByBucket[bucket] = candidate;
            }
        }

        Assert.IsGreaterThanOrEqualTo(100, pairs.Count);
        Assert.IsLessThan(pairs.Count / 4, pairs.Count(pair => seedOne.BucketIndexFor(pair.First) == seedOne.BucketIndexFor(pair.Second)));
    }

    [TestMethod]
    [DataRow(0L, 1 << 24)]
    [DataRow(-5L, 1 << 24)]
    [DataRow(1L, 1 << 16)]
    [DataRow(16384L, 1 << 16)]
    [DataRow(16385L, 1 << 17)]
    [DataRow(21_000_000L, 1 << 27)]
    [DataRow(33_554_432L, 1 << 27)]
    [DataRow(long.MaxValue, 1 << 27)]
    public void ComputeBucketCount_ClampsAndRoundsUp(long rows, int expected)
    {
        Assert.AreEqual(expected, SieveBitmap.ComputeBucketCount(rows));
    }

    [TestMethod]
    [DataRow(1 << 27, 32L * 1024 * 1024)]
    [DataRow(1 << 24, 4L * 1024 * 1024)]
    [DataRow(1 << 16, 16384L)]
    public void CompletePass_HalvesTheBitArrayByteCount(int bucketCount, long expectedBytes)
    {
        var bitmap = new SieveBitmap(bucketCount, 0);
        Assert.AreEqual(expectedBytes, bitmap.ByteCount);
        bitmap.CompletePass();
        Assert.AreEqual(expectedBytes / 2, bitmap.ByteCount);
    }

    [TestMethod]
    public void PeakChainMemory_AtMaximumIsEightyMebibytes()
    {
        long peakBytes = 0;
        for (var pass = 0; pass < 3; pass++)
        {
            var bitmap = new SieveBitmap(SieveBitmap.MaximumBucketCount, pass);
            bitmap.CompletePass();
            peakBytes += bitmap.ByteCount;
        }

        peakBytes += new SieveBitmap(SieveBitmap.MaximumBucketCount, 3).ByteCount;
        Assert.AreEqual(80L * 1024 * 1024, peakBytes);
    }

    [TestMethod]
    [DataRow(1000)]
    [DataRow(0)]
    [DataRow(32)]
    public void Constructor_RejectsInvalidBucketCounts(int bucketCount)
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new SieveBitmap(bucketCount, 0));
    }

    [TestMethod]
    [DataRow(100L, 10_000L, 1 << 16, 1, true)]
    [DataRow(6000L, 10_000L, 1 << 20, 1, true)]
    [DataRow(40_000L, 100_000L, 1 << 20, 3, true)]
    [DataRow(10_000L, 100_000L, 1 << 20, 1, false)]
    public void ShouldStopRefining_PreservesEveryStopCondition(long candidates, long previous, int buckets,
        int pass, bool expected)
    {
        Assert.AreEqual(expected, DuplicateNameSieve.ShouldStopRefining(candidates, previous, buckets, pass));
    }

    public TestContext TestContext { get; set; } = null!;
}
