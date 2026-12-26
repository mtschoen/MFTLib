using System.ComponentModel;

namespace MFTLib.Index;

public sealed partial class FileIndex
{
    /// <summary>The points of a watch growth a test can hold, or take a snapshot of the cache directory at.</summary>
    internal enum WatchGrowthStep
    {
        /// <summary>The empty replacement exists; nothing is copied yet.</summary>
        ReplacementCreated,

        /// <summary>The replacement holds the copy, and is complete unless it is still to be flushed; the canonical file is still the published block.</summary>
        Copied,

        /// <summary>Between the two renames of a canonical growth: no file holds the canonical name.</summary>
        RenamedAside,

        /// <summary>The replacement holds the canonical name, still incomplete on disk, or is complete in its private file; not published yet.</summary>
        RenamedIntoPlace,

        /// <summary>Every view reads the replacement, and the diagnostics line has been sent.</summary>
        Published,

        /// <summary>The background task is done: a canonical replacement is written out and then marked complete, or the flush failed and it stays incomplete.</summary>
        Flushed
    }

    internal sealed partial class VolumeScan
    {
        Task _lastGrowthFlush = Task.CompletedTask;

        /// <summary>The background flush of the latest canonical growth, for a test to wait on.</summary>
        internal Task LastGrowthFlush => Volatile.Read(ref _lastGrowthFlush);

        /// <summary>
        ///     Steps 2 to 4 and 6 of a watch growth (docs/watch-lifetime.md, "Growth"): copies the published block of
        ///     <paramref name="rootBlock" /> into a replacement planned for <paramref name="refusal" />, renames it into
        ///     the canonical slot when this index owns it, publishes it as the lineage's current mapping, and flushes it
        ///     in the background. The complete flag of a flushed replacement stays clear until that flush ends, so a power
        ///     loss or a kill before then leaves a canonical file the next open rejects. A compacting copy stores only the referenced names; nothing outside the block holds a
        ///     name identifier, so no reader observes the renumbering. The caller holds <see cref="WriteGate" />, not <see cref="StateLock" />, and found no
        ///     production marker. Until the renames begin, cancellation deletes the replacement and leaves the old
        ///     block published at the refused record's cursor; after them only disposal stops the growth.
        /// </summary>
        /// <param name="rootBlock">The root block the batch applies to; its lineage keeps its identity.</param>
        /// <param name="plan">The replacement's capacities and whether the copy compacts names, from <see cref="WatchGrowthPlan.Plan" />.</param>
        /// <param name="references">
        ///     The names the published block's rows reference, counted under the same write gate; its block is the copy
        ///     source, read once by the caller for the count, the plan and the copy.
        /// </param>
        /// <param name="refusal">The refusal the growth remedies, for the diagnostics line.</param>
        /// <param name="entry">The refused record, for the diagnostics line.</param>
        /// <param name="cancellationToken">The pump's stop token; the index's closing token is observed with it.</param>
        /// <exception cref="OperationCanceledException">Stopped or closing; the old block stays published.</exception>
        /// <exception cref="IOException">The replacement could not be created, written or renamed.</exception>
        /// <exception cref="UnauthorizedAccessException">The replacement could not be created or renamed.</exception>
        void GrowPublishedBlock(RootBlock rootBlock, PlannedGrowth plan, NameReferences references,
            JournalRefusal refusal, UsnJournalEntry entry, CancellationToken cancellationToken)
        {
            var source = references.Block;
            var capacities = plan.Capacities;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ClosingToken);
            var canonicalPath = _cacheSlot.OwnsCanonicalFileOf(source) ? _cacheSlot.CanonicalBlockPath() : null;
            var replacementPath = canonicalPath is null
                ? _cacheSlot.ComputeScanTarget(ownsCanonicalSlot: false).Path
                : $"{canonicalPath}.growing-{Guid.NewGuid():N}";
            // aislop-ignore-next-line dotnet/IDISP001 -- ownership moves to the lineage when the growth publishes it; every other exit disposes it
            var replacement = CreateGrowthReplacement(source, replacementPath, canonicalPath is null, capacities);
            var renamed = false;
            try
            {
                Hooks.WatchGrowthStepReached?.Invoke(WatchGrowthStep.ReplacementCreated, cancellation.Token);
                if (plan.CompactsNames)
                {
                    BlockCopier.CopyCompacting(source, replacement, references, cancellation.Token);
                }
                else
                {
                    BlockCopier.Copy(source, replacement, buildPostings: true, cancellation.Token);
                }

                if (!replacement.FlushesOnCompletion)
                {
                    replacement.SetFlags(BlockFlags.Complete);
                }

                Hooks.WatchGrowthStepReached?.Invoke(WatchGrowthStep.Copied, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (canonicalPath is not null)
                {
                    RenameGrownBlockIntoPlace(rootBlock, replacement, replacementPath, canonicalPath, cancellation.Token);
                    renamed = true;
                }

                Hooks.WatchGrowthStepReached?.Invoke(WatchGrowthStep.RenamedIntoPlace, cancellation.Token);
                PublishGrownBlock(rootBlock, replacement);
            }
            catch
            {
                // A renamed replacement already holds the canonical name at the refused record's cursor, the same rows as
                // the published block, so it is completed for the next open and only its mapping goes; an unrenamed
                // canonical replacement is deleted here.
                if (renamed && replacement.FlushesOnCompletion)
                {
                    FlushAndCompleteGrownBlock(replacement);
                }

                replacement.Dispose();
                if (canonicalPath is not null && !renamed)
                {
                    _cacheSlot.TryDeleteBestEffort(replacementPath, "discarding the replacement of a watch growth that did not finish");
                }

                throw;
            }

            ReportGrowth(rootBlock, refusal, entry, capacities, plan.CompactsNames ? references.Usage : null);
            Hooks.WatchGrowthStepReached?.Invoke(WatchGrowthStep.Published, cancellation.Token);
            // The access is taken here, under the write gate that disposal waits for, and not in the task: a disposal
            // that began before the task ran would otherwise unmap the replacement without ever completing it.
            if (replacement.FlushesOnCompletion && replacement.TryTakeAccess())
            {
                // The write gate is still held, so the current mapping is the one just published.
                var grown = rootBlock.Mapped.Current;
                Volatile.Write(ref _lastGrowthFlush, Task.Run(() => FlushGrownBlock(grown), CancellationToken.None));
            }
        }

        BlockFile CreateGrowthReplacement(BlockFile source, string path, bool deleteOnClose, BlockCapacities capacities)
        {
            var replacement = BlockFile.Create(new BlockFileCreateOptions
            {
                Path = path,
                Root = BlockRoot,
                VolumeSerial = source.Header.VolumeSerial,
                ProducerKind = source.Header.ProducerKind,
                Store = Store,
                RootRow = source.Header.RootRow,
                SlotCapacity = capacities.SlotCapacity,
                NameEntryCapacity = capacities.NameEntryCapacity,
                NamePoolCapacity = capacities.NamePoolCapacity,
                DeltaCapacity = capacities.DeltaCapacity,
                DeleteOnClose = deleteOnClose,
                Diagnostics = Diagnostics,
                CacheTag = source.Header.CacheTag,
                ScanShape = source.Header.ScanShape
            });
            replacement.Diagnostics = Diagnostics;
            return replacement;
        }

        /// <summary>
        ///     Step 3: renames the canonical file aside, then renames the replacement to the canonical name, and only
        ///     then schedules the renamed-aside file's deletion on the published mapping's release. Two renames, because
        ///     Windows refuses to move a file over a canonical file that is still mapped
        ///     (<c>BlockFileAtomicReplaceTests</c>). A failed second rename attempts to put the old file back before
        ///     anything is scheduled, so its restore has no deletion to cancel. The published block stays mapped either way;
        ///     if a restore that fails with an I/O or access error leaves the canonical file missing, the next open follows its cache mode.
        /// </summary>
        void RenameGrownBlockIntoPlace(RootBlock rootBlock, BlockFile replacement, string replacementPath,
            string canonicalPath, CancellationToken cancellationToken)
        {
            var retiredPath = $"{canonicalPath}.retired-{Guid.NewGuid():N}";
            Store.Move(canonicalPath, retiredPath);
            try
            {
                Hooks.WatchGrowthStepReached?.Invoke(WatchGrowthStep.RenamedAside, cancellationToken);
                Store.Move(replacementPath, canonicalPath);
            }
            catch
            {
                TryRestoreRenamedAside(retiredPath, canonicalPath);
                throw;
            }

            rootBlock.ReleaseState.ScheduleDeleteAt(retiredPath, Diagnostics);
            replacement.AdoptRenamedPath(canonicalPath);
        }

        void TryRestoreRenamedAside(string retiredPath, string canonicalPath)
        {
            try
            {
                Store.Move(retiredPath, canonicalPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Restoring is best effort and the published block stays mapped either way; if the canonical file is
                // missing, the next open follows its cache mode, and its sweep removes the renamed-aside sibling.
            }
        }

        /// <summary>
        ///     Step 4: moves every view onto the replacement in one volatile store. Under <see cref="StateLock" />, so a
        ///     disposal that has begun closing refuses it and the old block stays published.
        /// </summary>
        void PublishGrownBlock(RootBlock rootBlock, BlockFile replacement)
        {
            lock (StateLock)
            {
                ThrowIfClosing(CancellationToken.None);
                rootBlock.Mapped.Replace(replacement);
            }
        }

        void ReportGrowth(RootBlock rootBlock, JournalRefusal refusal, UsnJournalEntry entry, BlockCapacities capacities,
            NameUsage? compacted)
        {
            var refused = FormattableString.Invariant(
                $"the journal record at USN {entry.Usn} (record {entry.RecordNumber}) was refused by the {refusal.Reason} region");
            if (compacted is { } names)
            {
                refused += FormattableString.Invariant(
                    $"; names compacted from {names.StoredEntries} to {names.ReferencedEntries} and pool bytes from {names.StoredPoolBytes} to {names.CompactedPoolBytes}");
            }

            var grown = FormattableString.Invariant(
                $"{capacities.SlotCapacity} slots, {capacities.NameEntryCapacity} name entries, {capacities.NamePoolCapacity} name-pool bytes and {capacities.DeltaCapacity} delta entries");
            var retained = FormattableString.Invariant($"{rootBlock.Mapped.RetiredBytes}");
            DiagnosticsReport.Send(Diagnostics,
                $"Grew block file '{rootBlock.Block.Path}': {refused}; the watch continues with {grown}. " +
                $"Retired mappings hold {retained} bytes until their last readers finish and a garbage collection releases them.");
        }

        /// <summary>
        ///     Step 6: writes a canonical replacement's pages out and then marks it complete, off the pump, under the access
        ///     its caller took, which it returns. Until it ends the canonical file is incomplete, so a process killed or a
        ///     machine that loses power before then costs the next open a scan. It holds the
        ///     mapping to the end, so a later growth that retires it leaves its release to a collection after the flush
        ///     instead of a finalizer that waits for the flush's access scope.
        /// </summary>
        void FlushGrownBlock(BlockMapping grown)
        {
            try
            {
                FlushAndCompleteGrownBlock(grown.Block);
            }
            finally
            {
                grown.Block.ReturnAccess();
                GC.KeepAlive(grown);
                Hooks.WatchGrowthStepReached?.Invoke(WatchGrowthStep.Flushed, CancellationToken.None);
            }
        }

        /// <summary>
        ///     Writes a canonical replacement out and marks it complete. A failed flush is reported, never thrown; the
        ///     published block stays usable, and its file is rejected by the next open.
        /// </summary>
        void FlushAndCompleteGrownBlock(BlockFile replacement)
        {
            try
            {
                replacement.FlushThenMarkComplete(null);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
            {
                DiagnosticsReport.Send(Diagnostics,
                    $"Could not flush grown block file '{replacement.Path}': {exception.Message} The next open may reject the file and scan again.");
            }
        }
    }
}
