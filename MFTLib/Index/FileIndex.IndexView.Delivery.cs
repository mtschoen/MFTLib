using System.Runtime.ExceptionServices;

namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class IndexView
    {
        /// <summary>
        ///     Noted events not yet delivered through <see cref="FileIndex.WatchChanged" />, in
        ///     version order.
        /// </summary>
        List<WatchChange>? _pendingWatchChanges;

        /// <summary>
        ///     Serializes delivery of this view's <see cref="FileIndex.WatchChanged" />, held from
        ///     taking <see cref="_pendingWatchChanges" /> until the last handler returns. Taken before
        ///     the state lock, never under it or under a write gate.
        /// </summary>
        Lock DeliveryLock { get; } = new();

        internal void QueueWatchChangeLocked(WatchChange change) => (_pendingWatchChanges ??= []).Add(change);

        /// <summary>
        ///     Delivers the view's noted events to every subscriber, in version order, isolating
        ///     each handler's failure. Called with no state lock or write gate held after every section
        ///     that notes an event. The <see cref="DeliveryLock" /> is held from taking the queue until
        ///     its last handler returns, so a caller that finds the queue empty returns only once
        ///     every event noted before it has been delivered, whichever thread took it.
        /// </summary>
        public void RaiseWatchChanges() => InDelivery(DeliverWatchChanges);

        void DeliverWatchChanges()
        {
            if (!DeliveryLock.TryEnter())
            {
                Index.Hooks.WatchChangeDeliveryContended?.Invoke();
                DeliveryLock.Enter();
            }

            try
            {
                List<WatchChange>? pending;
                lock (StateLock)
                {
                    pending = _pendingWatchChanges;
                    _pendingWatchChanges = null;
                }

                if (pending is null || Index.WatchChangedSubscribers is not { } subscribers)
                {
                    return;
                }

                foreach (var change in pending)
                {
                    foreach (var handler in subscribers.GetInvocationList())
                    {
                        try
                        {
                            FileIndex.Deliver((Action<WatchChange>)handler, change);
                        }
                        catch (Exception exception)
                        {
                            // A handler that throws cannot report its own failure. The state it was told
                            // about stays readable through Status, and an outstanding fault through
                            // StopWatchingAsync. Discarded through the variable rather than an empty body,
                            // which is this repository's idiom for a deliberate swallow and what keeps
                            // RCS1075 honest here.
                            _ = exception;
                        }
                    }
                }
            }
            finally
            {
                DeliveryLock.Exit();
            }
        }

        public void RaiseChanged(IReadOnlyList<FileChange> changes) => InDelivery(() => DeliverChanged(changes));

        void DeliverChanged(IReadOnlyList<FileChange> changes)
        {
            var subscribers = Index.ChangedSubscribers;
            if (subscribers is null)
            {
                return;
            }

            List<Exception>? handlerExceptions = null;
            foreach (var change in changes)
            {
                foreach (var handler in subscribers.GetInvocationList())
                {
                    try
                    {
                        FileIndex.Deliver((Action<FileChange>)handler, change);
                    }
                    catch (Exception exception)
                    {
                        (handlerExceptions ??= []).Add(exception);
                    }
                }
            }

            if (handlerExceptions is not { Count: > 0 })
            {
                return;
            }

            if (handlerExceptions.Count == 1)
            {
                // Rethrowing the caught instance directly would overwrite its stack trace with this
                // throw site inside MFTLib, costing a consumer the frame in their own handler that
                // actually threw. Capturing preserves it.
                ExceptionDispatchInfo.Capture(handlerExceptions[0]).Throw();
            }

            throw new AggregateException(handlerExceptions);
        }
    }
}
