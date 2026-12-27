namespace MFTLib.Index;

/// <summary>
///     How to open an index for one root. For ordinary sources, <see cref="Root" /> is required;
///     a dump source supplies its own virtual root and requires <see cref="Root" /> to be null.
///     The library reads the facts of the root's volume once at open, before the cache lookup, and
///     <see cref="Producer" /> picks the producer from them.
/// </summary>
public sealed record FileIndexOptions
{
    internal VolumeScanRegistry? ScanRegistry { get; init; }
    /// <summary>
    ///     The root to index. <see cref="FileIndex.OpenAsync" /> validates the root before creating a
    ///     cache directory or starting a scan. Required for ordinary sources; a dump source supplies
    ///     its own virtual root and requires this to be null. A directory root is opened under its final path, with
    ///     every junction, symbolic link and mount point followed, read once at open: the key stays the index's key,
    ///     but the volume facts, the walk or MFT view and the containment tests of a <see cref="FileIndexSet" /> use the
    ///     real folder. A resolution that fails falls back to the path as named and reports once to
    ///     <see cref="Diagnostics" />; a directory missing at open settles Offline and is never resolved.
    /// </summary>
    public RootKey? Root { get; init; }

    /// <summary>
    ///     Which producer builds the root's block. Defaults to <see cref="ProducerSelection.Automatic" />: scan the MFT
    ///     when the volume is eligible and otherwise walk, with the reason in <see cref="RootStatus.MftUnavailable" />.
    ///     An undefined value, the default of the enum included, makes <see cref="FileIndex.OpenAsync" /> throw
    ///     <see cref="ArgumentOutOfRangeException" />; a dump source is an MFT inventory and rejects
    ///     <see cref="ProducerSelection.WalkOnly" />. A directory root on an eligible volume is a view of the whole
    ///     volume's MFT block, rooted at its resolved row.
    /// </summary>
    public ProducerSelection Producer { get; init; } = ProducerSelection.Automatic;

    /// <summary>
    ///     How the open uses the block cache. Null (the default) lets the library pick what fits the
    ///     source: <see cref="MFTLib.Index.CacheMode.Disabled" /> for a dump source and
    ///     <see cref="MFTLib.Index.CacheMode.Persistent" /> otherwise. A dump source rejects every explicit
    ///     value, <see cref="MFTLib.Index.CacheMode.Disabled" /> included.
    /// </summary>
    public CacheMode? CacheMode { get; init; }

    /// <summary>
    ///     An application-owned cache directory. Required and nonblank for
    ///     <see cref="MFTLib.Index.CacheMode.Persistent" /> and <see cref="MFTLib.Index.CacheMode.ExistingOnly" />.
    ///     Missing configuration causes <see cref="FileIndex.OpenAsync" /> to throw <see cref="ArgumentException" />.
    ///     Ignored, never resolved or created, with <see cref="MFTLib.Index.CacheMode.Disabled" />; dump sources
    ///     prohibit this option.
    ///     A string too long to be made into a full path is also an <see cref="ArgumentException" />. A directory the
    ///     file system refuses does not fail the open: see <see cref="FileIndex.OpenAsync" />.
    /// </summary>
    public string? CacheDirectory { get; init; }

    /// <summary>
    ///     Supplies MFT-derived blocks and the root's live watch from one place. Null is legal at
    ///     admission and for warm cache adoption: a missing source is not a volume fact, so it is checked last, and
    ///     only when the open must produce a block. A cached MFT block still opens with <see cref="Producer" />
    ///     <see cref="ProducerSelection.Automatic" /> or <see cref="ProducerSelection.MftOnly" />; with no usable
    ///     cached block, Automatic walks and reports <see cref="MftUnavailableReason.NoMftSource" />, and MftOnly
    ///     fails with <see cref="RootFailureKind.MftUnavailable" />. A later rescan that needs the source fails the
    ///     same way, keeps the retained block and never walks. Watching reports
    ///     <see cref="RootOperationOutcome.NotApplicable" /> without recording a watch request;
    ///     walk roots ignore the source. A rescan of a watched root stops its watch
    ///     when the replacement block commits and starts a fresh one from the new block's cursor through
    ///     the same source; a rescan whose production fails or is cancelled leaves a healthy watch running.
    /// </summary>
    public MftIndexSource? MftSource { get; init; }

    /// <summary>
    ///     Samples from whichever producer is building the root's block. Each scan, in
    ///     <see cref="FileIndex.OpenAsync" /> and in a rescan alike, ends with exactly one
    ///     <see cref="IndexScanPhase.Finished" /> sample whose <see cref="IndexScanProgress.Outcome" />
    ///     says whether it succeeded, failed or was cancelled. A handler that throws on the Finished sample is
    ///     contained and reported to <see cref="Diagnostics" />, so it never replaces the scan's own
    ///     exception or result. A throw on any other sample fails that scan like any producer fault,
    ///     except a <see cref="IndexScanPhase.Scanning" /> sample of an in-process scan, local-volume
    ///     or dump alike: the native parse callback that carries it, on the parse thread, catches every
    ///     exception from reporting, drops it and continues the scan. Broker-delivered samples and the
    ///     <see cref="IndexScanPhase.Indexing" /> sample carry no such catch, so a throw from either fails
    ///     the scan. A sample that would move the root back to an earlier phase, or lower the count within
    ///     a phase, is dropped before it reaches the handler. Marshalling belongs to the
    ///     <see cref="IProgress{T}" /> implementation.
    /// </summary>
    public IProgress<IndexScanProgress>? ScanProgress { get; init; }

    /// <summary>
    ///     Receives human-readable lines about conditions the library handles itself: block-file
    ///     deletions, failed deletions and failed restores, cache-tag and scan-shape mismatches (naming
    ///     the stored and requested values even when deletion fails), a rejected block left in place for
    ///     a cache-only open, block growth during a walk or a watch, a failed flush of a grown block, a
    ///     skipped journal record, a directory root whose final path could not be resolved, unavailable
    ///     volume-arrival notifications, a corrupt block region found while reading, a failed cleanup of
    ///     a cancelled open, and a progress handler that threw on its Finished sample.
    ///     Invoked synchronously on whatever thread performs the delete or encounters the condition,
    ///     which can be a snapshot release inside <see cref="FileIndex.DisposeAsync" />,
    ///     so a subscriber must be fast and non-blocking. An exception the callback throws is
    ///     contained (except <see cref="OutOfMemoryException" />): it never replaces an operation's
    ///     result or exception and never escapes a release or <see cref="FileIndex.DisposeAsync" />.
    ///     Null (the default) logs nothing.
    /// </summary>
    public Action<string>? Diagnostics { get; init; }

    /// <summary>
    ///     An optional consumer cache tag carrying meaning only the consumer can see. The tag is validated on
    ///     construction: the FourCC must contain exactly four ASCII characters. The default value is all zeros,
    ///     meaning unspecified. Comparison matches both the FourCC and version exactly. MFTLib does not
    ///     interpret the tag. The options that shape a block's rows (<see cref="DirectoryWalk" /> and
    ///     <see cref="MftScanOptions.IncludeFreed" />) are compared by the library itself as the block's scan
    ///     shape, so the tag need not change with them.
    /// </summary>
    public CacheTag CacheTag { get; init; }

    /// <summary>
    ///     How walk roots walk: the directories they record but do not enter. MFT volumes ignore it.
    ///     <see cref="FileIndex.OpenAsync" /> rejects a null value and invalid rules (see
    ///     <see cref="DirectoryWalkOptions" />) before creating a cache directory or starting a scan. A cached
    ///     walk block records the options that shaped it, counting only pruned paths within its root's
    ///     root, so a writing warm start under other options discards the block and scans again, while a
    ///     <see cref="MFTLib.Index.CacheMode.ExistingOnly" /> open leaves it in place and fails the root with
    ///     <see cref="RootFailureKind.CacheIdentityMismatch" />.
    /// </summary>
    public DirectoryWalkOptions DirectoryWalk { get; init; } = new();

    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Where the index keeps its blocks and owner locks. Production uses the file store; tests may use memory.</summary>
    internal BlockStore BlockStore { get; init; } = FileBlockStore.Instance;

    /// <summary>The volume arrivals automatic recovery wakes on; tests raise their own.</summary>
    internal VolumeArrivalSignal VolumeArrivals { get; init; } = VolumeArrivalSignal.Platform;

    /// <summary>Reads the volume facts of a root. Null lets the test package's scoped override or the platform supply them.</summary>
    internal VolumeFactsReader? VolumeFacts { get; init; }

    /// <summary>Test root presence, used before and after final-path resolution. Null probes the file system.</summary>
    internal bool? StatedRootPresence { get; init; }

    /// <summary>Where a directory walk reads directories from. Null reads the file system; tests may serve a tree in memory.</summary>
    internal IDirectorySource? DirectorySource { get; init; }

    /// <summary>Resolves a directory root's final path at open. Null reads the platform; tests choose what a path resolves to.</summary>
    internal FinalPathResolver? FinalPath { get; init; }

    internal static RootKey ValidateRoot(FileIndexOptions options)
    {
        if (options.Root is not { } configuredRoot)
        {
            throw new ArgumentException("FileIndexOptions.Root must not be null.", nameof(options));
        }

        return configuredRoot.Validated();
    }
}
