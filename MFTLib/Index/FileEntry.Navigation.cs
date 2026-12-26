namespace MFTLib.Index;

public readonly partial record struct FileEntry
{
    /// <summary>
    ///     The path built from the block's root directory and the name chain using the host
    ///     separator. For a live entry of a real source it is a filesystem path, openable and
    ///     accepted by <see cref="FileIndex.Find" />. A dump entry renders a virtual <c>dump:/X</c>
    ///     path that cannot be opened. A detached row and its descendants render without the root
    ///     prefix, starting at the detached row's name and using the root kind's separator, and
    ///     <see cref="FileIndex.Find" /> skips deleted entries.
    ///     Built once per call by walking the parent column upward. This allocates; other property
    ///     reads except <see cref="Name" /> do not. The parent walk is limited to
    ///     16383 parent hops, the deepest path NTFS can name in its 32767-unit path limit.
    ///     A path on a Windows drive or share never carries the extended-length prefix (<c>\\?\</c>), even for a root
    ///     named with it; a walk of a root that only a device path names (<c>\\?\Volume{...}\</c>) keeps it.
    ///     Add it before opening a path with a name that ends in a space or a period; <see cref="Open(FileAccess)" />
    ///     does so.
    /// </summary>
    /// <exception cref="InvalidDataException">
    ///     A name entry on the parent chain is corrupt, or the chain does not reach the volume root within
    ///     16383 parent hops and is not a cycle, so the block is corrupt. <see cref="FileIndex.RescanAsync" />
    ///     rebuilds the block; query again for an entry of the new one.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The owning index has been disposed and this handle's root block released.</exception>
    /// <exception cref="InvalidOperationException">The root block has no configured root directory, or a newer file has reused this entry's row slot.</exception>
    public string Path => Read<PathRead, string>();

    /// <summary>The parent directory, or null for the index's root (the volume root, or the directory a view is rooted at) and for a detached row whose parent link is broken (out of range or not a directory).</summary>
    /// <exception cref="ObjectDisposedException">The owning index has been disposed and this handle's root block released.</exception>
    /// <exception cref="InvalidOperationException">A newer file has reused this entry's row slot.</exception>
    public FileEntry? Parent => Read<ParentRead, FileEntry?>();

    /// <summary>
    ///     Live direct children only (deleted and delete-pending rows are omitted; the list is empty for a
    ///     handle that is not an in-use directory), materialized into an allocated list by scanning the parent column of
    ///     every row in the root, so the cost is linear in the root's row count. Being a whole-root scan rather than a single-row read, this holds a borrow on the handle's
    ///     root block for its duration, the same claim a <see cref="FileIndex" /> query takes, so a
    ///     release cannot unmap the rows it is walking; a disposal that arrives mid-scan waits
    ///     for it to finish. A superseded handle, whose row slot a newer file has reused, has no children:
    ///     the list is empty rather than the replacement's children.
    /// </summary>
    /// <param name="cancellationToken">
    ///     Stops the scan. Observed before the first row and then at least every 4096 rows. A
    ///     handle carries no reference to its index, so this is the caller's own token only: the
    ///     index's disposal waits this scan out rather than cancelling it.
    /// </param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled.</exception>
    /// <exception cref="ObjectDisposedException">The owning index has been disposed and this handle's root block released.</exception>
    public IReadOnlyList<FileEntry> Children(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var borrow = new SnapshotBorrow(RootBlock);
        var pinned = borrow.Pinned ?? throw new InvalidOperationException("A handle's borrow always pins a mapping.");
        borrow.Mapping?.ReleaseState.Hooks._readerAdmitted?.Invoke();
        if (IsSupersededIn(pinned))
        {
            return [];
        }

        return IndexChildren.Get(pinned, RowIndex, cancellationToken);
    }
}
