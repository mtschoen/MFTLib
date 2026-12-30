using System.Diagnostics.CodeAnalysis;

namespace MFTLib.Index;

/// <summary>
///     Records who wants one scan's watch, which starts are pending and which fault each view has outstanding.
/// </summary>
/// <remarks>
///     The caller of every member holds the scan's <see cref="ScanContext.StateLock" />, as the <c>Locked</c>
///     suffix says. Nothing here awaits, takes a lock or a gate, or raises an event, so a caller composes these
///     calls into one state-lock section with the watch's own transition. The fault and drain records live on
///     <see cref="IndexView" />, which keeps a detached view collectable, but only this class assigns them.
/// </remarks>
internal sealed class WatchRequests
{
    // I7 Watch requests: this map, under StateLock, is the one store of membership. Each value is the request
    // object a start admitted, which that start's cancellation cleanup compares.
    readonly Dictionary<IndexView, WatchRequest> _requests = [];

    /// <summary>
    ///     The consumer attempt that later starts join, or none. An attempt that reaches readiness is closed in
    ///     the section that decides it. A failed or refused attempt stays joinable while it delivers
    ///     <see cref="WatchState.Faulted" />: a start made then returns Failed with that attempt's exception and
    ///     makes no source call.
    /// </summary>
    ConsumerStart? _consumerStart;

    internal bool AnyLocked => _requests.Count != 0;

    /// <summary>The attempt a start made now would join, or none.</summary>
    internal ConsumerStart? AttemptLocked => _consumerStart;

    internal bool IsRequestedLocked(IndexView view) => _requests.ContainsKey(view);

    /// <summary>Joins the view's current watch request, or admits a new one when it has none.</summary>
    internal WatchRequest AdmitLocked(IndexView view)
    {
        // Admitted before the view's disposal finished its withdrawal: a request inserted now would keep the
        // watch wanted with nobody left to withdraw it, so the call ends as disposal after admission does.
        if (view.IsDisposed)
        {
            throw new OperationCanceledException("The view was disposed before its watch request was admitted.");
        }

        // A start on a view that already requests joins that request; one after a withdrawal
        // admits a new request, which no older call's cleanup can remove.
        if (!_requests.TryGetValue(view, out var request))
        {
            request = new WatchRequest();
            _requests.Add(view, request);
        }

        view.WithdrawalDrain = null;
        return request;
    }

    /// <summary>
    ///     The attempt a start joins. <paramref name="opened" /> is true when there was none to join, and the
    ///     caller then runs the new one.
    /// </summary>
    internal ConsumerStart JoinOrOpenAttemptLocked(out bool opened)
    {
        opened = _consumerStart is null;
        return _consumerStart ??= new ConsumerStart();
    }

    /// <summary>Counts one more start on <paramref name="request" /> that waits for <paramref name="start" />.</summary>
    internal static PendingStart AddPendingStartLocked(WatchRequest request, ConsumerStart start,
        CancellationToken cancellationToken)
    {
        var pending = new PendingStart(start, cancellationToken);
        request.PendingStarts.Add(pending);
        return pending;
    }

    /// <summary>
    ///     Records that a start on <paramref name="request" /> ended other than by cancellation: it found the watch
    ///     running and never waited, or the attempt it waited for failed. A request already withdrawn is never
    ///     consulted again, so marking it changes nothing.
    /// </summary>
    internal static void SettleStartLocked(WatchRequest request, PendingStart? pending = null)
    {
        if (pending is { } entry)
        {
            request.PendingStarts.Remove(entry);
        }

        request.HasSettledStart = true;
    }

    /// <summary>
    ///     Ends a start whose attempt reached readiness. False, with the request not marked settled, when the
    ///     request was withdrawn meanwhile: a sibling's request can carry the shared start to readiness after this
    ///     one was stopped.
    /// </summary>
    internal bool SettleReadyStartLocked(IndexView view, WatchRequest request, PendingStart pending)
    {
        request.PendingStarts.Remove(pending);
        if (view.IsDisposed || !_requests.TryGetValue(view, out var current) || !ReferenceEquals(current, request))
        {
            return false;
        }

        request.HasSettledStart = true;
        return true;
    }

    /// <summary>
    ///     Removes a cancelled start from the request it joined and returns whether the view's withdrawal goes on.
    ///     It does not when a different request on the view replaced that one, which keeps its own fault, nor while
    ///     the view is open and a sibling start remains on the request or any start on it ever settled without
    ///     cancelling. A request that is absent was already withdrawn: the withdrawal goes on, to take the view's
    ///     fault and follow the earlier withdrawal's drain.
    /// </summary>
    internal bool WithdrawCancelledStartLocked(IndexView view, WatchRequest request, PendingStart pending)
    {
        request.PendingStarts.Remove(pending);
        if (!_requests.TryGetValue(view, out var present))
        {
            return true;
        }

        return ReferenceEquals(present, request) &&
               (view.IsDisposed || (request.PendingStarts.Count == 0 && !request.HasSettledStart));
    }

    /// <summary>
    ///     Removes the view's request and takes its outstanding fault. False when it had no request. A withdrawal
    ///     that leaves other requests has no drain to follow; one that leaves none is followed by
    ///     <see cref="WithdrawEveryLocked" /> and <see cref="RecordWithdrawalDrainLocked" />.
    /// </summary>
    internal bool WithdrawLocked(IndexView view, out Exception? outstandingFault)
    {
        var removed = _requests.Remove(view);
        outstandingFault = TakeFaultLocked(view);
        if (removed && AnyLocked)
        {
            view.WithdrawalDrain = null;
        }

        return removed;
    }

    /// <summary>Records the drain that a later withdrawal of the same view, finding no request, waits for.</summary>
    internal static void RecordWithdrawalDrainLocked(IndexView view, Task drain) => view.WithdrawalDrain = drain;

    /// <summary>
    ///     Records the generation of the watch the view's stop drains, whose late subscriber fault that stop
    ///     returns, or null when it returns none.
    /// </summary>
    internal static void RecordStopDrainGenerationLocked(IndexView view, long? generation) =>
        view.StopDrainGeneration = generation;

    /// <summary>
    ///     Removes every request and closes the current attempt, so a start made afterwards opens its own.
    /// </summary>
    internal void WithdrawEveryLocked()
    {
        _consumerStart = null;
        ClearLocked();
    }

    /// <summary>Removes every request and leaves the current attempt open to later starts.</summary>
    internal void ClearLocked() => _requests.Clear();

    internal bool IsCurrentAttemptLocked([NotNullWhen(true)] ConsumerStart? start) =>
        AnyLocked && start is not null && ReferenceEquals(_consumerStart, start);

    /// <summary>
    ///     Whether a start still pending on a current request waits for <paramref name="start" />, read from
    ///     each pending start's cancellation token and its view's disposed flag directly under
    ///     <see cref="ScanContext.StateLock" /> rather than waiting for cancellation or disposal cleanup to remove it.
    /// </summary>
    internal bool IsAwaitedLocked(ConsumerStart start)
    {
        foreach (var (view, request) in _requests)
        {
            if (view.IsDisposed)
            {
                continue;
            }

            foreach (var pending in request.PendingStarts)
            {
                if (ReferenceEquals(pending.Attempt, start) && !pending.CancellationToken.IsCancellationRequested)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    ///     Closes <paramref name="start" /> to later joiners. Called in the state-lock section that decides its
    ///     readiness, because the watch can fault before the attempt returns to its callers, and a start made
    ///     after that fault needs an attempt of its own.
    /// </summary>
    internal void DetachAttemptLocked(ConsumerStart? start)
    {
        if (start is not null && ReferenceEquals(_consumerStart, start))
        {
            _consumerStart = null;
        }
    }

    /// <summary>
    ///     Records <paramref name="fault" /> of the watch <paramref name="current" /> as the outstanding fault of
    ///     every view requesting the watch. The caller notes the fault's event in the same section, so a view that
    ///     saw the event also finds the fault at its stop.
    /// </summary>
    internal void RecordFaultLocked(WatchFault fault, WatchInstance? current)
    {
        foreach (var view in _requests.Keys)
        {
            RecordViewFaultLocked(view, current, fault.Exception, fault.Kind == WatchFaultKind.RescanRestart);
        }
    }

    /// <summary>
    ///     Keeps a subscriber fault as the view's outstanding fault, unless it already holds one, while the view
    ///     requests the watch or while its stop drains <paramref name="instance" />. Returns whether this is the
    ///     instance's first subscriber fault on the view, which the caller then announces.
    /// </summary>
    internal bool RecordSubscriberFaultLocked(IndexView view, WatchInstance instance, Exception exception)
    {
        if (IsRequestedLocked(view) || view.StopDrainGeneration == instance.Generation)
        {
            RecordViewFaultLocked(view, instance, exception);
        }

        if (view.AnnouncedSubscriberFaultGeneration == instance.Generation)
        {
            return false;
        }

        view.AnnouncedSubscriberFaultGeneration = instance.Generation;
        return true;
    }

    static void RecordViewFaultLocked(IndexView view, WatchInstance? instance, Exception exception, bool replace = false)
    {
        if (replace || view.OutstandingFault is null ||
            (instance is not null && instance.Generation != view.OutstandingFaultGeneration))
        {
            view.OutstandingFault = exception;
            view.OutstandingFaultGeneration = instance?.Generation;
        }
    }

    /// <summary>Returns the view's outstanding fault, or null, and leaves it with none.</summary>
    internal static Exception? TakeFaultLocked(IndexView view)
    {
        var fault = view.OutstandingFault;
        view.OutstandingFault = null;
        view.OutstandingFaultGeneration = null;
        return fault;
    }

    /// <summary>
    ///     A recovery's restarted watch caught up, so the fault the recovery was for is no longer
    ///     outstanding on any view and a later stop does not report it. Any other retained fault,
    ///     such as a subscriber fault, stays.
    /// </summary>
    internal static void ResolveRecoveredFaultLocked(IReadOnlyList<IndexView> views, Exception? recoveredFault)
    {
        foreach (var view in views)
        {
            if (ReferenceEquals(view.OutstandingFault, recoveredFault))
            {
                view.OutstandingFault = null;
                view.OutstandingFaultGeneration = null;
            }
        }
    }

    /// <summary>Discards the outstanding fault of every view, requesting or not.</summary>
    internal static void ClearFaultsLocked(IReadOnlyList<IndexView> views)
    {
        foreach (var view in views)
        {
            view.OutstandingFault = null;
        }
    }
}
