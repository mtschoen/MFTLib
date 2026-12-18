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
