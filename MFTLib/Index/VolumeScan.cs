namespace MFTLib.Index;

/// <summary>
///     <c>Starting</c>: the source has been invoked and has not
///     returned a handle yet. <c>Running</c>: the handle is published
///     and the pump is scheduled. A fault is not a lifecycle state: the
///     instance's catch-up slot is its one record
///     (<see cref="WatchInstance.IsFaulted" />).
/// </summary>
internal enum WatchInstanceState
{
    Starting,
    Running,

    /// <summary>Stopped or superseded; teardown is in progress.</summary>
    Retiring
}

/// <summary>
///     One scan's shared watch and production records. The fields are read and written under
///     <see cref="ScanContext.StateLock" />; <see cref="ScanContext.LifecycleGate" /> and
///     <see cref="ScanContext.WriteGate" /> are not.
/// </summary>
/// <remarks>
///     Lock order, outermost first: the scan's <see cref="ScanContext.LifecycleGate" />, then its
///     <see cref="ScanContext.WriteGate" />, then <see cref="ScanContext.StateLock" />, which is a
///     <see cref="Lock" /> never held across an <c>await</c>. A disposal takes gates only on
///     its own scan, and only when its last view detaches. No code acquires a gate
///     while holding the state lock. <see cref="FileIndex.Changed" /> and
///     <see cref="FileIndex.WatchChanged" /> are raised with no write gate and no state lock
///     held. A pump holds no gate at all when it raises; a start, a rescan or a recovery can
///     raise while it holds the root's lifecycle gate.
/// </remarks>
internal sealed partial class VolumeScan : IAsyncDisposable
{
    readonly CanonicalCacheSlot _cacheSlot;
    readonly BlockProduction _production;

    internal VolumeScan(VolumeScanCreation creation, VolumeScanKey? key = null, Task? previousClosed = null)
    {
        Key = key;
        PreviousClosed = previousClosed ?? Task.CompletedTask;
        Context = new ScanContext(creation);
        _cacheSlot = new CanonicalCacheSlot(Context.Store, Context.Resolved, Context.Options, Context.Hooks,
            creation.CacheDirectoryPath, Context.Diagnostics);
        Block = new ScanBlock(Context, _cacheSlot);
        _production = new BlockProduction(Context);
        _watchRecovery = new WatchRecovery(Context, this, RescanWithGateHeldAsync);
    }

    /// <summary>The inputs, locks, closing signal and attached views that every part of this scan shares.</summary>
    internal ScanContext Context { get; }

    /// <summary>The published block, its checkpoint facts and every write to it.</summary>
    internal ScanBlock Block { get; }

    internal VolumeScanKey? Key { get; }
    Task PreviousClosed { get; }
    readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Closed => _closed.Task;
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

    /// <summary>The root's current watch instance, or none.</summary>
    internal WatchInstance? Current { get; private set; }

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
