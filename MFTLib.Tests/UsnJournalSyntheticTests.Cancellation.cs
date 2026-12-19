using System.Runtime.InteropServices;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class UsnJournalSyntheticTests
{
    [TestMethod]
    [DataRow(6u, -1, 6u, DisplayName = "failed wait preserves its error")]
    [DataRow(6u, -2, 6u, DisplayName = "failed cancellation preserves its error")]
    [DataRow(6u, -3, 1u, DisplayName = "unexpected wait result reports invalid function")]
    public async Task Watch_PendingPipeReadReportsWaitOrCancelFailure(uint injectedError, int mode, uint reportedError)
    {
        using var pipe = await IdleUsnPipe.CreateAsync();
        using var cancellation = new EventWaitHandle(true, EventResetMode.ManualReset);
        NativeTestHooks.NativeSetUsnIoFailError(injectedError, mode);

        var resultPointer = MFTLibNative.NativeWatchUsnJournalBatchCancelable(pipe.Handle, Cursor.NextUsn,
            Cursor.JournalIdentifier, cancellation.SafeWaitHandle);
        Assert.AreNotEqual(IntPtr.Zero, resultPointer);
        try
        {
            var result = Marshal.PtrToStructure<UsnJournalResultNative>(resultPointer);
            Assert.AreEqual($"FSCTL_READ_USN_JOURNAL watch failed. Error: {reportedError}", result.ErrorMessage);
            Assert.AreEqual(0UL, result.EntryCount);
            Assert.AreEqual(Cursor.NextUsn, result.NextUsn);
        }
        finally
        {
            MFTLibNative.NativeFreeUsnJournalResult(resultPointer);
        }
    }

    [TestMethod]
    public async Task Watch_AlreadyCancelled_EndsWithoutYieldingABatch()
    {
        UseFakeHandle();
        FileUtilities.Hooks._getWatchVolumeHandle = _ => FakeVolumeHandle.Create();
        using var volume = MftVolume.Open('C');
        var cancelled = new CancellationToken(true);
        await using var enumerator = volume.Journal.WatchUsnJournal(Cursor, cancelled).GetAsyncEnumerator(cancelled);

        Assert.IsFalse(await enumerator.MoveNextAsync());
    }

    [TestMethod]
    [DataRow(true, 1)]
    [DataRow(true, 2)]
    [DataRow(false, 1)]
    [DataRow(false, 2)]
    public async Task CloseWatchPipe_IdleNativeRead_EndsChannel(bool cancelBeforeIssue, int readNumber)
    {
        var pipe = await IdleUsnPipe.CreateAsync(readNumber);
        try
        {
            FileUtilities.Hooks._getVolumeHandle = pipe.BorrowHandle;
            JournalQueryFake.Serve(journalIdentifier: 7, nextUsn: 200);

            // The host's clock never advances, so the session can only end once the watch channel
            // has really stopped: the grace period that would otherwise end it never passes.
            var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: JournalBrokerHost.CreateDefault(new FakeTimeProvider()));
            try
            {
                var rootPipe = await harness.OpenWatchChannelAsync('C', new UsnJournalCursor(7, 200));
                Assert.AreEqual(BrokerFrameKind.CaughtUp, (await HostChannelHarness.ReadFrameAsync(cancellationToken: TestContext.CancellationToken, stream: rootPipe))?.Kind);
                if (readNumber == 2)
                {
                    await pipe.SendEmptyBatchAsync(201);
                }
                await IdleUsnPipe.AwaitSignalAsync(pipe.BeforeIssue, TestContext.CancellationToken);
                if (!cancelBeforeIssue)
                {
                    pipe.ContinueIssue.Set();
                    await IdleUsnPipe.AwaitSignalAsync(pipe.Issued, TestContext.CancellationToken);
                }

                // Closing the volume pipe is how a client stops a watch.
                await rootPipe.DisposeAsync();
                await IdleUsnPipe.AwaitSignalAsync(pipe.CancelAttempted, TestContext.CancellationToken);
                if (cancelBeforeIssue)
                {
                    Assert.IsFalse(IdleUsnPipe.CancelFoundRequest, "The regression must cancel before a request exists.");
                }
                pipe.ContinueIssue.Set();
                await harness.CloseControlAsync();
                await harness.Serve.WaitAsync(TestContext.CancellationToken);
            }
            finally
            {
                pipe.UnblockForCleanup();
                await harness.DisposeAsync();
            }
        }
        finally
        {
            FileUtilities.Hooks.ResetToDefaults();
            pipe.Dispose();
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Watch_IdleNativeRead_CancellationCompletes(bool beforeIssue)
    {
        var pipe = await IdleUsnPipe.CreateAsync(1);
        try
        {
            FileUtilities.Hooks._getVolumeHandle = pipe.BorrowHandle;
            using var volume = MftVolume.Open('C');
            using var cancellation = new CancellationTokenSource();
            var watch = ConsumeIdleWatchAsync(volume, cancellation.Token);
            try
            {
                await IdleUsnPipe.AwaitSignalAsync(pipe.BeforeIssue, TestContext.CancellationToken);
                if (!beforeIssue)
                {
                    pipe.ContinueIssue.Set();
                    await IdleUsnPipe.AwaitSignalAsync(pipe.Issued, TestContext.CancellationToken);
                }
                await cancellation.CancelAsync();
                pipe.ContinueIssue.Set();
                await watch.WaitAsync(TestContext.CancellationToken);
            }
            finally
            {
                pipe.UnblockForCleanup();
                await cancellation.CancelAsync();
                try
                {
                    await watch;
                }
                catch (InvalidOperationException) when (cancellation.IsCancellationRequested)
                {
                    // Closing the test pipe can fault the read during failed-test teardown.
                }
            }
        }
        finally
        {
            FileUtilities.Hooks.ResetToDefaults();
            pipe.Dispose();
        }
    }

    static async Task ConsumeIdleWatchAsync(MftVolume volume, CancellationToken token)
    {
        try
        {
            await foreach (var batch in volume.Journal.WatchUsnJournal(Cursor, token))
            {
                Assert.Fail($"Unexpected idle batch with {batch.Entries.Length} entries.");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
