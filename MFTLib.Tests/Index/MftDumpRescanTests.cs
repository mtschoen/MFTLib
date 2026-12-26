using System.Runtime.CompilerServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A dump source opens its file anew for every scan: a rescan loads whatever the path then
///     names, a rescan that fails or is cancelled keeps the last good snapshot, and no two scans
///     share an opened input.
/// </summary>
[TestClass]
[TestCategory("DumpFile")]
public sealed class MftDumpRescanTests : IDisposable
{
    const string NotesPath = "dump:/D/documents/Notes.txt";
    const string RenamedPath = "dump:/D/documents/Renamed.txt";
    const string InvalidFixupMessage = "The dump contains an invalid MFT record fixup.";

    TempDirectory _tempDirectory = null!;
    string TemporaryDirectoryPath => _tempDirectory.Path;

    [TestInitialize]
    public void Initialize()
    {
        _tempDirectory = new TempDirectory("mftlib-dump", create: false);
    }

    public void Dispose()
    {
        _tempDirectory.Dispose();
    }

    [TestMethod]
    [DataRow(1024)]
    [DataRow(4096)]
    public async Task Rescan_AfterThePathIsReplaced_PublishesTheNewFilesRecords(int replacementRecordSize)
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Standard());
        await using var index = await OpenAsync(MftIndexSources.FromMftDumpFile(path, 'D'));
        Assert.IsNotNull(index.Find(NotesPath, TestContext.CancellationToken));

        await File.WriteAllBytesAsync(path, Renamed(replacementRecordSize), TestContext.CancellationToken);
        await index.RescanAsync(CancellationToken.None);

        Assert.IsNull(index.Find(NotesPath, TestContext.CancellationToken));
        Assert.AreEqual(33L, index.Find(RenamedPath, TestContext.CancellationToken)!.Value.Size);
        var root = index.Status;
        Assert.AreEqual(RootState.Ready, root.State);
        Assert.IsNull(root.Failure);
        Assert.IsFalse(root.Watch.IsSupported);
    }

    [TestMethod]
    public async Task Rescan_OfARejectedReplacement_FailsWithItsMessageAndKeepsTheOldRecords()
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Standard());
        await using var index = await OpenAsync(MftIndexSources.FromMftDumpFile(path, 'D'));
        var invalid = MftDumpFixture.Standard();
        invalid[(7 * 1024) + 510] ^= 0xFF;

        await File.WriteAllBytesAsync(path, invalid, TestContext.CancellationToken);
        var failure = await RootResultAssertions.FailureAsync<InvalidOperationException>(
            () => index.RescanAsync(CancellationToken.None));

        Assert.IsInstanceOfType<InvalidOperationException>(failure);
        Assert.IsInstanceOfType<InvalidDataException>(failure.InnerException);
        Assert.AreEqual(InvalidFixupMessage, failure.InnerException.Message);
        Assert.AreEqual($"Root D was not rescanned: {InvalidFixupMessage}", failure.Message);
        Assert.AreEqual(11L, index.Find(NotesPath, TestContext.CancellationToken)!.Value.Size, "the last good block still answers queries");
        var root = index.Status;
        Assert.AreEqual(RootState.Ready, root.State);
        Assert.AreEqual(InvalidFixupMessage, root.Failure?.Message);

        await File.WriteAllBytesAsync(path, Renamed(1024), TestContext.CancellationToken);
        await index.RescanAsync(CancellationToken.None);

        Assert.IsNotNull(index.Find(RenamedPath, TestContext.CancellationToken));
        Assert.IsNull(index.Status.Failure, "a later good rescan clears the failure");
    }

    [TestMethod]
    public async Task Rescan_OfADeletedDump_FailsAndKeepsTheOldRecords()
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Standard());
        await using var index = await OpenAsync(MftIndexSources.FromMftDumpFile(path, 'D'));

        File.Delete(path);
        var failure = await RootResultAssertions.FailureAsync<InvalidOperationException>(
            () => index.RescanAsync(CancellationToken.None));

        Assert.IsInstanceOfType<IOException>(failure.InnerException);
        Assert.StartsWith("Failed to open file. Error: ", failure.InnerException.Message);
        Assert.IsNotNull(index.Find(NotesPath, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task Rescan_Cancelled_KeepsTheOldRecords()
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Standard());
        await using var index = await OpenAsync(MftIndexSources.FromMftDumpFile(path, 'D'));
        await File.WriteAllBytesAsync(path, Renamed(1024), TestContext.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => index.RescanAsync(cancellation.Token));
        Assert.IsNotNull(index.Find(NotesPath, TestContext.CancellationToken));
        Assert.IsNull(index.Find(RenamedPath, TestContext.CancellationToken));
        Assert.AreEqual(RootState.Ready, index.Status.State);
    }

    [TestMethod]
    public async Task Rescan_CancelledWhileItsRecordsAreRead_KeepsTheOldRecordsAndReleasesTheInput()
    {
        var token = TestContext.CancellationToken;
        var originalContent = "first-notes"u8.ToArray();
        var originalRecords = MftDumpFixture.StandardRecords();
        originalRecords[7] = originalRecords[7] with { Content = originalContent };
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Build(1024, 16, originalRecords));
        var originalPath = path + ".original";
        using var cancellation = new CancellationTokenSource();
        Action cancelRescan = cancellation.Cancel;
        var armed = new StrongBox<int>();
        var cancelledInScanning = new StrongBox<int>();
        var progress = new SynchronousProgress<IndexScanProgress>(sample =>
        {
            if (Volatile.Read(ref armed.Value) == 1 &&
                sample.Phase == IndexScanPhase.Scanning &&
                Interlocked.Exchange(ref cancelledInScanning.Value, 1) == 0)
            {
                cancelRescan();
            }
        });
        var index = await FileIndex.OpenAsync(new FileIndexOptions
        {
            BlockStore = MemoryBlockDirectory.Anonymous,
            MftSource = MftIndexSources.FromMftDumpFile(path, 'D'),
            ScanProgress = progress
        }, token);
        try
        {
            File.Move(path, originalPath);
            await File.WriteAllBytesAsync(path, Renamed(1024), token);
            Volatile.Write(ref armed.Value, 1);

            var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(
                () => index.RescanAsync(cancellation.Token));
            Assert.AreEqual(1, Volatile.Read(ref cancelledInScanning.Value), "the rescan reached its Scanning callback");
            Assert.AreEqual(cancellation.Token, cancelled.CancellationToken);

            var notes = index.Find(NotesPath, token);
            Assert.IsNotNull(notes);
            Assert.IsNull(index.Find(RenamedPath, token));
            CollectionAssert.AreEqual(originalContent, await ReadSingleInlineAsync(index, notes.Value, token));
            BlockFileHoldAssertions.AssertNotHeld(path);
        }
        finally
        {
            // Disposed here even when a check fails, so the fixture's cleanup never meets an open dump handle.
            await index.DisposeAsync();
        }

        BlockFileHoldAssertions.AssertNotHeld(originalPath);
        await using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.IsGreaterThan(0, exclusive.Length);
    }

    [TestMethod]
    public async Task Open_TwoIndexesFromOneSourceAtOnce_EachScanOpensItsOwnInput()
    {
        var token = TestContext.CancellationToken;
        var firstContent = "first-notes"u8.ToArray();
        var secondContent = "second-file-content"u8.ToArray();
        var firstRecords = MftDumpFixture.StandardRecords();
        firstRecords[7] = firstRecords[7] with { Content = firstContent };
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Build(1024, 16, firstRecords));
        var source = MftIndexSources.FromMftDumpFile(path, 'D');

        var firstOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstProgress = new SynchronousProgress<IndexScanProgress>(sample =>
        {
            if (sample.Phase == IndexScanPhase.Indexing && firstOpened.TrySetResult())
            {
                releaseFirst.Task.WaitAsync(token).GetAwaiter().GetResult();
            }
        });
        var secondProgress = new SynchronousProgress<IndexScanProgress>(sample =>
        {
            if (sample.Phase == IndexScanPhase.Indexing)
            {
                secondOpened.TrySetResult();
            }
        });

        Task<FileIndex> firstTask;
        Task<FileIndex> secondTask;
        try
        {
            firstTask = FileIndex.OpenAsync(new FileIndexOptions
            {
                BlockStore = MemoryBlockDirectory.Anonymous,
                MftSource = source,
                ScanProgress = firstProgress
            }, token);
            await firstOpened.Task.WaitAsync(token);

            File.Move(path, path + ".original");
            var secondRecords = MftDumpFixture.StandardRecords();
            secondRecords[7] = secondRecords[7] with { Content = secondContent };
            await File.WriteAllBytesAsync(path, MftDumpFixture.Build(1024, 16, secondRecords), token);

            secondTask = FileIndex.OpenAsync(new FileIndexOptions
            {
                BlockStore = MemoryBlockDirectory.Anonymous,
                MftSource = source,
                ScanProgress = secondProgress
            }, token);
            if (Environment.ProcessorCount >= 2)
            {
                await secondOpened.Task.WaitAsync(token);
            }
        }
        finally
        {
            releaseFirst.TrySetResult();
        }

        var opened = await Task.WhenAll(firstTask, secondTask).WaitAsync(token);
        await using var secondIndex = opened[1];
        await using (var firstIndex = opened[0])
        {
            var firstEntry = firstIndex.Find(NotesPath, token)!.Value;
            var secondEntry = secondIndex.Find(NotesPath, token)!.Value;
            Assert.AreEqual(firstContent.Length, firstEntry.Size);
            Assert.AreEqual(secondContent.Length, secondEntry.Size);
            CollectionAssert.AreEqual(firstContent, await ReadSingleInlineAsync(firstIndex, firstEntry, token));
            CollectionAssert.AreEqual(secondContent, await ReadSingleInlineAsync(secondIndex, secondEntry, token));
        }

        Assert.AreEqual(RootState.Ready, secondIndex.Status.State);
        var remainingEntry = secondIndex.Find(NotesPath, token)!.Value;
        Assert.AreEqual(secondContent.Length, remainingEntry.Size,
            "one index's disposal leaves the other's block mapped");
        CollectionAssert.AreEqual(secondContent, await ReadSingleInlineAsync(secondIndex, remainingEntry, token));
    }

    [TestMethod]
    public async Task Open_TwoSourcesWithTheSameKey_StayIndependent()
    {
        var first = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Standard(), "first.mft");
        var second = MftDumpFixture.WriteFile(TemporaryDirectoryPath, Renamed(4096), "second.mft");
        await using var firstIndex = await OpenAsync(MftIndexSources.FromMftDumpFile(first, 'D'));
        await using var secondIndex = await OpenAsync(MftIndexSources.FromMftDumpFile(second, 'd'));

        await File.WriteAllBytesAsync(first, Renamed(1024), TestContext.CancellationToken);
        await secondIndex.RescanAsync(CancellationToken.None);

        Assert.IsNotNull(firstIndex.Find(NotesPath, TestContext.CancellationToken), "the first index was not rescanned");
        Assert.IsNull(firstIndex.Find(RenamedPath, TestContext.CancellationToken));
        Assert.IsNotNull(secondIndex.Find(RenamedPath, TestContext.CancellationToken));
        Assert.IsNull(secondIndex.Find(NotesPath, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task StartWatching_OnAFactoryDumpSource_IsNotApplicable()
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Standard());
        await using var index = await OpenAsync(MftIndexSources.FromMftDumpFile(path, 'D'));

        await RootResultAssertions.NotApplicableAsync(() => index.StartWatchingAsync(CancellationToken.None));
    }

    static async Task<byte[]> ReadSingleInlineAsync(FileIndex index, FileEntry entry, CancellationToken cancellationToken)
    {
        byte[]? content = null;
        var result = await index.ReadInlineContentAsync([entry], answer =>
        {
            Assert.AreEqual(InlineContentOutcome.Returned, answer.Outcome);
            content = answer.Content.ToArray();
        }, cancellationToken);
        Assert.AreEqual(RootOperationOutcome.Succeeded, result.Outcome, result.Exception?.ToString());
        Assert.IsNotNull(content);
        return content;
    }

    static Task<FileIndex> OpenAsync(MftIndexSource source) => FileIndex.OpenAsync(new FileIndexOptions
    {
        BlockStore = MemoryBlockDirectory.Anonymous,
        MftSource = source
    }, CancellationToken.None);

    // The standard tree with record 7 renamed and resized, at either record size.
    static byte[] Renamed(int recordSize)
    {
        var records = MftDumpFixture.StandardRecords();
        records[7] = new DumpRecord("Renamed.txt", 6) { Size = 33 };
        return MftDumpFixture.Build(recordSize, 16, records);
    }

    public TestContext TestContext { get; set; } = null!;
}
