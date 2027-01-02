using System.Buffers;
using System.Buffers.Binary;
using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The frames of the control pipe (OpenChannel, ChannelOpened, QueryVolume, VolumeInfo) and the
// kinds that travel on any pipe (Error, Heartbeat, Stalled), plus the journal entry they share.
public partial class BrokerProtocolTests
{
    [TestMethod]
    public void JournalEntry_RoundTrips_AllFields()
    {
        var entry = new UsnJournalEntry(new UsnJournalEntryOptions
        {
            RecordNumber = 42,
            ParentRecordNumber = 7,
            SequenceNumber = 169,
            Usn = 123456,
            TimestampUtc = new DateTime(2026, 6, 20, 1, 2, 3, DateTimeKind.Utc),
            Reason = UsnReason.FileCreate | UsnReason.Close,
            FileAttributes = FileAttributes.Archive,
            FileName = "repört.txt"
        }); // non-ASCII to prove UTF-16

        var buffer = new ArrayBufferWriter<byte>();
        BrokerProtocol.WriteEntry(buffer, entry);
        var read = BrokerProtocol.ReadEntry(buffer.WrittenSpan, out var consumed);

        Assert.AreEqual(buffer.WrittenCount, consumed);
        Assert.AreEqual(entry.RecordNumber, read.RecordNumber);
        Assert.AreEqual(entry.ParentRecordNumber, read.ParentRecordNumber);
        Assert.AreEqual(entry.SequenceNumber, read.SequenceNumber);
        Assert.AreEqual(entry.Usn, read.Usn);
        Assert.AreEqual(entry.TimestampUtc, read.TimestampUtc);
        Assert.AreEqual(entry.Reason, read.Reason);
        Assert.AreEqual(entry.FileAttributes, read.FileAttributes);
        Assert.AreEqual(entry.FileName, read.FileName);
    }

    [TestMethod]
    [DataRow("entry", (ushort)0xD800, ".txt")]
    [DataRow("", (ushort)0xDC00, "entry.txt")]
    public void JournalEntry_UnpairedSurrogate_RoundTripsWithoutReplacement(
        string prefix, ushort expectedCodeUnit, string suffix)
    {
        var fileName = $"{prefix}{(char)expectedCodeUnit}{suffix}";
        var surrogateIndex = prefix.Length;
        var entry = new UsnJournalEntry(new UsnJournalEntryOptions
        {
            RecordNumber = 42,
            ParentRecordNumber = 7,
            SequenceNumber = 169,
            Usn = 123456,
            TimestampUtc = new DateTime(2026, 6, 20, 1, 2, 3, DateTimeKind.Utc),
            Reason = UsnReason.FileCreate | UsnReason.Close,
            FileAttributes = FileAttributes.Archive,
            FileName = fileName
        });

        var buffer = new ArrayBufferWriter<byte>();
        BrokerProtocol.WriteEntry(buffer, entry);

        var nameOffset = EntryFixedBytes + surrogateIndex * sizeof(char);
        var wireBytes = buffer.WrittenSpan;
        Assert.AreEqual((byte)(expectedCodeUnit & 0xFF), wireBytes[nameOffset]);
        Assert.AreEqual((byte)(expectedCodeUnit >> 8), wireBytes[nameOffset + 1]);

        var read = BrokerProtocol.ReadEntry(wireBytes, out var consumed);
        Assert.AreEqual(buffer.WrittenCount, consumed);
        Assert.AreEqual(fileName, read.FileName);
        Assert.AreEqual((char)expectedCodeUnit, read.FileName[surrogateIndex]);
    }

    [TestMethod]
    public void ReadEntry_OddNameByteCount_ThrowsInvalidDataException()
    {
        var entry = new UsnJournalEntry(new UsnJournalEntryOptions
        {
            RecordNumber = 1,
            ParentRecordNumber = 5,
            Usn = 10,
            TimestampUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Reason = UsnReason.FileCreate,
            FileAttributes = FileAttributes.Normal,
            FileName = "a"
        });

        var buffer = new ArrayBufferWriter<byte>();
        BrokerProtocol.WriteEntry(buffer, entry);
        var bytes = buffer.WrittenSpan.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(EntryFixedBytes - 4), 3);
        Array.Resize(ref bytes, bytes.Length + 1);

        var exception = Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadEntry(bytes, out _));
        Assert.Contains("odd UTF-16 byte count", exception.Message);
    }

    [TestMethod]
    public void JournalBatchFrame_UnpairedSurrogate_RoundTripsWithoutReplacement()
    {
        const string highSurrogateName = "entry\uD800.txt";
        const string lowSurrogateName = "\uDC00entry.txt";
        var timestamp = new DateTime(2026, 6, 20, 1, 2, 3, DateTimeKind.Utc);
        var entries = new[]
        {
            new UsnJournalEntry(new UsnJournalEntryOptions
            {
                RecordNumber = 1,
                ParentRecordNumber = 5,
                Usn = 10,
                TimestampUtc = timestamp,
                Reason = UsnReason.FileCreate,
                FileAttributes = FileAttributes.Normal,
                FileName = highSurrogateName
            }),
            new UsnJournalEntry(new UsnJournalEntryOptions
            {
                RecordNumber = 2,
                ParentRecordNumber = 5,
                Usn = 20,
                TimestampUtc = timestamp,
                Reason = UsnReason.FileCreate,
                FileAttributes = FileAttributes.Normal,
                FileName = lowSurrogateName
            })
        };

        var frame = RoundTrip(new JournalBatchFrame(new UsnJournalCursor(99UL, 20L), entries));

        Assert.HasCount(2, frame.Entries);
        Assert.AreEqual(highSurrogateName, frame.Entries[0].FileName);
        Assert.AreEqual(0xD800, frame.Entries[0].FileName[5]);
        Assert.AreEqual(lowSurrogateName, frame.Entries[1].FileName);
        Assert.AreEqual(0xDC00, frame.Entries[1].FileName[0]);
    }

    [TestMethod]
    public void OpenChannelFrame_RoundTrips_RequestIdVolumeAndPipeName()
    {
        var frame = RoundTrip(new OpenChannelFrame(0xDEADBEEF, 'C', "mftlib-drive-C-1"));

        Assert.AreEqual(BrokerFrameKind.OpenChannel, frame.Kind);
        Assert.AreEqual(0xDEADBEEF, frame.RequestId);
        Assert.AreEqual(new VolumeKey('C'), frame.Volume);
        Assert.AreEqual("mftlib-drive-C-1", frame.PipeName);
    }

    [TestMethod]
    public void ChannelOpenedFrame_RoundTrips_RequestId()
    {
        var frame = RoundTrip(new ChannelOpenedFrame(17));

        Assert.AreEqual(BrokerFrameKind.ChannelOpened, frame.Kind);
        Assert.AreEqual(17u, frame.RequestId);
    }

    [TestMethod]
    public void QueryVolumeFrame_RoundTrips_RequestIdAndVolume()
    {
        var frame = RoundTrip(new QueryVolumeFrame(4, 'D'));

        Assert.AreEqual(BrokerFrameKind.QueryVolume, frame.Kind);
        Assert.AreEqual(4u, frame.RequestId);
        Assert.AreEqual(new VolumeKey('D'), frame.Volume);
    }

    [TestMethod]
    public void VolumeInfoFrame_RoundTrips_RequestIdAndAllFields()
    {
        var frame = RoundTrip(new VolumeInfoFrame(9, 1024, 8_192_000_000));

        Assert.AreEqual(BrokerFrameKind.VolumeInfo, frame.Kind);
        Assert.AreEqual(9u, frame.RequestId);
        Assert.AreEqual(1024U, frame.BytesPerFileRecordSegment);
        Assert.AreEqual(8_192_000_000L, frame.MftValidDataLength);
    }

    [TestMethod]
    public void ErrorFrame_RoundTrips_RequestIdAndMessage()
    {
        var frame = RoundTrip(new ErrorFrame(42, "journal wrapped"));

        Assert.AreEqual(BrokerFrameKind.Error, frame.Kind);
        Assert.AreEqual(42u, frame.RequestId);
        Assert.AreEqual("journal wrapped", frame.Message);
    }

    [TestMethod]
    public void ErrorFrame_OnVolumePipe_RoundTripsRequestIdZero()
    {
        var frame = RoundTrip(new ErrorFrame(0, "no watch source"));

        Assert.AreEqual(0u, frame.RequestId);
        Assert.AreEqual("no watch source", frame.Message);
    }

    [TestMethod]
    public void HeartbeatFrame_RoundTrips_NoPayload()
    {
        var frame = RoundTrip(new HeartbeatFrame());

        Assert.AreEqual(BrokerFrameKind.Heartbeat, frame.Kind);
    }

    [TestMethod]
    public void StalledFrame_RoundTrips_Message()
    {
        var frame = RoundTrip(new StalledFrame("no progress for 90 seconds"));

        Assert.AreEqual(BrokerFrameKind.Stalled, frame.Kind);
        Assert.AreEqual("no progress for 90 seconds", frame.Message);
    }

    [TestMethod]
    public void WireBytes_Golden_NoPayloadFrames()
    {
        AssertWireBytes(new HeartbeatFrame(), [0x01, 0x00, 0x00, 0x00, 0x08]);
        AssertWireBytes(new CaughtUpFrame(), [0x01, 0x00, 0x00, 0x00, 0x11]);
    }

    [TestMethod]
    [DataRow(0.0)]
    [DataRow(0.625)]
    [DataRow(1.0)]
    public void WatchCatchUpProgressFrame_RoundTrips_Fraction(double fraction)
    {
        Assert.AreEqual(fraction, RoundTrip(new WatchCatchUpProgressFrame(fraction)).Fraction);
    }

    [TestMethod]
    public void WireBytes_Golden_WatchCatchUpProgressFrame()
    {
        AssertWireBytes(new WatchCatchUpProgressFrame(0.625),
            [0x09, 0x00, 0x00, 0x00, 0x16, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xE4, 0x3F]);
    }

    [TestMethod]
    [DataRow(double.NaN)]
    [DataRow(double.NegativeInfinity)]
    [DataRow(double.PositiveInfinity)]
    [DataRow(-0.01)]
    [DataRow(1.01)]
    public void WatchCatchUpProgressFrame_InvalidFraction_IsRejectedByBothCodecDirections(double fraction)
    {
        var payload = new byte[sizeof(double)];
        BinaryPrimitives.WriteInt64LittleEndian(payload, BitConverter.DoubleToInt64Bits(fraction));
        var bytes = FrameWithPayload(BrokerFrameKind.WatchCatchUpProgress, payload);
        var buffer = new ArrayBufferWriter<byte>();

        Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(bytes, out _));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => BrokerProtocol.Write(buffer, new WatchCatchUpProgressFrame(fraction)));
        Assert.AreEqual(0, buffer.WrittenCount);
    }

    [TestMethod]
    public void WatchCatchUpProgressFrame_ShortPayload_IsRejected()
    {
        var bytes = FrameWithPayload(BrokerFrameKind.WatchCatchUpProgress, new byte[7]);

        var exception = Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(bytes, out _));
        Assert.Contains("8 bytes needed, 7 left", exception.Message);
    }

    [TestMethod]
    public void WireBytes_Golden_OpenChannelFrame()
    {
        AssertWireBytes(new OpenChannelFrame(1, 'c', "p"),
        [
            0x0D, 0x00, 0x00, 0x00, // totalLength = 13
            0x01, // kind = OpenChannel
            0x01, 0x00, 0x00, 0x00, // requestId = 1
            0x43, 0x00, // volume 'C'
            0x02, 0x00, 0x00, 0x00, 0x70, 0x00 // pipeName "p"
        ]);

        var buffer = new ArrayBufferWriter<byte>();
        Assert.ThrowsExactly<ArgumentException>(() => BrokerProtocol.Write(buffer, new OpenChannelFrame(1, default, "p")));
        Assert.AreEqual(0, buffer.WrittenCount);
    }

    [TestMethod]
    public void WireBytes_Golden_ChannelOpenedFrame()
    {
        AssertWireBytes(new ChannelOpenedFrame(3),
            [0x05, 0x00, 0x00, 0x00, 0x02, 0x03, 0x00, 0x00, 0x00]);
    }

    [TestMethod]
    public void WireBytes_Golden_QueryVolumeFrame()
    {
        AssertWireBytes(new QueryVolumeFrame(2, 'c'),
        [
            0x07, 0x00, 0x00, 0x00, // totalLength = 7
            0x03, // kind = QueryVolume
            0x02, 0x00, 0x00, 0x00, // requestId = 2
            0x43, 0x00 // volume 'C'
        ]);

        var buffer = new ArrayBufferWriter<byte>();
        Assert.ThrowsExactly<ArgumentException>(() => BrokerProtocol.Write(buffer, new QueryVolumeFrame(2, default)));
        Assert.AreEqual(0, buffer.WrittenCount);
    }

    [TestMethod]
    public void WireBytes_Golden_VolumeInfoFrame()
    {
        AssertWireBytes(new VolumeInfoFrame(5, 2, 3),
        [
            0x11, 0x00, 0x00, 0x00, // totalLength = 17 (1 + 4 + 4 + 8)
            0x04, // kind = VolumeInfo
            0x05, 0x00, 0x00, 0x00, // requestId = 5
            0x02, 0x00, 0x00, 0x00, // bytesPerFileRecordSegment = 2
            0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 // mftValidDataLength = 3
        ]);
    }

    [TestMethod]
    public void WireBytes_Golden_ErrorFrame()
    {
        AssertWireBytes(new ErrorFrame(42, "D"),
        [
            0x0B, 0x00, 0x00, 0x00, // totalLength = 11
            0x07, // kind = Error
            0x2A, 0x00, 0x00, 0x00, // requestId = 42
            0x02, 0x00, 0x00, 0x00, 0x44, 0x00 // message "D"
        ]);
    }

    [TestMethod]
    public void WireBytes_Golden_StalledFrame()
    {
        AssertWireBytes(new StalledFrame("D"),
        [
            0x07, 0x00, 0x00, 0x00, // totalLength = 7
            0x09, // kind = Stalled
            0x02, 0x00, 0x00, 0x00, 0x44, 0x00 // message "D"
        ]);
    }
}
