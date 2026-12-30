namespace MFTLib.Index;

/// <summary>
///     The inline content bodies behind <see cref="FileIndex.CanReadInlineContent" /> and
///     <see cref="FileIndex.ReadInlineContentAsync" />, which document the contract.
/// </summary>
/// <param name="index">The index whose entries are read.</param>
/// <param name="options">That index's options, which name the live record source.</param>
internal sealed class IndexInlineContent(FileIndex index, FileIndexOptions options)
{
    internal bool CanReadInlineContent
    {
        get
        {
            using var borrow = index.BorrowCurrentSnapshot();
            return borrow.Pinned is { } pinned && InlineContentSource(pinned) is not null;
        }
    }

    internal Task<RootOperationResult> ReadInlineContentAsync(IReadOnlyList<FileEntry> entries,
        InlineContentHandler handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(handler);
        for (var position = 0; position < entries.Count; position++)
        {
            InlineContentPlan.ObserveCancellation(position, cancellationToken);
            if (!entries[position].IsValid)
            {
                throw new ArgumentException(
                    $"entries[{position}] is the default FileEntry, which names no file. Take entries from the index being read.",
                    nameof(entries));
            }
        }

        return ReadInlineContentCoreAsync(entries, handler, cancellationToken);
    }

    async Task<RootOperationResult> ReadInlineContentCoreAsync(IReadOnlyList<FileEntry> entries,
        InlineContentHandler handler, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        index.ThrowIfDisposed();
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, index.DisposalToken);
        var effectiveToken = linkedCancellation.Token;
        // Every result is reported only after a last look at the token, so a cancellation requested before that look
        // ends the call with OperationCanceledException instead of the result. A handler exception is rethrown before
        // the token is looked at, so it wins over a cancellation requested in the same call.
        if (PlanInlineContent(entries, effectiveToken) is not { } read)
        {
            effectiveToken.ThrowIfCancellationRequested();
            return new RootOperationResult(index.RootKey, RootOperationOutcome.NotApplicable, null);
        }

        using var lease = read.Target.Lease;
        var reads = read.Plan.SortReads();
        var delivery = new InlineContentDelivery(handler);
        try
        {
            await Task.Run(() => DeliverInlineContentAsync(read.Target, read.Plan.Decided, reads, delivery, effectiveToken),
                    effectiveToken)
                .ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            delivery.RethrowHandlerFailure();
            if (failure is OperationCanceledException)
            {
                throw;
            }

            // A fault the cancellation itself caused (a disposed pipe, a closed handle) is a cancellation too.
            effectiveToken.ThrowIfCancellationRequested();

            return new RootOperationResult(index.RootKey, RootOperationOutcome.Failed, failure);
        }

        effectiveToken.ThrowIfCancellationRequested();
        return new RootOperationResult(index.RootKey, RootOperationOutcome.Succeeded, null);
    }

    // Runs on a thread-pool thread, so the handler never runs on the caller's stack. With nothing to read, the answers
    // decided without I/O are delivered at once; otherwise they wait for the reader's first answer, which follows its
    // open and its source check, so a source the reader refuses before its first answer has called the handler for
    // nothing. A broker reader checks its source again for every later chunk, after earlier chunks' answers (and these
    // decided ones) were delivered. A record read that fails after the source opened is an Unreadable answer, which
    // releases the decided answers like any other. Deliveries check the
    // token only every few thousand answers, so a cancellation after the last check is observed here, before the read
    // can report success.
    static async Task DeliverInlineContentAsync(InlineContentTarget target,
        (int Position, InlineContentOutcome Outcome)[] decided, InlineContentReads reads,
        InlineContentDelivery delivery, CancellationToken cancellationToken)
    {
        if (reads.Requests.Length == 0)
        {
            delivery.DeliverDecided(decided, cancellationToken);
        }
        else
        {
            await target.Reader.ReadAsync(target.Volume, target.VolumeSerial, reads.Requests,
                    delivery.SinkAfterDecided(decided, reads.Positions, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    ///     The reader of a root's records, the volume its MFT blocks belong to, and the lease that keeps a dump
    ///     block's file open for the read.
    /// </summary>
    readonly record struct InlineContentTarget(IInlineContentReader Reader, VolumeKey Volume, ulong VolumeSerial,
        IDisposable? Lease);

    // Capture the reader, its lease and its rows from one mapping. No I/O and no sort retains the borrow.
    (InlineContentTarget Target, InlineContentPlan Plan)? PlanInlineContent(IReadOnlyList<FileEntry> entries,
        CancellationToken cancellationToken)
    {
        using var borrow = index.BorrowCurrentSnapshot();
        if (borrow.Pinned is not { } pinned)
        {
            return entries.Count == 0 ? null : throw new ArgumentException(
                $"The index has no block for root {index.RootKey}, so entries[0] cannot belong to it.", nameof(entries));
        }

        if (InlineContentSource(pinned) is not { } source)
        {
            InlineContentPlan.ValidateOwnership(pinned, entries, cancellationToken);
            return null;
        }

        var plan = InlineContentPlan.Create(pinned, entries, cancellationToken);
        // The lease is taken last, so an argument rejected above leaks none.
        return (new InlineContentTarget(source.Reader, source.Volume, pinned.Block.Header.VolumeSerial,
            pinned.Block.DumpContentReader?.Lease()), plan);
    }

    (IInlineContentReader Reader, VolumeKey Volume)? InlineContentSource(PinnedRootBlock pinned)
    {
        var reader = pinned.Block.DumpContentReader ?? options.MftSource?.InlineContentReader;
        return reader is not null && pinned.RootBlock.ProducerKind == ProducerKind.Mft &&
            pinned.Block.Root.TryGetVolume(out var volume)
            ? (reader, volume)
            : null;
    }
}
