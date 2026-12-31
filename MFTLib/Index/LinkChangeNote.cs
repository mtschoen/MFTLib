namespace MFTLib.Index;

/// <summary>What a hard-link journal record did to its file.</summary>
enum LinkChangeKind
{
    Removed,
    Added
}

/// <summary>
///     The header's crash note: the last hard-link journal record this block began to apply, and whether it added or
///     removed a name. NTFS writes the same record for both, so a replay of that record after a crash follows the note
///     instead of deciding from rows the first attempt may already have changed. Stored in eight bytes as
///     <c>(USN + 1) * 2</c>, plus one for an add; zero is no note.
/// </summary>
/// <param name="Usn">The record's update sequence number.</param>
/// <param name="Kind">What the record did.</param>
readonly record struct LinkChangeNote(long Usn, LinkChangeKind Kind)
{
    /// <summary>Packs the note as <c>(USN + 1) * 2</c>, plus one for an add, so that zero is left to mean no note.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="Usn" /> is negative or has no successor.</exception>
    internal ulong Encode()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(Usn);
        ArgumentOutOfRangeException.ThrowIfEqual(Usn, long.MaxValue);
        return ((ulong)Usn + 1) * 2 + (Kind == LinkChangeKind.Added ? 1UL : 0UL);
    }

    /// <summary>Reads a stored note, or null when there is none.</summary>
    internal static LinkChangeNote? Decode(ulong stored) =>
        stored < 2
            ? null
            : new LinkChangeNote((long)(stored / 2 - 1), stored % 2 == 0 ? LinkChangeKind.Removed : LinkChangeKind.Added);
}
