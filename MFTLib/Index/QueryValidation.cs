namespace MFTLib.Index;

/// <summary>Rejections that <see cref="FileIndex" /> and <see cref="FileIndexSet" /> make before they borrow or touch any index.</summary>
static class QueryValidation
{
    /// <summary>
    ///     Rejects a null query, an undefined match mode, one row per file over deleted rows, and a default subtree anchor,
    ///     in that order.
    /// </summary>
    internal static void ThrowIfInvalid(SearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        NameMatching.ThrowIfUndefined(query);
        ThrowIfOneRowPerDeletedFile(query, nameof(query));
        SubtreeAnchor.ThrowIfDefault(query);
    }

    /// <summary>
    ///     Rejects a null list, a null element, a filter carrying a name pattern and a default subtree anchor, and
    ///     returns the filter, or a query with no other predicate when it is null.
    /// </summary>
    internal static SearchQuery ValidateExactNames(IReadOnlyList<string> names, SearchQuery? filter)
    {
        ArgumentNullException.ThrowIfNull(names);
        var index = 0;
        foreach (var name in names)
        {
            if (name is null)
            {
                throw new ArgumentException($"The name at index {index} is null.", nameof(names));
            }
            index++;
        }

        filter ??= new SearchQuery(null);
        if (filter.NamePattern is not null)
        {
            throw new ArgumentException(
                "The filter of an exact multi-name search carries no name pattern; the names are the pattern.",
                nameof(filter));
        }

        ThrowIfOneRowPerDeletedFile(filter, nameof(filter));
        SubtreeAnchor.ThrowIfDefault(filter);
        return filter;
    }

    // A deleted row can be a removed name of a file that is still live, and would stand for it instead of a live row.
    static void ThrowIfOneRowPerDeletedFile(SearchQuery query, string parameterName)
    {
        if (query is { OneRowPerFile: true, IncludeDeleted: true })
        {
            throw new ArgumentException(
                "SearchQuery.OneRowPerFile cannot be combined with IncludeDeleted: a removed name of a live file " +
                "would stand for the file.", parameterName);
        }
    }
}
