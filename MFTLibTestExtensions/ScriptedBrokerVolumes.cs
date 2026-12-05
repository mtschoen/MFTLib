using MFTLib;
using MFTLib.Index;

namespace MFTLibTestExtensions;

/// <summary>
///     The fake volumes an in-process broker serves. A null ScanVolume, WatchVolume or
///     GrowUsnJournal configures the fake to refuse that operation; a null ReadJournal
///     configures an unchanged cursor.
/// </summary>
public sealed record ScriptedBrokerVolumes
{
    /// <summary>Arms a volume's journal cursor before its scan, and bounds a watch's backlog.</summary>
    public required Func<VolumeKey, SyntheticJournalCursor> QueryJournalCursor { get; init; }

    /// <summary>
    ///     The records of one volume scan, in batches. The harness writes them through the production row
    ///     writer and filter. Null refuses every scan with "Broker has no scan source".
    /// </summary>
    public Func<ScriptedScan, IEnumerable<IReadOnlyList<SyntheticScanRecord>>>? ScanVolume { get; init; }

    /// <summary>Bounded catch-up after a scan. Null answers "nothing new" from every cursor.</summary>
    public Func<VolumeKey, SyntheticJournalCursor, int, (IReadOnlyList<SyntheticJournalRecord> Entries, SyntheticJournalCursor Updated)>? ReadJournal
    {
        get;
        init;
    }

    /// <summary>Streams a volume's journal for a watch. Null refuses every watch.</summary>
    public Func<VolumeKey, SyntheticJournalCursor, CancellationToken,
        IAsyncEnumerable<(IReadOnlyList<SyntheticJournalRecord> Entries, SyntheticJournalCursor Cursor)>>? WatchVolume
    { get; init; }

    // BrokerProcessTests.ScriptedVolumes_QueryVolumeOverridesTheDefault uses this
    // to exercise non-default geometry through the in-process volume query.
    /// <summary>Answers volume sizing queries. Null answers a small fixed volume (256 KiB of 1024-byte records).</summary>
    internal Func<VolumeKey, NtfsVolumeInformation>? QueryVolume { get; init; }

    /// <summary>
    ///     Grows a volume's journal to the requested settings, receiving the volume, requested settings,
    ///     and whether the caller overrode the maximum recommended size, and returning the resulting
    ///     <see cref="UsnJournalGrowthResult" />. Null refuses every grow request.
    /// </summary>
    public Func<VolumeKey, UsnJournalSettings, bool, UsnJournalGrowthResult>? GrowUsnJournal { get; init; }
}
