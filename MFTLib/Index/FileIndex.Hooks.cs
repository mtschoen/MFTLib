namespace MFTLib.Index;

public sealed partial class FileIndex
{
    /// <summary>
    ///     Internal per-index hook container for test substitutions.
    /// </summary>
    internal IndexHooks Hooks { get; }

    /// <summary>
    ///     Per-instance test seams for <see cref="FileIndex" />.
    ///     Gate and recovery observation/control methods remain directly on <see cref="FileIndex" />:
    ///     <see cref="WaitForRootWriteGateForTest" />, <see cref="ReleaseRootWriteGateForTest" />,
    ///     <see cref="AreRootGatesFreeForTest" /> and <see cref="TryGetRecoveryCompletionForTest" />.
    /// </summary>
    internal sealed class IndexHooks
    {
        /// <summary>
        ///     Lists cache files for the stale ".retired-*" and ".growing-*" sweep; owner lock held, no state/write gate.
        ///     A hold must not wait for an operation needing the same ownership/lifecycle gate. Null lists the index's
        ///     block store.
        /// </summary>
        internal Func<string, string, IEnumerable<string>>? EnumerateCacheFiles { get; init; }

        /// <summary>
        ///     Invoked by the <see cref="Status" /> getter before state-lock acquisition; no lifecycle/write/state lock held.
        ///     The caller can hold an outer lock, so a hold must not wait on one.
        /// </summary>
        internal Action? RootsReadBeforeLock { get; set; }

        /// <summary>
        ///     Invoked after the counted borrow and state-lock release, before the first row is read.
        ///     Must not throw or wait for full disposal while holding the borrow.
        /// </summary>
        internal Action? ReaderAdmitted { get; set; }

        /// <summary>
        ///     Invoked with all lifecycle gates held, before any write gate or state lock; must not throw.
        ///     Cannot wait for an operation requiring those lifecycle gates.
        /// </summary>
        internal Action? LifecycleGatesTakenForDisposal { get; set; }

        /// <summary>
        ///     Invoked after the disposed flag is set and the state lock released, before the disposal token is cancelled.
        ///     Must not throw or recursively wait for disposal.
        /// </summary>
        internal Action? DisposedFlagSet { get; set; }

        /// <summary>
        ///     Invoked on every actual publish attempt of the scan these hooks belong to (a warm adoption, each
        ///     cold-open attempt, a rescan, a recovery), including one that never commits, with own lifecycle and
        ///     write gates held, before state lock and cancellation checkpoint. The scan keeps its creator's hooks,
        ///     so an assignment on the creating index also sees a later sibling's resettle of a blockless scan;
        ///     an attach to an existing block never invokes it. Must not wait for own write/lifecycle gate.
        /// </summary>
        internal Action? PublishInsideWriteGate { get; set; }

        /// <summary>
        ///     Invoked before lifecycle acquisition, no gates or state lock; awaited with the recovery token.
        ///     May park asynchronously, honoring cancellation.
        /// </summary>
        internal Func<CancellationToken, Task>? RecoveryBeforeLifecycleGate { get; set; }

        /// <summary>Awaited with the closing token before a consumer start takes the lifecycle gate, with no gates or state lock held.</summary>
        internal Func<CancellationToken, Task>? ConsumerStartBeforeLifecycleGate { get; set; }

        /// <summary>Invoked after recovery yields the lifecycle gate, with no gates or state lock held.</summary>
        internal Action? RecoveryYieldedToConsumerStart { get; set; }

        /// <summary>
        ///     Wraps ticket completion after lifecycle release, outside the state lock; must complete once.
        ///     Must not throw or wait for disposal, which waits for this ticket.
        /// </summary>
        internal Action<Action>? RecoveryCompletionWrapper { get; set; }

        /// <summary>
        ///     Invoked with the lifecycle gate held, no write/state lock, before disposed/request state is read.
        ///     Must not await disposal/start/rescan that needs the held lifecycle gate.
        /// </summary>
        internal Action? BeforeRestartDecision { get; set; }

        /// <summary>
        ///     Invoked with the lifecycle gate held, after requested=true is read, before revalidation.
        ///     Same waiting restriction as <see cref="BeforeRestartDecision" />.
        /// </summary>
        internal Action? RestartRequested { get; set; }

        /// <summary>
        ///     Invoked on restart with the lifecycle gate held, after predecessor drain, before registration takes the state lock.
        ///     Must not wait for operations needing that lifecycle gate.
        /// </summary>
        internal Func<Task>? RestartBeforeRegistration { get; set; }

        /// <summary>
        ///     Invoked on pump entry to apply, after validation, before write-gate acquisition; no gate or state lock held.
        ///     Must not wait for a stop that drains the pump.
        /// </summary>
        internal Action? ApplyJournalEntriesEntered { get; set; }

        /// <summary>
        ///     Invoked when a watch event delivery finds another thread delivering the same root, after its failed
        ///     delivery-lock attempt and before it waits for that lock; no write gate or state lock is held, though
        ///     the lifecycle gate may be held (for example, during an admitted rescan).
        ///     Must not wait for the delivery it is about to queue behind or for an operation needing the lifecycle gate.
        /// </summary>
        internal Action? WatchChangeDeliveryContended { get; set; }

        /// <summary>
        ///     Invoked with own write gate held, state lock released, no lifecycle gate acquired by apply.
        ///     Cannot wait for own publication or disposal.
        /// </summary>
        internal Action? ApplyJournalEntriesInsideWriteGate { get; set; }

        /// <summary>
        ///     Wraps the Settle action in <see cref="VolumeScan.RecordPumpFault" />; pump holds no gate or state lock at entry.
        ///     Cannot wait for pump drainage or full stop completion.
        /// </summary>
        internal Action<Action>? PumpFaultSettlementWrapper { get; set; }

        /// <summary>
        ///     Invoked after apply released the write gate, before <see cref="VolumeScan.DeliverChanges" />; no lifecycle/write/state lock.
        ///     Cannot await a rescan that drains this same pump.
        /// </summary>
        internal Action? BeforeWatchChanged { get; set; }

        /// <summary>
        ///     Invoked by a watch pump twice for each item it handles: once the item's outcome is recorded (changes
        ///     applied to the block, the caught-up marker, or a fault and any recovery it queued settled into
        ///     <see cref="Status" />) and before its notifications are delivered, and again once they are delivered.
        ///     No lifecycle/write/state lock held. Must not wait for the pump or for a delivery it makes.
        /// </summary>
        internal Action? WatchPumpStep { get; set; }

        /// <summary>
        ///     Invoked at each step of a watch growth. Every step but <see cref="WatchGrowthStep.Flushed" /> runs with the
        ///     root's write gate held and no state lock; <see cref="WatchGrowthStep.Flushed" /> runs on the background
        ///     flush with no gate held. The token is the growth's: the pump's stop token linked with the scan's closing
        ///     token, so a hold can wait for a stop or a disposal to reach the growth; a hold cannot wait for either to
        ///     finish, which needs the growth to return.
        /// </summary>
        internal Action<WatchGrowthStep, CancellationToken>? WatchGrowthStepReached { get; set; }
    }
}
