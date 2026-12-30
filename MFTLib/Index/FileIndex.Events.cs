namespace MFTLib.Index;

public sealed partial class FileIndex
{
    /// <summary>
    ///     Raised once per applied change whose current or previous path lies inside this view, in journal order, to
    ///     every subscriber, even when an earlier subscriber threw for an earlier change (or for
    ///     this one). Each change and its USN cursor are already applied to the mapped block by the time its handler
    ///     runs, and the watch releases its root's write gate before raising this event, so a throwing handler
    ///     never undoes anything and never stops another handler from seeing the rest of the delivered changes.
    ///     A journal batch is not necessarily applied whole first: when block growth waits for a running rescan,
    ///     the changes applied so far are delivered before the rest of the batch is applied, and the rest raise
    ///     nothing here if the rescan publishes. A close record that
    ///     repeats only reasons its open cycle already reported applies its metadata to the
    ///     block without raising this event, so within one block a transition raises one change even
    ///     though NTFS writes at least two journal records for it. A handler exception is reported
    ///     through <see cref="WatchChanged" /> as <see cref="WatchFaultKind.Subscriber" />. A rescan
    ///     can publish before an old change is delivered, and its new watch can repeat that change
    ///     during catch-up. Queries can lag until that watch is CaughtUp.
    ///     Cross-view moves reach both views as Renamed, and each Entry belongs to its receiving view's root block.
    ///     A handler must not block on a lifecycle call of any index: see
    ///     <see cref="WatchChanged" />.
    /// </summary>
    public event Action<FileChange>? Changed;

    /// <summary>
    ///     Raised for every change of the root's <see cref="RootWatchStatus.State" /> or
    ///     <see cref="RootWatchStatus.CatchUpFraction" /> and for every fault. One
    ///     event carries the root's <see cref="RootStatus.Watch" /> after it and, when a fault caused or is the
    ///     event, that <see cref="WatchFault" />, so a fault that changes the state is one event. State
    ///     changes are a start, catch-up completion, a fault, a recovery finishing (the restarted watch reads
    ///     <see cref="WatchState.CatchingUp" />, then <see cref="WatchState.CaughtUp" />) or failing, a
    ///     rescan retiring and replacing the watch, a lost catch-up, a refused start, a stop, and disposal.
    ///     Faults that leave the state as it was are a <see cref="WatchFaultKind.Subscriber" /> fault, raised
    ///     once per watch instance, a <see cref="WatchFaultKind.CapacityExhausted" /> fault, raised once per
    ///     block lineage, and another <see cref="WatchFaultKind.CatchUpLost" /> of a requested watch whose
    ///     retry lost its catch-up again.
    ///     <para>
    ///         Every event takes the root's next <see cref="RootWatchStatus.Version" />. Every index attached to
    ///         the root receives every event, whether or not it requested the watch, except that a
    ///         <see cref="WatchFaultKind.Subscriber" /> fault is raised only on the index whose
    ///         <see cref="Changed" /> handler threw. An index receives each of its events exactly once, in
    ///         strictly increasing version order; a version it never receives was another index's
    ///         subscriber fault, so a gap means nothing was missed. The event is raised after it is visible in
    ///         <see cref="Status" />, whose version is then never smaller than the event's.
    ///     </para>
    ///     <para>
    ///         The event is raised by what changed the root's watch or found the fault: a root's pump, a scan
    ///         or recovery, or a lifecycle call, including <see cref="DisposeAsync" />, which
    ///         delivers its events before its task completes. <see cref="StopWatchingAsync" /> withdraws the watch
    ///         request before it returns that task, even while a handler of this event is still running. The task of a start or rescan can be
    ///         waiting for that handler, so a consumer that holds the handler until it has requested a stop must request
    ///         the stop without first awaiting the start or rescan. No state lock or write gate is held during
    ///         delivery, but a start, a scan or a recovery can still hold the root's lifecycle gate, so a handler
    ///         must queue, not wait for, a rescan or start of that root. Once <see cref="DisposeAsync" />
    ///         has begun, <see cref="Status" /> throws <see cref="ObjectDisposedException" />, so a handler
    ///         of a disposal change reads the event itself.
    ///     </para>
    ///     <para>
    ///         One root's events are delivered to an index one at a time; different roots' events can be
    ///         delivered concurrently. A handler must therefore not block waiting for another event of the
    ///         same root. A consumer that also reads <see cref="Status" />, for example to seed a
    ///         subscription made after the index opened, applies an event only when its
    ///         <see cref="RootWatchStatus.Version" /> is larger than the last one it applied for that root,
    ///         since its read can be newer than an event still being delivered. A decision a consumer tagged
    ///         with a version is superseded by any event of the same root with a larger one, which is how
    ///         it orders its own publication against a fault that lands after it read the state.
    ///         <see cref="Status" /> carries no fault, so handle <see cref="WatchChange.Fault" /> of every event,
    ///         also of one whose version a read already applied.
    ///     </para>
    ///     <para>
    ///         Inside any <see cref="Changed" /> or <see cref="WatchChanged" /> handler of any index,
    ///         whichever root it concerns, <c>StartWatchingAsync</c>, <c>StopWatchingAsync</c>,
    ///         <c>RescanAsync</c>, <c>DisposeAsync</c> and a
    ///         <c>WaitForCatchUpAsync</c> that has not yet settled fail at once with
    ///         <see cref="InvalidOperationException" />, because each can wait for a pump that is itself
    ///         blocked in a handler. The rejection also covers work the handler starts and that runs
    ///         before the handler returns. Queue such a call to run after the handler returns, for
    ///         example with <see cref="Task.Run(Action)" />. Queries, <see cref="Status" />, and a wait
    ///         that has already settled are allowed. Exceptions thrown by handlers are discarded, and
    ///         every subscriber still receives every change.
    ///     </para>
    /// </summary>
    public event Action<WatchChange>? WatchChanged;

    internal Action<FileChange>? ChangedSubscribers => Changed;
    internal Action<WatchChange>? WatchChangedSubscribers => WatchChanged;
}
