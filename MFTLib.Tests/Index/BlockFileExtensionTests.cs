using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.LinkBlocks;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class BlockFileExtensionTests
{
    const uint FinalCapacity = 16;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("File")]
    [DataRow("Memory")]
    [DataRow("Sparse")]
    public void Extend_PreservesEveryPopulatedRegionAndCompletesForReopen(string kind)
    {
        using var fixture = new Fixture(kind);
        var block = fixture.Block;
        var writer = new BlockWriter(block);
        writer.SetJournalCursor(new UsnJournalCursor(0xABCDEF, 4242));
        block.DeltaEntries[1] = new DeltaEntry { Row = FirstFile, NameId = 1, Next = 0 };
        block.DeltaHeads[1] = 1;
        block.PublishDeltaEntryCount(1);
        var before = Snapshot.Capture(block);

        Extend(block, FinalCapacity);

        Assert.AreEqual(FinalCapacity, block.LinkCapacity);
        Assert.AreEqual(LinkLayout.ComputeBucketCount(FinalCapacity), block.LinkBucketCount);
        Assert.AreEqual(FinalCapacity, block.Header.LinkCapacity);
        before.AssertPreserved(block);
        Assert.IsFalse(block.Header.IsComplete);

        var link = writer.AddLink(FirstFile, "second.txt");
        Assert.IsTrue(writer.TryFindFileRow(FirstFile, FolderB, "second.txt", out var found));
        Assert.AreEqual(link, found);
        Accept(writer.MarkTombstone(link));
        var third = writer.AddLink(FirstFile, "third.txt");
        writer.Complete(Moment, null, cancellationToken: TestContext.CancellationToken);
        Assert.IsTrue(NamePool.TryFindOrdinal(block, "third.txt", TestContext.CancellationToken, out var thirdName));
        using (var candidates = PostingCandidates.Gather(block, [thirdName], TestContext.CancellationToken))
        {
            CollectionAssert.AreEqual(new[] { third }, candidates.Rows.ToArray());
        }

        AssertSound(block);

        var path = fixture.Path;
        var store = fixture.Store;
        var serial = block.Header.VolumeSerial;
        block.Dispose();
        using var reopened = BlockFile.Open(store, path, serial, out var validation);
        Assert.IsNull(validation);
        Assert.IsNotNull(reopened);
        Assert.AreEqual(FinalCapacity, reopened.LinkCapacity);
        AssertSound(reopened);
    }

    [TestMethod]
    [DataRow("File")]
    [DataRow("Memory")]
    public void Extend_Zero_IsANoOp(string kind)
    {
        using var fixture = new Fixture(kind);
        var before = Snapshot.Capture(fixture.Block);
        var length = fixture.Store.TryGetLength(fixture.Path);

        Extend(fixture.Block, 0);

        Assert.AreEqual(length, fixture.Store.TryGetLength(fixture.Path));
        before.AssertPreserved(fixture.Block);
        Assert.AreEqual(0u, fixture.Block.LinkCapacity);
    }

    [TestMethod]
    [DataRow("complete")]
    [DataRow("link rows")]
    [DataRow("note")]
    [DataRow("open boot")]
    [DataRow("change")]
    [DataRow("capacity")]
    [DataRow("too many links")]
    public void Extend_RejectedState_ChangesNothing(string state)
    {
        using var fixture = new Fixture(kind: "Memory", linkCapacity: state == "link rows" || state == "capacity" ? 1u : 0u,
            complete: state == "complete");
        if (state == "link rows")
        {
            new BlockWriter(fixture.Block).AddLink(FirstFile, "second.txt");
        }

        switch (state)
        {
            case "note":
                fixture.Block.Header.LinkChangeNote = 42;
                break;
            case "open boot":
                fixture.Block.Header.OpenBootIdentity = 42;
                break;
            case "change":
                fixture.Block.Header.LinkChangeInProgress = 1;
                break;
        }

        var before = Snapshot.Capture(fixture.Block);
        var length = fixture.Store.TryGetLength(fixture.Path);
        var requested = state == "too many links"
            ? LinkLayout.LargestCapacityBeside(fixture.Block.SlotCapacity) + 1
            : FinalCapacity;

        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Block.ExtendLinkCapacity(requested));

        Assert.AreEqual(length, fixture.Store.TryGetLength(fixture.Path));
        before.AssertPreserved(fixture.Block);
    }

    [TestMethod]
    public void Extend_FailedMapping_LeavesTheBlockDisposableAndIncomplete()
    {
        using var directory = new TempDirectory("mftlib-extend-failure");
        var inner = FileBlockStore.Instance;
        var store = new FaultingBlockStore(inner);
        var path = Path.Combine(directory.Path, "block.mlix");
        var block = TestBlocks.Create(path, ProducerKind.Mft, slotCapacity: 64, namePoolCapacity: 4096, rootRow: Root,
            deleteOnClose: false, store: store);
        var writer = new BlockWriter(block);
        Accept(writer.TryWriteRow(Root, ".", new RowColumns(Root, RowFlags.InUse | RowFlags.Directory, 0, 0, Moment.Ticks, 1)));
        store.FailExtendMapping = (_, _) => new IOException("injected remap failure");

        Assert.ThrowsExactly<IOException>(() => block.ExtendLinkCapacity(FinalCapacity));

        Assert.IsFalse(block.Header.IsComplete);
        block.Dispose();
    }

    [TestMethod]
    public void Extend_Memory_ReleasesSupersededSectionImmediately()
    {
        using var fixture = new Fixture("Memory");
        var memoryStore = (MemoryBlockStore)fixture.Store;
        var oldHandle = memoryStore.TryGetSectionHandle(fixture.Path);
        Assert.IsNotNull(oldHandle);
        Assert.IsFalse(oldHandle.IsClosed);

        Extend(fixture.Block, FinalCapacity);

        Assert.IsTrue(oldHandle.IsClosed, "the superseded memory section handle should close once the replacement is adopted");
        var newHandle = memoryStore.TryGetSectionHandle(fixture.Path);
        Assert.IsNotNull(newHandle);
        Assert.IsFalse(newHandle.IsClosed);
        Assert.AreNotSame(oldHandle, newHandle);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public void Extend_KeepsAnOlderSmallerFileMappingReadable()
    {
        using var fixture = new Fixture("File");
        var oldLength = fixture.Block.Length;
        var (owner, oldView, _) = fixture.Store.OpenMapping(fixture.Path, oldLength);
        using (owner)
        using (oldView)
        {
            Extend(fixture.Block, FinalCapacity);

            Assert.AreEqual(fixture.Block.Rows[(int)FirstFile].ParentRow, oldView.ReadUInt32((int)(BlockLayout.RowRegionOffset + FirstFile * 32)));
            Assert.AreEqual(oldLength + LinkLayout.TotalBytes(FinalCapacity) + BlockLayout.PostingRowRegionBytes(64, FinalCapacity) -
                            BlockLayout.PostingRowRegionBytes(64, 0), fixture.Block.Length);
        }
    }

    static void Extend(BlockFile block, uint capacity) => block.ExtendLinkCapacity(capacity);

    sealed class Fixture : IDisposable
    {
        readonly IDisposable _directory;

        internal Fixture(string kind, bool complete = false, uint linkCapacity = 0)
        {
            if (kind is "File" or "Sparse")
            {
                var directory = new TempDirectory("mftlib-extend");
                _directory = directory;
                Path = System.IO.Path.Combine(directory.Path, "block.mlix");
                Store = kind == "Sparse" ? new SparseBlockStore() : FileBlockStore.Instance;
            }
            else
            {
                var directory = new MemoryBlockDirectory("mftlib-extend-memory");
                _directory = directory;
                Path = System.IO.Path.Combine(directory.Path, "block.mlix");
                Store = directory.Store;
            }

            Block = TestBlocks.Create(Path, ProducerKind.Mft, slotCapacity: 64, namePoolCapacity: 4096, rootRow: Root,
                deleteOnClose: false, cacheTag: new CacheTag("TEST", 7), scanShape: 0x1122334455667788,
                store: Store, linkCapacity: linkCapacity);
            var writer = new BlockWriter(Block);
            var folder = new RowColumns(Root, RowFlags.InUse | RowFlags.Directory, 0, 0, Moment.Ticks, 1);
            Accept(writer.TryWriteRow(Root, ".", folder));
            Accept(writer.TryWriteRow(FolderA, "A", folder));
            Accept(writer.TryWriteRow(FolderB, "B", folder));
            Accept(writer.TryWriteRow(FirstFile, "file.txt", FileColumns));
            if (complete)
            {
                writer.Complete(Moment, null);
            }
        }

        internal BlockFile Block { get; }
        internal string Path { get; }
        internal BlockStore Store { get; }

        public void Dispose()
        {
            Block.Dispose();
            _directory.Dispose();
        }
    }

    sealed record Snapshot(
        BlockHeader Header,
        byte[] RootKey,
        byte[] Rows,
        byte[] Sequences,
        byte[] NameEntries,
        byte[] NameBuckets,
        byte[] DeltaHeads,
        byte[] DeltaEntries,
        byte[] NamePool)
    {
        internal static Snapshot Capture(BlockFile block)
        {
            var page = new byte[BlockLayout.PageSize];
            Assert.IsTrue(block.Store.TryReadStart(block.Path, page));
            return new Snapshot(block.Header, page[BlockLayout.HeaderFieldBytes..], Bytes(block.Rows[..(int)block.RowCount]),
                Bytes(block.SequenceNumbers[..(int)block.RowCount]), Bytes(block.NameEntries[..(int)(block.NameEntryCount + 1)]),
                Bytes(block.Buckets), Bytes(block.DeltaHeads), Bytes(block.DeltaEntries[..(int)(block.DeltaEntryCount + 1)]),
                block.GetNamePoolBytes(0, (int)block.NamePoolUsed).ToArray());
        }

        internal void AssertPreserved(BlockFile block)
        {
            Assert.AreEqual(Header.RowCount, block.Header.RowCount);
            Assert.AreEqual(Header.SlotCapacity, block.Header.SlotCapacity);
            Assert.AreEqual(Header.NamePoolUsed, block.Header.NamePoolUsed);
            Assert.AreEqual(Header.NamePoolCapacity, block.Header.NamePoolCapacity);
            Assert.AreEqual(Header.UsnJournalIdentifier, block.Header.UsnJournalIdentifier);
            Assert.AreEqual(Header.UsnNextUsn, block.Header.UsnNextUsn);
            Assert.AreEqual(Header.Generation, block.Header.Generation);
            Assert.AreEqual(Header.CacheTagFourCc, block.Header.CacheTagFourCc);
            Assert.AreEqual(Header.CacheTagVersion, block.Header.CacheTagVersion);
            Assert.AreEqual(Header.ScanShape, block.Header.ScanShape);
            Assert.AreEqual(Header.Flags, block.Header.Flags);
            Assert.AreEqual(Header.LinkChangeNote, block.Header.LinkChangeNote);
            Assert.AreEqual(Header.OpenBootIdentity, block.Header.OpenBootIdentity);
            Assert.AreEqual(Header.LinkChangeInProgress, block.Header.LinkChangeInProgress);
            Assert.AreEqual(Header.LinkRowCount, block.Header.LinkRowCount);
            var page = new byte[BlockLayout.PageSize];
            Assert.IsTrue(block.Store.TryReadStart(block.Path, page));
            CollectionAssert.AreEqual(RootKey, page[BlockLayout.HeaderFieldBytes..], "root key changed");
            CollectionAssert.AreEqual(Rows, Bytes(block.Rows[..(int)block.RowCount]), "rows changed");
            CollectionAssert.AreEqual(Sequences, Bytes(block.SequenceNumbers[..(int)block.RowCount]), "sequences changed");
            CollectionAssert.AreEqual(NameEntries, Bytes(block.NameEntries[..(int)(block.NameEntryCount + 1)]), "name entries changed");
            CollectionAssert.AreEqual(NameBuckets, Bytes(block.Buckets), "name buckets changed");
            CollectionAssert.AreEqual(DeltaHeads, Bytes(block.DeltaHeads), "delta heads changed");
            CollectionAssert.AreEqual(DeltaEntries, Bytes(block.DeltaEntries[..(int)(block.DeltaEntryCount + 1)]), "delta entries changed");
            CollectionAssert.AreEqual(NamePool, block.GetNamePoolBytes(0, (int)block.NamePoolUsed).ToArray(), "name pool changed");
        }

        static byte[] Bytes<T>(Span<T> values) where T : unmanaged => MemoryMarshal.AsBytes(values).ToArray();
    }
}
