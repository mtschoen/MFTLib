using System.Runtime.InteropServices;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class UsnJournalSyntheticTests
{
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
    public void ReadUsnJournal_UnpairedSurrogateFileName_PreservesRawUtf16CodeUnits()
    {
        UseFakeHandle();
        const string highSurrogateName = "entry\uD800.txt";
        const string lowSurrogateName = "\uDC00entry.txt";
        QueueSuccess(UsnReadBuffers.Build(2000,
            (100, 5, 1000, 0x00000100u, highSurrogateName),
            (200, 5, 1500, 0x00000100u, lowSurrogateName)));
        QueueSuccess(UsnReadBuffers.Build(2000));

        using var volume = MftVolume.Open('C');
        var (entries, _) = volume.Journal.ReadUsnJournalBounded(Cursor, 0);

        Assert.HasCount(2, entries);
        Assert.AreEqual(highSurrogateName, entries[0].FileName);
        Assert.AreEqual(0xD800, entries[0].FileName[5]);
        Assert.AreEqual(lowSurrogateName, entries[1].FileName);
        Assert.AreEqual(0xDC00, entries[1].FileName[0]);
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
        var first = QueuedUsnReads.QueueWithRequestCapture(
            UsnReadBuffers.Build(2000, (100, 5, 1000, 0x00000100u, "first.txt")));
        QueueSuccess(UsnReadBuffers.Build(3000, (200, 5, 2000, 0x00000100u, "second.txt")));
        QueueSuccess(UsnReadBuffers.Build(4000, (300, 5, 3000, 0x00000100u, "third.txt")));

        using var volume = MftVolume.Open('C');
        var (firstEntries, firstCursor) = volume.Journal.ReadUsnJournalBounded(Cursor, 1);

        Assert.HasCount(1, firstEntries);
        Assert.AreEqual("first.txt", firstEntries[0].FileName);
        Assert.AreEqual(2000L, firstCursor.NextUsn);
        AssertReadRequest(first, startUsn: 500, bytesToWaitFor: 0);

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
}
