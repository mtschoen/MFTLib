using System.Diagnostics.CodeAnalysis;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>A pass over both regions keeps one cancellation cadence and one borrow across the boundary between them.</summary>
[TestClass]
[SuppressMessage("Design", "CA1001",
    Justification = "Cleanup is [TestCleanup], the MSTest-idiomatic disposal path this test project uses.")]
public class LinkQueryCancellationTests
{
    // The root row is 5, so files from 8 to 4095 make the record rows end on the checkpoint interval and the first link
    // row is where the next checkpoint falls.
    const uint FirstFile = 8;
    const uint Records = QueryCancellation.Interval;

    LinkedIndex _linked = null!;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public Task Initialize()
    {
        _linked = new LinkedIndex(slotCapacity: 8192);
        for (var record = FirstFile; record < Records; record++)
        {
            _linked.File(record, "data.bin");
        }

        _linked.Link(FirstFile, "link-one.bin");
        _linked.Link(FirstFile, "link-two.bin");
        return _linked.OpenAsync();
    }

    [TestCleanup]
    public Task Cleanup() => _linked.DisposeAsync().AsTask();

    static SearchQuery Files => new(null) { IsDirectory = false };

    [TestMethod]
    public void EnumerateRows_ObservesTheTokenAtTheFirstLinkRow()
    {
        using var cancellation = new CancellationTokenSource();
        var names = new List<string>();

        Assert.ThrowsExactly<OperationCanceledException>(() =>
        {
            foreach (var row in _linked.Index.EnumerateRows(Files, cancellation.Token))
            {
                names.Add(row.Name.ToString());
                cancellation.Cancel();
            }
        });

        Assert.HasCount((int)(Records - FirstFile), names);
        Assert.DoesNotContain("link-one.bin", names);
    }

    // Here the next checkpoint falls among the link rows: the record pass's count carries into them, so some are
    // returned before the token is read and the rest are not.
    [TestMethod]
    public async Task EnumerateRows_CountsLinkRowsOnTheSameCadenceAsRecordRows()
    {
        const uint records = 4000;
        const int links = 200;
        await using var linked = new LinkedIndex(slotCapacity: 8192);
        for (var record = FirstFile; record < records; record++)
        {
            linked.File(record, "data.bin");
        }

        for (var link = 0; link < links; link++)
        {
            linked.Link(FirstFile, $"link-{link}.bin");
        }

        await linked.OpenAsync();
        using var cancellation = new CancellationTokenSource();
        var returned = 0;

        Assert.ThrowsExactly<OperationCanceledException>(() =>
        {
            foreach (var _ in linked.Index.EnumerateRows(Files, cancellation.Token))
            {
                returned++;
                cancellation.Cancel();
            }
        });

        var linkRows = returned - (int)(records - FirstFile);
        Assert.IsGreaterThan(0, linkRows);
        Assert.IsLessThan(links, linkRows);
    }

    [TestMethod]
    public void Enumerate_CancelledAfterTheLastRecordRow_ReturnsNoLinkRow()
    {
        using var cancellation = new CancellationTokenSource();
        var count = 0;

        Assert.ThrowsExactly<OperationCanceledException>(() =>
        {
            foreach (var _ in _linked.Index.Enumerate(Files, cancellation.Token))
            {
                if (++count == Records - FirstFile)
                {
                    cancellation.Cancel();
                }
            }
        });

        Assert.AreEqual((int)(Records - FirstFile), count);
    }

    [TestMethod]
    public void EveryRowQuery_RefusesACancelledTokenOverALinkedBlock()
    {
        var cancelled = new CancellationToken(canceled: true);
        var folder = _linked.Entry(LinkedIndex.FolderB);
        var set = new FileIndexSet([_linked.Index]);

        Assert.ThrowsExactly<OperationCanceledException>(() => _linked.Index.Search(Files, cancelled));
        Assert.ThrowsExactly<OperationCanceledException>(() => _linked.Index.Find(_linked.PathOf("B"), cancelled));
        Assert.ThrowsExactly<OperationCanceledException>(() => set.SearchExactNames(["link-one.bin"], cancellationToken: cancelled));
        Assert.ThrowsExactly<OperationCanceledException>(() => folder.Children(cancelled));
    }

    [TestMethod]
    public async Task AnEnumerationInTheLinkRows_HoldsItsSnapshotUntilItIsDisposed()
    {
        var index = _linked.Index;

        await DisposeWhileEnumerating(index);

        Assert.ThrowsExactly<ObjectDisposedException>(() =>
        {
            using var afterDisposal = index.EnumerateRows(Files, TestContext.CancellationToken).GetEnumerator();
        });
    }

    // Starts the disposal with one enumerator among the link rows, from their postings, and one in the table pass, and
    // returns it once both enumerators have returned their borrows.
    Task DisposeWhileEnumerating(FileIndex index)
    {
        var links = new SearchQuery("link*", NameMatchMode.Glob) { IncludeDeleted = true };
        using var rows = index.EnumerateRows(links, TestContext.CancellationToken).GetEnumerator();
        using var table = index.EnumerateRows(Files, TestContext.CancellationToken).GetEnumerator();
        for (var record = FirstFile; record <= Records; record++)
        {
            Assert.IsTrue(table.MoveNext());
        }

        Assert.IsTrue(rows.MoveNext());
        var disposal = index.DisposeAsync().AsTask();

        Assert.IsFalse(disposal.IsCompleted);
        Assert.AreEqual(42, table.Current.Size);
        Assert.IsTrue(table.Current.HasOtherLinks);
        return disposal;
    }
}
