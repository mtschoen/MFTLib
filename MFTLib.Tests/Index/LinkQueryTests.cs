using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>Every row-scanning query returns a link row as an ordinary row, once.</summary>
[TestClass]
public class LinkQueryTests
{
    const uint Twice = 8;
    const uint Once = 9;

    LinkedIndex _linked = null!;
    uint _link;

    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestInitialize]
    public Task Initialize()
    {
        _linked = new LinkedIndex()
            .File(Twice, "report.txt", size: 500)
            .File(Once, "notes.txt", size: 10);
        _link = _linked.Link(Twice, "copy-of-report.txt");
        return _linked.OpenAsync();
    }

    [TestCleanup]
    public Task Cleanup() => _linked.DisposeAsync().AsTask();

    string FirstPath => _linked.PathOf("A", "report.txt");

    string LinkPath => _linked.PathOf("B", "copy-of-report.txt");

    string OtherPath => _linked.PathOf("A", "notes.txt");

    static List<string> PathsOf(IEnumerable<FileEntry> entries) => [.. entries.Select(entry => entry.Path)];

    List<string> RowPaths(SearchQuery query)
    {
        var paths = new List<string>();
        foreach (var row in _linked.Index.EnumerateRows(query, Token))
        {
            paths.Add(row.ToEntry().Path);
        }

        return paths;
    }

    /// <summary>The paths a query returns through each of the three row queries, which must agree.</summary>
    List<string> AllThree(SearchQuery query)
    {
        var searched = PathsOf(_linked.Index.Search(query, Token));
        Assert.AreSequenceEqual(searched, PathsOf(_linked.Index.Enumerate(query, Token)));
        Assert.AreSequenceEqual(searched, RowPaths(query));
        return searched;
    }

    [TestMethod]
    public void RowQueries_ReturnEachLinkOnce_RecordRowsFirst() =>
        Assert.AreSequenceEqual([FirstPath, OtherPath, LinkPath], AllThree(new SearchQuery(null) { IsDirectory = false }));

    [TestMethod]
    public void RowQueries_ApplyEveryFilterToALinkRow()
    {
        var modified = new SearchQuery(null)
        {
            IsDirectory = false,
            SizeMinimum = 500,
            SizeMaximum = 500,
            LastWriteTimeMinimum = LinkBlocks.Moment,
            LastWriteTimeMaximum = LinkBlocks.Moment
        };
        Assert.AreSequenceEqual([FirstPath, LinkPath], AllThree(modified));
        Assert.AreSequenceEqual([LinkPath], AllThree(new SearchQuery("copy")));
        Assert.AreSequenceEqual([LinkPath], AllThree(new SearchQuery("copy*", NameMatchMode.Glob)));
        Assert.AreSequenceEqual([LinkPath], AllThree(new SearchQuery("copy-of-report.txt", NameMatchMode.Exact)));
        var folderB = _linked.Entry(LinkedIndex.FolderB);
        Assert.AreSequenceEqual([LinkPath], AllThree(new SearchQuery(null) { Subtree = folderB, IsDirectory = false }));
        Assert.AreSequenceEqual([LinkPath], AllThree(new SearchQuery(null) { Subtree = _linked.Entry(_link) }));
    }

    [TestMethod]
    public void RowQueries_HideARemovedLink_UnlessDeletedRowsAreIncluded()
    {
        _linked.Remove(_link);

        Assert.AreSequenceEqual([FirstPath, OtherPath], AllThree(new SearchQuery(null) { IsDirectory = false }));
        Assert.AreSequenceEqual([FirstPath, OtherPath, LinkPath],
            AllThree(new SearchQuery(null) { IsDirectory = false, IncludeDeleted = true }));
    }

    [TestMethod]
    public void ALinkRow_ReportsItsOwnNameParentAndTheFilesData()
    {
        var entry = _linked.Index.Find(LinkPath, Token) ?? throw new AssertFailedException("The link was not found.");

        Assert.AreEqual("copy-of-report.txt", entry.Name);
        Assert.AreEqual(_linked.PathOf("B"), entry.Parent?.Path);
        Assert.AreEqual(500, entry.Size);
        Assert.IsTrue(entry.IsSizeKnown);
        Assert.AreEqual(LinkBlocks.Moment, entry.LastWriteTime);
        Assert.AreEqual(FileAttributes.Archive, entry.Attributes);
        Assert.IsFalse(entry.IsDirectory);
        Assert.IsFalse(entry.IsDeleted);
        Assert.IsTrue(entry.HasOtherLinks);
        Assert.IsTrue(_linked.Index.Find(FirstPath, Token)?.HasOtherLinks);
        Assert.IsFalse(_linked.Index.Find(OtherPath, Token)?.HasOtherLinks);
    }

    [TestMethod]
    public void AnIndexRow_ReportsTheSameIdentityAndLinkFlagAsItsEntry()
    {
        var rows = new List<(IndexRecordKey Key, bool Linked)>();
        foreach (var row in _linked.Index.EnumerateRows(new SearchQuery(null) { IsDirectory = false }, Token))
        {
            var entry = row.ToEntry();
            Assert.AreEqual(entry.RecordKey, row.RecordKey);
            Assert.AreEqual(entry.HasOtherLinks, row.HasOtherLinks);
            rows.Add((row.RecordKey, row.HasOtherLinks));
        }

        Assert.AreSequenceEqual([true, false, true], [.. rows.Select(row => row.Linked)]);
        Assert.AreEqual(rows[0].Key, rows[2].Key);
        Assert.AreNotEqual(rows[0].Key, rows[1].Key);
    }

    [TestMethod]
    public void Children_ListTheLinkRowsOfTheirFolder()
    {
        _linked.Link(Twice, "second.txt", LinkedIndex.FolderA);
        _linked.Link(Once, "notes-too.txt");

        Assert.AreSequenceEqual(["report.txt", "notes.txt", "second.txt"],
            [.. _linked.Entry(LinkedIndex.FolderA).Children(Token).Select(entry => entry.Name)]);
        Assert.AreSequenceEqual(["copy-of-report.txt", "notes-too.txt"],
            [.. _linked.Entry(LinkedIndex.FolderB).Children(Token).Select(entry => entry.Name)]);
        Assert.IsEmpty(_linked.Entry(_link).Children(Token));
    }

    [TestMethod]
    public void SearchExactNames_AndFind_ReturnLinkRows()
    {
        var set = new FileIndexSet([_linked.Index]);

        var results = set.SearchExactNames(["copy-of-report.txt", "report.txt"], cancellationToken: Token);

        Assert.AreSequenceEqual([LinkPath], PathsOf(results[0]));
        Assert.AreSequenceEqual([FirstPath], PathsOf(results[1]));
        Assert.AreEqual(LinkPath, set.Find(LinkPath, Token)?.Path);
        Assert.AreSequenceEqual([FirstPath, OtherPath, LinkPath],
            PathsOf(set.Enumerate(new SearchQuery(null) { IsDirectory = false }, Token)));
    }

    // Past the serial threshold the record rows and link rows are partitioned as one range, so a partition covers the
    // boundary between the regions.
    [TestMethod]
    public async Task AParallelSearch_ReturnsBothRegionsInRowOrder()
    {
        const uint firstFile = 8;
        const uint files = 40_000;
        await using var linked = new LinkedIndex(slotCapacity: 45_000, linkCapacity: 12_000);
        for (var file = 0u; file < files; file++)
        {
            linked.File(firstFile + file, "data.bin");
        }

        for (var file = 0u; file < 10_000; file++)
        {
            linked.Link(firstFile + file * 4, "link.bin");
        }

        await linked.OpenAsync();
        var query = new SearchQuery(null) { IsDirectory = false };

        var searched = linked.Index.Search(query, Token);

        Assert.HasCount(50_000, searched);
        Assert.AreSequenceEqual([.. linked.Index.Enumerate(query, Token)], [.. searched]);
    }
}
