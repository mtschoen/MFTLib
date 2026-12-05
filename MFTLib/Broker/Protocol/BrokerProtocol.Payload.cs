using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using MFTLib.Index;

namespace MFTLib;

// Payload primitives shared by every frame's write and read. A payload is built in its own
// buffer so its length is known before the length prefix is written.
static partial class BrokerProtocol
{
    // Record number and sequence number: one inline content request on the wire. Its index within the frame is its
    // place in the array, so the request carries none.
    internal const int InlineContentRequestBytes = 8 + 2;

    // Request index within the channel's request frame, outcome and content length: the fixed part of one inline
    // content answer on the wire.
    const int InlineContentAnswerFixedBytes = 4 + 1 + 4;

    // The most requests one ReadInlineContent frame can carry: its kind byte, volume serial and count field leave the
    // rest of the frame limit to the requests, floor((16,777,216 - 13) / 10) of them.
    internal const int MaximumInlineContentRequestsPerFrame =
        (BrokerFrameStream.MaximumFrameLength - 1 - 8 - 4) / InlineContentRequestBytes;

    /// <summary>The payload bytes one inline content answer with <paramref name="contentLength" /> content bytes takes.</summary>
    internal static int InlineContentAnswerBytes(int contentLength) => InlineContentAnswerFixedBytes + contentLength;

    sealed class PayloadWriter
    {
        readonly ArrayBufferWriter<byte> _payload = new();

        public PayloadWriter Byte(byte value)
        {
            _payload.GetSpan(1)[0] = value;
            _payload.Advance(1);
            return this;
        }

        public PayloadWriter Boolean(bool value)
        {
            return Byte(value ? (byte)1 : (byte)0);
        }

        public PayloadWriter UInt32(uint value)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_payload.GetSpan(4), value);
            _payload.Advance(4);
            return this;
        }

        public PayloadWriter Int32(int value)
        {
            BinaryPrimitives.WriteInt32LittleEndian(_payload.GetSpan(4), value);
            _payload.Advance(4);
            return this;
        }

        public PayloadWriter UInt64(ulong value)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(_payload.GetSpan(8), value);
            _payload.Advance(8);
            return this;
        }

        public PayloadWriter Int64(long value)
        {
            BinaryPrimitives.WriteInt64LittleEndian(_payload.GetSpan(8), value);
            _payload.Advance(8);
            return this;
        }

        // [present byte][value int64], so every long value, negative ones included, round-trips.
        public PayloadWriter NullableInt64(long? value)
        {
            _payload.GetSpan(1)[0] = value.HasValue ? (byte)1 : (byte)0;
            _payload.Advance(1);
            return Int64(value ?? 0);
        }

        // [byteLength int32][UTF-16 bytes]
        public PayloadWriter String(string? value)
        {
            var bytes = Encoding.Unicode.GetBytes(string.Concat(value));
            Int32(bytes.Length);
            _payload.Write(bytes);
            return this;
        }

        public PayloadWriter Volume(VolumeKey volume)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(_payload.GetSpan(2), volume.Letter);
            _payload.Advance(2);
            return this;
        }

        public PayloadWriter Cursor(UsnJournalCursor cursor)
        {
            return UInt64(cursor.JournalIdentifier).Int64(cursor.NextUsn);
        }

        public void Entry(UsnJournalEntry entry)
        {
            WriteEntry(_payload, entry);
        }

        public void InlineRequest(MftRecordReadRequest request)
        {
            Int64(request.RecordNumber);
            BinaryPrimitives.WriteUInt16LittleEndian(_payload.GetSpan(2), request.SequenceNumber);
            _payload.Advance(2);
        }

        // [recordNumber u64][sequenceNumber u16][outcome byte][parentRecordNumber u64][name string]
        public void FileName(FileNameResolution fileName)
        {
            UInt64(fileName.RecordNumber);
            BinaryPrimitives.WriteUInt16LittleEndian(_payload.GetSpan(2), fileName.SequenceNumber);
            _payload.Advance(2);
            Byte((byte)fileName.Outcome).UInt64(fileName.ParentRecordNumber).String(fileName.Name);
        }

        public void InlineAnswer(BrokerInlineContentAnswer answer, ReadOnlySpan<byte> content)
        {
            Int32(answer.RequestIndex).Byte((byte)answer.Outcome).Int32(content.Length);
            _payload.Write(content);
        }

        public void WriteTo(IBufferWriter<byte> writer, BrokerFrameKind kind)
        {
            var totalLength = 1 + _payload.WrittenCount;
            if (totalLength > BrokerFrameStream.MaximumFrameLength)
            {
                throw new InvalidOperationException(FormattableString.Invariant(
                    $"Broker {kind} frame is {totalLength} bytes, over the {BrokerFrameStream.MaximumFrameLength}-byte frame limit."));
            }

            var span = writer.GetSpan(4 + totalLength);
            BinaryPrimitives.WriteInt32LittleEndian(span, totalLength);
            span[4] = (byte)kind;
            _payload.WrittenSpan.CopyTo(span[5..]);
            writer.Advance(4 + totalLength);
        }
    }

    // Every read checks the bytes it needs against what the frame holds, so a short or garbled
    // payload fails as InvalidDataException, the one failure a frame reader reports.
    ref struct PayloadReader(ReadOnlySpan<byte> payload)
    {
        // RecordNumber, ParentRecordNumber, SequenceNumber, Usn, Timestamp, Reason, FileAttributes
        // and the name length: the fixed part of one journal entry.
        const int EntryFixedBytes = 8 + 8 + 2 + 8 + 8 + 4 + 4 + 4;

        // RecordNumber, SequenceNumber, outcome, ParentRecordNumber and the name length: the fixed part of one file name.
        const int FileNameFixedBytes = 8 + 2 + 1 + 8 + 4;

        readonly ReadOnlySpan<byte> _payload = payload;
        int _offset;

        public byte Byte()
        {
            return Take(1)[0];
        }

        public bool Boolean()
        {
            var raw = Byte();
            return raw switch
            {
                0 => false,
                1 => true,
                _ => throw new InvalidDataException($"Unknown broker boolean value: {raw}")
            };
        }

        public uint UInt32()
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        }

        public int Int32()
        {
            return BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        }

        public ulong UInt64()
        {
            return BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        }

        public long Int64()
        {
            return BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        }

        public long? NullableInt64()
        {
            var present = Take(1)[0] != 0;
            var value = Int64();
            return present ? value : null;
        }

        public string String()
        {
            return Encoding.Unicode.GetString(Take(Length()));
        }

        public VolumeKey Volume()
        {
            var character = (char)BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
            VolumeKey volume;
            try
            {
                volume = new VolumeKey(character);
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException("Broker frame has an invalid drive character.", exception);
            }
            if (volume.Letter != character)
            {
                throw new InvalidDataException("Broker frame drive character is not normalized.");
            }
            return volume;
        }

        // A count of items that each take at least minimumItemBytes; a count the remaining bytes
        // cannot hold is malformed, so a garbled count never sizes an allocation.
        int Count(int minimumItemBytes)
        {
            var count = Int32();
            if (count < 0 || count > Remaining / minimumItemBytes)
            {
                throw new InvalidDataException($"Broker frame declares {count} items in {Remaining} bytes");
            }

            return count;
        }

        public int EntryCount() => Count(EntryFixedBytes);

        public int InlineContentRequestCount() => Count(InlineContentRequestBytes);

        public int InlineContentAnswerCount() => Count(InlineContentAnswerFixedBytes);

        public int FileNameCount() => Count(FileNameFixedBytes);

        // Only a resolved answer carries a parent and a name.
        public FileNameResolution FileName()
        {
            var recordNumber = UInt64();
            var sequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
            var outcomeRaw = Byte();
            var outcome = (FileNameLookupOutcome)outcomeRaw;
            if (!Enum.IsDefined(outcome))
            {
                throw new InvalidDataException($"Unknown file name lookup outcome: {outcomeRaw}");
            }

            var parentRecordNumber = UInt64();
            var name = String();
            if (outcome != FileNameLookupOutcome.Resolved && (parentRecordNumber != 0 || name.Length != 0))
            {
                throw new InvalidDataException($"File name lookup outcome {outcome} carries a parent or a name");
            }

            if (outcome == FileNameLookupOutcome.Resolved && name.Length == 0)
            {
                throw new InvalidDataException("A resolved file name lookup carries no name");
            }

            return new FileNameResolution(recordNumber, sequenceNumber, outcome, parentRecordNumber, name);
        }

        public MftRecordReadRequest InlineRequest()
        {
            var recordNumber = Int64();
            var sequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
            return new MftRecordReadRequest(recordNumber, sequenceNumber);
        }

        // One answer's fixed part; its content bytes are appended to <paramref name="content" />.
        public BrokerInlineContentAnswer InlineAnswer(ArrayBufferWriter<byte> content)
        {
            var requestIndex = Int32();
            var outcomeRaw = Byte();
            var outcome = (InlineContentOutcome)outcomeRaw;
            if (!Enum.IsDefined(outcome))
            {
                throw new InvalidDataException($"Unknown inline content outcome: {outcomeRaw}");
            }

            var length = Length();
            if (length != 0 && outcome != InlineContentOutcome.Returned)
            {
                throw new InvalidDataException($"Inline content outcome {outcome} carries {length} content bytes");
            }

            var offset = content.WrittenCount;
            content.Write(Take(length));
            return new BrokerInlineContentAnswer(requestIndex, outcome, offset, length);
        }

        public readonly void RequireComplete()
        {
            if (Remaining != 0)
            {
                throw new InvalidDataException($"Broker frame has {Remaining} trailing bytes");
            }
        }

        public UsnJournalEntry Entry()
        {
            if (Remaining < EntryFixedBytes)
            {
                throw Truncated(EntryFixedBytes);
            }

            var nameLength = BinaryPrimitives.ReadInt32LittleEndian(_payload[(_offset + EntryFixedBytes - 4)..]);
            if (nameLength < 0 || nameLength > Remaining - EntryFixedBytes)
            {
                throw new InvalidDataException($"Broker journal entry declares a {nameLength}-byte name");
            }

            var entry = ReadEntry(_payload[_offset..], out var consumed);
            _offset += consumed;
            return entry;
        }

        readonly int Remaining => _payload.Length - _offset;

        int Length()
        {
            var length = Int32();
            if (length < 0 || length > Remaining)
            {
                throw new InvalidDataException($"Broker frame declares a {length}-byte field in {Remaining} bytes");
            }

            return length;
        }

        ReadOnlySpan<byte> Take(int bytes)
        {
            if (bytes > Remaining)
            {
                throw Truncated(bytes);
            }

            var taken = _payload.Slice(_offset, bytes);
            _offset += bytes;
            return taken;
        }

        readonly InvalidDataException Truncated(int bytes)
        {
            return new InvalidDataException($"Broker frame payload is truncated: {bytes} bytes needed, {Remaining} left");
        }
    }
}
