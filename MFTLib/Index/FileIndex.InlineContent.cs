namespace MFTLib.Index;

public sealed partial class FileIndex
{
    /// <summary>
    ///     Whether the current block has a reader that <see cref="ReadInlineContentAsync" /> can use.
    /// </summary>
    /// <remarks>
    ///     This reports reader availability only. It does not report whether elevation has been granted and does not
    ///     promise that a read will succeed. It is <see langword="false" /> when the root has no block, for an
    ///     walk block, and for an MFT block opened from cache without a source. The value follows block
    ///     replacement by a rescan. Reading it has no side effects.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The index has been disposed.</exception>
    public bool CanReadInlineContent => _inlineContent.CanReadInlineContent;

    /// <summary>
    ///     Reads the resident <c>$DATA</c> of small files straight from their MFT records and lends each answer to
    ///     <paramref name="handler" />. A file whose data fits its record has its bytes inside the MFT, so one read
    ///     of the right records returns many small files without opening any of them. MFTLib returns the bytes and
    ///     does nothing else with them: hashing, parsing and caching belong to the caller.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The entries are mapped against the index's current block under a snapshot borrow, which is returned
    ///         before any I/O: an entry that is deleted or superseded in the index is answered
    ///         <see cref="InlineContentOutcome.Superseded" /> and a directory
    ///         <see cref="InlineContentOutcome.NotInline" />, without reading anything. The rest are sorted by record
    ///         number, neighbours are read together in bounded pieces, and each record is checked before its
    ///         bytes are believed: the FILE signature and update sequence array, the in-use flag, the sequence
    ///         number the entry was minted with, a base record, and a plain resident unnamed <c>$DATA</c> whose
    ///         value lies inside its attribute and record.
    ///     </para>
    ///     <para>
    ///         The records are read on demand from the volume, or from the very dump file the index scanned (even
    ///         after its path was renamed, deleted or replaced, until a successful rescan), so the bytes are as fresh
    ///         as the file system's own metadata. <b>The read does not consult file permissions:</b> a direct raw-volume
    ///         source requires an already elevated caller, and a dump source reads the dump without elevation.
    ///         A broker-backed source reads in the elevated broker and returns the bytes to its unelevated caller.
    ///         See the permissions ruling in docs/api-decisions.md.
    ///     </para>
    ///     <para>
    ///         On <see cref="RootOperationOutcome.Succeeded" /> the handler has been called exactly once for every
    ///         position of <paramref name="entries" />, serially and in unspecified order, duplicates included. When
    ///         any entry needs a record read, no handler call happens before the source has been opened and checked,
    ///         so a failure before the first answer (a source that cannot be opened, or cannot be confirmed as the one
    ///         the index scanned) fails the call with no answer delivered. A direct volume or dump read opens and checks
    ///         its source once, before that first answer. A broker read opens and checks the volume again for each chunk
    ///         of record reads, bounded by the broker's frame size, and streams each chunk's answers before the next chunk opens, so a refusal of
    ///         a later chunk fails the call after the earlier chunks' answers (and the answers decided without I/O) were
    ///         delivered. The chunks follow the reads in record order, so those earlier answers belong to the entries
    ///         with the lowest record numbers, not necessarily the first entries of the list. The guarantee covers the
    ///         source, not its records: once the source is open, a record whose own read fails is answered
    ///         <see cref="InlineContentOutcome.Unreadable" />, even when every requested record fails. The handler runs
    ///         on a thread-pool thread and must not call back into this index's lifecycle verbs. An
    ///         exception it throws stops the read and propagates unchanged from the returned task, even when a
    ///         cancellation was also requested.
    ///     </para>
    /// </remarks>
    /// <param name="entries">The entries to read, taken from this index.</param>
    /// <param name="handler">Receives one <see cref="InlineContentResult" /> per entry.</param>
    /// <param name="cancellationToken">
    ///     Observed before the entries are checked, every 4096 entries while they are checked and mapped, between the
    ///     batches of records read, inside a read, and before any result is reported, so a cancellation requested before
    ///     that last check, from the handler or elsewhere, ends the call with <see cref="OperationCanceledException" />
    ///     instead of a result. An exception the handler throws takes precedence: a handler that cancels the token and
    ///     then throws gets its own exception back. Index disposal cancels the read as well.
    /// </param>
    /// <returns>
    ///     <see cref="RootOperationOutcome.Succeeded" /> when every entry was answered;
    ///     <see cref="RootOperationOutcome.NotApplicable" /> when the root has no MFT source that can read records
    ///     (a directory-walk root, an index opened without a source) and the handler was not called;
    ///     <see cref="RootOperationOutcome.Failed" /> with the exception when the volume, broker or dump failed
    ///     (some answers may already have been delivered).
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="entries" /> or <paramref name="handler" /> is null.</exception>
    /// <exception cref="ArgumentException">
    ///     An entry is the default <see cref="FileEntry" /> (at call time), or belongs to another
    ///     <see cref="FileIndex" /> or to a root block a rescan replaced (in the returned task).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The index has been disposed.</exception>
    /// <exception cref="OperationCanceledException">
    ///     The token was cancelled (at call time when it already was and entries is not empty; otherwise in the returned task), or the index was disposed during the read.
    /// </exception>
    public Task<RootOperationResult> ReadInlineContentAsync(IReadOnlyList<FileEntry> entries,
        InlineContentHandler handler, CancellationToken cancellationToken) =>
        _inlineContent.ReadInlineContentAsync(entries, handler, cancellationToken);
}
