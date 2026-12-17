using System.ComponentModel;
using System.Runtime.InteropServices;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     Covers usn_journal.cpp WITHOUT admin, by injecting synthetic IOCTL responses
///     and failures through the native test seams (SetUsnIoSuccess / SetUsnIoFailError
///     / SetUsnOverlappedAbort). The native code parses our buffers exactly as it would
///     real kernel output, so the success, record-parse, grow, error, and watch/cancel
///     paths are all exercised with no elevated volume handle.
///     These replace the old RequiresAdmin USN tests that opened the live C: volume.
///     The genuinely-live integration smoke lives in UsnJournalLiveTests (LiveVolume).
/// </summary>
[TestClass]
[DoNotParallelize]
public partial class UsnJournalSyntheticTests
{
    // Win32 error constants (mirror the native error branches).
    // ReSharper disable InconsistentNaming -- Win32 error code naming convention
    const uint ERROR_HANDLE_EOF = 38;
    const uint ERROR_JOURNAL_DELETE_IN_PROGRESS = 1178;
    const uint ERROR_JOURNAL_NOT_ACTIVE = 1179;
    const uint ERROR_JOURNAL_ENTRY_DELETED = 1181;
    // ReSharper restore InconsistentNaming

    static readonly UsnJournalCursor Cursor = new(0xABCD, 500);

    [TestCleanup]
    public void Cleanup()
    {
        NativeTestHooks.NativeResetTestState();
        MFTLibNative.Hooks.ResetToDefaults();
        FileUtilities.Hooks.ResetToDefaults();
        Kernel32.Hooks.ResetToDefaults();
        JournalQueryFake.Reset();
        QueuedUsnReads.Release();
    }

    static void UseFakeHandle()
    {
        FileUtilities.Hooks._getVolumeHandle = _ => FakeVolumeHandle.Create();
    }

    static void UseDiskSpace(ulong totalBytes, ulong callerTotalAllocationUnits = 1,
        ulong actualAvailableAllocationUnits = 1, ulong callerAvailableAllocationUnits = 1)
    {
        Kernel32.Hooks._getDiskSpaceInformation = (rootPath, out diskSpaceInformation) =>
        {
            Assert.AreEqual(@"C:\", rootPath);
            diskSpaceInformation = new DiskSpaceInformation
            {
                ActualTotalAllocationUnits = totalBytes,
                ActualAvailableAllocationUnits = actualAvailableAllocationUnits,
                CallerTotalAllocationUnits = callerTotalAllocationUnits,
                CallerAvailableAllocationUnits = callerAvailableAllocationUnits,
                SectorsPerAllocationUnit = 1,
                BytesPerSector = 1
            };
            return 0;
        };
    }

    // Queues a synthetic IOCTL success buffer; keeps it alive until cleanup.
    static void QueueSuccess(byte[] data) => QueuedUsnReads.Queue(data);

    static byte[] BuildZeroLengthRecordBuffer(long nextUsn)
    {
        var data = new byte[sizeof(long) + 64];
        BitConverter.GetBytes(nextUsn).CopyTo(data, 0);
        return data;
    }

    // --- QueryUsnJournal: the managed query path, scripted through JournalQueryFake ---

    [TestMethod]
    public void QueryUsnJournal_SyntheticSuccess_ReturnsCursor()
    {
        UseFakeHandle();
        JournalQueryFake.Serve(journalIdentifier: 0xABCD, nextUsn: 5000);
        using var volume = MftVolume.Open('C');
        var cursor = volume.Journal.QueryUsnJournalCursor();
        Assert.AreEqual(0xABCDUL, cursor.JournalIdentifier);
        Assert.AreEqual(5000L, cursor.NextUsn);
    }

    [TestMethod]
    [DataRow((int)ERROR_JOURNAL_NOT_ACTIVE)]
    [DataRow((int)ERROR_JOURNAL_DELETE_IN_PROGRESS)]
    [DataRow(5)] // ERROR_ACCESS_DENIED
    public void QueryUsnJournal_IoctlFails_ThrowsTheWin32Error(int win32Error)
    {
        UseFakeHandle();
        JournalQueryFake.Fail(win32Error);
        using var volume = MftVolume.Open('C');
        var journal = volume.Journal;
        var exception = Assert.ThrowsExactly<Win32Exception>(() =>
            journal.QueryUsnJournalCursor());
        Assert.AreEqual(win32Error, exception.NativeErrorCode);
    }

    [TestMethod]
    public void QueryUsnJournalSettings_SyntheticSuccess_ReturnsSizing()
    {
        UseFakeHandle();
        JournalQueryFake.Serve(maximumSize: 0x08000000, allocationDelta: 0x01000000);
        using var volume = MftVolume.Open('C');
        var settings = volume.Journal.QueryUsnJournalSettings();
        Assert.AreEqual(0x08000000L, settings.MaximumSize);
        Assert.AreEqual(0x01000000L, settings.AllocationDelta);
    }

    // --- ReadUsnJournalBounded success + parse ---

    [TestMethod]
    public void ReadUsnJournal_SyntheticSuccess_ParsesEntries()
    {
        UseFakeHandle();
        var timestamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var buffer = UsnReadBuffers.Build(2000,
            (100, 5, 1000, 0x00000100u, "newfile.txt"),
            (200, 5, 1500, 0x00000200u, "deleted.txt"));
        BitConverter.GetBytes(timestamp.ToFileTimeUtc()).CopyTo(buffer, sizeof(long) + 32);
        BitConverter.GetBytes((uint)FileAttributes.Archive).CopyTo(buffer, sizeof(long) + 52);
        QueueSuccess(buffer);
        QueueSuccess(UsnReadBuffers.Build(2000)); // same nextUsn, zero records → break

        using var volume = MftVolume.Open('C');
        var (entries, cursor) = volume.Journal.ReadUsnJournalBounded(Cursor, 0);

        Assert.HasCount(2, entries);
        Assert.AreEqual(100UL, entries[0].RecordNumber);
        Assert.AreEqual(5UL, entries[0].ParentRecordNumber);
        Assert.AreEqual(1000L, entries[0].Usn);
        Assert.AreEqual(timestamp, entries[0].TimestampUtc);
        Assert.AreEqual(DateTimeKind.Utc, entries[0].TimestampUtc.Kind);
        Assert.AreEqual(FileAttributes.Archive, entries[0].FileAttributes);
        Assert.AreEqual("newfile.txt", entries[0].FileName);
        Assert.AreEqual(200UL, entries[1].RecordNumber);
        Assert.AreEqual(DateTime.MinValue, entries[1].TimestampUtc);
        Assert.AreEqual("deleted.txt", entries[1].FileName);
        Assert.AreEqual(2000L, cursor.NextUsn);
    }

    [TestMethod]
    [DataRow(-1L)]
    [DataRow(2_650_467_744_000_000_000L)]
    public void ReadUsnJournal_UnrepresentableTimestamp_ReadsAsMinValue(long fileTime)
    {
        UseFakeHandle();
        var buffer = UsnReadBuffers.Build(2000, (100, 5, 1000, 0x00000100u, "newfile.txt"));
        BitConverter.GetBytes(fileTime).CopyTo(buffer, sizeof(long) + 32);
        QueueSuccess(buffer);
        QueueSuccess(UsnReadBuffers.Build(2000));

        using var volume = MftVolume.Open('C');
        var (entries, _) = volume.Journal.ReadUsnJournalBounded(Cursor, 0);

        Assert.HasCount(1, entries);
        Assert.AreEqual(DateTime.MinValue, entries[0].TimestampUtc);
    }

    [TestMethod]
    public void ReadUsnJournal_MultiBuffer_HitsGrowPath()
    {
        UseFakeHandle();
        // >1024 records total across buffers (each IOCTL ≤64KB) triggers the
        // entry-array grow path. Two buffers of 700 short-named records = 1400.
        QueueSuccess(BuildManyRecords(1000, 2000, 700));
        QueueSuccess(BuildManyRecords(2000, 3000, 700));
        QueueSuccess(UsnReadBuffers.Build(3000)); // terminate

        using var volume = MftVolume.Open('C');
        var (entries, _) = volume.Journal.ReadUsnJournalBounded(Cursor, 0);
        Assert.HasCount(1400, entries);
    }

    [TestMethod]
    public void ReadUsnJournal_MaximumBufferReadsOne_StopsAfterOneRead()
    {
        UseFakeHandle();
        QueueSuccess(UsnReadBuffers.Build(2000, (100, 5, 1000, 0x00000100u, "first.txt")));
        QueueSuccess(UsnReadBuffers.Build(3000, (200, 5, 2000, 0x00000100u, "second.txt")));
        QueueSuccess(UsnReadBuffers.Build(4000, (300, 5, 3000, 0x00000100u, "third.txt")));

        using var volume = MftVolume.Open('C');
        var (firstEntries, firstCursor) = volume.Journal.ReadUsnJournalBounded(Cursor, 1);

        Assert.HasCount(1, firstEntries);
        Assert.AreEqual("first.txt", firstEntries[0].FileName);
        Assert.AreEqual(2000L, firstCursor.NextUsn);

        var (secondEntries, secondCursor) = volume.Journal.ReadUsnJournalBounded(firstCursor, 1);

        Assert.HasCount(1, secondEntries);
        Assert.AreEqual("second.txt", secondEntries[0].FileName);
        Assert.AreEqual(3000L, secondCursor.NextUsn);
    }

    [TestMethod]
    public void ReadUsnJournal_MaximumBufferReadsZero_ReadsToTip()
    {
        UseFakeHandle();
        QueueSuccess(UsnReadBuffers.Build(2000, (100, 5, 1000, 0x00000100u, "first.txt")));
        QueueSuccess(UsnReadBuffers.Build(3000, (200, 5, 2000, 0x00000100u, "second.txt")));
        QueueSuccess(UsnReadBuffers.Build(4000, (300, 5, 3000, 0x00000100u, "third.txt")));
        QueueSuccess(UsnReadBuffers.Build(4000));

        using var volume = MftVolume.Open('C');
        var (entries, cursor) = volume.Journal.ReadUsnJournalBounded(Cursor, 0);

        Assert.HasCount(3, entries);
        Assert.AreEqual(4000L, cursor.NextUsn);
    }

    static byte[] BuildManyRecords(long startUsn, long nextUsn, int count)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(nextUsn);
        for (var i = 0; i < count; i++)
        {
            UsnReadBuffers.WriteRecord(w, (ulong)(i + 1), 5, startUsn + i, 0x00000100u, "f");
        }

        return ms.ToArray();
    }

    const int AllocationFailureOnReadBuffer = 1;
    const int AllocationFailureOnEntryArray = 2;
    const int AllocationFailureOnGrow = 3;
    const int JournalNotActiveFailure = 4;
    const int DeleteInProgressFailure = 5;
    const int EntryDeletedFailure = 6;
    const int GenericErrorFailure = 7;

    static void InjectUsnFailure(int failure)
    {
        switch (failure)
        {
            case AllocationFailureOnReadBuffer:
                NativeTestHooks.NativeSetAllocFailCountdown(1);
                break;
            case AllocationFailureOnEntryArray:
                NativeTestHooks.NativeSetAllocFailCountdown(2);
                break;
            case AllocationFailureOnGrow:
                QueueSuccess(BuildManyRecords(1000, 2000, 700));
                QueueSuccess(BuildManyRecords(2000, 3000, 700));
                NativeTestHooks.NativeSetAllocFailCountdown(3);
                break;
            case JournalNotActiveFailure:
                NativeTestHooks.NativeSetUsnIoFailError(ERROR_JOURNAL_NOT_ACTIVE, 1);
                break;
            case DeleteInProgressFailure:
                NativeTestHooks.NativeSetUsnIoFailError(ERROR_JOURNAL_DELETE_IN_PROGRESS, 1);
                break;
            case EntryDeletedFailure:
                NativeTestHooks.NativeSetUsnIoFailError(ERROR_JOURNAL_ENTRY_DELETED, 1);
                break;
            case GenericErrorFailure:
                NativeTestHooks.NativeSetUsnIoFailError(5, 1);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(failure), failure, null);
        }
    }

    [TestMethod]
    [DataRow(AllocationFailureOnReadBuffer, "allocate", DisplayName = "ReadUsnJournal_AllocFailOnReadBuffer_ReturnsError")]
    [DataRow(AllocationFailureOnEntryArray, "allocate", DisplayName = "ReadUsnJournal_AllocFailOnEntryArray_ReturnsError")]
    [DataRow(AllocationFailureOnGrow, "grow", DisplayName = "ReadUsnJournal_AllocFailOnGrow_ReturnsError")]
    [DataRow(JournalNotActiveFailure, "not active", DisplayName = "ReadUsnJournal_JournalNotActive_ReturnsError")]
    [DataRow(DeleteInProgressFailure, "deletion", DisplayName = "ReadUsnJournal_DeleteInProgress_ReturnsError")]
    [DataRow(EntryDeletedFailure, "rescan", DisplayName = "ReadUsnJournal_EntryDeleted_ReturnsError")]
    [DataRow(GenericErrorFailure, "Error: 5", DisplayName = "ReadUsnJournal_GenericError_ReturnsErrorCode")]
    public void ReadUsnJournal_InjectedFailure_ThrowsExpectedMessage(int failure, string expected)
    {
        UseFakeHandle();
        InjectUsnFailure(failure);
        using var volume = MftVolume.Open('C');
        var journal = volume.Journal;
        var exception = Assert.ThrowsExactly<InvalidOperationException>(() =>
            journal.ReadUsnJournalBounded(Cursor, 0));
        Assert.Contains(expected, exception.Message);
    }

    [TestMethod]
    public void ReadUsnJournal_EntryGrowthFailure_KeepsLastCompleteBufferCursor()
    {
        InjectUsnFailure(AllocationFailureOnGrow);
        using var handle = FakeVolumeHandle.Create();
        var resultPointer = MFTLibNative.NativeReadUsnJournal(handle, Cursor.NextUsn,
            Cursor.JournalIdentifier, 0);
        try
        {
            Assert.AreNotEqual(IntPtr.Zero, resultPointer);
            var result = Marshal.PtrToStructure<UsnJournalResultNative>(resultPointer);
            Assert.Contains("Failed to grow entry array", result.ErrorMessage);
            Assert.AreEqual(2000L, result.NextUsn);
        }
        finally
        {
            MFTLibNative.NativeFreeUsnJournalResult(resultPointer);
        }
    }

    [TestMethod]
    public void ReadUsnJournal_ShortSuccessBuffer_ReturnsEmpty()
    {
        UseFakeHandle();
        QueueSuccess(new byte[4]);
        using var volume = MftVolume.Open('C');
        var (entries, _) = volume.Journal.ReadUsnJournalBounded(Cursor, 0);
        Assert.IsEmpty(entries);
    }

    [TestMethod]
    public void ReadUsnJournal_ZeroLengthRecord_StopsBatch()
    {
        UseFakeHandle();
        QueueSuccess(BuildZeroLengthRecordBuffer(2000));
        QueueSuccess(UsnReadBuffers.Build(2000));
        using var volume = MftVolume.Open('C');
        var (entries, cursor) = volume.Journal.ReadUsnJournalBounded(Cursor, 0);
        Assert.IsEmpty(entries);
        Assert.AreEqual(2000L, cursor.NextUsn);
    }

    [TestMethod]
    public void ReadUsnJournal_HandleEof_ReturnsEmpty()
    {
        UseFakeHandle();
        NativeTestHooks.NativeSetUsnIoFailError(ERROR_HANDLE_EOF, 1);
        using var volume = MftVolume.Open('C');
        var (entries, _) = volume.Journal.ReadUsnJournalBounded(Cursor, 0);
        Assert.IsEmpty(entries);
    }

    [TestMethod]
    public void ReadUsnJournal_FailCountdownNotYetFired_PassesThroughFirstCall()
    {
        // countdown=2 exercises the ShouldFailUsnIo "armed but not firing yet"
        // branch: first IOCTL passes through (decrement 2→1, returns false), then
        // the second fires EOF to break the read loop cleanly.
        UseFakeHandle();
        NativeTestHooks.NativeSetUsnIoFailError(ERROR_HANDLE_EOF, 2);
        QueueSuccess(UsnReadBuffers.Build(2000, (100, 5, 1000, 0x00000100u, "passed.txt")));
        using var volume = MftVolume.Open('C');
        var (entries, _) = volume.Journal.ReadUsnJournalBounded(Cursor, 0);
        Assert.HasCount(1, entries);
        Assert.AreEqual("passed.txt", entries[0].FileName);
    }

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
    [OSCondition(OperatingSystems.Windows)]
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
    public void CancelUsnJournalWatch_OnHandle_Returns()
    {
        // Covers CancelUsnJournalWatch (CancelIoEx). On a handle with no pending
        // I/O it returns false (ERROR_NOT_FOUND) - we only need the call covered.
        MFTLibNative.NativeCancelUsnJournalWatch(FakeVolumeHandle.Create());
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
}
