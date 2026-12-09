using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A public <see cref="BlockFile.Flush" /> holds the view for its whole duration, so a racing
///     <see cref="BlockFile.Dispose" /> waits for it rather than unmapping between two ranges.
///     Both platform flush seams are replaced, so the test drives whichever one the host uses.
/// </summary>
[TestClass]
public class BlockFileFlushDisposalRaceTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void Flush_DisposeBeginsInsideARangeFlush_DisposeWaitsForTheFlush()
    {
        RunRace(holdInsideRangeFlush: true);
    }

    [TestMethod]
    public void Flush_DisposeBeginsInsideTheRangeCallback_DisposeWaitsForTheFlush()
    {
        RunRace(holdInsideRangeFlush: false);
    }

    void RunRace(bool holdInsideRangeFlush)
    {
        using var builder = new SyntheticBlockBuilder(onDisk: true);
        var block = builder.OpenForWriting();
        block.Hooks._flushRangeBytes = Environment.SystemPageSize;

        var held = new TestGate();
        var releaseFlush = new TestGate();
        var disposeStarted = new TestGate();
        var holdOnce = 0;
        void HoldFirst()
        {
            if (Interlocked.Exchange(ref holdOnce, 1) == 0)
            {
                held.MarkEntered();
                releaseFlush.WaitForRelease(TestContext.CancellationToken);
            }
        }

        block.Hooks._flushViewRange = (_, _) =>
        {
            if (holdInsideRangeFlush)
            {
                HoldFirst();
            }

            return 0;
        };
        block.Hooks._synchronizeViewRange = (_, _, _) =>
        {
            if (holdInsideRangeFlush)
            {
                HoldFirst();
            }

            return 0;
        };
        var disposeWillWait = false;
        block.Hooks._disposeStarted = willWait =>
        {
            disposeWillWait = willWait;
            disposeStarted.MarkEntered();
        };

        Task? disposeTask = null;
        var flushTask = Task.Run(() => block.Flush(_ =>
        {
            if (!holdInsideRangeFlush)
            {
                HoldFirst();
            }
        }), TestContext.CancellationToken);
        try
        {
            // the flush never reached the hold point, so the race was never set up
            held.Entered.Wait(TestContext.CancellationToken);

            disposeTask = Task.Run(block.Dispose, TestContext.CancellationToken);
            // dispose never began, so the race was never set up
            disposeStarted.Entered.Wait(TestContext.CancellationToken);
            Assert.IsTrue(disposeWillWait,
                "dispose found no in-flight access to wait for, so a flush was not holding the block");

            releaseFlush.Release();

            // the in-flight flush never finished
            flushTask.Wait(TestContext.CancellationToken);
            // dispose never finished after the flush left the block
            disposeTask.Wait(TestContext.CancellationToken);
            Assert.ThrowsExactly<ObjectDisposedException>(() => block.Flush(null));
        }
        finally
        {
            releaseFlush.Release();
            // cleanup drain: the test token may already be cancelled, and the tasks must still finish before the block goes
            // one aggregate wait: a failed task throws only after both have finished, so the builder never deletes a mapped file
            Task[] pending = disposeTask is null ? [flushTask] : [flushTask, disposeTask];
            Task.WaitAll(pending, CancellationToken.None);
        }
    }
}
