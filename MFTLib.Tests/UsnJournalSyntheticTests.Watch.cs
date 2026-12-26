using System.ComponentModel;
using System.Runtime.InteropServices;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class UsnJournalSyntheticTests
{
    // --- WatchUsnJournalBatch (direct native calls; the success path uses the
    // overlapped ERROR_IO_PENDING → GetOverlappedResult branch via injection) ---

    [TestMethod]
    public void WatchUsnJournal_SyntheticSuccess_ParsesEntries()
    {
        QueueSuccess(UsnReadBuffers.Build(2500, (300, 5, 2400, 0x00000100u, "watched.txt")));
        using var volume = FakeVolumeHandle.OpenVolume('C', out var volumeHandle);
        var resultPtr =
            UncancelableUsnWatch.Read(volumeHandle, Cursor.NextUsn, Cursor.JournalIdentifier);
        var result = Marshal.PtrToStructure<UsnJournalResultNative>(resultPtr);
        MFTLibNative.NativeFreeUsnJournalResult(resultPtr);
        Assert.AreEqual(1UL, result.EntryCount);
        Assert.AreEqual(2500L, result.NextUsn);
    }

    [TestMethod]
    public void WatchUsnJournal_OverlappedPending_CallsGetOverlappedResult()
    {
        // IO_PENDING WITHOUT abort → the watch takes the real GetOverlappedResult
        // path (on the fake handle it then fails, yielding a generic error). Covers
        // the non-abort branch of UsnGetOverlappedResult.
        NativeTestHooks.NativeSetUsnIoFailError(997 /*ERROR_IO_PENDING*/, 1);
        using var volume = FakeVolumeHandle.OpenVolume('C', out var volumeHandle);
        var resultPtr =
            UncancelableUsnWatch.Read(volumeHandle, Cursor.NextUsn, Cursor.JournalIdentifier);
        Assert.AreNotEqual(IntPtr.Zero, resultPtr);
        var result = Marshal.PtrToStructure<UsnJournalResultNative>(resultPtr);
        MFTLibNative.NativeFreeUsnJournalResult(resultPtr);
        Assert.AreEqual(0UL, result.EntryCount);
    }

    [TestMethod]
    public void QueryUsnJournal_NoInjection_FallsThroughToRealDeviceIoControl()
    {
        // With no scripted reply the query reaches the real DeviceIoControl on the fake handle,
        // which fails with ERROR_INVALID_HANDLE. Covers the real-syscall path without admin.
        const int errorInvalidHandle = 6;
        UseFakeHandle();
        using var volume = MftVolume.Open('C');
        var journal = volume.Journal;
        var exception = Assert.ThrowsExactly<Win32Exception>(() =>
            journal.QueryUsnJournalCursor());
        Assert.AreEqual(errorInvalidHandle, exception.NativeErrorCode);
    }

    [TestMethod]
    public void CancelUsnJournalWatch_HandleWithNoPendingRead_FindsNoRequestToCancel()
    {
        // CancelIoEx reports failure when the handle has no pending I/O to cancel.
        Assert.IsFalse(MFTLibNative.NativeCancelUsnJournalWatch(FakeVolumeHandle.Create()));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void WatchUsnJournal_OperationAborted_ReturnsEmptyAtOriginalCursor(bool pending)
    {
        NativeTestHooks.NativeSetUsnIoFailError(pending ? 997U : 995U, 1);
        if (pending)
        {
            NativeTestHooks.NativeSetUsnOverlappedAbort();
        }

        using var volume = FakeVolumeHandle.OpenVolume('C', out var volumeHandle);
        var resultPointer = UncancelableUsnWatch.Read(
            volumeHandle, Cursor.NextUsn, Cursor.JournalIdentifier);
        Assert.AreNotEqual(IntPtr.Zero, resultPointer);
        try
        {
            var result = Marshal.PtrToStructure<UsnJournalResultNative>(resultPointer);
            Assert.AreEqual(0UL, result.EntryCount);
            Assert.IsTrue(string.IsNullOrEmpty(result.ErrorMessage), result.ErrorMessage);
            Assert.AreEqual(Cursor.NextUsn, result.NextUsn);
            Assert.AreEqual(Cursor.JournalIdentifier, result.JournalIdentifier);
        }
        finally
        {
            MFTLibNative.NativeFreeUsnJournalResult(resultPointer);
        }
    }

    [TestMethod]
    public void WatchUsnJournal_ZeroLengthRecord_ReturnsEmptyAtAdvancedCursor()
    {
        QueueSuccess(BuildZeroLengthRecordBuffer(2500));
        using var volume = FakeVolumeHandle.OpenVolume('C', out var volumeHandle);
        var resultPointer = UncancelableUsnWatch.Read(
            volumeHandle, Cursor.NextUsn, Cursor.JournalIdentifier);
        var result = Marshal.PtrToStructure<UsnJournalResultNative>(resultPointer);
        MFTLibNative.NativeFreeUsnJournalResult(resultPointer);
        Assert.AreEqual(0UL, result.EntryCount);
        Assert.AreEqual(2500L, result.NextUsn);
    }

    [TestMethod]
    [DataRow(AllocationFailureOnReadBuffer, "allocate", DisplayName = "WatchUsnJournal_AllocFailOnReadBuffer_ReturnsError")]
    [DataRow(JournalNotActiveFailure, "not active", DisplayName = "WatchUsnJournal_JournalNotActive_ReturnsError")]
    [DataRow(DeleteInProgressFailure, "deletion", DisplayName = "WatchUsnJournal_DeleteInProgress_ReturnsError")]
    [DataRow(EntryDeletedFailure, "rescan", DisplayName = "WatchUsnJournal_EntryDeleted_ReturnsError")]
    [DataRow(GenericErrorFailure, "Error: 5", DisplayName = "WatchUsnJournal_GenericError_ReturnsErrorCode")]
    public void WatchUsnJournal_InjectedFailure_ReturnsExpectedMessage(int failure, string expected)
    {
        InjectUsnFailure(failure);
        using var volume = FakeVolumeHandle.OpenVolume('C', out var volumeHandle);
        var resultPointer =
            UncancelableUsnWatch.Read(volumeHandle, Cursor.NextUsn, Cursor.JournalIdentifier);
        var result = Marshal.PtrToStructure<UsnJournalResultNative>(resultPointer);
        MFTLibNative.NativeFreeUsnJournalResult(resultPointer);
        Assert.Contains(expected, result.ErrorMessage);
    }

    [TestMethod]
    public void WatchUsnJournal_AllocFailOnEvent_ReturnsError()
    {
        NativeTestHooks.NativeSetAllocFailCountdown(2); // skip read buffer, fail CreateEvent
        using var volume = FakeVolumeHandle.OpenVolume('C', out var volumeHandle);
        var resultPtr =
            UncancelableUsnWatch.Read(volumeHandle, Cursor.NextUsn, Cursor.JournalIdentifier);
        var result = Marshal.PtrToStructure<UsnJournalResultNative>(resultPtr);
        MFTLibNative.NativeFreeUsnJournalResult(resultPtr);
        Assert.IsTrue(result.ErrorMessage.Contains("event") || result.ErrorMessage.Contains("Error"));
    }

    [TestMethod]
    public void WatchUsnJournal_AllocFailOnEntryArray_ReportsTheFailureAtTheStartingCursor()
    {
        QueueSuccess(UsnReadBuffers.Build(2500, (300, 5, 2400, 0x00000100u, "watched.txt")));
        NativeTestHooks.NativeSetAllocFailCountdown(3);
        using var volume = FakeVolumeHandle.OpenVolume('C', out var volumeHandle);
        var resultPointer = UncancelableUsnWatch.Read(
            volumeHandle, Cursor.NextUsn, Cursor.JournalIdentifier);
        var result = Marshal.PtrToStructure<UsnJournalResultNative>(resultPointer);
        MFTLibNative.NativeFreeUsnJournalResult(resultPointer);
        Assert.AreEqual("Failed to allocate entry array", result.ErrorMessage);
        Assert.AreEqual(0UL, result.EntryCount);
        Assert.AreEqual(Cursor.NextUsn, result.NextUsn, "a batch that was not delivered must be read again");
    }

    [TestMethod]
    public void WatchUsnJournal_HandleEof_ReturnsEmpty()
    {
        NativeTestHooks.NativeSetUsnIoFailError(ERROR_HANDLE_EOF, 1);
        using var volume = FakeVolumeHandle.OpenVolume('C', out var volumeHandle);
        var resultPtr =
            UncancelableUsnWatch.Read(volumeHandle, Cursor.NextUsn, Cursor.JournalIdentifier);
        var result = Marshal.PtrToStructure<UsnJournalResultNative>(resultPtr);
        MFTLibNative.NativeFreeUsnJournalResult(resultPtr);
        Assert.AreEqual(0UL, result.EntryCount);
        Assert.IsTrue(string.IsNullOrEmpty(result.ErrorMessage));
    }

    [TestMethod]
    public async Task WatchUsnJournal_NativeError_ThrowsTheMessage()
    {
        UseFakeHandle();
        FileUtilities.Hooks._getWatchVolumeHandle = _ => FakeVolumeHandle.Create();
        NativeTestHooks.NativeSetUsnIoFailError(ERROR_JOURNAL_NOT_ACTIVE, 1);
        using var volume = MftVolume.Open('C');

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in volume.Journal.WatchUsnJournal(Cursor, TestContext.CancellationToken))
            {
            }
        });
        Assert.Contains("not active", exception.Message);
    }

    [TestMethod]
    public async Task WatchUsnJournal_ResultAllocationException_ThrowsNullResult()
    {
        UseFakeHandle();
        FileUtilities.Hooks._getWatchVolumeHandle = _ => FakeVolumeHandle.Create();
        NativeTestHooks.NativeSetAllocFailCountdown(-3);
        using var volume = MftVolume.Open('C');

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in volume.Journal.WatchUsnJournal(Cursor, TestContext.CancellationToken))
            {
            }
        });
        Assert.Contains("WatchUsnJournalBatch returned null", exception.Message);
    }

    [TestMethod]
    public async Task WatchUsnJournal_EmptyBatchThenEntry_YieldsTheEntryWithItsCursor()
    {
        UseFakeHandle();
        FileUtilities.Hooks._getWatchVolumeHandle = _ => FakeVolumeHandle.Create();
        QueueSuccess(UsnReadBuffers.Build(Cursor.NextUsn));
        QueueSuccess(UsnReadBuffers.Build(600, ((0xA9UL << 48) | 0x1246A1, 5, 550, 0x00000100u, "created.txt")));
        using var volume = MftVolume.Open('C');

        await using var enumerator = volume.Journal.WatchUsnJournal(Cursor, TestContext.CancellationToken).GetAsyncEnumerator(TestContext.CancellationToken);
        Assert.IsTrue(await enumerator.MoveNextAsync());

        var (entries, cursor) = enumerator.Current;
        Assert.AreEqual("created.txt", entries.Single().FileName);
        Assert.AreEqual(0x1246A1UL, entries[0].RecordNumber);
        Assert.AreEqual((ushort)0xA9, entries[0].SequenceNumber);
        Assert.AreEqual(Cursor.JournalIdentifier, cursor.JournalIdentifier);
        Assert.AreEqual(600L, cursor.NextUsn);
    }

    [TestMethod]
    public async Task WatchUsnJournal_TwoBatches_IssuesBlockingRequestsAtTheLatestCursor()
    {
        UseFakeHandle();
        FileUtilities.Hooks._getWatchVolumeHandle = _ => FakeVolumeHandle.Create();
        var first = QueuedUsnReads.QueueWithRequestCapture(
            UsnReadBuffers.Build(600, (100, 5, 550, 0x00000100u, "first.txt")));
        var second = QueuedUsnReads.QueueWithRequestCapture(
            UsnReadBuffers.Build(700, (200, 5, 650, 0x00000100u, "second.txt")));
        using var volume = MftVolume.Open('C');
        await using var enumerator = volume.Journal.WatchUsnJournal(Cursor, TestContext.CancellationToken)
            .GetAsyncEnumerator(TestContext.CancellationToken);

        Assert.IsTrue(await enumerator.MoveNextAsync());
        Assert.AreEqual(600L, enumerator.Current.Cursor.NextUsn);
        Assert.IsTrue(await enumerator.MoveNextAsync());
        Assert.AreEqual(700L, enumerator.Current.Cursor.NextUsn);

        AssertReadRequest(first, startUsn: 500, bytesToWaitFor: 1);
        AssertReadRequest(second, startUsn: 600, bytesToWaitFor: 1);
    }

    static void AssertReadRequest(IntPtr capture, long startUsn, ulong bytesToWaitFor)
    {
        var request = Marshal.PtrToStructure<QueuedUsnReads.ReadRequest>(capture);
        Assert.AreEqual(startUsn, request.StartUsn);
        Assert.AreEqual(bytesToWaitFor, request.BytesToWaitFor);
        Assert.AreEqual(0u, request.ReturnOnlyOnClose);
        Assert.AreEqual(uint.MaxValue, request.ReasonMask);
        Assert.AreEqual(Cursor.JournalIdentifier, request.JournalIdentifier);
        Assert.AreEqual(0UL, request.Timeout);
        Assert.AreEqual((ushort)2, request.MinimumMajorVersion);
        Assert.AreEqual((ushort)2, request.MaximumMajorVersion);
    }
}
