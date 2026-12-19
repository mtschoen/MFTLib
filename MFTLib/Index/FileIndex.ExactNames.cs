namespace MFTLib.Index;

public sealed partial class FileIndex
{
    /// <summary>
    ///     One exact-name query per requested name over one borrow of the block: result <c>i</c> belongs to
    ///     <paramref name="names" />[i] and equals <see cref="Search" /> for that name with
    ///     <see cref="NameMatchMode.Exact" />, same rows in ascending row order.
    /// </summary>
    /// <param name="names">The names to find. Duplicates are answered independently.</param>
    /// <param name="filter">Every predicate except the name; null means no other predicate.</param>
    /// <param name="cancellationToken">Stops the query, as described on <see cref="Find" />.</param>
    internal List<FileEntry>[] SearchExactNames(IReadOnlyList<string> names, SearchQuery? filter,
        CancellationToken cancellationToken)
    {
        filter ??= new SearchQuery(null);
        cancellationToken.ThrowIfCancellationRequested();
        if (names.Count == 0)
        {
            return [];
        }

        using var scope = BeginQuery(cancellationToken, current => SubtreeAnchor.SelectBlock(current, filter));
        return SearchEngine.SearchExactNames(scope.Pinned, names, filter, scope.ViewRow, scope.CancellationToken);
    }
}
