namespace MFTLib.Index;

internal sealed partial class ScanBlock
{
    /// <summary>
    ///     Applies entries to the volume's current block under its write gate. A record the block cannot store
    ///     stops the apply there; when a larger block can hold it the block grows (docs/watch-lifetime.md,
    ///     "Growth") and the apply resumes at that record on the replacement, with the same root block. A record
    ///     no growth can store is flagged and skipped. A cancelled <paramref name="cancellationToken" /> ends the
    ///     wait for the gate; once the gate is held the batch applies in full, except that a stop or disposal
    ///     during a growth ends it at the refused record, whose cursor the block then holds. While a scan
    ///     produces this root's replacement a growth parks instead: the changes applied so far go to
    ///     <paramref name="deliverBeforePark" /> with no gate or lock held, the apply waits for the scan to
    ///     publish or give up, and then resumes only if the same watch still runs over the same lineage.
    /// </summary>
    /// <param name="journalBatch">The records to apply, their file names and the cursor after them.</param>
    /// <param name="isStillRunning">
    ///     Whether the watch the batch was read from still runs, asked each time the write gate is taken and without
    ///     <see cref="ScanContext.StateLock" /> held; null for a direct apply, which has no watch.
    /// </param>
    /// <param name="deliverBeforePark">Receives the changes applied so far when the apply parks.</param>
    /// <param name="cancellationToken">Ends the wait for the gate, a park or a growth.</param>
    /// <returns>
    ///     The changes applied after the last park, routed to their views, and the batch's first skipped record,
    ///     which a pump reports as <c>CapacityExhausted</c> once per lineage.
    /// </returns>
    internal async Task<JournalApplication> ApplyBatchAsync(JournalBatch journalBatch, Func<bool>? isStillRunning,
        Action<IReadOnlyList<RoutedChanges>> deliverBeforePark, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Context.IsClosing, typeof(FileIndex));
        var entries = journalBatch.Entries;

        if (isStillRunning is not null)
        {
            Context.Hooks.ApplyJournalEntriesEntered?.Invoke();
        }

        var batch = new BatchApplication(journalBatch);
        MappedBlock? lineage = null;
        while (true)
        {
            await Context.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            Task? park;
            IReadOnlyList<RoutedChanges> routed;
            try
            {
                if (isStillRunning is not null && !isStillRunning())
                {
                    return JournalApplication.Nothing;
                }

                ObjectDisposedException.ThrowIf(Context.IsClosing, typeof(FileIndex));
                RootBlock rootBlock;
                lock (Context.StateLock)
                {
                    rootBlock = CurrentLocked ?? throw new InvalidOperationException(
                        $"Volume {Context.Root} is offline and has no block to apply journal entries to.");
                }

                // A parked batch resumes only on the lineage it parked on: a published rescan replays from its own cursor.
                if (lineage is not null && !ReferenceEquals(lineage, rootBlock.Mapped))
                {
                    return JournalApplication.Nothing;
                }

                lineage = rootBlock.Mapped;
                if (rootBlock.ProducerKind != ProducerKind.Mft)
                {
                    throw new InvalidOperationException(
                        $"Volume {Context.Root} was indexed by a walk producer and does not support journal mutation.");
                }

                Context.Hooks.ApplyJournalEntriesInsideWriteGate?.Invoke();
                var changes = ApplyUntilParked(rootBlock, batch, cancellationToken, out park);
                // Still under the write gate: a directory view follows its directory through renames, deletions and
                // re-creations by rechecking its binding once per applied batch.
                foreach (var view in Context.ViewsSnapshot())
                {
                    if (view.Block is { } bound)
                    {
                        bound.View.RefreshAfterBatch(bound, entries);
                    }
                }

                routed = RouteLocked(changes);
            }
            finally
            {
                Context.WriteGate.Release();
                lineage?.ReportRetiredMemory();
            }

            if (park is null)
            {
                return new JournalApplication(routed, batch.FirstSkip);
            }

            deliverBeforePark(routed);
            await park.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     What one journal batch's application hands back: its routed changes and the batch's first skipped
    ///     record, if any. A batch that ends because its watch or lineage was replaced hands back nothing: the
    ///     replacement replays its records.
    /// </summary>
    internal readonly record struct JournalApplication(IReadOnlyList<RoutedChanges> Routed, CapacityExhaustion? FirstSkip)
    {
        public static JournalApplication Nothing { get; } = new([], null);
    }

    /// <summary>A record skipped because no growth could store it: the lineage it was skipped on and why.</summary>
    internal sealed record CapacityExhaustion(MappedBlock Lineage, Exception Cause);
}
