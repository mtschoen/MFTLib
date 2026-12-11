using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace MFTLib.Index;

/// <summary>Zero-payload match marker for filters that do not fan out per-row payloads.</summary>
readonly struct EmptyMatch;

/// <summary>Value-type wrapper for exact-name request indices so RyuJIT specializes all type arguments without <c>__Canon</c>.</summary>
readonly struct ExactNameMatches(List<int> requestIndices)
{
    internal readonly List<int> _requestIndices = requestIndices;
}

/// <summary>Struct-constrained row acceptance predicate invoked by <see cref="RowScanCore" /> without boxing or delegates.</summary>
interface IRowFilter<TMatch>
{
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    bool TryMatch(in FileRow row, uint rowIndex, out TMatch match);
}

/// <summary>Struct-constrained match sink invoked by <see cref="RowScanCore" />. Returning false stops the loop.</summary>
interface IRowSink<TMatch>
{
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    bool Accept(in FileRow row, uint rowIndex, in TMatch match);
}

/// <summary>Pull sink that stops on the first accepted row.</summary>
interface IRowPullSink : IRowSink<EmptyMatch>
{
    bool Found { get; }
}

/// <summary>Flags-only visibility filter for <c>EnumerateRows</c> when no name, size, date, or subtree predicate is set.</summary>
readonly struct VisibleRowFilter(bool includeDeleted, bool filterDirectories, bool wantDirectories) : IRowFilter<EmptyMatch>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    public bool TryMatch(in FileRow row, uint rowIndex, out EmptyMatch match)
    {
        match = default;
        return SearchEngine.RowIsVisible(in row, includeDeleted) &&
               (!filterDirectories || row.IsDirectory == wantDirectories);
    }
}

/// <summary>Full column + optional name + optional subtree filter for <c>Search</c>, <c>Enumerate</c>, and <c>EnumerateRows</c>.</summary>
readonly struct QueryRowFilter(SearchQuery query, NameQueryMatches? names, SubtreeMembership? membership) : IRowFilter<EmptyMatch>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    public bool TryMatch(in FileRow row, uint rowIndex, out EmptyMatch match)
    {
        match = default;
        if (!SearchEngine.RowColumnsMatch(in row, query))
        {
            return false;
        }

        if (names is not null && !names.Matches(in row))
        {
            return false;
        }

        return membership is null || membership.Contains(rowIndex);
    }
}

/// <summary>Multi-name exact filter carrying matched request positions through to <see cref="ExactNamesSink" />.</summary>
readonly struct ExactNamesRowFilter(SearchQuery filter, Dictionary<uint, List<int>> requestsByIdentifier,
    SubtreeMembership? membership) : IRowFilter<ExactNameMatches>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    public bool TryMatch(in FileRow row, uint rowIndex, out ExactNameMatches match)
    {
        if (!SearchEngine.RowColumnsMatch(in row, filter) ||
            !requestsByIdentifier.TryGetValue(FileRow.DescriptorNameId(FileRow.ReadDescriptorWord(in row)),
                out var requests))
        {
            match = default;
            return false;
        }

        if (membership is not null && !membership.Contains(rowIndex))
        {
            match = default;
            return false;
        }

        match = new ExactNameMatches(requests);
        return true;
    }
}

/// <summary>Direct live child filter (excluding self) for <c>IndexNavigation.GetChildren</c>.</summary>
readonly struct ChildRowFilter(uint parentRow) : IRowFilter<EmptyMatch>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    public bool TryMatch(in FileRow row, uint rowIndex, out EmptyMatch match)
    {
        match = default;
        return row.IsLive && row.ParentRow == parentRow && rowIndex != parentRow;
    }
}

/// <summary>Appends each accepted row as a <see cref="FileEntry" /> to a list.</summary>
readonly struct EntryListSink(PinnedRootBlock pinned, List<FileEntry> destination) : IRowSink<EmptyMatch>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    public bool Accept(in FileRow row, uint rowIndex, in EmptyMatch match)
    {
        destination.Add(FileEntry.Create(pinned, rowIndex));
        return true;
    }
}

/// <summary>Mints one <see cref="FileEntry" /> per accepted row and fans it out to each matching request list.</summary>
readonly struct ExactNamesSink(PinnedRootBlock pinned, List<FileEntry>[] destinations) : IRowSink<ExactNameMatches>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    public bool Accept(in FileRow row, uint rowIndex, in ExactNameMatches match)
    {
        var entry = FileEntry.Create(pinned, rowIndex);
        foreach (var request in match._requestIndices)
        {
            destinations[request].Add(entry);
        }

        return true;
    }
}

/// <summary>Pull sink for <c>SearchEngine.Enumerate</c> that stops at the first matching row.</summary>
struct FirstEntrySink : IRowPullSink
{
    internal uint _rowIndex;

    public bool Found { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    public bool Accept(in FileRow row, uint rowIndex, in EmptyMatch match)
    {
        _rowIndex = rowIndex;
        Found = true;
        return false;
    }
}

/// <summary>Pull sink for <c>IndexRowEnumerator</c> that captures row index and name identifier at acceptance.</summary>
struct FirstRowSink : IRowPullSink
{
    internal uint _rowIndex;
    internal uint _nameId;

    public bool Found { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    public bool Accept(in FileRow row, uint rowIndex, in EmptyMatch match)
    {
        _rowIndex = rowIndex;
        // Capture identity at acceptance, not at first Name access: a rename must not change this row's captured text.
        _nameId = FileRow.DescriptorNameId(FileRow.ReadDescriptorWord(in row));
        Found = true;
        return false;
    }
}
