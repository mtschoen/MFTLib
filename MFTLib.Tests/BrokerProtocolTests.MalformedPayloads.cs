using System.Buffers;
using System.Buffers.Binary;
using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// Frames whose length prefix is right but whose payload the kind's reader cannot decode.
public partial class BrokerProtocolTests
{
    // Bytes of the fixed part of one journal entry, and where its name length sits in a batch frame:
    // the frame prefix and kind (5), the cursor (16), the entry count (4), then the entry's fixed part.
    const int EntryFixedBytes = 46;
    const int NameLengthOffset = 5 + 16 + 4 + EntryFixedBytes - 4;
    const int TimestampOffset = 5 + 16 + 4 + 8 + 8 + 2 + 8;

    static byte[] FrameWithPayload(BrokerFrameKind kind, byte[] payload)
    {
        var frame = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, 1 + payload.Length);
        frame[4] = (byte)kind;
        payload.CopyTo(frame, 5);
        return frame;
    }

    static byte[] BatchFrameWithOneEntry(string fileName)
    {
        var buffer = new ArrayBufferWriter<byte>();
        BrokerProtocol.Write(buffer, new JournalBatchFrame(new UsnJournalCursor(7, 100),
        [
            new UsnJournalEntry(new UsnJournalEntryOptions
            {
                RecordNumber = 1,
                ParentRecordNumber = 5,
                Usn = 10,
                Reason = UsnReason.FileCreate,
                FileAttributes = FileAttributes.Normal,
                TimestampUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                FileName = fileName
            })
        ]));
        return [.. buffer.WrittenSpan];
    }

    static byte[] ValidFrame(BrokerFrameKind kind)
    {
        if (kind == BrokerFrameKind.JournalBatch)
        {
            return BatchFrameWithOneEntry("a.txt");
        }

        var buffer = new ArrayBufferWriter<byte>();
        switch (kind)
        {
            case BrokerFrameKind.OpenChannel:
                BrokerProtocol.Write(buffer, new OpenChannelFrame(1, 'C', "p"));
                break;
            case BrokerFrameKind.ChannelOpened:
                BrokerProtocol.Write(buffer, new ChannelOpenedFrame(1));
                break;
            case BrokerFrameKind.QueryVolume:
                BrokerProtocol.Write(buffer, new QueryVolumeFrame(1, 'C'));
                break;
            case BrokerFrameKind.VolumeInfo:
                BrokerProtocol.Write(buffer, new VolumeInfoFrame(1, 1024, 4096));
                break;
            case BrokerFrameKind.GrowUsnJournal:
                BrokerProtocol.Write(buffer, new GrowUsnJournalFrame(1, 'C', 0x08000000, 0x01000000, false));
                break;
            case BrokerFrameKind.UsnJournalGrowthResult:
                BrokerProtocol.Write(buffer, new UsnJournalGrowthResultFrame(1, new UsnJournalGrowthResult
                {
                    Outcome = UsnJournalGrowthOutcome.GrewAsRequested,
                    RequestedMaximumSize = 0x08000000,
                    MaximumRecommendedSize = 0x10000000,
                    JournalSettings = new UsnJournalSettings
                    {
                        MaximumSize = 0x08000000,
                        AllocationDelta = 0x01000000
                    }
                }));
                break;
            case BrokerFrameKind.Error:
                BrokerProtocol.Write(buffer, new ErrorFrame(1, "e"));
                break;
            case BrokerFrameKind.Heartbeat:
                BrokerProtocol.Write(buffer, new HeartbeatFrame());
                break;
            case BrokerFrameKind.Stalled:
                BrokerProtocol.Write(buffer, new StalledFrame("s"));
                break;
            case BrokerFrameKind.ArmAndScan:
                BrokerProtocol.Write(buffer, new ArmAndScanFrame("s", IncludeFreed: true, DeleteOnClose: false, ExpectedVolumeSerial: 0));
                break;
            case BrokerFrameKind.Cursor:
                BrokerProtocol.Write(buffer, new CursorFrame(new UsnJournalCursor(1, 2)));
                break;
            case BrokerFrameKind.ScanProgress:
                BrokerProtocol.Write(buffer, new ScanProgressFrame(BlockWriteProgress.Scanning(1, 3)));
                break;
            case BrokerFrameKind.CatchUpLost:
                BrokerProtocol.Write(buffer, new CatchUpLostFrame(FullLoss));
                break;
            case BrokerFrameKind.ScanReady:
                BrokerProtocol.Write(buffer, new ScanReadyFrame(1));
                break;
            case BrokerFrameKind.StartWatch:
                BrokerProtocol.Write(buffer, new StartWatchFrame(new UsnJournalCursor(1, 2)));
                break;
            case BrokerFrameKind.CaughtUp:
                BrokerProtocol.Write(buffer, new CaughtUpFrame());
                break;
            case BrokerFrameKind.ScanCompleted:
                BrokerProtocol.Write(buffer, new ScanCompletedFrame());
                break;
            case BrokerFrameKind.ReadInlineContent:
                BrokerProtocol.Write(buffer, new ReadInlineContentFrame(
                    new[] { new MftRecordReadRequest(0x0102, 0x0A0B) }, 0x11223344A1B2C3D4UL));
                break;
            case BrokerFrameKind.InlineContentBatch:
                BrokerProtocol.Write(buffer, new InlineContentBatchFrame(
                    [new BrokerInlineContentAnswer(3, InlineContentOutcome.Returned, 0, 2)],
                    new byte[] { 0xAA, 0xBB }));
                break;
            case BrokerFrameKind.InlineContentCompleted:
                BrokerProtocol.Write(buffer, new InlineContentCompletedFrame());
                break;
            case BrokerFrameKind.WatchCatchUpProgress:
                BrokerProtocol.Write(buffer, new WatchCatchUpProgressFrame(0.625));
                break;
        }

        return [.. buffer.WrittenSpan];
    }

    [TestMethod]
    [DataRow((int)BrokerFrameKind.OpenChannel)]
    [DataRow((int)BrokerFrameKind.ChannelOpened)]
    [DataRow((int)BrokerFrameKind.QueryVolume)]
    [DataRow((int)BrokerFrameKind.VolumeInfo)]
    [DataRow((int)BrokerFrameKind.GrowUsnJournal)]
    [DataRow((int)BrokerFrameKind.UsnJournalGrowthResult)]
    [DataRow((int)BrokerFrameKind.Error)]
    [DataRow((int)BrokerFrameKind.Heartbeat)]
    [DataRow((int)BrokerFrameKind.Stalled)]
    [DataRow((int)BrokerFrameKind.ArmAndScan)]
    [DataRow((int)BrokerFrameKind.ArmAndScan, new byte[] { 0, 0, 0, 0, 1 })]
    [DataRow((int)BrokerFrameKind.Cursor)]
    [DataRow((int)BrokerFrameKind.ScanProgress)]
    [DataRow((int)BrokerFrameKind.CatchUpLost)]
    [DataRow((int)BrokerFrameKind.ScanReady)]
    [DataRow((int)BrokerFrameKind.JournalBatch)]
    [DataRow((int)BrokerFrameKind.StartWatch)]
    [DataRow((int)BrokerFrameKind.CaughtUp)]
    [DataRow((int)BrokerFrameKind.ScanCompleted)]
    [DataRow((int)BrokerFrameKind.ReadInlineContent)]
    [DataRow((int)BrokerFrameKind.InlineContentBatch)]
    [DataRow((int)BrokerFrameKind.InlineContentCompleted)]
    [DataRow((int)BrokerFrameKind.WatchCatchUpProgress)]
    public void ReadFrame_TrailingPayloadByte_ThrowsInvalidDataException(int kindValue, byte[]? trailingBytes = null)
    {
        var kind = (BrokerFrameKind)kindValue;
        var bytes = ValidFrame(kind);

        var decoded = BrokerProtocol.ReadFrame(bytes, out var consumed);
        Assert.AreEqual(kind, decoded.Kind);
        Assert.AreEqual(bytes.Length, consumed);

        trailingBytes ??= [0xFF];
        byte[] trailing = [.. bytes, .. trailingBytes];
        var declaredLength = BinaryPrimitives.ReadInt32LittleEndian(trailing);
        BinaryPrimitives.WriteInt32LittleEndian(trailing, declaredLength + trailingBytes.Length);

        var exception = Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(trailing, out _));
        Assert.Contains($"{trailingBytes.Length} trailing bytes", exception.Message);
    }

    [TestMethod]
    public void ReadFrame_FixedFieldPastTheEndOfThePayload_ThrowsInvalidDataExceptionNamingTheShortfall()
    {
        var frame = FrameWithPayload(BrokerFrameKind.ChannelOpened, [1, 2]);

        var exception = Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(frame, out _));

        Assert.Contains("4 bytes needed, 2 left", exception.Message);
    }

    [TestMethod]
    public void ReadFrame_JournalEntryWhoseNameLengthPointsPastThePayload_ThrowsInvalidDataException()
    {
        var frame = BatchFrameWithOneEntry("a.txt");
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(NameLengthOffset), int.MaxValue);

        var exception = Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(frame, out _));

        Assert.Contains("journal entry declares", exception.Message);
    }

    [TestMethod]
    [DataRow(-1L)]
    [DataRow(3_155_378_976_000_000_000L)]
    public void ReadFrame_JournalEntryWithInvalidTimestamp_ThrowsInvalidDataException(long ticks)
    {
        var frame = BatchFrameWithOneEntry("a.txt");
        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(TimestampOffset), ticks);

        Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(frame, out _));
    }

    [TestMethod]
    public void ReadFrame_JournalEntryWithNegativeNameLength_ThrowsInvalidDataException()
    {
        var frame = BatchFrameWithOneEntry("a.txt");
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(NameLengthOffset), -1);

        Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(frame, out _));
    }

    [TestMethod]
    public void ReadFrame_JournalEntryWithOddNameLength_ThrowsInvalidDataException()
    {
        var frame = BatchFrameWithOneEntry("a");
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(NameLengthOffset), 3);
        var declaredLength = BinaryPrimitives.ReadInt32LittleEndian(frame);
        BinaryPrimitives.WriteInt32LittleEndian(frame, declaredLength + 1);
        Array.Resize(ref frame, frame.Length + 1);

        var exception = Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(frame, out _));
        Assert.Contains("odd UTF-16 byte count", exception.Message);
    }

    [TestMethod]
    [DataRow(2, "46 bytes needed, 0 left")]
    [DataRow(-1, "declares -1 items")]
    [DataRow(int.MaxValue, "declares 2147483647 items")]
    public void ReadFrame_JournalBatchWithAnInvalidEntryCount_ThrowsInvalidDataException(int count, string expectedMessage)
    {
        // One entry whose name is exactly one fixed part long: the payload then holds two fixed
        // parts, so a count of two passes the count check, but the first
        // entry takes every remaining byte.
        var frame = BatchFrameWithOneEntry(new string('n', EntryFixedBytes / 2));
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(5 + 16), count);

        var exception = Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(frame, out _));

        Assert.Contains(expectedMessage, exception.Message);
    }

    [TestMethod]
    [DataRow((int)BrokerFrameKind.OpenChannel)]
    [DataRow((int)BrokerFrameKind.QueryVolume)]
    [DataRow((int)BrokerFrameKind.GrowUsnJournal)]
    public void ReadFrame_ControlVolumeRejectsMalformedPayload(int kindValue)
    {
        var kind = (BrokerFrameKind)kindValue;
        var suffix = kind switch
        {
            BrokerFrameKind.OpenChannel => [2, 0, 0, 0, (byte)'p', 0],
            BrokerFrameKind.GrowUsnJournal => new byte[17],
            _ => []
        };
        foreach (var character in (ReadOnlySpan<char>)['\0', '1', ':', '\u00e9', 'c'])
        {
            byte[] payload = [1, 0, 0, 0, (byte)character, (byte)(character >> 8), .. suffix];
            var frame = FrameWithPayload(kind, payload);
            Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(frame, out _));
        }
        byte[][] invalidCharacterBytes = [[], [(byte)'C']];
        foreach (var characterBytes in invalidCharacterBytes)
        {
            var frame = FrameWithPayload(kind, [1, 0, 0, 0, .. characterBytes]);
            Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(frame, out _));
        }
        // A valid C character followed by path-shaped trailing bytes is not a volume request.
        var trailing = FrameWithPayload(kind, [1, 0, 0, 0, (byte)'C', 0, .. suffix, (byte)':', 0, (byte)'\\', 0]);
        Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(trailing, out _));
        // Old length-prefixed string payloads must not survive as an alternate grammar.
        foreach (var text in new[] { "C", @"C:\", @"\\.\C:" })
        {
            var bytes = System.Text.Encoding.Unicode.GetBytes(text);
            var payload = new byte[4 + 4 + bytes.Length + suffix.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(payload, 1);
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4), bytes.Length);
            bytes.CopyTo(payload, 8);
            suffix.CopyTo(payload, 8 + bytes.Length);
            var frame = FrameWithPayload(kind, payload);
            Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(frame, out _));
        }
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(255)]
    public void ReadFrame_GrowUsnJournalWithInvalidOverrideByte_ThrowsInvalidDataException(int rawOverrideByte)
    {
        var bytes = ValidFrame(BrokerFrameKind.GrowUsnJournal);
        bytes[^1] = (byte)rawOverrideByte;

        Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(bytes, out _));
    }

    [TestMethod]
    [DataRow(6)]
    [DataRow(255)]
    public void ReadFrame_UsnJournalGrowthResultWithUnknownOutcomeByte_ThrowsInvalidDataException(int rawOutcomeByte)
    {
        var bytes = ValidFrame(BrokerFrameKind.UsnJournalGrowthResult);
        bytes[9] = (byte)rawOutcomeByte;

        var exception = Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(bytes, out _));
        Assert.Contains("Unknown journal growth outcome", exception.Message);
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(1000)]
    public void ReadFrame_StringFieldWhoseLengthIsNegativeOrPastThePayload_ThrowsInvalidDataExceptionNamingTheLength(
        int declaredLength)
    {
        byte[] payload = [.. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(declaredLength), (byte)'e', 0];
        var frame = FrameWithPayload(BrokerFrameKind.Error, payload);

        var exception = Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(frame, out _));

        Assert.Contains($"declares a {declaredLength}-byte field in 2 bytes", exception.Message);
    }
}
