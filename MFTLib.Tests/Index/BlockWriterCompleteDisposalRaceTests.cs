using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A <see cref="BlockWriter.Complete" /> admitted before disposal began finishes its flush
///     even when <see cref="BlockFile.Dispose" /> begins between the writer's access and the flush:
///     the flush runs under the access Complete already holds instead of asking for a second one.
/// </summary>
[TestClass]
public class BlockWriterCompleteDisposalRaceTests
{
    static readonly DateTime Moment = new(2026, 9, 29, 8, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void Complete_DisposeBeginsAfterItsAccess_FinishesTheFlushThenDisposeUnmaps()
    {
        using var builder = new SyntheticBlockBuilder(onDisk: true);
        var block = builder.OpenForWriting();
        var writer = new BlockWriter(block);

        var accessTaken = new TestGate();
        var releaseComplete = new TestGate();
        var disposeStarted = new TestGate();
        var disposeWillWait = false;
        writer.Hooks._completeAccessTaken = () =>
        {
            accessTaken.MarkEntered();
            releaseComplete.WaitForRelease(TestContext.CancellationToken);
        };
        block.Hooks._disposeStarted = willWait =>
        {
            disposeWillWait = willWait;
            disposeStarted.MarkEntered();
        };

        Task? disposeTask = null;
        var completeTask = Task.Run(() => writer.Complete(Moment, null, cancellationToken: TestContext.CancellationToken), TestContext.CancellationToken);
        try
        {
            // Complete never took its access, so the race was never set up
            accessTaken.Entered.Wait(TestContext.CancellationToken);

            disposeTask = Task.Run(block.Dispose, TestContext.CancellationToken);
            // dispose never began, so the race was never set up
            disposeStarted.Entered.Wait(TestContext.CancellationToken);
            Assert.IsTrue(disposeWillWait,
                "dispose found no in-flight access to wait for, so Complete was not holding the block");

            releaseComplete.Release();

            completeTask.Wait(TestContext.CancellationToken);
            Assert.AreEqual(TaskStatus.RanToCompletion, completeTask.Status,
                "Complete was admitted before disposal began and must finish its flush without throwing");
            // dispose never finished after Complete left the block
            disposeTask.Wait(TestContext.CancellationToken);
        }
        finally
        {
            releaseComplete.Release();
            completeTask.Wait(TestContext.CancellationToken);
            disposeTask?.Wait(TestContext.CancellationToken);
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
