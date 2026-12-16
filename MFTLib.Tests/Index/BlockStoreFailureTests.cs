using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class BlockStoreFailureTests
{
    [TestMethod]
    [DataRow(typeof(IOException))]
    [DataRow(typeof(UnauthorizedAccessException))]
    public void TryDeleteFailedCreate_WhenTheDeleteFails_SwallowsItAndReportsNothingDeleted(Type faultType)
    {
        using var inner = new MemoryBlockStore(new FakeTimeProvider());
        var store = new FaultingBlockStore(inner);
        var directory = Path.GetTempPath();
        store.PrepareDirectory(directory);
        var path = Path.Combine(directory, "T-000000000BADF00D.mlix");
        using var view = store.CreateMapping(path, BlockLayout.HeaderRegionBytes, deleteOnClose: false).View;
        store.FailDelete = _ => (Exception)Activator.CreateInstance(faultType)!;
        var messages = new List<string>();

        store.TryDeleteFailedCreate(path, messages.Add);

        Assert.IsEmpty(messages);
        Assert.IsTrue(store.Exists(path));
    }

    [TestMethod]
    public void TryDeleteFailedCreate_WhenTheDeleteSucceeds_NamesTheBlockAndTheReasonInTheReport()
    {
        using var inner = new MemoryBlockStore(new FakeTimeProvider());
        var store = new FaultingBlockStore(inner);
        var directory = Path.GetTempPath();
        store.PrepareDirectory(directory);
        var path = Path.Combine(directory, "T-000000000BADF00D.mlix");
        using var view = store.CreateMapping(path, BlockLayout.HeaderRegionBytes, deleteOnClose: false).View;
        var messages = new List<string>();

        store.TryDeleteFailedCreate(path, messages.Add, "a test reason");

        Assert.IsFalse(store.Exists(path));
        Assert.HasCount(1, messages);
        Assert.Contains(path, messages[0]);
        Assert.Contains("a test reason", messages[0]);
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    public void CreateNamedMapping_OnAStoreThatIsNotTheFileStore_IsNotSupported()
    {
        using var inner = new MemoryBlockStore(new FakeTimeProvider());
        var store = new FaultingBlockStore(inner);

        Assert.ThrowsExactly<NotSupportedException>(() =>
            store.CreateNamedMapping(Path.Combine(Path.GetTempPath(), "T-0000000000000001.mlix"),
                BlockLayout.HeaderRegionBytes, deleteOnClose: false, "section", diagnostics: null));
    }

    [TestMethod]
    public void DeleteCached_OfAnUnselectedHashedNameWithAnUnreadableKey_LeavesItInPlaceAndReportsIt()
    {
        using var inner = new MemoryBlockStore(new FakeTimeProvider());
        var store = new FaultingBlockStore(inner);
        var directory = Path.Combine(Path.GetTempPath(), $"mftlib-unreadable-key-{Guid.NewGuid():N}");
        store.PrepareDirectory(directory);
        var hashed = Path.Combine(directory,
            CacheDirectory.BlockFileName(RootKey.FromDirectory(Path.Combine(Path.GetPathRoot(directory)!, "Stored")),
                0x0BADF00D));
        using var view = store.CreateMapping(hashed, BlockLayout.HeaderRegionBytes, deleteOnClose: false).View;
        var rejections = new List<CachedBlockRejection>();

        var results = CacheDirectory.DeleteCached(store, directory, roots: null, rejections.Add);

        Assert.IsEmpty(results);
        Assert.IsTrue(store.Exists(hashed));
        Assert.HasCount(1, rejections);
        Assert.AreEqual(hashed, rejections[0].Path);
        Assert.AreEqual("Unreadable block root key.", rejections[0].Message);
    }
}
