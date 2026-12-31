namespace MFTLib.Index;

/// <summary>
///     Copies the used regions of one mapped block into an empty, larger mapped block with span copies and no
///     managed staging: rows and sequence numbers, link rows with their entries and buckets, name entries, and name-pool bytes. Posting regions are never
///     copied; the caller chooses whether a fresh posting base is built. Each phase is a separate member so a
///     caller that must observe cancellation between phases can compose them. <see cref="Copy(BlockFile, BlockFile, bool, CancellationToken)" /> is verbatim: name
///     identifiers are preserved, so no row changes. <see cref="CopyCompacting" /> stores only the names some row
///     references and renumbers them (<see cref="NameCompaction" />); every row still reads the same name.
/// </summary>
static class BlockCopier
{
    /// <summary>
    ///     Copies <paramref name="source" /> into <paramref name="target" /> as <see cref="Copy(BlockFile, BlockFile, bool, CancellationToken)" /> does, except that
    ///     only the names <paramref name="references" /> marks are stored, renumbered in ascending old-identifier order,
    ///     and each copied row's descriptor word is rewritten to its name's new identifier. The posting base is built
    ///     from the rewritten rows, so its name count is the compacted count. The target is left incomplete. A watch
    ///     growth copies this way; walk growth copies verbatim, because every name a walk interns is referenced.
    /// </summary>
    /// <param name="source">The block to copy from; the caller keeps it unchanged until the copy returns.</param>
    /// <param name="target">An empty block with at least the source's used extents in every region.</param>
    /// <param name="references">The reference count taken of <paramref name="source" /> in its current state.</param>
    /// <param name="cancellationToken">Observed between phases and every 4096 rows of the posting build.</param>
    /// <exception cref="ArgumentException">
    ///     The blocks are the same object, the target is not empty or too small, or <paramref name="references" />
    ///     describes another block or an earlier state of it.
    /// </exception>
    /// <exception cref="InvalidDataException">A referenced name entry or a row's name identifier is corrupt.</exception>
    /// <exception cref="OperationCanceledException">Cancelled; the target is left incomplete for the caller to discard.</exception>
    internal static void CopyCompacting(BlockFile source, BlockFile target, NameReferences references,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(references);
        Copy(source, target, references, buildPostings: true, cancellationToken);
    }

    /// <summary>
    ///     Copies <paramref name="source" /> into <paramref name="target" /> and carries the header fields that
    ///     describe the data. The generation is not bumped: the rows are identical. The target is left incomplete: a
    ///     block still being filled must stay so, and a caller whose copy is final sets the flag once the copy is flushed
    ///     (<see cref="BlockFile.FlushThenMarkComplete" />).
    /// </summary>
    /// <param name="source">The block to copy from; the caller keeps it unchanged until the copy returns.</param>
    /// <param name="target">An empty block with at least the source's used extents in every region.</param>
    /// <param name="buildPostings">True builds a fresh posting base from the copied rows; false leaves the target unindexed.</param>
    /// <param name="cancellationToken">Observed between phases and, with a posting build, every 4096 rows.</param>
    /// <exception cref="ArgumentException">
    ///     The blocks are the same object, or the target is not empty or too small.
    /// </exception>
    /// <exception cref="OperationCanceledException">Cancelled; the target is left incomplete for the caller to discard.</exception>
    internal static void Copy(BlockFile source, BlockFile target, bool buildPostings,
        CancellationToken cancellationToken) =>
        Copy(source, target, null, buildPostings, cancellationToken);

    static void Copy(BlockFile source, BlockFile target, NameReferences? compaction, bool buildPostings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        using var sourceAccess = source.TakeAccess();
        using var targetAccess = target.TakeAccess();
        EnsureFits(source, target);
        cancellationToken.ThrowIfCancellationRequested();
        CopyRows(source, target);
        cancellationToken.ThrowIfCancellationRequested();
        if (compaction is null)
        {
            CopyNames(source, target);
        }
        else
        {
            NameCompaction.CopyNames(source, target, compaction, source.RowCount);
        }

        cancellationToken.ThrowIfCancellationRequested();
        CarryHeader(source, target);
        if (buildPostings)
        {
            PostingBuilder.Build(target, null, cancellationToken);
        }
    }

    /// <summary>Checks that the target is a different, empty block with room for everything the source has used.</summary>
    internal static void EnsureFits(BlockFile source, BlockFile target)
    {
        if (ReferenceEquals(source, target))
        {
            throw new ArgumentException("A block cannot be copied into itself.", nameof(target));
        }

        if (target.RowCount != 0 || target.LinkRowCount != 0 || target.NamePoolUsed != 0 || target.NameEntryCount != 0)
        {
            throw new ArgumentException("A block is copied only into an empty block.", nameof(target));
        }

        if (target.SlotCapacity < source.RowCount || target.NamePoolCapacity < source.NamePoolUsed ||
            target.NameEntryCapacity < source.NameEntryCount || target.LinkCapacity < source.LinkRowCount)
        {
            throw new ArgumentException("The target block is smaller than the source's used regions.", nameof(target));
        }
    }

    /// <summary>
    ///     Copies the used rows of both regions, the sequence numbers and the link chains, without publishing the row
    ///     counts. A link row keeps its index and its reuse counter, so a handle to it stays valid.
    /// </summary>
    internal static void CopyRows(BlockFile source, BlockFile target)
    {
        var rowCount = (int)source.RowCount;
        source.Rows[..rowCount].CopyTo(target.Rows);
        source.SequenceNumbers[..rowCount].CopyTo(target.SequenceNumbers);
        CopyLinks(source, target, (int)source.LinkRowCount);
    }

    static void CopyLinks(BlockFile source, BlockFile target, int linkRowCount)
    {
        if (linkRowCount == 0)
        {
            return;
        }

        source.LinkRows[..linkRowCount].CopyTo(target.LinkRows);
        source.LinkEntries[..linkRowCount].CopyTo(target.LinkEntries);
        if (source.LinkBucketCount == target.LinkBucketCount)
        {
            source.LinkBuckets.CopyTo(target.LinkBuckets);
        }
        else
        {
            target.RebuildLinkBuckets((uint)linkRowCount);
        }
    }

    /// <summary>
    ///     Copies name entries and pool bytes, publishes their counts, and gives the target chains: verbatim when
    ///     the bucket geometry is the same, otherwise rewritten for the target's bucket count.
    /// </summary>
    internal static void CopyNames(BlockFile source, BlockFile target)
    {
        var entryCount = checked((int)source.NameEntryCount);
        var poolUsed = source.NamePoolUsed;
        source.NameEntries[..(entryCount + 1)].CopyTo(target.NameEntries);
        source.GetNamePoolBytes(0, checked((int)poolUsed)).CopyTo(target.GetNamePoolBytes(0, checked((int)poolUsed)));
        target.PublishNamePoolUsed(poolUsed);
        target.PublishNameEntryCount((uint)entryCount);
        if (source.NameEntryCapacity == target.NameEntryCapacity)
        {
            source.Buckets.CopyTo(target.Buckets);
        }
        else
        {
            NamePool.RebuildBuckets(target);
        }
    }

    /// <summary>
    ///     Carries the identity, journal cursor, counts and flags a reader or a watch depends on from the source
    ///     header, and publishes the row count last among the cursors. The crash note and the open mark go with the
    ///     journal cursor, because a watch that has the source open goes on with the target. The capacity-exhausted bit is carried only
    ///     when the source had it; the complete flag is never carried.
    /// </summary>
    internal static void CarryHeader(BlockFile source, BlockFile target)
    {
        var from = source.Header;
        var (liveRowCount, liveFileCount) = BlockHeader.ReadLiveCounts(in source.Header);
        ref var to = ref target.Header;
        to.ProducerKind = from.ProducerKind;
        to.VolumeSerial = from.VolumeSerial;
        to.RootRow = from.RootRow;
        to.ScanTimestampTicks = from.ScanTimestampTicks;
        to.UsnJournalIdentifier = from.UsnJournalIdentifier;
        to.UsnNextUsn = from.UsnNextUsn;
        to.LinkChangeNote = from.LinkChangeNote;
        to.OpenBootIdentity = from.OpenBootIdentity;
        BlockHeader.WriteLiveCounts(ref to, liveRowCount, liveFileCount);
        to.CacheTagFourCc = from.CacheTagFourCc;
        to.CacheTagVersion = from.CacheTagVersion;
        to.ScanShape = from.ScanShape;
        to.AccessDeniedSubtreeCount = from.AccessDeniedSubtreeCount;
        if (from.IsCapacityExhausted)
        {
            to.Flags |= BlockFlags.CapacityExhausted;
        }

        target.PublishGeneration(source.Generation);
        target.PublishFreeLinkRow(source.FreeLinkRow);
        target.PublishLinkRowCount(source.LinkRowCount);
        target.PublishRowCount(source.RowCount);
    }
}
