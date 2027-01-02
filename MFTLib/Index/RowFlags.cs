namespace MFTLib.Index;

/// <summary>
///     Per-row state packed into the 16-bit row flags field.
/// </summary>
[Flags]
enum RowFlags : ushort
{
    /// <summary>No per-row state is set.</summary>
    None = 0,

    /// <summary>The slot holds a live record. Slots that were never filled read as zero.</summary>
    InUse = 1,

    /// <summary>The record is a directory. Directories carry a size of zero.</summary>
    Directory = 2,

    /// <summary>The record was deleted. The name is retained so a change feed can still name it.</summary>
    Tombstone = 4,

    /// <summary>The producer could not determine the size, or a journal event invalidated it.</summary>
    SizeUnknown = 8,

    /// <summary>An access denial stopped the walk from reading below this directory, so its subtree is absent.</summary>
    SubtreeSkipped = 16,

    /// <summary>
    ///     The last-write time is not an observation of the file system: a journal event created the row or
    ///     invalidated the scanned value, the walk could not read or represent the entry's last-write time, or
    ///     an MFT scan could not read or represent it. The last-write column holds zero.
    /// </summary>
    LastWriteTimeUnknown = 32,

    /// <summary>
    ///     A delete removed the record's name while a handle was still open. The name column holds the full pre-move
    ///     path, and the row is hidden from every query until the final delete record completes the tombstone and
    ///     restores the bare file name.
    /// </summary>
    DeletePending = 64,

    /// <summary>
    ///     The file can have other names. <see cref="BlockWriter" /> keeps it on the record row exactly while the file
    ///     has link rows, even after the record row's own name was deleted, and always on a link row, even once it is
    ///     the file's last name. A file that never had a second name costs a reader one bit test.
    /// </summary>
    HasOtherLinks = 128,

    /// <summary>A rename record gave this name as its old one, and the record with the new name has not arrived yet.</summary>
    RenamePending = 256,

    /// <summary>With <see cref="SizeUnknown" />, the size column retains an earlier observation, including zero.</summary>
    SizeEstimate = 512
}
