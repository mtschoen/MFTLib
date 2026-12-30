namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        WatchState _notedWatchState;
        double? _notedCatchUpFraction;

        /// <summary>The root's event counter: every event of the root, on whichever views, takes the next number.</summary>
        long _watchVersion;

        /// <summary>
        ///     Queues one event on every attached view when the root's derived state or catch-up fraction
        ///     changed or <paramref name="fault" /> is reported. A fault that leaves the status as it was is
        ///     reported only while a view requests the watch: a lost catch-up of an unwatched root that changes no
        ///     state is no event. Every section that changes an input of <see cref="GetWatchStateLocked" />
        ///     or <see cref="GetCatchUpFractionLocked" /> calls this before it releases <see cref="StateLock" />.
        /// </summary>
        void NoteWatchChangeLocked(WatchFault? fault = null)
        {
            var state = GetWatchStateLocked();
            var catchUpFraction = GetCatchUpFractionLocked(state);
            if (state == _notedWatchState && Nullable.Equals(catchUpFraction, _notedCatchUpFraction) &&
                (fault is null || !AnyRequestLocked))
            {
                return;
            }

            _notedWatchState = state;
            _notedCatchUpFraction = catchUpFraction;
            _watchVersion++;
            foreach (var view in _views)
            {
                QueueWatchChangeLocked(view, fault);
            }
        }

        /// <summary>
        ///     Queues a subscriber fault on the one view whose handler threw. It takes a version of the root like
        ///     any other event, which the other views skip. The caller holds <see cref="StateLock" />.
        /// </summary>
        void NoteSubscriberFaultLocked(IndexView view, WatchFault fault)
        {
            _watchVersion++;
            QueueWatchChangeLocked(view, fault);
        }

        /// <summary>
        ///     The one place an event reaches a view, so it names that view's root: a fault is raised once for the
        ///     volume's scan and each receiving view gets its own copy under its own root.
        /// </summary>
        void QueueWatchChangeLocked(IndexView view, WatchFault? fault) =>
            view.QueueWatchChangeLocked(new WatchChange(view.Root, DescribeWatchLocked(view),
                fault is null ? null : fault with { Root = view.Root }));

        void RaiseWatchChanges() => ForEachView(view => view.RaiseWatchChanges());

        /// <summary>
        ///     <see cref="RaiseWatchChanges" /> on the thread pool, for a stop, a cancelled start's withdrawal or a
        ///     view's disposal, whose caller holds only the returned task. Delivery waits for a handler that is still running, and a consumer may hold
        ///     a fault's handler until its own stop has withdrawn the request, which that stop's returned task tells it.
        ///     The task of a start or rescan can be waiting for that handler, so the consumer requests the stop without
        ///     first awaiting it.
        /// </summary>
        Task RaiseWatchChangesOffCallerAsync() => Task.Run(RaiseWatchChanges, CancellationToken.None);
    }
}
