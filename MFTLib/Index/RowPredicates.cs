using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace MFTLib.Index;

static class RowPredicates
{
    /// <summary>A row a query may return: in use, never delete-pending, and a tombstone only when deleted rows are included.</summary>
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool RowIsVisible(in FileRow row, bool includeDeleted) =>
        row.IsInUse && (row.Flags & RowFlags.DeletePending) == 0 && (includeDeleted || !row.IsDeleted);

    /// <summary>Whether a query has no name, size, date or subtree predicate, so the row flags decide every row.</summary>
    internal static bool QueryNeedsOnlyFlags(SearchQuery query) =>
        query.NamePattern is null && query.SizeMinimum is null && query.SizeMaximum is null &&
        query.LastWriteTimeMinimum is null && query.LastWriteTimeMaximum is null && query.Subtree is null;

    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    internal static bool RowColumnsMatch(in FileRow row, SearchQuery query)
    {
        if (!RowIsVisible(in row, query.IncludeDeleted))
        {
            return false;
        }

        if (query.IsDirectory is { } wantDirectories && row.IsDirectory != wantDirectories)
        {
            return false;
        }

        if (query.SizeMinimum is { } minimumSize && (!row.SizeKnown || row.Size < minimumSize))
        {
            return false;
        }

        if (query.SizeMaximum is { } maximumSize && (!row.SizeKnown || row.Size > maximumSize))
        {
            return false;
        }

        return MatchesModifiedBounds(in row, query);
    }

    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping; the in-parameter signature is spec-mandated.")]
    static bool MatchesModifiedBounds(in FileRow row, SearchQuery query)
    {
        if (query.LastWriteTimeMinimum is null && query.LastWriteTimeMaximum is null)
        {
            return true;
        }

        // An unknown last-write time holds zero, which would satisfy any upper bound and fail any lower
        // bound by accident, so a bounded query excludes the row outright, as it does for an unknown size.
        if (!row.LastWriteTimeKnown)
        {
            return false;
        }

        if (query.LastWriteTimeMinimum is { } after && row.ModifiedTicks < after.Ticks)
        {
            return false;
        }

        return query.LastWriteTimeMaximum is not { } before || row.ModifiedTicks <= before.Ticks;
    }
}
