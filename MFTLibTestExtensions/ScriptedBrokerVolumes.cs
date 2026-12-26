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
    /// <summary>
    ///     Answers a volume's current journal tip. The host asks before a scan, to arm its cursor; after the scan, for
    ///     the position its catch-up reads to; and when a watch starts, to bound its backlog.
    /// </summary>
    public required Func<VolumeKey, SyntheticJournalCursor> QueryJournalCursor { get; init; }

    /// <summary>
    ///     The records of one volume scan, in batches. The harness writes them through the production row
    ///     writer and filter. Null refuses every scan with "Broker has no scan source".
    /// </summary>
    public Func<ScriptedScan, IEnumerable<IReadOnlyList<SyntheticScanRecord>>>? ScanVolume { get; init; }

    /// <summary>
    ///     Bounded catch-up after a scan, called at least once and then until it reaches the tip
    ///     <see cref="QueryJournalCursor" /> answered after the scan or finds nothing new. Null answers "nothing new"
    ///     from every cursor.
    /// </summary>
    public Func<VolumeKey, SyntheticJournalCursor, int, (IReadOnlyList<SyntheticJournalRecord> Entries, SyntheticJournalCursor Updated)>? ReadJournal
    {
        get;
        init;
    }

    /// <summary>Streams a volume's journal for a watch. Null refuses every watch.</summary>
    public Func<VolumeKey, SyntheticJournalCursor, CancellationToken,
        IAsyncEnumerable<(IReadOnlyList<SyntheticJournalRecord> Entries, SyntheticJournalCursor Cursor)>>? WatchVolume
    { get; init; }

    /// <summary>Answers volume sizing queries. Null answers a small fixed volume (256 KiB of 1024-byte records).</summary>
    internal Func<VolumeKey, NtfsVolumeInformation>? QueryVolume { get; init; }

    /// <summary>
    ///     Grows a volume's journal to the requested settings, receiving the volume, requested settings,
    ///     and whether the caller overrode the maximum recommended size, and returning the resulting
    ///     <see cref="UsnJournalGrowthResult" />. Null refuses every grow request.
    /// </summary>
    public Func<VolumeKey, UsnJournalSettings, bool, UsnJournalGrowthResult>? GrowUsnJournal { get; init; }
}
