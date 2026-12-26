namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        // I7 Watch requests: this map, under StateLock, is the one store of membership. Each value is the request
        // object a start admitted, which that start's cancellation cleanup compares.
        readonly Dictionary<IndexView, WatchRequest> _requests = [];
        bool AnyRequestLocked => _requests.Count != 0;
        bool IsRequestedLocked(IndexView view) => _requests.ContainsKey(view);

        /// <summary>The undecided consumer attempt that later starts join, or none.</summary>
        ConsumerStart? _consumerStart;

        internal sealed class ConsumerStart
        {
            readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task Task => _completion.Task;
            public void Complete() => _completion.TrySetResult();
            public void Fail(Exception exception) => _completion.TrySetException(exception);
        }

        bool IsCurrentConsumerStartLocked(ConsumerStart? start) =>
            AnyRequestLocked && start is not null && ReferenceEquals(_consumerStart, start);

        /// <summary>
        ///     Closes <paramref name="start" /> to later joiners. Called in the state-lock section that decides its
        ///     readiness, because the watch can fault before the attempt returns to its callers, and a start made
        ///     after that fault needs an attempt of its own. The caller holds <see cref="StateLock" />.
        /// </summary>
        void DetachConsumerStartLocked(ConsumerStart? start)
        {
            if (start is not null && ReferenceEquals(_consumerStart, start))
            {
                _consumerStart = null;
            }
        }

        /// <summary>Starts this root for an admitted consumer request; readiness is handle publication.</summary>
        public Task StartRootWatchingAsync(IndexView view, CancellationToken cancellationToken)
        {
            if (FileIndex.RejectedTask(nameof(StartWatchingAsync)) is { } rejected)
            {
                return rejected;
            }

            ObjectDisposedException.ThrowIf(IsClosing, typeof(FileIndex));
            cancellationToken.ThrowIfCancellationRequested();
            ConsumerStart start;
            WatchRequest request;
            lock (StateLock)
            {
                // Admitted before the view's disposal finished its withdrawal: a request inserted now would keep the
                // watch wanted with nobody left to withdraw it, so the call ends as disposal after admission does.
                if (view.IsDisposed)
                {
                    throw new OperationCanceledException("The view was disposed before its watch request was admitted.");
                }

                // A start on a view that already requests joins that request; one after a withdrawal
                // admits a new request, which no older call's cleanup can remove.
                if (_requests.TryGetValue(view, out var admitted))
                {
                    request = admitted;
                }
                else
                {
                    request = new WatchRequest();
                    _requests.Add(view, request);
                }

                view.WithdrawalDrain = null;
                if (Current is { IsHealthyRunning: true })
                {
                    request.RetainedStart = request.ActiveStart;
                    return Task.CompletedTask;
                }
                if (_consumerStart is null)
                {
                    start = new ConsumerStart();
                    _consumerStart = start;
                    _ = Task.Run(() => CompleteConsumerStartAsync(start), CancellationToken.None);
                }
                else
                {
                    start = _consumerStart;
                }

                request.ActiveStart = start;
                request.PendingStarts++;
            }
            return AwaitConsumerStartAsync(view, request, start, cancellationToken);
        }

        async Task CompleteConsumerStartAsync(ConsumerStart start)
        {
            try
            {
                await StartConsumerWatchingAsync(start, ClosingToken).ConfigureAwait(false);
                start.Complete();
            }
            catch (Exception exception)
            {
                // An independent source cancellation is a fault, preserving its original exception.
                start.Fail(exception);
            }
        }

        async Task AwaitConsumerStartAsync(IndexView view, WatchRequest request, ConsumerStart start,
            CancellationToken cancellationToken)
        {
            CancellationTokenSource? wait = null;
            var released = false;
            try
            {
                wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, view.DisposalToken);
                await AwaitQueuedAsync(start.Task, wait.Token).ConfigureAwait(false);
                wait.Token.ThrowIfCancellationRequested();
                lock (StateLock)
                {
                    request.PendingStarts--;
                    released = true;
                    // A sibling's request can carry the shared start to readiness after this one was stopped.
                    if (!_requests.TryGetValue(view, out var current) || !ReferenceEquals(current, request))
                    {
                        throw new OperationCanceledException("The watch request was withdrawn while it was starting.");
                    }

                    request.RetainedStart = start;
                }
            }
            catch (OperationCanceledException) when (wait is { IsCancellationRequested: true } && !IsClosing)
            {
                released = true;
                await WithdrawViewForDisposalAsync(view, request, start).ConfigureAwait(false);
                throw;
            }
            finally
            {
                if (!released)
                {
                    lock (StateLock)
                    {
                        request.PendingStarts--;
                        if (!IsClosing && wait is { IsCancellationRequested: false } &&
                            _requests.TryGetValue(view, out var current) && ReferenceEquals(current, request))
                        {
                            request.RetainedStart = start;
                        }
                    }
                }

                wait?.Dispose();
            }
        }

        async Task StartConsumerWatchingAsync(ConsumerStart start, CancellationToken cancellationToken)
        {
            await LifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await StartWatchingWithGateHeldAsync(restart: false, recovery: null, cancellationToken, start)
                    .ConfigureAwait(false);
            }
            finally
            {
                LifecycleGate.Release();
                lock (StateLock)
                {
                    DetachConsumerStartLocked(start);
                }
            }
        }

        async Task StartWatchingWithGateHeldAsync(bool restart, RecoveryTicket? recovery,
            CancellationToken cancellationToken, ConsumerStart? consumerStart = null)
        {
            ThrowIfClosing(cancellationToken);
            var source = WatchSourceOrNull ?? throw new InvalidOperationException(
                MftIndexSource.FormatUnavailable(Volume, MftIndexSource.NoWatchReason));

            (RootBlock ArmedBlock, Task? PreviousDrain)? preparation;
            try
            {
                preparation = PrepareStart(restart, recovery, consumerStart);
            }
            finally
            {
                RaiseWatchStateChanged();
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
                await AwaitQueuedAsync(previousDrain, cancellationToken).ConfigureAwait(false);
            }

            if (restart && Hooks.RestartBeforeRegistration is { } beforeRegistration)
            {
                await beforeRegistration().ConfigureAwait(false);
            }

            var registration = RegisterStartingInstance(armedBlock, restart, recovery, consumerStart);
            RaiseWatchStateChanged();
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
            lock (StateLock)
            {
                if (!restart && !IsCurrentConsumerStartLocked(consumerStart))
                {
                    throw new OperationCanceledException("The watch request was withdrawn before registration.");
                }

                try
                {
                    if (restart && !IsRestartStillRequestedLocked(recovery))
                    {
                        return null;
                    }

                    if (recovery is null && (Recovery is not null || _absentRecovery is not null))
                    {
                        ClearRecoveryLocked();
                    }

                    if (FindWatchableRootBlockLocked() is not { } armedBlock)
                    {
                        var noBlockFailure = StartWithoutWatchableBlockFailure();
                        if (restart)
                        {
                            WithdrawRestartedWatchLocked(noBlockFailure);
                        }

                        throw noBlockFailure;
                    }

                    if (HasUnresumableCheckpointLocked)
                    {
                        var refusal = UnresumableCheckpointFailure(armedBlock);
                        RecordRefusedStartLocked(refusal);
                        throw refusal;
                    }

                    if (Current is { IsHealthyRunning: true })
                    {
                        DetachConsumerStartLocked(consumerStart);
                        return null;
                    }

                    var previousDrain = Current is { IsFaulted: true } faulted
                        ? faulted.Drained
                        : _retiring?.Drained;
                    return (armedBlock, previousDrain);
                }
                finally
                {
                    // Clearing a recovery and every refusal above change the root's state.
                    NoteWatchStateLocked();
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
            RaiseWatchStateChanged();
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
            lock (StateLock)
            {
                ThrowIfClosing(CancellationToken.None);
                if (!restart && !IsCurrentConsumerStartLocked(consumerStart))
                {
                    throw new OperationCanceledException("The watch request was withdrawn before registration.");
                }
                if (restart && !IsRestartStillRequestedLocked(recovery))
                {
                    return null;
                }

                // Its pump has ended and its teardown was awaited, so a faulted instance goes
                // straight to drained. A manual rescan keeps its fault until the start settles.
                if (Current is { IsFaulted: true })
                {
                    _ = RetireCurrentLocked();
                }

                if (!restart)
                {
                    foreach (var view in _views)
                    {
                        view.OutstandingFault = null;
                    }
                }

                var currentRecovery = recovery is not null && ReferenceEquals(Recovery, recovery) ? recovery : null;
                var instance = new WatchInstance(Root, _nextGeneration++, armedBlock,
                    TakeRestartPendingWaiterLocked(), ClosingToken)
                {
                    RecoveredFault = currentRecovery?.FailedInstance.Fault
                };
                Current = instance;
                _refusedStartFault = null;
                _recoveryPhase = currentRecovery is not null
                    ? RecoveryState.RecoveredAwaitingCatchUp
                    : RecoveryState.None;
                _watchFailureMessage = null;
                NoteWatchStateLocked();
                return new RegisteredWatchStart(instance, BuildWatchTarget(armedBlock), consumerStart);
            }
        }

        bool IsRestartStillRequestedLocked(RecoveryTicket? recovery) =>
            AnyRequestLocked && (recovery is null || ReferenceEquals(Recovery, recovery));

        void AbandonFailedStart(WatchInstance instance, Exception exception,
            RecoveryTicket? recovery, CancellationToken cancellationToken)
        {
            lock (StateLock)
            {
                if (ReferenceEquals(Current, instance))
                {
                    Current = null;
                    WatchFault? cause = null;
                    if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    {
                        instance.CatchUp.Cancel();
                    }
                    else
                    {
                        _refusedStartFault = exception;
                        instance.CatchUp.Fault(exception);
                        _watchFailureMessage = exception.Message;
                        // A stop, a consumer start or disposal that cleared the recovery's ticket also
                        // retired this instance, so a recovery restart still current is still ticketed.
                        if (recovery is not null)
                        {
                            cause = new WatchFault(WatchFaultKind.Recovery, Volume, exception);
                        }
                    }

                    NoteWatchStateLocked(cause);
                }
            }

            RaiseWatchStateChanged();
            CompleteInstanceDrain(instance);
        }

        bool TryPublishHandle(RegisteredWatchStart registration, IIndexVolumeWatch handle)
        {
            var instance = registration.Instance;
            lock (StateLock)
            {
                if (!ReferenceEquals(Current, instance) || instance.State != WatchInstanceState.Starting)
                {
                    return false;
                }

                instance.State = WatchInstanceState.Running;
                DetachConsumerStartLocked(registration.ConsumerStart);
                NoteWatchStateLocked();

                // Queued rather than run inline, so no source code runs while this lock is held. The
                // pump's own exit path completes the instance's drain, which is what every waiter
                // observes, so the task itself is not kept, and why the pump must start even after
                // disposal has begun: no disposal token is passed.
                _ = Task.Run(() => PumpAsync(instance, handle), CancellationToken.None);
                return true;
            }
        }
    }
}
