using MFTLib.Index;

namespace Benchmark;

/// <summary>What one pass produced: rows or matches seen, and for a row pass a checksum of the names read in order.</summary>
internal readonly record struct MftEnumerationPassResult(long Count, long Checksum);

/// <summary>
///     The consumer-shaped passes of <c>mft-enumeration</c> over one open index. Anchors are resolved once in
///     <see cref="Prepare" />, outside any timed interval, so a pass measures only the query.
/// </summary>
internal sealed class MftEnumerationPasses
{
    /// <summary>Half of the generator's largest file size, so about half of its files satisfy the size predicate.</summary>
    internal const long FilteredSizeMinimum = 128L * 1024 * 1024;

    /// <summary>Each small-index sample times this many consecutive calls, so per-call overhead is above timer resolution.</summary>
    internal const uint SmallIndexCallsPerSample = 100;

    static readonly SearchQuery AllRows = new(null);
    static readonly SearchQuery Directories = new(null, IsDirectory: true);
    static readonly SearchQuery ExactName = new(BenchmarkRunner.MftEnumerationExactName, NameMatchMode.Exact);
    static readonly SearchQuery SubstringName = new(BenchmarkRunner.MftEnumerationSubstringName);
    static readonly SearchQuery Filtered = new(null, SizeMinimum: FilteredSizeMinimum);
    static readonly SearchQuery ExactMany = new(BenchmarkRunner.MftEnumerationExactManyName, NameMatchMode.Exact);

    readonly FileIndex _index;
    readonly FileEntry _root;
    readonly SearchQuery _subtree;

    MftEnumerationPasses(FileIndex index, FileEntry root, SearchQuery subtree)
    {
        _index = index;
        _root = root;
        _subtree = subtree;
    }

    /// <summary>
    ///     Resolves the root and the subtree anchor: the first directory in row order below the root, which on a
    ///     generated dump is among the earliest records and so owns a large share of the volume. A volume with no
    ///     other directory anchors at the root.
    /// </summary>
    internal static MftEnumerationPasses Prepare(FileIndex index)
    {
        var root = index.RootEntry();
        var anchor = root;
        foreach (var row in index.EnumerateRows(Directories))
        {
            var entry = row.ToEntry();
            if (entry != root)
            {
                anchor = entry;
                break;
            }
        }

        return new MftEnumerationPasses(index, root, new SearchQuery(null, Subtree: anchor));
    }

    internal MftEnumerationPassResult Run(string scenario, Action? onQueryInvocation = null)
    {
        if (scenario.StartsWith(BenchmarkRunner.MftEnumerationSmallIndexSearchPrefix, StringComparison.Ordinal))
        {
            return Repeat(() =>
            {
                var result = new MftEnumerationPassResult(_index.Search(SubstringName).Count, 0);
                onQueryInvocation?.Invoke();
                return result;
            });
        }

        if (scenario.StartsWith(BenchmarkRunner.MftEnumerationSmallIndexRowsPrefix, StringComparison.Ordinal))
        {
            return Repeat(() =>
            {
                var result = ConsumeRows(_index.EnumerateRows(AllRows));
                onQueryInvocation?.Invoke();
                return result;
            });
        }

        return scenario switch
        {
            BenchmarkRunner.MftEnumerationRows => ConsumeRows(_index.EnumerateRows(AllRows)),
            BenchmarkRunner.MftEnumerationExact => new MftEnumerationPassResult(_index.Search(ExactName).Count, 0),
            BenchmarkRunner.MftEnumerationSubstring =>
                new MftEnumerationPassResult(_index.Search(SubstringName).Count, 0),
            BenchmarkRunner.MftEnumerationRowsFiltered => ConsumeRows(_index.EnumerateRows(Filtered)),
            BenchmarkRunner.MftEnumerationRowsExact => ConsumeRows(_index.EnumerateRows(ExactName)),
            BenchmarkRunner.MftEnumerationRowsSubtree => ConsumeRows(_index.EnumerateRows(_subtree)),
            BenchmarkRunner.MftEnumerationSearchSubtree => new MftEnumerationPassResult(_index.Search(_subtree).Count, 0),
            BenchmarkRunner.MftEnumerationSearchAll => new MftEnumerationPassResult(_index.Search(AllRows).Count, 0),
            BenchmarkRunner.MftEnumerationChildrenLarge => new MftEnumerationPassResult(_root.Children().Count, 0),
            BenchmarkRunner.MftEnumerationExactMany => new MftEnumerationPassResult(_index.Search(ExactMany).Count, 0),
            _ => throw new ArgumentException($"Unknown MFT enumeration row pass '{scenario}'.")
        };
    }

    static MftEnumerationPassResult Repeat(Func<MftEnumerationPassResult> call)
    {
        var result = default(MftEnumerationPassResult);
        for (uint repetition = 0; repetition < SmallIndexCallsPerSample; repetition++)
        {
            result = call();
        }

        return result;
    }

    /// <summary>Reads every row's name in order into an order-dependent checksum, so the work cannot be skipped.</summary>
    static MftEnumerationPassResult ConsumeRows(IndexRowEnumerable rows)
    {
        long count = 0;
        long checksum = 0;
        foreach (var row in rows)
        {
            count++;
            foreach (var character in row.Name)
            {
                checksum = unchecked(checksum * 31 + character);
            }
        }

        return new MftEnumerationPassResult(count, checksum);
    }
}
