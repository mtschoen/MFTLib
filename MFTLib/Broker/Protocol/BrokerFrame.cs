using System.Buffers.Text;
using System.Security.Cryptography;
using MFTLib.Index;

namespace MFTLib;

/// <summary>
///     Frame kinds of the broker wire. The control pipe carries the request kinds that carry a
///     request id (<see cref="OpenChannel" />, <see cref="QueryVolume" />,
///     <see cref="GrowUsnJournal" />) and their replies. A volume pipe carries one operation for
///     the volume its <see cref="OpenChannel" /> named: the client writes one request
///     (<see cref="ArmAndScan" />, <see cref="StartWatch" /> or <see cref="ReadInlineContent" />) and every
///     frame after it flows from the host.
/// </summary>
enum BrokerFrameKind : byte
{
    OpenChannel = 1,
    ChannelOpened = 2,
    QueryVolume = 3,
    VolumeInfo = 4,
    GrowUsnJournal = 5,
    UsnJournalGrowthResult = 6,
    Error = 7,
    Heartbeat = 8,
    Stalled = 9,
    ArmAndScan = 10,
    Cursor = 11,
    ScanProgress = 12,
    CatchUpLost = 13,
    ScanReady = 14,
    JournalBatch = 15,
    StartWatch = 16,
    CaughtUp = 17,
    ScanCompleted = 18,
    ReadInlineContent = 19,
    InlineContentBatch = 20,
    InlineContentCompleted = 21,
    WatchCatchUpProgress = 22,
    LinkCapacity = 23,
    LinkBatch = 24
}

/// <summary>
///     One answer of an <see cref="BrokerFrameKind.InlineContentBatch" /> frame. The content of every answer of a frame
///     lies end to end in the frame's one content buffer; it is empty unless the outcome is
///     <see cref="InlineContentOutcome.Returned" />. <see cref="RequestIndex" /> is the zero-based index of the answered
///     request within its channel's <see cref="BrokerFrameKind.ReadInlineContent" /> frame.
/// </summary>
readonly record struct BrokerInlineContentAnswer(int RequestIndex, InlineContentOutcome Outcome, int Offset, int Length);

/// <summary>
///     The journal facts a <see cref="BrokerFrameKind.CatchUpLost" /> frame carries: the fields of
///     the <see cref="JournalCheckpointLoss" /> the host proved against the live journal. The volume
///     is the channel's, so the wire carries neither the volume nor which check produced the loss.
/// </summary>
readonly record struct BrokerCatchUpLoss(
    JournalCheckpointLossCause Cause,
    long CheckpointUsn,
    long FirstUsn,
    long NextUsn,
    long AllocationDelta,
    long MaximumSize,
    long? BytesBehind,
    long? SizeThatWouldHaveRetained);

/// <summary>
///     Closed base record for every broker IPC frame. Each <see cref="BrokerFrameKind" /> has its own
///     sealed subclass carrying only that kind's fields.
/// </summary>
abstract record BrokerFrame
{
    internal const string PipeNamePrefix = "mft-";
    internal const int PipeNameSuffixLength = 8;
    const int PipeNameLength = 4 + PipeNameSuffixLength;

    private protected BrokerFrame()
    {
    }

    public abstract BrokerFrameKind Kind { get; }

    internal static string CreatePipeName()
    {
        Span<byte> random = stackalloc byte[6];
        RandomNumberGenerator.Fill(random);
        return PipeNamePrefix + Base64Url.EncodeToString(random);
    }

    internal static bool IsValidPipeName(string pipeName)
    {
        if (pipeName.Length != PipeNameLength ||
            !pipeName.StartsWith(PipeNamePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var character in pipeName.AsSpan(PipeNamePrefix.Length))
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}

sealed record OpenChannelFrame(uint RequestId, VolumeKey Volume, string PipeName) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.OpenChannel;

    public VolumeKey Volume { get; init; } = Volume.Validated();

    public string RequirePipeName()
    {
        if (!IsValidPipeName(PipeName))
        {
            throw new InvalidDataException(
                $"{Kind} frame carries an invalid pipe name '{PipeName}'; expected '{PipeNamePrefix}<8 Base64Url characters>'.");
        }

        return PipeName;
    }
}

sealed record ChannelOpenedFrame(uint RequestId) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.ChannelOpened;
}

sealed record QueryVolumeFrame(uint RequestId, VolumeKey Volume) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.QueryVolume;

    public VolumeKey Volume { get; init; } = Volume.Validated();
}

sealed record VolumeInfoFrame(uint RequestId, uint BytesPerFileRecordSegment, long MftValidDataLength) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.VolumeInfo;
}

// The host clamps any requested maximum above the recommended cap unless AllowAboveMaximumRecommendedSize is true,
// and reports AlreadyAtOrAboveTarget when the live maximum is already at or above the effective target.
sealed record GrowUsnJournalFrame(
    uint RequestId,
    VolumeKey Volume,
    long MaximumSize,
    long AllocationDelta,
    bool AllowAboveMaximumRecommendedSize) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.GrowUsnJournal;

    public VolumeKey Volume { get; init; } = Volume.Validated();
}

// The classified journal growth result, carrying the outcome, requested maximum, recommended cap, and live sizing.
sealed record UsnJournalGrowthResultFrame(uint RequestId, UsnJournalGrowthResult Growth) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.UsnJournalGrowthResult;
}

/// <summary>Nonzero <see cref="RequestId" /> on every control reply; zero on an Error written to a volume pipe.</summary>
sealed record ErrorFrame(uint RequestId, string Message) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.Error;
}

sealed record HeartbeatFrame : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.Heartbeat;
}

sealed record StalledFrame(string Message) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.Stalled;
}

// The host checks ExpectedVolumeSerial on the very handle the scan parses, before it accepts a row.
sealed record ArmAndScanFrame(string SectionName, bool IncludeFreed, bool DeleteOnClose, ulong ExpectedVolumeSerial) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.ArmAndScan;

    public string RequireSectionName(VolumeKey volume)
    {
        volume = volume.Validated();
        if (!BlockSectionNaming.IsValid(SectionName, volume))
        {
            throw new InvalidDataException(
                $"{Kind} frame carries an invalid section name '{SectionName}' for volume {volume}; expected '{BlockSectionNaming.Prefix}{volume}-<32 hex digits>'.");
        }

        return SectionName;
    }
}

sealed record CursorFrame(UsnJournalCursor Cursor) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.Cursor;
}

/// <summary>
///     A scan's progress. The volume belongs to the channel, so the progress sample carries no volume identity.
/// </summary>
sealed record ScanProgressFrame(BlockWriteProgress Progress) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.ScanProgress;
}

sealed record CatchUpLostFrame(BrokerCatchUpLoss Loss) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.CatchUpLost;

    /// <summary>The proven loss of this frame, for the channel's volume.</summary>
    internal JournalCheckpointLoss ToCheckpointLoss(VolumeKey volume)
    {
        return new JournalCheckpointLoss(volume, JournalCheckpointLossDetection.ScanCatchUp, Loss.Cause,
            new UsnJournalSettings { AllocationDelta = Loss.AllocationDelta, MaximumSize = Loss.MaximumSize })
        {
            CheckpointUsn = Loss.CheckpointUsn,
            FirstUsn = Loss.FirstUsn,
            NextUsn = Loss.NextUsn,
            BytesBehind = Loss.BytesBehind,
            SizeThatWouldHaveRetained = Loss.SizeThatWouldHaveRetained
        };
    }
}

sealed record ScanReadyFrame(long SkippedRecordCount) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.ScanReady;
}

sealed record LinkCapacityFrame(uint Capacity) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.LinkCapacity;
}

sealed record LinkBatchFrame(MftScannedLink[] Links, string[] Names) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.LinkBatch;

    public LinkBatchFrame Validate()
    {
        if (Links.Length != Names.Length)
        {
            throw new InvalidDataException("A link batch's link and name counts differ.");
        }

        return this;
    }
}

/// <summary>
///     A journal batch and its resume position.
/// </summary>
sealed record JournalBatchFrame(UsnJournalCursor Cursor, UsnJournalEntry[] Entries) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.JournalBatch;
}

sealed record StartWatchFrame(UsnJournalCursor Cursor) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.StartWatch;
}

// The watch has delivered its whole initial journal backlog; everything after this frame is a live entry.
sealed record CaughtUpFrame : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.CaughtUp;
}

sealed record WatchCatchUpProgressFrame(double Fraction) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.WatchCatchUpProgress;
}

// The scan's bounded journal catch-up completed successfully.
sealed record ScanCompletedFrame : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.ScanCompleted;
}

// The client's one request on an inline content channel: the records to read, ascending by record number.
sealed record ReadInlineContentFrame(ReadOnlyMemory<MftRecordReadRequest> Requests, ulong ExpectedVolumeSerial) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.ReadInlineContent;
}

// Some of a request's answers, with their content end to end in one buffer.
sealed record InlineContentBatchFrame(BrokerInlineContentAnswer[] Answers, ReadOnlyMemory<byte> Content) : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.InlineContentBatch;
}

// Every request of the channel has been answered.
sealed record InlineContentCompletedFrame : BrokerFrame
{
    public override BrokerFrameKind Kind => BrokerFrameKind.InlineContentCompleted;
}
