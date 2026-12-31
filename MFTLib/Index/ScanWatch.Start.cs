namespace MFTLib.Index;

internal sealed partial class ScanWatch
{
    async Task StartWatchingWithGateHeldAsync(bool restart, RecoveryTicket? recovery,
        CancellationToken cancellationToken, ConsumerStart? consumerStart = null)
    {
        Context.ThrowIfClosing(cancellationToken);
        var source = Context.WatchSourceOrNull ?? throw new InvalidOperationException(
            MftIndexSource.FormatUnavailable(Context.Volume, MftIndexSource.NoWatchReason));

        (RootBlock ArmedBlock, Task? PreviousDrain)? preparation;
        try
        {
            preparation = PrepareStart(restart, recovery, consumerStart);
        }
        finally
        {
            RaiseChanges();
        }

        if (preparation is not { } prepared)
        {
            return;
        }

        var (armedBlock, previousDrain) = prepared;
        if (previousDrain is not null)
        {
            // The lifecycle gate keeps any other start or rescan out while this waits, and nothing
            // is registered yet, so a retiring pump's last batch can never reach this start's watch.
            await FileIndex.AwaitQueuedAsync(previousDrain, cancellationToken).ConfigureAwait(false);
        }

        if (restart && Context.Hooks.RestartBeforeRegistration is { } beforeRegistration)
        {
            await beforeRegistration().ConfigureAwait(false);
        }

        RegisteredWatchStart? registration;
        try
        {
            registration = RegisterStartingInstance(armedBlock, restart, recovery, consumerStart);
        }
        finally
        {
            RaiseChanges();
        }

        if (registration is not { } registered)
        {
            return;
        }

        await RunRegisteredStartAsync(source, registered, restart, recovery, cancellationToken)
            .ConfigureAwait(false);
    }

    (RootBlock ArmedBlock, Task? PreviousDrain)? PrepareStart(bool restart,
        RecoveryTicket? recovery, ConsumerStart? consumerStart)
    {
        lock (Context.StateLock)
        {
            // An attempt whose every caller cancelled or stopped while it waited for the lifecycle gate ends
            // here, before it could supersede a recovery that pauses between scans and still serves the request.
            if (!restart && !(_watchRequests.IsCurrentAttemptLocked(consumerStart) &&
                              _watchRequests.IsAwaitedLocked(consumerStart)))
            {
                _watchRequests.DetachAttemptLocked(consumerStart);
                throw new OperationCanceledException("The watch request was withdrawn before registration.");
            }

            RefuseProvenLiveWatchLossLocked(restart);

            try
            {
                if (restart && !IsRestartStillRequestedLocked(recovery))
                {
                    return null;
                }

                if (Block.WatchableLocked is not { } armedBlock)
                {
                    var noBlockFailure = _watchCatchUp.StartWithoutWatchableBlockFailure();
                    if (restart)
                    {
                        WithdrawRestartedWatchLocked(noBlockFailure);
                    }

                    throw noBlockFailure;
                }

                if (_watchCatchUp.TryRefuseUnresumableBlockLocked(armedBlock) is { } refusal)
                {
                    _watchFailureMessage = refusal.Message;
                    throw refusal;
                }

                if (Current is { IsHealthyRunning: true })
                {
                    _watchRequests.DetachAttemptLocked(consumerStart);
                    return null;
                }

                if (recovery is null && _watchRecovery.IsPendingLocked)
                {
                    _watchRecovery.ClearLocked();
                }

                // An ended watch whose fault is not settled yet settles it before it drains, so it is
                // faulted by the time this start registers.
                var previousDrain = Current is { } ended && (ended.IsFaulted || ended.HasPumpEnded)
                    ? ended.Drained
                    : _retiring?.Drained;
                return (armedBlock, previousDrain);
            }
            finally
            {
                // Clearing a recovery and every refusal above change the root's state.
                NoteChangeLocked();
            }
        }
    }

    readonly record struct RegisteredWatchStart(WatchInstance Instance, IndexWatchTarget Target,
        ConsumerStart? ConsumerStart);

    async Task RunRegisteredStartAsync(IIndexWatchSource source, RegisteredWatchStart registration,
        bool restart, RecoveryTicket? recovery, CancellationToken cancellationToken)
    {
        var instance = registration.Instance;
        IIndexVolumeWatch handle;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                instance.StartCancellation.Token, cancellationToken);
            handle = await source.StartAsync(registration.Target, linked.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (restart && recovery is null && RecordRescanRestartFailure(instance, exception))
            {
                return;
            }

            AbandonFailedStart(instance, exception, recovery, cancellationToken);
            throw;
        }

        var published = TryPublishHandle(registration, handle);
        RaiseChanges();
        if (published)
        {
            return;
        }

        // A stop or disposal retired the instance while the source ran. The handle was never
        // published, so no pump owns it and this path is its only disposer.
        try
        {
            await handle.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            CompleteInstanceDrain(instance);
        }

        throw new OperationCanceledException(
            $"The watch for root {instance.Root} (start {instance.Generation}) was stopped while it was starting.");
    }

    RegisteredWatchStart? RegisterStartingInstance(
        RootBlock armedBlock, bool restart, RecoveryTicket? recovery, ConsumerStart? consumerStart)
    {
        lock (Context.StateLock)
        {
            Context.ThrowIfClosing(CancellationToken.None);
            if (!restart && !_watchRequests.IsCurrentAttemptLocked(consumerStart))
            {
                throw new OperationCanceledException("The watch request was withdrawn before registration.");
            }
            if (restart && !IsRestartStillRequestedLocked(recovery))
            {
                return null;
            }

            // The ended pump may have proved the loss while this start waited for it to drain.
            RefuseProvenLiveWatchLossLocked(restart);

            // Its pump has ended and its teardown was awaited, so a faulted instance goes
            // straight to drained. A manual rescan keeps its fault until the start settles.
            if (Current is { IsFaulted: true })
            {
                _ = RetireCurrentLocked();
            }

            if (recovery is null && _watchRecovery.IsPendingLocked)
            {
                _watchRecovery.ClearLocked();
            }

            if (!restart)
            {
                WatchRequests.ClearFaultsLocked(Context.ViewsLocked);
            }

            var currentRecovery = recovery is not null && _watchRecovery.IsCurrentLocked(recovery) ? recovery : null;
            var instance = new WatchInstance(Context.Root, _nextGeneration++, armedBlock,
                _watchCatchUp.TakeRestartPendingWaiterLocked(), Context.ClosingToken)
            {
                RecoveredFault = currentRecovery?.FailedInstance.Fault
            };
            Current = instance;
            _watchCatchUp.ClearRefusedStartLocked();
            _watchRecovery.RestartRegisteredLocked(currentRecovery);
            _watchFailureMessage = null;
            NoteChangeLocked();
            return new RegisteredWatchStart(instance, _watchCatchUp.BuildWatchTarget(armedBlock), consumerStart);
        }
    }

    bool IsRestartStillRequestedLocked(RecoveryTicket? recovery) =>
        _watchRequests.AnyLocked && (recovery is null || _watchRecovery.IsCurrentLocked(recovery));

    void RefuseProvenLiveWatchLossLocked(bool restart)
    {
        if (_watchCatchUp.TryRefuseProvenLiveWatchLossLocked(restart, _watchRecovery.IsPendingLocked) is { } failure)
        {
            _watchFailureMessage = failure.Message;
            NoteChangeLocked();
            throw failure;
        }
    }

    /// <summary>
    ///     A restart whose rescan replaced the block with one that cannot be watched withdraws the
    ///     watch request, faults any restart-pending wait, and supersedes any retained faulted watch
    ///     so the root reads <see cref="WatchState.NotStarted" />. The caller holds
    ///     <see cref="ScanContext.StateLock" />.
    /// </summary>
    void WithdrawRestartedWatchLocked(InvalidOperationException failure)
    {
        _watchRequests.ClearLocked();
        _watchCatchUp.ClearRefusedStartLocked();
        WatchRequests.ClearFaultsLocked(Context.ViewsLocked);
        _watchCatchUp.FaultRestartPendingWaiterLocked(failure);
        _ = RetireCurrentLocked();

        _watchFailureMessage = null;
    }

    void AbandonFailedStart(WatchInstance instance, Exception exception,
        RecoveryTicket? recovery, CancellationToken cancellationToken)
    {
        lock (Context.StateLock)
        {
            if (ReferenceEquals(Current, instance))
            {
                Current = null;
                WatchFault? fault = null;
                if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    instance.CatchUp.Cancel();
                }
                else
                {
                    _watchCatchUp.RecordFailedStartLocked(exception);
                    instance.CatchUp.Fault(exception);
                    _watchFailureMessage = exception.Message;
                    // A stop, a consumer start or disposal that cleared the recovery's ticket also
                    // retired this instance, so a recovery restart still current is still ticketed.
                    if (recovery is not null)
                    {
                        fault = new WatchFault(WatchFaultKind.Recovery, Context.Volume, exception);
                        _watchRequests.RecordFaultLocked(fault, Current);
                        recovery.MarkRestartFailureReportedLocked(exception);
                    }
                }

                NoteChangeLocked(fault);
            }
        }

        RaiseChanges();
        CompleteInstanceDrain(instance);
    }

    bool TryPublishHandle(RegisteredWatchStart registration, IIndexVolumeWatch handle)
    {
        var instance = registration.Instance;
        lock (Context.StateLock)
        {
            if (!ReferenceEquals(Current, instance) || instance.State != WatchInstanceState.Starting)
            {
                return false;
            }

            instance.State = WatchInstanceState.Running;
            _watchRequests.DetachAttemptLocked(registration.ConsumerStart);
            NoteChangeLocked();

            // Queued rather than run inline, so no source code runs while this lock is held. The
            // pump's own exit path completes the instance's drain, which is what every waiter
            // observes, so the task itself is not kept, and why the pump must start even after
            // disposal has begun: no disposal token is passed.
            _ = Task.Run(() => PumpAsync(instance, handle), CancellationToken.None);
            return true;
        }
    }
}
