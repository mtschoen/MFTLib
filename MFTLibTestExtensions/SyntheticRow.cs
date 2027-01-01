namespace MFTLibTestExtensions;

/// <summary>
///     One row of a synthetic block: the description the real block writer consumes. A
///     <see cref="Size" /> of null writes the size-unknown flag, the way a walk
///     producer records a file it could not stat.
/// </summary>
/// <param name="Row">Row number, which is the NTFS record number for an MFT block.</param>
/// <param name="Name">The file or directory name.</param>
/// <param name="ParentRow">Row number of the parent directory. The root row points at itself.</param>
public sealed record SyntheticRow(uint Row, string Name, uint ParentRow)
{
    /// <summary>True for a directory. Its size defaults to zero, but an explicitly supplied size is preserved.</summary>
    public bool IsDirectory { get; init; }

    /// <summary>True for a row whose record was deleted; the name is kept so a change feed can still name it.</summary>
    public bool IsTombstone { get; init; }

    /// <summary>
    ///     True for a slot that holds no record: the in-use flag is clear, as for a slot never filled or
    ///     freed, so scans, lookups and counts skip it. The other columns are still stored, which lets a
    ///     test seed stale data a reader must ignore.
    /// </summary>
    public bool IsFree { get; init; }

    /// <summary>Attributes to store. The directory bit is derived from <see cref="IsDirectory" />; all other bits are preserved.</summary>
    public FileAttributes Attributes { get; init; }

    /// <summary>The size in bytes, or null when the producer could not determine it.</summary>
    public long? Size { get; init; } = 0;

    /// <summary>The last write time. Its Ticks are stored as given, with no time zone conversion; pass a UTC value. Ignored when <see cref="IsLastWriteTimeUnknown" /> is set.</summary>
    public DateTime LastWriteTime { get; init; }

    /// <summary>
    ///     True writes the last-write-time-unknown flag, the way a journal-created row or a row whose basic
    ///     information the journal reported changed is stored. The row then reads <see cref="DateTime.MinValue" />.
    /// </summary>
    public bool IsLastWriteTimeUnknown { get; init; }

    /// <summary>The NTFS record sequence number, or zero.</summary>
    public ushort SequenceNumber { get; init; }
}
