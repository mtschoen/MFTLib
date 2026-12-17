namespace MFTLib.Index;

/// <summary>
///     Point lookups. <see cref="Find" /> resolves a native path against the indexed root,
///     then walks one name per level.
/// </summary>
static class LookupEngine
{
    /// <summary>
    ///     The entry for the index's root: the block's root row, or the row a directory view is bound to. The binding is
    ///     read once; the caller holds a block borrow, and a view that is absent is answered by the caller never lending
    ///     the block.
    /// </summary>
    internal static FileEntry RootEntry(PinnedRootBlock pinned, uint? admittedViewRow, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pinned.RootBlock);
        cancellationToken.ThrowIfCancellationRequested();

        // The row admission bound, never a fresh read of a binding a later batch may have cleared.
        return FileEntry.Create(pinned, admittedViewRow ?? pinned.RootBlock.View.Row);
    }

    /// <summary>
    ///     The block <see cref="Find" /> reads for this path, or null when the root does not match. Whether a directory
    ///     view is present is left to admission, which judges it on the mapping the lookup pins.
    /// </summary>
    internal static RootBlock? SelectPathBlock(RootBlock? current, string nativePath)
    {
        if (current is null)
        {
            return null;
        }

        string? foldedPath = null;
        return RootPathMatcher.TryMatch(current.Kind, current.MatchableRootDirectoryPath, nativePath, ref foldedPath, out _)
            ? current
            : null;
    }

    /// <summary>
    ///     Resolves a native filesystem path against the borrowed block's pinned mapping. When the block's root
    ///     directory is a prefix of the path, the remaining segments are walked down from the row admission bound a
    ///     directory view to, or from the block's root row, never from a fresh read of the shared binding.
    /// </summary>
    internal static FileEntry? Find(PinnedRootBlock? pinned, string nativePath, uint? admittedViewRow = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nativePath);
        cancellationToken.ThrowIfCancellationRequested();

        if (pinned is not { } root)
        {
            return null;
        }

        var rootBlock = root.RootBlock;

        string? foldedPath = null;
        if (!RootPathMatcher.TryMatch(rootBlock.Kind, rootBlock.MatchableRootDirectoryPath, nativePath, ref foldedPath,
                out var rootLength))
        {
            return null;
        }

        if (rootBlock.View.IsDirectoryView && admittedViewRow is null)
        {
            throw new InvalidOperationException("A directory view must be admitted with its bound row before a lookup.");
        }

        if (!RowDescent.TryDescend(root, admittedViewRow ?? rootBlock.View.Row, nativePath.AsSpan(rootLength), cancellationToken,
                out var foundRow))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return FileEntry.Create(root, foundRow);
    }
}
