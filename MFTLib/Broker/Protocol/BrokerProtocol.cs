using System.Buffers;
using System.Buffers.Binary;
using MFTLib.Index;

namespace MFTLib;

/// <summary>
///     Binary frame codec for broker IPC. Fixed-width little-endian numeric fields and
///     length-prefixed UTF-16 strings.
///     Every frame: [totalLength int32][kind byte][payload]
///     totalLength counts the kind byte plus payload bytes.
///     ReadFrame sets out consumed to the full frame length including the 4-byte length prefix.
///     This file holds the entry codec and the read side; the write methods live in
///     BrokerProtocol.Write.cs and the payload primitives in BrokerProtocol.Payload.cs.
/// </summary>
static partial class BrokerProtocol
{
    // Journal entry serialization

    public static void WriteEntry(IBufferWriter<byte> writer, UsnJournalEntry entry)
    {
        const int fixedFieldsBytes = 8 + 8 + 2 + 8 + 8 + 4 + 4;
        var span = writer.GetSpan(fixedFieldsBytes);
        var offset = 0;
        BinaryPrimitives.WriteUInt64LittleEndian(span[offset..], entry.RecordNumber);
        offset += 8;
        BinaryPrimitives.WriteUInt64LittleEndian(span[offset..], entry.ParentRecordNumber);
        offset += 8;
        BinaryPrimitives.WriteUInt16LittleEndian(span[offset..], entry.SequenceNumber);
        offset += 2;
        BinaryPrimitives.WriteInt64LittleEndian(span[offset..], entry.Usn);
        offset += 8;
        BinaryPrimitives.WriteInt64LittleEndian(span[offset..], entry.TimestampUtc.Ticks);
        offset += 8;
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], (uint)entry.Reason);
        offset += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(span[offset..], (uint)entry.FileAttributes);
        offset += 4;
        writer.Advance(offset);
        WriteUtf16Units(writer, entry.FileName);
    }

    public static UsnJournalEntry ReadEntry(ReadOnlySpan<byte> span, out int consumed)
    {
        var offset = 0;
        var recordNumber = BinaryPrimitives.ReadUInt64LittleEndian(span[offset..]);
        offset += 8;
        var parentRecordNumber = BinaryPrimitives.ReadUInt64LittleEndian(span[offset..]);
        offset += 8;
        var sequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(span[offset..]);
        offset += 2;
        var usn = BinaryPrimitives.ReadInt64LittleEndian(span[offset..]);
        offset += 8;
        var ticks = BinaryPrimitives.ReadInt64LittleEndian(span[offset..]);
        if ((ulong)ticks > (ulong)DateTime.MaxValue.Ticks)
        {
            throw new InvalidDataException("Journal entry timestamp is outside the DateTime range.");
        }

        offset += 8;
        var reason = BinaryPrimitives.ReadUInt32LittleEndian(span[offset..]);
        offset += 4;
        var attributes = BinaryPrimitives.ReadUInt32LittleEndian(span[offset..]);
        offset += 4;
        var nameLength = BinaryPrimitives.ReadInt32LittleEndian(span[offset..]);
        offset += 4;
        if (nameLength < 0 || nameLength > span.Length - offset)
        {
            throw new InvalidDataException($"Broker journal entry declares a {nameLength}-byte name");
        }

        var fileName = ReadUtf16Units(span.Slice(offset, nameLength), "Broker journal entry name");
        offset += nameLength;
        consumed = offset;
        return new UsnJournalEntry(new UsnJournalEntryOptions
        {
            RecordNumber = recordNumber,
            ParentRecordNumber = parentRecordNumber,
            SequenceNumber = sequenceNumber,
            Usn = usn,
            TimestampUtc = new DateTime(ticks, DateTimeKind.Utc),
            Reason = (UsnReason)reason,
            FileAttributes = (FileAttributes)attributes,
            FileName = fileName
        });
    }

    public static BrokerFrame ReadFrame(ReadOnlySpan<byte> span, out int consumed)
    {
        var totalLength = BinaryPrimitives.ReadInt32LittleEndian(span);
        consumed = 4 + totalLength;
        var kind = (BrokerFrameKind)span[4];
        var payload = new PayloadReader(span.Slice(5, totalLength - 1)); // skip 4-byte prefix + 1 kind byte

        BrokerFrame frame = kind switch
        {
            BrokerFrameKind.OpenChannel => new OpenChannelFrame(
                payload.UInt32(), payload.Volume(), payload.String()),
            BrokerFrameKind.ChannelOpened => new ChannelOpenedFrame(payload.UInt32()),
            BrokerFrameKind.QueryVolume => new QueryVolumeFrame(payload.UInt32(), payload.Volume()),
            BrokerFrameKind.VolumeInfo => new VolumeInfoFrame(
                payload.UInt32(), payload.UInt32(), payload.Int64()),
            BrokerFrameKind.GrowUsnJournal => new GrowUsnJournalFrame(
                payload.UInt32(), payload.Volume(), payload.Int64(), payload.Int64(), payload.Boolean()),
            BrokerFrameKind.UsnJournalGrowthResult => ReadUsnJournalGrowthResultFrame(ref payload),
            BrokerFrameKind.Error => new ErrorFrame(payload.UInt32(), payload.String()),
            BrokerFrameKind.Heartbeat => new HeartbeatFrame(),
            BrokerFrameKind.Stalled => new StalledFrame(payload.String()),
            BrokerFrameKind.ArmAndScan => ReadArmAndScanFrame(ref payload),
            BrokerFrameKind.Cursor => new CursorFrame(ReadCursor(ref payload)),
            BrokerFrameKind.ScanProgress => new ScanProgressFrame(ReadScanProgress(ref payload)),
            BrokerFrameKind.CatchUpLost => ReadCatchUpLostFrame(ref payload),
            BrokerFrameKind.ScanReady => new ScanReadyFrame(payload.Int64()),
            BrokerFrameKind.JournalBatch => ReadJournalBatchFrame(ref payload),
            BrokerFrameKind.StartWatch => new StartWatchFrame(ReadCursor(ref payload)),
            BrokerFrameKind.CaughtUp => new CaughtUpFrame(),
            BrokerFrameKind.ScanCompleted => new ScanCompletedFrame(),
            BrokerFrameKind.ReadInlineContent => ReadReadInlineContentFrame(ref payload),
            BrokerFrameKind.InlineContentBatch => ReadInlineContentBatchFrame(ref payload),
            BrokerFrameKind.InlineContentCompleted => new InlineContentCompletedFrame(),
            BrokerFrameKind.WatchCatchUpProgress => ReadWatchCatchUpProgress(ref payload),
            BrokerFrameKind.LinkCapacity => new LinkCapacityFrame(payload.UInt32()),
            BrokerFrameKind.LinkBatch => ReadLinkBatchFrame(ref payload),
            _ => throw new InvalidDataException($"Unknown frame kind: {kind}")
        };

        payload.RequireComplete();
        return frame;
    }

    // Private read helpers

    static WatchCatchUpProgressFrame ReadWatchCatchUpProgress(ref PayloadReader payload)
    {
        var fraction = BitConverter.Int64BitsToDouble(payload.Int64());
        if (!(fraction >= 0.0 && fraction <= 1.0))
        {
            throw new InvalidDataException(FormattableString.Invariant($"Invalid watch catch-up fraction: {fraction}."));
        }

        return new WatchCatchUpProgressFrame(fraction);
    }

    static UsnJournalGrowthResultFrame ReadUsnJournalGrowthResultFrame(ref PayloadReader payload)
    {
        var requestId = payload.UInt32();
        var outcome = ReadJournalGrowthOutcome(ref payload);
        var requestedMaximumSize = payload.Int64();
        var maximumRecommendedSize = payload.Int64();
        var maximumSize = payload.Int64();
        var allocationDelta = payload.Int64();
        return new UsnJournalGrowthResultFrame(requestId, new UsnJournalGrowthResult
        {
            Outcome = outcome,
            RequestedMaximumSize = requestedMaximumSize,
            MaximumRecommendedSize = maximumRecommendedSize,
            JournalSettings = new UsnJournalSettings
            {
                MaximumSize = maximumSize,
                AllocationDelta = allocationDelta
            }
        });
    }

    static UsnJournalGrowthOutcome ReadJournalGrowthOutcome(ref PayloadReader payload)
    {
        var raw = payload.Byte();
        if (raw > (byte)UsnJournalGrowthOutcome.GrewLessThanRequested)
        {
            throw new InvalidDataException($"Unknown journal growth outcome: {raw}");
        }

        return (UsnJournalGrowthOutcome)raw;
    }

    static UsnJournalCursor ReadCursor(ref PayloadReader payload)
    {
        var journalIdentifier = payload.UInt64();
        return new UsnJournalCursor(journalIdentifier, payload.Int64());
    }

    static ArmAndScanFrame ReadArmAndScanFrame(ref PayloadReader payload)
    {
        var sectionName = payload.String();
        var includeFreed = payload.Boolean();
        var deleteOnClose = payload.Boolean();
        return new ArmAndScanFrame(sectionName, includeFreed, deleteOnClose, payload.UInt64());
    }

    static LinkBatchFrame ReadLinkBatchFrame(ref PayloadReader payload)
    {
        var count = payload.LinkCount();
        var links = new MftScannedLink[count];
        var names = new string[count];
        for (var index = 0; index < count; index++)
        {
            links[index] = payload.ScannedLink();
            names[index] = payload.Utf16Units();
        }

        return new LinkBatchFrame(links, names);
    }

    static JournalBatchFrame ReadJournalBatchFrame(ref PayloadReader payload)
    {
        var cursor = ReadCursor(ref payload);
        var entryCount = payload.EntryCount();
        var entries = new List<UsnJournalEntry>(entryCount);
        while (entries.Count < entryCount)
        {
            entries.Add(payload.Entry());
        }

        return new JournalBatchFrame(cursor, [.. entries]);
    }

    // Requests must ascend by record number, the order the native reader coalesces in, and name no negative record.
    static ReadInlineContentFrame ReadReadInlineContentFrame(ref PayloadReader payload)
    {
        var expectedVolumeSerial = payload.UInt64();
        var requests = new MftRecordReadRequest[payload.InlineContentRequestCount()];
        for (var index = 0; index < requests.Length; index++)
        {
            requests[index] = payload.InlineRequest();
            if (requests[index].RecordNumber < 0 || (index > 0 && requests[index].RecordNumber < requests[index - 1].RecordNumber))
            {
                throw new InvalidDataException(
                    $"Inline content request {index} names record {requests[index].RecordNumber} out of ascending order");
            }
        }

        return new ReadInlineContentFrame(requests, expectedVolumeSerial);
    }

    static InlineContentBatchFrame ReadInlineContentBatchFrame(ref PayloadReader payload)
    {
        var answerCount = payload.InlineContentAnswerCount();
        var answers = new List<BrokerInlineContentAnswer>(answerCount);
        var content = new ArrayBufferWriter<byte>();
        while (answers.Count < answerCount)
        {
            answers.Add(payload.InlineAnswer(content));
        }

        return new InlineContentBatchFrame([.. answers], content.WrittenMemory);
    }

    static CatchUpLostFrame ReadCatchUpLostFrame(ref PayloadReader payload)
    {
        var cause = (JournalCheckpointLossCause)payload.Int32();
        if (!Enum.IsDefined(cause))
        {
            throw new InvalidDataException($"Unknown checkpoint loss cause: {(int)cause}");
        }

        var loss = new BrokerCatchUpLoss(cause, payload.Int64(), payload.Int64(), payload.Int64(),
            payload.Int64(), payload.Int64(), payload.NullableInt64(), payload.NullableInt64());
        return new CatchUpLostFrame(loss);
    }

    static BlockWriteProgress ReadScanProgress(ref PayloadReader payload)
    {
        var phaseRaw = payload.Int32();
        var phase = (BlockScanPhase)phaseRaw;
        if (phaseRaw < byte.MinValue || phaseRaw > byte.MaxValue || !Enum.IsDefined(phase))
        {
            throw new InvalidDataException($"Unknown broker scan phase: {phaseRaw}");
        }

        return new BlockWriteProgress(phase, payload.Int64(), payload.NullableInt64());
    }
}
