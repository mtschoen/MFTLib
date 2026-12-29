namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        /// <summary>
        ///     Asks the live journal whether a volume whose watch just died is still inside it, and
        ///     returns a <see cref="JournalCheckpointLoss" /> when it is not. The position asked
        ///     about is the root's block header cursor, which is both where
        ///     <see cref="BuildWatchTarget(RootBlock)" /> armed the watch from and where every
        ///     applied batch has since advanced it to, so this is the same question over the same
        ///     numbers that <see cref="CanonicalCacheSlot.RejectUnresumableCheckpoint" /> asks of a cached block at
        ///     open. Running it on every watch fault rather than on a classified subset of them is
        ///     deliberate: the native layer turns a journal error into a message and no error code
        ///     reaches managed code, so the only honest classifier is the journal itself. A fault
        ///     with an unrelated cause finds nothing, because the position is still there, not
        ///     because the exception was inspected.
        /// </summary>
        /// <remarks>
        ///     The journal read runs outside <see cref="StateLock" />, and what it answers is a
        ///     point-in-time fact about a journal that keeps moving, which is all it claims to be.
        ///     It runs before the fault is settled, so the fault's one event is noted with the loss already
        ///     recorded, whichever thread delivers it. The settlement records the loss only while
        ///     <paramref name="instance" /> is still the root's current watch and the block it was armed from is still this root's block, so a rescan
        ///     that swapped the block in the meantime, and cleared the reports that explained the old
        ///     one with it, is not undone by this, and neither is a newer watch.
        ///     <para>
        ///         What this deliberately does not do is clear a report it did not produce. A root
        ///         can already carry one from <see cref="JournalCheckpointLossDetection.RootOpening" />,
        ///         which explains why this session cold-scanned and which an unrelated fault does
        ///         not falsify. A loss found here replaces it, as the newer fact about the same
        ///         root; anything else leaves it alone, and
        ///         <see cref="JournalCheckpointLoss.DetectedDuring" /> is what keeps the two
        ///         distinguishable to a <see cref="WatchChanged" /> handler.
        ///     </para>
        /// </remarks>
        JournalCheckpointLoss? FindCheckpointLossOfEndedWatch(WatchInstance instance)
        {
            UsnJournalCursor cursor;
            lock (StateLock)
            {
                if (!IsCurrentWatchOverItsBlockLocked(instance))
                {
                    return null;
                }

                cursor = instance.ArmedBlock.Block.Header.JournalCursor;
            }

            return JournalCheckpointCheck.Check(Volume, cursor, JournalCheckpointLossDetection.LiveWatch);
        }

        /// <summary>
        ///     The scoping rule's check: <paramref name="instance" /> is still its root's current
        ///     watch and the block it was armed from is still the root's published block. The caller
        ///     holds <see cref="StateLock" />.
        /// </summary>
        bool IsCurrentWatchOverItsBlockLocked(WatchInstance instance) =>
            ReferenceEquals(Current, instance) &&
            ReferenceEquals(FindWatchableRootBlockLocked(), instance.ArmedBlock);

        /// <summary>
        ///     This volume's MFT-backed block, or null when it has none. The caller holds
        ///     <see cref="StateLock" /> and compares the instance, not the ordinal, so a block a
        ///     rescan replaced is recognizable as a different one.
        /// </summary>
        RootBlock? FindWatchableRootBlockLocked() =>
            Block is { Kind.IsLiveVolume: true } block ? block : null;

        /// <summary>
        ///     The failure of a watch over a volume whose block's journal cursor cannot be resumed: a
        ///     cache-only open adopted the block despite a lost checkpoint, or the scan that produced it
        ///     lost its journal catch-up. Resuming from that cursor would read a position the journal no
        ///     longer holds. Reads the consecutive-loss count and writes nothing. The caller holds
        ///     <see cref="StateLock" />.
        /// </summary>
        JournalCheckpointUnresumableException UnresumableCheckpointFailure(RootBlock rootBlock)
        {
            var because = _consecutiveLostCatchUps > 0
                ? $"{_consecutiveLostCatchUps} scans in a row lost their journal catch-up, so its block's " +
                  "journal cursor could no longer be resumed."
                : "a cache-only open adopted its cached block despite a journal checkpoint that could no longer " +
                  "be resumed.";
            return new JournalCheckpointUnresumableException(
                $"Root {rootBlock.Root} cannot be watched: {because} Call FileIndex.RescanAsync " +
                "for this root before watching it.");
        }

        /// <summary>
        ///     Refuses a consumer start while the block that lost its live checkpoint is still published.
        ///     The caller holds <see cref="StateLock" /> and delivers watch changes after releasing it.
        /// </summary>
        void RefuseProvenLiveWatchLossLocked(bool restart)
        {
            if (!restart && _published is { HasProvenLiveWatchLoss: true })
            {
                var guidance = Recovery is not null || _absentRecovery is not null
                    ? "Let automatic recovery replace the block, or call FileIndex.RescanAsync if a replacement is still needed."
                    : "Call FileIndex.RescanAsync for this root to replace the block before watching it.";
                var failure = new JournalCheckpointUnresumableException(
                    $"Root {Root} cannot be watched: its live-watch checkpoint could no longer be resumed. {guidance}");
                RecordRefusedStartLocked(failure);
                NoteWatchChangeLocked();
                throw failure;
            }
        }

        /// <summary>
        ///     Records a refused start through <see cref="RootWatchStatus.FailureMessage" /> while
        ///     preserving an active automatic recovery's <see cref="WatchState.Recovering" /> state (and
        ///     reporting <see cref="WatchState.Faulted" /> otherwise). Like a start whose source threw, the
        ///     refusal leaves the existing watch request in place and faults any restart-pending wait. A
        ///     rescan whose catch-up holds writes a fresh cursor, which clears the root's unresumable
        ///     checkpoint fact and this refusal, and then starts the requested watch. The caller holds
        ///     <see cref="StateLock" />.
        /// </summary>
        void RecordRefusedStartLocked(InvalidOperationException failure)
        {
            _watchFailureMessage = failure.Message;
            _refusedStartFault = failure;
            FaultRestartPendingWaiterLocked(failure);
        }

        /// <summary>
        ///     The failure of a start over a volume with no MFT-backed block. Writes nothing.
        /// </summary>
        InvalidOperationException StartWithoutWatchableBlockFailure() =>
            new($"Root {Root} has no MFT-backed block, so there is no journal cursor to watch from.");

        /// <summary>
        ///     A restart whose rescan replaced the block with one that cannot be watched withdraws the
        ///     watch request, since the root can no longer be watched at all, and faults any
        ///     restart-pending wait. A faulted watch the rescan retained is superseded with its status,
        ///     so the root reads <see cref="WatchState.NotStarted" /> whether its old watch was healthy
        ///     or faulted. That fault was already raised through <see cref="WatchChanged" />, and no
        ///     stop remains to rethrow it. The caller holds <see cref="StateLock" />.
        /// </summary>
        void WithdrawRestartedWatchLocked(InvalidOperationException failure)
        {
            _requests.Clear();
            _refusedStartFault = null;
            foreach (var view in _views)
            {
                view.OutstandingFault = null;
            }
            FaultRestartPendingWaiterLocked(failure);
            _ = RetireCurrentLocked();

            _watchFailureMessage = null;
        }

        /// <summary>The watch target at the journal cursor persisted in the volume's block header.</summary>
        IndexWatchTarget BuildWatchTarget(RootBlock rootBlock)
            => new(Volume, rootBlock.Block.Header.JournalCursor);
    }
}
