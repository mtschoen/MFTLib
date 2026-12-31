using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests.Index;

/// <summary>A handle on a link row names the file, not the slot, and is superseded once the slot holds another link.</summary>
[TestClass]
[DoNotParallelize]
public class LinkHandleTests
{
    const uint First = 8;
    const uint Second = 9;
    const ushort FirstSequence = 3;
    const ushort SecondSequence = 7;

    LinkedIndex _linked = null!;
    uint _link;
    uint _secondLink;

    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestInitialize]
    public Task Initialize()
    {
        _linked = new LinkedIndex()
            .File(First, "first.txt", sequence: FirstSequence)
            .File(Second, "second.txt", sequence: SecondSequence);
        _link = _linked.Link(First, "first-link.txt");
        _secondLink = _linked.Link(Second, "second-link.txt");
        return _linked.OpenAsync();
    }

    [TestCleanup]
    public Task Cleanup()
    {
        FileEntry.Dependencies.ResetToDefaults();
        return _linked.DisposeAsync().AsTask();
    }

    IndexRecordKey KeyOf(uint record, ushort sequence) => new()
    {
        Root = _linked.Index.RootKey,
        RecordNumber = record,
        SequenceNumber = sequence,
        ProducerKind = ProducerKind.Mft
    };

    /// <summary>Removes the first file's link and gives its slot to a link of the second file.</summary>
    uint ReuseFirstLinkSlot()
    {
        _linked.Remove(_link);
        var reused = _linked.Link(Second, "third-name.txt");
        Assert.AreEqual(_link, reused);
        return reused;
    }

    [TestMethod]
    public void RecordKey_IsTheFilesKeyOnEveryLink()
    {
        Assert.AreEqual(KeyOf(First, FirstSequence), _linked.Entry(First).RecordKey);
        Assert.AreEqual(KeyOf(First, FirstSequence), _linked.Entry(_link).RecordKey);
        Assert.AreEqual(KeyOf(Second, SecondSequence), _linked.Entry(Second).RecordKey);
        Assert.AreEqual(KeyOf(Second, SecondSequence), _linked.Entry(_secondLink).RecordKey);
        Assert.AreNotEqual(_linked.Entry(First), _linked.Entry(_link));
    }

    [TestMethod]
    public void AnInlineContentRead_NamesTheFilesRecordNumberAndSequence()
    {
        var pinned = PinnedRootBlock.Current(_linked.Index.CurrentBlock!);

        var reads = InlineContentPlan.Create(pinned, [_linked.Entry(_secondLink), _linked.Entry(_link)], Token)
            .SortReads();

        Assert.AreSequenceEqual(
            [new MftRecordReadRequest(First, FirstSequence), new MftRecordReadRequest(Second, SecondSequence)],
            reads.Requests);
        Assert.AreSequenceEqual([1, 0], reads.Positions);
    }

    [TestMethod]
    public void Open_OpensTheFilesRecordByItsSequence()
    {
        var opened = new List<(uint Record, ushort Sequence)>();
        FileEntry.Dependencies._openById = (_, record, sequence, _) =>
        {
            opened.Add((record, sequence));
            return new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
        };

        using var handle = _linked.Entry(_secondLink).Open(FileAccess.Read);

        Assert.AreSequenceEqual([(Second, SecondSequence)], opened);
    }

    [TestMethod]
    public void ARemovedLink_ReadsDeletedAndKeepsItsNameAndKey()
    {
        var entry = _linked.Entry(_link);

        _linked.Remove(_link);

        Assert.IsTrue(entry.IsDeleted);
        Assert.AreEqual("first-link.txt", entry.Name);
        Assert.AreEqual(KeyOf(First, FirstSequence), entry.RecordKey);
    }

    [TestMethod]
    public void AHandleToAReusedSlot_IsSupersededAndNeverNamesTheOtherFile()
    {
        var entry = _linked.Entry(_link);
        var pinned = PinnedRootBlock.Current(_linked.Index.CurrentBlock!);

        var replacement = _linked.Entry(ReuseFirstLinkSlot());

        Assert.AreNotEqual(entry, replacement);
        Assert.IsTrue(entry.IsDeleted);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.RecordKey);
        Assert.AreEqual("<superseded FileEntry>", entry.ToString());
        Assert.AreEqual(KeyOf(Second, SecondSequence), replacement.RecordKey);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.Name);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.Path);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = entry.HasOtherLinks);
        Assert.ThrowsExactly<FileNotFoundException>(() => entry.Open(FileAccess.Read).Dispose());
        Assert.IsEmpty(entry.Children(Token));
        Assert.ThrowsExactly<ArgumentException>(() => _linked.Index.Search(new SearchQuery(null) { Subtree = entry }, Token));
        var plan = InlineContentPlan.Create(pinned, [entry], Token);
        Assert.AreSequenceEqual([(0, InlineContentOutcome.Superseded)], plan.Decided);
        Assert.IsEmpty(plan.SortReads().Requests);
    }

    [TestMethod]
    public void AViewsCopyOfALinkHandle_KeepsItsFile()
    {
        var entry = _linked.Entry(_secondLink);

        var routed = entry.WithRootBlock(entry.RootBlock);

        Assert.AreEqual(entry, routed);
        Assert.AreEqual(KeyOf(Second, SecondSequence), routed.RecordKey);
    }

    [TestMethod]
    public async Task ADisposedIndex_RefusesEveryReadOfALinkHandle()
    {
        var entry = _linked.Entry(_link);
        var index = _linked.Index;

        await index.DisposeAsync();

        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.RecordKey);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.HasOtherLinks);
        Assert.ThrowsExactly<ObjectDisposedException>(() => index.Search(new SearchQuery(null), Token));
    }
}
