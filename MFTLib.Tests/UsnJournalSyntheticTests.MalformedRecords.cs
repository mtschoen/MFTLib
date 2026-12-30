using System.Runtime.InteropServices;
using System.Text;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class UsnJournalSyntheticTests
{
    const int UsnRecordHeaderSize = 60;

    /// <summary>
    ///     A <c>RecordLength</c> smaller than <c>offsetof(USN_RECORD_V2, FileName)</c> (60 bytes), zero included,
    ///     with data after it is a malformed record: both <see cref="UsnJournalVolume.ReadUsnJournalBounded" />
    ///     and <see cref="UsnJournalVolume.WatchUsnJournal" /> fail, so no cursor past the buffer comes back.
    /// </summary>
    [TestMethod]
    [DataRow(false, 0u)]
    [DataRow(false, 8u)]
    [DataRow(false, 59u)]
    [DataRow(true, 0u)]
    [DataRow(true, 8u)]
    [DataRow(true, 59u)]
    public async Task ReadAndWatchUsnJournal_RecordLengthBelowHeaderSize_Fails(bool watch, uint malformedRecordLength)
    {
        var buffer = BuildBufferWithShortRecord(malformedRecordLength);

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => ReadOrWatchBatchAsync(buffer, watch));

        Assert.Contains("Malformed USN record", exception.Message);
        Assert.Contains("500", exception.Message);
    }

    /// <summary>
    ///     A record the buffer does not hold whole, whether its <c>RecordLength</c> runs past the end or
    ///     fewer bytes than a header remain, fails both reads.
    /// </summary>
    [TestMethod]
    [DataRow(false, 4, 72u)]
    [DataRow(false, 68, 72u)]
    [DataRow(false, 64, 72u)]
    [DataRow(false, 60, 64u)]
    [DataRow(true, 4, 72u)]
    [DataRow(true, 68, 72u)]
    [DataRow(true, 64, 72u)]
    [DataRow(true, 60, 64u)]
    public async Task ReadAndWatchUsnJournal_RecordLengthBeyondBufferEnd_Fails(
        bool watch, int remainingBytes, uint claimedRecordLength)
    {
        await using var stream = new MemoryStream();
        await using var writer = new BinaryWriter(stream);
        writer.Write(2000L);
        UsnReadBuffers.WriteRecord(writer, 100, 5, 1000, 0x00000100u, "before.txt");
        var recordStart = stream.Position;
        WriteRawRecord(writer, recordLengthField: claimedRecordLength,
            wireByteCount: Math.Max(UsnRecordHeaderSize, remainingBytes),
            recordNumber: 200, parentRecordNumber: 5, usn: 1200, reason: 0x00000100u,
            fileNameOffset: UsnRecordHeaderSize, fileNameByteLength: 0, payloadBytes: []);
        stream.SetLength(recordStart + remainingBytes);

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => ReadOrWatchBatchAsync(stream.ToArray(), watch));

        Assert.Contains("Malformed USN record", exception.Message);
    }

    /// <summary>Zero bytes after the last whole record hold no change, so the buffer is well formed.</summary>
    [TestMethod]
    [DataRow(false, 4)]
    [DataRow(false, 64)]
    [DataRow(true, 4)]
    [DataRow(true, 64)]
    public async Task ReadAndWatchUsnJournal_ZeroPaddingAfterLastRecord_ReturnsEveryEntry(bool watch, int paddingBytes)
    {
        byte[] buffer = [.. UsnReadBuffers.Build(2000, (100, 5, 1000, 0x00000100u, "before.txt")), .. new byte[paddingBytes]];

        var (entries, cursor) = await ReadOrWatchBatchAsync(buffer, watch);

        Assert.AreEqual("before.txt", entries.Single().FileName);
        Assert.AreEqual(2000L, cursor.NextUsn);
    }

    /// <summary>
    ///     A watch result for a buffer holding a malformed record carries no entries and keeps the cursor it
    ///     was read from.
    /// </summary>
    [TestMethod]
    public void WatchUsnJournalBatch_MalformedRecord_KeepsTheStartingCursorAndNoEntries()
    {
        QueueSuccess(BuildBufferWithShortRecord(8));
        using var volume = FakeVolumeHandle.OpenVolume('C', out var volumeHandle);

        var result = TakeResult(UncancelableUsnWatch.Read(volumeHandle, Cursor.NextUsn, Cursor.JournalIdentifier));

        Assert.Contains("Malformed USN record", result.ErrorMessage);
        Assert.AreEqual(0UL, result.EntryCount);
        Assert.AreEqual(Cursor.NextUsn, result.NextUsn);
    }

    /// <summary>
    ///     A read of several buffers stops at the malformed one: the cursor stays where that buffer was read
    ///     from, past the whole buffers before it and never past the unread records.
    /// </summary>
    [TestMethod]
    public void ReadUsnJournal_MalformedRecordInLaterBuffer_KeepsTheCursorBeforeThatBuffer()
    {
        QueueSuccess(UsnReadBuffers.Build(900, (100, 5, 800, 0x00000100u, "first.txt")));
        QueueSuccess(BuildBufferWithShortRecord(8));
        using var volume = FakeVolumeHandle.OpenVolume('C', out var volumeHandle);

        var result = TakeResult(MFTLibNative.NativeReadUsnJournal(volumeHandle, Cursor.NextUsn,
            Cursor.JournalIdentifier, 0));

        Assert.Contains("USN 900", result.ErrorMessage);
        Assert.AreEqual(900L, result.NextUsn);
    }

    static UsnJournalResultNative TakeResult(IntPtr resultPointer)
    {
        try
        {
            return Marshal.PtrToStructure<UsnJournalResultNative>(resultPointer);
        }
        finally
        {
            MFTLibNative.NativeFreeUsnJournalResult(resultPointer);
        }
    }

    // A whole record, a record whose length field is shorter than a header, and another whole record.
    static byte[] BuildBufferWithShortRecord(uint malformedRecordLength)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(2000L);
        UsnReadBuffers.WriteRecord(writer, 100, 5, 1000, 0x00000100u, "before.txt");
        WriteRawRecord(writer, recordLengthField: malformedRecordLength, wireByteCount: 64, recordNumber: 200,
            parentRecordNumber: 5, usn: 1200, reason: 0x00000100u, fileNameOffset: UsnRecordHeaderSize,
            fileNameByteLength: 4, payloadBytes: Encoding.Unicode.GetBytes("ab"));
        UsnReadBuffers.WriteRecord(writer, 300, 5, 1500, 0x00000200u, "after.txt");
        return stream.ToArray();
    }

    /// <summary>
    ///     When <c>FileNameOffset</c> lies outside <c>[offsetof(USN_RECORD_V2, FileName), RecordLength)</c>
    ///     (either inside the fixed header or at/past <c>RecordLength</c>), the record is retained with an
    ///     empty <see cref="UsnJournalEntry.FileName" /> and the buffer walk continues to subsequent records.
    /// </summary>
    [TestMethod]
    [DataRow(false, (ushort)8)]
    [DataRow(false, (ushort)59)]
    [DataRow(false, (ushort)64)]
    [DataRow(false, (ushort)72)]
    [DataRow(true, (ushort)8)]
    [DataRow(true, (ushort)59)]
    [DataRow(true, (ushort)64)]
    [DataRow(true, (ushort)72)]
    public async Task ReadAndWatchUsnJournal_FileNameOffsetOutOfRange_ReturnsEmptyNameAndContinuesWalk(
        bool watch, ushort fileNameOffset)
    {
        await using var stream = new MemoryStream();
        await using var writer = new BinaryWriter(stream);
        writer.Write(2000L);
        UsnReadBuffers.WriteRecord(writer, 100, 5, 1000, 0x00000100u, "before.txt");
        WriteRawRecord(writer, recordLengthField: 64, wireByteCount: 64, recordNumber: 200,
            parentRecordNumber: 5, usn: 1200, reason: 0x00000100u, fileNameOffset: fileNameOffset,
            fileNameByteLength: 8, payloadBytes: Encoding.Unicode.GetBytes("ab"));
        UsnReadBuffers.WriteRecord(writer, 300, 5, 1500, 0x00000200u, "after.txt");

        var (entries, cursor) = await ReadOrWatchBatchAsync(stream.ToArray(), watch);

        Assert.HasCount(3, entries);
        Assert.AreEqual("before.txt", entries[0].FileName);
        Assert.AreEqual(200UL, entries[1].RecordNumber);
        Assert.AreEqual(1200L, entries[1].Usn);
        Assert.AreEqual(string.Empty, entries[1].FileName);
        Assert.AreEqual(300UL, entries[2].RecordNumber);
        Assert.AreEqual("after.txt", entries[2].FileName);
        Assert.AreEqual(2000L, cursor.NextUsn);
    }

    /// <summary>
    ///     When <c>FileNameOffset + FileNameLength</c> extends past <c>RecordLength</c>, the copied name is
    ///     clamped to the whole <c>WCHAR</c> units within <c>[FileNameOffset, RecordLength)</c> and the buffer
    ///     walk continues cleanly to subsequent records.
    /// </summary>
    [TestMethod]
    [DataRow(false, (ushort)60, (ushort)16, "ab")]
    [DataRow(false, (ushort)63, (ushort)8, "")]
    [DataRow(true, (ushort)60, (ushort)16, "ab")]
    [DataRow(true, (ushort)63, (ushort)8, "")]
    public async Task ReadAndWatchUsnJournal_FileNameLengthPastRecordEnd_ClampsNameToRecordLengthAndContinuesWalk(
        bool watch, ushort fileNameOffset, ushort claimedFileNameByteLength, string expectedClampedName)
    {
        await using var stream = new MemoryStream();
        await using var writer = new BinaryWriter(stream);
        writer.Write(2000L);
        UsnReadBuffers.WriteRecord(writer, 100, 5, 1000, 0x00000100u, "before.txt");
        WriteRawRecord(writer, recordLengthField: 64, wireByteCount: 64, recordNumber: 200,
            parentRecordNumber: 5, usn: 1200, reason: 0x00000100u, fileNameOffset: fileNameOffset,
            fileNameByteLength: claimedFileNameByteLength, payloadBytes: Encoding.Unicode.GetBytes("ab"));
        UsnReadBuffers.WriteRecord(writer, 300, 5, 1500, 0x00000200u, "after.txt");

        var (entries, cursor) = await ReadOrWatchBatchAsync(stream.ToArray(), watch);

        Assert.HasCount(3, entries);
        Assert.AreEqual("before.txt", entries[0].FileName);
        Assert.AreEqual(200UL, entries[1].RecordNumber);
        Assert.AreEqual(expectedClampedName, entries[1].FileName);
        Assert.AreEqual(300UL, entries[2].RecordNumber);
        Assert.AreEqual("after.txt", entries[2].FileName);
        Assert.AreEqual(2000L, cursor.NextUsn);
    }

    static async Task<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)> ReadOrWatchBatchAsync(byte[] buffer, bool watch)
    {
        UseFakeHandle();
        FileUtilities.Hooks._getWatchVolumeHandle = _ => FakeVolumeHandle.Create();
        QueueSuccess(buffer);
        using var volume = MftVolume.Open('C');
        if (!watch)
        {
            QueueSuccess(UsnReadBuffers.Build(2000));
            return volume.Journal.ReadUsnJournalBounded(Cursor, 0);
        }

        await using var enumerator = volume.Journal.WatchUsnJournal(Cursor).GetAsyncEnumerator();
        Assert.IsTrue(await enumerator.MoveNextAsync());
        return enumerator.Current;
    }

    static void WriteRawRecord(BinaryWriter writer, uint recordLengthField, int wireByteCount, ulong recordNumber,
        ulong parentRecordNumber, long usn, uint reason, ushort fileNameOffset, ushort fileNameByteLength,
        byte[] payloadBytes)
    {
        writer.Write(recordLengthField);
        writer.Write((ushort)2);
        writer.Write((ushort)0);
        writer.Write(recordNumber);
        writer.Write(parentRecordNumber);
        writer.Write(usn);
        writer.Write(0L);
        writer.Write(reason);
        writer.Write(0u);
        writer.Write(0u);
        writer.Write(0u);
        writer.Write(fileNameByteLength);
        writer.Write(fileNameOffset);
        var remainingWireBytes = wireByteCount - UsnRecordHeaderSize;
        var copiedPayloadBytes = Math.Min(payloadBytes.Length, Math.Max(0, remainingWireBytes));
        if (copiedPayloadBytes > 0)
        {
            writer.Write(payloadBytes, 0, copiedPayloadBytes);
        }

        for (var i = copiedPayloadBytes; i < remainingWireBytes; i++)
        {
            writer.Write((byte)0);
        }
    }
}
