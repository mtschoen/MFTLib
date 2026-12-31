namespace MFTLib.Index;

/// <summary>
///     The members of <see cref="BlockWriter" /> that detach rows and keep the block's <see cref="DeletedChildLinks" />
///     in step with the rows as written.
/// </summary>
sealed partial class BlockWriter
{
    /// <summary>
    ///     Keeps the block's deleted-child links in step with a row that was just written whole. A create can reuse a
    ///     deleted row's slot: the row's old link is dropped before its new shape is linked, so the links always mirror
    ///     the rows as written.
    /// </summary>
    static void RelinkRewrittenRow(DeletedChildLinks links, uint rowIndex, RowFlags previousFlags,
        uint previousParentRow, in RowColumns columns)
    {
        if ((previousFlags & FileRow.DeletedFlags) != 0)
        {
            links.RemoveDeletedRow(rowIndex, previousParentRow);
        }

        if ((columns.Flags & FileRow.DeletedFlags) != 0)
        {
            links.AddDeletedRow(rowIndex, columns.ParentRow);
        }
    }

    /// <summary>
    ///     Keeps the block's deleted-child links consistent across a parent change. Only a deleted
    ///     row is linked, and only a create, delete, or detach changes whether a row is deleted;
    ///     the journal never renames a deleted row, but a direct writer call can, so the relink is
    ///     unconditional rather than assumed away.
    /// </summary>
    void RelinkDeletedRow(uint rowIndex, bool wasDeleted, uint previousParentRow, uint parentRow)
    {
        if (!wasDeleted || previousParentRow == parentRow || Block._deletedChildren is not { } links)
        {
            return;
        }

        links.RemoveDeletedRow(rowIndex, previousParentRow);
        links.AddDeletedRow(rowIndex, parentRow);
    }

    /// <summary>
    ///     Points a row at <see cref="BlockLayout.DetachedParentRow" />: its parent could not be verified, so it is
    ///     nobody's child and its path is its bare name. The parent column is a plain 32-bit field, so the store
    ///     is atomic by itself and leaves the descriptor word alone.
    /// </summary>
    /// <param name="rowIndex">Record slot or used link row to detach.</param>
    /// <returns><see cref="WriteRefusal.Slots" /> when the index is neither; otherwise <see cref="WriteRefusal.None" />.</returns>
    public WriteRefusal DetachRow(uint rowIndex)
    {
        using var access = Block.TakeAccess();
        if (!Block.HoldsRow(rowIndex))
        {
            return WriteRefusal.Slots;
        }

        ref var row = ref Block.RowAt(rowIndex);
        var previousParentRow = row.ParentRow;
        row.ParentRow = BlockLayout.DetachedParentRow;
        if (row.IsDeleted)
        {
            // The row's own deleted children stay linked under it: reusing its slot must still
            // find them. Only the link from its old parent is out of reach now.
            Block._deletedChildren?.RemoveDeletedRow(rowIndex, previousParentRow);
        }

        return WriteRefusal.None;
    }

    /// <summary>
    ///     Invalidates affected deleted descendant links when journal creation reuses an ancestor slot:
    ///     detaches any deleted row whose parent chain reaches <paramref name="ancestorRow" />
    ///     through deleted rows, so its path becomes its bare name, its parent is null, and subtree
    ///     queries exclude it. The work is proportional to those descendants, not to the block's
    ///     row count: <see cref="DeletedChildLinks" /> indexes deleted rows by parent once per
    ///     block and every writer mutation keeps the index current, so a create on a fresh slot or
    ///     on an all-live index costs one lookup. A deleted row whose chain reaches the slot only
    ///     through a live row keeps its parent; a live row that names a deleted slot as its parent is
    ///     a shape only a corrupt image or journal produces, and one that names a never-written slot
    ///     needs nothing here because readers already treat that link as broken.
    /// </summary>
    public void InvalidateDeletedDescendants(uint ancestorRow)
    {
        using var access = Block.TakeAccess();
        if (ancestorRow >= Block.RowCount)
        {
            return;
        }

        var links = Block._deletedChildren ??= DeletedChildLinks.Build(Block);
        links.DetachDescendants(Block, ancestorRow);
    }
}
