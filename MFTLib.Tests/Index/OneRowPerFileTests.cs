using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary><see cref="SearchQuery.OneRowPerFile" /> returns exactly one matching row of each file.</summary>
[TestClass]
public class OneRowPerFileTests
{
    const uint OneName = 8;
    const uint TwoNames = 9;
    const uint ManyNames = 10;
    const uint Names = 1024;

    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    static SearchQuery Files => new(null) { IsDirectory = false, OneRowPerFile = true };

    /// <summary>Files with one name, two names and 1,024 names; the extra names of the last two are in folder B.</summary>
    static async Task<(LinkedIndex Linked, uint Link)> OpenAsync()
    {
        var linked = new LinkedIndex()
            .File(OneName, "one.txt")
            .File(TwoNames, "two.txt")
            .File(ManyNames, "many.txt");
        var link = linked.Link(TwoNames, "two-link.txt");
        for (var name = 1u; name < Names; name++)
        {
            linked.Link(ManyNames, $"many-link-{name}.txt");
        }

        await linked.OpenAsync();
        return (linked, link);
    }

    static uint RecordOf(FileEntry entry) => (uint)entry.RecordKey.RecordNumber;

    List<FileEntry> RowEntries(FileIndex index, SearchQuery query)
    {
        var entries = new List<FileEntry>();
        foreach (var row in index.EnumerateRows(query, Token))
        {
            entries.Add(row.ToEntry());
        }

        return entries;
    }

    /// <summary>What a query returns through all three row queries, which must agree.</summary>
    List<FileEntry> AllThree(FileIndex index, SearchQuery query)
    {
        var searched = index.Search(query, Token).ToList();
        Assert.AreSequenceEqual(searched, [.. index.Enumerate(query, Token)]);
        Assert.AreSequenceEqual(searched, RowEntries(index, query));
        return searched;
    }

    [TestMethod]
    public async Task EachFileIsReturnedOnce_ByItsFirstName()
    {
        var (linked, _) = await OpenAsync();
        await using var owned = linked;

        var results = AllThree(linked.Index, Files);

        Assert.AreSequenceEqual(["one.txt", "two.txt", "many.txt"], [.. results.Select(entry => entry.Name)]);
        Assert.HasCount(3 + 1 + (int)Names - 1, linked.Index.Search(Files with { OneRowPerFile = false }, Token));
    }

    [TestMethod]
    public async Task AFileWhoseFirstNameDoesNotMatch_IsReturnedByOneOfTheMatchingLinks()
    {
        var (linked, _) = await OpenAsync();
        await using var owned = linked;
        var folderB = linked.Entry(LinkedIndex.FolderB);

        var inFolder = AllThree(linked.Index, Files with { Subtree = folderB });
        var named = AllThree(linked.Index, Files with { NamePattern = "link" });

        Assert.AreSequenceEqual(["two-link.txt", "many-link-1.txt"], [.. inFolder.Select(entry => entry.Name)]);
        Assert.AreSequenceEqual(inFolder, named);
    }

    [TestMethod]
    public async Task ExactNames_AreAnsweredOneRowPerFilePerName()
    {
        await using var linked = new LinkedIndex().File(OneName, "same.txt").File(TwoNames, "same.txt");
        linked.Link(OneName, "same.txt");
        linked.Link(TwoNames, "other.txt");
        linked.Link(TwoNames, "other.txt", LinkedIndex.FolderA);
        await linked.OpenAsync();
        var set = new FileIndexSet([linked.Index]);

        var results = set.SearchExactNames(["same.txt", "other.txt"], Files with { IsDirectory = null }, Token);

        Assert.AreSequenceEqual([OneName, TwoNames], [.. results[0].Select(RecordOf)]);
        Assert.AreSequenceEqual([TwoNames], [.. results[1].Select(RecordOf)]);
        Assert.AreSequenceEqual([.. results[0]],
            AllThree(linked.Index, Files with { NamePattern = "same.txt", MatchMode = NameMatchMode.Exact }));
    }

    [TestMethod]
    public async Task AFileWhoseFirstNameWasRemoved_IsStillReturnedOnce()
    {
        var (linked, link) = await OpenAsync();
        await using var owned = linked;
        linked.Link(TwoNames, "two-third.txt");

        linked.Remove(TwoNames);
        linked.Remove(ManyNames);

        var results = AllThree(linked.Index, Files);
        Assert.AreSequenceEqual([OneName, TwoNames, ManyNames], [.. results.Select(RecordOf)]);
        Assert.AreEqual(linked.Entry(link), results[1]);
    }

    // The record row has been returned when its link goes, or the link goes before the pass reaches it.
    [TestMethod]
    [DataRow(TwoNames, DisplayName = "removed once its file was returned")]
    [DataRow(OneName, DisplayName = "removed before the pass reaches its file")]
    public async Task ALinkRemovedDuringAnEnumeration_LeavesItsFileReturnedOnce(uint removeAfter)
    {
        var (linked, link) = await OpenAsync();
        await using var owned = linked;
        var records = new List<uint>();

        foreach (var row in linked.Index.EnumerateRows(Files, Token))
        {
            records.Add((uint)row.RecordKey.RecordNumber);
            if (records[^1] == removeAfter)
            {
                linked.Remove(link);
            }
        }

        Assert.AreSequenceEqual([OneName, TwoNames, ManyNames], records);
    }

    // With the first name gone the lowest link stands for the file, so removing it moves the file to another link.
    [TestMethod]
    public async Task RemovingTheLinkThatWouldStandForAFile_LeavesTheFileReturnedOnce()
    {
        var (linked, link) = await OpenAsync();
        await using var owned = linked;
        linked.Link(TwoNames, "two-third.txt");
        linked.Remove(TwoNames);
        var records = new List<uint>();

        foreach (var entry in linked.Index.Enumerate(Files, Token))
        {
            records.Add(RecordOf(entry));
            if (records.Count == 1)
            {
                linked.Remove(link);
            }
        }

        records.Sort();
        Assert.AreSequenceEqual([OneName, TwoNames, ManyNames], records);
    }

    [TestMethod]
    public async Task ALinkAddedIntoAReusedSlotDuringAnEnumeration_DoesNotReturnItsFileTwice()
    {
        var (linked, link) = await OpenAsync();
        await using var owned = linked;
        linked.Remove(link);
        var records = new List<uint>();

        foreach (var row in linked.Index.EnumerateRows(Files, Token))
        {
            records.Add((uint)row.RecordKey.RecordNumber);
            if (records.Count == 1)
            {
                Assert.AreEqual(link, linked.Link(OneName, "one-new.txt"));
            }
        }

        Assert.AreSequenceEqual([OneName, TwoNames, ManyNames], records);
    }

    // Record numbers far apart, enough rows for a partitioned search.
    [TestMethod]
    public async Task APartitionedSearch_ReturnsEachFileOnce()
    {
        const uint files = 40_000;
        await using var linked = new LinkedIndex(slotCapacity: 45_000, linkCapacity: 12_000);
        for (var file = 0u; file < files; file++)
        {
            linked.File(OneName + file, "data.bin");
        }

        for (var file = 0u; file < 10_000; file++)
        {
            linked.Link(OneName + file * 4, "link.bin");
        }

        await linked.OpenAsync();
        linked.Remove(OneName);
        linked.Remove(OneName + 39_996);

        var results = AllThree(linked.Index, Files);

        Assert.HasCount((int)files, results);
        Assert.AreEqual((int)files, results.Select(RecordOf).Distinct().Count());
    }

    [TestMethod]
    public async Task AWalkRoot_HasAKeyPerPath_SoEveryRowIsReturned()
    {
        using var builder = new SyntheticBlockBuilder();
        var root = builder.AddRoot(builder.DirectoryPath);
        builder.AddRow("name.txt", root, RowFlags.InUse, 1, LinkBlocks.Moment, sequenceNumber: 0);
        builder.AddRow("hard-link-of-name.txt", root, RowFlags.InUse, 1, LinkBlocks.Moment, sequenceNumber: 0);
        builder.Complete(LinkBlocks.Moment);
        await using var index = await FileIndex.OpenAsync(
            builder.Apply(new FileIndexOptions { CacheMode = CacheMode.ExistingOnly }).WithSyntheticRoot(
                SyntheticRoot.Create(new VolumeKey(builder.Drive), builder.DirectoryPath,
                    builder.VolumeSerial, ProducerKind.Walk)), Token);

        var results = AllThree(index, Files);

        Assert.HasCount(2, results);
        Assert.IsFalse(results[0].HasOtherLinks);
        Assert.AreNotEqual(results[0].RecordKey, results[1].RecordKey);
    }

    [TestMethod]
    public async Task OneRowPerFile_OverDeletedRows_IsRefused()
    {
        var (linked, _) = await OpenAsync();
        await using var owned = linked;
        var index = linked.Index;
        var set = new FileIndexSet([index]);
        var query = Files with { IncludeDeleted = true };

        Assert.ThrowsExactly<ArgumentException>(() => index.Search(query, Token));
        Assert.ThrowsExactly<ArgumentException>(() => index.Enumerate(query, Token));
        Assert.ThrowsExactly<ArgumentException>(() =>
        {
            using var rows = index.EnumerateRows(query, Token).GetEnumerator();
        });
        Assert.ThrowsExactly<ArgumentException>(() => set.Search(query, Token));
        Assert.ThrowsExactly<ArgumentException>(() => set.SearchExactNames(["one.txt"], query, Token));
    }
}
