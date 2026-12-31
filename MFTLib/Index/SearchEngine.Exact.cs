namespace MFTLib.Index;

/// <summary>
///     The exact-name half of the engine. An exact query has no row scan: it gathers the candidate rows of the matching
///     name identifiers from the posting regions (<see cref="PostingCandidates" />), then reads each candidate row once,
///     in ascending row order, and keeps it only if the row still names one of the identifiers and passes the column and
///     subtree predicates. That is the same acceptance test the scan applies, so the answers are the same.
/// </summary>
static partial class SearchEngine
{
    /// <summary>
    ///     One exact query per requested name, answered with one gather and one verification of each candidate row. Result
    ///     <c>i</c> belongs to <c>names[i]</c> and equals the single-name <see cref="Search" /> for it: the same rows in
    ///     ascending row order. <paramref name="filter" /> carries every predicate except the name.
    /// </summary>
    internal static List<FileEntry>[] SearchExactNames(PinnedRootBlock? pinned, IReadOnlyList<string> names,
        SearchQuery filter, uint? admittedViewRow, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(filter);
        cancellationToken.ThrowIfCancellationRequested();

        var results = Enumerable.Range(0, names.Count).Select(_ => new List<FileEntry>()).ToArray();

        var subtree = SubtreeAnchor.Resolve(pinned, filter);
        if (pinned is { } root && names.Count > 0)
        {
            var (scan, requestsByIdentifier) = RootRowScan.ForExactNames(root, names, filter, subtree,
                admittedViewRow, cancellationToken);
            using (scan)
            {
                var rowFilter = new ExactNamesRowFilter(filter, requestsByIdentifier, scan.Membership);
                RowScanCore.RunPushExactNames(scan, rowFilter, results);
                foreach (var matches in results)
                {
                    FileClaims.For(scan, filter)?.RemoveClaimed(matches, scan.CreateCheckpoint());
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }
}
