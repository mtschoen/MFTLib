namespace MFTLib.Index;

/// <summary>Identifies which boundary raised a live watch fault.</summary>
public enum WatchFaultKind
{
    /// <summary>
    ///     A <see cref="FileIndex.Changed" /> subscriber threw while receiving a batch. The root
    ///     keeps watching; this is announced once per watch of the root, only to the index whose subscriber threw.
    /// </summary>
    Subscriber,

    /// <summary>
    ///     The root's own watch failed (its read threw the watch's root failure). The root's watch has ended and its recovery has started: the root reads
    ///     <see cref="WatchState.Recovering" /> while the index rescans it and then starts
    ///     its watch again from the new block's cursor.
    /// </summary>
    Volume,

    /// <summary>
    ///     The index could not apply a batch. Entries applied before the failure can remain in
    ///     the block while the root's cursor stays at its previous position, so the block is not
    ///     trusted: the root's watch has ended and its recovery has started, as for
    ///     <see cref="Volume" />, and the rescan replaces the block.
    /// </summary>
    Apply,

    /// <summary>
    ///     A scan of the volume lost its journal catch-up: the journal proved that the cursor armed
    ///     before the scan could no longer be read when the scan finished. The exception is a
    ///     <see cref="JournalCatchUpLostException" />. The scan's block is published but cannot be
    ///     watched from its cursor. Raised by the scan operation, which scans the root again at once
    ///     unless automatic recovery from consecutive scan catch-up losses has stopped;
    ///     <see cref="WatchFault.IsRecovering" /> says which.
    /// </summary>
    CatchUpLost,

    /// <summary>
    ///     The channel carrying the volume's watch was lost, or the watch ended without being
    ///     stopped. The root's watch has ended and no recovery starts.
    /// </summary>
    Channel,

    /// <summary>
    ///     The recovery of a faulted root did not restore its watch: its scan or its restart
    ///     failed, or the restarted watch failed before it first caught up (the exception is then
    ///     that watch's own failure). The root stays <see cref="WatchState.Faulted" />, with
    ///     no further automatic recovery, until <see cref="FileIndex.RescanAsync" /> or
    ///     <see cref="FileIndex.StartWatchingAsync" /> is called for it.
    /// </summary>
    Recovery,

    /// <summary>
    ///     A rescan replaced the block but could not start its watch. The exception describes the
    ///     rescan and carries the start failure as its inner exception. The root stays faulted
    ///     until a consumer starts or rescans it; no automatic recovery is queued. Stop returns
    ///     this fault once as a Failed result.
    /// </summary>
    RescanRestart,

    /// <summary>
    ///     A journal change could not be stored because no growth of the block could make room for it: a region at
    ///     its clamp, a growth that failed with an I/O error, or a record or parent number out of range. The
    ///     exception is that cause, an <see cref="IOException" /> or <see cref="UnauthorizedAccessException" /> from
    ///     the growth or an <see cref="InvalidOperationException" /> naming the region or the record. The change was
    ///     skipped, <see cref="RootBlockStatus.IsCapacityExhausted" /> reads true, and the watch keeps running: this
    ///     is not a watch failure, leaves no outstanding fault for a stop to return, starts no recovery and changes
    ///     no watch state. Raised once per block lineage, on the root's pump after the batch's
    ///     <see cref="FileIndex.Changed" /> delivery; <see cref="FileIndex.RescanAsync" /> rebuilds the block, and the
    ///     rescanned block can raise it again.
    /// </summary>
    CapacityExhausted
}

/// <summary>
///     A fault observed by one root's watch pump, or by a scan that lost its catch-up or could
///     not start its replacement watch. Every fault names its root.
/// </summary>
public sealed record WatchFault
{
    /// <summary>Creates a fault report.</summary>
    /// <param name="kind">Which boundary raised the fault.</param>
    /// <param name="root">The root the fault names.</param>
    /// <param name="exception">The exception that ended or disturbed the watch.</param>
    internal WatchFault(WatchFaultKind kind, RootKey root, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Kind = kind;
        Root = root;
        Exception = exception;
    }

    /// <summary>Creates the report of one lost scan catch-up.</summary>
    /// <param name="root">The root whose scan lost its catch-up.</param>
    /// <param name="loss">The loss.</param>
    /// <param name="isRetried">Whether automatic recovery continues past this loss.</param>
    /// <returns>A <see cref="WatchFaultKind.CatchUpLost" /> fault.</returns>
    internal static WatchFault ForLostCatchUp(RootKey root, JournalCatchUpLostException loss, bool isRetried) =>
        new(WatchFaultKind.CatchUpLost, root, loss) { IsLostCatchUpRetried = isRetried };

    bool IsLostCatchUpRetried { get; init; }

    /// <summary>Which boundary raised the fault.</summary>
    public WatchFaultKind Kind { get; init; }

    /// <summary>
    ///     The root of the index that receives the fault, equal to its <see cref="RootStatus.Root" />; a fault always
    ///     names one root. A fault of a shared volume watch names each receiving index's own root.
    /// </summary>
    public RootKey Root { get; init => field = value.Validated(); }

    /// <summary>The failure itself; its type depends on <see cref="Kind" />, for example a <see cref="JournalCatchUpLostException" /> for a lost catch-up.</summary>
    public Exception Exception { get; init; }

    /// <summary>
    ///     Whether automatic recovery accompanies this notification: a root or apply fault, or
    ///     a scan catch-up loss that did not stop automatic recovery.
    ///     This classifies the reported fault, not the root's subsequent live-watch health.
    /// </summary>
    public bool IsRecovering =>
        Kind is WatchFaultKind.Volume or WatchFaultKind.Apply ||
        (Kind == WatchFaultKind.CatchUpLost && IsLostCatchUpRetried &&
        Exception is JournalCatchUpLostException);
}
