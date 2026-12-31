namespace MFTLib.Index;

/// <summary>
///     The block behind one root's <see cref="RootStatus" />, captured with that status. Present
///     only on a <see cref="RootState.Ready" /> root.
///     Views of one volume scan report the same block facts, including counts outside a directory view's scope.
/// </summary>
public sealed record RootBlockStatus
{
    internal RootBlockStatus()
    {
    }

    /// <summary>
    ///     Where the block behind this status came from. Reads <see cref="BlockOrigin.ProducedByScan" /> after a successful
    ///     rescan, because that rescan is what produced the current block.
    /// </summary>
    public BlockOrigin Origin { get; init; }

    /// <summary>
    ///     The current block's cache location, captured with this status. Read
    ///     <see cref="FileIndex.Status" /> again after a rescan for an updated value.
    ///     Null when the block is not backed by a cache location, as under <see cref="CacheMode.Disabled" />.
    ///     This does not identify another owner or promise that a private block's location
    ///     is still held elsewhere. <see cref="Origin" /> independently describes
    ///     how the current block was obtained.
    /// </summary>
    public CacheLocation? CacheLocation { get; init; }

    /// <summary>
    ///     Rows in the shared block that are in use and not tombstoned; a directory view's queries return only its subtree.
    /// </summary>
    public uint LiveRowCount { get; init; }

    /// <summary>
    ///     The files among the rows <see cref="LiveRowCount" /> counts, a file with several names once: the block's file
    ///     count, read from the header without a pass over the rows. Like <see cref="LiveRowCount" />, it covers the shared block.
    /// </summary>
    public uint LiveFileCount { get; init; }

    /// <summary>
    ///     UTC time at which the current block's production completed, stamped into its header.
    ///     A block adopted from the cache keeps its original time, so this is the block's age,
    ///     not the time the index opened.
    /// </summary>
    public DateTime ScanTimestamp { get; init; }

    /// <summary>
    ///     The current block's change version. It increases on every applied journal change batch and on
    ///     every rescan, and a warm start adopts the cached block's value. It is identical across views and
    ///     comparable while any <see cref="FileIndex" /> holds that scan: a deleted cache or a new process can restart it. A
    ///     consumer remembers the last value it saw for a root and compares; a different value means
    ///     the root's rows may have changed.
    /// </summary>
    public ulong Generation { get; init; }

    /// <summary>
    ///     At least one change could not be stored, so the inventory is incomplete: a scan that did not fit
    ///     its regions at their clamps, or a journal change the watch skipped because growing the block could
    ///     not make room for it (a region at its clamp, a growth that failed with an I/O error, or a record
    ///     or parent number out of range); the watch reports the latter once as
    ///     <see cref="WatchFaultKind.CapacityExhausted" />. A full region alone never sets it, because the watch
    ///     grows the block instead. <see cref="FileIndex.RescanAsync" /> rebuilds the block and clears this
    ///     flag when the replacement stored everything.
    /// </summary>
    public bool IsCapacityExhausted { get; init; }

    /// <summary>
    ///     The MFT producer's count of records it could not place during the latest scan:
    ///     unsupported record identifiers, empty names, exhausted block capacity and allocated records
    ///     the native parser omitted because it could not decode them. Zero for
    ///     a walk-backed root and after a warm start, because the count is not stored
    ///     in the block.
    /// </summary>
    public uint SkippedRecordCount { get; init; }

    /// <summary>
    ///     The walk producer's count of subtrees it could not enter during the scan that
    ///     built the block, including directories that vanished before entry. The block stores it,
    ///     so a warm start reports the count of the scan that built it. Zero for an MFT-backed volume.
    /// </summary>
    public uint AccessDeniedSubtreeCount { get; init; }
}
