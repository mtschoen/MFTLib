using MFTLib.Index;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>The memory block store's owner-lock, directory and mapping edges, driven through its store contract.</summary>
[TestClass]
public sealed class MemoryBlockStoreEdgeTests : IDisposable
{
    readonly MemoryBlockStore _store = new(new FakeTimeProvider());
    readonly string _directory = Path.Combine(Path.GetTempPath(), $"mftlib-memory-edge-{Guid.NewGuid():N}");

    string BlockPath => Path.Combine(_directory, "Q-0000000000000001.mlix");

    string LockPath => BlockOwnerLock.LockPathFor(BlockPath);

    public void Dispose() => _store.Dispose();

    void StoreBlock(string path, long length)
    {
        var (owner, view, _) = _store.CreateMapping(path, length, deleteOnClose: false);
        owner.Dispose();
        view.Dispose();
    }

    [TestMethod]
    public void OwnerLock_HasLengthZeroAndABlockHasItsMappedLength()
    {
        _store.PrepareDirectory(_directory);
        StoreBlock(BlockPath, 8192);
        using var owner = _store.TryAcquireOwner(BlockPath);

        Assert.IsNotNull(owner);
        Assert.AreEqual(0L, _store.TryGetLength(LockPath));
        Assert.AreEqual(8192L, _store.TryGetLength(BlockPath));
        Assert.IsNull(_store.TryGetLength(Path.Combine(_directory, "missing.mlix")));
    }

    [TestMethod]
    public void TryAcquireOwner_RefusesAHeldLockAndABlockStoredUnderTheLockName()
    {
        _store.PrepareDirectory(_directory);
        var held = _store.TryAcquireOwner(BlockPath);
        Assert.IsNotNull(held);
        Assert.IsNull(_store.TryAcquireOwner(BlockPath));
        held.Dispose();
        using (var reacquired = _store.TryAcquireOwner(BlockPath))
        {
            Assert.IsNotNull(reacquired);
        }

        var otherBlock = Path.Combine(_directory, "R-0000000000000002.mlix");
        StoreBlock(BlockOwnerLock.LockPathFor(otherBlock), 4096);

        Assert.IsNull(_store.TryAcquireOwner(otherBlock));
    }

    [TestMethod]
    public void OwnerLock_DisposedTwice_DoesNotReleaseALaterHolder()
    {
        _store.PrepareDirectory(_directory);
        var first = _store.TryAcquireOwner(BlockPath);
        Assert.IsNotNull(first);
        first.Dispose();
        using var second = _store.TryAcquireOwner(BlockPath);
        Assert.IsNotNull(second);

        first.Dispose();

        Assert.IsNull(_store.TryAcquireOwner(BlockPath));
    }

    [TestMethod]
    public void HeldOwnerLock_RefusesDeleteMoveAndReplacement()
    {
        _store.PrepareDirectory(_directory);
        StoreBlock(BlockPath, 4096);
        using var owner = _store.TryAcquireOwner(BlockPath);
        Assert.IsNotNull(owner);
        var elsewhere = Path.Combine(_directory, "elsewhere.mlix");

        Assert.ThrowsExactly<IOException>(() => _store.Delete(LockPath));
        Assert.ThrowsExactly<IOException>(() => _store.Move(LockPath, elsewhere));
        Assert.ThrowsExactly<IOException>(() => _store.CreateMapping(LockPath, 4096, deleteOnClose: false));
        Assert.IsTrue(_store.Exists(LockPath));
        Assert.IsFalse(_store.Exists(elsewhere));
    }

    [TestMethod]
    public void CreateMapping_AtAPathWithNoDirectoryName_IsRefused()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.IsNull(Path.GetDirectoryName(root));

        Assert.ThrowsExactly<DirectoryNotFoundException>(() => _store.CreateMapping(root, 4096, deleteOnClose: false));
        Assert.IsFalse(_store.Exists(root));
    }

    [TestMethod]
    public void OpenMapping_OfAViewLongerThanTheSection_ThrowsAndLeavesTheBlockUsable()
    {
        _store.PrepareDirectory(_directory);
        StoreBlock(BlockPath, 4096);

        var failure = Assert.Throws<Exception>(() => _store.OpenMapping(BlockPath, 1 << 20));
        Assert.IsTrue(failure is UnauthorizedAccessException or ArgumentOutOfRangeException, failure.GetType().Name);

        var (owner, view, _) = _store.OpenMapping(BlockPath, 4096);
        owner.Dispose();
        view.Dispose();
        _store.Delete(BlockPath);
        Assert.IsFalse(_store.Exists(BlockPath));
    }
}
