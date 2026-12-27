namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        // I8 Faults: settlement records each requester's outstanding copy and queues the fault's one
        // event under StateLock. Delivery runs outside the lock, even if requests change meanwhile.

        /// <summary>
        ///     Records <paramref name="fault" /> as the outstanding fault of every view requesting the watch. The caller
        ///     holds <see cref="StateLock" /> and notes the fault's event in the same section, so a view that saw the
        ///     event also finds the fault at its stop.
        /// </summary>
        void RecordFaultLocked(WatchFault fault)
        {
            foreach (var view in _requests.Keys)
            {
                RecordViewFaultLocked(view, Current, fault.Exception, fault.Kind == WatchFaultKind.RescanRestart);
            }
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

        /// <summary>
        ///     Notifies every attached view that a journal change could not be stored on <paramref name="skip" />'s
        ///     lineage, once per lineage, with its cause as the exception. Under <see cref="StateLock" /> it claims the
        ///     lineage's notification and notes the event only while <paramref name="instance" /> is still the
        ///     root's running watch and the skip's lineage is still the published one, so a rescan that published a
        ///     replacement meanwhile suppresses it. Not a watch fault: no view records it as outstanding, so a stop
        ///     never returns it, and no watch state changes. Called by the pump with no gate or lock held; delivery
        ///     runs outside the lock.
        /// </summary>
        void RaiseCapacityExhausted(WatchInstance instance, CapacityExhaustion skip)
        {
            lock (StateLock)
            {
                if (IsClosing || !instance.IsHealthyRunning || !ReferenceEquals(Block?.Mapped, skip.Lineage) ||
                    !skip.Lineage.Capacity.TryClaimNotification())
                {
                    return;
                }

                NoteWatchChangeLocked(new WatchFault(WatchFaultKind.CapacityExhausted, Volume, skip.Cause));
            }

            RaiseWatchChanges();
        }
    }
}
