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
    InlineContentCompleted = 21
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

readonly record struct BrokerFrame
{
    public BrokerFrameKind Kind { get; private init; }

    /// <summary>Nonzero on every control request and reply; zero on an Error written to a volume pipe.</summary>
    public uint RequestId { get; private init; }

    public VolumeKey? Volume { get; private init; }
    public string? PipeName { get; private init; }
    public string? SectionName { get; private init; }
    public bool IncludeFreed { get; private init; }
    public bool DeleteOnClose { get; private init; }
    public UsnJournalCursor Cursor { get; private init; }
    public UsnJournalEntry[] Entries { get; private init; }

    /// <summary>A journal batch's re-read of each file its entries report a hard-link change for, ascending by record.</summary>
    public FileNameResolution[] FileNames { get; private init; }

    public long SkippedRecordCount { get; private init; }
    public string? Message { get; private init; }

    /// <summary>
    ///     A scan's progress. The volume belongs to the channel, so the progress sample carries no volume identity.
    /// </summary>
    public BlockWriteProgress? Progress { get; private init; }

    public uint BytesPerFileRecordSegment { get; private init; }
    public long MftValidDataLength { get; private init; }

    // Journal sizing payload of the GrowUsnJournal request and UsnJournalGrowthResult reply.
    public UsnJournalGrowthOutcome JournalGrowthOutcome { get; private init; }
    public long JournalRequestedMaximumSize { get; private init; }
    public long JournalMaximumRecommendedSize { get; private init; }
    public long JournalMaximumSize { get; private init; }
    public long JournalAllocationDelta { get; private init; }
    public bool JournalAllowAboveMaximumRecommendedSize { get; private init; }

    internal BrokerCatchUpLoss? CatchUpLoss { get; private init; }

    /// <summary>The serial an <see cref="BrokerFrameKind.ArmAndScan" /> or <see cref="BrokerFrameKind.ReadInlineContent" /> request expects of the volume handle it opens.</summary>
    internal ulong ExpectedVolumeSerial { get; private init; }

    /// <summary>The records a <see cref="BrokerFrameKind.ReadInlineContent" /> request asks for.</summary>
    internal ReadOnlyMemory<MftRecordReadRequest> InlineContentRequests { get; private init; }

    /// <summary>The answers of an <see cref="BrokerFrameKind.InlineContentBatch" /> frame.</summary>
    internal BrokerInlineContentAnswer[] InlineContentAnswers { get; private init; }

    /// <summary>The content the answers of an <see cref="BrokerFrameKind.InlineContentBatch" /> frame index into.</summary>
    internal ReadOnlyMemory<byte> InlineContent { get; private init; }

    internal const string PipeNamePrefix = "mft-";
    internal const int PipeNameSuffixLength = 8;
    const int PipeNameLength = 4 + PipeNameSuffixLength;

    internal static string CreatePipeName()
    {
        Span<byte> random = stackalloc byte[6];
        RandomNumberGenerator.Fill(random);
        return PipeNamePrefix + Base64Url.EncodeToString(random);
    }

    public VolumeKey RequireVolume() =>
        Volume ?? throw new InvalidDataException($"{Kind} frame is missing its volume field");

    public string RequirePipeName()
    {
        var pipeName = PipeName ?? throw new InvalidDataException($"{Kind} frame is missing its pipe name field");
        if (!IsValidPipeName(pipeName))
        {
            throw new InvalidDataException(
                $"{Kind} frame carries an invalid pipe name '{pipeName}'; expected '{PipeNamePrefix}<8 Base64Url characters>'.");
        }

        return pipeName;
    }

    public string RequireSectionName(VolumeKey volume)
    {
        volume = volume.Validated();
        var sectionName = SectionName ?? throw new InvalidDataException($"{Kind} frame is missing its section name field");
        if (!BlockSectionNaming.IsValid(sectionName, volume))
        {
            throw new InvalidDataException(
                $"{Kind} frame carries an invalid section name '{sectionName}' for volume {volume}; expected '{BlockSectionNaming.Prefix}{volume}-<32 hex digits>'.");
        }

        return sectionName;
    }

    static bool IsValidPipeName(string pipeName)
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

    public string RequireMessage()
    {
        return Message ?? throw new InvalidDataException($"{Kind} frame is missing its message field");
    }

    /// <summary>The proven loss of a <see cref="BrokerFrameKind.CatchUpLost" /> frame, for the channel's volume.</summary>
    internal JournalCheckpointLoss RequireCatchUpLoss(VolumeKey volume)
    {
        var loss = CatchUpLoss ?? throw new InvalidDataException($"{Kind} frame is missing its loss field");
        return new JournalCheckpointLoss(volume, JournalCheckpointLossDetection.ScanCatchUp, loss.Cause,
            new UsnJournalSettings { AllocationDelta = loss.AllocationDelta, MaximumSize = loss.MaximumSize })
        {
            CheckpointUsn = loss.CheckpointUsn,
            FirstUsn = loss.FirstUsn,
            NextUsn = loss.NextUsn,
            BytesBehind = loss.BytesBehind,
            SizeThatWouldHaveRetained = loss.SizeThatWouldHaveRetained
        };
    }

    // Per-kind factories initialize Entries.

    public static BrokerFrame OpenChannel(uint requestId, VolumeKey volume, string pipeName)
    {
        return Empty(BrokerFrameKind.OpenChannel, requestId) with { Volume = volume.Validated(), PipeName = pipeName };
    }

    public static BrokerFrame ChannelOpened(uint requestId)
    {
        return Empty(BrokerFrameKind.ChannelOpened, requestId);
    }

    public static BrokerFrame QueryVolume(uint requestId, VolumeKey volume)
    {
        return Empty(BrokerFrameKind.QueryVolume, requestId) with { Volume = volume.Validated() };
    }

    public static BrokerFrame VolumeInfo(uint requestId, uint bytesPerFileRecordSegment, long mftValidDataLength)
    {
        return Empty(BrokerFrameKind.VolumeInfo, requestId) with
        {
            BytesPerFileRecordSegment = bytesPerFileRecordSegment,
            MftValidDataLength = mftValidDataLength
        };
    }

    // The host clamps any requested maximum above the recommended cap unless allowAboveMaximumRecommendedSize is true,
    // and reports AlreadyAtOrAboveTarget when the live maximum is already at or above the effective target.
    public static BrokerFrame GrowUsnJournal(
        uint requestId,
        VolumeKey volume,
        long maximumSize,
        long allocationDelta,
        bool allowAboveMaximumRecommendedSize)
    {
        return Empty(BrokerFrameKind.GrowUsnJournal, requestId) with
        {
            Volume = volume.Validated(),
            JournalMaximumSize = maximumSize,
            JournalAllocationDelta = allocationDelta,
            JournalAllowAboveMaximumRecommendedSize = allowAboveMaximumRecommendedSize
        };
    }

    // The classified journal growth result, carrying the outcome, requested maximum, recommended cap, and live sizing.
    public static BrokerFrame UsnJournalGrowthResult(uint requestId, UsnJournalGrowthResult growth)
    {
        return Empty(BrokerFrameKind.UsnJournalGrowthResult, requestId) with
        {
            JournalGrowthOutcome = growth.Outcome,
            JournalRequestedMaximumSize = growth.RequestedMaximumSize,
            JournalMaximumRecommendedSize = growth.MaximumRecommendedSize,
            JournalMaximumSize = growth.JournalSettings.MaximumSize,
            JournalAllocationDelta = growth.JournalSettings.AllocationDelta
        };
    }

    public UsnJournalGrowthResult ToJournalGrowthResult() => new()
    {
        Outcome = JournalGrowthOutcome,
        RequestedMaximumSize = JournalRequestedMaximumSize,
        MaximumRecommendedSize = JournalMaximumRecommendedSize,
        JournalSettings = new UsnJournalSettings
        {
            MaximumSize = JournalMaximumSize,
            AllocationDelta = JournalAllocationDelta
        }
    };

    public static BrokerFrame Error(uint requestId, string message)
    {
        return Empty(BrokerFrameKind.Error, requestId) with { Message = message };
    }

    public static BrokerFrame Heartbeat()
    {
        return Empty(BrokerFrameKind.Heartbeat, 0);
    }

    public static BrokerFrame Stalled(string message)
    {
        return Empty(BrokerFrameKind.Stalled, 0) with { Message = message };
    }

    // The host checks expectedVolumeSerial on the very handle the scan parses, before it accepts a row.
    public static BrokerFrame ArmAndScan(string sectionName, bool includeFreed, bool deleteOnClose,
        ulong expectedVolumeSerial)
    {
        return Empty(BrokerFrameKind.ArmAndScan, 0) with
        {
            SectionName = sectionName,
            IncludeFreed = includeFreed,
            DeleteOnClose = deleteOnClose,
            ExpectedVolumeSerial = expectedVolumeSerial
        };
    }

    // Named ArmedCursor to avoid colliding with the Cursor property.
    public static BrokerFrame ArmedCursor(UsnJournalCursor cursor)
    {
        return Empty(BrokerFrameKind.Cursor, 0) with { Cursor = cursor };
    }

    public static BrokerFrame ScanProgress(BlockWriteProgress progress)
    {
        return Empty(BrokerFrameKind.ScanProgress, 0) with { Progress = progress };
    }

    internal static BrokerFrame CatchUpLost(BrokerCatchUpLoss loss)
    {
        return Empty(BrokerFrameKind.CatchUpLost, 0) with { CatchUpLoss = loss };
    }

    public static BrokerFrame ScanReady(long skippedRecordCount)
    {
        return Empty(BrokerFrameKind.ScanReady, 0) with { SkippedRecordCount = skippedRecordCount };
    }

    public static BrokerFrame JournalBatch(UsnJournalCursor cursor, UsnJournalEntry[] entries,
        FileNameResolution[] fileNames)
    {
        return Empty(BrokerFrameKind.JournalBatch, 0) with { Cursor = cursor, Entries = entries, FileNames = fileNames };
    }

    public static BrokerFrame StartWatch(UsnJournalCursor since)
    {
        return Empty(BrokerFrameKind.StartWatch, 0) with { Cursor = since };
    }

    // The watch has delivered its whole initial journal backlog; everything after this frame is
    // a live entry.
    public static BrokerFrame CaughtUp()
    {
        return Empty(BrokerFrameKind.CaughtUp, 0);
    }

    // The scan's bounded journal catch-up completed successfully.
    public static BrokerFrame ScanCompleted()
    {
        return Empty(BrokerFrameKind.ScanCompleted, 0);
    }

    // The client's one request on an inline content channel: the records to read, ascending by record number.
    internal static BrokerFrame ReadInlineContent(ReadOnlyMemory<MftRecordReadRequest> requests, ulong expectedVolumeSerial)
    {
        return Empty(BrokerFrameKind.ReadInlineContent, 0) with
        {
            ExpectedVolumeSerial = expectedVolumeSerial,
            InlineContentRequests = requests
        };
    }

    // Some of a request's answers, with their content end to end in one buffer.
    internal static BrokerFrame InlineContentBatch(BrokerInlineContentAnswer[] answers, ReadOnlyMemory<byte> content)
    {
        return Empty(BrokerFrameKind.InlineContentBatch, 0) with
        {
            InlineContentAnswers = answers,
            InlineContent = content
        };
    }

    // Every request of the channel has been answered.
    public static BrokerFrame InlineContentCompleted()
    {
        return Empty(BrokerFrameKind.InlineContentCompleted, 0);
    }

    static BrokerFrame Empty(BrokerFrameKind kind, uint requestId)
    {
        return new BrokerFrame
        {
            Kind = kind,
            RequestId = requestId,
            Entries = [],
            FileNames = [],
            InlineContentRequests = default,
            InlineContentAnswers = []
        };
    }
}
