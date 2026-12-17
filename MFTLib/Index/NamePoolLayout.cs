namespace MFTLib.Index;

static class NamePoolLayout
{
    /// <summary>
    ///     Where a compacting copy stores the entry <paramref name="nameId" /> when the target pool has
    ///     <paramref name="used" /> bytes: at that offset, or the next even one for a UTF-16 name.
    /// </summary>
    /// <returns>The used pool bytes after storing it.</returns>
    /// <exception cref="InvalidDataException">The entry fails the read-safety checks of the source block.</exception>
    internal static ulong PlaceEntry(BlockFile source, uint nameId, NameEntry entry, ulong used, out uint offset)
    {
        if (NamePool.CheckEntry(source, entry) is { } failure)
        {
            throw new InvalidDataException(FormattableString.Invariant(
                $"Block file '{source.Path}' has a corrupt name entry {nameId}: {failure}."));
        }

        var start = entry.IsUtf16 ? (used + 1) & ~1UL : used;
        offset = (uint)start;
        return start + ByteCount(entry);
    }

    internal static uint ByteCount(NameEntry entry) => (uint)entry.Length * (entry.IsUtf16 ? sizeof(char) : 1u);
}
