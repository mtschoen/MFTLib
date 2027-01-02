using System.Buffers;

namespace MFTLib;

// Frame write methods for BrokerProtocol, in BrokerFrameKind order. See BrokerProtocol.cs for
// the entry codec and ReadFrame dispatch, and BrokerProtocol.Payload.cs for the primitives.
static partial class BrokerProtocol
{
    // The one encode entry beside ReadFrame: writes the frame's length prefix, kind byte and payload.
    public static void Write(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        switch (frame)
        {
            case OpenChannelFrame typed:
                WriteOpenChannel(writer, typed);
                break;
            case ChannelOpenedFrame typed:
                WriteChannelOpened(writer, typed);
                break;
            case QueryVolumeFrame typed:
                WriteQueryVolume(writer, typed);
                break;
            case VolumeInfoFrame typed:
                WriteVolumeInfo(writer, typed);
                break;
            case GrowUsnJournalFrame typed:
                WriteGrowUsnJournal(writer, typed);
                break;
            case UsnJournalGrowthResultFrame typed:
                WriteUsnJournalGrowthResult(writer, typed);
                break;
            case ErrorFrame typed:
                WriteError(writer, typed);
                break;
            case StalledFrame typed:
                WriteStalled(writer, typed);
                break;
            case ArmAndScanFrame typed:
                WriteArmAndScan(writer, typed);
                break;
            case CursorFrame typed:
                WriteCursor(writer, typed);
                break;
            case ScanProgressFrame typed:
                WriteScanProgress(writer, typed);
                break;
            case CatchUpLostFrame typed:
                WriteCatchUpLost(writer, typed);
                break;
            case ScanReadyFrame typed:
                WriteScanReady(writer, typed);
                break;
            case JournalBatchFrame typed:
                WriteJournalBatch(writer, typed);
                break;
            case StartWatchFrame typed:
                WriteStartWatch(writer, typed);
                break;
            case ReadInlineContentFrame typed:
                WriteReadInlineContent(writer, typed);
                break;
            case InlineContentBatchFrame typed:
                WriteInlineContentBatch(writer, typed);
                break;
            case WatchCatchUpProgressFrame typed:
                WriteWatchCatchUpProgress(writer, typed);
                break;
            case LinkCapacityFrame typed:
                new PayloadWriter().UInt32(typed.Capacity).WriteTo(writer, typed.Kind);
                break;
            case LinkBatchFrame typed:
                WriteLinkBatch(writer, typed);
                break;
            case HeartbeatFrame or CaughtUpFrame or ScanCompletedFrame or InlineContentCompletedFrame:
                new PayloadWriter().WriteTo(writer, frame.Kind);
                break;
        }
    }

    // Control pipe

    // payload: [requestId u32][volume UTF-16 character][pipeName string]
    static void WriteOpenChannel(IBufferWriter<byte> writer, OpenChannelFrame frame)
    {
        new PayloadWriter().UInt32(frame.RequestId).Volume(frame.Volume).String(frame.PipeName)
            .WriteTo(writer, BrokerFrameKind.OpenChannel);
    }

    // payload: [requestId u32]
    static void WriteChannelOpened(IBufferWriter<byte> writer, ChannelOpenedFrame frame)
    {
        new PayloadWriter().UInt32(frame.RequestId).WriteTo(writer, BrokerFrameKind.ChannelOpened);
    }

    // payload: [requestId u32][volume UTF-16 character]
    static void WriteQueryVolume(IBufferWriter<byte> writer, QueryVolumeFrame frame)
    {
        new PayloadWriter().UInt32(frame.RequestId).Volume(frame.Volume).WriteTo(writer, BrokerFrameKind.QueryVolume);
    }

    // payload: [requestId u32][bytesPerFileRecordSegment u32][mftValidDataLength i64]
    static void WriteVolumeInfo(IBufferWriter<byte> writer, VolumeInfoFrame frame)
    {
        new PayloadWriter().UInt32(frame.RequestId).UInt32(frame.BytesPerFileRecordSegment)
            .Int64(frame.MftValidDataLength).WriteTo(writer, BrokerFrameKind.VolumeInfo);
    }

    // payload: [requestId u32][volume UTF-16 character][maximumSize i64][allocationDelta i64][allowAboveMaximumRecommendedSize byte, 0 or 1]
    static void WriteGrowUsnJournal(IBufferWriter<byte> writer, GrowUsnJournalFrame frame)
    {
        new PayloadWriter().UInt32(frame.RequestId).Volume(frame.Volume).Int64(frame.MaximumSize)
            .Int64(frame.AllocationDelta).Boolean(frame.AllowAboveMaximumRecommendedSize)
            .WriteTo(writer, BrokerFrameKind.GrowUsnJournal);
    }

    // payload: [requestId u32][outcome byte][requestedMaximumSize i64][maximumRecommendedSize i64][maximumSize i64][allocationDelta i64]
    static void WriteUsnJournalGrowthResult(IBufferWriter<byte> writer, UsnJournalGrowthResultFrame frame)
    {
        var growth = frame.Growth;
        if ((byte)growth.Outcome > (byte)UsnJournalGrowthOutcome.GrewLessThanRequested)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), growth.Outcome,
                $"Unknown journal growth outcome: {growth.Outcome}");
        }

        new PayloadWriter().UInt32(frame.RequestId).Byte((byte)growth.Outcome)
            .Int64(growth.RequestedMaximumSize).Int64(growth.MaximumRecommendedSize)
            .Int64(growth.JournalSettings.MaximumSize).Int64(growth.JournalSettings.AllocationDelta)
            .WriteTo(writer, BrokerFrameKind.UsnJournalGrowthResult);
    }

    // Any pipe

    // The longest message either text frame carries, in UTF-16 units; a longer one is cut and
    // marked, so an exception text never makes a frame the reader refuses.
    internal const int MaximumMessageUnits = 32768;
    internal const string TruncationMarker = "... (truncated)";

    static string FitMessage(string message)
    {
        return message.Length <= MaximumMessageUnits
            ? message
            : string.Concat(message.AsSpan(0, MaximumMessageUnits - TruncationMarker.Length), TruncationMarker);
    }

    // payload: [requestId u32 (0 on a volume pipe)][message string]
    static void WriteError(IBufferWriter<byte> writer, ErrorFrame frame)
    {
        new PayloadWriter().UInt32(frame.RequestId).String(FitMessage(frame.Message))
            .WriteTo(writer, BrokerFrameKind.Error);
    }

    // payload: [message string]
    static void WriteStalled(IBufferWriter<byte> writer, StalledFrame frame)
    {
        new PayloadWriter().String(FitMessage(frame.Message)).WriteTo(writer, BrokerFrameKind.Stalled);
    }

    // Volume pipe

    // payload: [sectionName string][includeFreed byte, 0 or 1][deleteOnClose byte, 0 or 1][expectedVolumeSerial u64]
    static void WriteArmAndScan(IBufferWriter<byte> writer, ArmAndScanFrame frame)
    {
        new PayloadWriter().String(frame.SectionName).Boolean(frame.IncludeFreed)
            .Boolean(frame.DeleteOnClose).UInt64(frame.ExpectedVolumeSerial)
            .WriteTo(writer, BrokerFrameKind.ArmAndScan);
    }

    // payload: [journalIdentifier u64][nextUsn i64]
    static void WriteCursor(IBufferWriter<byte> writer, CursorFrame frame)
    {
        new PayloadWriter().Cursor(frame.Cursor).WriteTo(writer, BrokerFrameKind.Cursor);
    }

    // payload: [phase i32][recordsProcessed i64][totalRecords nullable i64]
    // The volume is the channel's, so the progress sample's drive letter is not written.
    static void WriteScanProgress(IBufferWriter<byte> writer, ScanProgressFrame frame)
    {
        var progress = frame.Progress;
        new PayloadWriter().Int32((int)progress.Phase).Int64(progress.RecordsProcessed)
            .NullableInt64(progress.TotalRecords).WriteTo(writer, BrokerFrameKind.ScanProgress);
    }

    // payload: [cause i32][checkpointUsn i64][firstUsn i64][nextUsn i64][allocationDelta i64]
    //          [maximumSize i64][bytesBehind nullable i64][sizeThatWouldHaveRetained nullable i64]
    static void WriteCatchUpLost(IBufferWriter<byte> writer, CatchUpLostFrame frame)
    {
        var loss = frame.Loss;
        new PayloadWriter().Int32((int)loss.Cause).Int64(loss.CheckpointUsn).Int64(loss.FirstUsn)
            .Int64(loss.NextUsn).Int64(loss.AllocationDelta).Int64(loss.MaximumSize)
            .NullableInt64(loss.BytesBehind).NullableInt64(loss.SizeThatWouldHaveRetained)
            .WriteTo(writer, BrokerFrameKind.CatchUpLost);
    }

    // payload: [skippedRecordCount i64]
    static void WriteScanReady(IBufferWriter<byte> writer, ScanReadyFrame frame)
    {
        new PayloadWriter().Int64(frame.SkippedRecordCount).WriteTo(writer, BrokerFrameKind.ScanReady);
    }

    // payload: [count i32][count x ([recordNumber u32][parentRecordNumber u32][sequenceNumber u16][name string])]
    static void WriteLinkBatch(IBufferWriter<byte> writer, LinkBatchFrame frame)
    {
        frame.Validate();
        var payload = new PayloadWriter().Int32(frame.Links.Length);
        foreach (var (link, name) in frame.Links.Zip(frame.Names))
        {
            payload.ScannedLink(link).Utf16Units(name);
        }

        payload.WriteTo(writer, frame.Kind);
    }

    // payload: [journalIdentifier u64][nextUsn i64][entryCount i32][entries]
    static void WriteJournalBatch(IBufferWriter<byte> writer, JournalBatchFrame frame)
    {
        var payload = new PayloadWriter().Cursor(frame.Cursor).Int32(frame.Entries.Length);
        foreach (var entry in frame.Entries)
        {
            payload.Entry(entry);
        }

        payload.WriteTo(writer, BrokerFrameKind.JournalBatch);
    }

    // payload: [journalIdentifier u64][nextUsn i64]
    static void WriteStartWatch(IBufferWriter<byte> writer, StartWatchFrame frame)
    {
        new PayloadWriter().Cursor(frame.Cursor).WriteTo(writer, BrokerFrameKind.StartWatch);
    }

    // payload: [expectedVolumeSerial u64][count i32][count x ([recordNumber i64][sequenceNumber u16])]
    // A request's zero-based place in the array is its request index, the one its answer names.
    static void WriteReadInlineContent(IBufferWriter<byte> writer, ReadInlineContentFrame frame)
    {
        var payload = new PayloadWriter().UInt64(frame.ExpectedVolumeSerial).Int32(frame.Requests.Length);
        foreach (var request in frame.Requests.Span)
        {
            payload.InlineRequest(request);
        }

        payload.WriteTo(writer, BrokerFrameKind.ReadInlineContent);
    }

    // payload: [count i32][count x ([requestIndex i32][outcome byte][length i32][content bytes])]
    // A request index is the answered request's place in the channel's ReadInlineContent frame. A length is zero
    // unless the outcome is Returned.
    static void WriteInlineContentBatch(IBufferWriter<byte> writer, InlineContentBatchFrame frame)
    {
        var payload = new PayloadWriter().Int32(frame.Answers.Length);
        foreach (var answer in frame.Answers)
        {
            payload.InlineAnswer(answer, frame.Content.Span.Slice(answer.Offset, answer.Length));
        }

        payload.WriteTo(writer, BrokerFrameKind.InlineContentBatch);
    }

    // payload: [fraction binary64]
    static void WriteWatchCatchUpProgress(IBufferWriter<byte> writer, WatchCatchUpProgressFrame frame)
    {
        if (!(frame.Fraction >= 0.0 && frame.Fraction <= 1.0))
        {
            throw new ArgumentOutOfRangeException(nameof(frame), frame.Fraction, "Watch catch-up fraction must be between zero and one.");
        }

        new PayloadWriter().Int64(BitConverter.DoubleToInt64Bits(frame.Fraction)).WriteTo(writer, frame.Kind);
    }
}
