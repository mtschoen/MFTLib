namespace MFTLib.Index;

/// <summary>
///     Runs the one watch over a scan's block: its start, pump and stop, its derived state and its events.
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
        _watchCatchUp = new WatchCatchUp(context, block);
        _watchRecovery = new WatchRecovery(context, this, rescanWithGateHeld);
    }

    ScanContext Context { get; }
    ScanBlock Block { get; }

    string? _watchFailureMessage;

    /// <summary>Who wants the watch, which starts are pending and which fault each view has outstanding.</summary>
    readonly WatchRequests _watchRequests = new();

    /// <summary>Checkpoint refusals, lost-catch-up retries and between-instance catch-up waits.</summary>
    readonly WatchCatchUp _watchCatchUp;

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

    /// <summary>
    ///     Whether <paramref name="instance" /> is still the root's current watch and faulted, and
    ///     <paramref name="block" /> still the root's MFT-backed block. The caller holds
    ///     <see cref="ScanContext.StateLock" />.
    /// </summary>
    internal bool IsFaultedOverLocked(WatchInstance instance, RootBlock block) =>
        ReferenceEquals(Current, instance) && instance.IsFaulted &&
        ReferenceEquals(Block.WatchableLocked, block);

    /// <summary>The root's current watch instance, or none.</summary>
    WatchInstance? Current { get; set; }

    /// <summary>The previous instance until its <see cref="WatchInstance.Drained" /> completes.</summary>
    WatchInstance? _retiring;

    long _nextGeneration;
}
