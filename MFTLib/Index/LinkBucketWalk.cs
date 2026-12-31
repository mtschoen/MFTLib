namespace MFTLib.Index;

/// <summary>
///     Walks the bucket that holds a file's link rows, visiting every row in it, other files' included. The chain is
///     never trusted: a head or next outside the used rows, a row of another bucket, a removed row and a cycle each throw.
///     The caller holds the root's write gate, because a link removed or reused under the walk would look like damage.
/// </summary>
ref struct LinkBucketWalk
{
    readonly BlockFile _block;
    readonly int _bucket;
    uint _next;
    uint _visited;

    internal LinkBucketWalk(BlockFile block, uint fileRecordNumber)
    {
        _block = block;
        _bucket = block.LinkBucketCount == 0 ? 0 : block.LinkBucketOf(fileRecordNumber);
        _next = block.LinkBucketCount == 0 ? 0 : block.LinkBuckets[_bucket];
    }

    /// <summary>The row the walk stands on; zero before the first.</summary>
    internal uint Row { get; private set; }

    /// <summary>The row before <see cref="Row" /> in the chain, or zero when the bucket head names it.</summary>
    internal uint Previous { get; private set; }

    /// <summary>The entry of <see cref="Row" />, captured once.</summary>
    internal LinkEntry Entry { get; private set; }

    /// <summary>Moves to the next row of the bucket.</summary>
    /// <exception cref="InvalidDataException">The chain is corrupt.</exception>
    internal bool MoveNext()
    {
        if (_next == 0)
        {
            return false;
        }

        if (!_block.IsUsedLinkRow(_next))
        {
            throw _block.CorruptLinks(FormattableString.Invariant(
                $"bucket {_bucket} leads to row {_next}, outside the {_block.LinkRowCount} used link rows"));
        }

        if (_visited++ == _block.LinkRowCount)
        {
            throw _block.CorruptLinks(FormattableString.Invariant($"the chain of bucket {_bucket} is a cycle"));
        }

        Previous = Row;
        Row = _next;
        Entry = _block.LinkEntries[(int)(Row - LinkLayout.FirstRowIndex)];
        if (_block.LinkBucketOf(Entry.FileRecordNumber) != _bucket)
        {
            throw _block.CorruptLinks(FormattableString.Invariant(
                $"bucket {_bucket} holds row {Row} of record {Entry.FileRecordNumber}"));
        }

        if ((_block.RowAt(Row).Flags & (RowFlags.InUse | RowFlags.Tombstone)) != RowFlags.InUse)
        {
            throw _block.CorruptLinks(FormattableString.Invariant($"bucket {_bucket} leads to the free row {Row}"));
        }

        _next = Entry.Next;
        return true;
    }

    /// <summary>Moves to the next row of the bucket that names the file <paramref name="fileRecordNumber" />.</summary>
    /// <exception cref="InvalidDataException">The chain is corrupt.</exception>
    internal bool MoveNextOf(uint fileRecordNumber)
    {
        while (MoveNext())
        {
            if (Entry.FileRecordNumber == fileRecordNumber)
            {
                return true;
            }
        }

        return false;
    }
}
