using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     One set of assertions run against both block stores, so the memory store behaves as the file store does for
///     everything the index relies on. The file rows are real by necessity: the file store's contract is the file
///     system's. They own a temporary directory and delete it. The memory rows never touch the disk: their directory
///     is a name that is never created.
/// </summary>
[TestClass]
public sealed class BlockStoreContractTests
{
    const long Length = 2 * 4096;

    StoreUnderTest _subject = null!;

    BlockStore Store => _subject.Store;

    string Named(string fileName) => Path.Combine(_subject.Directory, fileName);

    [TestCleanup]
    public void Cleanup() => _subject.Dispose();

    void Use(string kind) => _subject = StoreUnderTest.Create(kind);

    [TestMethod]
    [DataRow("File")]
    [DataRow("Memory")]
    public void CreatedBlock_IsListedSizedAndSharedWithASecondMapping(string kind)
    {
        Use(kind);
        var path = Named("a.mlix");
        var (owner, view, _) = Store.CreateMapping(path, Length, deleteOnClose: false);
        using (owner)
        using (view)
        {
            view.Write(4096, (byte)42);
            Assert.IsTrue(Store.Exists(path));
            Assert.AreEqual(Length, Store.TryGetLength(path));
            var (secondOwner, secondView, _) = Store.OpenMapping(path, Length);
            using (secondOwner)
            using (secondView)
            {
                Assert.AreEqual((byte)42, secondView.ReadByte(4096));
                secondView.Write(8191, (byte)7);
            }

            Assert.AreEqual((byte)7, view.ReadByte(8191));
        }

        var entry = Store.EnumerateEntries(_subject.Directory, "*.mlix").Single();
        Assert.AreEqual(path, entry.Path);
        Assert.AreEqual(Length, entry.Length);
    }

    [TestMethod]
    [DataRow("File")]
    [DataRow("Memory")]
    public void Delete_OfAMappedName_RemovesTheNameAndKeepsTheMappingReadable(string kind)
    {
        Use(kind);
        var path = Named("a.mlix");
        var (owner, view, _) = Store.CreateMapping(path, Length, deleteOnClose: false);
        using (owner)
        using (view)
        {
            view.Write(0, (byte)9);
            Store.Delete(path);

            Assert.IsFalse(Store.Exists(path));
            Assert.IsNull(Store.TryGetLength(path));
            Assert.AreEqual((byte)9, view.ReadByte(0));
        }
    }

    [TestMethod]
    [DataRow("File")]
    [DataRow("Memory")]
    public void Delete_OfAMissingName_DoesNothing(string kind)
    {
        Use(kind);

        Store.Delete(Named("missing.mlix"));

        Assert.ThrowsExactly<FileNotFoundException>(() => Store.RequireExists(Named("missing.mlix")));
    }

    [TestMethod]
    [DataRow("File")]
    [DataRow("Memory")]
    public void Move_RenamesAndRefusesAnExistingDestination(string kind)
    {
        Use(kind);
        var source = Named("a.mlix");
        var destination = Named("a.mlix.retired-1");
        CreateClosed(source, marker: 5);
        CreateClosed(Named("taken.mlix"), marker: 6);

        Store.Move(source, destination);

        Assert.IsFalse(Store.Exists(source));
        Assert.AreEqual((byte)5, ReadMarker(destination));
        Assert.Throws<IOException>(() => Store.Move(destination, Named("taken.mlix")));
        Assert.AreEqual((byte)5, ReadMarker(destination));
        Assert.Throws<FileNotFoundException>(() => Store.Move(source, Named("b.mlix")));
    }

    [TestMethod]
    [DataRow("File")]
    [DataRow("Memory")]
    public void Create_OverAnExistingName_ReplacesItWithAnEmptyBlock(string kind)
    {
        Use(kind);
        var path = Named("a.mlix");
        CreateClosed(path, marker: 3);

        var (owner, view, _) = Store.CreateMapping(path, Length * 2, deleteOnClose: false);
        using (owner)
        using (view)
        {
            Assert.AreEqual((byte)0, view.ReadByte(0));
        }

        Assert.AreEqual(Length * 2, Store.TryGetLength(path));
    }

    [TestMethod]
    [DataRow("File")]
    [DataRow("Memory")]
    public void DeleteOnClose_Block_LeavesNothingOnceItsMappingIsReleased(string kind)
    {
        Use(kind);
        var path = Named("scratch.mlix");
        var (owner, view, _) = Store.CreateMapping(path, Length, deleteOnClose: true);
        view.Write(0, (byte)1);
        view.SafeMemoryMappedViewHandle.Dispose();
        owner.Dispose();

        Assert.IsFalse(Store.Exists(path));
        Assert.IsEmpty(Store.EnumerateEntries(_subject.Directory, "*"));
    }

    [TestMethod]
    [DataRow("File")]
    [DataRow("Memory")]
    public void OwnerLock_IsExclusiveUntilReleased_AndItsNamePersists(string kind)
    {
        Use(kind);
        var block = Named("a.mlix");

        using (var first = Store.TryAcquireOwner(block))
        {
            Assert.IsNotNull(first);
            Assert.IsNull(Store.TryAcquireOwner(block));
        }

        using var again = Store.TryAcquireOwner(block);
        Assert.IsNotNull(again);
        Assert.IsTrue(Store.Exists(BlockOwnerLock.LockPathFor(block)));
    }

    [TestMethod]
    [DataRow("File")]
    [DataRow("Memory")]
    public void EnumerateEntries_ListsOnlyMatchingNamesInTheDirectory(string kind)
    {
        Use(kind);
        var block = Named("a.mlix");
        CreateClosed(block, marker: 1);
        CreateClosed(Named("a.mlix.retired-1"), marker: 1);
        using (Store.TryAcquireOwner(block))
        {
            CollectionAssert.AreEquivalent(new[] { block },
                Store.EnumerateEntries(_subject.Directory, "*.mlix").Select(entry => entry.Path).ToArray());
            CollectionAssert.AreEquivalent(new[] { Named("a.mlix.retired-1") },
                Store.EnumerateEntries(_subject.Directory, "a.mlix.retired-*").Select(entry => entry.Path).ToArray());
        }
    }

    [TestMethod]
    [DataRow("File")]
    [DataRow("Memory")]
    public void MissingDirectory_HasNoEntriesNoLockAndNoNamedBlocks(string kind)
    {
        Use(kind);
        var missing = Path.Combine(_subject.Directory, "missing");

        Assert.IsFalse(Store.DirectoryExists(missing));
        Assert.Throws<DirectoryNotFoundException>(() => Store.EnumerateEntries(missing, "*").ToList());
        Assert.IsNull(Store.TryAcquireOwner(Path.Combine(missing, "a.mlix")));
        Assert.Throws<DirectoryNotFoundException>(
            () => Store.CreateMapping(Path.Combine(missing, "a.mlix"), Length, deleteOnClose: false));
    }

    [TestMethod]
    [DataRow("File")]
    [DataRow("Memory")]
    public void TryReadStart_ReadsWholePagesOnly(string kind)
    {
        Use(kind);
        var path = Named("a.mlix");
        CreateClosed(path, marker: 77);

        var page = new byte[4096];
        Assert.IsTrue(Store.TryReadStart(path, page));
        Assert.AreEqual((byte)77, page[0]);
        Assert.IsFalse(Store.TryReadStart(path, new byte[Length + 1]));
        Assert.Throws<FileNotFoundException>(() => Store.TryReadStart(Named("missing.mlix"), page));
    }

    [TestMethod]
    [DataRow("File")]
    [DataRow("Memory")]
    public void Block_CreatedInTheStore_ReopensValidated(string kind)
    {
        Use(kind);
        var path = Named("a.mlix");
        const ulong volumeSerial = 0x5EED;
        var request = new MftBlockProduceRequest
        {
            Volume = 'C',
            VolumeSerial = volumeSerial,
            BlockPath = path,
            Store = Store
        };
        using (var block = SyntheticBlock.Build(request, new SyntheticBlockOptions(),
                   [new SyntheticRow(5, ".", 5) { IsDirectory = true }]))
        {
            Assert.AreEqual(Store.PersistsBlocks, block.FlushesOnCompletion);
        }

        using var reopened = BlockFile.Open(Store, path, volumeSerial, out var validation);

        Assert.IsNull(validation);
        Assert.IsNotNull(reopened);
        Assert.AreSame(Store, reopened.Store);
    }

    void CreateClosed(string path, byte marker)
    {
        var (owner, view, _) = Store.CreateMapping(path, Length, deleteOnClose: false);
        using (owner)
        using (view)
        {
            view.Write(0, marker);
        }
    }

    byte ReadMarker(string path)
    {
        var (owner, view, _) = Store.OpenMapping(path, Length);
        using (owner)
        using (view)
        {
            return view.ReadByte(0);
        }
    }

    /// <summary>A store and a prepared directory in it, disposed together.</summary>
    sealed class StoreUnderTest(BlockStore store, string directory, IDisposable owner) : IDisposable
    {
        internal BlockStore Store { get; } = store;
        internal string Directory { get; } = directory;

        internal static StoreUnderTest Create(string kind)
        {
            if (kind == "File")
            {
                // aislop-ignore-next-line dotnet/IDISP001 -- ownership moves to the returned StoreUnderTest, which disposes it
                var temporary = new TempDirectory("mftlib-block-store", create: false);
                FileBlockStore.Instance.PrepareDirectory(temporary.Path);
                return new StoreUnderTest(FileBlockStore.Instance, temporary.Path, temporary);
            }

            // aislop-ignore-next-line dotnet/IDISP001 -- ownership moves to the returned StoreUnderTest, which disposes it
            var memory = new MemoryBlockStore(new FakeTimeProvider());
            var directory = Path.Combine(Path.GetTempPath(), $"mftlib-memory-store-{Guid.NewGuid():N}");
            memory.PrepareDirectory(directory);
            return new StoreUnderTest(memory, directory, memory);
        }

        public void Dispose() => owner.Dispose();
    }
}
