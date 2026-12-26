using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A renamed-aside block file scheduled for deletion at release is best effort: a delete the store refuses leaves
///     a stale sibling for the next owner's sweep and never fails the release or the later paths.
/// </summary>
[TestClass]
public sealed class RootBlockReleaseDeleteFailureTests : IDisposable
{
    readonly MemoryBlockStore _memory = new(new FakeTimeProvider());
    readonly FaultingBlockStore _store;
    // Keeps the mapping reachable: its finalizer releases the block, and would otherwise race the test.
    RootBlock? _rootBlock;
    readonly string _directory = Path.Combine(Path.GetTempPath(), $"mftlib-release-delete-{Guid.NewGuid():N}");

    public RootBlockReleaseDeleteFailureTests() => _store = new FaultingBlockStore(_memory);

    public void Dispose()
    {
        GC.KeepAlive(_rootBlock);
        _memory.Dispose();
    }

    string Path1 => Path.Combine(_directory, "T-0000000000000001.mlix");

    RootBlockRelease CreateRelease()
    {
        _store.PrepareDirectory(_directory);
        _rootBlock = new RootBlock(new VolumeKey('T'),
            TestBlocks.Create(Path1, slotCapacity: 16, namePoolCapacity: 256, volumeSerial: 1, store: _store));
        return _rootBlock.ReleaseState;
    }

    void Retire(string path)
    {
        var (owner, view, _) = _store.CreateMapping(path, 4096, deleteOnClose: false);
        owner.Dispose();
        view.Dispose();
    }

    [TestMethod]
    [DataRow(typeof(IOException))]
    [DataRow(typeof(UnauthorizedAccessException))]
    public void Release_WhenOneScheduledDeleteIsRefused_StillDeletesTheNextPathAndCompletes(Type refusal)
    {
        var release = CreateRelease();
        var refused = Path.Combine(_directory, "T-0000000000000001.mlix.retired-1");
        var deleted = Path.Combine(_directory, "T-0000000000000001.mlix.retired-2");
        Retire(refused);
        Retire(deleted);
        _store.FailDelete = path => path == refused ? (Exception)Activator.CreateInstance(refusal, "refused")! : null;
        var diagnostics = new List<string>();
        release.ScheduleDeleteAt(refused, diagnostics.Add);
        release.ScheduleDeleteAt(deleted, diagnostics.Add);

        Assert.IsTrue(release.ReleaseUnborrowed());

        Assert.IsTrue(release.IsReleaseComplete);
        Assert.IsTrue(_store.Exists(refused), "the refused sibling is left for the next sweep");
        Assert.IsFalse(_store.Exists(deleted));
        Assert.HasCount(1, diagnostics);
        StringAssert.Contains(diagnostics[0], deleted);
    }

    [TestMethod]
    public void ClearScheduledDelete_BeforeAnythingWasScheduled_IsHarmless()
    {
        var release = CreateRelease();

        release.ClearScheduledDelete(Path.Combine(_directory, "never-scheduled.mlix"));

        Assert.IsTrue(release.ReleaseUnborrowed());
        Assert.IsTrue(release.IsReleaseComplete);
    }
}
