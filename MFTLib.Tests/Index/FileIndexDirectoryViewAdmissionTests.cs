using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class FileIndexDirectoryViewAdmissionTests : FileIndexDirectoryViewTestBase
{
    [TestMethod]
    public async Task QueryAdmission_WithCorruptPostings_ReturnsTheBorrow_Issue1535()
    {
        var cancellationToken = TestContext.CancellationToken;
        var index = await OpenViewAsync();
        var rootBlock = index.CurrentBlock!;
        Task disposal;
        int outstandingBorrows;
        try
        {
            var block = rootBlock.Block;
            var nameId = block.Rows[(int)SourceRow].NameId;
            // Invalidate the binding without refreshing it, so admission must descend through the damaged offsets.
            var writer = new BlockWriter(block);
            Assert.AreEqual(WriteRefusal.None, writer.TryRenameRow(SourceRow, "src2", 5));
            block.PostingOffsets[(int)nameId + 1] = block.PostingBaseRowCount + 1;

            var failure = Assert.ThrowsExactly<InvalidDataException>(() => index.RootEntry(cancellationToken));
            StringAssert.Contains(failure.Message, $"posting offsets for name {nameId}");
        }
        finally
        {
            outstandingBorrows = rootBlock.ReleaseState.Hooks.OutstandingBorrowCount;
            disposal = index.DisposeAsync().AsTask();
        }

        Assert.AreEqual(0, outstandingBorrows, "Disposal must not depend on finalizing a leaked borrow.");
        await disposal.WaitAsync(cancellationToken);
    }

    [TestMethod]
    public async Task QueryAdmission_WithCorruptNameEntry_ThrowsAndReturnsTheBorrow()
    {
        var cancellationToken = TestContext.CancellationToken;
        var diagnostics = new List<string>();
        var index = await FileIndex.OpenAsync(
            Options(RootKey.FromDirectory(SourcePath)) with { Diagnostics = diagnostics.Add },
            cancellationToken);
        var rootBlock = index.CurrentBlock!;
        Task disposal;
        int outstandingBorrows;
        try
        {
            var block = rootBlock.Block;
            var nameId = block.Rows[(int)SourceRow].NameId;
            // Invalidate the binding without refreshing it, so admission must re-descend through the damaged name entry.
            var writer = new BlockWriter(block);
            Assert.AreEqual(WriteRefusal.None, writer.TryRenameRow(SourceRow, "src2", 5));
            block.NameEntries[(int)nameId].LengthAndEncoding = 0;

            diagnostics.Clear();
            var rootFailure = Assert.ThrowsExactly<InvalidDataException>(() => index.RootEntry(cancellationToken));
            StringAssert.Contains(rootFailure.Message, $"corrupt name entry {nameId}");
            StringAssert.Contains(rootFailure.Message, block.Path);
            Assert.HasCount(1, diagnostics);
            Assert.AreEqual(rootFailure.Message, diagnostics[0]);
            Assert.AreEqual(0, rootBlock.ReleaseState.Hooks.OutstandingBorrowCount);

            diagnostics.Clear();
            var enumFailure = Assert.ThrowsExactly<InvalidDataException>(() =>
            {
                using var enumerator = index.EnumerateRows(new SearchQuery(null), cancellationToken).GetEnumerator();
            });
            StringAssert.Contains(enumFailure.Message, $"corrupt name entry {nameId}");
            StringAssert.Contains(enumFailure.Message, block.Path);
            Assert.HasCount(1, diagnostics);
            Assert.AreEqual(enumFailure.Message, diagnostics[0]);
        }
        finally
        {
            outstandingBorrows = rootBlock.ReleaseState.Hooks.OutstandingBorrowCount;
            disposal = index.DisposeAsync().AsTask();
        }

        Assert.AreEqual(0, outstandingBorrows, "Disposal must not depend on finalizing a leaked borrow.");
        await disposal.WaitAsync(cancellationToken);
    }

    [TestMethod]
    public async Task OpenAsync_DirectoryViewOverWarmStartedBlockWithCorruptNameEntry_Throws()
    {
        var cancellationToken = TestContext.CancellationToken;
        uint sourceNameId;
        string blockPath;
        await using (var initial = await OpenViewAsync())
        {
            var block = initial.CurrentBlock!.Block;
            sourceNameId = block.Rows[(int)SourceRow].NameId;
            blockPath = block.Path;
            block.NameEntries[(int)sourceNameId].LengthAndEncoding = 0;
        }

        var diagnostics = new List<string>();
        var failure = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            FileIndex.OpenAsync(
                Options(RootKey.FromDirectory(SourcePath)) with
                {
                    CacheMode = CacheMode.ExistingOnly,
                    Diagnostics = diagnostics.Add
                },
                cancellationToken));

        StringAssert.Contains(failure.Message, $"corrupt name entry {sourceNameId}");
        StringAssert.Contains(failure.Message, blockPath);
        CollectionAssert.Contains(diagnostics, failure.Message);
    }

    [TestMethod]
    public async Task QueryAdmission_CancelledDuringRedescent_ThrowsAndReturnsTheBorrow_Issue1535()
    {
        var cancellationToken = TestContext.CancellationToken;
        var index = await OpenViewAsync();
        var rootBlock = index.CurrentBlock!;
        Task disposal;
        int outstandingBorrows;
        try
        {
            var writer = new BlockWriter(rootBlock.Block);
            Assert.AreEqual(WriteRefusal.None, writer.TryRenameRow(SourceRow, "src2", 5));

            Assert.ThrowsExactly<OperationCanceledException>(() =>
            {
                using var queryCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                BeginQueryAndCancelDuringSelection(index, queryCancellation);
            });
        }
        finally
        {
            outstandingBorrows = rootBlock.ReleaseState.Hooks.OutstandingBorrowCount;
            disposal = index.DisposeAsync().AsTask();
        }

        Assert.AreEqual(0, outstandingBorrows, "Cancelled admission must return its snapshot borrow.");
        await disposal.WaitAsync(cancellationToken);
    }

    static void BeginQueryAndCancelDuringSelection(FileIndex index, CancellationTokenSource queryCancellation)
    {
        using var scope = index.BeginQuery(queryCancellation.Token, current =>
        {
            queryCancellation.Cancel();
            return current;
        });
    }
}
