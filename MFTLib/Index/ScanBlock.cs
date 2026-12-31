namespace MFTLib.Index;

/// <summary>
///     Owns one scan's published block, its checkpoint facts and its cache slot, and is the only writer of that block.
/// </summary>
/// <remarks>
///     It takes the write gate only to begin a production and to apply a batch, and never the lifecycle gate or a
///     view's delivery lock. It knows nothing of the scan's watch: a batch brings its own check of whether the
///     watch it was read from still runs. The caller of a member whose name ends in <c>Locked</c> holds
///     <see cref="ScanContext.StateLock" />; every other member is called without it.
/// </remarks>
internal sealed partial class ScanBlock(ScanContext context, CanonicalCacheSlot cacheSlot)
{
    readonly CanonicalCacheSlot _cacheSlot = cacheSlot;

    ScanContext Context { get; } = context;

    readonly record struct PublishedSnapshot(RootBlock Block, PublishedBlockFacts Facts)
    {
        // This proof expires with the block, even when recovery retains the diagnostic report.
        public bool HasProvenLiveWatchLoss { get; init; }
    }

    PublishedSnapshot? _published;
    ScanFailure? _scanFailure;
    JournalCheckpointLoss? _checkpointLoss;
    bool _cacheOnlyUnresumable;
    int _consecutiveLostCatchUps;

    /// <summary>The published block, or none.</summary>
    internal RootBlock? CurrentLocked => _published?.Block;

    /// <summary>What status reports about the published block that its header does not hold; null with no block.</summary>
    internal PublishedBlockFacts? FactsLocked => _published?.Facts;

    /// <summary>The state of a root with no block, which stays as it was before a block was published.</summary>
    internal RootState BlocklessStateLocked { get; private set; } = RootState.Offline;

    /// <summary>The failure of the last scan attempt, which a publication clears; a published block can carry one.</summary>
    internal ScanFailure? ScanFailureLocked => _scanFailure;

    /// <summary>The root's checkpoint report, or none.</summary>
    internal JournalCheckpointLoss? CheckpointLossLocked => _checkpointLoss;

    /// <summary>Scans of this volume in a row whose journal catch-up was lost.</summary>
    internal int ConsecutiveLostCatchUpsLocked => _consecutiveLostCatchUps;

    /// <summary>Whether a live watch proved that the published block's journal cursor is lost.</summary>
    internal bool HasProvenLiveWatchLossLocked => _published.GetValueOrDefault().HasProvenLiveWatchLoss;

    /// <summary>
    ///     This volume's MFT-backed block, or null when it has none. The caller holds
    ///     <see cref="ScanContext.StateLock" /> and compares the instance, not the ordinal, so a block a
    ///     rescan replaced is recognizable as a different one.
    /// </summary>
    internal RootBlock? WatchableLocked =>
        CurrentLocked is { Kind.IsLiveVolume: true } block ? block : null;

    /// <summary>
    ///     Why the published block's journal cursor cannot be resumed, as the end of a sentence, or null when it
    ///     can: the scan that produced the block lost its journal catch-up, or a cache-only open adopted the block
    ///     despite a lost checkpoint.
    /// </summary>
    internal string? UnresumableReasonLocked
    {
        get
        {
            if (_consecutiveLostCatchUps > 0)
            {
                return $"{_consecutiveLostCatchUps} scans in a row lost their journal catch-up, so its block's " +
                       "journal cursor could no longer be resumed.";
            }

            return _cacheOnlyUnresumable
                ? "a cache-only open adopted its cached block despite a journal checkpoint that could no longer " +
                  "be resumed."
                : null;
        }
    }
}
