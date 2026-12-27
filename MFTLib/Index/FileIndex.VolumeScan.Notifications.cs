namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        WatchState _notedWatchState;

        /// <summary>The root's event counter: every event of the root, on whichever views, takes the next number.</summary>
        long _watchVersion;

        /// <summary>
        ///     Queues one event on every attached view when the root's derived state changed or
        ///     <paramref name="fault" /> is reported, carrying both. A fault that leaves the state as it was is
        ///     reported only while a view requests the watch: a lost catch-up of an unwatched root that changes no
        ///     state is no event. Every section that changes an input of <see cref="GetWatchStateLocked" />
        ///     calls this before it releases <see cref="StateLock" />, which the caller holds.
        /// </summary>
        void NoteWatchChangeLocked(WatchFault? fault = null)
        {
            var state = GetWatchStateLocked();
            if (state == _notedWatchState && (fault is null || !AnyRequestLocked))
            {
                return;
            }

            _notedWatchState = state;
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

        void QueueWatchChangeLocked(IndexView view, WatchFault? fault) =>
            view.QueueWatchChangeLocked(new WatchChange(Volume, DescribeWatchLocked(view), fault));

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
