namespace MFTLib.Index;

public sealed partial class FileIndex
{
    /// <summary>
    ///     What one settle or scan attempt of a root ended with, held locally until
    ///     the volume scan records it: a produced block, a failure, or an
    ///     offline root. A closed value: its factories are the only way to make one, so a published outcome always
    ///     carries its block and facts, a failed one its failure, and an offline one nothing.
    /// </summary>
    internal sealed class ScanOutcome
    {
        ScanOutcome(ProducedBlock? produced, ScanFailure? failure, Exception? cause,
            JournalCheckpointLoss? checkpointLoss)
        {
            Produced = produced;
            Failure = failure;
            Cause = cause;
            CheckpointLoss = checkpointLoss;
        }

        /// <summary>A root missing at open, before any selection.</summary>
        public static ScanOutcome Offline { get; } = new(null, null, null, null);

        /// <summary>A produced block, its facts, and what its catch-up proved.</summary>
        /// <param name="block">The block, owned by the attempt until the publish step takes it.</param>
        /// <param name="facts">What status reports about the block that its header does not hold.</param>
        /// <param name="catchUpLoss">The scan's lost catch-up, as the producer's journal proved it.</param>
        public static ScanOutcome Published(BlockFile block, PublishedBlockFacts facts,
            JournalCheckpointLoss? catchUpLoss = null)
        {
            ArgumentNullException.ThrowIfNull(block);
            return new ScanOutcome(new ProducedBlock(block, facts, catchUpLoss, CacheOnlyUnresumable: false), null, null,
                null);
        }

        /// <summary>
        ///     A settle or scan attempt that produced no block: the failure status reports, and the producer's
        ///     exception when it threw.
        /// </summary>
        /// <param name="kind">The classification status reports.</param>
        /// <param name="message">Why: a producer error, a missing-source sentence, or a cache-only refusal.</param>
        /// <param name="mftUnavailable">Why the MFT could not serve the root; kept only for that kind.</param>
        /// <param name="cause">The producer's exception, which a rescan wraps as its inner cause.</param>
        public static ScanOutcome Failed(RootFailureKind kind, string message,
            MftUnavailableReason? mftUnavailable = null, Exception? cause = null)
        {
            ArgumentNullException.ThrowIfNull(message);
            var reason = kind == RootFailureKind.MftUnavailable ? mftUnavailable : null;
            return new ScanOutcome(null, new ScanFailure(new RootFailure(kind, message), reason), cause, null);
        }

        /// <summary>
        ///     This outcome carrying <paramref name="report" />, the loss an open's cached block raised, which the
        ///     recorder makes the root's report; with none, the outcome is returned as it is and the root keeps
        ///     the report it has.
        /// </summary>
        public ScanOutcome WithCheckpointLoss(JournalCheckpointLoss? report) =>
            report is null ? this : new ScanOutcome(Produced, Failure, Cause, report);

        /// <summary>The published outcome's block and what it proved; null for a failed or offline one.</summary>
        public ProducedBlock? Produced { get; }

        /// <summary>The published outcome's block, owned by the attempt until it publishes.</summary>
        public BlockFile? Block => Produced?.Block;

        /// <summary>The failed outcome's failure; null for a published or offline one.</summary>
        public ScanFailure? Failure { get; }

        /// <summary>The failed outcome's producer exception, when there was one. Never stored on the root.</summary>
        public Exception? Cause { get; }

        /// <summary>The loss that made the open reject or distrust the root's cached block.</summary>
        public JournalCheckpointLoss? CheckpointLoss { get; }
    }

    /// <summary>A published outcome's payload.</summary>
    /// <param name="Block">The block, whose mapping the attempt closes directly if it never publishes.</param>
    /// <param name="Facts">What status reports about the block that its header does not hold.</param>
    /// <param name="CatchUpLoss">The scan's lost catch-up, which marks the block unresumable.</param>
    /// <param name="CacheOnlyUnresumable">A cache-only open adopted the block despite a lost checkpoint.</param>
    internal sealed record ProducedBlock(
        BlockFile Block,
        PublishedBlockFacts Facts,
        JournalCheckpointLoss? CatchUpLoss,
        bool CacheOnlyUnresumable);

    /// <summary>
    ///     What <see cref="RootStatus.Block" /> reports about a published block that its mapping and header do not
    ///     hold. Stored apart from the root's last scan failure, so a ready root can carry both.
    /// </summary>
    internal readonly record struct PublishedBlockFacts(
        BlockOrigin Origin,
        CacheLocation? CacheLocation,
        uint SkippedRecordCount)
    {
        /// <summary>
        ///     For a <see cref="MFTLib.Index.CacheLocation.PrivateFallback" /> block, why its publication did not
        ///     own the canonical slot, which a cache-only view opening after it reports; null for every other block.
        /// </summary>
        public SlotRefusal? PrivateFallbackRefusal { get; init; }
    }

    /// <summary>Why a root does not own its canonical slot, with the directory's own reason when that is why.</summary>
    internal sealed record SlotRefusal(RootFailureKind Kind, string? DirectoryFailure);

    /// <summary>
    ///     A root's last scan failure, which <see cref="RootStatus.Failure" /> reports, and for
    ///     <see cref="RootFailureKind.MftUnavailable" /> the reason <see cref="RootStatus.MftUnavailable" /> reports.
    /// </summary>
    internal sealed record ScanFailure(RootFailure Failure, MftUnavailableReason? MftUnavailable);
}
