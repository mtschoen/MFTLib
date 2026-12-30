namespace MFTLib.Index;

internal sealed partial class VolumeScan
{
    /// <summary>
    ///     One root's pump: reads the root's handle until it is stopped or faults, applies each
    ///     batch, and records a fault only while its instance is still the root's current one. On
    ///     every exit it is the handle's only disposer, and it completes the instance's
    ///     <see cref="WatchInstance.Drained" /> last.
    /// </summary>
    async Task PumpAsync(WatchInstance instance, IIndexVolumeWatch handle)
    {
        try
        {
            if (await ReadWatchAsync(instance, handle).ConfigureAwait(false) is { } fault)
            {
                RecordPumpFault(instance, fault);
            }
        }
        finally
        {
            try
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // The root's watch is over either way, and a stop or disposal waiting on this
                // teardown has no one to hand the failure to. Discarded through the variable
                // rather than an empty body, which is this repository's idiom for a deliberate
                // swallow and what keeps RCS1075 honest here.
                _ = exception;
            }
            finally
            {
                CompleteInstanceDrain(instance);
            }
        }
    }

    /// <summary>
    ///     Reads the handle to its end and classifies that end: null for a stop, otherwise the
    ///     fault that ended the watch.
    /// </summary>
    async Task<WatchFault?> ReadWatchAsync(WatchInstance instance, IIndexVolumeWatch handle)
    {
        var volume = Context.Volume;
        var stopToken = instance.PumpStop.Token;
        try
        {
            await foreach (var item in handle.ReadAsync(stopToken).ConfigureAwait(false))
            {
                if (item is JournalBatch batch)
                {
                    if (await ApplyWatchBatchAsync(instance, batch, stopToken).ConfigureAwait(false) is
                        { } applyFailure)
                    {
                        return new WatchFault(WatchFaultKind.Apply, volume, applyFailure);
                    }
                }
                else if (item is VolumeCaughtUp)
                {
                    CompleteWatchCatchUp(instance);
                }
                else if (item is VolumeCatchUpProgress progress)
                {
                    RecordWatchCatchUpProgress(instance, progress.Fraction);
                }
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            return null;
        }
        catch (VolumeWatchFaultException exception)
        {
            return new WatchFault(WatchFaultKind.Volume, volume, exception);
        }
        catch (Exception exception)
        {
            return new WatchFault(WatchFaultKind.Channel, volume, exception);
        }

        return stopToken.IsCancellationRequested
            ? null
            : new WatchFault(WatchFaultKind.Channel, volume,
                new InvalidOperationException($"The watch for root {volume} ended without being stopped."));
    }

    /// <summary>
    ///     Applies one batch, then raises <see cref="FileIndex.Changed" /> with no gate or lock held. Returns
    ///     the apply failure, which ends the root's watch; a subscriber failure does not. A stop
    ///     that arrives while the batch waits for the write gate propagates as cancellation, which
    ///     the pump classifies as a stop. A growth parked behind a producing scan raises the
    ///     changes applied before it first, the same way. After the batch's changes, the first
    ///     record the batch could not store raises <see cref="WatchFaultKind.CapacityExhausted" />
    ///     when its lineage has not raised it yet.
    /// </summary>
    async Task<Exception?> ApplyWatchBatchAsync(WatchInstance instance, JournalBatch batch,
        CancellationToken stopToken)
    {
        void Deliver(IReadOnlyList<RoutedChanges> routed)
        {
            Context.Hooks.WatchPumpStep?.Invoke();
            Context.Hooks.BeforeWatchChanged?.Invoke();
            DeliverChanges(routed, instance);
            Context.Hooks.WatchPumpStep?.Invoke();
        }

        JournalApplication application;
        try
        {
            application = await ApplyJournalEntriesCoreAsync(instance, batch, Deliver, stopToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (!(exception is OperationCanceledException &&
                                            stopToken.IsCancellationRequested))
        {
            return exception;
        }

        Deliver(application.Routed);
        if (application.FirstSkip is { } skip)
        {
            RaiseCapacityExhausted(instance, skip);
        }

        return null;
    }

    /// <summary>
    ///     Announces a subscriber fault to the throwing view, once per instance. The root keeps watching.
    ///     Announced or not, the fault is also kept as the view's outstanding fault, unless it already holds
    ///     one, while the view requests the watch (a delayed fault from a watch a rescan retired included) or
    ///     while its stop drains this instance. A view that only receives changes has no stop to return it to.
    /// </summary>
    void AnnounceSubscriberFault(WatchInstance instance, IndexView view, Exception exception)
    {
        bool first;
        lock (Context.StateLock)
        {
            if (!ReferenceEquals(Current, instance) && instance.State != WatchInstanceState.Retiring)
            {
                return;
            }

            if (IsRequestedLocked(view) || view.StopDrainGeneration == instance.Generation)
            {
                RecordViewFaultLocked(view, instance, exception);
            }

            first = view.AnnouncedSubscriberFaultGeneration != instance.Generation;
            if (first)
            {
                view.AnnouncedSubscriberFaultGeneration = instance.Generation;
                NoteSubscriberFaultLocked(view, new WatchFault(WatchFaultKind.Subscriber, Context.Volume, exception));
            }
        }

        if (first)
        {
            view.RaiseWatchChanges();
        }
    }

    void RecordWatchCatchUpProgress(WatchInstance instance, double fraction)
    {
        if (fraction is not (>= 0.0 and <= 1.0))
        {
            return;
        }

        lock (Context.StateLock)
        {
            if (!IsCurrentWatchOverItsBlockLocked(instance) || !instance.IsHealthyRunning ||
                GetWatchStateLocked() != WatchState.CatchingUp ||
                (instance.CatchUpFraction is { } previous && fraction <= previous))
            {
                return;
            }

            instance.CatchUpFraction = fraction;
            NoteWatchChangeLocked();
        }

        Context.Hooks.WatchPumpStep?.Invoke();
        RaiseWatchChanges();
        Context.Hooks.WatchPumpStep?.Invoke();
    }

    void CompleteWatchCatchUp(WatchInstance instance)
    {
        lock (Context.StateLock)
        {
            if (ReferenceEquals(Current, instance) && instance.IsHealthyRunning)
            {
                instance.CatchUp.Complete();
                if (_recoveryPhase == RecoveryState.RecoveredAwaitingCatchUp)
                {
                    _recoveryPhase = RecoveryState.None;
                    ResolveRecoveredFaultLocked(instance);
                }

                NoteWatchChangeLocked();
            }
        }

        Context.Hooks.WatchPumpStep?.Invoke();
        RaiseWatchChanges();
        Context.Hooks.WatchPumpStep?.Invoke();
    }

    /// <summary>
    ///     A recovery's restarted watch caught up, so the fault the recovery was for is no longer
    ///     outstanding on any view and a later stop does not report it. Any other retained fault,
    ///     such as a subscriber fault, stays. The caller holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    void ResolveRecoveredFaultLocked(WatchInstance instance)
    {
        foreach (var view in Context.ViewsLocked)
        {
            if (ReferenceEquals(view.OutstandingFault, instance.RecoveredFault))
            {
                view.OutstandingFault = null;
                view.OutstandingFaultGeneration = null;
            }
        }
    }

    /// <summary>
    ///     Ends a watch with the fault its pump read: asks the live journal first whether the watch's
    ///     position is still in it, then settles the fault with that answer, so the fault's one event is
    ///     never noted before the report that explains it is recorded.
    /// </summary>
    void RecordPumpFault(WatchInstance instance, WatchFault fault)
    {
        lock (Context.StateLock)
        {
            instance.HasPumpEnded = true;
        }

        JournalCheckpointLoss? loss = null;
        try
        {
            loss = FindCheckpointLossOfEndedWatch(instance);
        }
        finally
        {
            // The watch is over even when the checkpoint check threw.
            SettlePumpFault(instance, fault, loss);
        }
    }

    /// <summary>
    ///     Records the fault that ended a watch, only while its instance is still the root's
    ///     current one and the index is not being disposed. One state-lock section records the
    ///     checkpoint loss, the failure message, the outstanding fault, the faulted slot, which is the
    ///     instance's one fault record, and, for a <see cref="WatchFaultKind.Volume" /> or
    ///     <see cref="WatchFaultKind.Apply" /> fault, the recovery ticket that makes the root read
    ///     <see cref="WatchState.Recovering" />, and notes the one event that carries the resulting state
    ///     and the fault. Then come the catch-up waiter's fault and <see cref="FileIndex.WatchChanged" />, so a
    ///     waiter or a handler that reads <see cref="FileIndex.Status" /> already sees why the root stopped and
    ///     that it is recovering, and only then the recovery itself.
    ///     A <see cref="WatchFaultKind.Channel" /> fault never recovers. A watch a recovery
    ///     restarted that faults before it first catches up queues no further recovery: its
    ///     <see cref="WatchFaultKind.Volume" /> or <see cref="WatchFaultKind.Apply" /> fault is
    ///     raised as <see cref="WatchFaultKind.Recovery" />.
    /// </summary>
    void SettlePumpFault(WatchInstance instance, WatchFault fault, JournalCheckpointLoss? loss)
    {
        TaskCompletionSource? faultedWaiter = null;
        RecoveryTicket? recovery = null;

        void Settle()
        {
            lock (Context.StateLock)
            {
                if (Context.IsClosing || !ReferenceEquals(Current, instance) || instance.IsFaulted)
                {
                    return;
                }

                if (loss is not null && _published is { } published &&
                    ReferenceEquals(published.Block, instance.ArmedBlock))
                {
                    _checkpointLoss = loss;
                    _published = published with { HasProvenLiveWatchLoss = true };
                }

                instance.Fault = fault.Exception;
                _watchFailureMessage = fault.Exception.Message;
                faultedWaiter = instance.CatchUp.MarkFaulted(fault.Exception);
                var recovers = fault.Kind is WatchFaultKind.Volume or WatchFaultKind.Apply;
                var reported = fault;
                if (_recoveryPhase == RecoveryState.RecoveredAwaitingCatchUp)
                {
                    _recoveryPhase = RecoveryState.None;
                    reported = recovers ? fault with { Kind = WatchFaultKind.Recovery } : fault;
                }
                else if (recovers && IsRecoveryEligibleLocked(instance, instance.ArmedBlock))
                {
                    recovery = InstallRecoveryLocked(instance, instance.ArmedBlock, hasProvenCheckpointLoss: loss is not null);
                }

                RecordFaultLocked(reported);
                NoteWatchChangeLocked(reported);
            }
        }

        if (Context.Hooks.PumpFaultSettlementWrapper is { } wrapper)
        {
            wrapper(Settle);
        }
        else
        {
            Settle();
        }

        if (faultedWaiter is null)
        {
            return;
        }

        Context.Hooks.WatchPumpStep?.Invoke();
        WatchCatchUpSlot.ReleaseFault(faultedWaiter, fault.Exception);
        RaiseWatchChanges();
        Context.Hooks.WatchPumpStep?.Invoke();
        if (recovery is not null)
        {
            StartRecovery(recovery);
        }
    }
}
