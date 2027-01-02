using System.Diagnostics.CodeAnalysis;
using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     The handle contract after a snapshot is released: every documented read throws
///     <see cref="ObjectDisposedException" />, <see cref="FileEntry.IsDisposed" /> reports it,
///     and <see cref="FileEntry.IsValid" /> keeps answering its own separate question.
/// </summary>
[TestClass]
[SuppressMessage("Design", "CA1001",
    Justification = "The [TestCleanup] method releases the snapshot and disposes the builder, the " +
                     "MSTest-idiomatic disposal path this test project uses throughout; adding " +
                     "IDisposable to the test class itself would duplicate that lifecycle.")]
public class FileEntryDisposalTests
{
    static readonly DateTime Moment = new(2026, 9, 13, 0, 0, 0, DateTimeKind.Utc);

    SyntheticBlockBuilder _builder = null!;
    RootBlock[] _snapshot = null!;
    FileEntry _entry;

    [TestInitialize]
    public void Initialize()
    {
        _builder = new SyntheticBlockBuilder();
        var root = _builder.AddRoot();
        var documents = _builder.AddRow("Documents", root, RowFlags.InUse | RowFlags.Directory, 0, Moment,
            sequenceNumber: 0);
        var readme = _builder.AddRow("readme.md", documents, RowFlags.InUse, 5, Moment, sequenceNumber: 0);
        _builder.Complete(Moment);

        var block = _builder.OpenForReading(out _)!;
        _snapshot = [new RootBlock(new VolumeKey('T'), block, rootDirectoryPath: TestRootDirectory.For('T'))];
        _entry = FileEntry.Create(_snapshot[0], readme);
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _snapshot.ReleaseNowAsync();
        _builder.Dispose();
    }

    [TestMethod]
    public void IsDisposed_IsFalseWhileTheSnapshotIsLive()
    {
        Assert.IsFalse(_entry.IsDisposed);
        Assert.IsTrue(_entry.IsValid);
    }

    [TestMethod]
    public async Task IsDisposed_IsTrueOnceTheSnapshotIsReleased()
    {
        await _snapshot.ReleaseNowAsync();

        Assert.IsTrue(_entry.IsDisposed);
        Assert.IsTrue(_entry.IsValid, "IsValid answers whether the handle references a snapshot, not whether it is live");
    }

    [TestMethod]
    public void ToString_OnALiveEntry_NamesThePathAndTheRowKey()
    {
        var text = _entry.ToString();

        Assert.Contains("readme.md", text);
        Assert.Contains(_entry.RecordKey.ToString(), text);
    }

    [TestMethod]
    public async Task ToString_OnAnEntryPastTheMaximumPathDepth_FallsBackToTheNameAndKey()
    {
        using var builder = SyntheticBlockBuilder.ForDeepChains('T');
        var parent = builder.AddRoot();
        for (var depth = 0; depth <= BlockLayout.MaximumPathDepth; depth++)
        {
            parent = builder.AddRow("d" + depth, parent, RowFlags.InUse | RowFlags.Directory, 0, Moment,
                sequenceNumber: 0);
        }

        var deepest = builder.AddRow("deep.txt", parent, RowFlags.InUse, 1, Moment, sequenceNumber: 0);
        builder.Complete(Moment);
        RootBlock[] snapshot = [new RootBlock(new VolumeKey('T'), builder.OpenForReading(out _)!,
            rootDirectoryPath: TestRootDirectory.For('T'))];
        try
        {
            var entry = FileEntry.Create(snapshot[0], deepest);
            Assert.ThrowsExactly<InvalidDataException>(() => entry.Path);

            Assert.AreEqual($"deep.txt ({entry.RecordKey})", entry.ToString());
            Assert.Contains("deep.txt", new SearchQuery("x") { Subtree = entry }.ToString());
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task ToString_OnAnEntryWhoseRootHasNoRootDirectory_FallsBackToTheNameAndKey()
    {
        using var builder = new SyntheticBlockBuilder();
        var root = builder.AddRoot();
        var file = builder.AddRow("rootless.txt", root, RowFlags.InUse, 1, Moment, sequenceNumber: 0);
        builder.Complete(Moment);
        RootBlock[] snapshot = [new RootBlock(new VolumeKey('T'), builder.OpenForReading(out _)!)];
        try
        {
            var entry = FileEntry.Create(snapshot[0], file);
            Assert.ThrowsExactly<InvalidOperationException>(() => entry.Path);

            Assert.AreEqual($"rootless.txt ({entry.RecordKey})", entry.ToString());
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public void ToString_OnTheDefaultValue_DoesNotThrow()
    {
        Assert.AreEqual("<invalid FileEntry>", default(FileEntry).ToString());
    }

    [TestMethod]
    public async Task ToString_AfterTheSnapshotIsReleased_DoesNotThrow()
    {
        await _snapshot.ReleaseNowAsync();

        Assert.AreEqual("<disposed FileEntry>", _entry.ToString());
    }

    [TestMethod]
    public void SearchQueryToString_WithADefaultUnder_DoesNotThrow()
    {
        var query = new SearchQuery("readme") { Subtree = default(FileEntry) };

        Assert.Contains("<invalid FileEntry>", query.ToString());
    }

    [TestMethod]
    public void IsDisposed_IsFalseForTheDefaultValue()
    {
        var defaultEntry = default(FileEntry);

        Assert.IsFalse(defaultEntry.IsValid);
        Assert.IsFalse(defaultEntry.IsDisposed);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EveryDocumentedRead_ThrowsOnceTheSnapshotIsReleased(bool closeViewOnly)
    {
        if (closeViewOnly)
        {
            var borrows = new ViewBorrows();
            var view = new RootBlock(_snapshot[0].Root, _snapshot[0].Mapped, borrows,
                _snapshot[0].RootDirectoryPath, null, null);
            _entry = _entry.WithRootBlock(view);
            await borrows.CloseAndDrainAsync();
        }
        else
        {
            await _snapshot.ReleaseNowAsync();
        }
        var entry = _entry;

        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.Name);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.Size);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.IsSizeKnown);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.LastObservedSize);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.LastWriteTime);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.Attributes);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.IsDirectory);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.IsDeleted);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.RecordKey);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.Root);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.Path);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = entry.Parent);
        Assert.ThrowsExactly<ObjectDisposedException>(() => entry.Children(TestContext.CancellationToken));
        var failure = Assert.ThrowsExactly<ObjectDisposedException>(() => entry.OpenStream(FileAccess.Read));
        Assert.Contains(entry.ToString(), failure.Message);
    }

    public TestContext TestContext { get; set; } = null!;
}
