namespace MFTLib.Index;

/// <summary>
///     Runs the one watch over a scan's block: its start, pump, stop and catch-up, its derived state and its events.
/// </summary>
/// <remarks>
///     It takes the lifecycle gate only for a consumer start, and never the write gate: a batch reaches the block
///     through <see cref="ScanBlock.ApplyBatchAsync" />. A rescan's restart and a recovery run with the lifecycle
///     gate already held. The caller of a member whose name ends in <c>Locked</c> holds
///     <see cref="ScanContext.StateLock" />; every other member is called without it. See
///     <see cref="VolumeScan" /> for the lock order.
/// </remarks>
internal sealed partial class ScanWatch
{
    internal ScanWatch(ScanContext context, ScanBlock block,
        Func<RecoveryTicket, CancellationToken, Task> rescanWithGateHeld)
    {
        Context = context;
        Block = block;
        _watchRecovery = new WatchRecovery(context, this, rescanWithGateHeld);
    }

    ScanContext Context { get; }
    ScanBlock Block { get; }

    string? _watchFailureMessage;

    /// <summary>Who wants the watch, which starts are pending and which fault each view has outstanding.</summary>
    readonly WatchRequests _watchRequests = new();

    /// <summary>The root's automatic recovery and its revival by a volume arrival.</summary>
    readonly WatchRecovery _watchRecovery;

    /// <summary>The attempt a consumer start made now would join, or none.</summary>
    internal ConsumerStart? PendingStartAttemptLocked => _watchRequests.AttemptLocked;

    /// <summary>
    ///     The pending consumer start that an automatic recovery yields the lifecycle gate to: one that a caller still
    ///     awaits, unless the published checkpoint is unresumable or its live-watch loss is proven.
    /// </summary>
    internal Task? AwaitedStartLocked =>
        Block.UnresumableReasonLocked is null &&
        !Block.HasProvenLiveWatchLossLocked &&
        _watchRequests.AttemptLocked is { } start && _watchRequests.IsAwaitedLocked(start)
            ? start.Task
            : null;

    /// <summary>The root's queued or running recovery, or none, for the test seam that observes its completion.</summary>
    internal RecoveryTicket? RecoveryTicketLocked => _watchRecovery.TicketLocked;

    /// <summary>Whether any view requests the watch.</summary>
    internal bool AnyRequestLocked => _watchRequests.AnyLocked;

    /// <summary>Completes once every recovery queued until now has ended; the scan's teardown waits for it.</summary>
    internal Task RecoveriesLocked => _watchRecovery.CompletionsLocked;

    /// <summary>The root's current watch instance, or none.</summary>
    WatchInstance? Current { get; set; }

    /// <summary>The previous instance until its <see cref="WatchInstance.Drained" /> completes.</summary>
    WatchInstance? _retiring;

    /// <summary>
    ///     A catch-up wait issued while the watch is requested and no instance is current, the
    ///     window between a rescan retiring the old watch and registering its replacement. The
    ///     replacement instance adopts it as its own catch-up waiter; a refusal or lost catch-up
    ///     faults it, and a stop or disposal cancels it.
    /// </summary>
    TaskCompletionSource? _restartPendingWaiter;

    long _nextGeneration;

    /// <summary>
    ///     The failure of the root's last start when that start left no current instance: the
    ///     source threw, or the root's block cannot be resumed. It is what makes the root read
    ///     <see cref="WatchState.Faulted" /> with no instance, and what a catch-up wait
    ///     then faults with. The start already threw it to its caller, so a stop never rethrows
    ///     it; the root's next start, a stop, or a rescan that replaces the block clears it.
    /// </summary>
    Exception? _refusedStartFault;
}
