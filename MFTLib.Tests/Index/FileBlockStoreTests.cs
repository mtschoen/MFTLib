using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class FileBlockStoreTests
{
    [TestMethod]
    public void CreateMapping_UnlinkThrows_ReleasesTheMappingAndPropagates()
    {
        using var directory = new TempDirectory("mftlib-file-store-unlink-failure");
        var path = Path.Combine(directory.Path, "scratch.mlix");
        var failure = new IOException("unlink failed");
        var store = new FileBlockStore(_ => throw failure);

        var thrown = Assert.ThrowsExactly<IOException>(() => store.CreateMapping(path, 4096, deleteOnClose: true));

        Assert.AreSame(failure, thrown);
        File.Delete(path);
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public void CreateMapping_DeleteOnClose_UnlinksTheMappedPathOnce()
    {
        using var directory = new TempDirectory("mftlib-file-store-unlink");
        var path = Path.Combine(directory.Path, "scratch.mlix");
        var unlinkedPaths = new List<string>();
        var store = new FileBlockStore(unlinkedPaths.Add);

        var (owner, view, _) = store.CreateMapping(path, 4096, deleteOnClose: true);
        using (owner)
        using (view)
        {
            Assert.AreSequenceEqual([path], unlinkedPaths);
        }
    }

    [TestMethod]
    public void CreateMapping_OrdinaryMapping_DoesNotUnlink()
    {
        using var directory = new TempDirectory("mftlib-file-store-no-unlink");
        var path = Path.Combine(directory.Path, "block.mlix");
        var unlinkCalls = 0;
        var store = new FileBlockStore(_ => unlinkCalls++);

        var (owner, view, _) = store.CreateMapping(path, 4096, deleteOnClose: false);
        using (owner)
        using (view)
        {
            Assert.AreEqual(0, unlinkCalls);
            Assert.IsTrue(File.Exists(path));
        }
    }

    [TestMethod]
    public void Extend_AReadOnlyBackingHandle_FailsAndClosesTheHandle()
    {
        using var temporary = new TempFile("mftlib-extend-read-only");
        using var handle = File.OpenHandle(temporary.Path, access: FileAccess.Read);

        var failure = Assert.Throws<Exception>(() => FileMapping.Extend(handle, 8192));

        Assert.IsTrue(failure is IOException or UnauthorizedAccessException, failure.GetType().Name);
        Assert.IsTrue(handle.IsClosed);
        Assert.AreEqual(0L, new FileInfo(temporary.Path).Length);
    }
}
