using System.Runtime.CompilerServices;

namespace MFTLib.Index;

/// <summary>
///     The rows of both regions one scan reads, bounded by the counts it captured. A record row costs one comparison; only
///     an index past the record rows looks at the link rows.
/// </summary>
/// <param name="records">The captured record rows; element <c>i</c> is row <c>i</c>.</param>
/// <param name="links">The captured link rows; element <c>i</c> is row <see cref="LinkLayout.FirstRowIndex" /> plus <c>i</c>.</param>
readonly ref struct CapturedRows(ReadOnlySpan<FileRow> records, ReadOnlySpan<FileRow> links)
{
    /// <summary>The captured record rows, for a pass over the table.</summary>
    internal ReadOnlySpan<FileRow> Records { get; } = records;

    /// <summary>The captured link rows; empty for a scan that reads none.</summary>
    internal ReadOnlySpan<FileRow> Links { get; } = links;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Contains(uint rowIndex) =>
        rowIndex < (uint)Records.Length || rowIndex - LinkLayout.FirstRowIndex < (uint)Links.Length;

    /// <summary>Resolves an index below <see cref="LinkLayout.FirstRowIndex" /> among the records and any other among the links.</summary>
    /// <exception cref="IndexOutOfRangeException">The row was not captured.</exception>
    internal ref readonly FileRow this[uint rowIndex]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if (rowIndex < (uint)Records.Length)
            {
                return ref Records[(int)rowIndex];
            }

            return ref Links[unchecked((int)(rowIndex - LinkLayout.FirstRowIndex))];
        }
    }
}
