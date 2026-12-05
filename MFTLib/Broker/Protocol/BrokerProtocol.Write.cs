using System.Buffers;

namespace MFTLib;

// Frame write methods for BrokerProtocol, in BrokerFrameKind order. See BrokerProtocol.cs for
// the entry codec and ReadFrame dispatch, and BrokerProtocol.Payload.cs for the primitives.
static partial class BrokerProtocol
{
    // The one encode entry beside ReadFrame: writes the frame's length prefix, kind byte and payload.
    public static void Write(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        switch (frame.Kind)
        {
            case BrokerFrameKind.OpenChannel:
                WriteOpenChannel(writer, frame);
                break;
            case BrokerFrameKind.ChannelOpened:
                WriteChannelOpened(writer, frame);
                break;
            case BrokerFrameKind.QueryVolume:
                WriteQueryVolume(writer, frame);
                break;
            case BrokerFrameKind.VolumeInfo:
                WriteVolumeInfo(writer, frame);
                break;
            case BrokerFrameKind.GrowUsnJournal:
                WriteGrowUsnJournal(writer, frame);
                break;
            case BrokerFrameKind.UsnJournalGrowthResult:
                WriteUsnJournalGrowthResult(writer, frame);
                break;
            case BrokerFrameKind.Error:
                WriteError(writer, frame);
                break;
            case BrokerFrameKind.Heartbeat:
                WriteHeartbeat(writer, frame);
                break;
            case BrokerFrameKind.Stalled:
                WriteStalled(writer, frame);
                break;
            case BrokerFrameKind.ArmAndScan:
                WriteArmAndScan(writer, frame);
                break;
            case BrokerFrameKind.Cursor:
                WriteCursor(writer, frame);
                break;
            case BrokerFrameKind.ScanProgress:
                WriteScanProgress(writer, frame);
                break;
            case BrokerFrameKind.CatchUpLost:
                WriteCatchUpLost(writer, frame);
                break;
            case BrokerFrameKind.ScanReady:
                WriteScanReady(writer, frame);
                break;
            case BrokerFrameKind.JournalBatch:
                WriteJournalBatch(writer, frame);
                break;
            case BrokerFrameKind.StartWatch:
                WriteStartWatch(writer, frame);
                break;
            case BrokerFrameKind.CaughtUp:
                WriteCaughtUp(writer, frame);
                break;
            case BrokerFrameKind.ScanCompleted:
                WriteScanCompleted(writer, frame);
                break;
            case BrokerFrameKind.ReadInlineContent:
                WriteReadInlineContent(writer, frame);
                break;
            case BrokerFrameKind.InlineContentBatch:
                WriteInlineContentBatch(writer, frame);
                break;
            case BrokerFrameKind.InlineContentCompleted:
                WriteInlineContentCompleted(writer, frame);
                break;
            default:
                throw new InvalidDataException($"Unknown frame kind: {frame.Kind}");
        }
    }

    // Control pipe

    // payload: [requestId u32][volume UTF-16 character][pipeName string]
    static void WriteOpenChannel(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        new PayloadWriter().UInt32(frame.RequestId).Volume(frame.RequireVolume()).String(frame.PipeName)
            .WriteTo(writer, BrokerFrameKind.OpenChannel);
    }

    // payload: [requestId u32]
    static void WriteChannelOpened(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        new PayloadWriter().UInt32(frame.RequestId).WriteTo(writer, BrokerFrameKind.ChannelOpened);
    }

    // payload: [requestId u32][volume UTF-16 character]
    static void WriteQueryVolume(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        new PayloadWriter().UInt32(frame.RequestId).Volume(frame.RequireVolume()).WriteTo(writer, BrokerFrameKind.QueryVolume);
    }

    // payload: [requestId u32][bytesPerFileRecordSegment u32][mftValidDataLength i64]
    static void WriteVolumeInfo(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        new PayloadWriter().UInt32(frame.RequestId).UInt32(frame.BytesPerFileRecordSegment)
            .Int64(frame.MftValidDataLength).WriteTo(writer, BrokerFrameKind.VolumeInfo);
    }

    // payload: [requestId u32][volume UTF-16 character][maximumSize i64][allocationDelta i64][allowAboveMaximumRecommendedSize byte, 0 or 1]
    static void WriteGrowUsnJournal(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        new PayloadWriter().UInt32(frame.RequestId).Volume(frame.RequireVolume()).Int64(frame.JournalMaximumSize)
            .Int64(frame.JournalAllocationDelta).Boolean(frame.JournalAllowAboveMaximumRecommendedSize)
            .WriteTo(writer, BrokerFrameKind.GrowUsnJournal);
    }

    // payload: [requestId u32][outcome byte][requestedMaximumSize i64][maximumRecommendedSize i64][maximumSize i64][allocationDelta i64]
    static void WriteUsnJournalGrowthResult(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        if ((byte)frame.JournalGrowthOutcome > (byte)UsnJournalGrowthOutcome.Unchanged)
        {
            throw new ArgumentOutOfRangeException(nameof(frame), frame.JournalGrowthOutcome,
                $"Unknown journal growth outcome: {frame.JournalGrowthOutcome}");
        }

        new PayloadWriter().UInt32(frame.RequestId).Byte((byte)frame.JournalGrowthOutcome)
            .Int64(frame.JournalRequestedMaximumSize).Int64(frame.JournalMaximumRecommendedSize)
            .Int64(frame.JournalMaximumSize).Int64(frame.JournalAllocationDelta)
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
    static void WriteError(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        new PayloadWriter().UInt32(frame.RequestId).String(FitMessage(frame.RequireMessage()))
            .WriteTo(writer, BrokerFrameKind.Error);
    }

    static void WriteHeartbeat(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        _ = frame;
        new PayloadWriter().WriteTo(writer, BrokerFrameKind.Heartbeat);
    }

    // payload: [message string]
    static void WriteStalled(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        new PayloadWriter().String(FitMessage(frame.RequireMessage())).WriteTo(writer, BrokerFrameKind.Stalled);
    }

    // Volume pipe

    // payload: [sectionName string][includeFreed byte, 0 or 1][deleteOnClose byte, 0 or 1][expectedVolumeSerial u64]
    static void WriteArmAndScan(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        new PayloadWriter().String(frame.SectionName).Boolean(frame.IncludeFreed)
            .Boolean(frame.DeleteOnClose).UInt64(frame.ExpectedVolumeSerial)
            .WriteTo(writer, BrokerFrameKind.ArmAndScan);
    }

    // payload: [journalIdentifier u64][nextUsn i64]
    static void WriteCursor(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        new PayloadWriter().Cursor(frame.Cursor).WriteTo(writer, BrokerFrameKind.Cursor);
    }

    // payload: [phase i32][recordsProcessed i64][totalRecords nullable i64]
    // The volume is the channel's, so the progress sample's drive letter is not written.
    static void WriteScanProgress(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        var progress = frame.Progress.GetValueOrDefault();
        new PayloadWriter().Int32((int)progress.Phase).Int64(progress.RecordsProcessed)
            .NullableInt64(progress.TotalRecords).WriteTo(writer, BrokerFrameKind.ScanProgress);
    }

    // payload: [cause i32][checkpointUsn i64][firstUsn i64][nextUsn i64][allocationDelta i64]
    //          [maximumSize i64][bytesBehind nullable i64][sizeThatWouldHaveRetained nullable i64]
    static void WriteCatchUpLost(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        var loss = frame.CatchUpLoss.GetValueOrDefault();
        new PayloadWriter().Int32((int)loss.Cause).Int64(loss.CheckpointUsn).Int64(loss.FirstUsn)
            .Int64(loss.NextUsn).Int64(loss.AllocationDelta).Int64(loss.MaximumSize)
            .NullableInt64(loss.BytesBehind).NullableInt64(loss.SizeThatWouldHaveRetained)
            .WriteTo(writer, BrokerFrameKind.CatchUpLost);
    }

    // payload: [skippedRecordCount i64]
    static void WriteScanReady(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        new PayloadWriter().Int64(frame.SkippedRecordCount).WriteTo(writer, BrokerFrameKind.ScanReady);
    }

    // payload: [journalIdentifier u64][nextUsn i64][entryCount i32][entries][fileNameCount i32][file names]
    static void WriteJournalBatch(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        var payload = new PayloadWriter().Cursor(frame.Cursor).Int32(frame.Entries.Length);
        foreach (var entry in frame.Entries)
        {
            payload.Entry(entry);
        }

        payload.Int32(frame.FileNames.Length);
        foreach (var fileName in frame.FileNames)
        {
            payload.FileName(fileName);
        }

        payload.WriteTo(writer, BrokerFrameKind.JournalBatch);
    }

    // payload: [journalIdentifier u64][nextUsn i64]
    static void WriteStartWatch(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        new PayloadWriter().Cursor(frame.Cursor).WriteTo(writer, BrokerFrameKind.StartWatch);
    }

    static void WriteCaughtUp(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        _ = frame;
        new PayloadWriter().WriteTo(writer, BrokerFrameKind.CaughtUp);
    }

    // No payload: successful completion of scan catch-up.
    static void WriteScanCompleted(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        _ = frame;
        new PayloadWriter().WriteTo(writer, BrokerFrameKind.ScanCompleted);
    }

    // payload: [expectedVolumeSerial u64][count i32][count x ([recordNumber i64][sequenceNumber u16])]
    // A request's zero-based place in the array is its request index, the one its answer names.
    static void WriteReadInlineContent(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        var payload = new PayloadWriter().UInt64(frame.ExpectedVolumeSerial).Int32(frame.InlineContentRequests.Length);
        foreach (var request in frame.InlineContentRequests.Span)
        {
            payload.InlineRequest(request);
        }

        payload.WriteTo(writer, BrokerFrameKind.ReadInlineContent);
    }

    // payload: [count i32][count x ([requestIndex i32][outcome byte][length i32][content bytes])]
    // A request index is the answered request's place in the channel's ReadInlineContent frame. A length is zero
    // unless the outcome is Returned.
    static void WriteInlineContentBatch(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        var payload = new PayloadWriter().Int32(frame.InlineContentAnswers.Length);
        foreach (var answer in frame.InlineContentAnswers)
        {
            payload.InlineAnswer(answer, frame.InlineContent.Span.Slice(answer.Offset, answer.Length));
        }

        payload.WriteTo(writer, BrokerFrameKind.InlineContentBatch);
    }

    // No payload: every request of the channel was answered.
    static void WriteInlineContentCompleted(IBufferWriter<byte> writer, BrokerFrame frame)
    {
        _ = frame;
        new PayloadWriter().WriteTo(writer, BrokerFrameKind.InlineContentCompleted);
    }
}
