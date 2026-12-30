using System.Runtime.ExceptionServices;

namespace MFTLib.Index;

internal sealed partial class ScanWatch
{
    internal void DeliverChanges(IReadOnlyList<ScanBlock.RoutedChanges> routes, WatchInstance? instance)
    {
        List<Exception>? failures = null;
        foreach (var route in routes)
        {
            try
            {
                route.View.RaiseChanged(route.Changes);
            }
            catch (Exception exception)
            {
                if (instance is not null)
                {
                    AnnounceSubscriberFault(instance, route.View, exception);
                }
                else
                {
                    (failures ??= []).Add(exception);
                }
            }
        }
        if (failures is { Count: 1 })
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }
        if (failures is not null)
        {
            throw new AggregateException(failures);
        }
    }

    // I8 Faults: settlement records each requester's outstanding copy and queues the fault's one
    // event under StateLock. Delivery runs outside the lock, even if requests change meanwhile.

    /// <summary>
    ///     Notifies every attached view that a journal change could not be stored on <paramref name="skip" />'s
    ///     lineage, once per lineage, with its cause as the exception. Under <see cref="ScanContext.StateLock" /> it
    ///     claims the lineage's notification and notes the event only while <paramref name="instance" /> is still the
    ///     root's running watch, whose block carries the skip's lineage, so a rescan that published a
    ///     replacement meanwhile, which retired that watch, suppresses it. Not a watch fault: no view records it as
    ///     outstanding, so a stop never returns it, and no watch state changes. Called by the pump with no gate or
    ///     lock held; delivery runs outside the lock.
    /// </summary>
    void RaiseCapacityExhausted(WatchInstance instance, ScanBlock.CapacityExhaustion skip)
    {
        lock (Context.StateLock)
        {
            if (Context.IsClosing || !instance.IsHealthyRunning ||
                !skip.Lineage.Capacity.TryClaimNotification())
            {
                return;
            }

            NoteChangeLocked(new WatchFault(WatchFaultKind.CapacityExhausted, Context.Volume, skip.Cause));
        }

        RaiseChanges();
    }
}
