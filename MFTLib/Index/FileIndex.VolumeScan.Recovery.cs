namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        /// <summary>Scans of this volume in a row whose journal catch-up was lost.</summary>
        int _consecutiveLostCatchUps;

        /// <summary>Automatic catch-up retries exhausted; only a successful publication clears it.</summary>
        bool _recoveryStopped;

        /// <summary>
        ///     Set while a scan operation of a watched root retries after a lost catch-up, which is
        ///     what makes the root read <see cref="WatchState.Recovering" />.
        /// </summary>
        bool _retryingLostCatchUp;

        /// <summary>The lost catch-up a retrying scan operation is rescanning for, while it retries.</summary>
        JournalCatchUpLostException? _retriedLostCatchUp;

        /// <summary>
        ///     The completion of every recovery that has been queued and has not ended, including one
        ///     whose ticket a stop, start, or rescan has since cleared. Guarded by
        ///     <see cref="StateLock" />; disposal waits for all of them.
        /// </summary>
        readonly HashSet<Task> _recoveryCompletions = [];

        /// <summary>
        ///     Clears the root's recovery ticket, which a manual rescan, a consumer start, a stop, or
        ///     disposal supersedes, and any recovery that gave up on an absent volume, which an arrival
        ///     would otherwise revive. A recovery already past its revalidation keeps running, and its
        ///     failure is then no longer reported, since the ticket is not the root's any more. The
        ///     caller holds <see cref="StateLock" />.
        /// </summary>
        void ClearRecoveryLocked()
        {
            Recovery?.MarkSuperseded();
            Recovery = null;
            _recoveryPhase = RecoveryState.None;
            _absentRecovery = null;
            ReleaseArrivalSubscriptionLocked();
        }

        /// <summary>
        ///     Stores a recovery ticket for a root whose current instance just faulted with a
        ///     <see cref="WatchFaultKind.Volume" /> or <see cref="WatchFaultKind.Apply" /> fault, which
        ///     makes the root read <see cref="WatchState.Recovering" />, and returns it for
        ///     <see cref="StartRecovery" /> once the fault has been raised. Returns null when the
        ///     instance is no longer the root's current faulted watch, its watch is no longer
        ///     requested, or the index is being disposed.
        /// </summary>
        RecoveryTicket? QueueRecovery(WatchInstance instance, WatchFault fault)
        {
            lock (StateLock)
            {
                return IsRecoveryEligibleLocked(instance, instance.ArmedBlock)
                    ? InstallRecoveryLocked(instance, instance.ArmedBlock, fault)
                    : null;
            }
        }

        /// <summary>
        ///     The eligibility every recovery admission shares: the index is not closing, the watch is still
        ///     requested, <paramref name="instance" /> is still the root's current watch and its catch-up slot
        ///     faulted, and <paramref name="block" /> is still the root's MFT-backed block. The block is the
        ///     caller's: a queue passes the block the instance was armed from, while revalidation and revival pass
        ///     the block the recovery owns, which its own publication retargets. Each caller adds its own guards.
        ///     The caller holds <see cref="StateLock" />.
        /// </summary>
        bool IsRecoveryEligibleLocked(WatchInstance instance, RootBlock block) =>
            !IsClosing && AnyRequestLocked && ReferenceEquals(Current, instance) && instance.IsFaulted &&
            ReferenceEquals(FindWatchableRootBlockLocked(), block);

        /// <summary>
        ///     Installs a fresh ticket for <paramref name="instance" /> over <paramref name="block" />, which makes the
        ///     root read <see cref="WatchState.Recovering" />, counts its completion among those disposal waits for,
        ///     and notes the state with <paramref name="cause" />. The caller starts it once it has released the
        ///     state lock. The caller holds <see cref="StateLock" />.
        /// </summary>
        RecoveryTicket InstallRecoveryLocked(WatchInstance instance, RootBlock block, WatchFault? cause)
        {
            var ticket = new RecoveryTicket(instance, block, ClosingToken);
            Recovery = ticket;
            _recoveryPhase = RecoveryState.Recovering;
            _recoveryCompletions.Add(ticket.Completion);
            NoteWatchStateLocked(cause);
            return ticket;
        }

        /// <summary>Runs the recovery on the thread pool, off the pump that queued it.</summary>
        void StartRecovery(RecoveryTicket ticket)
        {
            // Never the disposal token: the recovery is the only completer of the ticket that
            // disposal awaits, so it must start even after disposal has begun.
            _ = Task.Run(() => RunRecoveryAsync(ticket), CancellationToken.None);
        }

        /// <summary>
        ///     The pauses before each retry of a recovery rescan that failed because its volume is
        ///     absent: about 30 seconds in all, for a volume that is replugged or remounted.
        /// </summary>
        internal static readonly TimeSpan[] RecoveryRetryDelays =
        [
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)
        ];

        /// <summary>
        ///     One recovery: takes the root's lifecycle gate, revalidates the ticket, and runs the
        ///     rescan body with the gate held. A rescan that fails while the volume is absent is
        ///     retried after each of <see cref="RecoveryRetryDelays" />, with the gate released
        ///     during the wait and the root still <see cref="WatchState.Recovering" />; a stop,
        ///     start or rescan, or disposal, ends the wait at once. A rescan that produces no block
        ///     while the volume reads ready is re-attempted at once, once per recovery, without using
        ///     a retry, since a volume that came back after the scan failed reads ready too. A
        ///     recovery that fails any other way, fails that re-attempt with the volume still ready,
        ///     or fails its last retry, while its ticket is still the root's raises
        ///     <see cref="WatchFaultKind.Recovery" /> after releasing the gate, and the root stays
        ///     <see cref="WatchState.Faulted" /> until the consumer rescans or starts it, or, when
        ///     the last retry failed with the volume still absent, until a volume arrival revives it.
        ///     A volume arrival during a pause ends it early once the volume reads ready. Never
        ///     throws, and always completes its ticket.
        /// </summary>
        async Task RunRecoveryAsync(RecoveryTicket ticket)
        {
            Exception? failure = null;
            var gaveUpOnAbsentVolume = false;
            try
            {
                SubscribeToVolumeArrivals();
                if (Hooks.RecoveryBeforeLifecycleGate is { } beforeGate)
                {
                    await beforeGate(ticket.Cancellation.Token).ConfigureAwait(false);
                }

                var retry = 0;
                var reattemptedWhileReady = false;
                while (true)
                {
                    failure = await RecoverOnceAsync(ticket).ConfigureAwait(false);
                    if (failure is null || !ticket.RescanProducerFailed)
                    {
                        break;
                    }

                    if (!IsVolumeAbsent())
                    {
                        // A volume that came back after the scan failed reads ready too, so the
                        // first such failure is re-attempted at once; only a second one stands.
                        if (reattemptedWhileReady)
                        {
                            break;
                        }

                        reattemptedWhileReady = true;
                        continue;
                    }

                    if (retry == RecoveryRetryDelays.Length)
                    {
                        gaveUpOnAbsentVolume = true;
                        break;
                    }

                    if (!await WaitForRecoveryRetryAsync(ticket, RecoveryRetryDelays[retry++]).ConfigureAwait(false))
                    {
                        failure = null;
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (ticket.Cancellation.IsCancellationRequested)
            {
                // Disposal cancelled the recovery before it held the gate; there is nothing to
                // report, since disposal never reports a watch's fault.
                failure = null;
            }
            finally
            {
                EndRecovery(ticket, failure, gaveUpOnAbsentVolume);
            }
        }

        /// <summary>One recovery attempt under the root's lifecycle gate; null when it succeeded or was superseded.</summary>
        async Task<Exception?> RecoverOnceAsync(RecoveryTicket ticket)
        {
            await LifecycleGate.WaitAsync(ticket.Cancellation.Token).ConfigureAwait(false);
            try
            {
                ticket.RescanProducerFailed = false;
                return RevalidateRecovery(ticket)
                    ? await RecoverWithGateHeldAsync(ticket).ConfigureAwait(false)
                    : null;
            }
            finally
            {
                LifecycleGate.Release();
            }
        }

        /// <summary>
        ///     True when the volume under the root reads as not ready now, which is what a rescan
        ///     that produced no block is retried for. Reads the facts the open read; a dump has no
        ///     volume to lose.
        /// </summary>
        bool IsVolumeAbsent() =>
            !Resolved.Kind.IsDump && !RootResolution.ReadVolumeFacts(Options, Root, Resolved.RootDirectory).IsReady;

        /// <summary>
        ///     Waits out one retry pause on the index's clock. A volume arrival probes the volume and
        ///     ends the pause at once when it reads ready; while it still reads not ready the pause
        ///     keeps its original deadline, since an interface can arrive before its drive letter
        ///     mounts. Returns false when disposal or a stop, start or rescan of the root ended the
        ///     recovery first.
        /// </summary>
        async Task<bool> WaitForRecoveryRetryAsync(RecoveryTicket ticket, TimeSpan delay)
        {
            using var timerCancellation = CancellationTokenSource.CreateLinkedTokenSource(ticket.Cancellation.Token);
            var elapsed = Task.Delay(delay, Options.TimeProvider, timerCancellation.Token);
            try
            {
                while (true)
                {
                    var arrival = ticket.WaitForArrivalAsync(timerCancellation.Token);
                    var finished = await Task.WhenAny(elapsed, ticket.Superseded, arrival).ConfigureAwait(false);
                    if (!ReferenceEquals(finished, arrival) || !arrival.IsCompletedSuccessfully)
                    {
                        return ReferenceEquals(finished, elapsed) && elapsed.IsCompletedSuccessfully;
                    }

                    if (!IsVolumeAbsent())
                    {
                        return true;
                    }
                }
            }
            finally
            {
                await timerCancellation.CancelAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        ///     The revalidation a recovery runs once it holds the root's lifecycle gate: the ticket is
        ///     still the root's, its instance is still the root's current faulted watch, the block
        ///     that instance was armed from is still published, the watch is still requested, and the
        ///     index is not being disposed. A recovery that fails any of these ends without scanning.
        /// </summary>
        bool RevalidateRecovery(RecoveryTicket ticket)
        {
            lock (StateLock)
            {
                // The ticket's block is read under the lock on every attempt: the recovery's own publication
                // retargets it.
                return ReferenceEquals(Recovery, ticket) &&
                       IsRecoveryEligibleLocked(ticket.FailedInstance, ticket.FailedBlock);
            }
        }

        /// <summary>
        ///     The rescan body with the gate already held, as a recovery runs it: it keeps the root's
        ///     checkpoint-loss report, re-checks the watch request before each retry of a lost catch-up,
        ///     and restarts the watch only while it is still requested. Returns the failure to report,
        ///     or null when there is none: a success, a cancellation by disposal, or a lost catch-up at
        ///     <see cref="LostCatchUpRecoveryLimit" />, which the scan operation has already raised.
        /// </summary>
        async Task<Exception?> RecoverWithGateHeldAsync(RecoveryTicket ticket)
        {
            try
            {
                await RescanWithGateHeldAsync(ticket, ticket.Cancellation.Token).ConfigureAwait(false);
                return null;
            }
            catch (JournalCatchUpLostException)
            {
                return null;
            }
            catch (Exception) when (ticket.Cancellation.IsCancellationRequested || IsClosing)
            {
                return null;
            }
            catch (Exception failure)
            {
                return failure;
            }
        }

        /// <summary>
        ///     Clears the ticket when it is still the root's, raises <see cref="WatchFaultKind.Recovery" />
        ///     for a failure only in that case, since a superseded recovery's failure describes no watch
        ///     the root still has, then completes the ticket, and only then stops counting it among
        ///     the recoveries disposal waits for. A recovery whose last retry failed with the volume
        ///     still absent is kept for a volume arrival to revive, and an arrival that reached the ticket
        ///     of a recovery whose last rescan produced no block revives it at once, in the same
        ///     state-lock section, so the handoff loses no arrival. A root whose recovery restarted its watch
        ///     keeps <see cref="RecoveryState.RecoveredAwaitingCatchUp" /> until that watch catches up.
        /// </summary>
        void EndRecovery(RecoveryTicket ticket, Exception? failure, bool gaveUpOnAbsentVolume)
        {
            WatchFault? reported = null;
            IndexView[] recipients = [];
            RecoveryTicket? revived = null;
            var arrivalPending = false;
            lock (StateLock)
            {
                if (ReferenceEquals(Recovery, ticket))
                {
                    Recovery = null;
                    if (failure is not null || _recoveryPhase == RecoveryState.Recovering)
                    {
                        _recoveryPhase = RecoveryState.None;
                    }

                    reported = failure is null ? null : new WatchFault(WatchFaultKind.Recovery, Volume, failure);
                    if (reported is not null)
                    {
                        recipients = CaptureFaultLocked(reported);
                        arrivalPending = ticket.RescanProducerFailed && ticket.TryTakeArrival();
                        if (gaveUpOnAbsentVolume || arrivalPending)
                        {
                            _absentRecovery = new AbsentRecovery(ticket.FailedInstance, ticket.FailedBlock);
                        }
                    }
                    NoteWatchStateLocked(reported);
                    if (arrivalPending)
                    {
                        revived = ReviveAbsentRecoveryLocked();
                    }
                }

                ReleaseArrivalSubscriptionLocked();
            }

            try
            {
                RaiseWatchStateChanged();
                if (reported is not null)
                {
                    RaiseWatchFaulted(reported, recipients);
                }
            }
            finally
            {
                if (Hooks.RecoveryCompletionWrapper is { } wrapper)
                {
                    wrapper(ticket.Complete);
                }
                else
                {
                    ticket.Complete();
                }

                lock (StateLock)
                {
                    _recoveryCompletions.Remove(ticket.Completion);
                }

                // Disposal already counts the revived recovery, so it must start whatever was raised.
                if (revived is not null)
                {
                    StartRecovery(revived);
                }
            }
        }
    }
}
