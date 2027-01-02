using System.Buffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The broker wire: every frame kind round-trips through its writer and reader, the golden
///     bytes pin the layout, and a frame the reader cannot decode fails as
///     <see cref="InvalidDataException" />. Control-pipe kinds are in the Frames partial,
///     volume-pipe kinds in the Scan partial, the journal grow pair in the GrowUsnJournalFrames partial.
/// </summary>
[TestClass]
public partial class BrokerProtocolTests
{
    static void AssertWireBytes(BrokerFrame frame, byte[] expected)
    {
        var buffer = new ArrayBufferWriter<byte>();
        BrokerProtocol.Write(buffer, frame);
        Assert.AreSequenceEqual(expected, [.. buffer.WrittenSpan]);
    }

    // Writes one frame from its expected model, reads it back, and checks every field and the byte count.
    static TFrame RoundTrip<TFrame>(TFrame expected)
        where TFrame : BrokerFrame
    {
        var buffer = new ArrayBufferWriter<byte>();
        BrokerProtocol.Write(buffer, expected);
        var decoded = BrokerProtocol.ReadFrame(buffer.WrittenSpan, out var consumed);
        Assert.AreEqual(buffer.WrittenCount, consumed);
        Assert.IsInstanceOfType<TFrame>(decoded);
        var actual = (TFrame)decoded;
        AssertFrameEqual(expected, actual);
        return actual;
    }

    static void AssertFrameEqual<TFrame>(TFrame expected, TFrame actual)
        where TFrame : BrokerFrame
    {
        Assert.AreEqual(expected.Kind, actual.Kind);
        switch (expected, actual)
        {
            case (JournalBatchFrame expectedBatch, JournalBatchFrame actualBatch):
                Assert.AreEqual(expectedBatch.Cursor, actualBatch.Cursor);
                Assert.HasCount(expectedBatch.Entries.Length, actualBatch.Entries);
                for (var index = 0; index < expectedBatch.Entries.Length; index++)
                {
                    var expectedEntry = expectedBatch.Entries[index];
                    var actualEntry = actualBatch.Entries[index];
                    Assert.AreEqual(expectedEntry.RecordNumber, actualEntry.RecordNumber);
                    Assert.AreEqual(expectedEntry.ParentRecordNumber, actualEntry.ParentRecordNumber);
                    Assert.AreEqual(expectedEntry.SequenceNumber, actualEntry.SequenceNumber);
                    Assert.AreEqual(expectedEntry.Usn, actualEntry.Usn);
                    Assert.AreEqual(expectedEntry.TimestampUtc, actualEntry.TimestampUtc);
                    Assert.AreEqual(expectedEntry.Reason, actualEntry.Reason);
                    Assert.AreEqual(expectedEntry.FileAttributes, actualEntry.FileAttributes);
                    Assert.AreEqual(expectedEntry.FileName, actualEntry.FileName);
                }

                break;

            case (LinkBatchFrame expectedLinks, LinkBatchFrame actualLinks):
                Assert.AreSequenceEqual(expectedLinks.Links, actualLinks.Links);
                Assert.AreSequenceEqual(expectedLinks.Names, actualLinks.Names);
                break;

            case (ReadInlineContentFrame expectedRead, ReadInlineContentFrame actualRead):
                Assert.AreEqual(expectedRead.ExpectedVolumeSerial, actualRead.ExpectedVolumeSerial);
                Assert.AreSequenceEqual(expectedRead.Requests.ToArray(), actualRead.Requests.ToArray());
                break;

            case (InlineContentBatchFrame expectedInline, InlineContentBatchFrame actualInline):
                Assert.AreSequenceEqual(expectedInline.Answers, actualInline.Answers);
                Assert.AreSequenceEqual(expectedInline.Content.ToArray(), actualInline.Content.ToArray());
                break;

            default:
                Assert.AreEqual(expected, actual);
                break;
        }
    }

    [TestMethod]
    public void ReadFrame_SetsConsumedToFullFrameLength()
    {
        var buffer = new ArrayBufferWriter<byte>();
        BrokerProtocol.Write(buffer, new ErrorFrame(1, "test"));
        BrokerProtocol.Write(buffer, new HeartbeatFrame());

        var firstFrame = BrokerProtocol.ReadFrame(buffer.WrittenSpan, out var consumed);

        Assert.AreEqual(BrokerFrameKind.Error, firstFrame.Kind);
        Assert.AreEqual(buffer.WrittenCount - 5, consumed, "The reader stops at the end of the first frame.");

        var secondFrame = BrokerProtocol.ReadFrame(buffer.WrittenSpan[consumed..], out var secondConsumed);

        Assert.AreEqual(BrokerFrameKind.Heartbeat, secondFrame.Kind);
        Assert.AreEqual(5, secondConsumed);
    }

    [TestMethod]
    [DataRow((byte)0)]
    [DataRow((byte)25)]
    [DataRow((byte)99)]
    public void ReadFrame_UnknownKind_ThrowsInvalidDataException(byte kind)
    {
        var buffer = new ArrayBufferWriter<byte>();
        BrokerProtocol.Write(buffer, new HeartbeatFrame()); // any no-payload frame gives the right shape
        var bytes = buffer.WrittenSpan.ToArray();
        bytes[4] = kind; // a value no BrokerFrameKind defines

        var exception = Assert.ThrowsExactly<InvalidDataException>(() => BrokerProtocol.ReadFrame(bytes, out _));
        Assert.AreEqual($"Unknown frame kind: {kind}", exception.Message);
    }

    [TestMethod]
    public void WireTable_NumbersKindsDenselyFromOne()
    {
        var kinds = Enum.GetValues<BrokerFrameKind>().Select(kind => (int)kind).Order().ToArray();

        Assert.AreSequenceEqual([.. Enumerable.Range(1, 24)], kinds, "The wire numbers kinds densely from 1.");
    }
}
